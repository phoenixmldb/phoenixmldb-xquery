using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

public class VariableReplacementTests
{
    [Fact]
    public void ReplacesNearestBoundVariableAndLeavesExternalBindingAlone()
    {
        using var context = new QueryExecutionContext(default);
        var name = new QName(NamespaceId.None, "x");
        context.BindVariable(name, 1);
        context.PushScope();
        context.BindVariable(name, 2);

        Assert.True(context.ReplaceVariable(name, 7));
        Assert.Equal(7, context.GetVariable(name));
        context.PopScope();
        Assert.Equal(1, context.GetVariable(name));
        context.SetExternalVariable("external", 3);
        Assert.False(context.ReplaceVariable(new QName(NamespaceId.None, "external"), 4));
    }
}
