using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// The opt-in for a node store that XQuery Update may change. A query's pending updates are
/// applied, when it ends, to the store of each target node (<see cref="XdmNode.Store"/>); a store
/// that implements this interface is changed through it, and a target in a store that does not
/// gives <c>phx:XUDY9001</c> (namespace <c>https://schemas.phoenixml.dev/2026/functions</c>) with
/// nothing changed, in any store.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="XdmDocumentStore"/> (documents it loads and nodes a query constructs) implements it,
/// explicitly, as does the store of a <c>copy</c> clause. A store of documents that must not
/// change in place, such as a database's stored documents, does not implement it: an update of
/// such a node is an error, and <c>copy $c := $node modify ... return $c</c> changes an in-memory
/// copy. A host that loads such a document into an <see cref="XdmDocumentStore"/> marks it with
/// <see cref="XdmDocumentStore.MarkReadOnly"/>, to the same effect for that document.
/// </para>
/// <para>
/// Every target is checked before any change. The engine calls the members only while it applies
/// a list, on one thread.
/// </para>
/// </remarks>
public interface IUpdatableNodeStore
{
    /// <summary>Get a node by its ID.</summary>
    XdmNode? GetNode(NodeId id);

    /// <summary>Add a new node to the store.</summary>
    NodeId AddNode(XdmNode node);

    /// <summary>Remove a node from the store.</summary>
    void RemoveNode(NodeId id);

    /// <summary>Insert a child node at a specific position.</summary>
    void InsertChild(NodeId parent, NodeId child, int position);

    /// <summary>Append a child node as the last child.</summary>
    void AppendChild(NodeId parent, NodeId child);

    /// <summary>Remove a child from its parent.</summary>
    void RemoveChild(NodeId parent, NodeId child);

    /// <summary>Get the children of a node.</summary>
    IReadOnlyList<NodeId> GetChildren(NodeId parent);

    /// <summary>Replace the text value of a node.</summary>
    void SetValue(NodeId node, string value);

    /// <summary>Rename a node (change local name and/or namespace).</summary>
    void RenameNode(NodeId node, string localName, NamespaceId ns);
}

/// <summary>A store that finishes its work once a whole update list is applied (string values, for one).</summary>
internal interface IUpdateBatch
{
    void UpdatesApplied();
}

/// <summary>
/// What a store needs beyond <see cref="IUpdatableNodeStore"/> for attributes and prefixed names:
/// upd:insertAttributes, upd:replaceNode of an attribute, upd:rename with a prefix.
/// </summary>
internal interface IAttributeUpdates
{
    void InsertAttributes(NodeId element, IReadOnlyList<XdmAttribute> attributes);

    bool ReplaceAttribute(NodeId element, NodeId target, IReadOnlyList<XdmAttribute> replacements);

    void RenameNode(NodeId node, string localName, NamespaceId ns, string? newPrefix);
}

/// <summary>
/// Applies a Pending Update List (PUL) to a node store.
/// Per XQuery Update Facility spec §3.4.1, updates are applied
/// atomically in a specific order to prevent conflicts.
/// </summary>
public static class PendingUpdateApplicator
{
    /// <summary>The namespace of PhoeniXML's own error codes.</summary>
    internal const string PhxErrorNamespace = "https://schemas.phoenixml.dev/2026/functions";

