using System.Net;
using Jellyfin.Plugin.InternetHealth;
using Xunit;

public sealed class Tests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;
    private Store NewStore() => new(Path.Combine(_folder, "db", "health.db"));
    public void Dispose() => Directory.Delete(_folder, true);

    [Theory]
    [InlineData(true, true, true, "ok")]
    [InlineData(false, true, true, "ok")]     // Router ignores pings but the internet works.
    [InlineData(true, false, true, "internet")]
    [InlineData(null, false, true, "internet")]
    [InlineData(false, false, true, "router")]
    [InlineData(true, true, false, "dns")]
    public void Classifies(bool? router, bool internet, bool dns, string expected) =>
        Assert.Equal(expected, Detector.Classify(router, internet, dns));

    [Fact]
    public void OutageIsDatedFromFirstMiss()
    {
        var d = new Detector();
        Assert.Null(d.Observe(0, "ok"));
        Assert.Null(d.Observe(5, "internet"));
        Assert.Null(d.Observe(10, "router"));  // Mixed failures still count as one run.
        Assert.Equal(new Change("internet", 5), d.Observe(15, "internet"));
        Assert.Null(d.Observe(20, "ok"));
        Assert.Null(d.Observe(25, "internet"));
        Assert.Null(d.Observe(30, "ok"));
        Assert.Equal(new Change("ok", 30), d.Observe(35, "ok"));
    }

    [Fact]
    public void BriefMissesAreNotOutages()
    {
        var d = new Detector();
        for (var t = 0; t < 100; t += 15)
        {
            Assert.Null(d.Observe(t, "internet"));
            Assert.Null(d.Observe(t + 5, "internet"));
            Assert.Null(d.Observe(t + 10, "ok"));
        }
        Assert.Equal("ok", d.Current);
    }

    [Fact]
    public void HistoryUsesTheMiddleTargetAndCountsDowntime()
    {
        var store = NewStore();
        const long now = 1_800_000_000;
        for (var t = now - 3600; t < now; t += 5)
            store.AddPings(t, [("router", "r", 1), ("internet", "a", 10), ("internet", "b", 12), ("internet", "c", null)]);
        store.SetState("internet", now - 1000);
        store.SetState("ok", now - 640);
        store.SetState("dns", now - 300);
        store.SetState("ok", now - 200);
        var h = store.Read(24, now);
        Assert.Equal(360, h.Down);
        Assert.InRange(h.Uptime!.Value, 89.9, 90.2);
        Assert.Equal(11, h.Latency);
        Assert.Equal(0, h.Loss);
        Assert.All(h.Points, p => Assert.Equal((11d, 0d, 1d), (p.Latency!.Value, p.Loss, p.Router!.Value)));
        Assert.Equal(["dns", "internet"], h.Outages.Select(o => o.Kind));
    }

    [Fact]
    public void ShutdownDuringOutageEndsAtLastMeasurement()
    {
        var store = NewStore();
        store.AddPings(1_800_000_000, [("internet", "a", null)]);
        store.SetState("internet", 1_800_000_000);
        store.CloseStale();
        Assert.Equal(1_800_000_060, NewStore().Read(24, 1_800_009_000).Outages.Single().End);
    }

    [Fact]
    public void OutageBeforeTheRangeIsClipped()
    {
        var store = NewStore();
        const long now = 1_800_000_000;
        store.SetState("internet", now - 100_000);
        store.AddPings(now - 60, [("internet", "a", null)]);
        var h = store.Read(1, now);
        Assert.Equal(3600, h.Down);
        Assert.Equal(0, h.Uptime);
    }

    [Fact]
    public void PrunesOldMinutes()
    {
        var store = NewStore();
        store.AddPings(1_700_000_000, [("internet", "a", 1)]);
        store.Prune(1_800_000_000);
        Assert.Empty(store.Read(2160, 1_700_000_100).Points);
    }

    [Fact]
    public void ReplyMustMatch()
    {
        byte[] reply = [0, 0, 0, 0, 0, 9, 1, 2];
        Assert.True(Pinger.IsReply(reply, 0x0102));
        Assert.False(Pinger.IsReply(reply, 0x0103));
        Assert.False(Pinger.IsReply([8, 0, 0, 0, 0, 9, 1, 2], 0x0102));
        Assert.Equal(0xf7ff, Pinger.Checksum([8, 0, 0, 0, 0, 0, 0, 0]));
    }

    [Fact]
    public async Task PingsLoopbackAndTimesOutOnDeadAddress()
    {
        Assert.InRange((await Pinger.Ping(IPAddress.Loopback, TimeSpan.FromSeconds(2), default))!.Value, 0, 1000);
        Assert.Null(await Pinger.Ping(IPAddress.Parse("192.0.2.1"), TimeSpan.FromMilliseconds(300), default));
    }
}
