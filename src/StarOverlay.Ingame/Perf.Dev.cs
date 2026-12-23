#if DEV_TOOLS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;

namespace StarOverlay.Ingame;

/// <summary>Development build: the meters behind <see cref="Perf"/> (see there). Nothing is counted or written while the packet viewer is off.</summary>
static partial class Perf
{
    const double WriteEvery = 5.0;
    const int MaxLines = 3000;
    const string Owner = "staroverlay.perf";

    static readonly long[] Ticks = new long[(int)Slot.Count];
    static readonly long[] Calls = new long[(int)Slot.Count];
    static readonly long[] Started = new long[(int)Slot.Count];

    /// <summary>One game method with our hooks on it: the time in our prefixes and in our postfixes (with what they call), and how often each ran.</summary>
    sealed class Meter
    {
        public string Name;
        public long Pre, Post, PreCalls, PostCalls, PreStart, PostStart;
        public int PreDepth, PostDepth;
    }

    static readonly Dictionary<MethodBase, Meter> Meters = new();
    static Harmony _harmony;
    static bool _was;
    static long _since;
    static long _frames;
    static long _allocAt;
    static int _gc0, _gc1, _gc2;
    static int _lines;
    static string _path;
    static bool _hookTrouble;

    static bool On => Ui.StickerCache.DevLogActive;

    static partial void BeginDev(Slot slot)
    {
        if (On) Started[(int)slot] = Stopwatch.GetTimestamp();
    }

    static partial void EndDev(Slot slot)
    {
        var start = Started[(int)slot];
        if (start == 0) return;
        Started[(int)slot] = 0;
        Ticks[(int)slot] += Stopwatch.GetTimestamp() - start;
        Calls[(int)slot]++;
    }

    static partial void AddDev(Slot slot, long startTimestamp)
    {
        if (!On) return;
        Interlocked.Add(ref Ticks[(int)slot], Stopwatch.GetTimestamp() - startTimestamp);
        Interlocked.Increment(ref Calls[(int)slot]);
    }

