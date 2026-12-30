using System.ComponentModel;
using System.Text.Json.Serialization;

namespace StarOverlay.Ingame.Protocol;

/// <summary>
/// Messages between the Host service (pipe server) and the in-game agent (pipe client). One JSON object per line (UTF-8).
/// The service owns all state; the agent only draws what it is told and reports what the user pressed.
/// </summary>
public static class MessageType
{
    /// <summary>Both directions. Service: protocol version. Agent: version, game hash, Unity version.</summary>
    public const string Hello = "hello";

    /// <summary>Service to agent: full UI snapshot.</summary>
    public const string Ui = "ui";

    /// <summary>Service to agent: where plugin assets live.</summary>
    public const string Assets = "assets";

    /// <summary>Agent to service: the user pressed, toggled, moved ... something.</summary>
    public const string Cmd = "cmd";

    /// <summary>Agent to service: something failed in the game (agent turned a part off).</summary>
    public const string Err = "err";

    /// <summary>Agent to service: one game network message seen inside the game (T35).</summary>
    public const string Msg = "msg";

    /// <summary>Service to agent: a chat line gained romaji or a translation (T23).</summary>
    public const string Gloss = "gloss";

    /// <summary>Service to agent: the fight record list of one window (answer to the records command).</summary>
    public const string Records = "records";

    /// <summary>Service to agent: one opened fight record (answer to the record-open command).</summary>
    public const string Record = "record";

    /// <summary>Service to agent: save the game's tables as JSON into the folder in <c>Root</c> (when they are not there for this game version yet).</summary>
    public const string Tables = "tables";

    /// <summary>Service to agent: the newest state of one of our plugins that works inside the game (<see cref="StateDto"/>; the keys are in <see cref="StateKey"/>). Sent on every change and right after the agent connects.</summary>
    public const string State = "state";

    /// <summary>Service to agent: a plugin asks for one named game operation (<see cref="CallDto"/>: "lua", "preset.apply" ...). The agent answers each with <see cref="CallResult"/>.</summary>
    public const string Call = "call";

    /// <summary>Agent to service: the answer to one <see cref="Call"/> (<see cref="CallResultDto"/>, same <c>Id</c>).</summary>
    public const string CallResult = "call-result";

    /// <summary>Agent to service: the tables are saved (<c>Written</c> true: new files, read them again) or could not be (<c>Error</c>).</summary>
    public const string TablesDone = "tables-done";

    /// <summary>
    /// Service to agent: the lines of one chat widget (<see cref="ChatDto"/>), sent apart from the <see cref="Ui"/> snapshot (whose chat widgets carry no lines).
    /// A full one replaces what the agent keeps; the ones after it only carry what changed. The agent asks for a full one again with
    /// <see cref="CommandAction.ChatResync"/> when a change does not fit what it keeps.
    /// </summary>
    public const string Chat = "chat";

    /// <summary>
    /// Service to agent: the rows of one list widget that sends its rows apart from the <see cref="Ui"/> snapshot (<see cref="WidgetDto.RowFeed"/>; <see cref="RowsDto"/>).
    /// A full one replaces what the agent keeps; the ones after it only carry what changed. The agent asks for a full one again with
    /// <see cref="CommandAction.RowsResync"/> when a change does not fit what it keeps.
    /// </summary>
    public const string Rows = "rows";
}

public static class CommandAction
{
    public const string Press = "press";        // key = setting key or "frame:<slot>"
    public const string Toggle = "toggle";      // key = setting key, value = on, hidden (header hidden) or off (true/false also work)
    public const string Move = "move";          // x, y
    public const string Resize = "resize";      // w, h
    public const string Opacity = "opacity";    // value = 20..100
    public const string Collapse = "collapse";  // value = true/false
    public const string Plugin = "plugin";      // window "root": key = plugin id, value = true/false
    public const string Settings = "settings";  // open the service's settings / record window for the window's plugin
    public const string SkillPressed = "skill-pressed"; // agent: key = the game skill id that was just pressed (RecentSkills: the candidates of "연속 입력" and "전투 개선")
    public const string PlayerSpec = "player-spec"; // agent: key = "<professionId>:<talentId>" of the player's own class and spec (the service's PlayerSpec, for the plugins' auto presets)
    public const string Prompt = "prompt";      // open the translation prompt window of the service
    public const string Set = "set";            // key, value: numbers (clamped to the setting range), choices, or the default value
    public const string Records = "records";    // ask for the window's fight record list
    public const string RecordOpen = "record-open";     // key = record id
    public const string RecordDelete = "record-delete"; // key = record id, several ids separated by commas, or "oldest:N"
    public const string Copy = "copy";                  // chat: value = text for the clipboard
    public const string Channels = "channels";          // chat window: value = bit mask of the shown channels
    public const string ChatSeen = "chat-seen";         // chat window: value = the line ids of the messages on the screen now, separated by commas (only these are translated)
    public const string ChatResync = "chat-resync";     // agent: window = plugin id, key = chat widget id (empty: every chat of the window): send all lines again (a change did not fit, or the window was made again)
    public const string ClientNotice = "client-notice"; // agent: a notice the game made itself: value = its number, then a line "gap=value" for each of its values
    public const string RowsResync = "rows-resync";     // agent: window = plugin id, key = list widget id (empty: every such list of the window): send all rows again (a change did not fit, or the window was made again)
    public const string Edit = "edit";                  // editor widget: window = plugin id, key = "<widget id>:<row key>", value = add, delete, up, down, field:<name> or set:<field>=<value>
    public const string Presets = "presets";            // agent: window "quick.preset", value = the presets read from the game, one per line: "kind|id|name|state" (state: current, ready, empty, locked)
    public const string PresetFailed = "preset-failed"; // agent: window "quick.preset", key = "kind:id" that could not be switched to, value = changed (unsaved changes in the game) or failed
    public const string TargetList = "target-list";     // agent: window "target.assist", value = the enemies the agent sees, one per line: "uuid|name|level|hp|maxHp|metersTimes10|centerPx|flags" (flags: o on the screen, c the game's current target, n the one a key press would pick)
    public const string PartyScores = "party-scores";   // agent: window "party.join", value = master scores read from the game, one per line: "charId|score|shown" (shown 0 = the player keeps it private)
    public const string PartyDealt = "party-dealt";     // agent: window "party.join", key = application id, value = ok (handed to the game) or failed
    public const string SettingsShown = "settings-shown"; // value = true/false: a settings window of this plugin is open in the game (the service may then read the graphics card)
}

