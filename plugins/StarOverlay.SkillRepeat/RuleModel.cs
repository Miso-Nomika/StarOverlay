using System.Globalization;
using System.Text.Json;
using StarOverlay.Framework;

namespace StarOverlay.RepeatInput;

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

        /// <summary>Switched off in the editor: kept, but not given to the agent.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool Off { get; set; }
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

    /// <summary>The skills a condition skill D can be: every differently named form of the skills used (D is one skill number, so the forms are told apart), in the order of the list.</summary>
    internal static IEnumerable<int> Forms(IEnumerable<int> usedForms) =>
        usedForms.Where(id => id > 0).SelectMany(form => RepeatModel.NamedForms(SkillBook.FamilyOf(form), form)).Distinct();

    /// <summary>A choice for a skill A (a whole skill: all its forms are meant): its key is the family, its name all the names of the forms ("질풍 찌르기/공중 반격"), its picture that of the form used.</summary>
    internal static EditChoiceView FamilyChoice(int family, IEnumerable<int> usedForms, bool on, string group = "")
    {
        var form = usedForms.FirstOrDefault(id => SkillBook.FamilyOf(id) == family);
        if (form <= 0) form = family;
        return new EditChoiceView(family.ToString(CultureInfo.InvariantCulture), RepeatModel.FamilyName(family, form), Picture(form), on, group);
    }

    /// <summary>What the agent is given: "D:a1,a2,..." for each rule that has a skill A (all the ids of the families of its skills).</summary>
    public IReadOnlyList<string> Active()
    {
        lock (_lock)
            return Load().Where(item => !item.Off && item.As.Count > 0).Select(item => item.D.ToString(CultureInfo.InvariantCulture) + ":" + Families(item.As)).ToArray();
    }

    /// <summary>"a1,a2,...": every id of the families of the skills, each once, in order.</summary>
    internal static string Families(IEnumerable<int> skills) =>
        string.Join(",", skills.SelectMany(a => SkillBook.MembersOf(a).Append(a)).Distinct().OrderBy(id => id).Select(id => id.ToString(CultureInfo.InvariantCulture)));

    internal static string NameOf(int id) => SkillBook.NameOf(id) + " (" + id.ToString(CultureInfo.InvariantCulture) + ")";

    /// <summary>The Korean particle after a word: <paramref name="closed"/> after a final consonant ("을", "이"), else <paramref name="open"/> ("를", "가"); both "을(를)" after a word that does not end in Hangul.</summary>
    internal static string Particle(string word, string closed, string open)
    {
        var last = word.TrimEnd().LastOrDefault();
        if (last < '가' || last > '힣') return closed + "(" + open + ")";
        return (last - '가') % 28 != 0 ? closed : open;
    }

    /// <summary>The skills as the name on a button: "공중 반격", "공중 반격 외 2개" (the whole name: the editor draws a long caption smaller instead of cutting it). The particle is apart, in the text after it.</summary>
    internal static string SkillsName(IReadOnlyList<string> names) =>
        names.Count == 0 ? "" : names.Count == 1 ? names[0] : names[0] + " 외 " + (names.Count - 1).ToString(CultureInfo.InvariantCulture) + "개";

    /// <summary>The text after a name (or a button): its particle by the last sound and the rest ("을 눌렀을 때"); with no name yet the particle is "을(를)" (nothing to ask the sound of).</summary>
    internal static string After(string name, string closed, string open, string rest) =>
        (name.Length == 0 ? closed + "(" + open + ")" : Particle(name, closed, open)) + rest;

    /// <summary>The name of a skill A (a family) in a sentence: the name of the form the player uses.</summary>
    internal static string FormName(int family, IEnumerable<int> usedForms)
    {
        var form = usedForms.FirstOrDefault(id => SkillBook.FamilyOf(id) == family);
        return SkillBook.NameOf(form > 0 ? form : family);
    }

    /// <summary>The picture of a skill A (a family) in a sentence: that of the form <see cref="FormName"/> names.</summary>
    internal static string FormPicture(int family, IEnumerable<int> usedForms)
    {
        var form = usedForms.FirstOrDefault(id => SkillBook.FamilyOf(id) == family);
        return Picture(form > 0 ? form : family);
    }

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
            // the row reads as a sentence: "[공중 반격 ▼]을 눌렀을 때 {팔콘 토스・극}이 나갑니다" ([] a button, {} the name box, the rest plain text; no row name: the editor lays the pieces from the left)
            var used = seen();
            return Load().Select(item =>
            {
                var pressName = SkillsName(item.As.Select(a => FormName(a, used)).ToList());
                var press = pressName.Length == 0 ? "스킬 선택" : pressName;
                var name = SkillBook.NameOf(item.D);
                return new EditRowView(item.D.ToString(CultureInfo.InvariantCulture), "", "", // no picture of the row: each name has its own
                    [
                        new EditFieldView("choices", "", press, false) { Image = item.As.Count > 0 ? FormPicture(item.As[0], used) : "" },
                        new EditFieldView("text", "", After(pressName, "을", "를", " 눌렀을 때"), false),
                        new EditFieldView("chip", "", name, false) { Image = Picture(item.D) },
                        new EditFieldView("text2", "", After(name, "이", "가", " 나갑니다"), false),
                    ],
                    Choices(item).Select(id => FamilyChoice(id, used, item.As.Contains(id))).ToArray()) { On = !item.Off };
            }).ToArray();
        }
    }

    /// <summary>The skills pressed lately that are not a rule yet (the condition skill D is one of them).</summary>
    public IReadOnlyList<EditCandidateView> Candidates()
    {
        List<int> known;
        lock (_lock) known = Load().Select(item => item.D).ToList();
        return Forms(seen()).Where(id => !known.Contains(id))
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
                case "toggle" when index >= 0: // the switch of the row: off keeps the rule without using it
                    items[index].Off = !items[index].Off;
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
