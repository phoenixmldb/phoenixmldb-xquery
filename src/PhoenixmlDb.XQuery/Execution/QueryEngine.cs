using System.Runtime.CompilerServices;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Analysis;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Functions;
using PhoenixmlDb.XQuery.Optimizer;
using PhoenixmlDb.XQuery.Parser;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// Main query execution engine that orchestrates parsing, analysis, optimization, and execution.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="QueryEngine"/> is the primary entry point for compiling and executing XQuery expressions
/// against PhoenixmlDb storage or any custom data source. Create a single engine instance and reuse it
/// across queries: one engine can run many queries at the same time, and each execution creates its own
/// <see cref="QueryExecutionContext"/>. The engine's schema provider is shared by its queries: a query that
/// runs with a lower <see cref="CompilationOptions.RegexMatchTimeout"/> lowers the provider's pattern limit
/// for every later query (see <see cref="XsdSchemaProvider.PatternMatchTimeout"/>). A query that imports a
/// schema the provider does not yet hold can add it to the provider in place, which is not safe while
/// other queries that use the same provider run.
/// </para>
/// <para>
/// The engine supports three execution patterns:
/// <list type="bullet">
///   <item><description><see cref="ExecuteAsync(string, ContainerId, object?, CancellationToken)"/> — streams results one at a time via <c>IAsyncEnumerable</c>, ideal for large result sets.</description></item>
///   <item><description><see cref="ExecuteToListAsync"/> — materializes all results into a list, convenient for small result sets.</description></item>
///   <item><description><see cref="ExecuteScalarAsync"/> — returns only the first result (or <c>null</c>), useful for aggregations and existence checks.</description></item>
/// </list>
/// </para>
/// <para>
/// For advanced scenarios, call <see cref="Compile(string, CompilationOptions?)"/> to pre-compile a query and
/// inspect the <see cref="QueryCompilationResult.ExecutionPlan"/> before executing it.
/// </para>
/// <para>
/// Constructor parameters inject optional providers for node access (<see cref="INodeProvider"/>),
/// document metadata (<see cref="IMetadataProvider"/>), and URI-based document resolution
/// (<see cref="IDocumentResolver"/>). When using the built-in PhoenixmlDb storage layer, these
/// are supplied automatically; implement them only when integrating a custom data source.
/// </para>
/// </remarks>
/// <example>
/// <para>Simple query:</para>
/// <code>
/// var engine = new QueryEngine();
/// await foreach (var item in engine.ExecuteAsync("1 + 2"))
/// {
///     Console.WriteLine(item); // 3
/// }
/// </code>
/// </example>
/// <example>
/// <para>Parameterized query with pre-compilation:</para>
/// <code>
/// var engine = new QueryEngine(nodeProvider: myNodeProvider);
/// var compiled = engine.Compile("//book[price &gt; 30]");
/// if (!compiled.Success)
///     throw new InvalidOperationException(string.Join("; ", compiled.Errors.Select(e => e.Message)));
///
/// var books = await engine.ExecuteToListAsync(compiled.AnalyzedExpression!, myContainer);
/// </code>
/// </example>
/// <example>
/// <para>Cross-document join using a document resolver:</para>
/// <code>
/// var resolver = new MyDocumentResolver();
/// var engine = new QueryEngine(documentResolver: resolver);
///
/// var result = await engine.ExecuteScalarAsync(
///     engine.Compile("count(doc('orders.xml')//order[customer = doc('customers.xml')//customer/@id])").AnalyzedExpression!);
/// </code>
/// </example>
public sealed class QueryEngine
{
    private readonly IQueryPlanOptimizer? _planOptimizer;
    private readonly FunctionLibrary _functions;
    private readonly INodeProvider? _nodeProvider;
    private readonly IMetadataProvider? _metadataProvider;
    private readonly IDocumentResolver? _documentResolver;

    /// <summary>
    /// The namespace resolver of a run: the node provider's, when it is an <see cref="INodeStore"/>;
    /// else the document resolver's, when that is one (behind a policy too). A host whose node
    /// provider is not a store (a <see cref="DelegateNodeProvider"/> over its document store) had
    /// none, so the context's node store knew no namespace of the documents.
    /// </summary>
    private Func<NamespaceId, string?>? NamespaceResolverOfStores()
    {
        var store = _nodeProvider as INodeStore ?? _documentResolver switch
        {
            INodeStore documents => documents,
            Security.PolicyEnforcingResolver { Inner: INodeStore inner } => inner,
            _ => null,
        };
        return store is null ? null : id => store.GetNamespaceUri(id);
    }
    private readonly ISchemaProvider? _schemaProvider;

    /// <summary>
    /// The resource policy queries run under: every fn:doc, fn:collection, fn:unparsed-text,
    /// fn:json-doc, fn:parse-xml external entity, module import, schema import and
    /// fn:load-xquery-module location is checked against it. Null (the default) is
    /// unrestricted. When set, the document resolver is wrapped in a
    /// <see cref="Security.PolicyEnforcingResolver"/> unless it already is one; a
    /// <see cref="Security.PolicyEnforcingResolver"/> passed as the resolver supplies its policy
    /// when this is not set.
    /// </summary>
    public Security.ResourcePolicy? ResourcePolicy
    {
        get => _resourcePolicy ?? (_documentResolver as Security.PolicyEnforcingResolver)?.Policy;
        init => _resourcePolicy = value;
    }

