using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Functions;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// Configurable limits for query execution to prevent unbounded resource consumption.
/// </summary>
public sealed class QueryExecutionLimits
{
    /// <summary>
    /// Default execution limits.
    /// </summary>
    public static readonly QueryExecutionLimits Default = new();

    /// <summary>
    /// Maximum number of items that can be materialized into a single in-memory collection.
    /// Prevents unbounded sequences from exhausting memory.
    /// Default: 1,000,000.
    /// </summary>
    public int MaxResultItems { get; init; } = 2_000_000;

    /// <summary>
    /// Maximum recursion depth for tree traversal and function calls.
    /// Prevents stack overflow on deep or cyclic structures.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a <b>security boundary</b> that protects against denial-of-service via deeply
    /// recursive queries. The default of 1,000 is sufficient for virtually all real-world queries.
    /// Queries that exceed this limit are terminated with error FOER0000.
    /// </para>
    /// <para>
    /// To allow deeper recursion (e.g., for mathematical computations), increase this value.
    /// Note that very deep recursion also increases memory usage and execution time.
    /// A future optimization (tail-call elimination) may remove this limit for tail-recursive functions.
    /// </para>
    /// </remarks>
    public int MaxRecursionDepth { get; init; } = 1_000;

    /// <summary>
    /// Longest a single regular-expression operation (fn:matches, fn:replace, fn:tokenize,
    /// fn:analyze-string) may run before it is abandoned.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a <b>security boundary</b>. .NET cannot cancel a regex match in progress, so a
    /// pattern with catastrophic backtracking (<c>(a+)+b</c> against a run of <c>a</c>s takes time
    /// exponential in the input) would otherwise run on after the query's cancellation token
    /// fires, holding a thread for minutes or longer. A timed-out operation fails with FOER0000, or
    /// with <see cref="OperationCanceledException"/> when the query was cancelled meanwhile.
    /// </para>
    /// <para>
    /// Default: <c>null</c>, which applies no timeout of the engine's own and leaves .NET's
    /// process-wide default in force (the <c>REGEX_DEFAULT_MATCH_TIMEOUT</c> AppContext value,
    /// infinite unless the host sets it). A host that runs untrusted queries should set this, at
    /// or below its query time limit: after cancellation a match runs on until it expires.
    /// </para>
    /// <para>
    /// It bounds the schema's <c>pattern</c> facets too. A lower limit lowers the limit of the
    /// schema provider for every later query or transformation that uses it, and the limit stays
    /// lowered (see <see cref="XsdSchemaProvider.PatternMatchTimeout"/>).
    /// </para>
    /// </remarks>
    public TimeSpan? RegexMatchTimeout { get; init; }

    /// <summary>
    /// Longest string, in UTF-16 code units, that one string-building operation may produce:
    /// fn:concat, fn:string-join, the <c>||</c> operator, string constructors,
    /// fn:codepoints-to-string, fn:replace, fn:serialize and the other functions that return a
    /// string longer than their arguments, and the text that a node constructor joins.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a <b>security boundary</b>. An expression can build a very large string without
    /// reading any input, for example <c>string-join(for $i in 1 to 10000000 return 'xxxxxxxxxx')</c>,
    /// and it does so faster than a time limit can cancel it. An operation that would go past the
    /// limit fails with FOER0000 before it builds the string, or while it builds it, so the
    /// memory used stays near the limit. The error is an <see cref="XQueryRuntimeException"/>.
    /// </para>
    /// <para>
    /// The limit is per string, not per query: many strings, each under the limit, can still
    /// use more memory together. It does not limit strings that are read from input, such as
    /// the string value of a large document.
    /// </para>
    /// <para>
    /// Default: <c>null</c>, no limit. A host that runs untrusted queries should set it.
    /// </para>
    /// </remarks>
    public int? MaxStringLength { get; init; }
}

/// <summary>
/// Applies <see cref="QueryExecutionLimits.MaxStringLength"/> where a string is built.
/// </summary>
internal static class StringLengthLimit
{
    internal static int? Of(Ast.ExecutionContext? context)
        => (context as QueryExecutionContext)?.Limits.MaxStringLength;

    /// <summary>Throws when <paramref name="length"/> is over the limit.</summary>
    internal static void Check(Ast.ExecutionContext? context, long length, string operation)
    {
        if (Of(context) is int max && length > max)
            throw Exceeded(operation, max, length);
    }

    internal static XQueryRuntimeException Exceeded(string operation, int max, long length)
        => new("FOER0000",
            $"{operation} would build a string of at least {length} characters, more than " +
            $"QueryExecutionLimits.MaxStringLength ({max})");

    /// <summary>
    /// Joins <paramref name="parts"/> with <paramref name="separator"/>, and stops before the
    /// result goes past the limit, so a long sequence never builds the whole string.
    /// </summary>
    internal static string Join(Ast.ExecutionContext? context, string separator, IEnumerable<string> parts, string operation)
    {
        if (Of(context) is not int max)
            return string.Join(separator, parts);
        var sb = new System.Text.StringBuilder();
        var first = true;
        foreach (var part in parts)
        {
            long next = (long)sb.Length + (first ? 0 : separator.Length) + part.Length;
            if (next > max)
                throw Exceeded(operation, max, next);
            if (!first) sb.Append(separator);
            sb.Append(part);
            first = false;
        }
        return sb.ToString();
    }

    /// <summary>
    /// <c>regex.Replace(input, replacement)</c> that stops as soon as the result would go past
    /// the limit, so a long replacement repeated over many matches never builds the whole result.
    /// </summary>
    internal static string RegexReplace(Ast.ExecutionContext? context, System.Text.RegularExpressions.Regex regex,
        string input, string replacement, string operation)
    {
        if (Of(context) is not int max)
            return regex.Replace(input, replacement);
        long built = 0;
        var end = 0;
        return regex.Replace(input, m =>
        {
            var r = m.Result(replacement);
            built += (m.Index - end) + r.Length;
            end = m.Index + m.Length;
            if (built + (input.Length - end) > max)
                throw Exceeded(operation, max, built + (input.Length - end));
            return r;
        });
    }

    /// <summary>Returns <paramref name="result"/>, or throws when it is longer than the limit.</summary>
    internal static string Checked(Ast.ExecutionContext? context, string result, string operation)
    {
        Check(context, result.Length, operation);
        return result;
    }

    /// <summary>Appends <paramref name="text"/> to <paramref name="sb"/> when the result stays within the limit.</summary>
    internal static System.Text.StringBuilder Append(Ast.ExecutionContext? context, System.Text.StringBuilder sb, string? text, string operation)
    {
        if (text is not null)
        {
            CheckAppend(context, sb, text.Length, operation);
            sb.Append(text);
        }
        return sb;
    }

    /// <summary>Throws when appending <paramref name="extra"/> characters to <paramref name="sb"/> goes past the limit.</summary>
    internal static void CheckAppend(Ast.ExecutionContext? context, System.Text.StringBuilder sb, int extra, string operation)
    {
        if (Of(context) is int max && (long)sb.Length + extra > max)
            throw Exceeded(operation, max, (long)sb.Length + extra);
    }
}

/// <summary>
/// Runtime context for query execution.
/// Implements the Ast.ExecutionContext interface.
/// </summary>
public sealed class QueryExecutionContext : Ast.ExecutionContext, IDisposable
{
    // The XSLT engine builds a context for every XPath evaluation (each xsl:if test, with-param and value-of),
    // so only what every evaluation uses is allocated up front: the root variable scope and the focus stack.
    // Everything else is created on first use.
    private readonly Stack<Scope> _scopes = new();
    private Stack<Scope>? _scopePool;
    private readonly Stack<Focus> _focus = new();
    private readonly FunctionLibrary _functions;
    private readonly INodeProvider? _nodeProvider;
    private Stack<INodeProvider>? _supplementaryNodeProviders;
    private readonly IMetadataProvider? _metadataProvider;
    private readonly IDocumentResolver? _documentResolver;
    private CapturedInstant? _currentDateTime;
    private int _functionCallDepth;
    private Dictionary<QName, object?>? _externalVariables;

    /// <summary>A context item with its position and size; the three are always pushed and popped together.</summary>
    private readonly record struct Focus(object? Item, int Position, int Size);

    /// <summary>The instant <see cref="CurrentDateTime"/> captured, published as one reference.</summary>
    private sealed record CapturedInstant(DateTimeOffset Value);

    /// <summary>
    /// Full-text relevance scores recorded by successful contains-text evaluations, keyed by the
    /// node's identity in its store (document + node id). Keying by .NET object identity missed a
    /// node re-materialized between the match and the phx:score call (#71). A node matched more
    /// than once keeps its highest score. Atomic search contexts have no identity and are keyed by
    /// value.
    /// </summary>
    private Dictionary<object, double>? _fullTextScores;

    private static object FullTextScoreKey(object node)
        => node is XdmNode n ? (n.Document, n.Id) : node;

    private List<FullTextScoreCollection>? _scoreCollections;

    /// <summary>Starts collecting the full-text scores made until <see cref="EndScoreCollection"/>.</summary>
    internal FullTextScoreCollection BeginScoreCollection()
    {
        var collection = new FullTextScoreCollection();
        (_scoreCollections ??= []).Add(collection);
        return collection;
    }

    internal void EndScoreCollection(FullTextScoreCollection collection) => _scoreCollections?.Remove(collection);

    /// <summary>
    /// The relevance of the value of <paramref name="expression"/> (let score, Full Text 3.0
    /// §4.4): 0 when its effective boolean value is false; otherwise the best score of the
    /// full-text matches made while evaluating it, or 1 when it made none.
    /// </summary>
    internal async ValueTask<double> ScoreOfAsync(PhysicalOperator expression)
    {
        var collection = BeginScoreCollection();
        var values = new List<object?>();
        try
        {
            await foreach (var item in expression.ExecuteGuarded(this).ConfigureAwait(false))
                values.Add(item);
        }
        finally
        {
            EndScoreCollection(collection);
        }
        bool truth;
        try
        {
            truth = EffectiveBooleanValue(values.Count == 1 ? values[0] : values.ToArray());
        }
        catch (XQueryRuntimeException)
        {
            // A sequence with no effective boolean value (several atomic values) has some value.
            truth = values.Count > 0;
        }
        return truth ? collection.Best ?? 1.0 : 0.0;
    }

