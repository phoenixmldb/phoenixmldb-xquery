using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Analysis;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The walks over a copied tree keep their order and the nodes' properties: the replaced nodes are
/// registered in document order, and for unused namespaces each element comes after its children.
/// </summary>
public class ConstructorTreeWalkTests
{
    private static readonly DocumentId s_document = new(1);
    private static readonly NamespaceId s_namespace = new(150);

    private sealed class RecordingBuilder : INodeBuilder
    {
        private readonly Dictionary<NodeId, XdmNode> _nodes = [];
        private readonly Dictionary<string, NamespaceId> _namespaces = [];
        private ulong _lastId = 1000;

        public RecordingBuilder(params XdmNode[] nodes)
        {
            foreach (var node in nodes)
                _nodes[node.Id] = node;
        }

        public List<ulong> Registered { get; } = [];

        public XdmNode? GetNode(NodeId nodeId) => _nodes.GetValueOrDefault(nodeId);

        public string? GetNamespaceUri(NamespaceId id) => _namespaces.FirstOrDefault(n => n.Value == id).Key;

        public IEnumerable<XdmAttribute> GetAttributes(XdmElement element) => element.Attributes.Select(GetNode).OfType<XdmAttribute>();

        public NodeId AllocateId() => new(++_lastId);

        public void RegisterNode(XdmNode node)
        {
            Registered.Add(node.Id.Value);
            _nodes[node.Id] = node;
        }

        public NamespaceId InternNamespace(string uri)
        {
            if (!_namespaces.TryGetValue(uri, out var id))
                _namespaces[uri] = id = new NamespaceId(200 + (uint)_namespaces.Count);
            return id;
        }

        public XdmElement ElementOf(ulong id) => (XdmElement)_nodes[new NodeId(id)];

        public XdmAttribute AttributeOf(ulong id) => (XdmAttribute)_nodes[new NodeId(id)];

        public string Prefixes(ulong id) => string.Join(",", ElementOf(id).NamespaceDeclarations.Select(b => b.Prefix));
    }

    private static NodeId[] Ids(params ulong[] ids) => [.. ids.Select(i => new NodeId(i))];

    private static XdmElement Element(ulong id, NodeId[]? children = null, NodeId[]? attributes = null,
        NamespaceBinding[]? declarations = null, XdmTypeName? type = null, ulong? parent = null,
        XdmNode.XdmStringValueResolver? value = null)
        => new()
        {
            Id = new NodeId(id), Document = s_document, Namespace = s_namespace, LocalName = $"e{id}", Prefix = "e",
            Children = children ?? [], Attributes = attributes ?? [], NamespaceDeclarations = declarations ?? [],
            TypeAnnotation = type ?? XdmTypeName.Untyped, StringValueResolver = value,
            Parent = parent is { } p ? new NodeId(p) : null,
        };

    private static XdmAttribute Attribute(ulong id, ulong parent, string prefix = "a")
        => new()
        {
            Id = new NodeId(id), Document = s_document, Namespace = s_namespace, LocalName = $"a{id}", Prefix = prefix,
            Value = $"v{id}", TypeAnnotation = XdmTypeName.XsString, IsId = true, Parent = new NodeId(parent),
        };

    private static XdmText Text(ulong id, string value) => new() { Id = new NodeId(id), Document = s_document, Value = value };

    private static void ShouldHaveTheSameNameAndLinks(XdmElement actual, XdmElement original)
    {
        actual.Should().NotBeSameAs(original);
        actual.Id.Should().Be(original.Id);
        actual.Document.Should().Be(original.Document);
        actual.Namespace.Should().Be(original.Namespace);
        actual.LocalName.Should().Be(original.LocalName);
        actual.Prefix.Should().Be(original.Prefix);
        actual.Parent.Should().Be(original.Parent);
        actual.Attributes.Should().BeSameAs(original.Attributes);
        actual.Children.Should().BeSameAs(original.Children);
    }

