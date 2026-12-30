using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using StarOverlay.Core.Mods;
using StarOverlay.Framework;
using StarOverlay.Ingame.Protocol;

namespace StarOverlay.Game.Ingame;

/// <summary>What the service needs from its surroundings (plugin host, plugin folders, windows it may open).</summary>
public interface IIngameHooks
{
    PluginHost Host { get; }

    /// <summary>All plugin folders (enabled and disabled) for the "system" window.</summary>
    IReadOnlyList<PluginFolder> Plugins();

    void SetPluginEnabled(string pluginId, bool enabled);

    void OpenSettings(string pluginId);

    void OpenPrompt();

    /// <summary>Opens the small window a secret setting (an API key) is typed in; the game never sees it.</summary>
    void OpenSecret(PluginSetting setting);

    /// <summary>Puts text on the Windows clipboard (a chat message the user chose to copy).</summary>
    void CopyText(string text);

    /// <summary>Romaji and Korean translation for a Japanese chat line (empty strings when none). <paramref name="request"/>: a line without a translation yet is sent to the translator (only the lines the chat window shows).</summary>
    (string Roman, string Translation) Gloss(ChatLineView line, bool request);
}

/// <summary>
/// Turns the plugin host's registrations (labels, meters, chats, buttons, settings) into the snapshot the agent draws.
/// The plugin API is unchanged: plugins register into <see cref="PluginHost"/> exactly as before.
/// </summary>
/// <summary>The messages each chat window shows on the screen now (by line id), as the in-game window reported them: only these are sent to the translator.</summary>
public static class ChatSeen
{
    static readonly object Gate = new();
    static readonly Dictionary<string, HashSet<long>> Windows = new(StringComparer.Ordinal);

    public static void Set(string window, IEnumerable<long> ids)
    {
        lock (Gate) Windows[window] = ids.ToHashSet();
    }

    public static IReadOnlySet<long> Of(string window)
    {
        lock (Gate) return Windows.TryGetValue(window, out var ids) ? ids : new HashSet<long>();
    }

    /// <summary>The in-game side went away (the game closed or reconnects): no window shows anything until it reports again.</summary>
    public static void Clear()
    {
        lock (Gate) Windows.Clear();
    }
}

public sealed class UiSnapshotBuilder(IIngameHooks hooks, LayoutStore layouts)
{
    public const string RootWindowId = "root";

    /// <summary>The in-game settings window of a plugin is stored under "&lt;plugin id&gt;:settings".</summary>
    public const string SettingsSuffix = ":settings";
    const string TranslationModelKey = "translate-model";
    const string ToolDeleteKey = "translate-delete";
    const string ToolDownloadKey = "translate-download";

