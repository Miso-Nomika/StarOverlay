using System.Globalization;

namespace StarOverlay.CollectFinder;

/// <summary>A collectable of the scene as the game told it: <see cref="Kind"/> 2 = a treasure chest, 0 = something to read.</summary>
/// <see cref="Opened"/>: the server's personal states of the map have it opened or picked up (and the game does not show it).
internal sealed record CollectItem(int Uid, int Kind, int ConfigId, double X, double Y, double Z, bool Spawned, bool Read, string Name, int Template = 0, bool Opened = false)
{
    internal const int Chest = 2;
    internal const int Book = 0;
    internal const int Event = 3; // an object of a time-limited event (not a CollectionTable.Type: given by CollectKind)

    internal bool IsChest => Kind == Chest;

    internal bool IsEvent => Kind == Event;
}

/// <summary>A collectable of the map's table (read once per map); <see cref="Template"/> is its interaction (1001 a chest, 1006 a thing to read).</summary>
internal sealed record CollectEntry(int Uid, int Kind, int ConfigId, double X, double Y, double Z, string Name, int Template = 0);

/// <summary>
/// The map's collectables (<see cref="CollectScripts.Tables"/>, once per map), the things to read already read (then, and again after a pick-up) and the collectables the server's
/// personal states have opened (<see cref="ParseStates"/>; null: not known, the guesses of <see cref="CollectTracker"/> stand in).
/// </summary>
internal sealed record CollectMap(int Scene, long CharId, IReadOnlyList<CollectEntry> Entries, IReadOnlySet<int> Read, IReadOnlySet<int>? Opened = null)
{
    /// <summary>
    /// The answer of the agent's "collect.states" ("p|uuid|uid|type|state|time" lines): the uids of the collectables (type 16) the character's personal states have in a state
    /// other than 0 (measured: 1 with the time of the opening for every chest opened and thing to read picked up). "empty": none; null for "none" or anything not read.
    /// </summary>
    internal static IReadOnlySet<int>? ParseStates(string? text)
    {
        if (text == "empty") return new HashSet<int>();
        if (string.IsNullOrEmpty(text) || !text.StartsWith("p|", StringComparison.Ordinal) && !text.StartsWith("s|", StringComparison.Ordinal)) return null;
        var opened = new HashSet<int>();
        foreach (var raw in text.Split('\n'))
        {
            var parts = raw.Trim('\r').Split('|');
            if (parts.Length < 6 || parts[0] != "p" || parts[3] != "16") continue;
            if (int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) && int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var state) && state != 0)
                opened.Add(uid);
        }

        return opened;
    }

    /// <summary>The text of <see cref="CollectScripts.Tables"/>; null for "wait" or anything not read.</summary>
    internal static CollectMap? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var lines = text.Split('\n');
        var head = lines[0].Trim('\r').Split('|');
        if (head.Length < 3 || head[0] != "head" || !int.TryParse(head[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var scene)) return null;
        long.TryParse(head[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var charId);
        var entries = new List<CollectEntry>();
        var read = new HashSet<int>();
        for (var i = 1; i < lines.Length; i++)
        {
            var parts = lines[i].Trim('\r').Split('|', 11);
            if (parts.Length < 11 || parts[0] != "i") continue;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid)
                || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kind)
                || !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var config)
                || !CollectLook.Real(parts[4], out var x) || !CollectLook.Real(parts[5], out var y) || !CollectLook.Real(parts[6], out var z)) continue;
            int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out var template);
            if (!int.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var itemType)) itemType = -1;
            kind = CollectKind.Of(kind, template, itemType);
            if (kind < 0) continue; // a field of crops, a gathering spot ...: not listed
            entries.Add(new CollectEntry(uid, kind, config, x, y, z, parts[10], template));
            if (parts[7] == "1") read.Add(uid);
        }

        return new CollectMap(scene, charId, entries, read);
    }

    /// <summary>The text of <see cref="CollectScripts.Books"/> ("read|1,2"): the uids read; null when it cannot be read.</summary>
    internal static IReadOnlySet<int>? ParseRead(string? text) =>
        text is not null && text.StartsWith("read|", StringComparison.Ordinal) ? CollectLook.Ids(text[5..]) : null;
}

