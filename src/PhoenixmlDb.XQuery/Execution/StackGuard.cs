using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// Continues a recursion over a tree on a fresh thread stack when the current one runs low. A
/// method that recurses once per level of a tree (serializing it, comparing it) overflowed the
/// stack on a deeply nested tree, which ends the process: a .NET StackOverflowException cannot
/// be caught. Such a method asks <see cref="HasRoom"/> at its entry and, when there is not, runs
/// the rest of its call through <see cref="OnNewStack{T}"/>, on a thread with a 16 MB stack that
/// the caller waits for. Each hop gives that much more room, so the depth is bounded by memory,
/// not by the first thread's stack (1 MB by default on Windows).
/// <para>
/// Browser WebAssembly and WASI have one thread, and a thread cannot be started there. On them the
/// guards do nothing: each recursion continues on the one stack, as it did before the guards. When
/// the stack ran low there, the guards started a thread, and that threw
/// PlatformNotSupportedException in recursion that had room enough to finish.
/// </para>
/// </summary>
internal static class StackGuard
{
    private const int StackSize = 16 * 1024 * 1024;

    // Test seam, scoped to the calling async flow so parallel tests cannot see each other's:
    // simulates a platform that cannot start a thread.
    internal static readonly AsyncLocal<bool> ForceNoThreads = new();

    /// <summary>Whether a thread can be started to continue a recursion on.</summary>
    internal static bool CanStartThreads
        => !ForceNoThreads.Value && !OperatingSystem.IsBrowser() && !OperatingSystem.IsWasi();

    /// <summary>
    /// Whether a recursion continues on the current stack: where the stack has the room the
    /// runtime asks for to continue safely, and always where no thread can be started.
    /// </summary>
    internal static bool HasRoom() => !CanStartThreads || RuntimeHelpers.TryEnsureSufficientExecutionStack();

    /// <summary>
    /// Runs <paramref name="call"/> on a new thread with a large stack, and returns its result;
    /// where no thread can be started, runs it on the current stack.
    /// </summary>
    internal static T OnNewStack<T>(Func<T> call)
    {
        if (!CanStartThreads)
            return call();
        T result = default!;
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
#pragma warning disable CA1031 // rethrown on the calling thread, as it was
            try { result = call(); }
            catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); }
#pragma warning restore CA1031
        }, StackSize);
        thread.Start();
        thread.Join();
        error?.Throw();
        return result;
    }

    /// <summary>Runs <paramref name="call"/> on a new thread with a large stack.</summary>
    internal static void OnNewStack(Action call)
        => OnNewStack<object?>(() => { call(); return null; });

    /// <summary>
    /// The results of an operand, for an operator to enumerate. A chain of operators (`$a + $b +
    /// ...`, `a/b/c/...`, `$x[1][1]...`) is an operator tree one level deeper per link, and its
    /// asynchronous enumeration takes stack in proportion. Where the stack runs low, an operand
    /// that evaluates synchronously continues on a new stack; any other fails with XPDY0130, which
    /// a caller can catch, instead of overflowing the stack, which ends the process.
    /// </summary>
    internal static IAsyncEnumerable<object?> ExecuteGuarded(this PhysicalOperator op, QueryExecutionContext context)
    {
        if (HasRoom())
            return ++t_operandsSinceShed < ShedEveryOperands
                ? op.ExecuteAsync(context)
                : ShedsTrace(op.ExecuteAsync(context));
        if (OnNewStack(() => PhysicalOperator.CanEvaluateSync(op)))
        {
            QueryExecutionContext.Trace(context, op);
            return ItemsOf(OnNewStack(() => op.EvaluateSync(context)));
        }
        throw TooDeep();
    }

    /// <summary>
    /// For an asynchronous recursion other than an operand's (one level per FLWOR clause, say):
    /// fails with XPDY0130 where the stack runs low.
    /// </summary>
    internal static void EnsureRoom()
    {
        if (!HasRoom())
            throw TooDeep();
    }

    // One operand in this many is enumerated through ShedsTrace. Counted per thread, not per
    // level: a chain's operands are started one after another as it is descended, so one level in
    // about this many sheds, and the other operands of other queries pay nothing.
    private const int ShedEveryOperands = 32;

    [ThreadStatic]
    private static int t_operandsSinceShed;

    /// <summary>
    /// The items of <paramref name="source"/>, with a failure of the query thrown afresh, which
    /// drops its stack trace. Each async frame that a failure leaves copies that trace on the way
    /// out, so a failure deep in a chain of operands (XPDY0130 at the end of a large stack, a
    /// dynamic error, a cancellation) took time that grew with the square of the depth to reach
    /// the caller: minutes on a 64 MB stack. With the trace dropped every few levels, each copy is
    /// short. An error of the query says where it happened without the trace; any other exception
    /// is an engine defect and keeps it.
    /// </summary>
    private static async IAsyncEnumerable<object?> ShedsTrace(IAsyncEnumerable<object?> source)
    {
        t_operandsSinceShed = 0;
        var items = source.GetAsyncEnumerator();
        await using (items.ConfigureAwait(false))
        {
            while (true)
            {
                bool more;
                try
                {
                    more = await items.MoveNextAsync().ConfigureAwait(false);
                }
#pragma warning disable CA2200 // Dropping the trace is the point.
                catch (Exception ex) when (ex is XQueryRuntimeException or Functions.XQueryException or OperationCanceledException)
                {
                    throw ex;
                }
#pragma warning restore CA2200
                if (!more)
                    yield break;
                yield return items.Current;
            }
        }
    }

    private static XQueryRuntimeException TooDeep() => new("XPDY0130",
        "The expression is nested too deeply to evaluate on this thread's stack. " +
        "Run the query on a thread with a larger stack, or nest it less deeply.");

    /// <summary>The synchronous evaluation of an operand, on a new stack where the stack runs low.</summary>
    internal static object? EvaluateSyncGuarded(this PhysicalOperator op, QueryExecutionContext context)
    {
        QueryExecutionContext.Trace(context, op);
        return HasRoom() ? op.EvaluateSync(context) : OnNewStack(() => op.EvaluateSync(context));
    }

    /// <summary>Whether an operand supports synchronous evaluation, on a new stack where the stack runs low.</summary>
    internal static bool SupportsSyncGuarded(this PhysicalOperator op)
        => HasRoom() ? op.SupportsSync : OnNewStack(() => op.SupportsSync);

    private static async IAsyncEnumerable<object?> ItemsOf(object? result)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        if (result is object?[] items)
        {
            foreach (var item in items)
                yield return item;
        }
        else if (result != null)
        {
            yield return result;
        }
    }
}
