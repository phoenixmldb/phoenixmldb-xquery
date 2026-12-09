using System.Diagnostics;
using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Cli.Tests;

/// <summary>
/// <c>--xinclude-root &lt;directory&gt;</c> (repeatable) turns XInclude on for the XML documents the
/// tool reads, fn:doc among them, and XInclude reads local files only below the given folders.
/// Without the option documents are read as before.
/// </summary>
public sealed class CliXIncludeRootTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phx-xquery-xinclude").FullName;

    public CliXIncludeRootTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "a"));
        Directory.CreateDirectory(Path.Combine(_dir, "b"));
        File.WriteAllText(Path.Combine(_dir, "a", "part.xml"), "<p>in-a</p>");
        File.WriteAllText(Path.Combine(_dir, "b", "other.xml"), "<p>in-b</p>");
        File.WriteAllText(Path.Combine(_dir, "a", "one.xml"),
            "<doc xmlns:xi='http://www.w3.org/2001/XInclude'><xi:include href='part.xml'/></doc>");
        File.WriteAllText(Path.Combine(_dir, "a", "two.xml"),
            "<doc xmlns:xi='http://www.w3.org/2001/XInclude'><xi:include href='part.xml'/><xi:include href='../b/other.xml'/></doc>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private (int Exit, string Out, string Err) RunCli(params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _dir };
        psi.ArgumentList.Add(typeof(OutputMethods).Assembly.Location);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, stdout.Trim(), stderr);
    }

    // The number of xi:include elements left, then the text of each p.
    private string Query(string file)
    {
        var uri = new Uri(Path.Combine(_dir, "a", file)).AbsoluteUri;
        return $"let $d := doc('{uri}') return count($d//*:include) || '|' || string-join($d//p, ',')";
    }

    [Fact]
    public void An_include_below_the_root_is_read()
    {
        // A relative folder is taken from the working directory.
        var (exit, output, err) = RunCli("--xinclude-root", "a", "-o", "text", Query("one.xml"));

        exit.Should().Be(0, err);
        output.Should().Be("0|in-a");
    }

    [Fact]
    public void An_include_outside_the_root_is_an_error_that_does_not_name_the_file()
    {
        var (exit, output, err) = RunCli("--xinclude-root", Path.Combine(_dir, "a"), "-o", "text", Query("two.xml"));

        exit.Should().NotBe(0);
        output.Should().NotContain("in-b");
        err.Should().Contain("FODC0002");
        err.Should().NotContain("other.xml");
        err.Should().NotContain(Path.Combine(_dir, "b"));
    }

    [Fact]
    public void Without_the_option_documents_are_read_as_before()
    {
        var (exit, output, err) = RunCli("-o", "text", Query("two.xml"));

        exit.Should().Be(0, err);
        output.Should().Be("2|");
    }

    [Fact]
    public void Each_of_two_roots_is_used()
    {
        var (exit, output, err) = RunCli(
            "--xinclude-root", Path.Combine(_dir, "a"), "--xinclude-root", Path.Combine(_dir, "b"), "-o", "text", Query("two.xml"));

        exit.Should().Be(0, err);
        output.Should().Be("0|in-a,in-b");
    }

    [Fact]
    public void A_root_that_does_not_exist_is_a_usage_error()
    {
        var (exit, _, err) = RunCli("--xinclude-root", Path.Combine(_dir, "none"), "-o", "text", Query("one.xml"));

        exit.Should().Be(1);
        err.Should().Contain("--xinclude-root");
    }
}
