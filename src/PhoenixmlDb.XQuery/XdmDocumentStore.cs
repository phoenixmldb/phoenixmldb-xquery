using System.Collections.Concurrent;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xdm.Parsing;

namespace PhoenixmlDb.XQuery;

/// <summary>
/// An in-memory XDM document store that manages parsed XML documents, node resolution,
/// and namespace interning. Implements both <see cref="INodeProvider"/> and <see cref="IDocumentResolver"/>
/// so it can be passed directly to <see cref="Execution.QueryEngine"/>.
/// </summary>
/// <remarks>
/// <para>
/// This is the recommended way to set up standalone XQuery execution against in-memory XML.
/// Load documents via <see cref="LoadFromString"/> or <see cref="LoadFile"/>, then pass
/// this store as both the <c>nodeProvider</c> and <c>documentResolver</c> to
/// <see cref="Execution.QueryEngine"/>.
/// </para>
/// <para>
/// A store is not thread-safe: its node and document ids come from plain counters, and its nodes
/// and documents are kept in <see cref="Dictionary{TKey, TValue}"/> instances (only namespace
/// interning is safe on more than one thread). Use one store on one thread at a time. This is also
/// true for reading: <see cref="ResolveDocument(string)"/>, <see cref="IsDocumentAvailable(string)"/>
/// and the collection members (<c>fn:doc</c>, <c>fn:doc-available</c>, <c>fn:collection</c>) load a
/// document and add it to the store the first time they get its URI.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var store = new XdmDocumentStore();
/// store.LoadFromString("&lt;root&gt;&lt;item/&gt;&lt;/root&gt;", "urn:my:doc");
///
/// var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
/// await foreach (var item in engine.ExecuteAsync("doc('urn:my:doc')//item"))
/// {
///     Console.WriteLine(item);
/// }
/// </code>
/// </example>
public sealed partial class XdmDocumentStore : INodeBuilder, IDocumentResolver, Security.IHostDocumentBuilder, IXdmNodeStore, Execution.IOrderedOwner
{
    // Its number among owners, taken when it is made: trees of two stores are in the order the stores were made.
    private readonly long _ownerNumber = Execution.NodeIdentity.NextOwnerNumber();
    long Execution.IOrderedOwner.OwnerNumber => _ownerNumber;
    private readonly Dictionary<NodeId, XdmNode> _nodes = new();

    /// <summary>The nodes this store holds, for the parent of an update target whose Parent is not set (UpdateParents).</summary>
    internal IEnumerable<XdmNode> HeldNodes => _nodes.Values;

    /// <summary>
    /// The number of nodes this store holds: every node of every document it loaded or built,
    /// constructed nodes and copies included. Read under the same single-thread rule as the other
    /// members of the store; O(1).
    /// </summary>
    /// <remarks>
    /// A node that an update deletes or replaces leaves the store, and the count goes down by one for
    /// it (for each child, when <c>replace value of node</c> replaces the children of an element). The
    /// descendants and attributes of a deleted or replaced element stay in the store, and are counted,
    /// although no document reaches them.
    /// </remarks>
    public int NodeCount => _nodes.Count;
    private readonly Dictionary<string, XdmDocument> _documentsByUri = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<XdmDocument> _allDocuments = new();
    private readonly ConcurrentDictionary<string, NamespaceId> _namespaces = new();
    private readonly ConcurrentDictionary<NamespaceId, string> _reverseNamespaces = new();
    private uint _nextNamespaceId = 100;
    private ulong _nextDocumentId = 1;

    /// <inheritdoc />
    public DocumentId AllocateDocumentId() => new(_nextDocumentId++);

    XdmDocument? Security.IHostDocumentBuilder.BuildHostDocument(string uri, Security.ResourceContent content)
        => LoadFromString(content.ReadText(), content.BaseUri.AbsoluteUri);
    private ulong _nextNodeIdBase = 1; // Start at 1; NodeId(0) == NodeId.None (sentinel)

    /// <summary>
    /// This store's construction epoch (issue #188): the single tree ordinal stamped onto every
    /// node constructed in this store (element/text/PI constructors, parse-xml, json-to-xml).
    /// Allocated lazily on the first <see cref="RegisterNode"/> so it exceeds the ordinals of all
    /// documents loaded before construction began — constructed nodes therefore sort last, and
    /// constructed nodes of two independent stores stay grouped by store. Zero until first use.
    /// </summary>
    private ulong _constructionTreeOrdinal;

    /// <summary>
    /// Registered named collections. Key is the collection URI (empty string for default collection).
    /// Values are the items in the collection (may be nodes or atomic values per XQuery 3.1).
    /// </summary>
    private readonly Dictionary<string, List<object?>> _collections = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether any collections have been explicitly registered. When true,
    /// <see cref="ResolveCollection(string?)"/> returns empty for unknown URIs instead of
    /// falling back to all-documents or single-document resolution.
    /// </summary>
    private bool _hasRegisteredCollections;

