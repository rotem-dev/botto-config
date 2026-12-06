using System.Runtime.CompilerServices;
using ConfigurationService.Client.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace ConfigurationService.Client.Tests;

/// <summary>What a pair leaves behind when its host goes away.</summary>
public sealed class LifetimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disposing_the_host_releases_the_pair(bool stopFirst)
    {
        var h = await Harness.RunningAsync();
        var runtime = h.Runtime();
        var view = h.Pairs.GetConfiguration("");
        var reloads = 0;
        ChangeToken.OnChange(view.GetReloadToken, () => Interlocked.Increment(ref reloads));
        runtime.Provider.Signal();
        Assert.Equal(1, reloads);
        Assert.True(ClientMetrics.Reports(runtime));

        if (stopFirst) await h.Host.StopAsync();
        h.Host.Dispose();

        Assert.False(ClientMetrics.Reports(runtime));
        runtime.Provider.Signal();
        Assert.Equal(1, reloads);   // the pair's own configuration root is disposed
        runtime.Dispose();          // a second disposal and a late stop do nothing
        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Wait.For(() => h.Server.Current.Disposed, "the end of the change stream");
    }

    [Fact]
    public async Task The_metrics_do_not_keep_a_pair_of_a_host_that_is_never_built()
    {
        var pair = RegisterAndForget();
        await Wait.For(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return !pair.IsAlive;
        }, "the collection of the abandoned pair");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RegisterAndForget()
    {
        var h = new Harness().Add();
        var pair = PairRegistry.For(h.Builder.Services).Runtime("");
        Assert.True(ClientMetrics.Reports(pair));
        return new WeakReference(pair);
    }
}
