using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Schema;

/// <summary>
/// The built-in fn schemas (JSON and analyze-string) added to a provider whose set holds nothing
/// but built-in schemas go into a new set, which the provider then uses; the set it had before
/// is not changed, so a query that is reading it still sees it as it was.
/// </summary>
public sealed class FnSchemaSetPublishTests
{
    private const string Fn = "http://www.w3.org/2005/xpath-functions";

    [Fact]
    public void An_empty_set_is_not_changed_when_the_fn_schemas_are_added()
    {
        var provider = new XsdSchemaProvider();
        var before = provider.SchemaSetForTest;

        provider.TryAddBuiltInFnSchemas().Should().BeTrue();

        before.Contains(Fn).Should().BeFalse("the set the provider had before is not changed");
        provider.SchemaSetForTest.Should().NotBeSameAs(before, "the fn schemas go into a new set");
        provider.SchemaSetForTest.Contains(Fn).Should().BeTrue("the new set has the fn schemas");
        provider.HasSchemaType(Fn, "match-type").Should().BeTrue("the provider uses the new set");
    }

    [Fact]
    public void A_set_with_only_the_xml_namespace_is_not_changed_when_the_fn_schemas_are_added()
    {
        var provider = new XsdSchemaProvider { KnowsXmlNamespace = true };
        var before = provider.SchemaSetForTest;

        provider.TryAddBuiltInFnSchemas().Should().BeTrue();

        before.Contains(Fn).Should().BeFalse("the set the provider had before is not changed");
        provider.SchemaSetForTest.Should().NotBeSameAs(before, "the fn schemas go into a new set");
        provider.SchemaSetForTest.Contains(Fn).Should().BeTrue("the new set has the fn schemas");
        provider.SchemaSetForTest.Contains("http://www.w3.org/XML/1998/namespace")
            .Should().BeTrue("the new set keeps the schema of the XML namespace");
    }

    [Fact]
    public void A_second_call_keeps_the_set()
    {
        var provider = new XsdSchemaProvider { KnowsXmlNamespace = true };
        provider.TryAddBuiltInFnSchemas().Should().BeTrue();
        var after = provider.SchemaSetForTest;

        provider.TryAddBuiltInFnSchemas().Should().BeTrue();

        provider.SchemaSetForTest.Should().BeSameAs(after, "the fn schemas are there already");
    }
}