    private readonly Security.ResourcePolicy? _resourcePolicy;

    /// <summary>
    /// The implicit timezone of every query this engine runs: see
    /// <see cref="QueryExecutionContext.ImplicitTimezone"/>. Null, the default, is the timezone
    /// of the machine. <see cref="TimeSpan.Zero"/> gives the same answers on every machine.
    /// </summary>
    public TimeSpan? ImplicitTimezone { get; init; }

    /// <summary>
    /// The full-text analyzers <c>contains text</c> and the <c>phx:</c> full-text functions use,
    /// by language (design 07 §5.1). Null: the built-in <see cref="FullText.StandardFullTextAnalyzer"/>.
    /// A host that also indexes text gives its index the same registry, so the two agree.
    /// </summary>
    public FullText.FullTextAnalyzerRegistry? FullTextAnalyzers { get; init; }

    /// <summary>
    /// The stop word lists and thesauri queries name by URI, and the defaults (design 07 §5.2).
    /// Null: none, so <c>stop words at</c> is FTST0008 and <c>thesaurus at</c> FTST0018.
    /// </summary>
    public FullText.IFullTextResourceResolver? FullTextResources { get; init; }

    /// <summary>
    /// Narrows the items a <c>contains text</c> evaluates (design 07 §5.4); null evaluates every
    /// item. It can change only speed, provided it never rules out an item that could match.
    /// </summary>
    public FullText.IFullTextCandidateSource? FullTextCandidates { get; init; }

    /// <summary>
    /// Validation of the initial context item before a query runs, when it is a document or an
    /// element node: <see cref="ValidationMode.Strict"/> or <see cref="ValidationMode.Lax"/>,
    /// as <c>validate strict { . }</c> or <c>validate lax { . }</c> would, against the schemas
    /// the query imports and the other schemas of the schema provider. The query then sees the
    /// validated node, with its type annotations. An invalid input is XQDY0027, and with strict
    /// validation an element with no top-level declaration is XQDY0084. Null, the default,
    /// leaves the input untyped. <see cref="CreateContext"/> validates it, so a query must be
    /// compiled first for the schemas it imports to be known.
    /// </summary>
    public ValidationMode? InputValidation { get; init; }

    // The resolver contexts use: the given one, wrapped in the policy when there is one.
    private IDocumentResolver? EffectiveResolver =>
        _resourcePolicy != null && _documentResolver is not Security.PolicyEnforcingResolver
            ? new Security.PolicyEnforcingResolver(_documentResolver, _resourcePolicy)
            : _documentResolver;

    /// <summary>
    /// Creates a new <see cref="QueryEngine"/> with optional providers for node access,
    /// metadata, and document resolution.
    /// </summary>
    /// <param name="planOptimizer">Optional query plan optimizer for database-layer optimizations (e.g. index scans). When <c>null</c>, no external optimizations are applied.</param>
    /// <param name="functions">Custom function library. Defaults to <see cref="FunctionLibrary.Standard"/> which includes all XQuery 3.1 built-in functions.</param>
    /// <param name="nodeProvider">Resolves <see cref="Core.NodeId"/> values to XDM nodes. Required for queries over stored documents.</param>
    /// <param name="metadataProvider">Resolves document-level metadata (e.g., custom properties stored alongside XML).</param>
    /// <param name="documentResolver">Resolves URIs for <c>fn:doc()</c> and <c>fn:collection()</c>. Required for cross-document queries.</param>
    /// <param name="schemaProvider">Schema provider for schema-aware processing. Defaults to a fresh <see cref="XsdSchemaProvider"/> with no schemas loaded — callers can call <c>ImportSchema</c> on it, or pass a custom <see cref="ISchemaProvider"/> implementation (RelaxNG, Schematron-derived, in-memory, etc.). Pass <c>null</c> to disable schema features entirely (rare; primarily for size-constrained embedded scenarios).</param>
    public QueryEngine(
        IQueryPlanOptimizer? planOptimizer = null,
        FunctionLibrary? functions = null,
        INodeProvider? nodeProvider = null,
        IMetadataProvider? metadataProvider = null,
        IDocumentResolver? documentResolver = null,
        ISchemaProvider? schemaProvider = null)
    {
        _planOptimizer = planOptimizer;
        _functions = functions ?? FunctionLibrary.Standard;
        _nodeProvider = nodeProvider;
        _metadataProvider = metadataProvider;
        _documentResolver = documentResolver;
        // Default to the XSD-backed provider so schema features (validate, schema-element,
        // import schema) are available out of the box. Users may pass a custom implementation
        // (e.g. RelaxNG-backed) or explicitly null to opt out entirely.
        _schemaProvider = schemaProvider ?? new XsdSchemaProvider();
    }