public sealed class Envelope
{
    public string T { get; set; } = "";

    public int V { get; set; }

    public string? Agent { get; set; }

    public string? GameHash { get; set; }

    public string? Unity { get; set; }

    public string? Error { get; set; }

    public string? Root { get; set; }

    /// <summary>With <see cref="MessageType.TablesDone"/>: true when new table files were written.</summary>
    public bool? Written { get; set; }

    public int Rev { get; set; }

    public List<WindowDto>? Windows { get; set; }

    public CommandDto? Cmd { get; set; }

    public NetMessageDto? Msg { get; set; }

    public GlossDto? Gloss { get; set; }

    /// <summary>Which window a records / record answer belongs to.</summary>
    public string? Window { get; set; }

    public List<RecordHeadDto>? Records { get; set; }

    public RecordDto? Record { get; set; }

    /// <summary>With <see cref="MessageType.State"/>.</summary>
    public StateDto? State { get; set; }

    /// <summary>With <see cref="MessageType.Call"/>.</summary>
    public CallDto? Call { get; set; }

    /// <summary>With <see cref="MessageType.CallResult"/>.</summary>
    public CallResultDto? CallResult { get; set; }

    /// <summary>With <see cref="MessageType.Chat"/>.</summary>
    public ChatDto? Chat { get; set; }

    /// <summary>With <see cref="MessageType.Rows"/>.</summary>
    public RowsDto? Rows { get; set; }
}

/// <summary>
/// The rows of one list widget (<see cref="Window"/> = plugin id, <see cref="Widget"/> = widget id) whose rows are not in the snapshot (<see cref="WidgetDto.RowFeed"/>); every row has its own <see cref="RowDto.Key"/>.
/// <see cref="Full"/>: <see cref="Rows"/> is every row in its order and replaces what the agent keeps (a new <see cref="Epoch"/> at <see cref="Seq"/> 0).
/// Otherwise a change on top of the one before it (same epoch, <see cref="Seq"/> one higher): <see cref="Removed"/> go first, then each of <see cref="Rows"/> replaces the row
/// with its key or, when there is none, goes at the end; then, when <see cref="Order"/> is not empty, the rows are put in that order (every key once). After that the agent must keep
/// exactly <see cref="Count"/> rows. Anything that does not fit makes it ask for a full one.
/// </summary>
public sealed class RowsDto
{
    public string Window { get; set; } = "";

    public string Widget { get; set; } = "";

    public int Epoch { get; set; }

    public int Seq { get; set; }

    public bool Full { get; set; }

    public List<RowDto> Rows { get; set; } = [];

    public List<string> Removed { get; set; } = [];

    /// <summary>With a change: the keys of all rows in their new order (empty: the rows kept stay in their order, new ones at the end).</summary>
    public List<string> Order { get; set; } = [];

    public int Count { get; set; }
}

/// <summary>
/// The lines of one chat widget (<see cref="Window"/> = plugin id, <see cref="Widget"/> = widget id).
/// <see cref="Full"/>: <see cref="Lines"/> is every line, oldest first, and replaces what the agent keeps (it starts a new <see cref="Epoch"/> at <see cref="Seq"/> 0).
/// Otherwise a change on top of the one before it (same epoch, <see cref="Seq"/> one higher): <see cref="Removed"/> go first, then each of <see cref="Lines"/> is put
/// after the line <see cref="After"/> names at the same index (0: first), then <see cref="Changed"/> replace the lines with their ids; after that the agent must keep
/// exactly <see cref="Count"/> lines. Anything that does not fit (another epoch, a skipped number, an id it does not know, another count) makes it ask for a full one.
/// </summary>
public sealed class ChatDto
{
    public string Window { get; set; } = "";

    public string Widget { get; set; } = "";

    public int Epoch { get; set; }

    public int Seq { get; set; }

    public bool Full { get; set; }

    public List<ChatLineDto> Lines { get; set; } = [];

    /// <summary>With a change: for each of <see cref="Lines"/>, the id of the line it goes after (0: at the start).</summary>
    public List<long> After { get; set; } = [];

    public List<ChatLineDto> Changed { get; set; } = [];

    public List<long> Removed { get; set; } = [];

    public int Count { get; set; }
}

/// <summary>The keys of <see cref="StateDto"/> and the type its <c>Json</c> holds.</summary>
public static class StateKey
{
    /// <summary><see cref="RepeatDto"/>: "연속 입력".</summary>
    public const string Repeat = "repeat";

    /// <summary><see cref="TargetDto"/>: "전투 개선" (also read by the repeater for the ground / sky forms).</summary>
    public const string Target = "target";

