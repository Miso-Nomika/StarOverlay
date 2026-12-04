using System.Globalization;
using System.Text.Json;
using StarOverlay.Framework;

namespace StarOverlay.PreInput;

/// <summary>
/// The conditional rules of buffs ("조건부 발동" by a buff, in the settings of "연속 입력"): each row stands for a buff B of the player's own character with the stacks it must have at least ("중첩 N 이상"),
/// the skills D that may go out ("발동", in the order they are tried: a skill and its derived form take turns as the slot changes) and the skills A whose press ("누르면") is turned into one of them. While
/// the character has B with enough stacks at the moment of the press, a press of any of the skills A goes out as the first skill D that shows in one of the slots and can be used now; otherwise the
/// pressed skill goes out as itself (the agent checks the buff in the game itself). They are kept in the plugin settings as a JSON list of {b, n, ds, as} (a rule made with one skill {b, d} is read as a
/// list of one, without n as 1); every d is the exact skill id, every a the family id of a skill the player has used. The editor adds a B from the buffs that were on the character lately or by its
/// number; the row's "중첩" stepper (▼ / ▲) sets N from 1 to 20, its "발동" button opens the checklist of the skills used lately (the checked ones numbered, with ▲ / ▼ for their order), its "누르면" button the
/// checklist of the skills A.
/// </summary>
public sealed class BuffRuleModel(Func<string, string?> read, Action<string, string> write, Func<IReadOnlyList<int>> seen, Func<long> nowMs)
{
    public const string SettingKey = "condition-buff-rules";

    /// <summary>How long a buff that came or changed stays among the candidates (as in the buff tracker's list of buffs seen lately).</summary>
    public const long RecentMs = 60_000;

    /// <summary>The most stacks a rule can ask for (the "중첩" stepper stops at 1 and at this).</summary>
    public const int MaxStacks = 20;

    private const int MaxCandidates = 30;

    private sealed class Item
    {
        public int B { get; set; }

        /// <summary>The stacks the buff must have at least (1: it is there).</summary>
        public int N { get; set; } = 1;

        /// <summary>The one skill of a rule made before (read once, then kept in <see cref="Ds"/>).</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public int D { get; set; }

        public List<int> Ds { get; set; } = [];

        public List<int> As { get; set; } = [];
    }

    private readonly object _lock = new();
    private readonly Dictionary<int, (LiveBuff Buff, long Seen)> _seen = [];
    private Dictionary<int, (int Stacks, long EndsAtMs)> _present = [];

    private List<Item> Load()
    {
        try
        {
            var text = read(SettingKey);
            if (!string.IsNullOrWhiteSpace(text))
            {
                var items = (JsonSerializer.Deserialize<List<Item>>(text, RuleModel.Options) ?? []).Where(item => item.B > 0).ToList(); // a buff may have several rules: the agent tries them from the top
                foreach (var item in items)
                {
                    if (item.D > 0 && !item.Ds.Contains(item.D)) item.Ds.Insert(0, item.D);
                    item.D = 0;
                    item.Ds = item.Ds.Where(id => id > 0).Distinct().ToList();
                    item.N = Math.Clamp(item.N, 1, MaxStacks);
                    item.As = item.As.Where(id => id > 0).Distinct().ToList();
                }

                return items;
            }
        }
        catch (JsonException)
        {
        }

        return [];
    }

    private void Save(List<Item> items) => write(SettingKey, JsonSerializer.Serialize(items, RuleModel.Options));

