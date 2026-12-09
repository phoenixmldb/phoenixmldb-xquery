using System.Text;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// In-memory implementation of <see cref="IUpdatableNodeStore"/> for XQuery Update Facility.
/// Wraps XDM nodes and maintains mutable children/attribute lists to support insert, delete,
/// replace, rename, and value-of operations.
/// </summary>
/// <remarks>
/// <para>
/// Because XDM node types use <c>required init</c> properties for <see cref="XdmElement.Children"/>
/// and <see cref="XdmElement.Attributes"/>, this store maintains a parallel mutable structure
/// (<see cref="_childrenOverrides"/>) that shadows the original immutable lists when mutations occur.
/// </para>
/// <para>
/// This implementation is designed for the <c>copy/modify/return</c> (transform) pattern where
/// nodes are deep-copied into this store, mutated via PUL application, and then returned as results.
/// It can also be used for standalone update execution against in-memory documents.
/// </para>
/// </remarks>
public sealed class InMemoryUpdatableNodeStore : IUpdatableNodeStore, INodeBuilder, IAttributeUpdates
{
    void IAttributeUpdates.InsertAttributes(NodeId element, IReadOnlyList<XdmAttribute> attributes) => InsertAttributes(element, attributes);

    bool IAttributeUpdates.ReplaceAttribute(NodeId element, NodeId target, IReadOnlyList<XdmAttribute> replacements)
        => ReplaceAttribute(element, target, replacements);

    void IAttributeUpdates.RenameNode(NodeId node, string localName, NamespaceId ns, string? newPrefix)
        => RenameNode(node, localName, ns, newPrefix);

    private readonly Dictionary<NodeId, XdmNode> _nodes = new();
    private readonly Dictionary<NodeId, List<NodeId>> _childrenOverrides = new();
    private readonly Dictionary<string, NamespaceId> _nsToId = new(StringComparer.Ordinal);
    private readonly Dictionary<NamespaceId, string> _idToNs = new();
    // Reserved well-known IDs occupy 1..13 (Xml=1, Xmlns=2, Xsd=3, Xsi=4, Fn=5, Map=6, Array=7,
    // Math=8, 9 retired, Xslt=10, PhoenixmlMeta=11, DcTerms=12, PhoenixmlFunctions=13). User-allocated IDs must start at
    // FirstUserNamespaceId (100) — otherwise dynamic URIs alias onto reserved IDs and
    // get serialized with the wrong URI (e.g. mf: → XSLT URI causing XTSE0080 in
    // downstream stylesheet parsing). Martin's Schematron repro hits this on the
    // 8th interned URI.
    private uint _nextNsId = NamespaceId.FirstUserNamespaceId;
    private ulong _nextId;

    // The store the nodes of this one are registered into, when there is one: its node ids and
    // namespace ids are given here, so that store has one source of each (see the internal
    // constructor).
    private readonly INodeBuilder? _idSource;

    /// <summary>
    /// This store's construction epoch (issue #188): the single store-global tree ordinal stamped
    /// onto every node it holds, so its (constructed/copied) nodes participate in cross-store
    /// document order, sort after any parsed document (high bit set), and stay grouped by store.
    /// All nodes share it, so intra-store order is decided by <see cref="NodeId"/> as before.
    /// </summary>
    private readonly ulong _treeOrdinal = TreeOrdinalAllocator.NextConstructionOrdinal();

    /// <summary>
    /// An empty store whose node ids <paramref name="idSource"/> gives: the store its nodes are
    /// registered into (a copy modify expression registers its copies in the query's store). Each
    /// store counting from its own start gave two copy modify expressions of one query the same ids,
    /// and the second one's nodes replaced the first one's in the query's store: a copy then had
    /// the children of the other (<c>insert node (copy $c := $d/r/a ..., copy $c := $d/r/b ...)</c>
    /// inserted a copy of <c>r</c> into each). A store that holds more nodes than the start could
    /// also give an id it already had.
    /// </summary>
    internal InMemoryUpdatableNodeStore(INodeBuilder idSource)
        : this()
    {
        _idSource = idSource;
    }

