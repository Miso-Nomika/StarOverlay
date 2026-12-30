namespace StarOverlay.Framework;

public static class FrameworkBuild
{
    public static string Version { get; } =
        typeof(FrameworkBuild).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}

public sealed record PluginInfo(string Id, string Name, string Version);

public interface IPlugin
{
    PluginInfo Info { get; }

    void Load(IPluginContext context);

    void Unload();
}

public interface IPluginContext
{
    string GameDirectory { get; }

    /// <summary>The folder the plugin was loaded from (its assets are next to the dll); empty for a plugin run from memory.</summary>
    string PluginDirectory { get; }

    IPluginLog Log { get; }

    IUiRegistry Ui { get; }

    IPluginSettings Settings { get; }

    ISettingRegistry Controls { get; }

    /// <summary>Asks the game for something: run Lua in the game, or a named game operation (<see cref="IGameCommands"/>).</summary>
    IGameCommands Game { get; }
}

/// <summary>What a game request gave back: <paramref name="Ok"/> and the text of the answer (the Lua result, or why it failed).</summary>
public sealed record GameResult(bool Ok, string Result);

/// <summary>
/// Requests to the game, carried out by the in-game agent on the game's main thread. Every request ends with a <see cref="GameResult"/> and never throws:
/// no game connected, the game's Lua not up yet, no answer within 5 seconds, an unknown name or an error in the game all come back as <c>Ok = false</c>
/// with the reason. When the plugin is unloaded its waiting requests end as failed ("취소됨") and a late answer is dropped.
/// </summary>
public interface IGameCommands
{
    /// <summary>
    /// Runs <paramref name="code"/> in the game's own Lua state (only once the game's Lua is up). The result is what the code returns, as text
    /// (<c>tostring</c>; empty when it returns nothing); an error in the code comes back as <c>Ok = false</c> with the Lua message.
    /// </summary>
    Task<GameResult> RunLua(string code);

    /// <summary>
    /// A named game operation (the agent keeps the game details, so the name stays when the game changes):
    /// "preset.apply" (args "mind:&lt;n&gt;" or "char:&lt;n&gt;": switch to that 심상 / 캐릭터 preset; result ok, changed = unsaved changes in the game, failed),
    /// "party.accept" / "party.reject" (args the application id), "map.open-position" (args "&lt;channel&gt;|&lt;message id&gt;|&lt;n-th position of the message&gt;":
    /// opens the game's map at a position shared in chat), "lua" (the same as <see cref="RunLua"/>).
    /// </summary>
    Task<GameResult> Run(string name, string args = "");
}

public interface IPluginLog
{
    void Info(string message);
}

public sealed record MeterImagineView(string Name, int Tier, string Icon);

public sealed record MeterRowView(
    string Rank,
    string Name,
    int ProfessionId,
    string Value,
    double Bar,
    bool Dead,
    int BarColor,
    IReadOnlyList<MeterImagineView> Imagines,
    int TextColor = 0,
    int IconColor = 0,
    bool Cuisine = false,
    bool Syrup = false,
    string CuisineEffect = "",
    string SyrupEffect = "",
    IReadOnlyList<RowAction>? Actions = null,
    int Height = 0,     // the height of this row in pixels (0: the height of the list), for a thinner row among the others
    int BackColor = 0,  // the colour behind the bar (0: the usual faint white), with BackOpacity in percent (0: the usual 6)
    int BackOpacity = 0,
    int FillOpacity = 0, // how solid the bar is in percent (0: the usual 55)
    int StripeColor = 0, // a thin stripe of this colour at the left edge of the row (0: none)
    int Gap = -1,       // the space under the row in pixels (-1: the usual 2)
    bool RichName = false,  // the name may carry text tags (the plugin has made them safe)
    string ValueColumn = "",  // not empty: the value stands in a column as wide as this text (measured with the row's letters), its letters from the column's left edge, never cut (the name gives way)
    bool FitName = false,     // the name is never cut with "...": its letters get smaller (down to about two thirds) and it may take two lines
    bool Faded = false,       // the whole row (texts, bar, stripe, icons) is drawn see-through (about 40%)
    double[]? LivePoint = null, // not null: a place (x, y, z); the game writes the value again several times a second as "23m ↗ ▲12" from where the player stands and the camera looks (the value itself is then not sent)
    string Key = "");           // a list sent by changes (IUiRegistry.FeedList): who the row stands for, the same for the same thing and different for every row

