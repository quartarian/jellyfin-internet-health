using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.InternetHealth;

public sealed record Point(long T, double? Latency, double? Worst, double Loss, double? Router);
public sealed record Outage(long Id, string Kind, long Start, long? End);
public sealed record Speed(long T, double? Down, double? Up, string? Error);
public sealed record AddressChange(long T, string Address);
public sealed record History(long From, long To, long Bucket, long Monitored, long Down, double? Uptime,
    double? Latency, double? Loss, List<Point> Points, List<Outage> Outages, List<Speed> Speeds, List<AddressChange> Addresses);

/// <summary>All times are Unix seconds. Roles: router, modem, internet.</summary>
public sealed class Store
{
    private const int KeepDays = 90, KeepLongDays = 730;
    private readonly string _connection;

    public Store(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        _connection = new SqliteConnectionStringBuilder
        {
            DataSource = file, Pooling = false, DefaultTimeout = 10
        }.ToString();
        using var db = Open();
        Run(db, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS minutes(t INTEGER NOT NULL, role TEXT NOT NULL, target TEXT NOT NULL,
                sent INTEGER NOT NULL, received INTEGER NOT NULL, total REAL NOT NULL, worst REAL,
                PRIMARY KEY(t, role, target)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS outages(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, start INTEGER NOT NULL, end INTEGER);
            CREATE TABLE IF NOT EXISTS speeds(t INTEGER PRIMARY KEY, down REAL, up REAL, error TEXT);
            CREATE TABLE IF NOT EXISTS addresses(t INTEGER PRIMARY KEY, address TEXT NOT NULL);
            PRAGMA user_version=1;
            """);
    }

    /// <summary>Ends an outage left open by a shutdown at the last minute that was actually measured.</summary>
    public void CloseStale()
    {
        using var db = Open();
        Run(db, "UPDATE outages SET end=max(start, coalesce((SELECT max(t)+60 FROM minutes), start)) WHERE end IS NULL");
    }

    public void AddPings(long time, IEnumerable<(string Role, string Target, double? Ms)> pings)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        foreach (var (role, target, ms) in pings)
            Run(db, """
                INSERT INTO minutes VALUES($t,$role,$target,1,$got,$total,$worst)
                ON CONFLICT DO UPDATE SET sent=sent+1, received=received+excluded.received, total=total+excluded.total,
                    worst=max(coalesce(worst, excluded.worst), coalesce(excluded.worst, worst))
                """, ("$t", time / 60 * 60), ("$role", role), ("$target", target), ("$got", ms is null ? 0 : 1),
                ("$total", ms ?? 0), ("$worst", ms));
        transaction.Commit();
    }

    public void SetState(string state, long time)
    {
        using var db = Open();
        Run(db, "UPDATE outages SET end=max(start,$t) WHERE end IS NULL", ("$t", time));
        if (state != Detector.Ok) Run(db, "INSERT INTO outages(kind,start) VALUES($k,$t)", ("$k", state), ("$t", time));
    }

    public void AddSpeed(Speed speed)
    {
        using var db = Open();
        Run(db, "INSERT OR REPLACE INTO speeds VALUES($t,$d,$u,$e)", ("$t", speed.T), ("$d", speed.Down), ("$u", speed.Up), ("$e", speed.Error));
    }

    public string? LastAddress()
    {
        using var db = Open();
        return Read(db, "SELECT address FROM addresses ORDER BY t DESC LIMIT 1", r => r.GetString(0)).FirstOrDefault();
    }

    public void AddAddress(long time, string address)
    {
        using var db = Open();
        Run(db, "INSERT OR REPLACE INTO addresses VALUES($t,$a)", ("$t", time), ("$a", address));
    }

    public void Prune(long now)
    {
        using var db = Open();
        Run(db, "DELETE FROM minutes WHERE t<$t", ("$t", now - KeepDays * 86400L));
        foreach (var (table, column) in new[] { ("outages", "start"), ("speeds", "t") })
            Run(db, $"DELETE FROM {table} WHERE {column}<$t", ("$t", now - KeepLongDays * 86400L));
    }

    public History Read(int hours, long now)
    {
        var from = now - hours * 3600L;
        var bucket = hours <= 24 ? 300L : hours <= 168 ? 1800L : 7200L;
        using var db = Open();
        var rows = Read(db, """
            SELECT t/$b*$b, role, target, sum(sent), sum(received), sum(total), max(worst) FROM minutes
            WHERE t>=$from GROUP BY 1,2,3 ORDER BY 1
            """, r => (T: r.GetInt64(0), Role: r.GetString(1), Target: r.GetString(2), Sent: r.GetInt64(3),
                Got: r.GetInt64(4), Total: r.GetDouble(5), Worst: Number(r, 6)), ("$b", bucket), ("$from", from));
        // The middle target, so one slow or rate-limited server cannot look like a bad connection.
        var points = rows.GroupBy(x => x.T).Where(g => g.Any(x => x.Role == "internet")).Select(g =>
        {
            var net = g.Where(x => x.Role == "internet").ToList();
            var router = g.Where(x => x.Role == "router" && x.Got > 0).ToList();
            return new Point(g.Key, Median(net.Where(x => x.Got > 0).Select(x => x.Total / x.Got)),
                Median(net.Where(x => x.Worst is not null).Select(x => x.Worst!.Value)),
                Median(net.Select(x => 100.0 * (x.Sent - x.Got) / x.Sent)) ?? 0,
                router.Count > 0 ? router.Sum(x => x.Total) / router.Sum(x => x.Got) : null);
        }).ToList();
        var outages = Read(db, "SELECT id,kind,start,end FROM outages WHERE coalesce(end,$now)>=$from ORDER BY start DESC",
            r => new Outage(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3)),
            ("$now", now), ("$from", from));
        var monitored = Read(db, "SELECT count(DISTINCT t)*60 FROM minutes WHERE t>=$from", r => r.GetInt64(0), ("$from", from))[0];
        // DNS trouble is reported but the connection itself is up.
        var down = outages.Where(o => o.Kind != Detector.Dns).Sum(o => Math.Max(0, Math.Min(o.End ?? now, now) - Math.Max(o.Start, from)));
        var totals = rows.Where(x => x.Role == "internet").GroupBy(x => x.Target).ToList();
        return new History(from, now, bucket, monitored, down,
            monitored > 0 ? 100 * Math.Max(0, 1 - (double)down / Math.Max(monitored, down)) : null,
            Median(totals.Where(g => g.Sum(x => x.Got) > 0).Select(g => g.Sum(x => x.Total) / g.Sum(x => x.Got))),
            Median(totals.Select(g => 100.0 * g.Sum(x => x.Sent - x.Got) / g.Sum(x => x.Sent))),
            points, outages,
            Read(db, "SELECT t,down,up,error FROM speeds ORDER BY t DESC LIMIT 60",
                r => new Speed(r.GetInt64(0), Number(r, 1), Number(r, 2), r.IsDBNull(3) ? null : r.GetString(3))),
            Read(db, "SELECT t,address FROM addresses ORDER BY t DESC LIMIT 10", r => new AddressChange(r.GetInt64(0), r.GetString(1))));
    }

    public static double? Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0) return null;
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    private static double? Number(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connection);
        db.Open();
        return db;
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, (string, object?)[] values)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Run(SqliteConnection db, string sql, params (string, object?)[] values)
    {
        using var command = Command(db, sql, values);
        command.ExecuteNonQuery();
    }

    private static List<T> Read<T>(SqliteConnection db, string sql, Func<SqliteDataReader, T> map, params (string, object?)[] values)
    {
        using var command = Command(db, sql, values);
        using var reader = command.ExecuteReader();
        var list = new List<T>();
        while (reader.Read()) list.Add(map(reader));
        return list;
    }
}