    /// <summary>
    /// Creates a new empty store with node IDs starting at the given base.
    /// </summary>
    /// <param name="startId">The starting node ID value. Should be chosen to avoid
    /// collisions with existing node IDs in the query context.</param>
    public InMemoryUpdatableNodeStore(ulong startId = 1_000_000_000)
    {
        _nextId = startId;
        // Pre-register well-known namespaces
        _nsToId["http://www.w3.org/XML/1998/namespace"] = NamespaceId.Xml;
        _idToNs[NamespaceId.Xml] = "http://www.w3.org/XML/1998/namespace";
        _nsToId["http://www.w3.org/2000/xmlns/"] = NamespaceId.Xmlns;
        _idToNs[NamespaceId.Xmlns] = "http://www.w3.org/2000/xmlns/";
    }

    /// <summary>
    /// Stores a node under the given id, stamping it with this store's construction epoch
    /// (issue #188) so all of the store's nodes share one tree ordinal for document order.
    /// </summary>
    private void Put(NodeId id, XdmNode node)
    {
        node.TreeOrdinal = _treeOrdinal;
        _nodes[id] = node;
    }

    /// <inheritdoc />
    public XdmNode? GetNode(NodeId id) => _nodes.GetValueOrDefault(id);

    /// <summary>
    /// Computes an element's or document node's string value from its current children in this
    /// store. Every element and document node the store creates carries it.
    /// </summary>
    /// <remarks>
    /// Copies used to carry neither a computed value nor a resolver, so they atomized to "" on
    /// every path that reads the node's own value: <c>$copy/a[. = 'e']</c> matched nothing and
    /// <c>data($copy) = '1'</c> was false, while <c>string(.)</c>, which walks the children, was
    /// right. Under Core's StrictStringValue the same reads threw. Mutations clear the cached
    /// value of the changed node and its ancestors (<see cref="InvalidateStringValues"/>), so a
    /// value read while the modify clause ran never outlives the update.
    /// </remarks>
    public XdmNode.XdmStringValueResolver StringValueResolver => _stringValueResolver ??= ComputeStringValue;

    private XdmNode.XdmStringValueResolver? _stringValueResolver;

    // The store the copies were registered in after the modify clause (HandOver), or null.
    private XdmDocumentStore? _owner;

    /// <summary>
    /// After the copies are registered in <paramref name="owner"/>, their text is read from it: a
    /// later update changes them there, not here. Only when <paramref name="owner"/> holds each of
    /// this store's nodes as the same object; <see cref="XdmDocumentStore.RegisterNode"/> puts each
    /// node under its id, so it does.
    /// </summary>
    internal bool HandOver(XdmDocumentStore owner)
    {
        foreach (var node in _nodes.Values)
        {
            if (!ReferenceEquals(owner.GetNode(node.Id), node))
                return false;
        }
        _owner = owner;
        return true;
    }

    /// <summary>
    /// Drops this store's nodes and lists after <see cref="HandOver"/>, when nothing reads them:
    /// each copy's resolver kept the whole store.
    /// </summary>
    internal void ReleaseAfterHandOver()
    {
        if (_owner is null)
            return;
        _nodes.Clear();
        _childrenOverrides.Clear();
    }

    private string ComputeStringValue(XdmNode node)
    {
        if (_owner is { } owner)
            return TextInOwner(node, owner);
        var sb = new StringBuilder();
        var pending = new Stack<NodeId>();
        PushChildren(node.Id);
        while (pending.Count > 0)
        {
            switch (GetNode(pending.Pop()))
            {
                case XdmText text:
                    sb.Append(text.Value);
                    break;
                case XdmElement e when e._stringValue != null:
                    sb.Append(e._stringValue);
                    break;
                // Inserted nodes keep their own children in the store that built them, so ask
                // the node rather than walking ids this store doesn't hold.
                case XdmElement e when e.StringValueResolver != null && e.StringValueResolver != StringValueResolver:
                    sb.Append(e.StringValue);
                    break;
                case XdmElement e:
                    PushChildren(e.Id);
                    break;
            }
        }
        return sb.ToString();

        void PushChildren(NodeId id)
        {
            var children = GetChildren(id);
            for (var i = children.Count - 1; i >= 0; i--)
                pending.Push(children[i]);
        }
    }

