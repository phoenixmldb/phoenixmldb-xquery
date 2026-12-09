using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Schema;
using PhoenixmlDb.Core;
using PhoenixmlDb.Core.Schema;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;

namespace PhoenixmlDb.XQuery;

/// <summary>
/// <see cref="ISchemaProvider"/> implementation backed by <see cref="XmlSchemaSet"/>.
/// Provides full XSD validation, type annotations, and schema-element/attribute matching.
/// </summary>
/// <remarks>
/// Schema documents are read by the shared schema layer, <see cref="PhoenixmlDb.Core.Schema"/>:
/// each document of a schema once, the whole closure before anything is compiled, within that
/// layer's limits (16 MiB a document, 64 MiB and 1,024 documents a schema, 512 levels of
/// nesting, no document type declaration), and with its XSD 1.1 compatibility. A document the
/// schema refers to that cannot be read fails the load; it is not skipped.
/// </remarks>
public sealed partial class XsdSchemaProvider : ISchemaProvider
{
    // Nothing is fetched by the set itself: every document comes from the schema layer's read.
    private XmlSchemaSet _schemas;
    private readonly object _sync = new();

    /// <summary>
    /// The loads that made the set, when the set is one the <see cref="ImportCache"/> compiled
    /// and other providers may share. Such a set is never changed: a further load gets another
    /// set from the cache, or the provider builds a set of its own from these loads.
    /// </summary>
    private List<(string? TargetNamespace, Uri Root, Security.ResourcePolicy? Policy)>? _sharedLoads;

    /// <summary>
    /// For each namespace that an import loaded, the policies it was loaded or found allowed under
    /// (compared as objects), each with the number of imports that hold it. A namespace that the
    /// host added itself is not here: it counts for every import. Changed under <see cref="_sync"/>.
    /// </summary>
    private readonly Dictionary<string, List<ImportHold>> _importedUnder = new(StringComparer.Ordinal);

    // Pending: imports under the policy whose load has not ended. Earned: loads that succeeded
    // under it, and checks that it passed. Only an earned hold lets an import skip the check.
    private sealed class ImportHold(Security.ResourcePolicy? policy)
    {
        public Security.ResourcePolicy? Policy { get; } = policy;
        public int Pending { get; set; }
        public int Earned { get; set; }
    }

    /// <summary>
    /// Where the compiled schemas of <c>import schema</c> are kept, for every provider in the
    /// process: a schema read from files is compiled once and used until one of its documents
    /// changes, however many queries import it. Each use checks the size and time of every
    /// document of the schema, and asks the resource policy of that use about each one.
    /// </summary>
    /// <remarks>
    /// Only a schema whose root is a file and whose policy has no resource resolver is kept here.
    /// A host that supplies schema documents itself compiles them through
    /// <see cref="SchemaCompiler"/> or a cache of its own and uses
    /// <see cref="XsdSchemaProvider(CompiledSchema)"/>.
    /// </remarks>
    public static SchemaCache ImportCache { get; } = new(new SchemaCacheOptions { CheckInterval = TimeSpan.Zero });

    /// <summary>
    /// True when the set is a <see cref="CompiledSchema"/>'s, which other users share: nothing
    /// may be added to it.
    /// </summary>
    private readonly bool _fixed;

    private int _textSchemaCount;

    /// <summary>
    /// Maps NamespaceId values seen in inbound XdmQName parameters back to namespace URIs.
    /// Populated as schemas are loaded (built-in XSD/XML/XSI ids registered up-front, and any
    /// arbitrary URI's hash-based id added on first encounter via <see cref="RememberNamespaceId"/>).
    /// Solves the lossy NamespaceId-from-URI hashing problem for the QName-based lookup methods —
    /// the URI-string overloads sidestep this entirely and should be preferred where possible.
    /// Concurrent: a type annotation adds its namespace while another query or transformation
    /// that shares the provider reads the map (a compiled stylesheet's transformers all do).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<NamespaceId, string> _namespaceUriById = new()
    {
        [NamespaceId.None] = "",
        [NamespaceId.Xsd] = "http://www.w3.org/2001/XMLSchema",
        [NamespaceId.Xml] = "http://www.w3.org/XML/1998/namespace",
        [NamespaceId.Xsi] = "http://www.w3.org/2001/XMLSchema-instance",
    };

    private TimeSpan? _patternMatchTimeout;
    private long _patternMatchTimeoutTicks;
    private readonly HashSet<string> _checkedPatterns = new(StringComparer.Ordinal);
    private readonly HashSet<string> _checkedLiterals = new(StringComparer.Ordinal);

    /// <summary>
    /// The most time one match of an XSD <c>pattern</c> facet may take, in a cast to a schema
    /// type, in validation and while a schema compiles. Default: <c>null</c>, which leaves
    /// .NET's process-wide default (infinite unless the host sets it).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A host that loads schemas it did not write, or validates values it did not write against
    /// patterns that may backtrack, should set this before adding a schema: compiling a schema
    /// already matches the schema's own enumeration, default and fixed values against its patterns.
    /// A match that runs past the limit throws
    /// <see cref="System.Text.RegularExpressions.RegexMatchTimeoutException"/> from the provider's
    /// own methods; a query or transformation reports it as <c>FOER0000</c>, or as cancellation
    /// when it was cancelled meanwhile. A schema whose own values run past it is refused with
    /// <c>XQST0059</c>.
    /// </para>
    /// <para>
    /// A query or transformation that runs with a lower RegexMatchTimeout lowers this limit for
    /// every later query or transformation that uses the same schema provider, and the limit stays
    /// lowered; queries and transformations that are running at that moment keep matching safely,
    /// with the old limit or the new one. Set the lowest limit you need on the provider itself to
    /// have one limit from the start.
    /// </para>
    /// <para>
    /// This replaces the expressions System.Xml compiled, which it keeps in private state. On a
    /// runtime where they cannot be reached, setting the limit on a schema that declares a
    /// pattern throws <see cref="NotSupportedException"/> instead of leaving it unbounded.
    /// </para>
    /// </remarks>
    public TimeSpan? PatternMatchTimeout
    {
        get => _patternMatchTimeout;
        set
        {
            if (value is { } limit && limit <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(value), "The match timeout must be positive.");
            lock (_sync)
            {
                if (_fixed && (value is not { } tighter || (_patternMatchTimeout is { } held && tighter > held)))
                    throw new InvalidOperationException(
                        "This provider's schema is a compiled schema that others share; its pattern time limit can be lowered, not raised or removed.");
                if (_sharedLoads is { } shared)
                {
                    // The limit is part of what the shared set was compiled with: another limit
                    // is another set, and this one is left as its other users have it. The new set
                    // is made before anything changes: when it cannot be made, the provider keeps
                    // the set and the limit it had. As for a load, the cache is used only with no
                    // catalog: with one, the schemas are read again through it (BuildOwnSet).
                    if (Catalog is null && TryGetShared(shared, value) is { } sharedSet)
                    {
                        Publish(sharedSet, shared, limitChanged: true, value, [], []);
                        return;
                    }
                    var own = BuildOwnSet(shared, value);
                    Publish(own.Set, null, limitChanged: true, value, own.Patterns, own.Literals);
                    return;
                }
                if (_schemas.IsCompiled)
                    SchemaPatternGuard.Bound(_schemas, value ?? System.Text.RegularExpressions.Regex.InfiniteMatchTimeout);
                _patternMatchTimeout = value;
                Volatile.Write(ref _patternMatchTimeoutTicks, value?.Ticks ?? 0);
            }
        }
    }

    /// <inheritdoc />
    public void LimitPatternMatchTime(TimeSpan timeout)
    {
        // Read without the lock: this runs for every query, and a stale read only repeats the work.
        var ticks = Volatile.Read(ref _patternMatchTimeoutTicks);
        if (ticks > 0 && ticks <= timeout.Ticks)
            return;
        lock (_sync)
        {
            if (_patternMatchTimeout is { } now && now <= timeout)
                return;
            PatternMatchTimeout = timeout;
        }
    }

    /// <summary>
    /// Creates an empty schema provider. Use <see cref="ImportSchema(string, IReadOnlyList{string})"/> or <see cref="Add(string)"/>
    /// to load schemas.
    /// </summary>
    public XsdSchemaProvider() => _schemas = new XmlSchemaSet { XmlResolver = null };

    /// <summary>
    /// When true, the provider knows the schema of the XML namespace (<c>xml:lang</c>,
    /// <c>xml:space</c>, <c>xml:base</c>, <c>xml:id</c>), as XML Schema expects of a processor
    /// (XSD 1.0 §4.2.6.2): a schema may import that namespace with no <c>schemaLocation</c>.
    /// System.Xml does not know it, so such a schema did not compile. Off by default.
    /// </summary>
    /// <remarks>
    /// A schema imported from files is still taken from the <see cref="ImportCache"/>: the
    /// schema of the XML namespace is compiled into the cached schema with it.
    /// </remarks>
    public bool KnowsXmlNamespace
    {
        get => _knowsXmlNamespace;
        init
        {
            _knowsXmlNamespace = value;
            if (value)
                SeedXmlNamespace();
        }
    }

    private readonly bool _knowsXmlNamespace;

    /// <summary>True while the schema of the XML namespace is all that the set holds.</summary>
    private bool _holdsOnlyXmlNamespace;

    private static readonly Uri XmlNamespaceSchemaUri = new("urn:phoenixmldb:xml-namespace-schema");

    private void SeedXmlNamespace()
    {
        LoadOwn(XmlNamespaceUri, XmlNamespaceSchemaUri, SchemaSource.FromText(XmlNamespaceSchema, XmlNamespaceSchemaUri), null,
            "Failed to load the schema of the XML namespace");
        RememberNamespaceId(XmlNamespaceUri);
        _holdsOnlyXmlNamespace = true;
    }

    private const string XmlNamespaceUri = "http://www.w3.org/XML/1998/namespace";

