using AwesomeAssertions;
using PhoenixmlDb.XQuery.Execution;
using PhoenixmlDb.XQuery.Parser;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// Two function declarations of a main module are one function when their expanded names and
/// arities are equal (XQST0034, XQuery 3.1 §4.18), whatever prefix or EQName spells the name.
/// The check compared the prefix, so two spellings of one name were two functions and a call ran
/// the later declaration.
/// </summary>
public class FunctionDeclarationSameNameTests
{
    private const string Same = "two declarations of one expanded name and arity are XQST0034";
    private const string Different = "declarations that differ in namespace or arity are two functions";

    private static (bool Success, string? Code) Compile(string query)
    {
        var engine = new QueryEngine();
        try
        {
            var compiled = engine.Compile(query);
            return (compiled.Success, compiled.Success ? null : compiled.Errors[0].Code);
        }
        catch (XQueryParseException e)
        {
            return (false, e.ErrorCode);
        }
    }

    [Theory]
    [InlineData("declare namespace a = 'urn:x'; declare function a:f() { 1 }; declare function Q{urn:x}f() { 2 }; a:f()")]
    [InlineData("declare namespace a = 'urn:x'; declare namespace b = 'urn:x'; declare function a:f() { 1 }; declare function b:f() { 2 }; a:f()")]
    [InlineData("declare function local:f() { 1 }; declare function Q{http://www.w3.org/2005/xquery-local-functions}f() { 2 }; local:f()")]
    [InlineData("declare default function namespace 'urn:x'; declare namespace a = 'urn:x'; declare function f() { 1 }; declare function a:f() { 2 }; a:f()")]
    public void Two_spellings_of_one_name_and_arity_are_XQST0034(string query)
        => Compile(query).Code.Should().Be("XQST0034", Same);

    [Theory]
    [InlineData("declare namespace a = 'urn:x'; declare function a:f() { 1 }; declare function a:f($v) { $v }; a:f()")]
    [InlineData("declare namespace a = 'urn:x'; declare namespace b = 'urn:y'; declare function a:f() { 1 }; declare function b:f() { 2 }; a:f()")]
    [InlineData("declare function Q{urn:a}f() { 1 }; declare function Q{urn:b}f() { 2 }; Q{urn:a}f()")]
    public void Declarations_of_two_names_or_arities_compile(string query)
    {
        var (success, code) = Compile(query);
        success.Should().BeTrue($"{Different} (code {code})");
    }

    [Fact]
    public void One_spelling_declared_twice_is_XQST0034()
        => Compile("declare namespace a = 'urn:x'; declare function a:f() { 1 }; declare function a:f() { 2 }; a:f()")
            .Code.Should().Be("XQST0034", Same);
}
