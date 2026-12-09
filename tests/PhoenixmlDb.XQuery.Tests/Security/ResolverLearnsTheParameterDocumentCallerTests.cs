using PhoenixmlDb.XQuery.Security;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Security;

/// <summary>
/// A host's resolver is told who asks for a query's output:parameter-document: the query, at the
/// location the host gave for it (<see cref="ResourceRequest.ModuleUri"/>), with that location as the
/// base URI, as for fn:doc in the main query. All content is supplied in memory.
/// </summary>
public sealed class ResolverLearnsTheParameterDocumentCallerTests
{
    private const string MainUri = "mem://app/main.xq";
    private const string Serialization = "http://www.w3.org/2010/xslt-xquery-serialization";

    private sealed class Recorder : ResourceResolverBase
    {
        public List<string> Requests { get; } = [];

        public override ResourceContent? ResolveContent(ResourceRequest request)
        {
            var absolute = request.BaseUri != null && Uri.TryCreate(request.BaseUri, request.Location, out var joined)
                ? joined.AbsoluteUri
                : request.Location;
            // Keyed by the last name of the location, which may be written relative or absolute.
            Requests.Add($"name={absolute[(absolute.LastIndexOf('/') + 1)..]} base={request.BaseUri?.AbsoluteUri} module={request.ModuleUri?.AbsoluteUri} access={request.Access}");
            if (absolute.EndsWith("p.xml", StringComparison.Ordinal))
                return new ResourceContent(
                    $"<output:serialization-parameters xmlns:output=\"{Serialization}\"><output:indent value=\"yes\"/></output:serialization-parameters>",
                    new Uri(absolute));
            if (absolute.EndsWith("d.xml", StringComparison.Ordinal))
                return new ResourceContent("<d/>", new Uri(absolute));
            return null;
        }
    }

    private static async Task<Recorder> Run(string query)
    {
        var host = new Recorder();
        var facade = new XQueryFacade { ResourcePolicy = ResourcePolicy.CreateBuilder().WithResourceResolver(host).Build() };
        try
        {
            await facade.EvaluateAsync(query, inputXml: null, baseUri: null, queryBaseUri: new Uri(MainUri));
        }
#pragma warning disable CA1031 // what the host was asked is the subject, not the result
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        return host;
    }

    private static void Check(string expected, IReadOnlyList<string> requests)
    {
        // Assert.Fail prints the whole text; Assert.Equal would cut it.
        var actual = string.Join("\n", requests);
        if (!requests.Contains(expected)) Assert.Fail("expected: " + expected + "\nactual: " + actual);
    }

    [Fact]
    public async Task A_parameter_document_request_names_the_query()
        => Check("name=p.xml base=mem://app/main.xq module=mem://app/main.xq access=ReadDocument",
            (await Run($"declare namespace output = \"{Serialization}\"; declare option output:parameter-document \"p.xml\"; 1")).Requests);

    [Fact]
    public async Task A_document_request_from_the_main_query_names_the_query()
        => Check("name=d.xml base=mem://app/main.xq module=mem://app/main.xq access=ReadDocument",
            (await Run("count(doc('d.xml'))")).Requests);
}
