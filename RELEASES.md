# Release History

## 3.4.0 — 2026-12-14

Document order between stored documents, and a public way to read and to declare an
updating function. Requires PhoenixmlDb.Core 2.9.0. PhoenixmlDb.Xslt 3.3.0 keeps
working with XQuery 3.4.0: `XQueryFunction.IsUpdating` keeps the 3.3.0 contract.

### Added

- **`XdmDocumentStore.LoadFromString(string xml, string? documentUri, ReadOnlySpan<byte> documentOrderKey)`**:
  the documents a store loads with a key are in the order of their keys (unsigned bytes,
  a shorter prefix first), on every query path (paths, `|`, `intersect`, `except`, `<<`, `>>`,
  the namespace axis), and not in the order they were loaded. Two loads with one key are in load
  order. All keyed documents of a store share one tree ordinal that no other store or tree has,
  and the store gives their order (`IXdmDocumentOrder`). Nodes that an update puts into a keyed
  document take its ordinal and are ordered within it after the nodes that were there.
- **`XdmTreeOrdinals.NextHostOrdinal()`**: a tree ordinal for a host's own node store that
  no other store or tree of the process is given (never 0, high bit clear).
- **`XQueryFunction.IsUpdatingFunction`** (public, not virtual): whether a function is an updating
  function: `fn:put`, a function declared `%updating`, a host's function that says it is one, or a
  function item made from one of them (a named reference, a partial application, a coercion).
- **`XQueryFunction.IsUpdatingCore`** (`protected virtual`, `false` by default): a host's function
  that overrides it to return `true` is an updating function. When it is called it adds its
  updates to the query's pending update list (`QueryExecutionContext.PendingUpdates`); a dynamic
  call of it is XUDY0038 unless it is made with `invoke updating`.

### Changed

- A store that is never given a document order key orders, numbers and names its nodes as 3.3.0
  did. The `fn:generate-id` of a node of a keyed document differs from that of the same document
  loaded without a key (the tree ordinal is part of it).

### Fixed

- **`fn:id` and `fn:element-with-id` find an element by an attribute named `xml:id` even when the
  attribute's `IsId` is false**, as a host store can return it (xml:id is always an ID). As for a
  constructed attribute, an `xml:id` is an ID only when its value is an NCName.
- **A compiled plan no longer keeps the function library of its last run alive.** A function call
  kept the library it resolved its function in, so a plan that a host keeps for later runs (an
  XSLT stylesheet's compiled expressions) kept its last run, and everything registered for it, in
  memory. The call site now holds the library and functions from it weakly.

### Known issues

- Within one document, a node that an update inserts is ordered after the nodes the document
  already had, not at its place in the tree, by `<<`, `>>`, `|`, `intersect` and `except` (a path
  step and the child axis give the tree order). A document loaded without a key did the same in
  3.3.0. Across documents, an inserted node of a document loaded with a key is ordered with its
  document; one of a document loaded without a key is ordered after every loaded document, as in
  3.3.0.

### `xquery` CLI (ships on `cli-v3.4.0`)

- Runs on **PhoenixmlDb.XQuery 3.4.0**, **PhoenixmlDb.Xslt 3.4.0** and **PhoenixmlDb.Core 2.9.0**,
  so it includes the changes above, and `fn:transform` from a query gets the 3.4.0 XSLT engine.
- `xquery --help` opens with the tool's name and maker: "xquery - XQuery 4.0 processor by
  Endpoint Systems", then "Part of PhoeniXML - https://phoenixml.net".
- The README's examples run `xquery`, the command the `xquery4` package installs (they said
  `xquery4`).

Known issues (from PhoenixmlDb.Xslt 3.4.0, already in 3.3.0):

- `fn:transform`: a value in `static-params` is bound as a string, so a static parameter declared
  with a type other than `xs:string` or `xs:untypedAtomic` gets XTTE0590.
- `fn:transform`: `xsl:strip-space` in the called stylesheet is not applied to the `source-node`.

## 3.3.0 — 2026-12-09

XQuery Update 3.0; nodes from other stores are read in the store that holds them; built-in
functions check the types of their arguments. Requires PhoenixmlDb.Core 2.8.1. Ships `net11.0`
next to `net8.0` and `net10.0`. W3C QT3: 31,294 of 31,325 (31 failing). W3C XQUTS 1.0.1: 676 of
815 with the results of XQuery Update 3.0 where 3.0 changed them (623 under the suite's own
XQuery Update 1.0 results).

Upgrade PhoenixmlDb.Core, PhoenixmlDb.XQuery and PhoenixmlDb.Xslt together.

### Breaking — read this when you upgrade

