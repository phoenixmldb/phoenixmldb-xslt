using System.Collections.Concurrent;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.Xslt.Ast;

namespace PhoenixmlDb.Xslt.Engine;

public sealed partial class StylesheetParser
{
    /// <summary>
    /// The error for a reserved namespace named in [xsl:]extension-element-prefixes, or null.
    /// Naming it is XTSE0085; using an element in it as an extension instruction is XTSE0800
    /// (XSLT 3.0 §3.3.1, §24.2). Where the stylesheet does both, that use is the one reported
    /// (W3C extension-functions-0105), and where it only names the namespace, XTSE0085
    /// (math-3702); Saxon reports both. It was always XTSE0800. The elements of the XSLT
    /// namespace are not extension instructions, so naming it is XTSE0085.
    /// </summary>
    private static string? ReservedExtensionNamespaceError(XElement scope, string nsUri)
    {
        if (nsUri is not ("http://www.w3.org/1999/XSL/Transform"
            or "http://www.w3.org/2001/XMLSchema"
            or "http://www.w3.org/2001/XMLSchema-instance"
            or "http://www.w3.org/XML/1998/namespace"))
            return null;
        if (nsUri != "http://www.w3.org/1999/XSL/Transform"
            && scope.Descendants().Any(e => e.Name.NamespaceName == nsUri))
            return $"XTSE0800: An element in the reserved namespace '{nsUri}' is used as an extension instruction";
        return $"XTSE0085: The namespace '{nsUri}' is reserved and must not be named in extension-element-prefixes";
    }


    /// <summary>
    /// Parses an XSLT stylesheet from an XElement.
    /// </summary>
    public XsltStylesheet ParseStylesheet(XElement element) => ParseStylesheet(element, isTopLevel: true);


