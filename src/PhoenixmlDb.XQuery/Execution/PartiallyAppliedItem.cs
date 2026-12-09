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
/// A partially applied function item. When called, merges placeholder and fixed arguments.
/// </summary>
public sealed class PartiallyAppliedItem : XQueryFunction
{
    private readonly XQueryFunction _targetFunc;
    private readonly object?[] _fixedValues;
    private readonly bool[] _isPlaceholder;
    private readonly int _placeholderCount;
    // This one, or for a partial application of a partial application, the innermost one.
    private readonly PartiallyAppliedItem _innermost;

    public PartiallyAppliedItem(XQueryFunction targetFunc, object?[] fixedValues, bool[] isPlaceholder, int placeholderCount)
    {
        _targetFunc = targetFunc;
        _fixedValues = fixedValues;
        _isPlaceholder = isPlaceholder;
        _placeholderCount = placeholderCount;
        _innermost = targetFunc is PartiallyAppliedItem inner ? inner._innermost : this;
    }

    // Whether the fixed arguments were converted when the item was made; a call then converts only
    // the arguments it supplies.
    private bool _fixedConverted;

    // The conversion of the placeholder arguments of a built-in target (BuiltInArguments.Restricted), kept
    // with the conversion it restricts: made at the first call. One reference write of an immutable pair,
    // checked by reference: two calls at once may each build an equal pair, and one is kept.
    private (BuiltInArguments Source, BuiltInArguments Restricted)? _placeholderConversion;

    /// <summary>
    /// A partial application of <paramref name="targetFunc"/> whose fixed arguments are converted now,
    /// with the function conversion rules of its parameters, or the type error is raised: XQuery 3.1
    /// §3.1.5.1 converts each argument value before the result, a partially applied function, is
    /// made. They were converted at each call, so a fixed argument of the wrong type was an error only
    /// when the function was called, and not at all when it was not.
    /// </summary>
    internal static PartiallyAppliedItem CreateConverted(XQueryFunction targetFunc, object?[] fixedValues, bool[] isPlaceholder, int placeholderCount, QueryExecutionContext context)
    {
        var convert = new bool[isPlaceholder.Length];
        var any = false;
        for (var i = 0; i < convert.Length; i++)
            any |= convert[i] = !isPlaceholder[i];
        if (any)
            ConvertArguments(targetFunc, fixedValues, convert, context);
        return new PartiallyAppliedItem(targetFunc, fixedValues, isPlaceholder, placeholderCount) { _fixedConverted = true };
    }

    /// <summary>
    /// Converts the arguments of <paramref name="args"/> that <paramref name="convert"/> selects for a call
    /// of <paramref name="target"/>, as <see cref="InvokeAsync"/> converts them: a built-in's conversion; for
    /// a partial application of a built-in, that built-in's conversion of the positions the arguments fill
    /// in it; otherwise the declared parameter types.
    /// </summary>
    private static void ConvertArguments(XQueryFunction target, object?[] args, bool[] convert, QueryExecutionContext context)
    {
        if (BuiltInArguments.ForDynamicCall(target, args.Length) is { } builtIn)
        {
            builtIn.Restricted(convert).ConvertForDynamicCall(target, args, context);
        }
        else if (target is PartiallyAppliedItem { ConvertsForBuiltIn: true } inner)
        {
            inner.ConvertForInnermost(args, convert, context);
        }
        else
        {
            var targetParams = target.Parameters;
            for (var i = 0; i < args.Length && i < targetParams.Count; i++)
            {
                if (convert[i] && targetParams[i].Type != null)
                    TypeCastHelper.ValidateDynamicFunctionArg(args[i], targetParams[i].Type, target.Name.LocalName, i);
            }
        }
    }

    /// <summary>
    /// Converts the arguments of a call of this item that <paramref name="convert"/> selects with the
    /// conversion of the innermost target, a built-in, at the positions they fill there. The innermost
    /// call converts them again: by the function conversion rules a converted value is an instance of
    /// the parameter's type, and converting such a value changes nothing (an atomic value stays atomic,
    /// a promoted xs:double stays an xs:double, an xs:untypedAtomic value is already cast).
    /// </summary>
    private void ConvertForInnermost(object?[] args, bool[] convert, QueryExecutionContext context)
    {
        var innermostArgs = new object?[_innermost._fixedValues.Length];
        var innermostConvert = new bool[innermostArgs.Length];
        var positions = new int[args.Length];
        for (var k = 0; k < args.Length; k++)
        {
            if (!convert[k])
                continue;
            positions[k] = PositionInInnermost(k);
            innermostArgs[positions[k]] = args[k];
            innermostConvert[positions[k]] = true;
        }
        var target = _innermost._targetFunc;
        BuiltInArguments.ForDynamicCall(target, innermostArgs.Length)!.Restricted(innermostConvert)
            .ConvertForDynamicCall(target, innermostArgs, context);
        for (var k = 0; k < args.Length; k++)
        {
            if (convert[k])
                args[k] = innermostArgs[positions[k]];
        }
    }