    /// <summary>
    /// The text of <paramref name="node"/> from the current tree of the store that holds it. An
    /// object an update has since replaced reads the current node's text; a deleted node, which
    /// that store no longer holds, reads the children its own object names.
    /// </summary>
    private string TextInOwner(XdmNode node, XdmDocumentStore owner)
    {
        var sb = new StringBuilder();
        var seen = new HashSet<NodeId> { node.Id };
        var pending = new Stack<NodeId>();
        PushAll((owner.GetNode(node.Id) ?? node) switch
        {
            XdmElement e => e.Children,
            XdmDocument d => d.Children,
            _ => Array.Empty<NodeId>(),
        });
        while (pending.Count > 0)
        {
            var id = pending.Pop();
            if (!seen.Add(id))
                continue;
            switch (owner.GetNode(id))
            {
                case XdmText text:
                    sb.Append(text.Value);
                    break;
                // Not a cached value: an update in the other store clears it only on the current
                // object of each changed node.
                case XdmElement e when e.StringValueResolver == StringValueResolver:
                    PushAll(e.Children);
                    break;
                case XdmElement e:
                    sb.Append(e.StringValue);
                    break;
                // No node: a child of a deleted node that was itself deleted later. The store
                // removes a deleted node's id from its parent's list, except when the parent is
                // deleted already (it holds no list for it then).
            }
        }
        return sb.ToString();

        void PushAll(IReadOnlyList<NodeId> children)
        {
            for (var i = children.Count - 1; i >= 0; i--)
                pending.Push(children[i]);
        }
    }

    /// <summary>
    /// Clears the cached string value of <paramref name="id"/> and each of its ancestors, after
    /// a change to its content. A node without this store's resolver can't recompute lazily, so
    /// its value is recomputed now.
    /// </summary>
    private void InvalidateStringValues(NodeId? id)
    {
        while (id is { } current && _nodes.TryGetValue(current, out var node))
        {
            switch (node)
            {
                case XdmElement e:
                    e._stringValue = e.StringValueResolver == StringValueResolver ? null : ComputeStringValue(e);
                    break;
                case XdmDocument d:
                    d._stringValue = d.StringValueResolver == StringValueResolver ? null : ComputeStringValue(d);
                    break;
            }
            id = node.Parent;
        }
    }

    /// <summary>
    /// Returns all nodes currently in the store.
    /// </summary>
    public IEnumerable<XdmNode> AllNodes => _nodes.Values;

    /// <inheritdoc />
    public NodeId AddNode(XdmNode node)
    {
        Put(node.Id, node);
        return node.Id;
    }

    /// <inheritdoc />
    public void RemoveNode(NodeId id)
    {
        _nodes.Remove(id);
        _childrenOverrides.Remove(id);
    }

    /// <inheritdoc />
    public void InsertChild(NodeId parent, NodeId child, int position)
    {
        var children = GetMutableChildren(parent);
        if (position < 0) position = 0;
        if (position > children.Count) position = children.Count;
        children.Insert(position, child);
        InvalidateStringValues(parent);
    }

    /// <inheritdoc />
    public void AppendChild(NodeId parent, NodeId child)
    {
        var children = GetMutableChildren(parent);
        children.Add(child);
        InvalidateStringValues(parent);
    }

    /// <inheritdoc />
    public void RemoveChild(NodeId parent, NodeId child)
    {
        var children = GetMutableChildren(parent);
        children.Remove(child);
        InvalidateStringValues(parent);
    }

    /// <inheritdoc />
    public IReadOnlyList<NodeId> GetChildren(NodeId parent)
    {
        if (_childrenOverrides.TryGetValue(parent, out var overridden))
            return overridden;

        if (_nodes.TryGetValue(parent, out var node))
        {
            return node switch
            {
                XdmElement e => e.Children,
                XdmDocument d => d.Children,
                _ => Array.Empty<NodeId>()
            };
        }

        return Array.Empty<NodeId>();
    }

