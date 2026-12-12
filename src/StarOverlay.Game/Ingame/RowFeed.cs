using StarOverlay.Ingame.Protocol;

namespace StarOverlay.Game.Ingame;

/// <summary>
/// The rows one list widget shows now, for a list whose rows go apart from the snapshot (<see cref="WidgetDto.RowFeed"/>). Every row has its own key.
/// <see cref="Meta"/>: what the plugin says its list stands for (the map, its settings); when it changes, all rows go again.
/// </summary>
public sealed record RowSource(string Window, string Widget, string Meta, IReadOnlyList<RowDto> Rows);

/// <summary>
/// Sends the rows of such lists apart from the snapshot, the way <see cref="ChatFeed"/> sends chat lines: all of them once (when the agent connects,
/// when the window comes, when <see cref="RowSource.Meta"/> changes, or when the agent asks), then only what changed: rows new or changed, the keys of
/// rows that went, and the order of all keys when it is not the old one. Each message has the number of the one before plus one, so the agent can
/// tell when it missed one. A change in another window sends nothing here.
/// </summary>
public sealed class RowFeed
{
    sealed class State
    {
        public int Epoch;
        public int Seq;
        public string Meta = "";
        public List<string> Order = [];
        public Dictionary<string, string> Signs = new(StringComparer.Ordinal);
    }

    readonly object _gate = new();
    readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    readonly HashSet<string> _resync = new(StringComparer.Ordinal);
    int _epoch;

    static string Key(string window, string widget) => window + "\n" + widget;

    /// <summary>The agent went away or came again: every list is sent whole next time.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _states.Clear();
            _resync.Clear();
        }
    }

    /// <summary>The agent asks for all rows of a list again (<paramref name="widget"/> empty: every such list of the window).</summary>
    public void RequestFull(string window, string widget)
    {
        lock (_gate)
        {
            if (widget.Length > 0)
            {
                _resync.Add(Key(window, widget));
                return;
            }

            foreach (var key in _states.Keys)
                if (key.StartsWith(window + "\n", StringComparison.Ordinal)) _resync.Add(key);
        }
    }

    /// <summary>The messages that bring the agent from what it was sent last to <paramref name="sources"/> (none when nothing changed).</summary>
    public List<RowsDto> Changes(IReadOnlyList<RowSource> sources)
    {
        var messages = new List<RowsDto>();
        lock (_gate)
        {
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in sources)
            {
                var key = Key(source.Window, source.Widget);
                if (!live.Add(key)) continue; // one widget id twice in a window: the first one counts
                var rows = Unique(source.Rows);
                if (!_resync.Remove(key) && _states.TryGetValue(key, out var state) && state.Meta == source.Meta)
                {
                    var change = Change(state, source, rows);
                    if (change != null) messages.Add(change);
                    continue;
                }

                messages.Add(Full(key, source, rows));
            }

            foreach (var gone in _states.Keys.Where(key => !live.Contains(key)).ToList()) _states.Remove(gone); // the window went: whole again when it comes back
            _resync.RemoveWhere(key => !live.Contains(key));
        }

        return messages;
    }

    RowsDto Full(string key, RowSource source, List<RowDto> rows)
    {
        var state = new State { Epoch = ++_epoch, Seq = 0, Meta = source.Meta };
        foreach (var row in rows)
        {
            state.Order.Add(row.Key);
            state.Signs[row.Key] = ProtocolJson.WriteRow(row);
        }

        _states[key] = state;
        return new RowsDto { Window = source.Window, Widget = source.Widget, Epoch = state.Epoch, Seq = 0, Full = true, Rows = rows, Count = rows.Count };
    }

    /// <summary>The change from what was sent; null when nothing changed.</summary>
    static RowsDto? Change(State state, RowSource source, List<RowDto> rows)
    {
        var dto = new RowsDto { Window = source.Window, Widget = source.Widget, Epoch = state.Epoch, Count = rows.Count };
        var current = new HashSet<string>(rows.Select(row => row.Key), StringComparer.Ordinal);
        foreach (var key in state.Order)
            if (!current.Contains(key)) dto.Removed.Add(key);

        var signs = new Dictionary<string, string>(rows.Count, StringComparer.Ordinal);
        var added = new List<string>();
        foreach (var row in rows)
        {
            var sign = ProtocolJson.WriteRow(row);
            signs[row.Key] = sign;
            if (!state.Signs.TryGetValue(row.Key, out var before))
            {
                dto.Rows.Add(row);
                added.Add(row.Key);
            }
            else if (before != sign) dto.Rows.Add(row);
        }

        // what the agent gets without an order: the rows kept in their old order, the new ones at the end
        var plain = state.Order.Where(current.Contains).Concat(added).ToList();
        var order = rows.Select(row => row.Key).ToList();
        if (!plain.SequenceEqual(order, StringComparer.Ordinal)) dto.Order = order;

        if (dto.Rows.Count + dto.Removed.Count + dto.Order.Count == 0) return null;
        dto.Seq = ++state.Seq;
        state.Order = order;
        state.Signs = signs;
        return dto;
    }

    /// <summary>Two rows with the same key are one row for the window (the first counts).</summary>
    static List<RowDto> Unique(IReadOnlyList<RowDto> rows)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<RowDto>(rows.Count);
        foreach (var row in rows)
            if (keys.Add(row.Key)) list.Add(row);
        return list;
    }
}
