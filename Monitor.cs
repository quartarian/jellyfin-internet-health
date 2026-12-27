using System.Net;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.InternetHealth;

public sealed record Leg(string Role, string Target, double? Ms, bool Answered);

/// <summary>Pings each leg of the connection every few seconds and records what it finds.</summary>
public sealed class ConnectionMonitor(IApplicationPaths paths, ILogger<ConnectionMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5), PingTimeout = TimeSpan.FromSeconds(2);
    // Rotated so a cached answer does not hide a broken resolver for long.
    private static readonly string[] Names = ["cloudflare.com", "google.com", "wikipedia.org", "github.com", "example.com"];
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 16 * 1024 };
    private readonly Detector _detector = new();
    private Task _side = Task.CompletedTask;
    private int _dnsFailures, _name;
    private long _nextDns, _nextAddress;
    private volatile bool _paused;

    public Store Store { get; } = new(Path.Combine(paths.DataPath, "internet-health", "health.db"));
    public IReadOnlyList<Leg> Legs { get; private set; } = [];
    public string State => _detector.Current;
    public bool DnsWorks => Volatile.Read(ref _dnsFailures) < 2;
    public long? Updated { get; private set; }
    public string? Address { get; private set; }
    public string? Error { get; private set; }

    /// <summary>A speed test fills the connection, so pings lost meanwhile say nothing about its health.</summary>
    public bool Paused { get => _paused; set => _paused = value; }

    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    protected override async Task ExecuteAsync(CancellationToken cancel)
    {
        await Task.Yield();
        Store.CloseStale();
        Address = Store.LastAddress();
        long last = 0, pruned = 0;
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                var now = Now;
                // After a suspend or a long stall nothing is known about the time in between.
                if (last != 0 && (now - last > 60 || now < last))
                {
                    Store.CloseStale();
                    _detector.Reset();
                }
                last = now;
                await Round(now, cancel).ConfigureAwait(false);
                if (now - pruned > 86400)
                {
                    Store.Prune(now);
                    pruned = now;
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (Error != ex.Message) logger.LogError(ex, "Internet Health check failed");
                Error = ex.Message;
            }
        }
        while (await Tick(timer, cancel).ConfigureAwait(false));
    }

    private static async Task<bool> Tick(PeriodicTimer timer, CancellationToken cancel)
    {
        try { return await timer.WaitForNextTickAsync(cancel).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task Round(long now, CancellationToken cancel)
    {
        if (Paused) return;
        var config = Plugin.Instance!.Configuration;
        var targets = new List<(string Role, IPAddress Address)>();
        foreach (var (role, text) in new[] { ("router", config.Router), ("modem", config.Modem), ("internet", config.Targets) })
            foreach (var address in HealthConfig.Parse(text)) targets.Add((role, address));
        if (!targets.Any(x => x.Role == "internet"))
            throw new InvalidOperationException("No internet addresses are set.");

        var results = await Task.WhenAll(targets.Select(x => Pinger.Ping(x.Address, PingTimeout, cancel))).ConfigureAwait(false);
        if (Paused) return; // A test started while these were on their way.
        var legs = targets.Zip(results, (x, ms) => new Leg(x.Role, x.Address.ToString(), ms, ms is not null)).ToList();
        var online = legs.Any(x => x.Role == "internet" && x.Answered);
        bool? router = legs.Where(x => x.Role == "router").Select(x => (bool?)x.Answered).FirstOrDefault();
        if (!online) Volatile.Write(ref _dnsFailures, 0); // Lookups cannot be judged without a connection.

        Store.AddPings(now, legs.Select(x => (x.Role, x.Target, x.Ms)));
        if (_detector.Observe(now, Detector.Classify(router, online, DnsWorks)) is { } change)
        {
            Store.SetState(change.State, change.Since);
            _nextAddress = 0; // Coming back online is when a backup connection would show.
            logger.LogWarning("Internet Health: connection state is now {State}", change.State);
        }
        Legs = legs;
        Updated = now;
        Error = null;
        if (online && _side.IsCompleted) _side = SideChecks(now, cancel);
    }

    // Slow checks must not delay the ping rounds.
    private async Task SideChecks(long now, CancellationToken cancel)
    {
        if (now >= _nextDns)
        {
            _nextDns = now + 30;
            try
            {
                await Dns.GetHostAddressesAsync(Names[_name++ % Names.Length], cancel)
                    .WaitAsync(TimeSpan.FromSeconds(5), cancel).ConfigureAwait(false);
                Volatile.Write(ref _dnsFailures, 0);
            }
            catch (Exception) when (!cancel.IsCancellationRequested)
            {
                Interlocked.Increment(ref _dnsFailures);
            }
            catch (OperationCanceledException) { return; }
        }
        if (now < _nextAddress || !Plugin.Instance!.Configuration.CheckAddress) return;
        _nextAddress = now + 300;
        try
        {
            var trace = await _http.GetStringAsync(new Uri("https://1.1.1.1/cdn-cgi/trace"), cancel).ConfigureAwait(false);
            var text = trace.Split('\n').FirstOrDefault(x => x.StartsWith("ip=", StringComparison.Ordinal))?[3..].Trim();
            if (!IPAddress.TryParse(text, out _) || text == Address) return;
            Store.AddAddress(Now, text!);
            Address = text;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not look up the public address");
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
