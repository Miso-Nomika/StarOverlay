namespace StarOverlay.Ingame.Protocol;

/// <summary>
/// The agent's copy of the rows of one list widget whose rows come apart from the snapshot (<see cref="WidgetDto.RowFeed"/>), kept up to date by
/// <see cref="RowsDto"/> messages (a full one, then only changes). No Unity in here, so the service's tests can check that its changes rebuild exactly what it holds.
/// </summary>
public sealed class RowReplica
{
    List<RowDto> _rows = [];

    /// <summary>The rows in their order. A new list after every change that was taken (the list itself is never changed afterwards).</summary>
    public List<RowDto> Rows => _rows;

    public int Epoch { get; private set; }

    public int Seq { get; private set; }

    /// <summary>A full message was taken (and nothing went wrong since).</summary>
    public bool Ready { get; private set; }

    /// <summary>A change did not fit: nothing is taken until the next full message (the agent asks for one).</summary>
    public bool Broken { get; private set; }

    /// <summary>Grows with every message taken (full or change) and with a reset: the window draws its rows again.</summary>
    public int Version { get; private set; }

    /// <summary>Takes one message. False when it did not fit (the replica is then <see cref="Broken"/> until a full message comes).</summary>
    public bool Apply(RowsDto message)
    {
        if (message.Full)
        {
            _rows = Unique(message.Rows);
            Epoch = message.Epoch;
            Seq = message.Seq;
            Ready = true;
            Broken = false;
            Version++;
            return true;
        }

        if (!Ready || Broken) return false; // waiting for a full one: changes on top of an unknown state are dropped
        if (message.Epoch != Epoch || message.Seq != Seq + 1) return Break();

        var next = new List<RowDto>(_rows.Count + message.Rows.Count);
        if (message.Removed.Count > 0)
        {
            var removed = new HashSet<string>(message.Removed, StringComparer.Ordinal);
            foreach (var row in _rows)
                if (!removed.Contains(row.Key)) next.Add(row);
            if (_rows.Count - next.Count != removed.Count) return Break(); // a row to remove that is not here
        }
        else next.AddRange(_rows);

        var at = new Dictionary<string, int>(next.Count, StringComparer.Ordinal);
        for (var i = 0; i < next.Count; i++) at[next[i].Key] = i;
        foreach (var row in message.Rows)
        {
            if (at.TryGetValue(row.Key, out var index)) next[index] = row;
            else
            {
                at[row.Key] = next.Count;
                next.Add(row);
            }
        }

        if (message.Order.Count > 0)
        {
            if (message.Order.Count != next.Count) return Break();
            var ordered = new List<RowDto>(next.Count);
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in message.Order)
            {
                if (!used.Add(key) || !at.TryGetValue(key, out var index)) return Break(); // a key twice or one it does not know
                ordered.Add(next[index]);
            }

            next = ordered;
        }

        if (next.Count != message.Count) return Break(); // something was lost on the way
        _rows = next;
        Seq = message.Seq;
        Version++;
        return true;
    }

    /// <summary>Forgets everything (the service went away): the next full message starts again.</summary>
    public void Reset()
    {
        _rows = [];
        Ready = false;
        Broken = false;
        Version++;
    }

    bool Break()
    {
        Broken = true;
        return false;
    }

    static List<RowDto> Unique(List<RowDto> rows)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<RowDto>(rows.Count);
        foreach (var row in rows)
            if (keys.Add(row.Key)) list.Add(row);
        return list;
    }
}
