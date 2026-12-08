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

public sealed class PIConstructorOperator : PhysicalOperator
{
    public string? DirectTarget { get; init; }
    public PhysicalOperator? TargetOperator { get; init; }
    public required PhysicalOperator ContentOperator { get; init; }

    public override async IAsyncEnumerable<object?> ExecuteAsync(QueryExecutionContext context)
    {
        QueryExecutionContext.Trace(context, this);
        var target = await EvaluateTargetAsync(DirectTarget, TargetOperator, context).ConfigureAwait(false);

        // Evaluate content
        var sb = new StringBuilder();
        await foreach (var item in ContentOperator.ExecuteGuarded(context))
        {
            if (item != null)
            {
                if (sb.Length > 0)
                    StringLengthLimit.Append(context, sb, " ", "A processing-instruction constructor");
                var atomized = context.AtomizeWithNodes(item);
                StringLengthLimit.Append(context, sb, Functions.ConcatFunction.XQueryStringValue(atomized), "A processing-instruction constructor");
            }
        }

        // Per XQuery §3.7.3.5: leading whitespace in computed PI content is stripped
        var value = sb.ToString().TrimStart();
        // XQDY0026: PI content must not contain '?>'
        if (value.Contains("?>"))
            throw new XQueryRuntimeException("XQDY0026",
                "Processing instruction content must not contain '?>'");

        var store = NodeConstruction.RequireBuilder(context, "A processing-instruction constructor", "processing-instruction node");
        var pi = new XdmProcessingInstruction
        {
            Id = store.AllocateId(),
            Document = new DocumentId(0),
            Target = target,
            Value = value
        };
        store.RegisterNode(pi);
        yield return pi;
    }

    /// <summary>
    /// The target a processing instruction constructor's name gives (XQuery 3.1 §3.9.3.5), with its
    /// errors. It is also the new name of a processing instruction in a rename expression (XQUF 3.0
    /// §5.4).
    /// </summary>
    internal static async ValueTask<string> EvaluateTargetAsync(string? directTarget, PhysicalOperator? targetOperator, QueryExecutionContext context)
    {
        // Determine target
        var target = directTarget;
        if (target == null && targetOperator != null)
        {
            int count = 0;
            await foreach (var item in targetOperator.ExecuteGuarded(context))
            {
                if (count == 0)
                {
                    var atomized = context.AtomizeWithNodes(item);
                    // Per XQuery §3.7.3.5: the computed name must be xs:string, xs:untypedAtomic,
                    // or xs:NCName. Other types (xs:anyURI, xs:duration, etc.) raise XPTY0004.
                    // XsTypedString is a string subtype (xs:NCName and the like), which a
                    // validated node's typed value can be (QT3 Constr-comppi-compname-8).
                    if (atomized != null && atomized is not string
                        && atomized is not Xdm.XsUntypedAtomic && atomized is not Xdm.XsTypedString)
                    {
                        throw new XQueryRuntimeException("XPTY0004",
                            $"Processing instruction name must be xs:string or xs:untypedAtomic, got {atomized.GetType().Name}");
                    }
                    target = atomized?.ToString()?.Trim() ?? "";
                }
                count++;
                if (count > 1)
                    throw new XQueryRuntimeException("XPTY0004",
                        "Processing instruction name must be a single atomic value");
            }
            if (count == 0)
                throw new XQueryRuntimeException("XPTY0004",
                    "Processing instruction name cannot be an empty sequence");
        }
        target ??= "";
        // XQDY0064: PI target cannot be 'xml' (case-insensitive) per XQuery 3.1 §3.7.3.5
        if (target.Equals("xml", StringComparison.OrdinalIgnoreCase))
            throw new XQueryRuntimeException("XQDY0064", "Processing instruction target cannot be 'xml'");
        if (target.Contains(':'))
            throw new XQueryRuntimeException("XQDY0041",
                $"Processing instruction target '{target}' cannot contain ':'");
        try { System.Xml.XmlConvert.VerifyNCName(target); }
        catch
        {
            throw new XQueryRuntimeException("XQDY0041",
                $"Processing instruction target '{target}' is not a valid NCName");
        }

        return target;
    }
}