    /// <summary>Records a full-text score for a node (called by FtContainsOperator).</summary>
    public void SetFullTextScore(object? node, double score)
    {
        if (_scoreCollections is not null)
            foreach (var collection in _scoreCollections)
                collection.Add(node is null ? null : FullTextScoreKey(node), score);
        if (node == null) return;
        var scores = _fullTextScores ??= [];
        var key = FullTextScoreKey(node);
        if (!scores.TryGetValue(key, out var existing) || score > existing)
            scores[key] = score;
    }

    /// <summary>Gets the full-text score for a node (called by phx:score()); 0 when it never matched.</summary>
    public double GetFullTextScore(object? node)
        => node != null && _fullTextScores != null && _fullTextScores.TryGetValue(FullTextScoreKey(node), out var score)
            ? score
            : 0.0;

    /// <summary>
    /// Pending Update List for XQuery Update Facility.
    /// Collects update primitives during query evaluation.
    /// Applied atomically after the query completes.
    /// </summary>
    public Ast.PendingUpdateList PendingUpdates
    {
        get => _pendingUpdates ??= new();
        set => _pendingUpdates = value;
    }
    private Ast.PendingUpdateList? _pendingUpdates;

    /// <summary>
    /// When <c>true</c>, a run of a plan (<see cref="ExecutionPlan.ExecuteAsync"/>) leaves the pending
    /// updates it collected in <see cref="PendingUpdates"/> when its items end, and changes no store;
    /// the host applies them with <see cref="PendingUpdateApplicator.ApplyUpdates"/>. Default
    /// <c>false</c>: the run applies them when its items end.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both places where a run applies its updates obey it: the run with an implicit timezone and the
    /// run without one. The items of a run are the same with and without it.
    /// </para>
    /// <para>
    /// The list is complete only when the caller has read every item of the run: the updates of the
    /// items not read were not collected. Without this flag, a caller that stops reading early applies
    /// nothing.
    /// </para>
    /// <para>
    /// The updates of a copy (<c>copy ... modify ... return</c>) are not in the list: the copy-modify
    /// expression applies them to its copies itself, with or without this flag.
    /// </para>
    /// <para>
    /// With this flag <c>fn:put</c> is not authorised when it is called, so a run with no
    /// <see cref="ResourcePolicy"/> can collect it: the write is authorised by the policy, and taken
    /// by the resolver, of the context given to <see cref="PendingUpdateApplicator.ApplyUpdates"/>,
    /// which refuses it (<c>phx:XUDY9001</c>) when that context has no policy. Without the flag
    /// <c>fn:put</c> is refused at the call when there is no policy.
    /// </para>
    /// </remarks>
    public bool DeferPendingUpdates { get; set; }

    public QueryExecutionContext(
        ContainerId container,
        FunctionLibrary? functions = null,
        INodeProvider? nodeProvider = null,
        IMetadataProvider? metadataProvider = null,
        IDocumentResolver? documentResolver = null,
        QueryExecutionLimits? limits = null,
        Func<NamespaceId, string?>? namespaceResolver = null,
        ISchemaProvider? schemaProvider = null,
        CancellationToken cancellationToken = default)
    {
        Container = container;
        _functions = functions ?? FunctionLibrary.Standard;
        _nodeProvider = nodeProvider;
        _metadataProvider = metadataProvider;
        _documentResolver = documentResolver;
        SchemaProvider = schemaProvider;
        CancellationToken = cancellationToken;
        Limits = limits ?? QueryExecutionLimits.Default;
        // The patterns of a schema type are matched inside the schema provider, which no
        // per-call limit reaches; hand it this query's.
        if (schemaProvider is not null && Limits.RegexMatchTimeout is { } regexLimit)
            schemaProvider.LimitPatternMatchTime(regexLimit);
        NamespaceResolver = namespaceResolver;
        _scopes.Push(new Scope());
    }

    /// <summary>
    /// Optional schema provider for schema-aware query processing.
    /// Null when running in basic (non-schema-aware) conformance mode.
    /// </summary>
    public ISchemaProvider? SchemaProvider { get; }

    /// <summary>
    /// The container being queried.
    /// </summary>
    public ContainerId Container { get; }

    /// <summary>
    /// Cancellation token for the query.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Execution limits for this query.
    /// </summary>
    public QueryExecutionLimits Limits { get; }

    /// <summary>
    /// Optional synchronous observer invoked immediately before each physical operator executes.
    /// Debuggers can block this callback to pause the query at an operator's source location.
    /// </summary>
    public Action<PhysicalOperator, QueryExecutionContext>? TraceListener { get; set; }

    /// <summary>Invokes the context's <see cref="TraceListener"/>, if a host installed one.</summary>
    internal static void Trace(QueryExecutionContext? context, PhysicalOperator op) =>
        context?.TraceListener?.Invoke(op, context);

    /// <summary>
    /// How many fn:load-xquery-module calls this context is nested inside: 0 for a query's own
    /// context, one more for the context of each module loaded from it.
    /// </summary>
    internal int ModuleLoadDepth { get; set; }

    /// <summary>
    /// The node provider for loading nodes by ID.
    /// </summary>
    /// <summary>
    /// The host's module maps from the compilation, for modules resolved at run time
    /// (fn:load-xquery-module). Set by <see cref="ModuleMapScopeOperator"/>; null when the host
    /// supplied none.
    /// </summary>
    public IReadOnlyDictionary<string, List<string>>? ExternalModules { get; set; }

    /// <summary>Location-hint → file map from the compilation; see <see cref="ExternalModules"/>.</summary>
    public IReadOnlyDictionary<string, string>? ExternalModuleLocations { get; set; }

    public INodeProvider? NodeProvider => _nodeProvider;

    /// <summary>Node identity and document order of this run (<see cref="NodeIdentity"/>).</summary>
    internal NodeIdentity Identity => _identity ??= new NodeIdentity(_nodeProvider);
    private NodeIdentity? _identity;

    /// <summary>
    /// Gets the node store for tree navigation, wrapping the node provider and namespace resolver.
    /// </summary>
    public INodeStore? NodeStore => _nodeStore ??= _nodeProvider != null
        ? (_nodeProvider is INodeStore ns ? ns : new NodeStoreAdapter(_nodeProvider, NamespaceResolver))
        : null;
    private INodeStore? _nodeStore;

    /// <summary>
    /// The metadata provider for resolving document metadata.
    /// </summary>
    public IMetadataProvider? MetadataProvider => _metadataProvider;

    /// <summary>
    /// The document resolver for fn:doc() and fn:collection().
    /// </summary>
    public IDocumentResolver? DocumentResolver => _documentResolver;

    /// <summary>
    /// The resource policy for this execution: set by <see cref="QueryEngine.ResourcePolicy"/>,
    /// or taken from a <see cref="Security.PolicyEnforcingResolver"/> passed as the document
    /// resolver. Null means unrestricted.
    /// </summary>
    public Security.ResourcePolicy? ResourcePolicy
    {
        get => _resourcePolicy ?? (_documentResolver as Security.PolicyEnforcingResolver)?.Policy;
        init => _resourcePolicy = value;
    }

    private readonly Security.ResourcePolicy? _resourcePolicy;

    Security.ResourcePolicy? Ast.ExecutionContext.ResourcePolicy => ResourcePolicy;

    /// <summary>
    /// Resolves <see cref="IndexLookupOperator"/> dispatches to the storage tier.
    /// Set per-query when an indexed plan needs to actually hit the indexer; left
    /// null when no index layer is wired (the operator then yields nothing, which
    /// is fine for unit tests that only inspect plan shape). The XQuery layer
    /// doesn't construct one itself — the host (Storage/Indexing) attaches an
    /// implementation when it builds the context.
    /// </summary>
    public IIndexLookupResolver? IndexLookupResolver { get; set; }

    /// <summary>
    /// The full-text analyzers of the engine that runs this query; null for the built-in
    /// <see cref="FullText.StandardFullTextAnalyzer"/>.
    /// </summary>
    public FullText.FullTextAnalyzerRegistry? FullTextAnalyzers { get; set; }

    /// <summary>The stop word lists and thesauri of the engine that runs this query; null for none.</summary>
    public FullText.IFullTextResourceResolver? FullTextResources { get; set; }

    /// <summary>The candidate source of the engine that runs this query; null to evaluate every item.</summary>
    public FullText.IFullTextCandidateSource? FullTextCandidates { get; set; }

    /// <summary>
    /// Whether XPath 1.0 backwards-compatible mode is active.
    /// When true, general comparisons with boolean operands convert both to boolean.
    /// </summary>
    public bool BackwardsCompatible { get; set; }

    /// <summary>
    /// When true, the expression is being evaluated inside xsl:evaluate.
    /// XSLT-specific functions (system-property, current-output-uri, etc.) must raise XTDE3160.
    /// </summary>
    public bool InsideXslEvaluate { get; set; }

    /// <summary>
    /// How many dynamic function calls are being evaluated: calls through a function item (<c>$f()</c>), and inline
    /// function bodies however they are invoked. Zero for a static call. A host function reads it to tell the two
    /// apart; XSLT's <c>current-output-uri()</c> is absent inside a dynamic call (XSLT 3.0, spec bug 30411).
    /// </summary>
    public int DynamicCallDepth { get; private set; }

    internal void EnterDynamicCall() => DynamicCallDepth++;

    internal void ExitDynamicCall() => DynamicCallDepth--;