    /// <summary><see cref="PresetDto"/>: "빠른 프리셋".</summary>
    public const string Preset = "preset";

    /// <summary><see cref="PartyDto"/>: "파티 가입".</summary>
    public const string Party = "party";

    /// <summary><see cref="DevLogDto"/>: development build only, whether the agent writes its development logs (only while the packet viewer is on).</summary>
    public const string DevLog = "devlog";
}

/// <summary>Development build only: whether the development logs are written (the packet viewer plugin is on).</summary>
public sealed class DevLogDto
{
    public bool Active { get; set; }
}

/// <summary>The whole state of one plugin part inside the game: <see cref="Key"/> (<see cref="StateKey"/>) and the state as JSON (<see cref="ProtocolJson.State{T}"/> / <see cref="ProtocolJson.ReadState{T}"/>).</summary>
public sealed class StateDto
{
    public string Key { get; set; } = "";

    public string Json { get; set; } = "";
}

/// <summary>One named game operation a plugin asked for. <see cref="Id"/> matches the answer; <see cref="Args"/> is the operation's text (the Lua code for "lua").</summary>
public sealed class CallDto
{
    public int Id { get; set; }

    public string PluginId { get; set; } = "";

    public string Name { get; set; } = "";

    public string Args { get; set; } = "";
}

/// <summary>The answer to <see cref="CallDto"/>: <see cref="Ok"/> and the text the operation gave back (or why it failed).</summary>
public sealed class CallResultDto
{
    public int Id { get; set; }

    public bool Ok { get; set; }

    public string Result { get; set; } = "";
}

/// <summary>The quick preset plugin: <see cref="Active"/>, and the newest refresh ("refresh") with a number that grows on every request. A switch to a preset is the call "preset.apply".</summary>
public sealed class PresetDto
{
    public bool Active { get; set; }

    public string Request { get; set; } = "";

    public int Serial { get; set; }

    /// <summary>The service has presets to show. False while it has none (it was just started, or the plugin was switched off and on): the agent then reads and sends them again.</summary>
    public bool HaveItems { get; set; }
}

/// <summary>The party join plugin: <see cref="Active"/> and the characters whose master score is still unknown (<see cref="Need"/>). Accept and reject are the calls "party.accept" / "party.reject".</summary>
public sealed class PartyDto
{
    public bool Active { get; set; }

    public List<long> Need { get; set; } = [];
}

/// <summary>The targeting plugin: <see cref="Active"/> and its options (the distances, the list, and the centre correction that keeps the target on the enemy nearest to the middle of the screen).</summary>
public sealed class TargetDto
{
    public bool Active { get; set; }

    /// <summary>The skill numbers (all forms) that are played in their sky form also while the player stands on the ground.</summary>
    public List<int> AirSkills { get; set; } = [];

    /// <summary>The skill numbers (all forms) that are played in their ground form also while the player is in the air.</summary>
    public List<int> GroundSkills { get; set; } = [];

    /// <summary>The skill numbers (all forms) that may be played low over the ground, their form left to the game ("높이만").</summary>
    public List<int> HeightSkills { get; set; } = [];

    /// <summary>"공중 반격 후속 끄기": 공중 반격 ends after its hit, without the follow-up (the jump back).</summary>
    public bool NoCounterFollowUp { get; set; }

    /// <summary>How near (meters) an enemy must be to be picked.</summary>
    public int DetectDistance { get; set; } = 14;

    /// <summary>How far (meters) the game keeps a target.</summary>
    public int ReleaseDistance { get; set; } = 14;

    /// <summary>The agent reports the enemies it sees (the window lists them).</summary>
    public bool ShowList { get; set; } = true;

    /// <summary>The report also holds enemies that are not on the screen.</summary>
    public bool ShowOffscreen { get; set; } = true;

    /// <summary>A new target is taken at once when the current one is gone (killed or out of reach).</summary>
    public bool SwitchOnKill { get; set; }

    /// <summary>The agent keeps the target on the enemy nearest to the middle of the screen (the centre correction).</summary>
    public bool CenterFix { get; set; }

    /// <summary>Milliseconds the target is kept while the player attacks and after the last attack before the centre correction may change it.</summary>
    public int HoldMs { get; set; } = 3000;

    /// <summary>The aim point's height above the middle of the screen, in percent of the screen height.</summary>
    public int AimHeightPercent { get; set; } = 10;

    /// <summary>The aim point is drawn on the screen (a red cross).</summary>
    public bool ShowAim { get; set; }

    /// <summary>The main switch: enemies are taken inside the acquire area round the aim point (within the distances) and let go outside the release area (radii in pixels on a 1920x1080 screen); the distances at which the game lets go of a target are raised to the chosen distances and the target is locked. Everything else of the targeting depends on it.</summary>
    public bool AreaSelect { get; set; }

    public int AcquirePx { get; set; } = 250;

    public int ReleasePx { get; set; } = 400;

    /// <summary>The two areas are drawn as circles.</summary>
    public bool ShowCircles { get; set; }

    /// <summary>The game's own lock key locks the enemy nearest to the aim point.</summary>
    public bool ManualAim { get; set; }

    /// <summary>The game's own automatic choice of a target is switched off (while the areas are on).</summary>
    public bool BlockGameAuto { get; set; }
    /// <summary>Pixels another enemy must be nearer to the centre before the centre correction switches to it.</summary>
    public int SwitchMargin { get; set; } = 20;
}

/// <summary>The skills to repeat while held (game skill ids) and the interval between two repeats in milliseconds.</summary>
public sealed class RepeatDto
{
    public const int DefaultInterval = 100;