    /// <inheritdoc />
    public void SetValue(NodeId node, string value)
    {
        if (!_nodes.TryGetValue(node, out var existing)) return;

        switch (existing)
        {
            case XdmText text:
                // XdmText.Value is init-only, so we replace the node entirely
                var newText = new XdmText
                {
                    Id = text.Id,
                    Document = text.Document,
                    Value = value
                };
                newText.Parent = text.Parent;
                Put(node, newText);
                InvalidateStringValues(text.Parent);
                break;

            case XdmAttribute attr:
                var newAttr = new XdmAttribute
                {
                    Id = attr.Id,
                    Document = attr.Document,
                    Namespace = attr.Namespace,
                    LocalName = attr.LocalName,
                    Prefix = attr.Prefix,
                    Value = value,
                    TypeAnnotation = attr.TypeAnnotation,
                    IsId = attr.IsId
                };
                newAttr.Parent = attr.Parent;
                Put(node, newAttr);
                break;

            case XdmComment comment:
                var newComment = new XdmComment
                {
                    Id = comment.Id,
                    Document = comment.Document,
                    Value = value
                };
                newComment.Parent = comment.Parent;
                Put(node, newComment);
                break;

            case XdmProcessingInstruction pi:
                var newPi = new XdmProcessingInstruction
                {
                    Id = pi.Id,
                    Document = pi.Document,
                    Target = pi.Target,
                    Value = value
                };
                newPi.Parent = pi.Parent;
                Put(node, newPi);
                break;

            case XdmElement elem:
                // upd:replaceElementContent: the children are one text node with the value, or none.
                // Only the text children were removed, so in a copy (copy-modify) the element kept
                // its element, comment and processing-instruction children.
                var elemChildren = GetMutableChildren(node);
                foreach (var childId in elemChildren)
                    _nodes.Remove(childId);
                elemChildren.Clear();
                // Add new text node if value is non-empty
                if (!string.IsNullOrEmpty(value))
                {
                    var textId = AllocateId();
                    var textNode = new XdmText
                    {
                        Id = textId,
                        Document = elem.Document,
                        Value = value
                    };
                    textNode.Parent = node;
                    Put(textId, textNode);
                    elemChildren.Add(textId);
                }
                InvalidateStringValues(node);
                break;
        }
    }

    /// <summary>
    /// Adds attribute nodes to an element (XQUF 3.0 upd:insertAttributes). Attributes are not
    /// children: they used to be appended to the child list, where navigation and serialization
    /// did not see them (BUGS.md #126).
    /// </summary>
    internal void InsertAttributes(NodeId element, IReadOnlyList<XdmAttribute> attributes)
    {
        var list = GetMutableAttributes(element);
        if (list == null) return;
        foreach (var attr in attributes)
        {
            attr.Parent = element;
            Put(attr.Id, attr);
            list.Add(attr.Id);
        }
    }

    /// <summary>
    /// Replaces one attribute of an element with a sequence of attributes, at its position
    /// (XQUF 3.0 upd:replaceNode for an attribute target). Returns false if the element does not
    /// hold the attribute.
    /// </summary>
    internal bool ReplaceAttribute(NodeId element, NodeId target, IReadOnlyList<XdmAttribute> replacements)
    {
        var list = GetMutableAttributes(element);
        var idx = list?.IndexOf(target) ?? -1;
        if (idx < 0) return false;
        list!.RemoveAt(idx);
        _nodes.Remove(target);
        foreach (var attr in replacements)
        {
            attr.Parent = element;
            Put(attr.Id, attr);
            list.Insert(idx++, attr.Id);
        }
        return true;
    }

