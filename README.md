# PhoenixmlDb XQuery

A modern XPath/XQuery 4.0 engine for .NET with Full-Text Search and Update Facility support.

## Features

### XPath/XQuery 4.0
- **76 new 4.0 functions** across fn:, math:, map:, and array: namespaces
- **Record types**: `record(name as xs:string, age as xs:integer)`
- **Enum types**: `enum("red", "green", "blue")`
- **Union types**: `union(xs:string, xs:integer)`
- **Thin arrow operator**: `$x -> upper-case()`
- **FLWOR `for member`**: iterate array members
- **FLWOR `otherwise`**: fallback for empty results
- **Keyword arguments**: `f(name := value)`
- **`not` keyword, `otherwise` operator, `while` clause**

### XQuery 3.1
- **Annotations**: `%public`, `%private`, `%updating` on function and variable declarations
- **Module imports**: `import module namespace ns = "uri" at "location"`
- **External variables**: `declare variable $x external;` with runtime binding via `SetExternalVariable()`
- **Direct element constructors**: `<element attr="val">text {expr} more</element>`
- **UCA collations**: Unicode Collation Algorithm with `lang`, `strength`, `fallback` parameters

### JSON Support
- `fn:parse-json()` — parse JSON strings into XDM maps and arrays
- `fn:json-doc()` — load and parse JSON files
- Maps (`map:*`) and arrays (`array:*`) — full XQuery 3.1 + 4.0 support

### XQuery Update Facility 3.0
- `insert`, `delete`, `replace`, `rename` — a query's updates are applied when it ends, at every
  entry point (`QueryEngine`, `ExecutionPlan`, `XQueryFacade`, the command line), to the store of
  each target node
- A store opts in by implementing `IUpdatableNodeStore`; `XdmDocumentStore` does. A target in a
  store that does not (a database's stored documents) is `phx:XUDY9001`, and nothing changes
- `XdmDocumentStore.MarkReadOnly(document)` makes one document read-only, for a host that loads a
  stored document into the store: an update of it is `phx:XUDY9001`, and nothing changes; nodes the
  query builds, and the copies of `copy ... modify`, can still be updated
- `transform copy ... modify ... return` — fully operational with deep copy and PUL application
- `invoke updating $f(...)` calls a function item that is an updating function (a function or an
  inline function declared `%updating`, `fn:put`); a dynamic call `$f(...)` of one is `XUDY0038`
- Updating function assertions in function tests: `function(*)` (and `%simple`) matches only simple
  functions, `%updating function(*)` both kinds, `%updating("required") function(*)` only updating
  functions. An updating function given to a higher-order function (`fn:for-each`, `fn:apply`,
  `fn:sort`, ...) or to a parameter typed `function(*)` is `XPTY0004`
- Pending Update List (PUL) with spec-compliant 6-phase ordering

### XQuery Full-Text 3.0
- `contains text` expressions with `ftand`, `ftor`, `ftnot`
- Stemming and stop words through a built-in analyzer (Unicode word boundaries, Porter stemmer); register your own `IFullTextAnalyzer` per language
- Position-based matching: `ordered`, `window N words`
- BM25 relevance scoring via `phx:score()`
- Built-in thesaurus support

## Conformance

**W3C QT3: 30,669/31,342 cases (97.9%), 673 failing**, measured 2026-10-03 against
`w3c/qt3tests` @ `201a6e4` on `main` (`4bd17ae`). The per-set results are in
`conformance-results/summary.txt` (#150). Two full runs agreed on every set before the baseline in
`scripts/conformance-baseline.tsv` was raised, and the confirming run is the one committed.

The baseline is a **regression gate, not a pass count**: CI fails if any test set drops below it.

## Installation

```bash
dotnet add package PhoenixmlDb.XQuery
```

### Command-Line Tool

The `xquery4` package is a .NET global tool. It installs the `xquery` command:

> **Package `xquery4`, command `xquery`.** You install the package by the name `xquery4`
> (on nuget.org, the name `xquery` belongs to someone else), and the command it installs is
> `xquery`. Install, update and uninstall with `xquery4`; run queries with `xquery`.
>
> ```bash
> dotnet tool install -g xquery4    # the package
> xquery '1 + 1'                    # the command
> dotnet tool update -g xquery4     # later updates use the package name too
> ```

```bash
dotnet tool install -g xquery4
```

```bash
# Evaluate an expression
xquery '1 + 1'

# Query an XML file
xquery '//title' books.xml

# Run a query file with timing
xquery --timing -f transform.xq input.xml

# Pipe XML from stdin
curl http://example.com/data.xml | xquery '//item/@name'
```

Run `xquery --help` for the full list of options.

## Quick Start

```csharp
using PhoenixmlDb.XQuery;

var xquery = new XQueryFacade();

// Simple expression
string result = await xquery.EvaluateAsync("1 + 1");
// result: "2"

// Query with XML input
string titles = await xquery.EvaluateAsync(
    "//book/title/text()",
    "<library><book><title>XSLT 3.0</title></book></library>");

// FLWOR expression
string csv = await xquery.EvaluateAsync("""
    for $i in 1 to 5
    return $i * $i
    """);

// Query with context document (available as . and $input)
string authors = await xquery.EvaluateAsync(
    "for $b in //book return $b/author/text()",
    File.ReadAllText("catalog.xml"));
```

## API Overview

### Query Execution
- `EvaluateAsync(string xquery)` — evaluate and return result as string
- `EvaluateAsync(string xquery, string inputXml)` — evaluate with XML context item
- `EvaluateAllAsync(string xquery)` — return each result item separately

### External Variables (via QueryExecutionContext)
- `context.SetExternalVariable(string name, object? value)` — bind before evaluation
- `context.SetExternalVariable(QName name, object? value)` — bind with namespace

### Parsing
- `XQueryParserFacade.Parse(string xquery)` — parse to AST
- `XQueryParserFacade.TryParse(string xquery, out errors)` — parse without throwing

## License

Apache 2.0 — see [LICENSE](LICENSE)

## Related Projects

- [phoenixmldb-core](https://github.com/phoenixmldb/phoenixmldb-core) — Core types and XDM
- [phoenixmldb-xslt](https://github.com/phoenixmldb/phoenixmldb-xslt) — XSLT 4.0 engine
- [phoenixmldb-cli](https://github.com/phoenixmldb/phoenixmldb-cli) — CLI tools
