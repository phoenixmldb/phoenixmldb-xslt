using System.Globalization;
using System.Numerics;
using System.Text;
using System.Xml;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xdm.Serialization;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.Xslt.Ast;
using PhoenixmlDb.Xslt.Engine.Streamability;
// XPath 4.0 ordered map: insertion-order iteration as a structural guarantee.
// xslt keeps its existing default key-equality (pass EqualityComparer<object>.Default
// at each construction site) — this change is about iteration order only.
using OrderedXdmMap = PhoenixmlDb.XQuery.Execution.OrderedXdmMap;

namespace PhoenixmlDb.Xslt.Engine;

internal sealed partial class DefaultXsltExecutionContext
{

    /// <summary>
    /// Evaluates each per-item tail step of a watched SimpleMap against the
    /// watcher's captured items, in the same left-to-right order that
    /// <c>a!b!c</c> would: apply <c>b</c> to each captured item (flattening),
    /// then apply <c>c</c> to each result, etc.
    /// </summary>
    private async ValueTask<List<object?>> ApplySimpleMapTailAsync(SimpleMapExpression sm, object? sourceItems)
    {
        // CHEAP node-capture path (sx-GeneralComp-*-016/116/020/120): when the source
        // items are the watcher's captured childless elements and the single tail step is
        // a compile-time numeric op over ONE context-relative attribute (@value*2,
        // abs(@value), -@value, …), read the attribute value off each captured node and
        // apply the op inline. No PushContextItem / full-plan EvaluateAsync per node — that
        // is what timed out on 100k rows in the reverted prototype.
        if (sm.Left is not SimpleMapExpression
            && TryGetAttributeArithmeticTail(sm.Right, out var attrName))
        {
            var srcList = NormalizeToList(sourceItems);
            if (srcList.Count > 0 && srcList.TrueForAll(static it => it is Xdm.Nodes.XdmElement))
            {
                var cheap = new List<object?>(srcList.Count);
                foreach (var it in srcList)
                {
                    var el = (Xdm.Nodes.XdmElement)it!;
                    var raw = GetElementAttributeValue(el, attrName!);
                    if (raw == null) continue; // absent attribute contributes nothing
                    if (!double.TryParse(raw, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var av))
                        continue;
                    cheap.Add(EvaluateAttributeArithmeticTail(sm.Right, av));
                }
                return cheap;
            }
        }

        // Walk down the Left chain to collect tail-step Rights in order.
        // SimpleMap(SimpleMap(path, R1), R2) ⇒ [R1, R2].
        var tailSteps = new List<XQueryExpression>();
        XQueryExpression current = sm;
        while (current is SimpleMapExpression mapNode)
        {
            tailSteps.Add(mapNode.Right);
            current = mapNode.Left;
        }
        tailSteps.Reverse();

        var working = NormalizeToList(sourceItems);
        foreach (var step in tailSteps)
        {
            var next = new List<object?>();
            for (var i = 0; i < working.Count; i++)
            {
                PushContextItem(working[i], i + 1, working.Count);
                try
                {
                    var stepResult = await EvaluateAsync(step).ConfigureAwait(false);
                    AppendFlattened(next, stepResult);
                }
                finally
                {
                    PopContextItem();
                }
            }
            working = next;
        }
        return working;
    }


    private static bool MatchAttrArith(XQueryExpression tail, ref string? attr)
    {
        switch (tail)
        {
            case IntegerLiteral:
            case DoubleLiteral:
            case DecimalLiteral:
                return true;
            case PathExpression pe:
                if (pe.IsAbsolute || pe.InitialExpression != null || pe.Steps.Count != 1) return false;
                var step = pe.Steps[0];
                if (step.Axis != Axis.Attribute || step.Predicates.Count > 0) return false;
                if (step.NodeTest is not NameTest nt || nt.IsLocalNameWildcard) return false;
                if (attr != null && attr != nt.LocalName) return false;
                attr = nt.LocalName;
                return true;
            case UnaryExpression ue when ue.Operator is UnaryOperator.Plus or UnaryOperator.Minus:
                return MatchAttrArith(ue.Operand, ref attr);
            case BinaryExpression be when IsCheapNumericArithmetic(be.Operator):
                return MatchAttrArith(be.Left, ref attr) && MatchAttrArith(be.Right, ref attr);
            case FunctionCallExpression fc when IsCheapNumericFunction(fc):
                foreach (var a in fc.Arguments)
                    if (!MatchAttrArith(a, ref attr)) return false;
                return true;
            default:
                return false;
        }
    }


    /// <summary>
    /// Evaluates a recognized attribute-arithmetic tail against a single attribute value
    /// (already parsed to <paramref name="attrValue"/>). The tree is numeric literals,
    /// arithmetic, unary +/-, and numeric built-ins over one <c>@attr</c> — all evaluated
    /// as <see cref="double"/>. This is the compile-time-known op the cheap path applies
    /// per captured node.
    /// </summary>
    private static double EvaluateAttributeArithmeticTail(XQueryExpression tail, double attrValue) => tail switch
    {
        IntegerLiteral i => (double)(i.LongValue ?? 0),
        DoubleLiteral d => d.Value,
        DecimalLiteral dc => (double)dc.Value,
        PathExpression => attrValue, // the single @attr step
        UnaryExpression { Operator: UnaryOperator.Plus } up => EvaluateAttributeArithmeticTail(up.Operand, attrValue),
        UnaryExpression { Operator: UnaryOperator.Minus } um => -EvaluateAttributeArithmeticTail(um.Operand, attrValue),
        BinaryExpression be => ApplyCheapArith(be.Operator,
            EvaluateAttributeArithmeticTail(be.Left, attrValue),
            EvaluateAttributeArithmeticTail(be.Right, attrValue)),
        FunctionCallExpression fc => ApplyCheapNumericFn(fc,
            fc.Arguments.Count > 0 ? EvaluateAttributeArithmeticTail(fc.Arguments[0], attrValue) : attrValue),
        _ => attrValue
    };


    private static double ApplyCheapArith(BinaryOperator op, double a, double b) => op switch
    {
        BinaryOperator.Add => a + b,
        BinaryOperator.Subtract => a - b,
        BinaryOperator.Multiply => a * b,
        BinaryOperator.Divide => a / b,
        BinaryOperator.IntegerDivide => Math.Truncate(a / b),
        BinaryOperator.Modulo => a % b,
        _ => a
    };


    private static double ApplyCheapNumericFn(FunctionCallExpression fc, double v) => fc.Name.LocalName switch
    {
        "abs" => Math.Abs(v),
        "ceiling" => Math.Ceiling(v),
        "floor" => Math.Floor(v),
        "round" => Math.Round(v, MidpointRounding.AwayFromZero),
        _ => v // number/decimal/double/integer/float — identity on the already-numeric value
    };


    /// <summary>
    /// Group A: applies a wrapped-aggregation watcher's stored outer op to its
    /// grounded accumulated sequence. The sequence is fully materialized in memory
    /// (inner head/outermost/remove result + outermost-dedup + remove-skip), so the
    /// outer SimpleMap RIGHT or positional predicates run via the existing per-item
    /// evaluator with correct <c>position()</c>/<c>last()</c>. Returns an
    /// <c>object[]</c> (the grounded result) for <c>value-of</c>/<c>copy-of</c> to emit.
    /// </summary>
    private async ValueTask<object?> ApplyWrappedOuterOpAsync(StreamWatcher watcher)
    {
        var working = new List<object?>();
        foreach (var it in watcher.ProduceAccumulated())
            working.Add(it);

        // SimpleMap RIGHT: apply per item, flattening (mirrors ApplySimpleMapTailAsync).
        if (watcher.OuterSimpleMapRight is { } right)
        {
            var next = new List<object?>();
            for (var i = 0; i < working.Count; i++)
            {
                PushContextItem(working[i], i + 1, working.Count);
                try
                {
                    var stepResult = await EvaluateAsync(right).ConfigureAwait(false);
                    AppendFlattened(next, stepResult);
                }
                finally { PopContextItem(); }
            }
            return next.ToArray();
        }

        // Positional predicates: apply each left-to-right against the grounded
        // sequence, re-counting between predicates so position()/last() are correct.
        foreach (var pred in watcher.OuterPredicates)
        {
            var kept = new List<object?>();
            var count = working.Count;
            for (var i = 0; i < working.Count; i++)
            {
                PushContextItem(working[i], i + 1, count);
                try
                {
                    // A bare numeric literal [N] means position() = N; the generic
                    // EvaluateBooleanAsync would return the literal's effective boolean
                    // (always true for non-zero), so handle it positionally here.
                    bool ok = IsNumericLiteral(pred)
                        ? NumericLiteralEqualsPosition(pred, i + 1)
                        : await EvaluateBooleanAsync(pred).ConfigureAwait(false);
                    if (ok) kept.Add(working[i]);
                }
                finally { PopContextItem(); }
            }
            working = kept;
        }

        return working.ToArray();
    }


    private async ValueTask<List<object?>> EvaluateToListAsync(XQueryExpression expr)
    {
        var v = await EvaluateAsync(expr).ConfigureAwait(false);
        var list = new List<object?>();
        AppendFlattened(list, v);
        return list;
    }


    /// <summary>
    /// The value of a body that wrote markup: the nodes the markup holds, parentless, then the
    /// items the body added that are not text already in the markup; one item unwrapped, more as
    /// a sequence. Null when the markup is not well-formed (the caller falls back), or holds
    /// nothing and no item was added. The markup is read inside a synthetic wrapper, so it must
    /// declare its own namespaces (a body run with the output namespace scopes cleared does).
    /// </summary>
    /// <remarks>
    /// With <paramref name="positions"/> (for each item, the offset in <paramref name="markup"/>
    /// where it was added), each item goes where it was added, between the nodes of the markup
    /// before and after it (#645): a function whose body was <c>&lt;xsl:sequence select="1"/&gt;&lt;w/&gt;</c>
    /// returned (&lt;w/&gt;, 1). Text items are not added: their text is in the markup.
    /// </remarks>
    // With keepTextItems, a text item is a value of its own: its text is not in the markup (an
    // xsl:map-entry body). In a function body it is, so it is skipped.
    internal object? MarkupAndItemsToValue(string markup, List<object?> items, List<int>? positions = null, bool keepTextItems = false)
    {
        try
        {
            var parsed = new List<object?>();
            var cursor = 0;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is Xdm.TextNodeItem && !keepTextItems)
                    continue;
                // An item with no position (added after the body: a tail call's result) goes last.
                var at = positions is null || i >= positions.Count ? markup.Length : Math.Clamp(positions[i], cursor, markup.Length);
                if (at > cursor)
                {
                    AddMarkupNodes(markup[cursor..at], parsed);
                    cursor = at;
                }
                parsed.Add(items[i]);
            }
            AddMarkupNodes(markup[cursor..], parsed);
            return parsed.Count == 1 ? parsed[0] : parsed.Count > 1 ? parsed.ToArray() : null;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    // The nodes of a piece of a body's markup, parentless. Stream-parsed via XmlReader rather
    // than a full XmlDocument re-converted to XDM; read inside a synthetic wrapper that declares
    // nothing, so the markup must declare its own namespaces.
    private void AddMarkupNodes(string markup, List<object?> parsed)
    {
        if (markup.Length == 0)
            return;
        var settings = new System.Xml.XmlReaderSettings
        {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
            IgnoreWhitespace = false,
            IgnoreComments = false,
            IgnoreProcessingInstructions = false,
        };
        using var stringReader = new System.IO.StringReader($"<_fn_root_>{markup}</_fn_root_>");
        using var reader = System.Xml.XmlReader.Create(stringReader, settings);
        var children = new List<object?>();
        ReadAsBodyChunkChildren(reader, children);
        foreach (var child in children)
        {
            if (child is XdmNode cn)
                cn.Parent = null;
            parsed.Add(child);
        }
    }

    /// <summary>
    /// Evaluates the body content of an xsl:param / xsl:with-param (when no `select`
    /// attribute is present) into a typed value, preserving xsl:sequence-emitted items.
    ///
    /// The naive path (write to output buffer, then atomize the text) destroys typed
    /// items: an xsl:sequence emitting a document-node would serialize to text, then
    /// the text would be wrapped as XsUntypedAtomic, then bound to the parameter.
    /// Downstream code expecting `as="document-node()"` to preserve the doc-node would
    /// see XsUntypedAtomic and fail XPTY0020 on axis steps. Found in Docbook TNG
    /// fp:run-transforms's xsl:next-iteration with-param="document"; same shape as the
    /// xsl:variable accumulator-isolation fix earlier.
    ///
    /// Strategy: install a fresh sequence accumulator around the body. xsl:sequence
    /// inside the body appends items to it; literal text falls through to the output
    /// buffer. After execution, prefer the accumulator items when present (they retain
    /// type), otherwise fall back to the output text wrapped as untyped atomic.
    /// </summary>
    /// <summary>
    /// Runs a parameter's body with no enclosing output namespace scopes. Its markup is read back
    /// on its own, so its elements must declare their namespaces themselves, as in a variable's
    /// body. Under the caller's scopes an element in the default namespace that an enclosing
    /// result element had declared wrote no declaration and came back in no namespace:
    /// <c>&lt;xsl:param name="p"&gt;&lt;abbr/&gt;&lt;/xsl:param&gt;</c> under xmlns="...xhtml"
    /// gave <c>&lt;abbr xmlns=""&gt;</c> (DocBook's inline.charseq; W3C docbook-001).
    /// </summary>
    private async ValueTask ExecuteWithOwnNamespaceScopesAsync(XsltSequenceConstructor body)
    {
        var savedNsScopes = new List<Dictionary<string, string>>(_outputNsScopes);
        _outputNsScopes.Clear();
        try
        {
            await body.ExecuteAsync(this).ConfigureAwait(false);
        }
        finally
        {
            _outputNsScopes.Clear();
            foreach (var scope in savedNsScopes.AsEnumerable().Reverse())
                _outputNsScopes.Push(scope);
        }
    }

    internal async ValueTask<object?> EvaluateBodyContentToValueAsync(XsltSequenceConstructor body)
    {
        var savedAccumulator = _sequenceAccumulator;
        _sequenceAccumulator = new List<object?>();
        var savedLen = _output.Length;
        _temporaryOutputDepth++;
        // Shared typed-body context (see EnterTypedBody). This evaluates a body to a SEQUENCE
        // value — never a temporary tree — so the caller's declared type is not available here
        // and the neutral form applies: attribute and namespace nodes are legal members of the
        // result, and a body that really does produce an attribute for an
        // `as="document-node()"` parameter is caught by the type check on the resulting value.
        var typedBody = EnterTypedBody(null);
        // Record where in the markup each accumulated item was added, so text kept apart from
        // the markup can be put back in its place (below).
        var savedCapture = _currentAsBodyCapture;
        var capture = new AsBodyCapture
        {
            Accumulator = _sequenceAccumulator,
            OutputBaseLen = savedLen,
            AttrDepthAtStart = _collectedAttributesStack.Count,
        };
        _currentAsBodyCapture = capture;
        List<object?> captured;
        try
        {
            await ExecuteWithOwnNamespaceScopesAsync(body).ConfigureAwait(false);
        }
        finally
        {
            captured = _sequenceAccumulator;
            _sequenceAccumulator = savedAccumulator;
            _currentAsBodyCapture = savedCapture;
            ExitTypedBody(typedBody);
            _temporaryOutputDepth--;
        }
        var content = _output.ToString(savedLen, _output.Length - savedLen);
        _output.Length = savedLen;
        // xsl:text and xsl:value-of text goes to the accumulator only, while elements go to the
        // markup. When the items are all such text and there is markup too, the value is the
        // markup with the text put back where it was written. The items alone were returned, so
        // <xsl:param name="p"><xsl:text>[</xsl:text><b/><xsl:text>]</xsl:text></xsl:param> was
        // "[]" (DocBook's biblioentry.label; W3C docbook-001).
        if (captured.Count > 0
            && captured.TrueForAll(static item => item is Xdm.TextNodeItem)
            && capture.Positions.Count == captured.Count)
        {
            var woven = new StringBuilder(content.Length + 16);
            var cursor = 0;
            for (var i = 0; i < captured.Count; i++)
            {
                var position = Math.Min(capture.Positions[i], content.Length);
                if (position > cursor)
                {
                    woven.Append(content, cursor, position - cursor);
                    cursor = position;
                }
                if (i < capture.ConsumedTo.Count && capture.ConsumedTo[i] > cursor)
                    cursor = Math.Min(capture.ConsumedTo[i], content.Length); // already in the markup
                else
                    woven.Append(EscapeText(((Xdm.TextNodeItem)captured[i]!).Value));
            }
            woven.Append(content, cursor, content.Length - cursor);
            content = woven.ToString();
            captured.Clear();
        }
        if (captured.Count > 0)
        {
            // Typed items captured — return them (single-item unwrapped, multi as array).
            return captured.Count == 1 ? captured[0] : captured.ToArray();
        }
        // A body with no as= makes a temporary tree, a document node, even when it holds only
        // text (XSLT 3.0 §9.4), as a variable's body does. Text alone was an untypedAtomic, so
        // $p/node() raised XPTY0019 (Saxon: one text node).
        return new ResultTreeFragment(content);
    }


    /// <summary>
    /// #143 Task 1.3 — Release safety net for a guaranteed-streamable construct that reached a
    /// silent sink. Rather than the structure-losing text-only copy (or an empty emission), this
    /// preserves the node's full structure by deep-copying its buffered subtree — the correct,
    /// never-collapsed output. Under an active streaming reader the subtree is materialised from
    /// the live reader (identical contract to the snapshot()/copy-of()/deep-copy streaming paths);
    /// otherwise the node is already a fully-populated tree and is serialized directly. This is a
    /// backstop only: Task 1.2's StreamingPlanner.Plan dispatch routes such constructs before they
    /// ever reach here, so in a non-regressed engine this method is unreachable.
    /// </summary>
    private ValueTask ApplyGuaranteedStreamableBufferFallbackAsync(
        object node, QName? mode, List<XsltWithParam> withParams)
    {
        if (_activeStreamingReader != null && node is XdmElement streamedElem)
        {
            var bufferedRoot = StreamingSubtreeMaterializer.Materialize(
                _activeStreamingReader, _nodeStore!, new DocumentId(0)) ?? streamedElem;
            SerializeElement(bufferedRoot);
            _streamingSubtreeBufferConsumed = true;
            return ValueTask.CompletedTask;
        }
        if (node is XdmElement fullElem)
        {
            SerializeElement(fullElem);
            return ValueTask.CompletedTask;
        }
        // Document node with no live reader: recurse into children non-streaming, preserving
        // structure (the built-in document rule's structure-preserving behaviour, not text-only).
        return ApplyTemplatesAsync(null, mode, NoSorts, withParams);
    }