/// <summary>
/// The regular look (the agent's "collect.look", C# values only): how often the game's main screen came back (a new value: the map may have changed), where the player stands
/// and the collectables the game sent for the area, and where the game's camera looks on the ground (<see cref="Yaw"/>, degrees: 0 = +z, 90 = +x; null without a camera).
/// <see cref="Idle"/>: the agent read nothing (loading, the window not drawn, no player).
/// </summary>
internal sealed record CollectLook(int Screen, double X, double Y, double Z, IReadOnlySet<int> Near, double Ms, double? Yaw = null, string States = "")
{
    internal static readonly CollectLook Idle = new(-1, 0, 0, 0, new HashSet<int>(), 0);

    internal bool IsIdle => Screen < 0;

    /// <summary>
    /// Nothing worth a new list since <paramref name="last"/>: the same map, the player moved less than <paramref name="meters"/> (in a straight line, the height counted), the
    /// same collectables sent and the same states. (The distances, arrows and heights shown follow the player in the game itself, several times a second.)
    /// </summary>
    internal bool SameAs(CollectLook? last, double meters = 1) =>
        last is { IsIdle: false } && !IsIdle && Screen == last.Screen
        && (X - last.X) * (X - last.X) + (Y - last.Y) * (Y - last.Y) + (Z - last.Z) * (Z - last.Z) < meters * meters
        && Near.SetEquals(last.Near) && States == last.States; // a turn of the camera: the game writes the arrows itself (RowDto.Live), the list stays

    /// <summary>The distance (in a straight line, the height counted) to the nearest collectable of <paramref name="map"/> the game sent (double.MaxValue: none).</summary>
    internal double Nearest(CollectMap map) =>
        map.Entries.Where(e => Near.Contains(e.Uid)).Select(e => CollectText.Length(e.X - X, e.Y - Y, e.Z - Z)).DefaultIfEmpty(double.MaxValue).Min();

    /// <summary>The answer of "collect.look"; <see cref="Idle"/> for "hidden", "closed", "wait"; null for anything not read.</summary>
    internal static CollectLook? Parse(string? text)
    {
        if (text is "hidden" or "closed" or "wait") return Idle;
        if (string.IsNullOrEmpty(text)) return null;
        int? screen = null;
        double x = 0, y = 0, z = 0, ms = 0;
        double? yaw = null;
        var states = "";
        var position = false;
        IReadOnlySet<int> near = new HashSet<int>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim('\r');
            var cut = line.IndexOf('|');
            if (cut < 0) continue;
            var value = line[(cut + 1)..];
            switch (line[..cut])
            {
                case "screen" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s):
                    screen = s;
                    break;
                case "pos":
                    var bits = value.Split('|');
                    position = bits.Length == 3 && Real(bits[0], out x) && Real(bits[1], out y) && Real(bits[2], out z);
                    break;
                case "near":
                    near = Ids(value);
                    break;
                case "states":
                    states = value;
                    break;
                case "yaw" when Real(value, out var turned):
                    yaw = turned;
                    break;
                case "ms":
                    Real(value, out ms);
                    break;
            }
        }

        return screen is { } n && n >= 0 && position ? new CollectLook(n, x, y, z, near, ms, yaw, states) : null;
    }

    internal static bool Real(string text, out double value) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    internal static IReadOnlySet<int> Ids(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(bit => int.TryParse(bit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) ? uid : -1).Where(uid => uid >= 0).ToHashSet();
}

/// <summary>The map put together with a look: the scene, the character, where the player stands, where the camera looks and the collectables of the scene.</summary>
internal sealed record CollectSnapshot(int Scene, long CharId, double X, double Y, double Z, IReadOnlyList<CollectItem> Items, double? Yaw = null)
{
    internal static CollectSnapshot Compose(CollectMap map, CollectLook look) =>
        new(map.Scene, map.CharId, look.X, look.Y, look.Z,
            map.Entries.Select(e => new CollectItem(e.Uid, e.Kind, e.ConfigId, e.X, e.Y, e.Z, look.Near.Contains(e.Uid), map.Read.Contains(e.Uid), e.Name, e.Template,
                map.Opened?.Contains(e.Uid) == true)).ToList(),
            look.Yaw);

