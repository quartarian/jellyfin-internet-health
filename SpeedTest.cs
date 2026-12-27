using System.Diagnostics;
using System.Net;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.InternetHealth;

/// <summary>Shown under Jellyfin's Scheduled Tasks, which is where its schedule is changed.</summary>
public sealed class SpeedTestTask(ConnectionMonitor monitor, ILogger<SpeedTestTask> logger) : IScheduledTask
{
    private const int Connections = 8;
    private const long DownloadLimit = 1_000_000_000, UploadLimit = 500_000_000;
    private const int PieceBytes = 25_000_000;
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(8), WarmUp = TimeSpan.FromSeconds(1);

    public string Name => "Internet speed test";
    public string Key => "InternetHealthSpeedTest";
    public string Description => "Measures download and upload speed. Uses up to 1.5 GB of data each time.";
    public string Category => "Internet Health";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = new TimeSpan(5, 30, 0).Ticks }];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var time = ConnectionMonitor.Now;
        monitor.Paused = true;
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = Connections })
            {
                BaseAddress = new Uri("https://speed.cloudflare.com/"),
                DefaultRequestVersion = HttpVersion.Version11
            };
            var down = await Measure((count, cancel) => Download(http, count, cancel), DownloadLimit, cancellationToken).ConfigureAwait(false);
            progress.Report(50);
            var up = await Measure((count, cancel) => Upload(http, count, cancel), UploadLimit, cancellationToken).ConfigureAwait(false);
            monitor.Store.AddSpeed(new Speed(time, down, up, null));
            logger.LogInformation("Internet speed: {Down:0} Mbps down, {Up:0} Mbps up", down, up);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            monitor.Store.AddSpeed(new Speed(time, null, null, ex.Message));
            throw;
        }
        finally
        {
            await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false); // Let queues drain.
            monitor.Paused = false;
        }
        progress.Report(100);
    }

    /// <returns>Megabits per second once the connections are up to speed.</returns>
    private static async Task<double> Measure(Func<Action<int>, CancellationToken, Task> work, long limit, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        long bytes = 0;
        void Count(int n) => Interlocked.Add(ref bytes, n);
        var workers = Enumerable.Range(0, Connections).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested) await work(Count, stop.Token).ConfigureAwait(false);
        }, CancellationToken.None)).ToArray();
        var clock = Stopwatch.StartNew();
        long startBytes = 0, endBytes = 0;
        TimeSpan start = default, end = default;
        try
        {
            while (true)
            {
                await Task.Delay(50, cancel).ConfigureAwait(false);
                if (workers.FirstOrDefault(x => x.IsFaulted) is { } failed) await failed.ConfigureAwait(false);
                (endBytes, end) = (Interlocked.Read(ref bytes), clock.Elapsed);
                if (start == default && end >= WarmUp) (startBytes, start) = (endBytes, end);
                if (end >= Longest || (endBytes >= limit && start != default && end - start >= WarmUp)) break;
                if (endBytes >= limit * 2) break;
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        if (endBytes <= startBytes) throw new HttpRequestException("The speed test server sent no data.");
        return (endBytes - startBytes) * 8 / 1e6 / (end - start).TotalSeconds;
    }

    private static async Task Download(HttpClient http, Action<int> count, CancellationToken cancel)
    {
        using var response = await http.GetAsync($"__down?bytes={PieceBytes}", HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        var buffer = new byte[128 * 1024];
        int n;
        while ((n = await stream.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0) count(n);
    }

    private static async Task Upload(HttpClient http, Action<int> count, CancellationToken cancel)
    {
        using var content = new CountedContent(count);
        using var response = await http.PostAsync("__up", content, cancel).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private sealed class CountedContent(Action<int> count) : HttpContent
    {
        private static readonly byte[] Block = RandomBlock();

        private static byte[] RandomBlock()
        {
            var block = new byte[100_000];
            Random.Shared.NextBytes(block);
            return block;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            for (var sent = 0; sent < PieceBytes; sent += Block.Length)
            {
                await stream.WriteAsync(Block, cancellationToken).ConfigureAwait(false);
                count(Block.Length);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = PieceBytes;
            return true;
        }
    }
}
