using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The names in sequence types are tested by local name AND namespace, everywhere a sequence type
/// is tested: instance of, treat as, typed for bindings, declared function results, the members
/// and values of arrays and maps, and function signatures. An unprefixed element name in XQuery
/// is in the default element namespace, or in no namespace. Several of these tested the local
/// name only, or nothing, or read the namespace of nested values without a resolver.
/// </summary>
public class TypeTestNameRuleTests
{
    private const string Ns = "declare namespace p = 'urn:p'; declare namespace q = 'urn:q'; ";

    private static async Task<string> RunAsync(string query)
    {
        try
        {
            var store = new XdmDocumentStore();
            var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
            var compiled = engine.Compile(query);
            if (!compiled.Success)
                return "ERR " + compiled.Errors[0].Code;
            var items = new List<string>();
            await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!))
                items.Add(item?.ToString() ?? "");
            return string.Join(" ", items);
        }
        catch (XQueryRuntimeException e)
        {
            return "ERR " + e.ErrorCode;
        }
        catch (PhoenixmlDb.XQuery.Functions.XQueryException e)
        {
            return "ERR " + e.ErrorCode;
        }
        catch (PhoenixmlDb.XQuery.Parser.XQueryParseException e)
        {
            return "ERR " + e.ErrorCode;
        }
    }

    // Each row: the query, and its result by the rule (an error as "ERR code").
    [Theory]
    // Values in arrays and maps (their names were read without a resolver).
    [InlineData(Ns + "string(array { <q:a xmlns:q='urn:q'/> } instance of array(element(p:a)))", "false")]
    [InlineData(Ns + "string(map { 1: <q:a xmlns:q='urn:q'/> } instance of map(xs:integer, element(p:a)))", "false")]
    [InlineData(Ns + "string(array { <p:a xmlns:p='urn:p'/> } instance of array(element(p:a)))", "true")]
    // treat as and typed for (only the element's local name was tested, no attribute name).
    [InlineData(Ns + "name(<q:a xmlns:q='urn:q'/> treat as element(p:a))", "ERR XPDY0050")]
    [InlineData(Ns + "name(<p:a xmlns:p='urn:p'/> treat as element(p:a))", "p:a")]
    [InlineData("string(<a x='1'/>/@x treat as attribute(y))", "ERR XPDY0050")]
    [InlineData("string(<a x='1'/>/@x treat as attribute(x))", "1")]
    [InlineData("count(document { <a/> } treat as document-node(element(b)))", "ERR XPDY0050")]
    [InlineData("count(document { <a/> } treat as document-node(element(a)))", "1")]
    [InlineData(Ns + "for $e as element(p:a) in <q:a xmlns:q='urn:q'/> return 1", "ERR XPTY0004")]
    // Declared function results (local names only).
    [InlineData(Ns + "declare function local:f() as element(p:a) { <q:a xmlns:q='urn:q'/> }; count(local:f())", "ERR XPTY0004")]
    [InlineData(Ns + "declare function local:f() as element(p:a) { <p:a xmlns:p='urn:p'/> }; count(local:f())", "1")]
    [InlineData("declare function local:h() as document-node(element(b)) { document { <a/> } }; count(local:h())", "ERR XPTY0004")]
    // An unprefixed element name: the default element namespace, or none.
    [InlineData("string(<x xmlns='urn:a'/> instance of element(x))", "false")]
    [InlineData("string(<x/> instance of element(x))", "true")]
    [InlineData("declare default element namespace 'urn:a'; string(<x/> instance of element(x))", "true")]
    [InlineData("declare default element namespace 'urn:a'; string(<x xmlns=''/> instance of element(x))", "false")]
    [InlineData("string(document { <x xmlns='urn:a'/> } instance of document-node(element(x)))", "false")]
    // Function signatures: a named type needs the same name AND namespace.
    [InlineData(Ns + "declare function local:f($e as element(p:a)) as xs:integer { 1 }; "
        + "string(local:f#1 instance of function(element(q:a)) as xs:integer)", "false")]
    [InlineData(Ns + "declare function local:f($e as element(p:a)) as xs:integer { 1 }; "
        + "string(local:f#1 instance of function(element(p:a)) as xs:integer)", "true")]
    [InlineData(Ns + "declare function local:g($e as element(*)) as xs:integer { 1 }; "
        + "string(local:g#1 instance of function(element(p:a)) as xs:integer)", "true")]
    // Maps, arrays and functions in treat as and typed for (only the kind was tested).
    [InlineData("count([1, 'a'] treat as array(xs:integer))", "ERR XPDY0050")]
    [InlineData("count(map { 1: 'a' } treat as map(xs:integer, xs:integer))", "ERR XPDY0050")]
    [InlineData("count([1, 2] treat as array(xs:integer))", "1")]
    [InlineData("for $a as array(xs:integer) in [1, 'a'] return 1", "ERR XPTY0004")]
    // An undeclared prefix in a sequence type is XPST0081, as in a path's kind test.
    [InlineData("string(<a/> instance of element(zz:a))", "ERR XPST0081")]
    [InlineData("string(<a x='1'/>/@x instance of attribute(zz:x))", "ERR XPST0081")]
    [InlineData("declare namespace zz = 'urn:z'; string(<zz:a xmlns:zz='urn:z'/> instance of element(zz:a))", "true")]
    public async Task A_sequence_type_tests_the_name_and_the_namespace(string query, string expected)
        => (await RunAsync(query)).Should().Be(expected);

    [Fact]
    public async Task An_element_whose_store_does_not_know_its_namespace_id_is_FODC0002()
    {
        var store = new XdmDocumentStore();
        var element = new XdmElement
        {
            Id = new NodeId(900_001),
            Document = new DocumentId(900),
            Namespace = new NamespaceId(987_654),
            LocalName = "a",
            Prefix = "z",
            Attributes = [],
            Children = [],
            NamespaceDeclarations = [],
        };
        element.AttachStore(store);
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile("declare namespace p = 'urn:p'; declare variable $n external; string($n instance of element(p:a))");
        compiled.Success.Should().BeTrue();
        using var context = engine.CreateContext();
        context.SetExternalVariable("n", element);

        var act = async () =>
        {
            await foreach (var _ in compiled.ExecutionPlan!.ExecuteAsync(context))
            {
            }
        };

        (await act.Should().ThrowAsync<XQueryRuntimeException>()).Which.ErrorCode.Should().Be("FODC0002");
    }

    [Fact]
    public async Task A_document_whose_element_its_store_cannot_read_does_not_pass_an_element_test()
    {
        var store = new XdmDocumentStore();
        var document = new XdmDocument
        {
            Id = new NodeId(900_002),
            Document = new DocumentId(901),
            Children = [new NodeId(900_003)],
            DocumentElement = new NodeId(900_003),
            DocumentElementLocalName = "a",
        };
        document.AttachStore(new StoreThatReadsNothing());
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile("declare variable $d external; string($d instance of document-node(element(a)))");
        compiled.Success.Should().BeTrue();
        using var context = engine.CreateContext();
        context.SetExternalVariable("d", document);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);

        string.Concat(items.Select(i => i?.ToString())).Should().Be("false");
    }

    private sealed class StoreThatReadsNothing : IXdmNodeStore
    {
        public XdmNode? GetNode(NodeId id) => null;

        public string? GetNamespaceUri(NamespaceId id) => null;

        public bool TryGetNamespaceId(string uri, out NamespaceId id)
        {
            id = NamespaceId.None;
            return false;
        }
    }

    [Fact]
    public void A_hand_built_type_with_no_namespace_still_matches_any_namespace()
    {
        var store = new XdmDocumentStore();
        var document = store.LoadFromString("<a xmlns='urn:x'/>");
        var a = store.GetNode(document.DocumentElement!.Value)!;
        var type = new XdmSequenceType { ItemType = ItemType.Element, Occurrence = Occurrence.ExactlyOne, ElementName = "a" };

        TypeCastHelper.MatchesType([a], type, namespaceResolver: id => ((INodeStore)store).GetNamespaceUri(id)).Should().BeTrue();
    }
}
