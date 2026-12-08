using System.Numerics;
using System.Text;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xdm.Serialization;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Functions;
using PhoenixmlDb.XQuery.Optimizer;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// Named function reference: fn:name#arity
/// </summary>
public sealed class NamedFunctionRefOperator : PhysicalOperator
{
    public required QName Name { get; init; }
    public required int Arity { get; init; }

    public override async IAsyncEnumerable<object?> ExecuteAsync(QueryExecutionContext context)
    {
        QueryExecutionContext.Trace(context, this);
        await Task.CompletedTask;
        var func = context.Functions.Resolve(Name, Arity)
            ?? Functions.SchemaTypeConstructorFunction.TryCreate(Name, Arity, context);
        if (func == null)
            throw new XQueryRuntimeException("XPST0017", $"Function {Name.LocalName}#{Arity} not found");
        func = func.BindCreationContext(context);

        // Per XPath 3.1 §3.1.6, a named function reference to a context-dependent function
        // captures the focus of its host expression at creation time. Wrap these so the
        // captured focus is restored on each invocation. This applies both to arity-0
        // functions (e.g., fn:name#0) and arity-1 functions that implicitly use the
        // context node (e.g., fn:lang#1, fn:id#1, fn:element-with-id#1).
        if (IsContextCaptureFunction(Name))
        {
            object? capturedItem;
            int capturedPos = 1, capturedSize = 1;
            try
            {
                capturedItem = context.ContextItem;
                capturedPos = context.Position;
                capturedSize = context.Last;
            }
            catch (XQueryRuntimeException) { capturedItem = QueryExecutionContext.AbsentFocus; }
            yield return new ContextBoundFunctionRef(func, capturedItem, context.StaticBaseUri, capturedPos, capturedSize).MadeIn(context.ModuleLocation);
            yield break;
        }

        // fn:function-lookup#2 and fn:function-lookup#1 must capture the static context
        // (static base URI, focus) at the point where the named reference is created,
        // so that a later invocation via the reference uses that captured context when
        // resolving the target function and constructing the returned context-dependent
        // function item. Without this, a reference escaping its defining module loses
        // the module's base URI.
        if ((Name.Namespace == FunctionNamespaces.Fn || Name.Prefix == "fn" || Name.Prefix == null)
            && Name.LocalName == "function-lookup")
        {
            object? capturedItem;
            int capturedPos = 1, capturedSize = 1;
            try
            {
                capturedItem = context.ContextItem;
                capturedPos = context.Position;
                capturedSize = context.Last;
            }
            catch (XQueryRuntimeException) { capturedItem = QueryExecutionContext.AbsentFocus; }
            yield return new ContextBoundFunctionRef(func, capturedItem, context.StaticBaseUri, capturedPos, capturedSize).MadeIn(context.ModuleLocation);
            yield break;
        }

        // A named function reference always has a fixed arity. Wrap variadic functions so
        // they expose the requested arity (and IsVariadic=false) regardless of whether the
        // requested arity equals the variadic minimum.
        if (func.IsVariadic)
            func = new VariadicFunctionRefItem(func, Arity);

        // A reference to a function that loads a resource keeps the static context of where it
        // was made (XPath 3.1 §3.1.6): the base URI a relative location resolves against, and
        // the module the load is made by. Called from another module, doc#1 resolved against
        // that module's base URI and was reported to the host as that module's load.
        if (IsResourceFunction(Name))
            func = new ModuleBoundFunctionRef(func, context.StaticBaseUri, context.ModuleLocation);
        yield return func;
    }

    internal static bool IsResourceFunction(QName name)
    {
        if (name.Namespace != FunctionNamespaces.Fn && name.Prefix != "fn" && name.Prefix != null)
            return false;
        return name.LocalName is "doc" or "doc-available" or "document" or "collection" or "uri-collection"
            or "unparsed-text" or "unparsed-text-lines" or "unparsed-text-available" or "json-doc"
            or "parse-xml" or "parse-xml-fragment" or "load-xquery-module" or "transform" or "resolve-uri";
    }

    internal static bool IsContextCaptureFunction(QName name)
    {
        if (name.Namespace != FunctionNamespaces.Fn && name.Prefix != "fn" && name.Prefix != null)
            return false;
        return name.LocalName is "name" or "local-name" or "namespace-uri" or "node-name"
            or "string" or "data" or "number" or "normalize-space" or "string-length"
            or "base-uri" or "document-uri" or "nilled"
            or "root" or "path" or "generate-id" or "has-children" or "position" or "last"
            or "static-base-uri"
            // Arity-1 functions that use context node implicitly (e.g., fn:lang#1, fn:id#1, fn:element-with-id#1)
            or "lang" or "id" or "idref" or "element-with-id"
            // XSLT's accumulator functions read the context node too; a reference such as
            // ../accumulator-before#1 binds the parent (XSLT 3.0 §18.2.2, W3C accumulator-062).
            or "accumulator-before" or "accumulator-after";
    }
}