    /// <summary>
    /// Matches and executes a template for a streaming node.
    /// Returns true if the matched template suppressed the node (empty body = no output)
    /// OR if execution was deferred — in either case the streaming processor should
    /// treat children as suppressed (no template execution; watchers and accumulators
    /// still fire).
    /// </summary>
    internal async ValueTask<bool> MatchAndExecuteStreamingNodeAsync(XdmNode node, QName? mode, int position)
    {
        // Only the processor's own dispatch, not one made from inside a body (BUGS #140).
        var fromProcessor = _processorDispatch;
        _processorDispatch = false;
        // Record the start tag being dispatched, so fn:has-children() in the match pattern or the
        // body can look ahead for this element — and only this one (BUGS #92).
        _lastDispatchRanTemplateBodyLive = false;
        var savedStartTag = _streamedStartTag;
        _streamedStartTag = node is Xdm.Nodes.XdmElement
            && !_streamingDispatchElementMaterialized
            && _activeStreamingReader is PeekableXmlReader peekable
            && peekable.NodeType == System.Xml.XmlNodeType.Element
                ? (node.Id, peekable.Position)
                : null;
        try
        {
            return await MatchAndExecuteStreamingNodeCoreAsync(node, mode, position, fromProcessor).ConfigureAwait(false);
        }
        finally
        {
            _streamedStartTag = savedStartTag;
        }
    }

    private async ValueTask<bool> MatchAndExecuteStreamingNodeCoreAsync(XdmNode node, QName? mode, int position, bool fromProcessor = false)
    {
        // last=0 signals "unknown in streaming mode". The StreamabilityChecker rejects
        // last() in streamable templates, so this value should never be accessed.
        PushContextItem(node, position, 0);
        PushCurrentItem(node);
        PushScope();
        var pushedScope = true;
        try
        {
            XsltTemplate? template;
            using (var mc = AcquireMatchContext())
                template = _templateIndex.FindMatchingTemplate(node, mode, mc.Value);
            if (template != null)
            {
                // Route the buffering decision through the single posture-derived
                // StreamingPlanner.Plan (#143 Task 1.2). A matched streaming template runs with
                // the matched element as a live-streamed striding context node, so classify the
                // body in that context. A Buffer plan (BufferMatchedSubtree — snapshot/copy-of of
                // the matched subtree or a re-traversing body; OR BufferWholeInput — a body that
                // navigates the matched subtree but is not guaranteed-streamable, e.g. the
                // 013-sibling shapes: nested apply-templates composite select, LRE navigating AVT,
                // on-empty/on-non-empty/where-populated navigating content, group-by for-each-group)
                // means the body cannot be driven off the live reader and must run against the
                // materialised matched subtree. Both plans map to the same in-template remedy —
                // materialise the matched element's subtree and run the body in memory — because
                // for a matched template the matched subtree IS the whole streamed scope. This is
                // the unification: the SAME plan the document level uses, applied in-template, so a
                // navigating body BUFFERS (correct output) instead of falling through to the
                // text-only sink and silently losing structure. StreamInline / NotStreaming stay on
                // the live streaming path below.
                //
                // EXECUTOR BACKSTOP: §19.8-guaranteed-streamable is a superset of what the
                // in-template executor can actually drive off the live reader. Where Plan reports
                // StreamInline for a shape the matched-template pass cannot yet stream, the proven
                // legacy RequiresSubtreeBuffer detector still forces the subtree buffer — keeping
                // the full-pass oracle clean. (TODO(#143 later phase): teach the executor those
                // shapes and drop this backstop.) The absorbing-stylesheet-function check is an
                // orthogonal signal Plan does not model (it needs the function table).
                var streamingBodyCtx = new Streamability.StreamingContext(
                    Streamability.Posture.Striding, InStreamedScope: true);
                var streamingBodyPlan = StreamingPlanner.Plan(template.Body, streamingBodyCtx);
                // Not for an element that is in memory already (a child that xsl:apply-templates
                // read whole before its rule ran). The reader is past it: there is nothing to
                // buffer, and to claim its end tag as consumed here left the flag set for the
                // next end tag the pass met, which then closed one element too few.
                if (_activeStreamingReader != null
                    && !_streamingDispatchElementMaterialized
                    && node is Xdm.Nodes.XdmElement bufElem
                    && (streamingBodyPlan is StreamingPlan.BufferMatchedSubtree
                            or StreamingPlan.BufferWholeInput
                        || StreamingSubtreeBufferDetector.RequiresSubtreeBuffer(template.Body)
                        // More than one instruction reads the matched node's children, and the
                        // reader passes them once: two xsl:apply-templates with different selects
                        // wrote the first child and stopped, with no error (xslt#298).
                        || StreamabilityChecker.HasSeveralConsumingOperands(template.Body)
                        || StreamingSubtreeBufferDetector.RequiresSubtreeBufferForAbsorbingFunctions(
                            template.Body, _stylesheet.Functions)
                        // The live reader is for the shapes it is proven on: one instruction
                        // that walks the children, and nothing else that reads them. A read
                        // with nothing to carry it out saw an element with no children, or ran
                        // late and lost the end tags around it (xslt#340, xslt#343).
                        || !StreamedBodyShape.IsProvenForElement(template.Body, _stylesheet)))
                {
                    await ExecuteWithBufferedSubtreeAsync(template, bufElem, mode, position).ConfigureAwait(false);
                    PopScope(); pushedScope = false;
                    PopCurrentItem();
                    PopContextItem();
                    _streamingSubtreeBufferConsumed = true;
                    return true;
                }

                // Pre-scan template body for consuming aggregates (count(*), sum(*), …).
                // If found AND the body doesn't itself call apply-templates (which would
                // consume children directly), DEFER body execution to parent EndElement
                // so watchers can accumulate the consuming-expression results first.
                // Without this deferral, the body evaluates count(*) before any children
                // have been read and gets 0.
                // Deferral exists so the watchers accumulating a consuming aggregate can see
                // the child events before the body reads the result. A MATERIALISED element has
                // no child events left to see — its whole subtree was read into memory before
                // the template was matched — so deferring it accumulates nothing and the body
                // reads zero. Evaluate directly against the subtree instead, which is present.
                if (_activeStreamingReader != null
                    && !_streamingDispatchElementMaterialized
                    && node is Xdm.Nodes.XdmElement deferredElem
                    && TryBuildDeferredExecution(template, deferredElem, mode, position) is { } deferredEntry)
                {
                    _streamingDeferredExecutions.Push(deferredEntry);
                    deferredEntry.PriorActiveWatchers = _activeStreamWatchers;
                    _activeStreamWatchers = deferredEntry.Watchers;
                    // Pop the temporary scope/context — the real ones will be re-pushed
                    // when the deferred body executes at parent EndElement.
                    PopScope(); pushedScope = false;
                    PopCurrentItem();
                    PopContextItem();
                    return true; // signal suppression so processor skips child template execution
                }

                // An empty template body in streaming mode means "suppress this element"
                // — skip the element and all its children. Return true so the streaming
                // processor can skip child events.
                var isSuppression = template.Body.Instructions.Count == 0
                    && node is Xdm.Nodes.XdmElement;
                _lastDispatchRanTemplateBodyLive = true;

                var savedTemplate = _currentTemplate;
                var savedMode = _currentMode;
                _currentTemplate = template;
                _currentMode = mode;

                // Bind template parameters. Forwarded with-params (from the apply-templates
                // that entered this streamed pass) take precedence over defaults; both tunnel
                // and non-tunnel are honoured, mirroring the non-streaming apply-templates
                // binding (si-apply-templates-008/009). The current scope was pushed above.
                var forwardedParams = _streamingForwardedParams;

                // Propagate tunnel parameters from parent scopes into this scope.
                InheritTunnelParameters();
                // Register forwarded tunnel params in this scope's tunnel table.
                foreach (var param in forwardedParams)
                {
                    if (!param.Tunnel) continue; // a plain loop: Where() allocated an iterator and closure per call
                    var value = await EvaluateWithParamAsync(param).ConfigureAwait(false);
                    _scopes.Peek().TunnelParameters[param.Name] = TunnelTableValue(param, value);
                }
                // Bind forwarded non-tunnel params to matching template params.
                foreach (var param in forwardedParams)
                {
                    if (param.Tunnel) continue; // a plain loop: Where() allocated an iterator and closure per call
                    var templateParam = template.Parameters.FirstOrDefault(tp =>
                        tp.Name.Equals(param.Name) && !tp.Tunnel);
                    if (templateParam != null)
                    {
                        var value = await EvaluateWithParamAsync(param).ConfigureAwait(false);
                        if (templateParam.As != null)
                        {
                            if (param.ConvertsStrictly)
                                RequireFunctionConversion(value, templateParam.As, "XTTE0590", $"Parameter ${templateParam.Name.LocalName}");
                            value = CoerceToType(value, templateParam.As);
                            ValidateValueMatchesType(value, templateParam.As, "XTTE0590",
                                $"Parameter ${param.Name.LocalName}");
                        }
                        SetVariable(param.Name, value);
                    }
                }
                // Bind any remaining template params: tunnel-supplied value, then default.
                foreach (var param in template.Parameters)
                {
                    if (_scopes.Peek().Variables.ContainsKey(param.Name))
                        continue;
                    // Checked as the same parameters are where nothing is streamed (XTTE0590, XTTE0600).
                    if (param.Tunnel && TryGetTunnelParam(param.Name, out var tunnelValue))
                    {
                        if (param.As != null)
                        {
                            tunnelValue = CoerceToType(tunnelValue, param.As);
                            ValidateValueMatchesType(tunnelValue, param.As, "XTTE0590", $"Parameter ${param.Name.LocalName}");
                        }
                        SetVariable(param.Name, tunnelValue);
                    }
                    else if (param.Select != null)
                    {
                        var defaultVal = await EvaluateAsync(param.Select).ConfigureAwait(false);
                        if (param.As != null)
                        {
                            defaultVal = CoerceToType(defaultVal, param.As);
                            ValidateValueMatchesType(defaultVal, param.As, "XTTE0600", $"Parameter ${param.Name.LocalName} default value");
                        }
                        SetVariable(param.Name, defaultVal);
                    }
                    else
                    {
                        SetVariable(param.Name, "");
                    }
                }

                if (template.Version != null)
                    _effectiveVersionStack.Push(template.Version);
                if (template.DefaultCollation != null)
                    _defaultCollationStack.Push(template.DefaultCollation);
                if (template.BaseUri != null)
                    _staticBaseUriStack.Push(XsltTransformEngine.UriString(template.BaseUri)!);
                // The body of a rule the processor dispatched, writing text with nothing open around
                // it: an xsl:copy among its instructions may be committed between the groups of a
                // streamed grouping in it (BUGS #140, StreamedDrain.cs). Any other body is not.
                var savedDrainableBody = _drainableBody;
                var savedDrainableScopeDepth = _drainableScopeDepth;
                if (fromProcessor && _streamingOutputSink != null && _streamingOutputHeld == 0
                    && _activeTreeConstructor == null && _sequenceAccumulator == null && _temporaryOutputDepth == 0)
                {
                    _drainableBody = template.Body;
                    _drainableScopeDepth = _scopes.Count;
                }
                else
                {
                    _drainableBody = null;
                }
                try
                {
                    await template.Body.ExecuteAsync(this).ConfigureAwait(false);
                }
                finally
                {
                    _drainableBody = savedDrainableBody;
                    _drainableScopeDepth = savedDrainableScopeDepth;
                    if (template.BaseUri != null)
                        _staticBaseUriStack.Pop();
                    if (template.DefaultCollation != null)
                        _defaultCollationStack.Pop();
                    if (template.Version != null)
                        _effectiveVersionStack.Pop();
                    _currentTemplate = savedTemplate;
                    _currentMode = savedMode;
                }

                return isSuppression;
            }
            else
            {
                // Phase 2a (#143): streaming built-in DEEP-COPY of an unmatched element.
                // The streamed element is shallow (its children have not yet been read),
                // so serializing it directly would emit just an empty tag while the loop
                // reads the descendants as flat siblings. Instead buffer the whole subtree
                // from the live reader (same materialize + deferred-EndElement contract the
                // snapshot()/copy-of() path uses) and serialize the buffered tree. Setting
                // _streamingSubtreeBufferConsumed tells the processor's loop that the
                // matching EndElement was already consumed, so it skips the ancestor push.
                if (_activeStreamingReader != null
                    && node is Xdm.Nodes.XdmElement deepCopyElem
                    && GetOnNoMatchBehavior(mode) == OnNoMatchBehavior.DeepCopy)
                {
                    var bufferedRoot = StreamingSubtreeMaterializer.Materialize(
                        _activeStreamingReader, _nodeStore!, new DocumentId(0)) ?? deepCopyElem;
                    SerializeElement(bufferedRoot);
                    _streamingSubtreeBufferConsumed = true;
                    return false;
                }
                // Apply built-in template rules. Forward the ambient with-params so the
                // built-in shallow-copy rule passes them to matched attribute/child templates
                // (si-apply-templates-008: w/@id rule receives prefix/suffix). Per spec the
                // built-in rules forward all caller params unchanged.
                //
                // The streaming loop that dispatched this node reads its children next and offers
                // each one to matching, so the element's built-in text-only-copy rule is carried
                // out by the loop itself. Flag that for the #143 guard, which otherwise sees a
                // guaranteed-streamable current template, concludes the structure is about to
                // collapse, and DEEP-COPIES the subtree — skipping every template below it
                // (streamable-064: the whole source copied verbatim, no v template ever fired).
                var savedFromLoop = _builtInFromStreamingLoop;
                _builtInFromStreamingLoop = _activeStreamingReader != null
                    && !_streamingDispatchElementMaterialized;
                try
                {
                    await ApplyBuiltInTemplateAsync(node, mode, _streamingForwardedParams).ConfigureAwait(false);
                }
                finally
                {
                    _builtInFromStreamingLoop = savedFromLoop;
                }
            }
        }
        finally
        {
            if (pushedScope)
            {
                PopScope();
                PopCurrentItem();
                PopContextItem();
            }
        }
        return false;
    }


    private bool MatchesPattern(object item, XsltPattern pattern)
    {
        // XSLT 3.0 allows patterns to match atomic values (e.g., ".[. instance of xs:string]")
        // Let the pattern decide if it can match the item type
        using var mc = AcquireMatchContext();

        // The captured substrings of an enclosing xsl:analyze-string are NOT in scope inside a
        // pattern: regex-group() there returns the empty sequence. The groups live in a context
        // variable that a predicate can read straight through, so a pattern evaluated inside a
        // matching substring saw the outer captures — W3C analyze-string-076 puts regex-group()
        // in @group-starting-with and asserts it sees nothing. Same shadowing the function-call
        // path already does for regex-group()/current-group()/current-grouping-key().
        var regexGroups = new QName(NamespaceId.None, "regex-groups");
        var hadGroups = TryGetVariable(regexGroups, out var savedGroups) && savedGroups != null;
        if (hadGroups)
            SetVariable(regexGroups, null);
        try
        {
            return pattern.Matches(item, mc.Value);
        }
        finally
        {
            if (hadGroups)
                SetVariable(regexGroups, savedGroups);
        }
    }


    public override async ValueTask<bool> EvaluateBooleanAsync(XQueryExpression expr)
    {
        var result = await EvaluateAsync(expr).ConfigureAwait(false);
        return EffectiveBooleanValue(result);
    }


    public override ValueTask<object?> EvaluateAsync(XQueryExpression expr)
    {
        // An expression runs as the module it is written in. Most are evaluated by an
        // instruction of the same module, and then there is nothing to change.
        var module = expr.EmbeddedInModule;
        return module is null || ReferenceEquals(module, _currentModule) || module == _currentModule
            ? EvaluateCoreAsync(expr)
            : EvaluateInModuleAsync(expr, module);
    }

    private async ValueTask<object?> EvaluateInModuleAsync(XQueryExpression expr, string module)
    {
        var saved = _currentModule;
        _currentModule = module;
        try
        {
            return await EvaluateCoreAsync(expr).ConfigureAwait(false);
        }
        finally
        {
            _currentModule = saved;
        }
    }