- **`IMetadataProvider` returns every value of a key, typed** (#398). `GetMetadata` returns
  `IReadOnlyList<XdmValue>` (was `byte[]?`), and `GetAllMetadata` returns
  `(string Key, IReadOnlyList<XdmValue> Values)` pairs. `DelegateMetadataProvider` takes delegates
  of the same shapes. `phx:metadata($node, $key)` returns `item()*` at the stored types, and
  `phx:metadata($node)` returns `map(xs:string, item()*)`. A key written as a QName or in Clark
  notation is `Q{uri}local`. A `$node` that is not a node, or a `$key` that is empty or not a string
  or QName, is XPTY0004.
- **Built-in functions check the item types of their arguments** (#443, #450). A wrong type is
  XPTY0004 (FOTY0013 for a map or function where an atomic value is needed). Examples:
  `name('x')` gave `""`; `substring($s, '2')` and `format-integer('5', 'w')` gave a result;
  `year-from-date('2020-01-01')` gave 2020. Write `xs:date('2020-01-01')`, and pass nodes and
  numbers where the function declares them. A function declared under a built-in's name and arity
  converts its arguments as the built-in does.
- **Node constructors need a node store that builds nodes** (#445, this release). With none
  (`new QueryEngine()` with no node provider), node constructors, `fn:parse-xml`,
  `fn:parse-xml-fragment`, `fn:analyze-string` and `fn:json-to-xml` raise `phx:XPDY9004`.
  `string(text { 'x' })` gave `x`; `fn:parse-xml` returned a .NET object, not a node. Give the
  engine a node provider that builds nodes, such as an `XdmDocumentStore`.
- **A node from outside that no store holds is `phx:XPDY9002`** (#412). A node with no store,
  passed as an external variable or the context item, that the engine's `IXdmNodeStore` does not
  hold was read in the query's store; it is now this error.
- **XQuery Update 3.0 errors** (#428, #430, #431, #434, #436, #440, #452). Queries that ran
  before now fail:
  - an updating expression where a simple one is required is XUST0001;
  - a dynamic call of an updating function is XUDY0038 (use `invoke updating`);
  - a function test with no updating assertion matches only simple functions;
  - two attributes of one name on an element is XUDY0021; a prefix bound to another URI is
    XUDY0023, and one prefix bound to two URIs on one element is XUDY0024;
  - inserting a map or a function is XQTY0105;
  - a sequence as the new name of a rename is XPTY0004, and so is a processing instruction renamed
    to an `xs:QName`; with a default element namespace, an element renamed to an unprefixed name
    is in that namespace;
  - the target and content checks of XQuery Update 3.0 §5.
- **The generated parser's token and rule numbers change** (#434). The new token `KW_INVOKE` and
  the new rule `updatingFunctionCall` shift the `int` values that follow them.
- **An unknown serialization method is an error** (#439). A method that is not one of
  Serialization 3.1, or in another case (`XML`), is SEPM0016 (SEPM0017 in an
  `output:serialization-parameters` element); it gave adaptive output. Write the method in lower
  case. The `xquery` tool reads `output:method` the same way.
- **Names in sequence types** (this release). In XQuery, an unprefixed element name in a sequence
  type is in the default element namespace (it matched every namespace), and an undeclared prefix
  in an element or attribute name is XPST0081. `instance of`, `typeswitch`, `treat as`, typed
  bindings and function types test the namespace of every name.
- **A type name's `xs` prefix takes its binding** (#414), and a constructor's `xmlns` hides the
  prolog's.
- **A partial application converts its fixed arguments when it is made** (#464, this release). A
  fixed argument of the wrong type is XPTY0004 there, also when the partial function is never
  called. An array given to a partial application of a built-in is atomized; a map is FOTY0013.
- **`xs:decimal` from a string takes only the XSD lexical form** (this release). `"1,000"` and
  `"5-"` are FORG0001; they gave 1000 and -5.
- **Host note:** after `ApplyUpdates`, adjacent text nodes are merged and empty text nodes are
  removed (#440). A host that indexes text nodes must index the changed parents again.

### Added

- **XQuery Update 3.0**: `invoke updating`, `%updating` function tests, `fn:put` (written only
  where the resource policy allows it, or through the host's resolver), and the order of
  applying updates of §8.2.3 (#428–#438, #447, #452).
- **For hosts that apply updates** (#437, #438): `QueryExecutionContext.DeferPendingUpdates`,
  `PendingUpdateApplicator.ApplyUpdates`, `ExecutionPlan.IsUpdating`, `XdmDocumentStore.NodeCount`,
  and `PutPrimitive` (now public) with `Uri`, `Parameters` and `Method`.
- **`XdmDocumentStore.MarkReadOnly(XdmDocument)`** (#419): an update of a node of a marked
  document is `phx:XUDY9001`, and nothing is changed.
- **`IDocumentResolver.TryResolveCollection`** (#420), a default interface member: a collection
  that exists and is empty is the empty sequence, not FODC0002.
- **Execution tracing** (#469): `PhysicalOperator.Location` and
  `QueryExecutionContext.TraceListener`.
- **`QueryExecutionContext.FunctionCallDepth`** (#470): the current user-function call depth, for debuggers.
- **`QueryExecutionContext.ReplaceVariable`** (#471): replaces the nearest in-scope binding of a variable, for debuggers; returns false when the name is external or not bound.
- **Index lookups with namespaces** (this release): `IIndexCatalog.LookupValueIndex` has an
  overload with `IndexPathStep` names (namespace URI and local name), and `IndexLookupOperator`
  has `ExpectedElementPath` and `ExpectedAttribute`. A catalog that does not implement the new
  overload gets no index plan.
- **`phx:indent-style`** takes the value `saxon-he-10` for `fn:serialize` (#421, #426, #427).
- **The `xquery` tool: `--xinclude-root <directory>`** (this release) turns XInclude on for the
  documents the tool reads, and reads local files only below the given folders.

### Changed

- **A node is read in the store that holds it** (#412, #449, #463, #466, this release): its
  children, attributes, parent, names, namespaces, string value, `fn:root`, `fn:base-uri`,
  `fn:id`, `fn:element-with-id`, `fn:idref` and `fn:deep-equal`. Two nodes of two stores are two
  nodes for `is`, `union`, `intersect`, `except` and document order, and `generate-id` tells them
  apart. A constructor copies a node of another store into its own store.
- **XInclude with no resource policy reads only inside the source document's folder** (from
  Core 2.8.0). Under a resource policy, the host's `MaxResourceRequests` and
  `MaxTotalResourceBytes` apply to XInclude (this release).
- **A relative entity or DTD name with no absolute base URI is refused** by the policy's XML
  resolver; it was resolved against the current directory (this release).
- **Schema imports under two resource policies** (this release): a namespace loaded under one
  policy counts for an import under another only when that policy gives one of the import's
  locations; otherwise XQST0059.
- **A shared schema provider** (this release): an import, schema text, the fn schemas or a new
  pattern time limit make the new schema set beside the old one, and the provider takes it only
  when it is complete.
- **Serialization**: the xhtml method follows Serialization 3.1 §6 (#423), and with
  `html-version` 5 writes empty elements as `<br/>` (#427); the text method writes a space only
  between adjacent atomic values (#442); the xml method writes the document type declaration of
  `doctype-system` (#448).

### Fixed

- `fn:collection` behind a `ResourcePolicy` finds the registered collections (#420).
- XQuery Update: insert and replace place copies of their source nodes (#406); inserting and
  replacing attributes changes the element's attributes (#407); rename puts the node in the new
  name's namespace (#409); conflicting updates are XUDY0015, XUDY0016 and XUDY0017, and a modify
  clause that changes a node its copy did not make is XUDY0014 (#417); pending updates are applied
  at every entry point (#416); an attribute renamed into a namespace gets a prefix (this
  release); update content in another store is copied before it is used (#465, this release).
- Two declarations of one function under different prefixes are XQST0034 (this release).
- `idiv` with a result outside the 64-bit range gives an `xs:integer`, and integer arithmetic at
  the limits of the 64-bit range is exact (`mod -1` is 0) (this release).
- `fn:parse-html` returns a document node (this release).
- `and` and `or` give the boolean value of their complete operands (#468).
- Text with a prefix for an external `xs:QName` variable is XPTY0117 (#467).
- Map keys with the same text are one key; `map:merge` with `combine` collects the values once
  (#462).
- Values of types derived from `xs:integer` are promoted to `xs:double` for built-ins (#461).
- `fn:innermost` and `fn:outermost` compare nodes (#453).
- `fn:function-lookup` finds a function declared in the query's own namespace (#410).
- `xs:dateTimeStamp` is a type of its own (#400); `format-dateTime` takes the width of a `z`
  timezone with no presentation modifier (#396).
- In XPath 1.0 compatibility mode an empty node-set compared with a boolean is `false()` (#399).
- Every element `fn:json-to-xml` makes has the fn namespace in scope (#397).
- `xsi:nil` is found by its namespace, not the `xsi` prefix (#413).
- `switch` atomizes an element through the query's store (this release).
- A copy of a node with no store whose children the query's store does not have is FODC0002
  (this release).
- An empty collection is the empty sequence where the resolver says it exists (#420).

### Documentation

- `QueryEngine`: what the queries of one engine share (the schema provider, its pattern time
  limit, and the schemas a query imports), and the rule for a lower `RegexMatchTimeout` (this
  release).

### Known issues

- `fn:transform` with the delivery format `document` can return a string.
- With PhoenixmlDb.Xslt 3.2.0, the order between trees built in one transformation can differ; use
  PhoenixmlDb.Xslt 3.3.0.

### `xquery` CLI (ships on `cli-v3.3.0`)

- Runs on **PhoenixmlDb.XQuery 3.3.0**, **PhoenixmlDb.Xslt 3.3.0** and **PhoenixmlDb.Core 2.8.1**,
  so it includes the changes above, and `fn:transform` from a query gets the 3.3.0 XSLT engine.
- `--xinclude-root <directory>` (see Added).

## 3.2.0 — 2026-11-18

Full text by XQuery and XPath Full Text 3.0, with no Lucene dependency; directory collections; two
security updates for hosts that use a `ResourcePolicy` or a large thread stack. Requires
PhoenixmlDb.Core 2.6.1. W3C QT3: 31,294 of 31,325 (31 failing, the same cases as 3.1.0). W3C Full
Text (XQFTTS 1.0.4): 672 of the 672 applicable cases (3.1.0: 271 of 685).

### Security: a file that changes between the policy check and the read (GHSA-v27x-ffg3-3wqq)

Only hosts that use a `ResourcePolicy`, and whose allowed roots untrusted parties can write to,
are affected. The library opens a file first, and the policy then judges the path of the file
that is open, as the operating system reports it. A symbolic link put in place of the file, or of
a directory on its path, after the check is not followed. This applies to `fn:unparsed-text`,
`fn:json-doc`, `fn:doc`, `fn:doc-available`, `fn:collection`, module imports, schema and DTD loads,
`xi:include` and `output:parameter-document`. Content that the host's resource resolver supplies,
and locations that the host maps, do not change. See
[GHSA-v27x-ffg3-3wqq](https://github.com/phoenixmldb/phoenixmldb-xquery/security/advisories/GHSA-v27x-ffg3-3wqq).

### Security: an error deep in recursion on a large thread stack (GHSA-rq84-6mj7-vqww)

Only hosts that run queries on a thread with a large stack and set no step or depth limit are
affected. A query that fails deep in recursion returns its error in time linear in the depth. The
error code and message do not change. A query error or a cancellation does not carry a stack trace
that spans every level. See
[GHSA-rq84-6mj7-vqww](https://github.com/phoenixmldb/phoenixmldb-xquery/security/advisories/GHSA-rq84-6mj7-vqww).

### Breaking — read this when you upgrade

- **`contains text` uses the defaults of Full Text 3.0** (Appendix C, #384):
  - No stemming: `"running" contains text "run"` is false. Write `using stemming`, or
    `declare ft-option using stemming;` for a module.
  - No stop words, and stop words apply to the query only (§3.4.7): a stop word in the query
    matches any one token. `"the walrus and the carpenter" contains text "the"` is true.
  - Diacritics insensitive: `"café" contains text "cafe"` is true.
  - `window N words` matches only words that are inside N words of each other.
  - Tokens do not cross element tags, except where a letter or digit touches the tag on both
    sides (`<b>p</b>rototypes`). A paragraph ends at an element tag. A sentence ends at `.`, `!`,
    `?` and at the end of a paragraph.
- **The public full-text syntax tree types change shape** (#384). Code that walks the syntax tree
  must change:
  - `FtMildNotNode.Include` and `Exclude` become `Operands`.
  - `FtSelectionWithFilters` is removed. The new node types are `FtWithOptionsNode`,
    `FtPositionFilterNode` and `FtExtensionSelectionNode`.
  - `FtMatchOptions` has option groups.
  - `FtContainsExpression.MatchOptions` becomes options on each primary plus `DefaultOptions`.
    `FtContainsExpression.Ignore` holds the `without content` expression.
  - `FtContainsOperator.WordOperators` becomes `EmbeddedOperators`, and the operator has `Ignore`.
  - A walker must visit the embedded expressions: weight, times range, window size, distance range
    and ignore. `FtSelectionNode.AllExpressions()` lists them all.

  `FullTextEngine.Analyze`, `ContainsText`, `WithinWindow` and `FullTextAnalysisOptions` keep
  their signatures.
- **`fn:serialize` with no parameters, or with a map that names no method, uses the xml method**
  (F&O 3.1, #387), as Saxon does. `serialize((true(), "a"))` gives `true a` (3.1.0:
  `true() "a"`). `serialize(map{...})` with no method gives SENR0001.
- **A relative URI with no base URI gives an error** (#374). A query compiled from a string with
  no base URI does not read from the process working directory: `doc()` gives FODC0002,
  `json-doc()` gives FOUT1170 (as `unparsed-text()` does in 3.1.0), and `doc-available()` returns
  false. This applies with and without a `ResourcePolicy`. A relative `declare base-uri` with no
  base stays as written. A document that the host loaded into the store under a relative name,
  host-supplied content and mapped locations do not change. To read a local file, set
  `CompilationOptions.BaseUri` or give an absolute URI. The `xquery` CLI sets the base URI.
- **`QueryEngine.Compile` has overloads that take a `CancellationToken`** (#371). The token is
  checked during parsing, each analysis and rewrite pass (imported modules too) and planning. A
  cancel gives `OperationCanceledException`. `ExecuteAsync(XQueryExpression, ...)` and
  `XQueryFacade` pass their token to the compile. The overloads without a token stay. A caller
  that has a token in scope and does not pass it gets analyzer warning CA2016, which stops a build
  with warnings as errors.
- **`FullTextEngine.Analyze` has a second overload** (#381). A `<see cref="FullTextEngine.Analyze"/>`
  is ambiguous (CS0419). Name the signature in the reference.

### New: full text without Lucene (#381)

`PhoenixmlDb.XQuery` depends on `Antlr4.Runtime.Standard` and `PhoenixmlDb.Core` only. The
built-in analyzer gives the same tokens as the Lucene 4.8 chain of 3.1.0: the term, position and
offsets of each token are equal on 15,051 files and on 2,000,000 random strings, under 7 option
sets. A full-text index made with 3.1.0 stays valid. A host that uses Lucene itself references
`Lucene.Net` directly and chooses its version.

- `IFullTextAnalyzer`, `FtToken`, `FtAnalysisRequest`, `FullTextAnalyzerRegistry` and
  `StandardFullTextAnalyzer` (namespace `PhoenixmlDb.XQuery.FullText`) let a host register an
  analyzer for a language. `QueryEngine.FullTextAnalyzers` gives the registry to `contains text`,
  `phx:tokenize` and `phx:stem`. `FullTextEngine.Analyze(text, options, registry)` lets an index
  use the same registry.
- The word boundaries follow UAX #29 over Unicode 6.3 data. The stemmer is Porter (1980).

### New: XQuery and XPath Full Text 3.0 (#384, #388)

All of the Full Text 3.0 grammar:
- match options on each primary: `("dog" using stemming) ftand "cat"`;
- `weight {expr}`;
- `occurs exactly|at least|at most|from … to … times`;
- the positional filters `ordered`, `window`, `distance`, `same|different sentence|paragraph`,
  `at start`, `at end` and `entire content`, in any combination;
- `without content <expr>`;
- `using lowercase` and `using uppercase`;
- `using stop words default`, `at "uri"` and `("a", …)`, with `union` and `except`;
- `using thesaurus at "uri" relationship "…" N levels`, `thesaurus default` and
  `thesaurus ( … )`;
- `using option prefix:name "value"`;
- extension selections `(# pragma #) { … }`;
- `declare ft-option using …;`;
- `for $x score $s in …` and `let score $s := …`.

The errors that the specification names: FTST0008, FTST0009, FTST0013, FTST0018, FTST0019,
FTDY0016, FTDY0017, FTDY0020, XQST0089, plus XPST0003, XPTY0004 and XPST0081 where they apply.

**Stop word lists and thesauri by URI** (#388). `IFullTextResourceResolver`
(`QueryEngine.FullTextResources`) supplies the resource for `using stop words at "uri"` and
`using thesaurus at "uri"`. `FullTextResources` is an in-memory resolver. `FullTextThesaurus` loads
the W3C test format and its own format. With no resolver, a stop word URI gives FTST0008 and a
thesaurus URI gives FTST0018. `using stop words default` uses the resolver's default list, else the
built-in English list.

### New: index support for full text

- **`FullTextAnalysisOptions.FoldDiacritics`** (#385) removes diacritics from the tokens of an
  index, so that the index finds the candidates of a diacritics-insensitive query. The default
  tokens do not change.
- **A candidate-source hook for `contains text`** (#389): `IFullTextCandidateSource`,
  `IFullTextCandidateFilter`, `FtCandidateQuery` and `QueryEngine.FullTextCandidates`. With a
  source, `contains text` skips only the items that the source rules out, and the results do not
  change. With no source, the evaluation does not change. An index that answers the hook must
  give at least the candidates that the evaluator matches.

### New: directory collections (#390)

`collection()` and `uri-collection()` read a local directory:
`file:///data/?select=*.json;recurse=yes`. The parameters are those of Saxon: `select` (a glob),
`match` (a regular expression), `recurse=yes|no`, `on-error=fail|warning|ignore` and
`content-type`, separated by `;` or `&`.

- `collection()` gives an `.xml` file as a document, a `.json` file as a map or array (as
  `json-doc()`), a text file as a string and any other file as `xs:base64Binary`.
  `uri-collection()` gives the URIs and reads no file. The order is the path order.
- `ServerDefault` and a `ResourcePolicy` that denies files refuse the directory, and the
  directory is not listed. A resolver with `SuppliesAllContent` gives no listing. A listing does not leave the
  directory through `..` or a symbolic link, and a linked directory is not entered. Each file is
  authorised and read with the limits of `doc()`, `json-doc()` and `unparsed-text()`. `on-error`
  does not hide a refusal or a limit.
- A relative directory URI with no base URI gives FODC0002.
- Only the built-in `XdmDocumentStore` lists a directory. A host with its own
  `IDocumentResolver` keeps its own collection behaviour.
- Differences from Saxon-HE 12.10: `on-error` also applies to a JSON parse error, and the order is
  the path order.
- `doc()` keeps the cause of a retrieval error in its message.

### Serialization

- **Indented XML output has the layout of Saxon** (#392, #393). With `indent=yes` and the xml
  method, an empty element is `<e/>` (3.1.0 in the `xquery` CLI: `<e />`), and an element
  serialized with its XML declaration starts on the line after the declaration. Text directly
  after the declaration gets no line break. The xhtml and html methods keep `<br />`. A test that
  compares indented output byte for byte must update its expected files.
- **`serialize()` keeps `" />"` in text, comments, processing instructions and CDATA sections**
  (#393). Only the end of an empty element changes. Through `XQueryFacade`, the xhtml method gives
  `<br />`.
- **The XML declaration names the encoding that the caller gives, or `UTF-8`** (#393), on every
  path. 3.1.0 writes `utf-8` for a document node and in the CLI.
- **A space between adjacent atomic values** with the xml, html and xhtml methods (#383).

### Also in this release

- `fn:analyze-string` returns its result element with no parent (#386), so a path such as
  `analyze-string($s, $re)/*` works.
- `generate-id()` comes from the identity of the node (#376). Two different nodes do not get the
  same id. The form of an id changes.
- UCA collations apply `alternate=shifted` and the numeric strengths `1` to `5` (UTS #10, #379).
- `fn:index-of#2` uses the default collation (#375).

### `xquery` CLI (ships on `cli-v3.2.0`)

- Runs on **PhoenixmlDb.XQuery 3.2.0** and **PhoenixmlDb.Xslt 3.2.0**, so it includes the changes
  above and `fn:transform` from a query gets the 3.2.0 XSLT engine. Includes the fixes for
  GHSA-v27x-ffg3-3wqq and GHSA-rq84-6mj7-vqww.
- **JSON sources** (#391): a `.json` source is its map or array, and it is the context item when
  it is the first source. A directory source also loads its `*.json` files: `collection()` gives
  the documents, then the JSON items. Input on stdin that starts with `{` or `[` is read as JSON.
- **A source that cannot be loaded is an error** (#391): `Error: Cannot load source '<s>':
  <reason>` on one line, exit code 1. A stack trace only with `--verbose`. **Breaking:** 3.1.0
  writes a warning for a missing source and then gives XPDY0002 with exit code 3. A script that
  tests for exit code 3 must change.
- An empty element in indented output is `<e/>` (#392).

## 3.1.0 — 2026-11-12

A security update for hosts that compile or run untrusted queries, and a new opt-in execution limit.
Requires PhoenixmlDb.Core 2.6.0.

### New: a limit on the length of a built string

`QueryExecutionLimits.MaxStringLength` (`int?`, default `null`: no limit) sets the longest string,
in UTF-16 code units, that one operation may build. An operation that goes past it fails with
`FOER0000`, the code of the other execution limits; a query can catch it with `try`/`catch`.

- It applies to `fn:concat`, `fn:string-join`, the `||` operator, string constructors,
  `fn:codepoints-to-string`, `fn:replace`, `fn:serialize`, `fn:xml-to-json`, `fn:upper-case`,
  `fn:lower-case`, `fn:encode-for-uri`, `fn:escape-html-uri`, `fn:iri-to-uri`,
  `fn:normalize-unicode`, and the text that node constructors join.
- `fn:string-join`, `fn:replace`, string constructors and node constructors stop before the
  string passes the limit, so they do not allocate the full string.
- The limit is per string, not per query. `MaxResultItems` limits materialized sequences.
- `QueryExecutionContext.CheckStringLength(long)` applies the same limit in host code and
  extension functions.

A time limit alone cannot stop an expression that builds a very large string from no input. A
host that runs untrusted queries sets both.

### Security: import location hints with no base URI (GHSA-52r3-6pq9-42m5)

Only hosts that compile queries from untrusted parties are affected.

- **A relative import location hint with no base URI is not resolved against the working
  directory.** In a query compiled with no base URI:
  - `import schema ... at 'x.xsd'` gives XQST0059, with and without a `ResourcePolicy`. Under a
    policy whose file roots hold the working directory, 3.0.0 resolves the hint against the
    working directory and reads the file there.
  - `import module ... at 'm.xqm'` gives XQST0059, with and without a `ResourcePolicy`. 3.0.0 reads
    `m.xqm` from the working directory: with no policy, and under a policy whose file roots hold
    the working directory.

  With a base URI, a relative hint resolves against it. A host that compiles a query with no
  base URI and imports a module or schema from the working directory by a relative hint gives the
  working directory as the base URI (`CompilationOptions.BaseUri`). The `xquery` CLI does this.
  A location that the host maps (`ExternalModuleLocations`, `ExternalModules`) or supplies through
  its resource resolver does not change.

### Also in this release

- **A prefixed name parses in linear time** (#363): a query with 10,000 calls such as `fn:abs(1)`
  compiles quickly.
- **A sequence of long paths compiles** (#360): the sum of the cardinality estimates is clamped,
  so the cost model does not overflow.
- **The library builds with .NET SDK 10.0.401 and later** under warnings as errors: three
  `default(T)` expressions that IDE0034 reports are simplified. No compiled code changes.

### `xquery` CLI (ships on `cli-v3.1.0`)

- Runs on **PhoenixmlDb.XQuery 3.1.0** and **PhoenixmlDb.Xslt 3.1.0**, so it includes the
  fixes above and `fn:transform` from a query gets the 3.1.0 engine.
- Includes the fix for GHSA-52r3-6pq9-42m5 (see above).

## 3.0.0 — 2026-11-02

XPath mode, schema-aware function results and types, bounded schema fetches, tail calls, and a
large drop in QT3 failures. QT3: 31 failing of 31,325 (2.9.0: 207 of 31,331). The count includes
corrections to the test harness as well as engine changes, and 5 Unicode cases that depend on
another Unicode version are skipped. Requires PhoenixmlDb.Core 2.6.0.

### Security: deeply nested or chained expressions with untrusted queries (GHSA-9qvr-vjmg-m3pf)

Only hosts that compile or evaluate queries from untrusted parties are affected. A deeply nested
or long chained expression compiles and evaluates within the thread's stack and in linear time, or
raises XPDY0130. In browser WebAssembly and WASI, which cannot start a thread, a deep evaluation
continues on the current stack as in 2.9.0, and the workarounds of the advisory still apply. See
[GHSA-9qvr-vjmg-m3pf](https://github.com/phoenixmldb/phoenixmldb-xquery/security/advisories/GHSA-9qvr-vjmg-m3pf)
for the details and workarounds.

### Breaking — read this before upgrading

No public type or signature is removed or changed. These behaviour changes can affect a host:

- **`E => f(A)` parses to the function call `f(E, A)`**: a `FunctionCallExpression`, or a
  `DynamicFunctionCallExpression` when `f` is a variable or an expression. The parser makes an
  `ArrowExpression` only for the thin arrow `->`, and its `IsThinArrow` is always true. Code that
  walks the AST and looks for `ArrowExpression` to find `=>` must look for the call.
- **XPDY0130 for an expression nested too deeply for the thread's stack.** A caller can catch it.
  A deep chain of arithmetic, comparison, `and`, `or` or `||` operators does not raise it: its
  evaluation continues on a new stack. Chains of predicates, `!` maps, unary operators, lookups
  and FLWOR clauses can raise it on a small stack. The parser needs a stack of at least 768 KB.
- **`CostModel.EstimateCardinality` keeps each result per `CostModel` instance.** Do not use one
  instance from more than one thread at the same time. A change in `IContainerStatistics` after
  the first estimate does not change the kept results. The library makes a new `CostModel` for
  each query plan.
- **`XQueryExpressionRewriter.Rewrite` and `XQueryExpressionWalker.Walk` can continue on another
  thread when the stack is low.** A subclass that keeps per-thread state (`[ThreadStatic]`) in its
  `Visit` methods can see a different thread during a deep walk.
- **A nested `load-xquery-module` (depth more than 1) runs on a new 16 MB stack**, so the limit of
  64 nested loads gives FOQM0003 on any thread stack size.
- **FODC0005 for a colon in the first segment of a relative `fn:doc` reference** (#340), for
  example `doc('2026-01-02T10:30.xml')`. Such a name is not a valid relative URI. A stored
  document with such a name cannot be read with `doc('name')`; start the reference with `./`
  (`doc('./2026-01-02T10:30.xml')`).

### API

- **XPath mode: `CompilationOptions.XPath` and `XQueryParserFacade.XPath`** (#328). The text is
  parsed as an XPath 3.1 expression. XQuery-only syntax (prolog, FLWOR clauses beyond one `for` or
  `let`, positional and typed bindings, `switch`, `typeswitch`, `try`/`catch`, update expressions,
  `validate`, extension and ordered expressions, constructors, string constructors, annotations)
  is XPST0003. `<` is always an operator, string literals are verbatim, line endings are not
  normalized, and the namespace axis is available. The default is off, and XQuery behaviour does
  not change.
- `XdmSequenceType.OptionalNumeric` (#330).

### Schema fetches and locations

- **A schema fetch is bounded, and a timeout is XQST0059** (#348). With no `ResourcePolicy`, a
  schema location is read through the engine's HTTP client, which gives up on a connect after
  10 s. A timeout is reported as XQST0059 from `Compile`, and the schema provider is released.
- **A schema location is resolved as a URI** (#265): a location with a scheme that is not a URI is
  not read as a path, and with no `ResourcePolicy` a schema hint is not made absolute against the
  working directory. Under a `ResourcePolicy`, see 3.0.1.

### Deep trees

- **A query that builds a deeply nested tree does not end the process** (#301). A constructed
  element copies its descendants with an explicit stack. `fn:serialize`, the result serializer
  (xml, adaptive, json, html, xhtml), `fn:deep-equal`, `fn:base-uri` and copy-modify continue on a
  16 MB thread when the stack is short. `validate {}` over such a tree raises a catchable
  `InsufficientExecutionStackException`.

### Types and function conversion

- **`fn:analyze-string` results carry the types of their schema** (#345) when the schema provider
  can take the built-in F&O schema; otherwise they stay untyped. A carriage return in the text
  survives.
- **`element(*, xs:numeric)` and `attribute(*, xs:numeric)` match nodes of a numeric type** (#346).
- **`element(*, U)` is a subtype of `element(*, V)` in a function type only if U derives from V**
  (#342), when a schema provider is present.
- **A function result of a schema type casts an untyped value through the schema** (#343), so a
  union tries its members in order.
- **`fn:abs`, `ceiling`, `floor`, `round` and `round-half-to-even` return `xs:numeric?`** (#330).
  The two-argument forms take `xs:anyAtomicType?`, and the result keeps the argument's type.
- **Node arguments of atomic-typed parameters are atomized** (#306). `escape-html-uri`,
  `encode-for-uri` and `iri-to-uri` accept nodes; `escape-html-uri` and `iri-to-uri` encode by code
  point. `fn:id` splits each string value into IDREFs.
- **An xs:string parameter takes a string, an untyped value or an xs:anyURI** (#317, #332). A
  number, boolean, date, time, duration, g* value or QName is XPTY0004.
- **An untyped value that does not cast raises the cast's error** (#321): `local:f(<a/>)` for an
  xs:boolean parameter is FORG0001.
- **List-typed nodes** (#305): a list of xs:QName keeps each item's namespace, and a general
  comparison compares each item.
- **A string is whitespace-collapsed before a cast to a non-string type** (#307).
- **An integer wider than 64 bits casts to xs:double and xs:float** (#319).
- **A double zero keeps its sign, and an xs:decimal zero has none** (#323). The optimizer folds
  `0 * x` and `x + 0` only where the result is exact.
- **Value equality compares xs:QName by namespace URI** (#338): `index-of`, `distinct-values` and
  the other value-equality functions.
- **`fn:deep-equal` treats a one-item sequence member as its item** (#333).
- **A validated tree's string values leave out the dropped whitespace** (#331).

### Error codes

- XPST0008 for a prolog variable in its own initializer; a cycle through a function stays XQDY0054
  (#325).
- XPST0081 for an undeclared prefix in a literal computed-constructor name (#312) and in a declared
  variable's name (#337).
- XQST0040 for two direct attributes with one expanded name (#322).
- XQST0022 only for a real enclosed expression in a namespace declaration; `{{` and `}}` are
  literal braces (#311).
- XQST0034 for a function named like an imported schema type's constructor (#335).
- XQST0052 for a cast to a type outside the in-scope schema types, reported at compile time (#341).
- XQTY0105 for a function item in element or document content (#326).
- XPST0003 for `validate` or an extension expression at the start of a postfix, path or simple map
  expression without parentheses (#344). **Queries that write `validate { … }/@a` need parentheses.**
- FOAR0001 for `INF idiv 0` (#313); FOAR0002 for a decimal sum out of range in `fn:avg` (#324);
  FOAY0002 for a negative `array:subarray` length, with the end check in `long` (#316).
- FODC0005 for a colon in the first segment of a relative `fn:doc` reference (#340).
- FOJS0005 for `json-to-xml` with `validate` and `duplicates="retain"`; `duplicates` defaults to
  `reject` with `validate` (#334).
- FOUT1190 for undecodable `fn:unparsed-text` content with no encoding named, and XPTY0004 for a
  non-string encoding (#308).
- XPTY0004 for an atomic lookup node in `fn:id` and `fn:element-with-id` (#309).

### Other behaviour

- **`fn:normalize-unicode` supports `FULLY-NORMALIZED`** (#339).
- **A document node without exactly one root element serializes as a fragment** (#318):
  `document{<a/>, <b/>}`.
- **`format-number` in a library function uses that module's decimal format first** (#336).
- **Each closing brace matches the brace it closes** (#320), for an enclosed expression nested in
  `document { }` in element content.
- MessagePack 2.5.307 in the language server, for GHSA-qhrr-8q5h-9q3h (#272).

### Also in this release

- **A string walked by a recursive function is linear** (#296, with tail calls): an argument
  `substring($s, 2)` to a declared function whose parameter is untyped or `xs:string` is passed
  as a slice of the string, not a copy of its rest. A 50,000-character walk is much faster and allocates
  much less. Tail calls are also open to a host's own functions (the XSLT engine's
  stylesheet functions); a call never crosses from one kind to the other.

- **Tail calls of declared functions** (#296). A call to a declared function in tail position of
  a declared function's body (the body; the branches of `if`, `typeswitch` and `switch`; the
  return of a FLWOR of `let` clauses only; an arrow call there) runs as the caller's next
  iteration instead of nested, when the callee has the caller's declared return type. Tail
  recursion, direct or mutual, is no longer limited to a depth of 1,000 (FOER0000): a million
  iterations run. Recursion whose result is used after the call keeps the limit.
  An infinite tail recursion now runs until it is cancelled, as a loop does. QT3
  numberformat121, numberformat122.

- **The descendant axes allocate one stack per walk, not one iterator per node** (xquery#294).
  `iso_svrl_for_xslt2` over one validator: allocation and time lower; output unchanged.

- **A query context can be reset and used again** (internal, for hosts): `ResetForReuse`
  returns it to the state of a new one, and a context an inline function item keeps is marked
  and never reset. The XSLT engine uses it to evaluate its XPath expressions without a new
  context each (xquery#294). No public API changes.

- **`if`, arithmetic and value comparisons are evaluated synchronously** where their operands
  allow it, so an expression containing one no longer leaves the synchronous path (each
  evaluation allocated an async iterator per operator). W3C evaluate-010, which evaluates
  `if (position() mod 7 = 0) then $a else $b` 100,000 times: faster warm, with lower
  allocation. Results unchanged.

- **Character map keys are one character, and are checked as the source requires.** From a map, a
  key that is not a string (an `xs:QName`) is XPTY0004 and a longer string SEPM0016; from an
  `output:serialization-parameters` element, a `character` that is not one character makes the
  element invalid, SEPM0017. A supplementary character (a surrogate pair) is one key, and is
  mapped. QT3 serialize-xml-023, -023b, -139, -139b.

- **A constructor function item carries its signature** (XPath 3.1 §3.14.2): `xs:T#1` is
  `function(xs:anyAtomicType?) as xs:T?`, and for a list type returns its item type's sequence
  (`xs:NMTOKENS#1` returns `xs:NMTOKEN*`; a schema list type of integers, `xs:integer*`). It was
  `function(item()?) as item()`, so `let $f as function(xs:anyAtomicType) as xs:NMTOKEN* :=
  xs:NMTOKENS#1` was refused. A list type is cast to only from one `xs:string` or
  `xs:untypedAtomic`: `xs:ENTITIES(xs:anyURI("abcd"))` and a sequence of two strings are
  XPTY0004. QT3 CastAs-ListType-17..19, -26, -27.

- **An unprefixed type name in `element()` and `attribute()` tests is in the default namespace for
  elements and types** (XQuery 3.1 §3.1.1), which `import schema default element namespace` and
  `declare default element namespace` set. It was read as an xs type: `element(*, restrictedType)`
  raised XPST0008, or as a step matched nothing. A built-in type name keeps reading as one. QT3
  ForExprType026..041, step-expr-si-1..3.

- **`fn:substring` of a string held as a slice costs no copy** (#287). An internal string slice
  (`StringSlice`) shares the characters of the string it was taken from; `fn:substring`,
  `fn:string-length` and `fn:starts-with` read one without making its string, and every other
  reader of a variable gets the string. Slices are made only by the XSLT engine, for a template
  parameter bound to `substring(...)` (see the XSLT release notes); a query never sees one. No
  public API changes.

- **`count` and `subsequence` of a range are computed from its bounds.** `count(1 to N)`,
  `count(subsequence(a to b, ...))` and `subsequence(a to b, ...)` no longer generate the integers
  before the slice, so `count(subsequence(1 to 3000000000, 2147483648))` returns 852516353 instead
  of stopping at the materialization limit (FOER0000). QT3 cbcl-subsequence-010..014.

- **A year outside 1..9999 survives `fn:dateTime` and the component functions.** `fn:dateTime`
  dropped the year it holds apart from the .NET date, so `-0012-12-03` combined into
  `0004-12-03`; and `year-from-date` and the other twelve component functions parsed an untyped
  argument, or a node, as a .NET date, which refused `-0012-12-03`. An untyped argument is now cast
  by the XSD type's own parser, and a node atomized first.

- **`schema-element(N)` follows XSD 1.1 substitution groups**: an element in several groups is a
  member of each (with PhoenixmlDb.Core's change), an abstract element is a member of none, and a
  nilled element matches only where the declaration of its name is nillable (XPath 3.1 §2.5.5.3).
  `ISchemaProvider` gains `IsNillableElementDeclaration`, with a default that says true. QT3
  substitution-020..025.

- **A kind test as the node test of a step is schema-aware**: `document-node(element(N))` and
  `document-node(schema-element(N))` test the document element (the inner test was not applied, so
  the step selected every document), and `element(*, T)` / `attribute(*, T)` match a validated node
  of type T or one derived from it (only the untyped types were known). The prefix of the element
  test inside `document-node()` is resolved as a step's is. W3C XSLT validation-1401.

- **An untyped element does not match `schema-element(N)`, nor an untyped attribute
  `schema-attribute(N)`**, even where N is declared with xs:anyType or xs:anySimpleType, from which
  the untyped types derive (spec bug 10065). They matched such a declaration. W3C XSLT
  validation-1001, with `input-type-annotations="strip"`.

- **`fn:deep-equal` of two validated elements respects their types' content** (F&O 3.1 §14.2.1):
  elements whose types have different content varieties (simple, element-only, mixed, empty) are
  not equal, and two of simple content compare their typed values. Their text and children were
  compared, so `xs:integer` 2012 equalled `xs:gYear` 2012. QT3 K2-SeqDeepEqualFunc-36, 38, 39, 42.

- **A cast to a schema list type whose item type is a union with an xs:QName member casts each
  token with the query's prefixes**: `'a b xs:integer' cast as s:sensitiveList` gives two NCNames and
  a QName. The list was kept whole, and a union with such a list as a member refused the value.
  `SchemaSimpleType` gains `ListItemType`. QT3 CastAs-UnionType-28..32, CastAs-ListType-21.
- **`Q{uri}local` names a type of the schema for that namespace**, as a prefix bound to it does. It
  was looked up by its local name among the built-in types, so `Q{urn:s}u` was "not a recognized
  type" and `Q{urn:s}string` was taken for xs:string.

- **A member type derives from a union only when the union is pure** (XPath 3.1 §2.5.2, §2.5.6.1):
  not from a union of list types, nor one with facets. An element of one list type matched
  `element(*, U)` for U the union of two list types. W3C XSLT match-197.

- **A node passed for a parameter of type `xs:anyAtomicType` is atomized** (XPath 3.1 §3.1.5.2): an
  element validated as xs:integer gives an xs:integer, an untyped one an xs:untypedAtomic. The
  coercion of arguments skipped that type, so the node itself was bound. QT3 FunctionCall-005/007.
- **An xs:untypedAtomic value for the xs:QName parameter of `fn:local-name-from-QName`,
  `fn:namespace-uri-from-QName` and `fn:prefix-from-QName` is XPTY0117**: it is not cast to a
  namespace-sensitive type. It was XPTY0004. QT3 FunctionCall-018/041, LocalNameFromQNameFunc015a,
  NamespaceURIFromQNameFunc015a.

- **`document-node(element(...))` and `document-node(schema-element(N))` test the document element
  as an item**: its namespace, its type, and the substitution group of N. The inner test of
  `document-node(schema-element(N))` was not applied, so every document matched it, and
  `document-node(element(N, T))` compared the local name of the element only. W3C XSLT match-185,
  with the XSLT change.
- **A prefix that the host binds (`CompilationOptions.StaticNamespaces`) is known while the query is
  parsed.** A name the parser resolves itself, as in `schema-element(j:array)`, was looked for in no
  namespace when only the host bound `j` (XPST0008). A prolog declaration of the prefix still wins.

- **An element validated against a type has that type when the schema declares its name with
  another type.** Validation by type does not use the element's declaration, but the annotating
  parse assessed the element by it and refused the type, so the element stayed untyped (an XSLT
  `<e xsl:type="xs:string">` of a declared `e`). W3C XSLT match-220 and match-221, with the XSLT change.
- **Arithmetic on an xs:boolean, xs:anyURI, xs:hexBinary or xs:base64Binary is XPTY0004.** A boolean
  was taken as 1 or 0 (`1 + true()` was 2), and the other three escaped as a .NET `FormatException`
  or `InvalidCastException`. XPath 1.0 compatibility mode still converts its operands to numbers.
- **The grammar parses the operators from `or` to `cast as` with two left-recursive rules** (#401),
  not one rule per precedence level. Each operand went through seventeen nested rules, and the
  parse tree had a node for each. For a generated Schematron validator of 2.3 MB, an XSLT compile
  now allocates less and takes less time. Precedence, and the
  XPST0003 for a second comparison, range, cast, castable, treat or instance of on one operand
  without parentheses, are as before.
- **A parse-tree node's child list starts with room for one child** (#401). The grammar's precedence
  chain gives most nodes one child, and each list made an array of four. For a generated Schematron
  validator of 2.3 MB, an XSLT compile now allocates less.
- **Queries and XPath expressions are parsed in two stages** (#401): SLL prediction first, and full LL
  with error reporting only for input that SLL cannot parse. For a generated Schematron validator of
  2.3 MB, an XSLT compile now allocates less. With the string-literal lexer
  change it allocates less still, and the compile takes less time. Syntax errors are
  reported as before.
- **String literals are lexed from the lexer's DFA cache** (#401). A predicate in the string-literal
  rule (`{AllowRawAmpersand}?`) kept every string literal out of the cache, so each character was
  matched by ATN simulation. For a generated Schematron validator of 2.3 MB, an XSLT compile now
  allocates less and takes less time. A bare `&` in an XQuery
  string literal is still XPST0003; the error now gives the position of the `&`.
- **The input document can be validated before a query runs** (#267): `QueryEngine.InputValidation`
  and `XQueryFacade.InputValidation` (strict or lax), and `--validation strict|lax` (also
  `--val:strict`, `--val:lax`) on the `xquery` command (package `xquery4`). The context item, when it is a document or an
  element, is validated as `validate { . }` would, against the schemas the query imports and the
  other schemas of the schema provider; the query and `$input` then see the typed node. An invalid
  input is XQDY0027; with strict validation, an element with no top-level declaration is XQDY0084.
  Without the setting the input stays untyped, as before.
- **A type derived from `xs:NOTATION` makes an `xs:NOTATION`.** Its constructor function made a
  value of the type that was not an `instance of xs:NOTATION`. A QName or a NOTATION now casts to a
  NOTATION type (XPath 3.1 §19.1); it was "Cannot cast xs:QName to Notation". QT3 notation-cast-3;
  W3C XSLT notation-0002, 0003, 0401-0404.
- **A partial application of a resource function runs as the module that made it**, as a named
  reference already did: `json-doc(?)` made in a library module and called from the main module
  resolved its location against the main module's base URI, and `ResourceRequest.ModuleUri`
  named the main module.
- **`fn:transform` turned off by the resource policy raises FOXT0004** ("the XSLT
  transformation has been disabled", F&O 3.1); it raised FOXT0001, which means no suitable
  XSLT processor.

### `xquery` CLI (ships on `cli-v3.0.0`)

- Runs on **PhoenixmlDb.Xslt 3.0.0**, so `fn:transform` from a query gets the 3.0.0 engine.
- `--validation strict|lax` validates the input document before the query runs (#268), and a
  document node without exactly one root element is written as a fragment (#318). See above.

## 2.9.0 — 2026-10-15

Schema-aware typing continued, module base URIs, an implicit-timezone setting, and a faster
`group by`. QT3: 207 failing of 31,331 (2.8.0: 251). Requires PhoenixmlDb.Core 2.5.0.

### API

- **The implicit timezone is a setting of the query**: `QueryEngine.ImplicitTimezone`, or
  `QueryExecutionContext.ImplicitTimezone` for one execution. It is the timezone a date, time
  or dateTime with none of its own is taken to be in (comparison, arithmetic, `order by`,
  `group by`, `distinct-values`, `min`, `max`, `adjust-*-to-timezone`), and the timezone of
  `current-dateTime()`, `current-date()`, `current-time()` and `implicit-timezone()`. Unset,
  it is the timezone of the machine as before, so nothing changes for a host that does not use
  it; `TimeSpan.Zero` gives the same answers on every machine. Queries that run at the same
  time each have their own. Needs the Core release that has `PhoenixmlDb.Xdm.ImplicitTimezone`.
- **`order by` compares dates, times and durations by value.** They were ordered as the text
  of each value: `P10D` before `P9D`, and a dateTime with no timezone before the same one with
  `Z` in every timezone.
- **`eq` on `xs:gYear`, `xs:gYearMonth`, `xs:gMonth`, `xs:gMonthDay` and `xs:gDay` uses the
  implicit timezone** for a value with none. UTC was taken, whatever the implicit timezone.
- **A host can turn `fn:transform` off**: `ResourcePolicyBuilder.AllowTransformFunction(false)`,
  read back as `ResourcePolicy.AllowTransformFunction`. It is on unless turned off, in every
  preset and with no policy at all, so nothing changes for a host that does not use it. Turned
  off, every way to call the function (by name, through a function item, `function-lookup`,
  partial application, `fn:apply`) fails with FOXT0001 before the options are read, and
  `function-lookup` does not find the function. A function of this kind implements
  `IHostGatedFunction`.
- **A schema provider is told which module imports a schema**: `ISchemaProvider.ImportSchema` and
  `AddSchemaText` have overloads that take the importing module's URI, and `XsdSchemaProvider`
  passes it to the host's resolver as `ResourceRequest.ModuleUri` with each schema document it
  asks for. Each overload defaults to the form without the module.
- **A schema provider can know the schema of the XML namespace**:
  `new XsdSchemaProvider { KnowsXmlNamespace = true }`. A schema may import that namespace with
  no `schemaLocation` (XSD 1.0 §4.2.6.2); System.Xml knows `xml:lang`, `xml:space` and
  `xml:base` of itself and not `xml:id`, so a schema with `ref="xml:id"` did not compile. Such a
  provider still takes a schema imported from files from `XsdSchemaProvider.ImportCache`. Off
  by default.
- **The host's resolver is told which module asks** (#227): a document, a text or a module that
  a query asks for comes to the resolver with `ResourceRequest.ModuleUri`, the module the
  request is written in.

### Modules

- **A library module has its own static base URI** (#223). `static-base-uri()` and a relative
  URI in a library module used the base URI of the main module.
- **An expression that a host language embeds can carry the location of its module** (#230):
  `XQueryExpression.EmbeddedInModule`. The compiler of the host language sets it (an XPath
  expression in an XSLT stylesheet), and the engine reports it to the resolver as
  `ResourceRequest.ModuleUri`.

### Schema-aware queries

- **`fn:distinct-values` of validated nodes compares their typed values**: `1.0` and `1` of
  type `xs:decimal` are one value, NOTATION values with different prefixes for one namespace
  are one value, and each item of a list counts. The string values were compared.
- **`attribute(name)` with an unprefixed name matches an attribute in no namespace only**; an
  attribute of that local name in any namespace matched.
- **An `xs:unsignedLong` above the range of `long` keeps its type**; it was a bare
  `xs:integer`, so `xs:unsignedLong('18446744073709551615') instance of xs:unsignedLong` was false.
- **`XsdSchemaProvider.DeclaringEntities(names)`** (new): validates as if the document's DTD
  declared those entities. A value of type `xs:ENTITY` names a declared entity, and the
  validating parse reads no DTD, so every such value was "Reference to an undeclared entity".
- **The typed value of a node of a NOTATION type is an `xs:NOTATION`**, an instance of its own
  type and not of `xs:QName`; no value was ever an instance of `xs:NOTATION`.
- **`fn:data`, `fn:sum`, `fn:avg`, `fn:min` and `fn:max` of nodes of a list type take each
  item of their typed values**; each node gave the whole list as one value, so
  `count(data($nodes))` counted nodes and `max` failed as "not orderable".
- **A validated element of a type with element-only content has no whitespace text
  children** (XDM 3.1 §6.2.3); they were kept. Whitespace in mixed and simple content stays.
- **An element of a union type matches `element(*, U)` and `schema-element(N)`.** Since XPath
  3.0 a node whose annotation is a member type of the union U matches `element(*, U)`; an
  element of a union type is annotated with the member its value matched, and matched
  neither. Unions within unions count too.
- **A validated attribute matches `attribute(*, T)` for a type it derives from**, as an element
  does, and every atomic type matches `xs:anyAtomicType`. Only the untyped hierarchy was known
  for attributes.
- **`schema-element(N)` with no prefix**, in a host language's expression, is in the host's
  default namespace for elements (`xpath-default-namespace` in XSLT).
- **An element is validated without the constraints on a document as a whole.** `validate` of
  an element, and `ISchemaProvider.ValidateXmlFragment`, refused an element that had the same
  ID twice or an IDREF to no ID; those constraints are for a document (XQuery 3.1 §3.21.2).
  New: `ISchemaProvider.ValidateElementAndAnnotate`.
- **A date with a negative year, or a year of more than four digits, is valid.** System.Xml
  reads a date into a DateTime, which has neither, and reported `-0055-10-10` as an invalid
  `xs:date`; a document with such a date in an `xs:date`, `xs:dateTime`, `xs:gYear` or
  `xs:gYearMonth` did not validate. XML Schema allows them.
- **`validate type T { … }` validates against the type.** The type was not used: the element
  was validated by its declaration, and an element with no declaration passed with any content
  and stayed untyped. The element is now validated against `T` whatever is declared for its
  name, and the result has the type annotations of `T` and of its content. The same holds for
  `ISchemaProvider.ValidateXml`, `ValidateXmlFragment` and `ValidateAndAnnotate` with a type
  name, which XSLT uses for its `type` attribute. QT3: 213 failing (was 222).
- **The same in a kind test**: `element(*, moneyType)` and `attribute(*, T)` with a type name
  that has no prefix, in an expression of a host language, name a type in the default
  namespace for elements and types. It was XPST0008 "unknown schema type".
- **Each element of a fragment is validated against the type** by
  `ISchemaProvider.ValidateXmlFragment` with a type name; more than one element was refused.
- **A type name with no prefix, in an expression of a host language, can name a type of an
  imported schema**: it is a type in the default namespace for elements and types, which the
  host gives (in XSLT, `xpath-default-namespace`, or no namespace). `'7' castable as small`
  was XPST0051 for a type `small` of a schema with no target namespace.
- **A kind test in an expression of a host language takes its prefixes from the host**:
  `schema-element(o:order)`, `schema-attribute(o:a)`, `element(*, o:orderType)` and
  `attribute(*, o:t)` with a prefix that the stylesheet binds. The declaration was looked for
  in no namespace, so `instance of schema-element(o:order)` was false for every element in
  XSLT, and a prefixed type name in `element(*, T)` was XPST0081.
- **A pattern facet of an imported schema counts characters by code point** (#231): `.` and a
  character class match one character outside the Basic Multilingual Plane, where they matched
  half of one. Needs the Core release that follows 2.4.0.
- **The length facets of a string type of an imported schema count characters** (#238):
  `length`, `minLength` and `maxLength` counted UTF-16 units, so `maxLength="1"` refused one
  character outside the Basic Multilingual Plane. The message of a value that is refused is the
  same as before. Needs the Core release that follows 2.4.0.
- **A nilled element atomizes to the empty sequence** (#236). An element validated with
  `xsi:nil="true"` gave the value of its type for the empty string, or an error where the
  empty string is not a value of the type.
- **A schema type is carried through in three more places** (#237): an item of a list of
  unions has the value of the first member type its text is valid for, where it stayed
  `xs:untypedAtomic`; a union with a built-in list type as a member (`xs:IDREFS`,
  `xs:NMTOKENS`, `xs:ENTITIES`) casts to it; and a variable or a context item declared as
  `schema-element(N)` accepts a validated element of that declaration.
- **`schema-element()`, `schema-attribute()` and `namespace-node()` are node types** (#233).
  A parameter declared as `schema-element(N)` was taken for an atomic type and its argument
  was atomized (FOTY0012 for an element with element-only content). The same holds for a
  declared return type, a typed `for` binding and a typed grouping key. A declared
  `schema-element(N)` return type is now matched against the schema: the name, its
  substitution group and the type annotation.

### Functions and errors

- **`file:/abs/path` is a file URI** (#229): `doc`, `doc-available` and `json-doc` threw
  `UriFormatException` for it.
- **The error of the specification where the runtime's own exception came out** (#241). A
  function of the wrong arity given to `for-each`, `filter`, `array:for-each`, `array:filter`,
  `fold-left` or `fold-right` is XPTY0004. `array:head` and `array:tail` of an empty array, and
  an array called with an index too large for an integer, are FOAY0001. An arity too large in
  a named function reference is FOAR0002. A function item as an argument of `concat` is
  FOTY0013.

### Performance

- **`group by` finds the group of a tuple by the hash of its key** (#232). Each tuple was
  compared with every group so far, so a grouping into many groups took time in proportion to
  the square of their number. It also obeys cancellation while it groups.
- **A child step from nodes that are in document order does not sort its result, and a
  predicate that is one comparison or one function call is evaluated without an iterator**
  (#239). Results are the same.

### `xquery` CLI (ships on `cli-v2.9.0`)

- Runs on **PhoenixmlDb.Xslt 2.9.0**, so `fn:transform` from a query gets the 2.9.0 engine.

## 2.8.0 — 2026-10-09

The shared schema layer and schema caching; resource-policy security fixes. QT3: 251 failing of
31,331 (2.7.0: 257). Requires PhoenixmlDb.Core 2.4.0.

### Security: resource policy bypasses and host information disclosure with untrusted queries (GHSA-g2xr-r7jg-2v33)

Only hosts that evaluate queries from untrusted parties under a `ResourcePolicy` are affected.
Every HTTP redirect is now authorized against the policy, documents included with XInclude are
read under the policy of the including document, a refusal names only the location as the query
wrote it, and a relative base URI declaration is not resolved against the working directory under
a policy. See [GHSA-g2xr-r7jg-2v33](https://github.com/phoenixmldb/phoenixmldb-xquery/security/advisories/GHSA-g2xr-r7jg-2v33)
for the details and workarounds.

### Schemas

- **`XsdSchemaProvider` reads schemas through the shared schema layer** (PhoenixmlDb.Core). Changed
  behaviour to check on upgrade:
  - an `xs:include`, `xs:import` or `xs:redefine` that cannot be read fails the load (`XQST0059`);
    it used to be skipped;
  - a schema document with a DOCTYPE is refused;
  - schema text with no base URI does not resolve a relative `schemaLocation` against the current
    directory; use `AddFromString(namespace, text, baseUri)`;
  - a schema that requires XSD 1.1 says so, naming the document and the constructs (#217).
- **Schemas imported by `import schema` are compiled once and shared**
  (`XsdSchemaProvider.ImportCache`). Providers that import the same files share one compiled
  schema set, and a changed schema file or included file is seen by the next query. A query
  importing a 705 KB schema is much faster than before.
- **An atomic value keeps its schema-defined type**: a value from a cast, a constructor function
  or a validated node. `t:size('8') instance of t:size` is true.

### Other changes

- A cancelled query does not start a regex or pattern-facet match (#205).
- The `xquery4` CLI writes `xmlns=""` for an element in no namespace inside a default namespace
  (#105); it ships on `cli-v2.8.0`.

### API

- New: `JsonXmlConverter` (`ToXml`, `ToXmlText`) with `JsonToXmlOptions`; `XsdSchemaProvider(CompiledSchema)`,
  `XsdSchemaProvider.Catalog`, `XsdSchemaProvider.ImportCache`; `ISchemaProvider.AddSchemaText` and
  `ISchemaProvider.IsSchemaSimpleTypeDerivedFrom` (default implementations; custom providers
  compile unchanged); `XQueryParserFacade.Parse(string, Func<string, string?>)`.

### `xquery` CLI (ships on `cli-v2.8.0`)

- Runs on **PhoenixmlDb.Xslt 2.8.0**, so `fn:transform` from a query gets the 2.8.0 engine and its
  security fixes.
- Writes `xmlns=""` for an element in no namespace inside a default namespace (#105).

## 2.7.0 — 2026-10-07

Schema-aware typing: a validated node now carries its schema type through atomization, type
tests, casts and `fn:idref`. QT3 goes from 427 to 257 failing of 31,331. Requires
PhoenixmlDb.Core 2.2.0.

### Security: limits and resource policy with untrusted queries (GHSA-6whf-hvfp-757r)

Only hosts that evaluate queries from untrusted parties are affected.

- A module loaded with `fn:load-xquery-module` runs inside the caller's limits, cancellation
  token and host function replacements. It ran with none of them.
- `RegexMatchTimeout` now bounds XSD `pattern` facets in casts, `validate` and schema loading.
  New `CompilationOptions.RegexMatchTimeout` and `XsdSchemaProvider.PatternMatchTimeout` for
  schemas imported at compile time.
- Module import chains and nested `fn:load-xquery-module` calls are capped at 64 deep
  (`XQST0059`, `FOQM0003`) and schema nesting at 512; `fn:parse-xml` is linear in nesting depth,
  can be cancelled, and does not need a deep stack (it stopped the process on Windows' 1 MB
  stack).
- `XsdSchemaProvider.Add` / `AddFromString` take a resource policy for the schema's own
  includes and imports.
- New `IResourceResolver.ResolveContent` and `SuppliesAllContent`: a host can supply the
  content of modules, schemas, documents, JSON and text itself, which removes the gap between
  authorising a location and opening it.

Not fixed: when the host neither refuses a location nor supplies its content, check-then-open
remains.

### Schema-aware typing

- **A validated node atomizes to its typed value.** `data()` of a node a schema types as
  `xs:integer`, a schema-defined restriction, a list or a union gives values of that type, and
  operators and comparisons see them. A node whose type has element-only content has no typed
  value (`FOTY0012`).
- **Validated nodes are instances of their schema-defined and anonymous types**, so
  `element(*, p:T)`, `schema-element(p:e)` and `schema-attribute(p:a)` match, substitution
  groups included.
- **Casts to schema-defined types.** A list type yields its items; a union is tried member by
  member; a non-string value is checked in its canonical form.
- **`fn:idref` finds elements and attributes a schema types as `xs:IDREF` or `xs:IDREFS`**, as
  it already did for DTD-declared attributes.
- **Unprefixed type names take the default element/type namespace** of
  `import schema default element namespace`, and a library module's own prefix names the types
  of a schema it imports.

Nodes that were not validated are unaffected.

### Changed behaviour to check on upgrade

- **`validate` raises the codes the specification assigns.** `validate strict` of an element
  with no declaration is `XQDY0084`.
- **Atomizing a validated node with element-only content is `FOTY0012`.** It used to give the
  string value. `string()` is unaffected.
- **A date or dateTime outside the supported range is `FODT0001`**, not `FORG0001`
  (`xs:date('25252734927766555-07-28')`).
- **A reserved name in a named function reference is `XPST0003`**, not `XPST0017`
  (`attribute#0`, `element#1`, `if#1`).
- **`fn:unparsed-text` with a named encoding reports `FOUT1190`** for content that is not valid
  in it, and `fn:unparsed-text-available` answers false for an encoding the runtime refuses
  (`utf-7`) where it used to throw.
- **A schema import's static rules are checked first.** Binding `xml` or `xmlns` is `XQST0070`,
  a prefix with an empty target namespace is `XQST0057`, two imports of one namespace are
  `XQST0058`. Each used to be `XQST0059`.
- **An imported module file must declare the namespace it was imported for** (`XQST0059`), and
  an external variable with no value is `XPDY0002`.
- **`in-scope-prefixes()` does not give the empty prefix for an element parsed with
  `xmlns=""`** (#105).
- **`$err:code` and other qualified local variables work inside a library module.**
- **A map constructor entry whose key begins with a prefixed name keeps its whole value.**

### API

- `ISchemaProvider.HasIdrefTypedValue(XdmTypeName, string)`, default `false`, and further
  `ISchemaProvider` members, each with a default implementation. Custom providers compile
  unchanged.
- `IResourceResolver.ResolveContent(ResourceRequest)` / `SuppliesAllContent` (security, above).
- `XQueryParseException.ErrorCode` returns the code that leads the message for any error code,
  not only `XPST`/`XQST` ones.

### `xquery` CLI (ships on `cli-v2.7.0`)

- Runs on **PhoenixmlDb.Xslt 2.7.0**, so `fn:transform` from a query gets the 2.7.0 engine,
  including the GHSA-xxjq-rwpx-m5ww fixes and #314 (a string result is no longer parsed as XML).
- Known issue: the CLI's own output (`-o xml` and the default `adaptive` method) still drops
  `xmlns=""` on a parsed element inside a default namespace. `fn:serialize` and
  `in-scope-prefixes()` are correct (#105, reopened).

## 2.6.0 — 2026-10-05

Conformance and correctness work across casting, error reporting, library modules and
`fn:load-xquery-module`, plus an opt-in implementation of the Static Typing Feature.

### Security: a cancelled query stops inside regex matching and sorting (GHSA-2wrh-863w-x2m9)

A running .NET regex match cannot observe a `CancellationToken`, and the engine built every regex
with no match timeout. A pattern with catastrophic backtracking in `fn:matches`, `fn:replace`,
`fn:tokenize` or `fn:analyze-string` therefore kept running after the query was cancelled, for a
time exponential in the input. Sorts (`fn:sort`, `order by`, `array:sort`) ran to completion
before the token was seen. A host that enforces a time limit by cancelling was not protected.

- New: `QueryExecutionLimits.RegexMatchTimeout`. **It is opt-in**: the default is `null`, which
  leaves .NET's process-wide default in force, so behaviour is unchanged until a host sets it. A
  match that runs past the timeout fails with `FOER0000`, or with `OperationCanceledException`
  when the query was cancelled meanwhile.
- Sorts check the token as they run.
- A match already running still cannot be interrupted before its timeout; choose a timeout no
  longer than the latency you can accept after a cancel.

Hosts that run untrusted queries under a time limit should set `RegexMatchTimeout`.

### Changed behaviour to check on upgrade

- **`fn:format-number` rounds half to even** (F&O 3.1 §4.7.5). It rounded half away from zero, so
  `format-number(2.5, '0')` was `3` and is now `2`; `format-number(0.765, '0.00')` is `0.76`. A
  double is converted by its shortest round-trip form, so `0.1e0 + 0.2e0` keeps its 17 digits.
  PhoenixmlDb.Xslt's `format-number` is this function.
- **A non-node on the left of `/` is `XPTY0019`**, not `XPTY0020` (`$x/a` where `$x` is `1`).
  `XPTY0020` remains for an axis step whose context item is not a node (`1 ! node()`).
- **`declare boundary-space preserve` and `declare default order empty` now reach function bodies.**
  A declared or inline function ignored the first; an `order by` inside any function ignored the
  second. A query that relied on the old output changes.
- **A library function resolves names it builds at run time with its own module's prefixes**
  (`xs:QName('p:x')`, a computed element name, a `format-number` format name). They resolved
  against the importing query, silently taking its namespace when both bound the prefix.
- **An inline function atomizes a node result for an atomic return type.**
  `function() as xs:integer { <a>5</a> }` failed with `XPTY0004`; it returns `5`.
- **`xs:integer` of a large finite float or double is an exact integer**, not an error
  (`xs:integer(1e30)`), since `xs:integer` is unbounded.
- **`fn:error`'s first argument must be an `xs:QName`.** `fn:error('text')` raised an error named
  `text`; it is `XPTY0004`.
- **`fn:json-doc` decodes strictly.** Invalid UTF-8 is `FOUT1200` and a resource that cannot be
  retrieved is `FOUT1170`; both were reported as invalid JSON (`FOJS0001`).

### Added

- **The Static Typing Feature, opt-in.** `CompilationOptions.StrictTypeChecking` existed and did
  nothing. Set, the query is checked pessimistically at compile time: a value whose type is known
  not to fit is `XPTY0004`, and a path that can select nothing is `XPST0005`, even where the
  run-time value would have been fine. Off by default; an expression whose type cannot be inferred
  precisely is not judged.
- **`fn:load-xquery-module`** builds elements in the caller's node store, honours the module's own
  prolog, raises the errors F&O defines (`FOQM0002`, `FOQM0003`, `FOQM0005`, `FOQM0006`) and
  rejects an option of the wrong type (`XPTY0004`).
- `CompilationOptions.ExternalModuleLocations` matches a relative location hint by the URI it
  resolves to, as well as by the hint as written.

### Fixed

- **Library modules.** A module's default element namespace applies inside its functions (it
  never did, for ordinary `import module` too); `import schema default element namespace` sets
  the default namespace; `import module ""` is `XQST0088`.
- **Parsing.** A prefixed QName may not contain whitespace, so `map { $a : fn:abs(2) }` parses.
  An invalid direct comment (`<!--a--b-->`) or processing-instruction target (`<?xml?>`) is
  `XPST0003`. `%xq:private`, with `xq` bound to the XQuery namespace, is `%private`; it was
  rejected with `XQST0045`.
- **Casting.** NaN and ±INF to `xs:decimal` or `xs:integer` are `FOCA0002`; a value too large
  for `xs:decimal` is `FOCA0001`; `xs:long(9223372036854775808)` is `FORG0001`. As cast targets,
  `xs:anySimpleType` is `XPST0080` and an undefined or non-atomic type `XQST0052`. `castable`
  atomizes its operand, so a map or function is `FOTY0013` rather than `false`, and
  `() castable as xs:NMTOKENS?` is `true`.
- **Function coercion.** An untyped value for a parameter or result of type `xs:QName`,
  `xs:NOTATION`, or a schema type derived from them is `XPTY0117`.
- **Constructors and `validate`.** A computed element or attribute name of a type other than
  QName, string or untypedAtomic is `XPTY0004`; `validate` of something that is not one document
  or element node is `XQTY0030`.
- **`fn:analyze-string` with an invalid pattern is `FORX0002`.** It escaped as an unhandled .NET
  exception.
- **`fn:parse-ietf-date`** reports an impossible date or time (day 32, 29 February 2014) as
  `FORG0010` instead of a .NET exception.
- **`fn:serialize`** declares each name's namespace where it is written, so its output parses
  back; `fn:json-to-xml` treats U+FFFE and U+FFFF as non-XML characters; a copy/modify result
  atomizes to its text.
- **FLWOR.** The bindings of a `for` clause iterate in the order written; `count` and `while`
  clauses keep their state per execution, so a compiled plan can be run concurrently.
- `fn:resolve-uri` follows RFC 3986 §5.2 exactly; `cast as xs:dateTimeStamp` requires a timezone;
  indented serialization writes LF on every operating system.
- **XPath 1.0 compatibility mode** (used by PhoenixmlDb.Xslt for `version="1.0"`): function
  arguments and arithmetic operands get the backwards-compatible conversions, and an unavailable
  extension function is `XTDE1425`, not `XPST0017`.

### Performance

Synchronous evaluation for bounded operator trees and fewer per-step allocations: less
allocation applying a compiled Schematron validator.

### Conformance

QT3: **708 failing at 2.5.0 → 427 at 2.6.0** (98.6% of 31,331). Not all of that is the engine:

- 32 cases (708 → 676) and a further 12 were the test harness misjudging correct results: it
  ignored `xsd-version` dependencies, did not understand `<error code="*"/>`, and counted an array
  result by its members.
- The population is 11 cases smaller. The harness now declares `fn-load-xquery-module`, which
  removes 14 cases that run only on a processor without it and adds 3 that need it.

What remains is mostly schema-aware typing (about 150 cases): `validate` does not annotate nodes
with types, so `element(*, T)` tests and typed atomization cannot work yet.

### `xquery` CLI (ships on `cli-v2.6.0`)

- Runs on **PhoenixmlDb.Xslt 2.6.0**, so `fn:transform` from a query gets the 2.6.0 engine,
  including its fixes for streamed templates (phoenixmldb-xslt #295, #301).
- **Indented output is LF on every OS** (#142); on Windows it was CRLF.

## 2.5.1 — 2026-10-01

A patch for a schema-loading defect that PhoenixmlDb.Xslt's release testing exposed. PhoenixmlDb.Xslt
2.5.1 requires this release.

### Fixed

**A schema referencing `xml:id` could fail to import, depending on the runtime.** `XsdSchemaProvider`
keeps one schema for the XML namespace, because two copies cannot compile together. It kept
whichever copy enumerated first. When a schema imports that namespace without a location, .NET adds
its own built-in copy, which declares no `xml:id`. On some runtimes that copy came first, so a
host's fuller copy (PhoenixmlDb.Xslt seeds one into its default provider) was discarded, and
importing a schema that references `xml:id` failed with "the xml:id attribute is not declared". The
most complete copy is now kept.

### Conformance

QT3: no change from 2.5.0.

### `xquery` CLI (ships on `cli-v2.5.1`)

- Runs on **PhoenixmlDb.Xslt 2.5.1**, so `fn:transform` from a query gets the 2.5.x engine
  fixes and enforces a configured `ResourcePolicy`. The CLI sets no policy itself, so its
  behaviour is unchanged. There was no `cli-v2.5.0`.

## 2.5.0 — 2026-10-01

Takes **PhoenixmlDb.Core 2.0.0** (unchanged). PhoenixmlDb.Xslt 2.5.0 requires this release.

### Security: `ResourcePolicy` is enforced on every read (GHSA-wjxc-7p24-xf7w)

`ResourcePolicy`, `ServerDefault` included, was enforced only on the document resolver that
`XQueryFacade` wrapped, so only `fn:doc` and `fn:collection` were checked. A query running under a
restrictive policy could still read local files and reach the network through other functions.
Every URI or path dereference now goes through one check, `ResourcePolicy.Authorize`, and the
reader opens the URI it returns:

- **Text and JSON:** `fn:unparsed-text`, `-lines` and `-available`, and `fn:json-doc` → `FOUT1170`.
- **Modules:** `import module … at` and `fn:load-xquery-module` location hints → `XQST0059`.
- **`fn:parse-xml`:** external entities and external DTD subsets are fetched only when the policy
  allows DTD processing, and then only from allowed locations.
- **Schemas:** `import schema … at`, and every document a schema includes or imports.
- **HTTP:** redirects are re-authorised at every hop. The process-wide remote-module cache
  serves only compilations without a policy.

The policy rules are stricter:

- Read access no longer implies import access.
- An empty rule list denies.
- A host rule admits only the default port unless one is given (`UriRule.Port`, `UriRule.AnyPort`).
- Path prefixes match whole segments, case-sensitively where the file system is, and are compared
  with the canonical path (symbolic links resolved).
- A rooted path (`/etc/x`) is a `file:` URI, not a relative reference.

New API:

- `QueryEngine.ResourcePolicy`.
- Public `ResourcePolicy.IsAllowed`, `Authorize`, `TryAuthorize`, `Resolve` and `CanonicalPath`.
- `PolicyEnforcingResolver` (now public) and `PolicyXmlResolver`.
- `ISchemaProvider.ImportSchema(…, ResourcePolicy?)`.

**With no policy configured, nothing changes.** `ResourcePolicy.Unrestricted` is not the same as
no policy: it disables external entities and DTDs, and like any policy it re-checks redirects and
does not use the remote-module cache. Hosts that run untrusted queries should upgrade.

### Added

- **Schema-defined simple types** work as item types and as constructor functions.
- **`fn:json-to-xml`** has a built-in schema for its output, and supports the `validate` option.
  Schema types are allowed in `element(*, T)` tests.
- **XSD 1.1:** conditional inclusion (`vc:minVersion` / `vc:maxVersion`), and the 1.1 built-in
  types resolve in imported schemas.
- **`XQueryFunction.BindCreationContext`:** a function item can capture the context of the
  expression that created it.
- **`CompilationOptions.AllowNamespaceAxis`.**

### Fixed

- **Deep documents** no longer crash the process: descendant navigation and `fn:parse-xml` are
  iterative (#95, #102).
- **External functions** bind to the host's implementation; an unbound one is `XPST0017` (#18).
- **Full text:** each match option controls its own analysis stage (#70, #29, #30), and
  `phx:score` returns the relevance of a `contains text` match (#71).
- **Comparison:** `fn:atomic-equal` follows `op:same-key`; untypedAtomic range operands raise
  `FORG0001` (#5).
- **Maps and arrays:** calling one with an empty value returns the empty sequence.
- **Error codes:** errors that leaked raw .NET exceptions now raise the codes the specifications
  assign. That covers casts, out-of-range durations and dates, array positions, `fn:avg` and
  `fn:abs` on non-numerics, `format-date`/`-time`/`-number`, constructor functions, library-module
  context items, and node-test static errors.
- **Schemas:**
  - Casts to schema types derived from `xs:QName` resolve their prefix.
  - Validated documents are distinct trees.
  - `ISchemaProvider.Validate(node)` validates the node's markup (#40).
  - An unreadable schema location hint is `XQST0059`.
- **`fn:load-xquery-module`** resolves modules the host mapped.

### Conformance

QT3: **1484 failing at 2.4.0 → 708 at 2.5.0.** Much of that drop came from fixing the
conformance harness rather than the engine: it had misjudged correct results (permutation,
`normalize-space`, decimal formats, `assert-xml` on documents, environment parameters and
namespaces). A guard test (`HarnessVocabularyTests`) now requires every catalog element and
attribute to be handled, ignored on purpose, or listed as a known gap.

## 2.4.1 — 2026-09-28

A patch for a regression in 2.4.0 that **broke XSpec compilation** (phoenixmldb-xslt#191, reported
by Martin Honnen two hours after 2.4.0 shipped).

### Fixed

**A string subtype had no effective boolean value.** `if (xs:NCName('a'))` raised `FORG0006`
instead of returning true. The spec says a value of type `xs:string` or anything derived from it is
true when non-empty. This hole predates 2.4.0, but it was unreachable in practice until 2.4.0
correctly made `fn:prefix-from-QName` return `xs:NCName` (and `fn:default-language` return
`xs:language`). XSpec's compiler tests a prefix in an `if`, so every XSpec suite stopped compiling.

The same sweep found three other places that switched on runtime type with no string-subtype case:

- **Map keys.** An `xs:NCName` key and an equal `xs:string` were different keys, so lookups missed
  and merges kept duplicates.
- **`fn:translate`** rejected a string subtype with `XPTY0004`.
- **`fn:collation-key`** (both arities) rejected it too.

49 operations on subtype values were checked in all; the rest were already correct.

### `xquery` CLI (ships on `cli-v2.4.1`)

Runs on PhoenixmlDb.Xslt 2.4.1, so an `xsl:if` or `xsl:when` test on a string subtype, a float
or a typed integer in a stylesheet called through `fn:transform` no longer raises `FORG0006`.

### Conformance

Per-case QT3 diff against 2.4.0: **no changes**. Neither suite has a case for these shapes, which
is why the regression shipped. XSpec compilation now gates every release.

## 2.4.0 — 2026-09-28

Takes **PhoenixmlDb.Core 2.0.0** (unchanged).

### Fixed: typed results the conformance harness used to hide (#83, #85)

Before #49 the QT3 harness counted any `assert-type` it didn't recognise as a pass. Once it
checked for real, six engine defects showed up that had passed by default:

| | was | now |
|---|---|---|
| `fn:namespace-uri` | `xs:string` | `xs:anyURI` |
| `fn:prefix-from-QName` | `xs:string` | `xs:NCName` |
| `fn:default-language` | `xs:string` | `xs:language` |
| `map:put` with an equal key of another type | kept the old key | replaces key and value, same position |
| `xs:short(256) cast as xs:numeric` | lost `xs:short` | keeps it |
| `schema-element(unbound:x)` | `XPST0008` | `XPST0081` |

The new types reach code that had only seen plain strings, so these were fixed at the root: one
rule for `xs:string` arguments means `string-to-codepoints`, `codepoint-equal` and
`encode-for-uri` accept `xs:anyURI` and string subtypes, and string constructors accept a
string-subtype source.

### Behaviour changes — read before upgrading

- **`fn:namespace-uri` returns `xs:anyURI`.** Code that tests its result `instance of xs:string`
  gets a different answer.
- **`fn:distinct-values` treats an `xs:anyURI` and an equal `xs:string` as one value**, matching
  this engine's own `eq` and XPath 4.0. This reverses an earlier choice whose spec citation
  didn't hold up.
- **Default output renders `xs:anyURI`, `xs:untypedAtomic` and string subtypes bare**, the same
  way a plain `xs:string` already rendered. Without this, every `namespace-uri()` result
  printed through the facade would have gained quotes. A query that declares
  `output:method "adaptive"` still gets the quoted W3C form.

### Conformance

**W3C QT3: 29,895 / 31,379 (95.27%)**, measured on the release commit. The denominator is
unchanged. #85's per-case diff shows 14 cases newly passing and none newly failing: that fully
recovers the nine the harness correction exposed, plus five more.

The ratchet in `scripts/conformance-baseline.tsv` is raised to this measurement. It hadn't been
raised since before 2.2.0, so part of the raise (+91 across 19 sets) is earlier work that was
never recorded, for example 2.2.0's `xs:IDREFS` cast targets. It is not all this release.

### `xquery` CLI (ships on `cli-v2.4.0`)

- **Output methods: `html` and `xhtml` are supported, and an unrecognised method is now an error**
  (#87). Before this, `-o html`, `declare option output:method "html"` and any typo all silently
  fell back to adaptive output with exit code 0. Now `-o` accepts `adaptive`, `xml`, `html`,
  `xhtml`, `text` and `json`; any other value exits with code 1, and an unknown method in the
  prolog raises `SEPM0016`. **Scripts that relied on the silent fallback will now fail visibly.**
- **Output is UTF-8 on every platform** (#80; no earlier CLI release carried it). On
  Windows it used to follow the console's legacy code page, which corrupted non-ASCII characters
  in redirected output.
- Runs on PhoenixmlDb.Xslt 2.4.0 for `fn:transform`, so `source-location` and raw delivery of
  constructed nodes both work from a query.

### Upgrading

`PhoenixmlDb.Xslt` 2.4.0 needs its own fix for this change (xslt#188, promoting `xs:anyURI` to
`xs:string` for stylesheet-function parameters). Without it, a stylesheet function receiving
`namespace-uri()` fails. Take the two packages together; the lockstep pins enforce that.

**2.3.0 carried no library change** (it was byte-identical to 2.2.0, a lockstep bump that was
published and then superseded). Moving from 2.2.0 or earlier straight to 2.4.0 is the intended
path.

## 2.3.0 — 2026-09-28

Takes **PhoenixmlDb.Core 2.0.0** (unchanged — Core runs its own cadence).

**The library is byte-identical to 2.2.0.** Nothing under `src/PhoenixmlDb.XQuery/` changed; this
version exists so the engine train stays lockstep — `PhoenixmlDb.Xslt` 2.3.0 pins this package at
its own version, and the release gate refuses anything else.

> **Correction.** This train was stopped after this library was published, so that more fixes
> could go in first. There is **no `PhoenixmlDb.Xslt` 2.3.0**, and `cli-v2.3.0` was never tagged,
> so the CLI fix below reached no one in 2.3.0. Both engines went on to 2.4.0 together, and the
> CLI fix first ships in `cli-v2.4.0`. Nothing but this library was published as 2.3.0.

### Fixed

**The `xquery` CLI wrote its output in the console's legacy code page on Windows** (#80, #81).
No CLI set `Console.OutputEncoding`, so on Windows it stayed at `GetConsoleOutputCP()` — typically
1252 or 437. Query results serialize straight to `Console.Out`, and redirection inherits that
encoding, so

```
xquery -f q.xq > out.xml
```

wrote code-page bytes under an XML declaration announcing UTF-8: every non-ASCII character in the
result silently replaced. Found from Martin Honnen's report that `xslt --trace` showed `␦` where
it emits `→`; the same defect sat in this CLI and was fixed in the same pass. Output is now UTF-8
with no BOM. Reading stdin was never affected, and neither was the library.

This cannot be verified on our CI, which is Linux-only — .NET on Unix writes UTF-8 to the console
regardless of locale — so confirmation comes from Windows users.

### Conformance

**W3C QT3 unchanged from 2.2.0: 29,803 / 31,379 (94.98%).** Not re-measured, deliberately — the
library source is identical, so a new number could only differ by run-to-run noise.

## 2.2.0 — 2026-09-24

Takes **PhoenixmlDb.Core 2.0.0** (unchanged — Core runs its own cadence).

### Added

**The built-in list types are now cast and castable targets** (#74). XQuery 3.0 permits
`xs:IDREFS`, `xs:NMTOKENS` and `xs:ENTITIES` in this position even though a list type is not an
item type: the lexical form is split on whitespace and each token cast to the member type, so the
result is a **sequence**.

```xquery
"a b c" cast as xs:IDREFS      (: ('a','b','c'), of type xs:IDREF* :)
"a b c" castable as xs:IDREFS  (: true  :)
"1 2 3" castable as xs:IDREFS  (: false :)
```

These previously reported `XPST0051: 'xs:IDREFS' is not a recognized atomic type` — a true
statement about a list type and the wrong answer in this position.

### Fixed

**The `xquery` CLI printed a .NET type name for a function item** (#76, closes #75).

```
$ echo 'function($x){$x}' > q.xq && xquery -f q.xq
PhoenixmlDb.XQuery.Execution.InlineFunctionItem
```

`PhoenixmlDb.XQuery.Cli` carries its own `ResultSerializer` alongside the engine's
`XQueryResultSerializer`, and it had no case for a function item at all, so one fell through to
`item.ToString()`.

### Conformance

**W3C QT3 29,803 / 31,379 (94.98%)**, up 63 from 2.1.0's 29,740.

Worth stating how those 63 were earned, because not every conformance movement is the same kind:
**#74 implements the feature**, so the denominator stays 31,379 and the passes rise. That is
different from a harness-honesty fix, which raises the percentage by removing cases from the
count. Both are legitimate; only one of them means the engine does more than it did.

## 2.1.0 — 2026-09-17

Minor rather than patch: four error codes change, and `fn:implicit-timezone` becomes stable
within a query. Takes **PhoenixmlDb.Core 2.0.0** (Core runs its own cadence and did not move).

Part of the coordinated 2.1.0 train with **PhoenixmlDb.Xslt 2.1.0**. The two halves of the
XPath-evaluation performance work land together — see *Performance* below for why that pairing
is the number worth quoting.

### Behaviour changes — read this before upgrading

**1. `fn:implicit-timezone` is now stable within a query.** It read `DateTimeOffset.Now` on every
call, so two calls in one query could disagree, and it could disagree with `fn:current-dateTime`
in the same query. It now reads the instant the dynamic context captured, as a dynamic-context
component is specified to. A query that was (accidentally) observing clock drift between calls
will see one value.

**2. Four error codes are now the ones the specs name.** A query that catches by code must be
updated; a query that merely fails still fails.

| condition | was | now |
|---|---|---|
| a library module declares a **function** outside its target namespace | *(no error)* | `XQST0048` |
| a module namespace with a malformed percent escape | *(no error)* | `XQST0046` |
| an ambiguous leading lone `/` | wrong code, from the wrong exception type | `XPST0003` |
| a bad escape inside `<fn:string escaped="true">` (`fn:xml-to-json`) | `FOJS0006` | `FOJS0007` |

The first two were **not raised at all** — a library module declaring a function in another
namespace was imported silently. Code relying on that import now gets a static error.

### Added

- **`QueryExecutionContext.DynamicCallDepth`** lets a host function tell that it is running
  inside a dynamic function call. This exists for XSLT: `fn:current-output-uri()` must return the
  empty sequence during a dynamic call (spec bug 30411), and the `AbsentFocus` sentinel could not
  carry that signal because the XSLT engine pushes the same sentinel for an initial template with
  no context item.

### Performance

XPath evaluation now pays per-call-site and per-context setup once instead of per evaluation:
call sites cache what they resolved (revalidated against a `FunctionLibrary.Version` counter, so
a plan shared across executions or threads cannot use another library's function), context state
is created on first use, the three focus stacks become one, and atomization stops allocating a
closure per call.

The ISO Schematron three-step compile of the validators we test is faster with this release alone, and faster again with PhoenixmlDb.Xslt 2.1.0. The pair is what a consumer on the 2.1.0 train actually gets: **a faster include step.** Either half alone gets only part of it, which is why these two releases are cut together.

All 231 compile-step outputs are byte-identical to 2.0.0's.

### Conformance

**W3C QT3 29,822 / 31,379 (95.0%)**, up from 29,813 on 2.0.0. The nine are the error-code fixes
above landing on cases that assert the code.

The performance work moved nothing: measured on `41cea23` with it and on `0cd012a` without it,
both runs report the same 29,822 / 31,379 and the same 1,557 failures. That is the result a
change about allocation should produce, and it was measured here rather than taken from the
branch that claimed it.

XQuery unit suite: **1,856 passed, 0 failed** on `net10.0`.

## 2.0.0 — 2026-09-15

**Major because existing queries stop compiling.** Part of the coordinated
namespace-consolidation train: `PhoenixmlDb.Core`, `PhoenixmlDb.XQuery` and `PhoenixmlDb.Xslt`
all move to 2.0.0 together. Takes **PhoenixmlDb.Core 2.0.0**.

### Breaking — read this before upgrading

**1. The extension functions have moved to `phx`, and the old names no longer compile.**

`ft:*` and `dbxml:metadata` are gone. There are no aliases — this is a clean break, so a query
using the old names fails at compile time rather than behaving differently.

| was | now |
|---|---|
| `dbxml:metadata` | `phx:metadata` |
| `ft:stem` | `phx:stem` |
| `ft:tokenize` | `phx:tokenize` |
| `ft:score` | `phx:score` |
| `ft:is-stop-word` | `phx:is-stop-word` |
| `ft:thesaurus-lookup` | `phx:thesaurus-lookup` |

`phx` is **predeclared** — bound to `https://schemas.phoenixml.dev/2026/functions` — so no prolog
declaration is needed. The old `http://www.w3.org/2007/xpath-full-text` namespace is retired, and
with it the misleading suggestion that these were standard functions. They never were: the W3C
Full Text specification defines the `contains text` clause and no callable functions in that
namespace.

**2. A host can no longer bind `phx` to another URI.** Passing a different `phx` binding through
`CompilationOptions.StaticNamespaces` is now a compile error. If your documents use `phx` as
their own prefix, declare it in the query prolog, exactly as you would for `math:`.

**3. `IMetadataProvider` never receives a prefixed key.** Keys arrive as `local` or
`Q{uri}local`. The system key `dbxml:size` now arrives as
`Q{https://schemas.phoenixml.dev/2026/meta}size`. Custom providers matching on the literal
`dbxml:` prefix must be updated.

### Added

- **Prolog-declared prefixes now work in metadata keys.** A key written `p:local` resolves `p`
  through the query's own `declare namespace`, not only the container's bindings.

### Fixed

- **In-scope namespaces survive copies and serialization.** A copied element kept the namespaces
  it needed to serialize correctly, and `fn:in-scope-namespaces` now comes from the same walk
  rather than a second implementation that could disagree.
- **Serialization parameters are read properly**: every parameter the serializer supports,
  `output:item-separator` from the prolog, and a parameter-document through the same path.
- **An unresolvable namespace id fails loudly when serializing** instead of producing output with
  a wrong or empty namespace.
- **An XML declaration is written for a bare element** when one is requested.

### Conformance

W3C QT3 **29,813**.

## 1.8.0 — 2026-09-13

Minor rather than patch: built-in functions now enforce their declared argument cardinality, which
is observable behaviour for any query that was relying on the lenient answer.

Takes PhoenixmlDb.Core 1.7.0.

### Behaviour change — read this before upgrading

**Built-in functions now apply argument cardinality, and their signatures match F&O 3.1.**
Previously they did not, so a call passing an empty or multi-item argument where the spec requires
exactly one returned a value instead of raising:

| call | before | after |
|---|---|---|
| `substring('abc', ())` | `""` | `XPTY0004` |
| `substring('abc', (1,2))` | `"abc"` | `XPTY0004` |
| `round-half-to-even(1.5, ())` | `2` | `XPTY0004` |

This applies to **every** built-in, not only the string functions above — the examples are
illustrative, not exhaustive. User-defined functions already raised `XPTY0004`, so this makes the
built-ins consistent with them. A query relying on the lenient behaviour will now fail where it
previously produced a value.

Enabling the check required correcting our own declarations first: **86 signatures** — 38
individually declared parameters plus all 48 `xs:` constructors through one shared base — were
stricter than F&O 3.1 demands.

### Fixed

- **Every `xs:integer` parsed from text was a `BigInteger`.** The source of a defect family, and
  the cause of wrong results from `sum()` over integers read from a document.
- **`map:put` / `map:remove` / `map:replace` copied the whole map** — O(n) per update and O(n²)
  per loop. Now a HAMT.
- **Map keys the comparer called equal could hash apart**, so a numeric lookup could miss and then
  degrade to O(n).
- **A caller's timeout could not stop recursion, callbacks, or a slow `every`.** Cancellation is
  now polled in the hot loops.
- **`contains text` threw at compile time, searched only one item, and matched `{expr}` against
  everything.**
- **`contains text` treated `any` and `all` as word-level**; each search string is a phrase.
- **`dbxml:` and `ft:` functions were uncallable.** Adds `CompilationOptions.StaticNamespaces` so a
  host can bind its own prefixes.
- **Host namespace bindings never reached run-time prefix resolution**, so `xs:QName('h:x')`, `cast
  as xs:QName` and computed element names did not see them.
- **An index lookup with no resolver answered "no matches" instead of failing** — so indexing on
  returned 0 where indexing off returned 1.

### Build

- **Development mode.** `PHOENIXML_DEV=1`, a workspace marker file, or `-p:PhoenixmlDev=true`
  switches `PhoenixmlDb.*` package references to project references against the sibling checkouts.
  `dotnet pack` refuses to run in dev mode and CI errors if it is ever on, so it cannot reach a
  release.

## 1.7.0 — 2026-09-10

Minor rather than patch: an element or document constructor without a node builder now raises
instead of returning something of the wrong kind, which is observable behaviour for any host
supplying its own node store.

Takes PhoenixmlDb.Core 1.7.0.

### Fixed

- **`fn:sum` returned 0 for `xs:integer` values cast from text.** `xs:integer` is unbounded, so
  casting text to it yields a `BigInteger` even for a value as small as 10. The accumulation chain
  matched `int`/`long`, `double`, `float`, `decimal`, untypedAtomic and the durations — but not
  `BigInteger` — so such items fell through the whole chain, still counted, and contributed
  nothing. `sum((xs:integer("10"), xs:integer("30")))` returned **0**, with no error.

  Only `xs:integer` cast from TEXT is affected, which is what any query summing element content
  produces. `fn:avg` and `fn:min`/`fn:max` already carried the case. **Present in every published
  1.6.x.**

- **`fn:sum`/`avg`/`max`/`min` atomized storage-backed elements to `""`**, so aggregates over
  nodes read from a store failed the cast to `xs:double` while `fn:data()` over the same nodes
  returned the values. Root cause was in Core and is fixed there in 1.7.0; this is the
  engine-side half.

- **Element and document constructors degraded silently without an `INodeBuilder`.** An element
  constructor returned an `xs:string` of its own serialized markup; a document constructor
  dropped its wrapper. Neither has a correct result available, so the substitute surfaced later
  as an unrelated error — "axis step used when the context item is not a node" — pointing at the
  path expression rather than the node store. Both now raise, naming `INodeBuilder` and the type
  the host supplied.

### Verified

- XQuery unit suite 1554/1554
- Full W3C XSLT 3.0 sweep through the downstream engine: no set regressed
- Independently measured against an LMDB store by the phoenixml database repo: 73 pass/13 fail →
  **85/1**, and a same-machine A/B against 1.6.9 across 434 QT3 test-sets with **no measurable change in time** and
  no outcome changes

### Known, not fixed

`map:put` and `map:remove` copy the whole map, so building or updating a map in a loop is O(n²)
— phoenixmldb-xquery#6. Present in 1.6.x as well; the A/B above measured the one affected test
set slower on this version, a worsening of an existing quadratic rather than a new defect.
The fix is a persistent map structure and is deliberately not rushed into this release.

### Note on release discipline

16 versions shipped in the 1.6.x line of the sibling XSLT package and 14 here, several carrying
defects found only later — including the `fn:sum` bug above. See
`phoenixmldb-xslt/docs/RELEASE-HYGIENE.md`.

## 1.6.15 — 2026-09-09

### Arithmetic on a date or time leaked a CLR exception

`xs:date('2020-01-01') + 1` reported *"Unable to cast object of type 'PhoenixmlDb.Xdm.XsDate' to
type 'System.IConvertible'"* — a raw `InvalidCastException`, not an XQuery error, matching no code
a caller could catch. The valid date/time and duration combinations are matched earlier in each
operator, so anything of those types reaching numeric promotion has already failed to match one
and is a type error. Now XPTY0004.

Guarded in `ToDouble`/`ToFloat` and in `PromoteNumeric`, which every operator fall-through routes
through. Durations are deliberately not rejected: `duration * 2` is valid and passes the NUMBER
through that path.

```
xs:date(…) + xs:dayTimeDuration('P1D')   2020-01-02    unchanged
xs:dayTimeDuration('P1D') * 2            2.00:00:00    unchanged
xs:date(…) + 1                           XPTY0004      was InvalidCastException
xs:dateTime(…) * 2                       XPTY0004      was InvalidCastException
```

W3C XQTS 29,205 → **29,316 of 31,414 (93.32%)**. `InvalidCastException` 125 → 14. Unit suite 1542.

**The cause was not what the call sites suggested, and two guesses at them cost an hour.** Reading
four failing queries settled it in minutes:

```
xs:dayTimeDuration("PT1H") + xs:duration("P1D")     want XPTY0004
xs:duration("P1D") + xs:date("1997-01-01")          want XPTY0004
```

These use `xs:duration`, the ABSTRACT base type. F&O defines the duration operators only on
`xs:yearMonthDuration` and `xs:dayTimeDuration` — there is no `op:add-durations` — so mixing the
base type into arithmetic is a type error, and it was falling through to `Convert` instead.

Rejecting only the base type still left `dayTimeDuration + xs:duration` leaking, because that one
failed on the **TimeSpan** side. Reaching numeric conversion at all means every valid combination
in the caller has already failed to match, so a duration operand there is equally an error.
Rejecting the subtypes too took the cluster from 92 to 14.

| step | gain |
|---|---|
| `ToDouble`/`ToFloat` guard — date/time operands | +30 |
| `PromoteNumeric` guard | +1 |
| `xs:duration` base type | +41 |
| duration subtypes at numeric conversion | +39 |

Verified rather than assumed, because `duration * number` passes the NUMBER to `ToDouble` and had
to keep working:

```
xs:dayTimeDuration('PT1H') + xs:dayTimeDuration('P1D')      1.01:00:00   unchanged
xs:yearMonthDuration('P1Y') + xs:yearMonthDuration('P1M')   P1Y1M        unchanged
xs:date('2020-01-01') + xs:dayTimeDuration('P1D')           2020-01-02   unchanged
xs:duration('P1D') + xs:date('1997-01-01')                  XPTY0004     fixed
```

What remains is scattered rather than clustered: 14 cases across `fn-avg` (5),
`misc-CombinedErrorCodes` (4) and singles in the lookup and array paths.

### FIXED: the CLI serialized adaptive xs:double the wrong way

`xquery -o adaptive 'xs:double(41) + 1'` prints **42**. `XQueryResultSerializer.Serialize(item,
store)`, whose default method is Adaptive, returns **4.2e1** for the same value. Two
implementations of the adaptive output method, in the same estate, giving different answers.

`XQueryResultSerializer.FormatAdaptiveDouble` is deliberate and cites W3C Serialization 4.0 §6 —
its comment states that it is adaptive-scoped and intentionally does not touch the general double
formatter. The `xquery` CLI does not use it: that tool has its own `ResultSerializer`, which
predates it and formats doubles the fixed-point way.

Anything embedding the library gets `4.2e1`; anyone using the CLI gets `42`. Found because
`xquery-mcp` moved off PhoenixmlDb.XQuery 1.3.15, where the engine still returned `42` — its test
for that has been skipped with the finding recorded rather than adjusted, since adjusting it would
bake in whichever answer is current.

**The spec settles it, and the library was right.** W3C XSLT and XQuery Serialization 3.1 §10:

> An instance of `xs:double` is serialized by applying the function
> `format-number(?, '0.0##########################e0')`

with exponent-separator `e`, infinity `INF`, NaN `NaN`. So `4.2e1` is correct for the adaptive
method, and the CLI printing `42` was the defect — not the other way round, which is what the
vendored spec summary ("atomic values are output as their string representation") had suggested.

The same section says `xs:integer` and `xs:decimal` DO use `fn:string`, so `41 + 1` remains `42`
under every method. Only `xs:double` takes the exponential form, and only under adaptive.

`FormatAdaptiveDouble` is now public and the CLI delegates to it, so there is one implementation
rather than two. Pinned by `AdaptiveDoubleSerializationTests`, including `INF`/`-INF`/`NaN` and
negative zero.

```
                        adaptive   xml/text
xs:double(41) + 1       4.2e1      42
xs:double(0.5)          5.0e-1     0.5
41 + 1                  42         42
```

## 1.6.14 — 2026-09-06

Error codes. Four sites where the engine knew exactly what had gone wrong and reported something
a caller could not act on — three of them by letting a raw .NET exception escape.

### Casting and constructor functions leaked CLR exceptions

`xs:int('abc')` reported *"The input string 'abc' was not in a correct format."* That is a
`FormatException`, not an XQuery error, and it matches no error code any caller could catch on.
The conversion primitives underneath — `Convert.To*`, `*.Parse` — throw `FormatException`,
`OverflowException` and `InvalidCastException`, and those travelled all the way out.

The spec defines a constructor function as equivalent to a cast, so `xs:int('abc')` and
`'abc' cast as xs:int` must report the same code. Only the cast half had been wrapped; the 49
constructor functions called `long.Parse` and `Convert.ToInt32` directly. Both halves now
translate consistently: an invalid lexical form is FORG0001, a value out of range is FOCA0002, an
operand whose type has no conversion at all is XPTY0004.

The mapping was measured against the W3C corpus rather than assumed. In cast and constructor
context `FormatException` corresponds to FORG0001 in 57 of 57 cases; `OverflowException` splits
78 to 29 in favour of FOCA0002, so that is a majority answer rather than a certainty, and the
minority remain wrong — with a proper code — until the split is understood.

Both wrappers sit in the shared helper rather than at the call sites, because every call site is
an `async IAsyncEnumerable` iterator and C# forbids `yield return` inside a `try` with a `catch`.
That constraint is the likeliest reason this was never wrapped.

### Casting to a gregorian type accepted operands the spec forbids

XQuery §19.1 permits casting to `xs:gYear` and its relatives only from `xs:string`,
`xs:untypedAtomic`, `xs:date`, `xs:dateTime` or the same gregorian type. The default arm of each
dispatch instead stringified whatever it received and handed the text to the lexical parser, so
`xs:time("13:20:00-05:00") cast as xs:gYear` reported `Invalid xs:gYear: '13:20:00-05:00'` —
diagnosing a malformed lexical form for a cast that was never legal. Now XPTY0004.

### fn:avg disagreed with fn:sum about its own operand types

`fn:sum` raises FORG0006 for boolean, string, anyURI and duration operands. `fn:avg` agreed only
on string and used XPTY0004 for boolean and anyURI — inconsistent with its twin three lines away
in the same file. `fn:avg` also crashed outright on an `xs:integer` outside `long` range:
`BigInteger` does not implement `IConvertible`, and the accumulation ended in an unconditional
`Convert.ToDouble` outside its `else if` chain. `fn:sum` was unaffected; its chain is closed.

### fn:load-xquery-module reported FOQM0002 for every failure

The implementation compiles a synthetic `import module`, so the analyzer has already classified
the failure precisely — an unresolvable module namespace is XQST0059. The wrapper discarded that
and reported FOQM0002 for everything, making "no such module", "the module has a syntax error" and
"the module imports something missing" indistinguishable.

Static errors surfaced through `XQueryFacade` and the `xquery` CLI had the same shape, reporting a
blanket XPST0003 — a syntax error — for any compilation failure, while `QueryEngine.Compile` had
always propagated the analyzer's own code.

### Measured

W3C XQTS 28,887 → **29,205 of 31,414 (92.97%)**. Unit suite 1532, unchanged.

The denominator moved too, and not because tests were dropped for convenience: the runner accepted
any `<dependency type="spec">` containing "XQ", so tests pinned to **XQuery 1.0** ran against a 4.0
engine. `Axes127` states in its own description that "the namespace-node() kind test is new in
XQuery 3.0" and asserts an error — it requires the engine NOT to support something this engine
does support. 56 such tests are now correctly skipped.

### Source layout

No behaviour change: 31 files carrying five or more top-level types are now one type per file,
including `PhysicalOperators.cs` (89 types, 12,879 lines). Verified by diffing the full type
inventory before and after — 890 types, none lost, none added.

## 1.6.13 — 2026-09-04

Two fixes, both the same mistake: a spec-defined operation on `xs:QName` delegating to
`QName.ToString()`, which renders the EQName form `Q{uri}local` as soon as an expanded namespace
is attached. That is a good rendering for a debugger and the wrong one for a value.

This release exists to unblock the XSLT engine. There, `$err:code` could not carry its namespace
URI at all — attaching one changed how the value printed — so a caught error code could never
compare equal to `QName('http://www.w3.org/2005/xqt-errors', 'XTTE0570')`, which is how a
stylesheet (and XSpec) asserts on an error code.

### Casting `xs:QName` to `xs:string` gave the EQName form, not the lexical one

`ConcatFunction.XQueryStringValue` had no QName branch, so the value fell through to
`QName.ToString()`. XPath 3.1 §19.2 requires the lexical form — `prefix:local`, or the bare local
name when there is no prefix.

### `fn:deep-equal` compared QNames by their debug rendering

It fell through to `string.Equals(a.ToString(), b.ToString())`. So the same name spelled two ways
— `Q{uri}local` from a QName carrying an expanded namespace, `prefix:local` from one carrying
only a runtime namespace — compared **unequal**. It now compares namespace URI plus local name
and ignores the prefix: the identical rule the `eq` operator has always applied a few hundred
lines away in the same file. `deep-equal` simply never reached it.

That one was masking a defect in the XSLT engine as well. XSpec's `catch_stylesheet` asserts an
error code against `xs:QName('error-code-of-my-template')`; three of those assertions passed only
because a namespace difference is invisible when both sides render as the bare local name.
Comparing by value turned them red, which is how the XSLT-side bug (an `xmlns=` default leaking
into `xs:QName()` casts) was found and fixed.

`PhoenixmlDb.Core`'s `QName.ToString` is deliberately untouched: the two renderings serve
different audiences, and the fix belongs where the spec-defined conversion happens rather than in
a general-purpose `ToString`.

Measured with the companion XSLT changes on XSpec's 284-suite corpus: five suites better, and the
three that an earlier attempt at this regressed (`yes-no-utils`, `xsl-result-document`,
`external_xslt-package_arith_private`) all back to baseline.

## 1.6.12 — 2026-09-01

Six fixes, four of them found by running XSpec's 284-suite corpus against the engine. Two are
the reason this release exists: without them the XSLT engine cannot report XSpec results
correctly.

### `namespace-node()` matched every node kind

`ItemType` had no `Namespace` member, so the parser mapped `namespace-node()` to `ItemType.Node`
— the test that matches ANY node. `$x instance of namespace-node()` therefore answered true for
elements, attributes, text, comments and documents alike.

XSpec decides whether a result can be wrapped in a document node with:

    $item instance of node()
    and not($item instance of attribute() or $item instance of namespace-node())

With the second test always true, that predicate was always false. No result was ever wrapped,
so the context item for every `x:expect` predicate stayed a parentless element rather than a
document node. An assertion written as `//foo`, the idiomatic XSpec style, could never match,
and one written as `/foo` raised XPDY0050.

Measured against the XSpec corpus: 4 more suites run to completion, 64 more assertions pass.

### `xs:integer()` crashed on a value wider than `long`

`BigInteger` does not implement `IConvertible`, and the constructor's fallback called
`Convert.ToInt64`. The catch clauses covered `FormatException` and `OverflowException` but not
`InvalidCastException`, so a CLR message reached the user:

    Unable to cast object of type 'System.Numerics.BigInteger' to type 'System.IConvertible'

The value came from `xs:unsignedLong`, which returns a `BigInteger` above `long.MaxValue` by
design — a producer and a type matcher that already agreed, with the constructor between them
disagreeing.

### `xs:integer` is unbounded

`xs:integer` has no upper bound in XSD, but the constructor capped it at `long` and reported
`FORG0001 ... value out of range` for values the type permits. `MatchesItemType` already
accepted a `BigInteger` for `ItemType.Integer`, so widening the constructor aligns it with the
rest of the engine rather than adding a representation. Literals wider than `long` now parse.

### `fn:trace` rendered the container, not the value

`fn:trace` interpolated its argument, so `ToString()` on a container answered with the CLR type
— `System.Object[]` rather than the sequence. A diagnostic that hides the value defeats its own
purpose. Adds `XdmShape.Render`.

### `except`, `union` and `intersect` did not say what the bad operand was

    An operand of the except operator is not a node

That message repeats the error code and omits both facts a user needs: WHICH of the two operands,
and what it actually held. It is emitted from two separate throw sites, so it could not even
distinguish left from right. It now reads:

    The left operand of the except operator is not a node: the string ''

Found while tracing an XSpec failure through four wrong hypotheses; the improved message
identified the value on the first run afterwards.

### The CLI aborted on a spec-defined error

`XQueryException`, the family raised by built-in functions, had no catch arm and fell to a
catch-all whose `throw` aborted the process. `xquery "xs:integer('nope')"` exited 134 with a
stack dump. It now reports `Runtime error [FORG0001]` and exits 3.

    XQuery.Tests 1524 passed, 0 failed
    XQuery.Cli.Tests 8 passed, 0 failed

## 1.6.11 — 2026-08-29

No XQuery engine changes. Carries PhoenixmlDb.Xslt 1.6.11 into the `xquery` tool, and makes
`--version` say what it carries.

### `xquery --version` reports the engines it bundles

    xquery 1.6.11 (PhoenixmlDb XQuery/XPath 4.0)
      PhoenixmlDb.XQuery 1.6.11
      PhoenixmlDb.Xslt 1.6.11
      PhoenixmlDb.Core 1.6.7

This tool provides `fn:transform` by embedding `PhoenixmlDb.Xslt`, and until 1.6.10 that
reference sat at **1.6.6** — so `xquery 1.6.9` carried an engine four releases old and nothing
on screen said so. Martin Honnen had to infer it from a repro that kept failing against a
version that supposedly contained the fix. A version identifies the package, not what it
carries; for a tool that bundles engines, it has to report both.

### Via Xslt 1.6.11

`xsl:attribute` content no longer leaks into the caller's sequence (Martin Honnen's XTTE0505 on
XSpec's `format-xspec-report.xsl`), package locations can be declared without another vendor's
file format, and typed template bodies no longer double-count their own text.

    XQuery.Tests 1506 passed, 0 failed — unchanged; this is a dependency bump

## 1.6.10 — 2026-08-28

No engine changes. This release exists to deliver an XSLT fix that the `xquery` tool could not
otherwise reach.

### The bundled XSLT engine was four releases stale

`PhoenixmlDb.XQuery.Cli` provides `fn:transform` by embedding `PhoenixmlDb.Xslt`, and that
reference was pinned at **1.6.6**. So `xquery 1.6.9` carried a 1.6.6 engine, and fixes released
in Xslt 1.6.7 through 1.6.10 were invisible from the command line however current the XQuery
version looked.

Martin Honnen diagnosed this from the outside: nodes returned from `fn:transform` still lost
their ancestors under `xquery 1.6.9`, months after the fix, because the fix was in Xslt 1.6.10.
He asked directly whether an XQuery release consuming it was needed. It was.

    doc('sample2.xml') -> transform(...) -> $result/path()

    was: /Q{}book[1]              /Q{}book[1]
    now: /Q{}books[1]/Q{}book[1]  /Q{}books[1]/Q{}book[2]

Pinned to Xslt 1.6.10, which also brings: `document-node(element(x:report))` matching, typed
templates keeping a copied attribute's tree, W3C error codes carrying an ErrorCode and
location, and the CLI reporting errors instead of crash-dumping over them.

**A version number describes the package, not what it bundles.** Nothing in `xquery --version`
told Martin which XSLT engine he had. That is a packaging hazard worth naming, not just a stale
pin: the two versions can drift arbitrarily far apart and nothing surfaces it.

    XQuery.Tests 1506 passed, 0 failed — unchanged; this is a dependency bump

## 1.6.9 — 2026-08-27

One fix, from Martin Honnen's testing, plus the wrong error code it was hiding.

### `format-dateTime`, `format-date` and `format-time` cast xs:untypedAtomic

    format-dateTime(@date, '[D] [MNn] [Y] at [H01]:[m01]')
    -> XPTY0004: Expected xs:dateTime, got XsUntypedAtomic

`@date` is an ordinary untyped attribute holding a dateTime. Function conversion rules
(XPath 3.1 §3.1.5.2) CAST xs:untypedAtomic to the declared parameter type, so this is the
ordinary case, not an edge one — Saxon formats it.

Atomizing a node yields `xs:untypedAtomic`, never `xs:string`, so the argument handling had an
arm for string and none for untypedAtomic and every untyped node argument fell through to the
type error. Six sites: `format-date`, `format-dateTime` and `format-time`, each in the 2- and
5-argument arities.

A scan for the same shape found fourteen candidate sites. Only these six are fixed; the other
eight are a cast path where untypedAtomic is unwrapped upstream, and every probe of
`xs:dateTime(@a)` / `xs:date(...)` / `xs:duration(...)` already passed. Sites that cannot be
demonstrated broken are left alone.

### Invalid lexical forms raise FORG0001

Fixing the type error exposed a second fault beneath it. `format-time($dateTimeValue, ...)`
SHOULD fail — a dateTime lexical form is not a valid `xs:time` — but the parse threw a raw
.NET `FormatException` carrying no error code instead of `FORG0001`. Pre-existing, and
unreachable until untyped values started arriving at the parse.

    XQuery.Tests 1506 passed, 0 failed (1497 at 1.6.8)

## 1.6.8 — 2026-08-26

Eight XPath 4.0 gaps, found by running a real 4.0 library rather than a conformance suite,
plus two diagnostics that were describing the runtime's internals to people writing XQuery.

### Eight XPath 4.0 gaps, from Dimitre Novatchev's Generator Function Library

The library (Balisage 2026) is real XPath 4.0 code, verified by its author against BaseX and
Saxon. It found ten gaps in about two hours — none of which 31,470 QT3 cases had reached.
Eight are fixed here and the library now runs, including lazy infinite generators:
`take(10000000) => value()` returns `2` without materialising ten million items.

- **`declare record NAME(...)`** — named record types and the constructor function they
  imply. Emitted as an ordinary function declaration whose body is a map constructor, so it
  inherits parameter binding, arity checking and keyword arguments, which is how the library
  calls it: `f:generator(initialized := true(), ...)`.
- **Imported record types** — approximated: the parser cannot see an imported module, so a
  type named with an imported prefix is assumed to be one it declares.
- **`fn` as a TYPE keyword** — §4.6.6 makes `fn` and `function` synonyms generally. 1.6.7
  fixed inline expressions, which is the half Martin Honnen's report showed; types were left.
- **Named parameters in function types** — `fn($this as T) as U`, how record fields declare
  callbacks.
- **`=?>`, the mapping arrow** — record method dispatch: `E =?> name(args)` is
  `E?name(E, args)`, with `E` evaluated once.
- **`array:empty($a)`** — the arity-1 predicate. A zero-arity `array:empty()` constructor
  already existed under the same name, so "Unknown function: empty#1" was exactly right.
- **`fn:while-do`** — bounded at 10^6 iterations: it drives generators, so a predicate that
  never goes false should raise rather than hang.
- **Digit separators** — `1_000_000`, and in the fraction and exponent too.

### Diagnostics no longer name CLR types

`fn:type(xs:byte(1))` returned the string **`"XsTypedInteger"`** with kind `"item"` — a
shipped XPath 4.0 function handing a C# class name to someone who wrote XQuery. Tagged
subtypes matched no arm of its switch and fell through to `GetType().Name`.

The same cause reached type errors. Declaring `$n as xs:nonNegativeInteger` and passing `2`
reported *"does not match parameterized type Integer"* — wrong three times over: not
parameterized, not `xs:integer`, and "Integer" erases exactly the derived/base distinction
that caused the mismatch. Companion sites printed "but got Int64".

`fn:type` and the engine's diagnostics now share one renderer, so they cannot drift.

### `XQST0059` said "cannot locate" for a schema it had located

`XsdSchemaProvider` caught the per-hint `XmlSchemaException`, discarded it, and reported
"Cannot locate schema for namespace X" — sending the reader after a missing file when the
file was found and failed to COMPILE. It now reports each hint tried and why.

    XQuery.Tests 1497 passed, 0 failed (1466 at 1.6.7)

## 1.6.7 — 2026-08-24

Six fixes to XPath 4.0 function behaviour, one to numeric rounding, and one new parser
option. Four came from Martin Honnen's testing; the rest from an audit prompted by his
reports, and from the conformance work that took QT3 from 76.56% to 95.11%.

### `fn:highest` and `fn:lowest` take a collation second and a key third

XPath 4.0 §14.5 declares three arguments — `$input`, `$collation`, `$key`. This engine
declared arity 1-2 with the KEY second, so `highest#3` did not exist and
`highest($seq, $key)` bound a function into the collation slot, where it was read as a
string and discarded. Reported by Martin Honnen.

Two further faults his examples could not show. Every key went through `Convert.ToDouble`,
so any non-numeric input threw an unhandled `System.FormatException` and took the process
down — `highest(("apple","banana"))` was a .NET crash, not an XQuery error. And
`highest((1,5,3), "…/collation/codepoint")` returned the right answer by accident, having
ignored the collation entirely.

### Adaptive serialization of arrays, from the `xquery` tool

`[1,2]` printed as `12`, so `partition(…)` output looked wrong when the partitioning was
correct. Martin narrowed this himself to a sequence-of-arrays serialization fault, which is
exactly what it was.

The engine's own serializer had always been right; the CLI carried a SECOND copy in which
the two runtime representations were swapped — `object?[]` (a sequence) got array brackets
while `List<object?>` (an array) was flattened. That is why the same query was correct
through `xslt` and wrong through `xquery`.

### `fn:all-equal`, `fn:all-different`, `fn:duplicate-values`

These take an optional collation as their second argument; none of the three had it, and
all three compared the *lexical form* of the atomized value, so values of different types
compared equal whenever their strings matched — `all-equal((1, "1"))` was true. Numeric
promotion is unaffected: `1`, `1.0` and `1e0` remain equal.

### `fn:QName` accepts an `xs:anyURI` namespace

F&O function conversion includes URI promotion, honoured everywhere the conversion
machinery runs. `fn:QName` hand-rolled its type check and rejected `xs:anyURI` — in exactly
the case the function exists for, since a namespace URI is the natural thing to hold in one.

### XSD regex: character-class subtraction is no longer mistaken for POSIX syntax

`[\i-[:]]` — the canonical idiom for an NCName start character, and the most common use of
subtraction anywhere — was rejected as "POSIX character class syntax is not supported",
against a pattern using no POSIX syntax at all. Both forms begin `[:`; the only thing
separating them is whether an unescaped `-` precedes the bracket.

### Schema-defined simple types as `cast` / `castable` targets

    import schema namespace s = "…" at "…xsd";
    'IB123' castable as s:restrictedString

failed with `XPST0081: Unbound namespace prefix: s`. Two causes. `import schema namespace
p = "uri"` BINDS p in the statically known namespaces (§4.11) and the prefix was extracted
into the AST and never registered — so the prefix genuinely was unbound, and every use of
it failed, not only casts. And types were modelled as a fixed enum of built-in XSD types
with no representation for a schema-defined one.

Facet validation — pattern, enumeration, length, bounds, unions, lists — is delegated to
the schema provider rather than reimplemented. `instance of` and node tests against schema
types still need typed value annotations and are not supported.

### `fn:round-half-to-even` decides ties from the binary value

    round-half-to-even(250.0250e0, 2)   gave 250.02, must be 250.03

The nearest double to 250.025 is 250.0250000000000056…, strictly above the midpoint, so it
is not a tie. `Math.Round`'s double overload applies a decimal-style correction that
manufactures ties binary does not have. Rounding is now exact integer arithmetic over the
double's mantissa and exponent, so a spurious tie is unrepresentable.

### New: `XQueryParserFacade.NormalizeLineEndings`

Defaults true, which is correct for a query file. XSLT sets it false: an XPath expression
has already been through an XML parser, where `&#xD;` inside a string literal is DATA that
XML 1.0 §2.11 exempts from line-ending normalization. Applying XQuery's query-source rule
a second time rewrote it.

### Notes

`PhoenixmlDb.Core` moves to 1.6.7 (metadata prefix `phxm` → `dbxml`, prefix only). The
`xquery` tool embeds the XSLT engine from the previous release, 1.6.6 in this train — the
CLI needs `PhoenixmlDb.Xslt` for `fn:transform` and `PhoenixmlDb.Xslt` needs
`PhoenixmlDb.XQuery`, so it trails by one by construction. The library itself depends only
on Core.

### `fn:highest` and `fn:lowest` take a collation second and a key third

XPath 4.0 §14.5 declares three arguments:

    fn:highest($input     as item()*,
               $collation as xs:string?                         := fn:default-collation(),
               $key       as (fn(item()) as xs:anyAtomicType*)? := fn:data#1) as item()*

This engine declared arity 1-2 with the KEY second, so `highest#3` did not exist and
`highest($seq, $key)` bound a function into the collation slot, where it was read as a string,
discarded, and quietly produced an unkeyed answer. Reported by Martin Honnen.

Two further faults, which his examples could not have shown:

- Every key went through `Convert.ToDouble`, so any non-numeric input threw an unhandled
  `System.FormatException` and took the process down. `highest(("apple","banana"))` was a
  .NET crash, not an XQuery error.
- `highest((1,5,3), "…/collation/codepoint")` returned `5` and looked right. It was right by
  accident: the collation cast to a function, came back null, and was ignored.

Both now go through the machinery `fn:sort` already uses, so strings, dates and mixed numerics
order correctly and the collation is honoured. Ties are unchanged — every item at the extreme
is returned, in input order.

### `fn:all-equal`, `fn:all-different` and `fn:duplicate-values` compare values

These take an optional collation as their second argument. None of the three had it, and all
three compared the *lexical form* of the atomized value, so values of different types compared
equal whenever their strings matched:

    all-equal((1, "1"))      was true    ->  now false
    all-different((1, "1"))  was false   ->  now true

Numeric promotion is unaffected: `1`, `1.0` and `1e0` remain equal. Under a collation,
`fn:duplicate-values` reports the value **as first written** rather than the later occurrence
that revealed the duplication, matching `fn:distinct-values`.

Found by auditing every collation-taking function after the `fn:highest` report. Not reported.

### `fn:partition`'s result serializes as arrays from the `xquery` tool

Adaptive output printed an array as its bare members — `12` rather than `[1,2]` — so Martin
Honnen's `partition()` example produced `12/34/56/7` where Saxon produces `[1,2]` and so on.
The partitioning itself was fixed in 1.6.6; this is the other half of the same report, which
he had suspected: "not sure whether the result is wrong or the serialization fails". Both were.

The engine's own `XQueryResultSerializer` was correct and well covered. The CLI carries a
SECOND serializer, and in it the two runtime representations were swapped: `object?[]` (a
sequence) was given array brackets, while `List<object?>` (an array) fell through to the
sequence branch and was flattened. Both directions are now corrected, and a
`PhoenixmlDb.XQuery.Cli.Tests` project exists so the tool's serializer is covered at all — it
had no tests before.

Not addressed: with `indent="yes"` Saxon breaks array members across lines and this engine
keeps them on one. The values match; the whitespace does not.

## 1.6.6 — 2026-08-23

Three fixes, all reported by Martin Honnen on 2026-08-22 while running XPath 4.0 examples
from the specs and from the Saxon/BaseX write-ups against this engine.

### `fn:partition` splits where the spec says to

`partition($input, $split)` called its predicate with the wrong shape and returned the whole
input as one partition, so

    partition(1 to 7, function($partition, $next) { count($partition) eq 2 }) => count()

gave 1 where Saxon gives 4. The spec's `$split` takes two arguments — the partition
accumulated so far and the next item — and is asked, for each item, whether the partition
should be closed BEFORE it. Arrays are now returned as arrays rather than flattened, which
is what made the adaptive serialization of the result look like `1234567`.

### `fn` is accepted as a synonym for `function`

XPath/XQuery 4.0 §4.6.6: "The keywords function and fn are synonymous."

    fn($x, $y) { $x + $y }

The 4.0 specs and their promotional examples use the short form throughout, so those
examples could not previously be run against this engine unchanged — which is the point of
them.

`fn` is also the standard namespace prefix, so a bare keyword token would have stopped
`fn:count(…)` lexing as a prefixed name and broken every call in the standard namespace.
`KW_FN` is added to the parser's `ncName` rule, which is how this grammar already handles
its other contextual keywords.

NOT implemented, deliberately: the no-parens focus-function form `fn { @vat + @price }`
from §4.6.6.1, which binds its argument to the context value rather than a named parameter.
The AST has no context-binding concept, and treating it as a zero-arity function would be
silently wrong rather than merely missing. It remains a parse error.

### `fn:parse-html` fails loudly instead of returning escaped input

`parse-html` tried the input as XML and, when that failed, escaped the whole string into
`<html><body>` and returned it — so a caller got a plausible-looking document whose body was
the literal source text.

This does not implement HTML parsing. Real HTML needs an HTML5 tokenizer and tree builder
(implied end tags, void elements, implicit head/body), which this engine does not have and
.NET does not provide. It replaces a silent wrong answer with `FODC0006` and a message
saying why, so the limitation is discovered at the call rather than downstream. Well-formed
XHTML still parses through the XML path, unchanged.

Implementing it properly is a dependency decision (AngleSharp or similar) and is left open.

### Notes

`PhoenixmlDb.Core` is republished at 1.6.6 unchanged, under the uniform-version policy —
see its 1.6.5 notes.

The `xquery` tool embeds the XSLT engine from the previous release (1.6.5 in this train).
The CLI needs `PhoenixmlDb.Xslt` for `fn:transform`, and `PhoenixmlDb.Xslt` needs
`PhoenixmlDb.XQuery`, so the tool cannot ship against an Xslt build that does not exist yet.
The library itself depends only on Core and has no such lag.

## 1.6.5 — 2026-08-21

### Fixes

- **`fn:json-doc` resolves a registered resource URI even without a static base URI.** The
  translation from a host-registered resource URI to its backing file sat inside a
  `StaticBaseUri != null` guard, alongside the unrelated job of rebasing a *relative* URI.
  Those are different concerns: a registered URI is normally already absolute, so it needs no
  rebasing but does need mapping. A host that registered resources without also setting a base
  URI got no mapping at all, and `json-doc` then treated the URI as a literal path —
  `Could not find a part of the path '…/bin/Debug/net10.0/http:'`. The two-argument overload
  never mapped at all, so `json-doc($uri)` and `json-doc($uri, $options)` disagreed about
  whether a registered URI resolves. Found via the W3C QT3 suite, whose `<resource>`
  declarations bind logical `http://` URIs to local files.

### Version alignment

From 1.6.5 the engine libraries and the CLI tools built on them share a single version, so a
matching number means a compatible set. See `PhoenixmlDb.Core` 1.6.5 for the rationale.

One documented exception: `PhoenixmlDb.XQuery.Cli` still embeds **XSLT 1.6.4**. The CLI needs
`PhoenixmlDb.Xslt`, which in turn needs `PhoenixmlDb.XQuery`, and this repo publishes its
library and CLI together — so pinning 1.6.5 would require it to exist before the package it
depends on was published. `Directory.Packages.props` carries the full explanation. The library
itself, `PhoenixmlDb.XQuery`, has no such constraint: it depends only on Core.

## 1.6.2 — 2026-08-16

### Fixes

- **`fn:QName` now accepts the `xs:string` subtypes for either argument.** Under the function conversion rules `fn:QName($paramURI as xs:string?, $paramQName as xs:string)` accepts any value whose type derives from `xs:string` — the XSD chain being `xs:string > xs:normalizedString > xs:token > { xs:language, xs:NMTOKEN, xs:Name }` and `xs:Name > xs:NCName > { xs:ID, xs:IDREF, xs:ENTITY }`. Those subtypes are carried by a typed-string wrapper rather than a bare string (so `xs:normalizedString("x") instance of xs:token` can answer correctly), and the argument guard tested only for the plain string and `xs:untypedAtomic` forms. Every subtype was rejected with `XPTY0004`, including `xs:NCName` — the natural thing to build a QName from. Surfaced via XSpec's compiler, where this single error accounted for 56 of its 162 XSLT suites.

- **`fn:namespace-uri-for-prefix` now resolves against the element's in-scope namespaces, not only the bindings it declares itself.** Per F&O §14 the in-scope set includes bindings inherited from ancestors; the implementation read only the element's own declarations plus its own prefix, so an inherited prefix returned the empty sequence while `fn:in-scope-prefixes` — which does walk ancestors — listed it. That breaks the idiomatic namespace copy `for-each(in-scope-prefixes($e)) { xsl:namespace name="{.}" select="namespace-uri-for-prefix(., $e)" }`, which raised `XTDE0930` ("zero-length string, but a prefix was specified") on the first inherited binding. Resolution now runs through the same shared routine `fn:in-scope-prefixes` and the `namespace::` axis use, so the three cannot disagree. An absent default namespace remains the empty sequence rather than a zero-length URI, including where an ancestor's default was undeclared with `xmlns=""`. Reported by Martin Honnen (XSpec `x:copy-of-namespaces`), where it accounted for 103 of the 162 XSLT suites.


### Fixes
- **A value comparison (`eq`/`ne`/`lt`/`le`/`gt`/`ge`) with an empty-sequence operand now returns the empty sequence** (XPath 3.1 §3.7.1), instead of falling through to atomization where it could raise a spurious `XPTY0004`. `() lt 5`, `5 eq ()`, etc. now yield `()`. General comparisons (`=`, `<`, …) already returned `false` for an empty operand and are unchanged. Surfaced via XSpec (Martin Honnen): an empty `xs:integer?` variable compared with `lt` against a number.

### Packaging

- Exception stack traces from shipped assemblies no longer embed the absolute build-machine path (a `PathMap` maps the repo root to a repo-relative prefix, so a frame reads `phoenixmldb-xquery/src/…` instead of a local filesystem path). Line numbers are preserved. Release builds only.

## 1.6.1 — 2026-07-31

### Fixes
- **Prefixed name in an `element()`/`attribute()` kind test now resolves for XSLT-hosted XPath.** A kind test such as `attribute(x:expand-text)` was validated against the XQuery prolog at parse time, so a prefix declared on the enclosing XSLT element (never visible to the XQuery parser) raised a spurious `XPST0081`. When the parser runs in external-namespace mode (`AllowNamespaceAxis`, set by XSLT/XPath callers) it now defers that validation to the host's namespace-resolution pass; pure XQuery still rejects a genuinely undeclared prefix. The runtime kind-test name matcher also compares by namespace URI when the test carries a resolved URI but no interned namespace id (as happens for host-resolved kind tests), instead of silently matching nothing. Reported by Martin Honnen (XSpec `gather-specs.xsl`: `self::attribute(x:expand-text)`).

## 1.6.0 — 2026-07-27

### Hardening (untrusted input)
- **Parser recursion-depth bound.** The ANTLR recursive-descent parser (and the AST visitor over its tree) recurse per grammar rule; a query with thousands of nested sub-expressions is now rejected with a catchable parse error past a conservative depth, instead of exhausting the native call stack.
- **Character references to non-XML code points now raise `XQST0090`.** A well-formed `&#…;`/`&#x…;` reference to a code point that is a valid Unicode scalar but not a valid XML character (C0 controls except tab/LF/CR, surrogates, `#xFFFE`/`#xFFFF`, `> #x10FFFF`) is a spec error rather than a silently-produced illegal character. Valid references are unchanged.
- **Namespace-id interning under concurrency.** `XdmDocumentStore.ResolveNamespace` used the shared counter non-atomically, so two threads interning distinct namespace URIs on a shared store could receive the same id; it now uses the atomic increment's own result, so ids stay unique.

- **Opt-in XInclude expansion on the file-parsing `fn:doc` path.** Set `XdmDocumentStore.XInclude` (a `PhoenixmlDb.Core.Xml.XIncludeOptions`) to expand `<xi:include>` elements in documents loaded from file/stream/string — via Core's `XIncludeProcessor` — before XDM conversion; a fatal XInclude failure surfaces as `FODC0002`. Off by default; documents already stored as XDM are unaffected (no text-parse step). Resolution is local-file-only unless `AllowRemote` is set; the intermediate parse honours the document's declared encoding and processes DTDs exactly like the normal load path (internal entities expand; external DTD/entities are never fetched — no XXE). Requires PhoenixmlDb.Core with `XIncludeProcessor`.
- **The `namespace::` axis now returns one node per in-scope namespace instead of collapsing them to one.** Namespace nodes are synthesised on demand (they are not physically stored), and every node the axis produced carried the same empty identity (`NodeId.None`, tree ordinal 0). The document-order deduplication applied after a path step keys on `(TreeOrdinal, NodeId)`, so all of an element's namespace nodes hashed to one bucket and every namespace node but the first was dropped — `element/namespace::*` reported only a single namespace (usually the default) even when several were in scope. Each namespace node now gets a distinct synthetic identity (the parent element's tree ordinal plus a per-node id carrying a high marker bit, so it can never collide with a stored node id), so the full set survives deduplication. `fn:in-scope-prefixes`, which returns prefix strings rather than nodes, was unaffected and is unchanged in result. As part of the fix the axis and `fn:in-scope-prefixes` now gather the in-scope binding set through one shared routine, so `element/namespace::*` and `fn:in-scope-prefixes($element)` can never disagree. Fixes the W3C XSLT insn/copy assertions that iterate inherited namespaces through the namespace axis in the cases whose `fn:in-scope-prefixes` sibling already passed (copy-0616 ↔ copy-0612, copy-0624 ↔ copy-0620). The remaining namespace-axis insn/copy failures (the `copy-namespaces="no"`/`inherit-namespaces="no"` variants) share their failure with their `fn:in-scope-prefixes` siblings and stem from temporary-tree namespace construction/serialization, not from the axis.

Requires PhoenixmlDb.Core 1.2.2. Backward-compatible; no public API removed. Both fixes primarily benefit the XSLT engine (which builds on this parser and data model).

- **A raw `&` is now accepted in a string literal when parsing XPath (opt-in via `XQueryParserFacade.AllowRawAmpersand`).** XPath — the expression language of XSLT — has no entity or character references: an `&amp;` written in a stylesheet is decoded to a literal `&` by the XML parser *before* the XPath text reaches this parser, so a string literal such as `'Special characters$&'` legitimately contains a bare `&`. The lexer previously rejected it (`token recognition error`, XPST0003) because strict XQuery requires `&` to introduce a predefined-entity or character reference. When the host sets `AllowRawAmpersand` (XSLT does; plain XQuery leaves it off and strict behaviour is unchanged), a bare `&` is a literal ampersand and the literal's text is taken verbatim with no entity decoding. Fixes the W3C XSLT `misc/regex` test `regex-070` (modes a–l), whose mode `j` uses `'Special characters$&'`.
- **The `namespace::` axis now returns inherited namespace nodes for parsed elements.** For an element in a parsed source document the axis previously returned only the namespace declarations physically present on the element, omitting namespaces declared on an ancestor and in scope on the element (XDM §6.2). It now walks the ancestor chain — honouring `xmlns=""` undeclarations and the copy-namespaces no-inherit marker — so `element/namespace::*` reports the complete in-scope set, matching `fn:in-scope-prefixes`. Constructed elements (whose declarations already hold the full in-scope set) are unchanged. Fixes W3C XSLT insn/copy assertions of the form `//e[namespace::p='…']` over inherited namespaces (copy-0609/0610/0611).

## 1.5.4 (2026-07-08)

Requires PhoenixmlDb.Core 1.2.2 (adds `XdmNode.TreeOrdinal`). Backward-compatible; no public API removed.

- **Consistent document order and node identity across independently-parsed sources.** Document order, node deduplication, and the `is` / `<<` / `>>` operators are now total and consistent for nodes that originate in independently-parsed sources, not only within a single parse. Each tree carries a store-global ordinal, and every order/identity site routes through one shared comparer, so a union no longer interleaves such nodes by a non-unique node id, deduplication no longer drops distinct nodes, and `is` no longer reports distinct nodes equal. Order and identity within a single source are unchanged.

## 1.5.3 (2026-07-07)

Dependency update. Requires PhoenixmlDb.Core 1.2.1. Backward-compatible; no public API removed; no PhoenixmlDb.XQuery code change.

- **Linear string-value of large elements (via Core 1.2.1).** The XML parser now resolves child nodes through an internal id→node index instead of a per-child linear scan, so computing the string value (or atomizing) an element with many children is linear rather than quadratic.

## 1.5.2 (2026-07-06)

Conformance and completeness. Requires PhoenixmlDb.Core 1.2.0. Backward-compatible; no public API removed.

- **`fn:sum` error code.** `sum()` over a non-numeric item (e.g. an `xs:string`) now raises `err:FORG0006`, as the Functions and Operators spec requires, instead of `XPTY0004`. A stylesheet or query that catches `err:FORG0006` around such a `sum` now behaves correctly.
- **FLWOR `while` clause.** A `while` clause is now evaluated: it terminates the tuple stream on the first iteration whose condition is false (and does not resume). Previously any query using `while` raised at plan time.
- **Schema-validation default.** The `ISchemaProvider.ValidateXml(string, …)` default now parses the content and delegates to node-based `Validate`, matching its documented contract, instead of being unimplemented.

## 1.5.1 (2026-06-30)

Serialization conformance. Requires PhoenixmlDb.Core 1.2.0. Backward-compatible; no public API removed.

- **Character maps apply to content only.** A character map rewrites text and attribute-value content, never markup — previously a mapped character that also occurred in a tag or delimiter could corrupt the serialized output.
- **Adaptive method.** Booleans, `QName`s, durations, item separators, and nested parenthesization render per the spec.
- **XML method edge cases.** A document node whose content is text (no document element) serializes its children instead of throwing; control characters in a free-standing string escape as numeric character references; a top-level array flattens to its members joined by the item separator, with an XML declaration; a CDATA section splits around characters the target encoding cannot represent.
- **HTML / XHTML methods.** `suppress-indentation` matches element names case-insensitively; under HTML 4.x an element in the XHTML namespace is treated as foreign and serialized with XML rules.
- **Map constructor.** A map-entry value that begins with a prefixed function call (e.g. `xs:decimal(…) cast as …`) is no longer dropped during parsing.

## 1.5.0 (2026-06-28)

Conformance correctness sweep. Requires PhoenixmlDb.Core 1.2.0. Backward-compatible; no public API removed.

- **Serialization output methods.** Full method set — `adaptive`, `xml`, `json`, `text`, `html`, `xhtml` — each honoring its own serialization parameters (adaptive string quoting, XML declaration/version/indent suppression, HTML doctype/content-type/media-type/URI-attribute escaping, XHTML, text).
- **Derived-integer value semantics.** `xs:long`/`xs:int`/`xs:short`/… (carried as `XsTypedInteger`) compare and hash by value, so `distinct-values`, `group-by`, and `deep-equal` treat them correctly against each other and against `xs:integer`.
- **Numeric and function fixes.** Corrections in `min`/`max`/`sum`/`index-of`/`compare`, the FunctX/spec-example builtins, default-collation handling, and Unicode-collation comparison.
- **`map:merge` performance.** Single-argument `use-first` duplicate detection is O(1) per entry (was a linear cross-type scan), so large maps merge without the quadratic blow-up.
- **Proleptic date arithmetic.** `date`/`dateTime` `+`/`-` `duration` computes on the proleptic Gregorian calendar across the year-1 / year-0 / negative-year boundary (via Core 1.2.0's `XsDate`/`XsDateTime` arithmetic) instead of overflowing.

## 1.4.7 (2026-06-25)

Atomization correctness for storage-deserialized nodes. Requires PhoenixmlDb.Core 1.1.9. No API changes.

When a host (e.g. a database engine) supplies XDM nodes through a lazy `INodeProvider` — elements whose precomputed string value is null and whose children/attributes are resolved on demand — the engine must walk the provider to compute a node's string value. `fn:string()` already did this; the *implicit* atomization paths did not, so they saw an empty string and produced `NaN` / empty / wrong results.

### Fix: node-provider-aware implicit atomization

- **Implicit atomization** in `fn:number`, `fn:data`, and the `xs:*` type constructors now threads the execution context's node provider when computing an element's string value.
- **String and sequence functions** extended the same way: `contains`, `starts-with`, `ends-with` (and their collation variants), `string-join`, `string-length`, `upper-case`, `lower-case`, `normalize-space`, `tokenize`, `substring-before`/`substring-after`, `compare`, and `distinct-values`.
- **`fn:deep-equal`** and **`fn:id`** compute element string values through the provider; the **computed-element constructor** appends element/document content through it.

Parsed in-memory nodes are unaffected (the provider-aware path returns the precomputed string value when present). Internal to the engine — no public API change.

## 1.4.6 (2026-06-17)

Serialization correctness fix. Requires PhoenixmlDb.Core 1.1.9.

### Fix: base-uri() preserves a copied node's source base URI

`fn:base-uri()` now returns a copied element's preserved source base URI ahead of a base merely inherited from the (temporary-tree) parent it was placed under, per XSLT 3.0 §11.9.1. An explicit `xml:base` or an entity-derived base URI still take precedence. This underpins the XSLT engine's temp-tree base-URI preservation (PhoenixmlDb.Xslt 1.4.10) — e.g. `resolve-uri(@href, base-uri(.))` over copied/transformed nodes.

## 1.4.5 (2026-06-16)

Serialization correctness fix. Requires PhoenixmlDb.Core 1.1.9.

### Fix: attribute-value whitespace escaped as character references

When a serialized attribute value contained a tab, newline, or carriage return, two serialization paths — the result serializer's HTML-attribute and free-standing-attribute output, and the attribute-constructor serialization in the execution layer — emitted the whitespace literally. XML attribute-value normalization collapses literal tab/newline/CR to a space when such output is re-parsed, so the value did not round-trip. These characters are now emitted as `&#x9;`/`&#xA;`/`&#xD;`. Attribute escaping now routes through the shared `PhoenixmlDb.Xdm.Serialization.CharacterEscaper` (introduced in Core 1.1.9), so the XQuery and XSLT engines escape identically. JSON string escaping is unchanged (it remains the engine's encoding-aware serializer).

## 1.4.4 (2026-06-13)

Conformance fixes for numeric/typed-value handling and serialization, plus the cost-based optimizer's runtime selectivity wiring. Requires PhoenixmlDb.Core 1.1.8.

### Fix: numeric operators and aggregates on derived integer types

Values typed `xs:long`, `xs:int`, `xs:short`, etc. are carried with their declared type. Several numeric paths mishandled them: unary `+`/`-` and the `avg`/`sum`/`min`/`max`/`round-half-to-even`/`abs`/`ceiling`/`floor` functions either raised an `InvalidCastException`, reported "not orderable", or silently treated the value as zero. They now compute correctly, exactly (a value near `xs:long`'s bound is no longer rounded through `xs:double`). The companion `XsTypedInteger` change ships in PhoenixmlDb.Core 1.1.8.

### Fix: `array:sort` honors the collation

`array:sort#1` now sorts by the in-scope default collation rather than codepoint; `array:sort#2`/`#3` use the supplied collation (defaulting to the in-scope collation when it is absent or empty) instead of ignoring it.

### Fix: serialization of attributes and special characters

- A free-standing attribute node serialized with the XML or HTML output method now raises `SENR0001` instead of producing `name="value"`.
- The XML/HTML output methods now emit numeric character references for CR (`#xD`), NEL (`#x85`), LINE SEPARATOR (`#x2028`), and the DEL + C1 control range (`#x7F`–`#x9F`) — and, in attribute values, TAB and LF — so these characters round-trip. The text output method continues to emit character data verbatim.

### Cost-based optimizer: runtime selectivity

The selectivity-aware optimizer now scales scan cost with container size, derives value-specific selectivity from the index catalog for the actual predicate comparand (including variable comparands resolved at execution time), and lets a host supply `IContainerStatistics` via `CompilationOptions`. Indexed lookups carry an `EstimatedSelectivity` the cost model reads when choosing index vs scan.

## 1.4.3 (2026-06-07)

XPath 4.0 ordered maps, plus a fix for variadic function arity resolution.

### XPath 4.0 ordered maps

XDM maps now iterate in entry/insertion order as a structural guarantee rather than an incidental property of the backing `Dictionary` (whose enumeration order the BCL documents as undefined). XPath 3.1 left map order unspecified — the "don't write code that relies on it" caveat; XPath 4.0 makes it a contract, and PhoenixmlDb now honors it.

A new `OrderedXdmMap` (implementing `IDictionary<object,object?>`, `IReadOnlyDictionary<>`, and the non-generic `IDictionary` — a complete drop-in for `Dictionary<object,object?>`) backs every XDM-map producer. Ordering rules per XPath 4.0 §17.1:

- A newly added key is appended after existing keys.
- Re-assigning a value to an existing key (matched via `op:same-key`, including cross-type) keeps the key in its original position.
- A removed-then-reinserted key is a new insertion and moves to the end.

`map:put` was also fixed: it previously moved an existing key to the end; it now preserves position.

This makes grouping-into-map patterns emit groups in first-seen order, the same as the XML-target equivalents — no caveat.

### Fix: variadic function arity resolution

Functions with optional *trailing* arguments only resolved at their maximum arity. The resolver used a function's full parameter count as the lower bound for variadic matching, so `array:slice($a, 2, 4)` (arity 3) failed with `Unknown function: slice#3` despite the implementation already handling fewer arguments. Affected: `array:slice`, `fn:slice`, `array:build`, `map:build`, `fn:highest`, `fn:lowest`, `ft:thesaurus-lookup`.

A new `XQueryFunction.MinArity` (defaulting to the full arity) expresses the true lower bound; the seven functions override it. The default preserves genuinely-required arities — `fn:concat` still requires two arguments even though its parameters are declared `item()*`. `map:build`'s `$key`/`$value` now default to the identity function per XPath 4.0, so `map:build($input)` keys each item by itself.

## 1.4.2 (2026-06-06)

Cost-based query optimizer foundation lands, plus a runtime hook for the storage layer to dispatch index lookups.

### Cost-based optimizer foundation

- **`IContainerStatistics`** abstraction (`Optimizer/IContainerStatistics.cs`) with default impl exposing `DocumentCount`, `NodeCount`, `AxisFanout`, `PredicateSelectivity`. The cost model consumes these instead of hard-coded constants.
- **`CostModel`** (`Optimizer/CostModel.cs`) — statistics-driven `EstimateCost` / `EstimateCardinality` for the physical operator surface. `IndexLookupOperator` and `PerNodeStepOperator` are now first-class costable nodes.
- **`IIndexCatalog`** abstraction (`Optimizer/IIndexCatalog.cs`) + `NullIndexCatalog` default. Indexing-layer hosts implement this to surface coverage to the planner.
- **`IndexAwareQueryPlanOptimizer`** (`Optimizer/IndexAwareQueryPlanOptimizer.cs`) — recognizes `/element[@attr = literal]` shapes and emits an `IndexLookupOperator` when the catalog reports coverage.
- **`FlworJoinReorderer`** (`Optimizer/FlworJoinReorderer.cs`) — topologically sorts multi-binding `for` clauses by cost, respecting data dependencies. Wired into `QueryOptimizer.ReorderForBindings`.
- **`OptimizationContext`** gains a `Statistics` field; `QueryOptimizer.CreatePhysicalPlan` visibility relaxed to `internal` so the index-aware optimizer can compose physical sub-plans.

### Runtime hook: `IIndexLookupResolver`

`IndexLookupOperator` carried a nullable inline `LookupAsync` delegate that production callers had no way to populate from outside the plan node. New `IIndexLookupResolver` interface (`Execution/IIndexLookupResolver.cs`) lets a host attach per-query dispatch to `QueryExecutionContext.IndexLookupResolver`. The operator's `ExecuteAsync` now falls back to the context resolver when its inline delegate is null; inline delegates still win when set so existing unit-test mocking continues to work unchanged.

The Indexing-side adapter that bridges this to the LMDB value indexer remains a follow-up — `Container.QueryAsync` does not yet auto-attach a resolver. Hosts that already maintain their own index storage can implement the interface today against this 1.4.2 surface.

### Fixes

- `fn:serialize` with `output:indent` and `method=json` now emits pretty-printed JSON (regression test added in `XQueryResultSerializerTests`).

## 1.4.1 (2026-05-29)

QT3 production-sweep round. Eight production test sets that previously had
failures are now fully green; the supporting EQName parser fix also unblocked
the XSLT streaming sweep (7.8% → 71.3%) by enabling user-defined `Q{f}attribute` /
`Q{f}element` / `Q{f}text` function declarations.

### Fixes

- **Parser: `Q{uri}localname` EQName with reserved local name** — `XQueryAstBuilder.VisitFunctionCall` / `VisitFunctionDecl` reserved-name guards checked `Prefix` but not `ExpandedNamespace`, so `Q{f}attribute` was wrongly rejected with XPST0003. Guards now also check `string.IsNullOrEmpty(funcName.ExpandedNamespace)`. Unblocks XSLT streaming tests 107/108/109 across `sf-empty`, `sf-count`, `sf-exists`.
- **`fn:deep-equal` collation atomization** — collation argument was being atomized via `.ToString()`, returning the wrapper type name. Now uses `XQueryStringValue` to extract the string. Closes `sf-deep-equal-901` and unblocks the remaining 100% in `sf-deep-equal`.
- **`fn:format-number`: module-local decimal-format isolation** — `decimal-format` declarations in an imported module were leaking into the main module's lookup namespace. QT3 `decimal-format-21`.
- **Module library functions use their own `copy-namespaces` mode** — imported function bodies were resolving against the importing module's mode instead of their own; constructors inside library functions now honor the library's declared mode.
- **Parse-time `XPST0051` honors constructor-local default-element-namespace** — when an element constructor declares `xmlns="..."`, type references inside its body are now resolved against that default. Fixes `K2-DirectConElemNamespace-19/20/21/22`.
- **Element/attribute-test prefix resolution in sequence types** — `element(P:L)` and `attribute(P:L)` in sequence-types now resolve the prefix to a namespace URI at parse time and namespace-match correctly at runtime. Fixes `K2-DirectConElemNamespace-79`.
- **`fn:serialize`: EQName/prefix in `cdata-section-elements`** — parameter-document `cdata-section-elements` names are now resolved against the param-doc's namespace bindings, not the dynamic context's.
- **Value comparison: XPTY0004 for date/time vs incompatible type** — `xs:date eq <non-date>` now raises XPTY0004 in `eq` (was returning false). Closes QT3 `contextDecl-057` and `GenCompEq-22`.
- **Type-construction: map/array match universal function types** — `function(*)` / `function(...) as item()*` now accept map and array values as expected by XPath/XQuery 4.0 semantics. Fixes `MapTest-054`.
- **Analysis: XPST0051 for unqualified type names in XQuery mode** — unqualified `element-type` / `attribute-type` / element-test type-name references in XQuery (not XSLT) are now caught at static-analysis time instead of failing obscurely at runtime.

### Tests

- New regression test for module copy-namespaces scoping.

## 1.4.0 (2026-05-24)

### Schema-aware element construction

Wires the prolog's `declare construction preserve|strip` decision into
runtime element construction. The mode was previously parsed and stored
on `StaticContext` but never consulted by any executor, so schema-derived
type annotations were silently lost through any `<elem>{...}</elem>`
wrapper. Five interlocking changes:

**Parser → AST → optimizer → plan → context propagation.** Added an
explicit `ConstructionMode` extraction from the prolog grammar
(`KW_CONSTRUCTION` / `KW_STRIP`), stored on the `ModuleExpression` AST
node, lifted to `ExecutionPlan.DeclaredConstructionMode` by the
optimizer, and applied to `QueryExecutionContext.ConstructionMode` at
execution start. Mirrors the existing `CopyNamespacesMode` flow.

**DeepCopyNode now preserves element TypeAnnotation.** The element branch
was building the new `XdmElement` without copying `TypeAnnotation`,
silently dropping it to `Untyped`. The attribute branch already preserved
it. With the fix, schema-derived element types survive deep-copy through
element-constructor content.

**ElementConstructorOperator honors construction strip.** When the prolog
declares `construction strip`, copied content subtrees are recursively
retyped — elements to `xs:untyped`, attributes to `xs:untypedAtomic` —
via a new `StripTypeAnnotations` helper applied after each `DeepCopyNode`
call. Directly-constructed elements get `xs:untyped` per XQuery 3.1
§3.9.1.1 regardless of mode (the preserve/strip distinction governs the
copied subtree, not the constructor wrapper itself).

**XQTY0086 enforcement.** When `construction preserve` is in effect and
an element constructor's content includes a node with a namespace-
sensitive type annotation (`xs:QName`, `xs:NOTATION`, or any derived
type), the engine now raises `XQueryRuntimeException("XQTY0086", ...)`.
The check fires on both the direct `XdmAttribute` content path and the
array-member attribute path.

**Requires PhoenixmlDb.Core 1.1.5.** Earlier Core releases populated
element-level `TypeAnnotation` from `XmlReader.SchemaInfo` but missed the
attribute path, so schema-validated attributes arrived downstream with
`UntypedAtomic` regardless of XSD declaration. 1.1.5 closes that gap.

Closes QT3 production tests: `Constr-cont-constrmod-9`,
`Constr-cont-constrmod-10`, `Constr-cont-nsmode-7`, `Constr-cont-nsmode-8`,
`Constr-cont-nsmode-10` — DirElemContent set moves from 126/131 to 131/131.

971 XQuery unit tests pass on net8.0 and net10.0.

## 1.3.16 (2026-05-23)

### Fix: `fn:abs` / `fn:ceiling` / `fn:floor` / `fn:round` of `XsTypedInteger` (regression in 1.3.15)

The typed-integer wrapper `XsTypedInteger` (added in `PhoenixmlDb.Core` 1.1.3 to preserve XSD subtype identity through `instance of` checks) was reaching the numeric functions but didn't implement `System.IConvertible`. The switch tables in `NumericFunctions.cs` fell through to `Convert.ToDouble(arg)` on the unknown type, which threw `InvalidCastException: Unable to cast object of type 'PhoenixmlDb.Xdm.XsTypedInteger' to type 'System.IConvertible'`. Surfaced when a downstream consumer bumped pins to Core 1.1.4 + XQuery 1.3.15 and hit 8 fn-abs QT3 failures.

Fix is at the central chokepoint `NumericParseHelper.ValidateNumericArg` — it now unwraps `XsTypedInteger` to its `long Value`. Per XPath F&O 4.0 §4.5.1, numeric functions on an integer subtype return the base `xs:integer` type anyway, so collapsing the subtype identity here is spec-compliant. Same fix applied to `ValidateAndConvertToDouble` for math-function entry.

Verification:
- Targeted: fn-abs 188/188, fn-ceiling 94/94, fn-floor 88/88, fn-round 262/262.
- XQuery unit tests: 962/962 on both net8.0 and net10.0.

## 1.3.15 (2026-05-22)

### JSON serializer conformance — `method-json` 64/74 → 73/74

Five interlocking fixes to the JSON output method (XSLT/XQuery Serialization
3.1 §11), bringing the W3C QT3 `method-json` test set from 64/74 passing to
73/74 (98.6%). The serializer was previously running character maps as a
single `string.Replace` pass on the final output — wrong for JSON, because
that touched numeric literals and structural tokens. The new ordering matches
the spec exactly.

* **Character maps now apply per-character inside string content.**
  `EscapeJsonString` walks the input string character by character; if a
  character has a character-map entry, the replacement is emitted *verbatim*
  with no further JSON escaping. Otherwise, normal JSON escaping rules apply.
  This matches §11.4 ("if C is in the character map, output the replacement;
  else if C requires JSON escaping, output the escape sequence; else output
  C"). The previous global `Replace` happily turned the `1` in `123` into the
  mapped value, breaking QT3 `Serialization-json-37` and `-39`.

* **Mapped output bypasses JSON escaping (QT3 `json-36`).** The test asserts
  that `map { "|y|" : "y" }` with character-map `y → "` produces literal
  `{"|"|":"""}` — structurally invalid JSON, but exactly what the spec
  requires. Previously we'd JSON-escape the `"` back into `\"`.

* **Per-string Unicode normalisation (QT3 `json-35`).** Normalisation was
  done as a *global* pass after character mapping, which re-composed the
  decomposed cedilla (`suc + U+0327`) emitted by a char-map replacement
  back into `ç`. Normalisation now runs *inside* `EscapeJsonString` before
  char-map application, and is skipped from the final pass for `method=json`.

* **`json-node-output-method` from parameter-document (QT3 `json-53`).**
  `ParseSerializationOptions` now reads `output:json-node-output-method` from
  the parameter map, propagating values like `"text"` (collapse a node to
  its string-value) into the runtime `SerializationOptions`. The XSLT/XQuery
  conformance runner's parameter-document loader (in
  `phoenixml/tests/PhoenixmlDb.Conformance.Tests`) merges inline declarations
  with the loaded params, inline winning.

* **CR-in-text-node character-reference-encoded (QT3 `json-55`).** When a
  text node containing literal `#xD` is embedded in JSON output via the
  default XML node-output-method, `SerializeNodeForJson` now replaces `\r`
  with `&#13;` per XML 1.0 §2.11 end-of-line handling. So `text { "\r" }`
  round-trips as `"&#13;"` instead of `"\r"`.

The remaining `method-json` failure (`Serialization-json-18`) traces to a
conformance-runner context-setup quirk, not the serializer — `xquery4 -e`
and the MCP both produce the expected `{"a":12678968}`.

## 1.3.14 (2026-05-20)

### `fn:load-xquery-module`: transitively-imported functions now resolve (Martin Honnen)

When `fn:load-xquery-module` loads a module M2 that itself imports M1, calling
M2's `f2:bar` from the outer engine (e.g. XSLT) used to crash with
`Placeholder for declared function foo invoked at runtime` because the inline
function body was evaluated against the *caller's* execution context — and the
caller had no record of M1. `InlineFunctionItem.InvokeAsync` now executes the
function body in the *captured* static context (the sub-engine context where
both M1 and M2 are registered), per XPath/XQuery 3.1 §3.1.5.1.

Verified on Martin's `load-module-with-import1.xsl` repro: now returns the
expected `Hello World: John Doe` instead of throwing.

### Cross-module declaration visibility (#57)

Three related fixes that let library modules expose what the spec says they
should — and only what the spec says they should:

* **Decimal-format scoping (XQuery 3.1 §4.18).** Library-module `declare
  decimal-format lib:euro …` was silently dropped by `VisitLibraryModule`, so
  `format-number(…, "lib:euro")` *inside* a lib:* function raised `FODF1280`
  when called from an importing module. The library-module parser now invokes
  the shared `ProcessDecimalFormatDecls` helper used by main-module parsing,
  and the static analyzer re-keys each imported format to its EQName form
  (`Q{uri}local`) so the runtime can resolve it from `format-number`'s
  prefix-expansion path. The optimizer also adds `import module` prefixes
  to runtime `PrefixNamespaceBindings` so that expansion succeeds.

* **Nested-import base URI.** When module M imports module N which itself
  imports another file by relative path, the relative URI now resolves
  against N's own location instead of the outer importer's.

* **Private function injection.** `%private` functions from imported modules
  are visible to their own module's public functions when those public
  functions are called from the importer.

### General comparison: `untypedAtomic` → `xs:QName` cast uses in-scope namespaces (QT3 GenCompEq-22)

`xs:untypedAtomic('z:local') = (<z:local/>)/node-name(.)` returned false
because the implicit `QName` cast synthesized a fresh `NamespaceId` from a
hash instead of resolving the `z` prefix against the in-scope namespace
context. Now uses `PrefixNamespaceBindings` for the cast and surfaces
`FONS0004` when the prefix is unbound.

### `element()` / `attribute()` kind tests preserve EQName URI (QT3 K2-DirectConElemNamespace-78)

`element(Q{uri}local)` and `element(prefix:local)` kind tests dropped the URI
from `NameTest` during AST construction, so the runtime matcher fell back to
local-name comparison and matched the wrong elements. The parser now preserves
`qn.ExpandedNamespace`, and the runtime kind-test matcher resolves prefixes
against the active `NamespaceResolver`.

### CPM bump: PhoenixmlDb.Xslt 1.3.18 → 1.3.20

Picks up the XSLT CLI `--timing` memory output and the `fn:transform`
source-location URI option in the bundled XSLT used by the `xquery4` CLI.

## 1.3.13 (2026-05-19)

### CPM bump: PhoenixmlDb.Xslt 1.3.17 → 1.3.18

Pulls in the `fn:transform` raw-delivery node re-anchoring fix so the
`xquery4` CLI's bundled XSLT now hands back subtrees navigable by the
caller. Library code unchanged from 1.3.12.

## 1.3.12 (2026-05-19)

### Namespace ID collision corrupted direct element constructor serialization (Martin Honnen Schematron repro)

`XdmDocumentStore` used two independent NamespaceId allocators — one in
the static analyzer (`NamespaceContext`, `100 + Count`) and one at runtime
(`_nextNamespaceId++` from 100). Both could land on the same numeric ID
for different URIs. The analyzer then called `RegisterNamespace(uri, id)`
which populated `_reverseNamespaces`; subsequent runtime allocations of
the same ID to a *different* URI made the forward and reverse dictionaries
disagree. Serialization (via `ResolveNamespaceUri` → reverse lookup)
emitted the wrong URI.

Symptom: a direct element constructor like
`<xsl:stylesheet xmlns:mf="http://example.com/mf">...</xsl:stylesheet>`
serialized to text with `xmlns:mf="http://www.w3.org/1999/XSL/Transform"`
because `mf` URI interned at ID 108 but the reverse map already had
`108 → XSLT URI`. Downstream `fn:transform` then tripped `XTSE0080`
("function `mf:evaluate` in reserved namespace") on a stylesheet that
should have been valid.

Fix: when allocating a new ID, skip any candidate already claimed in
`_reverseNamespaces`; mirror new bindings into the reverse map so future
lookups stay consistent.

### `InMemoryUpdatableNodeStore` started dynamic IDs at 3 instead of 100

Old starting value collided with reserved well-known IDs (Xsd=3, Xsi=4,
Fn=5, Map=6, Array=7, Math=8, Dbxml=9, Xslt=10) on the 8th interned URI.
Now starts at `NamespaceId.FirstUserNamespaceId` (100).

### CLI: `-p`/`--param` external variable binding + memory in `--timing`

```
xquery 'declare variable $n as xs:integer external; $n * 2' -p n=10
```

Also supports `-p:name=value` and `--param:name=value` forms. Repeat
the flag for multiple bindings. `--timing` now adds a `memory:` line
with peak working set and total managed allocations alongside parse /
compile / execute timings.

### External variable binding casts strings to declared atomic types

CLI-supplied bindings arrive as plain strings. Previously
`declare variable $n as xs:integer external` rejected `-p n=10` with
`XPTY0004`. We now follow Saxon's reading of XQuery §2.2.5: treat the
supplied string as `xs:untypedAtomic` and apply function-conversion to
the declared atomic type. Cast failures still surface a clean
`XPTY0004` with the variable name.

Since 3.3.0, text with a prefix (`q:k`) for an `xs:QName` variable is
`XPTY0117`: text does not say which namespace the prefix is bound to.
Text with no prefix (`k`) is still a name in no namespace.

## 1.3.6 (2026-05-13)

### Source-location audit Phase D7+D8: RelatedLocations + Length helper + conventions

LSP-foundation polish on top of the 1.3.5 infrastructure.

**`SourceLocation.Length`** (Phase D8): new computed property
`Length = EndIndex - StartIndex + 1` (since `EndIndex` is inclusive,
matching ANTLR `StopIndex`). Returns `0` for degenerate ranges. LSP
adapters use this to size diagnostic squiggles instead of inferring it.

**Documented coordinate conventions** (Phase D8): the `SourceLocation`
class doc now spells out the unit conventions across the codebase —
`Line` is always 1-based; `Column` is 1-based for XSLT-shifted
file-absolute positions (Module set) and 0-based for raw ANTLR-only
positions (Module null); `StartIndex`/`EndIndex` are 0-based input-string
offsets, `EndIndex` inclusive.

**`XQueryException.RelatedLocations`** (Phase D7): new init-only
`IReadOnlyList<SourceLocation>` property (defaults to empty). Lets
future raise sites attach secondary positions to a primary error — e.g.
an `XPTY0004` from a type assertion can carry the offending input
`XdmNode`'s source position alongside the stylesheet position. LSP
surfaces these as related diagnostics so users can jump from the
assertion site to the data position that violated it. Init-only, fully
backwards-compatible additive change.

Five new unit tests in `CurrentLocationTests` cover the boundary cases
(`Length`: typical, single-char, degenerate; `RelatedLocations`: default
empty, populated round-trip).

**Compatibility:** purely additive. Sites that don't read the new
property/properties are unaffected.

## 1.3.5 (2026-05-12)

### Source-location audit: 155 runtime-error sites now carry (module, line, col)

Foundation for upcoming LSP work. Errors raised from the function library
now auto-attach the call-site source location through ambient context
tracking, instead of bubbling up as locationless `XQueryException`s.

**Infrastructure:**
- `QueryExecutionContext.CurrentLocation` + `PushLocation(loc)` returning
  a struct `LocationScope` (struct, not ref-struct, so it survives async-
  iterator state machines).
- `Error(code, msg)` and `Error(code, msg, inner)` factories on the
  context that auto-attach `CurrentLocation`.
- Nullable-receiver extension `Ast.ExecutionContext.Error(...)` so deep
  static helpers can take `Ast.ExecutionContext? context = null` and call
  `context.Error(...)` uniformly — null receiver falls through to a
  locationless exception, preserving prior behavior.
- New `XQueryException(code, msg, inner, location)` 4-arg ctor.

**Wiring:**
- `FunctionCallOperator.ExecuteAsync` wraps its body with
  `PushLocation(this.Location)` so any error raised inside the called
  function inherits the call-site location.
- `QueryOptimizer` now propagates `FunctionCallExpression.Location` onto
  the generated operator (was being dropped).

**Sweep — coverage by error code:**
| Code      | Sites | Coverage |
|-----------|-------|----------|
| XPTY0004  | 36/45 | 80%      |
| FOJS0006  | 22/22 | 100%     |
| XPDY0002  | 12/12 | 100%     |
| FODF1310  | 10/10 | 100%     |
| FORG0001  | 8/8   | 100%     |

Total: **155 of 164 runtime raise sites** now flow through `context.Error`
(94.5%). The 9 remaining are intentionally out-of-scope:
4 in `fn:error()` itself (uses object initializer for `ErrorNamespaceUri`/
`ErrorPrefix`/`ErrorValue`), 5 in `XQueryAstBuilder` (parser-side; no
runtime context exists at compile time).

**What this means for callers:** errors raised by built-in functions now
include `[module:line:col]` in the formatted `Message` and populate the
typed `Module`/`Line`/`Column` properties on `XQueryException`. Existing
callers that don't read those properties are unaffected.

**Compatibility:** purely additive. Sites not yet swept retain their
previous (locationless) behavior. No public API removed or changed.

Regression tests:
`CurrentLocationTests` (7 unit tests covering nesting, null-pushes,
restoration, factory output),
`XPTY0004_from_index_of_carries_call_site_location` (end-to-end:
`fn:index-of((1,2,3), ())` → XPTY0004 with `[line 1, col …]`).

## 1.3.4 (2026-05-12)

### Bare `/` with no context item raises XPDY0002 (was: silent empty)

Per XPath 3.1 §3.3.2, a leading `/` requires a context item rooted at a
document. `DocumentRootOperator` previously fell through to "yield
nothing" when the focus was absent — silently returning the empty
sequence instead of the spec-mandated XPDY0002.

Found via QT3 `prod-AxisStep::K2-Axes-45` (`(/, 1)[2]`). The test allows
either `1` (if the engine optimizes the index access early) or
XPDY0002; we returned neither, which is wrong under both readings.

Fix: throw XPDY0002 when `contextItem` is null in `DocumentRootOperator`.

Regression tests:
`RuntimeErrorLocationTests.Bare_slash_with_no_context_raises_XPDY0002`
and `Bare_slash_inside_sequence_raises_XPDY0002`.

### Parse errors now carry the XPST0003 code

`XQueryParseException` formatted error messages plain ("Parse error:
mismatched input ..."). Conformance harnesses and human readers expect
the spec-mandated error code (XPST0003 — "It is a static error if an
expression is not a valid instance of the grammar") to identify the
category at a glance.

Fix: `FormatMessage` prepends `XPST0003:` to the underlying lexer/parser
message unless the message already starts with a different error code
(e.g. `XPST0081:` for unbound prefixes from the AST builder).

Surfaces QT3 `K-XQueryComment-15` (unterminated nested XQuery comment)
and other parse-error tests as XPST0003 instead of generic "Parse error".

## 1.3.3 (2026-05-11)

### Improvement: `XQueryExpression.Location` is now settable

Allows the XSLT compiler to augment a parsed XPath's `Location` after parse —
specifically to stamp the originating XSLT module URI on top of the position info
the XQuery parser produced (which is relative to the inline XPath string, not the
XSLT source file).

This unblocks XSLT errors of the form `[file:///path/to/stylesheet.xsl:47] XPTY0020 ...`
instead of just `[line 2, col 24] XPTY0020 ...`. With real-world stylesheets like
Docbook TNG containing thousands of XPaths, the relative-line prefix is needle-in-haystack;
the module URI is what makes diagnostics actionable.

Source-compatible — initializer-syntax callers continue to work since `set` accepts
everything `init` did. The mutability is intentional and narrowly scoped to post-parse
augmentation; the AST is otherwise treated as immutable by the engine.

## 1.3.2 (2026-05-09)

### Fix: `{{` / `}}` brace escapes in direct attribute value literals

`<element foo="{{.}}"/>` (XQuery 3.1 §3.9.1.1 brace escapes — `{{` for literal
`{`, `}}` for literal `}`) raised
`XPST0003: Unmatched '}' in direct attribute value literal — use '}}' to escape`
instead of producing the attribute value `{.}`.

Root cause: ANTLR's longest-match rule let `ATTR_*_CHAR` greedily swallow the
trailing `.}}` as a single token (the `}}` escape rule had no chance to fire
once `.` started a `CHAR` run). The downstream `DecodeAttrContent` then saw an
apparently unpaired `}` and rejected it. Fix pairs `}}` inside the decoder
itself, so the lexer's token boundary doesn't matter — `}}` collapses to `}`,
bare `}` still errors.

Reported by Martin Honnen while embedding XSLT in XQuery for `fn:transform`
testing — his `xsl:element name="{{$namespaces('')}}"` style escapes now parse
correctly. Minimal repro: `xquery "<element foo='{{.}}'/>"`.

Six regression tests in `AttrBraceEscapeTests`.

### Convenience: `output:` and `err:` namespace prefixes are predeclared

`declare option output:omit-xml-declaration "yes";` (and similar serialization
parameter declarations) now work without a separate `declare namespace
output = "http://www.w3.org/2010/xslt-xquery-serialization";` first. Same
treatment for `err:` (the standard XQuery error namespace), so users can
write `err:FOAR0001` in `try`/`catch` clauses without a prolog declaration.

XQuery 3.1 §2.1.1 allows implementations to add predeclared namespaces;
this matches Saxon's behavior so users porting Saxon queries don't trip on
boilerplate.

### Improvement: runtime errors now carry module / line / column

`XQueryException` (the runtime-error type for everything the executor raises:
XPTY0020, XPDY0050, FOAR0001, etc.) now exposes `Module`, `Line`, and `Column`
properties, and the formatted `Message` is prefixed with
`[<module>:<line>:<col>] ` when the source location is known. Plain
string-based logging surfaces the location without callers needing to inspect
the structured properties.

XPTY0020 ("axis step on non-node") in particular is now diagnosable: the
optimizer threads `SourceLocation` from the `PathExpression` / `StepExpression`
AST nodes into `DocumentRootOperator`, `ContextItemOperator`,
`AxisNavigationOperator`, and `PerNodeStepOperator`, so all four throw sites
carry location info at runtime. The error message also includes the offending
context item's actual XDM type (e.g. `xs:integer 1`, `xs:string "abc"`,
`map`) so callers can see what the engine actually saw, not just that it
wasn't a node.

Originated from a Martin Honnen report: XPTY0020 fired by Docbook TNG
stylesheets had no module / line info, leaving him with no way to find the
offending axis step. With this release, `[file:///stylesheets/docbook/chunk.xsl:42:7]`
appears in the error text and pinpoints the source.

The 2-argument `XQueryException(code, message)` constructor still produces
the bare un-prefixed message — backward-compat for any consumer that
string-matches on it.

## 1.3.1 (2026-05-08)

### Fix: `validate` expression rejected valid documents

`ValidateOperator` was passing `XdmNode.StringValue` (the concatenated text
content of the tree) to the schema validator instead of a proper XML
serialization. For a document like
`<root><item><name>item 1</name><value>15</value></item></root>`, the
validator received the text `"item 115"` wrapped synthetically as
`<root>item 115</root>` — and dutifully rejected it as "cannot contain
text" / "List of possible elements expected: 'item'", neither of which
matched the actual document.

Fix: serialize the node properly via `SerializeFunction.SerializeNodeToXml`
(which has access to the operator's `INodeProvider` and walks the tree)
and route through the existing `ISchemaProvider.ValidateXml(string, ...)`
path. The original node is yielded back post-validation; deep-copy with
type annotations remains a Phase-2 feature.

### Fix: `import schema 'foo' at 'bar.xsd'` now resolves against query base URI

Schema-import location hints were resolved against the application's
process CWD instead of the query's base URI. Module imports already
honored the base URI; schema imports skipped that step entirely. Embedded
hosts that ship query files alongside their schemas — the typical WPF /
Avalonia pattern — got `FileNotFoundException` pointing at the binary's
directory.

Fix: extracted the resolution pattern from the module-import path into a
shared `ResolveLocationHints` helper and called it from the schema-import
case in `StaticAnalyzer` before delegating to `ISchemaProvider.ImportSchema`.

Both fixes reported by Martin Honnen.

## 1.3.0 (2026-05-07)

### Blazor WebAssembly: clearer error for HTTP doc loaders

When `fn:doc()` / `fn:document()` resolves an `http(s)://` URI on Blazor
WebAssembly, the engine now raises a clear exception naming the URI
instead of the runtime's obscure `Cannot wait on monitors on this runtime`.
The underlying cause — synchronous-over-async `HttpClient` waits in
`HttpDocumentClient` — is unchanged for this release; the host should
preload required documents and provide them via a custom resolver, mirroring
the `PhoenixmlDb.Xslt.PreloadedResources` pattern shipped in XSLT 1.3.0.

### `INodeBuilder.InternNamespace(uri, preferredId)` overload

Added an overload that accepts a `preferredId` hint. The default-interface
implementation drops the hint and delegates to the existing single-argument
form, so existing `INodeBuilder` implementations compile and run without
change. `XdmDocumentStore` and the XSLT engine's in-memory store both
honor the hint, so namespace IDs assigned during static analysis can
round-trip through serialization without a separate `RegisterNamespace`
call. Internal sweep deletes ~140 lines of `is XdmDocumentStore` casts
and duplicate fallback paths from the constructor operators.

## 1.2.5 (2026-05-06)

### `fn:doc` / `fn:doc-available` fetch over HTTP(S)

`XdmDocumentStore.ResolveDocument` and `IsDocumentAvailable` now handle
`http://` and `https://` URIs — they're streamed through a shared `HttpClient`
(30 s timeout, `User-Agent: PhoenixmlDb.XQuery`) and parsed into XDM.

A configured `ResourcePolicy` still gates network access via the
`PolicyEnforcingResolver` wrapper, so callers can restrict to specific
hosts or path prefixes.

Reported by Martin Honnen — XQuery scripts that derived a doc URI from
`base-uri(.)` of an HTTPS-loaded source raised FODC0002 before.

## 1.2.4 (2026-05-06)

### `xquery` CLI now bundles XSLT for `fn:transform()`

The `xquery4` global tool now references `PhoenixmlDb.Xslt` 1.2.8 alongside the
XQuery engine, so XQuery scripts that call `fn:transform()` work immediately:

```bash
xquery -f my-script.xq input.xml
```

Previously raised:

```
Error: fn:transform is not available — no XSLT processor has been registered.
```

`PhoenixmlDb.Xslt` 1.2.8 carries a `[ModuleInitializer]` that wires
`XsltTransformProvider` into `TransformFunction.Provider` automatically on assembly
load, so the CLI just needs to reference the package — no explicit registration call.

No library API changes from 1.2.3.

Reported by Martin Honnen.

## 1.2.3 (2026-05-05)

### fn:doc-available accepts xs:untypedAtomic

Fixes `fn:doc-available($uri)` raising XPTY0004 when `$uri` is an `xs:untypedAtomic`
value. Per XPath 3.1 function conversion rules, untyped atomic values are cast to the
declared parameter type (`xs:string?` here). Useful for XSLT params that default to
`xs:untypedAtomic('foo.xml')` and for any path expression that yields untyped attribute
values.

Reported by Martin Honnen.

## 1.2.2 (2026-05-05)

### SourceLocation gains Module field

`SourceLocation` (consumed via `XsltException.Location` and `XQueryRuntimeException.Location`)
now carries an optional `Module` property — the originating module URI / file path. This is
the diagnostic anchor users need when a stylesheet or query is composed of imported or
included modules: without it, an error message can only show line/column, not which file.

Backwards-compatible — `Module` defaults to `null` and existing callers that don't set it
keep working. The XSLT 1.2.5 release populates it from `XElement.BaseUri` automatically.

## 1.2.1 (2026-04-29)

### fn:serialize adaptive method

Fixes `fn:serialize($input)` and `fn:serialize($input, map { 'method': 'adaptive' })`
producing JSON instead of adaptive output per XPath/XQuery 3.1 §17.1.3. The fallback
serialization path (used by XSLT and any caller whose node provider isn't
`XdmDocumentStore`) was hard-coded to JSON; it now honors the requested method and
emits adaptive form for maps (`map{key:value,…}`), arrays (`[…]`), sequences (`(…)`),
atomic types in constructor form, and nodes via the XML serializer. The 1-arg form
defaults to adaptive per spec.

Reported by Martin Honnen.

## 1.2.0 (2026-04-30)

### Schema validation as extension point, not commercial gate

The schema-aware feature surface is now part of the main package and registered by default
on every `QueryEngine`. The previous "free-tier XQST0075 stubs vs commercial
PhoenixmlDb.XQuery.Schema package" split is gone — the sidecar package is removed and
`XsdSchemaProvider` (System.Xml.Schema-backed: XSD validation, type hierarchy, substitution
groups) ships in `PhoenixmlDb.XQuery`. `ISchemaProvider` remains the public extension point
for custom schema languages (RelaxNG, Schematron-derived, in-memory).

New ISchemaProvider methods (default-implemented for back-compat):
- URI-string overloads of all declaration lookups (`HasElementDeclaration(uri, local)` etc.)
  so callers don't have to round-trip arbitrary URIs through `NamespaceId`
- `ValidateXml(string xmlContent, ValidationMode mode, ...)` — document-mode validation of
  already-serialized XML
- `ValidateXmlFragment(string xmlFragment, ValidationMode mode, ..., inScopeNamespaces)` —
  fragment-mode validation, with optional prefix→URI bindings declared on enclosing
  elements that the caller can't fold into the fragment text

Other behavioral changes:
- Runtime `instance of schema-element(...)` / `treat as schema-element(...)` route through
  `ISchemaProvider.MatchesSchemaElement`, picking up substitution-group members and
  schema-derived type annotations.
- `import schema` is wired through `ISchemaProvider.ImportSchema` during static analysis;
  schema-locate failures surface as real XQST0059 errors.
- `XsdSchemaProvider` round-trips user namespaces correctly (not just the four built-in
  URIs) via an internal NamespaceId↔URI map populated when schemas load.

### Critical fixes from real-world stylesheets (Martin Honnen reports)

- Prefixed atomic types in cast/castable/instance-of (e.g. `castable as xs:integer`)
  wrongly raised XPST0051. `XdmSequenceType.UnprefixedTypeName` is now only set when the
  source name was actually unprefixed; new `LocalTypeName` carries the local-name
  component used by derived-integer range checks and string-subtype normalization.
  Reported against DocBook xslTNG and Schxslt2 transpile.xsl.
- `namespace::` axis raised XQST0134 in XPath/XSLT contexts. Added
  `XQueryParserFacade.AllowNamespaceAxis` opt-in (default false to preserve XQuery's
  strict semantics); XSLT side passes true. XPath 3.1 retains the axis as
  deprecated-but-optional.

## 1.6.1 — 2026-07-31

### QT3 Conformance: 82.3% → 99.6% (+17.3pp, ~4,500 tests)

26,064 of 26,175 tests passing (99.58%). Remaining ~111 failures are in parser leniency (ANTLR grammar), XSD type hierarchy wrappers, XPath 4.0 xs:numeric, negative-year dates, and schema-aware features.

### Features
- **Schema-awareness via `ISchemaProvider` plugin**: New plugin architecture for XQuery schema features, mirroring Saxon's HE/PE tiering. Free tier defines the contract and gates schema features at static analysis with proper error codes (XQST0075 for `validate`, XPST0008 for `schema-element()`/`schema-attribute()`, XQST0009 for `import schema`). Commercial `PhoenixmlDb.XQuery.Schema` package ships an `XmlSchemaSet`-backed provider with full XSD validation, type hierarchy walking, substitution-group matching, and element/attribute declaration lookups. Wired through all compiler phases: parser → namespace resolver → schema-feature checker → variable binder → function resolver → type inferrer → optimizer → `ValidateOperator` at execution. New AST nodes (`SchemaImportExpression`), item types (`SchemaElement`, `SchemaAttribute`), and `XdmSequenceType` extensions for `schema-element(Name)` / `schema-attribute(Name)`. 30 new public tests cover parsing and feature-gating; 20 commercial tests cover the XSD-backed provider end-to-end.
- **format-number with decimal-format**: Full rewrite with custom decimal-separator, grouping-separator, digit, pattern-separator, infinity, NaN, minus-sign, percent, per-mille, zero-digit, exponent-separator. Wire `declare decimal-format` prolog through optimizer to runtime.
- **Direct PI and comment constructors**: `<?target data?>` and `<!-- comment -->` now valid as primary expressions and inside element content. CDATA sections `<![CDATA[...]]>` supported.
- **Pragma/extension expressions**: `(# pragma-name content #) { expr }` parsed and evaluated (pragmas ignored, body returned).
- **`validate` expression**: `validate strict/lax/type { expr }` parsed and evaluated. Without an `ISchemaProvider` registered, raises XQST0075 at static analysis with a clear "Schema Validation Feature is not available" message; with the commercial provider, runs the validating reader and raises XQDY0027 on validation failure.
- **fn:outermost / fn:innermost**: Proper ancestor/descendant filtering (was returning input unchanged).
- **fn:lang**: Ancestor xml:lang attribute traversal (was returning false unconditionally).
- **map:merge#2**: 2-argument form with duplicates option (use-first, use-last, combine, reject).
- **instance-of integer subtypes**: Range checking for xs:int, xs:short, xs:byte, xs:long, xs:unsignedInt, etc.
- **Annotations on inline functions and function types**: `%public function(){}`, `%ann function(*)`.
- **parse-ietf-date timezone handling**: GMT/UT/UTC/EST/EDT/CST/CDT/MST/MDT/PST/PDT timezone suffix parsing.
- **Recursion depth as security boundary**: Configurable via `QueryExecutionLimits.MaxRecursionDepth` (default 1000). Documented as deliberate DoS protection, not conformance gap.
- **Grammar audit**: GRAMMAR-AUDIT.md documents complete XQuery 3.1 coverage with 14 identified 4.0 extensions.

### Fixes (recent)
- **xs:error type support**: Full XSD 1.1 empty union type — `instance of`, `cast as`, `xs:error()` constructor. No value is ever an instance.
- **Function return type checking**: User-declared functions now enforce return type via function coercion rules. Comment/PI nodes correctly atomize to `xs:string` (not `xs:untypedAtomic`), preventing invalid coercion. Element name constraints (`element(foo)`) validated.
- **Function argument cardinality**: Empty sequence passed to `ExactlyOne`/`OneOrMore` parameter now raises XPTY0004.
- **AST walker completeness**: `XQueryExpressionWalker` now walks text, comment, PI, computed element/attribute, document, and namespace constructors. Previously function bodies containing constructors were not checked for undefined function references (XPST0017).
- **Computed attribute auto-prefix**: Attributes with namespace URI but no prefix now generate `ns0`, `ns1`, etc. prefixes automatically.
- **EQName function namespace resolution**: `StaticAnalyzer` XQST0045 check now resolves `ExpandedNamespace` first for EQName function declarations.
- **xs:unsignedLong BigInteger**: Values > `long.MaxValue` (e.g., 18446744073709551615) now use `BigInteger` instead of overflowing.
- **WhereClause EBV**: Multi-item sequences starting with non-node values now correctly raise FORG0006.
- **Conformance test safety limit**: Raised from 100K to 1M items for large-map tests.

### Fixes (earlier)
- **Critical: namespace resolver in CreateContext**: `QueryEngine.CreateContext()` was missing the namespace resolver that `ExecuteAsync()` had. This caused ALL namespace-qualified path expressions to fail when using `CreateContext()` + manual execution (the test runner's path). Fixed ~80+ tests.
- **Critical: boundary whitespace between expressions**: `<elem>{1} {2}</elem>` with boundary-space strip produced `1 2` instead of `12`. Atomic values from different enclosed expressions no longer get space-separated.
- **Critical: XQueryStringValue in constructors**: `<elem>{true()}</elem>` produced `<elem>True</elem>` because C# `bool.ToString()` uses PascalCase. All atomized values in element/attribute/PI constructors now use XQuery canonical string representation.
- **NullRef in empty enclosed expressions**: `function(){}`, `try {} catch * {..}`, `document {}`, `attribute name {}` all NullRef'd. Added `VisitEnclosedExprSafe` helper for safe handling throughout.
- **Computed attribute EQName**: `attribute Q{uri}name {}` lost the namespace URI in AST building.
- **adjust-date/dateTime-to-timezone return types**: Was returning `DateTimeOffset` instead of `XsDate`/`XsDateTime`, causing wrong string serialization format.
- **Try-catch namespace matching**: Catch clause now checks namespace prefix/URI; `$err:code` QName uses proper namespace.
- **XDM arrays yield as single items**: `List<object?>` from functions like `parse-json` now correctly yields as a single XDM array item.
- **Schema/spec dependency filtering**: Correctly exclude schema-dependent tests; reject XQ30-only tests (without +).
- **format-integer picture validation**: FODF1310 for empty/invalid pictures.
- **Empty enclosed expressions in attribute values**: `attr="z{}z"` now valid per XQuery 3.1.

### FLWOR window clauses `for tumbling window` and `for sliding window` now fully supported. Includes start/end conditions with `$cur`, `$prev`, `$next`, `$pos` variables, cross-referencing start variables from end conditions (e.g., `end at $epos when $epos - $spos eq 2`), and proper window flushing at end of sequence.

### Fixes
- **FLWOR `group by` not aggregating tuples**: each item produced its own group instead of merging items with equal keys. Root cause: `GroupByClauseOperator.ExecuteAsync()` was a stub that yielded an empty dict, and `FlworOperator.ExecuteClausesAsync()` had no special handling for group-by barriers. Fixed by redesigning clause evaluation to detect barrier clauses (order by, group by) ahead of time, materialize all upstream tuples via `MaterializeUpToAsync`, then apply `GroupTuplesAsync` which groups by key values and aggregates non-key variables into sequences per the XQuery 3.1 spec.
- **FLWOR `order by` not sorting with multiple keys**: items returned in original iteration order because the sort detection happened too late in the recursive clause processing — by the time order by was detected, the for-loop had already distributed iterations one-at-a-time to downstream clauses, so each "sort" operated on a single item. Fixed with the same barrier-clause architecture: tuples from all preceding clauses are fully materialized before `SortTuplesAsync` is applied.
- **Namespace resolution on direct element constructors**: `<ns:child>` in constructed elements had `NamespaceId.None` — `namespace-uri()`, `local-name()`, `name()` returned empty, and prefixed XPath navigation (`$doc/ns:child`) failed. Three bugs: (1) `NamespaceResolver.VisitElementConstructor` validated prefixes but never set the resolved `NamespaceId` on the QName. (2) The `XQueryExpressionRewriter` base class doesn't recursively visit children inside element `Content`, so inner elements were never namespace-resolved. (3) `ElementConstructorOperator` resolved namespace URIs through the store's pool (different IDs from the static analyzer's pool used by XPath NameTests). Fixed by: updating `VisitElementConstructor` to scan `xmlns:` attributes, resolve prefixed names, and manually recurse into children; using the static analyzer's `NamespaceId` on constructed elements; adding `XdmDocumentStore.RegisterNamespace()` to bridge the ID pools for serialization.
- **`fn:serialize()` broken for nodes**: returned atomized text value (`StringValue`) instead of XML markup. `serialize(<item>42</item>)` returned `42` instead of `<item>42</item>`. Rewrote to walk the node tree via `INodeProvider` and produce proper XML serialization.
- **`fn:serialize()` broken for maps/arrays**: returned .NET `Dictionary.ToString()` instead of JSON. Added proper JSON serialization for maps and arrays.
- **`sort#2` and `sort#3` not registered**: only `sort#1` (no collation, no key function) existed. Added `Sort2Function` (with collation) and `Sort3Function` (with collation + key function). Very commonly used — `sort($seq, (), $key-fn)` was not available.
- **`namespace-uri()` on EQName-constructed elements**: `element Q{urn:test}foo {}` — `namespace-uri()` returned empty. Two bugs: (1) the computed element constructor's parser discarded the namespace URI from EQNames, keeping only the local name. Fixed by preserving the full `Q{uri}local` form. (2) The `ComputedElementConstructorOperator` atomized the name to string, losing QName namespace info. Fixed to parse `Q{uri}local` string form and set `ExpandedNamespace`. (3) `ResolveNsId` now falls back to `XdmDocumentStore.ResolveNamespaceUri` when no explicit resolver is set.
- **XQuery `group by` with inline variable binding**: `group by $g := expr` gave "Variable $g is not defined". Fixed: inline binding variables are now properly declared in the group-by scope.
- **XQuery `otherwise` operator**: Both standalone (`expr otherwise expr`) and FLWOR (`for ... return expr otherwise fallback`) forms now work. The standalone binary operator was parsed but threw "Unsupported operator" at runtime because `BinaryOperatorOperator.ExecuteAsync` had no case for it. Fixed with short-circuit evaluation: materialize left sequence, yield it if non-empty, otherwise evaluate and yield right sequence.

## 1.1.0 (2026-03-26)

### Features
- **Library module imports**: `import module namespace ns = "uri" at "location"` — parses library modules, resolves relative location hints against query base URI, registers imported functions/variables. Three bugs fixed: missing `VisitFunctionDecl`/`VisitVarDecl` overrides in AST builder (ANTLR base visitor returned null), missing `ModuleImportExpression` optimizer mapping, imported function bodies not injected into execution plan.
- **Separate query/document base URIs in XQueryFacade**: new `queryBaseUri` parameter for module resolution and `fn:static-base-uri()`, independent from `baseUri` (input document URI). Falls back to `baseUri` when not set.
- **`fn:static-base-uri()`**: now returns query file URI (CLI) or caller-provided `queryBaseUri` (API). Was always returning empty sequence because `StaticBaseUri` was never set on the execution context.
- **Function library isolation**: `FunctionLibrary.Copy()` creates per-compilation copies so user-defined function registrations don't leak across queries via the static `FunctionLibrary.Standard` singleton.

### Fixes
- **Element atomization**: `XdmElement.StringValue` was never computed — `_stringValue` now set at parse time (bottom-up via `ComputeStringValue`) and on constructed elements via `ElementConstructorOperator`. Required `InternalsVisibleTo` from Core.
- **NodeId.None collision**: document nodes started at ID 0 which equals `NodeId.None`, breaking parent chain checks. Fixed by starting `_nextNodeIdBase` at 1.
- **file:// URI resolution**: `doc()` and `doc-available()` passed raw `file:///` URIs to `File.Exists()`. Added `ToLocalPath` conversion.
- **Arithmetic identity optimization**: `$el + 0` was optimized to just `$el`, skipping atomization for untyped elements. Restricted to numeric literal operands only.
- **current-dateTime() stale values**: shared static `CurrentDateTimeSnapshot` returned same value across all evaluations. Now reads from per-context `CurrentDateTime`.
- **Boundary whitespace**: `<root> { expr } </root>` preserved whitespace text nodes. Now stripped per XQuery 3.1 §3.7.1.4.
- **Double/float serialization**: CLI `ResultSerializer` used `ToString()` instead of `FormatDoubleXPath`. Added explicit double/float/bool cases.
- **Order by sort keys**: not atomized, causing string comparisons on node references. Fixed with `context.AtomizeWithNodes`.
- **fn:trace()**: only supported arity 2. Added arity 1 support. Output changed from `Debug.WriteLine` (invisible) to stderr.

## 1.0.0 (2026-03-20)

Initial release: XPath/XQuery 4.0 engine with 76 new functions, Full-Text Search (Lucene.NET), Update Facility 3.0, JSON support, and `xquery4` CLI tool.