    /// <summary>The distance from the player to an item in a straight line, the height counted.</summary>
    internal double Distance(CollectItem item) => CollectText.Length(item.X - X, item.Y - Y, item.Z - Z);

    /// <summary>Which way the item lies as seen along the camera (<see cref="CollectText.Arrow"/>); empty without a camera.</summary>
    internal string Arrow(CollectItem item) => CollectText.Arrow(item.X - X, item.Z - Z, Yaw);
}

/// <summary>
/// A row of the list: the item, its distance (in a straight line, the height counted), how much higher (+) or lower (-) it is than the player, the arrow of its way as seen along
/// the camera and whether it was got already (drawn see-through).
/// </summary>
internal sealed record CollectRow(CollectItem Item, double Distance, double Rise, string Arrow = "", bool Got = false, bool Inactive = false);

/// <summary>
/// Which chests were opened. The game does not tell it (no record in the character's data): a chest that was opened is not sent any more, while one that was not is sent
/// within about 65 m (measured). So a chest counts as opened when
/// <list type="bullet">
/// <item>its button was pressed here and its entity went away within <see cref="PendingMs"/> (the next look after it went), or</item>
/// <item>it was there in this visit of the scene and went away while the player is within <see cref="SureRange"/> of it and the area is loaded (opened by hand: the next look), or</item>
/// <item>it stays missing for <see cref="MissesToOpen"/> looks in a row while the player is within <see cref="SureRange"/> of it (in a straight line), the scene has been there
/// <see cref="SettleMs"/> already and the game sends other collectables (so the area is loaded).</item>
/// </list>
/// A chest counted as opened that shows up again is taken back (a regenerating chest, or a wrong guess). The opened chests are kept per character and scene
/// (<see cref="Key"/>, saved by the plugin). A thing to read is done when the game's handbook has it (<see cref="CollectItem.Read"/>), it went away after its button, or it was
/// there in this visit and went away near the player (picked up by hand; not saved: the handbook has it by the next map). What is done stays listed, see-through, at the bottom.
/// </summary>
internal sealed class CollectTracker
{
    internal const double SureRange = 40;
    internal const int MissesToOpen = 3;
    internal const long SettleMs = 5000;
    internal const long PendingMs = 10_000;
    internal const double EventRange = 30; // an event object not opened this near the player is shown by the game while its event is on

    private readonly Func<string, string?> _load;
    private readonly HashSet<int> _opened = [];
    private readonly Dictionary<int, int> _misses = [];
    private readonly Dictionary<int, long> _pending = [];
    private readonly HashSet<int> _seen = [];     // there in this visit of the scene
    private readonly HashSet<int> _vanished = []; // things to read that went near the player
    private readonly HashSet<int> _eventsShown = [];  // event interactions the game shows an object of (the event is on)
    private readonly HashSet<int> _eventsMissing = []; // event interactions with an object not opened near the player that the game does not show
    private readonly HashSet<int> _eventsAllGot = [];  // event interactions of the map whose objects are all opened (nothing left to do there)
    private long _since;

    internal CollectTracker(Func<string, string?> load) => _load = load;

    internal int Scene { get; private set; } = -1;

    internal long CharId { get; private set; } = -1;

    /// <summary>The setting the opened chests of a character and scene are saved in.</summary>
    internal static string Key(long charId, int scene) => "opened." + charId.ToString(CultureInfo.InvariantCulture) + "." + scene.ToString(CultureInfo.InvariantCulture);

    internal string CurrentKey => Key(CharId, Scene);

    internal IReadOnlyCollection<int> Opened => _opened;

    /// <summary>A chest near the player is missing and being counted (the looks must go on even while the player stands still).</summary>
    internal bool Judging => _misses.Count > 0;

    /// <summary>The saved text of the opened chests ("12,40,133").</summary>
    internal string Saved => string.Join(",", _opened.OrderBy(uid => uid).Select(uid => uid.ToString(CultureInfo.InvariantCulture)));

