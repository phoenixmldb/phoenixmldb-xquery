using System.Numerics;
using System.Text;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xdm.Serialization;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Functions;
using PhoenixmlDb.XQuery.Optimizer;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// Function call operator.
/// </summary>
public sealed class FunctionCallOperator : PhysicalOperator
{
    public XQueryFunction? Function { get; init; }
    public required QName FunctionName { get; init; }
    public required IReadOnlyList<PhysicalOperator> ArgumentOperators { get; init; }

    /// <summary>
    /// The last resolution, for the library it came from. A plan can outlive the run whose library it
    /// was resolved in (a host keeps compiled expressions for later runs), and that library, and a
    /// function registered in it, can hold the whole run. So the library is held weakly, and so is a
    /// function that came from it (the library holds it strongly while it lives); a function that did
    /// not (this call's own, or a schema type's constructor, which refer to no run) is held strongly.
    /// A resolution whose library is gone is never used again: another library is another resolution.
    /// Parameters: the parameter list the arguments are converted with; for a function registered under
    /// the name and arity of a built-in, the built-in's (<see cref="FunctionLibrary.BuiltInOf"/>).
    /// ItemTypeChecks: the parameter types whose item types the call checks
    /// (<see cref="CheckArgumentItemTypes"/>), or null for none. A call keeps this object, not a copy of
    /// its fields, across its awaits.
    /// </summary>
    private sealed class CachedCall
    {
        private readonly WeakReference<FunctionLibrary> _library;
        private readonly int _libraryVersion;
        private readonly WeakReference<XQueryFunction>? _libraryFunction;
        private readonly XQueryFunction? _ownFunction;

        internal CachedCall(FunctionLibrary library, XQueryFunction? function, bool fromLibrary,
            IReadOnlyList<FunctionParameterDef>? parameters, Ast.XdmSequenceType?[]? itemTypeChecks)
        {
            _library = new WeakReference<FunctionLibrary>(library);
            _libraryVersion = library.Version;
            if (fromLibrary && function is not null)
                _libraryFunction = new WeakReference<XQueryFunction>(function);
            else
                _ownFunction = function;
            Parameters = parameters;
            ItemTypeChecks = itemTypeChecks;
        }

        internal IReadOnlyList<FunctionParameterDef>? Parameters { get; }

        internal Ast.XdmSequenceType?[]? ItemTypeChecks { get; }

        /// <summary>The function, when this was resolved in <paramref name="library"/> as it stands.</summary>
        internal bool TryGet(FunctionLibrary library, out XQueryFunction? function)
        {
            function = _ownFunction;
            if (!_library.TryGetTarget(out var cached) || !ReferenceEquals(cached, library) || _libraryVersion != library.Version)
                return false;
            return _libraryFunction is null || _libraryFunction.TryGetTarget(out function);
        }
    }

    // Replaced as a whole and never mutated, so a plan shared between threads always reads a consistent record.
    private CachedCall? _resolved;

