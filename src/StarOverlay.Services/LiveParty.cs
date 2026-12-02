namespace StarOverlay.Framework;

public sealed record PartyApplicant(
    string ApplyId,
    long CharId,
    string Name,
    int ProfessionId,
    string Profession,
    long FightPoint,
    int SeasonStrength,
    DateTime At,
    int ApplyType = 0,
    int TalentId = 0,
    int MasterScore = -1,
    bool MasterShown = true);

public static class LiveParty
{
    static readonly object Gate = new();
    static readonly Dictionary<string, PartyApplicant[]> _applies = [];
    static readonly Dictionary<long, string> _seenById = [];
    static PartyApplicant[] _rows = [];
    static int _generation;
    static readonly Dictionary<long, (int Score, bool Shown)> _masters = []; // the master scores read from the game (-1 = not read yet)
    static bool _active;
    static string _failedApply = "";
    static long _failedUntilMs;

    /// <summary>Raised when the plugin is switched on or off or a master score is wanted: the agent is told.</summary>
    public static event Action? Changed;

    /// <summary>The party join plugin is loaded (the agent reads and calls the game only then).</summary>
    public static bool Active
    {
        get { lock (Gate) return _active; }
    }

    /// <summary>
    /// A plugin that is loaded switches this on, one that is unloaded switches it off. The service builds the plugins of a new host before it lets the old host go
    /// (switching any plugin on or off does that), so the old and the new instance of the same plugin are both there for a moment: the plugin counts as on
    /// while at least one instance holds it.
    /// </summary>
    public static void SetActive(bool active)
    {
        lock (Gate)
        {
            _holders = Math.Max(0, _holders + (active ? 1 : -1));
            var now = _holders > 0;
            if (_active == now) return;
            _active = now;
            if (!now) _masters.Clear();
        }

        Changed?.Invoke();
    }

    static int _holders;

    /// <summary>The characters in the list whose master score has not been read yet.</summary>
    public static IReadOnlyList<long> Need
    {
        get
        {
            lock (Gate) return _applies.Values.SelectMany(people => people).Select(person => person.CharId).Where(id => id != 0 && !_masters.ContainsKey(id)).Distinct().ToArray();
        }
    }

    /// <summary>What the agent read from the game: "charId|score|shown" per line.</summary>
    public static void NoteMasters(IEnumerable<(long CharId, int Score, bool Shown)> scores)
    {
        lock (Gate)
        {
            foreach (var (charId, score, shown) in scores) _masters[charId] = (score, shown);
            if (ApplyKnown()) Publish();
        }
    }

    /// <summary>
    /// The player pressed accept or reject on an application: asks the agent to hand it to the game (the game request "party.accept" / "party.reject").
    /// The agent itself reports what the game did with it (<see cref="NoteDealt"/>), so the answer of the request is not needed here.
    /// </summary>
    public static void RequestDeal(string applyId, bool accept)
    {
        if (applyId.Length == 0) return;
        _ = GameLink.Request(Gate, "party.join", accept ? "party.accept" : "party.reject", applyId);
    }

    /// <summary>The game took the answer (the application leaves the list) or refused it (the row says so for three seconds).</summary>
    public static void NoteDealt(string applyId, bool ok, long nowMs)
    {
        if (ok)
        {
            Remove(applyId);
            return;
        }

        lock (Gate)
        {
            _failedApply = applyId;
            _failedUntilMs = nowMs + 3000;
            Publish();
        }
    }

    /// <summary>The application whose answer the game refused just now (shown for three seconds), or empty.</summary>
    public static string RecentFailure(long nowMs)
    {
        lock (Gate) return nowMs < _failedUntilMs ? _failedApply : "";
    }

    public static int Generation => Volatile.Read(ref _generation);

    public static IReadOnlyList<PartyApplicant> Rows => Volatile.Read(ref _rows) ?? [];

    public static void Replace(string applyId, PartyApplicant[] people)
    {
        if (applyId.Length == 0) return;
        lock (Gate)
        {
            if (people.Length == 0) _applies.Remove(applyId);
            else _applies[applyId] = people.Select(Decorate).ToArray();
            Publish();
        }

        if (Active) Changed?.Invoke(); // the agent learns whose master score is wanted
    }

    public static void Forget(long charId)
    {
        if (charId == 0) return;
        lock (Gate)
        {
            _seenById.Remove(charId);
            if (ApplyKnown()) Publish();
        }
    }

    public static void NoteSeen(long charId, string spec)
    {
        if (charId == 0 || !PartyJobs.IsSpec(spec)) return;
        lock (Gate)
        {
            _seenById[charId] = spec;
            if (ApplyKnown()) Publish();
        }
    }

    public static void Remove(string applyId)
    {
        if (applyId.Length == 0) return;
        lock (Gate)
        {
            var removed = _applies.Remove(applyId);
            foreach (var key in _applies.Keys.ToArray())
            {
                if (!_applies[key].Any(person => person.ApplyId == applyId)) continue;
                _applies.Remove(key);
                removed = true;
            }

            if (removed) Publish();
        }
    }

    public static void RemoveType(int applyType)
    {
        lock (Gate)
        {
            var removed = false;
            foreach (var key in _applies.Keys.ToArray())
            {
                if (!_applies[key].Any(person => person.ApplyType == applyType)) continue;
                _applies.Remove(key);
                removed = true;
            }

            if (removed) Publish();
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            _applies.Clear();
            Publish();
        }
    }

    static bool ApplyKnown()
    {
        var changed = false;
        foreach (var key in _applies.Keys.ToArray())
        {
            var next = _applies[key].Select(person =>
            {
                var updated = Decorate(person);
                if (updated != person) changed = true;
                return updated;
            }).ToArray();
            _applies[key] = next;
        }

        return changed;
    }

    static PartyApplicant Decorate(PartyApplicant person)
    {
        var profession = PartyJobs.Base(person.ProfessionId);
        var family = PartyJobs.Normalize(person.ProfessionId);
        // the saved spec is shown only for the same profession, from the current season on (an older season's gear and spec are history), and when
        // the applicant's fight power is not below the saved one (a lower power means the build was changed since)
        if (person.CharId != 0 && family != 0 && SpecBook.TryGet(person.CharId, out var saved, out _, out var savedFight)
            && SpecBook.SeasonOf(person.CharId) >= SpecBook.CurrentSeason
            && PartyJobs.ProfessionOf(saved) == family
            && person.FightPoint >= savedFight)
            profession = saved;
        else if (person.CharId != 0 && family != 0 && _seenById.TryGetValue(person.CharId, out var seen) && PartyJobs.ProfessionOf(seen) == family)
            profession = seen;
        if (profession.Length == 0) profession = person.Profession;
        var master = person.CharId != 0 && _masters.TryGetValue(person.CharId, out var read) ? read : (Score: -1, Shown: true);
        return profession == person.Profession && master.Score == person.MasterScore && master.Shown == person.MasterShown
            ? person
            : person with { Profession = profession, MasterScore = master.Score, MasterShown = master.Shown };
    }

    static void Publish()
    {
        var rows = _applies.Values
            .SelectMany(people => people)
            .OrderByDescending(person => person.At)
            .ThenBy(person => person.Name, StringComparer.Ordinal)
            .ToArray();
        Volatile.Write(ref _rows, rows);
        Interlocked.Increment(ref _generation);
    }
}