    private async ValueTask<object?> EvaluateCoreAsync(XQueryExpression expr)
    {
        // Asked for by the one evaluation it was set for (EvaluateWithParamAsync); never seen by
        // the evaluations nested inside it.
        var sliceRequested = _stringSliceRequested;
        _stringSliceRequested = false;
        var tailCallKey = _tailCallKeyRequested;
        _tailCallKeyRequested = null;
        // Fast path for simple expressions
        switch (expr)
        {
            case StringLiteral sl:
                return sl.Value;
            case IntegerLiteral il:
                return il.Value;
            case DoubleLiteral dl:
                return dl.Value;
            case BooleanLiteral bl:
                return bl.Value;
            case VariableReference vr:
                return GetVariable(vr.Name);
            case ContextItemExpression:
                var ci = ContextItem;
                if (ReferenceEquals(ci, PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus))
                    // Say what was being evaluated and where. "Context item is absent" restates
                    // the error code: an author already knows what XPDY0002 means, and needs to
                    // know WHICH expression asked for a focus that is not there. The context
                    // item is absent by DESIGN in several places — a global variable, a named
                    // template called without one, xsl:context-item use="absent" — so the
                    // instruction is the part that locates the mistake.
                    throw Error("XPDY0002: Context item is absent"
                        + " — evaluating '.' (the context item)"
                        + (_currentInstructionLocation != null
                            ? $" at {_currentInstructionLocation}"
                            // Say the location is unknown, not that there is no enclosing
                            // instruction. Those are different claims and only the first is
                            // supported by _currentInstructionLocation being null.
                            : " (source location not recorded for this expression)"));
                return ci;
            // Fast path: position() and last() — avoid full XQuery pipeline in loops
            case FunctionCallExpression { Arguments.Count: 0 } fce
                when fce.Name.LocalName == "position" && FunctionNames.IsFn(fce.Name):
                if (ReferenceEquals(ContextItem, PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus))
                    throw Error("XPDY0002: Context position is absent");
                return (long)Position;
            case FunctionCallExpression { Arguments.Count: 0 } fce2
                when fce2.Name.LocalName == "last" && FunctionNames.IsFn(fce2.Name):
                if (ReferenceEquals(ContextItem, PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus))
                    throw Error("XPDY0002: Context size is absent");
                return (long)Last;
            // Fast path: simple comparisons with position()/last() and integer literals
            case BinaryExpression { Operator: var op } be
                when (op >= BinaryOperator.Equal && op <= BinaryOperator.GreaterOrEqual
                   || op >= BinaryOperator.GeneralEqual && op <= BinaryOperator.GeneralGreaterOrEqual)
                && TryEvaluateSimpleComparison(be) is { } result:
                return result;
        }

        // Check for stream watcher result substitution.
        // This handles both direct matches (entire expr is a watcher) and
        // nested matches (expr contains watcher sub-expressions, e.g., map entries).
        if (_activeStreamWatchers != null)
        {
            // Group A — wrapped head/outermost/remove aggregation. When the whole
            // select is a watched wrapper carrying an outer op (positional
            // predicates / SimpleMap RIGHT), apply that op to the grounded
            // accumulated sequence (inner result + outermost-dedup + remove-skip)
            // via the existing per-item evaluator, and return the post-processed
            // grounded sequence for emission.
            var directWatcher = FindDirectWatcher(expr, _activeStreamWatchers);
            if (directWatcher != null
                && (directWatcher.OuterPredicates.Count > 0 || directWatcher.OuterSimpleMapRight != null))
            {
                return await ApplyWrappedOuterOpAsync(directWatcher).ConfigureAwait(false);
            }

            // B2 — fn:sum(seq, $zero) over an EMPTY streamed sequence returns the $zero
            // default, not an empty value-of. The default rides on the watcher as an
            // expression and is evaluated here against the live scope only when nothing
            // matched (sf-sum-011/041/042). Only the two-arg form is handled; a single-arg
            // empty sum keeps its existing (null → empty) contract untouched. Non-empty
            // sums fall through to the normal GetResult() path below unchanged.
            if (directWatcher != null && directWatcher.SumIsEmpty
                && directWatcher.SumDefaultExpression != null)
            {
                return await EvaluateAsync(directWatcher.SumDefaultExpression).ConfigureAwait(false);
            }

            // B2 (per-item window over a grounded atomic tail) — when the whole select is
            // an atomic-tail SimpleMap watcher (`path ! RIGHT`, RIGHT a per-item atomic
            // expression on the context item), re-apply RIGHT to each captured leaf value.
            // The watcher only captured the raw path leaves; the RIGHT — e.g.
            // `head(tokenize(., ' '))` / `subsequence(tokenize(.), $s)` /
            // `insert-before(tokenize(.), 2, $ins)` — must run per item so its positional
            // window is honored rather than dropped (sf-head/tail/remove/subsequence/
            // insert-before -003/-103). This mirrors the binary-operand SimpleMap tail
            // application already used for general comparisons; here it feeds value-of.
            if (directWatcher != null
                && directWatcher.SourceExpression is SimpleMapExpression directSm
                && directWatcher.Aggregation == WatcherAggregation.Sequence
                && directWatcher.OuterPredicates.Count == 0
                && directWatcher.OuterSimpleMapRight == null)
            {
                var tailed = await ApplySimpleMapTailAsync(directSm, directWatcher.GetResult()).ConfigureAwait(false);
                return tailed.ToArray();
            }

            var watcherResult = TryResolveFromWatchers(expr, _activeStreamWatchers);
            if (watcherResult.Resolved)
                return watcherResult.Value;

            // For function calls where all arguments are resolvable from watchers or literals,
            // evaluate them directly to avoid losing watcher values inside the XQuery plan.
            // This handles patterns like translate(head(//AUTHOR), ' ', '_') in AVT contexts.
            if (expr is FunctionCallExpression fcall && fcall.Arguments.Count > 0)
            {
                var fnResult = await TryEvaluateFunctionWithWatcherArgs(fcall, _activeStreamWatchers).ConfigureAwait(false);
                if (fnResult.Resolved)
                    return fnResult.Value;
            }

            // General comparison whose operand is a watched SimpleMap source —
            // e.g. (/*/*/ITEM/DIMENSIONS!xs:NMTOKENS(.)!xs:decimal(.)) = $s.
            // The plan-level path inside the SimpleMap re-evaluates against
            // the synthetic empty doc and short-circuits to false. Instead,
            // substitute the watcher's captured items into the SimpleMap by
            // re-running its tail (Right) per item with the item as context,
            // then run a general comparison against the other operand. This
            // surfaces XPTY0004 from the tail casts rather than masking it.
            if (expr is BinaryExpression cmp
                && IsGeneralComparison(cmp.Operator))
            {
                var compResult = await TryEvaluateGeneralCompWithSimpleMapWatcherAsync(cmp, _activeStreamWatchers).ConfigureAwait(false);
                if (compResult.Resolved)
                    return compResult.Value;
            }

            // Last-resort substitution: if the expression contains a watched
            // sub-expression strictly *inside* it (e.g. snapshot(/chapter) deep
            // within innermost(snapshot(/chapter)//section)/@id), rewrite the
            // watched sub-expression to a synthetic $__streaming_watcher_N
            // variable reference and re-evaluate. The XQuery engine then runs
            // naturally against the materialised subtree without re-touching
            // the now-closed stream.
            var rewritten = RewriteWithWatcherVariables(expr, _activeStreamWatchers);
            if (!ReferenceEquals(rewritten, expr))
            {
                return await EvaluateAsync(rewritten).ConfigureAwait(false);
            }
        }

        // Full XQuery evaluation via optimizer + executor. What depends only on the expression is kept
        // per expression rather than redone on every evaluation: the plan, the namespace ids interned
        // onto its name tests, and the names of the variables it references.
        if (!_planCache.TryGetValue(expr, out var cached))
        {
            cached = new CachedXPathPlan();
            _planCache[expr] = cached;
        }

        // Resolve NamespaceUri → ResolvedNamespace on NameTests using node store. The ids are written onto
        // the expression's name tests, so walking it again resolves nothing new.
        if (_nodeStore != null && !cached.NamespaceIdsResolved)
        {
            ResolveExpressionNamespaceIds(expr);
            cached.NamespaceIdsResolved = true;
        }

        if (cached.Shared is not { } shared)
        {
            // Shared by the transforms of this compiled stylesheet. What a plan holds does not depend
            // on the transform: the function library is used at plan time only for parameter names of
            // keyword arguments, calls resolve their function from the executing context, and name
            // tests are read from the expression at run time.
            if (!s_sharedPlans.TryGetValue(expr, out shared))
            {
                var optimizer = new PhoenixmlDb.XQuery.Optimizer.QueryOptimizer();
                var optContext = new PhoenixmlDb.XQuery.Optimizer.OptimizationContext { Container = default, BackwardsCompatible = IsBackwardsCompatible, FunctionLibrary = _functionLibrary };
                var built = optimizer.Optimize(expr, optContext);
                // The select of the xsl:sequence a stylesheet function evaluates last: its calls in
                // tail position return a tail-call request to the function's loop (xquery#296).
                if (tailCallKey is not null)
                    PhoenixmlDb.XQuery.Execution.TailCalls.Mark(built.Root, tailCallKey);
                var candidate = new SharedXPathPlan(built, VariableReferenceCollector.Collect(expr));
                // Another thread may have published a plan first; use that one (both are built whole).
                shared = s_sharedPlans.GetValue(expr, _ => candidate);
            }
            cached.Shared = shared;
        }
        var plan = shared.Plan;

        // Pass the node store directly as the node provider — this preserves INodeBuilder
        // so XQuery constructors can create proper XDM elements instead of serialized strings
        PhoenixmlDb.XQuery.INodeProvider? nodeProvider = _nodeStore;

        using var lease = RentQueryContext(nodeProvider,
            (PhoenixmlDb.XQuery.IDocumentResolver?)_policyResolver ?? _documentResolver,
            _nodeStoreNamespaceUriResolver ??= _nodeStore != null ? _nodeStore.GetNamespaceUri : null);
        var execContext = lease.Context;
        // Provide in-scope namespace prefix bindings so XSLT functions (system-property, etc.)
        // can resolve prefixed QName string arguments at runtime
        // When inside xsl:evaluate with namespace-context, use those bindings instead
        execContext.PrefixNamespaceBindings = _evaluateNamespaceBindings != null
            ? (IReadOnlyDictionary<string, string>)_evaluateNamespaceBindings
            : NamespaceBindingsFor(expr);
        execContext.BackwardsCompatible = IsBackwardsCompatible;
        execContext.InsideXslEvaluate = _insideXslEvaluateDepth > 0;
        execContext.DefaultCollation = DefaultCollation;
        execContext.StaticBaseUri = StaticBaseUri;
        execContext.ModuleLocation = ModuleLocation;
        execContext.ExternalModules = _options?.XQueryModules;

        // Set up variable fallback for lazy global initialization.
        // When the XQuery engine encounters a variable not yet bound, this callback
        // triggers the XSLT GetVariable which can lazily initialize pending globals.
        // The callback depends only on this context, so one delegate serves every evaluation.
        execContext.VariableFallback = _xqueryVariableFallback ??= varName =>
        {
            try
            {
                var value = GetVariable(varName);
                return (true, ConvertRtfForXQuery(value));
            }
            catch (XsltException ex) when (ex.ErrorCode != "XTDE0640"
                && !ex.IsDeferredGlobalError
                && !ex.Message.Contains("private to its package", StringComparison.Ordinal))
            {
                return (false, null);
            }
        };

        // Bind the XSLT variables the expression references, each to the value a bare $name sees: the
        // innermost binding in the lexically visible scopes, then the global. Visibility ends at the nearest
        // variable barrier — the scope a template or stylesheet-function invocation pushed; the scopes below
        // it belong to the invoker. Binding every scope on the stack let a condition such as
        // test="number(.) <= $limit" see an ancestor Schematron rule's local while a bare $limit (the
        // GetVariable fast path) correctly saw the global. Engine pseudo-variables (current-group and
        // friends) are dynamically scoped and are still found below the barrier.
        //
        // Only referenced names are bound. Binding every global and every visible local cost more than most
        // evaluations themselves, and converted each visible result tree fragment to a document whether the
        // expression used it or not. Closures capture from these bindings, and the variable references in a
        // closure body are part of the expression, so they are bound as well. A name bound nowhere is left
        // to VariableFallback. Convert ResultTreeFragments to XDM documents so XPath can navigate into them.
        var privateGlobals = _stylesheet.PackagePrivateGlobals;
        var currentPkgForGlobals = privateGlobals.Count > 0 ? CurrentComponentPackage() : null;
        foreach (var name in shared.VariableNames)
        {
            var foundLocal = false;
            object? local = null;
            foreach (var scope in _scopes)
            {
                if (scope.VariablesOrNull is { } vars && vars.TryGetValue(name, out local))
                {
                    foundLocal = true;
                    break;
                }
                if (scope.IsVariableBarrier && !IsDynamicPseudoVariable(name))
                    break;
            }
            if (foundLocal)
            {
                execContext.BindVariable(name, ConvertRtfForXQuery(local));
                continue;
            }
            if (!GlobalVariables.TryGetValue(name, out var value))
                continue;
            // A global a used package keeps private must not be bound into an expression
            // evaluated by a DIFFERENT package: leaving it unbound routes the reference through
            // VariableFallback → GetVariable, which raises XPST0008 (use-package-006/007). The
            // owning package's own components (matching CurrentComponentPackage) still see it.
            if (privateGlobals.Count > 0
                && privateGlobals.TryGetValue(name, out var owner)
                && !ReferenceEquals(currentPkgForGlobals, owner))
                continue;
            // Likewise a global that is hidden in the calling package by §3.5.3.2 (xslt#544).
            if (GlobalIsHiddenFrom(name, CurrentComponentPackage()))
                continue;
            // A global bound to a LazyValue is deferred: either an abstract-variable proxy
            // (XTDE3052) or one whose eager initializer failed and must re-raise at the point of
            // reference. ConvertRtfForXQuery passes LazyValue through untouched, so binding it
            // here hands XQuery the wrapper as an *item* ("context item is not a node: got item
            // of type LazyValue"). Leaving it unbound routes the reference through
            // VariableFallback → GetVariable, which forces it and reports the real error.
            if (value is LazyValue)
                continue;
            execContext.BindVariable(name, ConvertRtfForXQuery(value));
        }

        // Bind stream watcher results as synthetic variables for map constructor entries etc.
        if (_activeStreamWatchers != null)
        {
            for (var wi = 0; wi < _activeStreamWatchers.Count; wi++)
            {
                var watcherVar = new QName(NamespaceId.None, $"__streaming_watcher_{wi}");
                var w = _activeStreamWatchers[wi];
                // Group A wrapped-aggregation watcher: bind the GROUNDED BASE sequence
                // (inner result + outermost-dedup + remove-skip) so a re-wrapped outer
                // predicate — `$__streaming_watcher_N[pred…]`, injected by
                // RewriteWithWatcherVariables for operands like `outermost(//PRICE)[1] + $two`
                // — filters over the correct base. Bare (non-wrapped) watchers keep the
                // GetResult() contract used by map-entry / general-comparison consumers.
                var bound = (w.OuterPredicates.Count > 0 || w.OuterSimpleMapRight != null)
                    ? (object?)w.ProduceAccumulated()
                    : w.GetResult();
                execContext.BindVariable(watcherVar, bound);
            }
        }

        // Set context item
        if (ContextItem != null)
        {
            execContext.PushContextItem(ContextItem, Position, Last);
        }

        // Execute and collect results.
        // Catch XQueryException missing source-module info and re-throw with the offending
        // XPath expression text + AST type prefixed. Without this, errors like
        // "XPTY0020: [line 2, col 24] An axis step was used..." give no clue WHICH
        // expression in WHICH XSLT module raised them. The expression text alone is
        // enough to bisect Docbook-TNG-scale stylesheets where many xpaths look alike.
        var results = new List<object?>();
        try
        {
            // Without an async iterator per operator when the whole plan allows it: a compiled
            // Schematron validator evaluates many small expressions per node, and the iterators were
            // the largest allocation source. Same result shape as below, same error handling.
            // substring($string, 2) handed to a template parameter: a slice of $string, not a copy
            // of it (xquery#287). The recursion the ISO Schematron skeleton runs over each XPath
            // of a schema copied the rest of the string at every character.
            if (sliceRequested && plan.Root is PhoenixmlDb.XQuery.Execution.FunctionCallOperator
                && PhoenixmlDb.XQuery.Execution.StringSliceEvaluation.TryEvaluate(plan.Root, execContext, fromSliceOnly: false) is { } slice)
                return slice;
            if (PhoenixmlDb.XQuery.Execution.PhysicalOperator.CanEvaluateSync(plan.Root))
                return plan.Root.EvaluateSync(execContext);
            await foreach (var item in plan.Root.ExecuteAsync(execContext).ConfigureAwait(false))
            {
                results.Add(item);
            }
        }
        // XQueryRuntimeException is a SIBLING of XQueryException, not a subclass — both derive
        // straight from Exception. The catch below therefore never sees it, so an error raised
        // through that type (FODC0002 from doc(), most of the runtime codes) recorded no
        // location and left $err:module and $err:line-number empty in xsl:catch. try-018 asserts
        // both and fails on exactly that. Record the location and rethrow unchanged: the
        // diagnostic rewrapping below is deliberately NOT applied here, because these messages
        // already carry their own position and rewrapping them would change text that other
        // tests match on.
        catch (PhoenixmlDb.XQuery.Execution.XQueryRuntimeException rte)
        {
            if (expr.Location is not null)
                _lastExpressionErrorLocation = expr.Location;
            // A duplicate key in a map constructor is XQDY0137 in XPath; in XSLT it is reported
            // as XTDE3365, the code xsl:map uses (W3C sx-MapExpr-007, si-map-007, si-fork-814).
            if (rte.ErrorCode == "XQDY0137")
                throw new PhoenixmlDb.XQuery.Execution.XQueryRuntimeException("XTDE3365", rte.Message, rte);
            throw;
        }
        catch (PhoenixmlDb.XQuery.Functions.XQueryException xqe) when (string.IsNullOrEmpty(xqe.Module))
        {
            var snippet = expr.ToString() ?? "(unknown)";
            if (snippet.Length > 200) snippet = snippet[..200] + "…";
            // If the XSLT compiler stamped this expression's Location with the source
            // module URI (StylesheetParser.AttachXsltSourceLocation), surface that as
            // a [module:line] prefix. The original [line N, col M] from xqe.Message stays —
            // it pinpoints the position WITHIN the inline XPath string. Together they
            // identify "which XSLT element + which character in its XPath."
            var sourcePrefix = expr.Location is { Module: { Length: > 0 } mod } loc
                ? $"[{mod}:{loc.Line}] "
                : "";
            // Same location, kept structurally for $err:module / $err:line-number. Recorded
            // whenever a location exists at all, not only when it carries a module URI: a
            // stylesheet compiled from a string has no module to report, but its line numbers
            // are still meaningful and $err:line-number must not go empty because of it.
            if (expr.Location is not null)
                _lastExpressionErrorLocation = expr.Location;
            // The code is a QName: its namespace and prefix go with it. Without them a host saw
            // fn:error(QName('urn:q', 'q:E1')) as E1 in no namespace.
            throw new PhoenixmlDb.XQuery.Functions.XQueryException(
                xqe.ErrorCode,
                $"{sourcePrefix}{xqe.Message}\n  ↳ in expression ({expr.GetType().Name}): {snippet}",
                xqe)
            {
                ErrorNamespaceUri = xqe.ErrorNamespaceUri,
                ErrorPrefix = xqe.ErrorPrefix,
            };
        }

        return results.Count switch
        {
            0 => null,
            1 => results[0],
            _ => results.ToArray()
        };
    }


    /// <summary>
    /// A query context for one XPath evaluation: one this transformation used before, reset, when
    /// it was made with the same library, providers, limits and token, else a new one. An XSLT
    /// instruction loop evaluated several expressions per iteration, each with a new context and
    /// its stacks and scope (xquery#294). A nested evaluation (a stylesheet function called from
    /// an XPath expression) rents its own. A context that something kept, such as an inline
    /// function item that runs its body in it later, is not returned.
    /// </summary>
    private QueryContextLease RentQueryContext(PhoenixmlDb.XQuery.INodeProvider? nodeProvider,
        PhoenixmlDb.XQuery.IDocumentResolver? documentResolver, Func<NamespaceId, string?>? namespaceResolver)
    {
        while (_queryContextPool.Count > 0)
        {
            var pooled = _queryContextPool.Pop();
            if (ReferenceEquals(pooled.Functions, _functionLibrary)
                && ReferenceEquals(pooled.NodeProvider, nodeProvider)
                && ReferenceEquals(pooled.DocumentResolver, documentResolver)
                && ReferenceEquals(pooled.SchemaProvider, _schemaProvider)
                && Equals(pooled.NamespaceResolver, namespaceResolver)
                && ReferenceEquals(pooled.Limits, _queryLimits)
                && pooled.CancellationToken.Equals(_ct))
                return new QueryContextLease(this, pooled);
        }
        return new QueryContextLease(this, new PhoenixmlDb.XQuery.Execution.QueryExecutionContext(
            container: default,
            functions: _functionLibrary,
            nodeProvider: nodeProvider,
            documentResolver: documentResolver,
            schemaProvider: _schemaProvider,
            namespaceResolver: namespaceResolver,
            // Without the token, cancelling the transformation reached no XPath expression: a long
            // one (or a regex match) ran to completion inside a single instruction.
            limits: _queryLimits,
            cancellationToken: _ct));
    }

