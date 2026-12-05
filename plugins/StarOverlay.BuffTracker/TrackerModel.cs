using System.Text.Json;
using System.Text.Json.Serialization;
using StarOverlay.Framework;

namespace StarOverlay.BuffTracker;

/// <summary>One tracked buff, as stored in the plugin setting <c>items</c> (a JSON array).</summary>
public sealed class TrackedBuff
{
    [JsonPropertyName("uid")] public int Uid { get; set; }

    [JsonPropertyName("time")] public bool Time { get; set; } = true;

    [JsonPropertyName("stacks")] public bool Stacks { get; set; } = true;

    /// <summary>"none" (no picture: an empty picture), "lib:Modules/&lt;name&gt;.png", "lib:Skills/&lt;name&gt;.png" or "lib:Imagines/&lt;name&gt;.png" (the bundled library) or "file:&lt;name&gt;.png" (a picture in assets\custom).</summary>
    [JsonPropertyName("image")] public string Image { get; set; } = "none";

    /// <summary>"none", "ring" (empties with the time) or "ring-reverse" (fills with the time).</summary>
    [JsonPropertyName("gauge")] public string Gauge { get; set; } = "ring";

    [JsonPropertyName("color")] public string Color { get; set; } = "#4FC3F7";

    [JsonPropertyName("hide")] public bool Hide { get; set; }

    /// <summary>A second buff the time comes from (0: none). The stacks stay those of <see cref="Uid"/>: e.g. 몽환의 화살 중첩 (3002411) with the time of its built-in cooldown (3002412).</summary>
    [JsonPropertyName("timeUid")] public int TimeUid { get; set; }

    /// <summary>A third buff the outer ring comes from (0: none): the time until the stacks are reset, e.g. 3002413. The inner ring and the number in the middle are those of <see cref="TimeUid"/>.</summary>
    [JsonPropertyName("resetUid")] public int ResetUid { get; set; }
}

/// <summary>The data side of the buff tracker: the stored list, the edits of the editor widget, and the views for both widgets.</summary>
public sealed class TrackerModel(Func<string?> read, Action<string> write, string customDirectory, Func<long> nowMs)
{
    public const string ItemsKey = "items";
    public const long RecentMs = 60_000;
    const int MaxCandidates = 30;

    /// <summary>How opaque (percent) the picture of a buff that is there is drawn; 100 when not set. The time and the stacks have their own.</summary>
    public Func<int>? PresentOpacity { get; init; }

    /// <summary>How opaque (percent) the picture of a tracked buff that is not there is drawn; 40 when not set. 0 draws nothing.</summary>
    public Func<int>? AbsentOpacity { get; init; }

    /// <summary>How opaque (percent) the time and the stacks are drawn; 100 when not set.</summary>
    public Func<int>? TimeOpacity { get; init; }

    public Func<int>? StacksOpacity { get; init; }

    static int Percent(Func<int>? setting, int fallback) => Math.Clamp(setting?.Invoke() ?? fallback, 0, 100);

    static readonly string[] Gauges = ["ring", "ring-reverse", "none"];
    static readonly (string Hex, string Name)[] Colors =
    [
        ("#4FC3F7", "파랑"), ("#66BB6A", "초록"), ("#FFB74D", "주황"), ("#EF5350", "빨강"), ("#BA68C8", "보라"), ("#FFFFFF", "흰색"),
    ];

    readonly Dictionary<int, (LiveBuff Buff, long Seen)> _seen = [];
    readonly Dictionary<int, (int Stacks, long Seen)> _lastStacks = []; // the stacks a buff showed when it was last seen (a combined icon keeps them while only the time buff is there)
    Dictionary<int, (int Stacks, long EndsAtMs)> _present = []; // what the last look saw: a buff that stays unchanged (a set effect, an always-on option) is not news
    const long StacksSlackMs = 1000;
    readonly object _lock = new();

    List<TrackedBuff> Load()
    {
        try
        {
            var text = read();
            if (!string.IsNullOrWhiteSpace(text))
                return JsonSerializer.Deserialize<List<TrackedBuff>>(text) ?? [];
        }
        catch (JsonException)
        {
        }

        return [];
    }

