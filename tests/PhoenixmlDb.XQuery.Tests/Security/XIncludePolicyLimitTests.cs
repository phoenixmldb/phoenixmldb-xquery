using System.Reflection;
using PhoenixmlDb.Core.Xml;
using PhoenixmlDb.XQuery.Security;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Security;

/// <summary>
/// Under a resource policy, the XInclude limits that a host sets apply as they do without one: the options
/// that the policy's resolver is given keep every setting, and the bytes of the files that it reads count
/// towards MaxTotalResourceBytes, as Core's own resolver counts them. What a host's resolver supplies is not
/// counted, as in Core. The rows without a policy show that the input reaches each limit. The reader still streams an
/// included file and stops at its own per-file limit.
/// </summary>
public sealed class XIncludePolicyLimitTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phx-xinclude-limits").FullName;

    public XIncludePolicyLimitTests()
    {
        File.WriteAllText(Path.Combine(_dir, "b.xml"), "<b>abc</b>");
        File.WriteAllText(Path.Combine(_dir, "c.xml"), "<c>def</c>");
        File.WriteAllText(Path.Combine(_dir, "a.xml"),
            "<r xmlns:xi='http://www.w3.org/2001/XInclude'><xi:include href='b.xml'/><xi:include href='c.xml'/></r>");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Supplies b.xml and c.xml itself, as a host's resolver under the policy.</summary>
    private sealed class HostFiles : ResourceResolverBase
    {
        public override ResourceContent? ResolveContent(ResourceRequest request)
            => request.Location.EndsWith("b.xml", StringComparison.Ordinal)
                ? new ResourceContent("<b>abc</b>", new Uri(request.Location))
                : request.Location.EndsWith("c.xml", StringComparison.Ordinal)
                    ? new ResourceContent("<c>def</c>", new Uri(request.Location))
                    : null;
    }

    private string Load(string route, int requests, long total)
    {
        long? perFile = null;
        if (route == "policy, per-file 5")
        {
            route = "policy";
            perFile = 5;
        }
        var store = new XdmDocumentStore
        {
            XInclude = new XIncludeOptions
            {
                Enabled = true,
                MaxResourceRequests = requests,
                MaxTotalResourceBytes = total,
                MaxResourceBytes = perFile ?? new XIncludeOptions().MaxResourceBytes,
                // Without a policy, Core reads a local include only below an approved root.
                Resolver = route is "no-policy" or "policy+resolver" ? new LocalFileResourceResolver { AllowedRoots = [_dir] } : null,
            },
        };
        var builder = ResourcePolicy.CreateBuilder().AllowReadFrom("file", pathPrefix: _dir);
        if (route == "policy+host-content")
            builder = builder.WithResourceResolver(new HostFiles());
        IDocumentResolver resolver = route == "no-policy" ? store : new PolicyEnforcingResolver(store, builder.Build());
        try
        {
            var document = resolver.ResolveDocument(new Uri(Path.Combine(_dir, "a.xml")).AbsoluteUri);
            return document is null ? "(none)" : "read " + document.StringValue;
        }
#pragma warning disable CA1031 // any failure is the outcome under test
        catch (Exception e)
#pragma warning restore CA1031
        {
            for (var x = e; x is not null; x = x.InnerException)
            {
                // The folder is written {dir}, and the reader's line and position are left out.
                if (x is XIncludeException xi)
                    return System.Text.RegularExpressions.Regex.Replace(
                        $"{xi.Kind} fatal={xi.IsFatal}: {xi.Message}".Replace(new Uri(_dir).AbsoluteUri, "{dir}", StringComparison.Ordinal),
                        @" Line \d+, position \d+\.", "");
            }
            return e.GetType().Name + ": " + e.Message;
        }
    }

    private const string TooManyRequests = "LimitExceeded fatal=True: XInclude asked for more than MaxResourceRequests (1) resources.";
    private const string TooManyBytes = "LimitExceeded fatal=True: XInclude read more than MaxTotalResourceBytes (15) bytes.";

    public static TheoryData<string, string, int, long, string> Rows => new()
    {
        { "requests: a host's limit under a policy", "policy", 1, 0, TooManyRequests },
        { "requests: the limit, no policy", "no-policy", 1, 0, TooManyRequests },
        { "requests: enough, under a policy", "policy", 2, 0, "read abcdef" },
        { "requests: enough, no policy", "no-policy", 2, 0, "read abcdef" },
        { "bytes: a host's limit under a policy", "policy", 0, 15, TooManyBytes },
        { "bytes: the limit, no policy", "no-policy", 0, 15, TooManyBytes },
        { "bytes: enough, under a policy", "policy", 0, 25, "read abcdef" },
        { "bytes: a host's resolver under a policy is not counted", "policy+resolver", 0, 15, "read abcdef" },
        { "bytes: content a host supplies under a policy is not counted", "policy+host-content", 0, 15, "read abcdef" },
        { "per file: the reader still stops a file past MaxResourceBytes", "policy, per-file 5", 0, 0,
            "ResourceError fatal=True: xi:include could not resolve/parse '{dir}/b.xml' and has no xi:fallback: "
            + "The input document has exceeded a limit set by MaxCharactersInDocument." },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void A_host_limit_applies_under_a_policy_as_without_one(string row, string route, int requests, long total, string expected)
    {
        Assert.Equal(expected, Load(route, requests, total));
        Assert.NotEmpty(row);
    }

    [Fact]
    public void The_options_under_a_policy_keep_every_setting()
    {
        var settings = typeof(XIncludeOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.Name != nameof(XIncludeOptions.Resolver))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
        var given = new XIncludeOptions();
        var defaults = new XIncludeOptions();
        foreach (var p in settings)
        {
            object value = p.PropertyType == typeof(bool) ? !(bool)p.GetValue(defaults)!
                : p.PropertyType == typeof(int) ? (object)((int)p.GetValue(defaults)! + 7)
                : p.PropertyType == typeof(long) ? (object)((long)p.GetValue(defaults)! + 7)
                : throw new InvalidOperationException($"No test value for {p.Name} ({p.PropertyType.Name}): add one.");
            p.SetValue(given, value);
        }
        var guarded = PolicyXIncludeResolver.Guard(given, ResourcePolicy.CreateBuilder().Build());

        var names = settings.Select(p => p.Name).ToList();
        string[] copiedBefore = ["AllowRemote", "Enabled", "MaxExpandedNodes", "MaxExpansionDepth", "MaxIncludeDepth", "MaxResourceBytes", "MaxXPathEvalMilliseconds"];
        var differ = settings.Where(p => !Equals(p.GetValue(given), p.GetValue(guarded))).Select(p => p.Name);
        var actual = $"settings>=9={names.Count >= 9} the-7={copiedBefore.All(names.Contains)} differ=[{string.Join(",", differ)}]";
        // Assert.Fail prints the whole text; Assert.Equal would cut the list.
        if (actual != "settings>=9=True the-7=True differ=[]") Assert.Fail("options: " + actual);
    }
}