    private const int MaxPooledQueryContexts = 8;

    /// <summary>Returns its context to the pool when disposed, reset, unless something kept it.</summary>
    private readonly struct QueryContextLease : IDisposable
    {
        private readonly DefaultXsltExecutionContext _owner;

        public QueryContextLease(DefaultXsltExecutionContext owner, PhoenixmlDb.XQuery.Execution.QueryExecutionContext context)
        {
            _owner = owner;
            Context = context;
        }

        public PhoenixmlDb.XQuery.Execution.QueryExecutionContext Context { get; }

        public void Dispose()
        {
            if (Context.Captured || _owner._queryContextPool.Count >= MaxPooledQueryContexts)
            {
                Context.Dispose();
                return;
            }
            Context.ResetForReuse();
            _owner._queryContextPool.Push(Context);
        }
    }

    /// <summary>
    /// Expands the attribute sets into <paramref name="target"/>: the attributes their
    /// xsl:attribute instructions make, as text and as items, with their namespaces (the typed
    /// attribute pipeline, S3). They were written as text to the output and read back without
    /// their namespaces: an attribute whose prefix a later namespace node rebound moved into that
    /// namespace (BUGS.md #151).
    /// </summary>
    private async ValueTask ApplyAttributeSetsAsync(List<QName> attrSetNames, AttrBuffer target)
    {
        foreach (var attrSetName in attrSetNames)
        {
            // XTDE0640: detect circular attribute set references using field-level tracker
            // so cycles through LRE elements (which create new call frames) are caught
            if (!_activeAttributeSets.Add(attrSetName))
            {
                throw Error($"XTDE0640: Circular reference in attribute set '{attrSetName}'");
            }

            var pushedCurrentAttrSet = false;
            try
            {
                // use-attribute-sets="xsl:original" resolves to the overridden attribute-set
                // of the overriding xsl:attribute-set currently being expanded (XSLT 3.0 §3.5.6).
                XsltAttributeSet? attrSet;
                var isXslOriginal = attrSetName.Namespace == NamespaceId.Xslt
                    && attrSetName.LocalName == "original";
                if (isXslOriginal)
                {
                    attrSet = _currentAttributeSetStack.Count > 0
                        ? _currentAttributeSetStack.Peek().OriginalAttributeSet
                        : null;
                    if (attrSet == null)
                        throw Error("XTSE0710: use-attribute-sets=\"xsl:original\" has no overridden attribute set");
                }
                else
                {
                    // Package-local resolution first: when the attribute-set currently being
                    // expanded belongs to a used package, its nested use-attribute-sets
                    // references resolve within that package's own scope — including the
                    // package's private/abstract sets — not the merged registry
                    // (override-as-005: base's as-public must reach base's private as-private,
                    // and the using package's own like-named set must stay separate).
                    var ownerPkg = _currentAttributeSetStack.Count > 0
                        ? _currentAttributeSetStack.Peek().PackageStylesheet
                        : null;
                    if (ownerPkg != null && ownerPkg.AttributeSets.TryGetValue(attrSetName, out var pkgSet))
                    {
                        if (pkgSet.Visibility == Ast.Visibility.Abstract || pkgSet.IsAbstract)
                            throw Error($"XTDE3052: Abstract attribute-set '{attrSetName}' has no concrete implementation");
                        attrSet = pkgSet;
                    }
                    else
                    {
                        _stylesheet.AttributeSets.TryGetValue(attrSetName, out attrSet);
                    }
                    // An abstract attribute-set from a used package that was never overridden
                    // cannot be instantiated (XTDE3052).
                    if (attrSet == null && _stylesheet.AbstractAttributeSetNames.Contains(attrSetName))
                        throw Error($"XTDE3052: Abstract attribute-set '{attrSetName}' has no concrete implementation");
                }

                if (attrSet != null)
                {
                    _currentAttributeSetStack.Push(attrSet);
                    pushedCurrentAttrSet = true;
                    // The set's xsl:attribute instructions write to target, the only collection while
                    // the set is expanded: the element's own collection is put aside and restored after.
                    var savedStack = _collectedAttributesStack.ToArray();
                    _collectedAttributesStack.Clear();
                    _collectedAttributesStack.Push(target);
                    var savedLogicalStartForSet = _outputLogicalStart;

                    // Attribute sets are always applied to elements, not document nodes.
                    // Save and reset _documentNodeDepth so XTDE0420 checks don't fire.
                    var savedDocDepth = _documentNodeDepth;
                    _documentNodeDepth = 0;

                    // Per XSLT spec: only top-level variables and parameters are visible
                    // within attribute set declarations. Save/replace scope stack.
                    var savedScopes = _scopes.ToArray();
                    _scopes.Clear();
                    _scopes.Push(new Scope()); // Fresh scope with access to GlobalVariables only

                    var savedForAttr = _output.ToString();
                    _output.Clear();
                    _outputLogicalStart = 0;

                    // The set's xsl:attribute instructions must write to _output, which is captured
                    // for the element. In a variable's body a sequence accumulator is active, and an
                    // xsl:attribute there became a free attribute item of the variable's value: the
                    // set's attributes left the element and landed on whatever the value was copied
                    // into (DocBook FO header tables; W3C docbook-002).
                    var savedAccumulatorForAttr = _sequenceAccumulator;
                    _sequenceAccumulator = null;

                    // The swapped-out state below is restored in the finally: expanding an attribute set can throw
                    // (XTDE0640 for a circular reference, XTDE3052 for an abstract set with no implementation), and an
                    // early exit used to leave _scopes holding only the fresh scope. Unwinding then reached the
                    // caller's own PopScope, which popped that and left the stack empty, so the next pop raised
                    // InvalidOperationException("Stack empty") and replaced the error the test expected
                    // (W3C attribute-set-0106a, override-as-003, accept-047b, accept-047c).
                    try
                    {
                    if (attrSet.Parts is { Count: > 0 })
                    {
                        // Multiple definitions: evaluate each part's use-attribute-sets
                        // then its local attributes, in document order (XSLT 3.0 §10.2.2)
                        foreach (var part in attrSet.Parts)
                        {
                            // Push xml:base onto static base URI stack for this part
                            if (part.BaseUri != null)
                                _staticBaseUriStack.Push(XsltTransformEngine.UriString(part.BaseUri)!);
                            try
                            {
                                if (part.UseAttributeSets.Count > 0)
                                    await ApplyAttributeSetsAsync(part.UseAttributeSets, target).ConfigureAwait(false);
                                foreach (var attr in part.Attributes)
                                    await attr.ExecuteAsync(this).ConfigureAwait(false);
                            }
                            finally
                            {
                                if (part.BaseUri != null)
                                    _staticBaseUriStack.Pop();
                            }
                        }
                    }
                    else
                    {
                        // Single definition: expand inherited sets first, then local attributes
                        if (attrSet.BaseUri != null)
                            _staticBaseUriStack.Push(XsltTransformEngine.UriString(attrSet.BaseUri)!);
                        try
                        {
                            if (attrSet.UseAttributeSets.Count > 0)
                                await ApplyAttributeSetsAsync(attrSet.UseAttributeSets, target).ConfigureAwait(false);
                            foreach (var attr in attrSet.Attributes)
                                await attr.ExecuteAsync(this).ConfigureAwait(false);
                        }
                        finally
                        {
                            if (attrSet.BaseUri != null)
                                _staticBaseUriStack.Pop();
                        }
                    }

                    }
                    finally
                    {
                        _sequenceAccumulator = savedAccumulatorForAttr;
                        _output.Clear();
                        _output.Append(savedForAttr);
                        _outputLogicalStart = savedLogicalStartForSet;

                        // Restore scope stack
                        _scopes.Clear();
                        foreach (var scope in savedScopes.Reverse())
                            _scopes.Push(scope);

                        // Restore attribute collection stack and document node depth
                        _documentNodeDepth = savedDocDepth;
                        _collectedAttributesStack.Clear();
                        foreach (var sb in savedStack.Reverse())
                            _collectedAttributesStack.Push(sb);
                    }
                }
            }
            finally
            {
                if (pushedCurrentAttrSet)
                    _currentAttributeSetStack.Pop();
                _activeAttributeSets.Remove(attrSetName);
            }
        }
    }


    /// <summary>
    /// Creates a synthetic XsltOutput with the given method, inheriting other properties
    /// (omit-xml-declaration, encoding, etc.) from the stylesheet's default output declaration.
    /// Used when xsl:result-document has an explicit method attribute but no format attribute.
    /// </summary>
    /// <summary>
    /// Returns <paramref name="baseDecl"/> with the doctype-public/doctype-system parameters
    /// overridden by the values specified on an xsl:result-document. Used when a result-document
    /// targeting the principal output supplies its own doctype parameters (which may be a
    /// zero-length string to override an inherited non-empty value back to "none"; erratum E31,
    /// XSLT test output-0313). Returns <paramref name="baseDecl"/> unchanged if neither override
    /// is present.
    /// </summary>
    private static Ast.XsltOutput? ApplyResultDocumentDoctype(
        Ast.XsltOutput? baseDecl, string? doctypePublic, string? doctypeSystem)
    {
        if (baseDecl == null || (doctypePublic == null && doctypeSystem == null))
            return baseDecl;
        return new Ast.XsltOutput
        {
            Name = baseDecl.Name,
            ImportPrecedence = baseDecl.ImportPrecedence,
            Method = baseDecl.Method,
            Version = baseDecl.Version,
            Encoding = baseDecl.Encoding,
            OmitXmlDeclaration = baseDecl.OmitXmlDeclaration,
            Standalone = baseDecl.Standalone,
            DoctypePublic = doctypePublic ?? baseDecl.DoctypePublic,
            DoctypeSystem = doctypeSystem ?? baseDecl.DoctypeSystem,
            CdataSectionElements = baseDecl.CdataSectionElements,
            Indent = baseDecl.Indent,
            MediaType = baseDecl.MediaType,
            IncludeContentType = baseDecl.IncludeContentType,
            EscapeUriAttributes = baseDecl.EscapeUriAttributes,
            UndeclarePrefixes = baseDecl.UndeclarePrefixes,
            NormalizationForm = baseDecl.NormalizationForm,
            ItemSeparator = baseDecl.ItemSeparator,
            HtmlVersion = baseDecl.HtmlVersion,
            BuildTree = baseDecl.BuildTree,
            AllowDuplicateNames = baseDecl.AllowDuplicateNames,
            UseCharacterMaps = baseDecl.UseCharacterMaps,
            PackageStylesheet = baseDecl.PackageStylesheet,
            SuppressIndentation = baseDecl.SuppressIndentation,
            ByteOrderMark = baseDecl.ByteOrderMark,
            JsonNodeOutputMethod = baseDecl.JsonNodeOutputMethod,
            IndentStyle = baseDecl.IndentStyle,
        };
    }

    /// <summary>The result-document's own <c>phx:indent-style</c> over <paramref name="decl"/>'s (xslt#499).</summary>
    private static Ast.XsltOutput? WithIndentStyle(Ast.XsltOutput? decl, Ast.IndentStyle? indentStyle)
    {
        if (decl is not null && indentStyle is { } style)
            decl.IndentStyle = style;
        return decl;
    }


    /// <summary>
    /// Evaluates the <c>cdata-section-elements</c> AVT on an xsl:result-document (result-document-0401)
    /// into a set of QNames, resolving each whitespace-separated token against the result-document
    /// element's in-scope namespace bindings (including the default namespace, per the
    /// cdata-section-elements resolution rules). Returns <c>null</c> if the attribute is absent or empty.
    /// </summary>
    private async ValueTask<HashSet<QName>?> EvaluateCdataSectionElementsAsync(Ast.XsltResultDocument instruction)
    {
        if (instruction.CdataSectionElements == null)
            return null;
        var raw = await EvaluateAvtAsync(instruction.CdataSectionElements).ConfigureAwait(false);
        HashSet<QName>? set = null;
        foreach (var token in raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            (set ??= []).Add(ResolveCdataSectionQName(token, instruction.NamespaceBindings));
        }
        return set;
    }


    internal async ValueTask<object?> EvaluateAccumulatorRuleAsync(
        object node, XsltAccumulatorRule rule, object? currentValue, XsltAccumulator accumulator)
    {
        PushScope();
        PushContextItem(node, 1, 1);
        PushCurrentItem(node);
        SetVariable(new QName(NamespaceId.None, "value"), currentValue);
        // XTDE1480: Accumulator rule evaluation is in temporary output state
        _temporaryOutputDepth++;
        try
        {
            if (rule.Select != null)
                currentValue = await EvaluateAsync(rule.Select).ConfigureAwait(false);
            else if (rule.Content != null)
            {
                BeginSequenceCollection();
                await rule.Content.ExecuteAsync(this).ConfigureAwait(false);
                var items = EndSequenceCollection();
                currentValue = items.Count == 1 ? items[0] : items;
            }
        }
        finally
        {
            _temporaryOutputDepth--;
            PopCurrentItem();
            PopContextItem();
            PopScope();
        }
        if (accumulator.As != null)
            currentValue = CoerceAccumulatorValue(currentValue, accumulator.As, accumulator.Name);
        return currentValue;
    }


    private static bool MatchesAtomicType(object? value, ItemType type) => type switch
    {
        ItemType.String => value is string,
        ItemType.Boolean => value is bool,
        // xs:integer is UNBOUNDED in XSD, so a value too wide for long is carried as BigInteger —
        // xs:integer() and the overflow-safe arithmetic both produce one. The XQuery engine's
        // MatchesItemType already accepts it for ItemType.Integer; this separate matcher did not,
        // so an accumulator declared as="xs:integer" whose rule used xs:integer() failed its type
        // check on EVERY node. The throw becomes a deferred error, which freezes the accumulator,
        // so it silently reported its initial value forever rather than erroring.
        ItemType.Integer => value is int or long or System.Numerics.BigInteger,
        ItemType.Double => value is double,
        ItemType.Decimal => value is decimal,
        ItemType.Float => value is float,
        ItemType.AnyAtomicType => true, // any value is acceptable
        // Nodes atomize to untypedAtomic in non-schema-validated mode,
        // so both string values and node values are acceptable for untypedAtomic
        ItemType.UntypedAtomic => value is string or Xdm.XsUntypedAtomic or XdmNode or XdmDocument,
        _ => true // Unknown types: don't reject
    };


    /// <summary>
    /// Matches a pattern against a node, computing the correct position context
    /// for predicate evaluation. Position is computed among siblings matching the node test.
    /// </summary>
    private bool MatchesWithSiblingPosition(XsltPattern pattern, XdmNode node)
    {
        if (node.Parent is not { } parentId || parentId == NodeId.None)
        {
            // Root node - no siblings, position is 1
            return pattern.Matches(node, CreateMatchContext(1, 1));
        }

        var parent = _nodeStore!.GetNode(parentId);
        if (parent == null)
            return pattern.Matches(node, CreateMatchContext(1, 1));

        var children = _nodeStore.GetChildren(parent).ToList();
        int totalMatchingNodeTest = children.Count(c => pattern.MatchesNodeTest(c));
        int position = 0;

        foreach (var sibling in children)
        {
            if (pattern.MatchesNodeTest(sibling))
                position++;
            if (sibling.Id == node.Id)
                break;
        }

        return pattern.Matches(node, CreateMatchContext(position, totalMatchingNodeTest));
    }


#pragma warning disable CA1859 // Callback type requires XdmNode? not XdmDocument?
    private XdmNode? EvaluateDocPattern(string uri)
#pragma warning restore CA1859
    {
        try
        {
            // Under a policy only the resolver that enforces it reads. A document it does not
            // find is not then looked for by the resolver that knows no policy.
            return _policyResolver is { } guarded
                ? guarded.ResolveDocument(ResolveAgainstStaticBaseUri(uri), Caller)
                : _documentResolver.ResolveDocument(uri);
        }
#pragma warning disable CA1031
        catch (Exception)
        {
            return null;
        }
#pragma warning restore CA1031
    }


    private object? EvaluateVariablePattern(QName variableName)
    {
        try
        {
            var value = GetVariable(variableName);
            // RTF variables need to be parsed to XDM for node identity matching
            if (value is ResultTreeFragment rtf)
                return ParseResultTreeFragment(rtf);
            return value;
        }
        catch (XsltException ex) when (ex.ErrorCode == "XTDE0640")
        {
            throw; // Non-recoverable: circular reference must propagate
        }
        catch (XsltException)
        {
            return null;
        }
    }


    /// <summary>
    /// Evaluates a chain of two or more pattern predicates against <paramref name="node"/>
    /// with true XPath filter semantics. Builds the candidate sequence the node belongs to
    /// (siblings matching the node test, or all descendants of the descendant-axis ancestor,
    /// in document order), then applies each predicate to the survivors of the previous
    /// predicate so that <c>position()</c>/<c>last()</c> re-index against the surviving
    /// sequence. Returns true iff <paramref name="node"/> is in the final filtered sequence.
    /// Backs <see cref="XsltContext.SequencePredicateEvaluator"/>.
    /// </summary>
    internal bool EvaluateSequencePredicates(object node, IReadOnlyList<XQueryExpression> predicates, NodeTest nodeTest, object? descendantAncestor)
    {
        if (node is not XdmNode target || _nodeStore == null)
        {
            // No node store to build a sequence from: fall back to single-position AND
            // semantics (each predicate evaluated against the node's own position).
            var (pos, sz) = ComputeNodePosition(node, nodeTest, descendantAncestor);
            foreach (var pred in predicates)
            {
                if (!EvaluatePatternPredicate(node, pred, pos, sz, node))
                    return false;
            }
            return true;
        }

        var current = BuildCandidateSequence(target, nodeTest, descendantAncestor);

        foreach (var predicate in predicates)
        {
            int size = current.Count;
            var next = new List<XdmNode>(size);
            for (int i = 0; i < size; i++)
            {
                // current() in a pattern predicate refers to the node being matched (the
                // original target), not the candidate under test — mirror the single-predicate path.
                if (EvaluatePatternPredicate(current[i], predicate, i + 1, size, target))
                    next.Add(current[i]);
            }
            current = next;

            // Once the target drops out of the survivors it can never return.
            if (!ContainsNodeId(current, target.Id))
                return false;
        }

        return ContainsNodeId(current, target.Id);
    }