    /// <summary>
    /// The default collation URI for string comparisons and functions.
    /// When set to a case-insensitive collation, value comparisons and 2-arity
    /// string functions (starts-with, contains, etc.) use case-insensitive matching.
    /// </summary>
    public string? DefaultCollation { get; set; }

    /// <summary>
    /// The default language for fn:default-language().
    /// When null, falls back to <see cref="System.Globalization.CultureInfo.CurrentCulture"/>.
    /// Conformance tests set this via the "default-language" dependency.
    /// </summary>
    public string? DefaultLanguage { get; set; }

    /// <summary>
    /// The implicit timezone of this query (XPath 3.1 §2.1.2): the timezone a date, time or
    /// dateTime with none of its own is taken to be in, and the timezone of
    /// <c>fn:current-dateTime()</c>. Null, the default, is what the host set around the call
    /// with <see cref="Xdm.ImplicitTimezone.Use"/>, or else the timezone of the machine.
    /// </summary>
    /// <remarks>
    /// It is in effect while a plan runs in this context, for this query only: queries that run
    /// side by side can each have their own. Set it before the query reads the current date or
    /// time. A host that wants the same answers on every machine sets <see cref="TimeSpan.Zero"/>.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The offset is not a whole number of minutes between -14:00 and +14:00.
    /// </exception>
    public TimeSpan? ImplicitTimezone
    {
        get => _implicitTimezone;
        set
        {
            // The check of the range is Core's.
            using (Xdm.ImplicitTimezone.Use(value)) { }
            _implicitTimezone = value;
        }
    }

    private TimeSpan? _implicitTimezone;

    /// <summary>
    /// Gets the current date/time (stable for the duration of the query). The clock is read the first time the
    /// value is needed and that instant is kept, so every later read in this context returns the same value and a
    /// context whose query never asks does not read the clock at all.
    /// </summary>
    /// <remarks>
    /// The first capture is atomic: concurrent first readers race to publish their reading and all of them return the
    /// one that won, so no two readers of this context can see different instants.
    /// </remarks>
    public DateTimeOffset CurrentDateTime
    {
        get
        {
            var captured = _currentDateTime;
            if (captured is null)
            {
                // In the implicit timezone, so that fn:current-dateTime(), fn:current-date(),
                // fn:current-time() and fn:implicit-timezone() agree with each other and with
                // every comparison of the query.
                var now = (ImplicitTimezone ?? Xdm.ImplicitTimezone.Configured) is { } zone
                    ? DateTimeOffset.UtcNow.ToOffset(zone)
                    : DateTimeOffset.Now;
                Interlocked.CompareExchange(ref _currentDateTime, new CapturedInstant(now), null);
                captured = _currentDateTime!;
            }
            return captured.Value;
        }
    }

    /// <summary>
    /// Gets the current date (stable for the duration of the query).
    /// </summary>
    public DateOnly CurrentDate => DateOnly.FromDateTime(CurrentDateTime.DateTime);

    /// <summary>
    /// Gets the current time (stable for the duration of the query).
    /// </summary>
    public TimeOnly CurrentTime => TimeOnly.FromDateTime(CurrentDateTime.DateTime);

    /// <summary>
    /// Gets the function library.
    /// </summary>
    public FunctionLibrary Functions => _functions;

    /// <summary>
    /// Resolves a NamespaceId to its URI string. Used by namespace-uri() and related functions.
    /// </summary>
    public Func<NamespaceId, string?>? NamespaceResolver { get; }

    /// <summary>
    /// In-scope namespace prefix bindings (prefix → URI) from the static context.
    /// Used by XSLT functions like system-property() to resolve prefixed QName string arguments.
    /// </summary>
    public IReadOnlyDictionary<string, string>? PrefixNamespaceBindings { get; set; }

    /// <summary>
    /// The original prolog-level namespace bindings (prefix → URI), set once by ModuleOperator.
    /// Used to distinguish prolog bindings from those added by enclosing direct element constructors.
    /// Per XQuery 3.1 §3.7.1, direct constructors inherit namespaces from enclosing constructors
    /// but NOT from prolog declarations (unless the namespace is actually used).
    /// </summary>
    public IReadOnlyDictionary<string, string>? PrologNamespaceBindings { get; set; }

    /// <summary>
    /// Prefix → URI bindings contributed by enclosing direct element constructors, excluding
    /// prolog declarations. Accumulates as constructors nest. Used for copy-namespaces inherit
    /// semantics (XQuery 3.1 §3.9.3.1): a copied element inherits the in-scope namespaces of
    /// the NEW parent constructor, which are precisely the bindings from enclosing xmlns:* attrs
    /// plus the enclosing element's own prefix binding. Prolog-declared namespaces only become
    /// in-scope on an element if they are USED (as an element or attribute prefix).
    /// </summary>
    public IReadOnlyDictionary<string, string>? EnclosingConstructorBindings { get; set; }

    /// <summary>
    /// The static base URI for this execution context.
    /// Used by fn:static-base-uri() and fn:resolve-uri($relative).
    /// </summary>
    public string? StaticBaseUri { get; set; }

    private SourceLocation? _currentLocation;

    /// <summary>
    /// The source location of the AST node currently being evaluated, or <c>null</c>
    /// when no operator has installed one. Pushed via <see cref="PushLocation"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Used by <see cref="Error(string, string)"/> and <see cref="Error(string, string, Exception)"/>
    /// to auto-attach module/line/column to runtime exceptions, so consumers (LSP,
    /// diagnostic UIs, log readers) get actionable error locations without each raise
    /// site having to thread <see cref="SourceLocation"/> by hand.
    /// </para>
    /// <para>
    /// Operators install their AST node's location around their core evaluation —
    /// <c>using var _ = context.PushLocation(this.Location);</c> — so any exception that
    /// fires from the operator's body (or a function it calls) inherits the closest
    /// known location. Null pushes are no-ops, so operators with no location info
    /// (synthetic / generated) leave the prior location in place.
    /// </para>
    /// </remarks>
    public SourceLocation? CurrentLocation => _currentLocation;

    /// <summary>
    /// Pushes <paramref name="location"/> as the current source location for the
    /// duration of the returned scope. Disposing the scope restores the previous
    /// location. A <c>null</c> push leaves the prior location unchanged so callers
    /// don't need to null-check before pushing.
    /// </summary>
    /// <param name="location">The location to install, or <c>null</c> to keep the current one.</param>
    /// <returns>A stack-allocated scope; dispose (via <c>using</c>) to restore.</returns>
    /// <example>
    /// <code>
    /// using var _ = context.PushLocation(this.Location);
    /// // any exception raised below auto-picks up `this.Location`
    /// </code>
    /// </example>
    public LocationScope PushLocation(SourceLocation? location)
    {
        if (location is null) return new LocationScope(this, null, false);
        var prior = _currentLocation;
        _currentLocation = location;
        return new LocationScope(this, prior, true);
    }

    /// <summary>
    /// Disposable scope returned by <see cref="PushLocation"/>. Restores the prior
    /// location on <see cref="Dispose"/>. Implemented as a struct (not <c>ref struct</c>)
    /// so it can live in async-iterator state machines — operators wrap their
    /// <c>async IAsyncEnumerable</c> bodies with <c>using var _ = ctx.PushLocation(...)</c>
    /// and the scope survives await suspensions.
    /// </summary>
#pragma warning disable CA1815 // override Equals — equality on a use-once disposable scope is meaningless
    public struct LocationScope : IDisposable
#pragma warning restore CA1815
    {
        private readonly QueryExecutionContext _ctx;
        private readonly SourceLocation? _prior;
        private readonly bool _pushed;
        private bool _disposed;

        internal LocationScope(QueryExecutionContext ctx, SourceLocation? prior, bool pushed)
        {
            _ctx = ctx;
            _prior = prior;
            _pushed = pushed;
            _disposed = false;
        }

        /// <summary>Restores the prior <see cref="CurrentLocation"/>. Idempotent.</summary>
        public void Dispose()
        {
            if (_disposed || !_pushed) return;
            _ctx._currentLocation = _prior;
            _disposed = true;
        }
    }

    /// <summary>
    /// Constructs an <see cref="XQueryException"/> tagged with <see cref="CurrentLocation"/>.
    /// Use as <c>throw context.Error("XPTY0004", "...");</c> instead of constructing the
    /// exception directly so module/line/column are picked up automatically.
    /// </summary>
    /// <param name="errorCode">Standard XQuery error code (e.g. <c>"XPTY0004"</c>).</param>
    /// <param name="message">Human-readable description.</param>
    public Functions.XQueryException Error(string errorCode, string message)
        => new(errorCode, message, _currentLocation);

    /// <summary>
    /// Same as <see cref="Error(string, string)"/> but wraps an inner exception.
    /// </summary>
    public Functions.XQueryException Error(string errorCode, string message, Exception innerException)
        => new(errorCode, message, innerException, _currentLocation);

    /// <summary>
    /// Decimal format properties for format-number().
    /// Key is the format name (empty string for the default decimal format).
    /// </summary>
    public Dictionary<string, Analysis.DecimalFormatProperties> DecimalFormats => _decimalFormats ??= new();
    private Dictionary<string, Analysis.DecimalFormatProperties>? _decimalFormats;

    IReadOnlyDictionary<string, Analysis.DecimalFormatProperties>? Ast.ExecutionContext.DecimalFormats => DecimalFormats;

    /// <summary>
    /// Target namespace URI of the library module currently executing.
    /// Set by <see cref="InlineFunctionItem"/> when invoking a function from an imported
    /// module and restored when the call returns. Used by <c>fn:format-number</c> to resolve
    /// unqualified decimal-format names against the declaring module's namespace (XQuery 4.0
    /// §4.18 module isolation — the same NCName in two different modules must not collide).
    /// Null during main-module execution.
    /// </summary>
    public string? CurrentModuleNamespace { get; set; }