    private XsltStylesheet ParseStylesheet(XElement element, bool isTopLevel)
    {
        ArgumentNullException.ThrowIfNull(element);

        // Accept xsl:stylesheet, xsl:transform, and xsl:package (XSLT 3.0)
        if (element.Name != XsltNs + "stylesheet" && element.Name != XsltNs + "transform" && element.Name != XsltNs + "package")
        {
            // Simplified stylesheet (single template)
            return ParseSimplifiedStylesheet(element);
        }

        // Scope mode element tracking to this stylesheet level (for XTSE0545 conflict detection)
        var prevModeElements = _modeElements;
        _modeElements = new Dictionary<QName, XElement>();

        var versionAttr = element.Attribute("version");
        if (versionAttr == null && !element.Attributes().Any(a => a.Name.LocalName == "_version"))
            throw new XsltException("XTSE0010: The 'version' attribute is required on xsl:stylesheet/xsl:transform", GetSourceLocation(element));
        var version = string.IsNullOrWhiteSpace(versionAttr?.Value) ? "3.0" : versionAttr.Value;

        // XTSE0110: The version attribute must be a valid xs:decimal
        if (versionAttr != null && !string.IsNullOrWhiteSpace(versionAttr.Value))
            ValidateDecimalValue(versionAttr.Value, "XTSE0110", "version", GetSourceLocation(element));

        // XTSE0125: Validate default-collation contains a recognized collation URI
        var defaultCollationAttr = element.Attribute("default-collation");
        if (defaultCollationAttr != null)
            ValidateCollationList(defaultCollationAttr.Value, GetSourceLocation(element));

        // Check for expand-text at stylesheet level
        var expandTextAttr = element.Attribute(XsltNs + "expand-text") ?? element.Attribute("expand-text");
        _defaultExpandText = expandTextAttr?.Value is "yes" or "1" or "true";

        var xpathDefaultNs = element.Attribute("xpath-default-namespace")?.Value;

        // Parse default-mode on the stylesheet root element
        var defaultModeAttr = element.Attribute("default-mode");
        QName? stylesheetDefaultMode = null;
        if (defaultModeAttr != null && defaultModeAttr.Value != "#unnamed")
        {
            _nsContext = element;
            stylesheetDefaultMode = ParseQName(defaultModeAttr.Value, element);
            _nsContext = null;
        }
        _currentDefaultMode = stylesheetDefaultMode;

        // XTSE0090: Validate no unknown attributes on stylesheet/transform/package
        // xsl:package also allows: name, package-version, declared-modes
        ValidateAllowedAttributes(element, GetSourceLocation(element),
            "id", "input-type-annotations", "name", "package-version", "declared-modes");

        // default-validation is "preserve" or "strip" (XSLT 3.0 §3.5); any other value is
        // XTSE0020. "strict" was XTSE1660, as if only a basic processor refused it.
        var defaultValidationAttr = element.Attribute("default-validation");
        if (defaultValidationAttr != null && defaultValidationAttr.Value.Trim() is not ("preserve" or "strip"))
            throw new XsltException($"XTSE0020: default-validation must be preserve or strip, not \"{defaultValidationAttr.Value.Trim()}\"",
                GetSourceLocation(element));

        // Parse input-type-annotations
        var inputTypeAnnotationsAttr = element.Attribute("input-type-annotations");
        var inputTypeAnnotations = Ast.TypeAnnotations.Unspecified;
        if (inputTypeAnnotationsAttr != null)
        {
            inputTypeAnnotations = inputTypeAnnotationsAttr.Value.Trim() switch
            {
                "strip" => Ast.TypeAnnotations.Strip,
                "preserve" => Ast.TypeAnnotations.Preserve,
                "unspecified" => Ast.TypeAnnotations.Unspecified,
                _ => throw new XsltException($"XTSE0020: Invalid value '{inputTypeAnnotationsAttr.Value}' for input-type-annotations. Must be 'strip', 'preserve', or 'unspecified'",
                    GetSourceLocation(element))
            };
        }

        // Parse declared-modes and detect xsl:package
        var isPackage = element.Name == XsltNs + "package";

        // XTSE0090: package-version is only allowed on xsl:package
        // In forwards-compatibility mode (version > 3.0), unknown attributes are tolerated
        if (!isPackage && element.Attribute("package-version") != null
            && decimal.TryParse(version, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var versionNum)
            && versionNum <= 3.0m)
            throw new XsltException("XTSE0090: The 'package-version' attribute is not allowed on xsl:stylesheet/xsl:transform (only on xsl:package)",
                GetSourceLocation(element));

        if (isPackage && element.Attribute("package-version") is { } packageVersionAttr
            && packageVersionAttr.Annotation<UnevaluatedShadowValue>() is null
            && !PackageVersionSyntax.IsValidVersion(packageVersionAttr.Value.Trim()))
            throw new XsltException(
                $"XTSE0020: package-version '{packageVersionAttr.Value}' is not a valid package version " +
                "(integers separated by dots, optionally followed by '-' and an NCName)",
                GetSourceLocation(element));

        var declaredModesAttr = element.Attribute("declared-modes");
        // For xsl:package, declared-modes defaults to true; for xsl:stylesheet, defaults to false
        var declaredModes = isPackage;
        if (declaredModesAttr != null)
            declaredModes = declaredModesAttr.Value.Trim() is "yes" or "1" or "true";

        var stylesheet = new XsltStylesheet
        {
            Version = version,
            XpathDefaultNamespace = string.IsNullOrEmpty(xpathDefaultNs) ? null : xpathDefaultNs,
            DefaultMode = stylesheetDefaultMode,
            DefaultCollation = ResolveDefaultCollation(defaultCollationAttr?.Value),
            BaseUri = ResolveEffectiveBaseUri(element) ?? _baseUri,
            InputTypeAnnotations = inputTypeAnnotations,
            IsPackage = isPackage,
            DeclaredModes = declaredModes
        };
        _currentStylesheet = stylesheet;

        // Enable mode reference tracking for declared-modes validation
        var prevModeReferences = _usedModeReferences;
        if (declaredModes)
        {
            _usedModeReferences = new List<(QName, SourceLocation?)>();
            // The default-mode attribute names a mode: with declared-modes="yes" it must be
            // declared (XTSE3085). It was not counted, so an undeclared default mode reached the
            // run and failed there as XTDE0044/XTDE0045 (W3C package-914d/e).
            if (stylesheetDefaultMode is { } namedDefaultMode)
                _usedModeReferences.Add((namedDefaultMode, GetSourceLocation(element)));
        }

        // Pre-scan for xsl:import-schema to suppress XTSE1660 when present
        _hasImportSchema = element.Elements(XsltNs + "import-schema").Any();

        // Parse namespace declarations from root and all descendant elements
        // so xs:QName() type constructor can resolve prefixes at runtime
        foreach (var ns in element.Attributes().Where(a => a.IsNamespaceDeclaration))
        {
            var prefix = ns.Name.LocalName == "xmlns" ? "" : ns.Name.LocalName;
            stylesheet.Namespaces[prefix] = ns.Value;
        }
        foreach (var desc in element.Descendants())
        {
            for (var ns = desc.FirstAttribute; ns != null; ns = ns.NextAttribute)
            {
                if (!ns.IsNamespaceDeclaration)
                    continue;
                var prefix = ns.Name.LocalName == "xmlns" ? "" : ns.Name.LocalName;
                stylesheet.Namespaces.TryAdd(prefix, ns.Value);
            }
        }

        // Parse exclude-result-prefixes
        var excludeAttr = element.Attribute("exclude-result-prefixes");
        if (excludeAttr != null)
        {
            foreach (var prefix in excludeAttr.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (prefix == "#all")
                {
                    // §7.1.2: #all excludes all namespaces in scope on THIS element.
                    // Expand to actual prefixes so LRE-only namespaces are not affected.
                    foreach (var ns in element.Attributes().Where(a => a.IsNamespaceDeclaration))
                    {
                        var p = ns.Name.LocalName == "xmlns" ? "" : ns.Name.LocalName;
                        var u = ns.Value;
                        // Skip XSLT namespace (always excluded anyway) and XML namespace
                        if (u == "http://www.w3.org/1999/XSL/Transform"
                            || u == "http://www.w3.org/XML/1998/namespace")
                            continue;
                        if (string.IsNullOrEmpty(p))
                            stylesheet.ExcludeResultPrefixes.Add("#default");
                        else
                            stylesheet.ExcludeResultPrefixes.Add(p);
                    }
                }
                else if (prefix == "#default")
                {
                    // XTSE0809: #default requires a default namespace binding
                    if (string.IsNullOrEmpty(element.GetDefaultNamespace().NamespaceName))
                        throw new XsltException("XTSE0809: The value '#default' is used in exclude-result-prefixes but the element has no default namespace",
                            GetSourceLocation(element));
                    stylesheet.ExcludeResultPrefixes.Add(prefix);
                }
                else
                {
                    // XTSE0808: prefix must have an in-scope namespace binding
                    var ns = element.GetNamespaceOfPrefix(prefix);
                    if (ns == null)
                        throw new XsltException($"XTSE0808: Namespace prefix '{prefix}' used in exclude-result-prefixes is not declared",
                            GetSourceLocation(element));
                    stylesheet.ExcludeResultPrefixes.Add(prefix);
                }
            }
        }

        // XTSE1430: Validate and store extension-element-prefixes
        var extPrefixesAttr = element.Attribute("extension-element-prefixes");
        if (extPrefixesAttr != null)
        {
            foreach (var prefix in extPrefixesAttr.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (prefix == "#default")
                {
                    stylesheet.ExtensionElementPrefixes.Add(prefix);
                    continue;
                }
                var ns = element.GetNamespaceOfPrefix(prefix);
                if (ns == null)
                    throw new XsltException($"XTSE1430: Namespace prefix '{prefix}' used in extension-element-prefixes is not declared",
                        GetSourceLocation(element));
                var nsUri = ns.NamespaceName;
                if (ReservedExtensionNamespaceError(element, nsUri) is { } reserved)
                    throw new XsltException(reserved, GetSourceLocation(element));
                // Store the namespace URI so we can match regardless of prefix used
                stylesheet.ExtensionElementPrefixes.Add(nsUri);
            }
        }

        // Populate parser-level extension namespace tracking from stylesheet-level declarations
        foreach (var extNs in stylesheet.ExtensionElementPrefixes)
            _extensionNamespaces.Add(extNs);

        // XTSE0120: An xsl:stylesheet element must not have any text node children
        foreach (var node in element.Nodes())
        {
            if (node is XText text && !string.IsNullOrWhiteSpace(text.Value))
                throw new XsltException("XTSE0120: An xsl:stylesheet element must not have any text node children",
                    GetSourceLocation(element));
        }

        // Parse children
        foreach (var child in element.Elements())
        {
            // Evaluate use-when BEFORE any processing (spec §3.8 conditional inclusion)
            if (!ShouldIncludeElement(child))
                continue;

            if (child.Name.Namespace != XsltNs)
            {
                // XTSE0130: Child element of xsl:stylesheet with null namespace URI is an error
                if (child.Name.Namespace == XNamespace.None)
                    throw new XsltException($"XTSE0130: Element '{child.Name.LocalName}' in xsl:stylesheet has no namespace URI",
                        GetSourceLocation(child));
                // Check for XSLT elements inside non-XSLT top-level elements
                if (child.Descendants().Any(d => d.Name.Namespace == XsltNs))
                {
                    throw new XsltException($"XTSE0130: XSLT element found inside non-XSLT element '{child.Name.LocalName}'",
                        GetSourceLocation(child));
                }
                continue;
            }

            // Forwards compatibility: if the effective version for this element is > 3.0,
            // it may contain unknown elements that should be silently ignored.
            // The effective version is the per-element version attribute, or the stylesheet version.
            var childVersion = child.Attribute("version")?.Value ?? version;
            var childVersionNum = ParseVersionNumber(childVersion);

            switch (child.Name.LocalName)
            {
                case "import":
                    {
                        ValidateAllowedAttributes(child, GetSourceLocation(child), "href");
                        ValidateEmptyElement(child);
                        // Save current static variables — importing module has higher precedence
                        var savedStaticVars = new Dictionary<QName, object?>(_staticVariables);
                        var savedInsideImported = _insideImportedModule;
                        _insideImportedModule = true;
                        var imported = LoadExternalStylesheet(child);
                        _insideImportedModule = savedInsideImported;
                        // Track which variables were newly added by the import (lower precedence)
                        // Also track whether each is a variable or param for XTSE3450 consistency check
                        var importedParamNames = imported != null
                            ? new HashSet<QName>(imported.Parameters.Where(p => p.Static).Select(p => p.Name))
                            : new HashSet<QName>();
                        foreach (var svName in _staticVariables.Keys)
                        {
                            if (!savedStaticVars.ContainsKey(svName))
                                _importedStaticVarNames[svName] = !importedParamNames.Contains(svName); // true=variable, false=param
                        }
                        // Restore importing module's static variable values (higher precedence wins)
                        foreach (var (svName, svVal) in savedStaticVars)
                            _staticVariables[svName] = svVal;
                        if (imported != null)
                        {
                            stylesheet.Imports.Add(imported);
                        }
                    }
                    break;

                case "include":
                    {
                        ValidateAllowedAttributes(child, GetSourceLocation(child), "href");
                        ValidateEmptyElement(child);
                        var included = LoadExternalStylesheet(child);
                        if (included != null)
                        {
                            // Include: merge all declarations at the same precedence
                            MergeStylesheet(stylesheet, included);
                        }
                    }
                    break;

                case "template":
                    var template = ParseTemplate(child, version);
                    stylesheet.Templates.Add(template);
                    // XTSE3050: a top-level template rule (outside xsl:override) that targets a
                    // mode declared in a used package adds a rule to a used component, which is
                    // only allowed inside xsl:override (override-m-018). Record explicit modes.
                    if (template.Match != null)
                    {
                        foreach (var m in template.Modes)
                        {
                            if (m.LocalName is "#all" or "#unnamed" or "#default" or "#current" or "")
                                continue;
                            stylesheet.LocalTemplateRuleModes.Add(m);
                        }
                    }
                    if (template.Name.HasValue)
                    {
                        if (stylesheet.NamedTemplates.TryGetValue(template.Name.Value, out var existingTmpl))
                        {
                            // If the existing template was merged from a package, overwrite silently
                            // (consuming stylesheet's own template takes precedence).
                            // If it was defined in THIS module, that's a genuine duplicate → XTSE0660.
                            if (!_packageMergedTemplateNames.Contains(template.Name.Value))
                                throw new XsltException($"XTSE0660: Duplicate named template '{template.Name.Value.LocalName}'",
                                    GetSourceLocation(child));
                        }
                        stylesheet.NamedTemplates[template.Name.Value] = template;
                        stylesheet.LocalComponentSymbols.Add(("T", template.Name.Value, 0));
                    }
                    break;

                case "variable":
                    var variable = ParseVariable(child);
                    // A private (or hidden) global of a USED package is not visible here, so it
                    // cannot clash with a declaration of the same name in this package (W3C
                    // expose-008/009). As for named templates merged from a package, the local
                    // declaration takes the name.
                    // (A merged package variable carries PackageStylesheet; it is exposed only when
                    // recorded in UsedComponentSymbols, and redeclaring an exposed one stays an error.)
                    // The displaced global becomes a package-local shadow, as in a diamond
                    // (use-package-175/176): the used package's own components still resolve
                    // their value, and references from here resolve this declaration.
                    foreach (var displaced in stylesheet.Variables.Where(v => v.Name.Equals(variable.Name)
                                 && v.PackageStylesheet != null
                                 && !stylesheet.UsedComponentSymbols.Contains(("V", variable.Name, 0))).ToList())
                    {
                        stylesheet.Variables.Remove(displaced);
                        stylesheet.PackageLocalShadowVariables.Add(displaced);
                        if (stylesheet.PackagePrivateGlobals.TryGetValue(variable.Name, out var owner)
                            && ReferenceEquals(owner, displaced.PackageStylesheet))
                            stylesheet.PackagePrivateGlobals.Remove(variable.Name);
                    }
                    // A clash with a variable a used package exposes is XTSE3050 (a homonym of a
                    // used component outside xsl:override), not XTSE0630 (W3C override-v-011).
                    if (stylesheet.Variables.Any(v => v.Name.Equals(variable.Name) && v.PackageStylesheet != null))
                        throw new XsltException($"XTSE3050: The global variable '{variable.Name.LocalName}' has the same name as a variable of a used package; " +
                            "to replace it, declare it inside xsl:override",
                            GetSourceLocation(child));
                    if (stylesheet.Variables.Any(v => v.Name.Equals(variable.Name)) ||
                        stylesheet.Parameters.Any(p => p.Name.Equals(variable.Name)))
                        throw new XsltException($"XTSE0630: Duplicate global variable '{variable.Name.LocalName}'",
                            GetSourceLocation(child));
                    stylesheet.Variables.Add(variable);
                    stylesheet.LocalComponentSymbols.Add(("V", variable.Name, 0));
                    // Track static variables for use-when and shadow attribute resolution
                    if (variable.Static && variable.Select != null)
                    {
                        var varKey = variable.Name;
                        var newVal = EvaluateStaticSelectSafe(variable.Select, child);
                        // XTSE3450: A later higher-precedence static variable conflicts with
                        // an earlier lower-precedence one from an import
                        if (_importedStaticVarNames.TryGetValue(varKey, out var importedIsVariable))
                        {
                            // Inconsistency: one is xsl:variable and the other is xsl:param
                            if (!importedIsVariable) // imported was a param, this is a variable
                                throw new XsltException($"XTSE3450: Static variable '{varKey.LocalName}' is inconsistent with an imported static parameter of the same name",
                                    GetSourceLocation(child));
                            if (_staticVariables.TryGetValue(varKey, out var importedVal) && !Equals(newVal, importedVal))
                                throw new XsltException($"XTSE3450: Static variable '{varKey.LocalName}' has value '{newVal}' which is inconsistent with the imported value '{importedVal}'",
                                    GetSourceLocation(child));
                        }
                        _staticVariables[varKey] = newVal;
                        if (newVal is string or bool or long or int or System.Numerics.BigInteger or decimal or double or float)
                            variable.CompileTimeValue = newVal;
                    }
                    break;

                case "param":
                    var param = ParseParam(child, isGlobal: true, allowTunnel: false);
                    if (stylesheet.Parameters.Any(p => p.Name.Equals(param.Name)) ||
                        stylesheet.Variables.Any(v => v.Name.Equals(param.Name)))
                        throw new XsltException($"XTSE0630: Duplicate global parameter '{param.Name.LocalName}'",
                            GetSourceLocation(child));
                    stylesheet.Parameters.Add(param);
                    stylesheet.LocalComponentSymbols.Add(("V", param.Name, 0));
                    // Track static params for use-when and shadow attribute resolution
                    if (param.Static && param.Select != null)
                    {
                        var paramKey = param.Name;
                        // Skip select evaluation if the value was provided externally by the calling processor
                        // (external params are passed as bare names, hence keyed by LocalName here).
                        if (_externalStaticParamNames.Contains(paramKey.LocalName))
                            break;
                        var newParamVal = EvaluateStaticSelectSafe(param.Select, child);
                        // Not supplied, so the default is the value; when it cannot be converted
                        // to the declared type the parameter in effect had to be supplied: XTDE0050
                        // (W3C static-013; Saxon raises the same). It was not checked, and the
                        // value failed later in whatever used it ("Arithmetic operators are not
                        // defined for xs:date").
                        if (param.As != null && newParamVal != null && !StaticDefaultMatches(newParamVal, param.As))
                            throw new XsltException($"XTDE0050: The static parameter '{paramKey.LocalName}' is not supplied, and its default value does not match the required type {param.As}",
                                GetSourceLocation(child));
                        // XTSE3450: check same as for variables
                        if (_importedStaticVarNames.TryGetValue(paramKey, out var importedParamIsVariable))
                        {
                            // Inconsistency: one is xsl:variable and the other is xsl:param
                            if (importedParamIsVariable) // imported was a variable, this is a param
                                throw new XsltException($"XTSE3450: Static parameter '{paramKey.LocalName}' is inconsistent with an imported static variable of the same name",
                                    GetSourceLocation(child));
                            if (_staticVariables.TryGetValue(paramKey, out var importedParamVal) && !Equals(newParamVal, importedParamVal))
                                throw new XsltException($"XTSE3450: Static parameter '{paramKey.LocalName}' has value '{newParamVal}' which is inconsistent with the imported value '{importedParamVal}'",
                                    GetSourceLocation(child));
                        }
                        _staticVariables[paramKey] = newParamVal;
                    }
                    break;

                case "function":
                    var func = ParseFunction(child);
                    var funcKey = (func.Name, func.Parameters.Count);
                    if (stylesheet.Functions.TryGetValue(funcKey, out var existingFunc))
                    {
                        // A homonym of a function a used package exposes, outside xsl:override:
                        // XTSE3050, not the duplicate-declaration XTSE0770 (W3C override-f-022).
                        if (existingFunc.PackageStylesheet != null)
                            throw new XsltException($"XTSE3050: The function '{func.Name.LocalName}#{func.Parameters.Count}' has the same name and arity as a function of a used package; " +
                                "to replace it, declare it inside xsl:override",
                                GetSourceLocation(child));
                        throw new XsltException($"XTSE0770: Duplicate function declaration '{func.Name.LocalName}' with arity {func.Parameters.Count}",
                            GetSourceLocation(child));
                    }
                    stylesheet.Functions[funcKey] = func;
                    stylesheet.LocalComponentSymbols.Add(("F", func.Name, func.Parameters.Count));
                    break;

                case "key":
                    var key = ParseKey(child, stylesheet.DefaultCollation);
                    // XTSE1222: Duplicate key declarations must have matching composite attribute
                    if (stylesheet.Keys.TryGetValue(key.Name, out var existingKey) && existingKey.Composite != key.Composite)
                        throw new XsltException($"XTSE1222: Conflicting xsl:key declarations for key '{key.Name.LocalName}': composite attribute values differ",
                            GetSourceLocation(child));
                    // XTSE1220: Duplicate key declarations must have the same collation
                    if (existingKey != null && !string.Equals(existingKey.Collation, key.Collation, StringComparison.Ordinal))
                        throw new XsltException($"XTSE1220: Conflicting xsl:key declarations for key '{key.Name.LocalName}': collation values differ ('{existingKey.Collation ?? "codepoint"}' vs '{key.Collation ?? "codepoint"}')",
                            GetSourceLocation(child));
                    if (existingKey != null)
                    {
                        // Multiple key definitions with same name: append to existing
                        existingKey.OtherDefinitions ??= new List<XsltKey>();
                        existingKey.OtherDefinitions.Add(key);
                    }
                    else
                    {
                        stylesheet.Keys[key.Name] = key;
                    }
                    break;

                case "output":
                    stylesheet.Outputs.Add(ParseOutput(child, stylesheet));
                    break;

                case "attribute-set":
                    var attrSet = ParseAttributeSet(child);
                    // Merge same-named attribute sets per XSLT spec
                    if (stylesheet.AttributeSets.TryGetValue(attrSet.Name, out var existing))
                    {
                        // Preserve per-definition parts for correct interleaving
                        existing.Parts ??= new List<XsltAttributeSetPart>
                        {
                            new() { UseAttributeSets = new List<QName>(existing.UseAttributeSets), Attributes = new List<XsltAttribute>(existing.Attributes), BaseUri = existing.BaseUri }
                        };
                        existing.Parts.Add(new XsltAttributeSetPart
                        {
                            UseAttributeSets = attrSet.UseAttributeSets,
                            Attributes = attrSet.Attributes,
                            BaseUri = attrSet.BaseUri
                        });
                        // Also maintain flat lists for backwards compat / simple cases
                        existing.Attributes.AddRange(attrSet.Attributes);
                        foreach (var u in attrSet.UseAttributeSets)
                        {
                            if (!existing.UseAttributeSets.Contains(u))
                                existing.UseAttributeSets.Add(u);
                        }
                    }
                    else
                    {
                        stylesheet.AttributeSets[attrSet.Name] = attrSet;
                    }
                    break;

                case "character-map":
                    var charMap = ParseCharacterMap(child);
                    // XTSE1580: Duplicate character map names at same import precedence
                    if (stylesheet.CharacterMaps.ContainsKey(charMap.Name))
                        throw new XsltException($"XTSE1580: Duplicate xsl:character-map declarations for name '{charMap.Name.LocalName}' at the same import precedence",
                            GetSourceLocation(child));
                    stylesheet.CharacterMaps[charMap.Name] = charMap;
                    break;

                case "decimal-format":
                    var decFormat = ParseDecimalFormat(child);
                    // Use empty QName for the default (unnamed) decimal format
                    var decFormatKey = decFormat.Name ?? new QName(NamespaceId.None, "");
                    if (stylesheet.DecimalFormats.TryGetValue(decFormatKey, out var existingDf))
                    {
                        // Merge: for each attribute, use the explicitly-set value from the new declaration,
                        // falling back to the existing declaration's value.
                        stylesheet.DecimalFormats[decFormatKey] = MergeDecimalFormats(existingDf, decFormat, child);
                    }
                    else
                    {
                        stylesheet.DecimalFormats[decFormatKey] = decFormat;
                    }
                    break;

                case "strip-space":
                    ValidateAllowedAttributes(child, GetSourceLocation(child), "elements");
                    ValidateEmptyElement(child);
                    var stripElements = child.Attribute("elements")?.Value ?? "";
                    foreach (var name in stripElements.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        stylesheet.StripSpace.Add(new WhitespaceDeclaration(ParseNameTest(name, child), 0));
                    }
                    break;

                case "preserve-space":
                    ValidateAllowedAttributes(child, GetSourceLocation(child), "elements");
                    ValidateEmptyElement(child);
                    var preserveElements = child.Attribute("elements")?.Value ?? "";
                    foreach (var name in preserveElements.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        stylesheet.PreserveSpace.Add(new WhitespaceDeclaration(ParseNameTest(name, child), 0));
                    }
                    break;

                case "namespace-alias":
                {
                    var stylesheetPrefix = child.Attribute("stylesheet-prefix")?.Value;
                    var resultPrefix = child.Attribute("result-prefix")?.Value;
                    // XTSE0010: Both stylesheet-prefix and result-prefix are required
                    if (stylesheetPrefix == null)
                        throw new XsltException("XTSE0010: xsl:namespace-alias requires a stylesheet-prefix attribute",
                            GetSourceLocation(child));
                    if (resultPrefix == null)
                        throw new XsltException("XTSE0010: xsl:namespace-alias requires a result-prefix attribute",
                            GetSourceLocation(child));
                    {
                        // XTSE0812: Validate prefixes are declared
                        if (stylesheetPrefix != "#default" && child.GetNamespaceOfPrefix(stylesheetPrefix) == null)
                            throw new XsltException($"XTSE0812: Namespace prefix '{stylesheetPrefix}' used in stylesheet-prefix of xsl:namespace-alias is not declared",
                                GetSourceLocation(child));
                        if (resultPrefix != "#default" && child.GetNamespaceOfPrefix(resultPrefix) == null)
                            throw new XsltException($"XTSE0812: Namespace prefix '{resultPrefix}' used in result-prefix of xsl:namespace-alias is not declared",
                                GetSourceLocation(child));

                        // Resolve the stylesheet prefix to its namespace URI
                        string stylesheetNsUri;
                        if (stylesheetPrefix == "#default")
                            stylesheetNsUri = child.GetDefaultNamespace().NamespaceName;
                        else
                            stylesheetNsUri = child.GetNamespaceOfPrefix(stylesheetPrefix)?.NamespaceName ?? "";

                        // Resolve the result prefix to its namespace URI
                        string resultNsUri;
                        string outputPrefix;
                        if (resultPrefix == "#default")
                        {
                            resultNsUri = child.GetDefaultNamespace().NamespaceName;
                            outputPrefix = "";
                        }
                        else
                        {
                            resultNsUri = child.GetNamespaceOfPrefix(resultPrefix)?.NamespaceName ?? "";
                            outputPrefix = resultPrefix;
                        }

                        // XTSE0810: Conflicting namespace-alias at same import precedence
                        if (stylesheet.NamespaceAliases.TryGetValue(stylesheetNsUri, out var existingAlias)
                            && existingAlias.ResultUri != resultNsUri)
                            throw new XsltException($"XTSE0810: Conflicting xsl:namespace-alias declarations for namespace '{stylesheetNsUri}' at the same import precedence",
                                GetSourceLocation(child));

                        stylesheet.NamespaceAliases[stylesheetNsUri] = (resultNsUri, outputPrefix);
                    }
                    break;
                }

                case "accumulator":
                    var acc = ParseAccumulator(child);
                    // Track duplicates within the same module for XTSE3350 detection.
                    // Don't throw yet — import precedence may resolve the conflict.
                    // An accumulator merged in from a used package is package-local, so it
                    // does not clash with a local accumulator of the same name (override-misc-005).
                    if (stylesheet.Accumulators.TryGetValue(acc.Name, out var priorAcc)
                        && stylesheet.PackageMergedAccumulatorNames.Contains(acc.Name)
                        && priorAcc.PackageStylesheet != null)
                    {
                        // A used package already contributed an accumulator with this name.
                        // Both are package-local: relocate the used package's copy under a
                        // synthetic internal key and record the remap so that package's own
                        // components (e.g. its templates calling accumulator-after) resolve to
                        // it, while the local declaration keeps the plain name (override-misc-005).
                        var synthetic = new QName(priorAcc.Name.Namespace,
                            priorAcc.Name.LocalName + "pkg" + stylesheet.PackageAccumulatorRemap.Count);
                        // Clone under the synthetic name so pre-computation keys the values by
                        // the synthetic key — PreComputeAccumulatorsAsync keys _accumulatorValues
                        // by the accumulator's own Name, so reusing the same object would collide
                        // under the plain 'ac' key and the used package's values would be lost.
                        stylesheet.Accumulators[synthetic] = new XsltAccumulator
                        {
                            Name = synthetic,
                            As = priorAcc.As,
                            InitialValue = priorAcc.InitialValue,
                            Rules = priorAcc.Rules,
                            Streamable = priorAcc.Streamable,
                            SourceName = priorAcc.SourceName,
                            PackageStylesheet = priorAcc.PackageStylesheet
                        };
                        stylesheet.PackageAccumulatorRemap[(priorAcc.PackageStylesheet, priorAcc.Name)] = synthetic;
                    }
                    else if (stylesheet.Accumulators.ContainsKey(acc.Name)
                        && !stylesheet.PackageMergedAccumulatorNames.Contains(acc.Name))
                        stylesheet.DuplicateAccumulatorNames.Add(acc.Name);
                    stylesheet.Accumulators[acc.Name] = acc;
                    break;

                case "mode":
                    var mode = ParseMode(child);
                    // Use empty QName for the unnamed (default) mode
                    var modeKey = mode.Name ?? new QName(NamespaceId.None, "");
                    // XTSE0545: Check for conflicting mode declarations at same import precedence
                    if (_modeElements.TryGetValue(modeKey, out var prevModeElement))
                    {
                        // Explicitly-set attributes that differ: deferred, since a declaration
                        // at higher import precedence may state the attribute and resolve it.
                        foreach (var attr in ConflictingModeAttributes(stylesheet.Modes[modeKey], mode))
                            stylesheet.ConflictingModeAttributes.Add((modeKey, attr));
                        // use-accumulators: defer conflict — may be resolved by higher-precedence import
                        if (UseAccumulatorsConflict(stylesheet.Modes[modeKey], mode))
                            stylesheet.ConflictingModeAccumulators.Add(modeKey);
                        // visibility: defer conflict — may be resolved by higher-precedence import
                        if (VisibilityConflict(stylesheet.Modes[modeKey], mode))
                            stylesheet.ConflictingModeVisibility.Add(modeKey);
                    }
                    else if (stylesheet.Modes.TryGetValue(modeKey, out var mergedMode))
                    {
                        // Mode exists from an included module — defer conflict check
                        foreach (var attr in ConflictingModeAttributes(mergedMode, mode))
                            stylesheet.ConflictingModeAttributes.Add((modeKey, attr));
                        if (UseAccumulatorsConflict(mergedMode, mode))
                            stylesheet.ConflictingModeAccumulators.Add(modeKey);
                        if (VisibilityConflict(mergedMode, mode))
                            stylesheet.ConflictingModeVisibility.Add(modeKey);
                    }
                    // A second xsl:mode for the same mode ADDS to the first; it does not
                    // replace it. Assigning outright made every attribute the earlier
                    // declaration set and the later one omits silently revert to its default:
                    //
                    //   <xsl:mode name="X" streamable="yes"/>
                    //   <xsl:mode name="X" visibility="public"/>   <- X stops being streamable
                    //
                    // Nothing complained, because the conflict checks above only compare
                    // attributes that BOTH declarations state, and these two state none in
                    // common. mode-1903 exists to catch exactly this and says so in its own
                    // comment: "check that an xsl:mode with no @streamable attribute isn't
                    // treated as streamable='no'".
                    //
                    // The loss is not specific to @streamable — on-no-match, on-multiple-match,
                    // use-accumulators and visibility all go the same way.
                    if (stylesheet.Modes.TryGetValue(modeKey, out var priorMode))
                        mode = MergeModeDeclarations(priorMode, mode);
                    _modeElements[modeKey] = child;
                    stylesheet.Modes[modeKey] = mode;
                    if (mode.Name is { } namedMode)
                        stylesheet.LocalComponentSymbols.Add(("M", namedMode, 0));
                    break;

                // xsl:global-context-item declares constraints on the global context item.
                case "global-context-item":
                {
                    var gciUse = child.Attribute("use")?.Value?.Trim();
                    var gciAs = child.Attribute("as")?.Value?.Trim();
                    // XTSE3089: as + use="absent" is a static error
                    if (gciUse == "absent" && gciAs != null)
                        throw new XsltException("XTSE3089: xsl:global-context-item specifies use='absent' together with an 'as' attribute",
                            GetSourceLocation(child));
                    // XTSE3087: Multiple xsl:global-context-item declarations in the same module
                    if (stylesheet.GlobalContextItemUse != null)
                        throw new XsltException("XTSE3087: A stylesheet module contains more than one xsl:global-context-item declaration",
                            GetSourceLocation(child));
                    // Store the declaration
                    var useValue = gciUse switch
                    {
                        "required" => ContextItemUse.Required,
                        "absent" => ContextItemUse.Absent,
                        _ => ContextItemUse.Optional
                    };
                    stylesheet.GlobalContextItemUse = useValue;
                    // Whitespace in the as attribute is not significant (§3.5.6), and an absent
                    // one means item(): the consistency check across modules compares this.
                    stylesheet.GlobalContextItemAsText = gciAs is null
                        ? "item()"
                        : string.Concat(gciAs.Where(c => !char.IsWhiteSpace(c)));
                    if (gciAs != null)
                    {
                        var savedNsContext = _nsContext;
                        _nsContext = child;
                        stylesheet.GlobalContextItemAs = ParseSequenceType(gciAs.Trim(), child);
                        _nsContext = savedNsContext;
                    }
                    break;
                }

                case "item-type":
                    // XSLT 4.0: xsl:item-type declares a named type alias
                    ParseItemType(child, stylesheet);
                    break;

                case "use-package":
                    if (_insideImportedModule)
                        throw new XsltException("XTSE3008: xsl:use-package is not permitted in an imported stylesheet module",
                            GetSourceLocation(child));
                    ParseUsePackage(child, stylesheet);
                    break;

                case "expose":
                    // §3.6.3.1 fixes the value space of @component:
                    //   component = "template" | "function" | "attribute-set" | "variable" | "mode"
                    // plus "*" (erratum, see W3C expose-914, which exercises it). Anything else was
                    // collected and then quietly matched no branch of the switch in
                    // ApplyExposeDeclarations, so xsl:expose component="accumulator" — a real
                    // component kind, but not one this declaration can select — did nothing at all
                    // instead of being rejected (W3C expose-906, -907).
                    {
                        var exposeComponent = child.Attribute("component")?.Value;
                        if (exposeComponent is not (null or "template" or "function" or "attribute-set"
                            or "variable" or "mode" or "*"))
                            throw new XsltException(
                                $"XTSE0020: Invalid value '{exposeComponent}' for the component attribute of "
                                + "xsl:expose; must be one of template, function, attribute-set, variable, mode or *",
                                GetSourceLocation(child));
                        // XTSE3022: component="*" selects every kind, so only a wildcard name can
                        // mean anything (§3.6.3.1). Checked here, per element, before the
                        // visibility consistency of the exposed components (W3C expose-914).
                        if (exposeComponent == "*" && child.Attribute("names")?.Value is { } exposeNames)
                        {
                            foreach (var token in exposeNames.Split(WhitespaceSeparators, StringSplitOptions.RemoveEmptyEntries))
                            {
                                if (!IsAcceptWildcard(token))
                                    throw new XsltException(
                                        $"XTSE3022: xsl:expose with component=\"*\" must use a wildcard name, not '{token}'",
                                        GetSourceLocation(child));
                            }
                        }
                    }
                    ValidateExposeNames(child);
                    // Collect expose declarations — applied after all components are parsed
                    stylesheet.ExposeDeclarations.Add(new ExposeDeclaration
                    {
                        Component = child.Attribute("component")?.Value,
                        Names = child.Attribute("names")?.Value,
                        Visibility = ParseVisibility(child.Attribute("visibility")?.Value),
                        Element = child
                    });
                    break;

                case "import-schema":
                    {
                        // Capture the import for runtime resolution against the registered
                        // ISchemaProvider. namespace + schema-location attributes are both
                        // optional per the schema; missing namespace = no-namespace schema.
                        _hasImportSchema = true;
                        var nsAttr = child.Attribute("namespace")?.Value ?? "";
                        // schema-location is ONE URI (xs:anyURI; XSLT 3.0 §3.14), resolved here
                        // against the declaring element's effective base: its module's location
                        // and any xml:base. Splitting it on whitespace tried each token as a
                        // separate location, and resolving later against the PRINCIPAL module's
                        // base read a different file than the one named (a relative hint in an
                        // imported module, or with no base at all, the process's CWD).
                        var locAttr = child.Attribute("schema-location")?.Value?.Trim();
                        var locations = Array.Empty<string>();
                        if (!string.IsNullOrEmpty(locAttr))
                        {
                            var declBase = ResolveEffectiveBaseUri(child) ?? _baseUri;
                            // With no base URI a relative location has nothing to be relative to.
                            // It went on as written and was resolved against the directory the
                            // host process runs in. Under a resource policy that is refused.
                            if (declBase == null && ResourcePolicy != null && !Uri.TryCreate(locAttr, UriKind.Absolute, out _))
                                throw new XsltException(
                                    $"XTSE0165: xsl:import-schema: the schema-location '{locAttr}' is relative and the stylesheet has no base URI to resolve it against",
                                    GetSourceLocation(child));
                            locations = [declBase != null && Uri.TryCreate(declBase, locAttr, out var absoluteLoc)
                                ? absoluteLoc.AbsoluteUri
                                : locAttr];
                        }
                        // The xmlns:* declarations on the element provide the prefix binding
                        // for any prefixed schema-element/attribute references later. Capture
                        // the prefix that maps to this namespace, if any.
                        string? prefix = null;
                        foreach (var attr in child.Attributes())
                        {
                            if (attr.IsNamespaceDeclaration && attr.Value == nsAttr)
                            {
                                prefix = attr.Name.LocalName == "xmlns" ? null : attr.Name.LocalName;
                                break;
                            }
                        }
                        // The schema may be written in place, as an xs:schema child (XSLT 3.0 §3.15).
                        // It was not read: the import then had no location and failed XQST0059
                        // (xslt#316).
                        string? inlineSchema = null;
                        XNamespace xsdNs = "http://www.w3.org/2001/XMLSchema";
                        if (child.Element(xsdNs + "schema") is { } schemaElement)
                        {
                            if (locations.Length > 0)
                                throw new XsltException(
                                    "XTSE0215: xsl:import-schema has both a schema-location attribute and an xs:schema child",
                                    GetSourceLocation(child));
                            var declaredTarget = schemaElement.Attribute("targetNamespace")?.Value ?? "";
                            if (child.Attribute("namespace") != null && declaredTarget != nsAttr)
                                throw new XsltException(
                                    $"XTSE0215: xsl:import-schema names namespace '{nsAttr}', and its xs:schema child has target namespace '{declaredTarget}'",
                                    GetSourceLocation(child));
                            nsAttr = declaredTarget;
                            // A copy that declares every prefix in scope: the schema's own QNames
                            // (type="t:size", base="xs:integer") may use prefixes the stylesheet
                            // declares further up, which a serialized subtree would lose.
                            var copy = new XElement(schemaElement);
                            for (var scope = schemaElement; scope != null; scope = scope.Parent)
                                foreach (var declaration in scope.Attributes())
                                    if (declaration.IsNamespaceDeclaration && copy.Attribute(declaration.Name) == null)
                                        copy.SetAttributeValue(declaration.Name, declaration.Value);
                            inlineSchema = copy.ToString(SaveOptions.DisableFormatting);
                        }
                        stylesheet.SchemaImports.Add(new XsltSchemaImport
                        {
                            TargetNamespace = nsAttr,
                            Prefix = prefix,
                            SchemaLocations = locations,
                            InlineSchema = inlineSchema,
                            Location = GetSourceLocation(child),
                            ModuleUri = ModuleUriOf(child),
                        });
                    }
                    break;

                default:
                    // Forwards compatibility: if effective version > 3.0, unknown XSLT top-level
                    // declarations are silently ignored (per XSLT spec section 3.8).
                    if (childVersionNum > 3.0m)
                        break;
                    // XTSE0010: An XSLT element appears in a position where it is not permitted
                    throw new XsltException($"XTSE0010: Element xsl:{child.Name.LocalName} is not permitted as a top-level stylesheet element",
                        GetSourceLocation(child));
            }
        }

        // Apply xsl:expose declarations — changes visibility of the package's own components
        if (stylesheet.ExposeDeclarations.Count > 0)
        {
            ApplyExposeDeclarations(stylesheet);
            ValidateExposedFunctionArities(stylesheet);
        }

        // XTSE0265: Check for conflicting input-type-annotations across all modules
        foreach (var imported in stylesheet.Imports)
            CheckInputTypeAnnotationsConflict(stylesheet, imported);

        // XTSE0270 is a conflict between declarations at the SAME import precedence, so it must be
        // checked before imported declarations are merged in below. This function runs for every
        // module — imported ones included — so each still gets its own check over its own
        // declarations and those of the modules it xsl:includes, which share its precedence.
        //
        // Checking after the merge treated a principal xsl:strip-space and an imported
        // xsl:preserve-space naming the same element as a conflict. That combination is legal:
        // §4.4 resolves it by import precedence, the principal winning. It only became reachable
        // when the merge below started collecting whitespace declarations across imports at all;
        // before that, imported declarations never arrived and the check could only ever see one
        // precedence level.
        CheckStripSpaceConflicts(stylesheet);

        // Merge imported declarations at lower precedence — only at top level.
        // For sub-modules (included/imported), imports are kept separate and
        // transferred to the including module via MergeStylesheet, so the top-level
        // can resolve precedence correctly. Without this, templates from a sub-module's
        // imports would be treated as same-precedence and incorrectly trigger XTSE0660.
        if (isTopLevel)
        {
            // For named templates/functions/keys/variables: later imports have higher precedence,
            // so process in reverse order (TryAdd keeps first = highest precedence).
            // For attribute sets: merge in forward order so higher-precedence attributes come last
            // and override lower-precedence ones. Track which sets are locally defined so that
            // the main module's parts always come last (highest precedence).
            for (var i = stylesheet.Imports.Count - 1; i >= 0; i--)
                MergeImportedNamedDeclarations(stylesheet, stylesheet.Imports[i]);
            var localAttrSetNames = new HashSet<QName>(stylesheet.AttributeSets.Keys);
            foreach (var imported in stylesheet.Imports)
                MergeImportedAttributeSets(stylesheet, imported, localAttrSetNames);

            // Collect outputs from imported stylesheets (lower precedence)
            CollectImportedOutputs(stylesheet, stylesheet, 1);

            // Merge multiple xsl:output declarations with the same (or no) name
            MergeOutputDeclarations(stylesheet);

            // Merge decimal formats from imported stylesheets (lower precedence)
            MergeImportedDecimalFormats(stylesheet);

            // Merge namespace aliases from imported stylesheets (lower precedence)
            MergeImportedNamespaceAliases(stylesheet);
        }

        // Note: ValidateDecimalFormats is called only from the top-level Parse() method,
        // NOT here in ParseStylesheet, because imported stylesheets may have same-precedence
        // conflicts that are resolved by higher-precedence overrides in the importing stylesheet.

        // (XTSE0270 is checked above, before the import merge — see the note there.)

        // Note: ValidateAttributeSetReferences is called from the top-level Parse() method,
        // NOT here in ParseStylesheet, because imported stylesheets may reference attribute sets
        // defined in sibling imports that haven't been merged yet.

        // Validate character map references (XTSE1590, XTSE1600)
        ValidateCharacterMapReferences(stylesheet);

        // XTSE3085: When declared-modes="yes", all used modes must be declared via xsl:mode
        // Only check for packages that set declared-modes themselves — included xsl:stylesheet
        // modules inherit the parent's _usedModeReferences but should not validate against
        // their own (empty) mode declarations.
        if (declaredModes && _usedModeReferences != null)
        {
            var declaredModeNames = new HashSet<QName>(stylesheet.Modes.Keys);
            // The unnamed mode key is QName(None, "")
            var unnamedModeKey = new QName(NamespaceId.None, "");
            foreach (var (modeRef, refLocation) in _usedModeReferences)
            {
                // Map #default sentinel to the unnamed mode key
                var lookupKey = modeRef.Equals(TemplateIndex.DefaultModeSentinel) ? unnamedModeKey : modeRef;
                if (!declaredModeNames.Contains(lookupKey))
                {
                    var modeName = modeRef.Equals(TemplateIndex.DefaultModeSentinel) ? "#unnamed" : modeRef.LocalName;
                    throw new XsltException(
                        $"XTSE3085: Mode '{modeName}' is used but not declared, and declared-modes=\"yes\" is in effect",
                        refLocation);
                }
            }
        }
        _usedModeReferences = prevModeReferences;

        _modeElements = prevModeElements;

        // XTSE3050: A component declared in the using package (outside xsl:override) must not
        // have the same symbolic name as a public/final component of a used package. The
        // legal way to redefine such a component is within xsl:override.
        if (stylesheet.UsedComponentSymbols.Count > 0)
        {
            foreach (var sym in stylesheet.LocalComponentSymbols)
            {
                // XTSE3055 first: a declaration homonymous with an OVERRIDING declaration (a child
                // of xsl:override) is that error, regardless of import precedence (XSLT 3.0
                // §3.5.3.1). It is also XTSE3050 when the override targets a used component, and
                // the more specific code is the one expected (W3C error-3055a).
                if (_overridingSymbols.Contains(sym))
                    throw new XsltException(
                        $"XTSE3055: The {KindDisplayName(sym.Kind)} '{sym.Name.LocalName}' is homonymous with a declaration in xsl:override");
                if (stylesheet.UsedComponentSymbols.Contains(sym))
                {
                    var kindName = KindDisplayName(sym.Kind);
                    throw new XsltException(
                        $"XTSE3050: The {kindName} '{sym.Name.LocalName}' has the same name as a public component of a used package and is declared outside xsl:override");
                }
            }
            // Adding a template rule to a mode from a used package is only allowed within
            // xsl:override (override-m-018).
            foreach (var ruleMode in stylesheet.LocalTemplateRuleModes)
            {
                if (stylesheet.UsedComponentSymbols.Contains(("M", ruleMode, 0)))
                    throw new XsltException(
                        $"XTSE3050: A template rule for mode '{ruleMode.LocalName}' (declared in a used package) must appear within xsl:override");
            }
        }

        // XTSE3350: Duplicate accumulators in the top-level module are always an error
        // (no higher-precedence import can override them).
        // Only check at the top level — imported modules' duplicates may be resolved by
        // a higher-precedence declaration in the importing module.
        if (isTopLevel && stylesheet.DuplicateAccumulatorNames.Count > 0)
        {
            var dupName = stylesheet.DuplicateAccumulatorNames.First();
            throw new XsltException($"XTSE3350: Duplicate accumulator name '{dupName.LocalName}'");
        }

        // XTSE0545: Unresolved mode use-accumulators conflicts
        if (isTopLevel && stylesheet.ConflictingModeAccumulators.Count > 0)
        {
            var conflictName = stylesheet.ConflictingModeAccumulators.First();
            throw new XsltException(
                $"XTSE0545: Conflicting xsl:mode declarations for mode '{conflictName.LocalName}': attribute 'use-accumulators' has conflicting values at the same import precedence");
        }

        // XTSE0545: Unresolved conflicts in streamable, on-no-match, on-multiple-match
        if (isTopLevel && stylesheet.ConflictingModeAttributes.Count > 0)
        {
            var (conflictMode, conflictAttr) = stylesheet.ConflictingModeAttributes.First();
            throw new XsltException(
                $"XTSE0545: Conflicting xsl:mode declarations for mode '{(conflictMode.LocalName.Length > 0 ? conflictMode.LocalName : "(unnamed)")}': attribute '{conflictAttr}' has different values at the same import precedence, and no declaration at higher import precedence states it");
        }

        // XTSE0545: Unresolved mode visibility conflicts
        if (isTopLevel && stylesheet.ConflictingModeVisibility.Count > 0)
        {
            var conflictName = stylesheet.ConflictingModeVisibility.First();
            throw new XsltException(
                $"XTSE0545: Conflicting xsl:mode declarations for mode '{conflictName.LocalName}': attribute 'visibility' has conflicting values at the same import precedence");
        }

        return stylesheet;
    }