    public override async IAsyncEnumerable<object?> ExecuteAsync(QueryExecutionContext context)
    {
        QueryExecutionContext.Trace(context, this);
        // Phase B source-location wiring: install this call site's location for the
        // duration of the dispatch so any XQueryException raised by the function
        // implementation inherits accurate (module, line, col) info via context.Error().
        using var _locScope = context.PushLocation(Location);

        // Resolve function: prefer runtime-registered functions (e.g. user-declared)
        // over the statically-resolved reference (which may be a placeholder).
        // The resolution and the function's parameter list are kept until the library changes. Resolving allocated a
        // lookup key on every call, and most built-ins declare Parameters as `=> [...]`, which builds a new list on
        // every read; the XSLT engine evaluates the same call sites hundreds of thousands of times per transformation.
        var resolved = Resolve(context, out var function);

        if (function == null)
        {
            // XSLT 1.0 behaviour (backwards-compatible mode): calling an EXTENSION function that
            // has no implementation is the dynamic error XTDE1425, raised only if the call is
            // evaluated. A function in a standard namespace is still XPST0017 (W3C error-1425a).
            ThrowUnresolved(context);
            yield break;
        }

        // A string held as a slice (xquery#287) is measured, tested and cut without being copied.
        if (StringSliceEvaluation.TryEvaluateCall(this, function, context, out var onSlice))
        {
            yield return onSlice;
            yield break;
        }

        // Streaming optimization for aggregate functions that don't need full materialization.
        // fn:count streams through the argument counting items without storing them.
        // fn:exists/fn:empty only need to check if the first item exists.
        if (function is CountFunction && ArgumentOperators.Count == 1)
        {
            // The count of a range, or of a subsequence of one, is computed from its bounds:
            // count(subsequence(1 to 3000000000, 2147483648)) generated three billion integers.
            if (await RangeSliceAsync(ArgumentOperators[0], context).ConfigureAwait(false) is var (sliceFirst, sliceLast))
            {
                var n = BigInteger.Max(BigInteger.Zero, sliceLast - sliceFirst + 1);
                yield return n <= long.MaxValue ? (object)(long)n : n;
                yield break;
            }
            long itemCount = 0;
            await foreach (var item in ArgumentOperators[0].ExecuteGuarded(context))
            {
                itemCount++;
                context.CancellationToken.ThrowIfCancellationRequested();
            }
            yield return itemCount;
            yield break;
        }
        if (function is ExistsFunction && ArgumentOperators.Count == 1)
        {
            var hasAny = false;
            await foreach (var item in ArgumentOperators[0].ExecuteGuarded(context))
            {
                hasAny = true;
                break;
            }
            yield return hasAny;
            yield break;
        }
        if (function is EmptyFunction && ArgumentOperators.Count == 1)
        {
            var hasAny = false;
            await foreach (var item in ArgumentOperators[0].ExecuteGuarded(context))
            {
                hasAny = true;
                break;
            }
            yield return !hasAny;
            yield break;
        }

        // A subsequence of a range yields its slice without generating the integers before it.
        if (function is SubsequenceFunction or Subsequence3Function
            && await RangeSliceAsync(this, context).ConfigureAwait(false) is var (first, last))
        {
            for (var i = first; i <= last; i++)
            {
                if ((i - first) % 1024 == 0)
                    context.CancellationToken.ThrowIfCancellationRequested();
                yield return i >= long.MinValue && i <= long.MaxValue ? (object)(long)i : i;
            }
            yield break;
        }

        // Evaluate arguments
        var args = new object?[ArgumentOperators.Count];
        for (var ai = 0; ai < ArgumentOperators.Count; ai++)
        {
            if (StringSliceEvaluation.TryEvaluateArgument(this, function, ai, context) is { } sliceArg)
            {
                args[ai] = sliceArg;
                continue;
            }
            object? singleItem = null;
            List<object?>? multiItems = null;
            var count = 0;
            await foreach (var item in ArgumentOperators[ai].ExecuteGuarded(context))
            {
                count++;
                if (count == 1)
                {
                    singleItem = item;
                }
                else
                {
                    if (count == 2)
                    {
                        multiItems = [singleItem, item];
                    }
                    else
                    {
                        multiItems!.Add(item);
                    }
                }
                // Guard against unbounded materialization
                if (count % 65536 == 0)
                    context.CheckMaterializationLimit(count);
            }
            args[ai] = count switch
            {
                0 => null,
                1 => singleItem,
                _ => multiItems!.ToArray()
            };
        }

        // From the record, not locals: each local used after an await is a field of this method's state machine.
        ConvertArguments(function, resolved.Parameters, resolved.ItemTypeChecks, args, context, staticCall: true);

        if (TailCall(function, args) is { } tailCall)
        {
            yield return tailCall;
            yield break;
        }

        // Invoke function
        var result = await function.InvokeAsync(args, context);

        // XDM arrays (List<object?>) and maps (Dictionary) are items, not sequences — yield as-is
        if (result is IDictionary<object, object?> || result is List<object?>)
        {
            yield return result;
        }
        else if (result is IEnumerable<object?> seq)
        {
            foreach (var item in seq)
                yield return item;
        }
        else if (result != null)
        {
            yield return result;
        }
    }

    /// <summary>
    /// Set on a call in tail position of a declared function's body (<see cref="TailCalls.Mark"/>):
    /// that function's return type key. A call to a declared function of the same return type is
    /// then returned as a <see cref="TailCallRequest"/> instead of made.
    /// </summary>
    internal string? TailCallerReturnType { get; set; }