    /// <summary>
    /// Applies <paramref name="pul"/> as upd:applyUpdates does (XQUF 3.0 §8.2.3), to the store of each
    /// target node: the node's <see cref="XdmNode.Store"/>, or <see cref="QueryExecutionContext.NodeStore"/>
    /// for a target with none. Every check is made before any store is changed; if one fails, an
    /// <see cref="XQueryRuntimeException"/> is thrown and nothing is changed. On success the list is
    /// empty.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A run of a plan (<see cref="ExecutionPlan.ExecuteAsync"/>) calls this when its items end, unless
    /// <see cref="QueryExecutionContext.DeferPendingUpdates"/> is set. A host that sets it applies the
    /// list itself with this method, for example after it merged the lists of several runs
    /// (<see cref="PendingUpdateList.Merge"/>).
    /// </para>
    /// <para>
    /// The checks: <c>phx:XUDY9001</c> for a target in a store that cannot be updated (one that does not
    /// implement <see cref="IUpdatableNodeStore"/>) or in a document marked read-only
    /// (<see cref="XdmDocumentStore.MarkReadOnly"/>); XUDY0015, XUDY0016 and XUDY0017 for two renames,
    /// replacements or value replacements of one node; XUDY0021 and XUDY0024 for updates whose result
    /// would be invalid or whose namespace bindings conflict; XUDY0031 for two <c>fn:put</c> calls to one
    /// URI, or to one file under two spellings (their authorised paths, with symbolic links resolved,
    /// are the same). They are made over the whole list, whichever stores its targets are in.
    /// </para>
    /// <para>
    /// The order within each store is that of §8.2.3: first insert into, insert attributes, replace
    /// value and rename; then insert before, after, as first and as last; then replace node; then
    /// replace element content; then delete. The <c>fn:put</c> calls come last, after every store.
    /// </para>
    /// <para>
    /// Each <c>fn:put</c> (<see cref="PutPrimitive"/>) is authorised by the context's policy with the
    /// checks, before any store is changed (<c>phx:XUDY9001</c> when it is refused, or without a
    /// policy). After the stores, its node is serialized and given to the policy's
    /// <see cref="Security.ResourcePolicy.ResourceResolver"/> through
    /// <see cref="Security.IResourceResolver.OpenResultDocument"/>, with the URI as the query wrote it
    /// (the <see cref="Uri.OriginalString"/> of <see cref="PutPrimitive.Uri"/>, not normalised by
    /// <see cref="Uri"/>; a path as its <c>file:</c> URI). The policy authorises that same text. When
    /// the resolver returns <c>null</c>, or there is none, the library writes the file.
    /// </para>
    /// <para>
    /// With <see cref="QueryExecutionContext.DeferPendingUpdates"/>, <c>fn:put</c> authorises nothing
    /// when it is called, with or without a policy: this method is the only check. A context with no
    /// <see cref="QueryExecutionContext.ResourcePolicy"/> refuses every put (<c>phx:XUDY9001</c>),
    /// before any store is changed.
    /// </para>
    /// <para>
    /// After the checks, the store of each renamed node is asked for the namespace id of the new
    /// name's URI (<see cref="INodeBuilder.InternNamespace(string)"/>): an id has a meaning only in the
    /// store that gave it. This is done for the whole list, whichever stores its targets are in. A
    /// store that throws then leaves the list as it was: this method has changed no node and written
    /// no <c>fn:put</c>, and the exception goes to the caller. A store that was asked can have
    /// registered the namespace, or changed something of its own. It must not change the list. A name
    /// with no URI keeps its id, and so does a name for a store that is not an
    /// <see cref="INodeBuilder"/>, or is an <see cref="InMemoryUpdatableNodeStore"/>.
    /// </para>
    /// <para>
    /// The list is emptied after that and before the first store is changed. A store that throws
    /// while it is changed (a defect of the store, not an error of the query), a host writer that
    /// throws, or an <c>fn:put</c> the library cannot write (<c>phx:XUDY9001</c>: the file could not be
    /// written, or the host's resolver did not take a URI that is not a file), leaves the changes made
    /// before it; nothing is undone, and the exception goes to the caller.
    /// </para>
    /// <para>
    /// Synchronous and in memory. It has no cancellation token: a host checks its token before and
    /// after the call. Not thread-safe: a store is changed under the same single-thread rule as when
    /// it is read.
    /// </para>
    /// <para>
    /// After the primitives, as upd:applyUpdates says, the text nodes that are then adjacent among
    /// the children of a changed node are merged into one: the first of them, which keeps its id and
    /// takes the concatenated value; the others are removed from the store. An empty text node is
    /// removed too. So <see cref="XdmDocumentStore.NodeCount"/> goes down by one for each removed text
    /// node, and a host that indexes text nodes indexes the children of the changed nodes again.
    /// </para>
    /// <para>
    /// An update that changes the children of a document or element node replaces that node's
    /// instance in an <see cref="XdmDocumentStore"/>: a new <see cref="Xdm.Nodes.XdmDocument"/> or
    /// <see cref="Xdm.Nodes.XdmElement"/> with the same id, and the instance a host held before the
    /// call is not changed. After the call a host gets the node again from the store by its id
    /// (<see cref="XdmDocumentStore.GetNode(NodeId)"/>), or a document by its URI
    /// (<see cref="XdmDocumentStore.ResolveDocument(string)"/>).
    /// </para>
    /// </remarks>
    /// <param name="pul">The pending updates. Empty afterwards, when no check fails and each store gives
    /// the namespace ids it is asked for.</param>
    /// <param name="context">The context of the run that collected the updates, or one like it: its node
    /// store takes the targets of no store, its resource policy authorises the <c>fn:put</c> writes, and
    /// an <c>fn:put</c> node is serialized with it.</param>
    public static void ApplyUpdates(PendingUpdateList pul, QueryExecutionContext context)
    {
        if (!pul.HasUpdates)
            return;
        var content = PrepareContent(pul, target => target.Store switch
        {
            IUpdatableNodeStore own => own,
            null => context.NodeStore as IUpdatableNodeStore,
            _ => null,
        });
        var parents = FindParents(content, target => StoreOf(target, context));
        RequireCompatible(content, context, parents);
        var byStore = new List<(IUpdatableNodeStore Store, PendingUpdateList Updates)>();
        var puts = new List<(PutPrimitive Put, Uri Authorized, Security.ResourcePolicy Policy)>();
        foreach (var primitive in content.Primitives)
        {
            // upd:put changes no node; it is applied last (XQUF 3.0 §8.2.3), and authorised now,
            // before any store is changed.
            if (primitive is PutPrimitive put)
            {
                puts.Add(AuthorizePut(put, context));
                continue;
            }
            var target = primitive.Target as XdmNode;
            var store = target?.Store switch
            {
                IUpdatableNodeStore own => own,
                null => context.NodeStore as IUpdatableNodeStore,
                _ => null,
            };
            if (store is null)
            {
                throw new XQueryRuntimeException("XUDY9001",
                    $"The target of an update{(target is null ? "" : $" ({target.NodeKind} node)")} is in a store that cannot be "
                    + $"updated ({(target?.Store ?? (object?)context.NodeStore)?.GetType().Name ?? "none"}); nothing was changed")
                {
                    ErrorNamespaceUri = PhxErrorNamespace,
                    ErrorPrefix = "phx",
                };
            }
            // A document the host marked read-only (XdmDocumentStore.MarkReadOnly), such as a
            // database's stored document loaded for a query: the store can be updated, its
            // document cannot.
            if (target is not null && store is XdmDocumentStore documents)
                RequireNotReadOnly(target, documents);
            var at = byStore.FindIndex(g => ReferenceEquals(g.Store, store));
            if (at < 0)
            {
                byStore.Add((store, new PendingUpdateList()));
                at = byStore.Count - 1;
            }
            byStore[at].Updates.Add(primitive);
        }
        RequireDistinctFiles(puts);
        // Every store gives its namespace ids before the list is emptied or any store is changed: a
        // store can refuse a namespace.
        var prepared = byStore.Select(g => (g.Store, g.Updates, Renames: RenamesOf(g.Updates, g.Store))).ToList();
        pul.Clear();
        foreach (var (store, updates, renames) in prepared)
            Apply(updates, store, renames, parents);
        foreach (var (put, authorized, policy) in puts)
            ApplyPut(put, authorized, policy, context);
    }

    /// <summary>
    /// <c>phx:XUDY9001</c> when <paramref name="target"/> is in a document the host marked read-only
    /// (<see cref="XdmDocumentStore.MarkReadOnly"/>): through the node's own parents, or through the
    /// parents of the node <paramref name="documents"/> holds under its id, which is the node an update
    /// of the target changes.
    /// </summary>
    private static void RequireNotReadOnly(XdmNode target, XdmDocumentStore documents)
    {
        var readOnly = documents.ReadOnlyDocumentOf(target);
        if (readOnly is null && !documents.HoldsReadOnly(target.Id, out readOnly))
            return;
        throw new XQueryRuntimeException("XUDY9001",
            $"The target of an update ({target.NodeKind} node) is in a read-only document"
            + $"{(readOnly?.DocumentUri is { } uri ? $" ({uri})" : "")}; nothing was changed")
        {
            ErrorNamespaceUri = PhxErrorNamespace,
            ErrorPrefix = "phx",
        };
    }

    /// <summary>
    /// The write of <paramref name="put"/>, authorised by the context's policy when the list is
    /// applied, whoever writes it: a host can apply a list with another context than the run that
    /// made it (the lists of several runs, merged), and with a host resolver <c>fn:put</c> did not
    /// authorise it. <c>phx:XUDY9001</c> without a policy or when the policy refuses it.
    /// </summary>
    private static (PutPrimitive Put, Uri Authorized, Security.ResourcePolicy Policy) AuthorizePut(PutPrimitive put, QueryExecutionContext context)
    {
        if (context.ResourcePolicy is not { } policy)
            throw Functions.PutFunction.Refused($"fn:put to '{put.Uri}' is not allowed: no resource policy allows writing. Nothing was changed.");
        Uri authorized;
        try
        {
            authorized = policy.Authorize(HostText(put.Uri), Security.ResourceAccessKind.WriteDocument);
        }
        catch (Security.ResourceAccessDeniedException e)
        {
            throw Functions.PutFunction.Refused($"fn:put: {e.Message}. Nothing was changed.", e);
        }
        // Without a host resolver only the library can write it, and it writes files.
        if (policy.ResourceResolver is null && !authorized.IsFile)
            throw Functions.PutFunction.Refused($"fn:put can store only to a file, not to '{put.Uri}'. Nothing was changed.");
        return (put, authorized, policy);
    }

