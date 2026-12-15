using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;

namespace PhoenixmlDb.XQuery.Functions;

/// <summary>
/// fn:id($arg as xs:string*) as element()* — returns elements with matching ID attributes
/// using the context item's document tree.
/// </summary>
public sealed class IdFunction : XQueryFunction
{
    public override QName Name => new(FunctionNamespaces.Fn, "id");
    public override XdmSequenceType ReturnType => new()
    {
        ItemType = ItemType.Element,
        Occurrence = Occurrence.ZeroOrMore
    };
    public override IReadOnlyList<FunctionParameterDef> Parameters =>
    [
        new() { Name = new QName(NamespaceId.None, "arg"), Type = new XdmSequenceType
            { ItemType = ItemType.String, Occurrence = Occurrence.ZeroOrMore } }
    ];

    public override ValueTask<object?> InvokeAsync(
        IReadOnlyList<object?> arguments,
        Ast.ExecutionContext context)
    {
        var contextItem = context.ContextItem;
        // The node a lookup is relative to must be a node: an atomic context item is XPTY0004
        // (F&O 3.1 §14.5.2). FODC0001 is for a node whose tree has no document root (QT3 fn-id-2).
        if (contextItem is not null and not XdmNode)
            throw context.Error("XPTY0004", "fn:id requires the context item to be a node");
        var (doc, store) = TreeOf(contextItem as XdmNode, context.NodeStore);
        if (doc == null || store == null)
            throw context.Error("FODC0001", "FODC0001: No context document for fn:id");

        return ValueTask.FromResult<object?>(FindElementsById(arguments[0], doc, store));
    }

    /// <summary>
    /// The document of the tree of <paramref name="node"/> and the store to read that tree in: the
    /// node's own store, or, for a node no store holds, <paramref name="contextStore"/>. The tree
    /// was read in the context's store: a node of another store found another tree, or none, and
    /// with no context store a node of a store had no document (FODC0001).
    /// </summary>
    internal static (XdmDocument? Document, INodeStore? Store) TreeOf(XdmNode? node, INodeStore? contextStore)
    {
        if (node is null)
            return (null, null);
        var store = NodeNamespaces.StoreOf(node, contextStore);
        var current = node;
        while (current is not XdmDocument)
        {
            if (store is null || current.Parent is not { } parent || parent == NodeId.None)
                return (null, store);
            current = store.GetNode(parent);
            if (current is null)
                return (null, store);
        }
        return ((XdmDocument)current, store);
    }

    /// <summary>
    /// Finds elements whose ID attributes match the given IDREFS values, or whose
    /// own content is xs:ID-typed with matching value (fn:id semantics).
    /// </summary>
    internal static object?[] FindElementsById(object? arg, XdmDocument doc, INodeStore store)
    {
        var idValues = new HashSet<string>(StringComparer.Ordinal);
        CollectIdValues(arg, idValues, store);
        if (idValues.Count == 0)
            return Array.Empty<object?>();

        var results = new List<object?>();
        WalkForIds(doc, idValues, results, store, returnParent: false);
        return results.ToArray();
    }

    /// <summary>
    /// Finds elements whose ID attributes match, or whose CHILD element has xs:ID-typed
    /// content with matching value (fn:element-with-id semantics). When the match is on a
    /// child element's xs:ID content, returns the PARENT element (the one containing the ID child).
    /// </summary>
    internal static object?[] FindElementsWithId(object? arg, XdmDocument doc, INodeStore store)
    {
        var idValues = new HashSet<string>(StringComparer.Ordinal);
        CollectIdValues(arg, idValues, store);
        if (idValues.Count == 0)
            return Array.Empty<object?>();

        var results = new List<object?>();
        WalkForIds(doc, idValues, results, store, returnParent: true);
        return results.ToArray();
    }

    /// <summary>
    /// Whitespace characters used to tokenize IDREFS values per XML spec (space, tab, CR, LF).
    /// </summary>
    private static readonly char[] WhitespaceChars = [' ', '\t', '\r', '\n'];