    /// <summary>
    /// Parses and compiles an XQuery string into an execution plan.
    /// </summary>
    /// <remarks>
    /// Use this method to pre-compile a query for repeated execution or to inspect the
    /// <see cref="QueryCompilationResult.ExecutionPlan"/> for debugging. The returned
    /// <see cref="QueryCompilationResult.Success"/> indicates whether compilation succeeded;
    /// check <see cref="QueryCompilationResult.Errors"/> for diagnostics on failure.
    /// </remarks>
    /// <param name="xquery">The XQuery source text to compile.</param>
    /// <param name="options">Optional compilation settings. When <c>null</c>, defaults are used.</param>
    /// <returns>A compilation result indicating success or failure with diagnostic information.</returns>
    /// <exception cref="XQueryParseException">Thrown if <paramref name="xquery"/> contains syntax errors.</exception>
    /// <seealso cref="Compile(XQueryExpression, CompilationOptions?)"/>
    public QueryCompilationResult Compile(string xquery, CompilationOptions? options = null)
        => Compile(xquery, options, CancellationToken.None);

    /// <summary>
    /// <see cref="Compile(string, CompilationOptions?)"/> that stops when
    /// <paramref name="cancellationToken"/> is cancelled. The parser, the static analysis (with the
    /// modules and schemas a query imports) and the optimizer check it as they walk the query, so a
    /// large query, or one that imports many modules, can be abandoned part-way.
    /// </summary>
    /// <param name="xquery">The XQuery source text to compile.</param>
    /// <param name="options">Optional compilation settings. When <c>null</c>, defaults are used.</param>
    /// <param name="cancellationToken">Token to cancel the compilation.</param>
    /// <returns>A compilation result indicating success or failure with diagnostic information.</returns>
    /// <exception cref="XQueryParseException">Thrown if <paramref name="xquery"/> contains syntax errors.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled before the compilation ends.</exception>
    public QueryCompilationResult Compile(string xquery, CompilationOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var _ = CompileCancellation.Use(cancellationToken);
        var parser = new XQueryParserFacade { AllowNamespaceAxis = options?.AllowNamespaceAxis == true, XPath = options?.XPath == true };
        // The host's prefixes are statically known namespaces while the query is parsed too: a
        // name the parser resolves itself, as in schema-element(j:array), was looked for in no
        // namespace when only the host bound j. A prolog declaration of the prefix still wins.
        var hostNamespaces = options?.StaticNamespaces;
        var expression = hostNamespaces is { Count: > 0 }
            ? parser.Parse(xquery, prefix => prefix.Length > 0 && hostNamespaces.TryGetValue(prefix, out var uri) ? uri : null)
            : parser.Parse(xquery);
        return Compile(expression, options, cancellationToken);
    }

    /// <summary>
    /// Compiles and executes an XQuery string in one step, streaming results as they are produced.
    /// </summary>
    /// <remarks>
    /// This is the most convenient method for one-off queries. For repeated execution of the same query,
    /// prefer <see cref="Compile(string, CompilationOptions?)"/> followed by
    /// <see cref="ExecuteAsync(ExecutionPlan, ContainerId, object?, CancellationToken)"/> to avoid re-parsing.
    /// </remarks>
    /// <param name="xquery">The XQuery source text.</param>
    /// <param name="container">The container to query against.</param>
    /// <param name="initialContextItem">Optional initial context item (available as <c>.</c> in XQuery). Typically a document node.</param>
    /// <param name="cancellationToken">Token to cancel the query.</param>
    /// <returns>An async sequence of XDM items (nodes, atomic values, or <c>null</c> for the empty sequence).</returns>
    /// <exception cref="XQueryParseException">Thrown if <paramref name="xquery"/> contains syntax errors.</exception>
    /// <exception cref="XQueryRuntimeException">Thrown if the query fails during execution.</exception>
    public IAsyncEnumerable<object?> ExecuteAsync(
        string xquery,
        ContainerId container = default,
        object? initialContextItem = null,
        CancellationToken cancellationToken = default)
    {
        var parser = new XQueryParserFacade();
        var expression = parser.Parse(xquery);
        return ExecuteAsync(expression, container, initialContextItem, cancellationToken);
    }

