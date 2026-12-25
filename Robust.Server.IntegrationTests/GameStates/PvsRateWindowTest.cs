// Mono Start
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.Timing;

namespace Robust.Server.IntegrationTests.GameStates;

public sealed class PvsRateWindowTest
{
    [Test]
    public void BoundaryMessageStartsNextWindow()
    {
        var window = new PvsRateWindow();
        var epoch = TimeSpan.FromSeconds(90);
        for (uint i = 0; i < 100; i++)
        {
            var now = TimeSpan.FromMilliseconds(i * 50);
            Assert.That(window.Observe(epoch, now, new GameTick(i + 1), 250), Is.Null);
        }

        Assert.That(window.Observe(epoch, TimeSpan.FromSeconds(5), new GameTick(101), 6000), Is.EqualTo(5000));
        Assert.That(window.Observe(epoch, TimeSpan.FromSeconds(11), new GameTick(102), 100), Is.EqualTo(1000));
    }

    [Test]
    public void GapsAndRestartsDiscardPartialWindows()
    {
        var window = new PvsRateWindow();
        var first = TimeSpan.FromSeconds(90);
        var second = TimeSpan.FromSeconds(120);
        Assert.That(window.Observe(first, TimeSpan.Zero, new GameTick(1), 50000), Is.Null);
        Assert.That(window.Observe(first, TimeSpan.FromSeconds(6), new GameTick(3), 30000), Is.Null);
        Assert.That(window.Observe(second, TimeSpan.FromSeconds(12), new GameTick(4), 500), Is.Null);
        Assert.That(window.Observe(second, TimeSpan.FromSeconds(17), new GameTick(5), 100), Is.EqualTo(100));
    }
}
// Mono End
