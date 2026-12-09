#if DEBUG && NET10_0
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// Reads the compiled XSLT assembly and lists every call of a member that reads a node or a
/// namespace by a bare id in some store (BUGS.md #124): a store's node and namespace lookups, the
/// pattern context's node resolver, and the XPath context's LoadNode. Such a read gives the wrong
/// node when the id came from another store, so a new one must read through the node's own store
/// (OwnerReader), or be listed here with the reason it is kept.
/// </summary>
/// <remarks>
/// <para>
/// The scan reads IL with System.Reflection.Metadata: the operands of call, callvirt, newobj,
/// ldftn and ldvirtftn, as a MethodDefinition, MemberReference or MethodSpecification. A call is
/// keyed by the method it is written in: a lambda, a local function, or the state machine of an
/// async or iterator method is mapped back to that method by its compiler-generated name, and a
/// generated name the scan cannot map is a failure.
/// </para>
/// <para>
/// Debug net10.0 only: generated names and call shapes are those of an unoptimized build. Known
/// limits: calls through other helpers, reflection, delegates made in another assembly,
/// calli, default interface methods, and receivers read from a property as another type.
/// </para>
/// </remarks>
public sealed class StoreMemberCallScanTests
{
    // Members that read a node or a namespace URI by an id, whatever store the id came from.
    private static readonly HashSet<string> BannedMembers = new(StringComparer.Ordinal)
    {
        "Func`2<NodeId,XdmNode>::Invoke",
        "XsltContext::set_NodeResolver",
        "QueryExecutionContext::LoadNode",
        "IXdmNodeStore::GetNode",
        "IXdmNodeStore::GetNamespaceUri",
        "IXdmNodeStore::TryGetNamespaceId",
        "INodeProvider::GetNode",
        "INodeStore::GetNamespaceUri",
        "INodeStore::GetAttributes",
        "XdmInMemoryStore::GetNode",
        "XdmInMemoryStore::ChildNode",
        "XdmInMemoryStore::GetChildren",
        "XdmInMemoryStore::ChildList",
        "XdmInMemoryStore::GetAttributes",
        "XdmInMemoryStore::EnumerateAttributes",
        "XdmInMemoryStore::GetAllNodes",
        "XdmInMemoryStore::GetNamespaceUri",
        "XdmInMemoryStore::TryGetNamespaceId",
        "XdmInMemoryStore::ChildIds",
        "XdmInMemoryStore::LinkedIds",
        "TemporaryTreeStore::GetNode",
        "TemporaryTreeStore::Own",
        "TemporaryTreeStore::GetNamespaceUri",
    };

    // Types whose calls are allowed whatever they call: the stores themselves and the owner readers.
    private static readonly HashSet<string> AllowedTypes = new(StringComparer.Ordinal)
    {
        "XdmInMemoryStore", "TemporaryTreeStore", "OwnerReader", "NodeOwner", "StorelessPolicy", "FreeValues",
    };

    // Reason classes.
    private const string RunStoreRead = "run-store read, kept (K1): reads a node of the run store by id";
    private const string OwnStore = "own-store: reads a node this method created or parsed in the same store";
    private const string RunCreated = "run-created storeless policy: the engine's resolver for nodes with no store";
    private const string HostStore = "host store read: fn:transform reads its result in the store the host gave";

    private const string GetNode = "XdmInMemoryStore::GetNode";
    private const string GetChildren = "XdmInMemoryStore::GetChildren";
    private const string GetAttributes = "XdmInMemoryStore::GetAttributes";
    private const string GetNamespaceUri = "XdmInMemoryStore::GetNamespaceUri";
    private const string SetNodeResolver = "XsltContext::set_NodeResolver";

    private const string Ctx = "DefaultXsltExecutionContext::";

