using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using PhoenixmlDb.XQuery.Functions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// A call site of a plan that a host keeps for later runs (an XSLT stylesheet keeps its compiled
/// expressions) resolves its function in each run's library. What it keeps of a resolution must not
/// keep that run's library, or a function registered in it, once the run is over: such a function can
/// hold the whole run. The resolution is still reused while the run lasts, and a later run with
/// another library resolves in that library. Driven at the operator, as a host's shared plan is.
/// </summary>
public sealed class ResolvedCallRetentionTests
{
    private static readonly NamespaceId Ns = new(9_998);

    // A function of one run's library that holds a large object, as a run-bound function holds its run.
    private sealed class Big(byte[] payload, long value) : XQueryFunction
    {
        public override QName Name => new(Ns, "big");
        public override XdmSequenceType ReturnType => XdmSequenceType.OptionalAnyAtomicType;
        public override IReadOnlyList<FunctionParameterDef> Parameters => [];
        public override ValueTask<object?> InvokeAsync(IReadOnlyList<object?> arguments, PhoenixmlDb.XQuery.Ast.ExecutionContext context)
            => ValueTask.FromResult<object?>(payload.Length > 0 ? value : 0L);
    }

    private static FunctionCallOperator Call() => new() { FunctionName = new QName(Ns, "big"), ArgumentOperators = [] };

    private static async Task<string> RunAsync(FunctionCallOperator call, QueryExecutionContext context)
    {
        var items = new List<object?>();
        await foreach (var item in call.ExecuteAsync(context))
            items.Add(item);
        return string.Join(",", items);
    }

    private static void Collect()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    // One run, with a library of its own: everything of it is held only here.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<(string Value, WeakReference Payload, WeakReference Library)> OneRunAsync(FunctionCallOperator call, long value)
    {
        var payload = new byte[1 << 20];
        var library = FunctionLibrary.Standard.Copy();
        library.Register(new Big(payload, value));
        using var context = new QueryExecutionContext(default, functions: library);
        var result = await RunAsync(call, context);
        return (result, new WeakReference(payload), new WeakReference(library));
    }

    [Fact]
    public async Task A_shared_call_does_not_keep_the_library_of_a_run_that_is_over()
    {
        var call = Call();
        var (value, payload, library) = await OneRunAsync(call, 1);
        // Go on from a fresh stack: the step that finished the run may still be on this one.
        await Task.Yield();
        Collect();
        $"{value} {payload.IsAlive} {library.IsAlive}".Should().Be("1 False False");
        GC.KeepAlive(call);
    }

    [Fact]
    public async Task A_later_run_resolves_in_its_own_library()
    {
        var call = Call();
        var (first, _, _) = await OneRunAsync(call, 1);
        await Task.Yield();
        Collect();
        var (second, _, _) = await OneRunAsync(call, 2);
        $"{first} {second}".Should().Be("1 2");
    }

    [Fact]
    public async Task A_resolution_holds_through_a_collection_within_a_run()
    {
        var call = Call();
        var library = FunctionLibrary.Standard.Copy();
        library.Register(new Big(new byte[16], 3));
        using var context = new QueryExecutionContext(default, functions: library);
        var first = await RunAsync(call, context);
        Collect();
        var second = await RunAsync(call, context);
        $"{first} {second}".Should().Be("3 3");
    }
}