    /// <summary>
    /// Parses an xsl:use-package declaration, resolves the package from the catalog,
    /// applies overrides, and merges visible components into the consuming stylesheet.
    /// </summary>
    private void ParseUsePackage(XElement element, XsltStylesheet stylesheet)
    {
        var packageName = element.Attribute("name")?.Value
            ?? throw new XsltException("XTSE0010: xsl:use-package requires a 'name' attribute",
                GetSourceLocation(element));
        var packageVersion = element.Attribute("package-version")?.Value;
        if (packageVersion != null && !PackageVersionSyntax.IsValidRange(packageVersion))
            throw new XsltException(
                $"XTSE0020: package-version '{packageVersion}' on xsl:use-package is not a valid version range",
                GetSourceLocation(element));

        // Resolve the package file from the catalog
        if (_packageCatalog == null || !_packageCatalog.TryGetValue(packageName, out var packageEntries))
            throw new XsltException($"XTSE3000: Package '{packageName}' not found",
                GetSourceLocation(element));

        // Version matching
        var packageFile = ResolvePackageVersion(packageEntries, packageVersion, packageName, GetSourceLocation(element));

        // Parse the package stylesheet with a fresh parser sharing our expression parser and catalog
        var packageParser = new StylesheetParser(_expressionParser, _packageCatalog) { AllowDtdProcessing = AllowDtdProcessing, SchemaAware = SchemaAware, ResourcePolicy = ResourcePolicy, PreloadedResources = PreloadedResources, VersionResolution = VersionResolution, XQueryModules = XQueryModules, RegexMatchTimeout = RegexMatchTimeout };
        var packageXml = System.IO.File.ReadAllText(packageFile);
        var packageBaseUri = new Uri(Path.GetFullPath(packageFile));
        var packageStylesheet = packageParser.Parse(packageXml, packageBaseUri, isLibraryPackage: true);
        _usesDisableOutputEscaping |= packageParser._usesDisableOutputEscaping;

        // Template rules brought in via xsl:use-package have LOWER import precedence than
        // the using package's own declarations, including rules supplied inside xsl:override
        // (XSLT 3.0 §6.6.2: import precedence dominates priority). Shift every rule already
        // present in the used package down one level before overrides are applied; the
        // override rules added below stay at the using package's baseline (0), so an override
        // beats a used-package rule even when the used rule has higher priority. This shift
        // is relative, so it composes across nested use-package boundaries.
        foreach (var t in packageStylesheet.Templates)
            t.ImportPrecedence -= 1;

        // Whitespace-control declarations need the same relative shift, for the same reason and in
        // the opposite direction: WhitespaceDeclaration numbers precedence with the principal at 0
        // and LOWER winning (as xsl:output does), where XsltTemplate has HIGHER winning. Shifting
        // what the package already holds — its own declarations at 0, and anything it imported or
        // itself used at 1, 2, … — keeps those distinctions when they arrive here, so a package
        // used by a package sits below one used directly.
        //
        // #141 stamped every used-package declaration with the absolute level 1 instead, which
        // flattened that structure: a nested package tied with a direct one, and the tie was then
        // broken by NameTest specificity, which §4.4 only consults WITHIN one precedence level
        // (#142).
        for (var i = 0; i < packageStylesheet.StripSpace.Count; i++)
            packageStylesheet.StripSpace[i] = packageStylesheet.StripSpace[i] with
            { ImportPrecedence = packageStylesheet.StripSpace[i].ImportPrecedence + 1 };
        for (var i = 0; i < packageStylesheet.PreserveSpace.Count; i++)
            packageStylesheet.PreserveSpace[i] = packageStylesheet.PreserveSpace[i] with
            { ImportPrecedence = packageStylesheet.PreserveSpace[i].ImportPrecedence + 1 };

        // First pass: apply overrides and collect overridden component names
        var overriddenTemplateNames = new HashSet<QName>();
        var overriddenFunctionKeys = new HashSet<(QName, int)>();
        // Symbolic names resolved by xsl:override in THIS use-package. A component whose symbol
        // is overridden here is the XTSE3050 exception ("unless one overrides the other") and is
        // excluded from cross-package conflict accounting below.
        var overriddenSymbols = new HashSet<(string, QName, int)>();
        foreach (var child in element.Elements())
        {
            if (child.Name == XsltNs + "override")
            {
                // Collect names of overridden components for XTSE3051 checking
                foreach (var overChild in child.Elements())
                {
                    if (overChild.Name.Namespace != XsltNs) continue;
                    var overName = overChild.Attribute("name")?.Value;
                    if (overName == null) continue;
                    _nsContext = overChild;
                    var overQName = ParseQName(overName, overChild);
                    _nsContext = null;
                    switch (overChild.Name.LocalName)
                    {
                        case "template":
                            overriddenTemplateNames.Add(overQName);
                            AddOverridingSymbol(overriddenSymbols, ("T", overQName, 0));
                            break;
                        case "function":
                            var arity = overChild.Elements(XsltNs + "param").Count();
                            overriddenFunctionKeys.Add((overQName, arity));
                            AddOverridingSymbol(overriddenSymbols, ("F", overQName, arity));
                            break;
                        case "variable":
                        case "param":
                            AddOverridingSymbol(overriddenSymbols, ("V", overQName, 0));
                            break;
                        case "attribute-set":
                            AddOverridingSymbol(overriddenSymbols, ("A", overQName, 0));
                            break;
                        case "mode":
                            AddOverridingSymbol(overriddenSymbols, ("M", overQName, 0));
                            break;
                    }
                }
                ApplyOverrides(child, packageStylesheet, stylesheet);
            }
        }

        // Second pass: validate accept declarations (after overrides, for XTSE3051 checking),
        // then apply visibility changes with name-specificity resolution across ALL accepts:
        // an explicit QName is more specific than a partial wildcard (prefix:* / *:local /
        // Q{uri}*), which is more specific than "*"; ties are broken by document order.
        // Capture which attribute-sets the used package PROVIDES at its boundary (exposed
        // public/final, or abstract) before xsl:accept lowers their effective visibility.
        // A set the using package accepts as "private" is still provided (usable), whereas a
        // set declared private in the used package is not provided and must not leak
        // (override-as-005 vs accept-002).
        foreach (var (_, attrSet) in packageStylesheet.AttributeSets)
            attrSet.ProvidedByPackage =
                attrSet.Visibility is Visibility.Public or Visibility.Final or Visibility.Abstract;

        // Same capture for global variables: whether the used package exposes the variable
        // across its boundary (explicit public/final/abstract — or exposed as such via
        // xsl:expose, which pre-sets ProvidedByPackage). Done BEFORE xsl:accept so a later
        // accept lowering to private keeps a provided variable usable, while a genuinely
        // private variable (private, or the package default) stays invisible to other packages
        // (use-package-006/007). The parser's public default (a workaround so plain
        // xsl:import/xsl:include modules stay mutually visible) leaves VisibilityAttr null, so
        // it is correctly treated as NOT provided. OR with any flag set by xsl:expose.
        foreach (var variable in packageStylesheet.Variables)
            variable.ProvidedByPackage |= XsltStylesheet.VisibleAcrossPackageBoundary(variable.VisibilityAttr);

        // Capture boundary exposure BEFORE xsl:accept runs — an accept clones the component and
        // drops VisibilityAttr, so the used package's own public/final exposure must be
        // snapshotted here. Used below (with the post-accept visibility) to decide which
        // components this use-package contributes for XTSE3050. Only components the used package
        // genuinely exposes as public/final become components of the using package; a private
        // component (including a private xsl:override) stays internal to the used package and
        // never conflicts (use-package-175/176 diamond). For templates/functions/modes an
        // explicit or expose-set VisibilityAttr of public/final is the signal (the parser's
        // public-by-default workaround leaves VisibilityAttr null, so it is correctly excluded).
        // For variables/attribute-sets, whose exposure clones drop VisibilityAttr, the signal is
        // ProvidedByPackage together with a pre-accept effective visibility of public/final —
        // ProvidedByPackage alone is set even for a private override, so it is not sufficient.
        // Only a component DECLARED (or overridden) in the immediately-used package itself is a
        // component this use-package contributes. A component merged into it from a deeper
        // use-package is stamped with that deeper package (PackageStylesheet) and only flows
        // through transitively as an effectively-private inherited component — it must not be
        // treated as re-exposed here, or two sibling packages that each inherit the same public
        // global from a shared lower package would falsely conflict (use-package-176 different
        // versions). A package's own declarations are unstamped (null) at this point; the merge
        // that stamps them runs after this capture.
        bool DeclaredHere(XsltStylesheet? owner) => owner == null || ReferenceEquals(owner, packageStylesheet);
        var boundaryExposedTemplates = new HashSet<QName>();
        foreach (var (tname, t) in packageStylesheet.NamedTemplates)
            if (t.VisibilityAttr is "public" or "final" && DeclaredHere(t.PackageStylesheet))
                boundaryExposedTemplates.Add(tname);
        var boundaryExposedModes = new HashSet<QName>();
        foreach (var (mname, m) in packageStylesheet.Modes)
            if (m.VisibilityAttr is "public" or "final") boundaryExposedModes.Add(mname);
        var boundaryExposedFunctions = new HashSet<(QName, int)>();
        foreach (var (fkey2, f) in packageStylesheet.Functions)
            if (f.VisibilityAttr is "public" or "final" && DeclaredHere(f.PackageStylesheet))
                boundaryExposedFunctions.Add((fkey2.Name, fkey2.Arity));
        var boundaryExposedVariables = new HashSet<QName>();
        foreach (var variable in packageStylesheet.Variables)
            if (variable.ProvidedByPackage && variable.Visibility is Visibility.Public or Visibility.Final
                && DeclaredHere(variable.PackageStylesheet))
                boundaryExposedVariables.Add(variable.Name);
        var boundaryExposedAttrSets = new HashSet<QName>();
        foreach (var (aname, a) in packageStylesheet.AttributeSets)
            if (a.ProvidedByPackage && a.Visibility is Visibility.Public or Visibility.Final
                && DeclaredHere(a.PackageStylesheet))
                boundaryExposedAttrSets.Add(aname);

        // The visibility of each component in the used package, which xsl:accept and the
        // default of §3.5.3.2 turn into its visibility here (xslt#544).
        var inUsedPackage = VisibilitiesInUsedPackage(packageStylesheet);
        var acceptElements = new List<XElement>();
        foreach (var child in element.Elements())
        {
            if (child.Name == XsltNs + "accept")
            {
                ValidateAccept(child, packageStylesheet, overriddenTemplateNames, overriddenFunctionKeys);
                acceptElements.Add(child);
            }
        }
        // xsl:accept rewrites each component's visibility, so record what the used package
        // DECLARED abstract first. A component accepted as hidden is still abstract — it has no
        // implementation — and calling it is XTDE3052, not "not found" (accept-901/905, 041b/c).
        foreach (var (templateName, packageTemplate) in packageStylesheet.NamedTemplates)
        {
            if (packageTemplate.Visibility is Visibility.Abstract)
                packageStylesheet.AbstractTemplateNames.Add(templateName);
        }
        foreach (var (functionKey, packageFunction) in packageStylesheet.Functions)
        {
            if (packageFunction.Visibility is Visibility.Abstract)
                packageStylesheet.AbstractFunctionKeys.Add(functionKey);
        }
        if (acceptElements.Count > 0)
            ApplyAcceptVisibilities(acceptElements, packageStylesheet, overriddenSymbols, inUsedPackage);
        RecordVisibilitiesInUsingPackage(packageStylesheet, inUsedPackage, stylesheet, overriddenSymbols);
        // Accepting a component AS abstract makes the using package abstract in turn, so it
        // cannot be executed: XTSE3080 (accept-904/908/912/914). Accepting the same component as
        // hidden does not — it stays executable, and calling the component is XTDE3052
        // (accept-901/905). What the used package happens to declare abstract is not the test:
        // a package is free to use one whose internals are abstract, as long as it does not
        // accept them as abstract itself.
        if (acceptElements.Any(a => a.Attribute("visibility")?.Value.Trim() == "abstract"))
            stylesheet.HasAcceptedAbstractComponent = true;

        // XTSE3050 (cross-package): each xsl:use-package is a distinct instance of the used
        // package, so a component it contributes as a visible (accepted, not hidden) component
        // of the using package clashes with a same-kind-same-name component contributed by any
        // OTHER use-package on this package. This covers two independent used packages exposing
        // the same unnamespaced symbol (accept-020) and the diamond where the same package is
        // reached via xsl:include + another use-package (package-022err). A symbol resolved by
        // xsl:override here is the spec exception and is excluded. "Contributed" means the
        // component is exposed at the used package's boundary (public/final — or exposed as such
        // via xsl:expose, captured for variables/attribute-sets by ProvidedByPackage) and was
        // not lowered to hidden by an xsl:accept in this use-package.
        RecordAcceptedComponent(stylesheet, overriddenSymbols, element,
            "T", packageStylesheet.NamedTemplates.Select(t =>
                (t.Key, IsBoundaryExposed: boundaryExposedTemplates.Contains(t.Key),
                 t.Value.Visibility, 0)));
        RecordAcceptedComponent(stylesheet, overriddenSymbols, element,
            "V", packageStylesheet.Variables.Select(v =>
                (v.Name, IsBoundaryExposed: boundaryExposedVariables.Contains(v.Name), v.Visibility, 0)));
        RecordAcceptedComponent(stylesheet, overriddenSymbols, element,
            "A", packageStylesheet.AttributeSets.Select(a =>
                (a.Key, IsBoundaryExposed: boundaryExposedAttrSets.Contains(a.Key), a.Value.Visibility, 0)));
        RecordAcceptedComponent(stylesheet, overriddenSymbols, element,
            "M", packageStylesheet.Modes.Select(m =>
                (m.Key, IsBoundaryExposed: boundaryExposedModes.Contains(m.Key),
                 m.Value.Visibility, 0)));
        RecordAcceptedComponent(stylesheet, overriddenSymbols, element,
            "F", packageStylesheet.Functions.Select(f =>
                (f.Key.Name, IsBoundaryExposed: boundaryExposedFunctions.Contains((f.Key.Name, f.Key.Arity)),
                 f.Value.Visibility, f.Key.Arity)));

        // Record the symbolic names of public/final components exposed by this used package.
        // A component of the same symbolic kind+name declared in the using package outside
        // xsl:override is a static error (XTSE3050): override-v-012 (variable), override-f-023
        // (function), override-m-017 (mode). Overriding declarations live inside xsl:override
        // and are therefore never added to LocalComponentSymbols, so they never collide here.
        // Only components with an EXPLICIT visibility of public or final are exposed:
        // package top-level components default to private (the parser's public default is a
        // workaround for non-package modules, so it must not be treated as "exposed" here).
        static bool ExplicitlyExposed(string? visAttr) => visAttr is "public" or "final";
        foreach (var ((name, arity), func) in packageStylesheet.Functions)
        {
            if (ExplicitlyExposed(func.VisibilityAttr))
                stylesheet.UsedComponentSymbols.Add((Kind: "F", Name: name, Arity: arity));
        }
        foreach (var variable in packageStylesheet.Variables)
        {
            if (ExplicitlyExposed(variable.VisibilityAttr))
                stylesheet.UsedComponentSymbols.Add((Kind: "V", Name: variable.Name, Arity: 0));
        }
        foreach (var (modeKey, mode) in packageStylesheet.Modes)
        {
            if (ExplicitlyExposed(mode.VisibilityAttr))
                stylesheet.UsedComponentSymbols.Add((Kind: "M", Name: modeKey, Arity: 0));
        }
        // Named templates too (override-t-008/-009): redeclaring a used package's public
        // template outside xsl:override is XTSE3050 like any other component, and was silently
        // taken as the using package's own template. Exposure is the EFFECTIVE one: at the used
        // package's boundary (xsl:expose applied) and after this use-package's xsl:accept. A
        // template's VisibilityAttr is not it — xsl:expose rewrites it, so an explicitly private
        // template under expose names="*" read as public (accept-001).
        foreach (var (templateName, usedTemplate) in packageStylesheet.NamedTemplates)
        {
            if (boundaryExposedTemplates.Contains(templateName)
                && usedTemplate.Visibility is Ast.Visibility.Public or Ast.Visibility.Final)
                stylesheet.UsedComponentSymbols.Add((Kind: "T", Name: templateName, Arity: 0));
        }

        // Merge visible (public/final) components into the consuming stylesheet at lower precedence
        var beforeMerge = new HashSet<QName>(stylesheet.NamedTemplates.Keys);
        MergePackageComponents(stylesheet, packageStylesheet);
        // Track which template names were added by this package merge
        foreach (var name in stylesheet.NamedTemplates.Keys)
        {
            if (!beforeMerge.Contains(name))
                _packageMergedTemplateNames.Add(name);
        }
    }