    /// <summary>
    /// Tests if a node matches a given node test.
    /// </summary>
    private static bool MatchesNodeTest(XdmNode node, NodeTest nodeTest)
    {
        return (nodeTest, node) switch
        {
            (NameTest nt, XdmElement elem) => nt.Matches(XdmNodeKind.Element, XdmInMemoryStore.CanonicalNamespaceId(elem, elem.Namespace), elem.LocalName),
            (NameTest nt, XdmAttribute attr) => nt.Matches(XdmNodeKind.Attribute, XdmInMemoryStore.CanonicalNamespaceId(attr, attr.Namespace), attr.LocalName),
            (KindTest { Kind: XdmNodeKind.Element }, XdmElement) => true,
            (KindTest { Kind: XdmNodeKind.Text }, XdmText) => true,
            (KindTest { Kind: XdmNodeKind.Comment }, XdmComment) => true,
            (KindTest { Kind: XdmNodeKind.ProcessingInstruction }, XdmProcessingInstruction) => true,
            (KindTest { Kind: XdmNodeKind.Document }, XdmDocument) => true,
            (KindTest { Kind: XdmNodeKind.Attribute }, XdmAttribute) => true,
            (KindTest { Kind: XdmNodeKind.None }, _) => node is not XdmDocument, // node() matches all except document
            _ => false
        };
    }


    internal bool EvaluatePatternPredicate(object stepNode, XQueryExpression predicate, int position, int size, object? matchedNode)
    {
        // Push the step node as context item for predicate evaluation (for "." references)
        // Position and size are used for position() and last() functions
        PushContextItem(stepNode, position, size);

        // Per XSLT spec section 5.5.4: "The special rule for current() in patterns is that
        // current() refers to the node that is being matched by the pattern."
        // For multi-step patterns, this is the original node being matched (not the ancestor being checked).
        // If matchedNode is null (shouldn't happen), fall back to stepNode.
        PushCurrentItem(matchedNode ?? stepNode);
        // The current output URI is absent while a pattern is evaluated (XSLT 3.0 §25.3).
        var savedOutputUri = ClearCurrentOutputUri();
        try
        {
            var result = RunSync(() => EvaluateAsync(predicate));

            // XPath numeric predicates: if the predicate evaluates to a number,
            // the predicate is true if and only if that number equals the context position
            if (result is int i)
                return i == position;
            if (result is long l)
                return l == position;
            if (result is double d)
                return Math.Abs(d - position) < 0.0001;
            if (result is decimal m)
                return m == position;

            return EffectiveBooleanValue(result);
        }
#pragma warning disable CA1031 // Predicate evaluation failure should not crash pattern matching
        catch (Exception ex) when (
            ex is not PhoenixmlDb.XQuery.Execution.XQueryRuntimeException { ErrorCode: "XPST0017" }
            && (ex is not XsltException xsltEx || xsltEx.ErrorCode != "XTDE0640")
            // A match stopped at its time limit is not a dynamic error in the pattern.
            && !ResourceLimitFailure.Is(ex)
            // A node of another store read wrongly is an engine fault, not a pattern that does not match.
            && ex is not OwnerReadException)
        {
            // XTDE0640: If predicate evaluation failed because a variable is not yet bound
            // and that variable is currently being evaluated (circular reference), propagate as XTDE0640
            if (ex is PhoenixmlDb.XQuery.Execution.XQueryRuntimeException { ErrorCode: "XPST0008" }
                && _globalsBeingEvaluated.Count > 0)
            {
                throw Error($"XTDE0640: Circular reference detected while evaluating global variable/parameter (predicate references a global that is currently being initialized)");
            }
            return false;
        }
#pragma warning restore CA1031
        finally
        {
            RestoreCurrentOutputUri(savedOutputUri);
            PopCurrentItem();
            PopContextItem();
        }
    }

    /// <summary>
    /// Evaluates the argument of a key() or id() pattern, with the current output URI absent as
    /// in any pattern (XSLT 3.0 §25.3).
    /// </summary>
    private object? EvaluatePatternArgument(PhoenixmlDb.XQuery.Ast.XQueryExpression valueExpr)
    {
        var savedOutputUri = ClearCurrentOutputUri();
        try
        {
            return RunSync(() => EvaluateAsync(valueExpr));
        }
        finally
        {
            RestoreCurrentOutputUri(savedOutputUri);
        }
    }


    /// <summary>
    /// Evaluates a key() pattern during pattern matching.
    /// Checks if the given node is in the result set of key(keyName, valueExpr).
    /// </summary>
    internal bool EvaluateKeyPattern(string keyName, PhoenixmlDb.XQuery.Ast.XQueryExpression valueExpr, object node)
    {
        try
        {
            // Evaluate the value expression
            var value = EvaluatePatternArgument(valueExpr);

            // Get the key function and invoke it
            var keyFunc = new XsltKeyFunction(this);
            var args = new List<object?> { keyName, value };
            var result = RunSync(() => keyFunc.InvokeAsync(args, null!));

            // Check if node is in the result set
            if (result is object[] arr)
            {
                foreach (var item in arr)
                {
                    if (item is XdmNode resultNode && node is XdmNode targetNode &&
                        resultNode.Id == targetNode.Id)
                        return true;
                }
            }
            else if (result is IEnumerable<object> seq && result is not string)
            {
                foreach (var item in seq)
                {
                    if (item is XdmNode resultNode && node is XdmNode targetNode &&
                        resultNode.Id == targetNode.Id)
                        return true;
                }
            }
            return false;
        }
#pragma warning disable CA1031
        catch (XsltException ex) when (ex.ErrorCode == "XTDE0640")
        {
            throw; // Non-recoverable: circular key reference must propagate
        }
        catch (Exception ex) when (!ResourceLimitFailure.Is(ex) && ex is not OwnerReadException)
        {
            return false;
        }
#pragma warning restore CA1031
    }


    internal bool EvaluateIdPattern(PhoenixmlDb.XQuery.Ast.XQueryExpression valueExpr, object node)
    {
        if (IdPattern.WholeCalls.TryGetValue(valueExpr, out _))
            return EvaluateIdCallPattern(valueExpr, node);
        try
        {
            // Evaluate the value expression
            var value = EvaluatePatternArgument(valueExpr);

            // Find the document for the node being matched — id() searches within that document
            XdmDocument? doc = null;
            if (node is XdmDocument d)
                doc = d;
            else if (node is XdmNode n)
                doc = FindDocumentForNode(n);
            if (doc == null || _nodeStore == null)
                return false;

            var results = XsltIdFunction.FindElementsById(value, doc, _nodeStore);

            // Check if node is in the result set
            foreach (var item in results)
            {
                if (item is XdmNode resultNode && node is XdmNode targetNode &&
                    resultNode.Id == targetNode.Id)
                    return true;
            }
            return false;
        }
#pragma warning disable CA1031
        catch (Exception ex) when (!ResourceLimitFailure.Is(ex) && ex is not OwnerReadException)
        {
            return false;
        }
#pragma warning restore CA1031
    }


    private bool EvaluateIdCallPattern(PhoenixmlDb.XQuery.Ast.XQueryExpression call, object node)
    {
        if (node is not XdmNode target)
            return false;
        PushContextItem(node, 1, 1);
        try
        {
            var result = EvaluatePatternArgument(call);
            foreach (var item in result as IEnumerable<object?> ?? [result])
            {
                if (item is XdmNode found && found.Id == target.Id)
                    return true;
            }
            return false;
        }
#pragma warning disable CA1031
        catch (Exception ex) when (!ResourceLimitFailure.Is(ex) && ex is not OwnerReadException)
        {
            return false;
        }
#pragma warning restore CA1031
        finally
        {
            PopContextItem();
        }
    }


    public override async ValueTask AnalyzeStringAsync(XsltAnalyzeString instruction)
    {
        var selectResult = await EvaluateAsync(instruction.Select).ConfigureAwait(false);

        // XPTY0004: select must evaluate to a single xs:string (or promotable: xs:anyURI, xs:untypedAtomic)
        // After atomization, numeric/boolean/date types are not promotable to xs:string.
        // Nodes are accepted (they atomize to xs:untypedAtomic which is promotable).
        if (selectResult is IList<object?> seq)
        {
            if (seq.Count > 1)
                throw Error("XPTY0004: The select expression of xsl:analyze-string must return a single xs:string value, got a sequence of " + seq.Count + " items");
            selectResult = seq.Count == 1 ? seq[0] : null;
        }
        if (selectResult is int or long or double or float or decimal or bool
            or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or byte or short)
            throw Error("XPTY0004: The select expression of xsl:analyze-string must return a single xs:string value, got " + selectResult!.GetType().Name);

        var input = StringValueOf(selectResult);
        var pattern = await EvaluateAvtAsync(instruction.Regex).ConfigureAwait(false);
        var flags = instruction.Flags != null
            ? await EvaluateAvtAsync(instruction.Flags).ConfigureAwait(false)
            : "";

        // XTDE1145: Validate flags before processing
        foreach (var ch in flags)
        {
            if (ch is not ('s' or 'm' or 'i' or 'x' or 'q'))
                throw Error($"XTDE1145: Invalid flag '{ch}' in xsl:analyze-string flags attribute. Valid flags are: s, m, i, x, q");
        }

        var regexOptions = System.Text.RegularExpressions.RegexOptions.None;
        if (flags.Contains('i', StringComparison.Ordinal))
            regexOptions |= System.Text.RegularExpressions.RegexOptions.IgnoreCase;
        if (flags.Contains('m', StringComparison.Ordinal))
            regexOptions |= System.Text.RegularExpressions.RegexOptions.Multiline;
        if (flags.Contains('s', StringComparison.Ordinal))
            regexOptions |= System.Text.RegularExpressions.RegexOptions.Singleline;
        if (flags.Contains('x', StringComparison.Ordinal))
            regexOptions |= System.Text.RegularExpressions.RegexOptions.IgnorePatternWhitespace;

        // 'q' flag: treat pattern as literal string (no regex metacharacters)
        if (flags.Contains('q', StringComparison.Ordinal))
            pattern = System.Text.RegularExpressions.Regex.Escape(pattern);
        else
        {
            PhoenixmlDb.XQuery.Functions.XQueryRegexHelper.ValidateXsdRegex(pattern);
            pattern = PhoenixmlDb.XQuery.Functions.XQueryRegexHelper.ConvertXPathPatternToNet(pattern);
        }
        pattern = PhoenixmlDb.XQuery.Functions.XQueryRegexHelper.ConvertXsdEscapesToNet(pattern);
        if (!flags.Contains('m', StringComparison.Ordinal))
            pattern = PhoenixmlDb.XQuery.Functions.XQueryRegexHelper.FixDollarAnchor(pattern);
        // Pass the 's' flag through: this helper rewrites '.' into an explicit character
        // class, and its non-single-line form is [^\r\n]. Rewriting unconditionally bakes
        // "dot does not match a newline" into the PATTERN, where RegexOptions.Singleline —
        // set above — can no longer affect it. The five XQuery callers pass the flag; these
        // two XSLT ones did not (analyze-string-008/034/065).
        pattern = PhoenixmlDb.XQuery.Functions.XQueryRegexHelper.FixDotForSurrogatePairs(pattern,
            flags.Contains('s', StringComparison.Ordinal));

        System.Text.RegularExpressions.Regex regex;
        try
        {
            regex = PhoenixmlDb.XQuery.Functions.XQueryRegexHelper.CreateRegex(pattern, regexOptions, _queryLimits.RegexMatchTimeout);
        }
        catch (ArgumentException ex)
        {
            // The .NET parser's rejection (e.g. regex="[A-Z", an unterminated class) escaped
            // with no error code (error-1140a).
            throw Error($"XTDE1140: The regex attribute of xsl:analyze-string is not a valid regular expression: {ex.Message}");
        }

        // First pass: collect all matches to compute total substring count for position()/last()
        var matches = new List<System.Text.RegularExpressions.Match>();
        try
        {
            for (var m = regex.Match(input); m.Success; m = m.NextMatch())
            {
                _ct.ThrowIfCancellationRequested();
                matches.Add(m);
            }
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException ex)
        {
            throw RegexMatchTimedOut(ex);
        }

        // Count total substrings: non-matching gaps + matching + possible trailing non-matching
        int totalSubstrings = 0;
        {
            int idx = 0;
            foreach (var m in matches)
            {
                if (m.Index > idx) totalSubstrings++; // non-matching before
                totalSubstrings++; // matching
                idx = m.Index + m.Length;
            }
            if (idx < input.Length) totalSubstrings++; // trailing non-matching
        }

        var lastIndex = 0;
        var position = 0;

        foreach (var match in matches)
        {
            // Non-matching substring before this match
            if (match.Index > lastIndex && instruction.NonMatchingSubstring != null)
            {
                position++;
                var nonMatching = input[lastIndex..match.Index];
                PushContextItem(nonMatching, position, totalSubstrings);
                PushCurrentItem(nonMatching);
                try
                {
                    await instruction.NonMatchingSubstring.ExecuteAsync(this).ConfigureAwait(false);
                }
                finally
                {
                    PopCurrentItem();
                    PopContextItem();
                }
            }
            else if (match.Index > lastIndex)
            {
                position++; // count the non-matching substring even if no handler
            }

            // Matching substring
            position++;
            if (instruction.MatchingSubstring != null)
            {
                PushContextItem(match.Value, position, totalSubstrings);
                PushCurrentItem(match.Value);
                PushScope();
                // Set regex-group() function context — store the Match for the regex-group() function
                SetVariable(new QName(NamespaceId.None, "regex-groups"), match);
                for (var i = 0; i < match.Groups.Count; i++)
                {
                    SetVariable(new QName(NamespaceId.None, $"regex-group-{i}"), match.Groups[i].Value);
                }

                try
                {
                    await instruction.MatchingSubstring.ExecuteAsync(this).ConfigureAwait(false);
                }
                finally
                {
                    PopScope();
                    PopCurrentItem();
                    PopContextItem();
                }
            }

            lastIndex = match.Index + match.Length;
        }

        // Trailing non-matching substring
        if (lastIndex < input.Length && instruction.NonMatchingSubstring != null)
        {
            position++;
            var nonMatching = input[lastIndex..];
            PushContextItem(nonMatching, position, totalSubstrings);
            PushCurrentItem(nonMatching);
            try
            {
                await instruction.NonMatchingSubstring.ExecuteAsync(this).ConfigureAwait(false);
            }
            finally
            {
                PopCurrentItem();
                PopContextItem();
            }
        }
    }


