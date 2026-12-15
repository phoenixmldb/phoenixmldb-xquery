using PhoenixmlDb.Core;

namespace PhoenixmlDb.XQuery.Ast;

/// <summary>
/// Base class for XQuery functions.
/// </summary>
public abstract class XQueryFunction
{
    public abstract QName Name { get; }
    public abstract XdmSequenceType ReturnType { get; }
    public abstract IReadOnlyList<FunctionParameterDef> Parameters { get; }

    public abstract ValueTask<object?> InvokeAsync(
        IReadOnlyList<object?> arguments,
        ExecutionContext context);

    public int Arity => Parameters.Count;

    /// <summary>
    /// Whether this function accepts a variable number of arguments (arity is the minimum).
    /// </summary>
    public virtual bool IsVariadic => false;

    /// <summary>
    /// Minimum arity for variadic functions — the fewest arguments a call may supply.
    /// Defaults to <see cref="Arity"/> (the full parameter count), which preserves
    /// resolution for non-variadic functions and for true-variadic functions whose
    /// declared parameters are all required (e.g. fn:concat, min 2). Functions with
    /// optional <em>trailing</em> arguments (e.g. array:slice, fn:slice, fn:highest,
    /// map:build) override this to the count of required leading parameters so calls
    /// resolve across their whole arity range — not just at <see cref="MaxArity"/>.
    /// Occurrence indicators cannot be used to infer this: fn:concat declares its
    /// parameters as <c>item()*</c> yet still requires two arguments.
    /// </summary>
    public virtual int MinArity => Arity;

    /// <summary>
    /// Maximum arity for variadic functions. Defaults to int.MaxValue (unbounded).
    /// Override to set an upper bound (e.g., function-available accepts 1-2 args).
    /// </summary>
    public virtual int MaxArity => IsVariadic ? int.MaxValue : Arity;

    /// <summary>
    /// Error code to raise when this function is called dynamically (via function reference).
    /// Null means dynamic calls are allowed. XSLT context-dependent functions like
    /// current-group(), current-grouping-key(), and current() set this to their error codes.
    /// </summary>
    public virtual string? DynamicCallErrorCode => null;

    /// <summary>
    /// Whether this is an anonymous function (inline function expression / closure).
    /// fn:function-name() returns empty sequence for anonymous functions.
    /// </summary>
    public virtual bool IsAnonymous => false;

    /// <summary>
    /// Whether this is an updating function (XQUF 3.0 §2.3.1): a function or an inline function
    /// declared <c>%updating</c>, <c>fn:put</c>, or a function item made from one of them (a named
    /// reference, a partial application, a coercion). A dynamic call of one is XUDY0038 (§7.11);
    /// <c>invoke updating</c> calls it (§5.5).
    /// </summary>
    internal virtual bool IsUpdating => IsUpdatingCore;

    /// <summary>
    /// Returns the function a function ITEM created from this function should hold: called when a
    /// named function reference (<c>f#1</c>), a partial application (<c>f(?)</c>) or
    /// <c>fn:function-lookup</c> produces an item, with the context of the expression that names it.
    /// </summary>
    /// <remarks>
    /// The default is <c>this</c>. A function whose result depends on the static context of the
    /// expression naming it returns a copy that captured it. XSLT's <c>system-property()</c>
    /// resolves a prefixed argument (<c>'xsl:version'</c>) against the in-scope namespaces
    /// there, so an item created in the stylesheet and invoked inside <c>xsl:evaluate</c> must
    /// still see the stylesheet's prefixes, not the evaluated expression's (W3C
    /// system-property-101d and siblings).
    /// </remarks>
    public virtual XQueryFunction BindCreationContext(ExecutionContext context) => this;

    /// <summary>
    /// The hook a host's function overrides to be an updating function (XQUF 3.0 §2.3.1). The
    /// default is <c>false</c>.
    /// </summary>
    /// <remarks>
    /// A host's function that overrides this to return <c>true</c> adds its updates, when it is
    /// called, to the query's pending update list
    /// (<see cref="Execution.QueryExecutionContext.PendingUpdates"/>). A dynamic call of it is
    /// XUDY0038 unless it is made with <c>invoke updating</c> (§7.11, §5.5). The library's own
    /// updating functions and the function items made from them do not use this hook; read
    /// <see cref="IsUpdatingFunction"/> to ask any function.
    /// </remarks>
    protected virtual bool IsUpdatingCore => false;

    /// <summary>
    /// Whether this is an updating function (XQUF 3.0 §2.3.1): a function or an inline function
    /// declared <c>%updating</c>, <c>fn:put</c>, a host's function whose
    /// <see cref="IsUpdatingCore"/> is <c>true</c>, or a function item made from one of them (a
    /// named reference, a partial application, a coercion). A dynamic call of one is XUDY0038
    /// unless it is made with <c>invoke updating</c>.
    /// </summary>
    public bool IsUpdatingFunction => IsUpdating;
}