    internal static IEnumerable<int> ReadSaved(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(bit => int.TryParse(bit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) ? uid : -1).Where(uid => uid >= 0);

    /// <summary>The button of <paramref name="uid"/> was pressed and the game took it.</summary>
    internal void Pressed(int uid, long nowMs) => _pending[uid] = nowMs;

    internal bool IsPending(int uid, long nowMs) => _pending.TryGetValue(uid, out var at) && nowMs - at < PendingMs;

    /// <summary>
    /// Takes in a new look; true when the opened chests changed (to be saved). <paramref name="guess"/>: the server's personal states are not known, so a chest missing a few
    /// looks near the player is taken as opened (with them that guess is not needed: they name every chest opened).
    /// </summary>
    internal bool Update(CollectSnapshot look, long nowMs, bool guess = true)
    {
        var changed = false;
        if (look.Scene != Scene || look.CharId != CharId)
        {
            Scene = look.Scene;
            CharId = look.CharId;
            _opened.Clear();
            foreach (var uid in ReadSaved(_load(CurrentKey))) _opened.Add(uid);
            _misses.Clear();
            _pending.Clear();
            _seen.Clear();
            _vanished.Clear();
            _eventsShown.Clear();
            _eventsMissing.Clear();
            _eventsAllGot.Clear();
            _since = nowMs;
        }

        foreach (var gone in _pending.Where(pair => nowMs - pair.Value >= PendingMs).Select(pair => pair.Key).ToList()) _pending.Remove(gone);
        var loaded = nowMs - _since >= SettleMs && look.Items.Any(item => item.Spawned);
        var settled = nowMs - _since >= SettleMs;
        foreach (var item in look.Items)
        {
            if (item.IsEvent)
            {
                if (item.Spawned) _eventsShown.Add(item.Template);
                else if (settled && !item.Opened && !_seen.Contains(item.Uid) && look.Distance(item) <= EventRange) _eventsMissing.Add(item.Template);
            }

            if (item.Spawned)
            {
                _misses.Remove(item.Uid);
                _seen.Add(item.Uid);
                _vanished.Remove(item.Uid);
                if (item.IsChest && !_pending.ContainsKey(item.Uid) && _opened.Remove(item.Uid)) changed = true; // there again: not opened after all
                continue;
            }

            var near = loaded && look.Distance(item) <= SureRange;
            if (!item.IsChest)
            {
                // a thing to read is known by the handbook; one picked up by hand goes from the list as soon as it went
                if (near && _seen.Remove(item.Uid)) _vanished.Add(item.Uid);
                continue;
            }

            if (_opened.Contains(item.Uid)) continue;
            if (near && _seen.Remove(item.Uid))
            {
                _opened.Add(item.Uid); // there in this visit and went near the player: opened (by hand, or by the game)
                _misses.Remove(item.Uid);
                _pending.Remove(item.Uid);
                changed = true;
                continue;
            }

            if (_pending.ContainsKey(item.Uid))
            {
                _opened.Add(item.Uid); // pressed here and gone
                _pending.Remove(item.Uid);
                changed = true;
                continue;
            }

            if (!near || !guess)
            {
                _misses.Remove(item.Uid);
                continue;
            }

            var misses = _misses.GetValueOrDefault(item.Uid) + 1;
            _misses[item.Uid] = misses;
            if (misses < MissesToOpen) continue;
            _opened.Add(item.Uid);
            _misses.Remove(item.Uid);
            changed = true;
        }

        _eventsAllGot.Clear();
        foreach (var group in look.Items.Where(item => item.IsEvent).GroupBy(item => item.Template))
            if (group.All(item => Done(item, nowMs))) _eventsAllGot.Add(group.Key);
        return changed;
    }

    /// <summary>
    /// Whether the item was got (listed see-through at the bottom, not opened automatically): opened by the server's states and not shown by the game (one that is shown again
    /// came back), read, opened, picked up by hand, or opened here a moment ago (a chest stays a few seconds while it fades; when it is still
    /// there after <see cref="PendingMs"/> the opening did not take, and it is listed again).
    /// </summary>
    internal bool Done(CollectItem item, long nowMs) =>
        item.Read || (item.Opened && !item.Spawned) || (item.IsChest ? _opened.Contains(item.Uid) : _vanished.Contains(item.Uid)) || IsPending(item.Uid, nowMs);

    /// <summary>
    /// Whether an event object belongs to an event that is not on now: in this visit an object of its interaction not opened was within <see cref="EventRange"/> of the player
    /// while the game did not show it, and the game showed none of that interaction. (Measured in scene 8: 137 별밤의 빛 within 60 m, the nearest 1 m away, none shown by the
    /// game; the anniversary event is over.) No table says when an event is on: CollectionTable.AppearDisAppearCfg is all zero, VisibleCondition empty.
    /// An event whose objects on this map are all opened and none shown counts the same: it cannot be told from one that is over, and there is nothing left to do in it.
    /// This comes before "got": every object of such an event, opened or not, is an event not on.
    /// </summary>
    internal bool Inactive(CollectItem item) =>
        item.IsEvent && !_eventsShown.Contains(item.Template) && (_eventsMissing.Contains(item.Template) || _eventsAllGot.Contains(item.Template));

    /// <summary>
    /// The items of the kinds asked for: those still to get first, then those got already (unless <paramref name="got"/> is false), then the event objects of an event not on
    /// (unless <paramref name="inactive"/> is false), each nearest first.
    /// </summary>
    internal IReadOnlyList<CollectRow> Rows(CollectSnapshot look, long nowMs, bool chests, bool books, bool got = true, bool events = true, bool inactive = true) =>
        look.Items.Where(item => item.IsEvent ? events : item.IsChest ? chests : books)
            .Select(item => (Item: item, Inactive: Inactive(item)))
            .Select(pair => new CollectRow(pair.Item, look.Distance(pair.Item), pair.Item.Y - look.Y, look.Arrow(pair.Item), !pair.Inactive && Done(pair.Item, nowMs), pair.Inactive))
            .Where(row => (got || !row.Got) && (inactive || !row.Inactive))
            .OrderBy(row => row.Got ? 1 : row.Inactive ? 2 : 0).ThenBy(row => row.Distance).ThenBy(row => row.Item.Uid).ToList();

    /// <summary>The chests and the things to read still to get (both kinds, whatever is shown).</summary>
    internal (int Chests, int Books) Left(CollectSnapshot look, long nowMs) =>
        (look.Items.Count(item => item.IsChest && !Done(item, nowMs)), look.Items.Count(item => item.Kind == CollectItem.Book && !Done(item, nowMs)));

    /// <summary>The event objects still to get of events that are on; -1 when the map has none.</summary>
    internal int EventsLeft(CollectSnapshot look, long nowMs) =>
        look.Items.Any(item => item.IsEvent) ? look.Items.Count(item => item.IsEvent && !Done(item, nowMs) && !Inactive(item)) : -1;
}

/// <summary>How a row reads.</summary>
/// <summary>
/// Keeps the order of the list steady while the player walks: the rows stay where they were until one is nearer than a row above it (in its group) by more than
/// <see cref="Margin"/>, or a row came that was not there; only then the list is put nearest first again. So the window gets a new order only when it really
/// changed, not at every step two rows at almost the same distance swap.
/// </summary>
internal sealed class RowOrder
{
    private List<int> _uids = [];