    /// <summary>The plugin is loaded: the agent watches the skill keys. False: it does nothing.</summary>
    public bool Active { get; set; }

    public List<int> Skills { get; set; } = [];

    public int IntervalMs { get; set; } = DefaultInterval;

    /// <summary>The pre-input: a repeat the game turned down is tried again at the next frame instead of one interval later (for an interval and a frame after each input, so while the key is held).</summary>
    public bool Early { get; set; } = true;

    /// <summary>The conditional rules of skills ("조건부 발동"), each "D:a1,a2": while the condition skill D shows in a slot and can be used, a press of one of the skills A goes out as D.</summary>
    public List<string> Rules { get; set; } = [];

    /// <summary>The conditional rules of buffs, each "B:N:d1,d2:a1,a2": while the player's own character has the buff B (its table id) with at least N stacks, a press of one of the skills A goes out as the first of the skills D (in their order) that shows in a slot and can be used.</summary>
    public List<string> BuffRules { get; set; } = [];
}

/// <summary>Normalized (0..1) rectangle on the 1920x1080 reference canvas, plus window state.</summary>
public sealed class LayoutDto
{
    public double X { get; set; }

    public double Y { get; set; }

    public double W { get; set; }

    public double H { get; set; }

    public int Opacity { get; set; } = 90;

    public bool Collapsed { get; set; }

    /// <summary>The title and the buttons of the window are hidden (only its content is drawn).</summary>
    public bool HeaderHidden { get; set; }

    /// <summary>The window is not drawn at all (state "숨김" of the system window): the plugin stays loaded and keeps working.</summary>
    public bool WindowHidden { get; set; }

    /// <summary>Chat windows: which channels are shown, one bit each (local, world, guild, whisper, party, newbie). All on = 63.</summary>
    public int Channels { get; set; } = 63;

    public LayoutDto Copy() => new() { X = X, Y = Y, W = W, H = H, Opacity = Opacity, Collapsed = Collapsed, HeaderHidden = HeaderHidden, WindowHidden = WindowHidden, Channels = Channels };
}

public sealed class WindowDto
{
    public string Id { get; set; } = "";

    /// <summary>True: the window is as in the snapshot before and only its id is sent (<see cref="ProtocolJson.Resolve"/>); null in a whole window.</summary>
    public bool? Same { get; set; }

    public string Title { get; set; } = "";

    public LayoutDto Layout { get; set; } = new();

    public List<WidgetDto> Widgets { get; set; } = [];

    public List<FrameButtonDto> FrameButtons { get; set; } = [];

    public List<SettingDto> Settings { get; set; } = [];

    /// <summary>The plugin keeps fight records (the in-game settings window then has a records tab).</summary>
    public bool HasRecords { get; set; }

    /// <summary>Drawn without header, background and buttons: only the icons and one small corner handle (drag = move, click = settings).</summary>
    public bool Bare { get; set; }

    /// <summary>Where this plugin's in-game settings window goes (stored like any window layout).</summary>
    public LayoutDto SettingsLayout { get; set; } = new();
}

public static class WidgetKind
{
    public const string Label = "label";
    public const string Meter = "meter";
    public const string List = "list";
    public const string Chat = "chat";
    public const string Icons = "icons";
    public const string Editor = "editor";
    public const string Stepper = "stepper"; // Title = the label, Text = the value; the buttons send Press "step:<id>:-1" / "step:<id>:1"
    public const string Form = "form"; // WidgetDto.Form; a typed number sends Press "form:<id>:<box key>" with Value = the number, the button Press "form:<id>:action"
}

/// <summary>A number box of a form (typed with a keypad in the window).</summary>
public sealed class FormFieldDto
{
    public string Key { get; set; } = "";

    public string Label { get; set; } = "";

    public string Value { get; set; } = "";

    public bool Locked { get; set; }
}

/// <summary>A form in the window of a plugin: head line, number boxes, progress bar, state line and one button (see the plugin side FormView).</summary>
public sealed class FormDto
{
    public string Title { get; set; } = "";

    public string Note { get; set; } = "";

    public List<FormFieldDto> Fields { get; set; } = [];

    /// <summary>0..1000 (per mille) of the bar; -1: no bar.</summary>
    public int Progress { get; set; } = -1;

    public string ProgressText { get; set; } = "";

    public string ProgressColor { get; set; } = "";

    public string State { get; set; } = "";

    public string StateColor { get; set; } = "";

    public string Detail { get; set; } = "";

    public string Action { get; set; } = "";

    public bool ActionStops { get; set; }

    /// <summary>Tabs above the form (fewer than two: none); a press sends Press "form:&lt;id&gt;:tab" with the index.</summary>
    public List<string> Tabs { get; set; } = [];

    public int Tab { get; set; }

    /// <summary>A big count-down: when it ends (Unix ms of the service's PC; 0: none). The agent counts it down every second.</summary>
    public long TimerEndsAtMs { get; set; }

    public string TimerLabel { get; set; } = "";

    public string TimerNote { get; set; } = "";

    public List<FormRowDto> Rows { get; set; } = [];

    public string RowsEmpty { get; set; } = "";

    /// <summary>The look of the list rows: the height of a row, the room between two rows (-1: the form's own) and the size of the name; 0 = the form's own.</summary>
    public int RowHeight { get; set; }

    public int RowGap { get; set; } = -1;

    public int RowFont { get; set; }
}

/// <summary>A small text under the name of a form row.</summary>
public sealed class FormTagDto
{
    public string Label { get; set; } = "";

    public string Value { get; set; } = "";

    public string Color { get; set; } = "";
}

