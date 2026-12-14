using System.Reflection;
using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// <see cref="XQueryFunction.IsUpdating"/> keeps the binary contract of 3.3.0 (internal virtual), so
/// an assembly built against 3.3.0 that overrides it still loads. A host reads whether a function
/// item is an updating function (XQUF 3.0 §2.3.1) through the public, non-virtual
/// <c>IsUpdatingFunction</c>, and makes its own function one by overriding the protected hook
/// <c>IsUpdatingCore</c>. The reflection tests name the new members by string.
/// </summary>
public class PublicIsUpdatingTests
{
    private const string Del = "declare %updating function local:del($n) { delete node $n }; ";

    private static async Task<XQueryFunction> FunctionItemAsync(string query)
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<r><a/></r>", "urn:test:d");
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<object?>();
        await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!))
            items.Add(item);
        return items.Should().ContainSingle().Which.Should().BeAssignableTo<XQueryFunction>().Subject;
    }

    private static MethodInfo Getter(string name)
    {
        var property = typeof(XQueryFunction).GetProperty(name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        property.Should().NotBeNull($"XQueryFunction declares {name}");
        return property!.GetMethod!;
    }

    [Fact]
    public void IsUpdating_is_an_internal_virtual_property_as_in_3_3_0()
    {
        var getter = Getter("IsUpdating");

        getter.IsAssembly.Should().BeTrue();
        getter.IsVirtual.Should().BeTrue();
        getter.IsFinal.Should().BeFalse();
    }

    [Fact]
    public void IsUpdatingCore_is_a_protected_virtual_property()
    {
        var getter = Getter("IsUpdatingCore");

        getter.IsFamily.Should().BeTrue();
        getter.IsVirtual.Should().BeTrue();
        getter.IsFinal.Should().BeFalse();
    }

    [Fact]
    public void IsUpdatingFunction_is_a_public_non_virtual_property()
    {
        var getter = Getter("IsUpdatingFunction");

        getter.IsPublic.Should().BeTrue();
        getter.IsVirtual.Should().BeFalse();
    }

    [Theory]
    [InlineData("fn:put#2")]
    [InlineData("fn:put#3")]
    [InlineData(Del + "local:del#1")]
    [InlineData(Del + "local:del(?)")]
    [InlineData(Del + "local:del#1(?)")]
    [InlineData("%updating function($n) { delete node $n }")]
    public async Task IsUpdating_is_true_for_an_updating_function_item(string query)
        => (await FunctionItemAsync(query)).IsUpdating.Should().BeTrue();

    [Theory]
    [InlineData("fn:count#1")]
    [InlineData("declare function local:f($n) { $n }; local:f#1")]
    [InlineData("function($n) { $n }")]
    public async Task IsUpdating_is_false_for_a_simple_function_item(string query)
        => (await FunctionItemAsync(query)).IsUpdating.Should().BeFalse();

    [Theory]
    [InlineData("fn:put#2")]
    [InlineData("fn:put#3")]
    [InlineData(Del + "local:del#1")]
    [InlineData(Del + "local:del(?)")]
    [InlineData(Del + "local:del#1(?)")]
    [InlineData("%updating function($n) { delete node $n }")]
    public async Task IsUpdatingFunction_is_true_for_an_updating_function_item(string query)
        => (await FunctionItemAsync(query)).IsUpdatingFunction.Should().BeTrue();

    [Theory]
    [InlineData("fn:count#1")]
    [InlineData("declare function local:f($n) { $n }; local:f#1")]
    [InlineData("function($n) { $n }")]
    public async Task IsUpdatingFunction_is_false_for_a_simple_function_item(string query)
        => (await FunctionItemAsync(query)).IsUpdatingFunction.Should().BeFalse();

    /// <summary>A host's function that does not say whether it is updating.</summary>
    private sealed class HostFunction : XQueryFunction
    {
        public override QName Name { get; } = new(NamespaceId.None, "host");
        public override XdmSequenceType ReturnType => XdmSequenceType.Empty;
        public override IReadOnlyList<FunctionParameterDef> Parameters => [];
        public override ValueTask<object?> InvokeAsync(IReadOnlyList<object?> arguments, PhoenixmlDb.XQuery.Ast.ExecutionContext context)
            => ValueTask.FromResult<object?>(null);
    }

    [Fact]
    public void A_host_function_that_does_not_override_IsUpdatingCore_is_not_updating()
    {
        var function = new HostFunction();

        function.IsUpdatingFunction.Should().BeFalse();
        function.IsUpdating.Should().BeFalse();
    }
}
