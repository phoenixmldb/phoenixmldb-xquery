using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Schema;

/// <summary>
/// The built-in fn schemas (JSON and analyze-string) and a schema imported from a file, in either
/// order, are both in the provider's set afterwards. A provider that held only the XML namespace
/// took a compiled set from the <see cref="XsdSchemaProvider.ImportCache"/> for the import, which
/// has no fn schemas, after the fn schemas had been added to its own set.
/// </summary>
public sealed class FnSchemasAndImportTests : IDisposable
{
    private const string Fn = "http://www.w3.org/2005/xpath-functions";

    private const string U = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:w5"><xs:element name="e" type="xs:string"/></xs:schema>""";

    private readonly string _dir = Directory.CreateTempSubdirectory("phx-fn-import").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string WriteU()
    {
        var path = Path.Combine(_dir, "u.xsd");
        File.WriteAllText(path, U);
        return path;
    }

    [Fact]
    public void The_fn_schemas_stay_after_an_import_from_a_file()
    {
        var path = WriteU();
        var provider = new XsdSchemaProvider { KnowsXmlNamespace = true };
        provider.TryAddBuiltInFnSchemas().Should().BeTrue();
        provider.HasSchemaType(Fn, "match-type").Should().BeTrue("the fn schemas were added");

        provider.ImportSchema("urn:w5", [path]);

        provider.HasSchemaType(Fn, "match-type").Should().BeTrue("an import keeps the fn schemas");
    }

    [Fact]
    public void An_import_from_a_file_after_the_fn_schemas_has_its_element()
    {
        var path = WriteU();
        var provider = new XsdSchemaProvider { KnowsXmlNamespace = true };
        provider.TryAddBuiltInFnSchemas().Should().BeTrue();

        provider.ImportSchema("urn:w5", [path]);

        provider.HasElementDeclaration("urn:w5", "e").Should().BeTrue("the import loaded u.xsd");
    }

    [Fact]
    public void The_fn_schemas_added_after_an_import_from_a_file_join_it()
    {
        var path = WriteU();
        var provider = new XsdSchemaProvider { KnowsXmlNamespace = true };
        provider.ImportSchema("urn:w5", [path]);

        provider.TryAddBuiltInFnSchemas().Should().BeTrue();

        provider.HasSchemaType(Fn, "match-type").Should().BeTrue("the fn schemas join the imported schema");
        provider.HasElementDeclaration("urn:w5", "e").Should().BeTrue("the import loaded u.xsd");
    }
}
