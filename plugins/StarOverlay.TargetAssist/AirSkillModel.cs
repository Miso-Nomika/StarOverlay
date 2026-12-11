using System.Globalization;
using System.Text.Json;
using StarOverlay.Framework;

namespace StarOverlay.CombatAssist;

/// <summary>
/// The skills of "땅/공중 형태" in the settings of "전투 개선" (kept per spec): a skill on this list (one that has a ground and a sky form, like 공중 반격 or 찰나) is always played in the form its row says, whatever the player stands on:
/// "공중" plays the sky form also on the ground, "땅" plays the ground form also in the air, "높이만" only lets the skill go out low over the ground (the game's "too low for a sky skill" check) and leaves its form to the game. The list is kept in the plugin settings as a JSON list of {id, ground} (a list of plain numbers made before is read as sky forms); the editor adds a
/// skill from the skills pressed lately or by its number, switches the form of a row with its button, and deletes one at a time.
/// </summary>
public sealed class AirSkillModel(Func<string, string?> read, Action<string, string> write)
{
    public const string SettingKey = "air-skills";
    private const string OldSettingKey = "hop-skills";

    private sealed class Item
    {
        public int Id { get; set; }

        public bool Ground { get; set; }

        public bool HeightOnly { get; set; } // "높이만": only the low-height check is passed, the form stays the game's own (Ground is ignored)
    }

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly object _lock = new();

    private List<Item> Load()
    {
        var text = read(SettingKey);
        var old = string.IsNullOrWhiteSpace(text);
        if (old) text = read(OldSettingKey);
        if (string.IsNullOrWhiteSpace(text)) return [];
        try
        {
            var items = old
                ? (JsonSerializer.Deserialize<List<int>>(text, Options) ?? []).Select(id => new Item { Id = id }).ToList()
                : JsonSerializer.Deserialize<List<Item>>(text, Options) ?? [];
            return items.Where(item => item.Id > 0).GroupBy(item => item.Id).Select(group => group.First()).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void Save(List<Item> items) => write(SettingKey, JsonSerializer.Serialize(items, Options));

    private IReadOnlyList<int> IdsOf(bool ground)
    {
        lock (_lock) return Load().Where(item => !item.HeightOnly && item.Ground == ground).SelectMany(item => SkillBook.MembersOf(item.Id).Append(item.Id)).Distinct().OrderBy(id => id).ToArray();
    }

    /// <summary>The skill numbers (every form of each skill) played in their sky form also on the ground.</summary>
    public IReadOnlyList<int> SkyIds() => IdsOf(false);

    /// <summary>The skill numbers (every form of each skill) played in their ground form also in the air (without those of a family that is also played in its sky form).</summary>
    public IReadOnlyList<int> GroundIds()
    {
        var sky = SkyIds(); // a skill of a family that is on both lists keeps its sky form (the agent already took the air list first)
        return IdsOf(true).Where(id => !sky.Contains(id)).ToArray();
    }

    /// <summary>The skill numbers (every form of each skill) that may be played low over the ground, their form left to the game ("높이만"; a family that also has a fixed form already passes the check by it).</summary>
    public IReadOnlyList<int> HeightIds()
    {
        var fixedForm = SkyIds().Concat(GroundIds()).ToHashSet();
        List<Item> items;
        lock (_lock) items = Load();
        return items.Where(item => item.HeightOnly).SelectMany(item => SkillBook.MembersOf(item.Id).Append(item.Id)).Where(id => !fixedForm.Contains(id)).Distinct().OrderBy(id => id).ToArray();
    }

    private static string ModeText(Item item) => item.HeightOnly ? "높이만" : item.Ground ? "땅" : "공중";

    private static string Picture(int id)
    {
        var icon = SkillBook.IconOf(id);
        return icon.Length == 0 || icon.IndexOfAny(['/', '\\', ':']) >= 0 || icon.Contains("..") ? "" : "tex:" + icon;
    }

    private static string Key(int id) => id.ToString(CultureInfo.InvariantCulture);

    public IReadOnlyList<EditRowView> Rows()
    {
        lock (_lock)
            return Load().Select(item => new EditRowView(Key(item.Id), SkillBook.NameOf(item.Id) + " (" + Key(item.Id) + ")", Picture(item.Id), [new EditFieldView("mode", "형태", ModeText(item), false)])).ToArray();
    }

    /// <summary>The skills pressed lately that are not on the list yet.</summary>
    public IReadOnlyList<EditCandidateView> Candidates()
    {
        List<int> known;
        lock (_lock) known = Load().Select(item => item.Id).ToList();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return RecentSkills.Recent(now, long.MaxValue).Select(pair => pair.Skill).Where(id => !known.Contains(id))
            .Select(id => new EditCandidateView(Key(id), SkillBook.NameOf(id), Picture(id), "")).ToArray();
    }

    /// <summary>What the editor did: add (a number or a candidate, as a sky form), delete, up, down, or the field "mode" (the form: sky or ground).</summary>
    public void Apply(EditOp op)
    {
        lock (_lock)
        {
            var items = Load();
            if (!int.TryParse(op.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0) return;
            var index = items.FindIndex(item => item.Id == id);
            switch (op.Action)
            {
                case "add" when index < 0:
                    items.Add(new Item { Id = id });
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
                case "field" when index >= 0 && op.Value == "mode":
                    // 공중 → 땅 → 높이만 → 공중
                    var item = items[index];
                    if (item.HeightOnly)
                    {
                        item.HeightOnly = false;
                        item.Ground = false;
                    }
                    else if (item.Ground) item.HeightOnly = true;
                    else item.Ground = true;
                    break;
                default:
                    return;
            }

            Save(items);
        }
    }
}
