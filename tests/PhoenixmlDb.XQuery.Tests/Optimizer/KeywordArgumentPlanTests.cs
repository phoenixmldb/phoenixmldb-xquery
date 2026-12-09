using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Functions;
using PhoenixmlDb.XQuery.Optimizer;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Optimizer;

/// <summary>
/// A call with keyword arguments (<c>abs(arg := $a)</c>) is planned in positional order, and the
/// call itself is left as it was written.
/// </summary>
public sealed class KeywordArgumentPlanTests
{
    private static readonly QName Abs = new(FunctionNamespaces.Fn, "abs");

    private static FunctionCallExpression AbsOf(XQueryExpression value) => new()
    {
        Name = Abs,
        Arguments = [new KeywordArgument { Name = "arg", Value = value }],
    };

    [Fact]
    public void Planning_a_keyword_call_leaves_the_call_as_written()
    {
        var call = AbsOf(new IntegerLiteral { Value = -2L });
        var written = call.Arguments;

        new QueryOptimizer().CreatePhysicalPlan(
            call, new OptimizationContext { Container = default, FunctionLibrary = FunctionLibrary.Standard });

        call.Arguments.Should().BeSameAs(written, because: "planning leaves the call as written");
        call.Arguments.Should().ContainSingle().Which.Should().BeOfType<KeywordArgument>();
    }

    [Fact]
    public void A_binding_that_uses_another_only_in_a_keyword_argument_stays_after_it()
    {
        // $a is the costly binding; $b reads $a only inside a keyword argument.
        var aBinding = new ForBinding
        {
            Variable = new QName(NamespaceId.None, "a"),
            Expression = new PathExpression
            {
                IsAbsolute = true,
                Steps = new List<StepExpression>
                {
                    new()
                    {
                        Axis = Axis.Descendant,
                        NodeTest = new NameTest { LocalName = "x" },
                        Predicates = new List<XQueryExpression>(),
                    },
                },
            },
        };
        var call = AbsOf(new VariableReference { Name = new QName(NamespaceId.None, "a") });
        call.ResolvedFunction = FunctionLibrary.Standard.Resolve(Abs, 1);
        var bBinding = new ForBinding { Variable = new QName(NamespaceId.None, "b"), Expression = call };
        var costs = new CostModel(new DefaultContainerStatistics());
        var container = new ContainerId(1);
        var planner = new QueryOptimizer();
        var context = new OptimizationContext { Container = container };
        costs.EstimateCost(planner.CreatePhysicalPlan(bBinding.Expression, context), container).Should().BeLessThan(
            costs.EstimateCost(planner.CreatePhysicalPlan(aBinding.Expression, context), container),
            because: "by cost alone $b would come first, so only the use of $a keeps it second");

        var reordered = new FlworJoinReorderer(costs).Reorder(new[] { aBinding, bBinding }, container);

        reordered.Select(b => b.Variable.LocalName).Should().Equal(
            ["a", "b"], because: "a keyword argument that reads $a is a use of $a");
    }
}