    /// <summary>
    /// Remembers the own buffs that came or changed (the candidates are those of the last minute). Unlike the buff tracker no buff is left out for having no time (a stance has none); one whose time is
    /// over but that the game did not remove does not count.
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
                if (buff.Id <= 0 || (buff.EndsAtMs > 0 && buff.EndsAtMs <= now)) continue;
                var state = (buff.Stacks, buff.EndsAtMs);
                present[buff.Id] = state;
                if (!_present.TryGetValue(buff.Id, out var before) || before != state) _seen[buff.Id] = (buff, now);
                else if (_seen.TryGetValue(buff.Id, out var known)) _seen[buff.Id] = (buff, known.Seen);
            }

            _present = present;
        }
    }

    /// <summary>What the agent is given: "B:N:d1,d2:a1,a2,..." for each rule that has a skill D and a skill A (the skills D exactly, in their order; all the ids of the families of the skills A).</summary>
    public IReadOnlyList<string> Active()
    {
        lock (_lock)
            return Load().Where(item => item.Ds.Count > 0 && item.As.Count > 0)
                .Select(item => item.B.ToString(CultureInfo.InvariantCulture) + ":" + item.N.ToString(CultureInfo.InvariantCulture) + ":"
                    + string.Join(",", item.Ds.Select(id => id.ToString(CultureInfo.InvariantCulture))) + ":" + RuleModel.Families(item.As)).ToArray();
    }

    private static string BuffName(int id, LiveBuff? live = null) =>
        BuffBook.Find(id)?.Name is { Length: > 0 } known ? known : live?.Name is { Length: > 0 } name ? name : "알 수 없는 버프";

    /// <summary>The name of D on its button: short, so the button stays narrow.</summary>
    private static string Short(string name) => name.Length > 6 ? name[..5] + "…" : name;

    /// <summary>
    /// The rows of the editor: the buff's name and number, the "중첩" stepper (the stacks it needs, with ▼ / ▲ beside it), the "발동" button (the skills D: the name of the one, or how many; it opens their
    /// checklist, the checked ones first in their order and numbered) and the "누르면" button (how many skills A, it opens their checklist without the families of the skills D). The game's buff table
    /// names no picture, so the row shows the picture of the first skill D once there is one.
    /// </summary>
    public IReadOnlyList<EditRowView> Rows()
    {
        lock (_lock)
        {
            var recent = seen();
            var items = Load();
            return items.Select((item, position) =>
            {
                var families = item.Ds.Select(SkillBook.FamilyOf).ToHashSet();
                var dChoices = item.Ds.Select((id, index) => new EditChoiceView(id.ToString(CultureInfo.InvariantCulture), RuleModel.NameOf(id), RuleModel.Picture(id), true, "d", index + 1))
                    .Concat(recent.Where(id => id > 0 && !item.Ds.Contains(id)).Distinct()
                        .Select(id => new EditChoiceView(id.ToString(CultureInfo.InvariantCulture), RuleModel.NameOf(id), RuleModel.Picture(id), false, "d")));
                var aChoices = recent.Select(SkillBook.FamilyOf).Where(id => id > 0 && !families.Contains(id)).Concat(item.As).Distinct()
                    .Select(id => new EditChoiceView(id.ToString(CultureInfo.InvariantCulture), RuleModel.NameOf(id), RuleModel.Picture(id), item.As.Contains(id), "a"));
                var dValue = item.Ds.Count == 0 ? "없음" : item.Ds.Count == 1 ? Short(SkillBook.NameOf(item.Ds[0])) : item.Ds.Count.ToString(CultureInfo.InvariantCulture) + "개";
                var (key, rank, count) = RowKey(items, position);
                return new EditRowView(key, BuffName(item.B) + " (" + item.B.ToString(CultureInfo.InvariantCulture) + ")" + (count > 1 ? " · " + rank.ToString(CultureInfo.InvariantCulture) + "순위" : ""),
                    item.Ds.Count > 0 ? RuleModel.Picture(item.Ds[0]) : "",
                    [
                        new EditFieldView("stacks", "중첩", item.N.ToString(CultureInfo.InvariantCulture) + " 이상", false, Stepper: true),
                        new EditFieldView("choices:d", "발동", dValue, false),
                        new EditFieldView("choices:a", "누르면", item.As.Count > 0 ? item.As.Count.ToString(CultureInfo.InvariantCulture) + "개" : "없음", false),
                    ],
                    dChoices.Concat(aChoices).ToArray());
            }).ToArray();
        }
    }

    /// <summary>
    /// The key of the row at <paramref name="position"/>: the buff number for its first rule (the key rules had before a buff could have several), "B#k" for its k-th further one. So a key stays with its row
    /// when rows of other buffs move, and every row is told apart. Also the row's rank among the rules of its buff (1: tried first) and how many rules the buff has.
    /// </summary>
    private static (string Key, int Rank, int Count) RowKey(List<Item> items, int position)
    {
        var b = items[position].B;
        var before = 0;
        for (var i = 0; i < position; i++)
            if (items[i].B == b) before++;
        var key = b.ToString(CultureInfo.InvariantCulture) + (before > 0 ? "#" + before.ToString(CultureInfo.InvariantCulture) : "");
        return (key, before + 1, items.Count(item => item.B == b));
    }

    /// <summary>The index of the row a key names ("B" or "B#k", see <see cref="RowKey"/>), -1 when there is none.</summary>
    private static int RowIndex(List<Item> items, string key)
    {
        var hash = key.IndexOf('#');
        var occurrence = 0;
        if (!int.TryParse(hash < 0 ? key : key[..hash], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) || b <= 0) return -1;
        if (hash >= 0 && (!int.TryParse(key[(hash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out occurrence) || occurrence < 0)) return -1;
        for (var i = 0; i < items.Count; i++)
            if (items[i].B == b && occurrence-- == 0) return i;
        return -1;
    }

    /// <summary>The own buffs that came or changed in the last minute, the latest first; also a buff that has a rule already (a buff may have several rules, e.g. for different stacks).</summary>
    public IReadOnlyList<EditCandidateView> Candidates()
    {
        lock (_lock)
        {
            var now = nowMs();
            return _seen.Where(pair => now - pair.Value.Seen <= RecentMs)
                .OrderByDescending(pair => pair.Value.Seen)
                .Take(MaxCandidates)
                .Select(pair =>
                {
                    var buff = pair.Value.Buff;
                    var detail = buff.Duration > 0 ? $"중첩 {Math.Max(1, buff.Stacks)} · {buff.Duration:0.#}초" : $"중첩 {Math.Max(1, buff.Stacks)}";
                    return new EditCandidateView(buff.Id.ToString(CultureInfo.InvariantCulture), BuffName(buff.Id, buff), "", detail);
                })
                .ToArray();
        }
    }

    /// <summary>
    /// What the editor did: add (a buff number or a candidate: a new row at the bottom, also for a buff that has rules), and on the row of a key ("B" or "B#k") delete, up, down, field "stacks:up" / "stacks:down" (one stack more or less, kept between 1 and 20), choice ("d:&lt;skill&gt;" checks or unchecks a skill D,
    /// a new one goes last; "a:&lt;skill&gt;" a skill A), choice-up / choice-down ("d:&lt;skill&gt;": the skill D moves one place in the order).
    /// </summary>
    public void Apply(EditOp op)
    {
        lock (_lock)
        {
            var items = Load();
            if (op.Action == "add")
            {
                // a buff number (typed or a candidate): a new rule at the bottom with one stack, also for a buff that has rules already
                if (!int.TryParse(op.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0) return;
                items.Add(new Item { B = id });
                Save(items);
                return;
            }

            var index = RowIndex(items, op.Key); // the row's own key: several rows may have the same buff
            if (index < 0) return;
            switch (op.Action)
            {
                case "delete" when index >= 0:
                    items.RemoveAt(index);
                    break;
                case "up" when index > 0:
                    (items[index - 1], items[index]) = (items[index], items[index - 1]);
                    break;
                case "down" when index >= 0 && index < items.Count - 1:
                    (items[index + 1], items[index]) = (items[index], items[index + 1]);
                    break;
                case "field" when index >= 0 && op.Value is "stacks:up" or "stacks:down":
                    items[index].N = Math.Clamp(items[index].N + (op.Value == "stacks:up" ? 1 : -1), 1, MaxStacks);
                    break;
                case "choice" or "choice-up" or "choice-down" when index >= 0:
                    var colon = op.Value.IndexOf(':');
                    if (colon <= 0 || !int.TryParse(op.Value[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var skill) || skill <= 0) return;
                    var item = items[index];
                    var group = op.Value[..colon];
                    if (op.Action != "choice")
                    {
                        var at = group == "d" ? item.Ds.IndexOf(skill) : -1;
                        var to = op.Action == "choice-up" ? at - 1 : at + 1;
                        if (at < 0 || to < 0 || to >= item.Ds.Count) return;
                        (item.Ds[at], item.Ds[to]) = (item.Ds[to], item.Ds[at]);
                    }
                    else if (group == "d")
                    {
                        if (!item.Ds.Remove(skill))
                        {
                            item.Ds.Add(skill);
                            item.As.Remove(SkillBook.FamilyOf(skill)); // the family of a skill D is no skill A of its rule
                        }
                    }
                    else if (group == "a")
                    {
                        if (!item.As.Remove(skill)) item.As.Add(skill);
                    }
                    else return;

                    break;
                default:
                    return;
            }

            Save(items);
        }
    }
}
