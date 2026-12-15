using System.Collections.Concurrent;
using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// <see cref="XdmTreeOrdinals.NextHostOrdinal"/>: a tree ordinal for a host's store that no
/// other store or tree of the process is given.
/// </summary>
public class HostTreeOrdinalTests
{
    private const ulong ConstructedBit = 1UL << 63;

    [Fact]
    public void A_host_ordinal_is_not_zero_and_sorts_before_constructed_trees()
    {
        for (var i = 0; i < 100; i++)
        {
            var ordinal = XdmTreeOrdinals.NextHostOrdinal();
            ordinal.Should().NotBe(0UL);
            (ordinal & ConstructedBit).Should().Be(0UL);
        }
    }

    [Fact]
    public void Host_ordinals_taken_at_once_on_several_threads_differ_from_each_other_and_from_the_ordinals_of_stores()
    {
        var host = new ConcurrentBag<ulong>();
        var stores = new ConcurrentBag<ulong>();
        Parallel.For(0, 8, worker =>
        {
            for (var i = 0; i < 500; i++)
            {
                host.Add(XdmTreeOrdinals.NextHostOrdinal());
                if (i % 50 == 0)
                {
                    // A store's parsed tree and its construction epoch.
                    var store = new XdmDocumentStore();
                    stores.Add(store.LoadFromString("<r/>").TreeOrdinal);
                    var constructed = new Xdm.Nodes.XdmText { Id = store.AllocateNodeId(), Document = new Core.DocumentId(0), Value = "t" };
                    store.RegisterNode(constructed);
                    stores.Add(constructed.TreeOrdinal);
                }
            }
        });

        host.Should().OnlyHaveUniqueItems();
        host.Should().HaveCount(8 * 500);
        host.Intersect(stores).Should().BeEmpty();
        host.Should().NotContain(0UL);
        host.Should().OnlyContain(o => (o & ConstructedBit) == 0);
    }

    [Fact]
    public void A_host_ordinal_sorts_among_parsed_trees_by_when_it_was_taken()
    {
        var before = new XdmDocumentStore().LoadFromString("<r/>").TreeOrdinal;
        var host = XdmTreeOrdinals.NextHostOrdinal();
        var after = new XdmDocumentStore().LoadFromString("<r/>").TreeOrdinal;

        host.Should().BeGreaterThan(before);
        host.Should().BeLessThan(after);
    }
}