    /// <summary>How much nearer a row must be than one above it to move up: 3 m, or a tenth of the distance when that is more.</summary>
    internal static double Margin(double distance) => Math.Max(3, distance * 0.1);

    internal static int Group(CollectRow row) => row.Got ? 1 : row.Inactive ? 2 : 0;

    /// <summary>The order last given (the uids), for tests.</summary>
    internal IReadOnlyList<int> Last => _uids;

    /// <summary>Forgets the order (another map): the next list is taken as it is.</summary>
    internal void Reset() => _uids = [];

    /// <summary><paramref name="sorted"/> (groups in order, nearest first in each) in the order kept, or as it is when that order no longer holds.</summary>
    internal IReadOnlyList<CollectRow> Arrange(IReadOnlyList<CollectRow> sorted)
    {
        var byUid = new Dictionary<int, CollectRow>(sorted.Count);
        foreach (var row in sorted) byUid.TryAdd(row.Item.Uid, row);
        var kept = new List<CollectRow>(sorted.Count);
        foreach (var uid in _uids)
            if (byUid.TryGetValue(uid, out var row)) kept.Add(row);

        var result = kept.Count == byUid.Count && Holds(kept) ? kept : sorted;
        _uids = result.Select(row => row.Item.Uid).ToList();
        return result;
    }