    /// <summary>
    /// Two puts to one file (XQUF 3.0 §5.8, XUDY0031) under two spellings, which the check of the
    /// URIs (<see cref="RequireCompatible"/>) cannot see: a symbolic link and the path it leads to.
    /// The authorised file URIs have every link resolved. A put that <c>fn:put</c> did not authorise
    /// (with a host resolver, or when the host applies the list) has the URI as the query wrote it
    /// until now. Without this check the second write replaced the first.
    /// </summary>
    private static void RequireDistinctFiles(List<(PutPrimitive Put, Uri Authorized, Security.ResourcePolicy Policy)> puts)
    {
        if (puts.Count < 2)
            return;
        var files = new Dictionary<string, PutPrimitive>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (put, authorized, _) in puts)
        {
            if (!authorized.IsFile)
                continue;
            // The URIs as the query wrote them, never the authorised path: that would say where a
            // symbolic link leads (ResourcePolicy.Authorize).
            if (files.TryGetValue(authorized.AbsoluteUri, out var first))
                throw new XQueryRuntimeException("XUDY0031",
                    $"fn:put is called twice for one file in one query: '{HostText(first.Uri)}' and '{HostText(put.Uri)}' are the same file. Nothing was changed.");
            files.Add(authorized.AbsoluteUri, put);
        }
    }

    /// <summary>
    /// upd:put: the node, as the other updates of the list left it, serialized with the put's
    /// parameters: given to the host's writer when its resolver takes the URI, else written to the
    /// authorised file.
    /// </summary>
    private static void ApplyPut(PutPrimitive put, Uri authorized, Security.ResourcePolicy policy, QueryExecutionContext context)
    {
        // The node as its store has it now: the object fn:put was given is the node before the
        // other updates of the list were applied.
        var node = put.Target is XdmNode given && given.Store?.GetNode(given.Id) is { } current ? current : put.Target;
        // The parameters as fn:put read them when it was called (it checked them then).
        var text = (string?)Functions.Serialize2Function.SerializeAsync(node, put.ParsedParameters, paramsFromMap: false, context)
            .AsTask().GetAwaiter().GetResult() ?? "";
        // The host's writer, when it takes the URI (null: it does not).
        if (policy.ResourceResolver?.OpenResultDocument(HostText(put.Uri)) is { } writer)
        {
            using (writer)
                writer.Write(text);
            return;
        }
        // A URI the host did not take: the library writes files only.
        if (!authorized.IsFile)
            throw Functions.PutFunction.Refused($"fn:put can store only to a file, not to '{put.Uri}': the host's resolver did not take it.");
        try
        {
            Security.AuthorizedFile.WriteAllText(authorized, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Security.ResourceAccessDeniedException)
        {
            throw Functions.PutFunction.Refused($"fn:put could not store the node at '{put.Uri}': {e.Message}", e);
        }
    }

    /// <summary>
    /// The URI of a put as the host and the policy see it: as the query wrote it, resolved when it
    /// was relative (<see cref="Uri.OriginalString"/>), not as <see cref="Uri.AbsoluteUri"/>
    /// normalises it (escapes of unreserved characters decoded, dot segments removed under an
    /// authority). A path, whose original string is not a URI, is its <c>file:</c> URI.
    /// </summary>
    internal static string HostText(Uri uri)
        => uri.IsAbsoluteUri && uri.OriginalString.StartsWith(uri.Scheme + ":", StringComparison.OrdinalIgnoreCase)
            ? uri.OriginalString
            : uri.AbsoluteUri;

    /// <summary>
    /// The updates of one list must not conflict (XQUF 3.0 upd:mergeUpdates / upd:applyUpdates):
    /// two renames of one node are XUDY0015, two replacements of one node XUDY0016, two
    /// replacements of one node's value (or content) XUDY0017. Without the check the last
    /// rename won, the first replacement won, and the last value won, silently (BUGS.md #128).
    /// </summary>
    /// <param name="pul">The updates.</param>
    /// <param name="context">The context of the run that collected them: the names and the owners of the
    /// nodes that no store holds (the copies of a copy modify expression) are read in its stores.</param>
    /// <param name="parents">The parents of the targets, found before the checks (<see cref="UpdateParents"/>); <c>null</c>:
    /// each node's own Parent.</param>
    internal static void RequireCompatible(PendingUpdateList pul, QueryExecutionContext? context, UpdateParents? parents = null)
    {
        var seen = new HashSet<(Type Kind, object? Store, NodeId Id)>();
        foreach (var primitive in pul.Primitives)
        {
            var code = primitive switch
            {
                RenamePrimitive => "XUDY0015",
                ReplaceNodePrimitive => "XUDY0016",
                ReplaceValuePrimitive => "XUDY0017",
                _ => null,
            };
            if (code is null || primitive.Target is not XdmNode target)
                continue;
            if (!seen.Add((primitive.GetType(), target.Store, target.Id)))
            {
                var what = code switch
                {
                    "XUDY0015" => "renamed",
                    "XUDY0016" => "replaced",
                    _ => "given a new value",
                };
                throw new XQueryRuntimeException(code, $"One {target.NodeKind} node is {what} twice by one query or modify clause");
            }
        }
        RequireDistinctAttributeNames(pul, context, parents);
        RequireCompatibleNamespaceBindings(pul, context, parents);

        // Two puts to one URI (XQUF 3.0 §5.8, upd:mergeUpdates): the URIs are absolute; a file that
        // fn:put authorised (no host resolver) is canonical.
        var putUris = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var put in pul.Primitives.OfType<PutPrimitive>())
        {
            if (!putUris.Add(put.Uri.AbsoluteUri))
                throw new XQueryRuntimeException("XUDY0031", $"fn:put is called twice for '{put.Uri}' in one query");
        }
    }

    /// <summary>
    /// The namespace bindings the updates of one list imply on one element must agree (XQUF 3.0
    /// upd:applyUpdates, XUDY0024): attributes inserted or replaced into it, and its new name or the
    /// new name of one of its attributes. Each expression checks its own against the element's
    /// namespaces (XUDY0023); two expressions could still bind one prefix to two URIs.
    /// </summary>
    private static void RequireCompatibleNamespaceBindings(PendingUpdateList pul, QueryExecutionContext? context, UpdateParents? parents)
    {
        Dictionary<(object? Store, NodeId Id), Dictionary<string, string>>? bindings = null;

        void Bind(XdmElement? owner, (string Prefix, string Uri)? binding)
        {
            if (owner is null || binding is not { } b)
                return;
            bindings ??= [];
            var key = OwnerKey(owner);
            if (!bindings.TryGetValue(key, out var onElement))
                bindings[key] = onElement = new Dictionary<string, string>(StringComparer.Ordinal);
            if (onElement.TryGetValue(b.Prefix, out var other) && other != b.Uri)
                throw UpdateTargets.Conflict("XUDY0024", "The updates", b, other);
            onElement[b.Prefix] = b.Uri;
        }

        foreach (var primitive in pul.Primitives)
        {
            switch (primitive)
            {
                case InsertPrimitive insert when insert.Target is XdmNode target:
                    var owner = insert.Position is InsertPosition.Before or InsertPosition.After ? OwnerOf(target, context, parents) : target as XdmElement;
                    foreach (var attribute in GetSourceNodes(insert.Source).OfType<XdmAttribute>())
                        Bind(owner, UpdateTargets.ImpliedBinding(attribute, context));
                    break;
                case ReplaceNodePrimitive replace when replace.Target is XdmAttribute attribute:
                    foreach (var replacement in GetSourceNodes(replace.Replacement).OfType<XdmAttribute>())
                        Bind(OwnerOf(attribute, context, parents), UpdateTargets.ImpliedBinding(replacement, context));
                    break;
                case RenamePrimitive rename when rename.Target is XdmElement or XdmAttribute:
                    var node = (XdmNode)rename.Target;
                    var uri = rename.NewName.ResolvedNamespace
                        ?? UpdateTargets.NamespaceUriOf(node, rename.NewName.Namespace, context);
                    Bind(node as XdmElement ?? OwnerOf(node, context, parents), UpdateTargets.ImpliedBinding(rename.NewName.Prefix, uri, node is XdmElement));
                    break;
            }
        }
    }

    /// <summary>
    /// The XDM instance the updates give must be valid (XQUF 3.0 upd:applyUpdates, XUDY0021): an
    /// element may not end with two attributes of the same name. Checked on the whole list before
    /// anything changes; the second attribute was added beside the first.
    /// </summary>
    private static void RequireDistinctAttributeNames(PendingUpdateList pul, QueryExecutionContext? context, UpdateParents? parents)
    {
        Dictionary<(object? Store, NodeId Id), (XdmElement Element, HashSet<NodeId> Removed, List<(string Uri, string Local)> Added)>? changes = null;

        void Change(XdmElement? owner, XdmAttribute? removed, IEnumerable<(string Uri, string Local)> added)
        {
            if (owner is null)
                return;
            changes ??= [];
            var key = OwnerKey(owner);
            if (!changes.TryGetValue(key, out var change))
                changes[key] = change = (owner, [], []);
            if (removed is not null)
                change.Removed.Add(removed.Id);
            change.Added.AddRange(added);
        }

        foreach (var primitive in pul.Primitives)
        {
            switch (primitive)
            {
                case InsertPrimitive insert when insert.Target is XdmNode target:
                    var attributes = GetSourceNodes(insert.Source).OfType<XdmAttribute>().ToList();
                    if (attributes.Count > 0)
                        Change(insert.Position is InsertPosition.Before or InsertPosition.After ? OwnerOf(target, context, parents) : target as XdmElement,
                            null, attributes.Select(NameOf).ToList());
                    break;
                case ReplaceNodePrimitive replace when replace.Target is XdmAttribute attribute:
                    Change(OwnerOf(attribute, context, parents), attribute,
                        GetSourceNodes(replace.Replacement).OfType<XdmAttribute>().Select(NameOf).ToList());
                    break;
                case RenamePrimitive rename when rename.Target is XdmAttribute attribute:
                    var uri = rename.NewName.ResolvedNamespace
                        ?? UpdateTargets.NamespaceUriOf(attribute, rename.NewName.Namespace, context);
                    Change(OwnerOf(attribute, context, parents), attribute, [(uri, rename.NewName.LocalName)]);
                    break;
                case DeletePrimitive delete when delete.Target is XdmAttribute attribute:
                    Change(OwnerOf(attribute, context, parents), attribute, []);
                    break;
            }
        }
        if (changes is null)
            return;

        // The attributes the element ends with: its own that no update removes, replaces or renames,
        // and every one the updates add. An element no store holds (a copy) has its attributes in the
        // context's stores; they were not seen, and a second attribute of one name was let through.
        foreach (var (element, removed, added) in changes.Values)
        {
            var names = new HashSet<(string Uri, string Local)>();
            foreach (var id in element.Attributes)
            {
                if (!removed.Contains(id) && NodeIn(element, id, context) is XdmAttribute existing)
                    names.Add(NameOf(existing));
            }
            foreach (var name in added)
            {
                if (!names.Add(name))
                    throw new XQueryRuntimeException("XUDY0021",
                        $"The updates would give the element {element.LocalName} two attributes named "
                        + $"{(name.Uri.Length == 0 ? name.Local : $"Q{{{name.Uri}}}{name.Local}")}; nothing was changed");
            }
        }

        (string Uri, string Local) NameOf(XdmAttribute attribute)
            => (UpdateTargets.NamespaceUriOf(attribute, attribute.Namespace, context), attribute.LocalName);
    }

    /// <summary>
    /// The node <paramref name="id"/> of the tree of <paramref name="from"/>: from the node's own store,
    /// or, for a node no store holds (a copy of a copy modify expression), from the context's stores,
    /// as <see cref="QueryExecutionContext.LoadNode(XdmNode, NodeId)"/> finds it. Read in the node's
    /// store alone, a node with no store had no parent and no attributes, and its updates were not
    /// checked against each other.
    /// </summary>
    private static XdmNode? NodeIn(XdmNode from, NodeId id, QueryExecutionContext? context)
        => from.Store is { } own ? own.GetNode(id) : context?.LoadNode(from, id);

    /// <summary>
    /// The element that holds <paramref name="node"/>, or <c>null</c>. With <paramref name="parents"/>, a node
    /// whose Parent is not set has the parent its store lists (<see cref="UpdateParents"/>).
    /// </summary>
    private static XdmElement? OwnerOf(XdmNode node, QueryExecutionContext? context, UpdateParents? parents)
    {
        var parent = parents is null
            ? (UpdateTargets.HasParent(node) ? node.Parent : null)
            : parents.Of(node, StoreOf(node, context));
        return parent is { } id ? NodeIn(node, id, context) as XdmElement : null;
    }

    /// <summary>The store an update of <paramref name="node"/> changes: its own, or the context's for a node with none.</summary>
    private static IUpdatableNodeStore? StoreOf(XdmNode node, QueryExecutionContext? context) => node.Store switch
    {
        IUpdatableNodeStore own => own,
        null => context?.NodeStore as IUpdatableNodeStore,
        _ => null,
    };

    /// <summary>
    /// The parents of the targets whose parent an update reads (an insert before or after, a delete, a replace
    /// node, a replace value of a text node), found before any check that reads them and before any change:
    /// two parents of one node (<c>phx:XUDY9002</c>) change nothing.
    /// </summary>
    private static UpdateParents FindParents(PendingUpdateList pul, Func<XdmNode, IUpdatableNodeStore?> storeOf)
    {
        var parents = new UpdateParents();
        foreach (var primitive in pul.Primitives)
        {
            if (TargetWhoseParentIsRead(primitive) is { } target)
                parents.Of(target, storeOf(target));
        }
        return parents;
    }

    private static XdmNode? TargetWhoseParentIsRead(UpdatePrimitive primitive) => primitive switch
    {
        InsertPrimitive { Target: XdmNode t, Position: InsertPosition.Before or InsertPosition.After } => t,
        DeletePrimitive { Target: XdmNode t } => t,
        ReplaceNodePrimitive { Target: XdmNode t } => t,
        ReplaceValuePrimitive { Target: XdmText t } => t,
        _ => null,
    };

    /// <summary>
    /// The key of one element in the checks of a list: its store and its id; for an element no store
    /// holds, the element object itself, as the ids of two such trees can be equal.
    /// </summary>
    private static (object? Store, NodeId Id) OwnerKey(XdmElement owner)
        => ((object?)owner.Store ?? owner, owner.Id);

    /// <summary>
    /// Applies a PUL to a node store. Returns the number of primitives applied.
    /// </summary>
    /// <remarks>
    /// Makes none of the checks of <see cref="ApplyUpdates"/> between updates, and does not empty the
    /// list. The content of each insert and replace is made as the update expressions make it, with
    /// their errors (XQTY0105, XUTY0004, XUTY0010, XUTY0011, FOTY0013), before the store is changed.
    /// The store is asked for the namespace ids of the new names, as there, before this method
    /// changes it.
    /// <para>
    /// With an <see cref="XdmDocumentStore"/>, a target in a document the host marked read-only
    /// (<see cref="XdmDocumentStore.MarkReadOnly"/>) raises <c>phx:XUDY9001</c> before the store is
    /// asked for anything, and nothing is changed, as in <see cref="ApplyUpdates"/>.
    /// </para>
    /// </remarks>
    public static int Apply(PendingUpdateList pul, IUpdatableNodeStore store)
    {
        if (!pul.HasUpdates)
            return 0;
        var content = PrepareContent(pul, _ => store);
        var parents = FindParents(content, _ => store);
        if (store is XdmDocumentStore documents)
        {
            foreach (var primitive in content.Primitives)
            {
                if (primitive.Target is XdmNode target)
                    RequireNotReadOnly(target, documents);
            }
        }
        return Apply(content, store, RenamesOf(content, store), parents);
    }

    private static int Apply(PendingUpdateList pul, IUpdatableNodeStore store, List<(RenamePrimitive Rename, NamespaceId Namespace)> renames,
        UpdateParents parents)
    {
        // Before the first write: the content the list adds can be read in full, so that a list it
        // cannot complete changes nothing.
        RequireContentReadable(pul, store);
        // Then the content becomes the store's own (imported, or copied), still before the first
        // write: what can refuse it (an unknown namespace id, a node kind that cannot be copied) is
        // raised while the stored tree is as it was.
        if (store is XdmDocumentStore documents)
            pul = OwnContent(pul, documents);

        var applied = new HashSet<UpdatePrimitive>(ReferenceEqualityComparer.Instance);
        var inserts = pul.Primitives.OfType<InsertPrimitive>().ToList();
        var replaceValues = pul.Primitives.OfType<ReplaceValuePrimitive>().ToList();
        // Read before anything changes: a deleted or replaced node's parent is known from it.
        var changedParents = ParentsWhoseChildrenChange(pul, store, parents);

        // XQUF 3.0 §8.2.3 upd:applyUpdates, in its order. The inserts were applied in the order of
        // the list, so a node inserted as first or as last, or before or after a child, came before
        // a node inserted into the same element by an earlier expression; and the content of an
        // element was replaced before the nodes were inserted into it.
        // 1. upd:insertInto, upd:insertAttributes, upd:replaceValue, upd:rename.
        foreach (var prim in inserts)
        {
            if (ApplyInsertedAttributes(prim, store, parents)) applied.Add(prim);
            if (prim.Position == InsertPosition.Into && ApplyInsert(prim, store, parents)) applied.Add(prim);
        }
        foreach (var prim in replaceValues)
        {
            if (prim.Target is not XdmElement && ApplyReplaceValue(prim, store)) applied.Add(prim);
        }
        foreach (var (prim, ns) in renames)
        {
            if (ApplyRename(prim, ns, store)) applied.Add(prim);
        }

        // 2. upd:insertBefore, upd:insertAfter, upd:insertIntoAsFirst, upd:insertIntoAsLast.
        foreach (var prim in inserts)
        {
            if (prim.Position != InsertPosition.Into && ApplyInsert(prim, store, parents)) applied.Add(prim);
        }

        // 3. upd:replaceNode.
        foreach (var prim in pul.Primitives.OfType<ReplaceNodePrimitive>())
        {
            if (ApplyReplaceNode(prim, store, parents)) applied.Add(prim);
        }

        // 4. upd:replaceElementContent (replace value of node of an element).
        foreach (var prim in replaceValues)
        {
            if (prim.Target is XdmElement && ApplyReplaceValue(prim, store)) applied.Add(prim);
        }

        // 5. upd:delete.
        foreach (var prim in pul.Primitives.OfType<DeletePrimitive>())
        {
            if (ApplyDelete(prim, store, parents)) applied.Add(prim);
        }

        // upd:applyUpdates, after the primitives: "If, as a net result of the above steps, the
        // children property of some node contains adjacent text nodes, these adjacent text nodes are
        // merged into a single text node", and "If ... the children property of some node contains
        // an empty text node, that empty text node is deleted from the children property."
        foreach (var parent in changedParents)
            NormalizeTextChildren(parent, store);

        // A store that defers work until the whole list is applied (string values) does it now,
        // whoever applies the list.
        (store as IUpdateBatch)?.UpdatesApplied();
        return applied.Count;
    }

    /// <summary>
    /// The nodes whose children the primitives of <paramref name="pul"/> can change: the target of an
    /// insert into, as first or as last; the parent of the target of an insert before or after, a
    /// delete, a replace node and a replace value of a text node. In the order of the list, each once.
    /// (A replace element content leaves at most one text child, never empty.)
    /// </summary>
    private static List<NodeId> ParentsWhoseChildrenChange(PendingUpdateList pul, IUpdatableNodeStore store, UpdateParents parents)
    {
        var changed = new List<NodeId>();
        var seen = new HashSet<NodeId>();
        foreach (var primitive in pul.Primitives)
        {
            var parent = primitive switch
            {
                InsertPrimitive { Target: XdmNode target, Position: InsertPosition.Into or InsertPosition.AsFirstInto or InsertPosition.AsLastInto } => target.Id,
                InsertPrimitive { Target: XdmNode target } => parents.Of(target, store),
                DeletePrimitive { Target: XdmNode target and not XdmAttribute } => parents.Of(target, store),
                ReplaceNodePrimitive { Target: XdmNode target and not XdmAttribute } => parents.Of(target, store),
                ReplaceValuePrimitive { Target: XdmText target } => parents.Of(target, store),
                _ => null,
            };
            if (parent is { } id && id != NodeId.None && seen.Add(id))
                changed.Add(id);
        }
        return changed;
    }

    /// <summary>
    /// upd:applyUpdates steps 3 and 4 for the children of <paramref name="parent"/>: each run of
    /// adjacent text nodes is one text node, the FIRST of the run, which keeps its id and takes the
    /// concatenated value (no space between); the others of the run, and a text node whose value is
    /// empty, are removed from the children and from the store. The node identity of the merged node
    /// is implementation-dependent in XQUF; here it is the first one's.
    /// </summary>
    /// <remarks>
    /// A node collected before the primitives that the list then removed is not in the store
    /// (<see cref="IUpdatableNodeStore.GetNode"/> gives <c>null</c>, and
    /// <see cref="IUpdatableNodeStore.GetChildren"/> no children), so nothing is done for it. A node
    /// inside a subtree that a delete or a replace node removed is still in the store, reached from no
    /// document; its text children are merged, which no document shows.
    /// </remarks>
    private static void NormalizeTextChildren(NodeId parent, IUpdatableNodeStore store)
    {
        var children = store.GetChildren(parent).ToList();
        var removed = new List<NodeId>();
        NodeId? first = null;
        System.Text.StringBuilder? value = null;
        var runLength = 0;
        foreach (var child in children)
        {
            if (store.GetNode(child) is XdmText text)
            {
                if (first is null)
                {
                    first = child;
                    value = new System.Text.StringBuilder(text.Value);
                    runLength = 1;
                }
                else
                {
                    value!.Append(text.Value);
                    removed.Add(child);
                    runLength++;
                }
                continue;
            }
            EndRun();
        }
        EndRun();
        foreach (var id in removed)
        {
            store.RemoveChild(parent, id);
            store.RemoveNode(id);
        }

        void EndRun()
        {
            if (first is not { } id)
                return;
            if (value!.Length == 0)
                removed.Add(id);
            else if (runLength > 1)
                store.SetValue(id, value.ToString());
            first = null;
            value = null;
            runLength = 0;
        }
    }

    /// <summary>
    /// The attributes of an insertion go to an element's attributes, not its children
    /// (upd:insertAttributes, phase 1): the target for into / as first / as last, the target's
    /// parent for before / after. BUGS.md #126.
    /// </summary>
    private static bool ApplyInsertedAttributes(InsertPrimitive prim, IUpdatableNodeStore store, UpdateParents parents)
    {
        if (prim.Target is not XdmNode target || store is not IAttributeUpdates attributeStore)
            return false;
        var attributes = GetSourceNodes(prim.Source).OfType<XdmAttribute>().ToList();
        if (attributes.Count == 0)
            return false;
        var owner = prim.Position is InsertPosition.Before or InsertPosition.After ? parents.Of(target, store) : target.Id;
        if (owner is not { } ownerId)
            return false;
        attributeStore.InsertAttributes(ownerId, attributes);
        return true;
    }

    /// <summary>The nodes of an insertion that are not attributes, as children (or siblings) of the target.</summary>
    private static bool ApplyInsert(InsertPrimitive prim, IUpdatableNodeStore store, UpdateParents parents)
    {
        if (prim.Target is not XdmNode target) return false;
        var sourceNodes = GetSourceNodes(prim.Source);
        // A store that takes attributes separately had them in phase 1.
        if (store is IAttributeUpdates)
            sourceNodes = sourceNodes.Where(n => n is not XdmAttribute).ToList();
        if (sourceNodes.Count == 0) return false;

        switch (prim.Position)
        {
            case InsertPosition.Into:
            case InsertPosition.AsLastInto:
                foreach (var node in sourceNodes)
                {
                    var newId = AddChild(store, node, target.Id);
                    store.AppendChild(target.Id, newId);
                }
                return true;

            case InsertPosition.AsFirstInto:
                for (var i = sourceNodes.Count - 1; i >= 0; i--)
                {
                    var newId = AddChild(store, sourceNodes[i], target.Id);
                    store.InsertChild(target.Id, newId, 0);
                }
                return true;

            case InsertPosition.Before:
            case InsertPosition.After:
                if (parents.Of(target, store) is not { } parentId) return false;
                var children = store.GetChildren(parentId);
                var idx = -1;
                for (var i = 0; i < children.Count; i++)
                {
                    if (children[i] == target.Id) { idx = i; break; }
                }
                if (idx < 0) return false;
                var insertIdx = prim.Position == InsertPosition.Before ? idx : idx + 1;
                foreach (var node in sourceNodes)
                {
                    var newId = AddChild(store, node, parentId);
                    store.InsertChild(parentId, newId, insertIdx++);
                }
                return true;
        }

        return false;
    }

    /// <summary>
    /// Content with no store of its own (a host made it) is read in <paramref name="store"/>: its
    /// attributes and descendants are ids of that store. One that the store does not have cannot be
    /// read anywhere; that is FODC0002, raised before any change to the stored tree. (The inserted
    /// element was registered with its child missing, and a later step could fail after the
    /// writes.)
    /// </summary>
    private static void RequireContentReadable(PendingUpdateList pul, IUpdatableNodeStore store)
    {
        foreach (var prim in pul.Primitives)
        {
            var source = prim switch
            {
                InsertPrimitive insert => insert.Source,
                ReplaceNodePrimitive replace => replace.Replacement,
                _ => null,
            };
            if (source is null) continue;
            foreach (var node in GetSourceNodes(source))
            {
                if (node.Store is not null || ReferenceEquals(store.GetNode(node.Id), node))
                    continue;
                var pending = new Stack<XdmNode>();
                pending.Push(node);
                while (pending.Count > 0)
                {
                    IEnumerable<NodeId> ids = pending.Pop() switch
                    {
                        XdmElement e => e.Attributes.Concat(e.Children),
                        XdmDocument d => d.Children,
                        _ => [],
                    };
                    foreach (var id in ids)
                    {
                        var held = store.GetNode(id)
                            ?? throw new XQueryRuntimeException("FODC0002",
                                $"Node {node.Id.Value} ({node.GetType().Name}) has no store, and the target store does not have its descendant or attribute {id.Value}; nothing was changed.");
                        pending.Push(held);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Adds <paramref name="node"/> to <paramref name="store"/> as a child of <paramref name="parent"/>
    /// and returns its id there. The parent is set on the node the store holds, after it is added: a
    /// store copies a node of another store (<see cref="XdmDocumentStore"/>), and that node keeps its
    /// own parent. Set before, it named a node of this store in the other one, and the copy read
    /// the other store's ancestors through it.
    /// </summary>
    private static NodeId AddChild(IUpdatableNodeStore store, XdmNode node, NodeId parent)
    {
        var id = store.AddNode(node);
        (store.GetNode(id) ?? node).Parent = parent;
        return id;
    }

    private static bool ApplyDelete(DeletePrimitive prim, IUpdatableNodeStore store, UpdateParents parents)
    {
        if (prim.Target is not XdmNode target) return false;
        // A node with no parent is not deleted (XQUF 3.0 upd:delete; the delete expression adds no update for
        // it): it was removed from its store, which a host that holds it still reads. A node with a parent
        // leaves its parent's children first, also when its Parent was not set; it was removed from the
        // store while the parent still listed it.
        if (parents.Of(target, store) is not { } parent)
            return false;
        store.RemoveChild(parent, target.Id);
        store.RemoveNode(target.Id);
        return true;
    }

    private static bool ApplyReplaceNode(ReplaceNodePrimitive prim, IUpdatableNodeStore store, UpdateParents parents)
    {
        if (prim.Target is not XdmNode target) return false;
        if (parents.Of(target, store) is not { } parentId) return false;

        // An empty replacement is allowed (upd:replaceNode takes "zero or more" nodes): the
        // target is removed. It used to be treated as nothing to do.
        var replacements = GetSourceNodes(prim.Replacement);

        // An attribute is not among its parent's children: replace it in the parent's
        // attributes. BUGS.md #126.
        if (target is XdmAttribute && store is IAttributeUpdates attributeStore)
            return attributeStore.ReplaceAttribute(parentId, target.Id, replacements.OfType<XdmAttribute>().ToList());

        var children = store.GetChildren(parentId);
        var idx = -1;
        for (var i = 0; i < children.Count; i++)
        {
            if (children[i] == target.Id) { idx = i; break; }
        }
        if (idx < 0) return false;

        // Remove old node
        store.RemoveChild(parentId, target.Id);
        store.RemoveNode(target.Id);

        // Insert replacements at same position
        foreach (var node in replacements)
        {
            var newId = AddChild(store, node, parentId);
            store.InsertChild(parentId, newId, idx++);
        }

        return true;
    }

    private static bool ApplyReplaceValue(ReplaceValuePrimitive prim, IUpdatableNodeStore store)
    {
        if (prim.Target is not XdmNode target) return false;
        store.SetValue(target.Id, prim.Value?.ToString() ?? "");
        return true;
    }

    private static bool ApplyRename(RenamePrimitive prim, NamespaceId ns, IUpdatableNodeStore store)
    {
        if (prim.Target is not XdmNode target) return false;
        if (store is IAttributeUpdates attributeStore)
            attributeStore.RenameNode(target.Id, prim.NewName.LocalName, ns, prim.NewName.Prefix);
        else
            store.RenameNode(target.Id, prim.NewName.LocalName, ns);
        return true;
    }

    /// <summary>The renames of <paramref name="pul"/>, each with the namespace id of its new name in
    /// <paramref name="store"/>.</summary>
    private static List<(RenamePrimitive Rename, NamespaceId Namespace)> RenamesOf(PendingUpdateList pul, IUpdatableNodeStore store)
        => pul.Primitives.OfType<RenamePrimitive>().Select(rename => (rename, NamespaceIn(store, rename.NewName))).ToList();

    /// <summary>
    /// The id that <paramref name="store"/> has for the namespace of a new name, found by its URI. The
    /// id in the name is that of the query's store, or none when the query has no store that builds
    /// nodes: in another store it was another namespace, or none. A name with no URI keeps its id, and
    /// so does a name for a store that builds no nodes. An <see cref="InMemoryUpdatableNodeStore"/>
    /// keeps it too: its nodes keep the ids of the store they were copied from, and an id it gives
    /// itself could be one of those.
    /// </summary>
    private static NamespaceId NamespaceIn(IUpdatableNodeStore store, PhoenixmlDb.Core.QName name)
    {
        if (name.ResolvedNamespace is not { } uri || store is InMemoryUpdatableNodeStore || store is not INodeBuilder builder)
            return name.Namespace;
        return uri.Length == 0 ? NamespaceId.None : builder.InternNamespace(uri);
    }

    /// <summary>
    /// <paramref name="pul"/> with the content of each insert and replace made as the update
    /// expressions make it, or the list itself when nothing is to be made. A host builds a list with
    /// the methods of <see cref="PendingUpdateList"/>, which take any item: an atomic value, an array,
    /// a nested sequence and a document node reached the store as they were, and every item that is
    /// not a node was dropped with no error. XQUF 3.0 §5.1 (insert) and §5.3.1 (replace node) evaluate
    /// the content "as though it were an enclosed expression in an element constructor (see Rule 1e in
    /// Section 3.9.1.3)", and a document node in it is replaced by its children; §5.3.2 (replace value
    /// of) evaluates the new value "as though it were the content expression of a text node
    /// constructor" (XQuery 3.1 §3.9.3.4), and "If Step 1 did not construct a text node, let $string be
    /// a zero-length string." A query's update expressions have done this already
    /// (<see cref="UpdateTargets.AsElementContent"/>, which also replaces a document node by its
    /// children, before the content is copied), and their lists are returned unchanged: a list of nodes
    /// with no document node among them.
    /// </summary>
    /// <param name="pul">The list.</param>
    /// <param name="storeOf">The store of a target node, in which a text node of atomic values gets its id.</param>
    private static PendingUpdateList PrepareContent(PendingUpdateList pul, Func<XdmNode, IUpdatableNodeStore?> storeOf)
    {
        PendingUpdateList? result = null;
        for (var i = 0; i < pul.Primitives.Count; i++)
        {
            var primitive = pul.Primitives[i];
            var prepared = primitive switch
            {
                InsertPrimitive insert when insert.Target is XdmNode target => PrepareInsert(insert, storeOf(target)),
                ReplaceNodePrimitive replace when replace.Target is XdmNode target => PrepareReplaceNode(replace, target, storeOf(target)),
                ReplaceValuePrimitive value when value.Value is not string => new ReplaceValuePrimitive { Target = value.Target, Value = TextValue(value.Value) },
                _ => primitive,
            };
            if (result is null && !ReferenceEquals(prepared, primitive))
            {
                result = new PendingUpdateList();
                for (var j = 0; j < i; j++)
                    result.Add(pul.Primitives[j]);
            }
            result?.Add(prepared);
        }
        return result ?? pul;
    }

    // XQUF 3.0 §5.1: "If the insertion sequence contains an attribute node following a node that is
    // not an attribute node, a type error is raised [err:XUTY0004]."
    private static UpdatePrimitive PrepareInsert(InsertPrimitive insert, IUpdatableNodeStore? store)
    {
        var content = ElementContent(insert.Source, store, out var changed);
        var other = false;
        foreach (var node in content)
        {
            if (node is not XdmAttribute)
                other = true;
            else if (other)
                throw new XQueryRuntimeException("XUTY0004",
                    "The content of an insert has an attribute node after a node that is not an attribute; nothing was changed");
        }
        return changed ? new InsertPrimitive { Target = insert.Target, Source = ToSequence(content), Position = insert.Position } : insert;
    }

    // XQUF 3.0 §5.3.1: an attribute is replaced by attributes only (XUTY0011), any other node by
    // nodes that are not attributes (XUTY0010).
    private static UpdatePrimitive PrepareReplaceNode(ReplaceNodePrimitive replace, XdmNode target, IUpdatableNodeStore? store)
    {
        var content = ElementContent(replace.Replacement, store, out var changed);
        if (target is XdmAttribute)
        {
            if (content.Exists(static n => n is not XdmAttribute))
                throw new XQueryRuntimeException("XUTY0011",
                    "An attribute node is replaced by a node that is not an attribute; nothing was changed");
        }
        else if (content.Exists(static n => n is XdmAttribute))
        {
            throw new XQueryRuntimeException("XUTY0010",
                $"A {target.NodeKind} node is replaced by an attribute node; nothing was changed");
        }
        return changed ? new ReplaceNodePrimitive { Target = replace.Target, Replacement = ToSequence(content) } : replace;
    }

    private static object?[] ToSequence(List<XdmNode> nodes) => [.. nodes];

    /// <summary>
    /// The content of an insert or replace as nodes (XQuery 3.1 §3.9.1.3, rule 1e): arrays are
    /// flattened; a function item, a map among them, is XQTY0105; each run of adjacent atomic values is
    /// one text node, the values cast to strings with a single space between them; a document node is
    /// its children. <paramref name="changed"/> is false when the content is a node, or a sequence of
    /// nodes, none of them a document node: the content of a query's update expression.
    /// </summary>
    private static List<XdmNode> ElementContent(object? source, IUpdatableNodeStore? store, out bool changed)
    {
        var nodes = new List<XdmNode>();
        if (source is XdmNode single and not XdmDocument)
        {
            changed = false;
            nodes.Add(single);
            return nodes;
        }
        if (source is object?[] members && Array.TrueForAll(members, static m => m is XdmNode and not XdmDocument))
        {
            changed = false;
            foreach (var member in members)
                nodes.Add((XdmNode)member!);
            return nodes;
        }
        changed = true;
        System.Text.StringBuilder? text = null;
        Expand(source);
        Flush();
        return nodes;

        void Expand(object? item)
        {
            switch (item)
            {
                case null:
                    return;
                case object?[] sequence:
                    foreach (var member in sequence)
                        Expand(member);
                    return;
                case List<object?> array:
                    foreach (var member in array)
                        Expand(member);
                    return;
                case XdmDocument document:
                    Flush();
                    foreach (var child in document.Children)
                        nodes.Add(ChildOf(document, child, store));
                    return;
                case XdmNode node:
                    Flush();
                    nodes.Add(node);
                    return;
                default:
                    ElementConstructorOperator.RejectFunctionItemContent(item);
                    if (text is null)
                        text = new System.Text.StringBuilder();
                    else
                        text.Append(' ');
                    text.Append(Functions.ConcatFunction.XQueryStringValue(item));
                    return;
            }
        }

        void Flush()
        {
            if (text is null)
                return;
            nodes.Add(NewText(text.ToString(), store));
            text = null;
        }
    }

    // A child of a document node in the content: in the document's store, or, for a document no store
    // holds (a host made it), in the target store, where its other content is read (RequireContentReadable).
    private static XdmNode ChildOf(XdmDocument document, NodeId child, IUpdatableNodeStore? store)
        => (document.Store is { } own ? own.GetNode(child) : store?.GetNode(child))
            ?? throw new XQueryRuntimeException("FODC0002",
                $"The document node {document.Id.Value} in the content of an update cannot be read: its store does not have its child {child.Value}; nothing was changed.");

    // A text node of atomic values, with an id of the target store. It is not registered there: the
    // store registers it when it is placed, so a list that is refused leaves nothing in the store.
    private static XdmText NewText(string value, IUpdatableNodeStore? store)
    {
        NodeId id;
        if (store is INodeBuilder builder)
            id = builder.AllocateId();
        else if (store is null)
            id = NodeId.None; // No store: the update is refused (phx:XUDY9001) before anything is placed.
        else
            throw new InvalidOperationException(
                $"The content of an update has atomic values, and the target's store ({store.GetType().Name}) cannot give an id to their text node; nothing was changed.");
        return new XdmText { Id = id, Document = new DocumentId(0), Value = value };
    }

    /// <summary>
    /// The new value of a replace value of node: the value atomized, each atomic value cast to a
    /// string, joined with a single space (XQUF 3.0 §5.3.2, XQuery 3.1 §3.9.3.4); a zero-length string
    /// for the empty sequence. A function item, a map among them, has no typed value (FOTY0013). The
    /// value was written with <see cref="object.ToString"/>: an array or a sequence became its type's name.
    /// </summary>
    private static string TextValue(object? value)
    {
        var parts = new List<string>();
        Add(value);
        return string.Join(' ', parts);

        void Add(object? item)
        {
            switch (item)
            {
                case null:
                    return;
                case string s:
                    parts.Add(s);
                    return;
                case object?[] sequence:
                    foreach (var member in sequence)
                        Add(member);
                    return;
                case List<object?> array:
                    foreach (var member in array)
                        Add(member);
                    return;
                case XdmNode node:
                    parts.Add(node.StringValue);
                    return;
                case XQueryFunction or IDictionary<object, object?>:
                    throw new XQueryRuntimeException("FOTY0013",
                        $"The new value of a replace value of node contains a function item ({item.GetType().Name}), which has no typed value; nothing was changed");
                default:
                    parts.Add(Functions.ConcatFunction.XQueryStringValue(item));
                    return;
            }
        }
    }

    /// <summary>
    /// <paramref name="pul"/> with the content of each insert and replace made the store's own before
    /// the first write (<see cref="IUpdatableNodeStore.AddNode"/>: a node of another store imported, an
    /// element or document of no store copied, any other node registered). It was made so during the
    /// writes, and a refusal there came after the stored tree had changed. The writes add the same
    /// nodes again, which the store then holds, and only link them.
    /// </summary>
    /// <remarks>
    /// Inserted and replacing nodes are copies (XQUF 3.0 §5.1, §5.3). A node the store holds under the
    /// content node's id is linked as it is only when it is free: it has no parent, it is not a document
    /// node, it is not in a document the host marked read-only, and the list uses its id once. Otherwise
    /// the content node is copied first (<see cref="CopyContent"/>): linked as it was, it left its
    /// parent's tree, or a second use moved it again.
    /// </remarks>
    private static PendingUpdateList OwnContent(PendingUpdateList pul, XdmDocumentStore documents)
    {
        IUpdatableNodeStore store = documents;
        var used = new HashSet<NodeId>();
        var result = new PendingUpdateList();
        foreach (var primitive in pul.Primitives)
        {
            result.Add(primitive switch
            {
                InsertPrimitive insert => new InsertPrimitive { Target = insert.Target, Source = Owned(insert.Source), Position = insert.Position },
                ReplaceNodePrimitive replace => new ReplaceNodePrimitive { Target = replace.Target, Replacement = Owned(replace.Replacement) },
                _ => primitive,
            });
        }
        return result;

        object?[] Owned(object source) => [.. GetSourceNodes(source).Select(n => store.GetNode(store.AddNode(Free(n))) ?? n)];

        // The content node itself, or a copy of it when the node held under its id is not free.
        XdmNode Free(XdmNode node)
        {
            if (node.Store is not null && !ReferenceEquals(node.Store, documents))
                return node;
            var firstUse = used.Add(node.Id);
            if (documents.GetNode(node.Id) is not { } held)
                return firstUse ? node : CopyContent(node, documents);
            var free = firstUse && held is not XdmDocument && !UpdateTargets.HasParent(held)
                && !documents.HoldsReadOnly(held.Id, out _);
            return free ? node : CopyContent(node, documents);
        }
    }

    /// <summary>
    /// A copy of the content node <paramref name="node"/> in <paramref name="documents"/>: new ids, no
    /// parent; an element with its attributes and descendants.
    /// </summary>
    private static XdmNode CopyContent(XdmNode node, XdmDocumentStore documents)
    {
        if (node is XdmAttribute attribute)
        {
            var copy = new XdmAttribute
            {
                Id = documents.AllocateNodeId(),
                Document = attribute.Document,
                Namespace = attribute.Namespace,
                LocalName = attribute.LocalName,
                Prefix = attribute.Prefix,
                Value = attribute.Value,
                TypeAnnotation = attribute.TypeAnnotation,
                IsId = attribute.IsId,
                IsIdRef = attribute.IsIdRef,
            };
            documents.RegisterNode(copy);
            return copy;
        }
        var id = ElementConstructorOperator.DeepCopyNode(node, documents, node.Document, parentId: null);
        return documents.GetNode(id) ?? node;
    }

    private static List<XdmNode> GetSourceNodes(object source)
    {
        var nodes = new List<XdmNode>();
        if (source is XdmNode node)
            nodes.Add(node);
        else if (source is object?[] arr)
            foreach (var item in arr)
                if (item is XdmNode n)
                    nodes.Add(n);
        return nodes;
    }
}
