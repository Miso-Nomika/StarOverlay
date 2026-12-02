using System.Globalization;
using System.Text.Json;
using StarOverlay.Framework;

namespace StarOverlay.PreInput;

/// <summary>
/// The conditional rules of skills ("조건부 발동", in the settings of "연속 입력"): each row stands for a condition skill D (any skill, also a derived form; the exact id the game gives) and the skills A whose
/// press ("누르면") is turned into D. While D shows in one of the slots and can be used now (not on its cooldown), a press of any of the skills A goes out as D; while D cannot be used, the pressed skill goes
/// out as itself. They are kept in the plugin settings as a JSON list of {d, as} (a rule made before has one skill {d, a}); every a is the family id of a skill the player has used. The editor adds a D
/// from the skills pressed lately or by its number; the row's "누르면" button opens a checklist of the skills used lately, and a checked skill is a skill A of the rule.
/// </summary>
public sealed class RuleModel(Func<string, string?> read, Action<string, string> write, Func<IReadOnlyList<int>> seen)
{
    /// <summary>Where the rules are kept in the settings of "연속 입력".</summary>
    public const string SettingKey = "condition-rules";

    /// <summary>Set once the rules of "전투 개선" (where they were kept before) were taken over.</summary>
    public const string MovedKey = "condition-rules-moved";

    /// <summary>The key of the rules in the settings of "전투 개선" (and, before that, of "연속 입력" itself).</summary>
    public const string OldKey = "rules";

    private sealed class Item
    {
        public int D { get; set; }

        /// <summary>The one skill of a rule made before (read once, then kept in <see cref="As"/>).</summary>
        public int A { get; set; }

        public List<int> As { get; set; } = [];
    }

    private readonly object _lock = new();

    /// <summary>
    /// Takes over the rules once: the rules of "전투 개선" (<paramref name="combatRules"/>; they are the newest, they were taken from here when they moved there), or else the ones this plugin kept under the
    /// old key before. Nothing is taken when the rules here are not empty, and nothing is done again once it was done (the user may delete every rule).
    /// </summary>
    public static void MoveOld(Func<string, string?> read, Action<string, string> write, Func<string?> combatRules)
    {
        if (read(MovedKey) == "true") return;
        if (string.IsNullOrWhiteSpace(read(SettingKey)))
        {
            string? value = null;
            try
            {
                value = combatRules();
            }
            catch (Exception)
            {
            }

            if (string.IsNullOrWhiteSpace(value) || value.Trim() == "[]") value = read(OldKey);
            if (!string.IsNullOrWhiteSpace(value)) write(SettingKey, value);
        }

        write(MovedKey, "true");
    }

    private List<Item> Load()
    {
        try
        {
            var text = read(SettingKey);
            if (!string.IsNullOrWhiteSpace(text))
            {
                var items = (JsonSerializer.Deserialize<List<Item>>(text, Options) ?? []).Where(item => item.D > 0).GroupBy(item => item.D).Select(group => group.First()).ToList();
                foreach (var item in items)
                {
                    if (item.A > 0 && !item.As.Contains(item.A)) item.As.Add(item.A);
                    item.A = 0;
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

    internal static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private void Save(List<Item> items) => write(SettingKey, JsonSerializer.Serialize(items, Options));

    /// <summary>The skills the checklist of a rule shows: the skills used lately except the family of D (its own forms are no condition for itself), and the ones the rule already has.</summary>
    private List<int> Choices(Item item)
    {
        var family = SkillBook.FamilyOf(item.D);
        return seen().Select(SkillBook.FamilyOf).Where(id => id != family).Concat(item.As).Distinct().ToList();
    }

    /// <summary>What the agent is given: "D:a1,a2,..." for each rule that has a skill A (all the ids of the families of its skills).</summary>
    public IReadOnlyList<string> Active()
    {
        lock (_lock)
            return Load().Where(item => item.As.Count > 0).Select(item => item.D.ToString(CultureInfo.InvariantCulture) + ":" + Families(item.As)).ToArray();
    }

    /// <summary>"a1,a2,...": every id of the families of the skills, each once, in order.</summary>
    internal static string Families(IEnumerable<int> skills) =>
        string.Join(",", skills.SelectMany(a => SkillBook.MembersOf(a).Append(a)).Distinct().OrderBy(id => id).Select(id => id.ToString(CultureInfo.InvariantCulture)));

    internal static string NameOf(int id) => SkillBook.NameOf(id) + " (" + id.ToString(CultureInfo.InvariantCulture) + ")";

    internal static string Picture(int id)
    {
        var icon = SkillBook.IconOf(id);
        return icon.Length == 0 || icon.IndexOfAny(['/', '\\', ':']) >= 0 || icon.Contains("..") ? "" : "tex:" + icon;
    }

    /// <summary>The rows of the editor: the picture and name of D and the "누르면" button (how many skills, it opens the checklist of the skills).</summary>
    public IReadOnlyList<EditRowView> Rows()
    {
        lock (_lock)
        {
            return Load().Select(item => new EditRowView(item.D.ToString(CultureInfo.InvariantCulture), NameOf(item.D), Picture(item.D),
                [new EditFieldView("choices", "누르면", item.As.Count > 0 ? item.As.Count.ToString(CultureInfo.InvariantCulture) + "개" : "없음", false)],
                Choices(item).Select(id => new EditChoiceView(id.ToString(CultureInfo.InvariantCulture), NameOf(id), Picture(id), item.As.Contains(id))).ToArray())).ToArray();
        }
    }

    /// <summary>The skills pressed lately that are not a rule yet (the condition skill D is one of them).</summary>
    public IReadOnlyList<EditCandidateView> Candidates()
    {
        List<int> known;
        lock (_lock) known = Load().Select(item => item.D).ToList();
        return seen().Where(id => !known.Contains(id))
            .Select(id => new EditCandidateView(id.ToString(CultureInfo.InvariantCulture), SkillBook.NameOf(id), Picture(id), "")).ToArray();
    }

    /// <summary>What the editor did: add (a number or a candidate), delete, up, down, or choice (the value is the skill that was checked or unchecked in the checklist of the row).</summary>
    public void Apply(EditOp op)
    {
        lock (_lock)
        {
            var items = Load();
            if (!int.TryParse(op.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0) return;
            var index = items.FindIndex(item => item.D == id);
            switch (op.Action)
            {
                case "add" when index < 0:
                    items.Add(new Item { D = id });
                    break;
                case "delete" when index >= 0:
                    items.RemoveAt(index);
                    break;
                case "up" when index > 0:
                    (items[index - 1], items[index]) = (items[index], items[index - 1]);
                    break;
                case "down" when index >= 0 && index < items.Count - 1:
                    (items[index + 1], items[index]) = (items[index], items[index + 1]);
                    break;
                case "choice" when index >= 0 && int.TryParse(op.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var skill) && skill > 0:
                    if (!items[index].As.Remove(skill)) items[index].As.Add(skill);
                    break;
                default:
                    return;
            }

            Save(items);
        }
    }
}