    // the groups stay in order, and within a group no row is nearer than the farthest above it by more than the margin
    private static bool Holds(List<CollectRow> rows)
    {
        var group = -1;
        var farthest = 0.0;
        foreach (var row in rows)
        {
            var g = Group(row);
            if (g < group) return false;
            if (g > group)
            {
                group = g;
                farthest = row.Distance;
                continue;
            }

            if (row.Distance < farthest - Margin(farthest)) return false;
            farthest = Math.Max(farthest, row.Distance);
        }

        return true;
    }
}

internal static class CollectText
{
    /// <summary>"월드 일반 보물 상자" → "일반 보물 상자": the word "월드" says nothing in the list.</summary>
    internal static string Name(CollectItem item) => item.Name.StartsWith("월드 ", StringComparison.Ordinal) ? item.Name[3..] : item.Name;

    /// <summary>
    /// "23m", then the arrow of its way when there is one, then the height when it is 3 m or more with a filled triangle (so it is not taken for a way): "23m ↗ ▲12",
    /// "8m ← ▼5", "4m".
    /// </summary>
    internal static string Distance(double distance, double rise, string arrow = "")
    {
        var text = Math.Round(distance).ToString("0", CultureInfo.InvariantCulture) + "m";
        if (arrow.Length > 0) text += " " + arrow;
        if (Math.Abs(rise) < 3) return text;
        return text + (rise > 0 ? " ▲" : " ▼") + Math.Round(Math.Abs(rise)).ToString("0", CultureInfo.InvariantCulture);
    }

    internal static double Length(double dx, double dy, double dz) => Math.Sqrt(dx * dx + dy * dy + dz * dz);

    private static readonly string[] Arrows = ["↑", "↗", "→", "↘", "↓", "↙", "←", "↖"];

    /// <summary>
    /// The way to a point <paramref name="dx"/>, <paramref name="dz"/> away on the ground as seen along the camera looking at <paramref name="yaw"/> degrees (Unity: 0 = +z,
    /// 90 = +x): ↑ ahead, → to the right, ↓ behind, ← to the left and the four between, each 45 degrees wide. Empty without a camera or for a point right here.
    /// </summary>
    internal static string Arrow(double dx, double dz, double? yaw)
    {
        if (yaw is null || dx * dx + dz * dz < 0.01) return "";
        var bearing = Math.Atan2(dx, dz) * 180 / Math.PI;
        var turn = ((bearing - yaw.Value) % 360 + 360) % 360;
        return Arrows[(int)Math.Floor((turn + 22.5) / 45) % 8];
    }

    /// <summary>How far apart two directions are in degrees (0 to 180).</summary>
    internal static double Turn(double a, double b)
    {
        var d = Math.Abs(a - b) % 360;
        return d > 180 ? 360 - d : d;
    }

    internal const int NormalColor = 0x9FC9D9;  // mithril: silver with a blue tint
    internal const int AdvancedColor = 0xFFC94A; // gold
    internal const int LuxuryColor = 0xF4F8FF;   // white, like a diamond
    internal const int BookColor = 0xB4B8BE;     // a neutral grey a little lighter than the usual muted grey, so it is not taken for a see-through row
    internal const int EventColor = 0xC77DFF;    // purple