    /// <summary>
    /// The snapshot of every window. Chat widgets carry their values but no lines: with <paramref name="chats"/> the lines of the chats whose window is
    /// shown are put there (translated as <see cref="ChatSeen"/> says), for <see cref="ChatFeed"/>; without it they are not read at all. Lists that send their
    /// rows by changes (<see cref="IUiRegistry.FeedList"/>) likewise carry no rows: with <paramref name="feeds"/> those of the windows shown are put there, for <see cref="RowFeed"/>.
    /// </summary>
    public List<WindowDto> Build(List<ChatSource>? chats = null, List<RowSource>? feeds = null)
    {
        var host = hooks.Host;
        var windows = new List<WindowDto>();
        windows.Add(Root(windows.Count));

        var ids = new List<string>();
        void Note(string id)
        {
            if (!ids.Contains(id)) ids.Add(id);
        }

        foreach (var panel in host.Panels) Note(panel.PluginId);
        foreach (var meter in host.Meters) Note(meter.PluginId);
        foreach (var chat in host.Chats) Note(chat.PluginId);
        foreach (var icons in host.Icons) Note(icons.PluginId);
        foreach (var stepper in host.Steppers) Note(stepper.PluginId);
        foreach (var form in host.Forms) Note(form.PluginId);
        foreach (var editor in host.Editors) Note(editor.PluginId);
        foreach (var button in host.FrameButtons) Note(button.PluginId);
        foreach (var setting in host.Settings) Note(setting.PluginId);

        foreach (var id in ids)
        {
            var window = new WindowDto { Id = id, Title = DisplayName(id) };
            foreach (var panel in host.Panels.Where(p => p.PluginId == id))
            {
                window.Widgets.Add(new WidgetDto { Kind = WidgetKind.Label, Id = panel.Id, Title = panel.Title, Text = Safe(panel.Text) });
                if (window.Title == DisplayName(id) && panel.Title.Length > 0) window.Title = panel.Title;
            }

            foreach (var stepper in host.Steppers.Where(s => s.PluginId == id))
                window.Widgets.Add(new WidgetDto { Kind = WidgetKind.Stepper, Id = stepper.Id, Title = stepper.Label, Text = Safe(stepper.Value) });

            foreach (var form in host.Forms.Where(f => f.PluginId == id))
                if (ToForm(form.Form) is { } dto) window.Widgets.Add(new WidgetDto { Kind = WidgetKind.Form, Id = form.Id, Form = dto });

            var windowFeeds = new List<(WidgetDto Widget, PluginMeter Meter)>();
            foreach (var meter in host.Meters.Where(m => m.PluginId == id))
            {
                var widget = new WidgetDto
                {
                    Kind = meter.Combat ? WidgetKind.Meter : WidgetKind.List,
                    Id = meter.Id,
                    Empty = meter.Empty ?? "",
                    RowHeight = Safe(meter.RowHeight, 0),
                    TextSize = Safe(meter.TextSize, 0),
                };
                if (meter.Combat)
                {
                    widget.Place = LiveCombat.Place.Length == 0 ? "위치 확인 중" : LiveCombat.Place;
                    widget.Elapsed = FormatElapsed(DateTime.UtcNow - LiveCombat.Started);
                }

                if (meter.Feed != null && !meter.Combat)
                {
                    widget.RowFeed = true; // its rows go as "rows" messages: a change in them does not send the snapshot, a change elsewhere does not send them
                    windowFeeds.Add((widget, meter));
                }
                else
                    foreach (var row in Safe(meter.Rows)) widget.Rows.Add(ToRow(row));
                window.Widgets.Add(widget);
            }

            var windowChats = new List<(WidgetDto Widget, Func<IReadOnlyList<ChatLineView>> Lines)>();
            foreach (var chat in host.Chats.Where(c => c.PluginId == id))
            {
                var widget = new WidgetDto
                {
                    Kind = WidgetKind.Chat,
                    Id = chat.Id,
                    Empty = chat.Empty,
                    TextSize = Safe(chat.TextSize, 0),
                    LineGap = Safe(chat.LineGap, 0),
                    WorldChannel = LiveChat.WorldChannel,
                };
                windowChats.Add((widget, chat.Lines));
                window.Widgets.Add(widget);
            }

            foreach (var icons in host.Icons.Where(i => i.PluginId == id))
            {
                var widget = new WidgetDto { Kind = WidgetKind.Icons, Id = icons.Id, IconSize = Safe(icons.Size, 0), IconsVertical = SafeFlag(icons.Vertical), IconsClickable = icons.Click != null, IconsRemovable = icons.Remove != null, IconGap = Safe(icons.Gap, -1), HeaderSize = Safe(icons.HeaderSize, 0), Badge = icons.Badge == null ? "" : Safe(icons.Badge) };
                foreach (var icon in Safe(icons.Icons))
                    widget.Icons.Add(new IconDto
                    {
                        Key = icon.Key,
                        Name = icon.Name,
                        Image = icon.Image,
                        Text = icon.Center,
                        Corner = icon.Corner,
                        EndsAtMs = icon.EndsAtMs,
                        TotalMs = icon.TotalMs,
                        ShowTime = icon.ShowTime,
                        Gauge = icon.Gauge,
                        Color = icon.Color,
                        Dim = icon.Dim,
                        Alpha = icon.Alpha,
                        TimeAlpha = icon.TimeAlpha,
                        StacksAlpha = icon.StacksAlpha,
                        OuterEndsAtMs = icon.OuterEndsAtMs,
                        OuterTotalMs = icon.OuterTotalMs,
                        OuterColor = icon.OuterColor,
                        State = icon.State,
                        Group = icon.Group,
                    });
                window.Widgets.Add(widget);
            }

            foreach (var editor in host.Editors.Where(e => e.PluginId == id))
            {
                var widget = new WidgetDto { Kind = WidgetKind.Editor, Id = editor.Id, Title = editor.Title, CandidatesTitle = editor.CandidatesTitle, CandidatesEmpty = editor.CandidatesEmpty, KeypadTitle = editor.KeypadTitle, Text = editor.Hint };
                foreach (var row in Safe(editor.Rows))
                    widget.EditRows.Add(new EditRowDto
                    {
                        Key = row.Key,
                        Name = row.Name,
                        Image = row.Image,
                        Fields = row.Fields.Select(f => new EditFieldDto { Name = f.Name, Label = f.Label, Value = f.Value, Toggle = f.Toggle, Stepper = f.Stepper, Span = f.Span, Image = f.Image }).ToList(),
                        Switch = row.On switch { true => 1, false => 2, null => 0 },
                        Child = row.Child,
                        Choices = (row.Choices ?? []).Select(c => new EditChoiceDto { Key = c.Key, Name = c.Name, Image = c.Image, On = c.On, Group = c.Group, Order = c.Order }).ToList(),
                    });
                foreach (var candidate in Safe(editor.Candidates))
                    widget.Candidates.Add(new CandidateDto { Key = candidate.Key, Name = candidate.Name, Image = candidate.Image, Detail = candidate.Detail });
                window.Widgets.Add(widget);
            }

            // a window with a list of enemies or applicants and a list of icons shows the icons above (they are the window's header; no other plugin has both)
            var iconWidgets = window.Widgets.Where(w => w.Kind == WidgetKind.Icons).ToList();
            if (iconWidgets.Count > 0 && window.Widgets.Any(w => w.Kind is WidgetKind.Meter or WidgetKind.List))
            {
                window.Widgets.RemoveAll(iconWidgets.Contains);
                window.Widgets.InsertRange(window.Widgets.FindIndex(w => w.Kind is WidgetKind.Meter or WidgetKind.List), iconWidgets);
            }

            foreach (var button in host.FrameButtons.Where(b => b.PluginId == id).OrderBy(b => b.Slot))
                window.FrameButtons.Add(new FrameButtonDto { Slot = button.Slot, Glyph = button.Glyph, OpensSettings = button.OpensSettings, OpensPrompt = button.OpensPrompt });

            // the translation tool is one row: its status, the download button and the delete button belong together
            foreach (var setting in host.Settings.Where(s => s.PluginId == id && s.Key != ToolDeleteKey && Shown(host, s)))
            {
                var row = SettingRow(setting);
                row.Level = LevelOf(host, setting);
                window.Settings.Add(row);
            }

            window.HasRecords = host.EncounterLogs.Any(log => log.PluginId == id);
            window.SettingsLayout = layouts.Get(id + SettingsSuffix, window.HasRecords
                ? new LayoutDto { X = 0.17, Y = 0.07, W = 0.66, H = 0.85 } // fight records need room for the table, graph, skills and buffs
                : new LayoutDto { X = 0.3, Y = 0.12, W = 0.4, H = 0.72 });

            window.Layout = layouts.Get(id, windows.Count, DefaultWidth(window), DefaultHeight(window));
            // a window that only shows icons (the editor widget lives in its settings window) is drawn bare, with only a small handle, once its
            // top tab is hidden; while it is on, it keeps its top tab so it can be found when no icon is there
            window.Bare = window.Layout.HeaderHidden && window.Widgets.Any(w => w.Kind == WidgetKind.Icons) && window.Widgets.All(w => w.Kind is WidgetKind.Icons or WidgetKind.Editor);
            if (window.Layout.WindowHidden) continue; // "숨김": the plugin works, its window is not sent, so nothing is drawn
            windows.Add(window);
            if (feeds is not null)
                foreach (var (widget, meter) in windowFeeds)
                    feeds.Add(new RowSource(id, widget.Id, Safe(meter.Feed!), FeedRows(Safe(meter.Rows))));
            if (chats is null) continue;
            foreach (var (widget, lines) in windowChats)
                chats.Add(new ChatSource(id, widget.Id, ChatMeta(widget), ChatLines(id, Safe(lines), widget.WorldChannel)));
        }

        return windows;
    }