    /// <summary>
    /// All loaded documents.
    /// </summary>
    public IReadOnlyList<XdmDocument> Documents => _allDocuments;

    // The documents a host marked read-only for XQuery Update (MarkReadOnly), by node id.
    private HashSet<NodeId>? _readOnlyDocuments;

    /// <summary>
    /// Makes a document of this store read-only for XQuery Update: an update whose target is a
    /// node of the document raises <c>phx:XUDY9001</c> (namespace
    /// <c>https://schemas.phoenixml.dev/2026/functions</c>), and nothing is changed, in any store.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a host whose documents must not change in place, such as a database that loads a stored
    /// document into a store to run a query on it. The store can be updated
    /// (<see cref="Execution.IUpdatableNodeStore"/>), so without this an update changed the copy
    /// in memory, and the query reported success.
    /// </para>
    /// <para>
    /// Only the document's nodes are read-only. Nodes a query constructs, and the copies of a
    /// <c>copy</c> clause (<c>copy $c := $node modify ... return $c</c>), have roots of their own
    /// and can be updated, also in this store.
    /// </para>
    /// <para>
    /// <see cref="Execution.PendingUpdateApplicator.ApplyUpdates"/> and
    /// <see cref="Execution.PendingUpdateApplicator.Apply"/> with this store both raise
    /// <c>phx:XUDY9001</c> for a target of the document, found by the node's id in this store. A node
    /// of the document in the content of an insert or a replace is copied. The members a host calls
    /// directly are not checked: <see cref="RegisterNode"/>, a load of another document under the
    /// document's URI, and the members of <see cref="Execution.IUpdatableNodeStore"/> called on this
    /// store. A host does not call them for a document it marked.
    /// </para>
    /// </remarks>
    /// <param name="document">A document this store loaded.</param>
    /// <exception cref="ArgumentException">The document is not one of this store's.</exception>
    public void MarkReadOnly(XdmDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!ReferenceEquals(document.Store, this) || !ReferenceEquals(GetNode(document.Id), document))
            throw new ArgumentException("The document is not one of this store's.", nameof(document));
        (_readOnlyDocuments ??= []).Add(document.Id);
    }

    /// <summary>
    /// The read-only document <paramref name="node"/> is in (<see cref="MarkReadOnly"/>), or null:
    /// the root of the node, found through the parent ids, when the host marked it.
    /// </summary>
    internal XdmDocument? ReadOnlyDocumentOf(XdmNode node)
    {
        if (_readOnlyDocuments is null)
            return null;
        var current = node;
        while (current.Parent is { } parentId && parentId != NodeId.None && GetNode(parentId) is { } parent)
            current = parent;
        return current is XdmDocument root && _readOnlyDocuments.Contains(root.Id) && ReferenceEquals(GetNode(root.Id), root)
            ? root
            : null;
    }

    /// <summary>
    /// Whether the node this store has under <paramref name="id"/> is in a read-only document
    /// (<see cref="MarkReadOnly"/>): found from that node through the parents this store holds, by id
    /// (a parent that is not set is the node that lists it, <see cref="Execution.UpdateParents"/>).
    /// </summary>
    /// <param name="id">The id of the node in this store.</param>
    /// <param name="document">The read-only document, when this store still has it.</param>
    internal bool HoldsReadOnly(NodeId id, out XdmDocument? document)
    {
        document = null;
        if (_readOnlyDocuments is null)
            return false;
        var visited = new HashSet<NodeId>();
        var current = id;
        while (visited.Add(current))
        {
            if (_readOnlyDocuments.Contains(current))
            {
                document = GetNode(current) as XdmDocument;
                return true;
            }
            if (GetNode(current) is not { } node)
                return false;
            var parent = Execution.UpdateTargets.HasParent(node) ? node.Parent : Execution.UpdateParents.Find(node, this);
            if (parent is not { } next)
                return false;
            current = next;
        }
        return false;
    }

    /// <summary>
    /// When set (non-null with <see cref="PhoenixmlDb.Core.Xml.XIncludeOptions.Enabled"/> true),
    /// documents loaded by this store have their <c>xi:include</c> elements expanded before XDM
    /// conversion. Off by default. Only affects freshly parsed text (file/string/stream) — not
    /// documents already registered as XDM.
    /// </summary>
    public PhoenixmlDb.Core.Xml.XIncludeOptions? XInclude { get; set; }

    /// <summary>
    /// The policy the load in progress runs under, set by the resolver that enforces it for the
    /// time of one call. With it, what a document includes is read under the policy too, and the
    /// file is opened, then judged by the file actually open (<see cref="Security.AuthorizedFile"/>).
    /// </summary>
    internal Security.ResourcePolicy? XIncludePolicy { get; set; }

    /// <summary>The access the policy authorised for the load in progress.</summary>
    internal Security.ResourceAccessKind LoadAccess { get; set; } = Security.ResourceAccessKind.ReadDocument;

    // Under a policy the path was authorised before this load: a link put on it since is not
    // followed out of the allowed roots.
    private FileStream OpenFile(string path, string requested)
        => XIncludePolicy is { } policy
            ? Security.AuthorizedFile.OpenRead(policy, new Uri(path), LoadAccess, requested)
            : File.OpenRead(path);

    private PhoenixmlDb.Core.Xml.XIncludeOptions Guarded(
        PhoenixmlDb.Core.Xml.XIncludeOptions options, string? documentUri)
    {
        if (XIncludePolicy is { } policy)
            return Security.PolicyXIncludeResolver.Guard(options, policy);
        if (options.Resolver is not null)
            return options;

        var root = documentUri is not null
            && Uri.TryCreate(documentUri, UriKind.Absolute, out var uri)
            && uri.IsFile
            ? Path.GetDirectoryName(uri.LocalPath)
            : null;
        if (string.IsNullOrEmpty(root))
            return options;
        return new PhoenixmlDb.Core.Xml.XIncludeOptions
        {
            Enabled = options.Enabled,
            AllowRemote = options.AllowRemote,
            MaxIncludeDepth = options.MaxIncludeDepth,
            MaxExpansionDepth = options.MaxExpansionDepth,
            MaxExpandedNodes = options.MaxExpandedNodes,
            MaxResourceBytes = options.MaxResourceBytes,
            MaxResourceRequests = options.MaxResourceRequests,
            MaxTotalResourceBytes = options.MaxTotalResourceBytes,
            MaxXPathEvalMilliseconds = options.MaxXPathEvalMilliseconds,
            Resolver = new PhoenixmlDb.Core.Xml.LocalFileResourceResolver
            {
                AllowRemote = options.AllowRemote,
                AllowedRoots = [root],
                MaxResourceBytes = options.MaxResourceBytes,
            },
        };
    }

    private static readonly System.Xml.XmlReaderSettings XIncludeDomReaderSettings = new()
    {
        // Match the normal (non-XInclude) parse path's DTD handling so enabling XInclude does not
        // reject an otherwise-valid DOCTYPE document (XmlDocumentParser uses DtdProcessing.Parse).
        // Internal-subset entities are expanded before inclusion, per the XInclude "parse the
        // source, then include" model. XmlResolver stays null, so no external DTD/entity is ever
        // fetched (no XXE) — identical to the normal path, which also relies on the null default.
        DtdProcessing = System.Xml.DtdProcessing.Parse,
        XmlResolver = null,
        ValidationType = System.Xml.ValidationType.None,
    };

    /// <summary>
    /// When <see cref="XInclude"/> is enabled, expands <c>xi:include</c> elements in
    /// <paramref name="xml"/> (resolved against the absolute <paramref name="documentUri"/>)
    /// before it is handed to <see cref="XmlDocumentParser"/>. Returns <paramref name="xml"/>
    /// unchanged when XInclude is off.
    /// </summary>
    private string MaybeExpandXInclude(string xml, string? documentUri)
    {
        if (XInclude is not { Enabled: true } opts)
            return xml;
        using var sr = new System.IO.StringReader(xml);
        using var reader = System.Xml.XmlReader.Create(sr, XIncludeDomReaderSettings);
        return ExpandXInclude(reader, documentUri, Guarded(opts, documentUri));
    }

    /// <summary>
    /// Loads <paramref name="reader"/> into an intermediate DOM, expands its <c>xi:include</c>s
    /// against the absolute <paramref name="documentUri"/>, and returns the serialized result for
    /// re-parsing into XDM. The reader is encoding-aware (it honors the document's XML declaration
    /// / BOM), unlike pre-decoding a stream with a bare <c>StreamReader</c>. DTD handling matches
    /// the normal load path (<see cref="XIncludeDomReaderSettings"/>): internal entities expand,
    /// external DTD/entities are not fetched (no XXE).
    /// </summary>
    private static string ExpandXInclude(
        System.Xml.XmlReader reader, string? documentUri, PhoenixmlDb.Core.Xml.XIncludeOptions opts)
    {
        var baseUri = documentUri != null && Uri.TryCreate(documentUri, UriKind.Absolute, out var u)
            ? u
            : throw new PhoenixmlDb.Core.Xml.XIncludeException(
                PhoenixmlDb.Core.Xml.XIncludeErrorKind.MalformedInclude, isFatal: true,
                "XInclude on fn:doc requires an absolute document URI to resolve relative hrefs.");
        var dom = new System.Xml.XmlDocument { PreserveWhitespace = true };
        dom.Load(reader);
        PhoenixmlDb.Core.Xml.XIncludeProcessor.Expand(dom, baseUri, opts);
        return dom.OuterXml;
    }

    /// <summary>
    /// Loads an XML document from a string.
    /// </summary>
    /// <param name="xml">The XML content to parse.</param>
    /// <param name="documentUri">
    /// Optional URI that identifies this document. When set, the document can be retrieved
    /// via <c>fn:doc()</c> using this URI.
    /// </param>
    /// <returns>The parsed XDM document node.</returns>
    public XdmDocument LoadFromString(string xml, string? documentUri = null)
        => LoadFromStringWithKey(xml, documentUri, documentOrderKey: null);

    /// <summary>
    /// Loads an XML document from a string, as <see cref="LoadFromString(string, string?)"/> does,
    /// and gives it a document order key: the nodes of the documents this store loaded with
    /// a key are in the order of their keys, and not in the order they were loaded.
    /// </summary>
    /// <param name="xml">The XML content to parse.</param>
    /// <param name="documentUri">
    /// Optional URI that identifies this document. When set, the document can be retrieved
    /// via <c>fn:doc()</c> using this URI.
    /// </param>
    /// <param name="documentOrderKey">
    /// The document's place among the documents loaded with a key: keys are compared as unsigned
    /// bytes, byte by byte, and a key that is the start of another comes first. An empty key is a
    /// key. The store keeps a copy; the span is not kept. Two loads with equal keys are in the
    /// order they were loaded, each document in one block.
    /// </param>
    /// <returns>The parsed XDM document node.</returns>
    /// <remarks>
    /// <para>
    /// For a host whose documents have an order of their own, such as a database that orders its
    /// stored documents by name, and that loads them into a store in the order a query asks for
    /// them.
    /// </para>
    /// <para>
    /// All the documents of this store that were loaded with a key share one tree ordinal, which no
    /// other store or tree has: compared with any other node, a node of such a document is ordered
    /// by the tree ordinals, as the nodes of a document loaded without a key are. This store gives
    /// the order of the nodes with that ordinal (<see cref="IXdmDocumentOrder"/>): by key, then
    /// by the order of the loads, then by the order within the document. A store that is never
    /// given a key orders, numbers and names its nodes as before (it is never asked for an order).
    /// </para>
    /// <para>
    /// The ordinal of a node is part of its identity (<c>fn:generate-id</c>), so the ids that
    /// <c>fn:generate-id</c> gives the nodes of a document loaded with a key differ from those of
    /// the same document loaded without one.
    /// </para>
    /// <para>
    /// A node that an update (an insert, new attributes or new text) puts into a document
    /// loaded with a key is given that document's tree ordinal: the update changes the
    /// <see cref="XdmNode.TreeOrdinal"/> of the node objects it adds, so a host that holds one of
    /// those objects sees its ordinal change.
    /// </para>
    /// <para>
    /// A validated copy of a node of such a document (<c>validate { ... }</c>) never has the keyed
    /// tree ordinal: validation parses the node again and the copy is a new tree, ordered as a
    /// constructed tree is.
    /// </para>
    /// </remarks>
    public XdmDocument LoadFromString(string xml, string? documentUri, ReadOnlySpan<byte> documentOrderKey)
        => LoadFromStringWithKey(xml, documentUri, documentOrderKey.ToArray());

    // A load with no key (null) is the load of 3.3.0.
    private XdmDocument LoadFromStringWithKey(string xml, string? documentUri, byte[]? documentOrderKey)
    {
        var docId = new DocumentId(_nextDocumentId++);
        var startNodeId = new NodeId(_nextNodeIdBase);

        // XDM: source documents preserve all text nodes (including whitespace-only) by default
        var parser = new XmlDocumentParser(docId, startNodeId, ResolveNamespace, preserveWhitespace: true);
        var result = parser.Parse(MaybeExpandXInclude(xml, documentUri), documentUri);

        _nextNodeIdBase += result.NodeCount + 1;

        if (documentOrderKey is null)
            RegisterParsedNodes(result.Nodes);
        else
            RegisterKeyedNodes(result.Nodes, docId, documentOrderKey);

        if (documentUri != null)
        {
            _documentsByUri[documentUri] = result.Document;
        }

        _allDocuments.Add(result.Document);
        return result.Document;
    }

    /// <summary>
    /// Loads an XML document from a string with XSD schema validation.
    /// Schema type annotations (xs:ID, xs:IDREF, etc.) are populated from the schema.
    /// </summary>
    /// <param name="xml">The XML content to parse.</param>
    /// <param name="documentUri">Optional URI that identifies this document.</param>
    /// <param name="schemas">The XSD schema set to validate against.</param>
    /// <returns>The parsed XDM document node.</returns>
    public XdmDocument LoadFromStringWithSchema(string xml, string? documentUri, System.Xml.Schema.XmlSchemaSet schemas)
    {
        var docId = new DocumentId(_nextDocumentId++);
        var startNodeId = new NodeId(_nextNodeIdBase);

        var parser = new XmlDocumentParser(docId, startNodeId, ResolveNamespace, preserveWhitespace: true);
        using var reader = new System.IO.StringReader(xml);
        var result = parser.Parse(reader, documentUri, schemas);

        _nextNodeIdBase += result.NodeCount + 1;

        RegisterParsedNodes(result.Nodes);

        if (documentUri != null)
        {
            _documentsByUri[documentUri] = result.Document;
        }

        _allDocuments.Add(result.Document);
        return result.Document;
    }

    /// <summary>
    /// Loads an XML document from a file path.
    /// </summary>
    /// <param name="filePath">The path to the XML file.</param>
    /// <returns>The parsed XDM document node.</returns>
    public XdmDocument LoadFile(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        var uri = new Uri(fullPath).AbsoluteUri;

        if (_documentsByUri.TryGetValue(uri, out var existing))
            return existing;

        using var stream = OpenFile(fullPath, uri);
        return LoadFromStream(stream, uri);
    }

    /// <summary>
    /// Loads an XML document from a stream.
    /// </summary>
    /// <param name="stream">The stream containing XML content.</param>
    /// <param name="documentUri">Optional URI that identifies this document.</param>
    /// <returns>The parsed XDM document node.</returns>
    public XdmDocument LoadFromStream(Stream stream, string? documentUri = null)
    {
        var docId = new DocumentId(_nextDocumentId++);
        var startNodeId = new NodeId(_nextNodeIdBase);

        // XDM: source documents preserve all text nodes (including whitespace-only) by default
        var parser = new XmlDocumentParser(docId, startNodeId, ResolveNamespace, preserveWhitespace: true);

        ParseResult result;
        if (XInclude is { Enabled: true } opts)
        {
            // Load the intermediate DOM straight from the stream via an encoding-aware XmlReader
            // (honors the document's XML declaration / BOM); pre-decoding with a bare StreamReader
            // would mis-read a non-UTF-8 document that declares its encoding without a BOM.
            using var reader = System.Xml.XmlReader.Create(stream, XIncludeDomReaderSettings);
            result = parser.Parse(ExpandXInclude(reader, documentUri, Guarded(opts, documentUri)), documentUri);
        }
        else
        {
            result = parser.Parse(stream, documentUri);
        }

        _nextNodeIdBase += result.NodeCount + 1;

        RegisterParsedNodes(result.Nodes);

        if (documentUri != null)
        {
            _documentsByUri[documentUri] = result.Document;
        }

        _allDocuments.Add(result.Document);
        return result.Document;
    }

    /// <summary>
    /// Resolves a namespace URI string to an interned <see cref="NamespaceId"/>.
    /// </summary>
    /// <param name="namespaceUri">The namespace URI to intern.</param>
    /// <returns>The interned namespace identifier.</returns>
    public NamespaceId ResolveNamespace(string namespaceUri)
    {
        if (string.IsNullOrEmpty(namespaceUri))
            return NamespaceId.None;

        // Already interned? Return existing ID directly.
        if (_namespaces.TryGetValue(namespaceUri, out var existing))
            return existing;

        // Allocate a fresh ID, skipping any IDs the analyzer has already pinned
        // for a different URI via RegisterNamespace. Without this, two separate
        // counters (analyzer's NamespaceContext at 100+count, runtime's
        // _nextNamespaceId++) can issue the same numeric ID for different URIs;
        // _reverseNamespaces then disagrees with _namespaces and serialization
        // emits the wrong URI (Martin's Schematron repro: mf: serialized as XSLT).
        NamespaceId candidate;
        do
        {
            // Use the value RETURNED by Interlocked.Increment as the id. Re-reading the shared
            // _nextNamespaceId field separately is not atomic with the increment: two threads
            // interning distinct URIs could each read the same post-increment value and be handed
            // the SAME NamespaceId, corrupting the _namespaces/_reverseNamespaces maps and
            // serializing the wrong URI. The returned value is unique per increment.
            var next = Interlocked.Increment(ref _nextNamespaceId);
            candidate = new NamespaceId(next);
        }
        while (_reverseNamespaces.ContainsKey(candidate));

        var result = _namespaces.GetOrAdd(namespaceUri, candidate);
        // If we won the race, mirror the binding in the reverse map.
        if (result == candidate)
            _reverseNamespaces.TryAdd(candidate, namespaceUri);
        return result;
    }

    /// <summary>
    /// Registers a specific <see cref="NamespaceId"/> for a URI, so that elements constructed
    /// with IDs from the static analyzer can be serialized back to their namespace URIs.
    /// If the URI is already registered, this is a no-op (the existing ID is kept).
    /// </summary>
    public void RegisterNamespace(string namespaceUri, NamespaceId id)
    {
        if (!string.IsNullOrEmpty(namespaceUri) && id != NamespaceId.None)
        {
            _namespaces.TryAdd(namespaceUri, id);
            _reverseNamespaces.TryAdd(id, namespaceUri);
        }
    }

    /// <summary>
    /// Resolves an interned <see cref="NamespaceId"/> back to its URI string.
    /// Used by <see cref="XQueryResultSerializer"/> for XML serialization.
    /// </summary>
    /// <param name="id">The namespace identifier.</param>
    /// <returns>The namespace URI, or <c>null</c> if the identifier is not known.</returns>
    public Uri? ResolveNamespaceUri(NamespaceId id)
    {
        if (id == NamespaceId.None)
            return null;

        // Check reverse mapping first (for IDs from static analysis)
        if (_reverseNamespaces.TryGetValue(id, out var revUri))
            return new ExactUri(revUri);

        foreach (var (uri, nsId) in _namespaces)
        {
            if (nsId == id)
                return new ExactUri(uri);
        }

        return null;
    }

    /// <summary>
    /// A URI wrapper that preserves the exact original string without normalization.
    /// <see cref="Uri"/> adds trailing slashes to scheme://host URIs which breaks
    /// namespace URI comparison in XML serialization.
    /// </summary>
    private sealed class ExactUri : Uri
    {
        private readonly string _original;
        public ExactUri(string uri) : base(uri, UriKind.RelativeOrAbsolute) => _original = uri;
        public override string ToString() => _original;
    }

    /// <summary>
    /// Allocates a new unique <see cref="NodeId"/> for constructed nodes (e.g., XQuery element/text constructors).
    /// </summary>
    /// <returns>A fresh node ID that does not collide with any existing node.</returns>
    public NodeId AllocateNodeId()
    {
        return new NodeId(_nextNodeIdBase++);
    }

    /// <summary>
    /// Registers a constructed node (created by XQuery node constructors) in the store,
    /// making it resolvable via <see cref="GetNode"/>.
    /// </summary>
    /// <param name="node">The node to register.</param>
    /// <remarks>
    /// Stamps the node with this store's construction epoch (issue #188) so it participates in
    /// cross-store document order and sorts after any parsed document. Nodes that already carry a
    /// (parse-time or copied) ordinal are left untouched.
    /// </remarks>
    public void RegisterNode(XdmNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.TreeOrdinal == 0)
            node.TreeOrdinal = ConstructionEpoch();
        // The node's ids and namespace ids are this store's; Store says so to an engine that
        // meets the node outside this store (xslt BUGS.md #124).
        node.AttachStore(this);
        _nodes[node.Id] = node;
    }

    /// <summary>
    /// Stamps a batch of freshly-parsed nodes with a single, store-global parse-time tree ordinal
    /// (issue #188) and registers them. All nodes of one loaded document share the ordinal, so
    /// intra-document order is decided by <see cref="NodeId"/> exactly as before; documents loaded
    /// later receive higher ordinals, preserving multi-document order within the store.
    /// </summary>
    private void RegisterParsedNodes(IEnumerable<XdmNode> nodes)
    {
        var treeOrdinal = TreeOrdinalAllocator.NextParseOrdinal();
        foreach (var node in nodes)
        {
            node.TreeOrdinal = treeOrdinal;
            node.AttachStore(this);
            _nodes[node.Id] = node;
        }
    }

    /// <summary>
    /// Returns this store's construction epoch, allocating it on first use. All constructed nodes
    /// in the store share this single ordinal (tie-broken by <see cref="NodeId"/>), and its high
    /// bit places it above every parse-time ordinal.
    /// </summary>
    private ulong ConstructionEpoch()
    {
        if (_constructionTreeOrdinal == 0)
            _constructionTreeOrdinal = TreeOrdinalAllocator.NextConstructionOrdinal();
        return _constructionTreeOrdinal;
    }

    // INodeBuilder explicit interface implementations

    NodeId INodeBuilder.AllocateId() => AllocateNodeId();
    void INodeBuilder.ReserveIdsThrough(NodeId last) =>
        _nextNodeIdBase = Math.Max(_nextNodeIdBase, last.Value + 1);
    void INodeBuilder.RegisterNode(XdmNode node) => RegisterNode(node);
    NamespaceId INodeBuilder.InternNamespace(string uri) => ResolveNamespace(uri);

    NamespaceId INodeBuilder.InternNamespace(string uri, NamespaceId preferredId)
    {
        if (string.IsNullOrEmpty(uri))
            return NamespaceId.None;
        if (_namespaces.TryGetValue(uri, out var existing))
            return existing;

        // Adopt the analyzer's pre-allocated id ONLY if it is free, or already bound to this same
        // URI. Each compilation's NamespaceContext numbers new URIs from 100 + count, so a store
        // shared across queries sees the same numeric id offered for DIFFERENT URIs by different
        // compilations. The old code adopted it anyway; RegisterNamespace's TryAdd then silently
        // kept the first query's reverse binding, so the node carried an id that resolved to
        // someone else's namespace. Measured on the QT3 runner's shared store: id 108 was bound to
        // http://www.example.com/A by K2-Serialization-12, then offered for the XML namespace by
        // K2-Serialization-40, whose xml:space attribute serialized with that URI and made
        // XmlWriter throw "Prefix 'xml' is reserved".
        //
        // INodeBuilder already says a store may refuse an unusable preferred id and callers must
        // use the returned value; the constructors do. XSLT's XdmInMemoryStore has always refused
        // a taken id. d436620 fixed the fresh-allocation path (ResolveNamespace skips taken ids)
        // but not this one.
        if (preferredId != NamespaceId.None
            && (_reverseNamespaces.TryAdd(preferredId, uri)
                || (_reverseNamespaces.TryGetValue(preferredId, out var bound)
                    && string.Equals(bound, uri, StringComparison.Ordinal))))
        {
            return _namespaces.GetOrAdd(uri, preferredId);
        }

        return ResolveNamespace(uri);
    }

    string? INodeStore.GetNamespaceUri(NamespaceId id)
    {
        if (id == NamespaceId.None) return null;
        return ResolveNamespaceUri(id)?.ToString();
    }

    // IXdmNodeStore: the store that XdmNode.Store names.
    XdmNode? IXdmNodeStore.GetNode(NodeId id) => GetNode(id);

    string? IXdmNodeStore.GetNamespaceUri(NamespaceId id)
        => id == NamespaceId.None ? null : ResolveNamespaceUri(id)?.ToString();

    bool IXdmNodeStore.TryGetNamespaceId(string uri, out NamespaceId id)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Length == 0)
        {
            id = NamespaceId.None;
            return true;
        }
        return _namespaces.TryGetValue(uri, out id);
    }

    IEnumerable<XdmAttribute> INodeStore.GetAttributes(XdmElement element)
    {
        foreach (var attrId in element.Attributes)
        {
            if (_nodes.GetValueOrDefault(attrId) is XdmAttribute attr)
                yield return attr;
        }
    }

    // INodeProvider

    /// <inheritdoc />
    public XdmNode? GetNode(NodeId nodeId)
    {
        return _nodes.GetValueOrDefault(nodeId);
    }

    // IDocumentResolver

    /// <summary>The document loaded or registered under <paramref name="uri"/>, without reading anything.</summary>
    internal XdmDocument? LoadedDocument(string uri) => _documentsByUri.GetValueOrDefault(uri);

    /// <inheritdoc />
    public XdmDocument? ResolveDocument(string uri) => ResolveDocument(uri, authorizeRedirect: null);

    /// <summary>
    /// <see cref="ResolveDocument(string)"/> with every HTTP redirect target passed to
    /// <paramref name="authorizeRedirect"/> first (see <see cref="Security.PolicyEnforcingResolver"/>).
    /// </summary>
    internal XdmDocument? ResolveDocument(string uri, Func<Uri, bool>? authorizeRedirect)
    {
        // Check cache first
        if (_documentsByUri.TryGetValue(uri, out var cached))
            return cached;

        // http(s):// — fetch and parse. Matches the XSLT layer's stylesheet-import behavior:
        // a query that derives a URL from base-uri(.) of a remote source naturally needs to
        // fetch the related doc over the same scheme. Treated as opt-in by URI scheme; a
        // configured ResourcePolicy can still deny via PolicyEnforcingResolver.
        if (Uri.TryCreate(uri, UriKind.Absolute, out var absUri)
            && (absUri.Scheme == Uri.UriSchemeHttp || absUri.Scheme == Uri.UriSchemeHttps))
        {
            try
            {
                using var stream = HttpDocumentClient.OpenRead(absUri, authorizeRedirect);
                return LoadFromStream(stream, absUri.AbsoluteUri);
            }
            catch (System.Net.Http.HttpRequestException)
            {
                return null;
            }
            catch (TaskCanceledException)
            {
                return null;
            }
        }

        // Convert file:// URIs to local paths
        var path = ToLocalPath(uri);

        if (File.Exists(path))
            return LoadFile(path);

        // Try as relative path from current directory
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
            return LoadFile(fullPath);

        return null;
    }

    /// <inheritdoc />
    public bool IsDocumentAvailable(string uri) => IsDocumentAvailable(uri, authorizeRedirect: null);

    /// <summary>
    /// <see cref="IsDocumentAvailable(string)"/> with every HTTP redirect target passed to
    /// <paramref name="authorizeRedirect"/> first, as <see cref="ResolveDocument(string, Func{Uri, bool}?)"/> does.
    /// </summary>
    internal bool IsDocumentAvailable(string uri, Func<Uri, bool>? authorizeRedirect)
    {
        if (_documentsByUri.ContainsKey(uri))
            return true;

        if (Uri.TryCreate(uri, UriKind.Absolute, out var absUri)
            && (absUri.Scheme == Uri.UriSchemeHttp || absUri.Scheme == Uri.UriSchemeHttps))
        {
            // For HTTP we have to fetch (or HEAD) to know. Reuse ResolveDocument so
            // a successful fetch caches the doc for the next call.
            return ResolveDocument(uri, authorizeRedirect) != null;
        }

        var path = ToLocalPath(uri);
        var filePath = File.Exists(path) ? path : Path.GetFullPath(path);
        if (!File.Exists(filePath))
            return false;

        // Per spec, fn:doc-available returns true only if fn:doc would succeed,
        // meaning the resource must be a well-formed XML document.
        try
        {
            using var stream = OpenFile(filePath, uri);
            using var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Ignore,
                XmlResolver = null
            });
            while (reader.Read()) { }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Converts a file:// URI to a local file path. Returns the original string for non-file URIs.
    /// </summary>
    private static string ToLocalPath(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsedUri) && parsedUri.IsFile)
            return parsedUri.LocalPath;
        return uri;
    }

    /// <summary>
    /// Registers a named collection of items (nodes or atomic values).
    /// </summary>
    /// <param name="uri">The collection URI. Use empty string for the default collection.</param>
    /// <param name="items">The items in the collection.</param>
    public void RegisterCollection(string uri, List<object?> items)
    {
        _collections[uri] = items;
        _hasRegisteredCollections = true;
    }

    /// <summary>
    /// Sets the default collection (<c>collection()</c> with no argument) to
    /// <paramref name="items"/>, which may hold maps and arrays as well as nodes. Unlike
    /// <see cref="RegisterCollection"/> it leaves every other URI to the default rules, so a
    /// collection URI that names a document or a directory is still read.
    /// </summary>
    internal void SetDefaultCollection(List<object?> items) => _collections[""] = items;

    /// <summary>
    /// Removes every registered collection. For a host that reuses one store across independent
    /// evaluations whose collections must not carry over (the QT3 harness runs a test set's cases
    /// in one store).
    /// </summary>
    /// <param name="explicitOnly">
    /// True to keep collections explicitly managed: only collections registered afterwards
    /// exist, and there is no default collection unless one is registered. False to return to
    /// the default rules, where the default collection is every loaded document.
    /// </param>
    public void ClearCollections(bool explicitOnly = false)
    {
        _collections.Clear();
        _hasRegisteredCollections = explicitOnly;
    }

    /// <summary>
    /// Tries to resolve a collection by URI, returning the items if found.
    /// Supports both node and non-node (atomic value) collections per XQuery 3.1.
    /// </summary>
    /// <param name="uri">The collection URI, or <c>null</c> / empty string for the default collection.</param>
    /// <param name="items">The resolved items, or <c>null</c> if the collection is not found.</param>
    /// <returns><c>true</c> if the collection was found; <c>false</c> otherwise.</returns>
    public bool TryResolveCollectionItems(string? uri, out List<object?>? items)
    {
        var key = uri ?? "";
        if (_collections.TryGetValue(key, out items))
            return true;
        items = null;
        return false;
    }

    /// <summary>
    /// Whether any collections have been explicitly registered via <see cref="RegisterCollection"/>.
    /// </summary>
    public bool HasRegisteredCollections => _hasRegisteredCollections;

    /// <inheritdoc />
    public IEnumerable<XdmNode> ResolveCollection(string? uri) => ResolveCollection(uri, authorizeRedirect: null, readByName: true);

    /// <inheritdoc />
    /// <remarks>
    /// A collection registered with <see cref="RegisterCollection"/> exists, also when it is
    /// empty. When collections are registered, no other URI names one. Otherwise the default
    /// collection is every loaded document, and exists when at least one is loaded; a URI that
    /// names a document is a collection of that document.
    /// </remarks>
    public bool TryResolveCollection(string? uri, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IEnumerable<XdmNode>? documents)
        => TryResolveCollection(uri, authorizeRedirect: null, readByName: true, out documents);

    /// <summary>
    /// <see cref="TryResolveCollection(string?, out IEnumerable{XdmNode}?)"/> under a resource
    /// policy, as <see cref="ResolveCollection(string?, Func{Uri, bool}?, bool)"/>.
    /// </summary>
    internal bool TryResolveCollection(string? uri, Func<Uri, bool>? authorizeRedirect, bool readByName,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IEnumerable<XdmNode>? documents)
    {
        documents = ResolveCollection(uri, authorizeRedirect, readByName);
        if (_collections.ContainsKey(uri ?? ""))
            return true;
        // Every other answer is a non-empty sequence exactly when the collection exists.
        var resolved = documents as IReadOnlyCollection<XdmNode> ?? documents.ToArray();
        documents = resolved.Count > 0 ? resolved : null;
        return resolved.Count > 0;
    }

    /// <summary>
    /// <see cref="ResolveCollection(string?)"/> under a resource policy. A collection that is one
    /// document read by its URI passes every HTTP redirect target to
    /// <paramref name="authorizeRedirect"/> first; with <paramref name="readByName"/> false no
    /// document is read by its URI at all, and only what the host registered or loaded is served.
    /// </summary>
    internal IEnumerable<XdmNode> ResolveCollection(string? uri, Func<Uri, bool>? authorizeRedirect, bool readByName)
    {
        // Check registered collections first
        var key = uri ?? "";
        if (_collections.TryGetValue(key, out var items))
        {
            return items.OfType<XdmNode>();
        }

        if (_hasRegisteredCollections)
        {
            // Collections are explicitly managed — unknown URI means not found
            return [];
        }

        if (uri == null)
        {
            // Default collection = all loaded documents
            return _allDocuments;
        }

        // Single document as a collection
        if (!readByName)
            return _documentsByUri.TryGetValue(uri, out var loaded) ? [loaded] : [];
        var doc = ResolveDocument(uri, authorizeRedirect);
        return doc != null ? [doc] : [];
    }
}