    /// <summary>The stripe at the left of a row: luxury white, advanced gold, normal mithril, a thing to read grey, an event purple.</summary>
    internal static int Stripe(CollectItem item) =>
        item.IsEvent ? EventColor : !item.IsChest ? BookColor : item.Name.Contains("호화", StringComparison.Ordinal) ? LuxuryColor : item.Name.Contains("고급", StringComparison.Ordinal) ? AdvancedColor : NormalColor;
}

/// <summary>What the server answered to an opening sent as a request (<see cref="AutoOpener.Classify"/>).</summary>
internal enum OpenAnswer
{
    Opened,          // ErrSuccess (0)
    DistanceRefused, // ErrInteractionDistance (4952)
    Refused,         // any other error, or the call failed
    Unknown,         // no answer read
}

/// <summary>One automatic opening: the item, and whether it is sent as the request (true) or the game's own button is pressed (false).</summary>
internal sealed record AutoOpen(CollectItem Item, bool Send);

/// <summary>
/// The automatic opening ("자동 열기/줍기", off by default): which collectable to open now and how.
/// <list type="bullet">
/// <item>As the request the game's button sends (World.Interaction through the game's own function, the agent's "collect.open … send") when the item is within
/// <see cref="SendRange"/> in a straight line (the height counted) and <see cref="Height"/> up or down. Measured: the server took 4.03 m on the ground (4.07 m in a straight
/// line) and answered ErrInteractionDistance at 10 m; the range keeps a little inside what it took.</item>
/// <item>By pressing the game's own button (within its 2 m) on a map where the server answered ErrInteractionDistance once in this run, and for an item the server refused that
/// way: within <see cref="PressRange"/>.</item>
/// </list>
/// Only one not got yet and sent by the server. One opening at a time: after one nothing else is started for <see cref="GapMs"/>, and the opened item counts as got while its
/// result is awaited (the tracker's pending time). An item still there afterwards is tried again not before <see cref="RetryMs"/> after the last try, at most
/// <see cref="MaxTries"/> times in all (a new map starts the counts anew). An item the server refused otherwise is left alone for the run.
/// </summary>
internal sealed class AutoOpener
{
    internal const double SendRange = 3.8;
    internal const double PressRange = 2.5;
    internal const double Height = 2.5;
    internal const int MaxTries = 3;
    internal const long RetryMs = CollectTracker.PendingMs + 2000;
    internal const long GapMs = 1500;
    internal const int Success = 0, DistanceError = 4952;

    private readonly Dictionary<int, (int Tries, long At)> _tries = [];
    private readonly HashSet<int> _pressScenes = [];
    private readonly HashSet<(int Scene, int Uid)> _noSend = [];
    private readonly HashSet<(int Scene, int Uid)> _stopped = [];
    private long _lastAt = long.MinValue / 4;
    private int _scene = -1;

    /// <summary>Whether openings on <paramref name="scene"/> are sent as the request (no ErrInteractionDistance there in this run).</summary>
    internal bool Sends(int scene) => !_pressScenes.Contains(scene);

    /// <summary>The opening to start now, or null. <paramref name="on"/>: the setting; the try is counted at once.</summary>
    internal AutoOpen? Next(bool on, CollectSnapshot look, CollectTracker tracker, long nowMs)
    {
        if (look.Scene != _scene)
        {
            _scene = look.Scene;
            _tries.Clear();
        }

        if (!on || nowMs - _lastAt < GapMs) return null;
        var pick = look.Items
            .Where(item => item.Spawned && !item.IsEvent && !tracker.Done(item, nowMs) && !_stopped.Contains((look.Scene, item.Uid))) // events: not until their opening is measured
            .Select(item => new AutoOpen(item, CanSend(look.Scene, item)))
            .Where(open => look.Distance(open.Item) <= (open.Send ? SendRange : PressRange) && Math.Abs(open.Item.Y - look.Y) <= Height)
            .Where(open => !_tries.TryGetValue(open.Item.Uid, out var t) || (t.Tries < MaxTries && nowMs - t.At >= RetryMs))
            .OrderBy(open => look.Distance(open.Item)).ThenBy(open => open.Item.Uid)
            .FirstOrDefault();
        if (pick is null) return null;
        _tries[pick.Item.Uid] = (_tries.GetValueOrDefault(pick.Item.Uid).Tries + 1, nowMs);
        _lastAt = nowMs;
        return pick;
    }

    private bool CanSend(int scene, CollectItem item) =>
        Sends(scene) && (item.Template is 1001 or 1006) && !_noSend.Contains((scene, item.Uid));

    internal int TriesOf(int uid) => _tries.GetValueOrDefault(uid).Tries;

