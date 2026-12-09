using AwesomeAssertions;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Schema;

/// <summary>
/// Lowering a schema provider's pattern limit: its patterns still decide casts, and a query with
/// a lower limit still lowers the provider's limit for every later query that uses it.
/// </summary>
public sealed class LoweredPatternLimitTests
{
    private const string Schema =
        "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"urn:l\"><xs:simpleType name=\"code\"><xs:restriction base=\"xs:string\"><xs:pattern value=\"[a-z]+\"/></xs:restriction></xs:simpleType></xs:schema>";

    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(50);

    [Fact]
    public void Casts_still_check_the_pattern_after_a_lowering()
    {
        var provider = new XsdSchemaProvider();
        provider.AddFromString("urn:l", Schema);
        provider.TryCastToSchemaSimpleType("urn:l", "code", "abc").Should().BeTrue();
        provider.TryCastToSchemaSimpleType("urn:l", "code", "ABC").Should().BeFalse();

        provider.LimitPatternMatchTime(Limit);

        provider.TryCastToSchemaSimpleType("urn:l", "code", "abc").Should().BeTrue();
        provider.TryCastToSchemaSimpleType("urn:l", "code", "ABC").Should().BeFalse();
    }

    [Fact]
    public async Task A_query_with_a_lower_limit_still_lowers_the_provider()
    {
        var provider = new XsdSchemaProvider();
        var store = new XdmDocumentStore();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store, schemaProvider: provider);
        var compiled = engine.Compile("1", null, CancellationToken.None);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors));
        var context = engine.CreateContext(limits: new QueryExecutionLimits { RegexMatchTimeout = Limit });
        await foreach (var _ in compiled.ExecutionPlan!.ExecuteAsync(context)) { }

        provider.PatternMatchTimeout.Should().Be(Limit);
    }
}