    /// <summary>
    /// Where the module whose code is running was loaded from: the main module's location as
    /// the host gave it, and inside a function or variable of a library module, that module's.
    /// A module cannot change it; <c>declare base-uri</c> changes <see cref="StaticBaseUri"/>
    /// only. This, not the static base URI, is what a host's resolver is told about who asks.
    /// </summary>
    public string? ModuleLocation { get; set; }

    /// <summary>
    /// Mapping from resolved absolute URI to local file path.
    /// Used by fn:unparsed-text to resolve http:// URIs to local resource files.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ResourceMappings { get; private set; }

    /// <summary>Sets the resource URI-to-file-path mappings for this context.</summary>
    public void SetResourceMappings(Dictionary<string, string> mappings) => ResourceMappings = mappings;

    IReadOnlyDictionary<string, string>? Ast.ExecutionContext.ResourceMappings => ResourceMappings;

    /// <summary>
    /// Boundary-space policy from prolog: true = strip whitespace-only text in constructors.
    /// Default is false (preserve), matching XQuery 3.1 implementation-defined default.
    /// </summary>
    public bool BoundarySpaceStrip { get; set; }

    /// <summary>
    /// Copy-namespaces mode from prolog (XQuery 3.1 §3.9.3.1).
    /// Default is PreserveInherit.
    /// </summary>
    public Analysis.CopyNamespacesMode CopyNamespacesMode { get; set; } =
        Analysis.CopyNamespacesMode.PreserveInherit;

    /// <summary>
    /// Construction mode from prolog (XQuery 3.1 §3.9.1.2).
    /// Default is Preserve.
    /// </summary>
    public Analysis.ConstructionMode ConstructionMode { get; set; } =
        Analysis.ConstructionMode.Preserve;

    /// <summary>
    /// Optional fallback for variable resolution. When set, called when a variable is not found
    /// in any scope. Used by XSLT to trigger lazy initialization of pending global variables.
    /// Returns (true, value) if handled, (false, null) otherwise.
    /// </summary>
    public Func<QName, (bool found, object? value)>? VariableFallback { get; set; }

    /// <summary>
    /// Binds a variable in the current scope.
    /// </summary>
    public void BindVariable(QName name, object? value)
    {
        _scopes.Peek().Variables[name] = value;
    }