    /// <summary>
    /// Resolves a package file path from the catalog using version matching, selecting
    /// among all matching versions according to <see cref="VersionResolution"/>.
    /// </summary>
    private string ResolvePackageVersion(
        List<(string? Version, string FilePath)> entries,
        string? requestedVersion,
        string packageName,
        SourceLocation? location)
    {
        if (entries.Count == 0)
            throw new XsltException($"XTSE3000: Package '{packageName}' has no available versions", location);

        var selected = SelectMatchingPackage(entries, requestedVersion, VersionResolution);
        if (selected != null)
            return selected;

        throw new XsltException($"XTSE3000: No matching version for package '{packageName}' " +
            $"(requested '{requestedVersion}')", location);
    }


    /// <summary>
    /// Applies xsl:override children to a package stylesheet — replaces matching
    /// components and stores originals for xsl:original resolution.
    /// </summary>
    private void ApplyOverrides(XElement overrideElement, XsltStylesheet packageStylesheet, XsltStylesheet stylesheet)
    {
        // Track overridden components for XTSE0770 duplicate detection
        var overriddenTemplates = new HashSet<QName>();
        var overriddenFunctions = new HashSet<(QName, int)>();
        var overriddenVariables = new HashSet<QName>();

        // xsl:override may have default-mode attribute — set it for template parsing
        var savedDefaultMode = _currentDefaultMode;
        var overrideDefaultMode = overrideElement.Attribute("default-mode")?.Value;
        if (overrideDefaultMode != null && overrideDefaultMode != "#unnamed")
        {
            _nsContext = overrideElement;
            _currentDefaultMode = ParseQName(overrideDefaultMode, overrideElement);
            _nsContext = null;
        }

        // XTSE0010: The only permitted children of xsl:override are the overridable
        // component declarations xsl:template, xsl:function, xsl:variable, xsl:param and
        // xsl:attribute-set. A non-whitespace text node child is not allowed (override-f-005).
        foreach (var node in overrideElement.Nodes())
        {
            if (node is XText text && !string.IsNullOrWhiteSpace(text.Value))
                throw new XsltException(
                    "XTSE0010: A text node is not permitted as a child of xsl:override",
                    GetSourceLocation(overrideElement));
        }

        foreach (var child in overrideElement.Elements())
        {
            // A literal result element (or any non-XSLT element) is not a permitted child
            // of xsl:override (override-f-006).
            if (child.Name.Namespace != XsltNs)
                throw new XsltException(
                    $"XTSE0010: Element '{child.Name.LocalName}' is not permitted as a child of xsl:override",
                    GetSourceLocation(child));
            _nsContext = child;

            switch (child.Name.LocalName)
            {
                case "mode":
                case "output":
                case "decimal-format":
                case "namespace-alias":
                case "character-map":
                case "import":
                case "include":
                case "key":
                case "accumulator":
                case "use-package":
                case "override":
                case "expose":
                    throw new XsltException(
                        $"XTSE0010: xsl:{child.Name.LocalName} is not permitted as a child of xsl:override",
                        GetSourceLocation(child));
                case "template":
                {
                    var overrideTemplate = ParseTemplate(child);
                    overrideTemplate.DeclaredInOverride = true;
                    if (overrideTemplate.Name is { } templateName)
                    {
                        // XTSE0770: Duplicate override of same component
                        if (!overriddenTemplates.Add(templateName))
                            throw new XsltException(
                                $"XTSE0770: Duplicate override of template '{templateName.LocalName}'",
                                GetSourceLocation(child));
                        // Named template override — must match an existing component: one of
                        // the package, or an abstract one it took from a package it uses.
                        var original = packageStylesheet.NamedTemplates.GetValueOrDefault(templateName);
                        if (original is null
                            && packageStylesheet.AbstractTemplates.TryGetValue(templateName, out var inherited))
                        {
                            original = inherited;
                            packageStylesheet.AbstractTemplateNames.Remove(templateName);
                        }
                        if (original is not null)
                        {
                            // XTSE3060: Can only override public or abstract components. In an
                            // xsl:package a template with no visibility attribute is private (§3.5);
                            // it reads as public, the default elsewhere (W3C override-t-010).
                            if (original.Visibility is Visibility.Private or Visibility.Final
                                || (original.VisibilityAttr is null && packageStylesheet.IsPackage))
                                throw new XsltException(
                                    $"XTSE3060: Cannot override template '{templateName.LocalName}' which has visibility '{(original.VisibilityAttr is null ? "PRIVATE" : original.Visibility.ToString().ToUpperInvariant())}'",
                                    GetSourceLocation(child));
                            // XTSE3070: Override signature must be compatible with original
                            ValidateOverrideSignature(overrideTemplate, original, templateName, child);
                            overrideTemplate.OriginalTemplate = original;
                            packageStylesheet.NamedTemplates[templateName] = overrideTemplate;
                        }
                        else
                        {
                            throw new XsltException(
                                $"XTSE3058: Override template '{templateName.LocalName}' does not match any component in the used package",
                                GetSourceLocation(child));
                        }
                    }
                    if (overrideTemplate.Match != null)
                    {
                        // XTSE3440: Template rules in xsl:override must not use #all, #unnamed,
                        // or #default (when default mode is unnamed)
                        foreach (var mode in overrideTemplate.Modes)
                        {
                            if (mode.LocalName is "#all" or "#unnamed" or "#default"
                                || mode.Equals(new QName(NamespaceId.None, "")))
                            {
                                throw new XsltException(
                                    $"XTSE3440: Template rule in xsl:override must not use mode '{mode.LocalName}'",
                                    GetSourceLocation(child));
                            }
                        }
                        if (overrideTemplate.Modes.Count == 0)
                        {
                            // No explicit mode = default mode. Check if the xsl:override element
                            // has a default-mode attribute — if so, templates inherit that mode.
                            var overrideDefMode = overrideElement.Attribute("default-mode")?.Value;
                            if (overrideDefMode == null || overrideDefMode == "#unnamed")
                            {
                                throw new XsltException(
                                    "XTSE3440: Template rule in xsl:override must specify an explicit mode",
                                    GetSourceLocation(child));
                            }
                        }
                        // XTSE3060: Check that the mode used is overridable (not final/private)
                        foreach (var mode in overrideTemplate.Modes)
                        {
                            if (packageStylesheet.Modes.TryGetValue(mode, out var modeDecl))
                            {
                                if (modeDecl.Visibility is Visibility.Final)
                                    throw new XsltException(
                                        $"XTSE3060: Cannot override template rule in mode '{mode.LocalName}' which has visibility 'final'",
                                        GetSourceLocation(child));
                                if (modeDecl.Visibility is Visibility.Private)
                                    throw new XsltException(
                                        $"XTSE3060: Cannot override template rule in mode '{mode.LocalName}' which has visibility 'private'",
                                        GetSourceLocation(child));
                            }
                        }

                        // XTSE3460: apply-imports is not allowed in override template rules
                        if (ContainsApplyImports(overrideTemplate.Body))
                            throw new XsltException(
                                "XTSE3460: xsl:apply-imports is not allowed in a template rule within xsl:override",
                                GetSourceLocation(child));

                        // Template rule override — replace matching templates by mode+match
                        var replaced = false;
                        for (var i = 0; i < packageStylesheet.Templates.Count; i++)
                        {
                            var pkgTemplate = packageStylesheet.Templates[i];
                            if (pkgTemplate.Name != null && overrideTemplate.Name != null
                                && pkgTemplate.Name.Equals(overrideTemplate.Name))
                            {
                                overrideTemplate.OriginalTemplate = pkgTemplate;
                                packageStylesheet.Templates[i] = overrideTemplate;
                                replaced = true;
                                break;
                            }
                        }
                        if (!replaced)
                            packageStylesheet.Templates.Add(overrideTemplate);
                    }
                    break;
                }
                case "function":
                {
                    var overrideFunc = ParseFunction(child);
                    overrideFunc.DeclaredInOverride = true;
                    var key = (overrideFunc.Name, overrideFunc.Parameters.Count);
                    // XTSE0770: Duplicate override
                    if (!overriddenFunctions.Add(key))
                        throw new XsltException(
                            $"XTSE0770: Duplicate override of function '{overrideFunc.Name.LocalName}#{overrideFunc.Parameters.Count}'",
                            GetSourceLocation(child));
                    var original = packageStylesheet.Functions.GetValueOrDefault(key);
                    if (original is null && packageStylesheet.AbstractFunctions.TryGetValue(key, out var inheritedFunction))
                    {
                        original = inheritedFunction;
                        packageStylesheet.AbstractFunctionKeys.Remove(key);
                    }
                    if (original is not null)
                    {
                        // XTSE3060: Can only override public or abstract components; in an
                        // xsl:package an unstated visibility is private (§3.5).
                        var unstatedInPackage = !original.VisibilityStated && packageStylesheet.IsPackage;
                        if (original.Visibility is Visibility.Private or Visibility.Final || unstatedInPackage)
                            throw new XsltException(
                                $"XTSE3060: Cannot override function '{overrideFunc.Name.LocalName}' which has visibility '{(unstatedInPackage ? "PRIVATE" : original.Visibility.ToString().ToUpperInvariant())}'",
                                GetSourceLocation(child));
                        // XTSE3070: Override signature must be compatible
                        ValidateOverrideFunctionSignature(overrideFunc, original, child);
                        overrideFunc.OriginalFunction = original;
                        packageStylesheet.Functions[key] = overrideFunc;
                    }
                    else
                    {
                        throw new XsltException(
                            $"XTSE3058: Override function '{overrideFunc.Name.LocalName}' does not match any component in the used package",
                            GetSourceLocation(child));
                    }
                    break;
                }
                case "variable":
                {
                    var overrideVar = ParseVariable(child);
                    // Replace matching variable, capturing the original for xsl:original resolution
                    var replaced = false;
                    for (var i = 0; i < packageStylesheet.Variables.Count; i++)
                    {
                        if (packageStylesheet.Variables[i].Name.Equals(overrideVar.Name))
                        {
                            // XTSE3060: Can only override public or abstract components, as for
                            // templates and functions; a final variable was overridden (W3C accept-007).
                            if (packageStylesheet.Variables[i].Visibility is Visibility.Private or Visibility.Final)
                                throw new XsltException(
                                    $"XTSE3060: Cannot override variable '{overrideVar.Name.LocalName}' which has visibility '{packageStylesheet.Variables[i].Visibility.ToString().ToUpperInvariant()}'",
                                    GetSourceLocation(child));
                            RequireSameDeclaredType(overrideVar.As, packageStylesheet.Variables[i].As, overrideVar.Name, child, stylesheet, packageStylesheet);
                            overrideVar.OriginalVariable = packageStylesheet.Variables[i];
                            // An overriding variable targets a provided component of the used
                            // package, so it is itself visible across the boundary (accept-040/046).
                            overrideVar.ProvidedByPackage = true;
                            packageStylesheet.Variables[i] = overrideVar;
                            replaced = true;
                            break;
                        }
                    }
                    // A variable may override a parameter (XSLT 3.0 §3.5.3.4: both are
                    // variable components).
                    var paramIndex = replaced ? -1 : packageStylesheet.Parameters.FindIndex(p => p.Name.Equals(overrideVar.Name));
                    if (paramIndex >= 0)
                    {
                        RequireSameDeclaredType(overrideVar.As, packageStylesheet.Parameters[paramIndex].As, overrideVar.Name, child, stylesheet, packageStylesheet);
                        packageStylesheet.Parameters.RemoveAt(paramIndex);
                        overrideVar.ProvidedByPackage = true;
                        packageStylesheet.Variables.Add(overrideVar);
                    }
                    break;
                }
                case "param":
                {
                    var overrideParam = ParseParam(child, isGlobal: true);
                    // Replace matching parameter
                    var replaced = false;
                    for (var i = 0; i < packageStylesheet.Parameters.Count; i++)
                    {
                        if (packageStylesheet.Parameters[i].Name.Equals(overrideParam.Name))
                        {
                            RequireSameDeclaredType(overrideParam.As, packageStylesheet.Parameters[i].As, overrideParam.Name, child, stylesheet, packageStylesheet);
                            packageStylesheet.Parameters[i] = overrideParam;
                            replaced = true;
                            break;
                        }
                    }
                    // A parameter may override a variable: the overriding package's caller
                    // then supplies its value (W3C override-v-008/009). It was not found among
                    // the parameters and dropped, so the variable's own value stayed.
                    var variableIndex = replaced ? -1 : packageStylesheet.Variables.FindIndex(v => v.Name.Equals(overrideParam.Name));
                    if (variableIndex >= 0)
                    {
                        RequireSameDeclaredType(overrideParam.As, packageStylesheet.Variables[variableIndex].As, overrideParam.Name, child, stylesheet, packageStylesheet);
                        packageStylesheet.Variables.RemoveAt(variableIndex);
                        packageStylesheet.Parameters.Add(overrideParam);
                    }
                    break;
                }
                case "attribute-set":
                {
                    var overrideAttrSet = ParseAttributeSet(child);
                    // Capture the original for use-attribute-sets="xsl:original" resolution
                    if (packageStylesheet.AttributeSets.TryGetValue(overrideAttrSet.Name, out var origAttrSet))
                    {
                        // XTSE3060: Can only override public or abstract components — a private
                        // or final attribute-set from the used package is not overridable
                        // (override-as-004).
                        if (origAttrSet.Visibility is Visibility.Private or Visibility.Final)
                            throw new XsltException(
                                $"XTSE3060: Cannot override attribute-set '{overrideAttrSet.Name.LocalName}' which has visibility '{origAttrSet.Visibility.ToString().ToUpperInvariant()}'",
                                GetSourceLocation(child));
                        overrideAttrSet.OriginalAttributeSet = origAttrSet;
                    }
                    packageStylesheet.AttributeSets[overrideAttrSet.Name] = overrideAttrSet;
                    break;
                }
                default:
                    // XTSE0010: any other XSLT element is not a permitted child of xsl:override.
                    throw new XsltException(
                        $"XTSE0010: xsl:{child.Name.LocalName} is not permitted as a child of xsl:override",
                        GetSourceLocation(child));
            }
            _nsContext = null;
        }

        // Restore default mode
        _currentDefaultMode = savedDefaultMode;
    }


    /// <summary>
    /// XTSE3070: an overriding variable or parameter declares the same type as the component it
    /// overrides (XSLT 3.0 §3.5.3.4); no as= is item()*. A different type was accepted (W3C
    /// override-v-006/007). Two types are identical when each is a subtype of the other
    /// (§3.5.3.3): two plain union types are, when they have the same member types, whatever
    /// their names and the order of the members (W3C override-v-005). Each is looked up in the
    /// schemas of the package that declares it. When the member types of a side are not known
    /// because a schema location was not read, the message says which location and why.
    /// </summary>
    private void RequireSameDeclaredType(XdmSequenceType? overriding, XdmSequenceType? original, QName name, XElement element,
        XsltStylesheet overridingPackage, XsltStylesheet originalPackage)
    {
        if (TypeKey(overriding) == TypeKey(original))
            return;
        var unknown = "";
        if (overriding is not null && original is not null && overriding.Occurrence == original.Occurrence)
        {
            var overridingNotRead = new List<string>();
            var overridingMembers = UnionMemberTypes(overriding, overridingPackage, overridingNotRead);
            if (overridingMembers is null)
                unknown = NotKnown(overriding, overridingNotRead);
            else
            {
                var originalNotRead = new List<string>();
                var originalMembers = UnionMemberTypes(original, originalPackage, originalNotRead);
                if (originalMembers is not null && overridingMembers.SetEquals(originalMembers))
                    return;
                if (originalMembers is null)
                    unknown = NotKnown(original, originalNotRead);
            }
        }
        throw new XsltException(
            $"XTSE3070: The overriding declaration of ${name.LocalName} has a different type ({TypeKey(overriding)}) from the overridden one ({TypeKey(original)}){unknown}",
            GetSourceLocation(element));

        static string NotKnown(XdmSequenceType type, List<string> notRead) => notRead.Count == 0
            ? ""
            : $"; the member types of Q{{{type.SchemaTypeNamespace}}}{type.SchemaTypeLocalName} are not known: {string.Join("; ", notRead)}";

        static string TypeKey(XdmSequenceType? type) => type is null || type is { ItemType: ItemType.Item, Occurrence: Occurrence.ZeroOrMore }
            ? "item()*"
            : string.Join('|', type.ItemType, type.Occurrence, type.LocalTypeName, type.DerivedIntegerType,
                type.SchemaTypeNamespace, type.SchemaTypeLocalName, type.ElementName, type.ElementNamespace,
                type.AttributeName, type.AttributeNamespace, type.TypeAnnotation, type.SchemaElementName,
                type.SchemaElementNamespace, type.SchemaAttributeName, type.SchemaAttributeNamespace, type.DocumentElementName);
    }