    /// <summary>The rows of a list sent by changes: a row without a key of its own (none, or one an earlier row has) is keyed by its place.</summary>
    static List<RowDto> FeedRows(IReadOnlyList<MeterRowView> rows)
    {
        var list = new List<RowDto>(rows.Count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = ToRow(rows[i]);
            if (row.Key.Length == 0 || row.Key[0] == '#' || !keys.Add(row.Key))
            {
                row.Key = "#" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                keys.Add(row.Key);
            }

            list.Add(row);
        }

        return list;
    }

    /// <summary>The values of a chat widget other than its lines: when one of them changes, the agent gets all lines again.</summary>
    static string ChatMeta(WidgetDto widget) => widget.Empty + "\u0001" + widget.TextSize + "\u0001" + widget.LineGap + "\u0001" + widget.WorldChannel;

    List<ChatLineDto> ChatLines(string window, IReadOnlyList<ChatLineView> all, int world)
    {
        var lines = VisibleChat(all, world);
        var seen = ChatSeen.Of(window);
        var list = new List<ChatLineDto>(lines.Count);
        foreach (var line in lines)
        {
            var (roman, translation) = line.Notice ? ("", "") : SafeGloss(line, seen.Contains(LineId(line)));
            list.Add(ToChatLine(line, roman, translation));
        }

        return list;
    }

