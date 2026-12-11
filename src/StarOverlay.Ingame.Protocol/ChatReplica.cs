namespace StarOverlay.Ingame.Protocol;

/// <summary>
/// The agent's copy of the lines of one chat widget, kept up to date by <see cref="ChatDto"/> messages (a full one, then only changes).
/// No Unity in here, so the service's tests can check that its changes rebuild exactly what it holds.
/// </summary>
public sealed class ChatReplica
{
    List<ChatLineDto> _lines = [];

    /// <summary>The lines, oldest first. A new list after every change that was taken (the list itself is never changed afterwards).</summary>
    public List<ChatLineDto> Lines => _lines;

    public int Epoch { get; private set; }

    public int Seq { get; private set; }

    /// <summary>A full message was taken (and nothing went wrong since).</summary>
    public bool Ready { get; private set; }

    /// <summary>A change did not fit: nothing is taken until the next full message (the agent asks for one).</summary>
    public bool Broken { get; private set; }

    /// <summary>Grows with every message taken (full or change).</summary>
    public int Version { get; private set; }

    /// <summary>Grows when a line already shown changed (a translation or romaji arrived): the window draws again even when nothing new came.</summary>
    public int Edits { get; private set; }

    /// <summary>Takes one message. False when it did not fit (the replica is then <see cref="Broken"/> until a full message comes).</summary>
    public bool Apply(ChatDto message)
    {
        if (message.Full)
        {
            _lines = Unique(message.Lines);
            Epoch = message.Epoch;
            Seq = message.Seq;
            Ready = true;
            Broken = false;
            Version++;
            Edits++;
            return true;
        }

        if (!Ready || Broken) return false; // waiting for a full one: changes on top of an unknown state are dropped
        if (message.Epoch != Epoch || message.Seq != Seq + 1 || message.After.Count != message.Lines.Count) return Break();

        var next = new List<ChatLineDto>(_lines.Count + message.Lines.Count);
        if (message.Removed.Count > 0)
        {
            var removed = new HashSet<long>(message.Removed);
            foreach (var line in _lines)
                if (!removed.Contains(line.Id)) next.Add(line);
            if (_lines.Count - next.Count != removed.Count) return Break(); // a line to remove that is not here
        }
        else next.AddRange(_lines);

        var at = new Dictionary<long, int>(next.Count);
        for (var i = 0; i < next.Count; i++) at[next[i].Id] = i;
        for (var i = 0; i < message.Lines.Count; i++)
        {
            var line = message.Lines[i];
            if (at.ContainsKey(line.Id)) return Break(); // already here
            int place;
            if (message.After[i] == 0) place = 0;
            else if (at.TryGetValue(message.After[i], out var before)) place = before + 1;
            else return Break();
            next.Insert(place, line);
            if (place == next.Count - 1) at[line.Id] = place;
            else
            {
                at.Clear();
                for (var j = 0; j < next.Count; j++) at[next[j].Id] = j;
            }
        }

        if (message.Changed.Count > 0)
        {
            foreach (var line in message.Changed)
            {
                if (!at.TryGetValue(line.Id, out var index)) return Break();
                next[index] = line;
            }

            Edits++;
        }

        if (next.Count != message.Count) return Break(); // something was lost on the way
        _lines = next;
        Seq = message.Seq;
        Version++;
        return true;
    }

    /// <summary>Forgets everything (the service went away): the next full message starts again.</summary>
    public void Reset()
    {
        _lines = [];
        Ready = false;
        Broken = false;
        Version++;
    }

    bool Break()
    {
        Broken = true;
        return false;
    }

    static List<ChatLineDto> Unique(List<ChatLineDto> lines)
    {
        var ids = new HashSet<long>();
        var list = new List<ChatLineDto>(lines.Count);
        foreach (var line in lines)
            if (ids.Add(line.Id)) list.Add(line);
        return list;
    }
}