    void Save(List<TrackedBuff> items) => write(JsonSerializer.Serialize(items));

    /// <summary>
    /// Remembers the own buffs that came or changed (the candidate list shows those of the last minute); only buffs the meter records too (it skips one with no time, no cooldown and at most one stack). A buff that is there all the time unchanged (a set
    /// effect, an option that is always on) is only noted when it first shows up and ages out like any other; one whose time is over but that the game did not
    /// remove does not count.
    /// </summary>
    public void Observe(IReadOnlyList<LiveBuff> own)
    {
        var now = nowMs();
        lock (_lock)
        {
            foreach (var key in _seen.Where(pair => now - pair.Value.Seen > RecentMs).Select(pair => pair.Key).ToArray()) _seen.Remove(key);
            var present = new Dictionary<int, (int Stacks, long EndsAtMs)>();
            foreach (var buff in own)
            {
                if (buff.EndsAtMs > 0 && buff.EndsAtMs <= now) continue;
                if (buff.Stacks > 0) _lastStacks[buff.Id] = (buff.Stacks, now);
                if (buff.Stacks <= 1 && buff.Duration <= 0 && buff.Cooldown <= 0) continue; // the meter does not record a buff like this either (no time, no cooldown, no stacks)
                var state = (buff.Stacks, buff.EndsAtMs);
                present[buff.Id] = state;
                if (!_present.TryGetValue(buff.Id, out var before) || before != state) _seen[buff.Id] = (buff, now); // it came, was applied again, or its stacks changed
                else if (_seen.TryGetValue(buff.Id, out var known)) _seen[buff.Id] = (buff, known.Seen); // unchanged: the details stay current, the time does not move
            }

            _present = present;
        }
    }

    public void Apply(EditOp op)
    {
        lock (_lock)
        {
            var items = Load();
            if (!int.TryParse(op.Key, out var uid) || uid <= 0) return;
            var index = items.FindIndex(i => i.Uid == uid);
            switch (op.Action)
            {
                case "add" when index < 0:
                    items.Add(new TrackedBuff { Uid = uid });
                    break;
                case "delete" when index >= 0:
                    items.RemoveAt(index);
                    break;
                case "up" or "down" when index >= 0: // past the rows shown under another row (they move with theirs)
                    var to = Neighbour(items, index, op.Action == "up" ? -1 : 1);
                    if (to < 0) return;
                    (items[to], items[index]) = (items[index], items[to]);
                    break;
                case "field" when index >= 0:
                    Field(items[index], op.Value, items.Select(i => i.Uid).ToArray());
                    break;
                case "choice" when index >= 0 && PickPartner(items[index], op.Value): // a line of the list of "조합" or "바깥링": that buff (0: none)
                    break;
                case "toggle" when index >= 0: // the switch of the row: off keeps the buff in the list without its icon
                    items[index].Hide = !items[index].Hide;
                    break;
                case "set" when index >= 0 && SetImage(items[index], op.Value):
                    break;
                default:
                    return;
            }

            Save(items);
        }
    }

    /// <summary>none, then the other tracked buffs in the list order, then none again; the current value stays in the round even when its row was deleted.</summary>
    static int NextUid(TrackedBuff item, int current, IEnumerable<int> others)
    {
        var choices = new List<int> { 0 };
        choices.AddRange(others.Where(uid => uid != item.Uid));
        if (current > 0 && !choices.Contains(current)) choices.Add(current);
        var at = choices.IndexOf(current);
        return choices[(at + 1) % choices.Count];
    }

    /// <summary>
    /// The buffs another tracked buff is made of (its 조합 or 바깥링): their rows are shown under that one with only their colour. A buff that is made of others itself stays a row of its own
    /// (so two buffs made of each other are both still shown).
    /// </summary>
    static HashSet<int> Partners(IReadOnlyList<TrackedBuff> items)
    {
        var combined = items.Where(i => i.TimeUid > 0 || i.ResetUid > 0).Select(i => i.Uid).ToHashSet();
        return items.SelectMany(i => new[] { i.TimeUid, i.ResetUid }.Where(uid => uid > 0 && uid != i.Uid && !combined.Contains(uid))).ToHashSet();
    }