    /// <summary>
    /// Validates host namespace bindings and adds them to <paramref name="namespaces"/>. See
    /// <see cref="CompilationOptions.StaticNamespaces"/> for the rules.
    /// </summary>
    private static List<AnalysisError> ApplyHostNamespaces(
        Analysis.NamespaceContext namespaces, IReadOnlyDictionary<string, string> bindings)
    {
        var errors = new List<AnalysisError>();
        foreach (var (prefix, uri) in bindings)
        {
            string? problem = null;
            if (!IsNCName(prefix))
                problem = $"'{prefix}' is not a valid namespace prefix";
            else if (prefix == "xmlns")
                problem = "the prefix 'xmlns' cannot be bound";
            else if (string.IsNullOrEmpty(uri))
                problem = $"prefix '{prefix}' is bound to an empty URI; host bindings cannot undeclare a prefix";
            else if (namespaces.ResolvePrefix(prefix) is { } predeclared && predeclared != uri)
                problem = $"prefix '{prefix}' is predeclared as '{predeclared}' and a host binding cannot rebind it";

            if (problem != null)
                errors.Add(new AnalysisError(XQueryErrorCodes.XQST0070, $"Host namespace binding rejected: {problem}", null));
            else
                namespaces.RegisterNamespace(prefix, uri);
        }
        return errors;

        static bool IsNCName(string value)
        {
            try
            {
                System.Xml.XmlConvert.VerifyNCName(value);
                return true;
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or ArgumentException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Compiles a pre-parsed query expression into an execution plan.
    /// </summary>
    /// <remarks>
    /// Use this overload when you have already parsed the query via <see cref="XQueryParserFacade"/>
    /// and want to compile it separately — for example, to inspect or transform the AST before compilation.
    /// </remarks>
    /// <param name="expression">A parsed XQuery AST, typically obtained from <see cref="XQueryParserFacade.Parse(string)"/>.</param>
    /// <param name="options">Optional compilation settings.</param>
    /// <returns>A compilation result with the execution plan on success, or errors on failure.</returns>
    public QueryCompilationResult Compile(XQueryExpression expression, CompilationOptions? options = null)
        => Compile(expression, options, CancellationToken.None);

    /// <summary>
    /// <see cref="Compile(XQueryExpression, CompilationOptions?)"/> that stops when
    /// <paramref name="cancellationToken"/> is cancelled. The static analysis (with the modules and
    /// schemas a query imports) and the optimizer check it as they walk the query.
    /// </summary>
    /// <param name="expression">A parsed XQuery AST, typically obtained from <see cref="XQueryParserFacade.Parse(string)"/>.</param>
    /// <param name="options">Optional compilation settings.</param>
    /// <param name="cancellationToken">Token to cancel the compilation.</param>
    /// <returns>A compilation result with the execution plan on success, or errors on failure.</returns>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled before the compilation ends.</exception>
    public QueryCompilationResult Compile(XQueryExpression expression, CompilationOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var _ = CompileCancellation.Use(cancellationToken);
        options ??= new CompilationOptions();
        var errors = new List<AnalysisError>();

        // `import schema` loads and compiles the schema during analysis, before any execution
        // context exists to hand the schema provider a limit.
        if (options.RegexMatchTimeout is { } regexLimit)
            _schemaProvider?.LimitPatternMatchTime(regexLimit);

        // Phase 1: Static Analysis — clone the function library so imported/declared
        // functions don't leak across compilations
        var staticContext = new StaticContext
        {
            // fn:put is XQuery Update's, for queries only: FunctionLibrary.Standard is also XSLT's.
            Functions = PhoenixmlDb.XQuery.Functions.PutFunction.AddTo(_functions.Copy()),
            BaseUri = options.BaseUri,
            ExternalModules = options.ExternalModules,
            ExternalModuleLocations = options.ExternalModuleLocations,
            SchemaProvider = _schemaProvider,
            ResourcePolicy = ResourcePolicy,
        };
        // Host bindings join the statically known namespaces BEFORE the prolog is analysed, so
        // a prolog declaration of the same prefix simply wins.
        if (options.StaticNamespaces is { Count: > 0 } hostNamespaces)
        {
            var bindingErrors = ApplyHostNamespaces(staticContext.Namespaces, hostNamespaces);
            if (bindingErrors.Count > 0)
                return new QueryCompilationResult { Success = false, Errors = bindingErrors };
        }

        var analyzer = new StaticAnalyzer(staticContext);
        var analysisResult = analyzer.Analyze(expression);

        if (analysisResult.HasErrors)
        {
            return new QueryCompilationResult
            {
                Success = false,
                Errors = analysisResult.Errors.ToList(),
                AnalyzedExpression = analysisResult.Expression
            };
        }

        // The Static Typing Feature (XQuery 3.1 §2.2.5.2), opt-in: pessimistic static type
        // errors (XPTY0004, XPST0005) for expressions whose type is known not to fit.
        if (options.StrictTypeChecking)
        {
            var typingErrors = new List<Analysis.AnalysisError>();
            new Analysis.StaticTypingChecker().Check(analysisResult.Expression, typingErrors);
            if (typingErrors.Count > 0)
            {
                return new QueryCompilationResult
                {
                    Success = false,
                    Errors = typingErrors,
                    AnalyzedExpression = analysisResult.Expression
                };
            }
        }

        // Phase 2: Optimization
        var optimizer = new QueryOptimizer(_planOptimizer);
        var optimizationContext = new OptimizationContext
        {
            Container = options.DefaultContainer,
            BoundarySpacePreserve = options.BoundarySpacePreserve,
            StaticContext = staticContext,
            HostNamespaces = options.StaticNamespaces,
            Statistics = options.Statistics
        };

        var plan = optimizer.Optimize(analysisResult.Expression, optimizationContext);

        // A `declare base-uri "..."` in the main module's prolog overrides the compile-time
        // base URI provided via options (XQuery 3.1 §2.1.2.1). A relative declared base URI
        // is resolved against the compile-time base URI to produce an absolute URI.
        var effectiveBaseUri = options.BaseUri;
        if (analysisResult.Expression is PhoenixmlDb.XQuery.Ast.ModuleExpression mainModule
            && !string.IsNullOrEmpty(mainModule.BaseUri))
        {
            var declaredUri = mainModule.BaseUri;
            // Resolve relative declared base-uri against the compile-time base URI
            if (!string.IsNullOrEmpty(options.BaseUri)
                && Uri.TryCreate(options.BaseUri, UriKind.Absolute, out var compileBase)
                && Uri.TryCreate(compileBase, declaredUri, out var resolved))
            {
                effectiveBaseUri = resolved.OriginalString;
            }
            else
            {
                effectiveBaseUri = declaredUri;
            }
        }

        if (options.ExternalModules != null || options.ExternalModuleLocations != null)
            plan = new ExecutionPlan
            {
                Root = new ModuleMapScopeOperator
                {
                    Inner = plan.Root,
                    ExternalModules = options.ExternalModules,
                    ExternalModuleLocations = options.ExternalModuleLocations,
                },
                OriginalExpression = plan.OriginalExpression,
                EstimatedCost = plan.EstimatedCost,
                EstimatedCardinality = plan.EstimatedCardinality,
                DeclaredBaseUri = plan.DeclaredBaseUri,
                DeclaredCopyNamespacesMode = plan.DeclaredCopyNamespacesMode,
                DeclaredConstructionMode = plan.DeclaredConstructionMode,
            };

        plan.ModuleLocation = options.BaseUri;
        plan.IsUpdating = analysisResult.BodyIsUpdating;

        return new QueryCompilationResult
        {
            Success = true,
            Errors = errors,
            AnalyzedExpression = analysisResult.Expression,
            ExecutionPlan = plan,
            BaseUri = effectiveBaseUri,
            StaticContext = staticContext
        };
    }

    /// <summary>
    /// Executes a pre-compiled execution plan, streaming results as they are produced.
    /// </summary>
    /// <remarks>
    /// Use this overload for repeated execution of the same query. Obtain the plan from
    /// <see cref="Compile(string, CompilationOptions?)"/> via <see cref="QueryCompilationResult.ExecutionPlan"/>.
    /// A new <see cref="QueryExecutionContext"/> is created for each call, and the plan's operators
    /// keep no per-execution state (it lives in the context or in the operator's own run), so one
    /// compiled plan may be executed concurrently. PlanReentrancyTests holds this to account; an
    /// operator that writes a field during execution breaks it.
    /// </remarks>
    /// <param name="plan">The pre-compiled execution plan.</param>
    /// <param name="container">The container to query against.</param>
    /// <param name="initialContextItem">Optional initial context item (available as <c>.</c> in XQuery). Typically a document node.</param>
    /// <param name="cancellationToken">Token to cancel the query.</param>
    /// <returns>An async sequence of XDM items.</returns>
    /// <exception cref="XQueryRuntimeException">Thrown if the query fails during execution.</exception>
    public async IAsyncEnumerable<object?> ExecuteAsync(
        ExecutionPlan plan,
        ContainerId container = default,
        object? initialContextItem = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var nsResolver = NamespaceResolverOfStores();

        using var context = new QueryExecutionContext(
            container,
            PhoenixmlDb.XQuery.Functions.PutFunction.AddTo(_functions.Copy()),
            _nodeProvider,
            _metadataProvider,
            EffectiveResolver,
            namespaceResolver: nsResolver,
            schemaProvider: _schemaProvider,
            cancellationToken: cancellationToken)
        {
            ResourcePolicy = ResourcePolicy,
            ImplicitTimezone = ImplicitTimezone,
            FullTextAnalyzers = FullTextAnalyzers,
            FullTextResources = FullTextResources,
            FullTextCandidates = FullTextCandidates,
        };

        if (initialContextItem != null)
        {
            context.CheckIncomingNodes(initialContextItem);
            context.PushContextItem(initialContextItem);
        }

        await foreach (var item in plan.ExecuteAsync(context))
        {
            yield return item;
        }

        // The plan applied the query's pending updates when it ended (BUGS.md #127).
    }

    /// <summary>
    /// Compiles and executes a pre-parsed query expression in one step, streaming results.
    /// </summary>
    /// <param name="expression">A parsed XQuery AST.</param>
    /// <param name="container">The container to query against.</param>
    /// <param name="initialContextItem">Optional initial context item (available as <c>.</c> in XQuery). Typically a document node.</param>
    /// <param name="cancellationToken">Token to cancel the query.</param>
    /// <returns>An async sequence of XDM items.</returns>
    /// <exception cref="XQueryRuntimeException">Thrown if compilation or execution fails.</exception>
    public async IAsyncEnumerable<object?> ExecuteAsync(
        XQueryExpression expression,
        ContainerId container = default,
        object? initialContextItem = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var compilationResult = Compile(expression, new CompilationOptions
        {
            DefaultContainer = container
        }, cancellationToken);

        if (!compilationResult.Success)
        {
            var errorMessages = string.Join("; ", compilationResult.Errors.Select(e => e.Message));
            var firstCode = compilationResult.Errors.FirstOrDefault()?.Code ?? "XPST0003";
            throw new XQueryRuntimeException(firstCode, $"Compilation failed: {errorMessages}");
        }

        await foreach (var item in ExecuteAsync(
            compilationResult.ExecutionPlan!,
            container,
            initialContextItem,
            cancellationToken))
        {
            yield return item;
        }
    }

    /// <summary>
    /// Executes a query and materializes all results into an in-memory list.
    /// </summary>
    /// <remarks>
    /// Convenience method for queries with bounded result sets. For large or unbounded results,
    /// prefer <see cref="ExecuteAsync(XQueryExpression, ContainerId, object?, CancellationToken)"/> to avoid
    /// excessive memory consumption. The materialization limit configured in
    /// <see cref="QueryExecutionLimits.MaxResultItems"/> applies.
    /// </remarks>
    /// <param name="expression">A parsed XQuery AST.</param>
    /// <param name="container">The container to query against.</param>
    /// <param name="initialContextItem">Optional initial context item (available as <c>.</c> in XQuery). Typically a document node.</param>
    /// <param name="cancellationToken">Token to cancel the query.</param>
    /// <returns>A read-only list of all query results.</returns>
    /// <exception cref="XQueryRuntimeException">Thrown if the query fails or exceeds materialization limits.</exception>
    public async Task<IReadOnlyList<object?>> ExecuteToListAsync(
        XQueryExpression expression,
        ContainerId container = default,
        object? initialContextItem = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<object?>();
        await foreach (var item in ExecuteAsync(expression, container, initialContextItem, cancellationToken))
        {
            results.Add(item);
        }
        return results;
    }

    /// <summary>
    /// Executes a query and returns only the first result, or <c>null</c> if the result is the empty sequence.
    /// </summary>
    /// <remarks>
    /// Ideal for queries that return a single value, such as <c>count(//book)</c> or
    /// <c>//employee[@id = 42]/name</c>. The query is short-circuited after the first item is produced.
    /// </remarks>
    /// <param name="expression">A parsed XQuery AST.</param>
    /// <param name="container">The container to query against.</param>
    /// <param name="initialContextItem">Optional initial context item (available as <c>.</c> in XQuery). Typically a document node.</param>
    /// <param name="cancellationToken">Token to cancel the query.</param>
    /// <returns>The first item of the result sequence, or <c>null</c> if the sequence is empty.</returns>
    /// <exception cref="XQueryRuntimeException">Thrown if the query fails during execution.</exception>
    public async Task<object?> ExecuteScalarAsync(
        XQueryExpression expression,
        ContainerId container = default,
        object? initialContextItem = null,
        CancellationToken cancellationToken = default)
    {
        await foreach (var item in ExecuteAsync(expression, container, initialContextItem, cancellationToken))
        {
            return item;
        }
        return null;
    }

    /// <summary>
    /// Creates a standalone execution context for manual query execution.
    /// </summary>
    /// <remarks>
    /// Most callers should use <see cref="ExecuteAsync(string, ContainerId, object?, CancellationToken)"/> or its
    /// overloads instead. This method is exposed for advanced scenarios such as binding external variables
    /// or controlling scope lifetime explicitly. The caller is responsible for disposing the returned context.
    /// </remarks>
    /// <param name="container">The container to query against.</param>
    /// <param name="initialContextItem">Optional initial context item (available as <c>.</c> in XQuery). Typically a document node.</param>
    /// <param name="staticBaseUri">Static base URI for <c>fn:static-base-uri()</c> and relative URI resolution. Typically from <see cref="QueryCompilationResult.BaseUri"/>.</param>
    /// <param name="limits">Execution limits (materialization cap, recursion depth). Defaults to <see cref="QueryExecutionLimits.Default"/> when null.</param>
    /// <param name="cancellationToken">Token to cancel the query.</param>
    /// <returns>A new per-query execution context. Must be disposed after use.</returns>
    public QueryExecutionContext CreateContext(
        ContainerId container = default,
        object? initialContextItem = null,
        string? staticBaseUri = null,
        QueryExecutionLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        var nsResolver = NamespaceResolverOfStores();

        var context = new QueryExecutionContext(
            container,
            PhoenixmlDb.XQuery.Functions.PutFunction.AddTo(_functions.Copy()),
            _nodeProvider,
            _metadataProvider,
            EffectiveResolver,
            limits: limits,
            namespaceResolver: nsResolver,
            schemaProvider: _schemaProvider,
            cancellationToken: cancellationToken)
        {
            ResourcePolicy = ResourcePolicy,
            ImplicitTimezone = ImplicitTimezone,
            FullTextAnalyzers = FullTextAnalyzers,
            FullTextResources = FullTextResources,
            FullTextCandidates = FullTextCandidates,
        };

        if (staticBaseUri != null)
            context.StaticBaseUri = staticBaseUri;

        if (InputValidation is { } mode && initialContextItem is Xdm.Nodes.XdmDocument or Xdm.Nodes.XdmElement)
            initialContextItem = ValidatedInput(context, initialContextItem, mode);

        if (initialContextItem != null)
        {
            context.CheckIncomingNodes(initialContextItem);
            context.PushContextItem(initialContextItem);
        }

        return context;
    }

    // The validate expression's own operator, so the input is validated as `validate { . }` is.
    private static object? ValidatedInput(QueryExecutionContext context, object input, ValidationMode mode)
    {
        var validate = new ValidateOperator { ExpressionOperator = new ConstantOperator { Value = input }, Mode = mode };
        object? validated = null;
        foreach (var item in validate.ExecuteGuarded(context).ToBlockingEnumerable(context.CancellationToken))
            validated = item;
        return validated;
    }
}

/// <summary>
/// Controls how an XQuery expression is compiled by <see cref="QueryEngine.Compile(string, CompilationOptions?)"/>.
/// </summary>
/// <remarks>
/// All properties have sensible defaults. In most cases you only need to set
/// <see cref="DefaultContainer"/> to target a specific data container.
/// </remarks>
/// <example>
/// <code>
/// var options = new CompilationOptions
/// {
///     DefaultContainer = myContainer,
///     StrictTypeChecking = true
/// };
/// var result = engine.Compile("//book[price &gt; 30]", options);
/// </code>
/// </example>
public sealed class CompilationOptions
{
    /// <summary>
    /// Parse the <c>namespace::</c> axis. XQuery has no namespace axis (a query using it is
    /// XQST0134); XPath 2.0+ has it as an optional feature, and this engine implements it — the
    /// XSLT processor parses XPath with it enabled. A host evaluating XPath rather than XQuery
    /// turns it on. Default: off (XQuery).
    /// </summary>
    public bool AllowNamespaceAxis { get; init; }

    /// <summary>
    /// Compile the text as an XPath 3.1 expression rather than an XQuery: XQuery-only syntax is
    /// XPST0003, string literals have no entity references, and the namespace axis is available.
    /// See <see cref="Parser.XQueryParserFacade.XPath"/>. Default: off (XQuery).
    /// </summary>
    public bool XPath { get; init; }

    /// <summary>
    /// The default container that unqualified path expressions resolve against.
    /// </summary>
    public ContainerId DefaultContainer { get; init; }

    /// <summary>
    /// Whether to apply query optimizations such as constant folding, predicate simplification,
    /// and index selection. Defaults to <c>true</c>. Disable for debugging or to inspect the
    /// unoptimized execution plan.
    /// </summary>
    public bool EnableOptimization { get; init; } = true;

    /// <summary>
    /// Enables the XQuery Static Typing Feature (XQuery 3.1 §2.2.5.2). When <c>false</c> (the
    /// default) typing is optimistic and most type errors are raised at run time, only if they
    /// occur. When <c>true</c>, an expression whose static type is known not to fit where it is
    /// used is a static error (XPTY0004) even if the value it would have at run time fits, and a
    /// path whose static type is empty is XPST0005. Only parts of a type the checker can infer
    /// precisely are judged; see <see cref="Analysis.StaticTypingChecker"/>.
    /// </summary>
    public bool StrictTypeChecking { get; init; } = false;

    /// <summary>
    /// The longest a single XSD <c>pattern</c> facet match may run while this query is compiled.
    /// An <c>import schema</c> loads its schema at compile time, and compiling a schema matches
    /// its own enumeration, default and fixed values against its patterns; without a limit a
    /// pattern that backtracks catastrophically runs for as long as those values make it. A
    /// schema that runs past the limit is refused (XQST0059). Hosts that compile untrusted
    /// queries should set this to the same value as
    /// <see cref="QueryExecutionLimits.RegexMatchTimeout"/>. A lower limit lowers the limit of the
    /// engine's schema provider for every later query that uses it, and the limit stays lowered
    /// (see <see cref="XsdSchemaProvider.PatternMatchTimeout"/>). Default <c>null</c>: no limit is
    /// set here.
    /// </summary>
    public TimeSpan? RegexMatchTimeout { get; init; }

    /// <summary>
    /// When true, boundary whitespace in direct element constructors is preserved
    /// (corresponds to 'declare boundary-space preserve'). Default is false (strip).
    /// </summary>
    public bool BoundarySpacePreserve { get; init; } = false;

    /// <summary>
    /// Base URI for resolving relative module location hints in <c>import module</c> declarations.
    /// Typically the URI of the query file itself.
    /// </summary>
    public string? BaseUri { get; init; }

    /// <summary>
    /// External module registry: maps module namespace URI to file path(s) containing the module
    /// source. Consulted by the static analyzer when an <c>import module</c> declaration cannot be
    /// resolved from its location hints (or are absent). Allows hosts (e.g. test runners) to wire up
    /// module imports without requiring location hints in the query text.
    /// Multiple files per namespace URI are supported (for modules split across multiple files).
    /// </summary>
    public IReadOnlyDictionary<string, List<string>>? ExternalModules { get; init; }

    /// <summary>
    /// Maps location hint URIs (from <c>import module ... at "hint"</c>) to absolute file paths.
    /// Allows hosts to resolve non-filesystem location hints (e.g. http:// URIs used as module identifiers).
    /// </summary>
    public IReadOnlyDictionary<string, string>? ExternalModuleLocations { get; init; }

    /// <summary>
    /// Namespace bindings (prefix → URI) the host adds to the statically known namespaces the
    /// MAIN module starts with, so a query can use a prefix such as <c>app</c> without
    /// declaring it. Null or empty changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>They behave like the predeclared prefixes: a prolog <c>declare namespace</c> of
    /// the same prefix overrides one, and library modules do not see them — a library module's
    /// static context is its own.</para>
    /// <para>A binding may ADD a prefix but not rebind a predeclared one (xml, xs, xsi, fn,
    /// local, map, array, math, err, phx): a host setting that silently changed what <c>fn:</c>
    /// means would alter every query under it with nothing in the query to show why. Binding a
    /// predeclared prefix to its own standard URI is allowed as a no-op. <c>xmlns</c>, an empty
    /// URI, and a prefix that is not an NCName are rejected. Every rejection is a compile
    /// error naming the prefix; none is silently ignored.</para>
    /// </remarks>
    public IReadOnlyDictionary<string, string>? StaticNamespaces { get; init; }

    /// <summary>
    /// Container statistics consulted by the cost-based optimizer to score plan
    /// alternatives (e.g. index lookup vs. scan). When <c>null</c>, the optimizer
    /// uses <see cref="PhoenixmlDb.XQuery.Optimizer.DefaultContainerStatistics"/>
    /// (zero-knowledge constants). Hosts with live data (a database engine) should
    /// supply a real adapter so the index-vs-scan crossover reflects the container's
    /// actual node count — otherwise even highly selective predicates can be scored
    /// against the 100k-node default and lose to a scan.
    /// </summary>
    public PhoenixmlDb.XQuery.Optimizer.IContainerStatistics? Statistics { get; init; }
}

/// <summary>
/// The result of compiling an XQuery expression via <see cref="QueryEngine.Compile(string, CompilationOptions?)"/>.
/// </summary>
/// <remarks>
/// Always check <see cref="Success"/> before accessing <see cref="ExecutionPlan"/>. On failure,
/// <see cref="Errors"/> contains the list of static analysis errors. On success, both
/// <see cref="AnalyzedExpression"/> and <see cref="ExecutionPlan"/> are populated and can be
/// passed to <see cref="QueryEngine.ExecuteAsync(ExecutionPlan, ContainerId, object?, CancellationToken)"/>.
/// </remarks>
/// <example>
/// <code>
/// var result = engine.Compile("//book[price &gt; 30]");
/// if (result.Success)
/// {
///     Console.WriteLine($"Plan: {result.ExecutionPlan}");
///     await foreach (var item in engine.ExecuteAsync(result.ExecutionPlan!))
///         Console.WriteLine(item);
/// }
/// else
/// {
///     foreach (var error in result.Errors)
///         Console.Error.WriteLine(error.Message);
/// }
/// </code>
/// </example>
public sealed class QueryCompilationResult
{
    /// <summary>
    /// Whether compilation succeeded without errors.
    /// </summary>
    public required bool Success { get; init; }

    /// <summary>
    /// Static analysis errors encountered during compilation. Empty when <see cref="Success"/> is <c>true</c>.
    /// </summary>
    public required IReadOnlyList<AnalysisError> Errors { get; init; }

    /// <summary>
    /// The analyzed expression with resolved names, inferred types, and bound variables.
    /// Available on both success and failure (on failure, the expression may be partially analyzed).
    /// </summary>
    public XQueryExpression? AnalyzedExpression { get; init; }

    /// <summary>
    /// The optimized execution plan, ready for execution via
    /// <see cref="QueryEngine.ExecuteAsync(ExecutionPlan, ContainerId, object?, CancellationToken)"/>.
    /// Only populated when <see cref="Success"/> is <c>true</c>.
    /// </summary>
    public ExecutionPlan? ExecutionPlan { get; init; }

    /// <summary>
    /// The static base URI from compilation options. Set on the execution context
    /// so <c>fn:static-base-uri()</c> and <c>fn:resolve-uri()</c> work correctly.
    /// </summary>
    public string? BaseUri { get; init; }

    /// <summary>
    /// The fully-built static context with imported modules, registered functions,
    /// and global-variable bindings. Exposed for advanced scenarios like
    /// <c>fn:load-xquery-module</c> that need to enumerate the imported module's
    /// declarations after compilation.
    /// </summary>
    internal Analysis.StaticContext? StaticContext { get; init; }
}