    /// <summary>
    /// The element's attribute list, as a list this store can change. A copy made by this store
    /// already has one; any other element is replaced by an equal element (same id) that has one.
    /// </summary>
    private List<NodeId>? GetMutableAttributes(NodeId element)
    {
        if (!_nodes.TryGetValue(element, out var node) || node is not XdmElement elem)
            return null;
        if (elem.Attributes is List<NodeId> own)
            return own;
        var list = new List<NodeId>(elem.Attributes);
        var newElem = new XdmElement
        {
            StringValueResolver = elem.StringValueResolver,
            Id = elem.Id,
            Document = elem.Document,
            Namespace = elem.Namespace,
            LocalName = elem.LocalName,
            Prefix = elem.Prefix,
            Attributes = list,
            Children = elem.Children,
            NamespaceDeclarations = elem.NamespaceDeclarations,
            TypeAnnotation = elem.TypeAnnotation
        };
        newElem.Parent = elem.Parent;
        Put(element, newElem);
        return list;
    }

    /// <inheritdoc />
    public void RenameNode(NodeId node, string localName, NamespaceId ns)
        => RenameNode(node, localName, ns, newPrefix: null, keepPrefix: true);

    /// <summary>
    /// Renames a node to a name with the given prefix (XQUF 3.0 upd:rename). The node takes the
    /// new name's prefix: keeping the old one put the new namespace under a prefix that was bound
    /// to another URI, or none (BUGS.md #129).
    /// </summary>
    internal void RenameNode(NodeId node, string localName, NamespaceId ns, string? newPrefix)
        => RenameNode(node, localName, ns, string.IsNullOrEmpty(newPrefix) ? null : newPrefix, keepPrefix: false);

    private void RenameNode(NodeId node, string localName, NamespaceId ns, string? newPrefix, bool keepPrefix)
    {
        if (!_nodes.TryGetValue(node, out var existing)) return;

        // A new prefix that the element (an attribute's parent, for an attribute) already binds
        // to another URI would put two bindings of one prefix on one start tag. XQUF raises
        // XUDY0024 there, which waits for a ruling (BUGS.md #128); until then the node takes a
        // fresh prefix, so it keeps the namespace it was renamed into.
        if (!keepPrefix && newPrefix != null)
        {
            var scope = existing switch
            {
                XdmElement e => e,
                XdmAttribute a when a.Parent is { } p => _nodes.GetValueOrDefault(p) as XdmElement,
                _ => null,
            };
            if (scope != null)
                newPrefix = FreePrefix(scope, newPrefix, ns);
        }

        switch (existing)
        {
            case XdmElement elem:
                var newElem = new XdmElement
                {
                    StringValueResolver = StringValueResolver,
                    Id = elem.Id,
                    Document = elem.Document,
                    Namespace = ns,
                    LocalName = localName,
                    Prefix = keepPrefix ? elem.Prefix : newPrefix,
                    Attributes = elem.Attributes,
                    Children = elem.Children, // original; overrides still tracked separately
                    NamespaceDeclarations = elem.NamespaceDeclarations,
                    TypeAnnotation = elem.TypeAnnotation
                };
                newElem.Parent = elem.Parent;
                Put(node, newElem);
                break;

            case XdmAttribute attr:
                var newAttr = new XdmAttribute
                {
                    Id = attr.Id,
                    Document = attr.Document,
                    Namespace = ns,
                    LocalName = localName,
                    Prefix = keepPrefix ? attr.Prefix : newPrefix,
                    Value = attr.Value,
                    TypeAnnotation = attr.TypeAnnotation,
                    IsId = attr.IsId
                };
                newAttr.Parent = attr.Parent;
                Put(node, newAttr);
                break;

            case XdmProcessingInstruction pi:
                var newPi = new XdmProcessingInstruction
                {
                    Id = pi.Id,
                    Document = pi.Document,
                    Target = localName, // PI target = local name
                    Value = pi.Value
                };
                newPi.Parent = pi.Parent;
                Put(node, newPi);
                break;
        }
    }

    private static string FreePrefix(XdmElement scope, string prefix, NamespaceId ns)
    {
        bool Clashes(string p) => scope.NamespaceDeclarations.Any(b => b.Prefix == p && b.Namespace != ns);
        if (!Clashes(prefix)) return prefix;
        for (var i = 1; ; i++)
        {
            var candidate = $"{prefix}_{i}";
            if (!Clashes(candidate) && !scope.NamespaceDeclarations.Any(b => b.Prefix == candidate))
                return candidate;
        }
    }

