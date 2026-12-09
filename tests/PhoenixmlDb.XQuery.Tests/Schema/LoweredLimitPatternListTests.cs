using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Schema;
using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Schema;

/// <summary>
/// Lowering a schema provider's pattern limit while other queries may be reading its schemas:
/// the list of patterns a check already holds stays as it was, and the provider's set takes a
/// new list with the bounded patterns.
/// </summary>
public sealed class LoweredLimitPatternListTests
{
    private const string Schema =
        "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"urn:l\"><xs:simpleType name=\"code\"><xs:restriction base=\"xs:string\"><xs:pattern value=\"[a-z]+\"/></xs:restriction></xs:simpleType></xs:schema>";

    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(50);

    // The list System.Xml matches the type's values against, as the set holds it now.
    private static IList PatternsOf(XmlSchemaSet set)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = (XmlSchemaSimpleType)set.GlobalTypes[new XmlQualifiedName("code", "urn:l")]!;
        var facets = type.Datatype!.GetType().GetProperty("Restriction", any)!.GetValue(type.Datatype)!;
        return (IList)facets.GetType().GetField("Patterns", any)!.GetValue(facets)!;
    }

    [Fact]
    public void A_lowered_limit_leaves_the_set_a_reader_took_consistent()
    {
        var provider = new XsdSchemaProvider();
        provider.AddFromString("urn:l", Schema);
        var set = provider.SchemaSetForTest;
        var held = PatternsOf(set);
        var pattern = (Regex)held[0]!;

        provider.LimitPatternMatchTime(Limit);

        provider.SchemaSetForTest.Should().BeSameAs(set);
        held[0].Should().BeSameAs(pattern, "the list a reader holds is not changed");
        pattern.MatchTimeout.Should().Be(Regex.InfiniteMatchTimeout);
        var now = PatternsOf(provider.SchemaSetForTest);
        now.Should().NotBeSameAs(held, "the set takes a new list in place of the one a reader holds");
        ((Regex)now[0]!).MatchTimeout.Should().Be(Limit);
    }
}