    /// <summary>
    /// Validates that an overriding template's signature is compatible with the original (XTSE3070).
    /// </summary>
    private static void ValidateOverrideSignature(
        Ast.XsltTemplate overrideTemplate, Ast.XsltTemplate original,
        QName templateName, XElement element)
    {
        var location = GetSourceLocation(element);

        // Return type must match
        if (overrideTemplate.As != null && original.As != null
            && overrideTemplate.As.ItemType != original.As.ItemType)
            throw new XsltException(
                $"XTSE3070: Override template '{templateName.LocalName}' has incompatible return type",
                location);

        // Parameter types must be compatible
        foreach (var overParam in overrideTemplate.Parameters)
        {
            var origParam = original.Parameters.FirstOrDefault(p => p.Name.Equals(overParam.Name));
            if (origParam != null && overParam.As != null && origParam.As != null)
            {
                if (overParam.As.ItemType != origParam.As.ItemType)
                    throw new XsltException(
                        $"XTSE3070: Override template '{templateName.LocalName}' parameter '{overParam.Name.LocalName}' " +
                        $"has incompatible type (override: {overParam.As.ItemType}, original: {origParam.As.ItemType})",
                        location);
            }
            // Check tunnel mismatch
            if (origParam != null && overParam.Tunnel != origParam.Tunnel)
                throw new XsltException(
                    $"XTSE3070: Override template '{templateName.LocalName}' parameter '{overParam.Name.LocalName}' " +
                    $"tunnel attribute does not match original",
                    location);
        }

        // Context-item type must be compatible — adding a type constraint where original has none is incompatible
        if (overrideTemplate.ContextItemAs != null && original.ContextItemAs == null)
            throw new XsltException(
                $"XTSE3070: Override template '{templateName.LocalName}' adds a context-item type constraint not present in original",
                location);
        if (overrideTemplate.ContextItemAs != null && original.ContextItemAs != null
            && overrideTemplate.ContextItemAs.ItemType != original.ContextItemAs.ItemType)
            throw new XsltException(
                $"XTSE3070: Override template '{templateName.LocalName}' has incompatible context-item type",
                location);

        // Context-item use must be compatible — changing use is incompatible
        // (except both Optional which is the default)
        if (overrideTemplate.ContextItemUse != original.ContextItemUse)
            throw new XsltException(
                $"XTSE3070: Override template '{templateName.LocalName}' has incompatible context-item use",
                location);
    }


    /// <summary>
    /// Validates that an overriding function's signature is compatible with the original (XTSE3070).
    /// </summary>
    private static void ValidateOverrideFunctionSignature(
        Ast.XsltFunction overrideFunc, Ast.XsltFunction original, XElement element)
    {
        var location = GetSourceLocation(element);

        // Return type must match
        if (overrideFunc.As != null && original.As != null
            && overrideFunc.As.ItemType != original.As.ItemType)
            throw new XsltException(
                $"XTSE3070: Override function '{overrideFunc.Name.LocalName}' has incompatible return type",
                location);

        // Parameter types must be compatible
        for (var i = 0; i < overrideFunc.Parameters.Count && i < original.Parameters.Count; i++)
        {
            var overParam = overrideFunc.Parameters[i];
            var origParam = original.Parameters[i];
            if (overParam.As != null && origParam.As != null
                && overParam.As.ItemType != origParam.As.ItemType)
                throw new XsltException(
                    $"XTSE3070: Override function '{overrideFunc.Name.LocalName}' parameter '{overParam.Name.LocalName}' " +
                    $"has incompatible type",
                    location);
        }

        // new-each-time (determinism) must be compatible
        var overNewEach = overrideFunc.NewEachTime ?? "yes";
        var origNewEach = original.NewEachTime ?? "yes";
        if (overNewEach != origNewEach)
            throw new XsltException(
                $"XTSE3070: Override function '{overrideFunc.Name.LocalName}' has incompatible determinism " +
                $"(new-each-time: override='{overNewEach}', original='{origNewEach}')",
                location);
    }


    /// <summary>
    /// Validates a single xsl:accept declaration: named components exist (XTSE3030), the
    /// visibility change is compatible (XTSE3040), and no accepted name is also overridden
    /// (XTSE3051). Visibility application is done separately, with cross-declaration
    /// name-specificity resolution, in <see cref="ApplyAcceptVisibilities"/>.
    /// </summary>
    private static void ValidateAccept(XElement acceptElement, XsltStylesheet packageStylesheet,
        HashSet<QName>? overriddenTemplateNames = null, HashSet<(QName, int)>? overriddenFunctionKeys = null)
    {
        var component = acceptElement.Attribute("component")?.Value;
        var names = acceptElement.Attribute("names")?.Value;
        var visibilityStr = acceptElement.Attribute("visibility")?.Value;
        var location = GetSourceLocation(acceptElement);
        // §3.5.3.2: component, names and visibility are all required (XTSE0010).
        if (component is null || names is null || visibilityStr is null)
        {
            var missing = component is null ? "component" : names is null ? "names" : "visibility";
            throw new XsltException($"XTSE0010: xsl:accept must have a {missing} attribute", location);
        }

        var visibility = ParseVisibility(visibilityStr);

        foreach (var token in names.Split(WhitespaceSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            // XTSE3032: xsl:accept component="*" may only be combined with a wildcard name.
            if (component == "*" && !IsAcceptWildcard(token))
                throw new XsltException(
                    $"XTSE3032: xsl:accept with component=\"*\" must use a wildcard name, not '{token}'",
                    location);

            // Wildcards (in any of the *, prefix:*, *:local, Q{uri}* forms) always match — skip validation
            if (IsAcceptWildcard(token)) continue;

            // XTSE3051: accept must not name a component also in xsl:override
            switch (component)
            {
                case "template":
                {
                    var qname = ResolveAcceptTokenQName(token, acceptElement);
                    if (overriddenTemplateNames != null && overriddenTemplateNames.Contains(qname))
                        throw new XsltException(
                            $"XTSE3051: Component '{token}' in xsl:accept is also declared in xsl:override",
                            location);
                    // XTSE3030: must match an existing component
                    if (!packageStylesheet.NamedTemplates.TryGetValue(qname, out var tmpl))
                        throw new XsltException(
                            $"XTSE3030: xsl:accept names template '{token}' which does not exist in the used package",
                            location);
                    // XTSE3040: visibility change must be compatible
                    // Private → anything other than private/hidden is incompatible
                    // Final → public is incompatible (final can't become overridable)
                    // A template the used package took from a package it uses has the visibility
                    // it has there, private unless that package accepted it otherwise (xslt#544).
                    var templateVisibility = tmpl.PackageStylesheet is not null ? tmpl.VisibilityInUsingPackage ?? tmpl.Visibility : tmpl.Visibility;
                    if ((templateVisibility == Visibility.Private && visibility is not (Visibility.Private or Visibility.Hidden))
                        || (templateVisibility == Visibility.Final && visibility == Visibility.Public))
                        throw new XsltException(
                            $"XTSE3040: Cannot change visibility of {templateVisibility.ToString().ToUpperInvariant()} template '{token}' to {visibility.ToString().ToUpperInvariant()}",
                            location);
                    break;
                }
                case "function":
                {
                    // Parse function name and optional arity: "p:f1#0" → name="p:f1", arity=0
                    var funcToken = token;
                    var arity = -1;
                    var hashIdx = token.IndexOf('#', StringComparison.Ordinal);
                    // A name with no arity identifies no function (§3.5.3.1, as draft erratum
                    // XT30.E36 states it and the W3C suite follows: expose-926), so it matches no
                    // component of the used package: XTSE3030, the code §3.5.3.2 gives for
                    // xsl:accept. Saxon-HE 12.10 reports XTSE3020 here, the xsl:expose code.
                    if (hashIdx < 0)
                        throw new XsltException(
                            $"XTSE3030: xsl:accept component=\"function\" names '{token}' without an arity; a function is named with its arity, for example names=\"{token}#1\"",
                            location);
                    funcToken = token[..hashIdx];
                    _ = int.TryParse(token[(hashIdx + 1)..], out arity);
                    var funcName = ResolveAcceptTokenQName(funcToken, acceptElement);
                    // XTSE3051 for functions too (W3C accept-916: local:foo#0 accepted and overridden).
                    if (overriddenFunctionKeys != null
                        && overriddenFunctionKeys.Any(k => k.Item1.Equals(funcName) && k.Item2 == arity))
                        throw new XsltException(
                            $"XTSE3051: Component '{token}' in xsl:accept is also declared in xsl:override",
                            location);
                    // XTSE3030: must match an existing component, as for templates and variables (§3.5.3.2).
                    if (!packageStylesheet.Functions.Keys.Any(k => k.Name.Equals(funcName) && k.Arity == arity))
                        throw new XsltException(
                            $"XTSE3030: xsl:accept names function '{token}' which does not exist in the used package",
                            location);
                    foreach (var (fkey, func) in packageStylesheet.Functions)
                    {
                        if (fkey.Name.Equals(funcName) && fkey.Arity == arity)
                        {
                            var functionVisibility = func.PackageStylesheet is not null ? func.VisibilityInUsingPackage ?? func.Visibility : func.Visibility;
                            if ((functionVisibility == Visibility.Private && visibility is not (Visibility.Private or Visibility.Hidden))
                                || (functionVisibility == Visibility.Final && visibility == Visibility.Public))
                                throw new XsltException(
                                    $"XTSE3040: Cannot change visibility of {functionVisibility.ToString().ToUpperInvariant()} function '{token}' to {visibility.ToString().ToUpperInvariant()}",
                                    location);
                        }
                    }
                    break;
                }
                case "variable":
                {
                    var qname = ResolveAcceptTokenQName(token, acceptElement);
                    if (!packageStylesheet.Variables.Any(v => v.Name.Equals(qname)))
                        throw new XsltException(
                            $"XTSE3030: xsl:accept names variable '{token}' which does not exist in the used package",
                            location);
                    break;
                }
            }
        }
    }


    /// <summary>
    /// Applies xsl:accept visibility changes across all xsl:accept declarations of a single
    /// xsl:use-package, resolving conflicts by name specificity (XSLT 3.0 §3.5.2): an explicit
    /// QName is more specific than a partial wildcard (prefix:* / *:local / Q{uri}*), which is
    /// more specific than "*". Among equally-specific matches, the last in document order wins.
    /// </summary>
    /// <remarks>
    /// A component this xsl:use-package overrides is not accepted: the override is the using
    /// package's own, with its own visibility (§3.5.3.3; a name that matches it is XTSE3051, and a
    /// wildcard does not reach it). names="*" visibility="hidden" hid the override too, so a
    /// package used twice, overriding t in one use and u in the other, had neither (W3C
    /// override-t-014).
    /// </remarks>
    private static void ApplyAcceptVisibilities(List<XElement> acceptElements, XsltStylesheet package,
        HashSet<(string, QName, int)> overridden, Dictionary<object, Visibility> inUsedPackage)
    {
        // A component the used package took from a package it uses in turn is accepted against
        // its visibility in the used package (§3.5.3.2): private there unless that package
        // accepted it otherwise, so it cannot be accepted as public here (xslt#544). The used
        // package's own components keep the comparison they had.
        Visibility Used(object component, XsltStylesheet? owner, Visibility visibility)
            => owner is not null && inUsedPackage.TryGetValue(component, out var used) ? used : visibility;

        var rules = new List<AcceptRule>();
        var order = 0;
        foreach (var elem in acceptElements)
        {
            var component = elem.Attribute("component")?.Value;
            var names = elem.Attribute("names")?.Value;
            var visStr = elem.Attribute("visibility")?.Value;
            if (component != null && names != null && visStr != null)
            {
                var vis = ParseVisibility(visStr);
                foreach (var token in names.Split(WhitespaceSeparators, StringSplitOptions.RemoveEmptyEntries))
                    rules.Add(new AcceptRule(elem, component, token, vis, order));
            }
            order++;
        }

        foreach (var name in package.NamedTemplates.Keys.ToList())
            if (!overridden.Contains(("T", name, 0)) && TryResolveAcceptVisibility(rules, "template", name, Used(package.NamedTemplates[name], package.NamedTemplates[name].PackageStylesheet, package.NamedTemplates[name].Visibility), out var vis))
            {
                var accepted = CloneTemplateWithVisibility(package.NamedTemplates[name], vis);
                accepted.VisibilityFromAccept = true;
                package.NamedTemplates[name] = accepted;
            }

        foreach (var key in package.Functions.Keys.ToList())
            if (!overridden.Contains(("F", key.Name, key.Arity)) && TryResolveAcceptVisibility(rules, "function", key.Name, Used(package.Functions[key], package.Functions[key].PackageStylesheet, package.Functions[key].Visibility), out var vis, key.Arity))
            {
                var accepted = CloneFunctionWithVisibility(package.Functions[key], vis);
                accepted.VisibilityFromAccept = true;
                package.Functions[key] = accepted;
            }

        for (var i = 0; i < package.Variables.Count; i++)
            if (!overridden.Contains(("V", package.Variables[i].Name, 0)) && TryResolveAcceptVisibility(rules, "variable", package.Variables[i].Name, Used(package.Variables[i], package.Variables[i].PackageStylesheet, package.Variables[i].Visibility), out var vis))
                package.Variables[i] = CloneVariableWithVisibility(package.Variables[i], vis);

        foreach (var name in package.AttributeSets.Keys.ToList())
            if (!overridden.Contains(("A", name, 0)) && TryResolveAcceptVisibility(rules, "attribute-set", name, Used(package.AttributeSets[name], package.AttributeSets[name].PackageStylesheet, package.AttributeSets[name].Visibility), out var vis))
                package.AttributeSets[name] = CloneAttributeSetWithVisibility(package.AttributeSets[name], vis);

        foreach (var name in package.Modes.Keys.ToList())
            if (!overridden.Contains(("M", name, 0)) && TryResolveAcceptVisibility(rules, "mode", name, package.Modes[name].Visibility, out var vis))
            {
                var mode = package.Modes[name];
                package.Modes[name] = new Ast.XsltMode
                {
                    Name = mode.Name, Streamable = mode.Streamable,
                    OnNoMatch = mode.OnNoMatch, OnMultipleMatch = mode.OnMultipleMatch,
                    WarningOnNoMatch = mode.WarningOnNoMatch, WarningOnMultipleMatch = mode.WarningOnMultipleMatch,
                    StatedAttributes = mode.StatedAttributes,
                    UseAllAccumulators = mode.UseAllAccumulators,
                    UseAccumulatorNames = mode.UseAccumulatorNames,
                    Visibility = vis,
                    VisibilityAttr = VisibilityToAttr(vis),
                    TypedValueWarnings = mode.TypedValueWarnings, Typed = mode.Typed, TypedAttribute = mode.TypedAttribute,
                    UseAccumulatorsAttr = mode.UseAccumulatorsAttr,
                };
            }
    }


    private static bool IsAcceptWildcard(string token) => AcceptTokenSpecificity(token) < 3;


    private static int AcceptTokenSpecificity(string token)
    {
        if (token == "*") return 1;
        if (token.StartsWith("Q{", StringComparison.Ordinal) && token.EndsWith("}*", StringComparison.Ordinal)) return 2;
        if (token.EndsWith(":*", StringComparison.Ordinal)) return 2;
        if (token.StartsWith("*:", StringComparison.Ordinal)) return 2;
        return 3;
    }


    /// <summary>
    /// Resolves an explicit (non-wildcard) xsl:accept name token to a QName, honouring an
    /// optional prefix or Q{uri}local EQName form against the accept element's namespaces.
    /// </summary>
    private static QName ResolveAcceptTokenQName(string token, XElement element)
    {
        if (token.StartsWith("Q{", StringComparison.Ordinal))
        {
            var close = token.IndexOf('}', StringComparison.Ordinal);
            if (close > 0)
            {
                var uri = token[2..close];
                var local = token[(close + 1)..];
                var nsId = uri.Length == 0 ? NamespaceId.None : ResolveNamespaceUri(uri);
                return new QName(nsId, local);
            }
        }
        var colon = token.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0)
        {
            var prefix = token[..colon];
            var local = token[(colon + 1)..];
            var nsUri = element.GetNamespaceOfPrefix(prefix)?.NamespaceName;
            var nsId = nsUri != null ? ResolveNamespaceUri(nsUri) : NamespaceId.None;
            return new QName(nsId, local, prefix);
        }
        return new QName(NamespaceId.None, token);
    }


    /// <summary>
    /// Tests whether a component QName matches an xsl:accept name token, supporting the
    /// *, prefix:*, *:local, Q{uri}*, Q{uri}local, prefix:local and NCName forms.
    /// </summary>
    private static bool AcceptTokenMatches(QName name, string token, XElement element)
    {
        if (token == "*") return true;

        if (token.StartsWith("Q{", StringComparison.Ordinal))
        {
            var close = token.IndexOf('}', StringComparison.Ordinal);
            if (close < 0) return false;
            var uri = token[2..close];
            var local = token[(close + 1)..];
            var nsMatch = uri.Length == 0
                ? name.Namespace == NamespaceId.None
                : name.Namespace == ResolveNamespaceUri(uri);
            if (!nsMatch) return false;
            return local == "*" || name.LocalName == local;
        }

        if (token.EndsWith(":*", StringComparison.Ordinal))
        {
            var prefix = token[..^2];
            var nsUri = element.GetNamespaceOfPrefix(prefix)?.NamespaceName;
            if (nsUri != null)
                return name.Namespace == ResolveNamespaceUri(nsUri);
            return name.Prefix == prefix;
        }

        if (token.StartsWith("*:", StringComparison.Ordinal))
            return name.LocalName == token[2..];

        var colon = token.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0)
        {
            var prefix = token[..colon];
            var local = token[(colon + 1)..];
            var nsUri = element.GetNamespaceOfPrefix(prefix)?.NamespaceName;
            var nsId = nsUri != null ? ResolveNamespaceUri(nsUri) : NamespaceId.None;
            return name.Namespace == nsId && name.LocalName == local;
        }

