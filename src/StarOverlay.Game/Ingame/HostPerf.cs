#if DEV_TOOLS
using System.Diagnostics;
using System.Globalization;
using System.Text;
using StarOverlay.Framework;

namespace StarOverlay.Game.Ingame;

/// <summary>
/// Development build only, and only while the packet viewer is on: what the service costs. Every 10 seconds one line goes to %LOCALAPPDATA%\StarOverlay\perf-host-diag.txt:
/// the CPU of the whole service process (all threads, % of one core), what it allocated, its memory, and the parts of the snapshot that runs ten times a second
/// (building the windows, writing the JSON to compare, the chat and the list changes, sending) with how many messages and bytes went to the game. What is left of the
/// CPU beyond the snapshot is the packets, the plugins' timers, the translation.
/// </summary>
static class HostPerf
{
    const double WriteEvery = 10.0;
    const int MaxLines = 2000;

    static readonly object Gate = new();
    static readonly Dictionary<string, (long Ticks, long Calls)> Parts = new(StringComparer.Ordinal);
    static long _since;
    static TimeSpan _cpuAt;
    static long _allocAt;
    static long _bytes, _messages;
    static int _lines;
    static bool _was;

    internal static bool On => PacketDebug.Active;

    internal static long Now() => On ? Stopwatch.GetTimestamp() : 0;

    /// <summary>A part that started at <paramref name="started"/> (from <see cref="Now"/>) ended.</summary>
    internal static void Add(string part, long started)
    {
        if (started == 0) return;
        var ticks = Stopwatch.GetTimestamp() - started;
        lock (Gate)
        {
            Parts.TryGetValue(part, out var was);
            Parts[part] = (was.Ticks + ticks, was.Calls + 1);
        }
    }

    internal static void Sent(string line)
    {
        if (!On) return;
        Interlocked.Add(ref _bytes, Encoding.UTF8.GetByteCount(line));
        Interlocked.Increment(ref _messages);
    }

    /// <summary>After each snapshot (ten times a second): writes a line every 10 seconds.</summary>
    internal static void Tick()
    {
        if (!On)
        {
            _was = false;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (!_was)
        {
            _was = true;
            using var first = Process.GetCurrentProcess();
            Reset(now, first);
            return;
        }

        var seconds = (now - _since) / (double)Stopwatch.Frequency;
        if (seconds < WriteEvery) return;
        using var process = Process.GetCurrentProcess(); // only every 10 seconds
        var c = CultureInfo.InvariantCulture;
        var cpu = (process.TotalProcessorTime - _cpuAt).TotalMilliseconds / (seconds * 1000) * 100;
        var sb = new StringBuilder();
        sb.Append(DateTime.Now.ToString("HH:mm:ss.fff", c)).Append(' ').Append(seconds.ToString("0.0", c)).Append("s | process cpu ").Append(cpu.ToString("0.0", c)).Append("% of one core")
            .Append(" alloc ").Append(((GC.GetTotalAllocatedBytes() - _allocAt) / seconds / 1024.0).ToString("0", c)).Append("KB/s")
            .Append(" heap ").Append((GC.GetTotalMemory(false) / 1048576.0).ToString("0", c)).Append("MB")
            .Append(" ws ").Append((process.WorkingSet64 / 1048576.0).ToString("0", c)).Append("MB private ").Append((process.PrivateMemorySize64 / 1048576.0).ToString("0", c)).Append("MB")
            .Append(" threads ").Append(process.Threads.Count)
            .Append(" | to game ").Append((_messages / seconds).ToString("0.0", c)).Append(" msg/s ").Append((_bytes / seconds / 1024.0).ToString("0.0", c)).Append("KB/s |");
        lock (Gate)
        {
            foreach (var pair in Parts.OrderByDescending(p => p.Value.Ticks))
                sb.Append(' ').Append(pair.Key).Append(' ').Append((pair.Value.Ticks * 1000.0 / Stopwatch.Frequency / seconds).ToString("0.000", c)).Append("ms/s ")
                    .Append((pair.Value.Calls / seconds).ToString("0.#", c)).Append("/s;");
        }

        Line(sb.ToString());
        Reset(Stopwatch.GetTimestamp(), process);
    }

    static void Reset(long now, Process process)
    {
        lock (Gate) Parts.Clear();
        _since = now;
        _cpuAt = process.TotalProcessorTime;
        _allocAt = GC.GetTotalAllocatedBytes();
        Interlocked.Exchange(ref _bytes, 0);
        Interlocked.Exchange(ref _messages, 0);
    }

    static void Line(string text)
    {
        if (_lines >= MaxLines) return;
        _lines++;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "perf-host-diag.txt"), text + Environment.NewLine);
        }
        catch (Exception)
        {
        }
    }
}
#endif