    /// <summary>Where a row moves to with ▲ / ▼: the next row up or down that is not under another one (-1: none).</summary>
    static int Neighbour(List<TrackedBuff> items, int index, int step)
    {
        var partners = Partners(items);
        for (var i = index + step; i >= 0 && i < items.Count; i += step)
            if (!partners.Contains(items[i].Uid)) return i;
        return -1;
    }

    /// <summary>"time:&lt;uid&gt;" or "reset:&lt;uid&gt;" from the list under the row: the buff the time (조합) or the outer ring (바깥링) comes from; 0 or the buff itself is none.</summary>
    static bool PickPartner(TrackedBuff item, string value)
    {
        var colon = value.IndexOf(':');
        if (colon <= 0 || !int.TryParse(value[(colon + 1)..], out var uid) || uid < 0) return false;
        if (uid == item.Uid) uid = 0;
        switch (value[..colon])
        {
            case "time":
                item.TimeUid = uid == item.TimeUid ? 0 : uid; // the one picked pressed again: none
                return true;
            case "reset":
                item.ResetUid = uid == item.ResetUid ? 0 : uid;
                return true;
            default:
                return false;
        }
    }

    /// <summary>The lines of the list of "조합" or "바깥링": the other tracked buffs in the list order (and the one chosen now, when its row was deleted), the chosen one lit; pressing it again takes it off.</summary>
    IEnumerable<EditChoiceView> PartnerChoices(IReadOnlyList<TrackedBuff> items, TrackedBuff item, string group, int current)
    {
        var uids = items.Select(i => i.Uid).Where(uid => uid != item.Uid).ToList();
        if (current > 0 && !uids.Contains(current)) uids.Add(current);
        foreach (var uid in uids)
        {
            var row = items.FirstOrDefault(i => i.Uid == uid);
            yield return new EditChoiceView(uid.ToString(), $"{NameOf(uid)} ({uid})", row != null ? ImagePath(row) : "", uid == current, group);
        }
    }

    void Field(TrackedBuff item, string field, IReadOnlyList<int> others)
    {
        switch (field)
        {
            case "time":
                item.Time = !item.Time;
                break;
            case "stacks":
                item.Stacks = !item.Stacks;
                break;
            case "gauge":
                item.Gauge = Next(Gauges, item.Gauge);
                break;
            case "timeUid":
                item.TimeUid = NextUid(item, item.TimeUid, others);
                break;
            case "resetUid":
                item.ResetUid = NextUid(item, item.ResetUid, others);
                break;
            case "color":
                item.Color = Next(Colors.Select(c => c.Hex).ToArray(), item.Color);
                break;
        }
    }

    static string Next(string[] choices, string current)
    {
        var at = Array.FindIndex(choices, c => string.Equals(c, current, StringComparison.OrdinalIgnoreCase));
        return choices[(at + 1) % choices.Length];
    }

    static readonly string[] LibraryFolders = ["Modules", "Skills", "Imagines"];

    /// <summary>The folder with the bundled pictures (assets\library\Modules, \Skills and \Imagines), next to the folder of the user's own pictures.</summary>
    string LibraryDirectory => Path.Combine(Path.GetDirectoryName(customDirectory.TrimEnd(Path.DirectorySeparatorChar)) ?? ".", "library");

    /// <summary>Takes "image=&lt;ref&gt;" when the reference is "none", a bundled picture or a picture file name: nothing else is ever turned into a path.</summary>
    static bool SetImage(TrackedBuff item, string value)
    {
        if (!value.StartsWith("image=", StringComparison.Ordinal)) return false;
        var image = value[6..];
        if (image == "none") item.Image = image;
        else if (image.StartsWith("lib:", StringComparison.Ordinal) && IsLibraryPicture(image[4..])) item.Image = image;
        else if (image.StartsWith("file:", StringComparison.Ordinal) && IsPictureName(image[5..])) item.Image = image;
        else return false;
        return true;
    }

