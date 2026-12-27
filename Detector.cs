namespace Jellyfin.Plugin.InternetHealth;

public sealed record Change(string State, long Since);

/// <summary>Turns noisy ping rounds into confirmed states, dated from when each state really began.</summary>
public sealed class Detector
{
    public const string Ok = "ok", Router = "router", Internet = "internet", Dns = "dns";
    private const int RoundsToFail = 3, RoundsToRecover = 2;
    private string _pending = Ok;
    private int _count;
    private long _since;

    public string Current { get; private set; } = Ok;

    /// <param name="router">Null when no router address is configured.</param>
    /// <param name="anyInternet">One answer is enough: a single silent target is not an outage.</param>
    public static string Classify(bool? router, bool anyInternet, bool dns) =>
        anyInternet ? (dns ? Ok : Dns) : router == false ? Router : Internet;

    public Change? Observe(long time, string state)
    {
        if (state == Current)
        {
            _count = 0;
            return null;
        }
        if (_count == 0 || (state == Ok) != (_pending == Ok))
        {
            _count = 0;
            _since = time;
        }
        _pending = state;
        if (++_count < (state == Ok ? RoundsToRecover : RoundsToFail)) return null;
        _count = 0;
        Current = state;
        return new Change(state, _since);
    }

    public void Reset()
    {
        Current = Ok;
        _count = 0;
    }
}
