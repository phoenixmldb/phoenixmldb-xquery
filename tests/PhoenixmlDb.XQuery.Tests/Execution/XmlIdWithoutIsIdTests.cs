using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// An attribute named xml:id is an ID whatever its IsId flag says (xml:id 1.0; fn:id and
/// fn:element-with-id find the element). A host store can hand back such an attribute with
/// IsId false, as a node read back from storage does; fn:id then found nothing.
/// </summary>
public class XmlIdWithoutIsIdTests
{
    // A loaded tree whose xml:id attribute is replaced in the store by one with IsId false,
    // and whose plain attribute named id stays what it is: not an ID.
    private static (XdmDocumentStore Store, XdmDocument Document) TreeWithoutIsId()
    {
        var store = new XdmDocumentStore();
        var document = store.LoadFromString("<r><e xml:id='a'/><f id='b'/></r>", "urn:test:xmlid");
        var root = (XdmElement)store.GetNode(document.DocumentElement!.Value)!;
        var e = (XdmElement)store.GetNode(root.Children[0])!;
        var a = (XdmAttribute)store.GetNode(e.Attributes[0])!;
        a.IsId.Should().BeTrue("the parser flags xml:id; the test clears it");
        var cleared = new XdmAttribute
        {
            Id = a.Id, Document = a.Document,
            Namespace = a.Namespace, LocalName = a.LocalName, Prefix = a.Prefix, Value = a.Value,
            TypeAnnotation = a.TypeAnnotation, IsId = false, IsIdRef = a.IsIdRef,
        };
        cleared.Parent = a.Parent;
        cleared.TreeOrdinal = a.TreeOrdinal;
        store.RegisterNode(cleared);
        ((XdmAttribute)store.GetNode(a.Id)!).IsId.Should().BeFalse();
        return (store, document);
    }

    private static async Task<string> RunAsync(string query)
    {
        var (store, document) = TreeWithoutIsId();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile("declare variable $d external; " + query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        using var context = engine.CreateContext();
        context.SetExternalVariable("d", document);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return string.Join(" ", items.Select(i => i?.ToString()));
    }

    [Theory]
    [InlineData("string-join(id('a', $d) ! name(), ' ')", "e")]
    [InlineData("string-join($d/id('a') ! name(), ' ')", "e")]
    [InlineData("string-join(element-with-id('a', $d) ! name(), ' ')", "e")]
    public async Task An_xml_id_attribute_with_IsId_false_is_an_ID(string query, string expected)
    {
        (await RunAsync(query)).Should().Be(expected);
    }

    [Theory]
    [InlineData("count(id('b', $d))")]
    [InlineData("count(element-with-id('b', $d))")]
    public async Task An_attribute_named_id_in_no_namespace_is_still_not_an_ID(string query)
    {
        (await RunAsync(query)).Should().Be("0");
    }

    // QT3 fn-id-25: an xml:id whose value is not an NCName is not an ID (the constructor leaves
    // IsId false for it), so the attribute's name alone does not make it one.
    [Theory]
    [InlineData("let $c := document { <s><t xml:id='789x'>x</t></s> } return count($c/id('789x'))", "0")]
    [InlineData("let $c := document { <s><t xml:id='789x'>x</t></s> } return count(element-with-id('789x', $c))", "0")]
    [InlineData("let $c := document { <s><t xml:id=' a1 '>x</t></s> } return count($c/id('a1'))", "1")]
    public async Task An_xml_id_whose_value_is_not_an_NCName_is_not_an_ID(string query, string expected)
    {
        (await RunAsync(query)).Should().Be(expected);
    }

    // What a constructed xml:id attribute is, unchanged by the fn:id fix: its value is trimmed,
    // an invalid value raises no error, and IsId is true only for a valid one.
    [Theory]
    [InlineData("<t xml:id=' a1 '/>/@xml:id", "a1", true)]
    [InlineData("<t xml:id='789x'/>/@xml:id", "789x", false)]
    public async Task A_constructed_xml_id_attribute_is_trimmed_and_is_an_ID_only_when_valid(string query, string value, bool isId)
    {
        var store = new XdmDocumentStore();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        using var context = engine.CreateContext();
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);

        var attribute = items.Should().ContainSingle().Which.Should().BeOfType<XdmAttribute>().Subject;
        attribute.Value.Should().Be(value);
        attribute.IsId.Should().Be(isId);
        (await RunAsync($"string({query})")).Should().Be(value);
    }
}