    /// <summary>The calls that stay, keyed by (source method, banned member), each with its reason class.</summary>
    private static readonly (string Source, string Banned, string Reason)[] AllowList =
    [
        (Ctx + "GetElementAttributeValue", GetNode, RunStoreRead),
        (Ctx + "BuildBuiltInCopyDocNodeAsync", GetNode, OwnStore),
        (Ctx + "CollectStringValue", GetNode, RunStoreRead),
        (Ctx + "CollectStringValue", GetChildren, RunStoreRead),
        (Ctx + "RunInstructionWithValidationAsync", GetNode, OwnStore),
        (Ctx + "FlipSafeNode", GetNode, OwnStore),
        (Ctx + "BuildUntypedRtfFlipDocument", GetNode, OwnStore),
        (Ctx + "StampCopySourceBaseSentinel", GetNode, OwnStore),
        (Ctx + "ValidateBuiltElement", GetNamespaceUri, RunStoreRead),
        (Ctx + "ValidateAccumulatedNodes", GetNode, OwnStore),
        (Ctx + "CarryAccumulatorValues", GetNode, RunStoreRead),
        (Ctx + "ValidateBuiltDocument", GetNode, OwnStore),
        (Ctx + "ValidateXmlOfElement", GetNode, OwnStore),
        (Ctx + "ValidateAttributeValueAgainstType", GetNode, OwnStore),
        (Ctx + "FindDocumentForNode", GetNode, RunStoreRead),
        (Ctx + "FindElementByXmlId", GetNode, RunStoreRead),
        (Ctx + "FindElementByXmlIdRecursive", GetNode, RunStoreRead),
        (Ctx + "FindTreeRoot", GetNode, RunStoreRead),
        (Ctx + "EnsureMatchCtxDelegates", GetNode, RunCreated),
        (Ctx + "EnumerateTreeNodesInDocumentOrder", GetNode, RunStoreRead),
        (Ctx + "EnumerateTreeNodesInDocumentOrder", GetAttributes, RunStoreRead),
        (Ctx + "EnumerateTreeNodesInDocumentOrder", GetChildren, RunStoreRead),
        (Ctx + "AcquireMatchContext", SetNodeResolver, RunCreated),
        (Ctx + "CreateMatchContext", SetNodeResolver, RunCreated),
        (Ctx + "ComputeNodePosition", GetNode, RunStoreRead),
        (Ctx + "ComputeNodePosition", GetChildren, RunStoreRead),
        (Ctx + "ComputeDescendantPosition", GetChildren, RunStoreRead),
        (Ctx + "BuildCandidateSequence", GetNode, RunStoreRead),
        (Ctx + "BuildCandidateSequence", GetChildren, RunStoreRead),
        (Ctx + "BuildCandidateSequence", GetAttributes, RunStoreRead),
        (Ctx + "GetChildren", GetChildren, RunStoreRead),
        (Ctx + "EnforceContextItemConstraint", GetNode, RunStoreRead),
        // .Templates.cs
        (Ctx + "ApplyTemplatesCoreAsync", "XdmInMemoryStore::ChildIds", RunStoreRead),
        (Ctx + "ApplyTemplatesCoreAsync", "XdmInMemoryStore::ChildNode", RunStoreRead),
        (Ctx + "ApplyTemplatesCoreAsync", "XdmInMemoryStore::ChildList", RunStoreRead),
        (Ctx + "ApplyTemplatesToChildrenAsync", "XdmInMemoryStore::ChildIds", RunStoreRead),
        (Ctx + "ApplyTemplatesToChildrenAsync", "XdmInMemoryStore::ChildNode", RunStoreRead),
        (Ctx + "ApplyBuiltInTemplateAsync", GetAttributes, RunStoreRead),
        (Ctx + "ApplyBuiltInChildrenAsync", "XdmInMemoryStore::ChildIds", RunStoreRead),
        (Ctx + "ApplyBuiltInChildrenAsync", "XdmInMemoryStore::ChildList", RunStoreRead),
        (Ctx + "ApplyBuiltInChildrenAsync", "XdmInMemoryStore::ChildNode", RunStoreRead),
        (Ctx + "ApplyBuiltInShallowCopyAsync", GetNamespaceUri, RunStoreRead),
        (Ctx + "ApplyBuiltInShallowCopyAsync", GetNode, RunStoreRead),
        (Ctx + "ApplyBuiltInShallowCopyAsync", "XdmInMemoryStore::EnumerateAttributes", RunStoreRead),
        (Ctx + "ApplyBuiltInDeepCopyAsync", GetNode, OwnStore),
        (Ctx + "ResolveViaStylesheet", GetNamespaceUri, RunStoreRead),
        (Ctx + "ReleaseDispatchedSubtree", GetNode, RunStoreRead),
        // .Output.cs (SerializeElement, SerializeNode and HasInScopeDefaultNamespace read through OwnerReader)
        (Ctx + "SerializeXdmNodeToXml", GetChildren, RunStoreRead),
        (Ctx + "SerializeXdmNodeToXml", GetNamespaceUri, RunStoreRead),
        (Ctx + "SerializeXdmNodeToXml", GetAttributes, RunStoreRead),
        // .Copy.cs
        (Ctx + "CopySingleItemAsync", GetNode, RunStoreRead),
        (Ctx + "CopySingleItemAsync", GetNamespaceUri, RunStoreRead),
        (Ctx + "CopySingleItemAsync", GetAttributes, RunStoreRead),
        (Ctx + "CloneDeclaresRedundantNamespace", GetNode, OwnStore),
        (Ctx + "CloneDeclaresRedundantNamespace", GetChildren, OwnStore),
        (Ctx + "HasNamespaceSensitiveContent", GetAttributes, RunStoreRead),
        (Ctx + "HasNamespaceSensitiveContent", GetChildren, RunStoreRead),
        (Ctx + "DeepCopyDocument", GetNode, RunStoreRead),
        (Ctx + "DeepCopyNode", GetNode, RunStoreRead),
        // .Construction.cs
        (Ctx + "ElementHasOwnXmlBase", GetNode, RunStoreRead),
        (Ctx + "CreateDocumentAsync", GetNode, OwnStore),
        (Ctx + "CreateElementCountPattern", GetNamespaceUri, RunStoreRead),
        (Ctx + "CreateLiteralElementStrippingAsync", GetNode, OwnStore),
        (Ctx + "HasTypedNode", GetAttributes, RunStoreRead),
        (Ctx + "HasTypedNode", GetChildren, RunStoreRead),
        // .ControlFlow.cs
        (Ctx + "MinimalQueryContext", GetNamespaceUri, RunStoreRead),
        (Ctx + "DocumentsAsTheirElements", GetNode, RunStoreRead),
        (Ctx + "TryGetCopyOfNodesForDivergent", GetChildren, RunStoreRead),
        (Ctx + "TryAccumulateCopyOfElementsWithBaseUriAsync", GetNode, OwnStore),
        // .Functions.cs
        (Ctx + "EvaluateCoreAsync", GetNamespaceUri, RunStoreRead),
        (Ctx + "MatchesWithSiblingPosition", GetNode, RunStoreRead),
        (Ctx + "MatchesWithSiblingPosition", GetChildren, RunStoreRead),
        (Ctx + "MatchesElementName", GetNamespaceUri, RunStoreRead),
        // .Grouping.cs, .Namespaces.cs, .NodeIO.cs
        (Ctx + "GroupingKeyString", GetNamespaceUri, RunStoreRead),
        (Ctx + "ExtractNamespaceBindings", GetNamespaceUri, RunStoreRead),
        (Ctx + "ReadXdmElementFromReader", GetNode, OwnStore),
        (Ctx + "UnwrapFragment", GetNode, RunStoreRead),
        (Ctx + "UnwrapFragment", GetChildren, RunStoreRead),
        // .Numbering.cs
        (Ctx + "CountNodesCore", GetNode, RunStoreRead),
        (Ctx + "CountNodesCore", GetChildren, RunStoreRead),
        (Ctx + "CountNodesInDocOrder", GetAttributes, RunStoreRead),
        (Ctx + "CountNodesInDocOrder", GetChildren, RunStoreRead),
        // .Streaming.cs
        (Ctx + "WalkAccumulatorsAsync", GetNode, RunCreated),
        (Ctx + "WalkAccumulatorsAsync", SetNodeResolver, RunCreated),
        (Ctx + "EnsureAccumulatorsComputedAsync", GetNode, RunStoreRead),
        // .Types.cs
        (Ctx + "CdataTrackingName", GetNamespaceUri, RunStoreRead),
        (Ctx + "ValidateAttributeIfRequested", GetNode, OwnStore),
        (Ctx + "CheckGlobalSelectValue", GetNode, RunStoreRead),
        (Ctx + "MatchesKindTestType", GetNode, RunStoreRead),
        (Ctx + "ValidateSingleNodeAgainstType", GetNamespaceUri, RunStoreRead),
        // .Variables.cs
        (Ctx + "EvaluateVariableInstructionAsync", GetNode, RunStoreRead),
        // SnapshotHelper: reads of the copies it has just made (the originals go through OwnerReader)
        ("SnapshotHelper::SnapshotItem", GetNode, OwnStore),
        ("SnapshotHelper::LinkChild", GetNode, OwnStore),
        ("SnapshotHelper::ComputeAncestorStringValues", GetNode, OwnStore),
        ("SnapshotHelper::DeepCopyNode", GetNode, OwnStore),
        ("StreamingSubtreeMaterializer::FinalizeFrame", GetNode, OwnStore),
        // StreamingXmlProcessor
        ("StreamingXmlProcessor::ProcessAsync", GetNode, RunStoreRead),
        ("StreamingXmlProcessor::FireAccumulatorRulesAsync", GetNode, RunCreated),
        ("StreamingXmlProcessor::FireAccumulatorRulesAsync", SetNodeResolver, RunCreated),
        ("StreamingXmlProcessor::ForgetAccumulatorValues", GetNode, RunStoreRead),
        ("StreamingXmlProcessor::ReplayAccumulatorNodeAsync", GetNode, RunStoreRead),
        ("StreamingXmlProcessor::ReleaseTransient", GetNode, RunStoreRead),
        ("StreamingXmlProcessor::EnumerateTextChildren", GetNode, RunStoreRead),
        // TempTreeDifferential, TreeConstructor
        ("TempTreeDifferential::Compare", GetNode, RunStoreRead),
        ("TempTreeDifferential::CompareAttributes", GetNode, RunStoreRead),
        ("TempTreeDifferential::ExpandedName", GetNamespaceUri, RunStoreRead),
        ("TreeConstructor::AppendNode", GetNode, RunStoreRead),
        ("TreeConstructor::NodeHere", GetNode, OwnStore),
        ("TreeConstructor::ComputeStringValue", GetNode, OwnStore),
        // XPath functions of the transformation
        ("XsltAnalyzeStringFunction::ToXdm", GetNode, OwnStore),
        ("XsltDeepEqualFunction::DeepEqualElements", GetAttributes, RunStoreRead),
        ("XsltDeepEqualFunction::DeepEqualChildren", GetChildren, RunStoreRead),
        ("XsltDocument2Function::InvokeAsync", GetNode, RunStoreRead),
        ("XsltIdFunction::WalkForIds", GetAttributes, RunStoreRead),
        ("XsltIdFunction::WalkForIds", GetNode, RunStoreRead),
        ("XsltInnermostFunction::InvokeAsync", GetNode, RunStoreRead),
        ("XsltOutermostFunction::InvokeAsync", GetNode, RunStoreRead),
        ("XsltKey3Function::CollectDescendants", GetNode, RunStoreRead),
        ("XsltKeyFunction::InvokeAsync", "XdmInMemoryStore::GetAllNodes", RunStoreRead),
        ("XsltKeyFunction::CollectDescendants", GetNode, RunStoreRead),
        ("XsltLangFunction::MatchLang", GetAttributes, RunStoreRead),
        ("XsltLangFunction::MatchLang", GetNode, RunStoreRead),
        ("XsltPathFunction::ComputePath", GetNode, RunStoreRead),
        ("XsltPathFunction::GetSegment", GetNamespaceUri, RunStoreRead),
        ("XsltPathFunction::GetSiblingPosition", GetNode, RunStoreRead),
        ("XsltRootFunction::TraverseToRoot", GetNode, RunStoreRead),
        ("XsltTransformFunction::ParseResultAsXdm", GetNode, OwnStore),
        ("XsltTransformFunction::ParseResultAsXdm", GetChildren, OwnStore),
        ("XsltXmlToJsonFunction::ResolveToElement", GetNode, RunStoreRead),
        ("XsltXmlToJsonFunction::SerializeJsonElement", GetNode, RunStoreRead),
        ("XsltXmlToJsonFunction::GetTextContent", GetNode, RunStoreRead),
        ("XsltXmlToJsonFunction::GetAttributeValue", GetNode, RunStoreRead),
        ("XsltXmlToJsonFunction::ValidateNoElementChildren", GetNode, RunStoreRead),
        ("XsltXmlToJsonFunction::ValidateNoSignificantText", GetNode, RunStoreRead),
        ("XsltXmlToJsonFunction::ValidateAttributes", GetNode, RunStoreRead),
        ("XsltXmlToJsonFunction::ValidateAttributes", GetNamespaceUri, RunStoreRead),
        // XsltTransformEngine
        ("XsltTransformEngine::WrapNode", GetNode, RunStoreRead),
        ("XsltTransformEngine::ReparseXml", GetNode, OwnStore),
        ("XsltTransformEngine::SerializeNodeTreeAsXml", GetNode, RunStoreRead),
        ("XsltTransformEngine::SerializeNodeTreeRecursive", GetNamespaceUri, RunStoreRead),
        ("XsltTransformEngine::SerializeNodeTreeRecursive", GetNode, RunStoreRead),
        ("XsltTransformEngine::ElementHasExplicitXmlBaseAttr", GetNode, RunStoreRead),
        ("XsltTransformEngine::InitializeGlobalsInDependencyOrderAsync", GetNode, OwnStore),
        ("XsltTransformEngine::CheckGlobalContextItemType", GetNode, RunStoreRead),
        ("XsltTransformEngine::NavigateSourceSelect", GetNode, RunStoreRead),
        ("XsltTransformEngine::StripWhitespaceNodes", GetNode, RunStoreRead),
        ("XsltTransformEngine::StripWhitespaceRecursive", GetAttributes, RunStoreRead),
        ("XsltTransformEngine::StripWhitespaceRecursive", GetNode, RunStoreRead),
        ("XsltTransformEngine::RecomputeStringValue", GetNode, RunStoreRead),
        ("XsltTransformEngine::CollectTextContent", GetNode, RunStoreRead),
        // XsltTransformProvider (fn:transform for the XQuery engine)
        ("XsltTransformProvider::ReanchorOne", "INodeProvider::GetNode", HostStore),
        ("XsltTransformProvider::SerializeNodeToXml", "INodeProvider::GetNode", HostStore),
        ("XsltTransformProvider::SerializeNodeToXml", "INodeStore::GetNamespaceUri", HostStore),
        ("XsltTransformProvider::ParseRawResultToXdmAsync", "INodeProvider::GetNode", HostStore),
    ];