    /// <summary>A fight's time as the meter shows it: m:ss, from an hour on h:mm:ss.</summary>
    internal static string FormatElapsed(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{(int)span.TotalMinutes}:{span.Seconds:00}";
    }

    /// <summary>The window title of a plugin: its name (<see cref="PluginInfo.Name"/>) when the host knows it, else its id.</summary>
    string DisplayName(string pluginId) => DisplayName(pluginId, hooks.Host.NameOf(pluginId));

    /// <summary>
    /// The title for a plugin name: a zero-width space after every "&lt;" keeps the rich text of the window from taking a "&lt;dev&gt;" of a plugin under development
    /// for a tag. Without a name the id is shown.
    /// </summary>
    public static string DisplayName(string pluginId, string? name) =>
        string.IsNullOrWhiteSpace(name) ? pluginId : name.Replace("<", "<​", StringComparison.Ordinal);

    const double RootDefaultWidth = 0.17854167, RootDefaultHeight = 0.16470370;

    WindowDto Root(int index)
    {
        var window = new WindowDto { Id = RootWindowId, Title = "시스템" };
        foreach (var plugin in hooks.Plugins().OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
            window.Settings.Add(new SettingDto { Key = plugin.Id, Label = DisplayName(plugin.Id), Kind = "plugin", Value = !plugin.Enabled ? "off" : layouts.Get(plugin.Id, new LayoutDto()).WindowHidden ? "invisible" : layouts.Get(plugin.Id, new LayoutDto()).HeaderHidden ? "hidden" : "on" });
        if (LiveUpdate.Available)
            window.Settings.Add(new SettingDto { Key = "update", Label = LiveUpdate.Current.Length > 0 ? "새 버전이 있습니다 (v" + LiveUpdate.Current + " → v" + LiveUpdate.Latest + ")" : "새 버전이 있습니다 (v" + LiveUpdate.Latest + ")", Kind = "notice", Value = LiveUpdate.ReleasePage });
        window.Layout = layouts.Get(RootWindowId, index, RootDefaultWidth, RootDefaultHeight); // the size a new player starts with (not stored until the window is moved or resized)
        return window;
    }

    // the translator is optional; its failure must not cost the whole chat window
    (string, string) SafeGloss(ChatLineView line, bool request)
    {
        try
        {
            var (roman, translation) = hooks.Gloss(line, request);
            return (roman ?? "", translation ?? "");
        }
        catch (Exception)
        {
            return ("", "");
        }
    }

    // the size the plugin gave (IUiRegistry.SetDefaultSize), else the common size of the kind of window
    double DefaultWidth(WindowDto window) =>
        hooks.Host.DefaultSizeOf(window.Id) is { } size ? size.Width :
        window.Widgets.Any(w => w.Kind == WidgetKind.Chat) ? 0.26 : window.Widgets.Any(w => w.Kind is WidgetKind.Meter or WidgetKind.List) ? 0.22 : 0.18;

    double DefaultHeight(WindowDto window) =>
        hooks.Host.DefaultSizeOf(window.Id) is { } size ? size.Height :
        window.Widgets.Any(w => w.Kind == WidgetKind.Chat) ? 0.34 : window.Widgets.Any(w => w.Kind is WidgetKind.Meter or WidgetKind.List) ? 0.3 : 0.12;

    static RowDto ToRow(MeterRowView row) => new()
    {
        Key = row.Key ?? "",
        Rank = row.Rank,
        Name = row.Name,
        Value = row.LivePoint is { Length: 3 } ? "" : row.Value, // the game writes it from where the player stands: a value that changes with every step is not sent
        Bar = Math.Clamp(row.Bar, 0, 100) / 100.0, // the plugin gives a percent of the top row; the window draws a 0..1 fill
        Dead = row.Dead,
        BarColor = row.BarColor,
        TextColor = row.TextColor,
        IconColor = row.IconColor,
        ProfessionId = row.ProfessionId,
        Height = Math.Clamp(row.Height, 0, 200),
        BackColor = row.BackColor,
        BackOpacity = Math.Clamp(row.BackOpacity, 0, 100),
        FillOpacity = Math.Clamp(row.FillOpacity, 0, 100),
        StripeColor = row.StripeColor,
        Gap = Math.Clamp(row.Gap, -1, 8),
        RichName = row.RichName,
        ValueColumn = row.ValueColumn ?? "",
        FitName = row.FitName,
        Faded = row.Faded,
        Live = row.LivePoint is { Length: 3 } live ? [Math.Round(live[0], 2), Math.Round(live[1], 2), Math.Round(live[2], 2)] : null,
        Cuisine = row.Cuisine,
        Syrup = row.Syrup,
        CuisineEffect = row.CuisineEffect ?? "",
        SyrupEffect = row.SyrupEffect ?? "",
        Imagines = row.Imagines.Select(i => new ImagineDto { Name = i.Name, Tier = i.Tier, Icon = i.Icon }).ToList(),
        Actions = (row.Actions ?? []).Select(a => new RowActionDto { Label = a.Label, Key = a.Key, Color = a.Color, Icon = a.Icon }).ToList(),
    };

    /// <summary>
    /// The row of a setting. The two rows of the translation model look at its files on the disk (most of the time a snapshot took, ten times a second): while the settings window that
    /// shows them is closed they are made once a second.
    /// </summary>
    SettingDto SettingRow(PluginSetting setting)
    {
        if (setting.Key is not (ToolDownloadKey or TranslationModelKey) || GpuMemory.Watching) return ToSetting(setting);
        var now = Environment.TickCount64;
        if (_modelRows.TryGetValue(setting.Key, out var made) && now - made.At < 1000) return made.Row;
        var row = ToSetting(setting);
        _modelRows[setting.Key] = (now, row);
        return row;
    }

    readonly Dictionary<string, (long At, SettingDto Row)> _modelRows = new(StringComparer.Ordinal); // by the key of the setting (only the chat has these two)

    static SettingDto ToSetting(PluginSetting setting)
    {
        var dto = new SettingDto { Key = setting.Key, Label = setting.Label, Kind = setting.Kind, Value = SettingValue(setting), Default = setting.DefaultValue };
        if (!string.IsNullOrEmpty(setting.Hint)) dto.Hint = setting.Hint;
        if (setting.Status is not null && SafeStatus(setting.Status) is { Text.Length: > 0 } status)
        {
            dto.Hint = status.Text;
            dto.HintColor = status.Color;
        }

        if (setting.ButtonLabel is not null) dto.ButtonText = Safe(setting.ButtonLabel);
        if (setting.Kind == "secret")
        {
            dto.CanRegister = setting.Press is not null;
            return dto;
        }

        if (setting.Key == ToolDownloadKey)
        {
            dto.Kind = "tool";
            dto.Label = "번역 도구";
            dto.Value = TranslationModel.StatusText(); // live: the download progress
            dto.Default = ToolDeleteKey; // the key of the delete button of the row
            dto.CanDelete = TranslationModel.ChosenModelPresent && !TranslationModel.Downloading; // only the model that is shown can be deleted, not another one that happens to run
            dto.CanDownload = TranslationModel.NeedsDownload; // the tools, and the model that is picked in the model choice (only that one)
            return dto;
        }

        if (setting.Kind != "text") return dto;
        if (setting.Choices is { Count: > 0 })
        {
            dto.Choices = setting.Choices.ToList();
            if (!dto.Choices.Contains(dto.Value)) dto.Value = setting.DefaultValue;
        }
        else if (setting.Key == "translate-device")
        {
            dto.Choices = [TranslationDevice.Cpu, TranslationDevice.Gpu];
        }
        else if (setting.Key == TranslationModelKey)
        {
            // the model files found on this PC and the models that can be downloaded; the picked one is shown (the default one while nothing is picked or here)
            dto.Choices = TranslationModel.ModelChoices().ToList();
            dto.Value = TranslationModel.ChosenModel();
            var gpu = TranslationModel.GpuHintForModel();
            dto.Hint = dto.Hint.Length == 0 ? gpu : gpu.Length == 0 ? dto.Hint : dto.Hint + "\n" + gpu; // the plugin's line for the picked one, then the graphics memory it wants
        }
        else if (setting.Maximum > setting.Minimum)
        {
            dto.Min = setting.Minimum;
            dto.Max = setting.Maximum;
            dto.Step = Math.Max(0, setting.Step);
            dto.Keypad = setting.Step < 0; // a negative step: typed with the number keypad in the game
        }
        else if (setting.Key == "translate-prompt" || dto.Value.Length > 60)
        {
            dto.Multiline = true;
            if (dto.Value.Length > 4000) dto.Value = dto.Value[..4000] + "…";
        }

        if (setting.ChoiceLabel is not null && dto.Choices.Count > 0)
        {
            var label = setting.ChoiceLabel;
            dto.ChoiceLabels = dto.Choices.Select(choice =>
            {
                try
                {
                    var text = label(choice);
                    return string.IsNullOrEmpty(text) ? choice : text;
                }
                catch (Exception)
                {
                    return choice;
                }
            }).ToList();
        }

        return dto;
    }

    /// <summary>How many toggles the setting hangs under (the length of its ShowWhen chain, at most 6); a setting shown for a value of another sits at the level of that one.</summary>
    static int LevelOf(PluginHost host, PluginSetting setting)
    {
        var level = 0;
        var at = setting;
        for (var depth = 0; at.ShowWhen is not null && depth < 8; depth++)
        {
            var parent = host.Settings.FirstOrDefault(s => s.PluginId == at.PluginId && s.Key == at.ShowWhen);
            if (parent is null) break;
            if (at.ShowValues is null) level++; // under a toggle: one step in; for a value: the same level as the setting it follows
            at = parent;
        }

        return Math.Min(level, 6);
    }

    /// <summary>A setting that depends on a toggle is listed only while that toggle is on and is itself listed (a setting of a setting: every toggle up the chain must be on).</summary>
    static bool Shown(PluginHost host, PluginSetting setting, int depth = 0)
    {
        if (setting.ShowWhen is null) return true;
        if (depth > 6) return false; // a chain that loops is not shown
        var parent = host.Settings.FirstOrDefault(s => s.PluginId == setting.PluginId && s.Key == setting.ShowWhen);
        return parent is null || (setting.ShownFor(SettingValue(parent)) && Shown(host, parent, depth + 1));
    }

    static SettingStatus? SafeStatus(Func<SettingStatus?> status)
    {
        try
        {
            return status();
        }
        catch (Exception)
        {
            return null;
        }
    }

    static string SettingValue(PluginSetting setting)
    {
        try
        {
            return setting.Kind == "button" ? "" : setting.Read() ?? setting.DefaultValue;
        }
        catch (Exception)
        {
            return setting.DefaultValue;
        }
    }

    /// <summary>The lines the chat window shows: the world lines of another world channel than the one the game is on are left out.</summary>
    public static IReadOnlyList<ChatLineView> VisibleChat(IReadOnlyList<ChatLineView> lines, int worldChannel) =>
        worldChannel <= 0
            ? lines
            : lines.Where(line => !(line.Channel == LiveChat.WorldChannelName && line.World > 0 && line.World != worldChannel)).ToList();

    public static ChatLineDto ToChatLine(ChatLineView line, string roman, string translation) => new()
    {
        Id = LineId(line),
        Channel = line.Channel,
        Name = line.Name,
        Text = ChatItems.Expand(line),
        Roman = roman,
        Translation = translation,
        World = line.World,
        Time = line.At.ToString("HH:mm"),
        Self = line.Self,
        CharId = line.CharId,
        MsgId = line.MsgId,
        Links = (line.Links ?? []).Select(link =>
        {
            if (link.Place.Length > 0) return new ChatLinkDto { Name = link.Place, Token = ChatItems.Token(link), Position = !link.Master && !link.Shared, Master = link.Master, Shared = link.Shared, Notice = link.Notice };
            var item = ItemBook.Find(link.ItemId);
            return new ChatLinkDto
            {
                ItemId = link.ItemId,
                Name = ItemBook.NameOf(link.ItemId),
                Quality = item?.Quality ?? 0,
                Token = "[" + ItemBook.NameOf(link.ItemId) + "]",
            };
        }).ToList(),
    };

    /// <summary>A stable id for a chat line so the agent can tell new lines from old ones.</summary>
    public static long LineId(ChatLineView line) =>
        LineIds.GetValue(line, view =>
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(view.At.Ticks + "|" + view.Channel + "|" + view.Name + "|" + view.Text));
            return new StrongBox<long>(BitConverter.ToInt64(bytes, 0) & long.MaxValue);
        }).Value;

    // a line (an unchanging record, kept by the chat for as long as it is shown) gets its hash once, not ten times a second
    static readonly ConditionalWeakTable<ChatLineView, StrongBox<long>> LineIds = new();

    // plugin callbacks can throw; one broken plugin must not stop the whole snapshot
    /// <summary>The form a plugin shows now as the message form; null when the plugin failed on it (the widget is left out).</summary>
    static FormDto? ToForm(Func<FormView> form)
    {
        try
        {
            var view = form();
            if (view is null) return null;
            return new FormDto
            {
                Title = view.Title ?? "",
                Note = view.Note ?? "",
                Fields = (view.Fields ?? []).Select(f => new FormFieldDto { Key = f.Key, Label = f.Label, Value = f.Value ?? "", Locked = f.Locked }).ToList(),
                Progress = view.Progress < 0 || double.IsNaN(view.Progress) ? -1 : (int)Math.Round(Math.Clamp(view.Progress, 0, 1) * 1000),
                ProgressText = view.ProgressText ?? "",
                ProgressColor = view.ProgressColor ?? "",
                State = view.State ?? "",
                StateColor = view.StateColor ?? "",
                Detail = view.Detail ?? "",
                Action = view.Action ?? "",
                ActionStops = view.ActionStops,
                Tabs = (view.Tabs ?? []).ToList(),
                Tab = view.Tab,
                TimerEndsAtMs = view.TimerEndsAtMs,
                TimerLabel = view.TimerLabel ?? "",
                TimerNote = view.TimerNote ?? "",
                RowsEmpty = view.RowsEmpty ?? "",
                RowHeight = view.RowHeight,
                RowGap = view.RowGap,
                RowFont = view.RowFont,
                Rows = (view.Rows ?? []).Select(r => new FormRowDto
                {
                    Key = r.Key,
                    Name = r.Name ?? "",
                    Mark = r.Mark ?? "",
                    Tags = (r.Tags ?? []).Select(t => new FormTagDto { Label = t.Label ?? "", Value = t.Value ?? "", Color = t.Color ?? "" }).ToList(),
                    Field = r.Field ?? "",
                    FieldLabel = r.FieldLabel ?? "",
                    FieldValue = r.FieldValue ?? "",
                    Switch = r.On switch { true => 1, false => 2, null => 0 },
                }).ToList(),
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    static string Safe(Func<string> text)
    {
        try
        {
            return text() ?? "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    static bool SafeFlag(Func<bool>? value)
    {
        try
        {
            return value?.Invoke() ?? false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static int Safe(Func<int>? value, int fallback)
    {
        try
        {
            return value?.Invoke() ?? fallback;
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    static IReadOnlyList<T> Safe<T>(Func<IReadOnlyList<T>> items)
    {
        try
        {
            return items() ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }
}
