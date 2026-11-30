using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests;

/// <summary>
/// A value of a type derived from xs:integer is promoted to xs:double for a built-in's parameter
/// (XPath 3.1 §3.1.5.2). math:sqrt(xs:short(4)) raised XPTY0004.
/// </summary>
public class DerivedIntegerPromotionTests
{
    private readonly XQueryFacade _facade = new();

    [Theory]
    [InlineData("math:acos(xs:short(1)) eq 0")]
    [InlineData("math:asin(xs:short(0)) eq 0")]
    [InlineData("math:atan(xs:short(0)) eq 0")]
    [InlineData("math:atan2(xs:short(0), 1) eq 0")]
    [InlineData("math:atan2(0, xs:short(1)) eq 0")]
    [InlineData("math:cos(xs:short(0)) eq 1")]
    [InlineData("math:exp(xs:short(0)) eq 1")]
    [InlineData("math:exp10(xs:short(2)) eq 100")]
    [InlineData("math:log(xs:short(1)) eq 0")]
    [InlineData("math:log10(xs:short(100)) eq 2")]
    [InlineData("math:pow(xs:short(2), 3) eq 8")]
    [InlineData("math:pow(2, xs:short(3)) eq 8")]
    [InlineData("math:sin(xs:short(0)) eq 0")]
    [InlineData("math:sqrt(xs:short(4)) eq 2")]
    [InlineData("math:tan(xs:short(0)) eq 0")]
    [InlineData("substring('abcd', xs:short(2)) eq 'bcd'")]
    [InlineData("substring('abcd', xs:short(2), 2) eq 'bc'")]
    [InlineData("substring('abcd', 2, xs:short(2)) eq 'bc'")]
    [InlineData("string-join(subsequence(('a', 'b', 'c'), xs:short(2)), ',') eq 'b,c'")]
    [InlineData("string-join(subsequence(('a', 'b', 'c'), xs:short(2), 1), ',') eq 'b'")]
    [InlineData("string-join(subsequence(('a', 'b', 'c'), 2, xs:short(1)), ',') eq 'b'")]
    public async Task Each_double_parameter_takes_a_derived_integer(string query)
        => (await _facade.EvaluateAsync($"string({query})")).Should().Be("true");

    [Theory]
    [InlineData("xs:byte")]
    [InlineData("xs:int")]
    [InlineData("xs:long")]
    [InlineData("xs:unsignedByte")]
    [InlineData("xs:nonNegativeInteger")]
    public async Task Other_types_derived_from_integer_are_promoted(string type)
        => (await _facade.EvaluateAsync($"string(math:sqrt({type}(4)) eq 2)")).Should().Be("true");

    [Fact]
    public async Task A_dynamic_call_of_a_built_in_promotes_too()
        => (await _facade.EvaluateAsync("let $f := math:sqrt#1 return string($f(xs:short(4)) eq 2)")).Should().Be("true");

    [Theory]
    [InlineData("'4'")]
    [InlineData("true()")]
    public async Task A_value_that_is_not_a_number_is_still_an_error(string value)
        => (await _facade.EvaluateAsync(
            $"try {{ string(math:sqrt((1, {value})[2])) }} catch * {{ local-name-from-QName($err:code) }}"))
            .Should().Be("XPTY0004");
}
