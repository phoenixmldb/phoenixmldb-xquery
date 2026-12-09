using System.Collections.Concurrent;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Functions;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// The function conversion rules (XQuery 3.1 §3.1.5.2) for a call of a built-in, or of a function
/// registered under the name and arity of a built-in (<see cref="FunctionLibrary.BuiltInOf"/>), with
/// the built-in's parameter types: atomization (an array is its members atomized, a map or a
/// function item is FOTY0013), the cardinality, and the item type (XPTY0004). One helper for the
/// static call, the dynamic call and the partial application, so the three cannot differ: a dynamic
/// call checked only the item type, so <c>let $f := string-length#1 return $f(['ab'])</c> was
/// XPTY0004 where the static call gives 2.
/// </summary>
internal sealed class BuiltInArguments
{
    // Built-ins are the functions of FunctionLibrary.Standard, which live as long as the process; one
    // entry for each built-in, arity and form (below) that is called.
    private static readonly ConcurrentDictionary<(XQueryFunction BuiltIn, int Arity, bool OwnLoop), BuiltInArguments> s_cache = new();

    // Built-ins that atomize their first argument (xs:anyAtomicType*) in their own loop over its items, as the
    // conversion does: an array is its members, a node its typed value, a map or a function FOTY0013. A call of
    // the built-in itself leaves that argument to the loop, so the items are walked once (a million-item sum
    // walked them three times); the other arguments are converted. A function registered under one of their
    // names gets the converted argument. These are two routes for one rule: the tests
    // BuiltinNameArgumentCheckTests.Sum_avg_min_and_max_convert_their_argument_as_the_conversion_does keep them
    // equal (the built-in's own loop against the conversion of a wrapper); a change to either route needs a row there.
    private static readonly HashSet<Type> s_atomizeInOwnLoop =
    [
        typeof(SumFunction), typeof(Sum2Function), typeof(AvgFunction),
        typeof(MinFunction), typeof(Min2Function), typeof(MaxFunction), typeof(Max2Function),
    ];

    private BuiltInArguments(IReadOnlyList<FunctionParameterDef> parameters)
    {
        Parameters = parameters;
        ItemTypeChecks = FunctionCallOperator.ItemTypeChecksFor(parameters);
    }

    /// <summary>
    /// The parameter of each argument. For a variadic built-in called with more arguments than it
    /// declares (<c>fn:concat</c>), each further argument has the type of the last parameter.
    /// </summary>
    internal IReadOnlyList<FunctionParameterDef> Parameters { get; }

    /// <summary>The parameter types whose item types are checked, or null for none.</summary>
    internal XdmSequenceType?[]? ItemTypeChecks { get; }

    /// <summary>The conversion of a call of <paramref name="function"/> with <paramref name="arity"/> arguments, or null when it has no built-in's name and arity.</summary>
    internal static BuiltInArguments? For(XQueryFunction? function, int arity)
    {
        if (FunctionLibrary.BuiltInOf(function, arity) is not { } builtIn)
            return null;
        var ownLoop = ReferenceEquals(function, builtIn) && s_atomizeInOwnLoop.Contains(builtIn.GetType());
        return s_cache.GetOrAdd((builtIn, arity, ownLoop), static key => new BuiltInArguments(ParametersFor(key.BuiltIn, key.Arity, key.OwnLoop)));
    }

    /// <summary>
    /// The conversion of a dynamic call of <paramref name="function"/>, or null. A partial
    /// application has the name of its target and fewer arguments, so its name and arity can be
    /// those of another built-in: <c>parse-json('{}', ?)</c> is not <c>parse-json#1</c>. It gets
    /// null, also when function coercion wraps it: its own call converts for its target.
    /// </summary>
    internal static BuiltInArguments? ForDynamicCall(XQueryFunction? function, int arity)
    {
        var inner = function;
        while (inner is InlineFunctionItem.CoercedFunctionItem coerced)
            inner = coerced.Inner;
        return inner is PartiallyAppliedItem ? null : For(function, arity);
    }

    private static IReadOnlyList<FunctionParameterDef> ParametersFor(XQueryFunction builtIn, int arity, bool ownLoop)
    {
        var declared = builtIn.Parameters;
        FunctionParameterDef[] all;
        if (builtIn.IsVariadic && declared.Count > 0 && arity > declared.Count)
        {
            all = new FunctionParameterDef[arity];
            for (var i = 0; i < arity; i++)
                all[i] = declared[Math.Min(i, declared.Count - 1)];
        }
        else
        {
            all = [.. declared];
        }
        // item()* converts nothing: the built-in's loop converts the argument.
        if (ownLoop && all.Length > 0)
            all[0] = new FunctionParameterDef { Name = all[0].Name, Type = XdmSequenceType.ZeroOrMoreItems };
        return all;
    }

    /// <summary>
    /// Converts <paramref name="args"/> in place for a dynamic call or a partial application, as a
    /// static call does but with no XPath 1.0 conversions, or throws the type error. Its errors are
    /// <see cref="XQueryRuntimeException"/>, as a dynamic call's were before it used this
    /// conversion; a static call's cardinality and FOTY0013 errors are the context's
    /// (<see cref="Functions.XQueryException"/>), as they were. A host catches each where it did.
    /// </summary>
    internal void ConvertForDynamicCall(XQueryFunction function, object?[] args, QueryExecutionContext context)
    {
        try
        {
            FunctionCallOperator.ConvertArguments(function, Parameters, ItemTypeChecks, args, context, staticCall: false);
        }
        catch (Functions.XQueryException e)
        {
            throw new XQueryRuntimeException(e.ErrorCode, e.Message, e);
        }
    }

    /// <summary>
    /// This conversion for the arguments at the indexes <paramref name="convert"/> selects only: each
    /// other parameter is item()*, which converts nothing (as for a built-in's own loop). A partial
    /// application converts its fixed arguments when it is made and its other arguments at each call.
    /// </summary>
    internal BuiltInArguments Restricted(bool[] convert)
    {
        var parameters = new FunctionParameterDef[Parameters.Count];
        for (var i = 0; i < parameters.Length; i++)
        {
            parameters[i] = i < convert.Length && convert[i]
                ? Parameters[i]
                : new FunctionParameterDef { Name = Parameters[i].Name, Type = XdmSequenceType.ZeroOrMoreItems };
        }
        return new BuiltInArguments(parameters);
    }
}
