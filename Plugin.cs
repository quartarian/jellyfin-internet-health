using System.Net;
using System.Net.Sockets;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.InternetHealth;

public sealed class HealthConfig : BasePluginConfiguration
{
    /// <summary>Not detected automatically: inside Docker the default gateway is Docker's, not the router.</summary>
    public string Router { get; set; } = string.Empty;
    public string Modem { get; set; } = string.Empty;
    public string Targets { get; set; } = "1.1.1.1, 8.8.8.8, 9.9.9.9";
    public bool CheckAddress { get; set; } = true;

    public static IEnumerable<IPAddress> Parse(string? text) =>
        (text ?? string.Empty).Split([',', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => IPAddress.TryParse(x, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork ? ip : null)
            .OfType<IPAddress>().Distinct().Take(6);
}

public sealed class Plugin : BasePlugin<HealthConfig>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer) => Instance = this;

    public static Plugin? Instance { get; private set; }
    public override string Name => "Internet Health";
    public override Guid Id => new("5b0f2c0e-6d0b-4d0e-9a55-3f6e7c1d8a42");
    public override string Description => "Tracks outages, latency, packet loss and speed of the server's internet connection.";

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo
        {
            Name = "InternetHealth",
            DisplayName = "Internet Health",
            EnableInMainMenu = true,
            MenuIcon = "network_check",
            EmbeddedResourcePath = "Jellyfin.Plugin.InternetHealth.dashboard.html"
        }
    ];
}

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<ConnectionMonitor>();
        services.AddHostedService(provider => provider.GetRequiredService<ConnectionMonitor>());
    }
}

[ApiController]
[Route("InternetHealth")]
[Authorize(Policy = MediaBrowser.Common.Api.Policies.RequiresElevation)]
public sealed class InternetHealthController(ConnectionMonitor monitor, ITaskManager tasks) : ControllerBase
{
    private IScheduledTaskWorker? SpeedTask => tasks.ScheduledTasks.FirstOrDefault(x => x.ScheduledTask is SpeedTestTask);

    [HttpGet("Status")]
    public IActionResult GetStatus()
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(new
        {
            state = monitor.State,
            updated = monitor.Updated,
            now = ConnectionMonitor.Now,
            error = monitor.Error,
            dns = monitor.DnsWorks,
            address = monitor.Address,
            testing = SpeedTask is { State: not TaskState.Idle },
            legs = monitor.Legs.Select(x => new { role = x.Role, target = x.Target, ms = x.Ms })
        });
    }

    [HttpGet("History")]
    public IActionResult GetHistory([FromQuery] int hours = 24)
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(monitor.Store.Read(Math.Clamp(hours, 1, 2160), ConnectionMonitor.Now),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    }

    [HttpPost("SpeedTest")]
    public IActionResult RunSpeedTest()
    {
        if (SpeedTask is not { State: TaskState.Idle } task) return Conflict();
        tasks.Execute(task, new TaskOptions());
        return Accepted();
    }
}