    /// <summary>The agent's "collect.result" answer read: "answer|0", "answer|4952", "answer|123", "answer|error|why", "answer|wait", "none".</summary>
    internal static OpenAnswer Classify(string? answer)
    {
        if (answer is null || !answer.StartsWith("answer|", StringComparison.Ordinal)) return OpenAnswer.Unknown;
        var value = answer[7..];
        if (value == "wait") return OpenAnswer.Unknown;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var code))
            return code == Success ? OpenAnswer.Opened : code == DistanceError ? OpenAnswer.DistanceRefused : OpenAnswer.Refused;
        return OpenAnswer.Refused;
    }

    /// <summary>
    /// What the server answered to a request sent for <paramref name="uid"/> on <paramref name="scene"/>: a distance refusal turns the map to the game's button for the run (and
    /// the item is not sent again); any other refusal leaves the item alone for the run.
    /// </summary>
    internal void Answer(int scene, int uid, OpenAnswer answer)
    {
        switch (answer)
        {
            case OpenAnswer.DistanceRefused:
                _pressScenes.Add(scene);
                _noSend.Add((scene, uid));
                break;
            case OpenAnswer.Refused:
                _stopped.Add((scene, uid));
                break;
        }
    }
}

/// <summary>
/// When the server's personal states are read (the agent's "collect.states"): when a map came and when the mark of the regular look changed. A read that failed (or no states to
/// read) is not tried again with the same mark at every look but after <see cref="RetryMs"/>; meanwhile the guesses of <see cref="CollectTracker"/> stand in.
/// </summary>
internal sealed class StatesRead
{
    internal const long RetryMs = 30_000;

    private string? _mark;
    private bool _failed;
    private long _retryAt;

    internal void NewMap() => _mark = null;

    internal bool Due(string mark, long nowMs) => _mark is null || mark != _mark || (_failed && nowMs >= _retryAt);

    internal void Done(string mark, bool ok, long nowMs)
    {
        _mark = mark;
        _failed = !ok;
        _retryAt = nowMs + RetryMs;
    }
}

/// <summary>
/// Which collectables of the map's table are listed. CollectionTable.Type alone is not enough (measured in scene 9: "밀밭", a field of crops, is Type 0 with interaction
/// template 1022 and gives an item of ItemTable.Type 109; "장난꾸러기 호박", an event pumpkin, is Type 2 with templates 1038, 1041 and 1043). Listed are:
/// <list type="bullet">
/// <item>a treasure chest: Type 2 opened with the chest's interaction <see cref="ChestTemplate"/>;</item>
/// <item>a thing to read: Type 0 picked up with the reading interaction <see cref="BookTemplate"/>, giving a reading book (ItemTable.Type <see cref="BookItemType"/>).</item>
/// </list>
/// </summary>
internal static class CollectKind
{
    internal const int ChestTemplate = 1001, BookTemplate = 1006, BookItemType = 110;

    /// <summary>
    /// The interactions of the event objects (measured, CollectionTable and InteractiveTable): 730028 별밤의 빛 (Remark "first anniversary"), 732121 작은/큰 선물 상자,
    /// 1038-1041 and 1043 장난꾸러기 호박 (a pumpkin per week). The gatherings of an event (732111 문베리, 숫돌조) are not among them.
    /// </summary>
    internal static readonly IReadOnlySet<int> EventTemplates = new HashSet<int> { 730028, 732121, 1038, 1039, 1040, 1041, 1043 };

    /// <summary>The fireworks chest of an event (이짱 폭죽 보물 상자): CollectionTable.Type 0 opened like a chest (1001), giving an item of this ItemTable.Type.</summary>
    internal const int FireworksItemType = 118;

    internal static bool Listed(int kind, int template, int itemType) => Of(kind, template, itemType) >= 0;

    /// <summary>The kind listed (<see cref="CollectItem.Chest"/>, <see cref="CollectItem.Book"/>, <see cref="CollectItem.Event"/>) of a table row, or -1: not listed.</summary>
    internal static int Of(int kind, int template, int itemType)
    {
        if (kind is CollectItem.Book or CollectItem.Chest && EventTemplates.Contains(template)) return CollectItem.Event;
        if (kind == CollectItem.Book && template == ChestTemplate && itemType == FireworksItemType) return CollectItem.Event;
        if (kind == CollectItem.Chest && template == ChestTemplate) return CollectItem.Chest;
        if (kind == CollectItem.Book && template == BookTemplate && itemType == BookItemType) return CollectItem.Book;
        return -1;
    }
}