/// <summary>A button at the end of a list row: pressing it asks the service to run <paramref name="Key"/> ("accept:&lt;id&gt;" and the like). <paramref name="Icon"/> ("check" or "cross") is drawn on the button instead of the text <paramref name="Label"/>.</summary>
public sealed record RowAction(string Label, string Key, int Color, string Icon = "");

public sealed record DamageSampleView(int Second, long Damage, double PerSecond);

public sealed record SkillDamageView(string Name, long Damage, int Hits, int Crits, int Id = 0, int Luckies = 0);

public sealed record BuffMarkView(int Second, string Name, bool Active, int Id = 0, double Duration = 0, double Cooldown = 0, int Stacks = 0, string Description = "");

public sealed record EncounterPlayerView(
    string Name,
    bool Self,
    long TotalDamage,
    IReadOnlyList<DamageSampleView> Samples,
    IReadOnlyList<SkillDamageView> Skills,
    IReadOnlyList<BuffMarkView> Buffs,
    long CharId = 0,
    string Profession = "",
    long FightPoint = 0,
    bool Cuisine = false,
    bool Syrup = false,
    int ProfessionId = 0,
    string CuisineEffect = "",
    string SyrupEffect = "",
    string Weapon = "",
    int SeasonStrength = 0,
    IReadOnlyList<MeterImagineView>? Imagines = null,
    long FirstHitTicks = 0);

/// <param name="MeterSeconds">The time the meter window showed for the fight; null in records from before it was saved.</param>
public sealed record EncounterHead(string Id, string Name, DateTime Started, bool Current, string EndReason = "", DateTime? Ended = null, double? MeterSeconds = null);

public sealed record EncounterView(
    string Id,
    string Name,
    DateTime Started,
    DateTime? Ended,
    bool Current,
    long TotalDamage,
    IReadOnlyList<EncounterPlayerView> Players,
    string EndReason = "",
    double? MeterSeconds = null);

/// <summary>One round icon. The window counts the remaining time itself from <paramref name="EndsAtMs"/> (this PC's clock), so the plugin gives no remaining seconds.</summary>
public sealed record IconView(
    string Key,
    string Name,
    string Image,
    string Center,
    string Corner,
    long EndsAtMs,
    long TotalMs,
    bool ShowTime,
    string Gauge,
    int Color,
    bool Dim,
    int Alpha = 100,
    int TimeAlpha = 100,
    int StacksAlpha = 100,
    long OuterEndsAtMs = 0,
    long OuterTotalMs = 0,
    int OuterColor = 0,
    string State = "",
    string Group = "");

/// <summary>
/// A field of an edited row: a button that sends the op "field" with <paramref name="Name"/> (lit while a <paramref name="Toggle"/> is "on"). A <paramref name="Stepper"/> shows "▼ label value ▲" instead:
/// the arrows send the op "field" with "&lt;name&gt;:down" and "&lt;name&gt;:up", the value itself is not pressed. A field whose name starts with "text" is only words (nothing to press). An empty
/// <paramref name="Label"/> shows the value alone.
/// In a sentence (a row without a name) a "text…" field is plain letters, a little smaller than a button's, only as wide as the letters (not pressable, never stretched), and a "chip…" field is the
/// name the sentence is about (a skill, a buff): not pressable either, but in a dark box that shares the room left like a button; "choices"/"pick:" buttons hold only the name.
/// <see cref="Span"/> is how many places of a row with a name the field covers (2: the width of two places and the gap between them, so it fills the same room as two fields of another row); it
/// does not change a row without a name (a sentence).
/// </summary>
public sealed record EditFieldView(string Name, string Label, string Value, bool Toggle, bool Stepper = false)
{
    /// <summary>A picture drawn inside the button or chip right before its caption (same forms as <see cref="EditRowView.Image"/>: "tex:&lt;name&gt;", "file:&lt;path&gt;"); empty: none.</summary>
    public string Image { get; init; } = "";

    public int Span { get; init; } = 1;
}

