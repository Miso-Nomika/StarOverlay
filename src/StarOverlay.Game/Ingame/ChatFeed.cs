using System.Text;
using StarOverlay.Ingame.Protocol;

namespace StarOverlay.Game.Ingame;

/// <summary>The lines one chat widget shows now (<see cref="Meta"/>: its other values, a change of which sends all lines again).</summary>
public sealed record ChatSource(string Window, string Widget, string Meta, IReadOnlyList<ChatLineDto> Lines);

/// <summary>
/// Sends the chat lines apart from the snapshot: all of them once (when the agent connects, when a window comes, when its other values change,
/// or when the agent asks), then only what changed: new lines with the line they go after, lines whose text or translation changed, and the
/// ids of lines that were dropped. Each message has the number of the one before plus one, so the agent can tell when it missed one.
/// </summary>
public sealed class ChatFeed
{
    sealed class State
    {
        public int Epoch;
        public int Seq;
        public string Meta = "";
        public List<long> Order = [];
        public Dictionary<long, string> Signs = [];
    }

    readonly object _gate = new();
    readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    readonly HashSet<string> _resync = new(StringComparer.Ordinal);
    int _epoch;

    static string Key(string window, string widget) => window + "\n" + widget;

    /// <summary>The agent went away or came again: every chat is sent whole next time.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _states.Clear();
            _resync.Clear();
        }
    }

    /// <summary>The agent asks for all lines of a chat again (<paramref name="widget"/> empty: every chat of the window).</summary>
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
    public List<ChatDto> Changes(IReadOnlyList<ChatSource> sources)
    {
        var messages = new List<ChatDto>();
        lock (_gate)
        {
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in sources)
            {
                var key = Key(source.Window, source.Widget);
                if (!live.Add(key)) continue; // one widget id twice in a window: the first one counts
                var lines = Unique(source.Lines);
                if (!_resync.Remove(key) && _states.TryGetValue(key, out var state) && state.Meta == source.Meta && Change(state, source, lines) is { } change)
                {
                    if (change.Lines.Count + change.Changed.Count + change.Removed.Count > 0) messages.Add(change);
                    continue;
                }

                messages.Add(Full(key, source, lines));
            }

            foreach (var gone in _states.Keys.Where(key => !live.Contains(key)).ToList()) _states.Remove(gone); // the window went: whole again when it comes back
            _resync.RemoveWhere(key => !live.Contains(key));
        }

        return messages;
    }

    ChatDto Full(string key, ChatSource source, List<ChatLineDto> lines)
    {
        var state = new State { Epoch = ++_epoch, Seq = 0, Meta = source.Meta };
        foreach (var line in lines)
        {
            state.Order.Add(line.Id);
            state.Signs[line.Id] = Sign(line);
        }

        _states[key] = state;
        return new ChatDto { Window = source.Window, Widget = source.Widget, Epoch = state.Epoch, Seq = 0, Full = true, Lines = lines, Count = lines.Count };
    }

    /// <summary>The change from what was sent; null when it cannot be told as a change (lines that were kept changed their order).</summary>
    static ChatDto? Change(State state, ChatSource source, List<ChatLineDto> lines)
    {
        var current = new HashSet<long>(lines.Select(line => line.Id));
        var dto = new ChatDto { Window = source.Window, Widget = source.Widget, Epoch = state.Epoch, Count = lines.Count };
        foreach (var id in state.Order)
            if (!current.Contains(id)) dto.Removed.Add(id);

        // the lines kept must stay in the same order (new ones may come anywhere between them)
        var kept = 0;
        foreach (var line in lines)
        {
            if (!state.Signs.ContainsKey(line.Id)) continue;
            while (kept < state.Order.Count && !current.Contains(state.Order[kept])) kept++;
            if (kept >= state.Order.Count || state.Order[kept] != line.Id) return null;
            kept++;
        }

        var signs = new Dictionary<long, string>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var sign = Sign(line);
            signs[line.Id] = sign;
            if (!state.Signs.TryGetValue(line.Id, out var before))
            {
                dto.Lines.Add(line);
                dto.After.Add(i == 0 ? 0 : lines[i - 1].Id);
            }
            else if (before != sign) dto.Changed.Add(line);
        }

        if (dto.Lines.Count + dto.Changed.Count + dto.Removed.Count == 0) return dto;
        dto.Seq = ++state.Seq;
        state.Order = lines.Select(line => line.Id).ToList();
        state.Signs = signs;
        return dto;
    }

    /// <summary>What a line looks like (the id already stands for its time, channel, name and words; this is what can change under the same id).</summary>
    static string Sign(ChatLineDto line)
    {
        var sb = new StringBuilder(line.Text.Length + line.Roman.Length + line.Translation.Length + 32);
        sb.Append(line.Text).Append('\u0001').Append(line.Roman).Append('\u0001').Append(line.Translation).Append('\u0001')
            .Append(line.World).Append('\u0001').Append(line.Time).Append('\u0001').Append(line.Self).Append('\u0001').Append(line.CharId).Append('\u0001').Append(line.MsgId);
        foreach (var link in line.Links)
            sb.Append('\u0002').Append(link.ItemId).Append('\u0001').Append(link.Name).Append('\u0001').Append(link.Quality).Append('\u0001').Append(link.Token).Append('\u0001').Append(link.Position).Append('\u0001').Append(link.Master).Append('\u0001').Append(link.Shared).Append('\u0001').Append(link.Notice);
        return sb.ToString();
    }

    /// <summary>Two lines with the same id (the same words said at the same moment) are one line for the window.</summary>
    static List<ChatLineDto> Unique(IReadOnlyList<ChatLineDto> lines)
    {
        var ids = new HashSet<long>();
        var list = new List<ChatLineDto>(lines.Count);
        foreach (var line in lines)
            if (ids.Add(line.Id)) list.Add(line);
        return list;
    }
}