    static bool IsPictureName(string name) =>
        name.Length > 4 && name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && name.IndexOfAny(['/', '\\', ':']) < 0 && !name.Contains("..");

    static bool IsLibraryPicture(string reference)
    {
        var parts = reference.Split('/');
        return parts.Length == 2 && LibraryFolders.Contains(parts[0]) && IsPictureName(parts[1]);
    }

    static string NameOf(int uid) => BuffBook.Find(uid)?.Name is { Length: > 0 } name ? name : "알 수 없는 버프";

    string ImagePath(TrackedBuff item)
    {
        if (item.Image.StartsWith("lib:", StringComparison.Ordinal) && IsLibraryPicture(item.Image[4..]))
            return "file:" + Path.Combine(LibraryDirectory, item.Image[4..].Replace('/', Path.DirectorySeparatorChar));
        if (item.Image.StartsWith("file:", StringComparison.Ordinal) && IsPictureName(item.Image[5..]))
            return "file:" + Path.Combine(customDirectory, item.Image[5..]);
        return "";
    }

    string ImageLabel(TrackedBuff item)
    {
        if (item.Image.StartsWith("lib:", StringComparison.Ordinal)) return Path.GetFileNameWithoutExtension(item.Image[4..]);
        if (item.Image.StartsWith("file:", StringComparison.Ordinal)) return item.Image[5..];
        return "없음";
    }

    static string GaugeLabel(string gauge) => gauge switch { "ring-reverse" => "차오름", "none" => "링 없음", _ => "줄어듦" };

    /// <summary>The colour as "#RRGGBB" (a value that is no colour gives blue).</summary>
    static string ColorHex(string color) => "#" + Rgb(color).ToString("X6", System.Globalization.CultureInfo.InvariantCulture);

    static int Rgb(string hex) => int.TryParse(hex.TrimStart('#'), System.Globalization.NumberStyles.HexNumber, null, out var value) ? value & 0xFFFFFF : 0x4FC3F7;

    public IReadOnlyList<EditRowView> Rows()
    {
        lock (_lock)
        {
            var items = Load();
            var partners = Partners(items);
            var rows = new List<EditRowView>();
            foreach (var item in items.Where(i => !partners.Contains(i.Uid)))
            {
                rows.Add(new EditRowView(
                    item.Uid.ToString(),
                    $"{NameOf(item.Uid)} ({item.Uid})",
                    ImagePath(item),
                    [
                        new EditFieldView("time", "시간 표시", item.Time ? "on" : "off", true),
                        new EditFieldView("stacks", "중첩 표시", item.Stacks ? "on" : "off", true),
                        new EditFieldView("image", "이미지 편집", ImageLabel(item), false), // the button says "이미지 편집"; the value is the picture chosen now (the picker marks it)
                        new EditFieldView("gauge", "", GaugeLabel(item.Gauge), false),
                        // "조합" and "바깥링" open a list of the other tracked buffs under the row; the button shows the number of the one picked (a name is too long).
                        // The outer ring comes after a combination, right of it: until there is one, "조합" covers both places (the buttons of the rows stay in line)
                        .. (item.TimeUid > 0 || item.ResetUid > 0
                            ? new[]
                            {
                                new EditFieldView("pick:time", "", item.TimeUid > 0 ? item.TimeUid.ToString() : "조합 추가", false),
                                new EditFieldView("pick:reset", "", item.ResetUid > 0 ? item.ResetUid.ToString() : "바깥링 추가", false),
                            }
                            : new[] { new EditFieldView("pick:time", "", "조합 추가", false) { Span = 2 } }),
                        new EditFieldView("color", "", ColorHex(item.Color), false), // last, left of the arrows; drawn as a button of the colour, no words
                    ],
                    [.. PartnerChoices(items, item, "time", item.TimeUid), .. PartnerChoices(items, item, "reset", item.ResetUid)]) { On = !item.Hide });

                // the rows of the buffs this one is made of, right under it: only their colour counts (it colours their ring), so they have only that
                foreach (var uid in new[] { item.TimeUid, item.ResetUid }.Where(uid => uid > 0 && uid != item.Uid).Distinct())
                {
                    var part = items.FirstOrDefault(i => i.Uid == uid);
                    if (part == null || !partners.Contains(uid) || rows.Any(r => r.Key == uid.ToString())) continue; // under the first row that uses it
                    rows.Add(new EditRowView(uid.ToString(), $"{NameOf(uid)} ({uid})", ImagePath(part),
                        // the colour in the same place as the colour of the row above (the places of 조합 and 바깥링 before it stay empty)
                        [new EditFieldView("empty:pick", "", "", false), new EditFieldView("empty:pick", "", "", false), new EditFieldView("color", "", ColorHex(part.Color), false)]) { Child = true });
                }
            }

            return rows;
        }
    }