    // The four attributes the XML namespace defines, plus the specialAttrs group, per the W3C
    // schema for that namespace.
    private const string XmlNamespaceSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"
                   xmlns:xml="http://www.w3.org/XML/1998/namespace"
                   targetNamespace="http://www.w3.org/XML/1998/namespace">
          <xs:attribute name="lang">
            <xs:simpleType>
              <xs:union memberTypes="xs:language">
                <xs:simpleType>
                  <xs:restriction base="xs:string">
                    <xs:enumeration value=""/>
                  </xs:restriction>
                </xs:simpleType>
              </xs:union>
            </xs:simpleType>
          </xs:attribute>
          <xs:attribute name="space">
            <xs:simpleType>
              <xs:restriction base="xs:NCName">
                <xs:enumeration value="default"/>
                <xs:enumeration value="preserve"/>
              </xs:restriction>
            </xs:simpleType>
          </xs:attribute>
          <xs:attribute name="base" type="xs:anyURI"/>
          <xs:attribute name="id" type="xs:ID"/>
          <xs:attributeGroup name="specialAttrs">
            <xs:attribute ref="xml:base"/>
            <xs:attribute ref="xml:lang"/>
            <xs:attribute ref="xml:space"/>
            <xs:attribute ref="xml:id"/>
          </xs:attributeGroup>
        </xs:schema>
        """;

    /// <summary>
    /// Creates a schema provider on a schema the shared schema layer compiled, from
    /// <see cref="SchemaCompiler"/> or a <see cref="SchemaCache"/>. A host that runs many queries
    /// against the same schemas compiles them once and gives each engine a provider on the result.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The compiled schema is shared and does not change, so nothing can be added to this
    /// provider: an <c>import schema</c> for a namespace the schema declares is satisfied by it,
    /// and one for any other namespace is an error (<c>XQST0059</c>), as is <see cref="Add(string)"/>.
    /// </para>
    /// <para>
    /// The pattern time limit is the one the schema was compiled with
    /// (<see cref="SchemaCompileOptions.PatternMatchTimeout"/>). A query that runs with a shorter
    /// <see cref="Execution.QueryExecutionLimits.RegexMatchTimeout"/> lowers it, for every user
    /// of the compiled schema, and it stays lowered.
    /// </para>
    /// </remarks>
    public XsdSchemaProvider(CompiledSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        _schemas = schema.SchemaSet;
        _fixed = true;
        _patternMatchTimeout = schema.PatternMatchTimeout;
        _patternMatchTimeoutTicks = schema.PatternMatchTimeout?.Ticks ?? 0;
        foreach (var ns in EnumerateLoadedNamespaces())
            RememberNamespaceId(ns);
    }

    /// <summary>
    /// A catalog that says where the documents a schema names are really read from; see
    /// <see cref="SchemaCompileOptions.Catalog"/>. Null, the default, for none. What it maps a
    /// name to is still read under the resource policy of the load.
    /// </summary>
    public XmlCatalog? Catalog { get; set; }

    /// <summary>
    /// Creates a schema provider with one or more XSD files pre-loaded.
    /// </summary>
    public XsdSchemaProvider(params string[] schemaFiles) : this()
    {
        ArgumentNullException.ThrowIfNull(schemaFiles);
        foreach (var file in schemaFiles)
            Add(file);
    }

    /// <summary>
    /// Loads an XSD schema from a file path.
    /// </summary>
    public void Add(string schemaPath)
    {
        ArgumentNullException.ThrowIfNull(schemaPath);
        Load(null, LocationUri(schemaPath), null, null, $"Failed to load schema from '{schemaPath}'");
        // Track every namespace the schema set now exposes so QName-keyed lookups work
        // for all URIs the caller might query.
        foreach (var ns in EnumerateLoadedNamespaces())
            RememberNamespaceId(ns);
    }

    /// <summary>
    /// Loads an XSD schema from a <see cref="TextReader"/>.
    /// </summary>
    /// <remarks>
    /// The text has no location, so a relative <c>schemaLocation</c> in it names nothing and the
    /// load fails; use <see cref="AddFromString(string, string, Uri, Security.ResourcePolicy?)"/>
    /// to say where the text is from.
    /// </remarks>
    public void Add(string targetNamespace, TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        AddText(targetNamespace, reader.ReadToEnd(), null, null);
    }

    private void AddText(string targetNamespace, string text, Uri? baseUri, Security.ResourcePolicy? policy,
        Uri? importingModule = null)
    {
        if (baseUri is { IsAbsoluteUri: false })
            throw new ArgumentException("The schema text's base URI must be absolute.", nameof(baseUri));
        // Each text is a document of its own to the schema set, which takes two documents of one
        // name for the same document and does not load the second (and a fragment is no part of
        // a name to it). So the name is the base URI with a suffix of ours: what the text refers
        // to by a relative location still resolves as it does against the base. With no base URI
        // the name is not a location, and nothing resolves against it.
        var number = Interlocked.Increment(ref _textSchemaCount).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var uri = baseUri is null
            ? new Uri("urn:phoenixmldb:schema-text:" + number)
            : new Uri(baseUri.GetLeftPart(UriPartial.Path) + ".schema-text-" + number);
        Load(targetNamespace, uri, SchemaSource.FromText(text, uri), policy,
            $"Failed to load schema for namespace '{targetNamespace}'", importingModule);
        RememberNamespaceId(targetNamespace);
    }

    /// <summary>
    /// Loads an XSD schema from an inline string.
    /// </summary>
    public void AddFromString(string targetNamespace, string xsdContent)
    {
        Add(targetNamespace, new StringReader(xsdContent));
    }

    /// <summary>
    /// Loads an XSD schema from text, fetching the schema documents it refers to
    /// (<c>xs:include</c>, <c>xs:import</c>, <c>xs:redefine</c>) only where
    /// <paramref name="policy"/> allows imports.
    /// </summary>
    /// <remarks>
    /// The overloads without a policy resolve those references with no restriction: any file the
    /// process can read and any URL it can reach, redirects included. A host that has vetted the
    /// schema text itself, but not what that text points to, should use this one;
    /// <see cref="Security.ResourcePolicy.InMemoryOnly"/> resolves nothing at all.
    /// </remarks>
    public void Add(string targetNamespace, TextReader reader, Security.ResourcePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(policy);
        AddText(targetNamespace, reader.ReadToEnd(), null, policy);
    }

    /// <summary>
    /// Loads an XSD schema from an inline string under <paramref name="policy"/>; see
    /// <see cref="Add(string, TextReader, Security.ResourcePolicy)"/>.
    /// </summary>
    public void AddFromString(string targetNamespace, string xsdContent, Security.ResourcePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(xsdContent);
        ArgumentNullException.ThrowIfNull(policy);
        AddText(targetNamespace, xsdContent, null, policy);
    }

    /// <summary>
    /// Loads an XSD schema from text that came from <paramref name="baseUri"/>: a relative
    /// <c>schemaLocation</c> in it is resolved against that URI. The documents it refers to are
    /// read under <paramref name="policy"/>, or with no restriction when it is null.
    /// </summary>
    public void AddFromString(string targetNamespace, string xsdContent, Uri baseUri, Security.ResourcePolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(xsdContent);
        ArgumentNullException.ThrowIfNull(baseUri);
        AddText(targetNamespace, xsdContent, baseUri, policy);
    }

    /// <inheritdoc />
    public void AddSchemaText(string targetNamespace, string schemaText, Uri? baseUri, Security.ResourcePolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(schemaText);
        AddImportedText(targetNamespace, schemaText, baseUri, policy, null);
    }

    /// <inheritdoc />
    public void AddSchemaText(string targetNamespace, string schemaText, Uri? baseUri, Security.ResourcePolicy? policy,
        Uri? importingModule)
    {
        ArgumentNullException.ThrowIfNull(schemaText);
        AddImportedText(targetNamespace, schemaText, baseUri, policy, importingModule);
    }

    // The policy is held for the namespace BEFORE the text can make it visible in the set (see
    // HoldImport), and the hold is released if the text does not load. The inline route does not
    // change a namespace the host added: it stays one that counts for every import.
    private void AddImportedText(string targetNamespace, string schemaText, Uri? baseUri, Security.ResourcePolicy? policy,
        Uri? importingModule)
    {
        var held = HoldImport(targetNamespace, policy, unlessHostAdded: true);
        var added = false;
        try
        {
            AddText(targetNamespace, schemaText, baseUri, policy, importingModule);
            added = true;
        }
        finally
        {
            if (held)
                EndImport(targetNamespace, policy, added);
        }
    }

    /// <summary>
    /// The URI of a schema location hint. A hint is absolute (a URI, or a rooted file path):
    /// the caller resolves a relative one against the static base URI of what imports the
    /// schema. A relative hint, or a text that is not a URI, is refused; it was made absolute
    /// against the process working directory.
    /// </summary>
    private static Uri HintUri(string hint)
    {
        var text = hint.Trim();
        var isAbsolute = Security.ResourcePolicy.IsAbsoluteLocation(text);
        if (isAbsolute && Security.ResourcePolicy.Resolve(text, null) is { } uri)
            return uri;
        throw new ArgumentException(isAbsolute
            ? $"The schema location '{hint}' is not a valid URI"
            : $"The schema location '{hint}' is relative, and there is no base URI to resolve it against");
    }

    private static Uri LocationUri(string location) =>
        Security.ResourcePolicy.Resolve(location, null)
        ?? (Uri.TryCreate(location, UriKind.Absolute, out var absolute) ? absolute : new Uri(Path.GetFullPath(location)));

    /// <summary>
    /// Reads one schema — the root and everything it includes, imports or redefines — through
    /// the schema layer, adds it to the set and compiles the set.
    /// </summary>
    private void Load(string? targetNamespace, Uri root, SchemaSource? source, Security.ResourcePolicy? policy,
        string failure, Uri? importingModule = null)
    {
        if (_fixed)
            throw new SchemaException("XQST0059",
                $"{failure}: this provider was made from a compiled schema, which is shared and cannot be added to.");
        lock (_sync)
        {
            // A schema from files, with nothing in the set that the cache did not compile: the
            // compiled schema is shared. Whatever it cannot give (a failure, most of all) is
            // left to the provider's own load below, which reports it.
            if (source is null && Catalog is null && root.IsFile && policy?.ResourceResolver is null
                && (_sharedLoads is not null ? ReferenceEquals(_sharedLoads[0].Policy, policy) : _schemas.Count == 0 || _holdsOnlyXmlNamespace))
            {
                var loads = new List<(string?, Uri, Security.ResourcePolicy?)>(_sharedLoads ?? []) { (targetNamespace, root, policy) };
                if (TryGetShared(loads, _patternMatchTimeout) is { } sharedSet)
                {
                    Publish(sharedSet, loads, limitChanged: false, null, [], []);
                    return;
                }
            }
            if (_sharedLoads is { } shared)
            {
                // A set of the provider's own, made beside the shared one: when the load fails,
                // the provider keeps the shared set it had.
                var own = BuildOwnSet(shared, _patternMatchTimeout);
                LoadInto(own.Set, _patternMatchTimeout, own.Patterns, own.Literals,
                    targetNamespace, root, source, policy, failure, importingModule);
                Publish(own.Set, null, limitChanged: false, null, own.Patterns, own.Literals);
                return;
            }
            LoadOwn(targetNamespace, root, source, policy, failure, importingModule);
            _holdsOnlyXmlNamespace = false;
        }
    }

    /// <summary>
    /// The set of the compiled schema of <paramref name="loads"/>, with the pattern time limit
    /// <paramref name="patternMatchTimeout"/>, from the <see cref="ImportCache"/>. Null when the
    /// cache cannot give one. Nothing of the provider is changed.
    /// </summary>
    private XmlSchemaSet? TryGetShared(List<(string? TargetNamespace, Uri Root, Security.ResourcePolicy? Policy)> loads,
        TimeSpan? patternMatchTimeout)
    {
        CompiledSchema compiled;
        try
        {
            var options = patternMatchTimeout is { } limit
                ? new SchemaCompileOptions { PatternMatchTimeout = limit }
                : null;
            // With the schema of the XML namespace as one more root, from text: the cached
            // schema is then one that a schema importing that namespace compiles in.
            var roots = loads.Select(load => load.Root).Distinct();
            if (SharedCacheBusyForTest)
                throw new SchemaCacheBusyException();
            compiled = _knowsXmlNamespace
                ? ImportCache.Get(roots.Prepend(XmlNamespaceSchemaUri), new PolicySchemaGate(loads[0].Policy, versioned: true),
                    [SchemaSource.FromText(XmlNamespaceSchema, XmlNamespaceSchemaUri)], options)
                : ImportCache.Get(roots, new PolicySchemaGate(loads[0].Policy, versioned: true), null, options);
        }
        catch (SchemaCacheBusyException)
        {
            // The cache refused the request; that says nothing about the schemas. The caller gets
            // the refusal, and the provider keeps its set and limit: no set of its own is made instead.
            throw;
        }
        catch (Exception ex) when (ex is SchemaCompilationException or XmlSchemaException or XmlException or IOException
                                       or UnauthorizedAccessException or Security.ResourceAccessDeniedException or NotSupportedException)
        {
            return null;
        }
        foreach (var (targetNamespace, _, _) in loads)
        {
            if (targetNamespace is not null && !compiled.SchemaSet.Contains(targetNamespace))
                return null;
        }
        return compiled.SchemaSet;
    }

    /// <summary>
    /// Makes a set of this provider's own that holds the schemas of the shared
    /// <paramref name="loads"/>, so that something can be added to it, with the pattern time
    /// limit <paramref name="patternMatchTimeout"/>. Nothing of the provider is changed: a
    /// failure throws and leaves the provider's set as it was.
    /// </summary>
    private (XmlSchemaSet Set, HashSet<string> Patterns, HashSet<string> Literals) BuildOwnSet(
        List<(string? TargetNamespace, Uri Root, Security.ResourcePolicy? Policy)> loads, TimeSpan? patternMatchTimeout)
    {
        var set = new XmlSchemaSet { XmlResolver = null };
        var patterns = new HashSet<string>(StringComparer.Ordinal);
        var literals = new HashSet<string>(StringComparer.Ordinal);
        if (_knowsXmlNamespace)
        {
            LoadInto(set, patternMatchTimeout, patterns, literals, XmlNamespaceUri, XmlNamespaceSchemaUri,
                SchemaSource.FromText(XmlNamespaceSchema, XmlNamespaceSchemaUri), null, "Failed to load the schema of the XML namespace");
        }
        foreach (var (targetNamespace, root, policy) in loads)
            LoadInto(set, patternMatchTimeout, patterns, literals, targetNamespace, root, null, policy, root.AbsoluteUri);
        return (set, patterns, literals);
    }

    /// <summary>
    /// Makes <paramref name="set"/> the provider's set, with <paramref name="sharedLoads"/> when
    /// the cache compiled it, and, when <paramref name="limitChanged"/>, the pattern time limit
    /// it was made with. Called under the lock, only once the set is complete.
    /// </summary>
    private void Publish(XmlSchemaSet set, List<(string? TargetNamespace, Uri Root, Security.ResourcePolicy? Policy)>? sharedLoads,
        bool limitChanged, TimeSpan? patternMatchTimeout, HashSet<string> checkedPatterns, HashSet<string> checkedLiterals)
    {
        // Readers take no lock: each sees the old set or the new one, both complete.
        Volatile.Write(ref _schemas, set);
        _sharedLoads = sharedLoads;
        _holdsOnlyXmlNamespace = false;
        if (limitChanged)
        {
            // What was checked before was checked against the old limit.
            _checkedPatterns.Clear();
            _checkedLiterals.Clear();
            _patternMatchTimeout = patternMatchTimeout;
            // Last: a query that reads the limit without the lock finds it applied.
            Volatile.Write(ref _patternMatchTimeoutTicks, patternMatchTimeout?.Ticks ?? 0);
        }
        _checkedPatterns.UnionWith(checkedPatterns);
        _checkedLiterals.UnionWith(checkedLiterals);
    }

    private void LoadOwn(string? targetNamespace, Uri root, SchemaSource? source, Security.ResourcePolicy? policy,
        string failure, Uri? importingModule = null) =>
        LoadInto(_schemas, _patternMatchTimeout, _checkedPatterns, _checkedLiterals,
            targetNamespace, root, source, policy, failure, importingModule);

    private void LoadInto(XmlSchemaSet set, TimeSpan? patternMatchTimeout, HashSet<string> checkedPatterns, HashSet<string> checkedLiterals,
        string? targetNamespace, Uri root, SchemaSource? source, Security.ResourcePolicy? policy,
        string failure, Uri? importingModule = null)
    {
        var gate = new PolicySchemaGate(policy, importingModule: importingModule);
        try
        {
            var documents = SchemaCompiler.Read([root], gate, source is null ? null : [source],
                Catalog is null ? null : new SchemaCompileOptions { Catalog = Catalog });
            var notLoaded = documents.AddTo(set, targetNamespace);
            if (notLoaded.Count > 0)
                throw new SchemaException("XQST0059", $"{failure}: {notLoaded[0].Message}");
            CompileSchemas(set, patternMatchTimeout, checkedPatterns, checkedLiterals);
        }
        catch (SchemaCompilationException ex)
        {
            RemoveUncompiled(set);
            // The gate knows why a document was not available; the layer only that it was not.
            throw new SchemaException("XQST0059",
                gate.Failures.Count > 0 ? $"{failure}: {string.Join("; ", gate.Failures)}" : $"{failure}: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is XmlSchemaException or XmlException)
        {
            RemoveUncompiled(set);
            throw new SchemaException("XQST0059", $"{failure}: {ex.Message}", ex);
        }
    }

    /// <summary>Whether the set is one the <see cref="ImportCache"/> compiled.</summary>
    internal bool UsesSharedSet => _sharedLoads is not null;

    /// <summary>The set, for a test that two providers hold the same one.</summary>
    internal XmlSchemaSet SchemaSetForTest => _schemas;

    /// <summary>Leaves nothing in the set from a load that failed.</summary>
    private static void RemoveUncompiled(XmlSchemaSet set)
    {
        foreach (var pending in set.Schemas().Cast<XmlSchema>().Where(schema => !schema.IsCompiled).ToList())
            set.Remove(pending);
    }

    /// <summary>
    /// The schema layer's gate for this provider: a document is read where the resource policy
    /// of the load allows imports — from the host's resolver first — or, for the overloads that
    /// take no policy, wherever the process can read.
    /// </summary>
    private sealed class PolicySchemaGate(Security.ResourcePolicy? policy, bool versioned = false, Uri? importingModule = null) : ISchemaAccessGate
    {
        // The host's resolver is told which stylesheet or query module imports the schema.
        // Without a policy the fetch is still the engine's: XmlUrlResolver's own client waits 100 s
        // for a host that drops packets, with the provider's lock held and no way to cancel it.
        private readonly XmlResolver _resolver = new Security.PolicyXmlResolver(
            policy ?? Security.ResourcePolicy.Unrestricted, Security.ResourceAccessKind.ImportStylesheet,
            new Security.ResourceCaller(null, importingModule));

        public string Identity => policy is null ? "xquery-schema-provider" : "xquery-schema-provider:policy";

        /// <summary>
        /// The size and time of a file the policy allows, which is what the import cache
        /// compares. Null for anything else: such a document is read again for each use.
        /// </summary>
        private string? FileVersion(Uri uri)
        {
            if (!versioned || !uri.IsFile)
                return null;
            try
            {
                var path = uri.LocalPath;
                if (policy is not null)
                {
                    if (policy.TryAuthorize(uri.AbsoluteUri, Security.ResourceAccessKind.ImportStylesheet) is not { } allowed)
                        return null;
                    path = allowed.LocalPath;
                }
                var file = new FileInfo(path);
                return file.Exists
                    ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{file.Length}-{file.LastWriteTimeUtc.Ticks}")
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        /// <summary>Why each document that was not read was not, as "location: reason".</summary>
        public List<string> Failures { get; } = [];

        // The resolver's sources answer at once or block: the provider's own methods are synchronous.
        public ValueTask<SchemaDocumentContent?> OpenAsync(SchemaDocumentRequest request, CancellationToken cancellationToken)
            => new(Open(request));

        private SchemaDocumentContent? Open(SchemaDocumentRequest request)
        {
            try
            {
                // The version is taken before the read: a file that changes meanwhile has
                // another version at the next look, and the schema is compiled again.
                var version = FileVersion(request.Uri);
                if (_resolver.GetEntity(request.Uri, null, typeof(Stream)) is Stream stream)
                    return new SchemaDocumentContent(stream, version ?? "unversioned");
                Failures.Add($"{request.Location}: not available");
            }
            catch (Security.ResourceAccessDeniedException ex)
            {
                Failures.Add($"The resource policy refused a schema document this schema refers to: {request.Uri.AbsoluteUri} ({ex.Message})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException
                                           or System.Net.Http.HttpRequestException or System.Net.WebException
                                           or TaskCanceledException
                                           or UriFormatException or NotSupportedException)
            {
                Failures.Add($"{request.Location}: {ex.Message}");
            }
            return null;
        }

        public ValueTask<string?> GetVersionAsync(SchemaDocumentRequest request, CancellationToken cancellationToken)
            => new(FileVersion(request.Uri));
    }

    // ──────────────────────────────────────────────
    //  ISchemaProvider.ImportSchema
    // ──────────────────────────────────────────────

    /// <summary>
    /// Compiles the schema set, first keeping a single schema for the XML namespace. Two schemas
    /// that each import xml.xsd from a different location add two copies of it, and compiling
    /// fails with "The global attribute 'xml:lang' has already been declared" although the copies
    /// declare the same things. The QT3 Catalog schemas do exactly this.
    /// </summary>
    private void CompileSchemas() => CompileSchemas(_schemas, _patternMatchTimeout, _checkedPatterns, _checkedLiterals);

    /// <inheritdoc cref="CompileSchemas()"/>
    private void CompileSchemas(XmlSchemaSet set, TimeSpan? patternMatchTimeout, HashSet<string> checkedPatterns,
        HashSet<string> checkedLiterals)
    {
        // Keep the MOST COMPLETE copy, not the first one enumerated. .NET adds its own built-in
        // schema for the namespace when an import names it without a location, and that one
        // declares no xml:id. The set's enumeration order varies by runtime, so keeping "the
        // first" sometimes discarded a host's fuller copy: xml:id became undeclared and the
        // whole import failed (xslt BuiltinXmlNamespaceSchemaTests("id"), on some runtimes).
        var xmlNamespaceSchemas = set.Schemas("http://www.w3.org/XML/1998/namespace").Cast<XmlSchema>()
            .OrderByDescending(schema => schema.Items.Count)
            .ToList();
        foreach (var duplicate in xmlNamespaceSchemas.Skip(1))
            set.Remove(duplicate);
        // "." in a pattern is one character, not one UTF-16 unit (QT3 app-CatalogCheck Catalog002).
        SchemaPatternGuard.MatchWholeCharacters(set);
        if (patternMatchTimeout is not { } limit)
        {
            set.Compile();
            // A length facet of a string type counts characters, not UTF-16 units.
            SchemaPatternGuard.CompileWithCharacterLengths(set);
            return;
        }
        lock (_sync)
        {
            try
            {
                SchemaPatternGuard.CheckSchemaLiterals(set, limit, checkedPatterns, checkedLiterals);
            }
            catch (SchemaCompilationException ex)
            {
                // Leave nothing behind that a later compile would run without the check.
                RemoveUncompiled(set);
                throw new SchemaException("XQST0059", ex.Message, ex);
            }
            set.Compile();
            SchemaPatternGuard.CompileWithCharacterLengths(set);
            // Compiling rebuilds every type's patterns, the ones bounded before included.
            if (BoundForTest is { } bound)
                bound(set, limit);
            else
                SchemaPatternGuard.Bound(set, limit);
        }
    }

    /// <summary>For a test: what bounds the patterns of a set this provider compiles.</summary>
    internal Action<XmlSchemaSet, TimeSpan>? BoundForTest { get; set; }

    /// <summary>For a test: the <see cref="ImportCache"/> refuses every request as busy.</summary>
    internal bool SharedCacheBusyForTest { get; set; }

    private const string FnNamespace = "http://www.w3.org/2005/xpath-functions";

    /// <summary>Adapts a prefix lookup to System.Xml's resolver interface for ParseValue.</summary>
    private sealed class PrefixResolver(Func<string, string?>? resolve) : IXmlNamespaceResolver
    {
        public IDictionary<string, string> GetNamespacesInScope(XmlNamespaceScope scope) => new Dictionary<string, string>();
        public string? LookupNamespace(string prefix) =>
            prefix == "xml" ? "http://www.w3.org/XML/1998/namespace" : resolve?.Invoke(prefix);
        public string? LookupPrefix(string namespaceName) => null;
    }

    public bool HasSchemaType(string? namespaceUri, string localName) =>
        _schemas.GlobalTypes[new XmlQualifiedName(localName, namespaceUri ?? "")] is XmlSchemaType;

    /// <summary>
    /// The NamespaceId of a schema type's namespace, as type annotations carry it. Shared by the
    /// parser (element(*, T)) and the annotating parse, so the two compare equal.
    /// </summary>
    public static NamespaceId TypeNamespaceId(string namespaceUri) =>
        namespaceUri == "http://www.w3.org/2001/XMLSchema"
            ? NamespaceId.Xsd
            : new NamespaceId((uint)namespaceUri.GetHashCode(StringComparison.Ordinal));

    /// <summary>
    /// Adds the built-in schemas of the fn namespace: the schema for the XML representation of
    /// JSON (F&amp;O 3.1 §17.1), the type system of fn:json-to-xml's result, and the schema for
    /// fn:analyze-string's result (F&amp;O 3.1 C.1). False if a resource is missing from the build.
    /// </summary>
    internal bool TryAddBuiltInJsonSchema() => TryAddBuiltInFnSchemas();

    private static void AddFnSchemas(XmlSchemaSet set, Stream json, Stream analyzeString)
    {
        using (var reader = XmlReader.Create(json))
            set.Add(FnNamespace, reader);
        using (var reader = XmlReader.Create(analyzeString))
            set.Add(FnNamespace, reader);
    }

    /// <inheritdoc cref="TryAddBuiltInJsonSchema"/>
    internal bool TryAddBuiltInFnSchemas()
    {
        if (HasNamespace(FnNamespace))
            return true;
        if (_fixed)
            return false;
        // Under the lock, and checked again: two queries or transformations that share the
        // provider can both reach their first fn:analyze-string here, and each added the schemas.
        // A set that holds imported schemas of the provider's own is changed in place, which
        // another thread may be reading; a compiled stylesheet therefore adds them when it is
        // compiled (CompiledStylesheet.CompileAsync).
        lock (_sync)
        {
            if (HasNamespace(FnNamespace))
                return true;
            var assembly = typeof(XsdSchemaProvider).Assembly;
            using var json = assembly.GetManifestResourceStream("PhoenixmlDb.XQuery.schema-for-json.xsd");
            using var analyzeString = assembly.GetManifestResourceStream("PhoenixmlDb.XQuery.schema-for-analyze-string.xsd");
            if (json is null || analyzeString is null)
                return false;
            var shared = _sharedLoads;
            if (shared is not null || _schemas.Count == 0 || _holdsOnlyXmlNamespace)
            {
                // Made beside the set the provider has, which other queries may be reading and
                // which the provider keeps when this fails. A set with nothing but the built-in
                // schemas is made again from the same embedded text.
                var own = BuildOwnSet(shared ?? [], _patternMatchTimeout);
                AddFnSchemas(own.Set, json, analyzeString);
                CompileSchemas(own.Set, _patternMatchTimeout, own.Patterns, own.Literals);
                Publish(own.Set, null, limitChanged: false, null, own.Patterns, own.Literals);
            }
            else
            {
                AddFnSchemas(_schemas, json, analyzeString);
                CompileSchemas();
                // The set now holds more than the XML namespace: a later import must not take
                // a compiled set from the cache in place of it, which has no fn schemas.
                _holdsOnlyXmlNamespace = false;
            }
            RememberNamespaceId(FnNamespace);
            return true;
        }
    }

    /// <inheritdoc />
    public void ImportSchema(string targetNamespace, IReadOnlyList<string>? locationHints, Security.ResourcePolicy? policy)
        => ImportSchemaCore(targetNamespace, locationHints, policy);

    public void ImportSchema(string targetNamespace, IReadOnlyList<string>? locationHints = null)
        => ImportSchemaCore(targetNamespace, locationHints, null);

    /// <inheritdoc />
    public void ImportSchema(string targetNamespace, IReadOnlyList<string>? locationHints, Security.ResourcePolicy? policy,
        Uri? importingModule)
        => ImportSchemaCore(targetNamespace, locationHints, policy, importingModule);

    private void ImportSchemaCore(string targetNamespace, IReadOnlyList<string>? locationHints, Security.ResourcePolicy? policy,
        Uri? importingModule = null)
    {
        if (HasNamespace(targetNamespace))
        {
            // Loaded by an import under another policy: the namespace counts only where this
            // import's policy allows one of its locations, as a first load would; otherwise the
            // import fails as it does on a provider that does not hold the namespace.
            bool hostAdded, earned;
            lock (_sync)
            {
                hostAdded = !_importedUnder.TryGetValue(targetNamespace ?? "", out var holds);
                earned = holds?.Exists(h => ReferenceEquals(h.Policy, policy) && h.Earned > 0) == true;
            }
            if (hostAdded || earned)
                return;
            if (AllowsALocation(locationHints, policy, importingModule, out var refused))
            {
                if (HoldImport(targetNamespace, policy, unlessHostAdded: false))
                    EndImport(targetNamespace, policy, succeeded: true);
                return;
            }
            throw new SchemaException("XQST0059",
                refused is null
                    ? $"No schema location was given for namespace '{targetNamespace}'"
                    : $"Could not load a schema for namespace '{targetNamespace}'. Tried "
                      + string.Join("; ", refused));
        }

        // Why each hint failed. Without it the error below says "Cannot locate schema" for a
        // schema that was located perfectly well and then failed to COMPILE — which sends the
        // next reader looking for a missing file. Same failure mode as the type-name
        // diagnostics: a message naming a cause it never established.
        List<string>? attempts = null;
        if (locationHints is { Count: > 0 })
        {
            // The policy is held for the namespace BEFORE Load can make it visible in the set (see
            // HoldImport); the hold is earned if a hint loads, and released if none does.
            var held = HoldImport(targetNamespace, policy, unlessHostAdded: false);
            var loaded = false;
            try
            {
                foreach (var hint in locationHints)
                {
                    try
                    {
                        Load(targetNamespace, HintUri(hint), null, policy, hint, importingModule);
                        RememberNamespaceId(targetNamespace);
                        loaded = true;
                        return;
                    }
                    // A hint that cannot be read (missing, refused, unreachable, not XML) is one more
                    // failed attempt, reported as XQST0059 below — not a raw I/O exception.
                    catch (Exception ex) when (ex is SchemaException or UriFormatException or ArgumentException)
                    {
                        (attempts ??= []).Add(ex.Message);
                    }
                }
            }
            finally
            {
                if (held)
                    EndImport(targetNamespace, policy, loaded);
            }
        }

        // The fn namespace's schemas for fn:json-to-xml and fn:analyze-string output are built
        // in: F&O 3.1 expects the processor to recognize the namespace without a location (QT3
        // json-to-xml-017b etc.).
        if (attempts is null && targetNamespace == FnNamespace && TryAddBuiltInFnSchemas())
            return;

        throw new SchemaException("XQST0059",
            attempts is null
                ? $"No schema location was given for namespace '{targetNamespace}'"
                : $"Could not load a schema for namespace '{targetNamespace}'. Tried "
                  + string.Join("; ", attempts));
    }

    /// <summary>
    /// Adds a pending hold of <paramref name="policy"/> on the namespace for one import; the
    /// caller ends it with <see cref="EndImport"/>. INVARIANT: an import holds BEFORE its load can
    /// make the namespace visible in the set. HasNamespace reads the set without the lock, so a
    /// namespace that an import loaded must never be seen with no entry here, which would make it
    /// count as one the host added. With <paramref name="unlessHostAdded"/>, a namespace already in
    /// the set with no entry (one the host added) is left as it is, and false is returned.
    /// </summary>
    private bool HoldImport(string? targetNamespace, Security.ResourcePolicy? policy, bool unlessHostAdded)
    {
        lock (_sync)
        {
            var key = targetNamespace ?? "";
            if (!_importedUnder.TryGetValue(key, out var holds))
            {
                if (unlessHostAdded && HasNamespace(key))
                    return false;
                _importedUnder[key] = holds = [];
            }
            var hold = holds.Find(h => ReferenceEquals(h.Policy, policy));
            if (hold is null)
                holds.Add(hold = new ImportHold(policy));
            hold.Pending++;
            return true;
        }
    }

    /// <summary>
    /// Ends one pending hold: earned when the load succeeded (or the check passed), else dropped.
    /// A policy with no hold left, and a namespace with no policy left, are removed.
    /// </summary>
    private void EndImport(string? targetNamespace, Security.ResourcePolicy? policy, bool succeeded)
    {
        lock (_sync)
        {
            var key = targetNamespace ?? "";
            if (!_importedUnder.TryGetValue(key, out var holds)
                || holds.Find(h => ReferenceEquals(h.Policy, policy)) is not { } hold)
                return;
            hold.Pending--;
            if (succeeded)
                hold.Earned++;
            if (hold.Pending == 0 && hold.Earned == 0)
                holds.Remove(hold);
            if (holds.Count == 0)
                _importedUnder.Remove(key);
        }
    }

    /// <summary>
    /// Whether <paramref name="policy"/> gives the root document at one of the hints, as the first
    /// load of the schema would read it: the host's content first, else a location the policy
    /// allows. The document is not read further, and nothing is compiled. With no policy, any hint
    /// that is a location counts, as nothing restricts the load. The host is asked outside the lock.
    /// </summary>
    private static bool AllowsALocation(IReadOnlyList<string>? locationHints, Security.ResourcePolicy? policy,
        Uri? importingModule, out List<string>? refused)
    {
        refused = null;
        if (locationHints is not { Count: > 0 })
            return false;
        foreach (var hint in locationHints)
        {
            try
            {
                var uri = HintUri(hint);
                if (policy is null)
                    return true;
                var resolver = new Security.PolicyXmlResolver(policy, Security.ResourceAccessKind.ImportStylesheet,
                    new Security.ResourceCaller(null, importingModule));
                if (resolver.GetEntity(uri, null, typeof(Stream)) is Stream stream)
                {
                    stream.Dispose();
                    return true;
                }
                (refused ??= []).Add($"{hint}: not available");
            }
            catch (Security.ResourceAccessDeniedException ex)
            {
                (refused ??= []).Add($"{hint}: {ex.Message}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException
                                           or System.Net.Http.HttpRequestException or System.Net.WebException
                                           or TaskCanceledException
                                           or UriFormatException or NotSupportedException or ArgumentException)
            {
                (refused ??= []).Add($"{hint}: {ex.Message}");
            }
        }
        return false;
    }

    // ──────────────────────────────────────────────
    //  ISchemaProvider.IsSubtypeOf
    // ──────────────────────────────────────────────

    public bool IsSubtypeOf(XdmTypeName actualType, XdmTypeName requiredType)
    {
        if (actualType == requiredType)
            return true;

        if (requiredType == XdmTypeName.AnyType)
            return true;

        if (requiredType == XdmTypeName.AnySimpleType)
        {
            var schemaType = FindSchemaType(actualType);
            return schemaType is XmlSchemaSimpleType;
        }

        // xs:anyAtomicType has no System.Xml type of its own: every atomic simple type derives
        // from it. It matched nothing.
        if (requiredType == XdmTypeName.AnyAtomicType)
            return FindSchemaType(actualType) is XmlSchemaSimpleType { Datatype.Variety: XmlSchemaDatatypeVariety.Atomic };

        // xs:numeric is the union of xs:double, xs:float and xs:decimal (XPath 3.1 §2.5.5.3),
        // with no System.Xml type of its own either: element(*, xs:numeric) matched no element
        // of a numeric type (QT3 xs-numeric-021, -022).
        if (requiredType.Namespace == NamespaceId.Xsd && requiredType.LocalName == "numeric")
            return IsSubtypeOf(actualType, XdmTypeName.XsDouble)
                || IsSubtypeOf(actualType, XdmTypeName.XsFloat)
                || IsSubtypeOf(actualType, XdmTypeName.XsDecimal);

        // Walk the XSD derivation chain
        var actual = FindSchemaType(actualType);
        var required = FindSchemaType(requiredType);
        if (actual == null || required == null)
            return false;

        return DerivesFrom(actual, required, depth: 0);
    }

    /// <summary>
    /// XSD derivation, and membership of a union (XPath 3.1 §2.5.6.1): a type derives from a
    /// union of which it, or a type it derives from, is a member type, at any depth of unions
    /// in unions. Since XPath 3.0 an element or attribute whose annotation is a member type of
    /// U matches element(*, U); and an element of a union type is annotated with the member
    /// its value matched. So element(*, U), and schema-element(N) of a declaration of type U,
    /// matched no element of a union type at all.
    /// </summary>
    /// <summary>
    /// A pure union type (XPath 3.1 §2.5.2): a union with no facets of its own, none of whose
    /// members, at any depth, is a list type or a union with facets.
    /// </summary>
    private static bool IsPureUnion(XmlSchemaSimpleType type) =>
        type.Content is XmlSchemaSimpleTypeUnion { BaseMemberTypes: { } memberTypes }
        && memberTypes.All(m => m.Datatype?.Variety switch
        {
            XmlSchemaDatatypeVariety.Atomic => true,
            XmlSchemaDatatypeVariety.Union => IsPureUnion(m),
            _ => false,
        });

    private static bool DerivesFrom(XmlSchemaType actual, XmlSchemaType required, int depth)
    {
        for (var current = actual; current != null; current = current.BaseXmlSchemaType)
        {
            // Two anonymous types both have the empty name; only identity tells them apart.
            if (ReferenceEquals(current, required)
                || (!current.QualifiedName.IsEmpty && current.QualifiedName == required.QualifiedName))
                return true;
        }
        // Only a pure union: a member of a union of list types does not derive from it, so an
        // element of one list type matched element(*, U) for U the union of two (W3C match-197).
        if (depth < 16 && required is XmlSchemaSimpleType { Content: XmlSchemaSimpleTypeUnion union } requiredUnion
            && IsPureUnion(requiredUnion))
        {
            foreach (var member in union.BaseMemberTypes ?? [])
            {
                if (DerivesFrom(actual, member, depth + 1))
                    return true;
            }
        }
        return false;
    }

    // ──────────────────────────────────────────────
    //  ISchemaProvider.HasElementDeclaration / HasAttributeDeclaration
    // ──────────────────────────────────────────────

    public bool HasElementDeclaration(XdmQName name)
        => _schemas.GlobalElements.Contains(ToXmlQualifiedName(name));

    public bool HasAttributeDeclaration(XdmQName name)
        => _schemas.GlobalAttributes.Contains(ToXmlQualifiedName(name));

    public bool HasElementDeclaration(string namespaceUri, string localName)
        => _schemas.GlobalElements.Contains(new XmlQualifiedName(localName, namespaceUri ?? ""));

    public bool HasAttributeDeclaration(string namespaceUri, string localName)
        => _schemas.GlobalAttributes.Contains(new XmlQualifiedName(localName, namespaceUri ?? ""));

    // ──────────────────────────────────────────────
    //  ISchemaProvider.GetElementType / GetAttributeType
    // ──────────────────────────────────────────────

    public XdmTypeName? GetElementType(XdmQName name)
    {
        if (_schemas.GlobalElements[ToXmlQualifiedName(name)] is XmlSchemaElement elem
            && elem.ElementSchemaType != null)
            return ToXdmTypeName(elem.ElementSchemaType);
        return null;
    }

    public XdmTypeName? GetAttributeType(XdmQName name)
    {
        if (_schemas.GlobalAttributes[ToXmlQualifiedName(name)] is XmlSchemaAttribute attr
            && attr.AttributeSchemaType != null)
            return ToXdmTypeName(attr.AttributeSchemaType);
        return null;
    }

    public XdmTypeName? GetElementType(string namespaceUri, string localName)
    {
        if (_schemas.GlobalElements[new XmlQualifiedName(localName, namespaceUri ?? "")] is XmlSchemaElement elem
            && elem.ElementSchemaType != null)
            return ToXdmTypeName(elem.ElementSchemaType);
        return null;
    }

    public XdmTypeName? GetAttributeType(string namespaceUri, string localName)
    {
        if (_schemas.GlobalAttributes[new XmlQualifiedName(localName, namespaceUri ?? "")] is XmlSchemaAttribute attr
            && attr.AttributeSchemaType != null)
            return ToXdmTypeName(attr.AttributeSchemaType);
        return null;
    }

    // ──────────────────────────────────────────────
    //  ISchemaProvider.MatchesSchemaElement / MatchesSchemaAttribute
    // ──────────────────────────────────────────────

    public bool MatchesSchemaElement(XdmElement element, XdmQName declarationName)
    {
        ArgumentNullException.ThrowIfNull(element);

        if (_schemas.GlobalElements[ToXmlQualifiedName(declarationName)] is not XmlSchemaElement decl)
            return false;

        // Check direct name match
        if (element.LocalName == declarationName.LocalName
            && element.Namespace == declarationName.Namespace)
        {
            if (decl.ElementSchemaType != null)
            {
                var declaredType = ToXdmTypeName(decl.ElementSchemaType);
                return IsSubtypeOf(element.TypeAnnotation, declaredType);
            }
            return true;
        }

        // Check substitution group members
        return IsInSubstitutionGroup(element, decl);
    }

    public bool MatchesSchemaElement(string elementNamespaceUri, string elementLocalName, XdmTypeName typeAnnotation,
        string declarationNamespaceUri, string declarationLocalName)
    {
        var declarationName = new XmlQualifiedName(declarationLocalName, declarationNamespaceUri ?? "");
        if (_schemas.GlobalElements[declarationName] is not XmlSchemaElement declaration)
            return false;
        var actualName = new XmlQualifiedName(elementLocalName, elementNamespaceUri ?? "");
        if (actualName != declarationName && !SubstitutesFor(actualName, declarationName))
            return false;
        // An untyped element was not validated against the declaration, and does not match it,
        // even where the declared type is xs:anyType, from which xs:untyped derives (spec bug
        // 10065; W3C XSLT validation-1001 with input-type-annotations="strip").
        if (typeAnnotation == Xdm.XdmTypeName.Untyped)
            return false;
        return AnnotationDerivesFrom(typeAnnotation, declaration.ElementSchemaType);
    }

    public bool MatchesSchemaAttribute(string attributeNamespaceUri, string attributeLocalName, XdmTypeName typeAnnotation,
        string declarationNamespaceUri, string declarationLocalName)
    {
        var declarationName = new XmlQualifiedName(declarationLocalName, declarationNamespaceUri ?? "");
        if (_schemas.GlobalAttributes[declarationName] is not XmlSchemaAttribute declaration)
            return false;
        if (new XmlQualifiedName(attributeLocalName, attributeNamespaceUri ?? "") != declarationName)
            return false;
        // As for an element: an attribute that was not validated does not match the declaration.
        if (typeAnnotation == Xdm.XdmTypeName.UntypedAtomic)
            return false;
        return AnnotationDerivesFrom(typeAnnotation, declaration.AttributeSchemaType);
    }

    /// <summary>
    /// Whether a node's type annotation is the declared type or derived from it. An anonymous
    /// declared type is compared under the name <see cref="AnnotationName"/> gives it, which is
    /// what a validated node of that type carries.
    /// </summary>
    private bool AnnotationDerivesFrom(XdmTypeName typeAnnotation, XmlSchemaType? declaredType)
    {
        if (declaredType is null)
            return true;
        return IsSubtypeOf(typeAnnotation, AnnotationName(declaredType));
    }

    /// <summary>
    /// Whether the element declared as <paramref name="member"/> is in the substitution group
    /// headed by <paramref name="head"/>, directly or through other members (XSD 3.3.6).
    /// </summary>
    private bool SubstitutesFor(XmlQualifiedName member, XmlQualifiedName head)
    {
        // An abstract element stands for no other: it is never in a substitution group as an
        // element of the instance (QT3 substitution-020/021). Through it, its members are.
        if (_schemas.GlobalElements[member] is XmlSchemaElement { IsAbstract: true })
            return false;
        // Every head, at every depth: an element of XSD 1.1 can be in several groups.
        var seen = new HashSet<XmlQualifiedName> { member };
        var pending = new Queue<XmlQualifiedName>();
        pending.Enqueue(member);
        while (pending.Count > 0 && seen.Count < 1024)
        {
            if (_schemas.GlobalElements[pending.Dequeue()] is not XmlSchemaElement declaration)
                continue;
            foreach (var next in SubstitutionHeads(declaration))
            {
                if (next == head)
                    return true;
                if (seen.Add(next))
                    pending.Enqueue(next);
            }
        }
        return false;
    }

    /// <summary>
    /// The heads of the substitution groups a declaration is in. XSD 1.1 allows several; the
    /// schema reader keeps the first in <c>substitutionGroup</c>, which is what an XSD 1.0
    /// processor reads, and lists them all in an attribute of its own (PhoenixmlDb.Core's
    /// Xsd11Compatibility). Only the first was known, so an element in two groups was a member
    /// of one (QT3 substitution-022/023).
    /// </summary>
    private static IEnumerable<XmlQualifiedName> SubstitutionHeads(XmlSchemaElement declaration)
    {
        if (declaration.UnhandledAttributes is { } attributes)
        {
            foreach (var attribute in attributes)
            {
                if (attribute is not { LocalName: "substitutionGroups", NamespaceURI: "urn:phoenixmldb:xsd11-compatibility" })
                    continue;
                foreach (var expanded in attribute.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var close = expanded.IndexOf('}', StringComparison.Ordinal);
                    if (expanded.StartsWith('{') && close > 0)
                        yield return new XmlQualifiedName(expanded[(close + 1)..], expanded[1..close]);
                }
                yield break;
            }
        }
        if (!declaration.SubstitutionGroup.IsEmpty)
            yield return declaration.SubstitutionGroup;
    }

    /// <inheritdoc />
    public bool IsNillableElementDeclaration(string? namespaceUri, string localName)
        => _schemas.GlobalElements[new XmlQualifiedName(localName, namespaceUri ?? "")] is not XmlSchemaElement declaration
           || declaration.IsNillable;

    public bool MatchesSchemaAttribute(XdmAttribute attribute, XdmQName declarationName)
    {
        ArgumentNullException.ThrowIfNull(attribute);

        if (_schemas.GlobalAttributes[ToXmlQualifiedName(declarationName)] is not XmlSchemaAttribute decl)
            return false;

        if (attribute.LocalName != declarationName.LocalName
            || attribute.Namespace != declarationName.Namespace)
            return false;

        if (decl.AttributeSchemaType != null)
        {
            var declaredType = ToXdmTypeName(decl.AttributeSchemaType);
            return IsSubtypeOf(attribute.TypeAnnotation, declaredType);
        }
        return true;
    }

    // ──────────────────────────────────────────────
    //  ISchemaProvider.Validate
    // ──────────────────────────────────────────────

    public void ValidateXml(string xmlContent, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null)
    {
        if (typeLocalName is null)
            ValidateXmlCore(xmlContent, mode, ConformanceLevel.Document, null);
        else
            ValidateAgainstType(xmlContent, typeNamespaceUri, typeLocalName, ConformanceLevel.Document, null);
    }

    public void ValidateXmlFragment(string xmlFragment, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null,
        IReadOnlyDictionary<string, string>? inScopeNamespaces = null)
    {
        if (typeLocalName is null)
            ValidateXmlCore(xmlFragment, mode, ConformanceLevel.Fragment, inScopeNamespaces, ofElements: true);
        else
            ValidateAgainstType(xmlFragment, typeNamespaceUri, typeLocalName, ConformanceLevel.Fragment, inScopeNamespaces, ofElements: true);
    }

    /// <summary>The type of that name: one the schemas define, or a built-in type; null when there is none.</summary>
    private XmlSchemaType? FindType(string? namespaceUri, string localName)
    {
        var name = new XmlQualifiedName(localName, namespaceUri ?? "");
        if (_schemas.GlobalTypes[name] is XmlSchemaType defined)
            return defined;
        if (name.Namespace != XmlSchema.Namespace)
            return null;
        return (XmlSchemaType?)XmlSchemaType.GetBuiltInSimpleType(name) ?? XmlSchemaType.GetBuiltInComplexType(name);
    }

    /// <summary>
    /// Validates the one element of <paramref name="xml"/> against a type, whatever the schema
    /// declares for an element of its name: <c>validate type T { … }</c> in XQuery, and the
    /// <c>type</c> attribute in XSLT. The type was not used at all here: the content was
    /// validated by its declaration, and with no declaration any content passed.
    /// </summary>
    private void ValidateAgainstType(string xml, string? typeNamespaceUri, string typeLocalName,
        ConformanceLevel conformance, IReadOnlyDictionary<string, string>? inScopeNamespaces, bool ofElements = false)
    {
        ArgumentNullException.ThrowIfNull(xml);
        var type = FindType(typeNamespaceUri, typeLocalName)
            ?? throw new SchemaValidationException("XQDY0027",
                $"Validation failed: the type '{{{typeNamespaceUri}}}{typeLocalName}' is not a type of the schemas in scope.");

        var nameTable = new NameTable();
        var namespaces = new XmlNamespaceManager(nameTable);
        if (inScopeNamespaces is not null)
        {
            foreach (var (prefix, uri) in inScopeNamespaces)
            {
                if (!string.IsNullOrEmpty(prefix) && prefix is not ("xmlns" or "xml"))
                    namespaces.AddNamespace(prefix, uri);
            }
        }
        var settings = new XmlReaderSettings
        {
            ConformanceLevel = conformance,
            IgnoreWhitespace = false,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };
        var errors = new List<string>();
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings,
                new XmlParserContext(nameTable, namespaces, null, XmlSpace.None));
            var validator = new XmlSchemaValidator(nameTable, _schemas, (IXmlNamespaceResolver)reader, XmlSchemaValidationFlags.None)
            {
                XmlResolver = null,
            };
            validator.ValidationEventHandler += (_, e) =>
            {
                if (e.Severity == XmlSeverityType.Error && !IsDateSystemXmlCannotRead(e.Message) && !IsDeclaredEntity(e.Message))
                    errors.Add(SchemaPatternGuard.RestoreLengthMessage(e.Message, reader, e.Exception));
            };
            validator.Initialize(type);
            var elements = 0;
            var depth = 0;
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        // Each element of a fragment is validated against the type on its own
                        // (xsl:copy-of select="a, b" type="T").
                        if (depth == 0 && ++elements > 1)
                        {
                            validator.EndValidation();
                            validator.Initialize(type);
                        }
                        var empty = reader.IsEmptyElement;
                        validator.ValidateElement(reader.LocalName, reader.NamespaceURI, null,
                            reader.GetAttribute("type", XmlSchema.InstanceNamespace),
                            reader.GetAttribute("nil", XmlSchema.InstanceNamespace), null, null);
                        if (reader.MoveToFirstAttribute())
                        {
                            do
                            {
                                if (reader.NamespaceURI is "http://www.w3.org/2000/xmlns/" or XmlSchema.InstanceNamespace)
                                    continue;
                                validator.ValidateAttribute(reader.LocalName, reader.NamespaceURI, reader.Value, null);
                            }
                            while (reader.MoveToNextAttribute());
                            reader.MoveToElement();
                        }
                        validator.ValidateEndOfAttributes(null);
                        if (empty)
                            validator.ValidateEndElement(null);
                        else
                            depth++;
                        break;
                    case XmlNodeType.EndElement:
                        validator.ValidateEndElement(null);
                        depth--;
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA when depth > 0:
                        validator.ValidateText(reader.Value);
                        break;
                    case XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace when depth > 0:
                        validator.ValidateWhitespace(reader.Value);
                        break;
                }
            }
            if (elements > 0)
                validator.EndValidation();
            else
                errors.Add("There is no element to validate against the type.");
        }
        catch (Exception ex) when (ex is XmlException or XmlSchemaValidationException)
        {
            throw new SchemaValidationException("XQDY0027", $"Validation failed: {ex.Message}", ex);
        }
        if (ofElements)
            errors.RemoveAll(IsIdConstraintError);
        if (errors.Count > 0)
            throw new SchemaValidationException("XQDY0027", $"Validation failed: {string.Join("; ", errors)}");
    }

    private void ValidateXmlCore(string xml, ValidationMode mode, ConformanceLevel conformance,
        IReadOnlyDictionary<string, string>? inScopeNamespaces, bool ofElements = false)
    {
        ArgumentNullException.ThrowIfNull(xml);
        var errors = new List<string>();
        var settings = new XmlReaderSettings
        {
            ValidationType = ValidationType.Schema,
            Schemas = _schemas,
            IgnoreWhitespace = false,
            IgnoreComments = false,
            IgnoreProcessingInstructions = false,
            ConformanceLevel = conformance,
            // Nothing the instance names is fetched: not a schema it points to with
            // xsi:schemaLocation, whatever the runtime's default resolver is.
            XmlResolver = null,
        };
        settings.ValidationEventHandler += (sender, e) =>
        {
            // A length facet is checked as a pattern; the message says which facet it was.
            if (e.Severity == XmlSeverityType.Error && !IsDateSystemXmlCannotRead(e.Message) && !IsDeclaredEntity(e.Message))
                errors.Add(SchemaPatternGuard.RestoreLengthMessage(e.Message, sender as XmlReader, e.Exception));
        };
        if (mode == ValidationMode.Lax)
            settings.ValidationFlags |= XmlSchemaValidationFlags.ProcessSchemaLocation;

        // Pre-declare any prefix→URI bindings the fragment relies on but doesn't itself
        // include (e.g. when an XSLT stylesheet declares xmlns:n on the root and the
        // synthesized element doesn't repeat it). XmlParserContext lets the reader
        // resolve those prefixes without us having to wrap the fragment in extra markup.
        XmlParserContext? parserContext = null;
        if (inScopeNamespaces is { Count: > 0 })
        {
            var nameTable = new NameTable();
            var nsManager = new XmlNamespaceManager(nameTable);
            foreach (var (prefix, uri) in inScopeNamespaces)
            {
                if (string.IsNullOrEmpty(prefix) || prefix == "xmlns") continue;
                nsManager.AddNamespace(prefix, uri);
            }
            parserContext = new XmlParserContext(nameTable, nsManager, null, XmlSpace.None);
        }

        try
        {
            using var reader = parserContext is null
                ? XmlReader.Create(new StringReader(xml), settings)
                : XmlReader.Create(new StringReader(xml), settings, parserContext);
            while (reader.Read()) { }
        }
        catch (XmlException ex)
        {
            throw new SchemaValidationException("XQDY0027",
                $"Validation failed: {ex.Message}", ex);
        }

        // Lax validation skips what has no declaration (XQuery 3.1 §3.21.2), but a node it does
        // assess, by declaration or xsi:type, must still be valid. System.Xml reports an
        // undeclared element or attribute in a namespace it has a schema for as an error, with
        // no code to tell it apart, so that one message is recognised by its wording.
        if (mode == ValidationMode.Lax)
            errors.RemoveAll(IsUndeclaredComponentError);
        if (ofElements)
            errors.RemoveAll(IsIdConstraintError);
        if (errors.Count > 0)
        {
            throw new SchemaValidationException("XQDY0027",
                $"Validation failed: {string.Join("; ", errors)}");
        }
    }

    /// <summary>
    /// Whether the error is System.Xml refusing a date that XML Schema allows: one with a
    /// negative year, or a year of more than four digits (XSD 1.0 Part 2 §3.2.9.1). System.Xml
    /// reads dates into a DateTime, which has neither, and calls
    /// <c>-0055-10-10</c> an invalid xs:date. Such a value is valid, and the error is not one.
    /// </summary>
    [ThreadStatic] private static IReadOnlyCollection<string>? t_declaredEntities;

    /// <summary>
    /// Validates as if the document type declaration of the document declared the entities
    /// <paramref name="names"/>, until the scope is disposed. A value of type xs:ENTITY must name
    /// an entity the document declares, and the validating parse reads no document type
    /// declaration (DTDs are prohibited there), so every such value was "Reference to an
    /// undeclared entity". A caller that read the document with its DTD passes the names of the
    /// entities the DTD declares.
    /// </summary>
    /// <param name="names">The names of the entities the document declares.</param>
    /// <returns>The scope; dispose it to end it.</returns>
    public static IDisposable DeclaringEntities(IReadOnlyCollection<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var saved = t_declaredEntities;
        t_declaredEntities = names;
        return new EntityScope(saved);
    }

    private sealed class EntityScope(IReadOnlyCollection<string>? saved) : IDisposable
    {
        public void Dispose() => t_declaredEntities = saved;
    }

    private static bool IsDeclaredEntity(string message)
    {
        if (t_declaredEntities is not { Count: > 0 } names)
            return false;
        var match = UndeclaredEntity().Match(message);
        return match.Success && names.Contains(match.Groups["name"].Value);
    }

    [GeneratedRegex(@"Reference to an undeclared entity, '(?<name>[^']*)'", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex UndeclaredEntity();

    private static bool IsDateSystemXmlCannotRead(string message)
    {
        var match = DateRefusal().Match(message);
        if (!match.Success)
            return false;
        var value = match.Groups["value"].Value.Trim();
        var year = ExtendedYear().Match(value);
        if (!year.Success)
            return false;
        // Year 0000 is not a year of XSD 1.0, and a year System.Xml can read was refused for
        // another reason.
        var digits = year.Groups["digits"].Value;
        if (digits.TrimStart('0').Length == 0 || (year.Groups["sign"].Length == 0 && digits.Length == 4))
            return false;
        var rest = value[year.Length..];
        return match.Groups["type"].Value switch
        {
            "gYear" => Timezone().IsMatch(rest),
            "gYearMonth" => GYearMonthRest().IsMatch(rest),
            "date" => DateRest().Match(rest) is { Success: true } date && DayExists(date),
            "dateTime" => DateTimeRest().Match(rest) is { Success: true } dateTime && DayExists(dateTime),
            _ => false,
        };

        static bool DayExists(Match rest)
        {
            var month = int.Parse(rest.Groups["month"].Value, System.Globalization.CultureInfo.InvariantCulture);
            var day = int.Parse(rest.Groups["day"].Value, System.Globalization.CultureInfo.InvariantCulture);
            // A leap year is not worked out for a year outside DateTime's range: 29 February is taken.
            return day >= 1 && day <= (month == 2 ? 29 : month is 4 or 6 or 9 or 11 ? 30 : 31);
        }
    }

    [GeneratedRegex(@"The value '(?<value>[^']*)' is invalid according to its datatype 'http://www\.w3\.org/2001/XMLSchema:(?<type>date|dateTime|gYear|gYearMonth)'", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DateRefusal();

    [GeneratedRegex(@"\A(?<sign>-?)(?<digits>\d{4,})", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ExtendedYear();

    [GeneratedRegex(@"\A(Z|[+-](0\d|1[0-3]):[0-5]\d|[+-]14:00)?\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Timezone();

    [GeneratedRegex(@"\A-(0[1-9]|1[0-2])(Z|[+-](0\d|1[0-3]):[0-5]\d|[+-]14:00)?\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex GYearMonthRest();

    [GeneratedRegex(@"\A-(?<month>0[1-9]|1[0-2])-(?<day>\d\d)(Z|[+-](0\d|1[0-3]):[0-5]\d|[+-]14:00)?\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DateRest();

    [GeneratedRegex(@"\A-(?<month>0[1-9]|1[0-2])-(?<day>\d\d)T([01]\d|2[0-3]):[0-5]\d:[0-5]\d(\.\d+)?(Z|[+-](0\d|1[0-3]):[0-5]\d|[+-]14:00)?\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DateTimeRest();

    /// <summary>
    /// Whether the error is one of the constraints on a document as a whole, on ID and IDREF.
    /// They are not applied when an element is validated: the same ID twice, or an IDREF to no
    /// ID, in the subtree does not make the element invalid (XQuery 3.1 §3.21.2, XSLT 3.0
    /// §25.4.1). System.Xml applies them always and gives no code to know them by.
    /// </summary>
    private static bool IsIdConstraintError(string message) =>
        message.Contains("is already used as an ID", StringComparison.Ordinal)
        || message.Contains("Reference to undeclared ID", StringComparison.Ordinal);

    private static bool IsUndeclaredComponentError(string message) =>
        message.EndsWith(" is not declared.", StringComparison.Ordinal);

    private const string InjectedXsiPrefix = "phx-xsi-of-type-validation";
    private const string InjectedTypePrefix = "phx-ns-of-type-validation";
    private const string InjectedRootPrefix = "phx-root-of-type-validation";
    private const string InjectedRootNamespace = "urn:phoenixmldb:type-validation-root";

    /// <summary>The name of the element that <see cref="WithTypeOfRoot"/> renamed.</summary>
    private sealed record RootName(string NamespaceUri, string LocalName, string Prefix);

    /// <summary>
    /// <paramref name="xml"/> with <c>xsi:type</c> for the given type on its outermost element,
    /// under prefixes of ours; null when that element has an <c>xsi:type</c> of its own, or
    /// cannot be found.
    /// </summary>
    private static (string Xml, RootName Root)? WithTypeOfRoot(string xml, string? typeNamespaceUri, string typeLocalName)
    {
        int line, column;
        RootName root;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml),
                new XmlReaderSettings { ConformanceLevel = ConformanceLevel.Fragment, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            while (reader.NodeType != XmlNodeType.Element)
            {
                if (!reader.Read())
                    return null;
            }
            if (reader.GetAttribute("type", XmlSchema.InstanceNamespace) is not null)
                return null;
            var info = (IXmlLineInfo)reader;
            (line, column) = (info.LineNumber, info.LinePosition);
            root = new RootName(reader.NamespaceURI, reader.LocalName, reader.Prefix);
        }
        catch (XmlException)
        {
            return null;
        }

        // The position is that of the name, after "<". The attribute goes after the name.
        var index = 0;
        for (var current = 1; current < line; current++)
        {
            index = xml.IndexOf('\n', index) + 1;
            if (index == 0)
                return null;
        }
        index += column - 1;
        var nameStart = index;
        while (index < xml.Length && !char.IsWhiteSpace(xml[index]) && xml[index] is not ('>' or '/'))
            index++;
        var qname = xml[nameStart..index];
        var ns = string.IsNullOrEmpty(typeNamespaceUri)
            ? ""
            : $" xmlns:{InjectedTypePrefix}=\"{System.Security.SecurityElement.Escape(typeNamespaceUri)}\"";
        var name = string.IsNullOrEmpty(typeNamespaceUri) ? typeLocalName : $"{InjectedTypePrefix}:{typeLocalName}";

        // The element is renamed for the parse, to a name no schema declares: an element of a
        // declared name is assessed by its declaration, and an xsi:type that is not derived from
        // the declaration's type is an error there, so <e t:type="xs:string"> of a declared e
        // stayed untyped. Validation by type does not use the element's declaration (XSLT 3.0
        // §25.4.3). WithoutInjectedType gives it its name back.
        var end = xml.AsSpan().TrimEnd();
        var endTag = end.EndsWith(">") ? end.LastIndexOf("</") : -1;
        var closes = endTag >= 0
            && end[(endTag + 2)..^1].Trim().SequenceEqual(qname);
        var renamed = $"{InjectedRootPrefix}:r xmlns:{InjectedRootPrefix}=\"{InjectedRootNamespace}\"";
        var head = string.Concat(xml.AsSpan(0, nameStart), renamed,
            $" xmlns:{InjectedXsiPrefix}=\"{XmlSchema.InstanceNamespace}\"{ns} {InjectedXsiPrefix}:type=\"{name}\"");
        var rest = closes
            ? string.Concat(xml.AsSpan(index, endTag - index), $"</{InjectedRootPrefix}:r>", xml.AsSpan(end.Length))
            : xml[index..];
        return (head + rest, root);
    }

    /// <summary>
    /// The nodes of an annotated tree without the whitespace text children of elements whose
    /// type has element-only content: a validated element of such a type has no text children
    /// (XDM 3.1 §6.2.3, the children of an element with element-only content). They were kept,
    /// so position() counted them and xsl:strip-space, which cannot change a validated tree,
    /// could not take them away.
    /// </summary>
    private IReadOnlyList<XdmNode> WithoutWhitespaceInElementOnlyContent(IReadOnlyList<XdmNode> nodes)
    {
        HashSet<NodeId>? dropped = null;
        Dictionary<NodeId, XdmText>? texts = null;
        foreach (var node in nodes)
        {
            if (node is XdmText text && string.IsNullOrWhiteSpace(text.Value))
                (texts ??= [])[text.Id] = text;
        }
        if (texts is null)
            return nodes;
        var rebuilt = new Dictionary<NodeId, XdmElement>();
        foreach (var node in nodes)
        {
            if (node is not XdmElement element || !HasElementOnlyContent(element.TypeAnnotation))
                continue;
            var kept = new List<NodeId>(element.Children.Count);
            foreach (var child in element.Children)
            {
                if (texts.ContainsKey(child))
                    (dropped ??= []).Add(child);
                else
                    kept.Add(child);
            }
            if (kept.Count == element.Children.Count)
                continue;
            rebuilt[element.Id] = new XdmElement
            {
                Id = element.Id,
                Document = element.Document,
                Namespace = element.Namespace,
                LocalName = element.LocalName,
                Prefix = element.Prefix,
                Attributes = element.Attributes,
                Children = kept.ToArray(),
                NamespaceDeclarations = element.NamespaceDeclarations,
                TypeAnnotation = element.TypeAnnotation,
                IsIdContent = element.IsIdContent,
                Parent = element.Parent,
                TreeOrdinal = element.TreeOrdinal,
                SourceLine = element.SourceLine,
                SourceColumn = element.SourceColumn,
                BaseUri = element.BaseUri,
                CopySourceBaseUri = element.CopySourceBaseUri,
                StringValueResolver = element.StringValueResolver,
                _stringValue = element._stringValue,
            };
        }
        if (dropped is null)
            return nodes;
        var result = new List<XdmNode>(nodes.Count);
        foreach (var node in nodes)
        {
            if (dropped.Contains(node.Id))
                continue;
            result.Add(node is XdmElement && rebuilt.TryGetValue(node.Id, out var replacement) ? replacement : node);
        }
        RecomputeStringValues(result, rebuilt.Keys);
        return result;
    }

    /// <summary>
    /// Gives each element that lost whitespace children, and each of its ancestors, the string
    /// value of the children it has now. The parser computes every string value up front, so
    /// they still held the dropped text: string() of a validated element with element-only
    /// content had its whitespace in it (QT3 fn-string-22, fn-string-length-22,
    /// fn-normalize-space-23).
    /// </summary>
    private static void RecomputeStringValues(List<XdmNode> nodes, IEnumerable<NodeId> changed)
    {
        var byId = new Dictionary<NodeId, XdmNode>(nodes.Count);
        foreach (var node in nodes)
            byId[node.Id] = node;
        var stale = new HashSet<NodeId>();
        foreach (var id in changed)
        {
            NodeId? at = id;
            while (at is { } current && stale.Add(current) && byId.TryGetValue(current, out var node))
                at = node.Parent;
        }

        var computed = new Dictionary<NodeId, string>();
        string ValueOf(NodeId id)
        {
            if (computed.TryGetValue(id, out var known))
                return known;
            if (!byId.TryGetValue(id, out var node))
                return "";
            if (node is XdmText text)
                return text.Value;
            if (node is not (XdmElement or XdmDocument))
                return "";
            if (!stale.Contains(id))
                return node.StringValue;
            var children = node is XdmElement e ? e.Children : ((XdmDocument)node).Children;
            var sb = new System.Text.StringBuilder();
            foreach (var child in children)
            {
                if (byId.TryGetValue(child, out var c) && c is XdmText or XdmElement)
                    sb.Append(ValueOf(child));
            }
            var value = sb.ToString();
            computed[id] = value;
            if (node is XdmElement element)
                element._stringValue = value;
            else
                ((XdmDocument)node)._stringValue = value;
            return value;
        }

        foreach (var id in stale)
            ValueOf(id);
    }

    private bool HasElementOnlyContent(XdmTypeName annotation)
        => annotation != XdmTypeName.Untyped && annotation != XdmTypeName.AnyType
            && FindSchemaType(annotation) is XmlSchemaComplexType { ContentType: XmlSchemaContentType.ElementOnly or XmlSchemaContentType.Empty };

    /// <summary>The nodes of a parse of <see cref="WithTypeOfRoot"/>, as they would be without what it added.</summary>
    private static List<XdmNode> WithoutInjectedType(IReadOnlyList<XdmNode> nodes, RootName root, INodeBuilder builder)
    {
        var injected = nodes.OfType<XdmAttribute>().FirstOrDefault(a => a.Prefix == InjectedXsiPrefix && a.LocalName == "type");
        var cleaned = new List<XdmNode>(nodes.Count);
        foreach (var node in nodes)
        {
            if (ReferenceEquals(node, injected))
                continue;
            if (injected is not null && node is XdmElement element && element.Id == injected.Parent)
            {
                cleaned.Add(new XdmElement
                {
                    Id = element.Id,
                    Document = element.Document,
                    // Its own name again: the parse saw it under a name of ours (WithTypeOfRoot).
                    Namespace = root.NamespaceUri.Length == 0 ? NamespaceId.None : builder.InternNamespace(root.NamespaceUri),
                    LocalName = root.LocalName,
                    Prefix = root.Prefix.Length == 0 ? null : root.Prefix,
                    Attributes = element.Attributes.Where(id => id != injected.Id).ToArray(),
                    Children = element.Children,
                    NamespaceDeclarations = element.NamespaceDeclarations
                        .Where(binding => binding.Prefix is not (InjectedXsiPrefix or InjectedTypePrefix or InjectedRootPrefix)).ToArray(),
                    TypeAnnotation = element.TypeAnnotation,
                    IsIdContent = element.IsIdContent,
                    Parent = element.Parent,
                    TreeOrdinal = element.TreeOrdinal,
                    SourceLine = element.SourceLine,
                    SourceColumn = element.SourceColumn,
                    BaseUri = element.BaseUri,
                    CopySourceBaseUri = element.CopySourceBaseUri,
                    StringValueResolver = element.StringValueResolver,
                    _stringValue = element._stringValue,
                });
                continue;
            }
            cleaned.Add(node);
        }
        return cleaned;
    }

    private const string XsiNamespaceUri = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>
    /// Validates <paramref name="xmlContent"/> against the loaded schemas and returns a
    /// freshly built XDM tree whose elements/attributes carry <c>TypeAnnotation</c>
    /// values from <c>SchemaInfo.SchemaType</c>. Throws <see cref="SchemaValidationException"/>
    /// (XQDY0027) on validation failure.
    /// </summary>
    public Xdm.Nodes.XdmNode? ValidateAndAnnotate(string xmlContent, INodeBuilder builder, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null)
        => ValidateAndAnnotate(xmlContent, builder, mode, typeNamespaceUri, typeLocalName, documentUri: null);

    /// <summary>
    /// <see cref="ValidateAndAnnotate(string, INodeBuilder, ValidationMode, string?, string?)"/>
    /// for a document loaded from <paramref name="documentUri"/>: the annotated tree keeps it as
    /// its document and base URI, as an unvalidated load of the same file does.
    /// </summary>
    public Xdm.Nodes.XdmNode? ValidateAndAnnotate(string xmlContent, INodeBuilder builder, ValidationMode mode,
        string? typeNamespaceUri, string? typeLocalName, string? documentUri)
        => ValidateAndAnnotate(xmlContent, builder, mode, typeNamespaceUri, typeLocalName, documentUri, ofElement: false);

    /// <inheritdoc />
    public Xdm.Nodes.XdmNode? ValidateElementAndAnnotate(string xmlContent, INodeBuilder builder, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null)
        => ValidateAndAnnotate(xmlContent, builder, mode, typeNamespaceUri, typeLocalName, documentUri: null, ofElement: true);

    private XdmNode? ValidateAndAnnotate(string xmlContent, INodeBuilder builder, ValidationMode mode,
        string? typeNamespaceUri, string? typeLocalName, string? documentUri, bool ofElement)
    {
        ArgumentNullException.ThrowIfNull(xmlContent);
        ArgumentNullException.ThrowIfNull(builder);

        // Phase 1: surface validation errors via the existing throw-on-error path.
        // XmlDocumentParser's schema overload swallows ValidationEventHandler events
        // (a parse-time tree builder shouldn't take a policy stance on schema errors),
        // so we MUST validate up front to preserve the spec contract that strict/type
        // validation raises XQDY0027 on a non-conforming document.
        if (typeLocalName is null)
            ValidateXmlCore(xmlContent, mode, ConformanceLevel.Document, null, ofElement);
        else
            ValidateAgainstType(xmlContent, typeNamespaceUri, typeLocalName, ConformanceLevel.Document, null, ofElement);

        // Phase 2: re-parse through the schema-aware builder so SchemaInfo.SchemaType
        // is captured into XdmElement.TypeAnnotation / XdmAttribute.TypeAnnotation.
        // Each validated tree needs its own document id: with the fixed id 0 every annotated
        // document in a store was the same document to a lookup by id, so `/` from one resolved
        // to whichever was registered last (QT3's harness validates many into one store).
        var docId = builder.AllocateDocumentId();
        var startNodeId = builder.AllocateId();
        var parser = new Xdm.Parsing.XmlDocumentParser(
            docId, startNodeId, builder.InternNamespace, preserveWhitespace: true);
        // Name every type annotation here, not from the store. The store's namespace ids are its
        // own, but element(*, T) and IsSubtypeOf identify a type's namespace by TypeNamespaceId,
        // so an annotation the store named never equalled the type a query named. An anonymous
        // type has no name at all and gets one of ours.
        var recipes = Execution.TypeCastHelper.TypedValueRecipes.GetOrCreateValue(builder);
        var varieties = Execution.TypeCastHelper.ContentVarieties.GetOrCreateValue(builder);
        parser.SchemaTypeAnnotator = type =>
        {
            if (type.QualifiedName.Namespace == XmlSchema.Namespace && !type.QualifiedName.IsEmpty)
                return null;
            var name = AnnotationName(type);
            if (!recipes.ContainsKey(name) && TypedValueRecipe(type) is { } recipe)
                recipes[name] = recipe;
            varieties.TryAdd(name, type is XmlSchemaComplexType complex
                ? complex.ContentType switch
                {
                    XmlSchemaContentType.TextOnly => Execution.TypeCastHelper.ContentVariety.Simple,
                    XmlSchemaContentType.ElementOnly => Execution.TypeCastHelper.ContentVariety.ElementOnly,
                    XmlSchemaContentType.Empty => Execution.TypeCastHelper.ContentVariety.Empty,
                    _ => Execution.TypeCastHelper.ContentVariety.Mixed,
                }
                : Execution.TypeCastHelper.ContentVariety.Simple);
            return name;
        };

        Xdm.Parsing.ParseResult result;
        var typeWasInjected = false;
        RootName? injectedRoot = null;
        try
        {
            // Validated against a type: the parse that annotates is told the type of the
            // element with an xsi:type attribute of ours, which is taken out again below. The
            // parse annotates by declaration, so without it an element that has no
            // declaration, and all of its content, stayed untyped.
            var annotatedContent = typeLocalName is null ? null : WithTypeOfRoot(xmlContent, typeNamespaceUri, typeLocalName);
            typeWasInjected = annotatedContent is not null;
            injectedRoot = annotatedContent?.Root;
            using var reader = new System.IO.StringReader(annotatedContent?.Xml ?? xmlContent);
            result = parser.Parse(reader, documentUri: documentUri, _schemas);
        }
        catch (System.Xml.XmlException ex)
        {
            // Unlikely after the validation pass above succeeded, but stay defensive.
            throw new SchemaValidationException("XQDY0027",
                $"Validation succeeded but annotating parse failed: {ex.Message}", ex);
        }

        // The parser numbered the tree's nodes from startNodeId on; reserve that range, or the
        // next allocation reuses it and a second validated document overwrites this one's nodes.
        var lastId = startNodeId;
        // The elements of this tree that are nilled, so that an expression which atomizes one
        // with no store in hand (an operand of a comparison, of arithmetic) still knows.
        HashSet<NodeId>? nilledIds = null;
        // xsi:nil is identified by its namespace, never by its prefix: an attribute xsi:nil whose
        // prefix is bound to another URI is an ordinary attribute, and taking it for xsi:nil made
        // a valid element nilled and its typed value empty. The tree's ids are the builder's, so
        // the XSI namespace's id is the builder's too (a store need not give it NamespaceId.Xsi).
        var xsiId = builder.InternNamespace(XsiNamespaceUri);
        foreach (var node in result.Nodes)
        {
            if (node is XdmAttribute { LocalName: "nil", Parent: { } owner } nil
                && nil.Namespace == xsiId
                && nil.Value.Trim() is "true" or "1")
                (nilledIds ??= []).Add(owner);
        }
        IReadOnlyList<XdmNode> nodes = typeWasInjected ? WithoutInjectedType(result.Nodes, injectedRoot!, builder) : result.Nodes;
        nodes = WithoutWhitespaceInElementOnlyContent(nodes);
        foreach (var node in nodes)
        {
            if (nilledIds is not null && node is XdmElement nilled && nilledIds.Contains(nilled.Id)
                && nilled.TypeAnnotation != XdmTypeName.Untyped)
                Execution.TypeCastHelper.NilledElements.AddOrUpdate(nilled, nilled);
            var annotation = node switch
            {
                XdmElement e => e.TypeAnnotation,
                XdmAttribute a => a.TypeAnnotation,
                _ => XdmTypeName.Untyped,
            };
            if (annotation.Namespace != NamespaceId.Xsd || annotation.LocalName is "QName" or "NOTATION")
                Execution.TypeCastHelper.AnnotatingStores.AddOrUpdate(node, builder);
            builder.RegisterNode(node);
            if (node.Id.Value > lastId.Value) lastId = node.Id;
        }
        builder.ReserveIdsThrough(lastId);
        return result.Document;
    }

    /// <summary>The namespace of the names this provider gives anonymous types.</summary>
    private const string AnonymousTypeNamespace = "http://phoenixml.dev/xquery/anonymous-types";

    private readonly Dictionary<XmlSchemaType, XdmTypeName> _anonymousTypeNames = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, XmlSchemaType> _anonymousTypesByName = new(StringComparer.Ordinal);

    /// <summary>
    /// The name a node of this type is annotated with: the type's own, in the id scheme the rest
    /// of the engine uses for type names, or — for an anonymous type, which XDM 3.1 §2.7.1 says
    /// gets an implementation-defined name — one made up here and resolvable by
    /// <see cref="FindSchemaType"/>.
    /// </summary>
    private XdmTypeName AnnotationName(XmlSchemaType type)
    {
        if (!type.QualifiedName.IsEmpty)
            return ToXdmTypeName(type);
        lock (_anonymousTypeNames)
        {
            if (!_anonymousTypeNames.TryGetValue(type, out var name))
            {
                RememberNamespaceId(AnonymousTypeNamespace);
                name = new XdmTypeName(TypeNamespaceId(AnonymousTypeNamespace),
                    "anonymous-type-" + (_anonymousTypeNames.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                _anonymousTypeNames[type] = name;
                _anonymousTypesByName[name.LocalName] = type;
            }
            return name;
        }
    }

    /// <summary>
    /// How a node of this type atomizes, or null when its typed value stays xs:untypedAtomic
    /// here: mixed and empty content, unions (the annotation normally names the member that
    /// matched instead), and types derived from xs:QName or xs:NOTATION.
    /// </summary>
    private static Func<string, object?>? TypedValueRecipe(XmlSchemaType type)
    {
        if (type is XmlSchemaComplexType complex)
        {
            // Element-only content has no typed value: atomizing such a node is FOTY0012.
            if (complex.ContentType == XmlSchemaContentType.ElementOnly)
                return _ => throw new Execution.XQueryRuntimeException("FOTY0012",
                    "A node whose type has element-only content has no typed value.");
            if (complex.ContentType != XmlSchemaContentType.TextOnly)
                return null;
            // Simple content: the typed value is that of the simple type it extends or restricts.
            XmlSchemaType? t = complex;
            while (t is XmlSchemaComplexType)
                t = t.BaseXmlSchemaType;
            return t is XmlSchemaSimpleType contentType ? TypedValueRecipe(contentType) : null;
        }
        if (type is not XmlSchemaSimpleType simple || simple.Datatype is not { } datatype)
            return null;
        switch (datatype.Variety)
        {
            case XmlSchemaDatatypeVariety.Atomic:
                var builtIn = BuiltInBaseName(simple);
                if (builtIn is "NOTATION")
                {
                    // The value is an xs:NOTATION and an instance of its nearest named type.
                    XmlSchemaType? notationType = simple;
                    while (notationType is { QualifiedName.IsEmpty: true })
                        notationType = notationType.BaseXmlSchemaType;
                    var tag = notationType is null || notationType.QualifiedName.Namespace == XmlSchema.Namespace
                        ? null
                        : new Execution.TypeCastHelper.NotationType(notationType.QualifiedName.Namespace, notationType.QualifiedName.Name);
                    return _ => tag ?? (object)new Execution.TypeCastHelper.NotationType(null, "NOTATION");
                }
                if (builtIn is "QName")
                    return Execution.TypeCastHelper.NamespaceSensitiveRecipe;
                if (builtIn is "anySimpleType" or "anyAtomicType")
                    return null;
                // A named type's value is an instance of it: the nearest named type, for an
                // anonymous restriction of one.
                XmlSchemaType? named = simple;
                while (named is { QualifiedName.IsEmpty: true })
                    named = named.BaseXmlSchemaType;
                if (named is null || named.QualifiedName.Namespace == XmlSchema.Namespace)
                    return value => Execution.TypeCastHelper.BuiltInTypedValue(builtIn, value)
                        ?? new Xdm.XsUntypedAtomic(value);
                var typeNamespace = named.QualifiedName.Namespace;
                var typeName = named.QualifiedName.Name;
                return value => Execution.TypeCastHelper.BuiltInTypedValue(builtIn, value) is { } typed
                    ? Execution.TypeCastHelper.WithSchemaType(typed, typeNamespace, typeName)
                    : new Xdm.XsUntypedAtomic(value);
            case XmlSchemaDatatypeVariety.List:
                var listType = simple;
                while (listType.Content is XmlSchemaSimpleTypeRestriction && listType.BaseXmlSchemaType is XmlSchemaSimpleType baseList)
                    listType = baseList;
                if (listType.Content is not XmlSchemaSimpleTypeList { BaseItemType: { } itemType }
                    || TypedValueRecipe(itemType) is not { } itemRecipe)
                    return null;
                if (ReferenceEquals(itemRecipe, Execution.TypeCastHelper.NamespaceSensitiveRecipe))
                    return Execution.TypeCastHelper.NamespaceSensitiveListRecipe;
                return value =>
                {
                    var tokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    var items = new List<object?>(tokens.Length);
                    foreach (var token in tokens)
                    {
                        if (itemRecipe(token) is object?[] several) items.AddRange(several);
                        else items.Add(itemRecipe(token));
                    }
                    return items.ToArray();
                };
            case XmlSchemaDatatypeVariety.Union:
                // The value is that of the first member type the lexical form is valid for
                // (XSD 1.0 §2.5.1.3). A union-typed node is normally annotated with that
                // member, and never comes here; an item of a list of unions has no annotation
                // of its own, and was left xs:untypedAtomic (QT3 validateexpr-24).
                var unionType = simple;
                while (unionType.Content is XmlSchemaSimpleTypeRestriction && unionType.BaseXmlSchemaType is XmlSchemaSimpleType baseUnion)
                    unionType = baseUnion;
                if (unionType.Content is not XmlSchemaSimpleTypeUnion { BaseMemberTypes: { Length: > 0 } memberTypes })
                    return null;
                var members = new List<(XmlSchemaDatatype Datatype, Func<string, object?> Recipe)>(memberTypes.Length);
                foreach (var member in memberTypes)
                {
                    if (member.Datatype is not { } memberDatatype || TypedValueRecipe(member) is not { } memberRecipe
                        || ReferenceEquals(memberRecipe, Execution.TypeCastHelper.NamespaceSensitiveRecipe))
                        return null;
                    members.Add((memberDatatype, memberRecipe));
                }
                return value =>
                {
                    foreach (var (memberDatatype, memberRecipe) in members)
                    {
                        try
                        {
                            memberDatatype.ParseValue(value, new NameTable(), null);
                        }
                        catch (Exception ex) when (ex is XmlSchemaException or FormatException or OverflowException or ArgumentException)
                        {
                            continue;
                        }
                        return memberRecipe(value);
                    }
                    return new Xdm.XsUntypedAtomic(value);
                };
            default:
                return null;
        }
    }

    private static string BuiltInBaseName(XmlSchemaSimpleType type)
    {
        for (XmlSchemaType? t = type; t != null; t = t.BaseXmlSchemaType)
            if (t.QualifiedName.Namespace == XmlSchema.Namespace && !t.QualifiedName.IsEmpty)
                return t.QualifiedName.Name;
        return "anyAtomicType";
    }

    /// <summary>
    /// Validates <paramref name="node"/> with its markup, serialized through
    /// <paramref name="nodeProvider"/> (#40). Returns the node unchanged.
    /// </summary>
    public XdmNode Validate(XdmNode node, INodeProvider nodeProvider, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(nodeProvider);
        ValidateXml(Functions.SerializeFunction.SerializeNodeToXml(node, nodeProvider), mode, typeNamespaceUri, typeLocalName);
        return node;
    }

    public XdmNode Validate(XdmNode node, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        // Without a node provider this method cannot reach a node's children or attributes, and it
        // used to validate the element's start tag wrapped around its string value — dropping all
        // structure, so valid instances failed and invalid ones passed (#40). Refuse instead of
        // answering a different question; the overload taking an INodeProvider serializes the node.
        if (node is XdmElement { Children.Count: > 0 } or XdmElement { Attributes.Count: > 0 } or XdmDocument { Children.Count: > 0 })
            throw new InvalidOperationException(
                "Validating a node with children or attributes needs the node provider that resolves them: " +
                "call Validate(node, nodeProvider, mode, ...). Without it only the node's text could be validated, " +
                "which is not the node.");
        // Phase 1: Validate the XML against schemas.
        // We serialize the XDM node to XML, run it through a validating XmlReader,
        // and collect any errors. If strict or type mode and errors occur, throw.
        //
        // Phase 2 (future): Return a deep copy with type annotations applied.
        // For now, we return the original node after validation passes —
        // full copy-with-annotations requires deeper node store integration.

        // Not the public getter: under StrictStringValue it throws for a node with neither a cached
        // value nor a resolver, and a childless node's string value is known to be "" (#37).
        var xml = Execution.QueryExecutionContext.CachedOrResolvableStringValue(node)
                  ?? (node is XdmElement { Children.Count: 0 } or XdmDocument { Children.Count: 0 } ? "" : node.StringValue);

        // For elements, we need to reconstruct the XML with proper markup
        if (node is XdmElement elem)
        {
            var ns = GetNamespaceUri(elem.Namespace);
            using var sw = new StringWriter();
            using (var xw = XmlWriter.Create(sw, new XmlWriterSettings { OmitXmlDeclaration = true }))
            {
                xw.WriteStartElement(elem.Prefix ?? "", elem.LocalName, ns);
                xw.WriteString(xml);
                xw.WriteEndElement();
            }
            xml = sw.ToString();
        }
        else if (node is XdmDocument)
        {
            // For document nodes, StringValue gives us the text content.
            // Full document serialization requires node store traversal.
            // For now, wrap in a minimal document if we don't have markup.
            if (!xml.TrimStart().StartsWith('<'))
                xml = $"<root>{xml}</root>";
        }

        var errors = new List<string>();
        var settings = new XmlReaderSettings
        {
            ValidationType = ValidationType.Schema,
            Schemas = _schemas,
            IgnoreWhitespace = false,
            IgnoreComments = false,
            IgnoreProcessingInstructions = false,
            ConformanceLevel = ConformanceLevel.Fragment,
            XmlResolver = null,
        };

        settings.ValidationEventHandler += (sender, e) =>
        {
            // A length facet is checked as a pattern; the message says which facet it was.
            if (e.Severity == XmlSeverityType.Error && !IsDateSystemXmlCannotRead(e.Message) && !IsDeclaredEntity(e.Message))
                errors.Add(SchemaPatternGuard.RestoreLengthMessage(e.Message, sender as XmlReader, e.Exception));
        };

        if (mode == ValidationMode.Lax)
            settings.ValidationFlags |= XmlSchemaValidationFlags.ProcessSchemaLocation;

        // Run the validating reader
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            while (reader.Read()) { }
        }
        catch (XmlException ex)
        {
            throw new SchemaValidationException("XQDY0027",
                $"Validation failed: {ex.Message}", ex);
        }

        if (mode != ValidationMode.Lax && errors.Count > 0)
        {
            throw new SchemaValidationException("XQDY0027",
                $"Validation failed: {string.Join("; ", errors)}");
        }

        // For type mode, verify the type constraint
        if (mode == ValidationMode.Type && typeLocalName != null)
        {
            var expectedNs = !string.IsNullOrEmpty(typeNamespaceUri)
                ? typeNamespaceUri
                : "http://www.w3.org/2001/XMLSchema";
            var expectedType = FindSchemaTypeByUri(expectedNs, typeLocalName);
            if (expectedType == null)
            {
                throw new SchemaValidationException("XQDY0027",
                    $"Unknown type: {typeLocalName}");
            }
        }

        // Return original node — full copy-with-annotations is a Phase 2 feature
        return node;
    }

    // ──────────────────────────────────────────────
    //  Private helpers
    // ──────────────────────────────────────────────

    private bool HasNamespace(string targetNamespace)
    {
        foreach (XmlSchema _ in _schemas.Schemas(targetNamespace ?? ""))
            return true;
        return false;
    }

    private IEnumerable<string> EnumerateLoadedNamespaces()
    {
        foreach (XmlSchema schema in _schemas.Schemas())
            yield return schema.TargetNamespace ?? "";
    }

    private XmlSchemaType? FindSchemaType(XdmTypeName typeName)
    {
        var ns = GetNamespaceUri(typeName.Namespace);
        return FindSchemaTypeByUri(ns, typeName.LocalName);
    }

    private XmlSchemaType? FindSchemaTypeByUri(string ns, string localName)
    {
        if (ns == AnonymousTypeNamespace)
        {
            lock (_anonymousTypeNames)
                return _anonymousTypesByName.GetValueOrDefault(localName);
        }
        var qn = new XmlQualifiedName(localName, ns);
        if (_schemas.GlobalTypes[qn] is XmlSchemaType t)
            return t;
        return XmlSchemaType.GetBuiltInSimpleType(qn)
            ?? (XmlSchemaType?)XmlSchemaType.GetBuiltInComplexType(qn);
    }

    // ──────────────────────────────────────────────
    //  ISchemaProvider.TryCastToSchemaSimpleType
    // ──────────────────────────────────────────────

    /// <summary>
    /// Validates a lexical value against a schema-defined simple type, for cast/castable.
    ///
    /// The facet checking is XmlSchemaDatatype.ParseValue's, not ours: it already enforces
    /// pattern, enumeration, length, bounds and whitespace for every XSD simple type,
    /// including unions and lists. Reimplementing that in the engine would be both large and
    /// worse.
    /// </summary>
    public IEnumerable<string> GetSchemaSimpleTypeNames(string? namespaceUri)
    {
        var ns = namespaceUri ?? "";
        foreach (XmlSchemaType type in _schemas.GlobalTypes.Values)
            if (type is XmlSchemaSimpleType && type.QualifiedName.Namespace == ns)
                yield return type.QualifiedName.Name;
    }

    /// <inheritdoc />
    public bool HasIdrefTypedValue(XdmTypeName typeAnnotation, string stringValue)
    {
        ArgumentNullException.ThrowIfNull(stringValue);
        var type = FindSchemaType(typeAnnotation);
        // Simple content: the typed value is that of the simple type it extends or restricts.
        while (type is XmlSchemaComplexType complex)
        {
            if (complex.ContentType != XmlSchemaContentType.TextOnly)
                return false;
            type = complex.BaseXmlSchemaType;
        }
        return type is XmlSchemaSimpleType simple && ContainsIdref(simple, stringValue, depth: 0);
    }

    private static bool ContainsIdref(XmlSchemaSimpleType type, string value, int depth)
    {
        if (type.Datatype is not { } datatype || depth > 16)
            return false;
        // xs:IDREF, xs:IDREFS and what is derived from them by restriction.
        if (datatype.TypeCode == XmlTypeCode.Idref)
            return !string.IsNullOrWhiteSpace(value);
        var declared = type;
        while (declared.Content is XmlSchemaSimpleTypeRestriction && declared.BaseXmlSchemaType is XmlSchemaSimpleType baseType)
            declared = baseType;
        switch (declared.Content)
        {
            case XmlSchemaSimpleTypeList { BaseItemType: { } itemType }:
                foreach (var token in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    if (ContainsIdref(itemType, token, depth + 1))
                        return true;
                return false;
            // A union's value has the type of the first member that accepts it.
            case XmlSchemaSimpleTypeUnion { BaseMemberTypes: { } members }:
                foreach (var member in members)
                {
                    if (member.Datatype is not { } memberDatatype)
                        continue;
                    try
                    {
                        memberDatatype.ParseValue(value.Trim(), new NameTable(), new PrefixResolver(null));
                    }
                    catch (Exception ex) when (ex is XmlSchemaException or FormatException or OverflowException or ArgumentException)
                    {
                        continue;
                    }
                    return ContainsIdref(member, value, depth + 1);
                }
                return false;
            default:
                return false;
        }
    }

    public bool IsSchemaSimpleTypeDerivedFrom(string? namespaceUri, string localName, string? baseNamespaceUri, string baseLocalName)
    {
        if (FindSchemaTypeByUri(namespaceUri ?? "", localName) is not XmlSchemaSimpleType type)
            return false;
        for (var t = type.BaseXmlSchemaType; t != null; t = t.BaseXmlSchemaType)
        {
            if (t.QualifiedName.Name == baseLocalName && t.QualifiedName.Namespace == (baseNamespaceUri ?? ""))
                return true;
        }
        return false;
    }

    public object?[]? GetSchemaListItems(string? namespaceUri, string localName, string lexicalValue)
    {
        if (FindSchemaTypeByUri(namespaceUri ?? "", localName) is not XmlSchemaSimpleType { Datatype.Variety: XmlSchemaDatatypeVariety.List } list
            || TypedValueRecipe(list) is not { } recipe)
            return null;
        return recipe(lexicalValue) as object?[];
    }

    public SchemaSimpleType? GetSchemaSimpleType(string? namespaceUri, string localName)
    {
        if (FindSchemaTypeByUri(namespaceUri ?? "", localName) is not XmlSchemaSimpleType simple
            || simple.Datatype is not { } datatype)
            return null;
        var variety = datatype.Variety switch
        {
            XmlSchemaDatatypeVariety.List => SchemaSimpleTypeVariety.List,
            XmlSchemaDatatypeVariety.Union => SchemaSimpleTypeVariety.Union,
            _ => SchemaSimpleTypeVariety.Atomic,
        };
        var members = new List<SchemaTypeReference>();
        var isPureUnion = false;
        if (variety == SchemaSimpleTypeVariety.Union)
        {
            isPureUnion = IsPureUnion(simple);
            // A union derived by restriction keeps its base union's members.
            var unionType = simple;
            while (unionType.Content is XmlSchemaSimpleTypeRestriction && unionType.BaseXmlSchemaType is XmlSchemaSimpleType baseSimple)
                unionType = baseSimple;
            if (unionType.Content is XmlSchemaSimpleTypeUnion union && union.BaseMemberTypes is { } memberTypes)
            {
                foreach (var member in memberTypes)
                {
                    var name = member.QualifiedName;
                    var isBuiltIn = name.Namespace == XmlSchema.Namespace;
                    // An anonymous member has no name to refer to; describe it by its nearest
                    // built-in, which is what membership can be decided against.
                    if (name.IsEmpty)
                        members.Add(new SchemaTypeReference(XmlSchema.Namespace, BuiltInNameOf(member), IsBuiltIn: true));
                    else
                        members.Add(new SchemaTypeReference(name.Namespace, name.Name, isBuiltIn));
                }
            }
        }
        return new SchemaSimpleType(namespaceUri, localName, variety, members)
        {
            BuiltInBaseLocalName = variety == SchemaSimpleTypeVariety.Atomic ? BuiltInNameOf(simple) : null,
            IsPureUnion = isPureUnion,
            IsDerivedByRestriction = simple.Content is XmlSchemaSimpleTypeRestriction,
            ListItemType = variety == SchemaSimpleTypeVariety.List ? ListItemTypeOf(simple) : null,
        };

        static SchemaTypeReference? ListItemTypeOf(XmlSchemaSimpleType list)
        {
            while (list.Content is XmlSchemaSimpleTypeRestriction && list.BaseXmlSchemaType is XmlSchemaSimpleType baseList)
                list = baseList;
            if (list.Content is not XmlSchemaSimpleTypeList { BaseItemType: { QualifiedName.IsEmpty: false } item })
                return null;
            return new SchemaTypeReference(item.QualifiedName.Namespace, item.QualifiedName.Name,
                item.QualifiedName.Namespace == XmlSchema.Namespace);
        }


        static string BuiltInNameOf(XmlSchemaSimpleType type)
        {
            for (XmlSchemaType? t = type; t != null; t = t.BaseXmlSchemaType)
                if (t.QualifiedName.Namespace == XmlSchema.Namespace && !t.QualifiedName.IsEmpty)
                    return t.QualifiedName.Name;
            return "anyAtomicType";
        }
    }

    public bool TryCastToSchemaSimpleType(string? namespaceUri, string localName, string lexicalValue)
        => TryCastToSchemaSimpleType(namespaceUri, localName, lexicalValue, resolvePrefix: null);

    public bool TryCastToSchemaSimpleType(string? namespaceUri, string localName, string lexicalValue, Func<string, string?>? resolvePrefix)
    {
        var type = FindSchemaTypeByUri(namespaceUri ?? "", localName);

        // "No such type" and "not a simple type" are STATIC errors about the query, so they
        // throw. Only "the value does not satisfy the type" is a false — that is the ordinary
        // castable outcome and must not be reported as a broken query.
        if (type is null)
            throw new SchemaException("XPST0051",
                $"'{{{namespaceUri}}}{localName}' is not a type declared by any imported schema.");
        if (type is not XmlSchemaSimpleType simple)
            throw new SchemaException("XPST0051",
                $"'{{{namespaceUri}}}{localName}' is a complex type; only simple types can be a cast target.");
        if (simple.Datatype is not { } datatype)
            throw new SchemaException("XPST0051",
                $"'{{{namespaceUri}}}{localName}' has no usable value space.");

        try
        {
            // A QName-based type parses its prefix through the resolver; with none, System.Xml
            // dereferenced null (QT3 qname-cast-*, CastAs-UnionType-10..33). An unbound prefix
            // is then an ordinary "not a value of this type".
            datatype.ParseValue(lexicalValue, new NameTable(), new PrefixResolver(resolvePrefix));
            return true;
        }
        catch (XmlSchemaException) { return false; }
        catch (FormatException) { return false; }
        catch (OverflowException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private bool IsInSubstitutionGroup(XdmElement element, XmlSchemaElement headDecl)
        => SubstitutesFor(new XmlQualifiedName(element.LocalName, GetNamespaceUri(element.Namespace) ?? ""), headDecl.QualifiedName);

    private XdmTypeName ToXdmTypeName(XmlSchemaType schemaType)
    {
        var qn = schemaType.QualifiedName;
        if (qn == null || string.IsNullOrEmpty(qn.Name))
            return XdmTypeName.AnyType;

        var ns = TypeNamespaceId(qn.Namespace);

        // Make sure the URI is round-trippable from the synthesized NamespaceId.
        RememberNamespaceId(qn.Namespace);

        return new XdmTypeName(ns, qn.Name);
    }

    private XmlQualifiedName ToXmlQualifiedName(XdmQName name)
    {
        var ns = GetNamespaceUri(name.Namespace);
        return new XmlQualifiedName(name.LocalName, ns);
    }

    private string GetNamespaceUri(NamespaceId nsId)
        => _namespaceUriById.TryGetValue(nsId, out var uri) ? uri : "";

    /// <summary>
    /// Records the (NamespaceId → URI) mapping for a URI a caller has just registered with
    /// the provider. The id is computed using the same hash scheme that <c>SchemaFeatureChecker</c>
    /// uses, so subsequent lookups against XdmQNames built by that checker round-trip correctly.
    /// Built-in XSD/XML/XSI URIs are pre-registered and not re-hashed.
    /// </summary>
    private void RememberNamespaceId(string namespaceUri)
    {
        if (string.IsNullOrEmpty(namespaceUri)) return;
        if (namespaceUri is "http://www.w3.org/2001/XMLSchema"
            or "http://www.w3.org/XML/1998/namespace"
            or "http://www.w3.org/2001/XMLSchema-instance")
            return;
        var id = new NamespaceId((uint)namespaceUri.GetHashCode(StringComparison.Ordinal));
        _namespaceUriById[id] = namespaceUri;
    }
}
