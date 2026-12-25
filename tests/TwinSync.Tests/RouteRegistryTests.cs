using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace TwinSync.Tests;

public sealed class RouteRegistryTests
{
    [Fact]
    public void Snapshot_RemainsStableAfterRegistryChanges()
    {
        var registry = new RouteRegistry<object>();
        var first = new object();
        var second = new object();
        Assert.True(registry.TryAdd("first", first));

        var snapshot = registry.Snapshot();
        Assert.True(registry.TryAdd("second", second));
        Assert.True(registry.TryRemove("first", first, out _));

        Assert.Single(snapshot);
        Assert.Same(first, snapshot[0].Value);
        var remaining = registry.Snapshot();
        Assert.Single(remaining);
        Assert.Same(second, remaining[0].Value);
    }

    [Fact]
    public void TryRemove_RejectsStaleFaultForNewRouteOnSameDevice()
    {
        var registry = new RouteRegistry<object>();
        var staleRoute = new object();
        var currentRoute = new object();
        Assert.True(registry.TryAdd("device", currentRoute));

        Assert.False(registry.TryRemove("device", staleRoute, out var removed));

        Assert.Null(removed);
        Assert.True(registry.TryGetValue("device", out var current));
        Assert.Same(currentRoute, current);
    }

    [Fact]
    public async Task ConcurrentSnapshotsAndRemovals_DoNotThrow()
    {
        var registry = new RouteRegistry<object>();
        var values = Enumerable.Range(0, 100).Select(_ => new object()).ToArray();
        for (int i = 0; i < values.Length; i++)
            Assert.True(registry.TryAdd(i.ToString(), values[i]));

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
                _ = registry.Snapshot().Length;
        }));

        var writer = Task.Run(() =>
        {
            for (int i = 0; i < values.Length; i++)
                registry.TryRemove(i.ToString(), values[i], out _);
        });

        await Task.WhenAll(readers.Append(writer));
        Assert.Empty(registry.Snapshot());
    }
}