        return name.Namespace == NamespaceId.None && name.LocalName == token;
    }


    /// <summary>
    /// Merges visible (public/final) components from a package into the consuming stylesheet.
    /// Uses the same TryAdd pattern as import merging — consuming stylesheet declarations take precedence.
    /// </summary>
    /// <summary>
    /// Applies xsl:expose declarations to change visibility of components within the package.
    /// Per XSLT 3.0 §3.6.3, expose changes the visibility of the package's own components
    /// based on component type and name pattern matching.
    /// </summary>
    /// <summary>
    /// Static checks on xsl:expose/@names (XSLT 3.0 §3.6.3.1): a prefix in a name or a prefixed
    /// wildcard must be in scope (XTSE0020, W3C expose-927), and when the component is a function
    /// a non-wildcard name must carry its arity, name#N (XTSE3020, erratum E36, expose-926).
    /// </summary>
    private static void ValidateExposeNames(XElement expose)
    {
        var names = expose.Attribute("names")?.Value;
        if (string.IsNullOrWhiteSpace(names))
            return;
        foreach (var token in names.Split(WhitespaceSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token == "*" || token.StartsWith("Q{", StringComparison.Ordinal))
                continue;
            var hash = token.IndexOf('#', StringComparison.Ordinal);
            var name = hash >= 0 ? token[..hash] : token;
            var colon = name.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                var prefix = name[..colon];
                if (prefix != "*" && expose.GetNamespaceOfPrefix(prefix) is null)
                    throw new XsltException(
                        $"XTSE0020: The prefix '{prefix}' in xsl:expose names=\"{token}\" is not declared",
                        GetSourceLocation(expose));
            }
        }
    }

    /// <summary>
    /// XTSE3020 (erratum E36, W3C expose-926): with component="function" a non-wildcard name must
    /// carry its arity. Checked after the other xsl:expose rules, whose errors the corpus expects
    /// to win when a declaration breaks several (expose-904..913 share a fixture with an
    /// arity-less function name).
    /// </summary>
    private static void ValidateExposedFunctionArities(XsltStylesheet stylesheet)
    {
        foreach (var expose in stylesheet.ExposeDeclarations)
        {
            if (expose.Component != "function" || string.IsNullOrWhiteSpace(expose.Names))
                continue;
            foreach (var token in expose.Names.Split(WhitespaceSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                var isWildcard = token == "*" || token.EndsWith(":*", StringComparison.Ordinal)
                    || token.StartsWith("*:", StringComparison.Ordinal) || token.EndsWith("}*", StringComparison.Ordinal);
                if (!isWildcard && !token.Contains('#', StringComparison.Ordinal))
                    throw new XsltException(
                        $"XTSE3020: xsl:expose component=\"function\" names '{token}' without an arity; write {token}#N",
                        expose.Element is { } exposeElement ? GetSourceLocation(exposeElement) : null);
            }
        }
    }

    private static void ApplyExposeDeclarations(XsltStylesheet stylesheet)
    {
        // The visibility each component declares, before any xsl:expose: an expose clones the
        // component with its own visibility, and a later one compared against that as if the
        // component had declared it, so expose names="*" private followed by component="template"
        // names="*" public left every template private (W3C expose-002, xslt#544).
        var declaredTemplates = stylesheet.NamedTemplates.ToDictionary(p => p.Key, p => p.Value.VisibilityAttr);
        var declaredFunctions = stylesheet.Functions.ToDictionary(p => p.Key, p => p.Value.VisibilityAttr);
        var declaredVariables = stylesheet.Variables.ConvertAll(v => v.VisibilityAttr);
        var declaredAttributeSets = stylesheet.AttributeSets.ToDictionary(p => p.Key, p => p.Value.VisibilityAttr);
        var declaredModes = stylesheet.Modes.ToDictionary(p => p.Key, p => p.Value.VisibilityAttr);

        // §3.5.3.1: an explicit name decides before a wildcard that names a namespace or a local
        // part, which decides before "*"; among equals, the last in document order. Applied from
        // the weakest to the strongest, in document order within each, so the decisive one is
        // applied last.
        foreach (var precedence in (int[])[1, 2, 3])
        foreach (var expose in stylesheet.ExposeDeclarations)
        {
            if (expose.Component == null || expose.Names == null) continue;
            var nameTokens = expose.Names.Split(WhitespaceSeparators, StringSplitOptions.RemoveEmptyEntries);
            var visibility = expose.Visibility;

            foreach (var token in nameTokens)
            {
                var tokenPrecedence = token == "*" ? 1
                    : token.EndsWith(":*", StringComparison.Ordinal) || token.StartsWith("*:", StringComparison.Ordinal)
                        || (token.StartsWith("Q{", StringComparison.Ordinal) && token.EndsWith("}*", StringComparison.Ordinal)) ? 2
                    : 3;
                if (tokenPrecedence != precedence)
                    continue;
                // §3.6.3.1 names four wildcard forms, not two: "*", and "a wildcard match that
                // specifies either the namespace part of the component name or the local part of
                // the name (for example, prefix:* or *:local or Q{uri}*)". Only "*" and "prefix:*"
                // were recognised, so "*:local" counted as an explicit name — which decides both
                // the XTSE3020 check below and, via CheckExposeVisibility, XTSE3010 vs XTSE3025.
                var isWildcard = token == "*"
                    || token.EndsWith(":*", StringComparison.Ordinal)
                    || token.StartsWith("*:", StringComparison.Ordinal);

                // §3.6.3.1: each token is "either a NameTest or a NamedFunctionRef". The #-prefixed
                // pseudo-names that xsl:mode and xsl:template accept (#unnamed, #default, #all) are
                // neither, so they are not merely unmatched — they are an invalid attribute value.
                // Without this they would fall to the XTSE3020 check below and report "matches no
                // component", which is true but is not the error (W3C expose-904, -915).
                if (token.StartsWith('#'))
                    throw new XsltException(
                        $"XTSE0020: '{token}' is not a valid token in the names attribute of xsl:expose; "
                        + "a token must be a NameTest or a NamedFunctionRef");

                // §3.6.3.1 [ERR XTSE3020]: "It is a static error if a token in the names attribute of
                // xsl:expose, other than a wildcard, matches no component in the containing package."
                // Tracked across every component kind the declaration selects, because component="*"
                // selects five of them and matching any one is a match.
                var tokenMatchedSomething = false;

                // XSLT 3.0 §3.5.2. Three xsl:expose combinations are static errors in their own right, and all used
                // to fall through to the blanket XTSE3080 the parser raises later for any abstract component left in
                // a top-level package (W3C expose-918, -919, -920, -922, and -912a/b/c, -916, -917):
                //   XTSE3025 — a wildcard that would make a matching component abstract
                //   XTSE3010 — naming an abstract component and giving it some other visibility
                //   XTSE3010/XTSE3025 — naming a NON-abstract component and making it abstract
                //
                // The last pair is split on whether the DECLARATION carried an explicit visibility attribute, not on
                // anything about the xsl:expose. XTSE3010 is worded "the explicit exposed visibility of a component
                // is inconsistent with its declared visibility … This error occurs only when the component
                // declaration has an explicit visibility attribute, and the component is also listed explicitly by
                // name" — so an implicitly-private declaration cannot produce it, and falls to XTSE3025 instead.
                // That is exactly what separates expose-912b (all three p:f1 declared visibility="private" →
                // XTSE3010) from expose-912c (the same package with the attributes removed → XTSE3025), and
                // expose-917 (visibility="public" → XTSE3010) from expose-916 (no attribute → XTSE3025).
                //
                // A wildcard matching an already-abstract component keeps its existing behaviour: no W3C case covers
                // that combination, so it gains no invented error here.
                // Whether this xsl:expose sets the component's visibility. XSLT 3.0 §3.5.2.5: xsl:expose
                // DEFINES the visibility of a component declared without a visibility attribute, and can
                // only REDUCE it where the attribute is present, per the "Relationship of Exposed Visibility
                // to Potential Visibility" table. A combination the table does not permit is XTSE3010 when
                // the component is named explicitly; matched by a wildcard it is no error, and the declared
                // visibility stands. A wildcard used to raise an explicitly private template to public
                // (accept-A's main under expose names="*" visibility="public").
                bool ExposeApplies(Visibility current, QName componentName, string? declaredVisibilityAttr)
                {
                    if (visibility == Visibility.Abstract && isWildcard)
                        throw new XsltException(
                            $"XTSE3025: xsl:expose with a wildcard must not give component '{componentName}' visibility=\"abstract\"");
                    if (current == Visibility.Abstract && visibility != Visibility.Abstract && !isWildcard)
                        throw new XsltException(
                            $"XTSE3010: xsl:expose must not change the visibility of the abstract component '{componentName}'");
                    if (visibility == Visibility.Abstract && current != Visibility.Abstract && !isWildcard)
                        throw new XsltException(declaredVisibilityAttr != null
                            ? $"XTSE3010: xsl:expose visibility=\"abstract\" is inconsistent with the declared visibility=\"{declaredVisibilityAttr}\" of component '{componentName}'"
                            : $"XTSE3025: xsl:expose must not give component '{componentName}' visibility=\"abstract\"; only its declaration can");
                    var declared = declaredVisibilityAttr switch
                    {
                        "public" => Visibility.Public,
                        "private" => Visibility.Private,
                        "final" => Visibility.Final,
                        "abstract" => Visibility.Abstract,
                        _ => (Visibility?)null,
                    };
                    if (declared is not { } d)
                        return true;
                    var permitted = (visibility, d) switch
                    {
                        (Visibility.Public, Visibility.Public) => true,
                        (Visibility.Private, Visibility.Public or Visibility.Private or Visibility.Final) => true,
                        (Visibility.Final, Visibility.Public or Visibility.Final) => true,
                        (Visibility.Abstract, Visibility.Abstract) => true,
                        _ => false,
                    };
                    if (permitted)
                        return true;
                    if (!isWildcard)
                        throw new XsltException(
                            $"XTSE3010: xsl:expose visibility=\"{expose.Element?.Attribute("visibility")?.Value}\" is inconsistent with the declared visibility=\"{declaredVisibilityAttr}\" of component '{componentName}'");
                    return false;
                }

                // Determine which component types to process
                var components = expose.Component == "*"
                    ? new[] { "template", "function", "variable", "attribute-set", "mode" }
                    : new[] { expose.Component };

                foreach (var comp in components)
                {
                    switch (comp)
                    {
                        case "template":
                            foreach (var (name, tmpl) in stylesheet.NamedTemplates)
                            {
                                if (MatchesExposePattern(name, token, isWildcard, expose.Element))
                                {
                                    tokenMatchedSomething = true;
                                    if (!ExposeApplies(tmpl.Visibility, name, declaredTemplates.GetValueOrDefault(name))) continue;
                                    stylesheet.NamedTemplates[name] = CloneTemplateWithVisibility(tmpl, visibility);
                                }
                            }
                            break;
                        case "function":
                        {
                            // A function token is an EQName with an optional arity: "f:abstract#0". The arity has to
                            // come off before the name is matched — with it attached ParseQName fails and the
                            // local-name fallback compares against "f:abstract#0", so a named function exposure
                            // matched nothing and silently did nothing at all. xsl:accept splits the same token this
                            // way (ParseAccept) and so does the component-rule matcher.
                            var funcToken = token;
                            var wantedArity = -1;
                            var hashIdx = token.IndexOf('#', StringComparison.Ordinal);
                            if (hashIdx >= 0)
                            {
                                funcToken = token[..hashIdx];
                                if (!int.TryParse(token[(hashIdx + 1)..], System.Globalization.NumberStyles.Integer,
                                        System.Globalization.CultureInfo.InvariantCulture, out wantedArity))
                                    wantedArity = -1;
                            }
                            foreach (var (key, func) in stylesheet.Functions)
                            {
                                if (wantedArity >= 0 && key.Arity != wantedArity) continue;
                                if (MatchesExposePattern(key.Name, funcToken, isWildcard, expose.Element))
                                {
                                    tokenMatchedSomething = true;
                                    if (!ExposeApplies(func.Visibility, key.Name, declaredFunctions.GetValueOrDefault(key))) continue;
                                    stylesheet.Functions[key] = CloneFunctionWithVisibility(func, visibility);
                                }
                            }
                            break;
                        }
                        case "variable":
                            for (var i = 0; i < stylesheet.Variables.Count; i++)
                            {
                                if (MatchesExposePattern(stylesheet.Variables[i].Name, token, isWildcard, expose.Element))
                                {
                                    tokenMatchedSomething = true;
                                    if (!ExposeApplies(stylesheet.Variables[i].Visibility, stylesheet.Variables[i].Name, i < declaredVariables.Count ? declaredVariables[i] : stylesheet.Variables[i].VisibilityAttr)) continue;
                                    var exposedVar = CloneVariableWithVisibility(stylesheet.Variables[i], visibility);
                                    // Record that xsl:expose explicitly set this variable's boundary
                                    // visibility, so the use-package capture treats an exposed
                                    // public/final/abstract variable as provided even though the
                                    // clone leaves VisibilityAttr null (indistinguishable from the
                                    // parser's public default otherwise).
                                    exposedVar.ProvidedByPackage =
                                        visibility is Visibility.Public or Visibility.Final or Visibility.Abstract;
                                    stylesheet.Variables[i] = exposedVar;
                                }
                            }
                            break;
                        case "attribute-set":
                            foreach (var (name, attrSet) in stylesheet.AttributeSets)
                            {
                                if (MatchesExposePattern(name, token, isWildcard, expose.Element))
                                {
                                    tokenMatchedSomething = true;
                                    if (!ExposeApplies(attrSet.Visibility, name, declaredAttributeSets.GetValueOrDefault(name))) continue;
                                    stylesheet.AttributeSets[name] = CloneAttributeSetWithVisibility(attrSet, visibility);
                                }
                            }
                            break;
                        case "mode":
                            foreach (var (name, mode) in stylesheet.Modes)
                            {
                                if (MatchesExposePattern(name, token, isWildcard, expose.Element))
                                {
                                    tokenMatchedSomething = true;
                                    if (!ExposeApplies(mode.Visibility, name, declaredModes.GetValueOrDefault(name))) continue;
                                    stylesheet.Modes[name] = new Ast.XsltMode
                                    {
                                        Name = mode.Name,
                                        Streamable = mode.Streamable,
                                        OnNoMatch = mode.OnNoMatch,
                                        OnMultipleMatch = mode.OnMultipleMatch,
                                        WarningOnNoMatch = mode.WarningOnNoMatch,
                                        WarningOnMultipleMatch = mode.WarningOnMultipleMatch,
                                        StatedAttributes = mode.StatedAttributes,
                                        UseAllAccumulators = mode.UseAllAccumulators,
                                        UseAccumulatorNames = mode.UseAccumulatorNames,
                                        Visibility = visibility,
                                        VisibilityAttr = expose.Element?.Attribute("visibility")?.Value,
                                        TypedValueWarnings = mode.TypedValueWarnings,
                                        Typed = mode.Typed,
                                        TypedAttribute = mode.TypedAttribute,
                                        UseAccumulatorsAttr = mode.UseAccumulatorsAttr,
                                    };
                                    if (visibility == Visibility.Private)
                                        stylesheet.ExplicitlyExposedPrivateModes.Add(name);
                                }
                            }
                            // Implicit modes (declared-modes="false") never appear in
                            // stylesheet.Modes, but a wildcard/name expose still applies to
                            // them. When such a mode is explicitly exposed as private, record
                            // it so the initial-mode eligibility check (XTDE0045) can reject
                            // it — an implicitly-private mode remains eligible, but an
                            // explicitly-exposed-private one does not. Enumerate the modes
                            // named on template rules (which cover implicit modes not present
                            // in stylesheet.Modes). See W3C package-001j.
                            if (visibility == Visibility.Private)
                            {
                                foreach (var rule in stylesheet.Templates)
                                {
                                    foreach (var modeRef in rule.Modes)
                                    {
                                        if (modeRef.Equals(TemplateIndex.DefaultModeSentinel)
                                            || modeRef.Equals(TemplateIndex.AllModeSentinel))
                                            continue;
                                        if (!stylesheet.Modes.ContainsKey(modeRef)
                                            && MatchesExposePattern(modeRef, token, isWildcard, expose.Element))
                                            stylesheet.ExplicitlyExposedPrivateModes.Add(modeRef);
                                    }
                                }
                            }

                            // An implicit mode (declared-modes="false", so never in stylesheet.Modes)
                            // is still a component of the package, so a token naming one has matched
                            // something. Counted separately from the block above, which runs only for
                            // visibility="private" and would otherwise make the XTSE3020 check below
                            // depend on the visibility being exposed.
                            if (!tokenMatchedSomething)
                            {
                                foreach (var rule in stylesheet.Templates)
                                {
                                    foreach (var modeRef in rule.Modes)
                                    {
                                        if (modeRef.Equals(TemplateIndex.DefaultModeSentinel)
                                            || modeRef.Equals(TemplateIndex.AllModeSentinel))
                                            continue;
                                        if (MatchesExposePattern(modeRef, token, isWildcard, expose.Element))
                                        {
                                            tokenMatchedSomething = true;
                                            break;
                                        }
                                    }
                                    if (tokenMatchedSomething) break;
                                }
                            }
                            break;
                    }
                }

                if (!isWildcard && !tokenMatchedSomething)
                    throw new XsltException(
                        $"XTSE3020: the token '{token}' in the names attribute of xsl:expose matches no "
                        + $"{(expose.Component == "*" ? "component" : expose.Component)} in the containing package");
            }
        }
    }


    private static void CheckStripSpaceConflicts(XsltStylesheet stylesheet)
    {
        if (stylesheet.StripSpace.Count == 0 || stylesheet.PreserveSpace.Count == 0)
            return;

        foreach (var strip in stylesheet.StripSpace)
        {
            foreach (var preserve in stylesheet.PreserveSpace)
            {
                // Only declarations at the SAME import precedence can conflict. Across precedences
                // §4.4 RESOLVES the pair (the higher-precedence one wins) rather than rejecting it.
                // This check runs before the import merge, so everything here is still at level 0
                // and the guard is a no-op today; it is written explicitly so that moving the call
                // below the merge cannot silently reintroduce the spurious XTSE0270 of #137.
                if (strip.ImportPrecedence != preserve.ImportPrecedence)
                    continue;

                // Check for conflict: same local name and compatible namespace
                if (strip.Test.LocalName == preserve.Test.LocalName &&
                    (strip.Test.NamespaceUri ?? "") == (preserve.Test.NamespaceUri ?? ""))
                {
                    throw new XsltException(
                        $"XTSE0270: Conflicting strip-space and preserve-space declarations for element '{strip.Test}'");
                }
            }
        }
    }


    /// <summary>
    /// XTSE1590: Validates that use-character-maps on xsl:output reference defined character maps.
    /// Called at top level after all imports are merged.
    /// </summary>
    private static void ValidateOutputCharacterMapReferences(XsltStylesheet stylesheet)
    {
        foreach (var output in stylesheet.Outputs)
        {
            foreach (var usedName in output.UseCharacterMaps)
            {
                if (!stylesheet.CharacterMaps.ContainsKey(usedName))
                    throw new XsltException($"XTSE1590: xsl:output references undefined character map '{usedName.LocalName}'");
            }
        }
    }


    private static void ValidateFunctionCallsInExpression(
        PhoenixmlDb.XQuery.Ast.XQueryExpression expr, XsltStylesheet stylesheet,
        PhoenixmlDb.XQuery.Functions.FunctionLibrary lib,
        HashSet<NamespaceId> wellKnownNamespaces)
    {
        switch (expr)
        {
            case PhoenixmlDb.XQuery.Ast.FunctionCallExpression fc:
                ValidateSingleFunctionCall(fc, stylesheet, lib, wellKnownNamespaces);
                foreach (var arg in fc.Arguments)
                    ValidateFunctionCallsInExpression(arg, stylesheet, lib, wellKnownNamespaces);
                break;
            case PhoenixmlDb.XQuery.Ast.BinaryExpression be:
                ValidateFunctionCallsInExpression(be.Left, stylesheet, lib, wellKnownNamespaces);
                ValidateFunctionCallsInExpression(be.Right, stylesheet, lib, wellKnownNamespaces);
                break;
            case PhoenixmlDb.XQuery.Ast.UnaryExpression ue:
                ValidateFunctionCallsInExpression(ue.Operand, stylesheet, lib, wellKnownNamespaces);
                break;
            case PhoenixmlDb.XQuery.Ast.PathExpression pe:
                if (pe.InitialExpression != null)
                    ValidateFunctionCallsInExpression(pe.InitialExpression, stylesheet, lib, wellKnownNamespaces);
                foreach (var step in pe.Steps)
                    ValidateFunctionCallsInExpression(step, stylesheet, lib, wellKnownNamespaces);
                break;
            case PhoenixmlDb.XQuery.Ast.StepExpression se:
                foreach (var pred in se.Predicates)
                    ValidateFunctionCallsInExpression(pred, stylesheet, lib, wellKnownNamespaces);
                break;
            case PhoenixmlDb.XQuery.Ast.FilterExpression fe:
                ValidateFunctionCallsInExpression(fe.Primary, stylesheet, lib, wellKnownNamespaces);
                foreach (var pred in fe.Predicates)
                    ValidateFunctionCallsInExpression(pred, stylesheet, lib, wellKnownNamespaces);
                break;
            case PhoenixmlDb.XQuery.Ast.IfExpression ie:
                ValidateFunctionCallsInExpression(ie.Condition, stylesheet, lib, wellKnownNamespaces);
                ValidateFunctionCallsInExpression(ie.Then, stylesheet, lib, wellKnownNamespaces);
                if (ie.Else != null)
                    ValidateFunctionCallsInExpression(ie.Else, stylesheet, lib, wellKnownNamespaces);
                break;
            case PhoenixmlDb.XQuery.Ast.SequenceExpression seq:
                foreach (var item in seq.Items)
                    ValidateFunctionCallsInExpression(item, stylesheet, lib, wellKnownNamespaces);
                break;
        }
    }


    /// <summary>
    /// Validates character map references: XTSE1590 (undefined) and XTSE1600 (circular).
    /// </summary>
    private static void ValidateCharacterMapReferences(XsltStylesheet stylesheet)
    {
        foreach (var (name, charMap) in stylesheet.CharacterMaps)
        {
            foreach (var usedName in charMap.UseCharacterMaps)
            {
                if (!stylesheet.CharacterMaps.ContainsKey(usedName))
                    throw new XsltException($"XTSE1590: Character map '{name.LocalName}' references undefined character map '{usedName.LocalName}'");
            }
        }

        // XTSE1600: Check for circular character map references
        foreach (var (name, _) in stylesheet.CharacterMaps)
        {
            var visited = new HashSet<QName>();
            var queue = new Queue<QName>();
            queue.Enqueue(name);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!stylesheet.CharacterMaps.TryGetValue(current, out var currentMap))
                    continue;
                foreach (var usedName in currentMap.UseCharacterMaps)
                {
                    if (usedName == name)
                        throw new XsltException($"XTSE1600: Character map '{name.LocalName}' directly or indirectly references itself");
                    if (visited.Add(usedName))
                        queue.Enqueue(usedName);
                }
            }
        }
    }


    /// <summary>
    /// Validates all decimal formats after merging is complete.
    /// Checks for: unresolved same-precedence conflicts (XTSE1290) and
    /// duplicate character roles (XTSE1300).
    /// </summary>
    private static void ValidateDecimalFormats(XsltStylesheet stylesheet)
    {
        foreach (var (_, df) in stylesheet.DecimalFormats)
        {
            // Check for unresolved same-precedence conflicts (XTSE1290)
            if (df.HasConflict)
                throw new XsltException(df.ConflictDescription ?? "XTSE1290: Conflicting decimal-format declarations");

            // Check that no two properties share the same character (XTSE1300)
            var roles = new Dictionary<string, string>();
            void CheckRole(string c, string role)
            {
                if (roles.TryGetValue(c, out var existingRole))
                    throw new XsltException(
                        $"XTSE1300: Character '{c}' cannot be used as both {existingRole} and {role}");
                roles[c] = role;
            }
            CheckRole(df.DecimalSeparator, "decimal-separator");
            CheckRole(df.GroupingSeparator, "grouping-separator");
            CheckRole(df.Percent, "percent");
            CheckRole(df.PerMille, "per-mille");
            CheckRole(df.ZeroDigit, "zero-digit");
            CheckRole(df.Digit, "digit");
            CheckRole(df.PatternSeparator, "pattern-separator");
            CheckRole(df.ExponentSeparator, "exponent-separator");
        }
    }


    /// <summary>
    /// Recursively collect outputs from imported stylesheets, assigning import precedence levels.
    /// </summary>
    private static void CollectImportedOutputs(XsltStylesheet target, XsltStylesheet source, int precedenceLevel)
    {
        foreach (var imported in source.Imports)
        {
            foreach (var output in imported.Outputs)
            {
                output.ImportPrecedence = precedenceLevel;
                target.Outputs.Add(output);
            }
            // Recursively collect from nested imports at even lower precedence
            CollectImportedOutputs(target, imported, precedenceLevel + 1);
        }
    }


    private XsltFunction ParseFunction(XElement element)
    {
        var location = GetSourceLocation(element);
        var nameValue = element.Attribute("name")?.Value
            ?? throw new XsltException("XTSE0010: xsl:function must have a name attribute", location);

        // Handle EQName syntax: Q{uri}local
        QName name;
        if (nameValue.StartsWith("Q{", StringComparison.Ordinal))
        {
            var closeBrace = nameValue.IndexOf('}', 2);
            if (closeBrace < 0)
                throw new XsltException($"XTSE0020: Invalid EQName '{nameValue}' for name attribute", location);
            var nsUri = nameValue[2..closeBrace];
            var localName = nameValue[(closeBrace + 1)..];
            if (string.IsNullOrEmpty(localName))
                throw new XsltException($"XTSE0020: Invalid EQName '{nameValue}': missing local name", location);
            var nsId = ResolveNamespaceUri(nsUri);
            name = new QName(nsId, localName);
        }
        else
        {
            // Validate QName syntax before parsing
            if (nameValue.Any(c => !char.IsLetterOrDigit(c) && c != ':' && c != '_' && c != '-' && c != '.'))
                throw new XsltException($"XTSE0020: Invalid QName '{nameValue}' for name attribute", location);
            name = ParseQName(nameValue, element);
        }

        // XTSE0740: Function name must be in a namespace
        if (name.Namespace == NamespaceId.None)
            throw new XsltException("XTSE0740: The name of a stylesheet function must have a non-null namespace URI", location);

        // XTSE0080: Function name must not be in a reserved namespace
        if (name.Namespace == NamespaceId.Xslt
            || name.Namespace == PhoenixmlDb.XQuery.Functions.FunctionNamespaces.Xs // xs (XMLSchema)
            || name.Namespace == NamespaceId.Fn
            || name.Namespace == NamespaceId.Map
            || name.Namespace == NamespaceId.Array
            || name.Namespace == NamespaceId.Math)
            throw new XsltException($"XTSE0080: The name of stylesheet function '{name}' is in a reserved namespace", location);

        // XTSE0020: Validate attribute values
        var overrideAttr = element.Attribute("override");
        if (overrideAttr != null && ParseYesNo(overrideAttr) == null)
            throw new XsltException($"XTSE0020: Invalid value '{overrideAttr.Value}' for override attribute", location);

        var overrideExtAttr = element.Attribute("override-extension-function");
        if (overrideExtAttr != null && ParseYesNo(overrideExtAttr) == null)
            throw new XsltException($"XTSE0020: Invalid value '{overrideExtAttr.Value}' for override-extension-function attribute", location);

        // XTSE0020: if both override and override-extension-function are present, they must agree
        if (overrideAttr != null && overrideExtAttr != null)
        {
            var overrideVal = ParseYesNo(overrideAttr) ?? false;
            var overrideExtVal = ParseYesNo(overrideExtAttr) ?? false;
            if (overrideVal != overrideExtVal)
                throw new XsltException("XTSE0020: The 'override' and 'override-extension-function' attributes have conflicting values on xsl:function", location);
        }

        // xsl:yes-or-no-or-maybe: true/1 and false/0 are synonyms of yes and no. Normalized, so
        // the engine's memoization test sees new-each-time="false" as the "no" it is.
        var newEachTimeAttr = element.Attribute("new-each-time");
        string? newEachTime = null;
        if (newEachTimeAttr != null)
        {
            newEachTime = newEachTimeAttr.Value.Trim() == "maybe"
                ? "maybe"
                : ParseYesNo(newEachTimeAttr) switch
                {
                    true => "yes",
                    false => "no",
                    null => throw new XsltException($"XTSE0020: Invalid value '{newEachTimeAttr.Value}' for new-each-time attribute: must be 'yes', 'no', or 'maybe'", location),
                };
        }

        var cacheAttr = element.Attribute("cache");
        if (cacheAttr != null && ParseYesNo(cacheAttr) == null)
            throw new XsltException($"XTSE0020: Invalid value '{cacheAttr.Value}' for cache attribute", location);

        var asAttr = element.Attribute("as");

        var parameters = new List<XsltParam>();
        var instructions = new List<XsltInstruction>();

        // Parse function body using Nodes() (not Elements()) to capture literal text
        // between instructions — e.g., <xsl:text/>[<xsl:value-of/>]<xsl:text/>
        var expandText = IsExpandTextActive(element);
        var preserveSpace = IsXmlSpacePreserve(element);
        var bodyNodes = element.Nodes().ToList();
        var pastParams = false;
        for (var ni = 0; ni < bodyNodes.Count; ni++)
        {
            switch (bodyNodes[ni])
            {
                case XElement child:
                    if (!ShouldIncludeElement(child)) continue;
                    if (!pastParams && child.Name == XsltNs + "param")
                    {
                        // XTSE0020: required='no' is not allowed on function params (params are always required)
                        var requiredAttr = child.Attribute("required");
                        if (requiredAttr != null && requiredAttr.Value.Trim() == "no")
                            throw new XsltException("XTSE0020: The required attribute of xsl:param within xsl:function must not have the value 'no'",
                                GetSourceLocation(child));
                        // XTSE0760: Function params must not have default values (no select, no content)
                        if (child.Attribute("select") != null)
                            throw new XsltException("XTSE0760: An xsl:param element within xsl:function must not have a select attribute",
                                GetSourceLocation(child));
                        if (child.Nodes().Any(n => n is XElement || (n is XText t && !string.IsNullOrWhiteSpace(t.Value))))
                            throw new XsltException("XTSE0760: An xsl:param element within xsl:function must not have non-empty content",
                                GetSourceLocation(child));
                        parameters.Add(ParseParam(child, allowTunnel: false));
                        continue;
                    }
                    pastParams = true;
                    instructions.Add(ParseInstruction(child));
                    break;
                case XText:
                    // Collect contiguous text run (same as ParseSequenceConstructor)
                    var hasNonWhitespace = false;
                    var sb = new System.Text.StringBuilder();
                    while (ni < bodyNodes.Count && bodyNodes[ni] is XText or XComment or XProcessingInstruction)
                    {
                        if (bodyNodes[ni] is XText textNode)
                        {
                            sb.Append(textNode.Value);
                            if (!hasNonWhitespace && !IsXmlWhitespaceOnly(textNode.Value))
                                hasNonWhitespace = true;
                        }
                        ni++;
                    }
                    ni--;
                    if (hasNonWhitespace || preserveSpace)
                    {
                        pastParams = true;
                        // Use XsltText (not XsltLiteralText) for function body literal text.
                        // XsltText routes through WriteTextItem, which uses the sequence
                        // accumulator in function bodies. This ensures literal text like
                        // "[" between xsl:text and xsl:value-of is captured alongside other
                        // text items and properly merged into the function result.
                        var textValue = sb.ToString();
                        if (expandText && textValue.Contains('{', StringComparison.Ordinal))
                            instructions.Add(CreateTextInstruction(textValue, expandText, element));
                        else
                            instructions.Add(new XsltText { Value = textValue });
                    }
                    break;
            }
        }

        // XTSE0580: No two sibling xsl:param elements may have the same expanded QName
        var paramNames = new HashSet<string>();
        foreach (var p in parameters)
        {
            var paramKey = $"{p.Name.Namespace}:{p.Name.LocalName}";
            if (!paramNames.Add(paramKey))
                throw new XsltException($"XTSE0580: Duplicate parameter name '{p.Name.LocalName}' in xsl:function", location);
        }

        var body = new XsltSequenceConstructor { Instructions = instructions };

        // XTSE3430: Check function streamability if declared
        var streamabilityAttr = element.Attribute("streamability");
        if (streamabilityAttr != null)
        {
            var streamability = streamabilityAttr.Value.Trim();
            // XTSE3155: a streamability other than "unclassified" classifies how the function
            // consumes its FIRST argument, so a function with no xsl:param cannot carry one.
            // It was not checked at all (error-3155a, su-shallow-descent-901).
            if (streamability is not ("unclassified" or "") && parameters.Count == 0)
                throw new XsltException(
                    $"XTSE3155: xsl:function '{name.LocalName}' has no xsl:param, so its streamability must be 'unclassified', not '{streamability}'",
                    location);
            if (streamability is "absorbing" or "filter" or "inspection" or "shallow-descent"
                or "deep-descent" or "ascent")
            {
                StreamabilityChecker.CheckStreamableFunctionBody(body, streamability, parameters, location, name);
            }
        }

        var streamabilityValue = streamabilityAttr?.Value.Trim();
        if (streamabilityValue is not ("absorbing" or "filter" or "inspection"
            or "shallow-descent" or "deep-descent" or "ascent"))
            streamabilityValue = null;

        var function = new XsltFunction
        {
            Name = name,
            As = asAttr != null ? ParseSequenceType(asAttr.Value, element) : null,
            Parameters = parameters,
            Body = body,
            Override = ParseYesNo(overrideAttr) ?? true,
            Visibility = ParseVisibility(element.Attribute("visibility")?.Value),
            VisibilityAttr = element.Attribute("visibility")?.Value,
            VisibilityStated = element.Attribute("visibility") is not null,
            Cache = ParseYesNo(cacheAttr) ?? false,
            NewEachTime = newEachTime,
            Streamability = streamabilityValue,
            BaseUri = ResolveEffectiveBaseUri(element)
        };
        if (XsltUserFunctionAdapter.TakesTailCalls(function))
            MarkFunctionTailCalls(function.Body, XsltUserFunctionAdapter.TailCallKeyOf(function));
        return function;
    }

    /// <summary>
    /// Marks the xsl:sequence a stylesheet function's body evaluates last: its final instruction, or
    /// the final instruction of the chosen xsl:choose branch or xsl:if (as MarkTailCalls does for
    /// xsl:call-template). Not marked: a body with xsl:on-empty / xsl:on-non-empty, an instruction
    /// with its own version, default-collation or xml:base, and anything inside xsl:try, whose
    /// xsl:catch must see an error of the call in this frame.
    /// </summary>
    private static void MarkFunctionTailCalls(XsltSequenceConstructor body, string key)
    {
        var instructions = body.Instructions;
        if (instructions.Count == 0)
            return;
        for (var i = 0; i < instructions.Count; i++)
        {
            if (instructions[i] is XsltOnEmpty or XsltOnNonEmpty)
                return;
        }
        var last = instructions[instructions.Count - 1];
        if (last.Version != null || last.DefaultCollation != null || last.StaticBaseUri != null)
            return;
        switch (last)
        {
            case XsltSequence { Select: not null, Content: null } sequence:
                sequence.TailCallKey = key;
                break;
            case XsltChoose choose:
                foreach (var when in choose.When)
                    MarkFunctionTailCalls(when.Body, key);
                if (choose.Otherwise != null)
                    MarkFunctionTailCalls(choose.Otherwise, key);
                break;
            case XsltIf conditional:
                MarkFunctionTailCalls(conditional.Then, key);
                break;
        }
    }


    private XsltKey ParseKey(XElement element, string? stylesheetDefaultCollation = null)
    {
        // XTSE0090: Validate no unknown attributes
        ValidateAllowedAttributes(element, GetSourceLocation(element), "name", "match", "use", "composite", "collation", "default-collation");

        // XTSE0010: name and match are both REQUIRED on xsl:key. These were dereferenced with
        // `!`, so omitting either produced a NullReferenceException instead of a diagnosis —
        // the stylesheet author got "Object reference not set to an instance of an object."
        var nameValue = element.Attribute("name")?.Value
            ?? throw new XsltException("XTSE0010: xsl:key requires a 'name' attribute",
                GetSourceLocation(element));
        var matchValue = element.Attribute("match")?.Value
            ?? throw new XsltException("XTSE0010: xsl:key requires a 'match' attribute",
                GetSourceLocation(element));

        // XTSE0020: Validate name is a valid QName
        ValidateQNameValue(nameValue, "name", GetSourceLocation(element));

        var name = ParseQName(nameValue, element);
        var match = ParsePattern(matchValue, element);
        var useAttr = element.Attribute("use");
        var collationAttr = element.Attribute("collation");
        var compositeAttr = element.Attribute("composite");
        var defaultCollationAttr = element.Attribute("default-collation");

        // XTSE1210: xsl:key collation must be a recognized collation URI
        if (collationAttr != null)
            ValidateCollationList(collationAttr.Value, GetSourceLocation(element), "XTSE1210");

        // XTSE0010: the content of xsl:key is a sequence constructor, so a DECLARATION there is
        // not allowed content at all. It was reported as XTSE1205 "both a use attribute and
        // content", which describes a different mistake (key-092).
        foreach (var keyChild in element.Elements())
        {
            if (keyChild.Name.Namespace == XsltNs && IsDeclarationOnlyElement(keyChild.Name.LocalName))
                throw new XsltException(
                    $"XTSE0010: xsl:{keyChild.Name.LocalName} is not allowed as content of xsl:key",
                    GetSourceLocation(keyChild));
        }

        // XTSE1205: xsl:key must have either use attribute or non-empty content, not both
        var hasContent = element.Nodes().Any(n => n is XElement || (n is XText t && !string.IsNullOrWhiteSpace(t.Value)));
        if (useAttr != null && hasContent)
            throw new XsltException("XTSE1205: An xsl:key element must not have both a use attribute and non-empty content",
                GetSourceLocation(element));
        if (useAttr == null && !hasContent)
            throw new XsltException("XTSE1205: An xsl:key element must have either a use attribute or non-empty content",
                GetSourceLocation(element));

        // Resolve effective collation: explicit collation > default-collation on element > stylesheet default collation
        var effectiveCollation = collationAttr?.Value
            ?? ResolveDefaultCollation(defaultCollationAttr?.Value)
            ?? stylesheetDefaultCollation;

        // The use expression resolves its prefixes against xsl:key's own in-scope namespaces.
        // ParseExpr resolves at parse time only when _nsContext is set, and nothing set it here,
        // so name tests were left for the transform-time fallback, which looks prefixes up among
        // the stylesheet's declared namespaces. The xml prefix is bound without being declared,
        // so use="@xml:id" fell through to an unprefixed id attribute: key('id', ...) found
        // nothing in a document using xml:id, and DocBook xslTNG reported every <link linkend>
        // as a "Link to non-existent ID" and rendered it as [???id???].
        var savedNsContext = _nsContext;
        _nsContext = element;
        XQueryExpression? use;
        try { use = useAttr != null ? ParseExpr(useAttr.Value, useAttr) : null; }
        finally { _nsContext = savedNsContext; }

        return new XsltKey
        {
            Name = name,
            Match = match,
            Use = use,
            UseContent = useAttr == null && element.HasElements
                ? ParseSequenceConstructor(element)
                : null,
            Collation = effectiveCollation,
            Composite = ParseYesNo(compositeAttr) ?? false
        };
    }


    private XsltOutput ParseOutput(XElement element, XsltStylesheet stylesheet)
    {
        // XSLT 3.0 §26.1: xsl:output may reference an external serialization-parameters document
        // via the parameter-document attribute. Merge its parameters onto the element (attributes
        // written directly on xsl:output take precedence) and capture any inline character maps it
        // declares so they can be applied at serialization time (output-0706/0720/0721/0722).
        Dictionary<int, string>? paramDocCharMap = null;
        var paramDocAttr = element.Attribute("parameter-document");
        if (paramDocAttr != null)
            paramDocCharMap = MergeSerializationParameterDocument(element, paramDocAttr.Value);

        // XTSE1570: Validate method attribute
        var methodAttr = element.Attribute("method");
        if (methodAttr != null)
        {
            var methodValue = methodAttr.Value.Trim();
            if (methodValue.Contains(':', StringComparison.Ordinal))
            {
                // Prefixed QName for extension method — validate it's a valid QName
                var parts = methodValue.Split(':', 2);
                if (parts.Length != 2 || string.IsNullOrEmpty(parts[0]) || string.IsNullOrEmpty(parts[1])
                    || methodValue.Contains("::", StringComparison.Ordinal))
                    throw new XsltException($"XTSE1570: Invalid output method '{methodValue}': must be a valid EQName");
                // Validate the prefix is bound
                if (element.GetNamespaceOfPrefix(parts[0]) == null)
                    throw new XsltException($"XTSE1570: Output method '{methodValue}' uses undeclared prefix '{parts[0]}'");
            }
            else if (methodValue is not ("xml" or "html" or "xhtml" or "text" or "json" or "adaptive"))
            {
                throw new XsltException($"XTSE1570: Invalid output method '{methodValue}': unprefixed method must be one of xml, html, xhtml, text, json, or adaptive");
            }
        }

        var output = new XsltOutput
        {
            Name = element.Attribute("name") != null
                ? ParseQName(element.Attribute("name")!.Value, element)
                : null,
            // The method value is a whitespace-collapsed token: leading/trailing whitespace is
            // stripped before matching (output-0221 uses method=" xhtml "). Validation above already
            // trims; the actual mapping must trim too or a padded value silently degrades to xml.
            Method = element.Attribute("method")?.Value.Trim() switch
            {
                "xml" => OutputMethod.Xml,
                "html" => OutputMethod.Html,
                "xhtml" => OutputMethod.Xhtml,
                "text" => OutputMethod.Text,
                "json" => OutputMethod.Json,
                "adaptive" => OutputMethod.Adaptive,
                "csv" => OutputMethod.Csv,
                null => null,
                _ => OutputMethod.Xml
            },
            Version = element.Attribute("version")?.Value,
            Encoding = element.Attribute("encoding")?.Value,
            OmitXmlDeclaration = ParseYesNo(element.Attribute("omit-xml-declaration")),
            Standalone = ParseYesNo(element.Attribute("standalone")),
            DoctypePublic = element.Attribute("doctype-public")?.Value,
            DoctypeSystem = element.Attribute("doctype-system")?.Value,
            Indent = ParseYesNo(element.Attribute("indent")),
            MediaType = element.Attribute("media-type")?.Value,
            ItemSeparator = element.Attribute("item-separator")?.Value,
            NormalizationForm = element.Attribute("normalization-form")?.Value,
            UndeclarePrefixes = ParseYesNo(element.Attribute("undeclare-prefixes")),
            IncludeContentType = ParseYesNo(element.Attribute("include-content-type")),
            EscapeUriAttributes = ParseYesNo(element.Attribute("escape-uri-attributes")),
            HtmlVersion = element.Attribute("html-version")?.Value,
            BuildTree = element.Attribute("build-tree")?.Value,
            AllowDuplicateNames = ParseYesNo(element.Attribute("allow-duplicate-names")),
            ByteOrderMark = ParseYesNo(element.Attribute("byte-order-mark")),
            JsonNodeOutputMethod = element.Attribute("json-node-output-method")?.Value,
        };

        // Validate html-version: must be a valid decimal number (XTSE0020)
        if (output.HtmlVersion != null &&
            !decimal.TryParse(output.HtmlVersion, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            throw new XsltException($"XTSE0020: Invalid html-version value '{output.HtmlVersion}': must be a decimal number");
        }

        // XTSE0020: reject invalid values for the yes-or-no serialization attributes.
        // The serialization spec ties these to SEPM0016 at serialization time; XSLT
        // catches them statically as XTSE0020. Only "yes"/"no"/"true"/"false"/"1"/"0"
        // (case-sensitive, per xsl:yes-or-no) are permitted, so uppercase values such as
        // "TRUE"/"YES" are errors rather than being silently ignored.
        ValidateYesNoOutputAttribute(element, "omit-xml-declaration");
        ValidateYesNoOutputAttribute(element, "indent");
        ValidateYesNoOutputAttribute(element, "include-content-type");
        ValidateYesNoOutputAttribute(element, "allow-duplicate-names");
        ValidateYesNoOutputAttribute(element, "byte-order-mark");
        ValidateYesNoOutputAttribute(element, "escape-uri-attributes");
        ValidateYesNoOutputAttribute(element, "undeclare-prefixes");

        // standalone additionally permits the value "omit".
        var standaloneAttr = element.Attribute("standalone");
        if (standaloneAttr != null)
        {
            var v = standaloneAttr.Value.Trim();
            if (v is not ("yes" or "no" or "true" or "false" or "1" or "0" or "omit"))
                throw new XsltException($"XTSE0020: Invalid standalone value '{standaloneAttr.Value}': must be yes, no, true, false, 1, 0, or omit");
        }

        // doctype-public must be a valid XML PubidLiteral (XTSE0020).
        var doctypePublicAttr = element.Attribute("doctype-public");
        if (doctypePublicAttr != null && !IsValidPublicId(doctypePublicAttr.Value))
            throw new XsltException($"XTSE0020: Invalid doctype-public value '{doctypePublicAttr.Value}': not a valid public identifier");

        var cdataAttr = element.Attribute("cdata-section-elements");
        if (cdataAttr != null)
        {
            output.CdataSectionElements = cdataAttr.Value
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(n => ParseCdataSectionQName(n, element))
                .ToHashSet();
        }

        var useCharMapsAttr = element.Attribute("use-character-maps");
        if (useCharMapsAttr != null)
        {
            foreach (var n in useCharMapsAttr.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                output.UseCharacterMaps.Add(ParseQName(n, element));
            }
        }

        var suppressIndentAttr = element.Attribute("suppress-indentation");
        if (suppressIndentAttr != null)
        {
            output.SuppressIndentation = suppressIndentAttr.Value
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(n => ParseQName(n, element))
                .ToHashSet();
        }

        if (element.Attribute(IndentStyleAttribute) is { } indentStyleAttr)
            output.IndentStyle = ParseIndentStyle(indentStyleAttr.Value, element);

        // Register the parameter document's inline character maps as an anonymous map and
        // reference it FIRST, so any use-character-maps written directly on xsl:output (which
        // ParseOutput already appended above) take precedence per §26.1.
        if (paramDocCharMap is { Count: > 0 })
        {
            var synthName = new QName(NamespaceId.None, "param-doc-character-map" + Guid.NewGuid().ToString("N"));
            stylesheet.CharacterMaps[synthName] = new XsltCharacterMap
            {
                Name = synthName,
                Mappings = paramDocCharMap
            };
            output.UseCharacterMaps.Insert(0, synthName);
        }

        return output;
    }


    private static XsltCharacterMap ParseCharacterMap(XElement element)
    {
        var name = ParseQName(RequiredAttribute(element, "name").Value, element);
        var useAttr = element.Attribute("use-character-maps");

        var useCharacterMaps = new List<QName>();
        if (useAttr != null)
        {
            foreach (var n in useAttr.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                useCharacterMaps.Add(ParseQName(n, element));
            }
        }

        var mappings = new Dictionary<int, string>();
        foreach (var child in element.Elements(XsltNs + "output-character"))
        {
            var charAttr = child.Attribute("character")?.Value
                ?? throw new XsltException("XTSE0010: xsl:output-character requires a 'character' attribute",
                    GetSourceLocation(child));
            var stringAttr = child.Attribute("string")?.Value
                ?? throw new XsltException("XTSE0010: xsl:output-character requires a 'string' attribute",
                    GetSourceLocation(child));
            // The 'character' attribute must be a single XML character (one Unicode code
            // point). That is one UTF-16 code unit for BMP characters, or a surrogate pair
            // for astral characters (> U+FFFF). Key the mapping on the code point so astral
            // characters are not silently dropped (character-map-007/010).
            if (charAttr.Length == 1)
            {
                mappings[charAttr[0]] = stringAttr;
            }
            else if (charAttr.Length == 2 && char.IsHighSurrogate(charAttr[0]) && char.IsLowSurrogate(charAttr[1]))
            {
                mappings[char.ConvertToUtf32(charAttr[0], charAttr[1])] = stringAttr;
            }
        }

        return new XsltCharacterMap
        {
            Name = name,
            UseCharacterMaps = useCharacterMaps,
            Mappings = mappings
        };
    }


    private static XsltDecimalFormat ParseDecimalFormat(XElement element)
    {
        // XTSE0020: Validate name is a valid QName (no AVTs, no invalid characters)
        var nameVal = element.Attribute("name")?.Value;
        if (nameVal != null)
            ValidateQNameValue(nameVal, "name", GetSourceLocation(element));

        // Validate single-character attributes (XTSE0020)
        ValidateSingleCharAttr(element, "decimal-separator");
        ValidateSingleCharAttr(element, "grouping-separator");
        ValidateSingleCharAttr(element, "minus-sign");
        ValidateSingleCharAttr(element, "percent");
        ValidateSingleCharAttr(element, "per-mille");
        ValidateSingleCharAttr(element, "zero-digit");
        ValidateSingleCharAttr(element, "digit");
        ValidateSingleCharAttr(element, "pattern-separator");
        ValidateSingleCharAttr(element, "exponent-separator");

        var decSep = GetFirstTextElement(element, "decimal-separator") ?? ".";
        var grpSep = GetFirstTextElement(element, "grouping-separator") ?? ",";
        var percent = GetFirstTextElement(element, "percent") ?? "%";
        var perMille = GetFirstTextElement(element, "per-mille") ?? "\u2030";
        var zeroDigit = GetFirstTextElement(element, "zero-digit") ?? "0";
        var digit = GetFirstTextElement(element, "digit") ?? "#";
        var patSep = GetFirstTextElement(element, "pattern-separator") ?? ";";
        var expSep = GetFirstTextElement(element, "exponent-separator") ?? "e";

        // Validate zero-digit is a Unicode digit character (XTSE1295)
        if (element.Attribute("zero-digit") != null)
        {
            var zdRune = GetFirstRune(zeroDigit);
            if (!System.Text.Rune.IsDigit(zdRune) || System.Text.Rune.GetNumericValue(zdRune) != 0)
                throw new XsltException(
                    $"XTSE1295: The zero-digit character '{zeroDigit}' must be a Unicode digit with value zero",
                    GetSourceLocation(element));
        }

        // Note: XTSE1300 (duplicate character roles) is checked AFTER all merging
        // in ValidateDecimalFormats(), since partial declarations may have false conflicts
        // with default values that will be resolved during merge.

        // Track which attributes are explicitly set (for merge conflict detection)
        var explicitAttrs = new HashSet<string>();
        string[] charAttrNames = ["decimal-separator", "grouping-separator", "infinity", "minus-sign",
            "NaN", "percent", "per-mille", "zero-digit", "digit", "pattern-separator", "exponent-separator"];
        foreach (var attrName in charAttrNames)
        {
            if (element.Attribute(attrName) != null)
                explicitAttrs.Add(attrName);
        }

        return new XsltDecimalFormat
        {
            Name = element.Attribute("name") != null
                ? ParseQName(element.Attribute("name")!.Value, element)
                : null,
            DecimalSeparator = decSep,
            GroupingSeparator = grpSep,
            Infinity = element.Attribute("infinity")?.Value ?? "Infinity",
            MinusSign = GetFirstTextElement(element, "minus-sign") ?? "-",
            NaN = element.Attribute("NaN")?.Value ?? "NaN",
            Percent = percent,
            PerMille = perMille,
            ZeroDigit = zeroDigit,
            Digit = digit,
            PatternSeparator = patSep,
            ExponentSeparator = expSep,
            ExplicitAttributes = explicitAttrs
        };
    }


    private XsltAccumulator ParseAccumulator(XElement element)
    {
        var name = ParseQName(RequiredAttribute(element, "name").Value, element);
        var asAttr = element.Attribute("as");
        var initialValueAttr = element.Attribute("initial-value");
        var streamableAttr = element.Attribute("streamable");

        var rules = new List<XsltAccumulatorRule>();
        foreach (var child in element.Elements(XsltNs + "accumulator-rule"))
        {
            var matchStr = RequiredAttribute(child, "match").Value;

            // XPST0008: $value is not in scope in accumulator match patterns (only in select)
            if (System.Text.RegularExpressions.Regex.IsMatch(matchStr, @"\$value\b"))
                throw new XsltException("XPST0008: Variable reference '$value' is not allowed in accumulator match pattern",
                    GetSourceLocation(child));

            var match = ParsePattern(matchStr, child);
            var phase = child.Attribute("phase")?.Value;
            var selectAttr = child.Attribute("select");

            rules.Add(new XsltAccumulatorRule
            {
                Match = match,
                Phase = phase == "end" ? AccumulatorPhase.End : AccumulatorPhase.Start,
                Select = selectAttr != null ? ParseExpr(selectAttr.Value, selectAttr) : null,
                Content = selectAttr == null && child.HasElements
                    ? ParseSequenceConstructor(child)
                    : null
            });
        }

        if (rules.Count == 0)
            throw new XsltException("XTSE0010: xsl:accumulator must contain at least one xsl:accumulator-rule", GetSourceLocation(element));

        var isStreamable = NormalizeYesNo(streamableAttr?.Value, "streamable", "xsl:accumulator", element);
        var declaredType = asAttr != null ? ParseSequenceType(asAttr.Value, element) : null;

        // XTSE3430: Streamable accumulator patterns must be motionless
        // (no predicates, no upward/sibling axis navigation)
        if (isStreamable)
        {
            foreach (var rule in rules)
            {
                if (HasNonMotionlessPredicates(rule.Match))
                    throw new XsltException("XTSE3430: Accumulator rule pattern is not motionless: a predicate in a streamable accumulator pattern must not navigate into child or descendant content",
                        GetSourceLocation(element));
                // The rule's own value expression is held to the same standard, and was not
                // checked at all: $value + string-length(caption) reads a child of the matched
                // element, which the stream has not delivered (W3C accumulator-030).
                if (StreamabilityChecker.NavigatesDownward(rule.Select))
                    throw new XsltException("XTSE3430: Accumulator rule select is not motionless: it navigates into child or descendant content of the matched node",
                        GetSourceLocation(element));
                // A streamable accumulator's value must also be GROUNDED — it may not hold nodes
                // of the streamed tree, which are gone once the pass moves past them. With
                // as="item()*", select="$value, ." keeps the matched node itself (W3C
                // accumulator-076). A declared atomic type makes the same expression grounded,
                // because the function conversion rules atomize it on the way in.
                if (!IsGroundedAccumulatorType(declaredType) && StreamabilityChecker.RetainsContextNode(rule.Select))
                    throw new XsltException("XTSE3430: Accumulator value is not grounded: a streamable accumulator must not retain nodes of the streamed tree",
                        GetSourceLocation(element));
            }
        }

        var initialValue = ParseExpr(RequiredAttribute(element, "initial-value").Value);
        // The initial value of a streamable accumulator is computed before the stream starts,
        // so like its rules it must be motionless: initial-value="//x" reads the input
        // (W3C accumulator-019s).
        if (isStreamable && StreamabilityChecker.NavigatesDownward(initialValue))
            throw new XsltException("XTSE3430: Accumulator initial-value is not motionless: a streamable accumulator's initial value must not navigate the input document",
                GetSourceLocation(element));

        return new XsltAccumulator
        {
            Name = name,
            SourceName = RequiredAttribute(element, "name").Value,
            As = declaredType,
            InitialValue = initialValue,
            Rules = rules,
            Streamable = isStreamable
        };
    }


    /// <summary>
    /// Whether an accumulator's declared type forces its value to be atomic, so that a rule
    /// yielding a node is grounded by the function conversion rules rather than keeping it.
    /// </summary>
    /// <remarks>
    /// An absent <c>as</c> means <c>item()*</c>, which keeps nodes — so no declaration is the
    /// ungrounded case, not the safe one.
    /// </remarks>
    private static bool IsGroundedAccumulatorType(XdmSequenceType? type)
        => type != null && type.ItemType is not (ItemType.Item
            or ItemType.Node or ItemType.Element or ItemType.Attribute or ItemType.Text
            or ItemType.Comment or ItemType.ProcessingInstruction or ItemType.Document
            or ItemType.SchemaElement or ItemType.SchemaAttribute
            or ItemType.Map or ItemType.Array or ItemType.Function or ItemType.Record);


    private static XsltMode ParseMode(XElement element)
    {
        // XTSE0010: xsl:mode must be empty (no child elements)
        if (element.Elements().Any())
            throw new XsltException("XTSE0010: xsl:mode must be empty",
                GetSourceLocation(element));

        var nameAttr = element.Attribute("name");
        // XTSE0020: xsl:mode/@name must be a valid EQName. The reserved tokens
        // "#unnamed"/"#default" (and any other #-prefixed token) are not permitted —
        // the unnamed mode is selected by omitting @name entirely. See W3C
        // decl/package package-909.
        if (nameAttr != null)
            ValidateQNameValue(nameAttr.Value, "name", GetSourceLocation(element));
        var streamableAttr = element.Attribute("streamable");
        var onNoMatchAttr = element.Attribute("on-no-match");
        var onMultipleMatchAttr = element.Attribute("on-multiple-match");
        var visibilityAttr = element.Attribute("visibility");
        var useAccumulatorsAttr = element.Attribute("use-accumulators");

        // Parse use-accumulators: "#all" or space-separated list of QNames
        var useAllAccumulators = false;
        var useAccumulatorNames = new List<QName>();
        if (useAccumulatorsAttr != null)
        {
            var val = useAccumulatorsAttr.Value.Trim();
            if (val == "#all")
            {
                useAllAccumulators = true;
            }
            else
            {
                foreach (var name in val.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    useAccumulatorNames.Add(ParseQName(name, element));
                }
            }
        }

        // XTSE0020: The unnamed mode cannot be public or final
        if (nameAttr == null && visibilityAttr != null)
        {
            var vis = visibilityAttr.Value.Trim();
            if (vis is "public" or "final")
                throw new XsltException(
                    $"XTSE0020: The unnamed mode cannot be {vis}",
                    GetSourceLocation(element));
        }

        // XTSE0020: a mode's visibility is public, private or final; modes cannot be abstract.
        if (visibilityAttr != null && visibilityAttr.Value.Trim() is not ("public" or "private" or "final"))
            throw new XsltException(
                $"XTSE0020: xsl:mode visibility must be public, private or final, not '{visibilityAttr.Value.Trim()}'",
                GetSourceLocation(element));

        // warning-on-no-match (XTSE0020 for invalid values like "Yes")
        var warningOnNoMatchAttr = element.Attribute("warning-on-no-match");
        var warningOnNoMatch = warningOnNoMatchAttr != null
            && NormalizeYesNo(warningOnNoMatchAttr.Value.Trim(), "warning-on-no-match", "xsl:mode", element);

        // Validate warning-on-multiple-match (XTSE0020 for invalid values like "Yes")
        var warningOnMultipleMatchAttr = element.Attribute("warning-on-multiple-match");
        var warningOnMultipleMatch = warningOnMultipleMatchAttr != null
            && NormalizeYesNo(warningOnMultipleMatchAttr.Value.Trim(), "warning-on-multiple-match", "xsl:mode", element);

        // Validate typed attribute (XTSE0020 for invalid values like "No")
        var typedAttr = element.Attribute("typed");
        if (typedAttr != null)
        {
            var typedVal = typedAttr.Value.Trim();
            if (typedVal is not ("yes" or "no" or "strict" or "lax" or "unspecified" or "true" or "false" or "0" or "1"))
                throw new XsltException(
                    $"XTSE0020: Invalid value '{typedVal}' for attribute 'typed' on xsl:mode (must be 'yes', 'no', 'strict', 'lax', or 'unspecified')",
                    GetSourceLocation(element));
        }

        var isTyped = typedAttr != null && typedAttr.Value.Trim() is "yes" or "strict" or "lax" or "true" or "1";

        return new XsltMode
        {
            Name = nameAttr != null ? ParseQName(nameAttr.Value, element) : null,
            StatedAttributes = element.Attributes()
                .Where(a => a.Name.Namespace == XNamespace.None)
                .Select(a => a.Name.LocalName)
                .ToHashSet(),
            // Boolean-typed, as on xsl:source-document — and the typed= attribute two lines
            // above already spells the full set out.
            Streamable = streamableAttr != null
                && NormalizeYesNo(streamableAttr.Value, "streamable", "xsl:mode", element),
            WarningOnNoMatch = warningOnNoMatch,
            WarningOnMultipleMatch = warningOnMultipleMatch,
            OnNoMatch = onNoMatchAttr != null ? ParseOnNoMatchBehavior(onNoMatchAttr.Value, element) : null,
            OnMultipleMatch = onMultipleMatchAttr != null ? ParseOnMultipleMatchBehavior(onMultipleMatchAttr.Value, element) : OnMultipleMatchBehavior.UseLast,
            Visibility = ParseVisibility(visibilityAttr?.Value),
            VisibilityAttr = visibilityAttr?.Value.Trim(),
            UseAllAccumulators = useAllAccumulators,
            UseAccumulatorNames = useAccumulatorNames,
            UseAccumulatorsAttr = useAccumulatorsAttr?.Value.Trim(),
            Typed = isTyped,
            TypedAttribute = typedAttr?.Value.Trim() switch
            {
                null => null,
                "true" or "1" => "yes",
                "false" or "0" => "no",
                var value => value,
            }
        };
    }


    /// <summary>
    /// Parses xsl:item-type (XSLT 4.0) — declares a named type alias.
    /// </summary>
    private void ParseItemType(XElement element, XsltStylesheet stylesheet)
    {
        var nameAttr = element.Attribute("name")?.Value
            ?? throw new XsltException("XTSE0010: xsl:item-type requires a 'name' attribute",
                GetSourceLocation(element));
        var asAttr = element.Attribute("as")?.Value
            ?? throw new XsltException("XTSE0010: xsl:item-type requires an 'as' attribute",
                GetSourceLocation(element));

        _nsContext = element;
        var name = ParseQName(nameAttr, element);
        var typeSpec = ParseSequenceType(asAttr, element);
        _nsContext = null;

        stylesheet.NamedTypes[name] = typeSpec;
    }


    /// <summary>
    /// Checks if two xsl:mode elements have conflicting values for a given attribute.
    /// </summary>
    /// <summary>
    /// Combines a repeated xsl:mode declaration with the earlier one: the later declaration
    /// wins for every attribute it states, and the earlier value survives for every attribute
    /// it does not. Presence is read off the element, because an unstated attribute and one
    /// stated at its default value are indistinguishable once parsed.
    /// </summary>
    internal static XsltMode MergeModeDeclarations(XsltMode prior, XsltMode current)
    {
        bool States(string attr) => current.StatedAttributes.Contains(attr);
        var statesAccumulators = States("use-accumulators");
        return new XsltMode
        {
            Name = current.Name,
            StatedAttributes = new HashSet<string>(prior.StatedAttributes.Concat(current.StatedAttributes)),
            Streamable = States("streamable") ? current.Streamable : prior.Streamable,
            WarningOnNoMatch = States("warning-on-no-match")
                ? current.WarningOnNoMatch : prior.WarningOnNoMatch,
            WarningOnMultipleMatch = States("warning-on-multiple-match")
                ? current.WarningOnMultipleMatch : prior.WarningOnMultipleMatch,
            OnNoMatch = States("on-no-match") ? current.OnNoMatch : prior.OnNoMatch,
            OnMultipleMatch = States("on-multiple-match")
                ? current.OnMultipleMatch : prior.OnMultipleMatch,
            Visibility = States("visibility") ? current.Visibility : prior.Visibility,
            VisibilityAttr = States("visibility") ? current.VisibilityAttr : prior.VisibilityAttr,
            UseAllAccumulators = statesAccumulators
                ? current.UseAllAccumulators : prior.UseAllAccumulators,
            UseAccumulatorNames = statesAccumulators
                ? current.UseAccumulatorNames : prior.UseAccumulatorNames,
            UseAccumulatorsAttr = statesAccumulators
                ? current.UseAccumulatorsAttr : prior.UseAccumulatorsAttr,
            Typed = States("typed") ? current.Typed : prior.Typed,
            TypedValueWarnings = States("typed") ? current.TypedValueWarnings : prior.TypedValueWarnings,
        };
    }

    /// <summary>
    /// The attributes among streamable, on-no-match and on-multiple-match that both declarations
    /// state, with different values. Compared as parsed, so streamable="yes" and "true" agree.
    /// </summary>
    internal static IEnumerable<string> ConflictingModeAttributes(XsltMode a, XsltMode b)
    {
        bool Both(string attr) => a.StatedAttributes.Contains(attr) && b.StatedAttributes.Contains(attr);
        if (Both("streamable") && a.Streamable != b.Streamable)
            yield return "streamable";
        if (Both("on-no-match") && a.OnNoMatch != b.OnNoMatch)
            yield return "on-no-match";
        if (Both("on-multiple-match") && a.OnMultipleMatch != b.OnMultipleMatch)
            yield return "on-multiple-match";
    }


    /// <summary>
    /// Parses the arguments of a key() function call in a pattern.
    /// Returns (keyName, valueExpression).
    /// </summary>
    private (string? keyName, XQueryExpression? valueExpr) ParseKeyPatternArgs(string argsStr, XElement context)
    {
        // Split on comma, respecting string literals
        var commaIdx = -1;
        var inQuote = false;
        var quoteChar = '\0';
        var parenDepth = 0;
        for (var k = 0; k < argsStr.Length; k++)
        {
            var c = argsStr[k];
            if (inQuote)
            {
                if (c == quoteChar) inQuote = false;
            }
            else if (c == '\'' || c == '"')
            {
                inQuote = true;
                quoteChar = c;
            }
            else if (c == '(') parenDepth++;
            else if (c == ')') parenDepth--;
            else if (c == ',' && parenDepth == 0)
            {
                commaIdx = k;
                break;
            }
        }

        if (commaIdx < 0)
            return (null, null);

        var firstArg = argsStr[..commaIdx].Trim();
        var secondArg = argsStr[(commaIdx + 1)..].Trim();

        // First argument should be a string literal (key name)
        string? keyName = null;
        if (firstArg.Length >= 2 && (firstArg[0] == '\'' || firstArg[0] == '"') && firstArg[^1] == firstArg[0])
        {
            keyName = firstArg[1..^1];
        }
        else
        {
            return (null, null); // Not a string literal
        }

        // Second argument: parse as an XQuery expression
        try
        {
            var valueExpr = ParseExpr(secondArg);

            // XTSE0340: In a pattern, the second argument to key() must be a literal or variable reference
            if (valueExpr is not (XQuery.Ast.LiteralExpression or XQuery.Ast.VariableReference))
            {
                throw new XsltException(
                    "XTSE0340: The second argument to key() in a pattern must be a literal or variable reference",
                    GetSourceLocation(context));
            }

            return (keyName, valueExpr);
        }
#pragma warning disable CA1031
        catch (XsltException)
        {
            throw; // Re-throw XTSE0340
        }
        catch (Exception)
        {
            return (null, null);
        }
#pragma warning restore CA1031
    }


    /// <summary>
    /// Parses comma-separated function parameter types like "xs:string, xs:integer" or
    /// "xs:anyAtomicType?, item()*". Respects nested parentheses so types like
    /// "function(xs:string) as xs:boolean" are not split incorrectly.
    /// </summary>
    private List<XdmSequenceType> ParseFunctionParameterTypes(string paramsPart, XElement? context)
    {
        var result = new List<XdmSequenceType>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < paramsPart.Length; i++)
        {
            if (paramsPart[i] == '(') depth++;
            else if (paramsPart[i] == ')') depth--;
            else if (paramsPart[i] == ',' && depth == 0)
            {
                result.Add(ParseSequenceType(paramsPart[start..i].Trim(), context));
                start = i + 1;
            }
        }
        if (start < paramsPart.Length)
            result.Add(ParseSequenceType(paramsPart[start..].Trim(), context));
        return result;
    }

}