/// <summary>A row of the list of a form: dot, name, tags, a number box (Field = its key) and a switch (0 none, 1 on, 2 off; a press sends Press "form:&lt;id&gt;:switch:&lt;key&gt;").</summary>
public sealed class FormRowDto
{
    public string Key { get; set; } = "";

    public string Name { get; set; } = "";

    public string Mark { get; set; } = "";

    public List<FormTagDto> Tags { get; set; } = [];

    public string Field { get; set; } = "";

    public string FieldLabel { get; set; } = "";

    public string FieldValue { get; set; } = "";

    public int Switch { get; set; }
}

public sealed class WidgetDto
{
    public string Kind { get; set; } = "";

    public string Id { get; set; } = "";

    public string Title { get; set; } = "";

    public string Text { get; set; } = "";

    public string Empty { get; set; } = "";

    public int RowHeight { get; set; }

    public int TextSize { get; set; }

    public int LineGap { get; set; }

    /// <summary>Footer of a combat meter: the current place (map, channel, coordinates) and the fight clock.</summary>
    public string Place { get; set; } = "";

    public string Elapsed { get; set; } = "";

    public List<RowDto> Rows { get; set; } = [];

    /// <summary>List widget: its rows are not in <see cref="Rows"/> but come as <see cref="MessageType.Rows"/> messages (all once, then only what changed).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RowFeed { get; set; }

    /// <summary>Not filled for chat widgets in the <see cref="MessageType.Ui"/> snapshot: their lines come as <see cref="MessageType.Chat"/> messages.</summary>
    public List<ChatLineDto> Lines { get; set; } = [];

    /// <summary>The world chat channel the game is on (0 = not known yet); only its world lines are sent.</summary>
    public int WorldChannel { get; set; }

    /// <summary>Icons widget: the diameter of one icon in reference pixels (0 = default).</summary>
    public int IconSize { get; set; }

    /// <summary>Icons widget: the icons stand in a column (one per row) instead of a row.</summary>
    public bool IconsVertical { get; set; }

    /// <summary>Icons widget: drawn as a pressable list (name and on/off at the end of each row); a press sends "icon:&lt;key&gt;".</summary>
    public bool IconsClickable { get; set; }

    /// <summary>Icons widget: every row has a delete button; a press sends "icon-remove:&lt;key&gt;".</summary>
    public bool IconsRemovable { get; set; }

    /// <summary>Icons widget (pressable list): the space between two rows in reference pixels (-1 = default).</summary>
    public int IconGap { get; set; } = -1;

    /// <summary>Icons widget (list in columns): the text size of the column titles (0 = default).</summary>
    public int HeaderSize { get; set; }

    /// <summary>Icons widget (list in columns): a short text at the right end of the title row.</summary>
    public string Badge { get; set; } = "";

    public List<IconDto> Icons { get; set; } = [];

    public List<EditRowDto> EditRows { get; set; } = [];

    public List<CandidateDto> Candidates { get; set; } = [];

    /// <summary>The words of an editor widget that are not the buff tracker's: the title above the candidates, the line when there are none and the title of the number pad (empty: the buff tracker's).</summary>
    public string CandidatesTitle { get; set; } = "";

    public string CandidatesEmpty { get; set; } = "";

    public string KeypadTitle { get; set; } = "";

    /// <summary>The form of a form widget (null for the other kinds).</summary>
    public FormDto? Form { get; set; }
}

/// <summary>One round icon. No remaining seconds are sent: the agent counts from EndsAtMs (the PC clock of the service) every frame, so a running buff does not change the snapshot.</summary>
public sealed class IconDto
{
    public string Key { get; set; } = "";

    public string Name { get; set; } = "";

    public string Image { get; set; } = "";

    /// <summary>Text in the middle of the icon (shown when no time is counted).</summary>
    public string Text { get; set; } = "";

    /// <summary>Text in the lower right corner (the stacks).</summary>
    public string Corner { get; set; } = "";

    public long EndsAtMs { get; set; }

    public long TotalMs { get; set; }

    public bool ShowTime { get; set; }

    /// <summary>none, ring (empties with the time) or ring-reverse (fills with the time).</summary>
    public string Gauge { get; set; } = "none";

    public int Color { get; set; }

    /// <summary>A second, outer ring (the other time of a combined icon): when it ends and its whole length, like <see cref="EndsAtMs"/>; <see cref="OuterColor"/> is 0 when the icon has no outer ring.</summary>
    public long OuterEndsAtMs { get; set; }

    public long OuterTotalMs { get; set; }

    public int OuterColor { get; set; }

    public bool Dim { get; set; }

    /// <summary>How opaque the whole icon is (percent); the time and the stacks have their own.</summary>
    public int Alpha { get; set; } = 100;

    public int TimeAlpha { get; set; } = 100;

    public int StacksAlpha { get; set; } = 100;

    /// <summary>The text at the end of a row of a pressable list (rich text); empty: the usual "켜짐"/"꺼짐" by <see cref="Dim"/>.</summary>
    public string State { get; set; } = "";

    /// <summary>The column of a pressable list the row stands in (rich text, shown above the column); empty: one column.</summary>
    public string Group { get; set; } = "";
}

public sealed class EditFieldDto
{
    public string Name { get; set; } = "";

    public string Label { get; set; } = "";

    public string Value { get; set; } = "";

    public bool Toggle { get; set; }

    /// <summary>The field is a number with ▼ / ▲ beside it (they send "field:&lt;name&gt;:down" / "field:&lt;name&gt;:up").</summary>
    public bool Stepper { get; set; }

    /// <summary>How many places of a row with a name the field covers (1: one place).</summary>
    public int Span { get; set; } = 1;