    /// <summary>
    /// Allocates a new unique <see cref="NodeId"/> for constructed nodes.
    /// </summary>
    public NodeId AllocateId() => _idSource?.AllocateId() ?? new NodeId(_nextId++);

    /// <inheritdoc />
    void INodeBuilder.RegisterNode(XdmNode node) => AddNode(node);

    /// <inheritdoc />
    public NamespaceId InternNamespace(string uri)
    {
        if (string.IsNullOrEmpty(uri))
            return NamespaceId.None;
        if (_nsToId.TryGetValue(uri, out var id))
            return id;
        // The namespace ids of the store this one's nodes are registered into, as the node ids
        // are: this store's own counter could give a URI an id that store has for another URI.
        id = _idSource?.InternNamespace(uri) ?? new NamespaceId(_nextNsId++);
        _nsToId[uri] = id;
        _idToNs[id] = uri;
        return id;
    }

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1055:URI-like return values should not be strings")]
    public string? GetNamespaceUri(NamespaceId id)
    {
        if (id == NamespaceId.None) return null;
        return _idToNs.GetValueOrDefault(id);
    }

    /// <inheritdoc />
    public IEnumerable<XdmAttribute> GetAttributes(XdmElement element)
    {
        foreach (var attrId in element.Attributes)
        {
            if (GetNode(attrId) is XdmAttribute attr)
                yield return attr;
        }
    }

    /// <summary>
    /// Deep-copies a node and all its descendants into this store, returning the copy's root ID.
    /// The copy has new node IDs and can be mutated without affecting the original.
    /// </summary>
    /// <param name="source">The root node to copy.</param>
    /// <param name="resolveNode">Function to resolve NodeIds to XdmNodes (from the source context).</param>
    /// <returns>The new root node of the deep copy.</returns>
    public XdmNode DeepCopy(XdmNode source, Func<NodeId, XdmNode?> resolveNode)
    {
        var idMap = new Dictionary<NodeId, NodeId>();
        return DeepCopyInternal(source, resolveNode, idMap, parentId: null);
    }

