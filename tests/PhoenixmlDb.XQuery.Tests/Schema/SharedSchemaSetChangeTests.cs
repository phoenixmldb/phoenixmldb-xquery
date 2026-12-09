using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Schema;

/// <summary>
/// A provider whose set the <see cref="XsdSchemaProvider.ImportCache"/> compiled makes the set
/// that replaces it beside it, and keeps the set it had when the new one cannot be made.
/// </summary>
public sealed class SharedSchemaSetChangeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phx-shared-set").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Write(string name, string content, DateTime? time = null)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        if (time is { } t) File.SetLastWriteTimeUtc(path, t);
        return path;
    }

    private static string Schema(string body, string ns = "urn:s") => $"""
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="{ns}" xmlns="{ns}" elementFormDefault="qualified">
          {body}
        </xs:schema>
        """;

    private const string Small = """<xs:simpleType name="small"><xs:restriction base="xs:integer"><xs:maxInclusive value="9"/></xs:restriction></xs:simpleType>""";

    // Names a type that no schema declares: the schema does not compile.
    private const string NamesAnUnknownType = """<xs:element name="u" type="unknown"/>""";

    private static XsdSchemaProvider Import(string path, string ns = "urn:s")
    {
        var provider = new XsdSchemaProvider();
        provider.ImportSchema(ns, [path]);
        return provider;
    }

    private static bool Accepts(XsdSchemaProvider provider, string value)
        => provider.TryCastToSchemaSimpleType("urn:s", "small", value);

    [Fact]
    public void A_new_pattern_time_limit_that_cannot_be_applied_leaves_the_set_and_the_limit()
    {
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var main = Write("main.xsd", Schema(Small), old);
        var provider = Import(main);
        provider.UsesSharedSet.Should().BeTrue();
        // The schema with the new limit is compiled from the files as they are now.
        Write("main.xsd", Schema(Small + NamesAnUnknownType));

        var act = () => provider.PatternMatchTimeout = TimeSpan.FromSeconds(5);

        act.Should().Throw<SchemaException>().Where(e => e.ErrorCode == "XQST0059");
        provider.PatternMatchTimeout.Should().BeNull();
        provider.UsesSharedSet.Should().BeTrue();
        provider.HasSchemaType("urn:s", "small").Should().BeTrue();
        Accepts(provider, "7").Should().BeTrue();
        Accepts(provider, "70").Should().BeFalse();
    }

    /// <summary>
    /// A new limit after a catalog is set reads the schemas through the catalog, as a load does: a
    /// schema is taken from the <see cref="XsdSchemaProvider.ImportCache"/> only when there is no
    /// catalog. The limit took the cached set, compiled with no catalog.
    /// </summary>
    [Fact]
    public void A_new_pattern_time_limit_after_a_catalog_is_set_reads_through_the_catalog()
    {
        var main = Write("main.xsd", Schema(Small));
        var provider = Import(main);
        provider.UsesSharedSet.Should().BeTrue();
        provider.Catalog = PhoenixmlDb.Core.Schema.XmlCatalog.Empty;

        provider.PatternMatchTimeout = TimeSpan.FromSeconds(5);

        provider.UsesSharedSet.Should().BeFalse();
        provider.PatternMatchTimeout.Should().Be(TimeSpan.FromSeconds(5));
        Accepts(provider, "7").Should().BeTrue();
        Accepts(provider, "70").Should().BeFalse();
    }

    [Fact]
    public void A_query_limit_that_cannot_be_applied_is_tried_again_by_the_next_query()
    {
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var main = Write("main.xsd", Schema(Small), old);
        var provider = Import(main);
        Write("main.xsd", Schema(Small + NamesAnUnknownType));

        var first = () => provider.LimitPatternMatchTime(TimeSpan.FromSeconds(5));
        first.Should().Throw<SchemaException>();
        // Not reported as applied: the next query asks for it again, and fails again.
        var second = () => provider.LimitPatternMatchTime(TimeSpan.FromSeconds(5));
        second.Should().Throw<SchemaException>();
        provider.PatternMatchTimeout.Should().BeNull();
        Accepts(provider, "70").Should().BeFalse();
    }

    [Fact]
    public void A_second_import_that_does_not_compile_leaves_the_first()
    {
        var s = Write("s.xsd", Schema(Small));
        var t = Write("t.xsd", Schema(NamesAnUnknownType, "urn:t"));
        var provider = Import(s);

        var act = () => provider.ImportSchema("urn:t", [t]);

        act.Should().Throw<SchemaException>().Where(e => e.ErrorCode == "XQST0059");
        provider.UsesSharedSet.Should().BeTrue();
        provider.HasSchemaType("urn:s", "small").Should().BeTrue();
        Accepts(provider, "7").Should().BeTrue();
        Accepts(provider, "70").Should().BeFalse();
    }

    [Fact]
    public void Schema_text_that_does_not_compile_leaves_the_imported_schema()
    {
        var s = Write("s.xsd", Schema(Small));
        var provider = Import(s);

        var act = () => provider.AddFromString("urn:t", Schema(NamesAnUnknownType, "urn:t"));

        act.Should().Throw<SchemaException>().Where(e => e.ErrorCode == "XQST0059");
        provider.UsesSharedSet.Should().BeTrue();
        provider.HasSchemaType("urn:s", "small").Should().BeTrue();
        Accepts(provider, "7").Should().BeTrue();
    }

    [Fact]
    public void A_provider_that_knows_the_XML_namespace_keeps_it_after_a_failed_change()
    {
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var main = Write("main.xsd", Schema(Small), old);
        var provider = new XsdSchemaProvider { KnowsXmlNamespace = true };
        provider.ImportSchema("urn:s", [main]);
        provider.UsesSharedSet.Should().BeTrue();
        Write("main.xsd", Schema(Small + NamesAnUnknownType));

        var act = () => provider.PatternMatchTimeout = TimeSpan.FromSeconds(5);

        act.Should().Throw<SchemaException>();
        provider.SchemaSetForTest.Contains("http://www.w3.org/XML/1998/namespace").Should().BeTrue();
        provider.HasSchemaType("urn:s", "small").Should().BeTrue();
    }

    [Fact]
    public void Schema_text_whose_patterns_cannot_be_bounded_leaves_the_shared_set_and_the_limit()
    {
        var s = Write("s.xsd", Schema(Small));
        var provider = Import(s);
        provider.PatternMatchTimeout = TimeSpan.FromSeconds(5);
        provider.UsesSharedSet.Should().BeTrue();
        provider.BoundForTest = (_, _) => throw new NotSupportedException("not on this runtime");

        var act = () => provider.AddFromString("urn:t", Schema("""<xs:element name="t" type="xs:string"/>""", "urn:t"));

        act.Should().Throw<NotSupportedException>();
        provider.UsesSharedSet.Should().BeTrue();
        provider.PatternMatchTimeout.Should().Be(TimeSpan.FromSeconds(5));
        provider.SchemaSetForTest.Contains("urn:t").Should().BeFalse();
        Accepts(provider, "70").Should().BeFalse();
    }

    [Fact]
    public void A_busy_schema_cache_leaves_the_set_and_the_limit()
    {
        var s = Write("s.xsd", Schema(Small));
        var t = Write("t.xsd", Schema("""<xs:element name="t" type="xs:string"/>""", "urn:t"));
        var provider = Import(s);
        provider.PatternMatchTimeout = TimeSpan.FromSeconds(5);
        provider.UsesSharedSet.Should().BeTrue();
        provider.SharedCacheBusyForTest = true;

        var newLimit = () => provider.PatternMatchTimeout = TimeSpan.FromSeconds(3);
        var secondImport = () => provider.ImportSchema("urn:t", [t]);

        newLimit.Should().Throw<global::PhoenixmlDb.Core.Schema.SchemaCacheBusyException>();
        secondImport.Should().Throw<global::PhoenixmlDb.Core.Schema.SchemaCacheBusyException>();
        provider.UsesSharedSet.Should().BeTrue();
        provider.PatternMatchTimeout.Should().Be(TimeSpan.FromSeconds(5));
        provider.SchemaSetForTest.Contains("urn:t").Should().BeFalse();
        Accepts(provider, "7").Should().BeTrue();
    }
}