    /// <summary>A picture before the caption of the button or chip ("tex:..." / "file:..."); empty: none.</summary>
    public string Image { get; set; } = "";
}

public sealed class EditChoiceDto
{
    public string Key { get; set; } = "";

    public string Name { get; set; } = "";

    public string Image { get; set; } = "";

    public bool On { get; set; }

    /// <summary>The checklist of the row the line belongs to (opened by the field "choices:&lt;group&gt;"); empty: the one opened by the field "choices".</summary>
    public string Group { get; set; } = "";

    /// <summary>The place of a checked line in the order of its group (1 first); 0: the group has no order. A line with a place shows its number and up / down buttons.</summary>
    public int Order { get; set; }
}

public sealed class EditRowDto
{
    /// <summary>The checklist the window opens under the row (empty: the row has none).</summary>
    public List<EditChoiceDto> Choices { get; set; } = [];

    public string Key { get; set; } = "";

    public string Name { get; set; } = "";

    public string Image { get; set; } = "";

    public List<EditFieldDto> Fields { get; set; } = [];

    /// <summary>The on/off switch of the row left of its delete button: 0 none, 1 on, 2 off (kept but not used; the row is drawn dimmed). Pressing it sends the op "toggle".</summary>
    public int Switch { get; set; }

    /// <summary>The row belongs to the row above it (drawn moved in under it, without arrows of its own).</summary>
    public bool Child { get; set; }
}

public sealed class CandidateDto
{
    public string Key { get; set; } = "";

    public string Name { get; set; } = "";

    public string Image { get; set; } = "";

    public string Detail { get; set; } = "";
}

/// <summary>
/// One row of a meter or list. Values left at their default (0, false, empty) are not written, so a plain row stays small on the pipe;
/// the side that reads it gets the same defaults back.
/// </summary>
public sealed class RowDto
{
    const JsonIgnoreCondition Zero = JsonIgnoreCondition.WhenWritingDefault;

    /// <summary>Who the row stands for in a list whose rows come apart from the snapshot (<see cref="WidgetDto.RowFeed"/>): the same thing keeps the same key.</summary>
    [JsonIgnore]
    public string Key { get; set; } = "";

    [JsonIgnore]
    public string Rank { get; set; } = "";

    public string Name { get; set; } = "";

    [JsonIgnore]
    public string Value { get; set; } = "";

    [JsonIgnore(Condition = Zero)]
    public double Bar { get; set; }

    [JsonIgnore(Condition = Zero)]
    public bool Dead { get; set; }

    [JsonIgnore(Condition = Zero)]
    public int BarColor { get; set; }

    [JsonIgnore(Condition = Zero)]
    public int TextColor { get; set; }

    [JsonIgnore(Condition = Zero)]
    public int IconColor { get; set; }

    [JsonIgnore(Condition = Zero)]
    public int ProfessionId { get; set; }

    /// <summary>The height of this row (0: the height of the list).</summary>
    [JsonIgnore(Condition = Zero)]
    public int Height { get; set; }

    [JsonIgnore(Condition = Zero)]
    public int BackColor { get; set; }

    [JsonIgnore(Condition = Zero)]
    public int BackOpacity { get; set; }

    [JsonIgnore(Condition = Zero)]
    public int FillOpacity { get; set; }

    [JsonIgnore(Condition = Zero)]
    public int StripeColor { get; set; }

    [JsonIgnore]
    public int Gap { get; set; } = -1;

    [JsonIgnore(Condition = Zero)]
    public bool RichName { get; set; }

    /// <summary>Not empty: the value stands in a column as wide as this text, from the column's left edge (the values of all rows line up); empty: right-aligned, as wide as itself.</summary>
    [JsonIgnore]
    public string ValueColumn { get; set; } = "";

    /// <summary>The name is never cut with "...": smaller letters (down to about two thirds of the size) and up to two lines.</summary>
    [JsonIgnore(Condition = Zero)]
    public bool FitName { get; set; }

    /// <summary>The whole row is drawn see-through (about 40%).</summary>
    [JsonIgnore(Condition = Zero)]
    public bool Faded { get; set; }

    /// <summary>Not null: a place (x, y, z) the value tells the way to; the game writes the value again from where the player stands (<see cref="LiveDistance"/>).</summary>
    public List<double>? Live { get; set; }

    [JsonIgnore(Condition = Zero)]
    public bool Cuisine { get; set; }

    [JsonIgnore(Condition = Zero)]
    public bool Syrup { get; set; }

    /// <summary>What the cuisine / syrup buff does (shown when the cursor rests on its icon).</summary>
    [JsonIgnore]
    public string CuisineEffect { get; set; } = "";

    [JsonIgnore]
    public string SyrupEffect { get; set; } = "";

    [JsonIgnore]
    public List<ImagineDto> Imagines { get; set; } = [];

    /// <summary>Buttons at the right end of the row; a press sends "row:&lt;key&gt;".</summary>
    [JsonIgnore]
    public List<RowActionDto> Actions { get; set; } = [];

    // ---- what goes on the pipe for the values above whose default is not the type's own (empty text, empty list, -1): left out while they hold it

    [JsonPropertyName("key"), EditorBrowsable(EditorBrowsableState.Never)]
    public string? KeyJson { get => Empty(Key); set => Key = value ?? ""; }

    [JsonPropertyName("rank"), EditorBrowsable(EditorBrowsableState.Never)]
    public string? RankJson { get => Empty(Rank); set => Rank = value ?? ""; }

