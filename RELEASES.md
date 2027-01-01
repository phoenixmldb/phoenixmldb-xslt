# Release History

## 3.4.0 — 2026-12-15

Fixes for `fn:transform`, `fn:path`, `fn:root`, `xsl:map-entry` and the functions that find IDs.
Requires PhoenixmlDb.XQuery 3.4.0 and PhoenixmlDb.Core 2.9.0.

### Breaking — read this when you upgrade

- **The json output method raises SENR0001 for an attribute or namespace node that is not in an
  element** (Serialization 3.1, sequence normalization), in a map, in an array or at the top level,
  whatever `json-node-output-method` is. It wrote the attribute as `n="v"` (with
  `json-node-output-method` text, as its value) and a namespace node as its URI. The adaptive
  method still writes them.
- **`xsl:map-entry` content that mixes text or elements with other items keeps all of it**, in
  order, with each piece of text a text node of its own: `abc<xsl:sequence select="1"/>` gives a
  text node and 1. The text (in a template) and the elements were dropped: it gave `1`. Content
  that is only `<xsl:value-of select="''"/>` gives one zero-length text node, not the empty
  sequence.
- **`xsl:map-entry` with text content gives a text node.** `xsl:map-entry` with content (no
  `select`) that writes only text gives a text node, as XSLT 3.0 requires; it gave a string with
  the text escaped (`a<b` became `a&lt;b`), and characters such as a carriage return were escaped
  too. Content with markup is unchanged.

### Fixed

- **`fn:path` and `fn:root` on a node from another transformation** (for example captured in a
  function item) give the correct result; they could return a wrong path or a wrong node.
- **`id`, `element-with-id` and `idref` find the attributes declared ID, IDREF or IDREFS in the
  internal DTD subset** (the declarations inside the DOCTYPE) of a document the transformation
  reads, also when the DTD declares only the attribute list. `id` and `element-with-id` found only
  the IDs of elements the DTD declares, and `idref` found none. Declarations in an external DTD
  file are not read.
- **A temporary tree (a variable with content and no `as=`) is a document node** when an
  `xsl:function` without `as=` returns it, and when `xsl:map-entry`, `xsl:array` or
  `xsl:array-member` take it with `select=`. A path such as `f()//*` raised XPTY0019; and
  `f() instance of element()` was true, now false (it is a document node).
- **Text content of `xsl:map-entry`, `xsl:array-member` and `xsl:entry` (in `xsl:record`) in an
  `xsl:function`** gives a text node: `path()` and `root()` find it, and `serialize()` with the
  json method escapes it. It gave a value that was not a node, and `serialize()` wrote `&` and `<`
  as they were.
- **The json output method writes a text node escaped**, as its XML serialization (the default
  json-node-output-method) and as `serialize()` does: `<`, `&` and `>` as `&lt;`, `&amp;` and
  `&gt;`, a carriage return as `&#xD;`. It wrote the node's text as it was. With the change to
  `xsl:map-entry` above, this also keeps the JSON output of an entry with text content as it was.
- **`fn:transform` with `delivery-format` raw** could stop with an error about a freed temporary
  tree when its result held a node of another store; that node is now copied.

### Known issues

- A parameter without `as=` whose content mixes text or elements with `xsl:sequence` items gets
  only the items; and an `xsl:with-param` with a sequence type puts elements after the other
  items. Write the content without `xsl:sequence`, or use `select=`.
- In a template, `xsl:entry` (in `xsl:record`) with text content only gives a string, not a text
  node as in an `xsl:function`.
- `fn:transform`: a value in `static-params` is bound as a string, so a static parameter declared
  with a type other than `xs:string` or `xs:untypedAtomic` gets XTTE0590.
- `fn:transform`: `xsl:strip-space` in the called stylesheet is not applied to the `source-node`.

## 3.3.0 — 2026-12-09

Compile a stylesheet once and run it on many threads; functions from the host; nodes from other
stores are read in the store that holds them; typed bindings follow the function conversion rules.
Requires PhoenixmlDb.XQuery 3.3.0 and PhoenixmlDb.Core 2.8.1. Ships `net11.0` next to `net8.0` and
`net10.0`. W3C XSLT 3.0: 37 failing of 11,522 applicable cases (3.2.0: 57 failing of 11,518).

The changes to XPath functions, XQuery Update and serialization that come from
PhoenixmlDb.XQuery 3.3.0 apply here too: see its release notes.

Upgrade PhoenixmlDb.Core, PhoenixmlDb.XQuery and PhoenixmlDb.Xslt together.

### Breaking — read this when you upgrade