/// <summary>
/// One line of a checklist under an edited row: the picture and name, and whether it is checked. <paramref name="Group"/> names the checklist the line belongs to when a row has
/// several: the field "choices:&lt;group&gt;" opens the lines of that group (the field "choices" opens the lines without a group), and a press of such a line comes back as the
/// value "&lt;group&gt;:&lt;key&gt;" of the choice op (just "&lt;key&gt;" without a group). <paramref name="Order"/> above zero is the place of a checked line in the order of its group: the line shows
/// the number and up / down buttons, which come back as the ops "choice-up" and "choice-down" with the same value.
/// </summary>
public sealed record EditChoiceView(string Key, string Name, string Image, bool On, string Group = "", int Order = 0);

/// <summary>A row of an editor (an empty <paramref name="Name"/>: the row reads as a sentence, its fields run from the left after the picture); <paramref name="Choices"/> (when given) is a checklist the window opens under the row when the user presses its "choices" field (or "choices:&lt;group&gt;" for the lines of one group).</summary>
public sealed record EditRowView(string Key, string Name, string Image, IReadOnlyList<EditFieldView> Fields, IReadOnlyList<EditChoiceView>? Choices = null)
{
    /// <summary>
    /// The row's on/off switch, left of its delete button (null: the row has none). Off: the row is kept but not used, and drawn dimmed. Pressing the switch sends the op "toggle".
    /// </summary>
    public bool? On { get; init; }

    /// <summary>The row belongs to the row above it: drawn moved in under it, without arrows of its own (it moves with that row).</summary>
    public bool Child { get; init; }
}

public sealed record EditCandidateView(string Key, string Name, string Image, string Detail);

/// <summary>A number box of a form: its small <paramref name="Label"/> and its <paramref name="Value"/> (empty: not typed yet). Pressing it opens a number keypad in the window; <paramref name="Locked"/>: it is shown but cannot be changed now.</summary>
public sealed record FormFieldView(string Key, string Label, string Value, bool Locked = false);

/// <summary>
/// What a form in the window of a plugin shows, from the top: the head line (<see cref="Title"/> left, <see cref="Note"/> right in grey), the number boxes side by side, a progress bar
/// (<see cref="Progress"/> 0..1 with <see cref="ProgressText"/> on it; below 0: no bar), the state (a dot of <see cref="StateColor"/>, <see cref="State"/>, and <see cref="Detail"/> at the right in grey)
/// and one wide button (<see cref="Action"/>; empty: none). <see cref="ActionStops"/>: the button stops something that runs (drawn as a stop button). The rows share the height of the window.
/// </summary>
public sealed record FormView
{
    public string Title { get; init; } = "";

    public string Note { get; init; } = "";

    public IReadOnlyList<FormFieldView> Fields { get; init; } = [];

    public double Progress { get; init; } = -1;

    public string ProgressText { get; init; } = "";

    /// <summary>"#RRGGBB" of the filled part of the bar (empty: the usual blue).</summary>
    public string ProgressColor { get; init; } = "";

    public string State { get; init; } = "";

    public string StateColor { get; init; } = "#9ea9bb";

    public string Detail { get; init; } = "";

    public string Action { get; init; } = "";

    public bool ActionStops { get; init; }

    /// <summary>Tabs above the form (fewer than two: none); pressing one sends ("tab", its index). <see cref="Tab"/> is the one shown.</summary>
    public IReadOnlyList<string> Tabs { get; init; } = [];

    public int Tab { get; init; }

    /// <summary>A big count-down under the bar: when it ends (Unix ms of this PC; 0: none). The window counts it down by itself every second.</summary>
    public long TimerEndsAtMs { get; init; }

    /// <summary>The small grey words before the count-down ("남은 시간") and after it ("추정").</summary>
    public string TimerLabel { get; init; } = "";

    public string TimerNote { get; init; } = "";

    /// <summary>Rows of a list under the head line (between the head and the state line).</summary>
    public IReadOnlyList<FormRowView> Rows { get; init; } = [];

    /// <summary>The grey line shown instead of the rows when there are none (empty: no list part).</summary>
    public string RowsEmpty { get; init; } = "";

    /// <summary>The look of the list rows (0: the form's own): the height of a row, the room between two rows and the size of the name (the tags are a little smaller).</summary>
    public int RowHeight { get; init; }

    public int RowGap { get; init; } = -1;

    public int RowFont { get; init; }
}