    static partial void FrameDev()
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
            Reset(now);
            MeterHooks();
            return;
        }

        _outer = null; // a hook that threw never stopped its clock
        _frames++;
        var seconds = (now - _since) / (double)Stopwatch.Frequency;
        if (seconds < WriteEvery) return;
        Write(seconds);
        Reset(Stopwatch.GetTimestamp());
        MeterHooks(); // hooks put in since (a plugin switched on)
    }

    static void Reset(long now)
    {
        Array.Clear(Ticks, 0, Ticks.Length);
        Array.Clear(Calls, 0, Calls.Length);
        foreach (var meter in Meters.Values) meter.Pre = meter.Post = meter.PreCalls = meter.PostCalls = 0;
        _outside = 0;
        _since = now;
        _frames = 0;
        _allocAt = GC.GetAllocatedBytesForCurrentThread();
        _gc0 = GC.CollectionCount(0);
        _gc1 = GC.CollectionCount(1);
        _gc2 = GC.CollectionCount(2);
    }

    static double Ms(long ticks, double seconds) => ticks * 1000.0 / Stopwatch.Frequency / seconds; // milliseconds per second

    /// <summary>
    /// One line: the frames, what the main thread allocated, the collections, the managed heap, then the agent's frame and our hooks in milliseconds per second (and calls per second),
    /// the largest first. "ours" is the agent's frame plus the hooks that ran outside it: its share of the time is what the agent takes from the game's main thread. "all hooks" is only a sum of the
    /// hooks listed (most run inside the frame or inside another hook, so it is not added), "diag writes" what the writing of the development logs took of "ours".
    /// </summary>
    static void Write(double seconds)
    {
        var parts = new List<(string Name, double Ms, double Calls)>();
        for (var i = 0; i < (int)Slot.Count; i++)
            if (Calls[i] > 0 && i != (int)Slot.Update && i != (int)Slot.LateUpdate) parts.Add((((Slot)i).ToString(), Ms(Ticks[i], seconds), Calls[i] / seconds));
        var hooks = 0.0;
        foreach (var meter in Meters.Values)
        {
            if (meter.PreCalls > 0) parts.Add(("hook " + meter.Name + " pre", Ms(meter.Pre, seconds), meter.PreCalls / seconds));
            if (meter.PostCalls > 0) parts.Add(("hook " + meter.Name + " post", Ms(meter.Post, seconds), meter.PostCalls / seconds));
            hooks += Ms(meter.Pre + meter.Post, seconds);
        }

        parts.Sort((a, b) => b.Ms.CompareTo(a.Ms));
        var frame = Ms(Ticks[(int)Slot.Update] + Ticks[(int)Slot.LateUpdate], seconds);
        var outside = Ms(_outside, seconds);
        var ours = frame + outside;
        var alloc = (GC.GetAllocatedBytesForCurrentThread() - _allocAt) / seconds / 1024.0;
        var c = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append(DateTime.Now.ToString("HH:mm:ss.fff", c))
            .Append(' ').Append(seconds.ToString("0.0", c)).Append("s ").Append((_frames / seconds).ToString("0", c)).Append("fps")
            .Append(" | ours ").Append(ours.ToString("0.00", c)).Append("ms/s (").Append((ours / 10).ToString("0.00", c)).Append("% of the main thread)")
            .Append(" frame ").Append(frame.ToString("0.00", c)).Append(" + hooks outside it ").Append(outside.ToString("0.00", c))
            .Append(" | diag writes in it ").Append(Ms(Ticks[(int)Slot.DiagWrite], seconds).ToString("0.00", c)).Append(" | all hooks ").Append(hooks.ToString("0.00", c))
            .Append(" | main-thread alloc ").Append(alloc.ToString("0", c)).Append("KB/s gc ").Append(GC.CollectionCount(0) - _gc0).Append('/').Append(GC.CollectionCount(1) - _gc1).Append('/').Append(GC.CollectionCount(2) - _gc2)
            .Append(" heap ").Append((GC.GetTotalMemory(false) / 1048576.0).ToString("0", c)).Append("MB");
        if (_hookTrouble) sb.Append(" (some hooks could not be metered)");
        sb.Append(" |");
        foreach (var (name, ms, calls) in parts)
            if (ms >= 0.005 || calls >= 1) sb.Append(' ').Append(name).Append(' ').Append(ms.ToString("0.000", c)).Append("ms/s ").Append(calls.ToString("0.#", c)).Append("/s;");
        Line(sb.ToString());
    }

    static void Line(string text)
    {
        if (_lines >= MaxLines) return;
        _lines++;
        try
        {
            if (_path == null)
            {
                var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
                System.IO.Directory.CreateDirectory(folder);
                _path = System.IO.Path.Combine(folder, "perf-diag.txt");
            }

            System.IO.File.AppendAllText(_path, text + Environment.NewLine);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Puts the meters on every game method our hooks are on and that has none yet: a prefix and a postfix of the highest priority start the clock, those of the lowest stop it.</summary>
    static void MeterHooks()
    {
        try
        {
            _harmony ??= new Harmony(Owner);
            var methods = new List<MethodBase>(Harmony.GetAllPatchedMethods());
            foreach (var method in methods)
            {
                if (method == null || Meters.ContainsKey(method)) continue;
                var info = Harmony.GetPatchInfo(method);
                if (info == null) continue;
                var owners = new List<string>();
                foreach (var owner in info.Owners)
                    if (owner != Owner) owners.Add(owner.Replace("staroverlay.", ""));
                if (owners.Count == 0) continue;
                Meters[method] = new Meter { Name = (method.DeclaringType?.Name ?? "?") + "." + method.Name + "[" + string.Join(",", owners) + "]" };
                try
                {
                    _harmony.Patch(method,
                        prefix: new HarmonyMethod(typeof(Perf), nameof(PreStart)) { priority = 10000 },
                        postfix: new HarmonyMethod(typeof(Perf), nameof(PostStart)) { priority = 10000 });
                    _harmony.Patch(method,
                        prefix: new HarmonyMethod(typeof(Perf), nameof(PreStop)) { priority = -10000 },
                        postfix: new HarmonyMethod(typeof(Perf), nameof(PostStop)) { priority = -10000 });
                }
                catch (Exception e)
                {
                    _hookTrouble = true;
                    Line("perf: could not meter " + Meters[method].Name + ": " + e.Message);
                }
            }
        }
        catch (Exception e)
        {
            _hookTrouble = true;
            Line("perf: hooks not metered: " + e.Message);
        }
    }

    // The time of the hooks that run outside the agent's frame: only the outermost hook is timed (a hook inside another one, or inside the frame, is in that time already)
    static Meter _outer;
    static bool _outerPost;
    static long _outerStart, _outside;

    static void EnterOutside(Meter meter, bool post)
    {
        if (_outer != null || Started[(int)Slot.Update] != 0 || Started[(int)Slot.LateUpdate] != 0) return;
        _outer = meter;
        _outerPost = post;
        _outerStart = Stopwatch.GetTimestamp();
    }

    static void LeaveOutside(Meter meter, bool post)
    {
        if (!ReferenceEquals(_outer, meter) || _outerPost != post) return;
        _outer = null;
        _outside += Stopwatch.GetTimestamp() - _outerStart;
    }

    static void PreStart(MethodBase __originalMethod)
    {
        if (!On || __originalMethod == null || !Meters.TryGetValue(__originalMethod, out var meter)) return;
        EnterOutside(meter, false);
        if (meter.PreDepth++ == 0) meter.PreStart = Stopwatch.GetTimestamp();
        if (meter.PreDepth > 16) meter.PreDepth = 1; // a stop that never came (a prefix that threw)
    }

    static void PreStop(MethodBase __originalMethod)
    {
        if (__originalMethod == null || !Meters.TryGetValue(__originalMethod, out var meter) || meter.PreDepth <= 0) return;
        if (--meter.PreDepth > 0) return;
        meter.Pre += Stopwatch.GetTimestamp() - meter.PreStart;
        meter.PreCalls++;
        LeaveOutside(meter, false);
    }

    static void PostStart(MethodBase __originalMethod)
    {
        if (!On || __originalMethod == null || !Meters.TryGetValue(__originalMethod, out var meter)) return;
        EnterOutside(meter, true);
        if (meter.PostDepth++ == 0) meter.PostStart = Stopwatch.GetTimestamp();
        if (meter.PostDepth > 16) meter.PostDepth = 1;
    }

    static void PostStop(MethodBase __originalMethod)
    {
        if (__originalMethod == null || !Meters.TryGetValue(__originalMethod, out var meter) || meter.PostDepth <= 0) return;
        if (--meter.PostDepth > 0) return;
        meter.Post += Stopwatch.GetTimestamp() - meter.PostStart;
        meter.PostCalls++;
        LeaveOutside(meter, true);
    }
}
#endif