    [JsonPropertyName("value"), EditorBrowsable(EditorBrowsableState.Never)]
    public string? ValueJson { get => Empty(Value); set => Value = value ?? ""; }

    [JsonPropertyName("gap"), EditorBrowsable(EditorBrowsableState.Never)]
    public int? GapJson { get => Gap == -1 ? null : Gap; set => Gap = value ?? -1; }

    [JsonPropertyName("valueColumn"), EditorBrowsable(EditorBrowsableState.Never)]
    public string? ValueColumnJson { get => Empty(ValueColumn); set => ValueColumn = value ?? ""; }

    [JsonPropertyName("cuisineEffect"), EditorBrowsable(EditorBrowsableState.Never)]
    public string? CuisineEffectJson { get => Empty(CuisineEffect); set => CuisineEffect = value ?? ""; }

    [JsonPropertyName("syrupEffect"), EditorBrowsable(EditorBrowsableState.Never)]
    public string? SyrupEffectJson { get => Empty(SyrupEffect); set => SyrupEffect = value ?? ""; }

    [JsonPropertyName("imagines"), EditorBrowsable(EditorBrowsableState.Never)]
    public List<ImagineDto>? ImaginesJson { get => Imagines.Count == 0 ? null : Imagines; set => Imagines = value ?? []; }

    [JsonPropertyName("actions"), EditorBrowsable(EditorBrowsableState.Never)]
    public List<RowActionDto>? ActionsJson { get => Actions.Count == 0 ? null : Actions; set => Actions = value ?? []; }

    static string? Empty(string? text) => string.IsNullOrEmpty(text) ? null : text;
}

public sealed class RowActionDto
{
    public string Label { get; set; } = "";

    public string Key { get; set; } = "";

    public int Color { get; set; }

    /// <summary>"check" or "cross": drawn on the button instead of the label; empty = the label is the button's text.</summary>
    public string Icon { get; set; } = "";
}

public sealed class ImagineDto
{
    public string Name { get; set; } = "";

    public int Tier { get; set; }

    public string Icon { get; set; } = "";
}

public sealed class ChatLineDto
{
    public long Id { get; set; }

    public string Channel { get; set; } = "";

    public string Name { get; set; } = "";

    public string Text { get; set; } = "";

    /// <summary>Romaji line for Japanese text (empty when none).</summary>
    public string Roman { get; set; } = "";

    /// <summary>Korean translation (empty when none yet).</summary>
    public string Translation { get; set; } = "";

    /// <summary>The world channel number of a world line (0 = not a world line or not known).</summary>
    public int World { get; set; }

    /// <summary>When it was said, "HH:mm" (local time).</summary>
    public string Time { get; set; } = "";

    /// <summary>Items linked in this message (clicking one opens its card).</summary>
    public List<ChatLinkDto> Links { get; set; } = [];

    /// <summary>Said by the player themself: the window shows these lines on the right.</summary>
    public bool Self { get; set; }

    /// <summary>The sender's character id (0 = not known): the game's own card of that character is opened with it.</summary>
    public long CharId { get; set; }

    /// <summary>The game's id of the message inside its channel (0 = not known): the game's own data of the message (an item link's full data) is found with it.</summary>
    public long MsgId { get; set; }
}

public sealed class ChatLinkDto
{
    public int ItemId { get; set; }

    public string Name { get; set; } = "";

    public int Quality { get; set; }

    /// <summary>The text of this link inside <see cref="ChatLineDto.Text"/> ("[이름]"): the window turns it into the clickable part.</summary>
    public string Token { get; set; } = "";

    /// <summary>A shared position, not an item (ItemId is 0): clicking it opens the game's map at that position.</summary>
    public bool Position { get; set; }

    /// <summary>A shared master mode score, not an item (ItemId is 0): clicking it opens the game's window of that score.</summary>
    public bool Master { get; set; }

    /// <summary>Anything else the game makes clickable in a message (ItemId is 0): a click does what the message's own link does in the game.</summary>
    public bool Shared { get; set; }

    /// <summary>With <see cref="Shared"/>, in a notice the game made itself: its number (such a notice has no message id; 0 = a message of the server).</summary>
    public int Notice { get; set; }
}

public sealed class FrameButtonDto
{
    public int Slot { get; set; }

    public string Glyph { get; set; } = "";

    public bool OpensSettings { get; set; }

    public bool OpensPrompt { get; set; }
}

public sealed class SettingDto
{
    /// <summary>How deep the setting hangs under the toggles it depends on (0: it depends on none; 1: on one toggle; 2: on a toggle that depends on another): the settings window sets it in by that many steps and draws a line down its left side for each step.</summary>
    public int Level { get; set; }

    public string Key { get; set; } = "";

    public string Label { get; set; } = "";

    /// <summary>toggle, button, or text (shown read-only in game, edited in the service's settings window).</summary>
    public string Kind { get; set; } = "";

    public string Value { get; set; } = "";

    /// <summary>Range for number settings (Max &gt; Min), edited with - / + in game.</summary>
    public int Min { get; set; }

    public int Max { get; set; }

    /// <summary>How far one press of - / + moves a number setting (0 = a twentieth of the range).</summary>
    public int Step { get; set; }

    /// <summary>A number setting that is typed with a number keypad in the game (instead of - / +): for big numbers such as an amount or a rate.</summary>
    public bool Keypad { get; set; }

    /// <summary>Fixed choices (for example cpu / gpu); the in-game button cycles through them.</summary>
    public List<string> Choices { get; set; } = [];

    /// <summary>Long free text (shown as a short preview; edited outside the game or reset to the default).</summary>
    public bool Multiline { get; set; }

    public string Default { get; set; } = "";

