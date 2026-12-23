using System.Diagnostics;

namespace StarOverlay.Ingame;

/// <summary>
/// Development build only, and only while the packet viewer is on (<see cref="Ui.StickerCache.DevLogActive"/>): what the agent costs the game. The parts of the agent's frame
/// (<see cref="Begin"/>/<see cref="End"/> around each call in AgentBehaviour) and every game method our hooks are on (measured by a prefix and a postfix of its own around ours,
/// see Perf.Dev.cs) add up their time and calls; every 5 seconds one line goes to %LOCALAPPDATA%\StarOverlay\perf-diag.txt. A release build has none of it: the calls below are
/// [Conditional] and go with DEV_TOOLS.
/// </summary>
static partial class Perf
{
    /// <summary>The parts of the agent's frame; also in a release build, where <see cref="Ui.AgentLoop"/> tells by them which part failed.</summary>
    internal enum Slot
    {
        Update, LateUpdate, Prepare, Hud, Visible, Shown, TableDump, Repeat, Spec, Preset, Party, Target, Images, UiTick, LiveView, Sticker, TabIcons, BuffBar, CardSeeker,
        Messages, UiApply, ChatStore, RowStore, ChatInput, ItemCard, PipeRead, DiagWrite, Count,
    }

    /// <summary>A part of the agent's frame starts (main thread).</summary>
    [Conditional("DEV_TOOLS")]
    internal static void Begin(Slot slot) => BeginDev(slot);

    /// <summary>The part ends: its time and one call are added.</summary>
    [Conditional("DEV_TOOLS")]
    internal static void End(Slot slot) => EndDev(slot);

    /// <summary>Time measured by the caller: added as it is (the pipe's reading of a message on its own thread; the writing of a development log line, DiagWrite).</summary>
    [Conditional("DEV_TOOLS")]
    internal static void Add(Slot slot, long startTimestamp) => AddDev(slot, startTimestamp);

    /// <summary>The end of the agent's frame: counts the frame, writes a line every 5 seconds and puts the meters on hooks that came since.</summary>
    [Conditional("DEV_TOOLS")]
    internal static void Frame() => FrameDev();

    static partial void BeginDev(Slot slot);
    static partial void EndDev(Slot slot);
    static partial void AddDev(Slot slot, long startTimestamp);
    static partial void FrameDev();
}