    private TailCallRequest? TailCall(XQueryFunction function, object?[] args)
        => TailCallerReturnType is { } key && function is ITailCallTarget target && target.TailCallKey == key
            ? new TailCallRequest(function, args)
            : null;

    /// <summary>The function this call resolves to in <paramref name="context"/>, or null.</summary>
    internal XQueryFunction? ResolvedFunction(QueryExecutionContext context)
    {
        Resolve(context, out var function);
        return function;
    }

    /// <summary>
    /// The resolution for <paramref name="context"/>'s library, and its function. A call keeps the
    /// returned object across its awaits: one reference, as before the resolution was held weakly.
    /// </summary>
    private CachedCall Resolve(QueryExecutionContext context, out XQueryFunction? function)
    {
        var library = context.Functions;
        if (_resolved is { } cached && cached.TryGet(library, out function))
            return cached;
        // A simple type of an imported schema has a constructor function of its name. The
        // static analysis registers them for a query; an expression that never went through
        // it (an XPath in a stylesheet) finds the constructor here.
        var fromLibrary = library.Resolve(FunctionName, ArgumentOperators.Count);
        var resolvedFunction = fromLibrary ?? Function
            ?? Functions.SchemaTypeConstructorFunction.TryCreate(FunctionName, ArgumentOperators.Count, context);
        // A built-in, or a function registered under a built-in's name and arity, takes the built-in's
        // arguments (the same conversion as a dynamic call of it: BuiltInArguments).
        var builtIn = BuiltInArguments.For(resolvedFunction, ArgumentOperators.Count);
        var parameters = builtIn?.Parameters ?? resolvedFunction?.Parameters;
        var resolution = new CachedCall(library, resolvedFunction, fromLibrary is not null, parameters, builtIn?.ItemTypeChecks);
        _resolved = resolution;
        function = resolvedFunction;
        return resolution;
    }

    /// <summary>
    /// The function conversion rules applied to collected arguments: XPath 1.0 backwards-compatible
    /// conversions, or the cardinality check. Shared by the async and synchronous paths. Only a
    /// static call (<paramref name="staticCall"/>) has the 1.0 conversions: not a dynamic call, a
    /// partial application or a call that a higher-order function makes (XPath 3.1 §3.1.5.2).
    /// </summary>
    internal static void ConvertArguments(XQueryFunction function, IReadOnlyList<FunctionParameterDef>? parameters, Ast.XdmSequenceType?[]? itemTypeChecks, object?[] args, QueryExecutionContext context, bool staticCall)
    {
        CheckUpdatingAssertions(function, parameters, args);
        // XPath 1.0 backwards-compatible mode: the function conversion rules of XPath 2.0 §3.1.5.
        // For a single-item parameter only the FIRST item is passed. A string parameter then
        // receives fn:string() of it, and a numeric parameter fn:number() of it, so an empty
        // argument becomes "" or NaN and round('20.7') is 21.
        if (staticCall && context.BackwardsCompatible && parameters is { Count: > 0 })
        {
            for (var bi = 0; bi < args.Length && bi < parameters.Count; bi++)
            {
                var paramType = parameters[bi].Type;
                if (paramType?.Occurrence is not (Ast.Occurrence.ExactlyOne or Ast.Occurrence.ZeroOrOne))
                    continue;
                if (args[bi] is object?[] arr)
                    args[bi] = arr.Length > 0 ? arr[0] : null;
                if (IsBackwardsCompatibleNumericParameter(function, bi, paramType.ItemType))
                    args[bi] = Completed(s_number.InvokeAsync([args[bi]], context));
                else if (paramType.ItemType is Ast.ItemType.String)
                    args[bi] = Completed(s_string.InvokeAsync([args[bi]], context));
            }
        }
        else
        {
            var functionItems = AtomizeAtomicArguments(parameters, args, context);
            CheckArgumentCardinality(function, parameters, args, context);
            CheckStringArguments(function, parameters, args);
            if (itemTypeChecks is not null)
                CheckArgumentItemTypes(function, parameters!, itemTypeChecks, args, context, functionItems);
        }
    }