    /// <summary>For the translation tool row (kind "tool"): a downloaded model exists that the delete button can remove.</summary>
    public bool CanDelete { get; set; }

    /// <summary>For the translation tool row: something is missing (no model, or no translation program) or a download is running, so the download button is shown.</summary>
    public bool CanDownload { get; set; }

    /// <summary>A grey line under the setting (for the translation model: the graphics memory it wants).</summary>
    public string Hint { get; set; } = "";

    /// <summary>The colour of <see cref="Hint"/> ("#RRGGBB"; empty = the usual grey): a live status line (for example "등록됨" in green).</summary>
    public string HintColor { get; set; } = "";

    /// <summary>For a secret (kind "secret", its value already masked): the row has a "등록" button (a press of the setting).</summary>
    public bool CanRegister { get; set; }

    /// <summary>How each of <see cref="Choices"/> reads in the list, in the same order (empty: the choices themselves). The value sent back is always the choice.</summary>
    public List<string> ChoiceLabels { get; set; } = [];

    /// <summary>For a button: its label (empty = "실행").</summary>
    public string ButtonText { get; set; } = "";
}

public sealed class CommandDto
{
    public string Window { get; set; } = "";

    public string Action { get; set; } = "";

    public string Key { get; set; } = "";

    public string Value { get; set; } = "";

    public double X { get; set; }

    public double Y { get; set; }

    public double W { get; set; }

    public double H { get; set; }
}

/// <summary>A decoded game message the agent saw in the game's own network layer (T35). Payload is base64.</summary>
public sealed class NetMessageDto
{
    public ulong Service { get; set; }

    public uint Method { get; set; }

    public bool Outbound { get; set; }

    public string Payload { get; set; } = "";
}

public sealed class GlossDto
{
    public long Id { get; set; }

    public string Channel { get; set; } = "";

    public string Name { get; set; } = "";

    public string Text { get; set; } = "";

    public string Roman { get; set; } = "";

    public string Translation { get; set; } = "";
}

public sealed class RecordHeadDto
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Started { get; set; } = "";

    public bool Current { get; set; }

    /// <summary>Why the fight ended ("보스 처치", "직접 초기화"...), empty while it is going on.</summary>
    public string EndReason { get; set; } = "";

    /// <summary>The time the meter showed for the fight ("12:34"), empty when it is not known.</summary>
    public string Elapsed { get; set; } = "";
}

public sealed class RecordDto
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Started { get; set; } = "";

    public string EndReason { get; set; } = "";

    /// <summary>The same time as in the list.</summary>
    public string Elapsed { get; set; } = "";

    public long TotalDamage { get; set; }

    public double Seconds { get; set; }

    public List<RecordPlayerDto> Players { get; set; } = [];

    /// <summary>What each buff does, by buff name (sent once per record; the buff events only carry the name).</summary>
    public List<BuffInfoDto> BuffInfo { get; set; } = [];
}

public sealed class BuffInfoDto
{
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";
}

public sealed class RecordSampleDto
{
    public int Second { get; set; }

    public double PerSecond { get; set; }
}

public sealed class RecordBuffDto
{
    public int Second { get; set; }

    public string Name { get; set; } = "";

    public bool Active { get; set; }

    public int Id { get; set; }

    public double Duration { get; set; }

    public double Cooldown { get; set; }

    public int Stacks { get; set; }
}

public sealed class RecordPlayerDto
{
    public long CharId { get; set; }

    /// <summary>The game's id of the message inside its channel (0 = not known): the game's own data of the message (an item link's full data) is found with it.</summary>
    public long MsgId { get; set; }

    public string Name { get; set; } = "";

    public bool Self { get; set; }

    public string Profession { get; set; } = "";

    public long FightPoint { get; set; }

    public long Total { get; set; }

    public double PerSecond { get; set; }

    public double Share { get; set; }

    /// <summary>Bar length against the first place (1 = the one who did the most), like the meter rows.</summary>
    public double Bar { get; set; }

    /// <summary>Bar colour of the job (0xRRGGBB), the same as in the meter.</summary>
    public int BarColor { get; set; }

    /// <summary>Season strength shown after the power (power+season), like the meter.</summary>
    public int SeasonStrength { get; set; }

    /// <summary>True for the one who attacked first in that fight (marked with a flag).</summary>
    public bool FirstAttacker { get; set; }

    /// <summary>The imagines worn in that fight (at most two), shown like in the meter.</summary>
    public List<ImagineDto> Imagines { get; set; } = [];

    /// <summary>Name colour like the meter (0xRRGGBB): self green, Far Sea light blue, the Far Sea light red; 0 = default.</summary>
    public int TextColor { get; set; }

    public bool Cuisine { get; set; }

    public bool Syrup { get; set; }

    /// <summary>What the cuisine / syrup buff of that fight did (shown when the cursor rests on its icon).</summary>
    public string CuisineEffect { get; set; } = "";

    public string SyrupEffect { get; set; } = "";

    /// <summary>Damage per second over the fight, thinned out to at most RecordMapper.MaxSamples points.</summary>
    public List<RecordSampleDto> Samples { get; set; } = [];

    /// <summary>Every buff start and end of this player, in the order they happened.</summary>
    public List<RecordBuffDto> Buffs { get; set; } = [];

    public List<RecordSkillDto> Skills { get; set; } = [];
}

public sealed class RecordSkillDto
{
    public string Name { get; set; } = "";

    public long Damage { get; set; }

    public int Hits { get; set; }

    public int Crits { get; set; }

    public int Luckies { get; set; }

    public int Id { get; set; }
}