    /// <summary>
    /// Replaces the nearest in-scope binding for a debugger or other host. Returns false when the
    /// name is external or not currently bound.
    /// </summary>
    public bool ReplaceVariable(QName name, object? value)
    {
        foreach (var scope in _scopes)
        {
            if (scope.VariablesOrNull is { } variables && variables.ContainsKey(name))
            {
                variables[name] = value;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Gets a bound variable value.
    /// </summary>
    public object? GetVariable(QName name) => StringSlice.Materialize(GetVariableRaw(name));

    /// <summary>
    /// The value bound to <paramref name="name"/> as stored: possibly a <see cref="StringSlice"/>,
    /// which only <see cref="StringSliceEvaluation"/> reads. Everything else uses
    /// <see cref="GetVariable"/>.
    /// </summary>
    internal object? GetVariableRaw(QName name)
    {
        foreach (var scope in _scopes)
        {
            if (scope.VariablesOrNull is { } vars && vars.TryGetValue(name, out var value))
                return value;
        }
        // Try fallback (used by XSLT for lazy global variable initialization)
        if (VariableFallback != null)
        {
            var (found, fallbackValue) = VariableFallback(name);
            if (found)
                return fallbackValue;
        }
        throw new XQueryRuntimeException("XPST0008", $"Variable ${name} not bound");
    }

    /// <summary>
    /// Tries to get a bound variable value.
    /// </summary>
    public bool TryGetVariable(QName name, out object? value)
    {
        foreach (var scope in _scopes)
        {
            if (scope.VariablesOrNull is { } vars && vars.TryGetValue(name, out value))
            {
                value = StringSlice.Materialize(value);
                return true;
            }
        }
        value = null;
        return false;
    }

    /// <summary>
    /// Sets an external variable value to be used when <c>declare variable $name external</c>
    /// is evaluated. Call this before executing the query.
    /// </summary>
    /// <param name="name">The QName of the external variable (must match the declaration).</param>
    /// <param name="value">The value to bind.</param>
    public void SetExternalVariable(QName name, object? value)
    {
        CheckIncomingNodes(value);
        (_externalVariables ??= new())[name] = value;
    }

    /// <summary>
    /// Sets an external variable by local name (assumes no namespace).
    /// Convenience overload for the common case.
    /// </summary>
    /// <param name="localName">The local name of the external variable.</param>
    /// <param name="value">The value to bind.</param>
    public void SetExternalVariable(string localName, object? value)
    {
        CheckIncomingNodes(value);
        (_externalVariables ??= new())[new QName(NamespaceId.None, localName)] = value;
    }

    /// <summary>
    /// Tries to get an external variable binding. Used by <see cref="VariableDeclarationOperator"/>
    /// during execution of external variable declarations.
    /// </summary>
    internal bool TryGetExternalVariable(QName name, out object? value)
    {
        if (_externalVariables is null)
        {
            value = null;
            return false;
        }
        if (_externalVariables.TryGetValue(name, out value))
            return true;

        // Fallback: match by (ExpandedNamespace URI, LocalName) when NamespaceId differs
        // between the static analysis context and the external binding context.
        // This happens when external variables are bound via a different namespace interning
        // table (e.g., XdmDocumentStore vs StaticContext).
        if (name.ExpandedNamespace != null || name.Namespace != NamespaceId.None)
        {
            foreach (var (key, val) in _externalVariables)
            {
                if (key.LocalName != name.LocalName) continue;
                // Match by ExpandedNamespace URI
                var keyUri = key.ExpandedNamespace ?? key.RuntimeNamespace;
                var nameUri = name.ExpandedNamespace ?? name.RuntimeNamespace;
                if (keyUri != null && nameUri != null && keyUri == nameUri)
                {
                    value = val;
                    return true;
                }
            }
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Pushes a new variable scope, reusing a pooled scope if available.
    /// </summary>
    public void PushScope()
    {
        var scope = _scopePool is { Count: > 0 } pool ? pool.Pop() : new Scope();
        _scopes.Push(scope);
    }

    /// <summary>
    /// Pops the current variable scope and returns it to the pool.
    /// </summary>
    public void PopScope()
    {
        var scope = _scopes.Pop();
        scope.VariablesOrNull?.Clear();
        (_scopePool ??= new()).Push(scope);
    }

    /// <summary>
    /// Pushes a context item.
    /// </summary>
    public void PushContextItem(object? item, int position = 1, int size = 1)
    {
        _focus.Push(new Focus(item, position, size));
    }

    /// <summary>
    /// Pops the context item.
    /// </summary>
    public void PopContextItem()
    {
        _focus.Pop();
    }

    /// <summary>
    /// Sentinel value indicating the focus is absent (XPDY0002 on access).
    /// </summary>
    public static readonly object AbsentFocus = new();

    /// <summary>
    /// Gets the current context item.
    /// </summary>
#pragma warning disable CA1065 // XQuery spec mandates XPDY0002 when focus is absent
    public object? ContextItem
    {
        get
        {
            if (_focus.Count == 0) return null;
            var item = _focus.Peek().Item;
            if (ReferenceEquals(item, AbsentFocus))
                throw new XQueryRuntimeException("XPDY0002", "Context item is absent");
            return item;
        }
    }

    /// <summary>
    /// Gets the current position (1-based).
    /// </summary>
    public int Position
    {
        get
        {
            if (_focus.Count == 0 || ReferenceEquals(_focus.Peek().Item, AbsentFocus))
                throw new XQueryRuntimeException("XPDY0002", "Context position is absent");
            return _focus.Peek().Position;
        }
    }

    /// <summary>
    /// Gets the context size.
    /// </summary>
    public int Last
    {
        get
        {
            if (_focus.Count == 0 || ReferenceEquals(_focus.Peek().Item, AbsentFocus))
                throw new XQueryRuntimeException("XPDY0002", "Context size is absent");
            return _focus.Peek().Size;
        }
    }
#pragma warning restore CA1065

    /// <summary>
    /// Pushes a supplementary node provider that will be checked before the main provider.
    /// Used by transform copy/modify/return to make deep-copied nodes resolvable.
    /// </summary>
    public void PushNodeProvider(INodeProvider provider)
    {
        (_supplementaryNodeProviders ??= new()).Push(provider);
    }

    /// <summary>
    /// The copy store of the modify clause that is running, or <c>null</c>. A copy modify
    /// expression sets it for its modify clause only, with that clause's pending update list:
    /// its copy and return clauses update what the expression around them updates.
    /// </summary>
    internal InMemoryUpdatableNodeStore? ModifyClauseStore { get; set; }

    /// <summary>
    /// The store that update primitives of the running expression apply to: the copy/modify
    /// overlay when a modify clause is running, else the main provider when it is updatable in
    /// memory; <c>null</c> otherwise. It was the overlay as long as the copy modify expression ran,
    /// so the content of an update in its return clause was copied into the overlay, and had gone
    /// when the query's list was applied (<c>insert node $c into ...</c> placed <c>$c</c> without
    /// its children).
    /// </summary>
    internal InMemoryUpdatableNodeStore? UpdateTargetStore
        => ModifyClauseStore ?? _nodeProvider as InMemoryUpdatableNodeStore;

    /// <summary>
    /// Copies the nodes of an insertion or replacement sequence into the update target store
    /// (XQUF 3.0 §3.2.1, §3.4.1: the sequence is processed as element content, which copies
    /// nodes). The copy is taken now, when the update expression is evaluated, so later
    /// primitives of the same pending update list do not change it. Placing the source objects
    /// themselves re-parented them: after <c>insert node $orig/x into $c/e</c>, <c>$orig/x/..</c>
    /// was the copy's <c>e</c> and the input document had silently changed (BUGS.md #125).
    /// Items that are not nodes are returned unchanged.
    /// </summary>
    /// <param name="items">The sequence, as element content.</param>
    /// <param name="contentStore">The store of the content (<see cref="UpdateTargets.ContentStore"/>).</param>
    internal List<object?> CopyUpdateContent(List<object?> items, INodeBuilder? contentStore)
    {
        if (UpdateTargetStore is { } store)
        {
            // A node of another store is imported first: a copy keeps the namespace ids of its
            // source, which mean other URIs here (xslt BUGS.md #124). The import is in a store of
            // its own, dropped after the copy, so that none of it stays in the query's store. Only
            // that store is read for it: its nodes have no store attached, and LoadNode would read
            // them through the run's providers, where another node can have the same id. A
            // namespace node has its URI, not an id, so it is not imported.
            var queryStore = NodeStore as INodeBuilder;
            InMemoryUpdatableNodeStore? staging = null;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is not XdmNode node)
                    continue;
                items[i] = queryStore is not null && node is not XdmNamespace
                    && ForeignTreeImporter.StageIfForeign(node, queryStore, ref staging) is { } staged
                        ? store.DeepCopy(staged, staging!.GetNode)
                        : store.DeepCopy(node, id => LoadNode(node, id));
            }
            return items;
        }
        // A top-level update (no copy-modify store): the nodes are copied into the query's store,
        // as element content is, and the copies are placed when the query ends. The source
        // objects were placed themselves: a node inserted into its own descendant made the tree
        // a cycle, and an inserted node left its old place (BUGS.md #127).
        // A target in an XdmDocumentStore has a new store of this update for its content
        // (UpdateTargets.ContentStore), whether or not the query has a store that builds nodes: the
        // content was copied into the query's store, and stayed there, unlinked, when the list was
        // then refused.
        if (NodeStore is not INodeBuilder builder
            || (contentStore is XdmDocumentStore ownStore && !ReferenceEquals(ownStore, NodeStore)))
        {
            // The nodes are copied into the new store of this update, and imported from it into the
            // target's store when the list is applied. The source objects were placed themselves: one
            // node was then in two places. A node that no store holds is placed as before (the target's
            // store copies it, PendingUpdateApplicator.RequireContentReadable), and so is all content for
            // a target in a store that is not an XdmDocumentStore.
            if (contentStore is XdmDocumentStore copies)
            {
                for (var i = 0; i < items.Count; i++)
                {
                    if (items[i] is XdmNode node)
                        items[i] = ForeignTreeImporter.ImportIfForeign(node, copies, requireChildren: true);
                }
            }
            return items;
        }
        // A document node in the sequence stands for its children (XQuery 3.1 §3.9.1.3, which
        // XQUF's content processing follows); placed itself, it put a document inside one of its
        // own elements, and the tree became a cycle.
        if (items.Any(static i => i is XdmDocument))
        {
            var expanded = new List<object?>(items.Count);
            foreach (var item in items)
            {
                if (item is XdmDocument d)
                {
                    foreach (var child in d.Children)
                    {
                        if (LoadNode(d, child) is { } c)
                            expanded.Add(c);
                    }
                }
                else
                    expanded.Add(item);
            }
            items = expanded;
        }
        DocumentId? document = null;
        for (var i = 0; i < items.Count; i++)
        {
            switch (items[i])
            {
                case XdmAttribute a:
                    var attributeNamespace = ForeignTreeImporter.NamespaceInTarget(a, builder);
                    var attribute = new XdmAttribute
                    {
                        Id = builder.AllocateId(),
                        Document = document ??= builder.AllocateDocumentId(),
                        Namespace = attributeNamespace,
                        LocalName = a.LocalName,
                        Prefix = a.Prefix,
                        Value = a.Value,
                        TypeAnnotation = a.TypeAnnotation,
                        IsId = a.IsId,
                        IsIdRef = a.IsIdRef,
                    };
                    builder.RegisterNode(attribute);
                    items[i] = attribute;
                    break;
                case XdmNode node and not XdmDocument:
                    var source = ForeignTreeImporter.ImportIfForeign(node, builder);
                    var copy = ElementConstructorOperator.DeepCopyNode(source, builder, document ??= builder.AllocateDocumentId(), parentId: null);
                    // The copy, read back from the builder that registered it. The library's builders
                    // always give it; a host's builder that does not is refused here, before the update
                    // is listed: the content was the original node, placed itself.
                    items[i] = builder.GetNode(copy)
                        ?? throw new InvalidOperationException(
                            $"The node builder ({builder.GetType().Name}) did not return the node {copy} it registered; nothing was changed.");
                    break;
            }
        }
        return items;
    }

    /// <summary>
    /// The namespace id for a URI that a QName made at run time carries (fn:QName, xs:QName):
    /// the id the query's node store gives the URI, so the QName's id is one a store knows, as
    /// a constructed node's is. Without a store that can intern, an id derived from the URI's
    /// hash, as before; such an id is per process and only the carried URI is reliable
    /// (BUGS.md #129).
    /// </summary>
    internal static NamespaceId RuntimeNamespaceId(Ast.ExecutionContext? context, string uri)
    {
        if (uri.Length == 0) return NamespaceId.None;
        if (context is QueryExecutionContext { NodeStore: INodeBuilder builder })
            return builder.InternNamespace(uri);
        return new NamespaceId((uint)Math.Abs(uri.GetHashCode(StringComparison.Ordinal)));
    }

    /// <summary>
    /// Pops the most recently pushed supplementary node provider.
    /// </summary>
    public void PopNodeProvider()
    {
        (_supplementaryNodeProviders ??= new()).Pop();
    }

    /// <summary>
    /// Loads a node by ID. Checks supplementary providers first (LIFO), then the main provider.
    /// </summary>
    public XdmNode? LoadNode(NodeId nodeId)
    {
        if (_supplementaryNodeProviders is { Count: > 0 } providers)
        {
            foreach (var provider in providers)
            {
                var node = provider.GetNode(nodeId);
                if (node != null) return node;
            }
        }
        return _nodeProvider?.GetNode(nodeId);
    }

    /// <summary>
    /// Loads the node <paramref name="nodeId"/> of the tree that <paramref name="from"/> is in.
    /// </summary>
    /// <remarks>
    /// One tree never mixes stores, so a node's children, attributes and parent are in the store
    /// that holds the node. When that store is not one this context works in (a node passed in
    /// from another query or transformation), the id is resolved there; resolving it in this
    /// context's store read whatever node had the same id here (xslt BUGS.md #124). A node no
    /// store attached, or one of this context's own stores, takes the path of
    /// <see cref="LoadNode(NodeId)"/>.
    /// </remarks>
    internal XdmNode? LoadNode(XdmNode from, NodeId nodeId)
    {
        ArgumentNullException.ThrowIfNull(from);
        if (from.Store is { } own && !IsContextStore(own))
            return own.GetNode(nodeId);
        return LoadNode(nodeId);
    }

    /// <inheritdoc cref="LoadNode(XdmNode, NodeId)"/>
    internal XdmNode? LoadNode(XdmNode from, NodeId? nodeId)
    {
        if (!nodeId.HasValue || nodeId.Value == NodeId.None)
            return null;
        return LoadNode(from, nodeId.Value);
    }

    /// <summary>
    /// The namespace URI of the namespace id <paramref name="id"/> as <paramref name="node"/>'s
    /// store gave it: that store for a node of another store (xslt BUGS.md #124), this context's
    /// resolver otherwise. <c>null</c> when the id is unknown there.
    /// </summary>
    internal string? NamespaceUriOf(XdmNode node, NamespaceId id)
    {
        if (id == NamespaceId.None) return "";
        if (node.Store is { } own && !IsContextStore(own))
            return own.GetNamespaceUri(id);
        return NamespaceResolver?.Invoke(id);
    }

    /// <summary>
    /// Refuses a node passed in from outside the query (an external variable, the initial context
    /// item) that no store attached and that this context's store does not hold: its ids would be
    /// read in this store, where they name other nodes or none (xslt BUGS.md #124).
    /// </summary>
    /// <remarks>
    /// A node that names its store is always accepted: it is read in that store. For a node that
    /// names none, "this store holds it" can only be proved by object identity, which an
    /// <see cref="IXdmNodeStore"/> provides (it hands out one object per id). Equal ids, document
    /// ids and names prove nothing: document ids are per store, so two stores can agree on all of
    /// them for different nodes. A provider that is not an <see cref="IXdmNodeStore"/> (a database
    /// that builds a new object per lookup) cannot be checked, and its nodes are accepted as before.
    /// </remarks>
    internal void CheckIncomingNodes(object? value)
    {
        switch (value)
        {
            case XdmNode node:
                CheckIncomingNode(node);
                break;
            case object?[] items:
                foreach (var item in items) CheckIncomingNodes(item);
                break;
            case System.Collections.Generic.IEnumerable<object?> sequence when value is not string:
                foreach (var item in sequence) CheckIncomingNodes(item);
                break;
        }
    }

    private void CheckIncomingNode(XdmNode node)
    {
        if (node.Store != null || node is XdmNamespace || _nodeProvider is not IXdmNodeStore)
            return;
        if (ReferenceEquals(_nodeProvider.GetNode(node.Id), node))
            return;
        throw new XQueryRuntimeException("XPDY9002",
            $"Node {node.Id.Value} ({node.GetType().Name}) passed into the query belongs to another node store, " +
            "and no store is attached to it, so its children, attributes and parent cannot be found. " +
            "Attach it to the store that holds it (XdmNode.AttachStore), or copy it into this query's store.")
        {
            ErrorNamespaceUri = PhoenixmlDb.XQuery.Analysis.WellKnownNamespaces.PhxUri,
            ErrorPrefix = "phx",
        };

    }

    /// <summary>Whether <paramref name="store"/> is the main or a pushed node provider of this context.</summary>
    internal bool IsContextStore(IXdmNodeStore store)
    {
        if (ReferenceEquals(store, _nodeProvider)) return true;
        if (_supplementaryNodeProviders is { Count: > 0 } providers)
        {
            foreach (var provider in providers)
            {
                if (ReferenceEquals(store, provider)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Loads a node by nullable ID.
    /// </summary>
    public XdmNode? LoadNode(NodeId? nodeId)
    {
        if (!nodeId.HasValue || nodeId.Value == NodeId.None)
            return null;
        return LoadNode(nodeId.Value);
    }

    /// <summary>
    /// Throws FOER0000 when a string of <paramref name="length"/> characters is longer than
    /// <see cref="QueryExecutionLimits.MaxStringLength"/>. Hosts and extension functions that
    /// build strings call it before they build one.
    /// </summary>
    public void CheckStringLength(long length)
        => StringLengthLimit.Check(this, length, "An operation");

    /// <summary>
    /// Checks the materialization limit and throws if exceeded.
    /// Call this when adding items to in-memory collections during query execution.
    /// </summary>
    public void CheckMaterializationLimit(int count)
    {
        if (count > Limits.MaxResultItems)
            throw new XQueryRuntimeException(
                "FOER0000",
                $"Query exceeded maximum materialization limit of {Limits.MaxResultItems} items. " +
                "Consider adding filters or increasing QueryExecutionLimits.MaxResultItems.");
    }

    /// <summary>
    /// Checks recursion depth and throws if exceeded.
    /// Call this during recursive tree traversal.
    /// </summary>
    public void CheckRecursionDepth(int depth)
    {
        if (depth > Limits.MaxRecursionDepth)
            throw new XQueryRuntimeException(
                "FOER0000",
                $"Query exceeded maximum recursion depth of {Limits.MaxRecursionDepth}. " +
                "The document may be too deeply nested or contain cycles.");
    }

    /// <summary>
    /// Enters a function call, checking the recursion limit.
    /// Must be paired with ExitFunctionCall in a try/finally block.
    /// </summary>
    public void EnterFunctionCall()
    {
        _functionCallDepth++;
        if (_functionCallDepth > Limits.MaxRecursionDepth)
            throw new XQueryRuntimeException(
                "FOER0000",
                $"Function call exceeded maximum recursion depth of {Limits.MaxRecursionDepth}. " +
                "The query may have infinite recursion or require a higher limit.");

        // Belt-and-braces against StackOverflowException. The logical depth counter
        // above catches well-behaved recursion, but every XQuery call burns ~8–10
        // .NET frames (async state machine + dispatch + body) — so the physical
        // stack can run out before the counter reaches its limit, especially under
        // chained `=>` pipelines that thread through extra IfOperator frames. SO
        // is uncatchable in managed code and aborts the process (SIGABRT), so we
        // ask the runtime to throw a catchable InsufficientExecutionStackException
        // first; that surfaces as the same FOER0000 the user expects from runaway
        // recursion, and the process keeps running.
        try
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        }
        catch (InsufficientExecutionStackException ex)
        {
            throw new XQueryRuntimeException(
                "FOER0000",
                "Function call exhausted the native execution stack before the logical " +
                $"recursion limit ({Limits.MaxRecursionDepth}) was reached. The query " +
                "may have unbounded recursion; if the recursion is intentional, " +
                "run the host on a thread with a larger stack.", ex);
        }
    }

    /// <summary>
    /// Exits a function call.
    /// </summary>
    public void ExitFunctionCall()
    {
        _functionCallDepth--;
    }

    /// <summary>Current user-function call depth, for debugger stepping and diagnostics.</summary>
    public int FunctionCallDepth => _functionCallDepth;

    /// <summary>
    /// Computes the effective boolean value of a value.
    /// </summary>
    public static bool EffectiveBooleanValue(object? value)
    {
        return value switch
        {
            null => false,
            bool b => b,
            string s => !string.IsNullOrEmpty(s),
            Xdm.XsUntypedAtomic ua => !string.IsNullOrEmpty(ua.Value),
            Xdm.XsAnyUri uri => !string.IsNullOrEmpty(uri.Value),
            // xs:string AND ITS SUBTYPES: xs:NCName, xs:language, xs:token, … (xquery#83 made
            // prefix-from-QName and default-language return them, and `if (prefix-from-QName(...))`
            // in XSpec's compiler raised FORG0006 — xslt#191).
            Xdm.XsTypedString ts => !string.IsNullOrEmpty(ts.Value),
            int i => i != 0,
            long l => l != 0,
            Xdm.XsTypedInteger ti => ti.Value != 0,
            float f => f != 0 && !float.IsNaN(f),
            double d => d != 0 && !double.IsNaN(d),
            decimal dec => dec != 0,
            System.Numerics.BigInteger bi => !bi.IsZero,
            XdmNode => true,
            Xdm.TextNodeItem => true, // Lightweight text node from xsl:value-of in functions
            System.Xml.XmlNode => true,
            System.Xml.Linq.XNode => true,
            List<object?> => throw new XQueryRuntimeException("FORG0006",
                "Effective boolean value not defined for an array"),
            IDictionary<object, object?> => throw new XQueryRuntimeException("FORG0006",
                "Effective boolean value not defined for a map"),
            IEnumerable<object?> seq => EbvSequence(seq),
            _ => throw new XQueryRuntimeException("FORG0006",
                $"Effective boolean value not defined for type {value!.GetType().Name}")
        };
    }

    private static bool EbvSequence(IEnumerable<object?> seq)
    {
        using var enumerator = seq.GetEnumerator();
        if (!enumerator.MoveNext())
            return false; // empty sequence
        var first = enumerator.Current;
        if (first is XdmNode or Xdm.TextNodeItem)
            return true; // first item is a node → true
        if (!enumerator.MoveNext())
            return EffectiveBooleanValue(first); // single non-node item → recurse
        // 2+ items starting with non-node → FORG0006
        throw new XQueryRuntimeException("FORG0006",
            "Effective boolean value not defined for a sequence of two or more items starting with a non-node value");
    }

    /// <summary>
    /// Atomizes a value (extracts the typed value from nodes).
    /// </summary>
    public static object? Atomize(object? value) => Atomize(value, null);

    /// <summary>
    /// Instance method that atomizes using this context's node provider for string value computation.
    /// </summary>
    public object? AtomizeWithNodes(object? value) => Atomize(value, NodeProvider);

    public static object? Atomize(object? value, INodeProvider? nodeProvider)
    {
        return value switch
        {
            null => null,
            // Per XDM: typed value of untyped nodes (element, attribute, text, document) is xs:untypedAtomic.
            // Comment and PI typed values are xs:string.
            XdmElement elem when TypeCastHelper.HasSchemaTypedValue(elem.TypeAnnotation)
                => TypeCastHelper.SchemaTypedValue(elem.TypeAnnotation, ComputeElementStringValue(elem, nodeProvider), nodeProvider, elem),
            XdmAttribute attr when TypeCastHelper.HasSchemaTypedValue(attr.TypeAnnotation)
                => TypeCastHelper.SchemaTypedValue(attr.TypeAnnotation, attr.Value, nodeProvider, attr),
            XdmElement elem => new Xdm.XsUntypedAtomic(ComputeElementStringValue(elem, nodeProvider)),
            XdmAttribute attr => new Xdm.XsUntypedAtomic(attr.Value),
            XdmText text => new Xdm.XsUntypedAtomic(text.Value),
            PhoenixmlDb.Xdm.TextNodeItem tni => new Xdm.XsUntypedAtomic(tni.Value),
            XdmComment comment => comment.Value,
            XdmProcessingInstruction pi => pi.Value,
            XdmDocument doc => new Xdm.XsUntypedAtomic(ComputeDocumentStringValue(doc, nodeProvider)),
            // System.Xml DOM nodes (used by XSLT engine)
            System.Xml.XmlElement xmlElem => new Xdm.XsUntypedAtomic(xmlElem.InnerText),
            System.Xml.XmlAttribute xmlAttr => new Xdm.XsUntypedAtomic(xmlAttr.Value),
            System.Xml.XmlText xmlText => new Xdm.XsUntypedAtomic(xmlText.Value ?? ""),
            System.Xml.XmlComment xmlComment => xmlComment.Value ?? "",
            System.Xml.XmlProcessingInstruction xmlPi => xmlPi.Value ?? "",
            System.Xml.XmlDocument xmlDoc => new Xdm.XsUntypedAtomic(xmlDoc.InnerText ?? ""),
            // LINQ XML nodes (from fn:json-to-xml, fn:parse-xml, etc.)
            System.Xml.Linq.XElement linqElem => new Xdm.XsUntypedAtomic(linqElem.Value),
            System.Xml.Linq.XAttribute linqAttr => new Xdm.XsUntypedAtomic(linqAttr.Value),
            System.Xml.Linq.XText linqText => new Xdm.XsUntypedAtomic(linqText.Value),
            System.Xml.Linq.XComment linqComment => linqComment.Value,
            System.Xml.Linq.XProcessingInstruction linqPi => linqPi.Data,
            System.Xml.Linq.XDocument linqDoc => new Xdm.XsUntypedAtomic(linqDoc.Root?.Value ?? ""),
            IDictionary<object, object?> => throw new PhoenixmlDb.XQuery.Functions.XQueryException("FOTY0013", "Atomization is not defined for maps"),
            List<object?> array => PhoenixmlDb.XQuery.Functions.DataFunction.Atomize(array),
            XQueryFunction => throw new PhoenixmlDb.XQuery.Functions.XQueryException("FOTY0013", "Atomization is not defined for function items"),
            IEnumerable<object?> seq => AtomizeEach(seq, nodeProvider, typed: false),
            _ => value
        };
    }

    /// <summary>
    /// The string value a node already has — cached, or obtainable from its resolver — or
    /// <see langword="null"/> when it has neither and must be computed by walking its descendants.
    /// </summary>
    /// <remarks>
    /// The compute helpers used to ask the node's public <c>StringValue</c> first, to decide
    /// whether a walk was needed. For a node with no cached value and no resolver that getter
    /// returned <c>""</c> — and under Core's <c>StrictStringValue</c> it THROWS, before the walk
    /// that would have produced the right answer could run. So a valid
    /// <c>count(document{ &lt;e&gt;x&lt;/e&gt; })</c> failed (phoenixmldb-xquery#37), and so did
    /// atomizing any provider-backed element. Reading the cache directly, and consulting the getter
    /// only when a resolver can answer it, asks nothing the node cannot answer.
    /// </remarks>
    internal static string? CachedOrResolvableStringValue(XdmNode node) => node switch
    {
        XdmElement e => e._stringValue ?? (e.StringValueResolver != null ? e.StringValue : null),
        XdmDocument d => d._stringValue ?? (d.StringValueResolver != null ? d.StringValue : null),
        _ => node.StringValue,
    };

    /// <summary>
    /// Computes the string value of an element by walking descendant text nodes.
    /// Per XQuery spec, the string value of an element is the concatenation of all
    /// descendant text nodes in document order.
    /// </summary>
    internal static string ComputeElementStringValue(XdmElement elem, INodeProvider? nodeProvider)
    {
        // If pre-computed (or resolvable), use it
        var precomputed = CachedOrResolvableStringValue(elem);
        if (!string.IsNullOrEmpty(precomputed))
            return precomputed;

        // Walk descendant text nodes via the node provider
        if (nodeProvider == null || elem.Children.Count == 0)
            return "";

        var sb = new System.Text.StringBuilder();
        CollectTextDescendants(elem, nodeProvider, sb);
        return sb.ToString();
    }

    internal static string ComputeDocumentStringValue(XdmDocument doc, INodeProvider? nodeProvider)
    {
        var precomputed = CachedOrResolvableStringValue(doc);
        if (!string.IsNullOrEmpty(precomputed))
            return precomputed;

        if (nodeProvider == null || doc.Children.Count == 0)
            return "";

        var sb = new System.Text.StringBuilder();
        foreach (var childId in doc.Children)
        {
            var child = nodeProvider.GetNode(childId);
            if (child is XdmText text)
                sb.Append(text.Value);
            else if (child is XdmElement childElem)
                CollectTextDescendants(childElem, nodeProvider, sb);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Appends the descendant text of <paramref name="elem"/> in document order. Iterative: a
    /// walk that recursed once per level overflowed a small stack on a deeply nested tree.
    /// </summary>
    private static void CollectTextDescendants(XdmElement elem, INodeProvider nodeProvider, System.Text.StringBuilder sb)
    {
        var pending = new Stack<(IReadOnlyList<NodeId> Children, int Next)>();
        pending.Push((elem.Children, 0));
        while (pending.TryPop(out var frame))
        {
            for (var i = frame.Next; i < frame.Children.Count; i++)
            {
                var child = nodeProvider.GetNode(frame.Children[i]);
                if (child is XdmText text)
                {
                    sb.Append(text.Value);
                }
                else if (child is XdmElement childElem)
                {
                    // Come back to the rest of this element's children after the child's own.
                    pending.Push((frame.Children, i + 1));
                    pending.Push((childElem.Children, 0));
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Atomizes a value preserving xs:untypedAtomic type for untyped node content.
    /// Use this in binary operators to distinguish xs:string (from literals) from
    /// xs:untypedAtomic (from untyped node content) for XPath 2.0+ type checking.
    /// </summary>
    /// <remarks>
    /// This overload reads each element's PRECOMPUTED string value. That is NULL for a
    /// storage-deserialized element, whose text lives in lazily-resolved children, so such an
    /// element atomizes to the empty string here. Prefer the overload taking an
    /// <see cref="INodeProvider"/> wherever an execution context is in hand — pass
    /// <c>(context as QueryExecutionContext)?.NodeProvider</c> — which walks descendant text
    /// nodes exactly as <c>fn:data()</c> does. Retained without a provider for callers that
    /// have no context (map keys, and the XSLT engine, which atomizes System.Xml DOM nodes and
    /// so is unaffected).
    /// </remarks>
    public static object? AtomizeTyped(object? value) => AtomizeTyped(value, null);

    /// <summary>
    /// Atomizes a value preserving xs:untypedAtomic type for untyped node content, resolving
    /// element and document string values through <paramref name="nodeProvider"/> when they are
    /// not precomputed.
    /// </summary>
    /// <remarks>
    /// Storage-deserialized elements carry a NULL precomputed string value, so without a
    /// provider they atomize to '' and any numeric use fails the cast to xs:double while
    /// <c>fn:data()</c> over the same nodes returns the right values. Passing the provider makes
    /// this path agree with <see cref="PhoenixmlDb.XQuery.Functions.DataFunction"/>.
    /// A null provider reproduces the parameterless behaviour exactly.
    /// </remarks>
    public static object? AtomizeTyped(object? value, INodeProvider? nodeProvider)
    {
        return value switch
        {
            null => null,
            XdmElement elem when TypeCastHelper.HasSchemaTypedValue(elem.TypeAnnotation)
                => TypeCastHelper.SchemaTypedValue(elem.TypeAnnotation, ComputeElementStringValue(elem, nodeProvider), nodeProvider, elem),
            XdmAttribute attr when TypeCastHelper.HasSchemaTypedValue(attr.TypeAnnotation)
                => TypeCastHelper.SchemaTypedValue(attr.TypeAnnotation, attr.Value, nodeProvider, attr),
            XdmElement elem => new Xdm.XsUntypedAtomic(ComputeElementStringValue(elem, nodeProvider)),
            XdmAttribute attr => new Xdm.XsUntypedAtomic(attr.Value),
            XdmText text => new Xdm.XsUntypedAtomic(text.Value),
            PhoenixmlDb.Xdm.TextNodeItem tni => new Xdm.XsUntypedAtomic(tni.Value),
            XdmComment comment => comment.Value,
            XdmProcessingInstruction pi => pi.Value,
            XdmDocument doc => new Xdm.XsUntypedAtomic(ComputeDocumentStringValue(doc, nodeProvider)),
            // System.Xml DOM nodes (used by XSLT engine)
            System.Xml.XmlElement xmlElem => new Xdm.XsUntypedAtomic(xmlElem.InnerText ?? ""),
            System.Xml.XmlAttribute xmlAttr => new Xdm.XsUntypedAtomic(xmlAttr.Value),
            System.Xml.XmlText xmlText => new Xdm.XsUntypedAtomic(xmlText.Value ?? ""),
            System.Xml.XmlComment xmlComment => xmlComment.Value ?? "",
            System.Xml.XmlProcessingInstruction xmlPi => xmlPi.Value ?? "",
            System.Xml.XmlDocument xmlDoc => new Xdm.XsUntypedAtomic(xmlDoc.InnerText ?? ""),
            // LINQ XML nodes (from fn:json-to-xml, fn:parse-xml, etc.)
            System.Xml.Linq.XElement linqElem => new Xdm.XsUntypedAtomic(linqElem.Value),
            System.Xml.Linq.XAttribute linqAttr => new Xdm.XsUntypedAtomic(linqAttr.Value),
            System.Xml.Linq.XText linqText => new Xdm.XsUntypedAtomic(linqText.Value),
            System.Xml.Linq.XComment linqComment => linqComment.Value,
            System.Xml.Linq.XProcessingInstruction linqPi => linqPi.Data,
            System.Xml.Linq.XDocument linqDoc => new Xdm.XsUntypedAtomic(linqDoc.Root?.Value ?? ""),
            IDictionary<object, object?> => throw new PhoenixmlDb.XQuery.Functions.XQueryException("FOTY0013", "Atomization is not defined for maps"),
            List<object?> array => PhoenixmlDb.XQuery.Functions.DataFunction.Atomize(array),
            XQueryFunction => throw new PhoenixmlDb.XQuery.Functions.XQueryException("FOTY0013", "Atomization is not defined for function items"),
            IEnumerable<object?> seq => AtomizeEach(seq, nodeProvider, typed: true),
            _ => value
        };
    }

    /// <summary>
    /// The atomized items of a sequence, one by one: a node of a list type gives each item of
    /// its typed value (XPath 3.1 §2.4.2, atomization). The aggregate functions atomized each
    /// node to one value, which for a list type was the whole list, so fn:max and fn:avg of
    /// such nodes failed as "not orderable" or "invalid argument type".
    /// </summary>
    internal static IEnumerable<object?> AtomizedItems(IEnumerable<object?> items, INodeProvider? nodeProvider, bool typed)
    {
        foreach (var raw in items)
        {
            var atomized = typed ? AtomizeTyped(raw, nodeProvider) : Atomize(raw, nodeProvider);
            if (atomized is object?[] many && raw is XdmNode)
            {
                foreach (var one in many)
                    yield return one;
            }
            else
            {
                yield return atomized;
            }
        }
    }

    /// <summary>
    /// Atomizes each item of a sequence. A loop, not <c>seq.Select(v => Atomize(v, nodeProvider))</c>: that lambda
    /// captures <paramref name="nodeProvider"/>, and C# allocates the capture on entry to the method declaring the
    /// parameter, so every call to Atomize or AtomizeTyped paid for a closure whatever the value was.
    /// </summary>
    private static object?[] AtomizeEach(IEnumerable<object?> seq, INodeProvider? nodeProvider, bool typed)
    {
        if (seq is object?[] array)
        {
            var atomized = new object?[array.Length];
            for (var i = 0; i < array.Length; i++)
                atomized[i] = typed ? AtomizeTyped(array[i], nodeProvider) : Atomize(array[i], nodeProvider);
            return atomized;
        }
        var list = new List<object?>();
        foreach (var item in seq)
            list.Add(typed ? AtomizeTyped(item, nodeProvider) : Atomize(item, nodeProvider));
        return [.. list];
    }

    /// <summary>
    /// Atomizes a value to a single item. For sequences, returns the first item.
    /// Use this for functions expecting a single atomic argument (e.g., ceiling, floor).
    /// </summary>
    public static object? AtomizeSingle(object? value)
    {
        var atomized = Atomize(value);
        if (atomized is object?[] arr)
            return arr.Length > 0 ? arr[0] : null;
        return atomized;
    }

    /// <summary>
    /// Safely converts a value to double, atomizing XDM nodes first.
    /// </summary>
    public static double ToDouble(object? value)
    {
        var atomized = AtomizeSingle(value);
        if (atomized is null) return double.NaN;
        if (atomized is double d) return d;
        if (atomized is float f) return f;
        if (atomized is int i) return i;
        if (atomized is long l) return l;
        if (atomized is decimal m) return (double)m;
        if (atomized is System.Numerics.BigInteger bi) return (double)bi;
        if (atomized is string s)
        {
            s = s.Trim();
            if (s is "INF" or "+INF") return double.PositiveInfinity;
            if (s is "-INF") return double.NegativeInfinity;
            return double.TryParse(s, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : double.NaN;
        }
        return Convert.ToDouble(atomized);
    }

    /// <summary>
    /// Safely converts a value to long, atomizing XDM nodes first.
    /// </summary>
    public static long ToLong(object? value)
    {
        var atomized = AtomizeSingle(value);
        if (atomized is null) return 0;
        if (atomized is long l) return l;
        if (atomized is int i) return i;
        if (atomized is double d) return (long)Math.Round(d);
        if (atomized is decimal m) return (long)Math.Round(m);
        if (atomized is System.Numerics.BigInteger bi) return (long)bi;
        if (atomized is string s)
        {
            return long.TryParse(s, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : 0;
        }
        return Convert.ToInt64(atomized);
    }

    /// <summary>
    /// Safely converts a value to int, atomizing XDM nodes first.
    /// </summary>
    public static int ToInt(object? value)
    {
        return (int)ToLong(value);
    }

    /// <summary>
    /// Safely converts a value to string, atomizing XDM nodes first.
    /// </summary>
    public static string ToString(object? value)
    {
        var atomized = AtomizeSingle(value);
        if (atomized is object?[] arr)
            return arr.Length > 0 ? XQuery.Functions.ConcatFunction.XQueryStringValue(arr[0]) : "";
        return XQuery.Functions.ConcatFunction.XQueryStringValue(atomized);
    }

    public void Dispose()
    {
        _scopes.Clear();
        _focus.Clear();
    }

    /// <summary>
    /// Set when something keeps this context beyond the evaluation it was made for: an inline
    /// function item runs its body in the context it was created in. Such a context is never
    /// reset for another evaluation (<see cref="ResetForReuse"/>).
    /// </summary>
    internal bool Captured { get; set; }

    /// <summary>
    /// Returns the context to the state its constructor left it in, so that a host evaluating
    /// many small expressions with the same library, providers and limits can use it again
    /// instead of allocating one per evaluation (xquery#294; the XSLT engine evaluated ~6 XPath
    /// expressions per instruction loop iteration, each with a new context, its stacks and
    /// scope). Every mutable field is reset; a test compares a reset context with a new one
    /// field by field, so a field added later without a reset here fails it.
    /// </summary>
    internal void ResetForReuse()
    {
        if (Captured)
            throw new InvalidOperationException("A captured QueryExecutionContext cannot be reused");
        _scopes.Clear();
        _focus.Clear();
        _supplementaryNodeProviders = null;
        _currentDateTime = null;
        _functionCallDepth = 0;
        _externalVariables = null;
        _fullTextScores = null;
        _pendingUpdates = null;
        ModifyClauseStore = null;
        _implicitTimezone = null;
        _currentLocation = null;
        _decimalFormats = null;
        ModuleLoadDepth = 0;
        ExternalModules = null;
        ExternalModuleLocations = null;
        IndexLookupResolver = null;
        BackwardsCompatible = false;
        InsideXslEvaluate = false;
        DynamicCallDepth = 0;
        DefaultCollation = null;
        DefaultLanguage = null;
        PrefixNamespaceBindings = null;
        PrologNamespaceBindings = null;
        EnclosingConstructorBindings = null;
        StaticBaseUri = null;
        CurrentModuleNamespace = null;
        ModuleLocation = null;
        ResourceMappings = null;
        BoundarySpaceStrip = false;
        CopyNamespacesMode = Analysis.CopyNamespacesMode.PreserveInherit;
        ConstructionMode = Analysis.ConstructionMode.Preserve;
        VariableFallback = null;
        _scopes.Push(new Scope());
    }

    /// <summary>
    /// Captures a snapshot of all currently in-scope variables for use in closures.
    /// </summary>
    public Dictionary<QName, object?> CaptureVariables()
    {
        var snapshot = new Dictionary<QName, object?>();
        // Walk scopes from bottom to top so inner scopes shadow outer
        foreach (var scope in _scopes.Reverse())
        {
            if (scope.VariablesOrNull is not { } scopeVars) continue;
            foreach (var (name, value) in scopeVars)
                snapshot[name] = StringSlice.Materialize(value);
        }
        return snapshot;
    }

    private sealed class Scope
    {
        // Allocated on the first binding. Every context pushes a root scope and most XSLT
        // evaluations bind nothing, so an eager dictionary per scope was ~6% of all bytes
        // allocated applying a compiled Schematron validator.
        public Dictionary<QName, object?>? VariablesOrNull { get; private set; }
        public Dictionary<QName, object?> Variables => VariablesOrNull ??= new();
    }
}

/// <summary>
/// Exception thrown when an XQuery expression fails during execution (as opposed to during parsing or static analysis).
/// </summary>
/// <remarks>
/// <para>
/// Runtime exceptions correspond to XQuery dynamic errors defined in the XQuery 3.1 specification.
/// The <see cref="ErrorCode"/> property contains a standard XQuery error code (e.g., <c>"XPDY0002"</c>,
/// <c>"FOER0000"</c>, <c>"FORG0006"</c>) that identifies the error category.
/// </para>
/// <para>
/// Common error codes:
/// <list type="bullet">
///   <item><description><c>XPDY0002</c> — Context item is undefined (e.g., using <c>.</c> without a context).</description></item>
///   <item><description><c>XPST0008</c> — Unbound variable reference.</description></item>
///   <item><description><c>FORG0006</c> — Invalid argument type (e.g., effective boolean value of a map).</description></item>
///   <item><description><c>FOER0000</c> — Unidentified error, including execution limit violations.</description></item>
/// </list>
/// </para>
/// </remarks>
/// <seealso cref="Functions.XQueryException"/>
/// <seealso cref="Parser.XQueryParseException"/>
public class XQueryRuntimeException : Exception
{
    /// <summary>
    /// The XQuery error code (e.g., <c>"XPDY0002"</c>, <c>"FOER0000"</c>) identifying the error category
    /// as defined by the XQuery 3.1 and XPath 3.1 specifications.
    /// </summary>
    public string ErrorCode { get; }

    /// <summary>
    /// Namespace URI of the error QName. Null for the default err: namespace
    /// (<c>http://www.w3.org/2005/xqt-errors</c>).
    /// </summary>
    public string? ErrorNamespaceUri { get; init; }

    /// <summary>
    /// Prefix of the error QName, for use in <c>prefix-from-QName($err:code)</c>.
    /// Null for the default err: namespace.
    /// </summary>
    public string? ErrorPrefix { get; init; }

    /// <summary>
    /// The error value from <c>fn:error($code, $desc, $value)</c>, available as <c>$err:value</c>
    /// in catch clauses. Null when no error object was provided.
    /// </summary>
    public object? ErrorValue { get; init; }

    /// <summary>
    /// Source-location-audit Phase D7: secondary positions related to this error,
    /// e.g. the position of an offending input <see cref="Xdm.Nodes.XdmNode"/> that
    /// triggered a type assertion at a query/stylesheet site. LSP adapters surface
    /// these as related diagnostics so users can jump from the assertion site to
    /// the data position that violated it. Mirror of <see cref="Functions.XQueryException.RelatedLocations"/>;
    /// preserved when this runtime exception is wrapped/projected into the public
    /// <see cref="Functions.XQueryException"/> shape.
    /// </summary>
    public IReadOnlyList<Ast.SourceLocation> RelatedLocations { get; init; } = Array.Empty<Ast.SourceLocation>();

    /// <summary>
    /// Creates a new runtime exception with the specified XQuery error code and message.
    /// </summary>
    /// <param name="errorCode">A standard XQuery error code (e.g., <c>"XPDY0002"</c>).</param>
    /// <param name="message">A human-readable description of the error.</param>
    public XQueryRuntimeException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    /// <summary>
    /// Creates a new runtime exception with the specified error code, message, and inner exception.
    /// </summary>
    /// <param name="errorCode">A standard XQuery error code.</param>
    /// <param name="message">A human-readable description of the error.</param>
    /// <param name="innerException">The exception that caused this error.</param>
    public XQueryRuntimeException(string errorCode, string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }
}

/// <summary>
/// Adapts an <see cref="INodeProvider"/> and optional namespace resolver into <see cref="INodeStore"/>.
/// Used by <see cref="QueryExecutionContext"/> to expose tree navigation to shared functions.
/// </summary>
internal sealed class NodeStoreAdapter : INodeStore
{
    private readonly INodeProvider _provider;
    private readonly Func<NamespaceId, string?>? _namespaceResolver;

    public NodeStoreAdapter(INodeProvider provider, Func<NamespaceId, string?>? namespaceResolver)
    {
        _provider = provider;
        _namespaceResolver = namespaceResolver;
    }

    public XdmNode? GetNode(NodeId nodeId) => _provider.GetNode(nodeId);

    public string? GetNamespaceUri(NamespaceId id)
    {
        if (id == NamespaceId.None) return null;
        return _namespaceResolver?.Invoke(id);
    }

    public IEnumerable<XdmAttribute> GetAttributes(XdmElement element)
    {
        foreach (var attrId in element.Attributes)
        {
            if (_provider.GetNode(attrId) is XdmAttribute attr)
                yield return attr;
        }
    }
}