    /// <summary>
    /// The item-type half of the function conversion rules (XQuery 3.1 §3.1.5.2) for a static call of a
    /// built-in: each argument must match its parameter's declared item type, after atomization and
    /// the cardinality check, or the call is XPTY0004. This is the check a dynamic call of the same
    /// function makes (<see cref="TypeCastHelper.ValidateDynamicFunctionArg"/>). A static call checked
    /// only cardinality and xs:string items, and each built-in checked the rest itself or not at all:
    /// <c>name('x')</c> gave "", <c>array:size('x')</c> 0, <c>substring('abc', 'x')</c> "", and an
    /// integer parameter given 'x' a .NET FormatException.
    /// </summary>
    /// <remarks>
    /// Built-ins only: the functions of <see cref="FunctionLibrary.Standard"/>, and a function a host or
    /// the XSLT engine registers under the name and arity of one (<see cref="FunctionLibrary.BuiltInOf"/>),
    /// with the built-in's parameter types. A function the query or the stylesheet declares converts its
    /// arguments itself, with its own messages. For an atomic
    /// parameter, an array, a map or a function item in the argument is atomized first, as the rules
    /// say (XQuery 3.1 §2.4.2): an array is its members atomized (<c>abs([1])</c> is 1), a map or a
    /// function is FOTY0013 (<c>string-length(string-length#1)</c>, QT3 fn-string-length-21).
    /// <c>functionItems</c>: bit i (for i &lt; 64) is set when the argument of atomic parameter i holds an
    /// array, a map or a function item (<see cref="AtomizeAtomicArguments"/> found them in its pass over the
    /// items).
    /// </remarks>
    private static void CheckArgumentItemTypes(XQueryFunction function, IReadOnlyList<FunctionParameterDef> parameters, Ast.XdmSequenceType?[] itemTypeChecks, object?[] args, QueryExecutionContext context, ulong functionItems)
    {
        for (var i = 0; i < args.Length && i < itemTypeChecks.Length; i++)
        {
            if (itemTypeChecks[i] is not { } type)
                continue;
            // The common shapes, which the full check accepts: no value (the cardinality was checked), a
            // string for a string parameter (CheckStringArguments saw it), an untyped value for an atomic one.
            var arg = args[i];
            if (arg is null
                || (type.ItemType == Ast.ItemType.String && arg is string or StringSlice)
                || (arg is Xdm.XsUntypedAtomic && IsAtomicParameterType(type.ItemType)))
                continue;
            if (IsAtomicParameterType(type.ItemType)
                && (i < 64 ? (functionItems & (1UL << i)) != 0 : HoldsFunctionItem(args[i])))
            {
                args[i] = AtomizeFunctionItems(args[i], context);
                // The cardinality was checked on the array; its members may be more than one.
                if (type.Occurrence is Ast.Occurrence.ExactlyOne or Ast.Occurrence.ZeroOrOne && args[i] is object?[] { Length: > 1 } many)
                    throw context.Error("XPTY0004",
                        $"A sequence of {many.Length} items is not allowed as argument {i + 1} (${parameters[i].Name.LocalName}) of {function.Name.LocalName}(), which expects {type}");
            }
            // xs:anyAtomicType takes every atomic value, and with its nodes, arrays, maps and function items
            // atomized the argument holds only those (ValidateDynamicFunctionArg accepts it without a look).
            // fn:sum, fn:avg, fn:min and fn:max do this conversion in their own loop (BuiltInArguments); the
            // tests BuiltinNameArgumentCheckTests.Sum_avg_min_and_max_convert_their_argument_as_the_conversion_does
            // keep the two routes equal.
            if (type.ItemType == Ast.ItemType.AnyAtomicType)
                continue;
            // Numeric promotion (XPath 3.1 §3.1.5.2) also takes a value of a type derived from
            // xs:integer, such as xs:short. The built-in converts the value itself.
            if (type.ItemType == Ast.ItemType.Double && args[i] is Xdm.XsTypedInteger)
                continue;
            TypeCastHelper.ValidateDynamicFunctionArg(args[i], type, function.Name.LocalName, i);
        }
    }