/// <summary>A small coloured text of a form row: <paramref name="Label"/> in grey, then <paramref name="Value"/> in <paramref name="Color"/> ("#RRGGBB"; empty: white).</summary>
public sealed record FormTagView(string Label, string Value, string Color = "");

/// <summary>
/// One row of the list of a form: a state dot (<see cref="Mark"/> "#RRGGBB"; empty: none), the name with small tags under it, and at the right a number box (<see cref="Field"/> = the key a typed
/// number is sent with; empty: none) and an on/off switch (<see cref="On"/>; null: none) that sends ("switch:" + <see cref="Key"/>, "").
/// </summary>
public sealed record FormRowView(string Key, string Name)
{
    public string Mark { get; init; } = "";

    public IReadOnlyList<FormTagView> Tags { get; init; } = [];

    public string Field { get; init; } = "";

    public string FieldLabel { get; init; } = "";

    public string FieldValue { get; init; } = "";

    public bool? On { get; init; }
}

/// <summary>What the user did in an editor widget: Action = add, delete, up, down, field or choice; Key = the row; Value = the field name (field), the key of the checklist line (choice) or empty.</summary>
public sealed record EditOp(string Action, string Key, string Value);

public interface IUiRegistry
{
    /// <summary>
    /// Round icons. With <paramref name="click"/> the icons are drawn as a list (one per row, the name beside the picture and "켜짐"/"꺼짐" at the end,
    /// "꺼짐" for a dimmed icon) and pressing a row calls it with the icon's key. With <paramref name="remove"/> each row also has a delete button
    /// (no question asked) that calls it with the icon's key.
    /// </summary>
    void AddIcons(string id, Func<IReadOnlyList<IconView>> icons, Func<int>? size = null, Func<bool>? vertical = null, Action<string>? click = null, Action<string>? remove = null, Func<int>? gap = null, Func<int>? headerSize = null, Func<string>? badge = null);

    void AddEditor(
        string id,
        string title,
        Func<IReadOnlyList<EditRowView>> rows,
        Func<IReadOnlyList<EditCandidateView>> candidates,
        Action<EditOp> changed,
        string candidatesTitle = "",
        string candidatesEmpty = "",
        string keypadTitle = "");

    /// <summary>A short note shown above the rows of an editor added before (e.g. how the order of the rows counts). Hosts that do not show it ignore it.</summary>
    void HintEditor(string id, string hint)
    {
    }

    void AddLabel(string id, string title, Func<string> text);

    /// <summary>
    /// A form inside the window (<see cref="FormView"/>): number boxes typed with a keypad in the game, a progress bar, the state and one button. <paramref name="pressed"/> gets
    /// (the key of a number box, the typed number) when a number was typed, or ("action", "") when the button was pressed. Hosts that do not draw forms ignore it.
    /// </summary>
    void AddForm(string id, Func<FormView> form, Action<string, string> pressed)
    {
    }

    /// <summary>A row inside the window: the label, a minus button, the current value and a plus button; the buttons call <paramref name="step"/> with -1 or +1.</summary>
    void AddStepper(string id, string label, Func<string> value, Action<int> step);

    void AddMeter(string id, Func<IReadOnlyList<MeterRowView>> rows, Func<int>? rowHeight = null, Func<int>? textSize = null);

    void AddList(string id, Func<IReadOnlyList<MeterRowView>> rows, string empty, Func<int>? rowHeight = null);

    /// <summary>
    /// The buttons at the end of the rows of a list added before (<see cref="MeterRowView.Actions"/>): a press calls <paramref name="press"/> with the button's <see cref="RowAction.Key"/>.
    /// Keys starting with "accept:" or "reject:" are the party window's own. Hosts that do not pass presses on ignore it.
    /// </summary>
    void PressList(string id, Action<string> press)
    {
    }

    /// <summary>
    /// The rows of a list added before go to the game apart from the window: all once, then only the rows that changed, went or came and the order when it changed
    /// (for a long list that changes little). Every row needs its own <see cref="MeterRowView.Key"/>. When the text of <paramref name="epoch"/> changes (another map,
    /// other settings) all rows go again. Off unless asked for; hosts that do not send lists this way ignore it.
    /// </summary>
    void FeedList(string id, Func<string>? epoch = null)
    {
    }