    public IReadOnlyList<EditCandidateView> Candidates()
    {
        lock (_lock)
        {
            var tracked = Load().Select(i => i.Uid).ToHashSet();
            var now = nowMs();
            return _seen
                .Where(pair => !tracked.Contains(pair.Key) && now - pair.Value.Seen <= RecentMs)
                .OrderByDescending(pair => pair.Value.Seen)
                .Take(MaxCandidates)
                .Select(pair =>
                {
                    var buff = pair.Value.Buff;
                    var name = BuffBook.Find(buff.Id)?.Name is { Length: > 0 } known ? known : buff.Name.Length > 0 ? buff.Name : "알 수 없는 버프";
                    var detail = buff.Duration > 0 ? $"중첩 {Math.Max(1, buff.Stacks)} · {buff.Duration:0.#}초" : $"중첩 {Math.Max(1, buff.Stacks)}";
                    return new EditCandidateView(buff.Id.ToString(), name, "", detail);
                })
                .ToArray();
        }
    }

    /// <summary>The colour chosen for a buff's own row (the row stays in the list while it is used by a combination); the colour of the combined icon's own row when it has none.</summary>
    static int ColorOf(IReadOnlyList<TrackedBuff> items, int uid, TrackedBuff fallback)
    {
        var source = uid > 0 ? items.FirstOrDefault(i => i.Uid == uid) : null;
        return Rgb((source ?? fallback).Color);
    }

    /// <summary>The end and the whole length (ms) of a buff on this PC's clock: the length the game sent, or the buff table's when none came.</summary>
    static (long Ends, long Total) Span(LiveBuff buff, int uid) =>
        (buff.EndsAtMs, (long)Math.Round((buff.Duration > 0 ? buff.Duration : BuffBook.Find(uid)?.Duration ?? 0) * 1000));