- **Typed bindings follow the function conversion rules** (#577, #579). The `select` value of a
  variable or parameter with an `as` type, global or local, and of `xsl:with-param` and
  `xsl:iterate` parameters, is converted as XSLT 3.0 §9.3 says: only untyped values and untyped
  nodes are cast, numbers are promoted, and `xs:anyURI` becomes `xs:string`. Any other mismatch
  is XTTE0570 (XTTE0590 for a parameter). `as="xs:integer" select="'12'"` gave 12; it is now
  XTTE0570. A value for a type derived from `xs:string` (`xs:token`, `xs:NCName`, ...) must be of
  that type; an untyped value is still cast. A global `select` value is checked against its type
  (#570).
- **`as="xs:dateTimeStamp"` is that type** (#583). It took any value. An `xs:dateTime` is now
  XTTE0570; `fn:current-dateTime()` gives an `xs:dateTimeStamp`. A value that the declared type's
  cast rejects is the binding's type error (XTTE0570 or XTTE0590), not FORG0001, and `xsl:iterate`
  initial values are checked.
- **Type names in `as` take the `xs` prefix's binding** (#609), and **`xsl:catch` matches an error
  by namespace, not by prefix** (#608).
- **Names in `as` types are tested by namespace** (this release). An unprefixed element name takes
  `xpath-default-namespace`; `document-node(element(...))`, element, attribute and document names
  in the `as` of variables and templates test the namespace.
- **The limit on calls of templates and functions that are open at one time is an option** (#641):
  `XsltTransformOptions.MaxRecursionDepth` and `XsltTransformer.MaxRecursionDepth`, default 2,500
  (was a fixed 1,200). The XTDE0000 message names the option.
- **`XsltTransformEngine.TransformAsync(XdmNode)` runs in the source node's store** (#665). A node
  of a store other than the engine's is refused.
- **Error codes from `xsl:message terminate="yes"` and `xsl:assert`** (#664):
  `XsltException.ErrorCode` is `phx:LOCAL` or `Q{uri}local`; `fn:error` keeps its namespace;
  `xsl:try` catches the engine's `phx:` codes.
- **The order between trees** (#542, this release): parsed documents precede constructed trees,
  and trees built in one transformation keep the order in which they were built.
- **An `xsl:call-template` of a template name that the stylesheet does not declare is XTSE0650 at
  compile time** (part of #680, which stays open for XPST0008). It was an error only when the
  call ran.
- **`fn:transform` from a query** (this release): `initial-match-selection` is accepted only for an
  apply-templates invocation; `source-node` is the start node; supplied stylesheet parameters are
  converted to their declared types; a result node comes back as a node of the caller's store.

### Added

- **`CompiledStylesheet`** (#610): `CompileAsync`, `Compile`, `BaseUri` and `CreateTransformer`,
  with `XsltCompileOptions`. Compile once and transform on many threads.
- **Host functions** (#678): `XsltHostFunction`, `XsltCompileOptions.HostFunctions` and
  `XsltTransformer.HostFunctions`.
- **`phx:indent-style="saxon-he-10"`** (#499): indented xml and xhtml laid out as Saxon-HE 10.9
  does.
- **`fn:transform` from a query** (this release): `initial-match-selection`, `post-process` and
  `package-name`. A `package-name` location is read only as a `file:` location; a relative one is
  resolved against the base URI.
- **The `xslt` tool**: `--xinclude-root <directory>` turns XInclude on and reads local files only
  below the given folders (this release); `--timing` says what the transformation did (#653).
- **Streaming**: a separate global context item for a streamed source, and XTDE3086 for
  `use="required"` (#573); `phx:XTSE9430` and `phx:XTDE9430` with the streaming fallback
  warning (#582, which stays open).

### Changed

- **A node is read in the store that holds it** (#592, #604, this release). A temporary tree has
  a store of its own (#516).
- **A streamed result is indented and uses the empty-element form when the output says so**
  (#575, #611).
- **XInclude with no resource policy reads only inside the source document's folder** (from
  Core 2.8.0, #679, #681).
- **Requests for `xsl:source-document` and for entities name the stylesheet module as the caller**
  (this release).
- **Schema providers** (this release): a reused transformer starts a new schema provider under a
  new resource policy; a transformer that loads a stylesheet after `CreateTransformer` has a
  provider of its own; the override type check reads union schemas as the resource policy allows.
- **xhtml output**: with `html-version` 5, empty elements are written as `<br/>`, and prefixes are
  normalized (#643). The built-in copy rules declare a namespace once and write an empty element
  as `<e/>` (#624).
- **Text output**: CR, NEL and LINE SEPARATOR in text, and C1 controls, are written as character
  references (#638); CDATA sections for every text of a `cdata-section-elements` element, also
  for the built-in copy rules and in streaming (#623, #625).
- **Performance**: XPath plans are kept across the transformations of a compiled stylesheet
  (#591); faster apply-templates over children and sequence variables (#584, #586–#588, #644,
  #646).

### Fixed

- `document()` raises `fn:doc`'s errors: FODC0002 for a document it cannot read (#637).
- Documents from outside are read with the principal source's reader settings (#627).
- Namespace nodes in an element's content are checked against the element (#628); an attribute
  whose prefix the element bound to another namespace gets a new prefix (#593).
- A stylesheet function returns its items in the order of its body (#645).
- `base-uri()` of `fn:copy-of` and `fn:snapshot` results (#659).
- Streaming: `root()` and document-URI reads stream (#582, #655, #656, #663); an attribute of a
  literal result element that reads the input streams in the rule for the document node (#662);
  a streamed copy declares no namespace that the output has in scope (#660); streamed nodes have
  the URI of the input (#654); a streamed grouping frees its members (#620); `position()` counts
  text, comments and processing instructions (#589); built-in functions are found by expanded
  name (#605).
- `xsl:number value` converts an untyped value, an `xs:float` and a derived integer (#581).
- `function-available()` in a static expression sees the XSLT static functions (#580); a static
  variable keeps its compile-time value (#571).
- `xsl:iterate` gives its body a scope per iteration, and `xsl:break` and `xsl:next-iteration`
  pass through `xsl:try` (#564); the built-in rule applies templates to an array's members (#563).
- A function without a `visibility` attribute cannot be the initial function (XTDE0041) (#565).
- Function coercion converts each argument to the required type (#566); arguments of dynamic calls
  of stylesheet functions are converted as for static calls (this release).
- `current-output-uri()` without `-o` (#561); a `result-document` `href` is escaped before the
  output URI is resolved (#562).
- The `xslt` tool creates the `-o` file when the first output arrives, and moves its output files
  into place only when the whole run succeeds (#574, #578).
- The typed-mode pattern provisions apply when the stylesheet is compiled; keyword-argument calls
  are read as written in the streaming analysis (this release).
- `fn:transform` results: the raw-result wrapper, the result parse under the calling query's
  resource policy and cancellation (this release).
- XSLT's resolver says which collections exist (#418).

### Known issues

- A variable reference that the stylesheet does not declare is XPST0008 only when the reference is
  evaluated, not at compile time (part of #680).
- An error that a node "belongs to a temporary tree that was freed" can stop some transformations,
  and whether it occurs can vary between runs.
- An `xsl:use-package` entry with only a location is not found by the version the package
  declares.
- `fn:transform` with the delivery format `document` can return a string.
- `fn:transform`: a value in `static-params` is bound as a string, so a static parameter declared
  with a type other than `xs:string` or `xs:untypedAtomic` gets XTTE0590.
- `fn:transform`: `xsl:strip-space` in the called stylesheet is not applied to the `source-node`.

## 3.2.0 — 2026-11-18

Requires PhoenixmlDb.XQuery 3.2.0 and PhoenixmlDb.Core 2.6.1. Streamability errors by default, the
package rules of XSLT 3.0 §3.5, and a security update for hosts that use a `ResourcePolicy`. W3C
XSLT 3.0: 57 failing of 11,518 applicable cases (3.1.0: 131 failing of 11,539). The applicable
count leaves out the XSLT 1.0 and 2.0 cases and the cases ruled not applicable
(`scripts/conformance.sh` lists each one with its reason).

The changes to XPath functions and to serialization that come from PhoenixmlDb.XQuery 3.2.0 apply
here too: see its release notes.

### Security: a file that changes between the policy check and the read (GHSA-5wrq-f8xr-54w5)

Only hosts that use a `ResourcePolicy`, and whose allowed roots untrusted parties can write to,
are affected. The library opens a file first, and the policy then judges the path of the file
that is open, as the operating system reports it. A symbolic link put in place of the file, or of
a directory on its path, after the check is not followed. This applies to `fn:unparsed-text` and
`fn:unparsed-text-lines`, `fn:document` and collections, `xsl:source-document`, `xsl:merge`
sources, `fn:stream-available`, `fn:transform`, `xsl:import` and `xsl:include`, and serialization
parameter documents. Content that the host's resource resolver supplies, and locations that the
host maps, do not change. It requires PhoenixmlDb.XQuery 3.2.0 (GHSA-v27x-ffg3-3wqq). See
[GHSA-5wrq-f8xr-54w5](https://github.com/phoenixmldb/phoenixmldb-xslt/security/advisories/GHSA-5wrq-f8xr-54w5).

### Breaking — read this when you upgrade

- **A stylesheet that is not guaranteed streamable gives XTSE3430 by default** (#545). A
  streamable mode, a streamed `xsl:source-document` or a streamable function whose body breaks the
  rules of XSLT 3.0 §19.8 gives XTSE3430 at compile time. 3.1.0 reads the input into a buffer and
  gives no error. Examples:
  - two `xsl:copy-of` of the context node in one `xsl:for-each`;
  - two aggregates over the streamed input in sibling variables;
  - a template rule in a streamable mode whose body is `xsl:call-template`, when the called
    template has no `xsl:context-item use="prohibited"` (§19.8.4.9: the context item has
    navigation usage). To call such a template, ground the node first:
    `<xsl:for-each select="copy-of(.)"><xsl:call-template name="t"/></xsl:for-each>`;
  - SchXslt2 validators built with `schxslt:streamable=true`.

  To run such a stylesheet with a buffer, set `XsltTransformer.StreamingFallback` or
  `XsltTransformOptions.StreamingFallback` (`xslt --streaming-fallback`, #546), or
  `DisableStreaming`. `StreamingFallback` takes precedence over `StrictStreamability`. The message
  of the error names the setting. The setting covers template rules in a streamable mode and
  `xsl:source-document` bodies. The compile-time checks of accumulators, functions with a
  streamability category, attribute sets, merge sources and match patterns do not change. The
  check gives an error only when every rule in its verdict is modelled. `--strict-streaming` does
  not change.
- **A component of a used package is visible only as `xsl:use-package` and `xsl:accept` give it**
  (XSLT 3.0 §3.5.3.2, #548, #538). A stylesheet that uses a component of a package that it does not
  use directly, or a private component of a used package, gives XTSE0650 (template), XPST0017
  (function), XTSE0710 (attribute set) or XPST0008 (variable). To keep the component visible, add
  `xsl:accept` with `visibility="public"` in the package between. A later `xsl:expose` wildcard
  does not change the visibility that an earlier `xsl:expose` gives. A package that is used by two
  paths keeps the wider visibility. Modes are not checked.
- **`xsl:accept` names a function with its arity** (#547). A function name without `#arity`, or a
  name that matches no function of the used package (`p:f#5` with no `f#5`), gives XTSE3030.
  Example: `<xsl:accept component="function" names="my-public-func#1" visibility="public"/>`. An
  `xsl:accept` without `component`, `names` or `visibility` gives XTSE0010. Saxon-HE 12.10 gives
  XTSE3020 for the name without arity; this library gives the code of the specification.
- **An `as=` type name that no schema in scope defines gives XPST0051** (#558). This applies to
  variables, function and template parameters, function results, and inside `array()`, `map()` and
  function types, with or without `?` or `*`, prefixed or not. Example:
  `<xsl:variable name="v" as="nosuch" select="1"/>`. With `fn:transform`, schema imports are not
  loaded, so only `xs:` names are checked there. Saxon-HE 12.10 gives the same code.
- **The `xslt` tool refuses an unknown option and a third argument** (#481): exit code 1 and a
  message. Example: `xslt style.xsl in.xml -d out` gives an error; the option is `--output-dir`.
- **A relative URI with no base URI gives an error** (#485). A stylesheet compiled from a string
  with no base URI does not read from the process working directory. `doc()` gives FODC0002,
  `document()` gives FODC0005, `unparsed-text()`, `unparsed-text-lines()` and `json-doc()` give
  FOUT1170, and `doc-available()` and `unparsed-text-available()` return false. An `xsl:merge`
  source, streamed or not, gives FODC0005 or FODC0002. This applies with and without a resource
  policy. Host-supplied content and mapped locations do not change. To read a local file, set a
  base URI or give an absolute URI. The `xslt` tool sets file base URIs.
- **Indented XML output has the layout of Saxon** (#559). With `indent="yes"` and the xml method,
  an empty element is `<e/>` (3.1.0: `<e />`), and the document element starts on the line after
  the XML declaration. Text directly after the declaration gets no line break. The xhtml method
  keeps `<br />`. The indent width (2 spaces) does not change. A test that compares indented output
  byte for byte must update its expected files.
- **Error codes at compile time:** a static parameter whose default value does not match its type
  gives XTDE0050 (#497); a reserved namespace in `extension-element-prefixes` gives XTSE0085
  (#498); an unknown schema type in `xsl:context-item/@as` gives XPST0008 (#500); `key()` with an
  undeclared key name gives XTDE1260 (#537); an override of a component that is private by default
  gives XTSE3060 (#540). A stylesheet that compiled with one of these errors gets the error.

### Packages

- An unprefixed type name in `as=` names a schema type in the `xpath-default-namespace` (§5.1.2).
  Two union types with the same member types are identical (§3.5.3.3), in any order (#549).
- The schemas of a used package are available at run time. A function parameter of a schema type
  casts an untyped value to that type (#549).
- `use-accumulators` on `xsl:source-document` uses the accumulator of the package that runs the
  instruction (#549).
- Inside a used package, `function-lookup()` finds the functions that the package sees (#534).
- `xsl:accept` does not change a component that `xsl:use-package` overrides (#535).
- A package can override an abstract component that its used package inherits (#539).
- `xsl:original` in an attribute set brings the attribute sets that the original uses (#541).

### Streaming

- A question to the processor in a streamed rule streams (#480): `system-property()`,
  `function-available()`, `element-available()`, `type-available()` and
  `available-system-properties()` read no input. Over 1,000,000 items, an `accumulator-after()`
  total followed by `system-property('xsl:product-name')` peaks far lower than in 3.1.0.
  Reported by Martin Honnen.
- Constant memory over 1,000,000 items:
  - streamed `copy-of(path)` in a variable, and in a sequence such as `(copy-of(path), $x)`:
    far lower than in 3.1.0 (#525);
  - streamed `count(copy-of(path))`: far lower than in 3.1.0 (#532);
  - a streamed nested `xsl:apply-templates`: far lower than in 3.1.0 (#533).
- Streamed `count()` over a path that ends in `text()` or `node()` counts those nodes (#486).
- Streamed `xsl:merge` (#488): a `select` is matched from the document node, a `select` with more
  than one step streams, the documents of one `xsl:merge-source` are merged in key order, and
  merged items keep their ancestors. An input that is not in merge-key order gives XTDE2220
  (#531).
- `xsl:source-document type=` validates the document against the named type (#487).
  `input-type-annotations="strip"` applies to `xsl:source-document` (#527).
- Streamed `copy-of()` and `snapshot()` over a sequence such as `(streamed-path, $x)` give the
  nodes in order (#518). A copy from a streamed snapshot keeps its namespaces in scope (#522).
- A streamed `xsl:for-each-group select="t/copy-of()"` groups only the selected elements (#519).
- A streamed positional predicate on the last step of a path (`ITEM[2]`, `ITEM[1]/@CAT`) selects
  only the elements at that position (#521).
- Nodes that a streamed descendant path selects keep their ancestors, so upward navigation works
  (#524). Streamed attributes have their parent element (#552).
- Streamed accumulators give the same values as the same accumulators over a tree (#528).
- In a streamable mode with `on-no-match="shallow-skip"`, template rules below an unmatched
  element run when a nested `xsl:apply-templates` reads that element (#530).
- The streamability check models `xsl:analyze-string` and `xsl:evaluate`, and a range such as
  `1 to count(.//*)` is not a crawl (#552). A shallow-descent function whose body is not striding
  gives XTSE3430 (#536).

### Serialization and output

- html output writes no whitespace in inline content and minimizes boolean attributes (#502).
- `xsl:map-entry` content gives nodes, and the json method escapes the solidus (#503).
- An initial template, mode or function name keeps its namespace (#504).
- `use-character-maps` on `xsl:output` concatenate in import precedence order (#506).
- The adaptive principal result keeps item order and adaptive forms (#507). The principal result
  uses the unnamed `xsl:output` (#508). `xsl:result-document` applies its own serialization
  attributes (#511).
- A version 1.0 stylesheet keeps the xml method for an XHTML `<html>` root (#509).
- Text that precedes a comment or processing instruction stays outside it (#510).
- One result writer does the HTML and XHTML prefix removal, empty and void element forms, the
  Content-Type meta element and indentation in one pass (#496). html `indent="yes"` does not
  size a buffer for the whole result (#484).
- Of two attributes with one expanded name, only the last is written (XSLT 3.0 §11.3, #553).

### Also in this release

- `xsl:attribute type=` keeps its type annotation inside an element under construction (#483).
  `as="attribute(N, T)"` checks T: an attribute that is not of type T gives XTTE0570.
- `type-available()` knows the types of an imported schema (#489). An attribute value template
  or a text value template uses the typed value of a schema-typed node (#490).
- `format-number()` formats the exponent part of a picture (#491).
- The string value of an `xsl:document` result does not include comments and processing
  instructions (#492).
- `xsl:copy-of` does not copy a default-namespace undeclaration (`xmlns=""`) to a new parent
  (#493).
- `element(name)` in a kind test uses `xpath-default-namespace` (#495).
- Parameter and variable bodies: a literal result element in an `xsl:param` or `xsl:with-param`
  body gets the default namespace in scope (#512); `xsl:text` and elements together in a parameter
  body are all kept, in order (#513); attributes from an attribute set stay on their element in a
  variable body (#514). A local `xsl:param` or `xsl:with-param` whose body is only text gives a
  document node, as `xsl:variable` does (#515). A parameter body now has its own namespace
  scope, as a variable body has, so when its value is copied into an element that already
  declares a namespace (`<xsl:copy-of select="$p"/>`), the copied elements do not declare it
  again (#512). The result is the same after canonicalization; only the serialized bytes change.
- `generate-id()` gives a different id for each node (#517). The form of an id changes.
- `fn:analyze-string()` returns an element with no parent, so `analyze-string($s, $re)/*` works,
  and `parse-xml-fragment("<b/><c/>")/*` gives two elements (#554).
- A global `xsl:variable` whose body is text, and a variable with `as="text()"`, decode character
  and entity references: `&amp;amp;` gives `&amp;` (#555).
- `xsl:catch` of an error raised inside an `xsl:function` keeps the items that the `xsl:try` body
  writes ahead of the error (#556).
- An attribute pattern with two or more predicates matches (#552).
- DocBook xslTNG output equals the expected output of its test suite in the cases that the
  release gate samples, except for the timestamp.

### `xslt` tool

- Runs on PhoenixmlDb.Xslt 3.2.0 and PhoenixmlDb.XQuery 3.2.0. Includes the fixes for
  GHSA-5wrq-f8xr-54w5 and GHSA-v27x-ffg3-3wqq.
- `--streaming-fallback` (#546). An unknown option or a third argument is an error (#481).

## 3.1.0 — 2026-11-12

Requires PhoenixmlDb.XQuery 3.1.0 and PhoenixmlDb.Core 2.6.0. A limit on the length of built
strings, and streaming that holds memory flat for more stylesheets. W3C XSLT: 131 failing of
11,539, measured on a host in UTC (3.0.0: 132).

### New: a limit on the length of a built string

`XsltTransformOptions.MaxStringLength` and `XsltTransformer.MaxStringLength` (`int?`, default
`null`: no limit) set the longest string, in UTF-16 code units, that one operation may build. Over
the limit is `FOER0000`.

- XPath expressions apply it through `QueryExecutionLimits.MaxStringLength`: `concat`,
  `string-join`, `||` and the other string builders.
- XSLT instructions that join values into one string apply it too: `xsl:value-of`, the content of
  `xsl:attribute`, `xsl:comment`, `xsl:processing-instruction` and `xsl:namespace`, and attribute
  and text value templates.
- `fn:transform` passes the limit to the transformation it starts, in both directions.

`MaxOutputSize` limits only the serialized result. A stylesheet, or a Schematron schema compiled to
one, can build a very large string from no input, faster than a time limit can cancel it. A host
that runs untrusted stylesheets sets both limits.

### New: `XsltTransformer.LastTransformStreamed`

A streamable stylesheet does not always stream: an entry at a named template or a function, and a
rule for the document node that the streaming pass cannot answer, read the input whole. The
read-only property tells whether the last transformation streamed. The `--timing` label of the
CLI comes from it.

### Streaming

- **The `TextReader` overloads stream** (#464): with a streamable initial mode, they read from the
  reader as the `Stream` overloads do. The CLI writes standard output as the result is produced:
  `sum(root/item)` over 4 million items uses far less memory than 3.0.0.
- **A streamed `xsl:source-document` with `use-accumulators="#all"` runs the accumulators.** In
  3.0.0 the values on streamed elements were those of an empty tree, with no error.
- **`accumulator-after()` of the document node streams** (#461): after `xsl:apply-templates`, and
  as the only read of the input. 3.0.0 read the input into a tree, with memory growing with the input.
- **A leading `/` in a rule for the document node is that node** (#468): in a `match="/"` rule,
  `sum(/root/item)`, `sum(//item)` and `count(/root/item)` stream, with memory far below
  that of 3.0.0.
- **An aggregate over a value computed from each element streams** (#462).
- **With a caller's writer** (#472): `method="json"` output reaches the writer, and a source with
  strict or lax validation is read whole and validated as a tree.

### Other behaviour

- **`fn:function-lookup` inside `xsl:evaluate` raises XTDE3160 for the XSLT-defined functions**, as
  a direct call does (XSLT 3.0 §10.4.1; W3C evaluate-048). A `function-lookup#2` item made in the
  stylesheet keeps the stylesheet's context.
- A failure deep in recursion returns quickly.
- The remarks of `TransformAsync` say that completing its task needs a free thread-pool thread.

### Repository

No package change: the conformance run measures the XSLT suite only (QT3 is measured in
phoenixmldb-xquery), and the tests wait with `Task.WaitAsync` (CA2027).

## 3.0.0 — 2026-11-04

Requires PhoenixmlDb.XQuery 3.0.0 and PhoenixmlDb.Core 2.6.0. Tail calls, a large drop in W3C
failures, package checks, and typed results. W3C XSLT: 132 failing of 11,539, measured on a host
in UTC (2.9.0: 216). One of the 132 is a known defect in the test (accumulator-073). date-014
assumes UTC, and it fails on a host in another timezone.

### Security: CPU use of XPath compilation with untrusted expressions (GHSA-6342-6rv2-xj9j)

Only hosts that compile stylesheets or `xsl:evaluate` expressions from untrusted parties are
affected. With PhoenixmlDb.XQuery 3.0.0, a chain of `=>` arrows compiles in linear time, and a
long chain of predicates compiles much faster. See
[GHSA-6342-6rv2-xj9j](https://github.com/phoenixmldb/phoenixmldb-xslt/security/advisories/GHSA-6342-6rv2-xj9j)
for the details and workarounds.

### Breaking — read this before upgrading

- **The namespace sets of three AST types are read-only.** `XsltElement.InScopeNamespaces`,
  `XsltAttribute.InScopeNamespaces` and `XsltLiteralResultElement.NamespaceDeclarations` are
  `IReadOnlyDictionary<string, string>`, not `Dictionary<string, string>`. Equal sets in a module are
  one shared object (#403), so a write to one would change every instruction that shares it. Code
  that reads them, or sets them with a `Dictionary`, compiles as before; code that changes them, or
  takes them as a `Dictionary`, does not, and the change is binary-breaking.
- **`as="element(N, T)"` checks the type annotation** (#438): a stylesheet that declares a wrong
  type in this form can fail where it did not. See "Types and validation".
- **A `document-node(element(N, T))` pattern tests the type of the document element**
  (xquery#276, #412): a rule for a schema type does not match a source that is not validated. See
  "Types and validation".
- **PhoenixmlDb.XQuery 3.0.0 has its own behaviour changes**, for example XPDY0130 for an expression
  nested too deeply for the stack, and FODC0005 for a colon in the first segment of a relative
  `fn:doc` reference. See the PhoenixmlDb.XQuery 3.0.0 notes.

### Packages

- **`xsl:override`: an overriding function or template belongs to the using package** (#441), so
  its `key()`, `format-number()` and output names resolve there.
- **A global variable or parameter of a library package has no context item** (#444): a path from
  it is XPDY0002.
- **`default-mode` is a use of the mode it names** (#440): with `declared-modes="yes"`, an undeclared
  mode is XTSE3085.
- **A used package's template is private unless an `xsl:accept` rule raises it** (#454): such an
  initial template is XTDE0040.
- XTSE3087 compares the declared types of `xsl:global-context-item`, and whitespace in `as` is not
  significant; XTSE3051 covers a function that is accepted and overridden (#451).
- XTSE3022 for `xsl:expose component="*"` with an explicit name; XTSE3060 for overriding a private
  or final variable (#452).

### Types and validation

- **`as="element(N, T)"` checks the type annotation** (#438) for local variables, global `select`
  variables and parameters, and excludes a nilled element for `element(N, T)`. A template with `as`
  keeps the annotation on its result. **Stylesheets that declare a wrong type in this form can fail
  where they did not.** `attribute(N, T)` keeps the untyped test (known issue #439, open).
- XTTE0950 for namespace-sensitive content under `validation="preserve"` (#437).
- **A `document-node(element(N, T))` or `document-node(element(*, T))` pattern tests the type of
  the document element** (xquery#276, #412). 2.9.0 ignores the type, so such a rule matches every
  document, also one that is not validated. In 3.0.0 a document that is not validated does not match
  a rule for a schema type, and the transformation can give other output. Validate the source
  (`XsltTransformer.SourceValidation`, or the CLI option `--validation strict`) to get the typed
  match. W3C match-142, 143, 159, 160, 161, 163, 201 and 202, with a validated source.
- **`xsl:copy-of copy-accumulators="yes"` with validation keeps the source's values** (#443).

### Static expressions

- **Static expressions keep XPath number types** (#450): literals keep their type, and arithmetic
  uses the XPath rules, so `1 div 0` in a shadow attribute is FOAR0001. An arithmetic or cast error
  in a static expression is a static error with that code. A static variable or parameter with
  `select` and content is XTSE0620.

### Streaming

- **`deep-equal` and `index-of` operands that read the input are buffered** (#447).
- **Attributes keep their namespace in nodes built from the streaming pass** (#456): a streamed copy
  of `xml:lang` stays `xml:lang`.

### Other behaviour

- **A source too deep for the stack is a catchable error** (#458).
- **A one-slash `file:` schema location is absolute** (#396).
- **Accumulators: a failure inside a node is the after-value of its ancestors** (#442).
- XPTY0004 for an empty `xsl:map-entry` key (#446).
- XTSE0020 for an invalid literal `schema-aware` value on `xsl:evaluate`, and XTDE0030 for a computed
  one (#453).
- FOTY0015 for `fn:deep-equal` on function items, including inside arrays and maps; FOXT0002 for an
  unreadable `fn:transform` stylesheet-location; XTSE0220 for an inline `xs:schema` that does not
  compile (#455).
- MessagePack 2.5.307 in the language server, for GHSA-qhrr-8q5h-9q3h (#408).

### Also in this release

- **Tail calls of stylesheet functions** (xquery#296). A call to a stylesheet function in tail
  position of a stylesheet function's body (the select of the xsl:sequence the body evaluates
  last, also in the chosen xsl:choose / xsl:if branch, and there the then/else of an if) runs as
  the caller's next iteration instead of nested, when the callee has the caller's `as` type.
  Tail recursion, direct or mutual, is no longer limited by the recursion depth (XTDE0000 at
  1,200): a million iterations now complete. Not tail calls, and still limited: a call
  whose result is used, one inside xsl:try, a call of or from a memoised (`cache="yes"`,
  `new-each-time="no"`) or streamable function. A string walked with `substring($s, 2)` is passed
  as a slice where the parameter is untyped or `xs:string`: a 100,000-character walk is linear.
  The trace listener reports each iteration as a call, as before. An infinite tail
  recursion now runs until the transformation is cancelled, as a loop does.

- **XPath evaluations reuse their query context** (xquery#294): each used to make a new one, with
  its stacks and scope; a small pool now keeps them for the next evaluation, reset, and never one
  a function item keeps. `iso_dsdl_include` over one validator: lower allocation and slightly less time;
  W3C evaluate-010: lower allocation. Output unchanged.

- **A template parameter declared `as="xs:string"` also holds a slice** (xquery#293): the walk
  of xquery#287 is linear for it too (a 100,000-character walk: much faster, and it allocates far
  less). A type derived from xs:string still casts the value.

- **The element test inside `document-node()` in a step is applied** (xquery#292). In a step such
  as `self::document-node(element(N))` or `child::document-node(element(*, T))`, the element test
  is matched against the document element, with the prefixes of the stylesheet. In 2.9.0 it was
  ignored, and the step matched every document node. An undeclared prefix in that inner test is
  XPST0081.

- **A template walking a string one character at a time is linear, not quadratic** (xquery#287).
  An `xsl:call-template` parameter bound to `substring(...)`, without an `as` type, holds a slice of
  the original string instead of a copy of its rest; `substring`, `string-length` and `starts-with`
  read the slice, and any other use of the parameter sees an ordinary string. The ISO Schematron
  skeleton's `sch-check:xpath-wf` walks every XPath this way: `iso_dsdl_include` over one validator
  allocates far less and runs faster; output byte-identical.

- **New: `XsltTransformer.DocumentValidation`** (`XsltTransformOptions.DocumentValidation`).
  With `Strict` or `Lax`, the documents a transformation reads with `fn:doc`, `document()` and
  `fn:collection` are validated against the transformer's schemas as they are read, as Saxon's
  `-val` does: their nodes have the schema's type annotations, and a document that is not valid
  fails the transformation (XTTE1510, XTTE1515). Null, the default, reads them untyped as before;
  `SourceValidation` still governs the principal source only. W3C validation-2001, validation-2002.

- **`xsl:evaluate` parses each target expression once per transformation** (#405): an instruction
  that evaluates the same text again reuses the expression it parsed and checked, where its
  namespace bindings are its own (no `namespace-context`). W3C evaluate-010, which evaluates two
  strings 100,000 times, is faster than before; the output is the same.

- **In `xsl:override`, an `xsl:param` may override an `xsl:variable` of the used package, and an
  `xsl:variable` an `xsl:param`** (XSLT 3.0 §3.5.3.4): the overriding parameter takes the value
  the caller supplies. It was looked for among the parameters only and dropped. An overriding
  variable or parameter must declare the type of the one it overrides: XTSE3070. W3C
  override-v-007, override-v-008, override-v-009.

- **A stylesheet function's parameter applies the function conversion rules to `xs:string` and the
  types derived from it**: a node is atomized, and an untyped value cast to the declared type, so
  `as="xs:NMTOKEN"` holds an xs:NMTOKEN and `as="xs:string"` an xs:string, not the node. A value of
  xs:string itself for a derived type is XPTY0004, as the rules (and Saxon) say.

- **`xsl:merge-source` with `validation` or `type` validates each document `for-each-source` reads**
  (XSLT 3.0 §15.3), and the merged items have the schema's type annotations. Both attributes were
  refused as "schema validation not supported". Without `for-each-source` they are XTSE0020. A
  validated source is read into a tree, not streamed. W3C merge-049, merge-051, merge-054.

- **A variable with no `as` whose content is a validated document or element keeps the type
  annotations** (XSLT 3.0 §9.4: the content of the implicit document node is copied with its
  annotations unchanged). Its content was written as text and read again, untyped, so
  `<xsl:variable name="d"><xsl:document validation="strict">…</xsl:document></xsl:variable>` gave
  untyped nodes. W3C si-copy-101/102/105, si-copy-of-102/105, si-document-101/102/105, streamable-009.

- **A literal result element built with `validation="strip"`, the default, strips the type
  annotations of everything in it** (XSLT 3.0 §25.4.1), including a child given a type with
  `xsl:type` and validated before it. The child kept its annotation, so `element(*, T)` matched it
  inside an untyped parent. W3C match-173.

- **An element or attribute validated against a union type has the union as its annotation** (with
  PhoenixmlDb.Core's change), so `element(*, xs:decimal)` no longer matches an element declared as
  a union of xs:integer and another type: the rule for the union is chosen. W3C match-195,
  match-197, match-211.

- **A variable or parameter whose `select` gives an untyped node or a string, with `as` a type derived
  from xs:string (`xs:NMTOKEN`, `xs:ID`, `xs:token`, `xs:Name`, ...), holds a value of that type.** The
  value matched the xs:string the type is reduced to and was kept as a plain string, so
  `$v instance of xs:NMTOKEN` was false. W3C as-1902.

- **A template with `as="schema-element(N)"` or `as="schema-attribute(N)"` returns the element or
  attribute.** The type was taken for an atomic one, so the node was atomized and its value written
  as text: an attribute a template returned did not reach its parent element. W3C as-1812, as-2905,
  as-3504, as-3601, as-3701.

- **A sequence constructor whose type is a sequence of atomic values gives one value for each text
  node it makes** (XSLT 3.0 §9.4): a variable, a parameter or a template with `as="xs:string*"`,
  `as="xs:anyAtomicType+"` and the like. Its text was written into one buffer, so two `xsl:value-of`
  gave one value of the two strings joined, and a template's values were written with no space
  between them. W3C as-1801, as-1803, as-2601.

- **`schema-element(E)` in a pattern matches the elements of E's substitution group** (XPath 3.1
  §2.5.5.3). The pattern was matched by the name E, so a member of the group with another name
  never reached the test of its declaration. W3C match-179, match-199, match-200.
- **The default priorities of kind tests are those of XSLT 3.0 §6.5**: 0.25 for `schema-element(E)`,
  `schema-attribute(A)`, `element(E, T)` and `attribute(A, T)`; 0 for `element(*, T)` and
  `attribute(*, T)`; and for `document-node(...)` around an element test, that test's. The first
  four were 0, `element(*, T)` and `attribute(*, T)` were −0.25, and `document-node(element(E))` was
  −0.5. A rule with no `priority` attribute may now be chosen over another rule where it was not.
- **A pattern step with the parent axis is XTSE0340** (XSLT 3.0 §5.5.2): `match="/.."` and
  `match="parent::a"`. Such a rule was compiled and matched nothing. `..` in a predicate is allowed.
  W3C match-213.

- **The indentation pass grows its buffer in chunks** (#401). Sized for the whole result, it was one
  large-object-heap array, which only a full collection frees: the committed heap of the
  Schematron compile of one validator rose on Linux, and the peak private commit rose slightly
  on Windows, against 2.9.0. It is back to the 2.9.0 level.
- **`on-no-match="deep-copy"` keeps type annotations**: its built-in rule is
  `xsl:copy-of select="." validation="preserve"` (XSLT 3.0 §6.7.2). An element or attribute it
  copied into a variable was untyped. W3C match-262, match-263.
- **In a mode with `typed="strict"` or `typed="lax"`, a declared element name in a pattern means
  `schema-element(E)`** (XSLT 3.0 §6.6.1): only an element validated against that declaration
  matches the first step of the pattern. It was matched by name. W3C match-220 and match-221, with
  the XQuery change for elements validated against a type.
- **The in-scope namespaces of each stylesheet element are worked out once** (#401). Each instruction
  and XPath expression walked its ancestors' attributes for them. For a generated Schematron
  validator of 2.3 MB, a compile now allocates less than before.
- **`suppress-indentation` with the html method matches names as HTML does** (#400, which stays open). An element in no
  namespace or the XHTML namespace is matched by local name without case; any other element by its
  expanded QName, its prefix resolved through the namespace declarations of the output. The names
  were matched by local name only and with case, so `suppress-indentation="div"` also suppressed
  `x:div` in another namespace, and `"DIV"` did not suppress `<div>`.
- **`indent="yes"` for the xml and xhtml methods is one streaming pass** (#400, part 1; the issue stays open). The result
  was read into an `XDocument` and written again, then the text was passed over once more for
  `suppress-indentation`. It now goes once through an `XmlReader` and `XmlWriter`, with the same
  bytes; the pass allocates much less for a 1.8 MB result.
  `suppress-indentation` now names elements by expanded QName (Serialization 3.1 §7.1): it matched
  local names only, so `suppress-indentation="p"` also suppressed `x:p` in another namespace. An
  element keeps the prefix it has in the result tree; the `XDocument` pass could change it where
  two prefixes were bound to one namespace.
- **The `xslt` CLI can validate the source: `--validation strict|lax`** (also `--val:strict`,
  `--val:lax`), which sets `XsltTransformer.SourceValidation` (#398). The source's nodes then have
  the type annotations of the schemas the stylesheet imports; an invalid source is XTTE1510 (strict)
  or XTTE1515 (lax). Without the option the source stays untyped, as before.
- **A validated copy of a document keeps its type annotations in a temporary tree.**
  `xsl:copy-of` of a document node with a `validation` attribute was written as text and read
  again, so the copy was untyped and `id()` and `idref()` found nothing in it. With
  `validation="strip"` or `"preserve"`, a copy now keeps the is-id and is-idrefs properties
  (XSLT 3.0 §25.4.1); it cleared them. W3C copy-5031..5034.
- **A function value runs as the module that made it.** `unparsed-text`, the other text
  functions, `static-base-uri`, `stream-available` and `fn:transform` read the stylesheet's
  current position. So a closure, a partial application or a named reference made in one module and
  called in another resolved a relative location against the caller's base URI, and
  `ResourceRequest.ModuleUri` named the caller. Requires the XQuery change of the same name.
- **An `xml:base` in a stylesheet module that is not a URI is XTSE0020**; it left the
  transformer as a `UriFormatException`. `file:/path` (one slash) is read as `file:///path`.
- **`fn:transform` turned off by the resource policy raises FOXT0004** ("the XSLT
  transformation has been disabled", F&O 3.1); it raised FOXT0001, which means no suitable
  XSLT processor.

## 2.9.0 — 2026-10-15

Requires PhoenixmlDb.XQuery 2.9.0 and PhoenixmlDb.Core 2.5.0. The processor is schema-aware by
default; the complete streamability analysis of the specification; streamed results that were
wrong are right; validation in variables and the XSLT error codes.

**W3C XSLT 3.0: 216 failing of 11,539.** From this release the conformance runner measures a
schema-aware processor, so the suite includes about 700 schema-aware cases that the run for 2.8.0
(131 failing of 10,839, as a basic processor) skipped. When the runner first measured the
schema-aware suite it was 437 failing; the schema work in this release brought it to 216. The two
figures are not comparable.

### Dates and times

- **The implicit timezone is a setting of the transformation**: `XsltTransformer.ImplicitTimezone`
  and `XsltTransformOptions.ImplicitTimezone`. It is the timezone a date, time or dateTime with
  none of its own is taken to be in (comparison, `xsl:sort`, `xsl:for-each-group`, `key()`),
  and the timezone of `current-dateTime()` and `implicit-timezone()`. Unset, it is the timezone
  of the machine as before; `TimeSpan.Zero` gives the same result on every machine.
  Transformations that run at the same time each have their own. Static expressions are
  evaluated when the stylesheet is compiled, in the timezone in effect then.
- **`key()` finds dates and times as `eq` compares them.** A dateTime with no timezone was
  taken to be in UTC, and a date or a time matched only one written with the same timezone.

### Schemas

- **A pattern that names a type matches by the type.** `element(*, T)`, `element(N, T)`,
  `attribute(N, T)`, `schema-element(N)` and `schema-attribute(N)` in a match pattern were
  parsed and the type not used, so the rule matched every node of the name. The type is now
  tested as `instance of` tests it; the test does not count as a predicate for the default
  priority.
- **`as="xs:int"`, `as="xs:NMTOKEN"` and the other derived built-in types are checked and
  cast as that type**: they were reduced to their base type, so a parameter `as="xs:int"` held
  a plain `xs:integer` and `$p instance of xs:int` was false.
- **`xsl:source-document validation="strict"` or `"lax"` validates the document it reads**,
  which then has the type annotations of the schema; the attribute was ignored. Such a
  document is read into a tree and not streamed.
- **`xsl:with-param select=` with an atomic `as=` type atomizes the nodes it selects** to
  their typed values; the nodes were passed on, so `$p instance of xs:int` was false.
- **`as=` may name an atomic type that a schema defines** (`as="my:partNumber"`); it was
  taken for `item()`, and the value kept the node it was selected as.
- **`xsl:copy-of validation="strict"` of an element from another document, in a variable**,
  validates the copy; such a copy was kept as it was.
- **A pattern may start with `element-with-id()`, or with `id()` given a second argument**
  (XSLT 3.0 §5.5.2); `element-with-id` was XTSE0340, and the second argument of `id` was
  read as part of the value.
- **`id()` finds an element of type `xs:ID` by the ID it holds**; only ID attributes were
  looked at.
- **A global `as="document-node()"` made by a validated `xsl:document` keeps its type
  annotations**; it was read again from its text, untyped.
- **`fn:copy-of`, `fn:snapshot` and `xsl:copy-of validation="preserve"` keep the type
  annotations of what they copy**; the copies were untyped, and a copy of a nilled element
  was not nilled.
- **An element validated as it is built in a typed variable keeps its annotations** when part
  of its content was copied in (`xsl:copy-of select="@*"`); the variable was read again from
  its text, untyped.
- **`xsl:result-document validation=` with no `href` validates the principal result as a
  document** (one element child, ID uniqueness); only a secondary result was validated.
- **`json-to-xml` with `validate: true()` gives a typed tree**, validated against the built-in
  schema for the XML representation of JSON; it was FOJS0004, as for a processor that is not
  schema-aware.
- **`XsltTransformer.PrincipalResultTree`** (new): the principal result as a tree with the
  type annotations that validation gave it, when the whole result was validated as it was
  built; the result was available only as text, and the text read again is untyped.
- **`xsl:attribute name="xml:lang"` (and `xml:space`, `xml:id`) with validation** is validated
  against the schema of the XML namespace; the `xml` prefix was not resolved (XTTE1512).
  `id()` finds `xml:id` in any tree, a temporary one included.
- **A strictly validated element with no declaration but an `xsi:type`** is validated against
  that type; it was XTTE1512.
- **A source whose DTD declares the entities its `xs:ENTITY` attributes name** is valid; each
  such value was "Reference to an undeclared entity".
- The base-URI marks a temporary tree's text carries are no longer seen by validation, which
  refused them as undeclared attributes.
- **`xsl:copy-of` of a document node with validation validates it as a document**: duplicate
  IDs and dangling IDREFs are XTTE1555; its content was validated as a fragment.
- **`lang()` is streamable** in a template of a streamable mode; under strict streamability
  it was XTSE3430.
- **`xsl:for-each select="head(//x)"`** (or `exactly-one`, `zero-or-one`) with a consuming body
  is streamable: one node at most is striding. Under strict streamability it was XTSE3430.
- **`xsl:evaluate schema-aware="yes"` may name a schema type with a prefix of the stylesheet**;
  the prefix was unbound (XPST0081). Without `schema-aware` such a type is XTDE3160.
- **The errors of the `type` attribute**: `type` with `validation` is XTSE1505; a `type` that
  is not an EQName or uses an undeclared prefix is XTSE1520 (it was XTSE0280);
  `xsl:attribute type=` naming a complex type is XTSE1530; a new attribute validated against
  `xs:QName` or `xs:NOTATION` is XTTE1545.
- **Typed modes**: a mode with `typed="no"` refuses a typed element or attribute (XTTE3110);
  a mode with `typed="strict"` refuses a rule whose pattern names an undeclared element
  (XTSE3105).
- **The name in `attribute(name, T)` of a pattern is not in `xpath-default-namespace`**; it
  was put there, so the rule matched the attribute of that namespace.
- **A `group-by` key that is a validated node is its typed value**; its string value was used,
  so `1.0` and `1` of type `xs:decimal`, or NOTATION values written with different prefixes,
  were separate groups.
- **`type="xs:untyped"` asks for no validation**; it was validated against `xs:untyped` and
  refused. An element typed `xs:untypedAtomic` may not have element children (XTTE1540).
- **`default-validation` other than preserve or strip is XTSE0020**; `strict` was XTSE1660.
- **An invalid `xsi:type` is XTTE1510** under lax validation too; it was XTTE1515.
- **A variable or parameter `as="schema-attribute(N)"` (or `schema-element(N)`) holds the node
  its body makes**; it was built as a temporary tree, and a document node cannot hold an
  attribute (XTDE0420).
- **A global variable with a schema-defined atomic `as=` type casts an untyped value to it**;
  it held the string.
- **`xsl:copy-of validation="preserve"` keeps annotations when it copies into a tree** too.
- **`fn:nilled` is true for a validated element with `xsi:nil="true"`**; it was always false.
- **`xsl:copy-of` of a document node with `validation="strict"` or `"lax"`, in a variable,
  validates the copy as a document**; it was kept untyped.
- **`xsl:value-of` of a validated node gives its typed value**: an element of type
  `xs:decimal` with the text `  1.10  ` gives `1.1`.
- **`input-type-annotations="strip"`** takes the type annotations away from a validated
  source; it was ignored.
- **An attribute made with `type=` or `validation="strict"` has its type annotation**, in a
  variable; it was validated and left untyped.
- **A global variable with no `as` keeps the annotations of what was validated in it**; it was
  built from its text, which is untyped.
- **A pattern may name an element or attribute called `union`** (`my:union`, `@union`): the
  name was taken for the union operator.
- **An inline schema with no target namespace is loaded.** An `xs:schema` child of
  `xsl:import-schema` with no `namespace` attribute was taken for the empty form of the
  declaration and skipped: validation against it found no declaration, and strict validation
  passed with nothing checked.
- **What a failing global variable wrote is not in the result.** A global variable whose body
  failed after it had written something, and that nothing used, left that output ahead of the
  result.
- **The processor is schema-aware by default.** A `type` attribute and
  `validation="strict"` are accepted in a stylesheet with no `xsl:import-schema`, and validate
  against the built-in types and the schemas of the schema provider; they were refused with
  XTSE1660. `system-property('xsl:is-schema-aware')` is `yes`. **A stylesheet that relied on
  XTSE1660 now compiles.** `XsltTransformer.SchemaAware = false` gives the behaviour of a basic
  processor again.
- **A validated element is not held to the ID constraints of a document.** An element with
  `[xsl:]validation` that had the same ID twice, or an IDREF to no ID, was refused. Those
  constraints are applied to a document that is validated (XTTE1555), and not to an element
  (XSLT 3.0 §25.4.1).
- **A mode with `typed="yes"` processes typed nodes** (XTTE3100). The check was in the built-in
  template rule only, and refused every element and document node, a validated one too. It is
  now made where `xsl:apply-templates` selects a node, and is about the type of the node: an
  element or attribute of type `xs:untyped` or `xs:untypedAtomic` is refused, whatever rule
  would match it.
- **A typed node bound with an atomic `as` type keeps its type.** With a validated source,
  `<xsl:variable name="v" select="elem" as="xs:int"/>` for an element of type `xs:int` held a
  plain `xs:integer`: the string value of the node was converted, not its typed value, so
  `$v instance of xs:int` was false.
- **The source document can be validated**: `XsltTransformer.SourceValidation` and
  `XsltTransformOptions.SourceValidation` (`Strict` or `Lax`). The source is validated against
  the schemas of the transformer's schema provider before the transformation; a source that
  is not valid fails it, and the stylesheet sees typed nodes
  (`. instance of schema-element(o:order)`, `data(@n) instance of xs:integer`, a mode with
  `typed="yes"`). Unset, the source is untyped as before. A validated source is built into a
  tree and not streamed.
- **A type of a schema with no target namespace can be named** (#359). A type name with no
  prefix is a type in the default namespace for elements and types (`xpath-default-namespace`,
  or no namespace): `'7' castable as small`, `cast as`, `instance of`, `treat as` and `as="small"`
  were XPST0051 for a type `small` of an imported schema with no target namespace.
- **An imported schema is compiled once for all transformers** (#355). The default schema
  provider of `XsltTransformer` took nothing from the cache of compiled schemas, because it
  holds the schema of the XML namespace; each `XsltTransformer` read and compiled every
  `xsl:import-schema` again. A schema from files is now compiled once and used until one of
  its documents changes. Needs PhoenixmlDb.XQuery with `XsdSchemaProvider.KnowsXmlNamespace`.
- **`xsl:with-param` with a body and a declared type of one node passes that node** (#358).
  `<xsl:with-param name="p" as="element()"><e/></xsl:with-param>` passed a temporary tree, so
  the receiver had a document node and `$p instance of element()` was false. Character content
  with `as="text()"` or `as="node()"` is passed as a text node. W3C XSLT 3.0: 122 failing (was
  123).
- **An element built in a variable, a parameter or a function is validated** (#353). An
  element with `[xsl:]validation="strict"` or `"lax"` was validated only on its way to the
  principal result. Built in a variable it was not validated: invalid content passed, and the
  element had no type annotation, so `$v instance of schema-element(o:order)` and
  `$v/o:qty instance of element(*, xs:integer)` were false for valid content. It is now
  validated where it is built, and the variable holds the validated element. Needs
  PhoenixmlDb.XQuery with host prefixes in kind tests (`schema-element(o:order)`).
- **The `type` attribute validates against the type** (#354). `type` on `xsl:element`,
  `xsl:document` and `xsl:result-document`, and `xsl:type` on a literal result element, were
  read and dropped. The node is now validated against the named type, whatever is declared
  for its name; a node that is not valid is XTTE1540, and a type that no imported schema
  declares is XTSE1520. In a variable the element has the type, and its content is typed.
- **`type` on `xsl:attribute`, `xsl:copy` and `xsl:copy-of`** (#364). The value of a
  constructed or copied attribute is checked against the simple type (XTTE1540). A copied
  element, and each of several, is validated against the type. An attribute that is copied
  with a complex type is XTTE1535. A stylesheet with `type` on `xsl:copy` or `xsl:copy-of` was
  refused when it was compiled.
- **A document node that is validated must have one element child** (XTTE1550), and must
  satisfy the constraints on ID and IDREF (XTTE1555), for `xsl:document` and
  `xsl:result-document` with `validation` or `type` (XSLT 3.0 §25.4.2). A validated document
  with two elements, or with text beside its element, was accepted.
- **A validation failure has the error code of XSLT** (#354): XTTE1510 for
  `validation="strict"` and a node that is not valid, XTTE1512 for `validation="strict"` and
  no top-level declaration, XTTE1515 for `validation="lax"` and a node that is not valid
  (XSLT 3.0 §25.4.1). The code was XQDY0027, which belongs to XQuery's `validate` expression,
  so `xsl:catch errors="err:XTTE1510"` did not catch the error. **A stylesheet or a host that
  tests for XQDY0027 must test for the new codes.**

### Streaming

- **A template rule of a streamable mode gave wrong output for ordinary bodies, with no error**
  (#340). A body that reads the children of the matched element with no instruction to walk
  them (a variable, a conditional expression, `xsl:attribute select`, `xsl:try`, a `for` or `let`
  expression) lost the end tags of the elements around it, or its values. Such a body now runs
  on a buffered copy of the matched element and gives the result the tree gives. Bodies with
  `xsl:apply-templates`, `xsl:for-each`, `xsl:iterate` and the like stream as before.
- **The live reader is used only for body shapes shown to be right on it; every other body is
  buffered.** Until now a body streamed unless a check found a reason to buffer it, and a shape
  no check knew gave a wrong result with no error (#340, #343). The rule is now the other way
  round: a body streams when one walking instruction, registered loop or set of aggregates does
  all of its reading and the rest reads nothing below the context node; the README lists the
  shapes. Any other body runs on a buffered copy (the matched element for a template rule, the
  whole input for a body at the document node) and gives the tree result. Every shape on the
  list is run against the tree result in every position the list allows (more than 1,100 cases).
  Effect on memory: of about 600 distinct streamed bodies in the W3C streaming sets, 28 now
  buffer the whole input, all of them bodies that read the input with nothing to read it for
  them. W3C XSLT 3.0: 123 failing (was 130); seven streamed cases that were wrong are right.
- **Rules reached through `xsl:apply-templates` in a streamed rule.** In the rule of a child that
  `xsl:apply-templates` had handed over, `xsl:iterate` and `xsl:for-each-group` read the
  following siblings of the child as its children, and a body that needed a buffer left the
  element after it one end tag short. `xsl:apply-templates select="node()"` and
  `xsl:copy-of select="."` in a rule for the document node selected nothing.
- **`xsl:iterate` and `xsl:for-each-group` under the document node read the input record by
  record.** With the streamed document node as the context and a path of child steps as the
  select (`<xsl:iterate select="root/item">`, in a rule for `/` or in `xsl:source-document`),
  each selected element is in memory for its own iteration, or for its own group with
  `group-adjacent`, `group-starting-with` and `group-ending-with`. The whole input used to be
  read into memory first. `xsl:break` now stops the reading: of a generated input of two
  million records, a loop that breaks at the third reads less than one megabyte. `group-by`
  still needs the whole input.
- **`TransformAsync(Stream, TextWriter)` gave wrong output for many stylesheets, with no
  error.** This overload sent every stylesheet to the streaming pass with none of the checks
  the other overloads make, and sent output to the writer at each input event, also from inside
  an element the rule for the document node still had open: `<out>1;2;</out>` came out as
  `1;2;<out/>`. Of 261 rules for the document node in the shape tests, 142 were wrong through
  this overload and right through the others. It now makes the same checks (and reads the
  input whole where the streaming pass cannot answer), and holds the output of the rule for
  the document node until the rule ends. Every shape is now tested through this overload too.
- **`xsl:on-completion` is not run after `xsl:break` in a streamed `xsl:iterate`.** It was, in
  the rule of an element; the unstreamed loop and the specification do not.
- **A variable with a grounded value is no longer refused for reading the descendants.**
  `<xsl:variable name="n" select="count(//item)"/>` in a template of a streamable mode raised
  XTSE3430, though the same expression in `xsl:value-of` was accepted. The value is a number,
  not a streamed node. A variable that would hold streamed nodes (`select="//item"`) is refused
  as before.
- **`StrictStreamability` reports three more shapes** (#298): a step down from a parent or an
  ancestor (`../item`, `ancestor::a/b`); a leading `/` in the rule of an element (`//item`,
  `/root/item`), which is streamable only where the context item is the document node; and a
  comma with two consuming operands in one instruction (`<xsl:value-of select="foo, bar"/>`).
  Without the option nothing changes: these run on a tree or a buffered copy, as before.
- **Three more streamed results that were wrong with no error** (#343).
  A streamed `xsl:for-each select="foo"` ran its body for every child element, not only for
  `foo`. An aggregate in a text value template, such as `{count(root/item)}`, in a rule for the
  document node or in `xsl:source-document streamable="yes"`, was evaluated against an empty
  document and gave 0 or nothing; the same expression in `xsl:value-of` was right. A rule for
  the document node lost the element it wrote around a streamed `xsl:for-each`.
- **`StrictStreamability` is now the streamability analysis of the specification** (#337). It
  was one check (two readers of the children of the matched node). It now applies the posture
  and sweep rules of XSLT 3.0 §19.8 to every template rule of a streamable mode and to the body
  of every `xsl:source-document streamable="yes"`, and reports XTSE3430 for what is not
  guaranteed-streamable: a `preceding-sibling` or other roaming axis, `reverse()`, sorting
  streamed nodes, and so on. Off by default as before; without it such a construct runs on a
  buffered copy and gives the right result. A stylesheet that passed the old check can fail the
  new one. W3C XSLT 3.0: 130 failing (was 131), and no test that expects a result is refused.

### API

- **A host can turn `fn:transform` off** with `ResourcePolicyBuilder.AllowTransformFunction(false)`
  (from PhoenixmlDb.XQuery). It is on unless turned off, so nothing changes for a host that
  does not use it. Turned off, every way a stylesheet can call the function (by name, through a
  function item, `fn:apply`, `xsl:evaluate`, a static expression) fails with FOXT0001 before the
  nested stylesheet is read, and `function-available` and `function-lookup` do not report the
  function, at run time or in `use-when`.

### Imports and includes

- **`xsl:import` and `xsl:include` are resolved against the base URI in effect at the element**,
  which `xml:base` sets, and the host's resolver is asked for that location once. In 2.8.0 the
  resolver was asked twice, the first time for a location the stylesheet does not name.
- **A module that `use-when` excludes is not read**, and neither is anything it imports.
- **A relative schema location in a stylesheet with no base URI is an error**, not a location
  resolved against the working directory.
- **The requests the compiler makes name the module that makes them** (#335).
  `ResourceRequest.ModuleUri` was null for `xsl:import`, `xsl:include`, the schema documents of
  `xsl:import-schema` and the `parameter-document` of `xsl:output`. It is now the URI the module
  that holds the element was loaded at, which `xml:base` does not change. A host's resolver can
  so tell which module imports, as it already could for a load a module makes when it runs.

### How conformance is measured

- **The W3C streaming sets run with `StrictStreamability` on.** A conformance run measures what
  the specification requires of a streaming processor: a construct that is not
  guaranteed-streamable is XTSE3430 (XSLT 3.0 §19.10), not a silent fall back to a buffered copy.
  Nothing changes for users: the option stays off by default. The figure did not move when this
  was switched on (131 failing before and after, the same cases).

## 2.8.0 — 2026-10-09

Requires PhoenixmlDb.XQuery 2.8.0 and PhoenixmlDb.Core 2.4.0. W3C XSLT 3.0: 131 failing.

### Security

Security fixes for hosts that compile or run stylesheets from untrusted parties. The advisory will
be linked here when it is published.

### Schemas

- **Constructor functions of imported schema types** can be called (`t:size('8')`, `t:size#1`),
  and `function-available` answers for them.
- **Schema types by prefix in XPath**: `cast as t:size` and `castable as t:size` work (#316).
- **An inline `xs:schema` in `xsl:import-schema`** is read, through the schema provider's
  interface; a relative `schemaLocation` in it is relative to the stylesheet.
- **`xsl:validation` on a literal result element** is applied (#316).
- From PhoenixmlDb.XQuery 2.8.0: schemas are read through the shared schema layer, an atomic value
  keeps its schema type, and a schema that requires XSD 1.1 says so. (Correction: this entry
  said that schemas are cached across transformations. With the default schema provider of
  `XsltTransformer` they were not in 2.8.0: each transformer compiled its imported schemas
  again. A provider the host supplies, with nothing in it, did use the cache. See #355.)

### Streaming

- **`StrictStreamability`** (opt-in; `XsltTransformer.StrictStreamability`,
  `XsltTransformOptions.StrictStreamability`, CLI `--strict-streaming`) reports `XTSE3430` for a
  template in a streamable mode that is not streamable (#295).
- **Two wrong results in streamed rules are fixed**: an element rule with two
  `xsl:apply-templates` gave truncated output, and a document-node rule lost its second result.

### Conformance

The harness now accepts an expected error code only when the engine raised it, not when the code
merely appears in the message text (#318). With that stricter rule, W3C XSLT 3.0 is 131 failing.

## 2.7.0 — 2026-10-07

Requires PhoenixmlDb.XQuery 2.7.0 and PhoenixmlDb.Core 2.2.0. W3C XSLT 3.0: 131 failing, unchanged.

### Security: limits and resource policy with untrusted stylesheets (GHSA-xxjq-rwpx-m5ww)

Only hosts that run stylesheets from untrusted parties are affected.

- `RegexMatchTimeout` and the cancellation token now reach static expressions (`use-when`,
  static variables and parameters, shadow attributes), a nested `fn:transform`, and
  `fn:transform` called from a query. A timeout or cancellation is never swallowed.
- `RegexMatchTimeout` bounds XSD `pattern` facets in imported schemas and in validation.
- A text load that the host's resolver or the policy refuses ends with `FOUT1170`. It was read
  anyway.
- New `IResourceResolver.ResolveContent` support: a host can supply the content of imports,
  includes, source documents and text itself. Imports ask the host even with no base URI.

Not fixed: when the host neither refuses a location nor supplies its content, the file can be
replaced between the check and the open.

### Fixed

- **A string returned through `fn:transform` is not parsed as XML (#314).** With
  `delivery-format='raw'`, a string result that held markup was parsed into nodes: the text of
  an XML file read with `unparsed-text()` came back as two whitespace items, and
  `'<a>hello</a>'` as an element. A regression in 2.4.0; XSpec suites run with
  `run-as="external"` hit it. Constructed result trees still come back as nodes.
- **`unparsed-text-available` answers false for an encoding the runtime refuses** (`utf-7`)
  where it threw, and content a named encoding rejects is `FOUT1190`.
- **DocBook xslTNG image sizing**: `width`/`height` and the viewport wrapper now match xslTNG's
  expected output (`duck-small.002`, `stamp.002`).

### New

- **Synchronous `LoadStylesheet` and `Transform` overloads**, for desktop and plugin hosts that
  must stay on their own thread (#309). The async methods are unchanged: after `await`, a host
  with no `SynchronizationContext` resumes on a thread-pool thread, and the methods' remarks
  now say so.

### From PhoenixmlDb.XQuery 2.7.0

Schema-aware typing, `fn:idref` on schema-typed nodes and the changed error codes listed in
the XQuery 2.7.0 notes apply to XPath in stylesheets.

## 2.6.0 — 2026-10-05

Takes **PhoenixmlDb.XQuery 2.6.0**. Streaming correctness, browser WebAssembly support, a faster
apply-templates path, and the tail of the W3C conformance backlog.

### Security: a cancelled transformation stops inside XPath, regex matching and sorting (GHSA-h2xc-4m53-6j8r)

`XsltTransformer` did not pass its `CancellationToken` into XPath evaluation, so a cancelled
transformation ran any expression already started to completion. With a regex that backtracks
catastrophically (`matches`, `replace`, `tokenize`, `xsl:analyze-string`) that was effectively
unbounded; see PhoenixmlDb.XQuery's GHSA-2wrh-863w-x2m9.

- The token and the query limits now reach every XPath evaluation.
- New: `XsltTransformer.RegexMatchTimeout` and `XsltTransformOptions.RegexMatchTimeout`.
  **Opt-in**, default `null` (unchanged behaviour until set), applied to XPath regex functions
  and `xsl:analyze-string`.
- `xsl:sort` checks the token as it runs.

Hosts that run untrusted stylesheets under a time limit should set `RegexMatchTimeout`.

### Changed behaviour to check on upgrade

- **Streaming no longer loses or mis-answers data.** Three defects in streamable modes, all
  reported by Martin Honnen, produced wrong output with no error:
  - A template rule reading its matched element's children as a value lost them:
    `<a>{foo}</a>` came out `<a/>`, and `<xsl:copy><xsl:value-of select="foo"/></xsl:copy>` produced
    malformed output (#295).
  - A rule reading OUTSIDE its matched element answered wrongly: `count(preceding-sibling::*)`
    was `0`, `last()` was `1` (#298). Such a rule is not streamable. The stylesheet is now
    evaluated against an in-memory tree instead, which gives the right answer at the tree's
    memory cost. The spec's `XTSE3430` for these stylesheets is not implemented yet.
  - A subtree the streaming pass buffered lost its whitespace-only text nodes, so `snapshot()`
    and `copy-of(.)` dropped indentation the unstreamed stylesheet kept (#301).
  A stylesheet that depended on any of these outputs changes. Streamed and unstreamed
  evaluation now agree on all three.
- **`fn:format-number` rounds half to even** (`format-number(2.5, '0')` is `2`), and **a non-node
  on the left of `/` is `XPTY0019`**, not `XPTY0020`. Both come from PhoenixmlDb.XQuery 2.6.0.
- **`exclude-result-prefixes` excludes namespace URIs, not prefix names** (XSLT 3.0 §11.1.3), and
  copies in a temporary tree inherit the namespaces of the element they are copied into. XSpec's
  compiled stylesheets no longer carry a stray `xsl:namespace` for the default namespace.
- **`xsl:mode` declarations combine across modules as §6.6.1 says**: conflicting attributes at
  the same import precedence are `XTSE0545`.
- **`key()` compares with `eq`**: an untyped key value never equals a number.

### Added

- **`XsltTransformer.DisableStreaming`** evaluates against a tree even when the initial mode is
  streamable. The CLI's `--no-stream` sets it; that flag had no effect before.
- **`AllowedOutputMethods`** restricts which serialization methods a transformation may deliver,
  and **`OutputDeclarations`** lists the stylesheet's `xsl:output` declarations.
- **`XsltTransformer.XQueryModules`**: modules for `fn:load-xquery-module` without location hints.
- **`xsl:mode warning-on-multiple-match="yes"`** reports equal-rank template conflicts.

### Browser WebAssembly

- A transformation runs inline where no thread can be started; 2.5.1 threw
  `PlatformNotSupportedException` for every transform in Blazor WebAssembly (#237).
- Deep recursion yields to unwind the stack instead of failing, at a fixed nesting interval and
  with headroom before the stack check.
- `XsltTransformer` no longer holds the calling thread during a transform or a stylesheet load.

### Performance

Applying a compiled Schematron validator is faster than in 2.5.1, with identical
SVRL: `xsl:apply-templates` allocates far less per call, XPath plans evaluate synchronously where
the operator tree allows, and the built-in text-only-copy rule recurses directly.

### Fixed

- **Namespaces.** `inherit-namespaces="no"` keeps the parent's default namespace off prefixed
  children; `xsl:copy-of` keeps a parentless namespace node a namespace node; `xsl:key
  use="@xml:id"` finds `xml:id` attributes (DocBook xslTNG links).
- **Variables and params.** Typed template-param defaults, whitespace stripping and `expand-text`
  in variable bodies; `xml:space="preserve"` keeps whitespace after a template's params.
- **`xsl:evaluate`** refuses private stylesheet functions and XSLT-only functions (`XTDE3160`); a
  policy that disables it is "dynamically disabled" (§27.6).
- **Streaming.** `xsl:value-of` in a streamed `xsl:source-document` gives the unstreamed result;
  streamed children dispatched by `apply-templates` have their parent; `accumulator-after()` before
  a consuming instruction is `XTSE3430`.
- **Serialization.** HTML indentation no longer deepens after every void element; `indent="yes"`
  writes LF on every operating system; a typed template's text result keeps its characters.
- **Error codes.** An unresolvable `xsl:use-package` is `XTSE3000`; a declaration homonymous with
  an `xsl:override` child is `XTSE3055`; `xsl:number` with a fixed invalid `lang` is `XTSE0020`;
  `document()` with a fragment that is not a shorthand pointer is `XTDE1160`.
- `json-to-xml` replaces or escapes characters XML cannot hold; an empty declared default
  collection is the empty sequence; a `regex-group` function item returns `""`.

### Conformance

W3C XSLT 3.0: **216 failing at 2.5.1 → 131 at 2.6.0** (98.8% of 10,839). The harness changed too,
in ways that affect the count: it now compares HTML-method output as the result tree it
serializes, parses a multi-rooted result document as a fragment, binds the catalog's namespace
prefixes for XPath assertions, treats an environment `ref` as a reference, and declares the
processor as XSD 1.1.

The real-world gate against 2.5.1 (XSpec, DocBook xslTNG, Martin Honnen's reports and workbench,
120 cases) shows no regressions: 21 cases 2.5.1 failed now pass, and 19 outputs differ, each
checked as an improvement.

## 2.5.1 — 2026-10-01

Takes **PhoenixmlDb.XQuery 2.5.1** and **PhoenixmlDb.Core 2.0.0**. There is no Xslt 2.5.0: the
Xslt version follows the XQuery it is built on, and XQuery needed a 2.5.1 patch, found by this
release's own testing, before Xslt could ship.

### Security: `ResourcePolicy` is enforced on every read, fetch and evaluation (GHSA-86rg-wxgp-9p5j)

`XsltTransformer.ResourcePolicy`, `ServerDefault` included, was not enforced on several paths. It
is now enforced on all of them, through the PhoenixmlDb.XQuery check
(`ResourcePolicy.Authorize`), and the reader opens the URI it returns.

What is checked now:

- **Reads:**
  - `xsl:source-document` (streamed or not) and the `unparsed-text` family, rooted paths
    included.
  - `fn:transform`, both the XSLT function and the XQuery-side provider. The stylesheet location
    needs import access and the source location read access, and the nested transformation runs
    under the caller's policy.
  - `xsl:import`/`xsl:include`, `xsl:import-schema` and everything a schema includes,
    `xsl:merge` sources, and parameter documents.
  - `json-doc` and `load-xquery-module`, through PhoenixmlDb.XQuery 2.5.x.
- **Load time:**
  - The stylesheet pre-fetch checks every URL before fetching, so loading a stylesheet makes no
    request the policy forbids.
  - Static expressions (`use-when`, `xsl:use-when`, static variables and parameters, shadow
    attributes) are evaluated under the policy while the stylesheet loads.
- **Evaluation:** `xsl:evaluate` honours `AllowXslEvaluate` and raises `XTDE3175` when it is off.
- **HTTP:** redirects are re-authorised at every hop.
- **Availability:** `unparsed-text-available`, `doc-available` and `stream-available` return false
  for refused resources, and a refused import reads as "not found", so neither reveals whether a
  file exists.

**With no policy configured, nothing changes.** Hosts that run untrusted stylesheets should
upgrade. Hosts that filter stylesheet text should account for shadow attributes (`_href`,
`_schema-location`), which replace the real attribute when the stylesheet is compiled.

### Fixed

- **Streaming:**
  - Grouping over attribute and text nodes (#216).
  - Streamability of calls to and bodies of streamable functions (#217).
  - Attribute-only uses of `current-group()` (#220).
  - `accumulator-after()` before the template descends is `XTSE3430` (#225).
  - A streamable accumulator's initial value must not navigate the input (#222).
- **Grouping focus:** within a declared-streamable construct, an invocation clears the current
  group and grouping key; elsewhere they are kept, as in XSLT 2.0 (XSLT 3.0 §14.2; #219, #229).
- **Accumulators:** `accumulator-before`/`-after` with no context item is `XTDE3350` (#224).
- **`system-property()` and `element-available()`** resolve prefixes in the scope where the
  function item was created.
- **Error codes:**
  - A duplicate key in a map constructor is `XTDE3365`.
  - A map or function item in the principal result is the serialization error `SENR0001` (#226).
- **Packages:**
  - A used package's private global no longer clashes with a same-named global (#227).
  - `xsl:expose` validates its names (`XTSE0020`, `XTSE3020`; #228).
- **`xsl:import-schema`:** a location is one URI, resolved against its own module.
- **Schemas referencing `xml:id`** import reliably on every runtime (through XQuery 2.5.1).

### Behaviour changes

- An accumulator not applicable to the principal source tree is `XTDE3362` (#213).
- The `unparsed-text` family resolves against the calling module and raises `FOUT1170` (#195).

### Conformance

W3C XSLT 3.0: **275 failing at the start of this cycle → 216 at 2.5.1.** Five cases that expect
one implementation-dependent order of distinct trees are recorded in BUGS.md #118, not changed.

## 2.4.1 — 2026-09-28

Takes **PhoenixmlDb.XQuery 2.4.1**. A patch for a regression in 2.4.0 that **broke XSpec
compilation** (#191, reported by Martin Honnen two hours after 2.4.0 shipped).

### Fixed

- **A string subtype had no effective boolean value** (#191, #192, and xquery#89).
  `if (xs:NCName('a'))` raised `FORG0006` instead of returning true. The hole predates 2.4.0, but
  it became reachable when 2.4.0 correctly made `prefix-from-QName` return `xs:NCName`. XSpec's
  compiler tests a prefix in an `if`, so every XSpec suite stopped compiling. Both engines had
  their own copy of the gap: XSLT evaluates `xsl:if` and `xsl:when` tests itself. That copy was
  also missing float and typed-integer cases, so `test="xs:float(1)"` or `test="xs:short(1)"`
  raised `FORG0006` in XSLT only. Both are fixed.
- From XQuery 2.4.1: string-subtype **map keys**, **`fn:translate`** and **`fn:collation-key`**.

### Verified

The release gate (`scripts/release-gate.sh`), new with this release, compiles XSpec's tutorial
suites, runs Martin Honnen's repros and runs a sample of DocBook xslTNG's own test documents, on
the previous release and on this candidate. Pointed at 2.2.0 → 2.4.0, it flags all 13 XSpec
suites as broken. On this release, with 2.4.0 as baseline, the gate passed: **all 13 XSpec suites that 2.4.0 broke
compile again**, with 0 regressions and 0 output differences across the rest of the 99 cases.
The compiled tutorial is identical to 2.2.0's apart from one generated id.

## 2.4.0 — 2026-09-28

Takes **PhoenixmlDb.XQuery 2.4.0** and **PhoenixmlDb.Core 2.0.0**. There is no Xslt 2.3.0; the
engines went from 2.2.0 straight to 2.4.0 to keep the lockstep train together.

XQuery 2.4.0 brings deliberate behaviour changes that reach stylesheets too: `fn:namespace-uri`
returns `xs:anyURI`, and `fn:distinct-values` treats an `xs:anyURI` and an equal `xs:string` as
one value. See XQuery's own 2.4.0 notes. This release carries the matching fix: a stylesheet
function parameter declared `xs:string` now accepts an `xs:anyURI` by promotion (#188). Without
it, passing `namespace-uri()` to such a function failed.

### Fixed — streaming

- **A streamed `xsl:message` lost the items of an `xsl:for-each` in its content** (#175, #148).
- **Templates below an unmatched element did not fire, or could not read their own text** (#176).
- **A buffered matched subtree lost its ancestors** (#177).
- **`has-children()` always answered false** (#178).
- **`xsl:strip-space` was not applied to streamed input, and `xml:space` was ignored** (#183).
- **An element whose template builds its own complete result could close its parent's output
  tag early**, whether written `<a></a>` or `<a/>` (#184, #181).
- **A streamed element's children were processed even when its template never asked for them**
  (#185, #180).
- **`sx-gc-eq-801`**, the last open case of #96 (#186). That closes #96: the three streaming
  sets that fell below their 1.6.10 scores are all back.

### Fixed — `fn:transform` (Martin Honnen, #173)

Two defects, one in each of the two `fn:transform` implementations:

- **From XSLT, `source-location` was never read**, so the transform ran against an empty
  document. It is now honoured, `source-node` still takes precedence when both are given, and a
  relative location resolves against the stylesheet's base URI.
- **From XQuery, `delivery-format='raw'` returned nothing** whenever the inner template
  constructed nodes, with exit code 0. It now returns them.

### Fixed — CLI

**On Windows, `xslt` wrote stdout in the console's legacy code page** (#179, #182). No CLI set
`Console.OutputEncoding`. The visible symptom was `␦` in `--trace` output where `→` belongs. The
serious one was `xslt sheet.xsl in.xml > out.xml` writing code-page bytes under a UTF-8
declaration, which silently corrupted non-ASCII output. Output is now UTF-8 with no BOM. Our CI is
Linux-only and cannot reproduce this, so confirmation comes from Windows users.

### Conformance

**W3C XSLT 3.0: 10,397 / 10,839 (95.92%)**, up 13 from 2.2.0's 10,384 on the same denominator.
Measured with the XQuery source identical to the 2.4.0 library.

The per-set ratchet in `scripts/conformance-baseline.tsv` is raised to this measurement (+62
across 22 sets). It hadn't been raised since before 2.2.0, so most of that is earlier work that
was never recorded, not this release. The xqts rows were not re-measured and are unchanged.

## 2.2.0 — 2026-09-25

Takes **PhoenixmlDb.XQuery 2.2.0** and **PhoenixmlDb.Core 2.0.0**.

XQuery moves with this release and the order matters: that package carries `xs:IDREFS`,
`xs:NMTOKENS` and `xs:ENTITIES` as cast targets (+63 QT3 cases). Had this shipped against the
2.1.0 pin, none of those would have reached anyone installing `PhoenixmlDb.Xslt`.

### Fixed

- **`xsl:expose` selected nothing, silently.** Component names, the value space and the missing
  token forms (#162). **+13 W3C cases.**
- **Three error sites named a neighbouring code** (#155). **+12 W3C cases.**
- **A streamed `group-adjacent` key that returns elements is now rejected** as `XTSE3430`, and a
  streamed `group-adjacent` with an empty key reports `XTTE1100` like its buffered twin rather
  than a misleading `XTDE1071` (#168, #152). Both halves of Martin Honnen's #147.
- **`xsl:sort` and `xsl:key` did not set temporary output state**, so `xsl:result-document`
  inside a sort key ran instead of raising `XTDE1480` (#158).
- **The runner never set a base output URI**, so every `current-output-uri()` case saw `()` (#159).
- **`regex-group()` returned the empty sequence inside a pattern** (#154).
- **A text node returned by `xsl:function` was not a real node** — axis steps raised `XPTY0020`
  naming an internal type (#151).
- **Static declarations now come into scope in declaration order** (#167).
- **The streaming scanner descends into `xsl:map` and `xsl:map-entry`** (#128).
- **`xsl:use-package` whitespace declarations have a relative import precedence** (#145).

### Performance

**A match pattern carrying any predicate was O(n²) in sibling count** (#169). The predicate's
content was irrelevant — `w:p[@zzz]` cost the same as one walking every descendant twice, because
the cost was establishing `position()`/`last()` context for a predicate that cannot observe it.
On the issue's own repro: **much faster**, and a predicate now costs little over
having none, where before it cost far more.

### Conformance

**W3C XSLT 3.0: 10,384 / 10,839 (95.80%)**, up 37 passes from 2.1.0's 10,347.

The denominator is unchanged, so this is the engine doing more rather than cases leaving the
count. Measured on this commit against the **published** `PhoenixmlDb.XQuery 2.2.0` package — not
sibling source — so it describes the artifact being released.

### Known limitations

- A streamed `xsl:message` loses items produced by `xsl:for-each` in its content (#148). The
  obvious fix makes it worse: the message loses its constants too.
- Three streaming sets remain below their 1.6.10 scores (#96). Not a regression — those cases
  passed by not streaming at all until `streamable="true"` began actually streaming.

> **Correction (2026-09-04).** Every W3C XSLT conformance figure recorded in this file before
> this date is overstated. Tests expecting a specific error code were scored as passes whenever
> the transform threw anything at all, because both conformance runners read the expected code
> from element text when the corpus writes it as an attribute. Re-measured against the same
> corpus, the figure **on that date** was **10,020/10,630 (94.3%)**. The historical entries below
> are left as written — they record what was believed at the time. See BUGS.md entry 28.
>
> That 94.3% is itself now historical; do not quote it as current. The live figure is in
> `README.md` and in the generated `STATUS.md`, each carrying its own measurement date.


## 2.1.0 — 2026-09-17

**Minor, but it breaks an API and it changes output.** Both are listed before the fixes, because a
consumer needs to read those two sections and can skip the rest.

Takes **PhoenixmlDb.XQuery 2.1.0** and **PhoenixmlDb.Core 2.0.0**. XQuery moves with this
release; Core runs its own cadence and did not.

### Breaking — one public API

`XsltStylesheet.StripSpace` and `XsltStylesheet.PreserveSpace` change type:

```csharp
public List<NameTest> StripSpace              // 2.0.0
public List<WhitespaceDeclaration> StripSpace // 2.1.0
```

`WhitespaceDeclaration` is `(NameTest Test, int ImportPrecedence)`. The precedence had nowhere to
live before, which is the defect below. **Only code that builds or reads the stylesheet AST
directly is affected** — callers that load a stylesheet and transform with it see no change.

### Breaking — behaviour

These change the output or the errors of stylesheets that previously appeared to work. In every
case the old behaviour was non-conformant.

- **A typed variable whose body produces the wrong number of items now raises `XTTE0570`, at all
  four binding seams** (#135). Three of the four were silent before. The worst: a **global**
  declared with a node type bound the **empty sequence** — so `empty()` was true, `xsl:if` took
  the other branch, `for-each` never ran its body, and nothing was raised. A stylesheet relying on
  that will now fail at the binding rather than produce quietly wrong output.
- **A content-bound global declared with an atomic type no longer leaks its items into the
  accumulator of the typed variable that first references it** (#132). Globals bind lazily on first
  reference, and that reference can occur inside another variable's body. Disclosed consequence: a
  global `as="xs:integer"` whose body yields two items used to bind the single value `"1 2"` and
  now binds two items. Neither form is conformant — #135 makes it an error.
- **`xsl:strip-space` and `xsl:preserve-space` in an imported module are now applied** (#137).
  Previously only the principal module's declarations and those of modules it `xsl:include`d took
  effect, so whitespace-only text nodes survived into the source tree and flowed into output, and
  emptiness tests (`xsl:where-populated`, `empty()`, `normalize-space()`) saw content that should
  not have been there. **DocBook xslTNG output changes**: the empty `<div class="db-bfs">` that
  Saxon does not emit is gone.
- **Conflicting whitespace declarations are resolved by import precedence first, then by pattern
  specificity** (#141), per §4.4. Previously specificity alone decided, so a more specific
  declaration in an imported module could beat a less specific one in the principal.
- **`xsl:map-entry` keys are atomized** (#131), per §11.6. The key expression's *node* was stored
  as the key, which made the entry **unreachable by any key at all** — a string lookup atomizes
  and cannot match a node, and passing the same node atomizes it too. `map:size()`, `map:keys()`
  and `map:for-each` all reported the map as correct while every lookup missed. Consequence:
  `map:for-each` now hands the callback an **atomic value** as `$k` where it previously handed a
  node, so `name($k)` or `$k/..` inside one will break.

### Fixed

- **A function with an atomic return type no longer returns `()` when the caller has an element
  open** (#129). This is **issue #4 reopening**, not a new regression: the March fix handled the
  flat shape, and the nested one — an `as="xs:string?"` body inside an open `xsl:copy` — was never
  in scope. It fails identically on 1.8.0, 2.0.0 and every build between, so no release regressed.

  **This is what makes SchXslt2 transpilation work at all.** Before it, no `.sch` could be
  transpiled on any build from 1.8.0 onward, large real-world rule sets included. Reported by
  Martin Honnen.
- **Martin's second report** — the DocBook xslTNG `XPTY0004` on `$hierarchical-uri` — is fixed by
  #132 above. Also pre-existing on 2.0.0.
- **`xsl:expose` raises `XTSE3010` and `XTSE3025`** for invalid visibility changes, and
  `names="f:abstract#0"` now matches: the arity suffix was being handed to the QName matcher (#127).
- **Attribute-set state is restored when expanding one fails** (#120).
- Earlier in this cycle: `xsl:where-populated` discards every item deemed empty rather than only
  zero-length strings (#118); `xsl:assert/@error-code` is evaluated as an AVT (#115); `XNode` and
  `XmlNode` parameters bind as navigable XDM nodes (#114); `XTTE0590` for a context item of the
  wrong type whatever `xsl:context-item/@use` says (#113); `current-dateTime`/`current-date`/
  `current-time` stay stable per transformation (#111); `XPST0081` for undeclared prefixes in
  XPath names (#110).

### Performance

**Per-call-site and per-context setup is paid once instead of per evaluation** (#116). Measured on
the Schematron corpus: the include step got faster, and the full compile
got faster too.

**Both halves ship together.** The result above is the XSLT evaluator alone. `PhoenixmlDb.XQuery`
2.1.0 (#67) applies the same change to the XQuery evaluator, and this release pins it, so what a consumer actually installs is the pair, and with the pair **the include step is faster still.** Quoting either half on its own understates it, which
is why the two engines are tagged as one train. All 231 compile-step outputs are byte-identical to
2.0.0's.

One behaviour change rides along from the XQuery side: `fn:implicit-timezone` is now stable within
a query and agrees with `fn:current-dateTime`, instead of reading the clock per call. See that
engine's 2.1.0 notes for its four error-code corrections, which apply to XPath evaluated here.

### Conformance

**10,347 / 10,839 W3C XSLT 3.0 cases (95.46%)**, measured on this commit, all eleven chunks.
Gains against the committed gate and no losses: `decl/expose` +6, `insn/call-template` +3,
`strm/si-map` +1, `type/maps` +1.

**Re-measured against the XQuery this release actually pins.** The conformance suite compiles
XQuery from source, not from the package, so the first run measured an engine pairing that was
never going to ship. Repeating it against XQuery 2.1.0 gives the same 10,347 / 10,839, case for
case — the XQuery half changes XSLT conformance by nothing, which is worth stating precisely
because it is not the same claim as "we did not look".

**The denominator moved, so this figure is not comparable with 2.0.0's** (#123). The harness ran
two sets the W3C catalog does not declare and skipped cases in one it does; set lists now match at
**260**. `fn/system-property-gen` contributes **166 cases, none passing** — a real feature gap
(compile-time XPath evaluation for shadow attributes, BUGS #47) that was previously invisible
rather than absent. Seven `si-map` skips matched by case name across two catalogs and were hiding
cases in both; that set now runs 12 rather than 5.

### Known limitations

- **`use-package` whitespace precedence is approximated** one level below the spec, with nested
  composition unmodelled (#142).
- **The conformance harness cannot check whitespace-only element content** — `assert-xml` parses
  at default `LoadOptions`, which discards it. About 22-24 assertions across 11-13 sets are
  unchecked for whitespace as a result (#140). Making the comparison whitespace-sensitive globally
  is not the fix: measured, it produces roughly a hundred false failures from indentation.
- **`insn/call-template-1003` returns different verdicts on identical code**, depending on
  available stack (BUGS #105). Its set is pinned at a floor rather than its measured value.

## 2.0.0 — 2026-09-15

**Major because the train is.** `PhoenixmlDb.Core`, `PhoenixmlDb.XQuery` and `PhoenixmlDb.Xslt`
move to 2.0.0 together for the namespace consolidation. The XSLT engine's own surface is
compatible with 1.8.0 — **what breaks is reaching the extension functions**, and that breaks in
the XQuery layer this engine embeds.

Takes **PhoenixmlDb.XQuery 2.0.0** and **PhoenixmlDb.Core 2.0.0**.

### Breaking — the extension functions moved

A stylesheet reaching the engine's extension functions must now declare:

```xml
xmlns:phx="https://schemas.phoenixml.dev/2026/functions"
```

and call `phx:metadata`, `phx:stem`, `phx:tokenize`, `phx:score`, `phx:is-stop-word` and
`phx:thesaurus-lookup`. The old `ft:` and `dbxml:` namespaces are retired with no aliases, so a
stylesheet using them fails rather than behaving differently. See `PhoenixmlDb.XQuery` 2.0.0 for
the full rename table and the two non-obvious breaks (a host can no longer rebind `phx`, and
metadata providers now receive `Q{uri}local` rather than a prefixed key).

### Fixed

- **`fn:serialize` no longer needs an XSLT-side override.** The override existed because
  `fn:serialize` resolved namespace URIs only for one store type and emitted `xmlns:p=""` for
  everything else — output that would not reparse. XQuery 2.0.0 carries the store-aware
  serializers, so the override is retired rather than maintained in two places.
- **Four defects found while compiling a Schematron suite.**

## 1.8.0 — 2026-09-13

Minor rather than patch: two behaviour changes, both spec-correct, both able to change what an
existing stylesheet does. **Read the first section before upgrading.**

Takes **PhoenixmlDb.XQuery 1.8.0** and PhoenixmlDb.Core 1.7.0.

### Behaviour changes — read this before upgrading

**1. `streamable="true"` and `streamable="1"` are now honoured.**

XSLT 3.0 types `@streamable` as a boolean, but previous releases compared it against the literal
string `"yes"`. Any other spelling — including `true`, `1`, and `yes` with surrounding whitespace —
was silently treated as not streamable, and such stylesheets ran unstreamed.

**If you use one of these spellings, this release changes how your stylesheet executes.** It will
now genuinely stream, which is faster and uses less memory, but streaming support has known gaps
that unstreamed execution does not: some constructs produce different output rather than raising
an error. If you see unexpected results after upgrading, setting the mode or source-document to
`streamable="no"` restores the previous behaviour, and we would like to hear about the case.

Of the nineteen conformance cases this change exposed, **eleven are already fixed in this same
release** — the change and most of its fallout ship together.

**2. Built-in functions now enforce declared argument cardinality** (from PhoenixmlDb.XQuery
1.8.0). `substring('abc', ())` now raises `XPTY0004` rather than returning `""`. This applies to
every built-in; see that package's notes.

### Silent wrong answers — fixed

Each of these produced a well-formed, plausible result with no error.

- **A streaming aggregate answered from nothing.** Under a streamable mode, a `match="/"` template
  aggregating over the stream computed from no input at all: `count(//PRICE)` gave `0`,
  `sum(//PRICE)` gave empty, whatever the document held. This is the default CLI path —
  `--no-stream` gave the same wrong answers.
- **`xsl:function cache="yes"` returned other calls' results.** The memo key was a string
  concatenation, so `f((1,2))` and `f((3,4))` shared an entry, as did `f('1')` and `f(1)`. Present
  in every release since 1.1.0.
- **Accumulators read a later-declared accumulator one node late.** End-phase rules ran in
  declaration order, so reading another accumulator's after-value at the same node returned the
  *previous* node's value. Declaration order decided correctness. Also present since 1.1.0. A
  two-accumulator cycle now correctly raises `XTDE3400` instead of resolving to stale data.
- **`xsl:function` declared `as="item()*"` silently lost element nodes.** Writing the type
  explicitly — the careful habit — selected the broken path; omitting `as` worked.
- **`xsl:merge` silently merged one of two sources.** A relative `for-each-source` URI resolved
  against the wrong base, and an unretrievable source was skipped without an error. Now
  `FODC0002`.
- **`xsl:text` moved to the end of any untyped variable.**
- **Streamed shallow-copy produced malformed XML** — siblings nested inside one another, with the
  outer element left unclosed.
- **`fn:serialize` emitted `xmlns:p=""`**, so its output did not reparse.

### Added

- **`xsl:mode warning-on-no-match` now warns.** It was parsed, validated, and discarded. The
  built-in template rule is silent by design, so a node no template matched yields text where
  markup was expected with no indication — this is the mechanism for catching that.

### Also fixed

- `xsl:merge` key comparison uses the key's collation rather than codepoint order.
- `xsl:merge` rejects a streamable source that crawls or sorts; duration keys compare by length.
- A schema importing the XML namespace without a location now loads — previously
  `xsl:import-schema` failed outright and the stylesheet would not load at all.
- Abstract component invocation raises `XTDE3052` rather than "not found".
- Numerous error codes corrected: `XTSE3430`, `XTDE3362`, `XTDE3160`, `XTTE3210`, `XTSE3155`,
  `XTSE3080`, `SESU0013`, `XTSE0010`, `XTSE0730`, `XTDE1162`, `XTSE2210`, `XTDE3510`.
- Streaming: ancestors are linked on the striding path, `position()` counts per parent, a
  suppressed subtree no longer closes its ancestor early, and a matched element's children are
  delivered rather than dropped.
- CLI: an `xsl:result-document` `href` that is already a URI is written to the right path.

### Conformance

**W3C XSLT 3.0: 10,292/10,630 (96.82%)** — a full-corpus run at the exact commit tagged for this
release, 2026-09-13, against `xslt30-test` @ `fddf1cf` in a Release build.

W3C QT3 **29,534/31,414 (94.02%)**, measured 2026-09-11 against `qt3tests` @ `201a6e4` from the
committed per-set baseline. That figure predates this release's XQuery bump and is a floor.

The engine pin moved from `PhoenixmlDb.XQuery` 1.7.0 to 1.8.0 in this release, and that bump was
measured as its own change: **full corpus at both commits, no per-set differences.** The
built-in cardinality change reaches nothing the XSLT corpus exercises.

## 1.7.0 — 2026-09-10

Takes PhoenixmlDb.XQuery 1.7.0 and PhoenixmlDb.Core 1.7.0.

### Fixed — xsl:try

Three independent causes that happened to land in one test set:

- **`$err:module` and `$err:line-number` were empty for runtime-raised errors.** A catch block
  interrogating the error variables saw blanks.
- **`xsl:try` ran its body in the CALLER's scope.** A variable declared inside the body wrote
  into the same scope as an identically-named outer binding and clobbered it, so `xsl:catch`
  read the body's value rather than the outer one.
- **A global variable's error was catchable.** Globals are evaluated outside any `xsl:try`, so
  the error must stay uncatchable however late the deferred rethrow lands.

### Fixed — other

- **`xsl:analyze-string` discarded `flags="s"`.** The flag was parsed and mapped correctly, then
  thrown away by a pattern rewrite that baked `[^\r\n]` into the regex, leaving
  `RegexOptions.Singleline` nothing to act on.
- **A copied element's text was pulled out of it during serialization**, so it came back
  correctly named, correctly counted, and empty. Reached further than expected: five sets gained.
- **A parentless constructed comment reported the stylesheet's base URI** where XDM requires the
  empty sequence.

### Conformance — 10,082/10,630 (94.8%)

Measured 2026-09-10 against `w3c/xslt30-test` @ `fddf1cf`, in a **Release** build.

**This is higher than the 94.4% published on 2026-09-05 and the engine did not improve that
much.** The previous figure came from a Debug build, which lost 38 cases across 21 sets purely to
the harness's 10s per-case timeout — 43 timeouts against Release's 5. Release is what ships, so a
figure from a Debug build was not a claim about the product. `scripts/conformance.sh` now defaults
to Release. See `BUGS.md` #43.

### Release discipline

`publish` is now gated on the test job. Until today this repository could push a tagged release
to nuget.org with a red suite.

16 versions shipped in the 1.6.x line, several carrying defects found only later. See
`docs/RELEASE-HYGIENE.md` for the unlisting plan and the controls that should stop a repeat.

### Known, not fixed

- `map:put`/`map:remove` are O(n) copies, making incremental map building quadratic —
  phoenixmldb-xquery#6. Present in 1.6.x too.
- No current XQuery/QT3 conformance figure is published. The harness now runs per-set, but its
  results depend on execution order (shared fixture state), so no honest number exists yet —
  `BUGS.md` #44.

## 1.6.15 - 2026-09-09

Takes PhoenixmlDb.XQuery 1.6.15, so the `xslt` tool and anything embedding this engine pick up
two XQuery-side fixes:

- **`fn:current-output-uri()`'s sibling problem, in reverse** — adaptive `xs:double` serialization
  had two implementations that disagreed. `xquery -o adaptive 'xs:double(41) + 1'` printed `42`
  where the library returned `4.2e1`. W3C Serialization 3.1 §10 settles it — an `xs:double` is
  serialized with `format-number(?, '0.0##########################e0')` — so the library was
  right, and the CLI now delegates to it rather than carrying a second implementation.
- **Arithmetic on a date, time or duration** raised a raw `InvalidCastException` where XPTY0004 is
  required. The cause was `xs:duration`, the abstract base type: F&O defines the duration
  operators only on `xs:yearMonthDuration` and `xs:dayTimeDuration`, so mixing the base type in is
  a type error. W3C XQTS 29,205 → 29,316 of 31,414 (93.32%), `InvalidCastException` 125 → 14.

No XSLT engine change. Conformance is unmoved at **10,031/10,630 (94.3%)**: seven of ten groups
byte-identical, and the three that moved (`attr` −1, `strm1` −3, `strm2` −4) returned to their
previous values on re-run, which is the flakiness band those groups have shown all week
(`strm1` 694–700, `strm2` 678–684). Unit suite 1483.

## 1.6.14 - 2026-09-07

### fn:current-output-uri() never had an implementation

Reported by Martin Honnen. The function returned the empty sequence unconditionally — no output,
no error — and the source said why:

```csharp
// Since we don't track output URIs for result-document (inline output),
return ValueTask.FromResult<object?>(Array.Empty<object>());
```

The tell was in the registration: every other context-dependent XSLT function is constructed with
the execution context, and this one was not, so it structurally could not know the answer.

Worth being precise about what was and was not broken. Writing to stdout, the empty sequence is
CORRECT — XSLT 3.0 §20.3.7 says the property is absent when no destination URI is known. It was
wrong the moment a destination existed: `xslt … -o result.xml` names one, and an
`xsl:result-document/@href` names another.

The host now supplies the base output URI (`XsltTransformer.SetBaseOutputUri`, set by the `xslt`
tool from `-o`), `xsl:result-document` reports its own destination for the duration of its body
with a relative `@href` resolved against that base, and the previous value is restored afterwards
so a following instruction still sees the principal destination. Absent a host-supplied URI the
behaviour is unchanged, because there the empty sequence is the right answer.

### A missing required attribute crashed instead of being diagnosed

`<xsl:key match="p" use=".//term"/>` — no `name` — produced
`Object reference not set to an instance of an object.` The parser reached for the attribute with
the null-forgiving `!`, which asserts a required attribute is present: an assertion that only
holds when there is nothing to report.

The same shape appeared 25 times in the parser. Searching the conformance logs for the runtime
message found eight reachable, five of them this cause — `xsl:key/@name`, `xsl:key/@match`,
`xsl:attribute-set/@name`, `xsl:call-template/@name` and `xsl:variable/@name`. All five now raise
XTSE0010 and name the attribute. The remaining dereferences are deliberately untouched: no test
reaches them, and several of those attributes are optional in context, so a blind sweep would risk
rejecting valid stylesheets.

### The conformance figures this project published were overstated

Not an engine change. A defect in our own test harness, described here because the numbers went
out under our name.

Tests that expect a specific error code were scored as passes whenever the transform threw
**anything at all**. The W3C corpora write the expected code as an attribute —
`<error code="XTSE0010"/>` — and both conformance runners read it from the element's text content,
which is empty for an empty element. The comparison was therefore always against `""`, and empty
matched everything. `fn:load-xquery-module`, which this engine does not implement, scored 4/4 on
the strength of throwing four times.

Fixing it cost 4.6 points. Reading the code from the right place gave most of that back — many
errors carry their code in a structured property rather than in the message text, so a
message-only comparison had been under-crediting correct behaviour just as hard as it
over-credited wrong behaviour.

| | published 2026-09-02 | corrected |
|---|---|---|
| W3C XSLT 3.0 | 10,224/10,630 (96.2%) | **10,034/10,630 (94.4%)** |
| W3C XQTS (XQuery) | 95.11% | **29,205/31,414 (92.97%)** |

Every XSLT conformance figure published before 2026-09-04 is overstated by roughly two points.
Historical entries in this file are left as written, with a correction banner at the top — they
record what was believed at the time. Runs now also report how many failures are "raised an error
with the wrong code", because that is a different and generally shallower defect than a wrong
result, and conflating them is what hid this in the first place.

### Casting and constructor functions leaked .NET exceptions

`xs:int('abc')` reported *"The input string 'abc' was not in a correct format."* — a raw
`FormatException`, not an XQuery error, and unmatchable against any expected code. The same
applied to numeric overflow and to casting from a type with no conversion at all.

A constructor function is defined by the spec as equivalent to a cast, so the two must report the
same codes; only the cast half had been wrapped. Both now translate: an invalid lexical form is
FORG0001, a value out of range is FOCA0002, an operand type with no conversion is XPTY0004.

Also fixed: casting to a gregorian type from an operand the spec does not permit — `xs:time` or a
different gregorian type — diagnosed a malformed lexical form for a cast that was never legal;
`fn:avg` reported XPTY0004 for boolean and anyURI operands where `fn:sum`, three lines away in the
same file, had always correctly reported FORG0006; and `fn:load-xquery-module` flattened every
failure to FOQM0002, discarding the analyzer's own classification.

Arrives via PhoenixmlDb.XQuery, so it reaches XSLT through the engine dependency.

### Source layout: one type per file

No behaviour change, and worth stating plainly because the diff is large. 37 files carrying five
or more top-level types are now one type per file, and the two files that resisted that —
`DefaultXsltExecutionContext` at 24,638 lines and `StylesheetParser` at 13,009 — are split into
partial classes grouped by concern rather than chopped by size. Largest file in either is now
about 5,000 lines.

The split was done with Roslyn rather than text matching, deliberately: this is an XSLT engine, so
string literals are full of AVT braces and brace-counting mis-locates member boundaries. It was
verified by comparing the member inventory before and after — 587 members, none missing, none
added, each matched on whitespace-normalised text — and by confirming that every field kept its
original relative order, which is the one way a partial split can change semantics.

One deliberate exception: a `file`-scoped helper became `internal`, because a file-scoped type
cannot survive being split away from its callers. It remains assembly-internal; no public surface
changed.


Thirteen more defects found by running XSpec's corpus. Stated in full, because a bare "129 to
139" reads better than the position warrants:

| | before | after |
|---|---|---|
| Suites run to completion | 129 | **139** of 284 (162 the runner can drive; 122 are XQuery or Schematron suites it does not) |
| Assertions passing | 1077 | **1152** of 1364 |
| Assertions failing | 212 | **209** |
| Suites not reaching completion | 33 | **23** |

So roughly **half** the corpus completes and **one assertion in seven still fails**. No suite lost
ground at any measured step. Measured with `phxspec --census` over the 284 top-level
`test/*.xspec` suites; a directory sweep picks up 783 and is not comparable.

### xsl:catch exposed almost none of fn:error()'s detail

`$err:value` was bound to a literal null, so the error object supplied as fn:error()'s third
argument simply vanished. Nothing ever failed loudly, because an empty sequence is a legal value
for the 1- and 2-argument forms — the wrong answer was indistinguishable from a right one. The
XQuery engine's own try/catch had bound it from the exception all along.

`$err:description` carried the engine's diagnostic rendering rather than the author's string: a
`[module:line] ` prefix and a trailing expression snippet, useful in a log and wrong in a
variable a stylesheet compares against the text it just passed to fn:error().

`$err:module` and `$err:line-number` were empty for every error a stylesheet raised itself,
because the location was read only from `XsltException` while fn:error() raises an
`XQueryException`. The evaluator already resolved that location to build its diagnostic prefix;
it now records it structurally as well.

### A failed XPath parse named neither the expression nor where it was

The message was ANTLR's raw output — "mismatched input '<EOF>' expecting {...}" followed by every
token the grammar would accept, well over a hundred of them. Against generated XSLT that is one
line hundreds of kilobytes wide, that identifies nothing. All four parse sites now append the
expression text and its origin. The first failure it was pointed at resolved in a single run,
after several that had not.

### The empty sequence has two representations, and coercion knew one

A typed `xsl:with-param` whose sequence-constructor body produced nothing bound **one empty
string**. `CoerceToType`'s per-item branch was guarded on `Length > 1`, so a zero-length array
fell through to the scalar arms where `StringValueOf(array)` manufactured an item. Which
representation a caller sees depends on how the parameter is spelled, not what it means:
`select="()"` yields null and always worked; a constructor body yields an empty array and did not.

### Nothing checked that a typed variable had ENOUGH items

Cardinality was enforced only in the "too many" direction. `as="xs:string+"` bound to a filter
that matched nothing simply succeeded, where XSLT 3.0 requires XTTE0570. The check is
type-independent — how many items there are is settled before what type they are — and a
zero-length string is explicitly one item, not an empty sequence.

### static-base-uri() inside xsl:function reported the wrong module

It returned the principal stylesheet's URI rather than the module the function is written in.
`xsl:template` pushed its module's base URI onto the static-base-uri stack; `xsl:function`
carried none and pushed nothing. Surfaced as XTSE0150 from an `fn:transform` that used
`static-base-uri()` to load itself and got a different document.

### Namespace nodes were judged against an element they would never join

XTDE0440 and XTDE0430 both describe "the element being constructed", but ran before the branch
that emits a free-standing namespace node — so a node merely being RETURNED, from a function
declared `as="namespace-node()*"`, was validated against whatever element happened to enclose the
call. Two such calls covering elements with different default namespaces were rejected as a
duplicate declaration.

### xsl:switch is not xsl:choose with a subject

Each `xsl:when/@test` supplies a sequence of candidate VALUES, and the branch is taken when the
switch operand equals one of them. The engine took the effective boolean value instead. That
raised FORG0006 on any `when` listing alternatives — and, far worse because it did not error, made
the FIRST branch match whatever the operand was, since the EBV of a non-empty string is true. The
existing coverage passed for exactly that reason and would have returned "Active" for an inactive
status. The `@select` shorthand on a branch was also parsed and ignored, so a branch matched and
then produced nothing.

### fn:transform's global-context-item arrived too late to be the focus

It was applied only as the focus for the initial template, which is established after global
variables have already been built. A stylesheet declaring `xsl:global-context-item` and reading
"." in a global raised XPDY0002 despite fn:transform having been handed the item. The two are
different things — one belongs to the template invocation, the other to the whole transformation —
and cannot share a field.

Relatedly, that condition raised XPDY0002 rather than the XTDE3086 the spec names. The check
existed in two of four entry points, and both of those tested only for a source document, so a
supplied global-context-item neither satisfied `use="required"` nor tripped `use="absent"`. All
four now share one implementation.

### xsl:result-document rejected a valid URI

`href="file:/dev/null"` — RFC 8089's minimal no-authority form, which Saxon accepts — aborted the
transform. The XTDE1500 read/write-overlap check combined the href against the base URI with the
throwing `Uri` constructor and turned any parse failure into XTDE1400. That check is overlap
detection, not a validity gate; it now parses with TryCreate throughout and reports XTDE1400 only
when the href is not a URI reference at all.

### xsl:include/@href ignored xml:base on the element carrying it

An href resolves against the effective base URI of its element, which `xml:base` overrides. The
parser used `XElement.BaseUri`, which reports the base of the DOCUMENT the element was read from
and knows nothing about `xml:base`. `ResolveEffectiveBaseUri` — already used for templates and
functions — simply was not called on this path.

## 1.6.13 - 2026-09-01

Eleven fixes found by running XSpec's 284-suite corpus against the engine. On that corpus:
102 suites ran to completion before, 129 now; 505 assertions passed before, 1077 now. No suite
lost ground at any measured step.

### fn:transform dropped parameters, and mis-identified namespaced names

`template-params` and `tunnel-params` never reached an initial MODE: `TransformAsync` passed its
with-param list and `TransformRawAsync` passed an empty one at all three of its call sites.
XSpec compiles a scenario-level `x:param` under `x:context/@mode` into `template-params`, so
whole suites ran with their parameters missing and terminated on the first assertion that read
one.

Separately, every name in an `fn:transform` option map arrives from `fn:QName()` at runtime,
carrying an interned id the parser never assigned. Namespaced names missed every lookup - and a
namespaced `initial-mode` collapsed to no namespace and ran a DIFFERENT mode that happened to
share a local name.

`initial-match-selection` was also round-tripped through an XPath string, so a sequence became
the CLR text `System.Object[]`. No expression can denote an arbitrary existing node, so that
conversion could never work; the value is carried now.

### xsl:attribute with a body escaped its content twice

The body form runs its content into the ordinary output buffer, which escapes for element
content, and the finished value was escaped again. `&` came back as `&amp;amp;`. The select and
AVT forms were always correct, so the divergence was between forms.

Nothing errors - the attribute is well-formed, just wrong - so it only surfaces when something
reads the value back. XSpec's compiler builds a `select` attribute this way around an XPath
containing `=>`, and the generated stylesheet then failed to parse. Worth 148 assertions.

### A forward-declared global with a NAMESPACED name was evaluated too early

Dependencies were collected by testing a variable reference for membership in the set of
declared names. The reference comes from the XPath parser and the declaration from the
stylesheet parser, and their interned ids can differ - so for a namespaced name the lookup
missed and the dependency was never recorded.

Nothing errored. The topological sort simply did not order the pair, and a global declared
before the ones it selects from read unbound values. It surfaced far from the cause as node
kinds collapsing: `comment()` and `element()` came back as documents, `attribute()` as an empty
string, `namespace-node()` as text.

### Other correctness fixes

- Supplied parameters overwrote global `xsl:variable`s. XSLT 3.0 §9.5: a value supplied for a
  name declared as a variable is not a parameter and must have no effect.
- The internal text marker leaked into template matching, type coercion and node-typed
  variables - three places that reasonably assume a real node.
- A global `as="text()"` variable took an id from the node store without registering it.
- Union-pattern siblings forked their group identity, so two branches of ONE rule stopped
  recognising each other and matching both raised XTDE0540 (spec bug 30402).
- `as="processing-instruction(name)"` bound a document; the named spelling had no branch and
  fell to a silent `item()` default.
- `SetInitialTemplate` mis-parsed an EQName, splitting `Q{http://x}main` at the URI's colon.

### Errors that named the code and not the problem

XTDE0555, XTTE0570, XTDE0540 and XPDY0002 reported the error code and the expected type - the
two things the author already knows - and not the actual node, mode, value or conflicting rules.
XTTE0570 was emitted from nine sites with identical text. A CLR type name was also reaching
users as `match="PhoenixmlDb.Xslt.Ast.DotPattern"`.

Three clusters were then solved in a single run each by reading the improved message.

    Xslt.Tests 1416 passed, 0 failed

## 1.6.12 - 2026-08-29

### A global variable nobody reads could fail the whole transform

Found while working through the XSpec suites, following the thread Martin Honnen started.

The engine primed a stylesheet by initializing every global variable eagerly, before running
anything. If a global's initializer needed a context item and there wasn't one, that error was
fatal. It stayed fatal even when nothing in the stylesheet ever read the variable.

The shape that bites in practice is a stylesheet invoked through a named template with no source
document, importing a module that happens to declare something like:

    <xsl:variable name="initial-document" as="document-node()" select="/"/>

The importing stylesheet never touches that variable. Priming does, and the transform dies
before doing any work. That is exactly what XSpec generates, since its test stylesheet imports
the stylesheet under test and runs it through `x:main`.

XSLT 3.0 §2.3.2 addresses this case directly:

> It is implementation-defined whether this error occurs during priming of the stylesheet or
> subsequently when the variable is referenced; and it is implementation-defined whether the
> error occurs at all if the variable or parameter is never referenced.

So the old behaviour was a legal reading of the specification. It was not the reading Saxon
takes, and real stylesheets are written against that one. We now defer: a failing initializer is
captured rather than propagated, and the error is re-raised only if something actually reads the
variable.

Deferral covers dynamic errors only. Static errors and circularity still surface at priming,
where they belong.

Two smaller things fell out of the same work. The variable fallback used to rewrite a deferred
error into "variable not bound", which named the wrong problem entirely and sent you looking in
the wrong place. And a deferred global could reach the XQuery layer as an internal wrapper
rather than a value, surfacing as "context item is not a node". That leak was already latent in
the abstract-variable path.

Across the 284 XSpec suites, the number reaching completion went from 62 to 66, and the
`XPDY0002` bucket dropped from 6 suites to 1.

### The `xslt` tool could hang forever instead of doing anything

Two `xslt` processes were found alive at 0% CPU having produced no output at all. One had been
running for 21 hours, the other for three days and nineteen hours.

A managed stack showed both parked in a console read. When a named template is invoked with
`-it` and no source document is supplied, the tool still tried to read a source from standard
input. Under a terminal that looks like a freeze. Under a script, a CI job, or an agent harness
where standard input is an inherited pipe that never reaches end-of-file, it waits forever.

When `-it` names a template the transform starts from that template and needs no source, so
there was never anything to wait for. The tool no longer reads standard input in that case.
Piping a document to an invocation without `-it` works exactly as before.

If you have ever had the tool appear to hang in automation, this was why.

## 1.6.11 — 2026-08-29

### `xsl:attribute` content leaked into the caller's sequence

Reported by Martin Honnen against XSpec's `format-xspec-report.xsl`:

    XTTE0505: Template 'scenario-html-class-attribute' return value does not match
              declared type Attribute: expected exactly one item, got 2

His objection was the right one — a template whose body is a single `xsl:attribute` cannot
express two items, so the second had to come from the engine. It did: the attribute's VALUE was
landing in the caller's result sequence while the attribute node itself was built empty.

`xsl:attribute` has two branches. The one taken when `separator` is present isolates the
enclosing sequence; the common no-separator branch did not — and `xsl:sequence` checks for an
active sequence accumulator *before* any attribute-content check. So

    <xsl:attribute name="class">
      <xsl:choose>…<xsl:sequence select="'failed'"/>…</xsl:choose>
    </xsl:attribute>

inside a typed template appended `"failed"` to the caller. Verified against his actual
stylesheet: it now emits complete HTML with the correct `class` values.

### Both CLIs report the engines they bundle

`xquery --version` read 1.6.9 while embedding `PhoenixmlDb.Xslt` **1.6.6**, so four releases of
XSLT fixes were unreachable from the command line and nothing on screen said so. Martin had to
infer it from a repro that kept failing against a version that supposedly contained the fix.

    xslt 1.6.11 (PhoenixmlDb XSLT 3.0/4.0)
      PhoenixmlDb.Xslt 1.6.11
      PhoenixmlDb.XQuery 1.6.10
      PhoenixmlDb.Core 1.6.7

A version identifies the package, not what it carries. Printing it surfaced live drift on the
first run, which this release also clears (the XQuery pin moves 1.6.9 → 1.6.10).

### Package locations without another vendor's file format

`fn:transform` could only learn package locations from a Saxon configuration document, which
made another implementation's format a de facto dependency for `xsl:use-package`. There is now
a native vocabulary:

    'vendor-options': map {
        QName('http://phoenixml.dev/ns/vendor-options', 'packages'): map {
            'http://example.org/lib.xsl' : 'lib/library.xsl',
            'http://example.org/other'   : map { 'location': 'o.xsl', 'version': '2.0' }
        }
    }

Saxon's vocabulary is still read so existing stylesheets keep working, but it is now one
recognised vocabulary rather than the only door. Options in other vocabularies are ignored
rather than claimed — the first cut matched a bare local name `configuration` in any namespace,
which would have seized a foreign vendor's option and could mask a real one.

### Typed template bodies no longer double-count their own text

Text written inside a stylesheet function went to both the sequence accumulator and the output
buffer, and the pass that recombines them assumed they were disjoint — so a template declared
`as="text()"` returned two items with identical content. Two XSpec suites went from erroring at
the Run stage to completing.

    Xslt.Tests 1315 passed, 0 failed, 1 skipped (1310 at 1.6.10)
    XSLT conformance 10237/10630 = 96.30%
    XSpec: 62 of 284 suites complete end to end

## 1.6.10 — 2026-08-27

Consumes PhoenixmlDb.XQuery 1.6.9, which carries the `format-dateTime(@untypedAttr, ...)` fix.

### Nodes from `fn:transform` kept the node but lost its tree

Reported by Martin Honnen via sxq, an XQuery implementation of Schematron. Nodes handed back
with `delivery-format='raw'` arrived stripped of their ancestors:

    fn:path()   was: /Q{}book[1]              /Q{}book[1]
                now: /Q{}books[1]/Q{}book[1]  /Q{}books[1]/Q{}book[2]

Both results claimed to be the root of their own tree — and, as he noticed, reported the SAME
path, because each was. The cross-store transport carried only the node's own serialization,
and re-anchoring reparsed that into a fresh document, so a `<book>` became a one-element tree
by construction. It now carries the serialized ROOT plus a child-index chain down to the node.

A second fault, independent and not in the report: re-anchoring ran per item, so two siblings
were parsed into two separate copies of their document and would not have shared a parent.
Each distinct root is now parsed once for the whole result, so `$r[1]/.. is $r[2]/..` holds.

His diagnosis pointed at `xsl:evaluate`; that was innocent — `fn:transform` raw with a
stylesheet function that merely selects nodes reproduces it identically.

### `document-node(element(x:report))` matched nothing

Also from Martin Honnen. A name test nested inside a kind test never had its namespace
resolved, so the matcher's "this shouldn't happen" branch returned false and the template
silently matched nothing. `element(x:report)` was broken the same way and unreported.

### Errors report instead of crashing

The CLI printed a clean error line and then rethrew, so .NET appended "Unhandled exception"
and a stack trace on top, exiting 134. It now reports and exits 2. All twelve W3C error codes
that were thrown as bare `InvalidOperationException` now carry an error code and a stylesheet
location.

### Absent-focus guards removed

Four guards claimed to handle an absent focus and could not — they caught an exception type
neither context implementation throws. Making them work breaks W3C `accumulator-061` both ways
it can be attempted, so the escaping error and the sentinel are load bearing. The misleading
code is gone and the behaviour is unchanged; see BUGS.md #17 before making them live.

    Xslt.Tests 1310 passed, 0 failed, 1 skipped (1289 at 1.6.9)
    XSLT conformance 10237/10630 = 96.30%

## 1.6.9 — 2026-08-26

One engine fix from Martin Honnen's testing, and the error-reporting problems his transcript
exposed alongside it.

### `document-node(element(x:report))` matched nothing

Reported by Martin Honnen: an XSpec report stylesheet fell through to the built-in rule and
died with XTDE0555.

A pattern's name test has its namespace URI resolved to an internal namespace ID by a pass
over the pattern steps. That pass only looked at the step's node test when it *is* a name test
— but a name test also lives one level INSIDE a kind test: `element(x:report)` keeps it in the
kind test's name, `document-node(element(x:report))` in its document-element test. Those kept
their URI with the resolved ID still null, and the matcher ends on

    // This shouldn't happen if namespace resolution is working correctly
    return false;

which is why the template silently matched nothing rather than erroring. So the same name
behaved differently one nesting level apart: `match="x:report"` matched and
`match="element(x:report)"` did not. Martin's report surfaced the `element()` form too, which
nobody had hit.

Verified with negatives as well as positives — wrong namespace, wrong local name, and
unprefixed-means-no-namespace all still correctly reject, because a fix that resolved nothing
and matched everything would pass the positive tests alone.

### The tool reported the error, then crash-dumped over it

Martin's paste showed the shape of it:

    Error: XTDE0555: No matching template found for node in mode with on-no-match='fail'
    Unhandled exception. System.InvalidOperationException: XTDE0555: No matching template …
       [11 stack frames]

exiting 134. The CLI's top-level handler printed a clean error line and then rethrew, so .NET
appended its unhandled-exception report. Every other handler there returns 2, and the XQuery
one says why: "so users don't see a raw .NET stack trace for a spec-defined error".

The rethrow was satisfying an analyzer rule that requires a catch-all to rethrow — wrong for a
command-line tool, where reporting and returning a non-zero exit IS the handling.

    now: XSLT error: XTDE0555: No matching template found …    exit 2

### Every W3C error code is an XsltException

Twelve sites threw spec-defined errors as bare `InvalidOperationException` — XTDE0555,
XPDY0002, XTDE0980, XTTE1000, XTDE0030, XTTE0990, XTTE0510 — carrying no error code, no
stylesheet location, missing the CLI's XSLT handler, and invisible to the accumulator's
deferred-error handling, which keys off the type. All now carry both.

    Xslt.Tests 1301 passed, 0 failed, 1 skipped (1289 at 1.6.8)
    XSLT conformance 10232/10630 = 96.26%, unchanged
    XSpec: the XTDE0555 bucket cleared (5 suites -> 0); those suites now progress further

## 1.6.8 — 2026-08-26

Four engine fixes, two of them from Martin Honnen's XSpec testing, and a conformance harness
that turned out to be measuring nothing at all. XSpec suites completing end to end went from
24 to 60.

### A typed template's `xsl:copy` of an attribute went to the caller's element

Reported by Martin Honnen against XSpec 4.0.3, which failed with
`XTTE0505: Template 'identity' return value does not match declared type Node: expected
exactly one item, got 0`.

The attribute was never lost — it was delivered to the wrong element. `xsl:copy` of an
attribute joined a typed template's result sequence only when nothing else was collecting
attributes, but XSpec's identity template is invoked while the CALLER's `xsl:copy` is still
collecting its own. So `@status` was appended to the caller's element and the template
returned nothing, and the error blamed the template rather than naming where the item went.

Found while fixing it: `<xsl:copy/>` with no content on a document node produced nothing at
all, because both code paths required content. A shallow copy with no content is legal.

### One implementation of global content binding, not two

The engine had two implementations of "bind a global variable from a content sequence
constructor". The eager, dependency-ordered pass honoured the declared `as` type; the lazy
on-demand pass stored the serialized content as a raw `xs:string` and ignored `as` entirely.
So one declaration bound a document node or a string depending on which pass reached it
first — and which pass ran depended on whether the dependency analysis spotted the reference.
It does not recognise EQName (`$Q{uri}local`) references, which XSpec generates throughout.

The eager path already carried a fix for this exact `XPTY0020`, from Martin's earlier DocBook
report. It had been applied to one of the two paths.

### A typed variable with empty content is `()`, not `""`

XSLT 3.0 §9.3 gives the zero-length-string rule for a variable with "neither a select
attribute nor an as attribute". The `as` clause was missing from the implementation, so every
typed empty binding held a string: `<xsl:variable as="empty-sequence()"/>` reported a count of
1, and `<xsl:variable as="element(x)*"/>` held a string rather than elements.

### Accumulators: untypedAtomic is converted to the declared type

`CoerceAtomicValue` had no arm for `XsUntypedAtomic` — what atomizing a node actually yields —
so an accumulator declared `as="xs:double"` whose rule selected `@amount` silently kept its
seed and reported it as the answer. The sibling `sum` accumulator was correct throughout,
because arithmetic operators atomize; one stylesheet gave a right sum and a wrong min.

Accumulator errors are deferred per spec, but "deferred" had been implemented as
`catch (Exception)` at five sites with three different behaviours — swallowing cancellation
and CLR faults, which is how the type bug stayed invisible. Now only genuine dynamic errors
defer, and rethrow preserves the original stack.

### `XsltException` carries an `ErrorCode`

The engine asked "which error is this?" by searching message text in seven places, five with
`Contains` — so an error merely mentioning `XTDE0640` in its prose matched as that error.

### The conformance suite was measuring nothing

Not a shipped-engine bug, but worth recording: the XSLT conformance run reported
"257 passed" having executed zero cases. The fixture checked `Directory.Exists` against the
empty directory skeleton the build creates, so every test set loaded no cases and each
reported "all filtered by dependencies" — a conclusion the code never verified. Fixed, along
with the harness refusing DTDs the corpus ships and declaring streaming unsupported when it
is 95.9% conformant.

    Xslt.Tests 1289 passed, 0 failed, 1 skipped (1204 at 1.6.7)
    XSLT conformance 10232/10630 = 96.26% — the first figure measured against a corpus
      that was actually loaded
    XSpec: 60 of 284 suites complete end to end, up from 24

## 1.6.7 — 2026-08-24

Four engine fixes, two of them reported by Martin Honnen, plus a large correction to what
the conformance suite actually measures.

### `xsl:array` honours its `select` attribute

    <xsl:array select="1 to 5"/>     gave [], must give [1,2,3,4,5]

The parser read only child content, and that element has none. `xsl:array-member` fifteen
lines below it had always honoured `select`; only `xsl:array` never did. `composite` is now
read too — no by default, so each item becomes its own member — and XTSE3185 is raised when
`select` and a sequence constructor are both present.

A second fault in the same instruction, which the reported case would not have shown: the
finished array was handed on as a SEQUENCE of its members. That still printed
`[1,2,3,4,5]` — the right answer — and broke only at the edges, where a one-member array
collapsed to its member and `composite="yes"` became indistinguishable from `"no"`.

### The `xslt` tool reads files in the encoding they declare

`File.ReadAllText` assumes UTF-8, so a stylesheet or source declaring another encoding —
the W3C corpus has many in ISO-8859-1 — decoded to U+FFFD and then failed to parse with a
message about its own mangling:

    Error: Name cannot begin with the '<U+FFFD>' character, hexadecimal value 0xFFFD.

The conformance harness had always decoded correctly, which is exactly why the corpus ran
and the shipped tool did not.

### Unicode normalization applies to character data, not to names

With `normalization-form="NFD"` an attribute written `üss="üß"` came out as
`u&#x308;ss="u&#776;ß"` — the NAME decomposed as well as the value. A name is an identity
compared by code point, so normalizing it silently renames the attribute.

### `&#xD;` in an XPath string literal survives

    string-to-codepoints('&#x9;&#xa;&#xd;')   gave 9 10 10, must be 9 10 13

An XPath expression in a stylesheet has already been through an XML parser, where `&#xD;`
is data that XML 1.0 §2.11 exempts from line-ending normalization. The XQuery parser then
applied its query-SOURCE rule (§A.2.1) a second time and could not tell that CR from a line
break. Needed `PhoenixmlDb.XQuery` 1.6.7, which this release pins.

### Conformance measurement

Not shipped in the engine, but it changes what the numbers mean. The XSLT test runner ended
its assertion switch with `_ => true`, so every assertion kind it did not implement was
reported as a PASS — including `<assert>`, the single most common assertion in the suite at
11024 occurrences. Seven kinds were missing, ~12800 occurrences in all.

With them implemented the honest figure is **96.3%**, against a previously published 98.5%
computed with assertions that could not fail. 176 real defects became visible; two are
fixed in this release.

The XQuery-side runner had the opposite defect — unimplemented assertions returned false —
which had been deflating QT3. Fixing that and seven other harness faults took QT3 from
76.56% to **95.11%**, clearing its 95% gate for the first time.

### Notes

Pins Core 1.6.7 and XQuery 1.6.7. Both were verified against the PUBLISHED packages before
this was tagged, not against sibling source — that combination is otherwise untested until
release day.

## 1.6.6 — 2026-08-23

Two engine fixes, both found by running the XSpec suite rather than the conformance corpora,
and both in the same family: a name or a namespace that is correct in the source but absent by
the time the engine looks for it.

Together they moved XSpec from 36 suites completing to 39, and from 160 assertions actually
executed to 190. Twenty-one suites advanced a stage; none regressed.

### A typed body's captured output keeps its namespace declarations

A template or variable with an `as=` type captures its body by serializing it and reparsing the
text. The wrapper's namespace declarations were built from the LIVE output scopes — but the
reparse happens after the body has finished and those scopes have popped. A prefix used inside
the captured chunk could therefore be missing from the wrapper, the reparse failed with
`'x' is an undeclared prefix`, and the failure was swallowed: the chunk came back as a plain
string. The typed template then reported

    XTTE0505: type String does not match declared type Element

which names a type mismatch and never mentions namespaces. That distance between cause and
symptom is why seven hand-written reproductions all passed — each constructed its elements
INSIDE the capture, where the serializer emits the declarations. It only breaks when elements
are COPIED in, carrying a prefix but not its binding.

The wrapper is now backstopped with the stylesheet's own prefix bindings, which are in scope
for anything the stylesheet could have constructed.

### `key()` resolves a prefixed name across module boundaries

`key('ns:name', …)` failed with `XTDE1260` ("key has not been defined") when the calling module
bound the prefix to a different URI than the module that declared the key — a normal situation
in a multi-module stylesheet, and the shape XSpec generates. Resolution now falls back to an
unambiguous match on the local name when the qualified lookup misses, which is a fallback and
not a relaxation: it applies only when exactly one declared key has that local name.

This cleared all 27 XSpec suites that were stopping on `XTDE1260`.

### Notes

`PhoenixmlDb.Core` is republished at 1.6.6 unchanged under the uniform-version policy. The real
changes at this number are here and in `PhoenixmlDb.XQuery` (`fn:partition`, the `fn` lambda
shorthand, and `fn:parse-html` reporting `FODC0006` instead of returning its input escaped).

Also in this release, but affecting the test harness rather than the engine: the QT3 runner now
reads the corpus's `<module>` declarations, so `import module` resolves. QT3 module-resolution
errors went 188 -> 40 and the pass rate 92.57% -> 92.76%.

## 1.6.5 — 2026-08-21

Seven engine fixes, all found by running real stylesheets rather than the test suites. The
largest of them unblocked 60 of the 162 XSpec suites, which had been failing before they could
execute a single test.

### Fixes

- **`xsl:copy` carries the source element's complete IN-SCOPE namespaces, not only the `xmlns`
  declarations written on it.** XSLT 3.0 §11.9.1 requires a namespace node on the copy for every
  namespace node of the original. Emitting only the local declarations is usually
  indistinguishable, because the copy lands in a tree whose ancestors re-supply the rest — but
  not when nothing re-supplies them. Under `inherit-namespaces="no"`, or for a detached copy, the
  copy kept only the prefix of its own name, and a later `resolve-QName` against it failed with
  `FONS0004` for a prefix the source plainly had. XSpec's compiler is exactly this shape:
  `x:combine` wraps the combined document in `<xsl:element inherit-namespaces="no">` and the
  compiler then copies scenarios out of that tree and resolves `@function` / `@template` / `@as`
  against the copies. Measured across the XSpec suites: suites stuck at Compile 99 → 42, reaching
  Run 39 → 84, running to Completion 24 → 36, with 58 suites advancing a stage and none
  regressing.

- **`xsl:result-document` targeting the principal output returns the empty sequence.** Its content
  is a result document and never contributes to the containing sequence constructor (§26.1). One
  with an `href` was already redirected correctly; one targeting the principal output wrote into
  the same buffer an `as=`-typed body slices for its return value, so its content was counted as
  the template's result. A template declared `as="empty-sequence()"` around a bare
  `xsl:result-document` — the shape XSpec generates for its report — raised `XTTE0505: expected
  zero items, got 1`.

- **`xsl:result-document` content contributes no accumulated items either.** The companion to the
  above: the content ran with the enclosing sequence accumulator still installed, so an
  `xsl:sequence` *inside* a result document could still leak an item into an enclosing typed body.

- **The collected-attribute stack is restored bottom-first.** Four seams saved the stack to a
  `List`, cleared it, and pushed the list back — but `Stack<T>` enumerates top-first, so the
  restore reversed it. Harmless at nesting depth 1, which is why it survived; at depth ≥ 2 the
  enclosing element sealed against its parent's buffer, losing every attribute created by the
  `xsl:attribute` instruction while the parent silently gained them, and every element built
  afterwards was shifted by one. Literal and AVT attributes never enter that stack, so ordinary
  stylesheets were unaffected and only code generators — which must compute attribute names and
  values — fell in. It accounted for `XTSE0010` in 62 XSpec suites: a generated
  `<xsl:stylesheet>` with no `@version`, `Q{uri}` names with an empty local part, and valueless
  `xsl:attribute` elements were one defect wearing three masks.

- **`fn:transform`'s `initial-template` option is an `xs:QName`, not a local name.** It was read
  as a string, discarding the namespace, so a namespaced entry point could not be selected. The
  adjacent `initial-function` option already handled this correctly.

- **An `xsl:function` with no `as=` returns text NODES for text its body produces.** The typed
  form already did; the untyped form handed back a plain string, so `boolean()` over a sequence
  of such results raised `FORG0006`.

- **`for-each-group` with `group-by` over a grounded population is streamable.** The classifier
  reported every `group-by` as not-streamable, which forced whole-input buffering even where the
  population is already materialised. A correctness fix in the classifier; runtime behaviour is
  unchanged.

### Version alignment

From 1.6.5 the engine libraries and the CLI tools built on them share a single version, so a
matching number means a compatible set. See `PhoenixmlDb.Core` 1.6.5 for the rationale.

## 1.6.4 — 2026-08-16

### Fixes

- **A typed function returning `node()*` now yields text NODES for text its body produces.** A stylesheet function whose declared return type admits text (`node()*`, `text()*`, `item()*`) never enabled text-node collection for its body, so text produced inside — most often by the built-in rule copying a source text node — fell through to the output buffer and the result was handed back as a plain string. A caller declaring `as="node()*"` then received a String and raised `XTTE0780`. The typed `xsl:variable` seam had always done this correctly, so the two disagreed on identical bodies. Reported by Martin Honnen: XSpec's `x:resolve-import` is exactly this shape, and it was the single largest blocker in that compiler.

- **A typed attribute template no longer escapes a shallow copy.** A matched attribute template with a declared type (`as="attribute()"`) captures its own result and propagates it to whatever sequence accumulator is active; under the built-in shallow-copy rule that was the *enclosing* one, so the attribute escaped the element being copied and surfaced as a loose attribute node in the caller's sequence, with the element losing it. Later fatal where that sequence is dropped into an `xsl:document` (`XTDE0420`). The child half of shallow-copy already suspended the accumulator for this reason; the attribute half now does too. Surfaced via XSpec's `gather-specs.xsl`, where every `x:variable`/`x:param` shed its attributes.

- **A function body's output slice is now relative to its own base.** The simple-content flush (reached inside comment / PI / attribute content while text is collected as sequence items) sliced and cleared the whole output buffer. Inside a stylesheet function that buffer already holds the caller's content, so the flush stole it and left the buffer shorter than the offset the function had saved — producing `ArgumentOutOfRangeException: startIndex cannot be larger than length of string`, and before that a silently corrupted document (the caller's text pulled inside a constructed comment). Reported by Martin Honnen.

- **A node result now atomizes for an atomic function return type.** Per the function conversion rules an atomic declared return type atomizes its result before converting it, so returning an attribute or element where `xs:decimal` is declared is legal. The result assembly coerced text items but left XDM nodes alone, raising `XTTE0780: … requires type Decimal but got XdmAttribute`. XSpec's `x:xslt-version` is exactly this — `as="xs:decimal"` over an expression yielding an attribute node whenever a stylesheet declares its version — and clearing it took XSpec from 1 to 63 suites reaching execution.

### Internal

- **One shared construction context for every `as=`-typed body.** The seams behind `xsl:variable`, `xsl:param`, `xsl:with-param`, a parameter's default value and `xsl:function` each grew their own save/reset/restore block and had diverged; every capture bug above was a field one seam handled and another did not. They now share a single context covering the body's base offset, document-construction depth, text collection, text/attribute content depth, the collected-attribute stack and atomic spacing, so that class of divergence is no longer representable. Result assembly stays per-seam.

### Dependencies

- Requires **PhoenixmlDb.XQuery 1.6.2**, which carries the companion `fn:QName` and `fn:namespace-uri-for-prefix` fixes.

## 1.6.3 — 2026-08-13

### Fixes

- **A nested `xsl:copy` inside a typed (`as=`) template no longer vanishes from the output, taking a spurious `XTTE0505` with it.** A typed template installs a sequence accumulator, which routes `xsl:copy` of an element down its serialize-then-reparse path: the copy is written to the output buffer, sliced back out, and reparsed into an XDM node inside a synthetic wrapper element. That serialized fragment carries only the namespace declarations it needed *at its position* — any an ancestor already declares are suppressed as redundant — so a **nested** copy reparsed on its own had an undeclared prefix and threw, and the handler had already truncated the buffer: the element was destroyed outright. Validating the declared cardinality against the resulting empty capture then reported `XTTE0505: … expected exactly one item, got 0`. The synthetic wrapper now declares the in-scope namespaces so the fragment stands alone, and the parse-failure fallback restores the markup it truncated instead of dropping it. The failure required all three of a declared `as=` type, nesting, and an `xsl:copy` parent — a literal result element parent uses a different construction path and was unaffected. Reported by Martin Honnen against XSpec 4.0.3 `src/compiler/base/resolve-import/gather/gather-specs.xsl`, which this unblocks: the resolve-import stage sits on the critical path for running XSpec suites at all.

## 1.6.2 — 2026-08-13

### Fixes

- **An `xsl:attribute` (or `xsl:namespace`) inside a typed `xsl:variable` / `xsl:param` / `xsl:with-param` body no longer raises a spurious `XTDE0420` when the construction happens inside a temporary tree.** An `as=`-typed sequence-constructor body builds a *sequence*, not a temporary tree (XSLT 3.0 §9.3) — no document node wraps it, so attribute and namespace nodes are legal members of the result. The engine left the document-construction depth at whatever the enclosing scope had, so `<xsl:attribute>` inside `<xsl:variable as="attribute()*">` looked like an attempt to attach an attribute to a document node and failed with `XTDE0420: Cannot add an attribute node to a document node`. The typed variable, param, with-param, and param-default-body seams now neutralize that depth for the body and restore it afterwards, matching what the user-function seam already did. `as="document-node()"` is deliberately excluded — that body really is wrapped in a document node. Reported by Martin Honnen against DocBook xslTNG 2.8.0 and 2.8.3 (`modules/attributes.xsl:421`), where the `<xsl:variable name="attr" as="attribute()*"><xsl:apply-templates select="@*"/></xsl:variable>` idiom appears roughly twenty times; the whole document transform failed on the sample article. Regression since the DocBook support landed in the 1.4.x–1.5.x line.

- **An `xsl:namespace` that re-declares a binding the element already has is now a no-op instead of emitting a duplicate declaration.** Adding a namespace node for a (prefix, URI) the element under construction already carries is not an error — `XTDE0430` covers only the case where the URIs *differ* — but the engine emitted both, producing two identical `xmlns:p` attributes on one start tag and output that is not well-formed XML. A conflicting URI still raises `XTDE0430`, and a redundant re-declaration of a binding an ancestor already provides is now omitted (same infoset, one fewer declaration). Found while generating DocBook xslTNG's `param.xsl` with our own engine: `tools/generate-parameters.xsl` uses `xsl:namespace-alias` to put the result root in the XSL namespace and then re-declares that same binding with `<xsl:namespace name="xsl">`, so the generated stylesheet could not be reparsed.

### Testing

- Both fixes carry regression tests (`MartinDocBookTypedAttributeVariableTests`, `NamespaceDuplicateDeclarationTests`) covering the reported shapes, the guard cases that must keep failing, and the `as="document-node()"` exclusion. Neither bug was reachable by the existing suites: the unit suite was green at 1196 and the W3C conformance suite asserts only that some tests passed, so it cannot fail on a regression. A repro harness that runs the engine against the real DocBook xslTNG stylesheets now ships in `.claude/skills/engine-repro/`; it builds a runnable xslTNG tree from a source checkout using the engine itself, with no Java, Gradle, or network dependency.

## 1.6.1 — 2026-08-04

### Fixes

- **A typed global `xsl:variable`/`xsl:param` with an optional type (`as="xs:T?"` / `as="xs:T*"`) whose sequence-constructor body executes but produces nothing now binds the empty sequence, not the empty string.** A body such as `<xsl:if test="…">` that does not fire, or `<xsl:for-each select="()">`, produced no content; for a type that permits the empty sequence the value must be `()`. The engine bound `""`, so a later value comparison atomized the variable as `xs:string` and raised a spurious `XPTY0004` (e.g. `$v lt 65536`). Both the eager and the lazily-initialized global-binding paths are corrected; the local-variable path already behaved correctly. Reported by Martin Honnen (XSpec `version-utils.xsl` `x:saxon-version`, which is empty for a non-Saxon processor). Requires the companion PhoenixmlDb.XQuery release for full XPath 3.1 §3.7.1 empty-operand comparison semantics, but this fix alone resolves the reported error.

- **A single-step `node()` kind-test pattern with a predicate (e.g. `match="node()[self::x]"`) now evaluates the predicate instead of matching on node kind alone.** The engine short-circuited on node kind for `node()`, silently dropping any predicate, so `node()[pred]` behaved like bare `node()` — matching nodes the predicate should reject and, at higher priority, pre-empting more specific template rules. Now mirrors the (already-correct) `root()` pattern handling. Reported by Martin Honnen (XSpec `gather-specs.xsl`, `match="node()[x:is-user-content(.)]"`). The sibling `document-node()[pred]` / `document-node(element(E))[pred]` forms had the same predicate-dropping short-circuit and are fixed alongside it. No effect on bare `node()`/`document-node()` or on `element()`/`attribute()`/name-test patterns.

### Packaging

- Exception stack traces from shipped assemblies no longer embed the absolute build-machine path (a `PathMap` maps the repo root to a repo-relative prefix, so a frame reads `phoenixmldb-xslt/src/…` instead of a local filesystem path). Line numbers are preserved. Release builds only.

## 1.6.0 — 2026-07-31

### Fixes

- **A prefixed name in an `element()`/`attribute()` kind test is now resolved against the stylesheet's namespaces.** A test such as `self::attribute(x:expand-text)` — where `x` is declared on an ancestor `xsl:*` element — resolves its prefix to the correct namespace, so the kind test matches the intended nodes. Previously the underlying XPath parser rejected the prefix with a spurious `XPST0081` (it saw only XQuery-prolog namespaces, never the stylesheet's), and even past that the kind test compared by local name only. Reported by Martin Honnen (XSpec `gather-specs.xsl`). Requires the companion PhoenixmlDb.XQuery release carrying the kind-test prefix deferral.

### Streaming

- **Document nodes constructed directly into element content now concatenate their content instead of being space-separated.** A streamed `xsl:for-each` producing `xsl:document` nodes into element content transmits each document's children (XSLT 3.0 §5.7.1), so adjacent documents do not take the §5.7.2 atomic separator; when the same documents are captured into a variable and later atomized (`data($docs)`), the separation is correctly preserved (§5.7.2). Under streaming the variable-and-`data()` wrapper is fused away before serialization, so the transmit-vs-atomize distinction is carried on the for-each subscription from scan time (element content ⇒ transmission; captured variable content ⇒ absorption) and consulted at the document-node serializer. Closes `strm/si-document` si-document-001/007/010; si-document-003 (data-atomized) is unchanged.

- **A document-level `copy-of(.)` / `snapshot(.)` in a streamable body now copies the whole streamed input instead of vanishing.** At the top of an `xsl:source-document streamable="yes"` body (or a `match="/"` document-node template) the context item is the document node, so `copy-of(.)` / `snapshot(.)` copies the entire input. There is no per-node streaming dispatch for a whole-document copy, so the select evaluated against the synthetic empty document node and produced nothing — a `<head/> copy-of(.) <tail/>` body emitted only the grounded `<head/><tail/>`, dropping the copied document. The document-level whole-input-buffer detector now recognizes the bare-context-item `snapshot`/`copy-of` shape (peeling a wrapping single-item sequence / filter) and buffers the input so the copy runs against the real document root. The match is deliberately narrow — only the bare context item qualifies; a `copy-of(downward/path)` stays on the streaming Snapshot-watcher path. Closes `strm/sf-copy-of` sf-copy-of-011 and `strm/sf-snapshot` sf-snapshot-0311. (The sibling typed-attribute cases sf-copy-of-003 / sf-snapshot-0303 — `copy-of(.../@value)` bound into an `attribute(*)*` variable — remain a separate open item: they need attribute-node materialization, not the whole-input-buffer routing.)

### Sorting

- **`xsl:sort` with no `collation` and no `lang` now uses the Unicode codepoint collation (the default collation's default), not a locale-aware comparison.** Per XPath F&O §5.3.4 the default collation, absent a declared `default-collation`, is the codepoint collation, so uppercase (`A` = U+0041) sorts before lowercase (`a` = U+0061); the engine's fallback used `CompareOptions.None` on the invariant culture, giving an effectively case-insensitive order (`a B c Z` instead of `B Z a c`). The codepoint default is applied only when neither `lang` nor an explicit `collation` is present — a `lang`-qualified sort keeps its locale-aware comparison, and named collations (codepoint / html-ascii-case-insensitive / UCA / case-order upper-first/lower-first) are unchanged. Closes `strm/si-iterate` si-iterate-135; the existing `insn/sort` set is unaffected (78/80, no change).

### Grouping

- **`current-group()` / `current-grouping-key()` are now absent inside a template called with `xsl:context-item use="absent"`.** These functions belong to the focus established by `xsl:for-each-group`; a template invoked with an absent context item has no focus, so per XSLT 3.0 §18.2 the current group and grouping key are unavailable there and the functions must raise XTDE1061 / XTDE1071. The engine leaked the caller's group instead, so a context-absent template called from within `xsl:for-each-group` saw the enclosing group rather than the dynamic error the stylesheet expects (`strm/si-fork` si-fork-113, si-fork-114). The two grouping pseudo-variables are now shadowed as absent on the `xsl:call-template` / `xsl:next-match` context-absent path; a normal call-template retains the focus and still sees the group. Scoped to the context-absent invocation path.

### Pattern matching

- **A relative path pattern `A/B` no longer matches a free-standing element that has no parent.** Per XSLT 3.0 §5.5.3 a pattern `ITEM/*` matches an element only when its parent is an `ITEM`; the matcher's "child-or-top" fallback wrongly reported a match for any parentless element (a temporary-tree / constructed element with no ancestors) as soon as it matched the last step, so a grounded `$insertion` element routed through `apply-templates select="[…, $insertion]?*"` under a `deep-skip` mode was processed instead of skipped, leaking its content into the output. A parentless **element** now correctly fails a multi-step name pattern, while a parentless **attribute** (which in XDM always has an owner element, but may be materialised detached from it during a streaming pass — `match="w/@id"`) still matches optimistically. Absolute (`/…`), `//…`, and parenthesised patterns are unaffected. Closes `strm/sx-SquareArrayConstructor` sx-square-array-018/019/118, `strm/sx-CommaExpr` sx-comma-018/118, `strm/sx-ExceptExpr` sx-except-118, and `strm/sx-UnionExpr` sx-union-018/118.

### Arrays

- **`xsl:value-of` now atomizes an array select by recursively flattening all members, so a member that is itself a sequence contributes each of its atoms separated by the value-of separator.** `fn:data` of an array is the concatenation of `fn:data` applied to each member, but `xsl:value-of` expanded the array only one level and string-valued each sequence-valued member into a single space-joined token — so `<xsl:value-of select="[('MHK','MMP'),('A','B')]" separator="|"/>` produced `MHK MMP|A B` instead of `MHK|MMP|A|B`. Array members (and any nested arrays / sub-sequences within them) are now flattened to their individual atoms before the separator join, matching `string-join(data($array), $sep)`. The change is scoped to the array branch of the value-of merge path; plain-sequence and node/text merging are unaffected (`strm/sx-SquareArrayConstructor` sx-square-array-032, -033, -034, -035, -135).

## 1.5.0 — 2026-07-27

### Hardening (untrusted input)
- **Stylesheet nesting-depth bound.** The stylesheet load path recurses per element-nesting level (XML build, instruction-tree parse, and the executor at transform time); a pathologically deep stylesheet is now rejected up front with a catchable `XsltException` rather than overflowing the native stack. Real stylesheets are unaffected.
- **Internal-entity expansion cap on the source/`document()` parse paths.** The `parse="xml"` source, streaming, and `document()` readers now bound internal-entity expansion, matching the rest of the engine, so a billion-laughs input cannot exhaust memory.

- **Opt-in XInclude expansion of the principal source document.** When enabled (`XsltTransformer.EnableXInclude(...)`), `<xi:include>` elements in the input document are expanded — via Core's `XIncludeProcessor` — before transformation, so `base-uri()` of nodes that exist only after inclusion reports the included file's origin URI (W3C `fn/base-uri` base-uri-052). `parse="xml"`, `parse="text"`, and `xi:fallback` recovery are all supported (via Core); XPointer is the only unsupported feature (a clear error is raised). Resolution is local-file-only by default (remote off unless explicitly allowed); a host may inject its own `IXmlResourceResolver`. Off by default — no behavior change unless enabled. Requires PhoenixmlDb.Core with `XIncludeProcessor`.
- **A fatal XInclude expansion failure on the source document now surfaces as an `XsltException`** (message + cause preserved), consistent with other source-load failures, instead of escaping as a raw `XIncludeException`.
- **`xsl:copy-of` of source elements into a temporary tree now performs a direct node-model deep copy** instead of serializing to XML text and reparsing it. A copied element retains all of its in-scope namespaces — including those an ancestor declared — which the text round-trip could silently drop when a namespace happened to already be in scope in the transient serialization context, so `in-scope-prefixes()` on the copy is now correct (`insn/copy` copy-3702). First step of the temp-tree node-model migration; other temp-tree paths are unchanged.
- **Internal: the result serializer's emission layer now routes through a single `IOutputSink` abstraction** (no behavior change). This is groundwork for building constructed temporary trees directly in the node model instead of serializing-and-reparsing; no user-visible effect in this release.
- **Internal: `xsl:element`, literal result elements, and the `xsl:copy` element shell now construct temporary-tree nodes directly in the XDM node model** (via the in-memory tree builder) rather than serializing to XML text and re-parsing, for temp-tree bodies built entirely from those instructions; bodies that still contain a source-node copy (`xsl:copy-of` of existing nodes, built-in copies) continue to use the serialize-reparse path. The migrated path is proven byte-identical to the old one (differential dual-run over the full non-streaming corpus); no user-visible effect in this release. This is the groundwork that will let `inherit-namespaces="no"` prefixed-namespace suppression and no-namespace-under-default-namespace (`xmlns=""`) be corrected at the node-model source once the source-node copy path is migrated.
- **`inherit-namespaces="no"` and `copy-namespaces="no"` now produce the correct in-scope namespaces on copied content, and the base URI of a copied element built into a temporary tree is preserved correctly.** `xsl:copy`/`xsl:copy-of` of source nodes into a temporary tree now build the copy directly in the XDM node model — where namespace undeclaration is representable and per-element base URI is node data — instead of serializing to XML text and re-parsing (XML 1.0 text cannot express a prefixed namespace undeclaration, so an inherited prefix leaked onto copied descendants and a no-namespace copy under a default-namespace parent missed its `xmlns=""`). A copied element now carries exactly its own copy-namespaces-filtered in-scope set and does not acquire the constructing element's namespaces, so `in-scope-prefixes()`/`namespace-uri-for-prefix()` on the copy are correct — bringing the W3C `insn/copy` set to 119/128 (copy-0613, -0615, -0621, -0623, -1221) and also correcting `fn/base-uri` for a copied element attached to a constructed document node. The change is scoped to source-node copies built into a temporary tree; unrelated copy and construction paths are unaffected. (A separate node-model correctness fix along the way: `string()`/`xsl:value-of` on an element copied via `xsl:copy-of` into a temporary tree previously returned the empty string; it now returns the element's string value.)

### Simple content construction (`xsl:variable` temporary trees)

- **A temporary tree (an `xsl:variable` with a body and no `as=`) built from adjacent atomic values now separates them with a single space, per XSLT 3.0 §5.7.1/§5.7.2.** A variable whose body was two `xsl:sequence select="''"` collapsed to the empty string instead of a single space, because the body routed each atomic through a fresh sequence-accumulator and the accumulator drain serialized the items without applying the "single space between adjacent atomic values" rule (the plain-string serialization path treats strings as non-atomic text). The drain now runs through the shared sequence-serializer, so `('a','b')` in a temp-tree body yields `a b` and two empty strings yield a single space. This space then correctly survives into `xsl:comment`, `xsl:processing-instruction`, `xsl:attribute`, and `xsl:value-of` simple content where the temp tree is inserted via `xsl:copy-of` (document nodes stay distinct, space-separated items) — bringing the W3C `misc/seqtor` set to 71/72 (`seqtor-036a`, `-037a`, `-039a`, `-040a`). The change is scoped to the no-`as` variable-body drain; attribute-content (no separator) and already-serialized (element/comment/PI) paths are unaffected.

### Serialization

- **`fn:xml-to-json` now emits `<number>` values in canonical JSON-number form and `\u`-escapes DEL and the C1 controls, escaping the solidus as `\/`.** A `<number>` element's text is an `xs:double` lexical form, but the emitter echoed it verbatim, so `007`, `-0e0`, `1E6`, `-1E-6`, `.001`, and `23.` serialized unchanged instead of as their canonical `7`, `-0`, `1.0E6`, `-0.000001`, `0.001`, and `23`. The number case now parses the text to `xs:double` and formats it with the shared XPath double-to-string rules (leading zeros stripped, `-0` preserved, canonical exponent/fixed-notation boundary). Separately, the string escaper for `escaped="true"` content passed DEL (U+007F) and the C1 control block (U+0080–U+009F) through verbatim and left the solidus unescaped; both are now handled — U+007F–U+009F are output as `\uXXXX` and `/` as `\/` (bug 29665) — bringing the W3C `fn/xml-to-json` set to 114/114. The change is scoped to the `fn:xml-to-json` code paths; the shared `json` output method and adaptive serialization are unaffected.

### Numbering (`xsl:number`)

- **`xsl:number` now reuses the last `start-at` value when the value sequence is longer than the `start-at` list, and produces correct German (`lang="de"`) cardinal and ordinal number words.** Four defects are fixed, bringing the W3C `insn/number` set to 265/267. (1) With `value=` a sequence and a whitespace-separated `start-at` list, items beyond the last `start-at` value were left un-offset (defaulted to 1) instead of reusing the final `start-at` value as XSLT 3.0 requires (`number-0107`, `-0108`). (2) German cardinals rendered 1000 as "tausend" rather than "eintausend", so `format="W"` yielded `TAUSEND`/`TAUSEND FÜNF` instead of `EINTAUSEND`/`EINTAUSENDFÜNF`; values below a million are now composed as a single word (no space around "tausend"). (3) Upper-casing German number words (`format="W"`) left ß unchanged (`DREIßIG`); it now maps to the orthographically correct `SS` (`DREISSIG`). (4) German ordinals appended a naive "ste" to the whole cardinal (`dreiste`, `zehnste`); they now ordinalize only the trailing component with correct stems — including the irregulars erst/dritt/siebt/acht and the "-t" (1–19) vs "-st" (20+, round hundreds/thousands) rule — and honour the `ordinal` inflection ending (`-e`/`-er`/`-es`/`-en`, or the CLDR `%spellout-ordinal` default `-e`), yielding `dritte`, `zehnter`, `dreizehntes`, `zwanzigsten`, `zweihunderterste`, `EINTAUSENDSTEN` (`number-0812`, `-0813`, `-0828`). Italian word numbering (`number-0829`) is unaffected — the engine has no Italian data and still falls back to English.

### Grouping (`xsl:for-each-group`)

- **Composite grouping keys are now exposed as a tuple, per-item key sequences join each group once, and dateTime grouping keys compare by their instant — bringing the W3C `insn/for-each-group` set to 81/81.** Three defects are fixed. (1) With `composite="yes"`, `current-grouping-key()` returned the key sequence as a single space-joined value, so `current-grouping-key()[1]`/`[2]` and `count(current-grouping-key())` were wrong (`italy 5`/count 1 instead of `italy`,`5`/count 2); the composite key is now unwrapped to a real sequence (`for-each-group-043`, `-072`, `-087`). (2) When a non-composite `group-by` expression yielded a key *sequence* containing duplicate values for one item (e.g. `number(@pop), string-length(@name)` = `(5, 5)`), that item was added to the target group once per duplicate value; it now joins each distinct group exactly once (`for-each-group-033`). (3) `xs:dateTime` grouping keys were bucketed by their lexical form (including the timezone offset), so equal instants written in different timezones (`13:00+02:00` vs `11:00Z`) landed in different groups; grouping-key comparison now normalizes dateTime keys to their instant with the implicit timezone applied to timezone-less values, while keeping a dateTime key distinct (not an error) from a string/numeric key of the same lexical form (`for-each-group-061`, `-062`, `-064`, `-065`). The changes are scoped to the `xsl:for-each-group` grouping-key path; no cross-package (Core/XQuery) atomic-comparison changes were required.

## 1.4.25 (2026-07-16)

A conformance release that completes `xsl:result-document` serialization, fixes a default-output-method regression introduced in 1.4.24, and corrects `xsl:sequence`-with-content construction order. `xsl:result-document` now honours its own full serialization-attribute set (XML declaration `standalone`/`output-version`, `byte-order-mark`, `escape-uri-attributes`, `cdata-section-elements`, `media-type`/`include-content-type`, `html-version`, `item-separator`, `doctype-public`/`doctype-system`, and `parameter-document`) across the `xml`, `html`, `xhtml`, `text`, and `json` output methods — bringing the W3C `insn/result-document` set to 140/140. Requires PhoenixmlDb.Core 1.2.2 and PhoenixmlDb.XQuery 1.5.5 (unchanged from 1.4.24). No breaking API changes.

**Regression fixed (introduced in 1.4.24):** the default-output-method resolution matched an `html` document element case-insensitively, so an uppercase `<HTML>` copy/identity transform was wrongly promoted to the `html` method and had a Content-Type `<meta>` injected into its `<HEAD>`. Default-method *selection* is now case-sensitive (lowercase `html` only); see the Serialization note below.

### Instructions

- **An `as`-typed `xsl:variable`/`xsl:param` whose body is an `xsl:sequence` with content now preserves construction (document) order when interleaving literal-result-elements with `xsl:sequence select=` results.** When a typed variable body produced both literal-result-elements (which stream to the output buffer) and `xsl:sequence select=` atomic values (which go to the sequence accumulator), the two were reassembled as two segregated buckets — every accumulator item first, then every serialized node — so a body such as `<e>5</e><xsl:sequence select=".*10"/><f>6</f><xsl:sequence select=".*10+1"/><g>7</g>` iterated over `1 to 3` under `as="xs:integer*"` produced `10 11 20 21 30 31 5 6 7 5 6 7 5 6 7` instead of the correct `5 10 6 11 7 5 20 6 21 7 5 30 6 31 7`. The variable-binding path now installs the same `AsBodyCapture` position-tracking the `as`-typed template/function body path already used, recording the output offset at which each accumulator item was produced, and weaves the accumulator items and parsed serialized chunks back together in that order. The `as="document-node()"` case (a single node wrapping the whole body) keeps its historical whole-body ordering (`insn/sequence/sequence-0137a`).

### Serialization

- **The default output-method resolution now matches an `html` document element case-sensitively (lowercase).** When `xsl:output` declares no explicit `method`, a non-streamed result whose document element is `html` is promoted to the `html`/`xhtml` output method — which injects the Content-Type `<meta>`, the HTML5 DOCTYPE, and the HTML indentation default. That promotion was matching the document-element local name case-insensitively, so an **uppercase** `<HTML>` root (e.g. an identity/copy transform of an uppercase-HTML source) was wrongly promoted to the `html` method and had a `<meta http-equiv="Content-Type">` injected into `<HEAD>`, corrupting the result tree. The default-method selection now matches only a lowercase `html` local name: a lowercase `<html>` root still defaults to the html method with the injected meta (`decl/output` output-0715/0130), while an uppercase `<HTML>` root keeps the `xml` default and gets no injected meta (`insn/sequence` sequence-0601). This affects only the default-method *selection*; once a method is chosen, the html/xhtml method's own element handling (void elements, script/style raw text, the HTML5 DOCTYPE name) remains case-insensitive as the serialization spec requires.

- **`xsl:result-document` targeting the principal output now honours its own `standalone`, `output-version`, and XML-declaration settings.** An href-less `xsl:result-document` claims the primary output, but its serialization attributes were being dropped in favour of the (often absent) stylesheet-level `xsl:output`: `standalone="yes"`/`standalone="no"` never reached the XML declaration (so `<?xml … standalone="yes"?>` was emitted without the `standalone` pseudo-attribute), `output-version` was neither parsed nor applied, and a bare `<xsl:result-document/>` with no attributes emitted no XML declaration at all (falling through with `null` output declaration). The result-document now builds a synthetic output declaration even when it names no `method` (defaulting to the `xml` method so the declaration is still emitted), carrying its evaluated `standalone` (with `standalone="omit"` correctly suppressing the pseudo-attribute) and `output-version`; the same values also flow through the secondary (href) result-document path. `omit-xml-declaration="yes"` still suppresses the declaration, and the SEPM0009/SEPM0004 conflict checks are unaffected (`insn/result-document/result-document-0206`, `-0229`, `-0230`, `-0231`, `-0234`).
- **`xsl:result-document` now honours its own `byte-order-mark` and `escape-uri-attributes` serialization attributes.** Both attributes were validated at parse time but never captured into the result-document AST, so they were silently dropped on the instruction: a truthy `byte-order-mark` (`yes`/`true`/`1`, with surrounding whitespace tolerated, or an AVT that evaluates to one) emitted no leading U+FEFF, and `escape-uri-attributes="no"` still percent-encoded non-ASCII characters in URI-valued `html`/`xhtml` attributes. The instruction now parses both (as AVTs), threads them into the synthetic principal-output declaration and the secondary (href) result-document declaration, and lets the shared `FinalizeOutput` pipeline apply them — so a BOM is prepended when requested and `escape-uri-attributes="no"` leaves a non-ASCII `href` untouched. The result-document value wins over the referenced `xsl:output`, and `byte-order-mark="no"` still suppresses the BOM (`insn/result-document/result-document-0256`, `-0258`, `-0260`, `-1203`, `-0264`, `-0266`, `-0268`).
- **`xsl:result-document` now honours its own `cdata-section-elements` serialization attribute.** The attribute was never captured into the result-document AST, so the named elements' text was normally escaped (`a &amp; b`) instead of being wrapped in a CDATA section (`<![CDATA[a & b]]>`). The instruction now parses `cdata-section-elements` (as an AVT, per XSLT — `result-document-0401` uses `cdata-section-elements="{foo[1]} my:{elem} {item}"`), evaluates it at run time, splits it on whitespace and resolves each token to a QName against the result-document element's in-scope namespaces (a prefixed name against its prefix, an unprefixed name against the default namespace). The effective set is the **union** of the result-document's own list and the `cdata-section-elements` of the referenced `xsl:output` (`format=`), and is applied at content-emission time so an element whose expanded name matches is CDATA-wrapped — including the encoding-aware splitting around unrepresentable characters that the principal path already performs (`insn/result-document/result-document-0217`, `-0240`, `-0401`).
- **The `html` output method on a principal `xsl:result-document` now applies the full HTML serialization.** An href-less `xsl:result-document` with `method="html"` (or defaulted to html by the default-output-method rules) claims the principal output and routes through the shared `FinalizeOutput` pipeline, but two HTML specifics were still wrong. First, `media-type` and `include-content-type` were neither parsed off `xsl:result-document` nor carried into its synthetic output declaration, so the injected `<meta http-equiv="Content-Type">` always used `text/html` instead of the requested media type — `media-type="application/xhtml-xml"` now yields `content="application/xhtml-xml; charset=UTF-8"`, and an existing head Content-Type meta is replaced with the computed value. Second, an empty non-void element such as `<title/>` (expanded to `<title></title>`) was split across lines by the HTML indenter (`<title>`⏎`  </title>`); an empty block element now serializes inline as `<title></title>`, with no indentation whitespace inserted between the start and end tags. The empty-element inline rule applies to all `html`-method output, principal and result-document alike (`insn/result-document/result-document-0209`, `-0214`, `-0223`, `-0224`).
- **`xsl:result-document` now honours its own `html-version` serialization attribute, emitting the HTML5 DOCTYPE for the `xhtml` (and `html`) output methods.** The attribute was validated at parse time but never captured into the result-document AST, so an href-less `xsl:result-document method="xhtml" html-version="5"` (which claims the principal output and routes through the shared `FinalizeOutput` pipeline) dropped the value and emitted no `<!DOCTYPE html>`. The instruction now parses `html-version` (as an AVT — `result-document-0244` supplies it dynamically via `html-version="{$param}"`), evaluates it at run time, and threads it into the synthetic principal-output declaration and the secondary (href) result-document declaration; the shared serializer's existing `html-version >= 5.0` rule then emits the HTML5 DOCTYPE for both the `html` and `xhtml` methods. The result-document value wins over the referenced `xsl:output` (`insn/result-document/result-document-0242`, `-0244`).
- **`item-separator` is now inserted around comment and processing-instruction nodes, not only between adjacent atomic values.** When an explicit (non-absent) `item-separator` is in effect on the top level of a result sequence (an `xsl:result-document`, or the principal output), §5.7.2 sequence normalization inserts a copy of the separator between *every* pair of adjacent items — including where a comment or PI abuts an atomic value or another node. Previously the separator was only emitted between adjacent atomic values (via the atomic-adjacency tracking), so a top-level sequence such as `<xsl:comment>start</xsl:comment>` `(11,…,15)` `<xsl:comment>middle</xsl:comment>` … serialized as `<!--start-->11~…~15<!--middle-->…` with no separator around the comments; it now serializes as `<!--start-->~11~…~15~<!--middle-->~…`. Separation is scoped to the top level of the result sequence (not element children, attribute content, or comment/PI bodies), and the legacy single-space default when no `item-separator` is present is unchanged (`insn/result-document/result-document-1408`, `-1409`, `-1410`).
- **The HTML output method no longer injects insignificant whitespace into a block element that contains character data.** The HTML indenter inserted a newline + indent before the closing tag of every block element, so an element holding text — `<body>hello</body>`, `<h1>Section 1 of 3</h1>`, `<p>…</p>` — was split across lines (`<body>hello`⏎`</body>`). That both broke serialization-string matches and added insignificant whitespace to the element's string value, so an `assert-xml` tree comparison over secondary result documents failed. A block element whose closing tag is immediately preceded by character data now serializes inline; a closing tag preceded by a child-element boundary still indents normally. Applies to all `html`-method output, principal and `xsl:result-document` alike (`insn/result-document/result-document-0701`, `-1301`).
- **SEPM0009 is no longer raised for the `text`, `html`, `json`, or `adaptive` output methods.** The `omit-xml-declaration` / `standalone` conflict check (SEPM0009) fired regardless of output method, so a named `xsl:output method="text"` that carried `omit-xml-declaration="yes"` together with a `standalone` value (e.g. one surviving an import-precedence override of another `xsl:output` of the same name) aborted with SEPM0009 instead of serializing as text. Those two parameters apply only to the `xml` and `xhtml` methods (which emit an XML declaration); the check is now gated to those methods (`insn/result-document/result-document-0239`).
- **A named `xsl:output` no longer seeds the principal result sequence's `item-separator`, and an href-less `xsl:result-document` with no `format` now uses the unnamed (default) `xsl:output`.** Two href-less `xsl:result-document` defects on the principal-output resolution path are fixed. First, the principal result sequence's §5.7.2 `item-separator` was seeded from `Outputs.FirstOrDefault()`, which picks up a *named* output definition when that is the stylesheet's only `xsl:output` — so a named `<xsl:output name="f" item-separator="|"/>` wrongly injected `|` between the principal sequence's items even though a named output is only ever referenced via `@format`. The seed now comes solely from the unnamed (principal) `xsl:output`, so a result-document overriding with `item-separator="#absent"` correctly resets to the default single space (`<!--begin-->1 2<!--end-->`, not `<!--begin-->|1|2|<!--end-->`). Second, an href-less `xsl:result-document` with no `format` attribute ignored the unnamed `xsl:output` declaration and defaulted to `method="xml"`; it now inherits the unnamed output's serialization parameters, so an unnamed `<xsl:output method="text"/>` makes the result-document serialize as text (string value only, no XML declaration or element markup) (`insn/result-document/result-document-0305`, `-0202`).
- **`xsl:result-document` now honours its own `parameter-document` serialization attribute.** The attribute was never parsed on `xsl:result-document`, so a result-document that took its serialization parameters from an external `output:serialization-parameters` document was serialized with the wrong method and no character maps — a `method="json"` parameter document over an `xsl:map` produced adaptive-style output with unquoted string values and an errant `<?xml?>` declaration (`{"a":AAA,…}`) instead of JSON. Because the `parameter-document` URI is an attribute value template (its href may reference variables — `result-document-1406` uses `parameter-document="result-document-{$o}-params.xml"`), it is now resolved and loaded at run time (resolved against the module base URI, gated by the resource policy, XTDE0010 on read/well-formedness failure). Its output `method` and inline `output:use-character-maps` supplement the result-document (parameters set directly on `xsl:result-document` take precedence per §27.1); the character maps flow through the shared `FinalizeOutput` character-map pipeline for both the principal and secondary (href) result-document paths — so the JSON map serializes with quoted string values, no XML declaration, and its keys rewritten by the character map (`{"AAA":"AAA",…}`) (`insn/result-document/result-document-1406`). Other simple serialization parameters carried by a result-document parameter document beyond `method` and character maps are not yet consumed.

## 1.4.24 (2026-07-14)

A focused output-serialization release: the HTML, XHTML, and JSON output methods and the serialization parameters. Requires PhoenixmlDb.Core 1.2.2 and PhoenixmlDb.XQuery 1.5.5. No breaking API changes.

### Serialization

- **URI-attribute escaping now works for the `xhtml` output method and honours `escape-uri-attributes="no"`.** Under the `html`/`xhtml` methods a URI-valued attribute (`href`, `src`, `cite`, `action`, `data`, `formaction`, `poster`, `srcset`, `usemap`) is percent-encoded when `escape-uri-attributes` is `yes` (the default): every character outside printable ASCII — including one the serializer emitted as a numeric character reference, such as U+0096 written as `&#x96;` — is NFC-normalized and emitted as its UTF-8 octets (`href="&#x96;"` → `href="%C2%96"`), while an existing `%xx` sequence is left untouched (no double-encoding) and the XML-significant characters `<`, `>`, `&`, `"` stay XML-escaped. Two defects are fixed: the `escape-uri-attributes` parameter was never read from `xsl:output`, so `escape-uri-attributes="no"` was silently ignored and non-ASCII was percent-encoded regardless (it now leaves the value to normal serialization, e.g. `href="¡"`); and the XHTML path left character-reference-encoded non-ASCII unescaped instead of percent-encoding it (`output-0102a`, `output-0102b`, `output-0102c`, `output-0103a`, `output-0103b`, `output-0141`/`0141a`/`0141b`). A bare `"` inside a URI-valued attribute is emitted as the numeric character reference `&#34;` rather than the named entity `&quot;`, even under `escape-uri-attributes="no"` — this is scoped to URI attributes only (an ordinary attribute's `"` still serializes as `&quot;`), so under `escape-uri-attributes="no"` the URI-attribute pass runs solely to re-express `&quot;` as `&#34;` while leaving `%xx` sequences, character references, and non-ASCII untouched (`output-0103c`).
- **The HTML/XHTML empty (void) element set now includes the classic HTML 4.01 / XHTML 1.0 elements `basefont`, `frame`, and `isindex`.** The `html`/`xhtml` output methods recognise the union of the classic empty set (`area, base, basefont, br, col, frame, hr, img, input, isindex, link, meta, param`) and the HTML5 additions (`embed, source, track, wbr`), matched case-insensitively. Previously only the HTML5 set was recognised, so `basefont`, `frame`, and `isindex` were serialized with an end tag (`<basefont></basefont>`) instead of as empty elements (`<basefont>` for `html`, `<basefont />` for `xhtml`). Non-void empty elements still expand to a start+end tag pair (`output-0116`, `output-0116a`, `output-0116b`).
- **`cdata-section-elements` now matches result elements by expanded QName (namespace-aware).** A `cdata-section-elements` list on `xsl:output` is a list of QNames: an unprefixed name is resolved against the default namespace in scope on `xsl:output` (XSLT 2.0+), and a prefixed name against its prefix's namespace. A literal result element (or `xsl:element`) whose *expanded* name matches a list entry now has its text wrapped in a CDATA section regardless of the prefix actually used — so with `cdata-section-elements="h1 my:h3 h5"` under `xmlns="…xhtml"` and two prefixes (`my`, `one`) bound to the same namespace, both `<my:h3>` and `<one:h3>` are CDATA-wrapped while an unprefixed `<h3>` in the xhtml default namespace is not. Previously the element name was pushed with its namespace discarded and unprefixed list names never got the default namespace, so matching degraded to a namespace-blind local-name compare that silently missed every prefixed case (`output-0138`).
- **A CDATA section splits around characters the target encoding cannot represent.** For a `cdata-section-elements` element serialized under an encoding that cannot represent some of its text (e.g. `ª` U+00AA or `ç` U+00E7 under `US-ASCII`), the character can no longer be written literally inside the CDATA section; the section now splits around it and the character is emitted as a numeric character reference outside the CDATA — `<![CDATA[foo ]]>&#170;<![CDATA[ bar]]>`. Character maps still do not apply inside CDATA (so a mapped-but-unrepresentable character is emitted as an NCR, not its mapping), and Unicode normalization runs first (an NFD-decomposed base character stays inside the CDATA while its combining mark is referenced out). Representable characters — including everything under UTF-8 — stay verbatim inside the section. Mirrors PhoenixmlDb.XQuery's encoding-aware CDATA splitting (`output-0115b`, `output-0115c`, `output-0115d`, `output-0115e`).
- **`suppress-indentation` no longer hangs on element text content (and preserves significant whitespace).** With `indent="yes"` and `suppress-indentation` naming an element that contains text (e.g. `suppress-indentation="p"` over a long `<p>Lorem … laborum.</p>`), the post-indentation suppressor entered an infinite loop on the first non-whitespace character inside the suppressed element, so the `html`/`xhtml`/`xml` methods never returned. The suppressor now advances over text content correctly and runs in linear time, and when it removes the indentation the indenter inserted before a suppressed element's closing tag it strips only the inserted `\n`+indent, preserving any significant trailing whitespace of the source content (`output-0725` [html], `output-0726` [xhtml]; also unblocks the mixed-content `output-0232` [xml]).
- **HTML5 DOCTYPE for the `html`/`xhtml` output methods.** When `html-version` is 5 or greater and the document element is the `html` element, serialization now emits an HTML5 `<!DOCTYPE …>` immediately before the document element (after any XML declaration and any leading comment/PI). The doctype name preserves the element's exact spelling — `<HTML>` yields `<!DOCTYPE HTML>`, `<HtMl>` yields `<!DOCTYPE HtMl>` — and it is emitted even when only `doctype-public` (not `doctype-system`) is set (W3C bug 20264 ruling). No DOCTYPE is emitted when the document element is not `html` (e.g. a `<body>` or `<input>` root) (`output-0208`…`0210`, `0212`, `0229`, `0233`).
- **Foreign-namespace XHTML documents serialize by XML rules.** For the `xhtml` output method, a document element in a namespace other than `http://www.w3.org/1999/xhtml` is treated as foreign: no HTML empty-element handling, no injected Content-Type `<meta>`, and no HTML5 DOCTYPE (`output-0214`). A document element in no namespace keeps the previous lenient handling.
- **The `item-separator` serialization parameter on the principal `xsl:output` is now honoured.** During §5.7.2 sequence normalization, a specified (non-absent) `item-separator` is inserted between every pair of adjacent items of the result sequence with no extra whitespace — so `item-separator="~"` over `(11,…,20)` serializes as `11~12~…~20`, and a whitespace or newline separator is used verbatim. When `item-separator` is absent, adjacent atomic values keep the legacy single-space default. Previously the declared separator was ignored and a single space was always used (`output-0703`, `output-0709`, `output-0718`, `output-0719`).
- **`script` and `style` content is now raw text (unescaped) under the `html` output method.** Per XSLT/XQuery Serialization 3.0, `script` and `style` are CDATA (raw-text) elements in HTML: their text content is emitted verbatim, so `<`, `>`, and `&` stay literal (e.g. `<script>document.write("<EM>…</EM>")</script>` no longer becomes `&lt;EM&gt;…&lt;/EM&gt;`). Element-name matching is case-insensitive (`SCRIPT`/`Style`). This applies only to the `html` method and only to no-namespace elements — the `xhtml` method still serializes `script`/`style` by XML rules, and ordinary elements still XML-escape their content (`output-0154`, `output-0159`).
- **DOCTYPE identifier quoting and empty-`doctype-system` handling.** A `doctype-public`/`doctype-system` identifier that contains a `"` is now delimited with single quotes so the emitted declaration stays well-formed — `doctype-system` `ABC"DEF` serializes as `'ABC"DEF'` rather than a `"`-broken `"ABC"DEF"` (identifiers without a `"` keep double quotes) (`output-0311`). A zero-length `doctype-system` value is treated as if the parameter were absent, so no `<!DOCTYPE>` is emitted; this lets an empty `doctype-system` (from a higher-import-precedence `xsl:output`, or from `xsl:result-document doctype-system=""`) override an inherited non-empty value back to "none" (Serialization erratum E31; `output-0312`, `output-0313`). `xsl:result-document` now also reads the `doctype-public`/`doctype-system` attributes (AVTs) and applies them over the referenced `xsl:output`.
- **XHTML default-namespace (prefix-stripping) serialization for HTML5 content namespaces.** Under the `xhtml` output method, an element in one of the HTML5 content namespaces — XHTML (`http://www.w3.org/1999/xhtml`), SVG (`http://www.w3.org/2000/svg`), or MathML (`http://www.w3.org/1998/Math/MathML`) — that is bound via a namespace *prefix* in the result tree is now serialized in the conventional default-namespace form: the element name is emitted as its local name with the namespace declared as the default `xmlns` (dropping the now-unused `xmlns:prefix` declaration), and the HTML5 DOCTYPE uses the local name. So a `<h:html xmlns:h="…xhtml">…<s:svg xmlns:s="…svg">` result serializes as `<!DOCTYPE html>` / `<html xmlns="…xhtml">…<svg xmlns="…svg">` with no `h:`/`s:` prefixes. Foreign-namespace elements keep their prefixes (XML rules), an element already using the default namespace is left untouched, and the `xml` output method is unaffected (`output-0211`, `output-0221`, `output-0225`, `output-0226`).
- **The `html` output method now performs the same HTML5-content prefix normalization as `xhtml`, including on ancestor and attribute declarations.** Under the `html` method (with `html-version="5.0"`), a prefixed SVG/MathML/XHTML element is re-expressed with a default `xmlns` and its prefix dropped, and — matching the W3C decl/output ruling (MHK 2019-04-11, "treat the XHTML rules as definitive; the HTML spec is inadequate here") — the namespace declarations for those three namespaces are removed wherever they appear, including on an *ancestor* element such as `<body xmlns:svg="…">` (previously the ancestor `xmlns:svg` survived). A prefixed attribute in one of the three namespaces keeps its prefix (attributes have no default namespace) and its `xmlns:prefix` declaration is re-established on the owning element, following the attributes. Foreign (non-HTML5) namespaces keep their prefixes and declarations, and plain HTML output with no foreign namespaces is unchanged (`output-0602a`, `output-0602b`, `output-0603a`).
- **A whitespace-padded `method` value on `xsl:output` is normalized.** The `method` token is now trimmed before matching, so `method=" xhtml "` (or any padded built-in method) selects the intended output method instead of silently degrading to `xml`. Validation already trimmed the value; the mapping now does too (`output-0221`).
- **The default output method now resolves from an `html` document element (Serialization 4.0 §Default Output Method).** When `xsl:output` specifies no explicit `method`, a serialized non-streamed result whose document element is named `html` (case-insensitive) now selects the `html` output method (the `html` element in no namespace) or the `xhtml` output method (the `html` element in the XHTML namespace) instead of falling back to `xml`. That in turn applies the resolved method's serialization: the injected Content-Type `<meta http-equiv="Content-Type" content="text/html; charset=…">` as the first child of `<head>`, the HTML5 DOCTYPE, the URI-attribute escaping, and the `html`/`xhtml` indentation default (`output-0715`, `output-0130`). An explicit `method` always wins, and a document element that is not `html` — or an `html` in a foreign namespace — keeps the `xml` default. The resolution is deliberately confined to the normal non-streamed primary result: the streamed / for-each-group buffered serialization path is unchanged, so streamed `html`-rooted output keeps its prior serialization byte-for-byte.
- **A NODE serialized inside JSON now honours `json-node-output-method` (XSLT 3.0 §26.1).** When the `json` output method serializes a sequence that contains a node and `json-node-output-method="html"` (or `"xhtml"`) is in effect, the node is now serialized using that output method — producing HTML/XHTML markup (void-element handling and the injected Content-Type `<meta http-equiv="Content-Type" content="text/html; charset=…">` as the first child of `<head>`) which becomes the JSON string value — rather than being reduced to the node's string-value. The default `json-node-output-method="xml"` still serializes the node as XML markup, and a non-node atomic value is unaffected (`output-0716`). Nodes captured as map-entry LRE content are pre-serialized to a markup string during construction and remain outside this path (`output-0702` is unchanged).
- **The `parameter-document` attribute on `xsl:output` is now read and applied (XSLT 3.0 §26.1).** When `xsl:output` (named or unnamed) carries `parameter-document="…"`, the referenced `output:serialization-parameters` document (namespace `http://www.w3.org/2010/xslt-xquery-serialization`) is loaded and its serialization parameters are merged in — simple `<output:…value="…"/>` parameters (e.g. `method`, `omit-xml-declaration`) fill in any attribute not written directly on the `xsl:output`, and inline `<output:use-character-maps><output:character-map character="…" map-string="…"/></output:use-character-maps>` character maps are applied at serialization time. The document href is resolved against the base URI of the module that declared the `xsl:output`, so a parameter document sitting beside an `xsl:include`d module in a subdirectory resolves correctly. Previously the attribute was ignored entirely, so the requested method and character maps had no effect (`output-0706`, `output-0706a`, `output-0720`, `output-0722`).

## 1.4.23 (2026-07-12)

A large conformance release across pattern matching, modes and accumulators, XSLT 3.0 packages, `xsl:copy` namespaces, and XPath string literals. Requires PhoenixmlDb.Core 1.2.2 and PhoenixmlDb.XQuery 1.5.5 (for the inherited-namespace `namespace::` axis and raw-`&` XPath string literals). No breaking API changes.

### Patterns

- **Chained predicates in a match pattern now use XPath filter semantics.** A pattern with two or more predicates — e.g. `match="x[(position() mod 2)=1][position() &gt; 3]"` — now applies each predicate to the sequence that survived the earlier predicates, so `position()`/`last()` in a later predicate re-index against the survivors. Previously every predicate was tested against a single position, so a chained positional pattern matched the wrong nodes (`match-021`…`match-028`). Single-predicate patterns are unchanged.
- **More pattern forms now match.** `union`/`intersect` as pattern operators are disambiguated from a leading lone `/` (`/ union /*`); `child::document-node()`; a variable-reference pattern carrying a predicate (`$v[@att1='a']`); a parenthesized pattern with a positional predicate (`(doc/descendant::foo)[2]`); `root()` (matching any root — a document node or a parentless element) with a predicate (`root()[self::A]`); and XPath comments or whitespace inside a parenthesized pattern.

### Modes

- **`initial-mode="#default"` selects the declared default mode.** `#default` now resolves to the mode named by the package/stylesheet `default-mode` (rather than collapsing to the unnamed mode); `#unnamed` selects the unnamed mode. A package-level `xsl:mode` with no explicit visibility is private and is not an eligible initial mode unless the package's `@default-mode` names it (**XTDE0045**).
- **Mode-scoped accumulators are evaluated on the streamed initial-mode path.** When a streamable initial mode's `match="/"` template reads `accumulator-after('…')` against the document node, the mode's applicable accumulators (`use-accumulators`) are now evaluated over the tree instead of returning their initial value. Reading an accumulator that is not applicable to the initial mode's source tree now raises **XTDE3362** (rather than the generic XTDE3340) (`mode-1107a`/`b`/`c`).

### Expressions

- **A raw `&` in an XPath string literal no longer fails to parse.** An XPath string literal such as `select="'Special characters$&amp;'"` — where the XML parser has already decoded `&amp;` to a literal `&` before the expression reaches the XPath parser — previously raised `XPST0003: token recognition error`, because the underlying XQuery lexer treated `&` as the start of an entity reference. The stylesheet XPath parser now opts into `AllowRawAmpersand`, so a bare `&` is a literal ampersand (XPath, unlike XQuery, has no entity references). Fixes the whole W3C `misc/regex` test `regex-070` (modes a–l), which previously failed compilation as a unit because of a single `&` in one mode's default parameter.

### Serialization

- **`xsl:copy-of copy-namespaces="no"` no longer drops a copied element's own default namespace.** When a deep copy retained only the namespaces used by each element's name, a descendant (or a copy root) whose default namespace was *inherited* rather than locally declared lost that namespace entirely and silently adopted an ancestor's default namespace in the new output context. A dropped (unused) namespace is no longer recorded in the serializer's in-scope tracking — so it can no longer make a descendant believe a namespace it never emitted is already in scope — and namespace fixup now covers the default namespace (prefix `""`), not only prefixed elements. Fixes copy-of of SOAP-style payloads with `copy-namespaces="no"` where a body element in a distinct default namespace was re-parented under a differently-namespaced envelope (insn/copy-4901, copy-5201).

### Packages

- **`xsl:original` is resolved for every overridden component kind.** An `xsl:override` of a function (including when taken as a function item or partially applied), a variable (`$xsl:original`), an attribute-set (`use-attribute-sets="xsl:original"`), or a template rule can now invoke/reference the component it overrides — previously only some kinds worked.
- **Accepted components are visible and validated.** `xsl:accept` is applied with correct specificity (explicit name &gt; partial wildcard &gt; `*`), validates that an accepted name exists in the used package, and accepted variables, attribute-sets, and templates now resolve in the using package.
- **`xsl:override` is statically validated.** A disallowed child of `xsl:override` (**XTSE0010**), an overriding component that does not correspond to an overridable component of the used package (**XTSE3050**), and an incompatible attribute-set override (**XTSE3060**) are now diagnosed instead of silently accepted.
- **Component references resolve within their own package's scope.** A component's reference to a variable, attribute-set, or accumulator is resolved against its own package (including that package's private components) rather than a flattened global registry, so same-named components and diamonds across packages resolve correctly.
- **More package/entry-point errors are detected.** An initial named template invoked as an entry point must be public (**XTDE0040**); `xsl:mode/@name` rejects reserved `#`-tokens (**XTSE0020**); `xsl:import`/`xsl:include` of an `xsl:package` is rejected (**XTSE0165**); a `visibility` attribute on a template *rule* is rejected (**XTSE0500**); and an implicit mode exposed as private is ineligible as an initial mode (**XTDE0045**).
- **`xsl:use-package/@package-version` selects the correct version.** Version-range matching now picks the correct available package version by the spec's ordering — including pre-release ordering (`2.0.0-alpha` &lt; `2.0.0-beta` &lt; `2.0.0`) — rather than the first declared; the highest match is chosen (or the lowest, per a caller-supplied resolution policy).
- `xsl:key` declarations are now local to the package that declares them (XSLT 3.0 §3.6.2). A key name declared in a used (library) package is no longer visible to the using package, and two packages that each declare a key of the same name now index independently instead of merging into one shared index. `key()` resolves definitions against the package owning the executing template or function.
- Three more component kinds are now resolved package-locally, matching the same rule:
  - **Global variables.** When a diamond of packages contributes a same-named global with different values — an `xsl:override` on the same variable along two routes, or two used versions of the same package — each package's components now see their own package's value instead of one shared binding.
  - **Named `xsl:output` + `xsl:character-map`.** An `xsl:result-document`/`@format` naming an output declared in a used package now resolves that output, and its `use-character-maps`, against the declaring package (previously `XTDE1460`). A namespace that is the result namespace of an `xsl:namespace-alias` is now retained in the serialized result even when its prefix is in `exclude-result-prefixes`.
  - **`xsl:namespace-alias`.** An alias now rewrites only literal result elements produced by components of the package that declared it, so two packages can alias the same stylesheet namespace to different result namespaces without interfering.
- Template-rule conflict resolution now honours cross-package import precedence (XSLT 3.0 §6.6.2). A template rule brought in via `xsl:use-package` has lower import precedence than the using package's own rules, including one supplied inside `xsl:override`. Import precedence dominates priority, so an override rule now wins over a used-package rule even when the used rule declares a higher priority; ties at the same precedence still fall back to priority then document order.
- **Cross-package component conflicts are now detected (`XTSE3050`).** When two distinct `xsl:use-package` instances each contribute a visible component of the same kind and name — two independent used packages that each expose the same (e.g. unnamespaced) symbol, or the same package reached along two routes in a diamond (an `xsl:include`d module that also uses the package plus another `xsl:use-package`) — the using package now raises `XTSE3050` instead of silently keeping the first. A component resolved by `xsl:override`, one that only one package exposes, and one hidden by `xsl:accept visibility="hidden"` do not conflict; a public global inherited transitively through an intermediate package (diamond over different versions/overrides) is resolved package-locally and does not conflict. Relatedly, an `xsl:accept` naming a function with its required arity (`p:f#0`, erratum E36) is now correctly matched and applied — previously the arity suffix left the accept silently inert.
- A **private global variable of a used (library) package** is no longer visible to the using package. A top-level component of an `xsl:package` is private by default, and only `public`/`final`/`abstract` (or components exposed as such via `xsl:expose`) are visible across the `xsl:use-package` boundary. A reference to a private used-package variable from the using package now raises **XPST0008** instead of silently resolving (`use-package-006`, `use-package-007`). The variable is still resolvable inside its own package — a public function or global of the used package may reference its private siblings, and `$xsl:original` bindings, `xsl:override`, and diamond/per-version package-local resolution are unaffected — and plain `xsl:import`/`xsl:include` cross-module references are untouched.

## 1.4.22 (2026-07-09)

Serialization character-maps, pattern/mode conformance, and a concurrency-robustness fix. Requires PhoenixmlDb.Core 1.2.2 and PhoenixmlDb.XQuery 1.5.4. No API changes.

### Character maps

The character-map serialization path was reworked: astral (beyond-BMP) `xsl:output-character/@character` values are kept and mapped (the map is keyed on code point, not `char`); maps are applied *before* XML-escaping, so a map for `<`, `>`, or `&` fires; a mapped character outside the declared output encoding emits a numeric character reference; and mapped output is protected from Unicode normalization of the surrounding text.

### Serialization

- `xsl:output` declarations with the same expanded-QName name but different prefixes now merge (previously keyed on the lexical prefix, so `one:temp` and `two:temp` in the same namespace didn't).
- A `>` in a processing instruction serialized under the HTML method raises **SERE0015** (HTML terminates a PI with a bare `>`).

### Patterns and modes

- `xsl:mode` enumerated attribute values (`on-no-match`, `on-multiple-match`) are whitespace-normalized before validation, so surrounding whitespace no longer raises a spurious `XTSE0020`.
- Whitespace between a pattern's node test and its predicate is permitted (e.g. `letters (:comment:)[true()]`, where comment-stripping leaves a space).

### Robustness

- `ScopedOutputBuffer` is now safe when `_output` is cleared underneath an open scope (an `xsl:result-document` or finalize/flush path). The written length clamps to zero and disposal only shrinks the buffer, so this no longer throws `ArgumentOutOfRangeException` (which surfaced intermittently under concurrent load) or pads the buffer with NUL characters.

## 1.4.21 (2026-07-09)

Serialization output-method conformance — the HTML/XHTML method and serialization-error validation. Requires PhoenixmlDb.Core 1.2.2 and PhoenixmlDb.XQuery 1.5.4. No API changes.

### HTML / XHTML output method

- **URI-attribute escaping.** A URI-valued attribute (`href`, `src`, and the rest) is now NFC-normalized before its non-ASCII octets are percent-encoded, so a decomposed character encodes as its composed UTF-8 octets (matching the XQuery serializer).
- **XHTML empty elements.** The XHTML method emits well-formed empty elements (`<br />`) rather than the HTML minimized form.
- **Content-Type meta.** An existing `http-equiv="Content-Type"` `<meta>` is replaced with the computed media-type and charset, rather than skipped, so the document carries a single correct declaration.

### Character maps on attribute values

A character map now rewrites attribute values as well as text content (per §20), excluding URI-valued attributes under the HTML/XHTML methods (where `escape-uri-attributes` governs instead).

### Serialization-error validation

Invalid serialization parameters now raise the correct W3C Serialization 4.0 errors instead of silently producing output: **SESU0007** (an `encoding` the runtime can't produce), **SESU0011** (an unsupported `normalization-form`), **SEPM0004** (`standalone`/`doctype-system` with a result that isn't a single well-formed document element), **SEPM0009** and **SEPM0010**. The `undeclare-prefixes` output attribute is now parsed and honored.

### Control characters in attribute values

Control characters (DEL, `U+0080`–`U+009F`, `U+2028`) appearing in an attribute value now serialize as numeric character references instead of being written literally (which silently lost them on re-parse).

## 1.4.20 (2026-07-09)

Non-streaming type and serialization correctness, plus more streaming breadth. Requires PhoenixmlDb.Core 1.2.2 and PhoenixmlDb.XQuery 1.5.4. No API changes.

### Fix: `fn:available-system-properties` returns a sequence of `xs:QName`

The function returned a single non-QName item, so binding its result to `as="xs:QName*"`/`xs:QName+` raised `XTTE0570`. It now returns each system-property name as an `xs:QName`, matching the XSLT 4.0 signature.

### Fix: atomic `as=` atomizes a temporary-tree or node body

An `xsl:variable`/`xsl:param`/`xsl:with-param`/`xsl:function` declared with `as="ATOMIC-TYPE"` whose body is a sequence constructor (a temporary tree) or a `select` yielding nodes now atomizes that value and casts it to the declared atomic type — `xs:date`, `xs:time`, `xs:dayTimeDuration`, `xs:anyURI`, `xs:untypedAtomic`, and the rest — instead of leaving a raw result-tree-fragment (which raised `XTTE0780`, or made `instance of` return false). A subtype guard keeps `xs:dayTimeDuration` from being widened to `xs:duration`; a node/`item()`/map/array `as=` type keeps its nodes unchanged. All atomic coercion now routes through one shared caster.

### Fix: invalid serialization-parameter values are rejected

Invalid `yes`/`no`, enumerated, and pseudo-boolean values on `xsl:output`, `xsl:result-document`, and `disable-output-escaping` (e.g. `indent="TRUE"`, `standalone="1"`, `disable-output-escaping="YES"`) now raise `XTSE0020` at compile time instead of being silently ignored.

### Streaming: namespaces preserved when copying a streamed element

A streamed `xsl:copy-of` / `fn:copy-of` / `fn:snapshot` that selects an element by a striding path — `copy-of(/*/*:description)` against a document whose namespaces are declared on ancestors — now preserves the copied element's prefix and its in-scope namespace declarations (the streamed event pipeline previously carried only local names). `copy-namespaces="yes"` emits the full in-scope set; `copy-namespaces="no"` emits just what the element and its attributes use.

### Streaming: conditional and absorbing `xsl:for-each` select, and more

An `xsl:for-each` whose `select` is a conditional (`if(C) then … else …`) now streams the selected branch (the condition is evaluated once and the matching branch is driven). A wildcard-attribute existence climb (`ancestor::*/@*`) streams. A consuming attribute sequence such as `data(account/@value)` atomizes correctly inside a streamed `xsl:copy`.

## 1.4.19 (2026-07-08)

Streaming breadth. Requires PhoenixmlDb.Core 1.2.2 and PhoenixmlDb.XQuery 1.5.4. No API changes.

### Streaming: forwarded parameters into a materializing template body

A streamed template body that materializes its subtree (e.g. a rule whose body copies the matched node) now receives the caller's forwarded `xsl:with-param` values — both tunnel and non-tunnel — instead of seeing only parameter defaults. A tunnel parameter that gates an `xsl:copy-of` inside such a body now works.

### Streaming: whole-subtree `xsl:copy-of` forward

`xsl:copy-of` that copies a streamed document's whole subtree — `select="child::node()"`, or `select="."` on the document node — now forwards the live reader's events into the output at the lexical position, instead of evaluating against a closed synthetic document and yielding empty. This works with the copy-of wrapped in a literal result element, `xsl:copy`, `xsl:element`, `xsl:document`, or `xsl:result-document`.

### Streaming: §5.7.2 atomic-value separator in shallow `xsl:copy`

A shallow `xsl:copy` of adjacent atomic values on the streaming path now inserts the single-space separator that sequence normalization (§5.7.2) requires between adjacent atomic values, matching the non-streaming output (previously the values ran together). A text node correctly breaks the atomic run.

## 1.4.18 (2026-07-07)

Streaming robustness and performance. Requires PhoenixmlDb.Core 1.2.1 and PhoenixmlDb.XQuery 1.5.3. No API changes.

### Streaming: observe cancellation

A streamed transform now polls the `CancellationToken` across its streaming and whole-input-buffer loops, so a long-running or unbounded transform cancels promptly when the caller's token fires, instead of running to completion and holding the thread. A streamed transform given an already-cancelled token throws `OperationCanceledException` without doing the work.

### Fix: `xsl:try` output checkpoint is O(1), not O(N)

`xsl:try` previously snapshotted the entire accumulated output buffer (`ToString()`) on every attempt so it could roll back the try body on a caught error. Inside a streamed `xsl:for-each` that accumulates all matches into one buffer, the k-th item copied the ~k already-emitted items — O(N²) over the whole pass. It now checkpoints by buffer length and, on the rollback path, truncates back to that length (discarding exactly the failed try body's output). A per-item `xsl:try` over a large streamed input is now linear; a 100K-item catch-per-item transform drops from tens of seconds to a few.

### Linear large-element string value (via Core 1.2.1)

Picks up PhoenixmlDb.Core 1.2.1, whose XML parser resolves child nodes through an id→node index instead of a per-child linear scan, so computing (or atomizing) the string value of an element with many children is linear rather than quadratic.

## 1.4.17 (2026-07-06)

Streaming breadth and correctness. Requires PhoenixmlDb.Core 1.2.0 and PhoenixmlDb.XQuery 1.5.2. No API changes.

The streamability analysis is now **compositional** — a posture/sweep classification computed over the expression tree — rather than a fixed catalogue of recognized shapes. A single streaming plan is derived from that classification and drives the buffer/stream decision at both the template and document level. The practical effect is that many more genuinely-streamable constructs are accepted and executed as true streaming, instead of falling back to whole-input buffering or (worse) producing empty output.

### Streaming: apply-templates dispatch

`xsl:apply-templates` with a downward `select` now dispatches the matched template's body per selected node during the forward pass, threading tunnel and non-tunnel `xsl:with-param` values into the matched rule. Multi-step striding-descent selects (e.g. `select="root/item"`) dispatch correctly.

### Streaming: general comparisons over a per-item attribute tail

A general comparison whose operand is a simple map ending in an attribute-arithmetic tail — e.g. `(account/transaction/(@value*2)) = 8.64`, or `abs(@value)` — now streams: each matched node is captured and its tail evaluated per item, cheaply, without buffering the input.

### Streaming: absorbing and windowing functions

`head`, `tail`, `subsequence`, `remove`, and `insert-before` over a streamed sequence now apply their positional/window arguments during the forward pass, and `sum(seq, $default)` emits the default when the sequence is empty. `fn:unordered`/`fn:trace`/`one-or-more`/`exactly-one` pass-throughs no longer hide the streamable path beneath them.

### Streaming: atomization, separators, and sinks

`value-of`, `xsl:attribute`, and `data()` over a streamed sequence atomize each item and join with the correct separator instead of emitting raw markup. `xsl:message` and `xsl:assert` are recognized as grounding sinks (they emit nothing into the result tree). Namespace-wildcard steps (`*:name`) register a streaming match instead of bailing to empty. `xsl:result-document` with motionless content driven from a streamed pass captures its secondary output.

### Fix: `xsl:attribute` simple-content merging

`xsl:attribute select="…"` over a run of adjacent text nodes now merges them without a separator (per §5.7.2) before applying the separator to remaining items — a correctness fix shared with the non-streaming path.

### Streaming: xsl:iterate over a grounded atomic crawl

An `xsl:iterate` whose `select` grounds each crawled node to an atomic value — for example `.//*/name()` — is now correctly accepted as streamable and streamed. The streamability classifier previously rejected it with a spurious `XTSE3430` ("crawling select expression has a consuming body") because it saw the descendant crawl together with a body that reads the context item (as a map-lookup key). When the per-item result is atomic (the select ends in a grounding step such as `name()`, `string()`, `data()`, `copy-of()`), the context item is a value, not a streaming node, so accumulating a grounded map parameter and emitting it from `xsl:on-completion` is streamable — the canonical streaming histogram. A genuinely consuming iterate body over a streaming-node crawl (navigating children/descendants of the per-item node) is still rejected.

## 1.4.16 (2026-06-30)

Thread-safety completion, base-URI correctness, and streaming path-matching fixes. Requires PhoenixmlDb.Core 1.2.0 and PhoenixmlDb.XQuery 1.5.1. No API changes.

### Fix: thread-safe namespace interning (completed)

1.4.15 made `StylesheetParser.ResolveNamespaceUri` concurrent. The remaining QName-parsing intern sites in the parser now route through that same thread-safe path, so no namespace interning remains on the old non-atomic dictionary/counter.

### Fix: base URI on constructed temporary trees

A constructed document-node temporary tree now carries the stylesheet base URI, so `base-uri()` and relative-URI resolution against such a node behave correctly (previously the constructed node had no base URI).

### Streaming: path anchoring

A relative match/select pattern in streaming mode is anchored to its runtime context-root depth rather than matching at any descendant depth. A downward step such as `ITEM/PAGES` evaluated from the document node no longer spuriously matches deeper elements — which had skewed streaming aggregates such as `sum`/`avg`/`min`/`max`.

### Streaming: result-document capture

`xsl:result-document` with motionless content, driven from a streamed `apply-templates`, now captures its secondary output instead of producing nothing.

## 1.4.15 (2026-06-25)

Thread-safety fix and more streaming correctness for consuming expressions over a streamed source. Requires PhoenixmlDb.Core 1.1.9 and PhoenixmlDb.XQuery 1.4.7. No API changes.

### Fix: thread-safe namespace interning

`StylesheetParser.ResolveNamespaceUri` interned namespace URIs into a process-wide plain dictionary with a non-atomic id counter, so concurrent transforms/parses could corrupt the table, hand the same id to two URIs, or throw while another thread enumerated it. It now uses a concurrent dictionary with an interlocked counter — lock-free and safe under concurrent use.

### Streaming: consuming expressions over a streamed source

Each of these now produces correct results under `xsl:mode streamable="yes"` (the engine materializes the input where it cannot drive the consuming expression off the forward reader, rather than silently yielding empty):

- A consuming `copy-of` / `for-each` inside **`xsl:on-empty` / `xsl:on-non-empty` / `xsl:where-populated`** (including an `xsl:fork` or a consuming `xsl:comment` / `xsl:processing-instruction` in the populated content).
- A `copy-of` / `value-of` whose select is a **conditional** (`if (…) then … else …`) with a consuming branch.
- A `copy-of` / `value-of` / `xsl:variable` selecting a **climbing axis** — an attribute or ancestor path (e.g. `…/@value`).
- A consuming function call in an **attribute value template** on a constructed element (e.g. `{count(//*)}`).
- A `for-each` over a **generic `node()` kind test** (e.g. `//node()[name() = $param]`).
- An `apply-templates` over a **function-wrapped select** (e.g. `copy-of(outermost(//p))[…]`).

## 1.4.14 (2026-06-22)

Streaming correctness for consuming expressions over a streamed source. Requires PhoenixmlDb.Core 1.1.9 and PhoenixmlDb.XQuery 1.4.6. No API changes.

- **`outermost(//X)` with an inspection-only body** streams. A streamable `xsl:for-each` / chained simple-map whose source is `outermost(//X)` and whose body only inspects each matched node (ancestor/parent/self/attribute navigation, atomization) now dispatches per match without buffering — outermost deduplication is decided on the live ancestor stack.
- **Per-item set/sequence operators over a wrapped aggregation** stream — e.g. `path ! (* union $grounded)` and the `outermost`/`remove`-wrapped value-of/copy-of cases with an outer positional predicate.
- **`xsl:for-each select="snapshot(path)"`** streams: the `snapshot()`/`copy-of()` wrapper is recognized so the iteration runs over the snapshotted nodes (with attribute/text leaf kinds and multi-level ancestor navigation).
- **Intermediate positional predicate in a streamable for-each path** — e.g. `works/department/employee[1]/empnum/text()` — is now honored (a forward-countable-positional or motionless predicate on a non-leaf step), instead of being dropped.
- **Arithmetic over a streamed text node** — `head(//PRICE/text()) + 1` — works: a streamed text node's value is typed `xs:untypedAtomic` (matching a non-streamed text node), so it promotes to numeric instead of raising a type error.

## 1.4.13 (2026-06-21)

Streaming error reporting. Requires PhoenixmlDb.Core 1.1.9 and PhoenixmlDb.XQuery 1.4.6. No API changes.

### Fix: XTSE3430 surfaces for a striding-union-then-step select under streaming

A streamable select that unions two striding paths and then takes a step — `(/BOOKLIST/ITEM | /BOOKLIST/MAGAZINE)/PRICE` — is not guaranteed streamable (the union of two striding expressions is crawling). The engine already classified this as XTSE3430 at compile time, but when the stylesheet was invoked through a named initial template the streamable-mode fast path skipped the template and never reached the point where the deferred error is raised, so the transform silently produced no output. The error now surfaces. Stylesheets whose streamed input belongs to an inner `xsl:source-document` continue to stream normally.

### Fix: unknown collation raises FOCH0002 under streaming

`fn:distinct-values`, `fn:max`, `fn:min`, and `fn:index-of` raise `FOCH0002` for an unknown collation URI. When the collation argument was an expression navigating the streamed input (e.g. `distinct-values($seq, /special/unknownCollation)`), under streaming that argument evaluated to nothing and the call silently fell back to codepoint collation instead of erroring. Such a call now resolves its collation argument against the input and raises `FOCH0002`, matching non-streaming behaviour. Calls with a grounded or absent collation argument are unaffected.

## 1.4.12 (2026-06-19)

Grouping fix + streaming correctness. Requires PhoenixmlDb.Core 1.1.9 and PhoenixmlDb.XQuery 1.4.6. No API changes.

### Fix: `xsl:for-each-group group-by` with an empty grouping key (Martin Honnen)

When an item's `group-by` expression atomizes to the empty sequence, that item contributes no grouping key and is assigned to no group (XSLT 3.0 §19.2). The engine previously formed a single group with an empty (`""`) grouping key, so the body ran once over all items. It now forms no group for such items (matching Saxon). Non-empty-key grouping — distinct keys, document order, multi-value sequence keys, `current-grouping-key()` — is unchanged. Applies to both streaming and non-streaming `for-each-group`.

### Streaming: consuming expressions inside surrounding construction now stream in place

A consuming expression that sits inside surrounding constructed output — rather than as the bare top-level content of a streamable body — previously dropped its wrapper or iterated empty, because streaming was two special-cased mechanisms that didn't compose with construction. These now execute in place within linear body execution, driving the input at the expression's lexical position:

- A consuming `xsl:for-each` or `xsl:apply-templates` wrapped in literal result elements, `xsl:element`/`xsl:copy`, or `xsl:if`/`xsl:choose`.
- Per-item consuming operators in an XPath simple-map — `path ! local-name(.)`, `path ! name(..)`, `path ! (* union/except/intersect $grounded)`, `path ! (*, $grounded)`, `path ! [*, $grounded]`, and conditional/atomizing right-hand sides.
- Bounded-window functions over a streamed path used as the source of a streamable `xsl:for-each`/simple-map — `head(path)`, `tail(path)`, `remove(path, n)`, `subsequence(path, s, l)`.
- Fixed-depth wildcard steps in a streamable `xsl:for-each` select (e.g. `/*/*`).

(Continues the streaming work begun in 1.4.11. Some advanced shapes — descendant-axis windows, `outermost()`, secondary `xsl:result-document`, and a few grouping/snapshot cases — remain follow-ups.)

## 1.4.11 (2026-06-18)

Streaming correctness. Requires PhoenixmlDb.Core 1.1.9 and PhoenixmlDb.XQuery 1.4.6. No API changes.

### Fix: consuming expressions at the top of a streamable body now stream

When a consuming (input-navigating) expression sits **directly** in a `streamable="yes"` `xsl:source-document` body — or directly in a streamable `xsl:template match="/"` — it had no document-level streaming dispatch: the engine's streaming execution only engaged inside templates reached by the streaming processor, so at the document level the expression was evaluated against an empty synthetic input and produced empty, seed-only, or partial output (and in some cases an eager type error or a non-terminating walk over an unread reader).

These constructs are now recognized at the document level and routed through the engine's whole-input materialization path when — and only when — their operand actually navigates the input (a grounded operand such as a literal, range, or variable stays on the incremental streaming path, so large-input transforms are unaffected). Covered constructs:

- `xsl:try` (a consuming expression in the try body)
- `xsl:fork` (prongs that re-traverse the input, including `fork` → `for-each-group`)
- `xsl:iterate` (select navigating the input)
- `xsl:for-each-group` (population from `group-by`/`group-adjacent`/`group-starting-with`/`group-ending-with` navigating the input)
- aggregation and higher-order functions over the input — `fold-left`/`fold-right`, `sum`/`count`/`avg`/`max`/`min`/`string-join`, `boolean`/`not`/`exists`/`empty`, `one-or-more`/`exactly-one`/`zero-or-one`
- expression operators over the input — `treat as`, `instance of`, `castable as`, `union`/`except`/`intersect`, sequence construction `(a, b)`, and the square-array constructor `[ … ]`

### Fix: intermediate-step predicate in streaming aggregation

A predicate on an **ancestor** step of a streamed aggregation path — e.g. `avg(BOOKLIST/BOOKS/ITEM[@CAT='P']/PRICE)`, where the filter is on `ITEM` rather than the matched `PRICE` — was dropped, so the aggregate ran over the unfiltered set. Motionless ancestor predicates (and forward-countable positional ones such as `ITEM[3]` / `ITEM[position() lt 4]`) are now applied during the streaming pass.

### Fix: `xsl:for-each` select ending in `copy-of()`/`snapshot()` (Martin Honnen)

A streamable `xsl:for-each` whose `select` ends in a trailing zero-argument `copy-of()` or `snapshot()` step (e.g. `select="records/record/copy-of()"`) produced no output — the trailing snapshot step is now peeled and the subscription is driven off the head path.

## 1.4.10 (2026-06-17)

Two Martin Honnen fixes. Requires PhoenixmlDb.Core 1.1.9 and PhoenixmlDb.XQuery 1.4.6.

### Fix: streaming `xsl:template match="/"` fires under `streamable="yes"`

With `<xsl:mode streamable="yes"/>`, a global `<xsl:template match="/">` never fired — the streaming processor began at the root element and skipped the document node, so the built-in document rule (a text-only copy) ran and all constructed/copied element output was lost. The streaming entry now dispatches the document node to the matching user template and executes its body via the streaming subscription/active-processor machinery, falling back to the built-in crawl when no document-node template matches (existing streaming stylesheets unaffected). Known limitation (tracked follow-up): a `match="/"` body that *wraps* the streamable `xsl:for-each`/`xsl:apply-templates` in an outer constructed element is not yet covered.

### Fix: base URI preserved across temporary-tree copy boundaries (DocBook xslTNG)

`base-uri()` (and the `resolve-uri()`/`doc()` resolution that depends on it) now returns the correct base URI for nodes copied into a temporary tree and for `fn:transform` result documents. Copied nodes preserve their source base URI across the engine's serialize/reparse temp-tree boundary; constructed temp-tree document nodes and `fn:transform` results take a non-null base URI (per XSLT 3.0 §11.9.1). This fixes `FORG0002: The base URI '' is not a valid absolute URI` seen transforming DocBook xslTNG (mediaobject `@fileref` resolution).

## 1.4.9 (2026-06-15)

Fix (Martin Honnen): `fn:xml-to-json` honors the `indent` option.

`xml-to-json($x, map { 'indent': true() })` produced compact, single-line JSON — the two-argument overload validated the `indent` option but ignored it. It now pretty-prints the result (conventional two-space, one-member-per-line layout; the serialization spec leaves exact whitespace implementation-defined). String content and escaping are unchanged, so the indented output parses to the same JSON.

### Internal: unified output serialization pipeline

Output post-processing (text-strip, HTML handling, indentation, character maps, Unicode normalization, XML declaration, DOCTYPE, BOM, escape-uri, sentinel restore) now flows through a single `FinalizeOutput` path for every delivery route — node source, `XdmSequence`/initial-context-item, buffered streaming, and `xsl:result-document`. Previously each route applied a divergent subset, which had caused indentation/post-processing to be silently skipped on some paths (e.g. JSON/map input via the `XdmSequence` overload). No behavior change for output that was already correct; the previously-divergent routes now receive the complete, identical treatment. Backed by a golden serialization test matrix (method × delivery-path × indent).

### Internal: shared JSON serialization primitives

The two JSON emitters — the `method="json"` value serializer and the `fn:xml-to-json` element-tree serializer — now share their primitives: string escaping, newline/indentation, and duplicate-key detection are single-sourced rather than reimplemented per emitter. `fn:xml-to-json` indentation is produced inline during emission; the separate re-indent post-pass that previously reformatted already-serialized JSON has been removed. The two emitters remain distinct where the spec requires it (`xml-to-json` preserves `<number>` lexical form verbatim and raises `FOJS0006` on duplicate keys; the value serializer reformats numeric values and raises `SERE0022`); only the shared mechanics are unified. JSON layout parity (value-method output vs the equivalent `xml-to-json` tree) is covered by the golden matrix.

### Internal: single-sourced character escaping

XML text, XML attribute, and JSON string escaping now flow through one `CharacterEscaper` helper instead of the several near-duplicate copies that had accumulated across the serialization paths. As part of this, attribute-value serialization on every path now escapes tab/newline/carriage-return as numeric character references (`&#x9;`/`&#xA;`/`&#xD;`) — previously two of the paths emitted them literally, where XML attribute-value normalization would have silently collapsed them to spaces on re-read. JSON string escaping keeps its three distinct entry contracts (raw, lenient pass-through, and validating with `FOJS0006`); only the shared per-character escape rules are unified.

This `CharacterEscaper` now lives in `PhoenixmlDb.Core` (`PhoenixmlDb.Xdm.Serialization`, Core 1.1.9) and is shared with the XQuery engine, so both engines escape serialized output identically. XSLT output is unchanged by the move. Builds against PhoenixmlDb.Core 1.1.9 and PhoenixmlDb.XQuery 1.4.5.

No API changes. Builds against PhoenixmlDb.XQuery 1.4.4.

## 1.4.8 (2026-06-14)

Fix (Martin Honnen): JSON array as the context item for `apply-templates`.

Continuing the 1.4.7 JSON-`XdmSequence` work: when a parsed JSON **array** is fed as the initial context item to a stylesheet whose template applies via `apply-templates` (e.g. a named `xsl:initial-template` with `match="."`, common in grouping stylesheets), the array was iterated as its members — the template fired once per member, so `?*` and lookups saw a single map and failed with "Lookup requires a map or array, got String".

`apply-templates` now treats an XDM array (`List<object?>`) and an XDM map (`IDictionary`) as a single item; only the engine's sequence representation (`object?[]`) is iterated. A `for-each-group` grouping pipeline over parsed JSON now produces the expected grouped JSON.

This release also sweeps the same class of issue across the item-processing instructions: `xsl:for-each`, `xsl:iterate`, `xsl:for-each-group`, `xsl:perform-sort`, and `xsl:merge` (`for-each-item` / `for-each-source`) now treat a selected array/map as a single item rather than flattening it into members/entries (shared `SelectResultItems` helper, alongside the already-fixed `xsl:sequence` and `apply-templates`). Atomizing contexts such as `xsl:value-of` continue to flatten an array to its members, as required.

No API changes. Builds against PhoenixmlDb.XQuery 1.4.4.

## 1.4.7 (2026-06-14)

Fix (Martin Honnen): JSON input round-tripped through `TransformAsync(XdmSequence)`.

When JSON is parsed to an `XdmSequence` (e.g. via `TransformToSequenceAsync`) and fed to a stylesheet with `xsl:output method="json"` — for example an identity template `<xsl:template match="."><xsl:sequence select="."/></xsl:template>` — the result now serializes as JSON. Previously:

- A map (or array) was returned raw and the string-returning overload rendered it as its CLR type name (`PhoenixmlDb.XQuery.Execution.OrderedXdmMap`). The non-node initial-context-item path now serializes collected map/array/atomic items as JSON when the principal output method is json/adaptive/csv, sharing the same emission as the main transform path.
- A top-level JSON **array** was unwrapped to its first member. `xsl:sequence` no longer flattens the `List<object?>` array representation (an XDM array is a single item); arrays and maps also no longer flatten in the shared sequence-builder. `?*` over an array now yields its members as JSON rather than a `System.Object[]`.

No API changes. Builds against PhoenixmlDb.XQuery 1.4.4.

## 1.4.6 (2026-06-13)

Three engine fixes. No API changes.

### Fix: deeply-recursive stylesheets raise a catchable error instead of crashing the host

A recursive `xsl:function` (or deeply nested apply-templates) expands into many .NET frames per logical call, so runaway recursion could exhaust the native execution stack and abort the hosting process — a `StackOverflowException` is uncatchable in managed code. The engine now probes the remaining stack at each stylesheet-function call and raises a catchable `XTDE0000` (surfaced as `XsltException`) before the hardware limit is reached, so unbounded recursion fails cleanly and the host survives. Intentionally deep recursion can be accommodated by running the transform on a thread with a larger stack.

### Fix: key() matches attribute/text use-values against string lookup keys

`key('k', 'a')` returned no nodes when the key's `use` expression produced an attribute or text value. Such values atomize to `xs:untypedAtomic`, which was not being compared against the `xs:string` lookup key. Untyped use-values are now compared as the lookup value's type (string-to-string here), so keys defined with `use="@attr"` resolve correctly. `xs:anyURI` use-values, promotable to string, are handled the same way.

### Fix: parse-json arrays and indentation on JSON/map-sourced output (Martin Honnen, 2026-06-12)

- `parse-json('[…]')` of a top-level JSON array now yields an `array(*)` rather than a flattened sequence, so array lookup (`?N`) and grouping over the result behave as written.
- `indent="yes"` now applies when the serialized output is built from a JSON/map initial context item; the `TransformAsync(XdmSequence)` path previously skipped indent post-processing.

## 1.4.5 (2026-06-07)

### XSLT 4.0 ordered maps

`xsl:map` / `xsl:map-entry`, map constructor expressions, `xsl:record`, and JSON-object maps (`fn:parse-json` / `fn:json-to-xml` object results) now iterate in entry/insertion order as a structural guarantee, backed by the engine's `OrderedXdmMap` (requires PhoenixmlDb.XQuery 1.4.3). XSLT 3.0 left map order unspecified; XSLT 4.0 makes it a contract, and PhoenixmlDb now honors it.

Grouping into a map — `xsl:for-each-group` building map entries — emits groups in first-seen order, the same order the XML-target equivalent produced. The "don't write code that relies on map order" caveat no longer applies.

XSLT map key equality is unchanged by this release (only iteration order is now guaranteed). 469/469 XSLT unit tests green.

## 1.4.4 (2026-06-08)

Profile-driven streaming-allocation overhaul. No behavior or API changes.

### Bench: streaming-identity, 1M items

Allocation is much lower than in 1.4.3 and elapsed time is lower; peak RSS is unchanged.

### What changed

`dotnet-trace --profile gc-verbose` plus a small `GCAllocationTick` aggregator on the 1M-item `streaming-identity` bench surfaced a sequence of distinct hotspots. Each was attacked one at a time, with the bench and a re-trace gating the next step.

- **Match-context delegates cached.** `CreateMatchContext()` rebuilt seven `Func<>` delegates on every per-element template-match call (method-group conversions allocate a fresh delegate each call). The seven delegates plus the `XsltContext` instance together accounted for a large share of the original streaming-identity allocation. Delegates are now built once lazily on the transformer / processor and reused.
- **XsltContext pooled via lease pattern.** Introduced a `MatchContextLease` ref struct with `Dispose`; 17 callsites (`FindMatchingTemplate`, `FindImportedTemplate`, `pattern.Matches`, etc.) migrated to `using var mc = AcquireMatchContext(...)`. The allocating `CreateMatchContext()` is kept as a fallback for callers that need the context out of scope.
- **Scope pooled.** `PushScope` / `PopScope` draw from a per-context `Stack<Scope>` (cap 32); the lazy `Variables` / `TunnelParameters` dictionaries are `Clear()`'d in place so variable-heavy scopes reuse their hashtable rather than reallocating.
- **`Scope.Variables` and `TunnelParameters` lazy-initialized.** Most template fires bind no variables; the eager pair of empty `Dictionary<QName, object?>` per `PushScope` was a large share of the remaining allocation. Backing fields are now nullable; readers use new `VariablesOrNull` / `TunnelParametersOrNull` short-circuits in the three hot lookup paths.
- **`StreamingNodeContext` pooled (element + per-attribute).** Properties switched from `init` to `set` so a single per-processor `Stack<StreamingNodeContext>` (cap 256) can mutate fields on reuse. `CleanupStreamingNode` releases both the inner attribute contexts and the outer element context.
- **`XdmElement` pooled with backing lists.** `_elementPool` (cap 64) with `UnsafeAccessor` setters for the init-only `Namespace` / `LocalName` / `Prefix` / `Attributes` / `Children` / `NamespaceDeclarations` fields. The `List<NodeId>` attrIds and `List<XdmAttribute>` materializedAttrs are pooled in step, so their backing arrays are reused too. Safe under streaming mode — XSLT 3.0 §19 prohibits streamable templates from retaining non-grounded node refs across element boundaries.
- **`XdmAttribute` pooled.** Mirrors the existing `XdmText` pool; per-processor `Stack<XdmAttribute>` (cap 128) with `UnsafeAccessor` field setters. `MaterializeElement` stashes the materialized refs on the streaming node context so cleanup can release them.
- **Per-element collections lazy.** `StreamingNodeContext.Attributes` / `NamespaceDeclarations` are now nullable; `MaterializeElement` and the watcher dict builder treat null as empty. Most elements have one but not both, so the empty-list / empty-dict churn disappears.
- **`List<StreamingNodeContext>` pooled.** The per-element attribute carrier (plus its backing `T[]`) is now drawn from `_nodeCtxListPool` (cap 32); `Clear()` on release retains the array.
- **Allocation-free attribute enumeration.** `XdmInMemoryStore.EnumerateAttributes` returns a struct enumerator that walks `elem.Attributes` by index (no boxed `IEnumerator`) and looks up each attribute in the store — replaces the `yield`-iterator state machine on the streaming shallow-copy hot path. The legacy `GetAttributes(IEnumerable<XdmAttribute>)` is kept for non-hot consumers.

### Notes

- Pool reuse is only correct under streaming mode. Non-streaming materialization paths (`MaterializeLeafElement`, `MaterializeSubtreeFrame`, `StreamingSubtreeMaterializer`) still allocate fresh instances — those are intentionally retained.
- Cumulative output of the 1M-item identity transform is unchanged (30.3 MiB output, byte-identical).
- 463/463 XSLT unit tests stable across multiple runs.

## 1.4.3 (2026-06-06)

Two Martin Honnen 2026-06-06 reports fixed.

### Fix: streamed JSON output — string values now quoted

When `xsl:output method="json"` was driving a streaming transform, top-level `xsl:map` constructs were emitted with unquoted string values — `{"name":item 1}` instead of `{"name":"item 1"}` — producing invalid JSON. Root cause: `TransformStreamingCoreAsync` never called `BeginSequenceCollection`, so the streaming path's top-level `CreateMapAsync` fell into its no-accumulator branch which called `SerializeItemAsJson(map, adaptive: true)` — adaptive mode is by design quote-stripping. The non-streaming entry point set up sequence collection at the start and called the proper finalizer at the end; the streaming entry didn't. Both paths now share a single `FinalizeJsonOutput` helper that honors the output declaration's `method`, `indent`, `allow-duplicate-names`, and `json-node-output-method`.

### Fix: streamed JSON output — `indent="yes"` honored

Same root cause as above. Once the streaming entry point routes through `FinalizeJsonOutput`, the existing indent-threading inside `SerializeItemAsJson` (added in 1.4.2 for the non-streaming case) takes effect for streaming output too.

### Fix: stray empty array at end of `xsl:array` content

A wrapping `xsl:map-entry` containing `<xsl:array><xsl:for-each ...><xsl:map>...</xsl:map></xsl:for-each></xsl:array>` emitted an extra `[]` member at the end of the array — `[map1, map2, map3, []]`. `CreateArrayAsync` was not redirecting `_sequenceAccumulator` to the array under construction, so top-level items produced by the body (xsl:map, xsl:sequence, atomic value-of) leaked to the outer accumulator and the array itself ended up empty (only xsl:array-member contributions reached it). Per XSLT 4.0 §22, every top-level item produced by the body becomes a member of the new array. `CreateArrayAsync` now saves the outer accumulator and points it at the new array for the body's execution; `xsl:array-member` continues to write directly to the array peek as before. Affects both streaming and non-streaming paths.

## 1.4.2 (2026-06-04)

Two Martin Honnen 2026-06-04 reports fixed, plus continued streaming conformance gains and a small perf improvement.

### Fix: `xsl:output method="json" indent="yes"` honored

The JSON serializer was emitting compact output regardless of `indent="yes"`. `SerializeItemAsJson` now threads an indent flag and current depth through its recursive map/array/object-sequence branches, emitting pretty-printed JSON with two-space indentation when the output declaration requests it. The XQuery side (`XQueryResultSerializer.SerializeAsJson`) already had this wired; only the XSLT path was missing.

### Fix: `xsl:for-each-group group-by` under streaming mode

A template body-level `<xsl:for-each-group select="item!copy-of()" group-by="category">` under `<xsl:mode streamable="yes"/>` was emitting `{}` followed by raw text content of each item. `StreamingSubtreeBufferDetector` only recognized for-each-group nested inside `xsl:fork`; bare for-each-group at template body level fell into the default case and never materialized the matched subtree. The detector now requests a subtree buffer when `xsl:for-each-group` has `group-by` and a select expression that navigates the matched subtree. The existing `_streamingSubtreeBufferConsumed` path picks this up and the non-streaming `group-by` branch evaluates correctly against the buffered element.

Native streaming `group-by` inside `ForEachGroupStreamingAsync` remains a deferred follow-up; the buffer-fallback resolves the reported case and any group-by-over-downward-axis pattern that fits in memory.

### Streaming conformance: +69 since 1.4.1

`StreamingExpressionScanner` now recognizes `outermost(downward-path)` and `innermost(downward-path)` wrapping a SimpleMap with a grounded per-item constructor RHS. The matched nodes materialize as a Snapshot watcher; the wrapping SimpleMap evaluates against the materialized result. Closes ~26 tests across `sf-empty`, `sf-exists`, `sf-not`, `sf-boolean` plus a cascade in adjacent sets. Conformance moved from 1898/2358 to 1967/2358 (83.4%).

### Perf: `XdmText` pooled in streaming processor

`StreamingXmlProcessor` now reuses `XdmText` instances across the per-event Register/Remove cycle via a small instance-scoped pool. Reduces allocation on a 1M-item streamed identity transform. Snapshot materialization and body-capture paths bypass the pool so captured snapshots never alias pooled instances.

## 1.4.1 (2026-06-01)

### Fix: Blazor WebAssembly DocBook XSLT regression (Martin Honnen)

DocBook TNG pipelines running under Blazor WebAssembly were broken in 1.4.0
with errors like `Transformation terminated: No template for X` (from DocBook's
own `unhandled.xsl` `<xsl:message terminate="yes">`). CLI 1.4.0 worked fine for
the same example. Two related bugs contributed:

1. **`XsltTransformProvider.LoadStylesheetAsync` bypassed `PreloadedResources`.**
   The XQuery-side `fn:transform()` provider went straight to
   `HttpResourceLoader.GetStringAsync` for the `stylesheet-location` URL. On
   WASM (where sync-over-async HTTP isn't supported) this throws FOXT0001,
   making the dynamically-invoked DocBook module fail to load. Now mirrors the
   engine-internal pattern at `XsltTransformer.cs:28485-28505` — consults
   `PreloadedResources` first.
2. **`HttpImportPreloader`'s pre-walker missed `fn:transform()` URLs.** The
   walker only matched literal `doc()` / `document()` calls. DocBook TNG uses
   `transform(map{'stylesheet-location':'http://...'})` to chain its pipeline
   modules. Those URLs were never seeded into the auto-preload set, so a host
   relying on the walker to know what to fetch missed the pipeline modules.
   Walker now also recognises `(fn:)?transform()` with literal-URL
   `stylesheet-location`.

Net effect: DocBook XSLT pipelines under Blazor WebAssembly resume working with
the same explicit-preload pattern that worked before 1.4.0.

## 1.4.0 (2026-06-01)

W3C XSLT 3.0 streaming conformance jumped from **71.3% → 80.5% (1681 → 1898 tests passing)** via a sustained scanner/processor/engine push. **24 commits** across the streaming pipeline. **11 new W3C streaming sets reached 100%**: si-element, si-LRE, si-value-of, si-copy, si-document, sf-copy-of, sf-fold-right, sf-zero-or-one, sf-innermost, plus all six sx-GeneralComp-* variants.

### Streaming for-each inside `xsl:source-document`

`<xsl:for-each select="...">` inside `<xsl:source-document streamable="yes">` now drives the streaming pass via a new `ForEachSubscription` mechanism. Supports:

- Absolute child-axis paths (`/BOOKLIST/BOOKS/ITEM/PRICE`)
- Relative-from-root paths (`account/transaction/...`)
- Mixed sequences (`100, 101, /path` or `data(/path/@attr), 101, 102`)
- `text()` KindTest at the path tail
- Attribute axis tail (`/path/@attr`) with the matched attribute pushed as context
- Predicates on the last element step (`transaction[@value < 0]`)
- `fn:data()` unwrap around the path

Conditional wrappers (`xsl:on-empty`, `xsl:on-non-empty`, `xsl:where-populated`) correctly suppress subscription dispatch — for-each inside falls back to the buffered path that honours the wrapper's gate.

### Streaming watcher infrastructure

- Scanner descends `xsl:element/@name` and `xsl:attribute/@name`/`@namespace` AVTs for consuming expressions (e.g., `head(//AUTHOR)`).
- Scanner recognises `SimpleMapExpression(downward-path, per-item-atomic-casts)` for `path!xs:NMTOKENS(.)!xs:decimal(.)` patterns — closes all 6 sx-GeneralComp streaming sets.
- Scanner recognises `descendant::name` axis (crawling traversal) with nested same-name elements.
- Scanner recognises `snapshot(streamable-path)//tail` — closes sf-innermost and cascades into ~30 other tests across multiple sets.
- Scanner recognises positional `[1]` predicate for Head watcher.
- Scanner extracts grounded operands (literals, variable refs) from mixed comma sequences.
- Watcher resolver in `TryResolveExprFromWatchers` handles `NamedFunctionRef` and `InlineFunctionExpression` so higher-order functions (`filter`, `fold-right`) work with user `f:` function arguments.
- Aggregation watchers honour motionless predicates on the last element step (e.g., `zero-or-one(/path/ITEM[@CAT='H'])`).
- Processor materialises leaf and subtree element snapshots so `copy-of`/`snapshot` accumulators yield real `XdmElement` trees.
- Processor dispatches text-node children separately when the path tail is `text()`, preserving `..` parent navigation.

### Engine fixes

- `XdmElement._stringValue` is now populated by the `xsl:variable as="element()*"` construction path (was returning empty for `value-of select="."` on variable-constructed elements).
- `xsl:copy/@select` selecting more than one item raises `XTTE3180` per XSLT 3.0 §5.6.
- Streaming subtree materialiser precomputes element string-value bottom-up so `value-of` on snapshot elements works.

### Dependencies

- CPM pin bumped to `PhoenixmlDb.XQuery 1.4.1` (was 1.3.15) — picks up the QT3 production sweep fixes (EQName parser, deep-equal collation, fn:format-number isolation, module copy-namespaces scoping, XPTY0004 for date/time comparisons, function(*) matches map/array, etc.).

## 1.3.23 (2026-05-29)

### New: incremental streaming output + direct stream input (Martin Honnen memory report)

`TransformAsync(XmlReader, TextWriter)` (engine) and `TransformAsync(Stream, TextWriter)`
(facade) stream the serialized result incrementally to the caller's sink rather than
buffering the entire result in a `StringBuilder`. The streaming processor drains the
engine's internal output buffer at each event-loop boundary, so peak working-set delta
for a 1M-item streamed identity transform is far lower than before, by an amount that depends on
result size.

`TransformAsync(Stream, Stream)` also gained a fast path: when the stylesheet's initial
mode is streamable, the input `Stream` is wrapped directly by `XmlReader.Create` instead
of being fully read into a UTF-16 string via `ReadToEndAsync`. Non-streaming transforms
keep their existing buffered semantics.

The total allocation figure on very-large streams is
dominated by per-event XdmText/XdmAttribute/XdmComment node-store churn and is addressed
in a separate follow-up.

### New: `xsl:for-each` with absolute streamable paths inside `xsl:source-document`

`<xsl:source-document streamable="yes">` containing `<xsl:for-each select="/path">`
now drives the streaming pass per-iteration via a new `ForEachSubscription` mechanism
in the streaming scanner + processor. Previously the for-each evaluated against the
synthetic empty document and returned no items.

The scanner skips for-each inside `xsl:on-empty`, `xsl:on-non-empty`, and
`xsl:where-populated` because those wrappers have conditional execution semantics
that the unconditional subscription dispatch can't honor; those cases fall back to
the buffered path.

W3C streaming conformance gained +4 tests across `si-copy`, `si-document`,
`si-element`, `si-LRE` (1681/2358, 71.3%). Critical 100% sets (`sf-deep-equal`,
`si-attribute`, `si-apply-templates`) held.

### Internal: `StreamingSubtreeMaterializer` precomputes element string-value

Materialized subtrees from the streaming snapshot path now have their `StringValue`
precomputed bottom-up during finalization. Previously `xsl:value-of select="."` on a
snapshot returned empty because `XdmElement.StringValue` is non-lazy (`_stringValue ?? ""`).

## 1.3.22 (2026-05-23)

### Fix: `TransformAsync(XdmSequence)` preserves map/array head across JSON-chained transforms (Martin Honnen)

`XsltTransformer.TransformAsync(XdmSequence)` silently discarded non-node
head items and substituted a synthetic empty document, causing the
consumer stylesheet's `match="."` template to see an `XdmDocument`
instead of the map produced by `parse-json` in the previous transform.
`?key` lookups then tripped:

```
XQueryRuntimeException: Lookup requires a map or array, got XdmDocument
```

`TransformToSequenceAsync` already handled this case (fix shipped in
1.3.20); the string-returning `TransformAsync(XdmSequence)` overload
was missed and continued to fall back to
`engine.TransformAsync("<empty/>", options)`.

Now `TransformAsync(XdmSequence)` mirrors `TransformToSequenceAsync`'s
non-node-head handling, threading the head as the initial context item
via `TransformRawWithInitialContextItemAsync`. For Martin's repro
(parse-json → consume-with-lookups), the consumer now correctly
serializes the lookup-derived output XML.

Regression test in `tests/PhoenixmlDb.Xslt.Tests/JsonChainingTests.cs::
TwoStage_TransformAsyncStringOverload_PreservesMapAcrossChain`.

For JSON-output-method workflows where the consumer produces a typed
map/array intended for further chaining, use `TransformToSequenceAsync`
— `TransformAsync`'s string return type can only faithfully represent
serialized output.

## 1.3.21 (2026-05-22)

### JSON serializer conformance fixes (CPM bump to PhoenixmlDb.XQuery 1.3.15)

No XSLT library code changes from 1.3.20. The XQuery dependency pin moves
1.3.14 → 1.3.15, picking up five JSON serializer fixes that bring the W3C
QT3 `method-json` suite from 64/74 to 73/74 (98.6%):

* Character maps now apply per-character inside JSON string content (not as
  a global Replace on final output), with mapped characters bypassing
  further JSON escaping — matches XSLT/XQuery Serialization 3.1 §11.4.
* Per-string Unicode normalisation moved inside `EscapeJsonString` so
  char-map replacements survive without re-normalisation.
* `json-node-output-method` now parsed from parameter-document maps and
  propagated into `SerializationOptions`.
* `XdmText` nodes embedded in JSON output character-reference-encode
  literal `#xD` as `&#13;` per XML 1.0 §2.11 end-of-line handling.

XSLT result-document JSON output picks this up automatically.

## 1.3.20 (2026-05-20)

### `xslt` CLI `--timing` now reports memory (Martin Honnen)

Brings the `xslt` CLI to parity with the `xquery4` CLI's `--timing` output by
appending a `memory:` line with peak working-set bytes and total managed
allocations alongside the parse/compile/transform breakdown:

```
  parse:     <n> ms
  compile:   <n> ms
  transform: <n> ms
  memory:    peak=<n> MB  allocated=<n> GB
```

No library code changes from 1.3.19.

### CPM bump: PhoenixmlDb.XQuery 1.3.13 → 1.3.14

Picks up:

* `fn:load-xquery-module` closures evaluate body in *captured* static context,
  so transitively-imported functions (e.g. f1:foo invoked from f2:bar) resolve
  correctly when called from outer XSLT. Verified on Martin's
  `load-module-with-import1.xsl` repro.
* Library-module `decimal-format` declarations now propagate to the importing
  module's runtime `DecimalFormats`, fixing `FODF1280` for `format-number(…,
  "lib:euro")` inside lib:* functions.
* Three QT3 fixes: cross-module declaration visibility (#57), general
  comparison `untypedAtomic` → `xs:QName` cast (GenCompEq-22), and
  `element()` / `attribute()` kind-test EQName preservation
  (K2-DirectConElemNamespace-78).

## 1.3.19 (2026-05-20)

### `fn:transform` accepts `source-location` (Martin Honnen / XPath 4.0 draft)

Saxon's `fn:transform` accepts a `source-location` map entry as an alternative
to `source-node` — a URI string pointing at the principal input. This is also
in the [XPath 4.0 function draft](https://qt4cg.org/specifications/xpath-functions-40/Overview.html#func-transform)
and is what enables streamed transforms from XQuery without materialising the
whole input as an `XdmNode` first.

`XsltTransformProvider` now reads `source-location`, resolves the URI against
the caller's static base URI (relative URIs work the way they do in Saxon and
in the existing `stylesheet-location` branch), and feeds the loaded XML to
the transformer. Schemes handled:

- `file://` or any URI whose `IsFile` is true → `File.ReadAllTextAsync` on the
  local path.
- `http://` / `https://` → `HttpResourceLoader.GetStringAsync`. On Blazor
  WebAssembly we raise a clear `FOXT0001` instead of attempting blocking I/O.
- Bare relative paths with no static base → resolved against the current
  working directory, then read as a file.

Precedence: `source-node` beats `source-location` when both are supplied (the
spec is silent; this matches Saxon).

Two regression tests added (`XsltTransformProvider_source_location_with_file_uri_loads_input`
and `XsltTransformProvider_source_location_over_http_is_fetched`) — the HTTP
test spins up an in-process `HttpListener`.

## 1.3.18 (2026-05-19)

### `fn:transform` raw-delivery node results re-anchored in caller's store (Martin Honnen follow-up)

Closes three related symptoms Martin reported after 1.3.17 landed, all rooted
in the same lifecycle gap: `fn:transform` with `delivery-format='raw'` returned
`XdmNode` values whose `Children` / `Parent` `NodeId`s were allocated in the
inner XSLT engine's `XdmInMemoryStore` — which is discarded once the engine's
`TransformAsync` returns. From the caller's vantage:

- Subtree serialization stripped descendants: a returned element walked as
  `<root/>` instead of `<root>This is an example.</root>` because the outer
  store couldn't resolve the child text node's `NodeId`.
- `path()` walked a garbage ancestor chain like
  `/Q{…}schema[1]/@queryBinding/Q{}root[1]` because the returned element's
  `Parent` `NodeId` happened to collide with an unrelated node in the outer
  store (the `.sch` file's `@queryBinding`).
- Multi-hop `env:evaluate` (XQuery Schematron impl): the second hop's
  context-item appeared correctly typed but child navigation returned empty,
  so the report-test `. = 'This is an example.'` atomized to `""` and the
  `<svrl:successful-report>` was silently dropped.

Fix has two halves:

1. **Engine** — at the four places `RawResult.Value` / the engine's return is
   set on a raw-delivery path (InitialFunction in both `TransformAsync(string)`
   and `TransformRawAsync`, the JSON sequence-collection path, and the
   `rawItems` collection fallback), node items are now run through a new
   `WrapNodesForCrossStoreTransport` helper that uses
   `context.SerializeXdmNodeToXml(node)` to capture the subtree as XML while
   the inner store is still alive, then substitutes a `CrossStoreNodeRef`.
2. **`XsltTransformProvider`** — after `TransformToValueAsync` returns, a new
   `ReanchorCrossStoreResult` walks the value (handles bare wrappers and
   `object?[]` sequences), feeds each `CrossStoreNodeRef.Xml` through
   `ParseXmlFunction.ConvertToXdm(..., builder)` with the caller's
   `INodeBuilder` (the outer XQuery store), and substitutes the freshly
   re-anchored `XdmElement` / `XdmDocument` into `resultMap["output"]`.

Two non-fixed cosmetic issues observed in the same output: redundant
`xmlns:` declarations on every child element (Schematron-pipeline
serialization detail, separate item), and the existing `path()` form for
no-namespace elements (`/Q{}root[1]`) which is correct per XPath but visually
verbose compared to Saxon's `/root[1]`. Neither blocks Martin's workflow.

## 1.3.17 (2026-05-19)

### `fn:transform` HTTP `stylesheet-location` now fetched, not File.ReadAllText'd (Martin Honnen WASM repro)

`XsltTransformProvider` (the bridge used when XQuery's `fn:transform()`
calls into XSLT) only handled `file://` URIs in its stylesheet-location
branch. `http(s)://` URIs fell through to a fallback that
`Path.Combine`'d the URL onto the static base and called
`File.ReadAllTextAsync` — produced `FileNotFoundException` for
`https://host/…` (Path normalization collapses the double slash). The
in-engine `XsltTransformFunction` already had HTTP handling; this brings
the public `ITransformProvider` to parity. Blazor browsers still get a
clear "synchronous HTTP I/O is not supported" message instead of a
mangled path.

### `fn:transform` initial-function node arguments now re-anchored in inner store

When `fn:transform` is called with `function-params` that include
`XdmElement`/`XdmDocument` items from the outer XQuery store, the inner
XSLT engine couldn't navigate them — children/attributes resolve via
NodeIds that only exist in the originating store. The function-param
arrived typed correctly (`instance of element()` returned true) but
`name()` was the only thing that worked; `string-value`, axis steps,
and `xsl:evaluate`'s context-item were all empty.

Mirroring the in-engine path: serialize XdmElement/XdmDocument args to
XML and wrap as `CrossStoreNodeRef`. The receiving side
(`TranslateNodeArgumentsToLocalStore`) re-parses into its own
`XdmInMemoryStore` so XPath can walk the tree. Applied on both the
public `XsltTransformProvider.TransformAsync` path and the engine's
direct `CallXsltFunctionAsync` path at line 260 (which previously
passed `options.InitialFunctionArguments` straight through without
translation, leaving the wrapper visible to xsl:evaluate as an opaque
item that tripped XPTY0020).

### XTSE0080 diagnostic includes the function name

The reserved-namespace error now names the offending function:
`XTSE0080: The name of stylesheet function 'mf:evaluate' is in a reserved namespace`.

## 1.3.11 (2026-05-13)

### Fix: `fn:transform` from XQuery now honors `initial-function` + `function-params` (Martin Honnen report)

`XsltTransformProvider` (the bridge that lets XQuery's `fn:transform()`
drive an XSLT stylesheet) only read `initial-template` and `initial-mode`
from the options map — it ignored `initial-function` and
`function-params`. Calls like:

```xquery
transform(map {
  'stylesheet-node' : $xslt,
  'initial-function' : QName('http://example.com/mf', 'evaluate'),
  'function-params' : [$context, $expr],
  'delivery-format' : 'raw'
})?output
```

fell through to the default apply-templates path with no source document
and returned an empty `?output`, even though the underlying engine and
the `TransformToValueAsync` C# API both supported the call shape.

Fix: provider now reads `initial-function` (as `xs:QName`) and
`function-params` (as an array), wires them through
`SetInitialFunction` / `AddInitialFunctionArgument`, and the existing
`delivery-format='raw'` branch surfaces the typed result.

Regression test:
`XsltTransformProvider_honors_initial_function_with_raw_delivery_returning_boolean`
— invokes the provider directly with Martin's exact options shape and
asserts `?output` is `true` (typed `xs:boolean`), not empty.

XSLT suite 398/398 (was 397, +1 Martin regression).

## 1.3.10 (2026-05-13)

### Fix: `TransformToValueAsync` returns typed map/array from initial-template (Martin Honnen report)

`TransformToValueAsync` returned `null` for both map-producing
`initial-template` invocations and array-producing apply-templates runs,
even though the equivalent CLI commands produced the right JSON output.

Root cause: `ReturnRawXdm` was only honored by the `InitialFunction`
code path. For initial-template / apply-templates with output method
`json`/`adaptive`/`csv`, the engine's JSON serialization branch called
`EndSequenceCollection()` to grab the typed items, serialized them to
JSON text, and discarded the typed list — so `RawResult.Value` stayed
null and `TransformToValueAsync` returned its default null.

Fix: in the JSON-output branch, when `ReturnRawXdm` is set, capture
the typed items into `RawResult.Value` BEFORE serialization (single
item → that item; multi → `object?[]`; empty → `null`). Same shape
contract as the existing `InitialFunction` path.

Regression tests:
- `TransformToValueAsync_returns_typed_map_from_initial_template_with_json_output`
- `TransformToValueAsync_returns_typed_array_from_apply_templates_with_json_output`

### Source-location audit Phase D + E: actionable LSP diagnostics

Builds on the 1.3.9 Phase A/B/C foundation. Errors raised from XPath
embedded in XSLT now report file-absolute `(line, col)` pinned to the
offending token, not to the start of the containing XSLT element.
Required for an LSP server to squiggle the right span.

**D1 + D5 — file-absolute coordinates for embedded XPath**
- `ParseExpr` accepts an optional source `XAttribute`. When supplied,
  every parsed sub-expression's `SourceLocation` is shifted from
  XPath-relative to file-absolute via the new `WalkExpressions` post-order
  visitor. Multi-line XPath expressions are handled too: only the first
  XPath line gets the value-start column offset; subsequent lines use the
  file column directly (matches XML attribute-value continuation).
- 51 `ParseExpr` call sites in `StylesheetParser` now thread the source
  attribute (45 of the `xxxAttr.Value` form + 6 of the
  `element.Attribute("name")!.Value` form).

**D2 — AVT inner-expression positions**
- `ParseAvt` now takes an optional source attribute. Per-inner-expression
  base position is computed from `OffsetToLineColumn` (newline counter
  inside the AVT text) plus the AVT's value-start column. Every `{…}`
  inner XPath is parsed via the new `ParseExprAt(line, col, moduleUri)`
  overload so its sub-expression locations land at the brace, not the
  attribute start.
- 41 `ParseAvt` call sites threaded.

**D3 — TVT inner expressions in element text content**
- New `ParseAvtFromText` overload uses the first descendant `XText`'s
  IXmlLineInfo as the base position. Handles `<xsl:text expand-text="yes">`
  and other text-content TVT cases.
- Refactored: `ParseAvtCore(value, ctx, baseLine, baseCol, moduleUri)`
  is the shared backend; the attribute and text-content overloads
  feed into it.

**D4 — module-URI completeness verification**
- Already covered by D1's per-node Module stamping + the existing
  `LoadOptions.SetBaseUri` on import/include paths. Added regression test:
  errors raised from XPath inside an imported `modules/inc.xsl` carry
  the imported module's URI in `XQueryException.Module`, not the
  principal stylesheet's.

**D6 — streamability checker audit**
- All 12 `throw new XsltException(...)` sites in `StreamabilityChecker.cs`
  already pass `location`. No sweep needed.

**D7 + D8 — pulled in via new XQuery 1.3.6 dependency**
- `SourceLocation.Length` computed property and documented coordinate
  conventions; `XQueryException.RelatedLocations` for dual-location
  errors. See PhoenixmlDb.XQuery 1.3.6 release notes.

**Phase E — LSP-readiness verification suite**
- New `SourceLocationLspReadinessTests` (7 tests) covers each
  (XSLT element shape × error site) combination across D1-D5,
  asserting structural properties (expected source line, column past
  element start, correct module URI). Catches regressions in either
  the typed `Line`/`Column` properties or the formatted-message path.

XSLT suite 397/397. Bumps `PhoenixmlDb.XQuery` dep to 1.3.6.

## 1.3.9 (2026-05-12)

### Source-location audit: 122 runtime-error sites now carry `(module, line, col)`

Foundation for upcoming LSP work — XSLT side. Mirrors the 1.3.5 work in
`PhoenixmlDb.XQuery` (now required as 1.3.5).

**Infrastructure on `XsltExecutionContext`:**
- New virtual `PushInstructionLocation(SourceLocation)` and
  `PopInstructionLocation()` (default no-op). Mirrors the existing
  `PushVersion` / `PushCollation` / `PushStaticBaseUri` API.
- `DefaultXsltExecutionContext` overrides them with a real
  `Stack<SourceLocation?>`.
- `Error(msg)` and `Error(msg, inner)` factories on the runtime context
  that auto-attach the current instruction location to `XsltException`.

**Wiring:**
- `XsltSequenceConstructor.ExecuteAsync` now wraps every instruction's
  execution with `PushInstructionLocation` / `PopInstructionLocation`,
  alongside the existing version/collation/base-URI stacks. Covers the
  three execution paths: no-conditional fast path, on-empty single-pass,
  on-non-empty two-pass.

**Sweep:** 122 bare `throw new XsltException("...")` sites in
`DefaultXsltExecutionContext` converted to `throw Error("...")`. Only
the 1-arg sites without explicit location info were swept; multi-arg
sites that already pass an instruction's location were left alone, and
sites in static helpers (where the instance `Error` method isn't
reachable) were build-iteratively reverted.

**What this means for callers:** runtime errors raised by the XSLT
engine now populate `XsltException.Location` with the
currently-executing instruction's `(module, line, col)`. Existing
callers that don't read `Location` are unaffected.

**Compatibility:** purely additive. Sites not yet swept (deeper static
helpers, parser-side errors, streamability-checker errors) retain their
prior behavior. No public API changed.

Regression test:
`XsltException_carries_instruction_location_via_PushInstructionLocation`
(an `xsl:message terminate=yes` raises an exception whose `Location`
is set to the message instruction's source position).

## 1.3.8 (2026-05-12)

### Fix: `static-base-uri()` in a global variable now returns the declaring module's URI

When a global `xsl:variable` or `xsl:param` declared in an imported/included
module evaluated `static-base-uri()` (directly, or transitively via
`resolve-uri('foo.xml', static-base-uri())`), the engine returned the
**principal stylesheet's** URI instead of the URI of the module that
contained the declaration.

Discovered via Martin Honnen's Docbook xslTNG report on Windows. With the
URI form already corrected by 1.3.7, the file URI was well-formed but
pointed at the wrong directory:

```
WARNING: Can't get default templates from templates.xml:
  No document could be retrieved for URI 'file:///C:/.../xslt/templates.xml'.
```

`templates.xml` actually lives at `xslt/modules/templates.xml`. The
relevant code in `xslt/modules/templates.xsl`:

```xml
<xsl:variable name="vp:default-templates" as="element()*">
  <xsl:variable name="uri" as="xs:string" select="
      if (starts-with($default-templates-uri, '/')) then
        $default-templates-uri
      else
        resolve-uri($default-templates-uri, static-base-uri())"/>
  …
```

`$default-templates-uri` defaults to `'templates.xml'`, so the lookup
hinges on `static-base-uri()` returning the URI of `templates.xsl`
(`…/xslt/modules/`). The engine was returning `…/xslt/docbook.xsl` (the
import root), so `resolve-uri` produced `…/xslt/templates.xml` — wrong
directory by one level.

Fix: push the declaring module's URI onto the static-base-uri stack while
each global variable's / parameter's `select` or body is being evaluated.
Applies to both the dependency-ordered eager initialization path and the
lazy on-demand path used when `GetVariable` discovers a still-pending
global. `XsltParam` now carries a `BaseUri` (mirroring `XsltVariable`)
populated from the parser's effective base URI.

Regression test:
`Static_base_uri_in_global_var_returns_declaring_module_uri` (an imported
`modules/inc.xsl` whose global `static-base-uri()` is observed from the
principal stylesheet — must end with `/modules/inc.xsl`, not `/main.xsl`).

### Fix: template-default `xsl:param` body preserves typed items

When a template's `xsl:param` has a body default (no `select` attribute,
content like `<xsl:sequence select="…"/>`), the engine evaluated it via
the naive "execute body to output buffer, atomize the text" path. Any
typed item — node, map, array — was destroyed: the item serialized to
text, the text was wrapped as `xs:untypedAtomic`, and downstream code
expecting `as="map(*)"` / `as="element()"` / etc. failed `XPTY0020` on
the first axis step or map operation.

Three sites were affected:
- `ApplyTemplatesCoreAsync` (default-binding loop after with-param matching)
- `ExecuteMatchedTemplateAsync` (apply-imports / next-match dispatch)
- `CallTemplateAsync` (xsl:call-template)

All three now route through `EvaluateBodyContentToValueAsync` — the same
helper that fixed the `xsl:next-iteration` with-param case in 1.3.x. The
helper installs a fresh sequence accumulator around body execution so
`xsl:sequence` items are captured as typed values; literal text falls
through to the output buffer as before.

The `xsl:with-param` argument-side path (`EvaluateWithParamAsync`) was
already accumulator-isolated; this release just brings the matching
default-side paths in line with it.

Regression tests:
`Template_param_default_body_with_xsl_sequence_preserves_typed_value`
(map(*) default body),
`Template_param_default_body_emits_node_via_apply_templates`
(element() default body via apply-templates).

## 1.3.7 (2026-05-12)

### Windows: `static-base-uri()` no longer returns a bare drive path

`UriString` had a workaround for .NET's URI scheme mangling (e.g. `d://tests/`
gets normalized to `file:///d://tests/`). The detection — "scheme is file
AND original doesn't start with `file:` AND original contains `:`" — also
matched **Windows drive paths** (`C:\Users\…` or `C:/Users/…`), so on
Windows `static-base-uri()` returned the path form instead of the proper
`file:///C:/Users/…` URI.

Manifested in Martin's Docbook xslTNG run:
```
[fn:trace] localization-base-uri: C:/Users/marti/…/locale/
xsl:message: WARNING: Can't get default templates from templates.xml: 
  No document could be retrieved for URI 'C:/Users/marti/…/xslt/templates.xml'.
```

Fix: distinguish drive-letter paths (`[A-Za-z]:[/\]`) from non-standard
URI schemes by inspecting `OriginalString`. Drive paths now return the
canonical `AbsoluteUri` form (`file:///C:/...`); the existing handling
for non-standard schemes (`d://tests/` etc.) is preserved.

### New: chaining API — pass typed XDM values between transformations

Two new overloads on `XsltTransformer` let callers chain transformations
without round-tripping through serialized XML markup:

```csharp
// Run, get a typed sequence back (atomic, node, or mixed)
var step1 = await t1.TransformToSequenceAsync(input);

// Feed that sequence directly into the next transformer
var step2 = await t2.TransformAsync(step1);
```

The sequence carries the engine's `XdmInMemoryStore` so the receiving
transformer can navigate any node items without re-parsing.

**New public types**:

- `PhoenixmlDb.Xslt.XdmInMemoryStore` (promoted from internal
  `InMemoryNodeStore`) — implements `INodeBuilder` / `INodeStore` /
  `INodeProvider`. Lets external code construct or consume an XSLT
  engine's XDM tree.
- `PhoenixmlDb.Xdm.XdmSequence` (in `PhoenixmlDb.Core 1.1.2`) — Saxon-style
  ordered sequence wrapper that carries a backing store for its node
  items. See Core release notes.

**New facade methods**:

- `Task<string> TransformAsync(XdmSequence?)` — accept a sequence
  (single node, atomic value, or any sequence) as the principal source.
  Null/empty runs source-less.
- `Task<XdmSequence> TransformToSequenceAsync(XdmSequence?)` — return
  the typed XDM result wrapped in a sequence that carries the engine's
  store, ready to feed into another transformation.

**Implementation notes**:

- Backed by the engine's existing `TransformRawAsync` path, which sets
  up sequence collection across all invocation forms (initial-function,
  initial-template, initial-mode, default apply-templates) and preserves
  typed values where possible.
- For initial-template / default-mode invocations whose templates use
  plain LREs (no `xsl:document` wrapper, no `xsl:output method="adaptive"`),
  the engine still produces serialized markup — `TransformToSequenceAsync`
  re-parses that into a navigable `XdmDocument` so the receiving
  transformer sees a node, not a string.
- Defensive guard: `TransformAsync(XdmSequence)` throws
  `InvalidOperationException` if the sequence has node items but no
  matching store, instead of silently producing empty output.

Regression tests:
`TransformAsync_chains_XdmSequence_between_two_transformations`,
`TransformAsync_with_null_XdmSequence_runs_source_less`,
`TransformAsync_rejects_XdmSequence_with_node_but_no_store`,
`TransformToSequenceAsync_via_initial_function_preserves_atomic_value`.

Full XSLT suite 380/380. Docbook xslTNG samples + 5/7 test articles
unchanged in byte-for-byte output (this release is purely additive on
the public API; no engine-semantics changes).

## 1.3.6 (2026-05-12)

### Three Docbook xslTNG fixes — 5/7 test articles now pass (was 1/7)

After cutting 1.3.5, ran the full Docbook xslTNG 2.8.0 test corpus and
found three more bugs that were stopping every sample with a `<personname>`
in `db:info`. With these three landed, article.001/002/004/016/018 all
produce clean HTML; only article.003/005 still fail (different root
cause — string-vs-numeric general comparison).

**1) Global `xsl:variable as="element(name)"` binds to the element, not a doc.**

The global-var binding's `needsNodeOrphan` check required `ElementName == null`,
so NAMED element types (`element(l:l10n)`) skipped the sequence-accumulator
path and fell through to the no-as RTF construction. Downstream `$locale/l:group`
then looked for `l:group` children of the document wrapper and found none.

Found in Docbook chunk-cleanup name-style locale lookup. Removing the
`ElementName == null` guard routes named element types through the
accumulator like the unnamed `element()` form already did.

Regression test:
`Global_variable_with_named_element_type_binds_to_element_not_doc`.

**2) Local `xsl:variable as="xs:string?"` with empty body is the empty sequence.**

When the body executed (e.g. `xsl:for-each` over an empty selection)
but produced no items, the variable was bound to the empty STRING `""`
instead of the empty SEQUENCE `()`. `empty($style)` returned false,
masking the no-match path that should have fallen through to the
locale lookup. Found in Docbook info.xsl personname `name-style` chain.

Fix: in the no-`as=` body path, when content is empty AND no accumulator
items AND occurrence allows empty (`?` or `*`), bind to `null`.

Regression test:
`Local_variable_optional_atomic_with_empty_body_is_empty_sequence`.

**3) Function returning string for `as="xs:integer?"` casts at boundary.**

Saxon-compatible function-conversion: when a function's body produces a
string (typically via `xsl:number` or `xsl:value-of`) and the declared
return type is a strict atomic type (xs:integer, xs:double, etc.), cast
the string before final validation. Without this, the tightened XTTE0780
validator rejected the string return; Docbook `fp:number` (which routes
through `<xsl:number/>` in matched templates) failed on every numbered
article.

Fix: in `CallXsltFunctionAsync`, after every result-determination
branch converges, attempt `TryCoerceStringToType` for string-to-atomic
when the declared type is a strict atomic. Sequences are coerced
element-wise.

Regression test:
`Function_return_string_coerces_to_declared_atomic_type`.

Full XSLT suite 376/376 (was 373); Docbook xslTNG 2.8.0 cleanly handles
samples/article.xml plus 5 of 7 test corpus articles.

## 1.3.5 (2026-05-11)

### `as=` validator now enforces element name AND namespace

Hardening pass on the function/template return validators after a multi-day
Docbook conformance push surfaced three separate bug shapes (xsl:break,
xsl:copy copy-namespaces="no", function-with-text-body) where the engine
produced a *value* of the wrong XDM shape and the validator let it
through, only to blow up downstream as XPTY0020 axis-step errors.

**Changes**:
- `ValidateValueMatchesType` (used by function returns and with-params)
  now checks element NAME and NAMESPACE against `element(Q{ns}local)`,
  not just "is it a node?". Same treatment for attribute names and
  processing-instruction targets.
- `ValidateTemplateReturnType`'s element-name matcher now also checks
  the declared namespace, not only the local part.
- `MatchesElementName` is namespace-aware (was: local-name only).
- `CallXsltFunctionAsync` calls `ValidateFunctionReturnType` once after
  every result-determination branch converges. Two branches (text-output
  parse-to-XDM and combined accumulator+text) previously skipped
  validation entirely, which is how the wrong-shape values leaked out.
- StylesheetParser's `element(...)` / `attribute(...)` / `document-node(element(...))`
  type-name parsers now route through `SplitPrefixedName`, which
  correctly handles EQName syntax (`Q{ns}local`). The earlier
  split-on-`:` swallowed any `:` inside the namespace URI — turning
  `Q{urn:expected}root` into `ElementName="expected}root"` with no
  namespace recorded, so the validator had nothing to check against.

Errors now look like:
`XTTE0780: Function f:wrong-ns return value requires type
Element(Q{urn:expected}root) but got element root in namespace ""`

Regression tests:
`XsltTransformerIntegrationTests.Function_return_validator_rejects_wrong_namespace_element`
and `…_accepts_correct_namespace_element`.

Full XSLT suite 373/373; Docbook xslTNG 2.8.0 still runs end-to-end with
identical output (proving the fix doesn't change correct-stylesheet
behavior, only catches incorrect ones earlier).

### `xsl:copy copy-namespaces="no"` preserves the element's own namespace

Per XSLT 3.0 §11.10.1 + §5.7.3.4 (namespace fixup), `copy-namespaces="no"`
lets the engine drop the source's *additional* namespace bindings, but
the binding that defines the copy's *own* namespace must be preserved —
otherwise the copy ends up in the wrong namespace and downstream
path-step matchers can no longer find it.

Our implementation skipped the entire namespace-bindings block when
`copy-namespaces="no"`, dumping default-namespaced elements into the
null namespace. Found in Docbook `mp:remove-ghosts` (whose only job is
stripping `@ghost:*` attributes), which silently re-namespaced every
xhtml element and broke the entire chunk-output dispatch — `/h:html/h:html`
matched zero nodes, so the engine fell back to "sequence the whole
input", producing a doubled `<html><html>…</html></html>` output.

Fix: when `copy-namespaces="no"`, still register the element's own
namespace binding before namespace fixup runs.

Regression test:
`XsltTransformerIntegrationTests.Copy_with_copy_namespaces_no_preserves_elements_own_namespace`.

### HTML serializer no longer duplicates `Content-Type` meta

Per XSLT 3.0 §27.6.4 (HTML/XHTML output): the serializer adds a
`<meta http-equiv="Content-Type" …>` only if one isn't already present in
the head. `InsertContentTypeMeta` inserted unconditionally, so a
stylesheet that emitted its own meta (e.g. Docbook TNG's XHTML-style
`<meta http-equiv="Content-Type" content="text/html; charset=utf-8" />`)
ended up with two of them.

Fix: scan the head's content for an existing `Content-Type` meta tag
before inserting, and skip the insertion when one is found.

Regression test:
`XsltTransformerIntegrationTests.Html_serializer_skips_duplicate_content_type_meta`.

### `xsl:function as="node()*"` wraps plain-text body output as text node

`CallXsltFunctionAsync`'s text-output branch only parsed function output
into XDM nodes when the captured text contained `<` (i.e. XML markup).
For functions declared `as="node()*"` whose body produced plain text via
`<xsl:apply-templates/>` over text-only content, the function returned
the raw string instead of a text node — and the caller's
`descendant-or-self::text()` axis then raised XPTY0020.

Found in Docbook chunk-cleanup `f:chunk-title` (`as="node()*"`).

Fix: also enter the parse-to-XDM branch when the function's declared
return is a node type, regardless of `<`. With this, an apply-templates
result that's just text becomes a single text node, satisfying both the
`as=` constraint and downstream `text()` axis access.

Regression test:
`XsltTransformerIntegrationTests.Function_with_node_return_type_wraps_text_body_as_text_node`.

**End-to-end milestone**: with this fix, Docbook xslTNG 2.8.0 runs
end-to-end against `samples/article.xml` and produces HTML output
(exit 0). Several smaller post-rendering issues remain (a duplicated
`<html>` wrapper, etc.), tracked separately.

### `xsl:break select="X"` preserves typed/node values across the iteration boundary

`xsl:break` always atomized its `select` value to a string, because `Break`
called the simple `OutputValue` helper (which routes through `StringValueOf`).
Inside an `xsl:function` declared `as="element()?"`, an iterate that
broke with `select="."` returned the matched element's *string value*
rather than the element itself. Discovered while transpiling Docbook
xform-locale.xsl: `fp:lookup-localization-template` returned a whitespace
string instead of the matched `l:template` element, breaking every
downstream `$template/lt:label` access.

Fix: `Break` now mirrors `xsl:sequence` semantics — when a sequence
accumulator is active, append items to it; otherwise serialize via
`SerializeResult` (which preserves nodes as nodes).

Regression test:
`XsltTransformerIntegrationTests.Iterate_break_select_dot_returns_element_not_string_value`.

### `xsl:copy-of` of a namespace node emits an `xmlns:` declaration, not text

`SerializeNode` lacked a case for `XdmNamespace`, so namespace nodes from
the `namespace::*` axis fell through to the `default` branch and were
serialized as text — `WriteText(node.ToString())` emits the namespace
URI as element content. Found while transpiling Docbook xform-locale.xsl,
whose `<xsl:copy-of select="@*,namespace::*[…]"/>` poisoned every
generated `l:template` with a leading `"http://docbook.org/ns/docbook"`
text node, which then dominated the element's string value.

Fix: added an `XdmNamespace` case to `SerializeNode` that emits an
`xmlns[:prefix]="…"` declaration on the containing element (writing into
`_collectedAttributes` while the start tag is still open). Skips the
implicit `xml` prefix and any binding already in scope. Throws XTDE0440
when copying a namespace node onto a document, and XTDE0410 when copying
after the start tag has been closed.

Regression test:
`XsltTransformerIntegrationTests.CopyOf_namespace_node_emits_xmlns_declaration_not_text`.

### Untyped `xsl:variable` captures typed-template results from `xsl:apply-templates`

Martin's SchXslt2 report: importing `transpile.xsl`, the wrapper

```xml
<xsl:variable name="transpiled-schematron">
  <xsl:apply-templates select="doc($schema-uri)/node()"/>
</xsl:variable>
```

ended up empty, so the downstream `fn:transform` raised `FOXT0001:
Stylesheet node has no content`. Saxon produced the transpiled
stylesheet correctly.

**Root cause.** `xsl:variable` with no `as=` constructs a result-tree
fragment by reading the engine's text buffer. The variable also installs
a fresh sequence accumulator as a leak barrier (so `xsl:sequence` inside
doesn't escape to a parent function's accumulator — see 1.3.4 fix #3).
But the matched template inside used `as="element(...)"`, and that path
routes its validated result into the accumulator instead of writing
serialized XML to the buffer. The RTF construction never read the
accumulator, so the typed result was silently discarded.

**Fix.** After the body of the no-`as=` `xsl:variable` runs, drain any
captured accumulator items into the redirected output buffer (via
`SerializeResult`) before the buffer is read. The accumulator stays as a
barrier for `xsl:sequence`-inside-function correctness; what changes is
that items captured by the barrier now flow into the RTF instead of
being thrown away.

Regression test:
`XsltTransformerIntegrationTests.Untyped_variable_captures_typed_template_result_via_apply_templates`.

### `fn:transform` with `delivery-format='raw'` returns the typed XDM value

Martin reported that `fn:transform(...)?output` came back empty when the
called stylesheet used `initial-function` returning `xs:boolean` (e.g.
from `xsl:evaluate`). Both `'document'` and `'serialized'` delivery
formats produced empty output, because the boolean was being routed
through the result-document serializer — `"true"`/`"false"` doesn't
re-parse to a useful XDM document.

**Fix.** Added a raw-value return path that bypasses the serializer
entirely when the caller asks for typed output:

- `XsltTransformOptions.ReturnRawXdm` + `RawResultBox` — engine writes
  the initial-function's return value into the box instead of feeding
  it to the output serializer.
- `XsltTransformer.TransformToValueAsync(string?)` — public façade
  returning `Task<object?>` (single item, `object?[]` for sequences,
  `null` for empty).
- `XsltTransformProvider` (XQuery's `fn:transform` adapter) calls the
  new façade when `delivery-format='raw'`. `'document'` and
  `'serialized'` are unchanged.

Honored only on the `initial-function` path, where the transformation
has a single well-defined return value. Template-based invocations
still go through document serialization (the spec doesn't define a
typed-value semantics for them).

Regression test:
`XsltTransformerIntegrationTests.TransformToValueAsync_returns_typed_boolean_from_initial_function`.

## 1.3.4 (2026-05-11)

### Docbook TNG conformance push (multiple Martin Honnen reports)

Six engine bugs surfaced while bisecting the Docbook xslTNG 2.8.0
stylesheet against `samples/article.xml`. Each fix unblocks the next
bug in the chain; together they take Docbook TNG several thousand
instructions deeper before failing.

**1. `as="xs:string"` accepts `xs:anyURI` per function-conversion rules.**
Per F&O 4.0 §1.6.3, an xs:anyURI value supplied where xs:string is
expected is cast to xs:string. We rejected it. `templates.xsl` declares
`<xsl:variable name="uri" as="xs:string" select="resolve-uri(...)"/>`
and resolve-uri returns xs:anyURI; the bind raised XTTE0570.

**2. Empty `<xsl:document/>` produces a real document-node.**
The global-variable initializer's body-content path lacked an
`as="document-node()"` branch. Empty `<xsl:document/>` fell through to
the RTF/string path and ended up as `xs:string ""`. Downstream
`$v:templates/*` then evaluated `Child::*` on the empty string,
raising XPTY0020 — Martin's literal "v:theme-list returns
ResultTreeFragment" report.

**3. Atomic-typed `<xsl:variable>` body isolates its sequence accumulator.**
The else branch of `BindVariableAsync` (atomic `as=` with body
content) didn't save/clear `_sequenceAccumulator`. When invoked inside
an `xsl:function` body (which sets up its own accumulator), the
variable's `<xsl:sequence>` leaked into the FUNCTION's accumulator —
body output empty, variable bound to `""`, XTTE0570. Found in Docbook
TNG `$process`. Also added xs:string→xs:boolean coercion in
`CoerceToType` so `"true"`/`"false"` lexical forms convert.

**4. `xsl:with-param` body content preserves typed items in xsl:iterate.**
Same shape as fix 3 but in `<xsl:iterate>`'s parameter binding (both
initial `<xsl:param>` and per-iteration `<xsl:next-iteration>`'s
`<xsl:with-param>`). Body content without `select=` ran without a
sequence accumulator, so `<xsl:sequence>` inside fell through to text
serialization. A doc-node bound this way was serialized to text and
rebound as `xs:untypedAtomic`. Found in Docbook TNG `fp:run-transforms`
where each iteration re-binds `$document`. Extracted
`EvaluateBodyContentToValueAsync` helper.

**5. `xsl:map` content ignores insignificant whitespace text.**
The XTTE3375 check tripped on whitespace strings emitted by source
formatting between sibling `<xsl:map-entry>` declarations (e.g. `\n  `).
Per XSLT 3.0 §6.2 such whitespace is insignificant.

**6. Non-package stylesheet components default to public visibility.**
`ParseVisibility` defaulted to `Visibility.Private` everywhere. Per
XSLT 3.0 §3.5: components in a regular stylesheet (not in `xsl:package`)
default to **public**. Defaulting to Private blocked `<xsl:evaluate>`
calling ordinary top-level stylesheet functions with XTDE3160. Found
in Docbook TNG (`fp:pi-from-list` and similar).

**7. LRE prefix map: rebuild per included module + record default-ns
elements.** `_elementPrefixMap` was built once for the entry stylesheet
but queried for ALL included modules — line/col entries from
`docbook.xsl` collided with positions in `head.xsl`, returning the wrong
prefix. Default-namespace elements (no prefix in source) had no entry
at all, so the fallback LINQ walk could return any ancestor's prefix
matching the namespace URI. Result: `<link>` LREs in the head module
were getting prefix `xsl:`, serialization couldn't reparse the chunk
(undeclared `xsl:` prefix), template body fell back to a raw string,
XTTE0505 fired. Fix: rebuild map per `LoadExternalStylesheet`; record
empty prefix for default-namespace elements so the lookup is
authoritative.

### Improvement: XQuery errors include the offending XPath text + module URI

XQuery exceptions raised from XSLT-embedded XPath now surface as
`XPTY0020: [file:///path/stylesheet.xsl:47] [line 2, col 24] An axis step …\n
↳ in expression (FunctionCallExpression): not(namespace-uri(/*) = ...)`.

The first prefix is the XSLT source file (stamped at parse time by
`StylesheetParser.AttachXsltSourceLocation`). The relative line/col
remains for pinpointing the position within multi-line inline XPath.
The expression text + AST type makes "needle-in-haystack" debugging of
real-world stylesheets actionable.

Bumps `PhoenixmlDb.XQuery` to 1.3.3.

Eight new regression tests across `AnyUriToStringCoercionTests`,
`VariableSequenceAccumulatorIsolationTests`, and
`DefaultNamespaceLrePrefixTests`. Full XSLT test suite at 364/364 passing.

## 1.3.3 (2026-05-09)

### Improvement: XSLT runtime errors carry module / line / column

Inherited from `PhoenixmlDb.XQuery` 1.3.2: any runtime `XQueryException` raised
during stylesheet execution now includes the originating module URI, line, and
column in its formatted `Message`, prefixed as `[<module>:<line>:<col>] `.
Particularly relevant for `XPTY0020` errors fired from axis steps in
multi-module stylesheets (the canonical case being Docbook TNG): the message
now pinpoints the offending step instead of leaving users to guess.

This release also bumps `PhoenixmlDb.Core` to 1.1.1 (additive
`IContainer.QueryAsync` overload — see core RELEASES.md).

No XSLT-side code changes — pure rebuild against the upstream fixes.

## 1.3.2 (2026-05-07)

### Fix: namespace fixup for serialized elements

When an XDM element selected from a variable (e.g. `<xsl:sequence
select="$var/node()"/>`) was serialized into a new context whose output
namespace scope did not include the element's prefix binding, the
serializer omitted the `xmlns:` declaration — the prefix had been
declared on an ancestor in the source tree, not on the element itself.
The serialized chunk then failed XmlReader re-parsing in `as=`-typed
template/variable bodies, the body fell back to a raw string, and the
type check raised `XTTE0505: ... return value item of type String does
not match declared type Element`.

Reported by Martin Honnen — Schxslt2's `transpile.xsl` `reduce-schema`
template raised XTTE0505 on `flowers.sch`. Schxslt2 transpile now runs
to completion.

Fix: `SerializeNode` emits the element's own prefix→URI binding when
neither `elem.NamespaceDeclarations` nor the output scope already
declares it — symmetric with the existing namespace fixup for
prefixed attributes.

## 1.3.1 (2026-05-07)

### Internal: `INodeBuilder.InternNamespace(uri, preferredId)` implementation

`InMemoryNodeStore` now implements the new `InternNamespace(uri, preferredId)`
overload added in `PhoenixmlDb.XQuery` 1.3.0, so namespace IDs assigned during
XQuery static analysis round-trip through the XSLT engine's in-memory store
when the engines are composed (e.g. `fn:transform`). No public API change;
internal class only.

## 1.3.0 (2026-05-07)

### Blazor WebAssembly support

The engine no longer throws `Cannot wait on monitors on this runtime` on Blazor
WebAssembly when a stylesheet imports another module over HTTP(S) or calls
`fn:doc()` on an absolute HTTP(S) URI. Reported by Martin Honnen.

Cause: the parser's `xsl:import`/`xsl:include` resolver and the runtime
`fn:doc()` document loader both went through synchronous-over-async
`HttpClient.GetAsync(...).GetAwaiter().GetResult()` calls. That works on
runtimes with a real thread pool (server, desktop, CLI) but blows up on
WASM, which is single-threaded and disallows monitor waits.

Fix: introduce `PhoenixmlDb.Xslt.PreloadedResources`, a small cache that the
host populates with pre-fetched contents before calling `LoadStylesheetAsync`.
The parser and the runtime document loader both consult this cache before
falling back to synchronous HTTP. On WASM, a cache miss now raises a clear
engine exception that names the missing URI, instead of the obscure runtime
error.

```csharp
// Blazor WebAssembly: pre-fetch every URI the stylesheet will need.
var http = new HttpClient();
var transpileXsl = await http.GetStringAsync("https://example.org/transpile.xsl");
var priceSch     = await http.GetStringAsync("https://example.org/price.sch");

var preloaded = new PreloadedResources();
preloaded.Add(new Uri("https://example.org/transpile.xsl"), transpileXsl);
preloaded.Add(new Uri("https://example.org/price.sch"),    priceSch);

var t = new XsltTransformer { PreloadedResources = preloaded };
await t.LoadStylesheetAsync(stylesheetXml, baseUri);
var result = await t.TransformAsync(sourceXml);
```

Server / desktop / CLI behavior is unchanged — the synchronous HTTP path
remains in place when running on a runtime that supports thread blocking.

### Performance: stream-parse `as=` body output

The transformation hot path for `xsl:variable as="element(…)"` and similar
typed bodies (Schxslt2 transpile, Dataverse-shape projections) no longer goes
through `XmlDocument.LoadXml` round-trips after each iteration. The body
output is now stream-parsed via `XmlReader` directly into XDM nodes,
eliminating the per-iteration DOM allocation that dominated wall time on
large source documents.

Benched on a synthesized 10 MB Dataverse-shape XSD with the `projection-style` stylesheet (`xsl:variable as="element(entry)" / xsl:where-populated` inside a deep `xsl:for-each`).

Net: much faster on this shape. No measurable change on identity-copy and
LRE-only workloads (those don't go through the body parse-back path).

The bench harness gains a `micro` mode for reproducible A/B comparisons:

```
dotnet run --project bench/PhoenixmlDb.Xslt.Bench -c Release -- micro report 30 10
```

Reports min / median / p90 / max / mean / stddev across repeated iterations after
a 3-iteration warm-up.

## 1.2.10 (2026-05-06)

### HTTP(S) source documents and fn:doc fetches

Completes the HTTP coverage started in 1.2.9 — that release handled stylesheet
entry + imports, this one handles the source side:

```bash
xslt my-sheet.xsl https://example.com/data.xml
```

```xml
<!-- inside a stylesheet loaded over HTTPS -->
<xsl:variable name="cfg" select="doc('config.xml')"/>
<!-- relative URI resolves to https://.../config.xml and is fetched -->
```

Previously the CLI rejected an HTTPS source with "Source file not found" and
`fn:doc()` returned `()` (raising FODC0002 in stricter callers) when given an
HTTPS URI. Both paths now branch to a streaming HTTP fetcher with the same
30 s timeout and `User-Agent: PhoenixmlDb.Xslt` as `xsl:import`.

Bumps `PhoenixmlDb.XQuery` pin to 1.2.5 for the matching change in
`XdmDocumentStore` (the underlying document resolver).

Reported by Martin Honnen.

## 1.2.9 (2026-05-06)

### HTTP(S) stylesheet URLs and imports

The CLI and library now accept stylesheets and imports over HTTP/HTTPS:

```bash
xslt https://example.com/transform.xsl input.xml
```

```csharp
var transformer = new XsltTransformer();
await transformer.LoadStylesheetAsync(
    await client.GetStringAsync(xsltUrl),
    new Uri(xsltUrl));   // imports relative to this resolve over HTTPS
```

Previously `xsl:import href="lib.xsl"/>` against an HTTPS base URI raised
`XTSE0165: Cannot find stylesheet module 'lib.xsl'` because the parser only walked
`file://`. The CLI also rejected non-file paths up front with "Stylesheet not found."

Implementation: a static `HttpClient` (30 s timeout, `User-Agent: PhoenixmlDb.Xslt`)
is used for all HTTP fetches. When a `ResourcePolicy` is configured, its
`IsAllowed(uri, ImportStylesheet)` rule fires before the fetch — same gate as for
file imports — so callers can restrict to specific hosts / path prefixes.

Reported by Martin Honnen against the schxslt2 stylesheets hosted on github.io.

## 1.2.8 (2026-05-06)

### `fn:transform()` auto-registers on assembly load

Adds a `[ModuleInitializer]` to `PhoenixmlDb.Xslt` that registers
`XsltTransformProvider` with `TransformFunction.Provider` the first time the assembly
loads. Any application or CLI that references `PhoenixmlDb.Xslt` gets `fn:transform()`
working — no explicit
`TransformFunction.Provider = new XsltTransformProvider()` call needed.

Setup that fixed: standalone `xquery` CLI tool that bundles
`PhoenixmlDb.Xslt` (via PackageReference) so XQuery scripts can call `fn:transform()`
without an extra registration step. Reported by Martin Honnen.

## 1.2.7 (2026-05-05)

### Schxslt2 transpiled validation runs cleanly

A second source-order fix for `as=` typed bodies — this one for the `apply-templates`
dispatch path. The `call-template` path was already covered by 1.2.6; this release
extends the same reassembly logic to matched templates invoked via `apply-templates`,
which is what Schxslt2's transpiled validation stylesheet uses:

```xml
<template match="root()" as="element()*" mode="...validate">
  <svrl:active-pattern/>
  <apply-templates select="root()" mode="group..."/>
</template>
```

The body emits an LRE before `apply-templates` whose results route through
`xsl:sequence` (i.e. via `_sequenceAccumulator`). Before this fix, the engine put all
accumulator items before the serialized LRE output regardless of source order, so
`<svrl:schematron-output>` ended up with `<svrl:failed-assert/>` and
`<svrl:successful-report/>` *before* `<svrl:active-pattern/>` and `<svrl:fired-rule/>`.

Internally, this required refactoring the as-body capture state into a scoped
`AsBodyCapture` object so position recording only fires when an item goes into *that*
capture's accumulator, not into an inner accumulator (e.g. an `xsl:variable` typed-
sequence buffer) that just happens to be active at the same time.

Also bumps `PhoenixmlDb.XQuery` pin to 1.2.3 for `fn:doc-available` accepting
`xs:untypedAtomic`.

Reported by Martin Honnen.

## 1.2.6 (2026-05-05)

### Schxslt2 transpile.xsl runs cleanly

Two fixes for `as="node()*"` template/function bodies that compose attributes and
non-attribute children, and one CLI ergonomics fix:

- **Source-order reassembly.** When the body emitted an `xsl:attribute` (routed to
  `_sequenceAccumulator`) before an LRE (written to `_output`), the parent element
  constructor saw the attribute land *after* the LRE and raised `XTDE0410`. The engine
  now records the `_output` offset for each accumulator item and weaves them back in
  document order at result assembly. This is exactly the failure mode in Schxslt2
  1.10.3's `schxslt:failed-assertion-content` template.
- **`xsl:where-populated` filters empty attributes inside `as=` bodies.** The
  zero-length-value filter previously only saw attrs that routed via `_collectedAttributes`;
  attrs that landed in `_sequenceAccumulator` (the `as=` body path) leaked through.
  Schxslt2's `failed-assertion-attributes` no longer emits `ruleId=""` / `patternId=""`
  for rules without an `@id`.
- **CLI catches `XQueryRuntimeException` / `XQueryException`** and prints a clean
  `XQuery error: <code>: <message>` instead of a .NET stack trace. Stack traces still
  print under `--verbose`. Useful when an XPath/XQuery runtime error escapes an XSLT
  instruction without a surrounding `XsltException` wrapper.

Reported by Martin Honnen.

## 1.2.5 (2026-05-05)

### Diagnostics: source location and module URI on every error

This release threads originating-module and line/column info through every error path
that previously raised a bare message, and surfaces them in the CLI:

```
XSLT error at /path/to/stylesheet.xsl:70:4: XPST0008: Variable $v:debug is not declared in the static use-when context
```

- `XsltException.Location` now carries a `Module` field (file path / URI of the originating
  stylesheet module) alongside `Line` and `Column`. Pulls in `PhoenixmlDb.XQuery` 1.2.2
  for the new `SourceLocation.Module` property.
- `XPST0008` in static use-when shows the full QName: `$v:debug` instead of `$debug`, and
  `Q{namespace}local` for prefix-less names with a namespace. Includes the source location
  of the offending element.
- `XTDE0410` / `XTDE0420` (attribute-after-children, attribute-on-document-node) carry the
  source location of the offending `xsl:attribute`, `xsl:copy`, or `xsl:copy-of` instruction.
- Stylesheet loading goes through `XmlReader` whenever a base URI is available so
  `XElement.BaseUri` is populated — that's the input to module-path detection at every
  diagnostic site.

Reported by Martin Honnen — debugging multi-module stylesheets (DocBook xslTNG,
Schxslt2) without source location info was unworkable.

## 1.2.4 (2026-04-29)

### fn:serialize adaptive method

Pulls in `PhoenixmlDb.XQuery` 1.2.1, which fixes `fn:serialize($input)` and
`fn:serialize($input, map { 'method': 'adaptive' })` producing JSON instead of adaptive
output per XPath/XQuery 3.1 §17.1.3. The fallback serialization path (used by XSLT and
any caller whose node provider isn't `XdmDocumentStore`) was hard-coded to JSON; it now
honors the requested method and emits adaptive form for maps (`map{key:value,…}`),
arrays (`[…]`), sequences (`(…)`), atomic types in constructor form, and nodes via the
XML serializer. The 1-arg form defaults to adaptive per spec.

Reported by Martin Honnen.

## 1.2.3 (2026-05-03)

### Fixes

- **`mode="#current"` now preserved across `xsl:for-each` and `xsl:for-each-group`.** The
  engine was clearing the current-mode tracking field alongside the current-template-rule
  field on entry to these instructions. Per XSLT 3.0 §13.4.1, only the current template
  rule becomes absent inside `xsl:for-each`/`xsl:for-each-group`; the current mode is
  unchanged. The bug meant a nested `<xsl:apply-templates mode="#current">` resolved to the
  unnamed mode and silently failed to match templates declared with `mode="m1"`. Schxslt2's
  transpile pass relies on this for dispatching `sch:rule` templates from inside a
  `for-each` over `map:keys($patterns)` — those templates never fired before. Reported by
  Martin Honnen.

## 1.2.2 (2026-05-02)

### Fixes / UX

- **CLI `-p name=value` now feeds static parameters too.** Previously `xslt -p debug=true …`
  only set runtime parameters; `<xsl:param name="debug" static="yes" select="false()"/>` kept
  its default because the static-param compile-time path never saw the override. The CLI now
  passes `-p` values to both `LoadStylesheetAsync(staticParams: …)` and `SetParameter`,
  covering both kinds without the user having to know which is which.
- **External static-param value parser accepts bare `true` / `false` / integers / doubles**,
  not only XPath-shaped literals like `true()` / `false()`. So `xslt -p debug=true` Just
  Works for `<xsl:param … as="xs:boolean">`. Reported by Martin Honnen against Schxslt2's
  `schxslt:debug` static parameter.

## 1.2.1 (2026-05-01)

### Fixes

- **`<xsl:variable as="map(*)">…<xsl:map>…</xsl:map></xsl:variable>` lost the map at the
  variable boundary** — the global-init non-sequence-type branch captured serialized text
  output, and `xsl:map`'s top-level fallback path (when no sequence accumulator is active)
  writes the map as JSON via `WriteText`. The variable then held a JSON string, and any
  downstream `map:contains($var, …)` failed at runtime with XPTY0004 "must be a single map".
  Fix: route map / array / function / record item types through the sequence-accumulator
  branch so `xsl:map` adds the live `Dictionary<object, object?>` and the variable holds
  the map item directly. Reported by Martin Honnen running DocBook xslTNG 2.8.0
  `docbook.xsl` against `samples/article.xml`.

## 1.2.0 (2026-04-30)

### Schema-aware XSLT, end-to-end

`XsltTransformer.SchemaProvider` is the public extension point — defaults to a fresh
`XsdSchemaProvider`, swap with any `ISchemaProvider` implementation. The whole
schema-aware feature surface now actually does work:

- `xsl:import-schema` is captured during stylesheet parsing and forwarded to the
  registered provider's `ImportSchema` when the stylesheet loads. Schema-location URIs
  resolve relative to the stylesheet base URI.
- `validation="strict|lax"` on `xsl:result-document`, `xsl:document`, `xsl:element`,
  `xsl:copy`, `xsl:copy-of`, `xsl:attribute` runs schema validation against the loaded
  set. Strict mode raises XQDY0027 (wrapped in `XsltException`); lax mode skips silently
  when no declaration is found, per XSLT 3.0 §27.2.
- `as="schema-element(name)"` and `as="schema-attribute(name)"` on `xsl:variable`,
  `xsl:param`, function parameters/return types — parsed and matched at runtime via
  `ISchemaProvider.MatchesSchemaElement` (substitution-group members, schema-derived
  type annotations honored). Names accept bare local, prefixed (`po:order`), or
  EQName (`Q{http://x}order`) syntax.
- A bare `<xsl:import-schema/>` (no namespace, no location) is treated as a
  schema-aware-mode marker only — it no longer fails with XQST0059.

### Critical fixes from real-world stylesheets (Martin Honnen reports)

DocBook xslTNG 2.7.1 `docbook.xsl` now compiles successfully:

- Prefixed atomic types (`castable as xs:integer`, `instance of xs:Name`) wrongly raised
  XPST0051. Paired XQuery fix in `XdmSequenceType.UnprefixedTypeName`/`LocalTypeName`.
- XTSE3450 false positive when an importer declared a static `xsl:variable` whose local
  name matched an imported static `xsl:param` *in a different namespace* (DocBook's
  `v:debug` colliding with `param.xsl`'s `debug`). Static-variable tracking now keys on
  full QName.
- `namespace::` axis raised XQST0134 in XSLT/XPath. Now permitted (deprecated-but-optional
  per XPath 3.1 §3.2); only XQuery prohibits.
- Locally-declared `xmlns:*` on `xsl:when` not visible to its own `test=` expression.
  Now scoped correctly.
- XPST0051 errors carry source location (line/column).

### Other

- Pin `PhoenixmlDb.Core` to 1.0.28 and `PhoenixmlDb.XQuery` to 1.2.0.

## 1.1.0.22 (Unreleased)

### Fixes
- **fn:transform `post-process` option**: the `post-process` option was completely unimplemented — the function value was silently ignored. Now extracted from the options map and invoked as `function($uri, $result)` for each entry in the result map (primary output and secondary result documents). The returned value replaces the original, enabling stylesheet chaining pipelines.
- **Streaming: empty template suppression leaks children**: when a user template with an empty body matched an element in streaming mode (e.g., `<xsl:template match="uomConversion[accumulator-before('found')]"/>`), the element start/end tags were correctly suppressed but all child events (text, child elements) continued to be processed by built-in templates, producing stray output. Fixed by tracking suppression depth in `StreamingXmlProcessor`: when `MatchAndExecuteStreamingNodeAsync` returns true (empty template body), all child events are skipped until the matching EndElement. Accumulator rules still fire for suppressed subtrees so accumulator state remains correct.
- **xsl:message with text-only content**: `<xsl:message>text {expr}</xsl:message>` (sequence constructor with no child elements) silently produced empty messages. `ParseMessage` checked `HasElements` instead of `Nodes().Any()`, so text-only bodies were dropped.
- **`root()` pattern matching**: `match="root()"` was not recognized as a document-node pattern (equivalent to `/`). Templates with this pattern silently never fired. Affected Schxslt2 compiled stylesheets.
- **EQName catch variable resolution**: `$Q{http://www.w3.org/2005/xqt-errors}line-number` in `xsl:catch` failed to resolve because catch variables were registered with `NamespaceId` form only. Now registered under both `NamespaceId` and EQName forms for Dictionary exact-match (QName is a record struct).
- **EQName variable references at compile time**: `$Q{uri}name` from the XPath parser had `NamespaceId.None` while declared variables had a resolved `NamespaceId`. Fixed by resolving EQName references in `ResolveExpressionNamespaces` during stylesheet compilation. This fixed Schxslt2 compiled stylesheet execution with EQName params.

- **fn:transform delivery-format 'document'**: two issues fixed. (1) Source node from `doc()` needed to be serialized to XML for the inner engine to parse into its own node store (passing the outer store directly didn't work because the inner engine needs independent namespace resolution). (2) `ParseResultAsDocument` created nodes in a local throw-away store — the outer context couldn't access children when serializing the returned document. Fixed by passing the outer `_nodeStore` to `ParseResultAsDocument`.
- **xsl:message location info**: CLI now shows source line/column in message output (e.g., `xsl:message (18:6): text`). Added `MessageListenerWithLocation` on both `XsltTransformOptions` and `XsltTransformer` facade.
- **fn:transform static-params**: the `static-params` option was ignored entirely. Now extracted from the options map, passed to `StylesheetParser.Parse` for compile-time resolution, and also passed as `InitialParameters` for runtime availability.
- **fn:transform stylesheet-node**: `doc()` node passed as `stylesheet-node` crashed because `StringValue` was used (strips markup). Now serializes the node to XML via `SerializeXdmNodeToXml`.

## 1.1.0 (2026-03-26)

### Features
- **Streaming expression evaluation**: `xsl:source-document streamable="yes"` now evaluates consuming expressions (count, sum, min, max, avg, string-join) via StreamWatcher infrastructure. Pre-scanner identifies consuming sub-expressions, generates watchers, fires them during streaming pass.
- **Top-level map serialization**: maps at the top level are now serialized as JSON text instead of being silently ignored.
- **`json-to-xml` escape option**: the `escape` flag is threaded through `JsonToXmlConverter` and adds `escaped="true"` attribute on string elements containing backslash escape sequences.
- **`xsl:message` in CLI**: messages now output to stderr. `MessageListener` property exposed on `XsltTransformer` facade.
- **Improved error diagnostics**: XTTE0505 errors include template name or match pattern. CLI prints `XsltException.Location` line/column when available.

### Fixes
- **Function return type coercion for string types** (fixes #4): `xsl:value-of` in a function body produces a `TextNodeItem` in the sequence accumulator. When the function declares `as="xs:string?"`, the `TextNodeItem` must be atomized to a string. Previously coercion only applied to numeric/date/boolean types. Added `IsAtomicReturnType` covering all atomic types. This fixed Schxslt2 transpile failure.
- **Template return type checking for prefixed elements**: serialized template output re-parsed via XML wrapper lacked in-scope namespace declarations, so prefixed elements like `<svrl:active-pattern/>` failed to parse and were treated as strings. Added `BuildInScopeNamespaceDeclarations()` to include all in-scope namespaces on the wrapper.
- **EQName element type matching**: `as="element(Q{uri}name)"` stored the full EQName but compared only `localName`. Added `MatchesElementName` that extracts the local part from EQName syntax.
- **`root()` pattern matching**: `match="root()"` was not recognized as a document-node pattern (equivalent to `/`). Templates with this pattern silently never fired. Fixed in `ParsePattern` to treat `root()` like `document-node()`.
- **EQName variable resolution in xsl:catch**: catch error variables (`$Q{http://www.w3.org/2005/xqt-errors}line-number`) were set with `NamespaceId` but looked up via EQName with `ExpandedNamespace`. QName is a record struct — Dictionary equality requires all fields. Fixed by registering catch variables under both forms.
- **EQName variable references at compile time**: `$Q{uri}name` from the XPath parser had `NamespaceId.None` while declared variables had a resolved `NamespaceId`. Fixed by resolving EQName references to their proper `NamespaceId` in `ResolveExpressionNamespaces` during stylesheet compilation. This fixed Schxslt2 compiled stylesheet execution.
- **String value propagation in XSLT copy and LinkChild**: `_stringValue` not carried through copy operations or recomputed after tree mutations.
- **DTD processing**: enabled by default (security risk). Changed to `AllowDtdProcessing = false` default.
- **HTML/XHTML indent**: defaulted to no. Changed to yes per XSLT 3.0 §20.
- **`supports-dynamic-evaluation`**: reported "no". Changed to "yes".

## 1.0.0 (2026-03-20)

Initial release: XSLT 3.0/4.0 engine (97.9% W3C conformance — 2604/2661 tests), streaming, packages, higher-order functions, maps/arrays, accumulators, and `xslt` CLI tool.
