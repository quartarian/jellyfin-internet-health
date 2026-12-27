# Internet Health for Jellyfin

Tracks the internet connection of the machine Jellyfin runs on: outages, latency, packet loss, DNS failures,
public address changes and speed. Requires Jellyfin 12.4. The page is in the admin dashboard under Plugins.

- Pings the router, an optional provider gateway and several internet addresses every 5 seconds. An outage
  needs three missed rounds from every internet address, and is dated from the first one.
- Set the router address in the page's settings; it separates home problems from provider problems.
- Speed tests use speed.cloudflare.com, up to 1.5 GB each, daily at 5:30 AM. Change or remove the schedule in
  Dashboard > Scheduled Tasks. Connection checks pause during a test, which would otherwise look like packet loss.
- Minute-level history is kept for 90 days in `data/internet-health/health.db`; outages and speeds for two years.
- Nothing is recorded while Jellyfin is stopped; the page shows how long it was really monitoring.

Pings use unprivileged ICMP sockets. Docker allows them by default; elsewhere the Jellyfin group must be inside
`net.ipv4.ping_group_range`.

## Build and test

    dotnet build -c Release Jellyfin.Plugin.InternetHealth.csproj
    dotnet test tests/Unit
    python tests/integration.py jellyfin/jellyfin:12.4 bin/Release/net10.0

GitHub Actions runs all three on every push. The integration test cuts off a stand-in for the internet, then the
network itself, and checks the page in a real Jellyfin 12.4.
Cloudflare often refuses speed tests from GitHub's shared addresses; the run then says that speed was not measured.

Install by copying the DLL to `plugins/InternetHealth/` and restarting Jellyfin.
