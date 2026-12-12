using System.Collections.Generic;
using StarOverlay.Ingame.Protocol;
using UnityEngine;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// The rows of the lists the service sends by changes (<see cref="WidgetDto.RowFeed"/>), one <see cref="RowReplica"/> per list, kept apart from the windows
/// (a window made again finds them here). Works like <see cref="ChatStore"/>: a message that does not fit what is kept makes it ask the service for all rows
/// again, and it keeps asking now and then until they come.
/// </summary>
internal static class RowStore
{
    sealed class Entry
    {
        public readonly RowReplica Replica = new();
        public float FullAt = -100f;
        public float AskedAt = -100f;
        public float MadeAt;
        public int Asks;
    }

    const float AskEvery = 2f;
    static readonly Dictionary<string, Entry> Entries = new();

    static string Key(string window, string widget) => window + "\n" + widget;

    static Entry Get(string window, string widget)
    {
        var key = Key(window, widget);
        if (!Entries.TryGetValue(key, out var entry)) Entries[key] = entry = new Entry { MadeAt = Time.realtimeSinceStartup };
        return entry;
    }

    /// <summary>The rows of one list (empty until the service sent them).</summary>
    public static RowReplica Of(string window, string widget) => Get(window, widget).Replica;

    /// <summary>A window with such a list was made (again): it asks for all rows unless they came a moment ago.</summary>
    public static void Opened(string window, string widget, PipeLink link)
    {
        var entry = Get(window, widget);
        if (link == null || Time.realtimeSinceStartup - entry.FullAt < AskEvery) return;
        entry.Asks = 0;
        Ask(entry, window, widget, link);
    }

    public static void Apply(RowsDto message, PipeLink link)
    {
        var entry = Get(message.Window, message.Widget);
        if (entry.Replica.Apply(message))
        {
            if (message.Full) entry.FullAt = Time.realtimeSinceStartup;
            return;
        }

        if (link != null && Time.realtimeSinceStartup - entry.AskedAt >= 1f) Ask(entry, message.Window, message.Widget, link);
    }

    /// <summary>Every frame: a list still waiting for all its rows asks again every two seconds.</summary>
    public static void Tick(PipeLink link)
    {
        if (link == null || !link.Connected) return;
        var now = Time.realtimeSinceStartup;
        foreach (var pair in Entries)
        {
            var entry = pair.Value;
            // a list that never got its rows asks a few times only (its window may be gone again; a window made again asks by itself)
            var waiting = entry.Replica.Broken || (!entry.Replica.Ready && now - entry.MadeAt > AskEvery && entry.Asks < 5);
            if (!waiting || now - entry.AskedAt < AskEvery) continue;
            var cut = pair.Key.IndexOf('\n');
            Ask(entry, pair.Key.Substring(0, cut), pair.Key.Substring(cut + 1), link);
        }
    }

    static void Ask(Entry entry, string window, string widget, PipeLink link)
    {
        entry.AskedAt = Time.realtimeSinceStartup;
        entry.Asks = entry.Replica.Ready ? 0 : entry.Asks + 1;
        link.Send(new Envelope { T = MessageType.Cmd, V = Protocol.Protocol.Version, Cmd = new CommandDto { Window = window, Action = CommandAction.RowsResync, Key = widget } });
    }
}
