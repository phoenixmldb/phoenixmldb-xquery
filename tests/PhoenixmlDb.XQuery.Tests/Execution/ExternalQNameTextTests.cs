using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using PhoenixmlDb.XQuery.Security;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// Text that a host gives to an external xs:QName variable. Text with a prefix is XPTY0117: text
/// does not say which namespace the prefix is bound to. It was a name with a prefix, a namespace id
/// made from the prefix, and no URI.
/// </summary>
public class ExternalQNameTextTests
{
    private const string Base = "mem://app/main.xq";
    private const string Name = " ! string-join((prefix-from-QName(.), namespace-uri-from-QName(.), local-name-from-QName(.)) ! string(.), '|')";

    // Modules come from memory: no location is a file.
    private sealed class MemoryResolver(string module) : ResourceResolverBase
    {
        public override bool SuppliesAllContent => true;

        public override ResourceContent? ResolveContent(ResourceRequest request)
            => request.Location.EndsWith("m.xqm", StringComparison.Ordinal)
                ? new ResourceContent(module, new Uri("mem://app/m.xqm"))
                : null;
    }

    private static async Task<string> RunAsync(string query, QName variable, object? value, string? module = null, XdmDocumentStore? store = null)
    {
        // With the policy, nothing but the module can be read: the update test has no module.
        var policy = module is null ? null : ResourcePolicy.CreateBuilder().WithResourceResolver(new MemoryResolver(module)).Build();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store) { ResourcePolicy = policy };
        var compiled = engine.Compile(query, new CompilationOptions { BaseUri = Base });
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        using var context = engine.CreateContext(staticBaseUri: Base);
        context.SetExternalVariable(variable, value);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return string.Join(" ", items.Select(i => i?.ToString()));
    }

    private static Task<string> RunAsync(string type, object? value, string result = "$v" + Name)
        => RunAsync($"declare namespace q = 'urn:q'; declare variable $v as {type} external; {result}", V, value);

    private static QName V => new(NamespaceId.None, "v");

    private static async Task<XQueryRuntimeException> ErrorAsync(Func<Task<string>> run)
        => (await run.Should().ThrowAsync<XQueryRuntimeException>()).Which;

    [Theory]
    [InlineData("xs:QName", "q:k")]
    [InlineData("xs:QName?", "q:k")]
    [InlineData("xs:QName*", "q:k")]
    [InlineData("xs:QName+", "q:k")]
    [InlineData("xs:QName", " q:k ")]
    [InlineData("xs:QName", "undeclared:k")]
    [InlineData("xs:QName", "xml:k")]
    public async Task Text_with_a_prefix_is_XPTY0117(string type, string text)
    {
        var error = await ErrorAsync(() => RunAsync(type, text, "1"));

        error.ErrorCode.Should().Be("XPTY0117");
        error.Message.Should().Contain("$v").And.NotContain(text.Trim());
    }

    [Theory]
    [InlineData("xs:QName", "k")]
    [InlineData("xs:QName?", "k")]
    [InlineData("xs:QName*", "k")]
    [InlineData("xs:QName+", "k")]
    [InlineData("xs:QName", " k ")]
    public async Task Text_with_no_prefix_is_a_name_in_no_namespace(string type, string text)
        => (await RunAsync(type, text)).Should().Be("|k");

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(":k")]
    [InlineData("q:")]
    [InlineData("a:b:c")]
    [InlineData("1:k")]
    [InlineData("a b")]
    [InlineData("Q{urn:q}k")]
    public async Task Text_that_is_not_a_name_is_XPTY0004(string text)
        => (await ErrorAsync(() => RunAsync("xs:QName", text))).ErrorCode.Should().Be("XPTY0004");

    [Theory]
    [InlineData("xs:integer", "10", "10")]
    [InlineData("xs:string", "q:k", "q:k")]
    [InlineData("xs:anyURI", "q:k", "q:k")]
    public async Task Text_for_another_type_is_not_changed(string type, string text, string expected)
        => (await RunAsync(type, text, $"if ($v instance of {type}) then string($v) else 'another type'")).Should().Be(expected);

    [Fact]
    public async Task An_xs_QName_value_is_not_changed()
        => (await RunAsync("xs:QName", new QName(NamespaceId.None, "k", "q") { RuntimeNamespace = "urn:q" })).Should().Be("q|urn:q|k");

    private const string Module = "module namespace m = 'urn:m'; declare namespace q = 'urn:other'; declare variable $m:v as xs:QName external;";

    [Fact]
    public async Task A_variable_of_an_imported_module_is_a_variable_of_the_query()
    {
        var variable = new QName(NamespaceId.None, "v", "m") { ExpandedNamespace = "urn:m" };
        const string Query = "declare namespace q = 'urn:q'; import module namespace m = 'urn:m' at 'm.xqm'; $m:v" + Name;

        (await ErrorAsync(() => RunAsync(Query, variable, "q:k", Module))).ErrorCode.Should().Be("XPTY0117");
        (await RunAsync(Query, variable, "k", Module)).Should().Be("|k");
    }

    /// <summary>
    /// Guard: the values of fn:load-xquery-module are converted as before. F&amp;O 3.1 §16.3.1 has
    /// another rule for them (no conversion, FOQM0005), so this is not the result it should have.
    /// </summary>
    [Fact]
    public async Task A_value_given_to_load_xquery_module_is_not_changed()
        => (await RunAsync(
                "declare variable $v as xs:string external; "
                + "load-xquery-module('urn:m', map { 'location-hints': 'm.xqm', 'variables': map { QName('urn:m', 'v'): $v } })"
                + "?variables(QName('urn:m', 'v')) ! local-name-from-QName(.)",
                V, "q:k", Module))
            .Should().Be("k");

    [Fact]
    public async Task No_update_starts_when_the_new_name_is_text_with_a_prefix()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<r><a/></r>", "urn:test:a");
        const string Query = "declare variable $v as xs:QName external; rename node doc('urn:test:a')/r/a as $v";

        (await ErrorAsync(() => RunAsync(Query, V, "q:k", store: store))).ErrorCode.Should().Be("XPTY0117");
        NameOfChild().Should().Be("a");

        await RunAsync(Query, V, "k", store: store);
        NameOfChild().Should().Be("k");

        string NameOfChild()
        {
            var root = (XdmElement)store.GetNode(store.ResolveDocument("urn:test:a")!.DocumentElement!.Value)!;
            return ((XdmElement)store.GetNode(root.Children[0])!).LocalName;
        }
    }
}