    // The position in the innermost target's arguments that argument k of a call of this item fills.
    private int PositionInInnermost(int k)
    {
        var position = 0;
        for (var seen = -1; position < _isPlaceholder.Length; position++)
        {
            if (_isPlaceholder[position] && ++seen == k)
                break;
        }
        return ReferenceEquals(_innermost, this) ? position : ((PartiallyAppliedItem)_targetFunc).PositionInInnermost(position);
    }

    /// <summary>
    /// Whether the innermost target is a built-in, or a function under a built-in's name and arity:
    /// a call then converts all its arguments, so its caller does not check them first. Found at
    /// each call. A placeholder of a declared function is resolved only in the call.
    /// </summary>
    internal bool ConvertsForBuiltIn
        => _innermost._targetFunc is not Analysis.DeclaredFunctionPlaceholder
           && BuiltInArguments.ForDynamicCall(_innermost._targetFunc, _innermost._fixedValues.Length) is not null;

    public override QName Name => _targetFunc.Name;
    // XQUF 3.0 §7.10: a partial application of an updating function returns an updating function.
    internal override bool IsUpdating => _targetFunc.IsUpdating;
    public override bool IsAnonymous => true;
    public override XdmSequenceType ReturnType => _targetFunc.ReturnType;
    public override IReadOnlyList<FunctionParameterDef> Parameters
    {
        get
        {
            var result = new List<FunctionParameterDef>();
            var sourceParams = _targetFunc.Parameters;
            for (int i = 0; i < _isPlaceholder.Length; i++)
            {
                if (_isPlaceholder[i])
                {
                    result.Add(i < sourceParams.Count
                        ? sourceParams[i]
                        : new FunctionParameterDef { Name = new QName(default, $"arg{i}"), Type = XdmSequenceType.ZeroOrMoreItems });
                }
            }
            return result;
        }
    }

    public override async ValueTask<object?> InvokeAsync(
        IReadOnlyList<object?> arguments,
        Ast.ExecutionContext context)
    {
        // Merge fixed values and placeholder arguments
        var mergedArgs = new object?[_fixedValues.Length];
        int placeholderIdx = 0;
        for (int i = 0; i < mergedArgs.Length; i++)
        {
            if (_isPlaceholder[i])
            {
                mergedArgs[i] = placeholderIdx < arguments.Count ? arguments[placeholderIdx] : null;
                placeholderIdx++;
            }
            else
            {
                mergedArgs[i] = _fixedValues[i];
            }
        }
        // If the target was a placeholder for a user-declared function (captured at compile/plan time),
        // resolve to the real DeclaredFunction at invoke time.
        var target = _targetFunc;
        if (target.GetType().Name == "DeclaredFunctionPlaceholder" && context is QueryExecutionContext qec)
            target = qec.Functions.Resolve(target.Name, mergedArgs.Length) ?? target;

        // The function conversion rules (XPath 3.1 §3.1.5.2): for a built-in, or a function under a built-in's
        // name and arity, the conversion of a static call of it (BuiltInArguments); otherwise the item types
        // and cardinalities of the declared parameters. A target that is a partial application of a built-in
        // converts them itself.
        // The fixed arguments of an item made by CreateConverted were converted then: only the arguments
        // of this call are converted here.
        var query = context as QueryExecutionContext;
        if (query is not null && BuiltInArguments.ForDynamicCall(target, mergedArgs.Length) is { } builtIn)
        {
            if (!_fixedConverted)
            {
                builtIn.ConvertForDynamicCall(target, mergedArgs, query);
            }
            else
            {
                if (_placeholderConversion is not { } cached || !ReferenceEquals(cached.Source, builtIn))
                    _placeholderConversion = cached = (builtIn, builtIn.Restricted(_isPlaceholder));
                cached.Restricted.ConvertForDynamicCall(target, mergedArgs, query);
            }
        }
        else if (query is null || target is not PartiallyAppliedItem { ConvertsForBuiltIn: true })
        {
            var targetParams = target.Parameters;
            for (int i = 0; i < mergedArgs.Length && i < targetParams.Count; i++)
            {
                if (targetParams[i].Type != null && (!_fixedConverted || _isPlaceholder[i]))
                    TypeCastHelper.ValidateDynamicFunctionArg(mergedArgs[i], targetParams[i].Type, target.Name.LocalName, i);
            }
        }

        return await target.InvokeAsync(mergedArgs, context);
    }
}