    [Fact]
    public void Types_are_stripped_in_document_order()
    {
        var root = Element(1, Ids(3, 6), Ids(2), [new("n", s_namespace)], XdmTypeName.AnyType, parent: 99);
        root.BaseUri = "urn:base";
        var builder = new RecordingBuilder(root, Attribute(2, parent: 1),
            Element(3, Ids(5), Ids(4), type: XdmTypeName.AnyType, parent: 1), Attribute(4, parent: 3),
            Element(5, type: XdmTypeName.AnyType, parent: 3), Element(6, type: XdmTypeName.AnyType, parent: 1));

        ElementConstructorOperator.StripTypeAnnotations(new NodeId(1), builder);

        builder.Registered.Should().Equal(1, 2, 3, 4, 5, 6);
        foreach (var id in new ulong[] { 1, 3, 5, 6 })
            builder.ElementOf(id).TypeAnnotation.Should().Be(XdmTypeName.Untyped);
        ShouldHaveTheSameNameAndLinks(builder.ElementOf(1), root);
        builder.ElementOf(1).NamespaceDeclarations.Should().BeSameAs(root.NamespaceDeclarations);
        builder.ElementOf(1).BaseUri.Should().Be("urn:base");
        foreach (var (id, parent) in new (ulong, ulong)[] { (2, 1), (4, 3) })
        {
            var attribute = builder.AttributeOf(id);
            attribute.TypeAnnotation.Should().Be(XdmTypeName.UntypedAtomic);
            attribute.Document.Should().Be(s_document);
            attribute.Namespace.Should().Be(s_namespace);
            attribute.LocalName.Should().Be($"a{id}");
            attribute.Prefix.Should().Be("a");
            attribute.Value.Should().Be($"v{id}");
            attribute.IsId.Should().BeTrue();
            attribute.Parent.Should().Be(new NodeId(parent));
        }
    }

    [Fact]
    public void A_node_that_is_not_an_element_is_not_changed()
    {
        var builder = new RecordingBuilder(Text(1, "t"));

        ElementConstructorOperator.StripTypeAnnotations(new NodeId(1), builder);

        builder.Registered.Should().BeEmpty();
    }

    [Fact]
    public void Inherited_namespaces_are_added_in_document_order_and_an_own_binding_stays()
    {
        NamespaceBinding[] own = [new("n", s_namespace)];
        var third = Element(3, Ids(4, 5), Ids(8), type: XdmTypeName.AnyType, parent: 1);
        var builder = new RecordingBuilder(
            Element(1, Ids(3, 6)), third, Attribute(8, parent: 3), Element(4, declarations: own, parent: 3),
            Element(5, Ids(7), parent: 3), Element(7, parent: 5), Element(6, parent: 1));

        ElementConstructorOperator.ApplyCopyNamespacesMode(new NodeId(1), builder, CopyNamespacesMode.PreserveInherit,
            new Dictionary<string, string> { ["n"] = "urn:n" });

        // The descendants in document order, then the root of the copy
        builder.Registered.Should().Equal(3, 5, 7, 6, 1);
        var inherited = new NamespaceBinding("n", builder.InternNamespace("urn:n"));
        foreach (var id in new ulong[] { 1, 3, 5, 6, 7 })
            builder.ElementOf(id).NamespaceDeclarations.Should().Equal(inherited);
        builder.ElementOf(4).NamespaceDeclarations.Should().BeSameAs(own);
        ShouldHaveTheSameNameAndLinks(builder.ElementOf(3), third);
        builder.ElementOf(3).TypeAnnotation.Should().Be(XdmTypeName.AnyType);
    }

    [Fact]
    public void Unused_namespaces_are_stripped_after_the_children_and_a_used_one_stays_on_each_ancestor()
    {
        NamespaceBinding[] all = [new("p", s_namespace), new("q", new NamespaceId(151)), new("xml", NamespaceId.Xml)];
        var third = Element(3, Ids(5), declarations: all, type: XdmTypeName.AnyType, parent: 1);
        var builder = new RecordingBuilder(
            Element(1, Ids(3, 6), declarations: all), third,
            Element(5, attributes: Ids(4), declarations: all, parent: 3), Attribute(4, parent: 5, prefix: "p"),
            Element(6, declarations: all, parent: 1));

        ElementConstructorOperator.ApplyCopyNamespacesMode(new NodeId(1), builder, CopyNamespacesMode.NoPreserveInherit);

        // Each element after its children, then the root of the copy again
        builder.Registered.Should().Equal(5, 3, 6, 1, 1);
        foreach (var id in new ulong[] { 1, 3, 5 })
            builder.Prefixes(id).Should().Be("p,xml");
        builder.Prefixes(6).Should().Be("xml");
        ShouldHaveTheSameNameAndLinks(builder.ElementOf(3), third);
        builder.ElementOf(3).TypeAnnotation.Should().Be(XdmTypeName.AnyType);
    }

    [Fact]
    public void A_string_value_has_the_text_in_order_and_reads_the_children_of_an_empty_value()
    {
        var resolved = 0;
        var builder = new RecordingBuilder(
            Text(1, "a"), Element(2, Ids(3, 4, 6, 7)), Text(3, "b"),
            Element(4, Ids(5), value: _ => { resolved++; return ""; }), Text(5, "c"),
            Element(6), Text(7, "d"),
            Element(8, Ids(9), value: _ => "e"), Text(9, "not read"),
            Text(10, "f"));

        // The first call asks the resolver for element 4's empty value. The second has it in the element.
        for (var call = 1; call <= 2; call++)
            ElementConstructorOperator.ComputeStringValueFromChildren(Ids(1, 2, 8, 10), builder).Should().Be("abcdef");
        resolved.Should().Be(1);
    }
}
