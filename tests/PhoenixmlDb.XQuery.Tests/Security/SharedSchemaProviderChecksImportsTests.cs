using PhoenixmlDb.XQuery.Security;
using Xunit;
using Xunit.Abstractions;

namespace PhoenixmlDb.XQuery.Tests.Security;

/// <summary>
/// One schema provider used by engines with different resource policies holds a schema namespace
/// that an import loaded only as each engine's policy allows it: the policy's resolver is asked
/// for one of the import's locations, as a first load would ask it. A schema the host added to the
/// provider itself counts for every policy. All content is supplied in memory.
/// </summary>
public sealed class SharedSchemaProviderChecksImportsTests(ITestOutputHelper output)
{
    private const string MainUri = "mem://app/main.xq";
    private const string SchemaUri = "mem://app/s.xsd";

    private const string Schema =
        "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"urn:r20\"><xs:simpleType name=\"code\"><xs:restriction base=\"xs:string\"/></xs:simpleType></xs:schema>";

    private const string WithLocation = "import schema namespace r = \"urn:r20\" at \"s.xsd\"; \"a\" castable as r:code";
    private const string NamespaceOnly = "import schema namespace r = \"urn:r20\"; \"a\" castable as r:code";

    private sealed class Host(bool supplies) : ResourceResolverBase
    {
        public List<string> Asked { get; } = [];
        public override bool SuppliesAllContent => true;

        public override ResourceContent? ResolveContent(ResourceRequest request)
        {
            var absolute = request.BaseUri != null && Uri.TryCreate(request.BaseUri, request.Location, out var joined)
                ? joined.AbsoluteUri
                : request.Location;
            Asked.Add(absolute);
            return supplies && absolute == SchemaUri ? new ResourceContent(Schema, new Uri(absolute)) : null;
        }
    }

    // A policy object of its own for each engine.
    private Task<string> Run(XsdSchemaProvider provider, Host host, string query, string step) =>
        RunUnder(provider, ResourcePolicy.CreateBuilder().WithResourceResolver(host).Build(), query, step);

    private void Print(string name, Host host) => output.WriteLine($"{name} asked: [{string.Join(", ", host.Asked)}]");

    private static void Expect(bool ok, string what, string actual)
    {
        // Assert.Fail prints the whole text; Assert.Equal would cut it.
        if (!ok) Assert.Fail($"expected: {what}\nactual: {actual}");
    }

    private static void ExpectAskedForTheSchema(string name, Host host) =>
        Expect(host.Asked.Count >= 1 && host.Asked.All(a => a == SchemaUri),
            $"{name} asked for {SchemaUri} (at least once, nothing else)", $"[{string.Join(", ", host.Asked)}]");

    [Fact]
    public async Task Another_policy_that_supplies_nothing_fails()
    {
        var provider = new XsdSchemaProvider();
        var first = await Run(provider, new Host(supplies: true), WithLocation, "engine 1");
        var h2 = new Host(supplies: false);
        var second = await Run(provider, h2, WithLocation, "engine 2");
        Print("H2", h2);

        Expect(first == "True", "engine 1: True", first);
        Expect(second.StartsWith("COMPILE XQST0059", StringComparison.Ordinal), "engine 2: COMPILE XQST0059", second);
    }

    [Fact]
    public async Task Another_policy_that_supplies_the_schema_is_asked()
    {
        var provider = new XsdSchemaProvider();
        var first = await Run(provider, new Host(supplies: true), WithLocation, "engine 1");
        var h3 = new Host(supplies: true);
        var second = await Run(provider, h3, WithLocation, "engine 2");
        Print("H3", h3);

        Expect(first == "True" && second == "True", "True, True", $"{first} / {second}");
        ExpectAskedForTheSchema("H3", h3);
    }

    [Fact]
    public async Task A_namespace_only_import_under_another_policy_fails()
    {
        var provider = new XsdSchemaProvider();
        var first = await Run(provider, new Host(supplies: true), WithLocation, "engine 1");
        var second = await Run(provider, new Host(supplies: true), NamespaceOnly, "engine 2");

        Expect(first == "True", "engine 1: True", first);
        Expect(second.StartsWith("COMPILE XQST0059", StringComparison.Ordinal) && second.Contains("No schema location", StringComparison.Ordinal),
            "engine 2: COMPILE XQST0059 ... No schema location", second);
    }

    [Fact]
    public async Task The_same_policy_object_on_two_engines_is_kept()
    {
        var provider = new XsdSchemaProvider();
        var h1 = new Host(supplies: true);
        var policy = ResourcePolicy.CreateBuilder().WithResourceResolver(h1).Build();
        var first = await RunUnder(provider, policy, WithLocation, "engine 1");
        var askedAfterFirst = h1.Asked.ToList();
        var second = await RunUnder(provider, policy, WithLocation, "engine 2");
        Print("H1", h1);

        Expect(first == "True" && second == "True", "True, True", $"{first} / {second}");
        Expect(h1.Asked.SequenceEqual(askedAfterFirst), "H1 not asked again by engine 2",
            $"after engine 1 [{string.Join(", ", askedAfterFirst)}], after engine 2 [{string.Join(", ", h1.Asked)}]");
        ExpectAskedForTheSchema("H1", h1);
    }

    [Fact]
    public async Task A_schema_the_host_added_counts_for_every_policy()
    {
        var provider = new XsdSchemaProvider();
        provider.AddFromString("urn:r20", Schema);
        var h2 = new Host(supplies: false);
        var outcome = await Run(provider, h2, NamespaceOnly, "engine");
        Print("H2", h2);

        Expect(outcome == "True", "True", outcome);
        Expect(h2.Asked.Count == 0, "H2 not asked", $"[{string.Join(", ", h2.Asked)}]");
    }

    private async Task<string> RunUnder(XsdSchemaProvider provider, ResourcePolicy policy, string query, string step)
    {
        var store = new XdmDocumentStore();
        var engine = new PhoenixmlDb.XQuery.Execution.QueryEngine(nodeProvider: store, documentResolver: store, schemaProvider: provider)
        {
            ResourcePolicy = policy,
        };
        string outcome;
        try
        {
            var compiled = engine.Compile(query, new PhoenixmlDb.XQuery.Execution.CompilationOptions { BaseUri = MainUri });
            if (!compiled.Success)
            {
                outcome = "COMPILE " + string.Join("; ", compiled.Errors.Select(e => e.Code + " " + e.Message));
            }
            else
            {
                var items = new List<object?>();
                await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(engine.CreateContext()))
                    items.Add(item);
                outcome = string.Join(",", items.Select(item => item?.ToString()));
            }
        }
#pragma warning disable CA1031 // the outcome is the subject
        catch (Exception e)
#pragma warning restore CA1031
        {
            outcome = "ERR " + e.Message;
        }
        output.WriteLine($"{step}: {outcome}");
        return outcome;
    }
}