    public override async ValueTask EvaluateInstructionAsync(XsltEvaluate instruction)
    {
        // A resource policy may disable dynamic evaluation (ServerDefault does). That is "dynamically
        // disabled" (XSLT 3.0 §27.6): an xsl:fallback child runs instead, and without one evaluating
        // xsl:evaluate is XTDE3175 (§10.4.1).
        if (DynamicEvaluationDisabled)
        {
            if (instruction.Fallback is { } fallback)
            {
                await fallback.ExecuteAsync(this).ConfigureAwait(false);
                return;
            }
            throw Error("XTDE3175: xsl:evaluate is disabled by the resource policy");
        }

        // xsl:evaluate: dynamically evaluate an XPath expression string
        // The xpath attribute is an XPath expression that produces the string to evaluate
        var xpathResult = await EvaluateAsync(instruction.Xpath).ConfigureAwait(false);
        var xpathStr = StringValueOf(xpathResult);

        var schemaAware = false;
        if (instruction.SchemaAware is { } schemaAwareAvt)
        {
            var schemaAwareValue = (await EvaluateAvtAsync(schemaAwareAvt).ConfigureAwait(false)).Trim();
            schemaAware = schemaAwareValue switch
            {
                "yes" or "true" or "1" => true,
                "no" or "false" or "0" => false,
                _ => throw Error($"XTDE0030: The effective value of the schema-aware attribute ('{schemaAwareValue}') is not a valid xs:boolean value (yes|no|true|false|1|0)"),
            };
        }

        // Determine namespace bindings for the dynamic expression.
        // Per XSLT 3.0 §19.4: namespace-context provides an element whose in-scope namespaces
        // are used for resolving prefixes. Otherwise, the in-scope namespaces of the
        // xsl:evaluate element are used.
        Dictionary<string, string> nsBindings;
        string? xpathDefaultNs = instruction.XpathDefaultNamespace;
        if (instruction.NamespaceContext != null)
        {
            var nsCtxResult = await EvaluateAsync(instruction.NamespaceContext).ConfigureAwait(false);
            // XTTE3170: namespace-context must be a single node
            if (nsCtxResult is object?[] nsArr)
            {
                if (nsArr.Length != 1)
                    throw new XsltException("XTTE3170: The namespace-context attribute of xsl:evaluate must evaluate to a single node", instruction.Location);
                nsCtxResult = nsArr[0];
            }
            if (nsCtxResult is not (Xdm.Nodes.XdmElement or Xdm.Nodes.XdmNode or System.Xml.XmlNode or System.Xml.Linq.XNode))
                throw new XsltException("XTTE3170: The namespace-context attribute of xsl:evaluate must evaluate to a single node", instruction.Location);
            nsBindings = ExtractNamespaceBindings(nsCtxResult);
            // Default namespace from the namespace-context element overrides xpath-default-namespace
            if (nsBindings.TryGetValue("", out var defaultNs) && defaultNs.Length > 0)
                xpathDefaultNs = defaultNs;
            else
                xpathDefaultNs = null; // No default namespace in context element
        }
        else
        {
            nsBindings = instruction.DefaultNamespaceBindings;
        }

        // The expression, parsed and checked, is kept for the next evaluation of the same text by
        // this instruction: a loop evaluating one of a few strings parsed it each time (W3C
        // evaluate-010 evaluates two strings 100,000 times). Only where the namespace bindings are
        // the instruction's own; a namespace-context gives them per evaluation.
        var cacheKey = (instruction, xpathStr, schemaAware, xpathDefaultNs);
        var cacheable = instruction.NamespaceContext == null;
        XQueryExpression parsedExpr;
        if (cacheable && _evaluateExpressions.TryGetValue(cacheKey, out var cachedExpr))
        {
            parsedExpr = cachedExpr;
        }
        else
        {
            try
            {
                // With the namespace bindings for type names: a prefix in a type name is resolved as
                // the expression is parsed (instance of e32:calendar), and it was unbound there.
                var typeBindings = nsBindings;
                var typeDefault = xpathDefaultNs;
                string? schemaTypeNamespace = null;
                parsedExpr = new PhoenixmlDb.XQuery.Parser.XQueryParserFacade { AllowNamespaceAxis = true }.Parse(xpathStr,
                    prefix =>
                    {
                        var uri = prefix.Length == 0 ? typeDefault : typeBindings.TryGetValue(prefix, out var bound) ? bound : null;
                        if (!string.IsNullOrEmpty(uri) && uri != "http://www.w3.org/2001/XMLSchema")
                            schemaTypeNamespace ??= uri;
                        return uri;
                    });
                // schema-aware="no", the default: the types of imported schemas are not in the
                // static context of the target expression (XSLT 3.0 §10.4.1).
                if (schemaTypeNamespace is not null && !schemaAware)
                    throw new XsltException(
                        $"XTDE3160: Dynamic XPath expression is not valid: it names a schema type in '{schemaTypeNamespace}', and xsl:evaluate is not schema-aware",
                        instruction.Location);
            }
            catch (Exception ex)
            {
                // A static error while analysing the xpath string is XTDE3160 (XSLT 3.0 §19.4);
                // XTDE3150 is a different rule (error-3160a).
                throw new XsltException($"XTDE3160: Dynamic XPath expression is not valid: {ex.Message}", instruction.Location);
            }

            // Resolve namespace prefixes in the parsed expression using the determined bindings
            ResolveExpressionNamespacesRuntime(parsedExpr, nsBindings, xpathDefaultNs);

            // XTDE3160 is about the TARGET EXPRESSION: its static context lacks the XSLT-defined
            // functions and the private stylesheet functions (XSLT 3.0 §10.4.1), so naming one is a
            // static error in it. A function item for one of them obtained outside and passed in with
            // xsl:with-param is fine. The check used to fire at invocation, inside the functions
            // themselves, so the passed-in item raised too (W3C system-property-101d..109f).
            var unavailable = new EvaluateUnavailableFunctionFinder(_stylesheet.Functions);
            unavailable.Walk(parsedExpr);
            if (unavailable.Found is { } fn)
                throw new XsltException($"XTDE3160: The function {fn}() is not available within xsl:evaluate", instruction.Location);
            if (cacheable && _evaluateExpressions.Count < MaxCachedEvaluateExpressions)
                _evaluateExpressions[cacheKey] = parsedExpr;
        }

        // Evaluate context-item if specified
        object? contextItem = null;
        if (instruction.ContextItem != null)
        {
            contextItem = await EvaluateAsync(instruction.ContextItem).ConfigureAwait(false);
            // The context item is one item or none. A longer sequence was pushed whole, and the
            // dynamic expression's first axis step then failed on "an item of type Object[]"
            // instead of reporting the type error (error-3210a).
            if (contextItem is object?[] contextItems)
            {
                if (contextItems.Length > 1)
                    throw new XsltException("XTTE3210: The context-item attribute of xsl:evaluate must evaluate to a single item", instruction.Location);
                contextItem = contextItems.Length == 1 ? contextItems[0] : null;
            }
        }

        // Evaluate base-uri AVT if specified
        string? baseUri = null;
        if (instruction.BaseUri != null)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var part in instruction.BaseUri.Parts)
                sb.Append(await part.EvaluateAsync(this).ConfigureAwait(false));
            baseUri = sb.ToString();
        }

        // Bind with-param values as variables in the evaluation scope
        PushScope();
        try
        {
            // Handle xsl:with-param child elements first (lower precedence)
            foreach (var param in instruction.WithParams)
            {
                var value = await EvaluateAsync(param.Select!).ConfigureAwait(false);
                SetVariable(param.Name, value);
            }
            // Handle with-params attribute (map expression) — higher precedence, overwrites children
            if (instruction.WithParamsExpr != null)
            {
                var mapResult = await EvaluateAsync(instruction.WithParamsExpr).ConfigureAwait(false);
                if (mapResult is IDictionary<object, object?> paramMap)
                {
                    foreach (var (key, val) in paramMap)
                    {
                        if (key is PhoenixmlDb.Core.QName qn)
                            SetVariable(qn, val);
                        else
                            throw new XsltException("XTTE3165: The keys in the with-params map must be of type xs:QName", instruction.Location);
                    }
                }
            }

            // Push context item for the dynamic expression.
            // Per XSLT 3.0 §19.4: if context-item is not specified OR evaluates to
            // empty sequence, context is absent (XPDY0002 if accessed).
            if (contextItem != null)
                PushContextItem(contextItem, 1, 1);
            else
                PushContextItem(PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus, 0, 0);

            // Set default collation for the evaluation: explicit attribute > inherited
            var effectiveCollation = instruction.EvaluateDefaultCollation ?? instruction.DefaultCollation;
            if (effectiveCollation != null)
                _defaultCollationStack.Push(effectiveCollation);

            // Push base-uri for static-base-uri() and base-uri() within the evaluation
            if (baseUri != null)
                _staticBaseUriStack.Push(baseUri);

            // Override PrefixNamespaceBindings for the evaluation so functions like
            // system-property() and QName resolution use the correct namespace context
            var savedNsBindings = _evaluateNamespaceBindings;
            _evaluateNamespaceBindings = nsBindings;

            _insideXslEvaluateDepth++;
            try
            {
                var result = await EvaluateAsync(parsedExpr).ConfigureAwait(false);

                // Apply type coercion via 'as' attribute (XSLT 3.0 §19.4)
                // Like xsl:variable 'as': atomize nodes, coerce types, check cardinality
                if (instruction.As != null)
                    result = CoerceEvaluateResult(result, instruction.As, instruction.Location);

                if (result != null)
                {
                    // If sequence accumulator is active (e.g., inside variable with as="function(*)"),
                    // add the result directly to avoid XTDE0450 for function/map items
                    if (_sequenceAccumulator != null)
                    {
                        if (result is object?[] arr)
                            foreach (var item in arr) AppendToSeqAccumulator(item);
                        else
                            AppendToSeqAccumulator(result);
                    }
                    else
                    {
                        // Serialize the result: nodes are deep-copied (like xsl:copy-of),
                        // atomic values are output as text
                        OutputEvaluateResult(result);
                    }
                }
            }
            finally
            {
                _insideXslEvaluateDepth--;
                _evaluateNamespaceBindings = savedNsBindings;
                if (baseUri != null)
                    _staticBaseUriStack.Pop();
                if (effectiveCollation != null)
                    _defaultCollationStack.Pop();
                PopContextItem();
            }
        }
        finally
        {
            PopScope();
        }
    }


    private async ValueTask<string> EvaluateAvtAsync(XsltAttributeValueTemplate avt)
    {
        // Fast paths for the common case: most AVTs are either a single literal
        // (e.g. <foo bar="baz"/>) or a single expression (<foo bar="{$x}"/>).
        // Skipping the StringBuilder removes allocation pressure on large workloads:
        // ProjectToReport hits 24K AVT evals at ~18-20µs each, where most are 1-part.
        var parts = avt.Parts;
        if (parts.Count == 0) return string.Empty;
        if (parts.Count == 1)
            return await parts[0].EvaluateAsync(this).ConfigureAwait(false);

        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            var text = await part.EvaluateAsync(this).ConfigureAwait(false);
            CheckStringLength((long)sb.Length + text.Length, "An attribute value template");
            sb.Append(text);
        }
        return sb.ToString();
    }


    /// <summary>
    /// Evaluates a declaration's contained sequence constructor in TEMPORARY OUTPUT STATE.
    /// </summary>
    /// <remarks>
    /// XSLT 3.0 §24.2 lists the constructs that impose it exactly: "xsl:variable, xsl:param,
    /// xsl:with-param, xsl:function, xsl:key, xsl:sort, xsl:accumulator-rule, and xsl:merge-key
    /// always evaluate the instructions in their contained sequence constructor in temporary
    /// output state". Two of the eight did not — xsl:sort and xsl:key — so an xsl:result-document
    /// inside a sort key or a key's use-expression was not rejected. It ran, wrote a final result
    /// tree per sorted item or per keyed node, and the SECOND one then reported XTDE1490
    /// ("two result trees with the same URI") — a true statement about a situation that should
    /// never have been reached (W3C result-document-1137, -1141).
    ///
    /// Only the CONTAINED SEQUENCE CONSTRUCTOR is covered, not a select attribute: a select
    /// expression writes nothing to the output, so it has no output state to set.
    /// </remarks>
    internal async ValueTask<object?> EvaluateSequenceConstructorInTemporaryOutputStateAsync(
        XsltSequenceConstructor content)
    {
        _temporaryOutputDepth++;
        try
        {
            return await EvaluateSequenceConstructorAsync(content).ConfigureAwait(false);
        }
        finally
        {
            _temporaryOutputDepth--;
        }
    }


    /// <summary>
    /// Evaluates a sequence constructor and returns its result value.
    /// Used for sort key evaluation where the sort key is defined by content.
    /// Captures both typed values (via xsl:sequence / _sequenceAccumulator) and text output.
    /// </summary>
    internal async ValueTask<object?> EvaluateSequenceConstructorAsync(XsltSequenceConstructor content)
    {
        var savedAccumulator = _sequenceAccumulator;
        _sequenceAccumulator = new List<object?>();
        var savedLen = _output.Length;

        await content.ExecuteAsync(this).ConfigureAwait(false);

        var textOutput = _output.ToString(savedLen, _output.Length - savedLen);
        _output.Length = savedLen;
        var accumulatedItems = _sequenceAccumulator;
        _sequenceAccumulator = savedAccumulator;

        // Prefer typed sequence items over text output
        if (accumulatedItems.Count == 1)
            return accumulatedItems[0];
        if (accumulatedItems.Count > 1)
            return accumulatedItems.ToArray();

        return textOutput;
    }


    /// <summary>
    /// Evaluates a with-param value, handling both select and content body.
    /// </summary>
    /// <summary>
    /// Evaluates with-params once, in the scope of the instruction that supplies them, and returns equivalents
    /// that carry the values. apply-templates hands its with-params on — to the built-in template rules (which
    /// pass them unchanged to every level they apply templates to) and to the streamed dispatch — and those used
    /// to evaluate the select/content again from inside their own scopes. With lexical variable scope a
    /// variable of the calling template or function is not visible there (W3C insn/merge merge-096/097/097s:
    /// XPST0008 for a function parameter forwarded through on-no-match="shallow-copy").
    /// </summary>
    private async ValueTask<List<XsltWithParam>> EvaluateWithParamsInCallerScopeAsync(List<XsltWithParam> withParams)
    {
        if (withParams.Count == 0 || withParams.TrueForAll(static p => p.HasRuntimeValue))
            return withParams;
        var evaluated = new List<XsltWithParam>(withParams.Count);
        foreach (var p in withParams)
        {
            evaluated.Add(p.HasRuntimeValue ? p : new XsltWithParam
            {
                Name = p.Name,
                As = p.As,
                Tunnel = p.Tunnel,
                FromRuntimeOptions = p.FromRuntimeOptions,
                ValueFromSelect = p.Select != null,
                RuntimeValue = await EvaluateWithParamAsync(p).ConfigureAwait(false),
                HasRuntimeValue = true,
            });
        }
        return evaluated;
    }

    /// <param name="param">The parameter.</param>
    /// <param name="mayBindSlice">
    /// Whether the value may be a <see cref="PhoenixmlDb.XQuery.Execution.StringSlice"/>: only
    /// where it binds a template parameter without an <c>as</c> type, which stores it as it is
    /// (see <see cref="MayBindSlice"/>). The variable lookups give the string to everything else.
    /// </param>
    private async ValueTask<object?> EvaluateWithParamAsync(XsltWithParam param, bool mayBindSlice = false)
    {
        // A value handed in directly needs no evaluation, and must not be converted on the way
        // through — see XsltWithParam.RuntimeValue. It may however have arrived from another
        // engine wrapped for cross-store transport, in which case it is re-parsed into THIS
        // store first: template-params and tunnel-params reach their declared-type check here,
        // and an unwrapped CrossStoreNodeRef fails it as
        // "requires type Element but got CrossStoreNodeRef".
        // A value from the caller (an initial template or tunnel parameter, also fn:transform's)
        // can hold nodes of another store: the run reads them as its own copies.
        if (param.HasRuntimeValue)
        {
            var unwrapped = XsltTransformEngine.UnwrapCrossStoreValue(param.RuntimeValue, _nodeStore);
            return param.FromRuntimeOptions ? ImportEntryValue(unwrapped) : unwrapped;
        }
        if (param.Select != null)
        {
            _stringSliceRequested = mayBindSlice && param.As is null;
            var selected = await EvaluateAsync(param.Select).ConfigureAwait(false);
            RequireFunctionConversion(selected, param.As, "XTTE0570", $"xsl:with-param ${param.Name.LocalName}");
            // An atomic as= type: the items are converted to the type (XSLT 3.0 §9.3): a node atomized, an
            // untyped value cast, and an xs:integer or xs:anyURI promoted (RequireFunctionConversion above has
            // rejected every other typed value, except for a type derived from xs:integer, which is left to
            // the check), then checked: XTTE0570. The nodes
            // were passed on, so `$p instance of xs:int` was false for a validated element of type xs:int;
            // an untyped value was passed on as it was, and nothing was checked.
            if (param.As is { } atomicType && IsCastableAtomicType(atomicType.ItemType))
            {
                object? converted;
                if (selected is object?[] many)
                {
                    var items = new object?[many.Length];
                    for (var i = 0; i < many.Length; i++)
                        items[i] = ConvertWithParamItem(many[i], atomicType);
                    converted = items;
                }
                else
                {
                    converted = ConvertWithParamItem(selected, atomicType);
                }
                ValidateValueMatchesType(converted, atomicType, "XTTE0570", $"xsl:with-param ${param.Name.LocalName}");
                return converted;
            }
            return selected;
        }
        if (param.Content != null)
        {
            // If the param has a sequence type (as="type *" or as="type +"),
            // use the sequence accumulator to collect individual items
            // A declared node type with one item at most (as="element()", as="node()?") is the
            // sequence the body constructs as well, and not a temporary tree: the receiver got
            // a document node with the element in it, and `$p instance of element()` was false
            // (xslt#358).
            var oneNode = param.As is { Occurrence: Occurrence.ExactlyOne or Occurrence.ZeroOrOne,
                ItemType: ItemType.Element or ItemType.SchemaElement or ItemType.Attribute or ItemType.SchemaAttribute
                    or ItemType.Text or ItemType.Comment or ItemType.ProcessingInstruction or ItemType.Node };
            // An atomic type with one item takes this route too: on the other, an xsl:sequence item
            // was written out as text, and an xs:string could not be told from untyped content.
            var isSequenceType = oneNode || (param.As != null &&
                (param.As.Occurrence == Occurrence.ZeroOrMore || param.As.Occurrence == Occurrence.OneOrMore
                || IsCastableAtomicType(param.As.ItemType)));

            if (isSequenceType)
            {
                var savedAccumulator = _sequenceAccumulator;
                _sequenceAccumulator = new List<object?>();

                var savedScope = new XsltTransformEngine.ScopedOutputBuffer(_output);
                // Shared typed-body context (see EnterTypedBody). DocBook xslTNG reaches this
                // seam via <xsl:with-param name="extra-attributes" as="attribute()*"> bodies.
                var typedBody = EnterTypedBody(param.As);
                _temporaryOutputDepth++;
                var alwaysTextBefore = _alwaysTextInstructionCount;
                var bodyAlwaysTextCount = 0;
                try
                { await ExecuteWithOwnNamespaceScopesAsync(param.Content).ConfigureAwait(false); }
                finally
                {
                    bodyAlwaysTextCount = _alwaysTextInstructionCount - alwaysTextBefore;
                    _temporaryOutputDepth--;
                    ExitTypedBody(typedBody);
                }
                var textContent = savedScope.GetWritten();
                savedScope.Dispose();

                var sequenceItems = new List<object?>();
                foreach (var item in _sequenceAccumulator)
                    if (item != null)
                        sequenceItems.Add(item);

                if (!string.IsNullOrEmpty(textContent) && _nodeStore != null && textContent.Contains('<', StringComparison.Ordinal))
                {
                    try
                    {
                        // Stream-parse rather than allocating a full XmlDocument.
                        var settings = new System.Xml.XmlReaderSettings
                        {
                            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                            IgnoreWhitespace = false,
                            IgnoreComments = false,
                            IgnoreProcessingInstructions = false,
                        };
                        using var stringReader = new System.IO.StringReader($"<_seq_root_>{textContent}</_seq_root_>");
                        using var reader = System.Xml.XmlReader.Create(stringReader, settings);
                        var parsedChildren = new List<object?>();
                        ReadAsBodyChunkChildren(reader, parsedChildren);
                        foreach (var child in parsedChildren)
                        {
                            if (child is XdmNode cn)
                                cn.Parent = null;
                            sequenceItems.Add(child);
                        }
                    }
                    catch (System.Xml.XmlException)
                    {
                        sequenceItems.Add(new ResultTreeFragment(textContent));
                    }
                }
                else if (!string.IsNullOrEmpty(textContent))
                {
                    // Character content of the body is a text node. A declared type that asks
                    // for nodes gets it as one; an atomic type gets the value, cast below.
                    sequenceItems.Add(param.As!.ItemType is ItemType.Text or ItemType.Node
                        ? new Xdm.TextNodeItem(StripXmlMarkup(textContent))
                        : new Xdm.XsUntypedAtomic(StripXmlMarkup(textContent)));
                }

                // xsl:value-of select="''" makes a zero-length text node: for an atomic type, the
                // zero-length xs:untypedAtomic.
                if (sequenceItems.Count == 0 && string.IsNullOrEmpty(textContent) && bodyAlwaysTextCount > 0
                    && param.As != null && IsCastableAtomicType(param.As.ItemType))
                    sequenceItems.Add(new Xdm.XsUntypedAtomic(""));

                _sequenceAccumulator = savedAccumulator;
                // Apply as="ATOMIC*" coercion per item (atomize + cast). The sequence branch
                // previously returned the raw untypedAtomic/string items, so e.g.
                // as="xs:anyURI+" / as="xs:float*" bodies failed `instance of xs:TYPE`
                // (attr/as-1001, as-1101).
                if (param.As != null && IsCastableAtomicType(param.As.ItemType))
                {
                    // Text of the body is untyped and is cast; an item of xsl:sequence keeps its type.
                    RequireFunctionConversion(sequenceItems.ToArray(), param.As, "XTTE0570", $"xsl:with-param ${param.Name.LocalName}");
                    for (var i = 0; i < sequenceItems.Count; i++)
                        if (sequenceItems[i] != null)
                            sequenceItems[i] = CoerceToType(sequenceItems[i], param.As);
                    // Text that cannot be cast was passed on untyped: XTTE0570, as for the select.
                    ValidateValueMatchesType(sequenceItems.ToArray(), param.As, "XTTE0570", $"xsl:with-param ${param.Name.LocalName}");
                }
                if ((oneNode || param.As is { Occurrence: Occurrence.ExactlyOne or Occurrence.ZeroOrOne }) && sequenceItems.Count == 1)
                    return sequenceItems[0];
                return sequenceItems.Count > 0 ? sequenceItems.ToArray() : Array.Empty<object?>();
            }

            // No as=: a temporary tree, built as a parameter's default is (text, elements and
            // text from xsl:text kept in order). The branch below kept either the accumulated
            // items or the markup, so text with elements lost one or the other, and text alone
            // was not a document node.
            if (param.As == null)
                return await EvaluateBodyContentToValueAsync(param.Content).ConfigureAwait(false);

            var savedScope2 = new XsltTransformEngine.ScopedOutputBuffer(_output);
            var savedLogicalStart2 = _outputLogicalStart;
            _outputLogicalStart = _output.Length;
            // Save/restore sequence accumulator to prevent xsl:map/xsl:array
            // inside with-param content from leaking into the outer accumulator
            var savedAccum2 = _sequenceAccumulator;
            _sequenceAccumulator = new List<object?>();
            _temporaryOutputDepth++;
            try
            { await ExecuteWithOwnNamespaceScopesAsync(param.Content).ConfigureAwait(false); }
            finally { _temporaryOutputDepth--; }
            var contentAccum = _sequenceAccumulator;
            _sequenceAccumulator = savedAccum2;
            var result = savedScope2.GetWritten();
            savedScope2.Dispose();
            _outputLogicalStart = savedLogicalStart2;
            // If the content produced typed items (maps, arrays, functions, nodes)
            // via sequence accumulator, use those directly instead of serialized output
            if (contentAccum.Count > 0 && string.IsNullOrEmpty(result))
            {
                object? paramValue = contentAccum.Count == 1 ? contentAccum[0] : contentAccum.ToArray();
                if (param.As != null)
                    paramValue = CoerceToType(paramValue, param.As);
                return paramValue;
            }
            // Wrap as RTF if content contains XML markup so copy-of preserves it
            object? paramValue2 = result.Contains('<', StringComparison.Ordinal) ? new ResultTreeFragment(result) : (object)new Xdm.XsUntypedAtomic(StripXmlMarkup(result));
            // Apply as="" type coercion on the with-param value
            if (param.As != null)
                paramValue2 = CoerceToType(paramValue2, param.As);
            return paramValue2;
        }
        // If 'as' specifies an optional/empty-allowed type, return empty sequence (null);
        // otherwise default to empty string (matches XSLT 1.0/2.0 behavior for untyped params).
        if (param.As != null && param.As.Occurrence is Occurrence.ZeroOrOne or Occurrence.ZeroOrMore)
            return null;
        return "";
    }


    /// <summary>
    /// One item of an xsl:with-param select for an atomic as= type: a node or an untyped value is converted,
    /// and a typed value is promoted, unless the type is derived from xs:integer (the check that follows
    /// tells an xs:integer from an xs:int, as for a global).
    /// </summary>
    private static object? ConvertWithParamItem(object? item, XdmSequenceType atomicType)
        => item is null ? null
            : item is Xdm.Nodes.XdmNode or Xdm.XsUntypedAtomic || atomicType.DerivedIntegerType is null ? CoerceToType(item, atomicType)
            : item;

    /// <summary>
    /// Applies XSLT 3.0 §5.4.1 function conversion rules:
    /// 1. Atomize node values  2. Cast untypedAtomic to target type  3. Numeric promotion
    /// </summary>
    private static object? ApplyFunctionConversionRules(object? value, XdmSequenceType targetType)
    {
        if (value == null) return null;

        // For sequences, apply rules to each item
        if (value is object?[] arr)
        {
            var result = new object?[arr.Length];
            for (int i = 0; i < arr.Length; i++)
                result[i] = ApplyFunctionConversionRulesSingle(arr[i], targetType);
            return result;
        }

        return ApplyFunctionConversionRulesSingle(value, targetType);
    }


    private static object? ApplyFunctionConversionRulesSingle(object? value, XdmSequenceType targetType)
    {
        if (value == null) return null;

        // Only atomize nodes when the target type is an atomic type (not node/item/function types)
        if (!IsNodeType(targetType.ItemType) && targetType.ItemType is not ItemType.Item
            and not ItemType.Map and not ItemType.Array and not ItemType.Function)
        {
            // Step 1: Atomize nodes → produces xs:untypedAtomic (for non-schema-aware processors)
            if (value is Xdm.Nodes.XdmNode or System.Xml.XmlNode or System.Xml.Linq.XNode)
                value = PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AtomizeTyped(value);

            if (value == null) return null;

            // Step 2: Cast xs:untypedAtomic to target type (ONLY untypedAtomic gets implicit casting)
            if (value is Xdm.XsUntypedAtomic)
                return CoerceToType(value, targetType);

            // Step 3: Numeric promotion (xs:integer → xs:double, xs:float → xs:double, etc.)
            if (targetType.ItemType == ItemType.Double && value is int or long or float or decimal)
                return Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
            if (targetType.ItemType == ItemType.Float && value is int or long or decimal)
                return Convert.ToSingle(value, System.Globalization.CultureInfo.InvariantCulture);
            if (targetType.ItemType == ItemType.Decimal && value is int or long)
                return Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture);

            // No implicit casting for other type mismatches (e.g., xs:string → xs:integer)
            return value;
        }

        return value;
    }


    /// <summary>
    /// Checks whether a target type is a strict atomic type where type mismatches
    /// should always be reported as errors (not silently accepted).
    /// </summary>
    /// <summary>
    /// Checks if an element matches a declared element name, handling both simple names
    /// and EQName syntax (Q{uri}local or uri}local after Q{ is stripped).
    /// </summary>
    /// <summary>
    /// Per XSLT 3.0 §2.5.5, an element(QName) test matches when both the element's local name
    /// and (when constrained) its namespace URI agree with the declared name. The earlier
    /// implementation only checked local name, so e.g. element(Q{xhtml}html) accepted an
    /// element named "html" in any namespace — including the null namespace produced by the
    /// xsl:copy copy-namespaces="no" bug fixed in 1.3.5.
    /// </summary>
    private bool MatchesElementName(XdmElement el, string? declaredLocalName, string? declaredNamespace)
    {
        if (declaredLocalName != null)
        {
            // EQName: strip Q{uri}local form to bare local part for comparison
            var localPart = declaredLocalName;
            var closeBrace = declaredLocalName.LastIndexOf('}');
            if (closeBrace >= 0 && closeBrace < declaredLocalName.Length - 1)
                localPart = declaredLocalName[(closeBrace + 1)..];
            if (el.LocalName != localPart)
                return false;
        }
        if (declaredNamespace != null)
        {
            var elNs = _nodeStore?.GetNamespaceUri(el.Namespace) ?? "";
            if (elNs != declaredNamespace)
                return false;
        }
        return true;
    }


    /// <summary>
    /// If the text at <paramref name="pos"/> is the local name <c>script</c> or <c>style</c>
    /// (case-insensitive) followed by a tag-name boundary, returns the canonical lowercase name;
    /// otherwise <c>null</c>.
    /// </summary>
    private static string? MatchRawTextElementName(string s, int pos)
    {
        foreach (var name in new[] { "script", "style" })
        {
            if (pos + name.Length <= s.Length
                && s.AsSpan(pos, name.Length).Equals(name.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                var after = pos + name.Length;
                var boundary = after >= s.Length || s[after] is ' ' or '\t' or '\n' or '\r' or '>' or '/';
                if (boundary)
                    return name;
            }
        }
        return null;
    }

    /// <summary>
    /// The occurrence half of the function conversion rules (XPath 3.1 §3.1.5.2) for a parameter of a
    /// stylesheet function: the number of items of the argument must be one the declared type allows.
    /// The type branches of the binding loop check it only for some atomic types, and a static call
    /// checks it before the call; a dynamic call, a partial application and fn:apply reach the loop
    /// unchecked, so <c>$f(())</c> bound the empty sequence to a parameter as="item()".
    /// </summary>
    /// <remarks>
    /// An argument is null (no items), an object?[] (its non-null items), or one item: an array is a
    /// List&lt;object?&gt; and a map an IDictionary, each one item. A type a schema defines keeps its own
    /// rules (CastToDeclaredSchemaType) and is not counted here.
    /// </remarks>
    private void CheckParameterItemCount(object? value, XdmSequenceType? type, string parameterName, string functionName)
    {
        if (type is null || type.Occurrence == Occurrence.ZeroOrMore || type.SchemaTypeLocalName is not null)
            return;
        var count = value switch
        {
            null => 0,
            object?[] items => items.Count(static item => item is not null),
            _ => 1,
        };
        var allowed = type.Occurrence switch
        {
            Occurrence.ExactlyOne => count == 1,
            Occurrence.ZeroOrOne => count <= 1,
            Occurrence.OneOrMore => count >= 1,
            Occurrence.Zero => count == 0,
            _ => true,
        };
        if (!allowed)
            throw Error($"XPTY0004: Value of parameter ${parameterName} in function {functionName} requires {type} but {count} items were supplied");
    }

    /// <summary>
    /// Calls an XSLT user-defined function (xsl:function) and returns its result.
    /// </summary>
    /// <summary>
    /// Calls a stylesheet function, and then each tail call its body returns, in a loop at the
    /// same depth (xquery#296): tail recursion, direct or mutual, is not limited by
    /// MaxRecursionDepth. Each iteration is a call of its own: its trace event, its frame, its
    /// return-type check.
    /// </summary>
    internal async ValueTask<object?> CallXsltFunctionAsync(XsltFunction func, IReadOnlyList<object?> arguments)
    {
        var result = await CallXsltFunctionOnceAsync(func, arguments).ConfigureAwait(false);
        while (result is PhoenixmlDb.XQuery.Execution.TailCallRequest { Function: XsltUserFunctionAdapter next } tailCall)
            result = await CallXsltFunctionOnceAsync(next.Function, tailCall.Arguments).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<object?> CallXsltFunctionOnceAsync(XsltFunction func, IReadOnlyList<object?> arguments)
    {
        // Trace: function call
        if (_options?.TraceListener != null)
            _options.TraceListener(_templateDepth, "call-function", $"{func.Name.LocalName}#{arguments.Count}");

        // Memoization: cache="yes" asks for it, and new-each-time="no" declares the function
        // deterministic — two calls with identical arguments must return IDENTICAL results, so
        // a node it constructs is the same node each time (XSLT 3.0 §10.3.2). Without this,
        // `f(1) | f(1)` held two nodes where the spec requires one (W3C function-1025/1026).
        FunctionMemoKey? cacheKey = null;
        if (func.Cache || func.NewEachTime == "no")
        {
            cacheKey = new FunctionMemoKey(func, arguments);
            if (_functionCache.TryGetValue(cacheKey, out var cachedResult))
                return cachedResult;
        }

        await EnsureStackAsync().ConfigureAwait(false);
        _recursionDepth++;
        if (_recursionDepth > MaxRecursionDepth)
            throw Error($"XTDE0000: Maximum recursion depth ({MaxRecursionDepth}) exceeded in function '{func.Name.LocalName}'. "
                + "Set XsltTransformOptions.MaxRecursionDepth to allow more.");
        // Probe the physical stack: recursive stylesheet functions overflow the native
        // stack (uncatchable SIGABRT) well before _recursionDepth hits the limit above,
        // because each call burns ~15 async frames. CheckResourceLimits converts that
        // into a catchable error.
        CheckResourceLimits();

        _currentXsltFunctionStack.Push(func);
        // When this function overrides a package component, bind xsl:original to the overridden
        // function for the duration of the body. Registering a per-call adapter (rather than
        // relying on the runtime function stack) means a function ITEM materialized from
        // xsl:original#N or a partial application xsl:original(?, …) captures the correct
        // original even when it is later invoked outside this frame (override-f-017/-018).
        XQueryFunction? savedXslOriginalAdapter = null;
        var swappedXslOriginalAdapter = false;
        if (func.OriginalFunction is { } overriddenFunc)
        {
            savedXslOriginalAdapter = _functionLibrary.Resolve(XslOriginalFunctionName, 0);
            _functionLibrary.Register(new XsltBoundOriginalFunctionAdapter(this, overriddenFunc));
            swappedXslOriginalAdapter = true;
        }
        // static-base-uri() inside the body resolves against the module the function is
        // WRITTEN in, not the principal stylesheet (XPath 3.1 §16.2.4 — it comes from the
        // expression's static context). Templates already push this; functions did not, so a
        // function in an imported module reported the importing stylesheet's URI.
        var pushedFunctionBaseUri = false;
        if (func.BaseUri != null)
        {
            _staticBaseUriStack.Push(XsltTransformEngine.UriString(func.BaseUri)!);
            pushedFunctionBaseUri = true;
        }
        PushScope();
        // Mark this scope as a tunnel barrier — per XSLT spec, tunnel parameters
        // are not propagated through stylesheet function calls
        _scopes.Peek().IsTunnelBarrier = true;
        // Lexical scope: a stylesheet function body sees its parameters and globals, never the caller's locals.
        _scopes.Peek().IsVariableBarrier = true;
        // Per XSLT spec, context item is absent inside stylesheet functions (XPDY0002)
        PushContextItem(PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus, 0, 0);
        // current() must also return absent focus in functions (XTDE1360)
        PushCurrentItem(PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus);
        // Per XSLT 2.0 erratum E19: mode="#current" in functions reverts to unnamed mode
        var savedMode = _currentMode;
        _currentMode = null;
        try
        {
            // Shadow context-specific variables that shouldn't leak into function scope
            // Per XSLT spec, regex-group(), current-group(), etc. return empty inside functions
            SetVariable(new QName(NamespaceId.None, "regex-groups"), null);
            SetVariable(new QName(NamespaceId.None, "current-group"), null);
            SetVariable(new QName(NamespaceId.None, "current-grouping-key"), null);
            SetVariable(new QName(NamespaceId.None, "current-merge-group"), null);
            SetVariable(new QName(NamespaceId.None, "current-merge-key"), null);

            // Bind parameters with function conversion rules (XSLT 3.0 §5.4.1):
            // Atomize node values and coerce to target type when target is atomic.
            // A value the conversion rules cannot convert is XPTY0004 — the code XSLT 3.0
            // gives this; XTTE0790 was its 2.0 spelling, and the 2.0-only corpus case that
            // still expects it is skipped as a 3.0 processor (W3C error-0790a3 vs 0790a2).
            for (var i = 0; i < func.Parameters.Count && i < arguments.Count; i++)
            {
                var param = func.Parameters[i];
                var value = arguments[i];
                // A slice of a string (xquery#296): an xs:string, which needs no conversion.
                if (value is PhoenixmlDb.XQuery.Execution.StringSlice && ParameterTakesSlice(param.As))
                {
                    SetVariable(param.Name, value);
                    continue;
                }
                if (param.As is { SchemaTypeLocalName: not null })
                {
                    // A type a schema defines (as="u1", a union of xs:decimal and xs:double): a
                    // node is atomized and an untyped value cast to that type, the first member
                    // type that accepts it for a union (XSLT 3.0 §5.4.1). It was bound untyped,
                    // so `$x instance of xs:decimal` was false (W3C override-f-031).
                    value = CastToDeclaredSchemaType(ApplyFunctionConversionRules(value, param.As), param.As);
                }
                // xs:anyURI, the five Gregorian types and the binary types had no branch here: an untyped
                // argument was bound as it was, so `$p instance of xs:gYear` was false for '2026'.
                // xs:anyAtomicType: a node is atomized (its untyped value stays untyped); it was bound
                // as a node when the function was called dynamically.
                else if (param.As != null && (IsStrictAtomicType(param.As.ItemType)
                    || param.As.ItemType is ItemType.AnyUri or ItemType.GYear or ItemType.GYearMonth or ItemType.GMonthDay
                        or ItemType.GDay or ItemType.GMonth or ItemType.HexBinary or ItemType.Base64Binary
                        or ItemType.AnyAtomicType))
                {
                    // Apply function conversion rules: atomize nodes, coerce to target type
                    value = ApplyFunctionConversionRules(value, param.As);
                    ValidateValueMatchesType(value, param.As, "XPTY0004",
                        $"Value of parameter ${param.Name.LocalName} in function {func.Name.LocalName}");
                }
                else if (param.As is { ItemType: ItemType.String, LocalTypeName: not null, DerivedIntegerType: null })
                {
                    // A type derived from xs:string (as="xs:NMTOKEN", "xs:ID", ...): a node is
                    // atomized and an untyped value cast to that type. It took the xs:string
                    // branch below and stayed a plain string. A value of xs:string itself is not
                    // cast by the function conversion rules: XPTY0004, as Saxon reports.
                    value = ApplyFunctionConversionRules(value, param.As);
                    // An untyped value the cast to the type rejects was bound as it was.
                    ValidateValueMatchesType(value, param.As, "XPTY0004",
                        $"Value of parameter ${param.Name.LocalName} in function {func.Name.LocalName}");
                    if ((value is object?[] converted ? converted : [value]).Any(item => item is string))
                        throw Error($"XPTY0004: Value of parameter ${param.Name.LocalName} in function {func.Name.LocalName}"
                            + $" is an xs:string, not an xs:{param.As.LocalTypeName}");
                }
                else if (param.As?.ItemType == ItemType.String)
                {
                    // A node is atomized, and an untyped value cast to xs:string; the node was
                    // bound as it was, so `$p instance of xs:string` was false for an attribute.
                    value = ApplyFunctionConversionRules(value, param.As);
                    // xs:string is not in the strict set above, so it got no conversion at all —
                    // and URI promotion is part of the conversion rules: an xs:anyURI argument to
                    // an as="xs:string" parameter must arrive as an xs:string (W3C function-1015).
                    value = value is object?[] items
                        ? Array.ConvertAll(items, item => item is Xdm.XsAnyUri u ? u.Value : item)
                        : value is Xdm.XsAnyUri single ? single.Value : value;
                }
                else if (param.As != null && param.As.ItemType == ItemType.Function
                    && param.As.FunctionParameterTypes != null)
                {
                    // Validate arity and wrap in coercion wrappers (XSLT 3.0 §5.4.11)
                    ValidateFunctionTypeArgument(value, param.As, param.Name.LocalName, func.Name.LocalName);
                    value = WrapInCoercionWrapper(value, param.As);
                }
                CheckParameterItemCount(value, param.As, param.Name.LocalName, func.Name.LocalName);
                SetVariable(param.Name, value);
            }

            // Use sequence accumulator to capture xsl:sequence return values as typed results
            var savedAccumulator = _sequenceAccumulator;
            _sequenceAccumulator = new List<object?>();

            // Save _lastResultWasAtomic — function body's internal text/sequence ops
            // must not leak into the caller's atomic spacing state
            // Also capture any text output (function body is temporary output state)
            var savedOutput = _output.Length;
            // Shared typed-body context (see EnterTypedBody): declares this body's base in
            // _outputLogicalStart, neutralizes the document depth, enables text-as-items for a
            // node()*/text()*/item()* return type, and isolates text/attribute-content depth and
            // the collected-attribute stack. Two of the five capture bugs found while unblocking
            // XSpec were this seam lacking a field the xsl:variable seam already had.
            // An xsl:function with no as= has the default return type item()* (XSLT 3.0 §10.3), so
            // the body still constructs a SEQUENCE and text it produces is a text node. Passing
            // func.As straight through left declaredType null for that case, text-as-items stayed
            // off, and the text fell into the output buffer to be handed back as a string — so
            // f:text($v) returned an atomic where the spec says a text node. An explicitly declared
            // as="item()*" already behaved correctly; only the omitted form did not, which is the
            // whole of the difference.
            //
            // Surfaced by W3C xslt30-test sf-boolean-119 / sf-not-119: boolean() and not() over
            // outermost(//PRICE) ! Q{f}text(string(.)) raise FORG0006 on a sequence of atomics
            // where a sequence of text nodes is required.
            var typedBody = EnterTypedBody(func.As ?? ItemStarSequenceType);
            // Namespace scopes are function-specific: the body's output is extracted as a
            // separate text fragment, so its LREs must emit self-contained declarations.
            var savedNsScopesFunc = new List<Dictionary<string, string>>(_outputNsScopes);
            _outputNsScopes.Clear();
            _collectedAttributesStack.Clear();
            _temporaryOutputDepth++;
            _functionBodyDepth++;
            var savedFunctionBodyAccumulator = _functionBodyAccumulator;
            _functionBodyAccumulator = _sequenceAccumulator;
            var savedFunctionBodyPositions = _functionBodyPositions;
            var savedFunctionBodyOutputBase = _functionBodyOutputBase;
            var functionBodyPositions = new List<int>();
            _functionBodyPositions = functionBodyPositions;
            _functionBodyOutputBase = savedOutput;
            PhoenixmlDb.XQuery.Execution.TailCallRequest? tailCall;
            _pendingFunctionTailCall = null;
            try
            { await func.Body.ExecuteAsync(this).ConfigureAwait(false); }
#pragma warning disable CA2200 // Dropping the trace is the point: see ShedsStackTrace.
            catch (Exception ex) when (ShedsStackTrace(ex))
            {
                throw ex;
            }
#pragma warning restore CA2200
            finally
            {
                tailCall = _pendingFunctionTailCall;
                _pendingFunctionTailCall = null;
                _functionBodyAccumulator = savedFunctionBodyAccumulator;
                _functionBodyPositions = savedFunctionBodyPositions;
                _functionBodyOutputBase = savedFunctionBodyOutputBase;
                _functionBodyDepth--;
                _temporaryOutputDepth--;
                // Restore namespace scopes
                _outputNsScopes.Clear();
                foreach (var scope in savedNsScopesFunc.AsEnumerable().Reverse())
                    _outputNsScopes.Push(scope);
                // Restore serialization state (document depth, element depth, text collection,
                // buffer base, collected attributes) — all owned by the shared typed-body scope.
                ExitTypedBody(typedBody);
            }
            var textOutput = _output.ToString(savedOutput, _output.Length - savedOutput);
            _output.Length = savedOutput;

            var accumulatedItems = _sequenceAccumulator;
            _sequenceAccumulator = savedAccumulator;
            // Where each item of the body went in its output; not when some item was added
            // without a position (then the items go after the markup, as before #645).
            var itemPositions = functionBodyPositions.Count == accumulatedItems.Count ? functionBodyPositions : null;

            // The body ended in a tail call (SequenceAsync). With nothing else output, the call is
            // this function's result: the caller's loop runs it next, with the callee's return type
            // the same as this one's. Otherwise it is made here and its result appended.
            if (tailCall is not null)
            {
                if (accumulatedItems.Count == 0 && string.IsNullOrEmpty(textOutput))
                    return tailCall;
                var made = await CallXsltFunctionAsync(((XsltUserFunctionAdapter)tailCall.Function).Function, tailCall.Arguments).ConfigureAwait(false);
                if (made is object?[] madeItems)
                    accumulatedItems.AddRange(madeItems);
                else if (made != null)
                    accumulatedItems.Add(made);
            }

            // A declared node-ish return type wants TEXT NODES, so materialize the text the
            // body produced (collected above as TextNodeItem, or written as a bare string)
            // into XdmText. Without this the type check sees a TextNodeItem/String and raises
            // XTTE0780 for a body that legitimately returned text. Mirrors the wrapAsTextNode
            // step the typed xsl:variable and global-variable paths already perform, and is
            // deliberately limited to Text/Node the same way they are — an atomic return type
            // is handled by the CoerceToType calls below, and item() must keep whatever the
            // body actually produced.
            // Only when the accumulator is the SOLE channel. WriteTextItem deliberately writes
            // text to both the accumulator and _output inside a function body so the assembly
            // below can restore source order between text and elements; that assembly
            // recognises the duplicate by its TextNodeItem type, so materializing to XdmText
            // first made it emit the same text twice (xsl:text A + B came back as AB, A, B).
            if (_nodeStore != null && func.As != null
                && func.As.ItemType is ItemType.Text or ItemType.Node
                && string.IsNullOrEmpty(textOutput))
            {
                for (var i = 0; i < accumulatedItems.Count; i++)
                {
                    var value = accumulatedItems[i] switch
                    {
                        Xdm.TextNodeItem tniWrap => tniWrap.Value,
                        string strWrap => strWrap,
                        _ => null,
                    };
                    if (value != null)
                    {
                        accumulatedItems[i] = new Xdm.Nodes.XdmText
                        {
                            Id = _nodeStore.NextId(),
                            Document = DocumentId.None,
                            Parent = NodeId.None,
                            Value = value,
                        };
                    }
                }
            }

            // Determine function return value from accumulated items and/or text output
            object? funcResult;
            if (accumulatedItems.Count == 1 && string.IsNullOrEmpty(textOutput))
            {
                funcResult = accumulatedItems[0];
                // TextNodeItem from TVTs/xsl:text/xsl:value-of: coerce to atomic return type if needed.
                // Includes string/anyURI types — atomization of text nodes always produces a string.
                if (funcResult is Xdm.TextNodeItem tni && func.As != null && IsAtomicReturnType(func.As.ItemType))
                    funcResult = CoerceToType(tni.Value, func.As);
                // An ATOMIC declared return type atomizes the result first (function conversion
                // rules): a node's typed value is taken and then converted, so returning an
                // attribute or element where xs:decimal is declared is legal, not XTTE0780.
                // XSpec's x:xslt-version is exactly this — as="xs:decimal" over
                // `(ancestor-or-self::*[@xslt-version][1]/@xslt-version, 3.0)[1]`, which yields
                // an attribute node whenever the stylesheet declares the version.
                else if (funcResult is XdmNode && func.As != null && IsAtomicReturnType(func.As.ItemType))
                    funcResult = CoerceToType(funcResult, func.As);
                ValidateFunctionReturnType(funcResult, func);
            }
            else if (accumulatedItems.Count > 1 && string.IsNullOrEmpty(textOutput))
            {
                // Coerce TextNodeItems to atomic types if function has atomic return type
                if (func.As != null && IsAtomicReturnType(func.As.ItemType))
                {
                    for (var i = 0; i < accumulatedItems.Count; i++)
                    {
                        if (accumulatedItems[i] is Xdm.TextNodeItem tni2)
                            accumulatedItems[i] = CoerceToType(tni2.Value, func.As);
                    }
                }
                funcResult = accumulatedItems.ToArray();
            }
            else if (string.IsNullOrEmpty(textOutput) && accumulatedItems.Count == 0)
            {
                ValidateFunctionReturnType(null, func);
                funcResult = null;
            }
            else if (!string.IsNullOrEmpty(textOutput)
                && _nodeStore != null
                // Parse text output to XDM nodes when:
                //   (a) the text contains XML markup — a parented subtree to extract, or
                //   (b) the function's declared return is a node type — we need to produce
                //       text nodes, not concatenated strings. Found in Docbook chunk-cleanup
                //       f:chunk-title (as="node()*") whose apply-templates result was plain
                //       text; without (b) the function returned the string and the caller's
                //       `descendant-or-self::text()` axis step blew up with XPTY0020.
                && (textOutput.Contains('<', StringComparison.Ordinal)
                    || (func.As != null
                        && func.As.ItemType is ItemType.Element or ItemType.Node or ItemType.Document
                            or ItemType.Comment or ItemType.ProcessingInstruction or ItemType.Text))
                // item() belongs on this list with the node types, and omitting it made
                // DECLARING the widest type narrower than declaring nothing:
                //
                //   <xsl:function name="f:m">              A<e/>B  ->  3 items, T E T
                //   <xsl:function name="f:m" as="item()*"> A<e/>B  ->  2 items, T T
                //
                // With as="item()*" this branch was skipped, so the markup sitting in the text
                // output was never parsed; the branch below then returned the accumulator's
                // text items and DISCARDED the output buffer the element was in. The element
                // did not error, and did not arrive as a string — it was gone. A body of two
                // elements came back as one text item for the same reason.
                //
                // item() is the widest type in the language, and the type a function gets by
                // default, so it can only ever be the one declaration that loses nothing.
                && (func.As == null
                    || func.As.ItemType is ItemType.Element or ItemType.Node or ItemType.Document
                        or ItemType.Comment or ItemType.ProcessingInstruction or ItemType.Text
                        or ItemType.Item))
            {
                // Parse text output to XDM nodes. This handles:
                // - Functions with node return type (as="node()") — so instance-of checks work
                // - Functions with no as attribute (XSLT 3.0 §10.3: result used directly)
                funcResult = MarkupAndItemsToValue(textOutput, accumulatedItems, itemPositions);
                funcResult ??= textOutput.Contains('<', StringComparison.Ordinal) ? new ResultTreeFragment(textOutput) : StripXmlMarkup(textOutput);
            }
            else if (accumulatedItems.Count > 0 && !string.IsNullOrEmpty(textOutput))
            {
                // Combine accumulated items with text output — return the accumulated items
                // (text is typically from LREs inside the function)
                // Coerce TextNodeItems to atomic types if function has atomic return type
                if (func.As != null && IsAtomicReturnType(func.As.ItemType))
                {
                    for (var i = 0; i < accumulatedItems.Count; i++)
                    {
                        if (accumulatedItems[i] is Xdm.TextNodeItem tni)
                            accumulatedItems[i] = CoerceToType(tni.Value, func.As);
                    }
                }
                funcResult = accumulatedItems.Count == 1 ? accumulatedItems[0] : accumulatedItems.ToArray();
            }
            else if (string.IsNullOrEmpty(textOutput))
            {
                ValidateFunctionReturnType(null, func);
                funcResult = null;
            }
            else
            {
                // If text output contains XML markup, wrap as ResultTreeFragment so StringValueOf strips it
                funcResult = textOutput.Contains('<', StringComparison.Ordinal) ? new ResultTreeFragment(textOutput) : StripXmlMarkup(textOutput);
            }

            // Any TextNodeItem still in the result is a TEXT NODE the caller will navigate, so
            // make it a real one. It cannot be done earlier: while the body is running, the
            // marker is what tells the assembly above that a text item in the accumulator is
            // the same text already written to the output buffer, and materializing it first
            // made that text come out twice (xsl:text A + B returned AB, A, B). By here the
            // assembly has chosen its channel and the marker has no job left.
            //
            // The block near the top of this method handles a declared Text/Node return type;
            // this catches the rest, which is mostly as="item()*" — and item() is the DEFAULT,
            // so it was the common case that leaked. Left unmaterialized, the value answers
            // `instance of text()` but has no identity, parent or store: any axis step raised
            // XPTY0020 (naming the internal type to the author), and root() and path() came
            // back empty. Atomic return types are excluded — the branches above have already
            // coerced those, and a string there must stay a string.
            if (_nodeStore != null && (func.As == null || !IsAtomicReturnType(func.As.ItemType)))
            {
                if (funcResult is Xdm.TextNodeItem tniSingle
                    && MaterializeTextNodeItem(tniSingle) is { } singleText)
                {
                    funcResult = singleText;
                }
                else if (funcResult is object?[] resultSeq)
                {
                    for (var i = 0; i < resultSeq.Length; i++)
                    {
                        if (resultSeq[i] is Xdm.TextNodeItem tniSeq
                            && MaterializeTextNodeItem(tniSeq) is { } seqText)
                            resultSeq[i] = seqText;
                    }
                }
            }

            // If the function's return type is a typed function type, wrap returned
            // function items in coercion wrappers (XSLT 3.0 §5.4.11)
            if (funcResult != null && func.As != null
                && func.As.ItemType == ItemType.Function
                && func.As.FunctionParameterTypes != null)
            {
                funcResult = WrapInCoercionWrapper(funcResult, func.As);
            }

            // String → atomic coercion at function boundary (Saxon-compatible). When the
            // function body produces a string (typically via `xsl:number` or `xsl:value-of`)
            // and the declared return is a strict atomic type (xs:integer, xs:double, …),
            // attempt to cast it. Per XSLT 3.0 spec the body's text result is treated as
            // untypedAtomic, which casts to the target. Without this, the function-body
            // chain in Docbook fp:number (`as="xs:integer?"` whose body is
            // `<xsl:apply-templates select="$node" mode="mp:label-number"/>` and the
            // matching templates use `<xsl:number/>`) returns the formatted string and the
            // tightened validator now rejects it as XTTE0780.
            // A declared NODE return type has to materialise a temporary tree, the same way
            // assigning it to a variable already does. Only atomic types were coerced below, so
            // an RTF was handed back raw and a path step straight off the call failed:
            //
            //   <xsl:function name="f:wrap" as="document-node()">
            //     <xsl:variable name="w"><xsl:sequence select="$nodes"/></xsl:variable>
            //     <xsl:sequence select="$w"/>
            //   </xsl:function>
            //   f:wrap($e)/node()   ->  XPTY0020 "context item is not a node (got ResultTreeFragment)"
            //
            // Assigning to a variable first converted it, so this only bit a direct path step or
            // an RTF flowing into an as="item()*" variable. That untyped-variable body IS the
            // spec's implicit-document-node idiom, and XSpec's wrap:wrap-nodes is exactly it —
            // its wrapper document came back with no children, so every x:expect whose @test
            // navigates from the context item saw an empty sequence.
            // A function without as= returns item()* (§10.3): a temporary tree it returns is a
            // document node too, not the tree's text.
            if (func.As == null
                || func.As.ItemType is ItemType.Document or ItemType.Node or ItemType.Item)
            {
                if (funcResult is ResultTreeFragment rtfResult)
                {
                    funcResult = ParseResultTreeFragment(rtfResult) ?? funcResult;
                }
                else if (funcResult is object?[] rtfArr)
                {
                    for (var i = 0; i < rtfArr.Length; i++)
                        if (rtfArr[i] is ResultTreeFragment itemRtf)
                            rtfArr[i] = ParseResultTreeFragment(itemRtf) ?? rtfArr[i];
                }
            }

            if (func.As != null && IsCastableAtomicType(func.As.ItemType))
            {
                // Atomize + cast the return value to the declared atomic type. Covers a
                // string body (xsl:number/xsl:value-of), a temporary tree / node produced by
                // the sequence constructor (attr/as-0122: RTF → xs:dayTimeDuration, previously
                // XTTE0780), and numeric promotion (attr/as-0152: xs:integer → xs:double).
                if (funcResult is object?[] resultArr)
                {
                    for (var i = 0; i < resultArr.Length; i++)
                        if (resultArr[i] != null)
                            resultArr[i] = CoerceToType(resultArr[i], func.As);
                }
                else if (funcResult != null)
                {
                    funcResult = CoerceToType(funcResult, func.As);
                }
            }

            // XTTE0780 final gate: catch wrong-shape values that slipped past the per-branch
            // funcResult assembly. Several recent bugs (xsl:break atomizing an element to a
            // string, xsl:copy copy-namespaces="no" producing a wrong-namespace element,
            // function body whose text-only output would have returned a string for an
            // `as="node()"` declaration) were only detected downstream as XPTY0020 axis errors
            // because branches that synthesize funcResult from textOutput skipped validation.
            // Validating once here, after every branch converges, surfaces those mismatches
            // at the function boundary instead.
            ValidateFunctionReturnType(funcResult, func);

            if (cacheKey != null)
                _functionCache[cacheKey] = funcResult;
            return funcResult;
        }
        finally
        {
            _currentMode = savedMode;
            PopCurrentItem();
            PopContextItem();
            PopScope();
            if (pushedFunctionBaseUri)
                _staticBaseUriStack.Pop();
            if (swappedXslOriginalAdapter && savedXslOriginalAdapter != null)
                _functionLibrary.Register(savedXslOriginalAdapter);
            _currentXsltFunctionStack.Pop();
            _recursionDepth--;
        }
    }


    private sealed class EvaluateUnavailableFunctionFinder(
        IReadOnlyDictionary<(QName Name, int Arity), XsltFunction> stylesheetFunctions) : XQueryExpressionWalker
    {
        internal string? Found { get; private set; }

        private void Check(QName name, int arity)
        {
            if (XsltEvaluateUnavailable.IsXsltOnlyFunction(name))
            {
                Found ??= name.LocalName;
                return;
            }
            // "All user-defined functions present in the containing package provided their
            // visibility is not hidden or private." A function declared without a visibility
            // attribute is private to its package; xslTNG marks exactly the functions its
            // evaluated expressions call as visibility="public". One taken from a used package is
            // judged by the visibility it has here, after xsl:accept.
            if (stylesheetFunctions.TryGetValue((name, arity), out var func)
                && (func.PackageStylesheet == null
                    ? func.VisibilityAttr is null or "private"
                    : func.Visibility is Ast.Visibility.Private or Ast.Visibility.Hidden))
                Found ??= name.LocalName;
        }

        public override object? VisitFunctionCallExpression(FunctionCallExpression expr)
        {
            Check(expr.Name, expr.Arguments.Count);
            return base.VisitFunctionCallExpression(expr);
        }

        public override object? VisitNamedFunctionRef(NamedFunctionRef expr)
        {
            Check(expr.Name, expr.Arity);
            return base.VisitNamedFunctionRef(expr);
        }
    }
}