    private XdmNode DeepCopyInternal(
        XdmNode source,
        Func<NodeId, XdmNode?> resolveNode,
        Dictionary<NodeId, NodeId> idMap,
        NodeId? parentId)
    {
        // One call per level of the tree: on a deeply nested one, continue on a fresh stack.
        if (!StackGuard.HasRoom())
            return StackGuard.OnNewStack(() => DeepCopyInternal(source, resolveNode, idMap, parentId));
        var newId = AllocateId();
        idMap[source.Id] = newId;

        XdmNode copy;

        switch (source)
        {
            case XdmDocument doc:
            {
                var newChildren = new List<NodeId>();
                var newDoc = new XdmDocument
                {
                    StringValueResolver = StringValueResolver,
                    Id = newId,
                    Document = new DocumentId(newId.Value), // new document identity
                    Children = newChildren,
                    DocumentElement = null, // set below
                    DocumentUri = null // copies don't retain document URI per spec
                };
                newDoc.Parent = null;
                Put(newId, newDoc);

                NodeId? docElem = null;
                foreach (var childId in doc.Children)
                {
                    var childNode = resolveNode(childId);
                    if (childNode == null) continue;
                    var childCopy = DeepCopyInternal(childNode, resolveNode, idMap, newId);
                    newChildren.Add(childCopy.Id);
                    if (childCopy is XdmElement && docElem == null)
                        docElem = childCopy.Id;
                }

                // We can't set DocumentElement after init, but the children list is what matters
                // for traversal. The store's GetChildren will return the mutable list.
                _childrenOverrides[newId] = newChildren;
                copy = newDoc;
                break;
            }

            case XdmElement elem:
            {
                var newChildren = new List<NodeId>();
                var newAttrs = new List<NodeId>();

                var newElem = new XdmElement
                {
                    StringValueResolver = StringValueResolver,
                    Id = newId,
                    Document = elem.Document,
                    Namespace = elem.Namespace,
                    LocalName = elem.LocalName,
                    Prefix = elem.Prefix,
                    Attributes = newAttrs,
                    Children = newChildren,
                    NamespaceDeclarations = elem.NamespaceDeclarations,
                    TypeAnnotation = elem.TypeAnnotation
                };
                newElem.Parent = parentId;
                Put(newId, newElem);

                // Copy attributes
                foreach (var attrId in elem.Attributes)
                {
                    var attrNode = resolveNode(attrId);
                    if (attrNode is XdmAttribute attr)
                    {
                        var newAttrId = AllocateId();
                        var newAttr = new XdmAttribute
                        {
                            Id = newAttrId,
                            Document = attr.Document,
                            Namespace = attr.Namespace,
                            LocalName = attr.LocalName,
                            Prefix = attr.Prefix,
                            Value = attr.Value,
                            TypeAnnotation = attr.TypeAnnotation,
                            IsId = attr.IsId
                        };
                        newAttr.Parent = newId;
                        Put(newAttrId, newAttr);
                        newAttrs.Add(newAttrId);
                        idMap[attrId] = newAttrId;
                    }
                }

                // Copy children
                foreach (var childId in elem.Children)
                {
                    var childNode = resolveNode(childId);
                    if (childNode == null) continue;
                    var childCopy = DeepCopyInternal(childNode, resolveNode, idMap, newId);
                    newChildren.Add(childCopy.Id);
                }

                // Use the mutable lists directly (they're already set as the init values)
                // but also register overrides for future mutations
                _childrenOverrides[newId] = newChildren;
                copy = newElem;
                break;
            }

            case XdmText text:
            {
                var newText = new XdmText
                {
                    Id = newId,
                    Document = text.Document,
                    Value = text.Value
                };
                newText.Parent = parentId;
                Put(newId, newText);
                copy = newText;
                break;
            }

            case XdmAttribute attr:
            {
                var newAttr = new XdmAttribute
                {
                    Id = newId,
                    Document = attr.Document,
                    Namespace = attr.Namespace,
                    LocalName = attr.LocalName,
                    Prefix = attr.Prefix,
                    Value = attr.Value,
                    TypeAnnotation = attr.TypeAnnotation,
                    IsId = attr.IsId
                };
                newAttr.Parent = parentId;
                Put(newId, newAttr);
                copy = newAttr;
                break;
            }

            case XdmComment comment:
            {
                var newComment = new XdmComment
                {
                    Id = newId,
                    Document = comment.Document,
                    Value = comment.Value
                };
                newComment.Parent = parentId;
                Put(newId, newComment);
                copy = newComment;
                break;
            }

            case XdmProcessingInstruction pi:
            {
                var newPi = new XdmProcessingInstruction
                {
                    Id = newId,
                    Document = pi.Document,
                    Target = pi.Target,
                    Value = pi.Value
                };
                newPi.Parent = parentId;
                Put(newId, newPi);
                copy = newPi;
                break;
            }

            case XdmNamespace ns:
            {
                var newNs = new XdmNamespace
                {
                    Id = newId,
                    Document = ns.Document,
                    Prefix = ns.Prefix,
                    Uri = ns.Uri
                };
                newNs.Parent = parentId;
                Put(newId, newNs);
                copy = newNs;
                break;
            }

            default:
                throw new InvalidOperationException($"Unknown node kind: {source.NodeKind}");
        }

        return copy;
    }

    /// <summary>
    /// Gets a mutable children list for a parent node, creating an override if needed.
    /// </summary>
    private List<NodeId> GetMutableChildren(NodeId parent)
    {
        if (_childrenOverrides.TryGetValue(parent, out var list))
            return list;

        // Create mutable copy from the node's immutable children
        var original = _nodes.TryGetValue(parent, out var node)
            ? node switch
            {
                XdmElement e => e.Children,
                XdmDocument d => d.Children,
                _ => (IReadOnlyList<NodeId>)Array.Empty<NodeId>()
            }
            : Array.Empty<NodeId>();

        list = new List<NodeId>(original);
        _childrenOverrides[parent] = list;
        return list;
    }
}