    internal static void CollectIdValues(object? arg, HashSet<string> ids, INodeProvider? nodeProvider = null)
    {
        if (arg == null)
            return;
        // Any member of the string family: an atomized IDREFS attribute arrives as one
        // xs:untypedAtomic holding several IDREFs, and each of them is looked up.
        if (StringArgument.AsString(arg) is { } s)
        {
            foreach (var part in s.Split(WhitespaceChars, StringSplitOptions.RemoveEmptyEntries))
                ids.Add(part);
        }
        else if (arg is object?[] arr)
        {
            foreach (var item in arr)
                CollectIdValues(item, ids, nodeProvider);
        }
        else if (arg is IEnumerable<object?> seq)
        {
            foreach (var item in seq)
                CollectIdValues(item, ids, nodeProvider);
        }
        else if (arg is XdmNode node)
        {
            // Storage-deserialized element/document nodes carry a NULL precomputed string value;
            // walk the provider to compute their string value, mirroring fn:string() (#163).
            // The node's text is read in its own store; it was read in the store of the tree searched.
            var owner = NodeNamespaces.StoreOf(node, nodeProvider as INodeStore) ?? nodeProvider;
            var str = node switch
            {
                XdmElement elem => Execution.QueryExecutionContext.ComputeElementStringValue(elem, owner),
                XdmDocument doc => Execution.QueryExecutionContext.ComputeDocumentStringValue(doc, owner),
                _ => node.StringValue,
            };
            foreach (var part in str.Split(WhitespaceChars, StringSplitOptions.RemoveEmptyEntries))
                ids.Add(part);
        }
        else
        {
            ids.Add(arg.ToString()!);
        }
    }

    /// <summary>
    /// An attribute named xml:id (in the XML namespace) whose value is an NCName: an xml:id whose
    /// value is not one is not an ID (QT3 fn-id-25), as the attribute constructor decides.
    /// </summary>
    private static bool IsXmlId(XdmAttribute attr) =>
        attr.LocalName == "id" && (attr.Namespace == NamespaceId.Xml || attr.Prefix == "xml")
        && AttributeConstructorOperator.IsValidNCName(attr.Value);

    private static void WalkForIds(XdmNode node, HashSet<string> ids, List<object?> results,
        INodeStore store, bool returnParent)
    {
        if (node is XdmElement elem)
        {
            bool added = false;

            // Match on an ID attribute: xs:ID-typed, or named xml:id, which is an ID whatever
            // the IsId flag says (xml:id 1.0). A host store can return xml:id with IsId false.
            foreach (var attr in store.GetAttributes(elem))
            {
                if ((attr.IsId || IsXmlId(attr)) && ids.Contains(attr.Value))
                {
                    results.Add(elem);
                    added = true;
                    break;
                }
            }

            // Match on element's own xs:ID-typed content (fn:id semantics).
            // For fn:element-with-id (returnParent=true), the element matches via its CHILD's
            // xs:ID content instead — handled in the child-walk below.
            if (!added && !returnParent && elem.IsIdContent)
            {
                // The typed value of an xs:ID element is the tokenized string content.
                // A singleton xs:ID value with internal whitespace wouldn't be a valid NCName,
                // so we check the trimmed full string. Compute via the store (an INodeProvider)
                // so storage-deserialized elements (NULL StringValue) resolve correctly (#163).
                var v = Execution.QueryExecutionContext.ComputeElementStringValue(elem, store).Trim();
                if (ids.Contains(v))
                {
                    results.Add(elem);
                    added = true;
                }
            }

            // For fn:element-with-id, check direct children for xs:ID-typed content.
            if (!added && returnParent)
            {
                foreach (var childId in elem.Children)
                {
                    if (store.GetNode(childId) is XdmElement childElem &&
                        childElem.IsIdContent)
                    {
                        var v = Execution.QueryExecutionContext.ComputeElementStringValue(childElem, store).Trim();
                        if (ids.Contains(v))
                        {
                            results.Add(elem);
                            added = true;
                            break;
                        }
                    }
                }
            }

            // Recurse into children
            foreach (var childId in elem.Children)
            {
                var child = store.GetNode(childId);
                if (child != null)
                    WalkForIds(child, ids, results, store, returnParent);
            }
        }
        else if (node is XdmDocument doc)
        {
            foreach (var childId in doc.Children)
            {
                var child = store.GetNode(childId);
                if (child != null)
                    WalkForIds(child, ids, results, store, returnParent);
            }
        }
    }
}
