using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Windows.Threading;
using Politer.Core.Diagnostics;

namespace Politer;

/// <summary>Logs when the UI thread stops responding (e.g. blocked on a busy Outlook) and keeps the session marker fresh.</summary>
internal sealed class Watchdog(Dispatcher dispatcher, SessionMarker marker)
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HangAfter = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SleepGap = TimeSpan.FromSeconds(30);
    private const int HeartbeatEveryTicks = 6;
    private long _lastPong = Environment.TickCount64;

    public void Start() => new Thread(Run) { IsBackground = true, Name = "Politer.Watchdog" }.Start();

    private void Run()
    {
        var gap = Stopwatch.StartNew();
        long hungSince = 0;
        for (int tick = 1; ; tick++)
        {
            Thread.Sleep(Tick);
            if (gap.Elapsed > SleepGap)
            {
                Log.Write($"PC was asleep or paused for about {gap.Elapsed.TotalMinutes:0.0} min.");
                Interlocked.Exchange(ref _lastPong, Environment.TickCount64);
            }
            gap.Restart();
            if (tick % HeartbeatEveryTicks == 0) marker.Heartbeat();

            dispatcher.BeginInvoke(() => Interlocked.Exchange(ref _lastPong, Environment.TickCount64));
            long silent = Environment.TickCount64 - Interlocked.Read(ref _lastPong);
            if (hungSince == 0 && silent > HangAfter.TotalMilliseconds)
            {
                hungSince = Environment.TickCount64 - silent;
                Log.Write($"HANG: the UI thread has not responded for {silent / 1000} s, so the hotkey and popup won't react.");
            }
            else if (hungSince != 0 && silent <= Tick.TotalMilliseconds * 2)
            {
                Log.Write($"Recovered: the UI thread responded again after {(Environment.TickCount64 - hungSince) / 1000} s.");
                hungSince = 0;
            }
        }
    }
}

/// <summary>Asks the Windows event log whether Politer crashed, which also catches native crashes no handler can see.</summary>
internal static class CrashEvidence
{
    public static string? Find(DateTime since)
    {
        try
        {
            // A crash comes after the session's last "alive" stamp; anything earlier belongs to an older session.
            string from = since.AddSeconds(-2).ToUniversalTime().ToString("o");
            string query = $"*[System[(EventID=1000 or EventID=1002 or EventID=1026) and TimeCreated[@SystemTime>='{from}']]]";
            using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName, query));
            for (var e = reader.ReadEvent(); e != null; e = reader.ReadEvent())
            {
                using (e)
                {
                    string text = e.FormatDescription() ?? "";
                    if (text.Contains("Politer", StringComparison.OrdinalIgnoreCase))
                        return $"[{e.TimeCreated:yyyy-MM-dd HH:mm:ss}] {e.ProviderName} event {e.Id}: {text}";
                }
            }
        }
        catch (Exception ex) { Log.Write("Could not read the Windows event log: " + ex.Message); }
        return null;
    }
}
