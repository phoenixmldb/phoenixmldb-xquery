using PhoenixmlDb.XQuery.Security;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Security;

/// <summary>
/// Under a resource policy, the reader's resolver finds a name in XML (an external entity or DTD
/// subset) only from an absolute base URI. A relative name with no absolute base is not looked up
/// in the current directory: the resolver keeps it relative and refuses it before the host or the
/// policy is asked. A name that is found is checked as the URI that is opened. Schema locations keep
/// their rules.
/// </summary>
[Collection(WorkingDirectoryTests.Name)]
public sealed class PolicyXmlResolverLocationTests : IDisposable
{
    private readonly string _dir = ResourcePolicy.CanonicalPath(Directory.CreateTempSubdirectory("phx-xml-names").FullName);
    // Read when it is used: the working directory belongs to the process, not to this class.
    private static string Cwd => Directory.GetCurrentDirectory();
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PolicyXmlResolverLocationTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "text a");
        File.WriteAllText(Path.Combine(_dir, "b c.txt"), "text b-space-c");
        File.WriteAllText(Path.Combine(_dir, "b%20c.txt"), "text b-percent-c");
        File.WriteAllText(Path.Combine(_dir, "d.txt"), "text d");
        File.WriteAllText(Path.Combine(_dir, "e.txt"), "text e");
        // "?" is not allowed in a Windows file name.
        if (!OperatingSystem.IsWindows()) File.WriteAllText(Path.Combine(_dir, "e.txt?x"), "text e-question-x");
        File.WriteAllText(Path.Combine(_dir, "e.txt#x"), "text e-hash-x");
        File.WriteAllText(Path.Combine(_dir, "f.txt"), "text f");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Records what the host is asked for and supplies nothing.</summary>
    private sealed class Recorder(bool suppliesAll) : ResourceResolverBase
    {
        public List<string> Asked { get; } = [];
        public override bool SuppliesAllContent => suppliesAll;

        public override ResourceContent? ResolveContent(ResourceRequest request)
        {
            Asked.Add(request.Location);
            return null;
        }
    }

    /// <summary>A fact that is skipped on Windows.</summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    private sealed class NotOnWindowsFactAttribute : FactAttribute
    {
        public NotOnWindowsFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "On Windows the host is asked with the native path; this expectation uses '/'; tracked for a later release.";
        }
    }

    private ResourcePolicy Policy(Recorder host, bool files) => (files
            ? ResourcePolicy.CreateBuilder().AllowReadFrom("file", pathPrefix: _dir)
            : ResourcePolicy.CreateBuilder())
        .WithResourceResolver(host).AllowDtdProcessing().Build();

    // The current directory is written {cwd} and the test folder {tmp}.
    private string Plain(string? text) => (text ?? "(null)")
        .Replace(new Uri(_dir).AbsoluteUri, "{tmp}", StringComparison.Ordinal)
        .Replace(_dir, "{tmp}", StringComparison.Ordinal)
        .Replace(new Uri(Cwd).AbsoluteUri, "{cwd}", StringComparison.Ordinal)
        .Replace(Cwd, "{cwd}", StringComparison.Ordinal);

    private string Located(Uri uri) => uri.IsAbsoluteUri ? "absolute " + Plain(uri.AbsoluteUri) : "relative " + uri.OriginalString;

    private static void Check(string expected, string actual)
    {
        // Assert.Fail prints the whole text; Assert.Equal would cut it.
        if (expected != actual) Assert.Fail("expected: " + expected + "\nactual: " + actual);
    }

    private static string Read(object? entity)
    {
        using var stream = (Stream)entity!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void A_relative_name_with_no_base_stays_relative()
        => Check("relative e.ent", Located(new PolicyXmlResolver(Policy(new Recorder(false), files: false)).ResolveUri(null, "e.ent")));

    [Fact]
    public void A_relative_name_under_a_relative_base_stays_relative()
        => Check("relative e.ent", Located(new PolicyXmlResolver(Policy(new Recorder(false), files: false))
            .ResolveUri(new Uri("doc.xml", UriKind.Relative), "e.ent")));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_relative_name_is_refused_before_the_host_is_asked(bool hostSuppliesAll)
    {
        var host = new Recorder(hostSuppliesAll);
        var resolver = new PolicyXmlResolver(Policy(host, files: false));
        var error = Assert.ThrowsAny<Exception>(() => resolver.GetEntity(new Uri("e.ent", UriKind.Relative), null, typeof(Stream)));
        Check("host=[] error=ResourceAccessDeniedException relative-name=True",
            $"host=[{string.Join(",", host.Asked.Select(Plain))}] error={error.GetType().Name} "
            + $"relative-name={error.Message.Contains("relative name", StringComparison.Ordinal)}");
    }

    [NotOnWindowsFact]
    public void An_absolute_path_is_found_and_read()
    {
        var host = new Recorder(false);
        var resolver = new PolicyXmlResolver(Policy(host, files: true));
        var uri = resolver.ResolveUri(null, Path.Combine(_dir, "a.txt"));
        var text = Read(resolver.GetEntity(uri, null, typeof(Stream)));
        Check("absolute {tmp}/a.txt host=[{tmp}/a.txt] read=text a",
            $"{Located(uri)} host=[{string.Join(",", host.Asked.Select(Plain))}] read={text}");
    }

    [Fact]
    public void A_relative_name_under_an_absolute_base_is_combined()
        => Check("absolute mem://app/e.ent", Located(new PolicyXmlResolver(Policy(new Recorder(false), files: false))
            .ResolveUri(new Uri("mem://app/main.xq"), "e.ent")));

    /// <summary>The file that is read is the file the resolved URI names, for each kind of name.</summary>
    [Fact]
    public void The_file_read_is_the_file_the_name_resolves_to()
    {
        var resolver = new PolicyXmlResolver(Policy(new Recorder(false), files: true));
        var folder = new Uri(_dir + "/");
        // On Windows there is no file "e.txt?x", and a file URI is file:///C:/...: "file:" + a C:\ path is not one.
        string[] names = OperatingSystem.IsWindows()
            ? ["b c.txt", "b%20c.txt", "s/../d.txt", "e.txt#x", new Uri(Path.Combine(_dir, "f.txt")).AbsoluteUri]
            : ["b c.txt", "b%20c.txt", "s/../d.txt", "e.txt#x", "e.txt?x", "file:" + _dir + "/f.txt", "file://" + _dir + "/f.txt"];
        var rows = new List<string>();
        var differ = 0;
        foreach (var name in names)
        {
            string row;
            try
            {
                var uri = resolver.ResolveUri(folder, name);
                var named = File.Exists(uri.LocalPath) ? File.ReadAllText(uri.LocalPath) : "(no file)";
                var read = Read(resolver.GetEntity(uri, null, typeof(Stream)));
                if (read != named) differ++;
                row = $"{Plain(name)} -> {Plain(uri.LocalPath)}: named={named} read={read}";
            }
#pragma warning disable CA1031 // a failure is a row of the table
            catch (Exception e)
#pragma warning restore CA1031
            {
                differ++;
                row = $"{Plain(name)} -> {e.GetType().Name}: {Plain(e.Message)}";
            }
            rows.Add(row);
        }
        _output.WriteLine(string.Join("\n", rows));
        if (differ != 0) Assert.Fail($"{differ} of {names.Length} differ:\n" + string.Join("\n", rows));
    }

    [Fact]
    public void A_schema_location_keeps_its_rule()
    {
        var uri = new PolicyXmlResolver(Policy(new Recorder(false), files: false), ResourceAccessKind.ImportStylesheet).ResolveUri(null, "e.ent");
        Check("absolute {cwd}/e.ent", Located(uri));
    }

    /// <summary>Names that are neither a URI nor a path: kept relative (and refused later) or refused at once.</summary>
    [Fact]
    public void A_name_that_is_not_a_uri_or_path_never_reaches_the_current_directory()
    {
        var resolver = new PolicyXmlResolver(Policy(new Recorder(false), files: false));
        var rows = new List<string>();
        var bad = 0;
        foreach (var name in new[] { "   ", "ab:%zz", "ab:", "a:b" })
        {
            string outcome;
            try
            {
                var uri = resolver.ResolveUri(null, name);
                outcome = Located(uri);
                if (uri.IsAbsoluteUri && uri.IsFile && uri.LocalPath.StartsWith(Cwd, StringComparison.Ordinal)) bad++;
            }
            catch (System.Xml.XmlException e)
            {
                outcome = "XmlException: " + e.Message;
            }
            rows.Add($"'{name}' -> {outcome}");
        }
        if (bad != 0) Assert.Fail($"{bad} reach the current directory:\n" + string.Join("\n", rows));
    }

    // ── fn:parse-xml ────────────────────────────────────────────────────────

    private async Task<string> Query(string query, Recorder host, Uri? queryBaseUri = null)
    {
        var facade = new XQueryFacade { ResourcePolicy = Policy(host, files: false) };
        string outcome;
        try
        {
            outcome = "result " + (await facade.EvaluateAsync(query, inputXml: null, baseUri: null, queryBaseUri: queryBaseUri)).Trim();
        }
#pragma warning disable CA1031 // the error is the outcome under test
        catch (Exception e)
#pragma warning restore CA1031
        {
            var code = "(none)";
            for (var x = e; x is not null; x = x.InnerException)
            {
                if (x is PhoenixmlDb.XQuery.Execution.XQueryRuntimeException r) { code = r.ErrorCode; break; }
                if (x is PhoenixmlDb.XQuery.Functions.XQueryException q) { code = q.ErrorCode; break; }
            }
            outcome = $"code={code} message={e.Message}";
        }
        return Plain(outcome);
    }

    private static string Entity(string systemId) => $"string(parse-xml('<!DOCTYPE r [<!ENTITY e SYSTEM \"{systemId}\">]><r>&amp;e;</r>'))";

    [Fact]
    public async Task A_relative_entity_with_no_base_is_FODC0006_naming_only_the_name()
    {
        var host = new Recorder(false);
        var outcome = await Query(Entity("e.ent"), host);
        Check("host=[] FODC0006=True cwd=False e.ent=True",
            $"host=[{string.Join(",", host.Asked.Select(Plain))}] FODC0006={outcome.StartsWith("code=FODC0006 ", StringComparison.Ordinal)} "
            + $"cwd={outcome.Contains("{cwd}", StringComparison.Ordinal)} e.ent={outcome.Contains("e.ent", StringComparison.Ordinal)}"
            + (outcome.StartsWith("code=FODC0006 ", StringComparison.Ordinal) ? "" : " outcome=" + outcome));
    }

    [Fact]
    public async Task A_relative_entity_under_an_absolute_base_still_reaches_the_host()
    {
        var host = new Recorder(false);
        var outcome = await Query(Entity("e.ent"), host, new Uri("mem://app/main.xq"));
        Check("host=[mem://app/e.ent] FODC0006=True",
            $"host=[{string.Join(",", host.Asked)}] FODC0006={outcome.StartsWith("code=FODC0006 ", StringComparison.Ordinal)}");
    }

    [Fact]
    public async Task An_internal_entity_under_a_relative_base_keeps_the_relative_base()
    {
        var outcome = await Query(
            "declare base-uri 'doc.xml'; string(base-uri(parse-xml('<!DOCTYPE r [<!ENTITY e \"<a/>\">]><r>&amp;e;</r>')/r/a))",
            new Recorder(false));
        Check("result doc.xml", outcome);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("ab:%zz")]
    [InlineData("ab:")]
    [InlineData("a:b")]
    public async Task An_entity_name_that_is_not_a_uri_or_path_is_FODC0006(string systemId)
    {
        var outcome = await Query(Entity(systemId), new Recorder(false));
        Check("FODC0006=True cwd=False",
            $"FODC0006={outcome.StartsWith("code=FODC0006 ", StringComparison.Ordinal)} cwd={outcome.Contains("{cwd}", StringComparison.Ordinal)}"
            + (outcome.StartsWith("code=FODC0006 ", StringComparison.Ordinal) ? "" : " outcome=" + outcome));
    }
}