    // Resolved once per call site: a built-in's parameters whose type is not item(). (An xs:anyAtomicType
    // parameter takes any atomic value, but an array in it is atomized and its count checked again.)
    internal static Ast.XdmSequenceType?[]? ItemTypeChecksFor(IReadOnlyList<FunctionParameterDef>? parameters)
    {
        if (parameters is not { Count: > 0 })
            return null;
        var checks = new Ast.XdmSequenceType?[parameters.Count];
        var any = false;
        for (var i = 0; i < checks.Length; i++)
        {
            if (parameters[i].Type is { ItemType: not Ast.ItemType.Item } type)
            {
                checks[i] = type;
                any = true;
            }
        }
        return any ? checks : null;
    }

    private static bool HoldsFunctionItem(object? arg) => arg switch
    {
        List<object?> or IDictionary<object, object?> or XQueryFunction => true,
        object?[] items => Array.Exists(items, static item => item is List<object?> or IDictionary<object, object?> or XQueryFunction),
        _ => false,
    };

    // fn:data's atomization of each item: an array flattened and atomized, FOTY0013 for a map or a function.
    private static object? AtomizeFunctionItems(object? arg, QueryExecutionContext context)
    {
        var atomized = new List<object?>();
        foreach (var item in arg is object?[] items ? items : [arg])
        {
            var value = Functions.DataFunction.Atomize(item, context.NodeProvider, context);
            if (value is object?[] parts)
                atomized.AddRange(parts);
            else if (value is not null)
                atomized.Add(value);
        }
        return atomized.Count switch { 0 => null, 1 => atomized[0], _ => atomized.ToArray() };
    }

    /// <summary>
    /// The function conversion rules atomize an argument whose parameter type is atomic (XPath 3.1
    /// §3.1.5.2), before the cardinality is checked. Each built-in did this itself, and several did
    /// not: escape-html-uri(.) and encode-for-uri(.) on an element raised XPTY0004 (W3C
    /// expression-1601). Only nodes are atomized here; other items reach the function unchanged.
    /// </summary>
    /// <returns>
    /// Bit i (for i &lt; 64): the argument of atomic parameter i holds an array, a map or a function item,
    /// found in the same pass over the items that looks for nodes (<see cref="CheckArgumentItemTypes"/>
    /// atomizes them).
    /// </returns>
    private static ulong AtomizeAtomicArguments(IReadOnlyList<FunctionParameterDef>? parameters, object?[] args, QueryExecutionContext context)
    {
        ulong functionItems = 0;
        if (parameters is not { Count: > 0 })
            return functionItems;
        for (var i = 0; i < args.Length && i < parameters.Count; i++)
        {
            if (parameters[i].Type?.ItemType is not { } itemType || !IsAtomicParameterType(itemType))
                continue;
            var bit = i < 64 ? 1UL << i : 0;
            switch (args[i])
            {
                case XdmNode node:
                    args[i] = context.AtomizeWithNodes(node);
                    break;
                case List<object?> or IDictionary<object, object?> or XQueryFunction:
                    functionItems |= bit;
                    break;
                case object?[] items:
                    var (hasNode, hasFunctionItem) = ScanAtomicArgument(items);
                    if (hasFunctionItem)
                        functionItems |= bit;
                    if (!hasNode)
                        break;
                    var atomized = new List<object?>(items.Length);
                    foreach (var item in items)
                    {
                        var value = item is XdmNode n ? context.AtomizeWithNodes(n) : item;
                        if (value is object?[] parts)
                            atomized.AddRange(parts);
                        else if (value is not null)
                            atomized.Add(value);
                    }
                    args[i] = atomized.Count switch { 0 => null, 1 => atomized[0], _ => atomized.ToArray() };
                    break;
            }
        }
        return functionItems;
    }

    /// <summary>
    /// One pass over the items of an atomic argument: whether it holds a node, and whether it holds an
    /// array, a map or a function item. Every item is tested; the common atomic values are of sealed types,
    /// so each of them costs one type comparison. Optimized at once, not after tiering: it walks every
    /// item of a million-item argument the first time it is called.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static (bool Node, bool FunctionItem) ScanAtomicArgument(object?[] items)
    {
        var node = false;
        var functionItem = false;
        foreach (var item in items)
        {
            if (item is null or long or int or string or double or decimal or bool)
                continue;
            if (item is XdmNode)
                node = true;
            else if (item is List<object?> or IDictionary<object, object?> or XQueryFunction)
                functionItem = true;
            if (node && functionItem)
                break;
        }
        return (node, functionItem);
    }

