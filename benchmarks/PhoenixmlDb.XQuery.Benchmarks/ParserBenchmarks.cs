using BenchmarkDotNet.Attributes;
using PhoenixmlDb.XQuery.Parser;

namespace PhoenixmlDb.XQuery.Benchmarks;

/// <summary>
/// Parser-only workloads. Compilation and execution are deliberately excluded so changes to the
/// lexer, parse tree, and AST builder remain visible.
/// </summary>
[MemoryDiagnoser]
public class ParserBenchmarks
{
    private readonly XQueryParserFacade _parser = new();
    private string _query = null!;

    [Params("small", "large-strings", "wide-sequence", "operator-chain", "invalid-operator-chain")]
    public string Shape { get; set; } = "small";

    [Params(10, 100, 1000)]
    public int Items { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _query = Shape switch
        {
            "small" => "for $x in 1 to 10 return $x",
            "large-strings" => "(" + string.Join(",", Enumerable.Repeat(
                "'" + new string('x', 1000) + "'", Items)) + ")",
            "wide-sequence" => string.Join(",", Enumerable.Range(1, Items).Select(
                static value => value.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            "operator-chain" => "1" + string.Concat(Enumerable.Repeat(" + 1", Items)),
            "invalid-operator-chain" => "1" + string.Concat(Enumerable.Repeat(" + 1", Items)) + " +",
            _ => throw new ArgumentException($"Unknown parser benchmark shape '{Shape}'.", nameof(Shape))
        };
        var parsed = _parser.TryParse(_query, out _);
        if (Shape.StartsWith("invalid-", StringComparison.Ordinal))
        {
            if (parsed is not null)
                throw new InvalidOperationException("The invalid benchmark input unexpectedly parsed.");
        }
        else if (parsed is null)
        {
            throw new InvalidOperationException("The valid benchmark input did not parse.");
        }
    }

    [Benchmark]
    public bool Parse()
    {
        if (Shape.StartsWith("invalid-", StringComparison.Ordinal))
            return _parser.TryParse(_query, out _) is not null;
        return _parser.Parse(_query) is not null;
    }
}