    // Set from the approved run of 2026-12-02 (7700 bodies, 16 calls): a scan that reads fewer has stopped reading the assembly.
    private const int MinimumBodiesRead = 7000;
    private const int MinimumAllowedByTypeCalls = 16;

    private static readonly Lazy<ScanResult> XsltScan = new(() => Scan(typeof(XdmInMemoryStore).Assembly));
    private static readonly Lazy<ScanResult> FixtureScan = new(() => Scan(typeof(StoreMemberCallScanTests).Assembly));

    [Fact]
    public void Store_member_scan_finds_no_unlisted_call()
    {
        var scan = XsltScan.Value;
        scan.Unmapped.Should().BeEmpty("a compiler-generated method that calls a listed member must map back to its source method");
        var allowed = AllowList.Select(e => (e.Source, e.Banned)).ToHashSet();
        var unlisted = scan.Calls.Keys
            .Where(call => !AllowedTypes.Contains(OutermostType(call.Source)) && !allowed.Contains(call))
            .Select(call => call.Source + " -> " + call.Banned)
            .Order(StringComparer.Ordinal)
            .ToList();
        unlisted.Should().BeEmpty("a node is read in its own store (OwnerReader); a kept raw read is listed with its reason");
    }

    [Fact]
    public void Store_member_scan_allow_list_has_no_stale_entry()
    {
        var scan = XsltScan.Value;
        AllowList.Select(e => (e.Source, e.Banned)).Should().OnlyHaveUniqueItems();
        AllowList.Should().AllSatisfy(e => e.Reason.Should().NotBeNullOrWhiteSpace());
        var stale = AllowList
            .Where(e => !scan.Calls.ContainsKey((e.Source, e.Banned)))
            .Select(e => e.Source + " -> " + e.Banned)
            .ToList();
        stale.Should().BeEmpty("an entry for a call that is gone is removed");
    }