    void AddChat(string id, Func<IReadOnlyList<ChatLineView>> lines, string empty, Func<int>? textSize = null, Func<int>? lineGap = null);

    void AddEncounterLog(
        string id,
        Func<IReadOnlyList<EncounterView>> records,
        Func<string> folder,
        Func<string, bool>? delete = null,
        Func<IReadOnlyList<EncounterHead>>? heads = null,
        Func<string, EncounterView?>? open = null);

    /// <summary>
    /// The size the window of the plugin starts with, as a share of the screen (0..1 of its width and of its height), until the player moves or resizes it.
    /// Without it the window gets the common size of its kind (chat, list or meter, other).
    /// </summary>
    void SetDefaultSize(double width, double height);
}

public interface IPluginSettings
{
    string? Get(string key);

    void Set(string key, string value);

    /// <summary>Removes every value whose key starts with <paramref name="prefix"/> (also from the saved file); returns how many went. Nothing is saved when none matched.</summary>
    int RemoveStartingWith(string prefix) => 0;
}

/// <summary>A coloured line under a setting. <paramref name="Color"/> is "#RRGGBB".</summary>
public sealed record SettingStatus(string Text, string Color);

public interface ISettingRegistry
{
    /// <summary>A text, or a number when <paramref name="maximum"/> is above <paramref name="minimum"/>: edited with - / + that move it by <paramref name="step"/> (0 = a twentieth of the range; a negative step: typed with a number keypad in the game, for big numbers).</summary>
    void AddText(string key, string label, string defaultValue, int minimum = 0, int maximum = 0, int step = 0);

    void AddToggle(string key, string label, bool defaultValue);

    /// <summary>A setting with a few fixed values, picked from a list in the settings window.</summary>
    void AddChoice(string key, string label, IReadOnlyList<string> choices, string defaultValue);

    void AddToggle(string key, string label, bool defaultValue, Action<bool>? changed);

    /// <summary>The setting <paramref name="key"/> depends on the toggle <paramref name="toggleKey"/> (both of this plugin): it is only shown in the settings window while that toggle is on.</summary>
    void ShowWhen(string key, string toggleKey);

    /// <summary>
    /// The setting <paramref name="key"/> is only shown while the setting <paramref name="otherKey"/> (of this plugin) has the value <paramref name="value"/>
    /// (<paramref name="equal"/> false: while it has any other value).
    /// </summary>
    void ShowWhen(string key, string otherKey, string value, bool equal = true);

    /// <summary>As the one-value form, for several values: shown while <paramref name="otherKey"/> has one of them (<paramref name="equal"/> false: none of them).</summary>
    void ShowWhen(string key, string otherKey, IReadOnlyList<string> values, bool equal = true);

    /// <summary>
    /// A secret text (an API key): stored encrypted for the Windows user (never as plain text on disk, never logged), shown whole in the settings window so it can be
    /// checked, and typed in a small window of the service ("입력하기"). <paramref name="changed"/> gets the new plain text. With <paramref name="register"/> the row also has a "등록" button.
    /// </summary>
    void AddSecret(string key, string label, Action<string>? changed = null, Action? register = null);

    /// <summary>A live coloured line under the setting <paramref name="key"/> (for example the result of a check); nothing is drawn while it gives null or empty text.</summary>
    void Status(string key, Func<SettingStatus?> status);

    /// <summary>A live label for the button of the button setting <paramref name="key"/> (instead of "실행"), for example a sign-in that turns into "로그아웃".</summary>
    void ButtonText(string key, Func<string> text);

    /// <summary>How the choices of the setting <paramref name="key"/> read in the list (the stored value stays the choice itself), for example a choice that shows extra detail.</summary>
    void ChoiceLabels(string key, Func<string, string> label);

    /// <summary>A heading that groups the settings added after it (until the next heading): the settings window draws it as a bar and puts the settings of the group under it, set in.</summary>
    void AddGroup(string key, string label);

    /// <summary>A line of grey text under the setting <paramref name="key"/> (short: it makes the row taller).</summary>
    void Hint(string key, string text);

    void AddButton(string key, string label, Action press);

    void UseFrameButton(int slot, string glyph, bool opensSettings = false, Action? press = null);

    void UsePromptButton(int slot, string glyph);
}