    /// <summary>
    /// An xs:string parameter accepts a string, a value cast from xs:untypedAtomic, or an xs:anyURI
    /// promoted to xs:string (XPath 3.1 §3.1.5.2); any other atomic value is XPTY0004. Built-ins
    /// took the value's string form instead, so unparsed-text(1) looked for a resource named "1"
    /// (QT3 fn-unparsed-text-008, fn-unparsed-text-lines-008). Only numbers and booleans were
    /// refused at first, so a date still passed: current-date()[normalize-space(.)] gave the
    /// date (QT3 fn-normalize-space-26).
    /// </summary>
    private static void CheckStringArguments(XQueryFunction function, IReadOnlyList<FunctionParameterDef>? parameters, object?[] args)
    {
        if (parameters is not { Count: > 0 })
            return;
        for (var i = 0; i < args.Length && i < parameters.Count; i++)
        {
            if (parameters[i].Type?.ItemType is not Ast.ItemType.String)
                continue;
            if (args[i] is object?[] items)
            {
                foreach (var item in items)
                    RequireStringItem(function, i, item);
            }
            else
            {
                RequireStringItem(function, i, args[i]);
            }
        }
    }

    private static void RequireStringItem(XQueryFunction function, int index, object? item)
    {
        if (item is null or string or StringSlice or Xdm.XsTypedString or Xdm.XsUntypedAtomic or Xdm.XsAnyUri)
            return;
        if (item is not (bool or int or long or float or double or decimal or BigInteger or Xdm.XsTypedInteger
            or Xdm.XsDate or Xdm.XsDateTime or DateTimeOffset or Xdm.XsTime
            or Xdm.XsDuration or Xdm.YearMonthDuration or Xdm.DayTimeDuration or TimeSpan
            or Xdm.XsGYear or Xdm.XsGYearMonth or Xdm.XsGMonth or Xdm.XsGMonthDay or Xdm.XsGDay
            or PhoenixmlDb.Core.QName))
            return;
        throw new XQueryRuntimeException("XPTY0004",
            $"Argument {index + 1} of {function.Name.LocalName}() must be xs:string, got {XdmShape.TypeNameOf(item)}");
    }

    private static bool IsAtomicParameterType(Ast.ItemType type)
        => type is >= Ast.ItemType.AnyAtomicType and <= Ast.ItemType.Base64Binary or Ast.ItemType.Numeric;

    /// <summary>
    /// The value of a ValueTask on the synchronous path. A function that does complete asynchronously
    /// (fn:doc over HTTP) is waited for: the sync path is off where waiting is impossible
    /// (<see cref="PhysicalOperator.SyncEvaluationEnabled"/>), and XSLT transformations run on
    /// their own thread.
    /// </summary>
    /// <summary>
    /// The first and last value <paramref name="op"/> yields when it is a range (a to b), or
    /// fn:subsequence of a range with numeric positions; null for any other operator, which is
    /// then evaluated the ordinary way. An empty result has First greater than Last.
    /// </summary>
    private static async ValueTask<(BigInteger First, BigInteger Last)?> RangeSliceAsync(
        PhysicalOperator op, QueryExecutionContext context)
    {
        if (op is RangeOperator range)
            return await range.EvaluateBoundsAsync(context).ConfigureAwait(false) ?? (BigInteger.One, BigInteger.Zero);
        if (op is not FunctionCallOperator call
            || call.ArgumentOperators.Count is not (2 or 3)
            || call.ArgumentOperators[0] is not RangeOperator source
            || call.ResolvedFunction(context) is not (SubsequenceFunction or Subsequence3Function))
            return null;
        if (await PositionAsync(call.ArgumentOperators[1], context).ConfigureAwait(false) is not { } start)
            return null;
        double? length = null;
        if (call.ArgumentOperators.Count == 3)
        {
            if (await PositionAsync(call.ArgumentOperators[2], context).ConfigureAwait(false) is not { } len)
                return null;
            length = len;
        }
        var empty = (BigInteger.One, BigInteger.Zero);
        if (await source.EvaluateBoundsAsync(context).ConfigureAwait(false) is not var (rangeFirst, rangeLast))
            return empty;
        // The items at positions p with round(start) <= p, and p < round(start) + round(length)
        // when there is a length (F&O 3.1 §14.1.10); fn:round rounds half towards positive
        // infinity. NaN, or -INF + INF, selects none; without a length, -INF selects all.
        var lo = Math.Floor(start + 0.5);
        var hi = length is { } l ? lo + Math.Floor(l + 0.5) : double.PositiveInfinity;
        if (double.IsNaN(lo) || double.IsNaN(hi) || double.IsPositiveInfinity(lo) || double.IsNegativeInfinity(hi))
            return empty;
        var count = rangeLast - rangeFirst + 1;
        var firstPos = lo <= 1 ? BigInteger.One : new BigInteger(lo);
        var lastPos = double.IsPositiveInfinity(hi) ? count : BigInteger.Min(count, new BigInteger(hi) - 1);
        return (rangeFirst + firstPos - 1, rangeFirst + lastPos - 1);
    }