    [Fact]
    public void Store_member_scan_finds_fixture_call()
    {
        var calls = FixtureScan.Value.Calls;
        calls.Should().ContainKey(("StoreReadFixture::ReadsByRawId", "XdmInMemoryStore::GetNode"));
        calls.Should().ContainKey(("StoreReadFixture::ResolverOf", "XdmInMemoryStore::GetNode"),
            "a call in a lambda is keyed by the method the lambda is written in");
        calls.Should().ContainKey(("StoreReadFixture::Invokes", "Func`2<NodeId,XdmNode>::Invoke"));
        calls.Should().ContainKey(("StoreReadFixture::ReadsLaterAsync", "XdmInMemoryStore::GetNode"),
            "a call in an async method is keyed by that method, not by its state machine");
    }

    [Fact]
    public void Store_member_scan_meets_count_floor()
    {
        var scan = XsltScan.Value;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"bodies read: {scan.BodiesRead}; allowed-by-type calls: {scan.AllowedByTypeCalls}; listed calls: {scan.Calls.Count}");
        scan.BodiesRead.Should().BeGreaterThanOrEqualTo(MinimumBodiesRead);
        scan.AllowedByTypeCalls.Should().BeGreaterThanOrEqualTo(MinimumAllowedByTypeCalls);
    }

    private sealed record ScanResult(Dictionary<(string Source, string Banned), int> Calls, List<string> Unmapped,
        int BodiesRead, int AllowedByTypeCalls);

    private static ScanResult Scan(Assembly assembly)
    {
        using var stream = File.OpenRead(assembly.Location);
        using var pe = new PEReader(stream, PEStreamOptions.PrefetchEntireImage);
        var reader = pe.GetMetadataReader();
        var calls = new Dictionary<(string Source, string Banned), int>();
        var unmapped = new List<string>();
        var bodies = 0;
        var allowedByType = 0;
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            foreach (var methodHandle in reader.GetTypeDefinition(typeHandle).GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                if (method.RelativeVirtualAddress == 0)
                    continue;
                bodies++;
                var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
                foreach (var token in CallTokens(il))
                {
                    if (BannedKey(reader, MetadataTokens.EntityHandle(token)) is not { } banned)
                        continue;
                    if (SourceOf(reader, method) is not { } source)
                    {
                        unmapped.Add(RawName(reader, method) + " -> " + banned);
                        continue;
                    }
                    if (AllowedTypes.Contains(OutermostType(source)))
                        allowedByType++;
                    var key = (source, banned);
                    calls[key] = calls.GetValueOrDefault(key) + 1;
                }
            }
        }
        return new ScanResult(calls, unmapped, bodies, allowedByType);
    }

    private static string OutermostType(string source)
    {
        var type = source[..source.IndexOf("::", StringComparison.Ordinal)];
        var plus = type.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? type : type[..plus];
    }

    // ---- IL ------------------------------------------------------------------------------------

    private static readonly (OperandType?[] One, OperandType?[] Two) Opcodes = OpcodeTable();

    private static (OperandType?[] One, OperandType?[] Two) OpcodeTable()
    {
        var one = new OperandType?[256];
        var two = new OperandType?[256];
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode op)
                continue;
            var value = (ushort)op.Value;
            if (op.Size == 1)
                one[value & 0xFF] = op.OperandType;
            else
                two[value & 0xFF] = op.OperandType;
        }
        return (one, two);
    }

    // The metadata tokens of the call, callvirt, newobj, ldftn and ldvirtftn instructions of a body.
    private static List<int> CallTokens(BlobReader il)
    {
        var tokens = new List<int>();
        while (il.RemainingBytes > 0)
        {
            int code = il.ReadByte();
            OperandType? operand;
            if (code == 0xFE)
            {
                var second = il.ReadByte();
                code = 0xFE00 | second;
                operand = Opcodes.Two[second];
            }
            else
            {
                operand = Opcodes.One[code];
            }
            if (operand is not { } type)
                throw new InvalidOperationException("Unknown IL opcode 0x" + code.ToString("X", CultureInfo.InvariantCulture));
            switch (type)
            {
                case OperandType.InlineSwitch:
                    // Read the count first: the targets follow it.
                    var targets = il.ReadInt32();
                    il.Offset += 4 * targets;
                    break;
                case OperandType.InlineMethod when code is (int)ILOpCode.Call or (int)ILOpCode.Callvirt or (int)ILOpCode.Newobj
                    or (int)ILOpCode.Ldftn or (int)ILOpCode.Ldvirtftn:
                    tokens.Add(il.ReadInt32());
                    break;
                default:
                    il.Offset += OperandSize(type);
                    break;
            }
        }
        return tokens;
    }

    private static int OperandSize(OperandType type) => type switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        _ => 4,
    };

    // ---- Members ---------------------------------------------------------------------------------

    // "Type::Member" of a called method when it is a banned member; null otherwise.
    private static string? BannedKey(MetadataReader reader, EntityHandle handle)
    {
        string type, member;
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                var definition = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                type = reader.GetString(reader.GetTypeDefinition(definition.GetDeclaringType()).Name);
                member = reader.GetString(definition.Name);
                break;
            }
            case HandleKind.MemberReference:
            {
                var reference = reader.GetMemberReference((MemberReferenceHandle)handle);
                type = TypeName(reader, reference.Parent);
                member = reader.GetString(reference.Name);
                break;
            }
            case HandleKind.MethodSpecification:
                return BannedKey(reader, reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
            default:
                return null;
        }
        var key = type + "::" + member;
        return BannedMembers.Contains(key) ? key : null;
    }

    private static string TypeName(MetadataReader reader, EntityHandle handle) => handle.Kind switch
    {
        HandleKind.TypeReference => reader.GetString(reader.GetTypeReference((TypeReferenceHandle)handle).Name),
        HandleKind.TypeDefinition => reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)handle).Name),
        HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)handle)
            .DecodeSignature<string, object?>(TypeNames.Instance, null),
        _ => string.Empty,
    };

    // ---- Source methods --------------------------------------------------------------------------

    // "UserType::Method" of the source method a compiled method belongs to, or null when a
    // compiler-generated name cannot be mapped.
    private static string? SourceOf(MetadataReader reader, MethodDefinition method)
    {
        var userTypes = new List<string>();
        string? innermostGenerated = null;
        var typeHandle = method.GetDeclaringType();
        while (!typeHandle.IsNil)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            var name = reader.GetString(type.Name);
            if (name.StartsWith('<'))
            {
                if (userTypes.Count > 0)
                    return null; // a generated type outside a user type
                innermostGenerated ??= name;
            }
            else
            {
                userTypes.Add(name);
            }
            typeHandle = type.GetDeclaringType();
        }
        if (userTypes.Count == 0)
            return null;
        userTypes.Reverse();

        var methodName = reader.GetString(method.Name);
        string? source;
        if (methodName.StartsWith('<'))
            source = GeneratedSource(methodName);
        else if (innermostGenerated is not null)
            source = GeneratedSource(innermostGenerated);
        else
            source = methodName;
        return source is null ? null : string.Join('+', (IEnumerable<string>)userTypes) + "::" + source;
    }

    /// <summary>
    /// The source method a compiler-generated name was made from: <c>&lt;M&gt;b__1_0</c> (lambda),
    /// <c>&lt;M&gt;g__Local|1_0</c> (local function), <c>&lt;M&gt;d__3</c> (state machine), and
    /// one inside another, such as <c>&lt;&lt;M&gt;b__1_0&gt;d</c>. Null for any other generated name.
    /// </summary>
    internal static string? GeneratedSource(string name)
    {
        if (name.Length == 0 || name[0] != '<')
            return null;
        var open = 0;
        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] == '<')
            {
                open++;
            }
            else if (name[i] == '>' && --open == 0)
            {
                var inner = name[1..i];
                var suffix = name[(i + 1)..];
                if (inner.Length == 0
                    || !(suffix.StartsWith("b__", StringComparison.Ordinal) || suffix.StartsWith("g__", StringComparison.Ordinal)
                        || suffix.StartsWith('d')))
                    return null;
                return inner[0] == '<' ? GeneratedSource(inner) : inner;
            }
        }
        return null;
    }

    private static string RawName(MetadataReader reader, MethodDefinition method)
    {
        var names = new List<string>();
        var typeHandle = method.GetDeclaringType();
        while (!typeHandle.IsNil)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            names.Add(reader.GetString(type.Name));
            typeHandle = type.GetDeclaringType();
        }
        names.Reverse();
        return string.Join('+', (IEnumerable<string>)names) + "::" + reader.GetString(method.Name);
    }

    [Fact]
    public void Generated_names_map_to_their_source_method()
    {
        GeneratedSource("<ComputeNodePosition>b__12_0").Should().Be("ComputeNodePosition");
        GeneratedSource("<EnumerateTreeNodesInDocumentOrder>g__Walk|5_0").Should().Be("EnumerateTreeNodesInDocumentOrder");
        GeneratedSource("<ProcessAsync>d__41").Should().Be("ProcessAsync");
        GeneratedSource("<<Run>b__3_0>d").Should().Be("Run");
        GeneratedSource("<<Run>g__Local|3_0>d").Should().Be("Run");
        GeneratedSource("<>c__DisplayClass5_0").Should().BeNull();
        GeneratedSource("<>c").Should().BeNull();
        GeneratedSource("<Clone>$").Should().BeNull();
    }

    // Type names in signatures: simple names, with generic arguments.
    private sealed class TypeNames : ISignatureTypeProvider<string, object?>
    {
        internal static readonly TypeNames Instance = new();

        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[,]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "method";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
            => genericType + "<" + string.Join(',', (IEnumerable<string>)typeArguments) + ">";
        public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index.ToString(CultureInfo.InvariantCulture);
        public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index.ToString(CultureInfo.InvariantCulture);
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
            => reader.GetString(reader.GetTypeDefinition(handle).Name);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            => reader.GetString(reader.GetTypeReference(handle).Name);
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            => reader.GetTypeSpecification(handle).DecodeSignature<string, object?>(this, genericContext);
    }
}

/// <summary>
/// Methods the scan must find in this assembly (the positive control): a raw read by id, one in a
/// lambda, one in an async method, and a resolver invocation. Never called.
/// </summary>
internal static class StoreReadFixture
{
    internal static XdmNode? ReadsByRawId(XdmInMemoryStore store) => store.GetNode(new NodeId(1));

    internal static Func<NodeId, XdmNode?> ResolverOf(XdmInMemoryStore store) => id => store.GetNode(id);

    internal static XdmNode? Invokes(Func<NodeId, XdmNode?> resolver) => resolver(new NodeId(1));

    internal static async Task<XdmNode?> ReadsLaterAsync(XdmInMemoryStore store)
    {
        await Task.Yield();
        return store.GetNode(new NodeId(1));
    }
}
#endif