    /// <summary>
    /// An icon whose stacks come from the tracked buff, whose inner ring and number in the middle come from the time buff and whose outer ring comes from the
    /// reset buff; each ring is drawn in the colour chosen for the row of its buff. It is on while any of the three is there. The tracked buff may be gone after a second (its table duration says 30), so when only the others are
    /// there the stacks it showed when it was last seen are kept, if that was after the first of them began (a second earlier is allowed). When a reset buff is
    /// chosen and it is gone (the game has reset the stacks) no stacks are shown.
    /// </summary>
    IconView Combined(IReadOnlyList<TrackedBuff> items, TrackedBuff item, LiveBuff? stackBuff, LiveBuff? timeBuff, LiveBuff? resetBuff, int timeAlpha, int stacksAlpha)
    {
        var image = ImagePath(item);
        var gauge = Gauges.Contains(item.Gauge) ? item.Gauge : "ring";
        var innerColor = item.TimeUid > 0 ? ColorOf(items, item.TimeUid, item) : Rgb(item.Color); // each ring has the colour chosen for its own buff
        var outerColor = item.ResetUid > 0 ? Math.Max(1, ColorOf(items, item.ResetUid, item)) : 0; // 0 means "no outer ring"
        if (stackBuff == null && timeBuff == null && resetBuff == null)
            return new IconView(item.Uid.ToString(), NameOf(item.Uid), image, "", "", 0, 0, false, gauge, innerColor, true, Percent(AbsentOpacity, 40), timeAlpha, stacksAlpha, 0, 0, outerColor);

        long ends = 0, total = 0, outerEnds = 0, outerTotal = 0;
        long earliestStart = long.MaxValue;
        if (timeBuff != null)
        {
            (ends, total) = Span(timeBuff, item.TimeUid);
            if (ends > 0 && total > 0) earliestStart = Math.Min(earliestStart, ends - total);
        }

        if (resetBuff != null)
        {
            (outerEnds, outerTotal) = Span(resetBuff, item.ResetUid);
            if (outerEnds > 0 && outerTotal > 0) earliestStart = Math.Min(earliestStart, outerEnds - outerTotal);
        }

        var stacks = stackBuff?.Stacks ?? 0;
        var reset = item.ResetUid > 0 && resetBuff == null; // the reset buff ran out: the stacks are zero again
        if (stacks <= 0 && !reset && (timeBuff != null || resetBuff != null) && _lastStacks.TryGetValue(item.Uid, out var last)
            && (earliestStart == long.MaxValue || last.Seen >= earliestStart - StacksSlackMs))
            stacks = last.Stacks;

        return new IconView(
            item.Uid.ToString(),
            NameOf(item.Uid),
            image,
            "",
            item.Stacks && stacks > 0 ? stacks.ToString() : "",
            ends,
            total,
            item.Time && ends > 0,
            gauge,
            innerColor,
            false,
            Percent(PresentOpacity, 100),
            timeAlpha,
            stacksAlpha,
            outerEnds,
            outerTotal,
            outerColor);
    }

    public IReadOnlyList<IconView> Icons(IReadOnlyList<LiveBuff> own)
    {
        List<TrackedBuff> items;
        lock (_lock) items = Load();
        var views = new List<IconView>();
        var timeAlpha = Percent(TimeOpacity, 100);
        var stacksAlpha = Percent(StacksOpacity, 100);
        // a buff used by a combination has no icon of its own, also when the combination is switched off (that does not bring out the buffs it is made of)
        var partOfAnother = items.SelectMany(i => new[] { i.TimeUid, i.ResetUid }).Where(uid => uid > 0).ToHashSet();
        foreach (var item in items.Where(i => !i.Hide && !partOfAnother.Contains(i.Uid)))
        {
            var present = own.Where(b => b.Id == item.Uid).OrderByDescending(b => b.Stacks).ThenByDescending(b => b.EndsAtMs).FirstOrDefault();
            var entry = BuffBook.Find(item.Uid);
            if (item.TimeUid > 0 || item.ResetUid > 0)
            {
                LiveBuff? Latest(int uid) => uid > 0 ? own.Where(b => b.Id == uid).OrderByDescending(b => b.EndsAtMs).FirstOrDefault() : null;
                views.Add(Combined(items, item, present, Latest(item.TimeUid), Latest(item.ResetUid), timeAlpha, stacksAlpha));
                continue;
            }

            var image = ImagePath(item);
            var gauge = Gauges.Contains(item.Gauge) ? item.Gauge : "ring";
            if (present == null)
            {
                views.Add(new IconView(item.Uid.ToString(), NameOf(item.Uid), image, "", "", 0, 0, false, gauge, Rgb(item.Color), true, Percent(AbsentOpacity, 40), timeAlpha, stacksAlpha));
                continue;
            }

            var ends = present.EndsAtMs;
            var total = (long)Math.Round((present.Duration > 0 ? present.Duration : entry?.Duration ?? 0) * 1000);
            views.Add(new IconView(
                item.Uid.ToString(),
                NameOf(item.Uid),
                image,
                "",
                item.Stacks && present.Stacks > 0 ? present.Stacks.ToString() : "",
                ends,
                total,
                item.Time && ends > 0,
                gauge,
                Rgb(item.Color),
                false,
                Percent(PresentOpacity, 100),
                timeAlpha,
                stacksAlpha));
        }

        return views;
    }
}