    // One numeric (or untyped) item as xs:double; null for anything else, which the function
    // itself then reports.
    private static async ValueTask<double?> PositionAsync(PhysicalOperator op, QueryExecutionContext context)
    {
        object? value = null;
        var n = 0;
        await foreach (var item in op.ExecuteGuarded(context))
        {
            if (++n > 1) return null;
            value = item;
        }
        if (n == 0) return null;
        value = context.AtomizeWithNodes(value);
        return value switch
        {
            double d => d,
            float f => f,
            decimal m => (double)m,
            long l => l,
            int i => i,
            BigInteger b => (double)b,
            Xdm.XsUntypedAtomic u when double.TryParse(u.Value.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static object? Completed(ValueTask<object?> pending)
        => pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();

    private void ThrowUnresolved(QueryExecutionContext context)
    {
        if (context.BackwardsCompatible
            && FunctionName.Namespace != Functions.FunctionNamespaces.Fn
            && FunctionName.Namespace != Functions.FunctionNamespaces.Xs
            && FunctionName.Namespace != Functions.FunctionNamespaces.Math
            && FunctionName.Namespace != Functions.FunctionNamespaces.Map
            && FunctionName.Namespace != Functions.FunctionNamespaces.Array)
        {
            throw new XQueryRuntimeException("XTDE1425",
                $"No implementation is available for extension function {FunctionName.LocalName}#{ArgumentOperators.Count}");
        }
        throw new XQueryRuntimeException("XPST0017",
            $"Function {FunctionName.LocalName} not found");
    }

    private int _supportsSync; // 0 = not yet computed, 1 = false, 2 = true: one int write, so a reader on another thread sees a whole answer
    internal override bool SupportsSync => _supportsSync switch
    {
        1 => false,
        2 => true,
        _ => Memo(ref _supportsSync, ArgumentOperators.All(a => a.SupportsSyncGuarded())),
    };

    internal override object? EvaluateSync(QueryExecutionContext context)
    {
        using var _locScope = context.PushLocation(Location);
        var resolved = Resolve(context, out var function);
        if (function == null)
        {
            ThrowUnresolved(context);
            return null;
        }
        if (StringSliceEvaluation.TryEvaluateCall(this, function, context, out var onSlice))
            return onSlice;
        if (ArgumentOperators.Count == 1 && function is CountFunction or ExistsFunction or EmptyFunction)
        {
            var arg = ArgumentOperators[0].EvaluateSyncGuarded(context);
            var n = arg switch { null => 0L, object?[] seq => seq.LongLength, _ => 1L };
            return function switch { CountFunction => n, ExistsFunction => n > 0, _ => (object)(n == 0) };
        }
        var args = new object?[ArgumentOperators.Count];
        for (var ai = 0; ai < args.Length; ai++)
        {
            if (StringSliceEvaluation.TryEvaluateArgument(this, function, ai, context) is { } sliceArg)
            {
                args[ai] = sliceArg;
                continue;
            }
            args[ai] = ArgumentOperators[ai].EvaluateSyncGuarded(context);
            if (args[ai] is object?[] { Length: >= 65536 } big)
                context.CheckMaterializationLimit(big.Length);
        }
        ConvertArguments(function, resolved.Parameters, resolved.ItemTypeChecks, args, context, staticCall: true);
        if (TailCall(function, args) is { } tailCall)
            return tailCall;
        return ResultOf(Completed(function.InvokeAsync(args, context)));
    }

    /// <summary>A function's return value as a synchronous result (see ExecuteAsync for the item rules).</summary>
    private static object? ResultOf(object? result)
    {
        if (result is IDictionary<object, object?> || result is List<object?>)
            return result; // XDM arrays and maps are items, not sequences
        if (result is object?[] arr)
            return arr.Length switch { 0 => null, 1 => arr[0], _ => arr };
        if (result is IEnumerable<object?> seq)
        {
            var items = new List<object?>();
            foreach (var item in seq)
                items.Add(item);
            return SyncResultOf(items);
        }
        return result;
    }

    private static readonly Functions.NumberFunction s_number = new();
    private static readonly Functions.StringFunction s_string = new();

    /// <summary>
    /// Whether a backwards-compatible call converts this argument with fn:number(). A declared
    /// numeric type does, and so does the argument of the built-ins whose signature is
    /// xs:numeric? but which declare xs:anyAtomicType? here to accept every numeric type.
    /// </summary>
    private static bool IsBackwardsCompatibleNumericParameter(XQueryFunction function, int index, Ast.ItemType? itemType)
        => itemType is Ast.ItemType.Double or Ast.ItemType.Float or Ast.ItemType.Decimal or Ast.ItemType.Integer
           || (index == 0 && function.Name.Namespace == Functions.FunctionNamespaces.Fn
               && function.Name.LocalName is "round" or "floor" or "ceiling" or "abs" or "round-half-to-even");

    /// <summary>
    /// XQUF 3.0 §2.3.2: a parameter whose type is a function test without an updating function
    /// assertion takes only simple functions. A higher-order function such as fn:for-each called
    /// an updating function it was given, and its updates were applied from a simple expression
    /// (<c>for-each($n, local:del#1)</c> deleted the nodes); that is now XPTY0004. A parameter
    /// declared <c>%updating function(*)</c> takes both kinds.
    /// </summary>
    private static void CheckUpdatingAssertions(XQueryFunction function, IReadOnlyList<FunctionParameterDef>? parameters, object?[] args)
    {
        if (parameters is null)
            return;
        for (var i = 0; i < args.Length && i < parameters.Count; i++)
        {
            if (parameters[i].Type is { ItemType: Ast.ItemType.Function } type)
                TypeCastHelper.RequireUpdatingAssertion(args[i], type,
                    $"Argument {i + 1} (${parameters[i].Name.LocalName}) of {function.Name.LocalName}()");
        }
    }

    /// <summary>
    /// Applies the cardinality half of the function conversion rules to a built-in's arguments.
    /// </summary>
    /// <remarks>
    /// A user-declared function already raised XPTY0004 for <c>local:f(())</c> against
    /// <c>$x as xs:double</c>; a built-in accepted anything, so <c>substring('abc', ())</c>
    /// returned "" and <c>substring('abc', (1, 2))</c> returned "abc". <see cref="Occurrence.Zero"/>
    /// is the enum's default, so a signature that never set its occurrence reads as
    /// empty-sequence(); that is treated as undeclared rather than enforced.
    /// </remarks>
    private static void CheckArgumentCardinality(XQueryFunction function, IReadOnlyList<FunctionParameterDef>? parameters, object?[] args, QueryExecutionContext context)
    {
        if (parameters is not { Count: > 0 })
            return;
        for (var i = 0; i < args.Length && i < parameters.Count; i++)
        {
            var occurrence = parameters[i].Type?.Occurrence;
            var count = args[i] switch { null => 0, object?[] seq => seq.Length, _ => 1 };
            var allowed = occurrence switch
            {
                Ast.Occurrence.ExactlyOne => count == 1,
                Ast.Occurrence.ZeroOrOne => count <= 1,
                Ast.Occurrence.OneOrMore => count >= 1,
                _ => true,
            };
            if (!allowed)
            {
                // context.Error, not a bare exception: it carries the call site's location, which
                // the PushLocation scope above has already set.
                throw context.Error("XPTY0004",
                    $"{(count == 0 ? "An empty sequence" : $"A sequence of {count} items")} is not allowed as argument {i + 1} "
                    + $"(${parameters[i].Name.LocalName}) of {function.Name.LocalName}(), which expects {parameters[i].Type}");
            }
        }
    }
}
