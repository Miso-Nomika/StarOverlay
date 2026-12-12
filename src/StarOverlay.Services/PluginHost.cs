using System.Reflection;
using System.Text.Json;

namespace StarOverlay.Framework;

public sealed record PluginPanel(string PluginId, string Id, string Title, Func<string> Text);

/// <summary>A row "label  [-] value [+]" inside the window of a plugin: the player steps a value down or up (<paramref name="Step"/> gets -1 or +1).</summary>
public sealed record PluginStepper(string PluginId, string Id, string Label, Func<string> Value, Action<int> Step);

/// <summary>A form inside the window of a plugin (<see cref="FormView"/>); <paramref name="Pressed"/> gets (box key, typed number) or ("action", "").</summary>
public sealed record PluginForm(string PluginId, string Id, Func<FormView> Form, Action<string, string> Pressed);

public sealed record PluginMeter(string PluginId, string Id, Func<IReadOnlyList<MeterRowView>> Rows, Func<int>? RowHeight = null, string? Empty = null, bool Combat = true, Func<int>? TextSize = null, Action<string>? Press = null, Func<string>? Feed = null);

public sealed record PluginChat(string PluginId, string Id, Func<IReadOnlyList<ChatLineView>> Lines, string Empty, Func<int>? TextSize = null, Func<int>? LineGap = null);

public sealed record PluginFrameButton(string PluginId, int Slot, string Glyph, bool OpensSettings, Action? Press, bool OpensPrompt = false);

public sealed record PluginEncounterLog(
    string PluginId,
    string Id,
    Func<IReadOnlyList<EncounterView>> Records,
    Func<string> Folder,
    Func<string, bool>? Delete = null,
    Func<IReadOnlyList<EncounterHead>>? Heads = null,
    Func<string, EncounterView?>? Open = null);

public sealed record PluginIcons(string PluginId, string Id, Func<IReadOnlyList<IconView>> Icons, Func<int>? Size = null, Func<bool>? Vertical = null, Action<string>? Click = null, Action<string>? Remove = null, Func<int>? Gap = null, Func<int>? HeaderSize = null, Func<string>? Badge = null);

public sealed record PluginEditor(
    string PluginId,
    string Id,
    string Title,
    Func<IReadOnlyList<EditRowView>> Rows,
    Func<IReadOnlyList<EditCandidateView>> Candidates,
    Action<EditOp> Changed,
    string CandidatesTitle = "",
    string CandidatesEmpty = "",
    string KeypadTitle = "",
    string Hint = "");

public sealed record PluginLoadError(string DllPath, string Message);

public sealed record PluginSetting(
    string PluginId,
    string Key,
    string Label,
    string Kind,
    string DefaultValue,
    Func<string?> Read,
    Action<string> Write,
    Action? Press = null,
    int Minimum = 0,
    int Maximum = 0,
    IReadOnlyList<string>? Choices = null,
    int Step = 0,
    string? ShowWhen = null, // the key of a toggle of the same plugin: the setting is only shown (and listed) while that toggle is on
    string? Hint = null,     // a line of grey text under the setting (the settings window makes the row taller for it)
    IReadOnlyList<string>? ShowValues = null, // with ShowWhen: shown only while that setting has one of these values (null: while the toggle is on, "true")
    bool ShowUnless = false,  // with ShowValues: shown only while that setting has none of the values
    Func<SettingStatus?>? Status = null, // a live coloured line under the setting (instead of the grey hint while it has text)
    Func<string>? ButtonLabel = null,    // a live label of a button setting's button (null: "실행")
    Func<string, string>? ChoiceLabel = null) // how each choice reads in the list (null: the choice itself)
{
    /// <summary>Whether the setting is shown, given the value of the setting it depends on (<see cref="ShowWhen"/>).</summary>
    public bool ShownFor(string? otherValue) =>
        ShowWhen is null || (ShowValues is null ? otherValue == "true" : ShowValues.Contains(otherValue ?? "", StringComparer.Ordinal) != ShowUnless);
}

public sealed class PluginHost : IDisposable
{
    private readonly List<RunningPlugin> _running = [];
    private List<PluginPanel> _panels = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private readonly List<string> _logs = [];
    private List<PluginSetting> _settings = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private List<PluginMeter> _meters = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private List<PluginChat> _chats = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private List<PluginFrameButton> _frames = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private List<PluginEncounterLog> _encounters = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private List<PluginIcons> _icons = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private List<PluginStepper> _steppers = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private List<PluginEditor> _editors = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private List<PluginForm> _forms = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private Dictionary<string, (double Width, double Height)> _sizes = []; // replaced, never changed in place: the service reads these while a plugin is switched
    private Dictionary<string, string> _names = []; // replaced, never changed in place; kept after a plugin stops (the system window still lists it, switched off)
    private readonly List<PluginLoadError> _errors = [];

    public IReadOnlyList<PluginPanel> Panels => _panels;

    /// <summary>The plugins that run now.</summary>
    public IReadOnlyList<PluginInfo> Plugins => _running.Select(running => running.Instance.Info).ToList();

    /// <summary>The name (<see cref="PluginInfo.Name"/>) of a plugin that runs, ran before or was read with <see cref="ReadNames"/>; null when it is not known.</summary>
    public string? NameOf(string pluginId) => _names.TryGetValue(pluginId, out var name) ? name : null;

    /// <summary>The size the window of a plugin starts with (<see cref="IUiRegistry.SetDefaultSize"/>); null when the plugin gave none.</summary>
    public (double Width, double Height)? DefaultSizeOf(string pluginId) => _sizes.TryGetValue(pluginId, out var size) ? size : null;

    /// <summary>
    /// Learns the names of the plugins in the folders of a directory without running them (the plugins that are switched off are still listed by their name).
    /// </summary>
    public void ReadNames(string pluginsDirectory)
    {
        if (!Directory.Exists(pluginsDirectory)) return;
        foreach (var folder in Directory.GetDirectories(pluginsDirectory))
        foreach (var dll in Directory.GetFiles(folder, "*.dll"))
        {
            try
            {
                if (PluginInspector.TryRead(dll, out var info, out _) && info is not null) RememberName(info);
            }
            catch { /* a broken plugin keeps its id as its name */ }
        }
    }

    private void RememberName(PluginInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.Id) || string.IsNullOrWhiteSpace(info.Name)) return;
        _names = new Dictionary<string, string>(_names) { [info.Id] = info.Name };
    }

    public IReadOnlyList<string> Logs => _logs;

    public IReadOnlyList<PluginLoadError> Errors => _errors;

    public IReadOnlyList<PluginSetting> Settings => _settings;

    public IReadOnlyList<PluginMeter> Meters => _meters;

    public IReadOnlyList<PluginChat> Chats => _chats;

    public IReadOnlyList<PluginIcons> Icons => _icons;

    public IReadOnlyList<PluginStepper> Steppers => _steppers;

    /// <summary>The player pressed the minus (-1) or the plus (+1) of a stepper row; false when the plugin has no such row or failed on it.</summary>
    public bool PressStep(string pluginId, string stepperId, int direction)
    {
        var stepper = _steppers.FirstOrDefault(s => s.PluginId == pluginId && s.Id == stepperId);
        if (stepper == null) return false;
        try
        {
            stepper.Step(direction < 0 ? -1 : 1);
            return true;
        }
        catch (Exception exception)
        {
            _logs.Add($"{pluginId}: step failed: {exception.Message}");
            return false;
        }
    }

    public IReadOnlyList<PluginEditor> Editors => _editors;

    public IReadOnlyList<PluginForm> Forms => _forms;

    /// <summary>The player typed a number into a box of a form (<paramref name="name"/> = its key) or pressed its button ("action"); false when the plugin has no such form or failed on it.</summary>
    public bool PressForm(string pluginId, string formId, string name, string value)
    {
        var form = _forms.FirstOrDefault(f => f.PluginId == pluginId && f.Id == formId);
        if (form == null) return false;
        try
        {
            form.Pressed(name, value);
            return true;
        }
        catch (Exception exception)
        {
            _logs.Add($"{pluginId}: form press failed: {exception.Message}");
            return false;
        }
    }

    /// <summary>The player pressed a button at the end of a list row (<see cref="RowAction.Key"/>) of a plugin that listens (<see cref="IUiRegistry.PressList"/>); false when none does or it failed.</summary>
    public bool PressRow(string pluginId, string key)
    {
        var meter = _meters.FirstOrDefault(m => m.PluginId == pluginId && m.Press != null);
        if (meter == null) return false;
        try
        {
            meter.Press!(key);
            return true;
        }
        catch (Exception exception)
        {
            _logs.Add($"{pluginId}: row press failed: {exception.Message}");
            return false;
        }
    }

    /// <summary>The player pressed the delete button of a row of a plugin that offers one (<c>Remove</c> of its icons).</summary>
    public bool RemoveIcon(string pluginId, string iconKey)
    {
        var icons = _icons.FirstOrDefault(i => i.PluginId == pluginId && i.Remove != null);
        if (icons == null) return false;
        try
        {
            icons.Remove!(iconKey);
            return true;
        }
        catch (Exception exception)
        {
            _logs.Add($"{pluginId}: icon removal failed: {exception.Message}");
            return false;
        }
    }

    /// <summary>The player pressed an icon of a plugin that listens to presses (<c>Click</c> of its icons); false when there is no such icon list or the plugin failed on it.</summary>
    public bool PressIcon(string pluginId, string iconKey)
    {
        var icons = _icons.FirstOrDefault(i => i.PluginId == pluginId && i.Click != null);
        if (icons == null) return false;
        try
        {
            icons.Click!(iconKey);
            return true;
        }
        catch (Exception exception)
        {
            _logs.Add($"{pluginId}: icon press failed: {exception.Message}");
            return false;
        }
    }

    /// <summary>Hands a user edit to the editor widget it came from; false when the plugin has no such editor or the plugin failed on it.</summary>
    public bool ApplyEdit(string pluginId, string editorId, EditOp op)
    {
        var editor = _editors.FirstOrDefault(e => e.PluginId == pluginId && e.Id == editorId);
        if (editor == null) return false;
        try
        {
            editor.Changed(op);
            return true;
        }
        catch (Exception exception)
        {
            _logs.Add($"{pluginId}: edit failed: {exception.Message}");
            return false;
        }
    }

    public IReadOnlyList<PluginFrameButton> FrameButtons => _frames;

    public const int FrameButtonSlots = 2;

    public IReadOnlyList<PluginEncounterLog> EncounterLogs => _encounters;

    /// <summary>Runs a plugin object that is already in memory (tests, embedding). It is unloaded with the host.</summary>
    public void Add(string gameDirectory, IPlugin plugin)
    {
        var context = new HostContext(gameDirectory, plugin.Info.Id, this, "");
        try
        {
            plugin.Load(context);
        }
        catch
        {
            Abandon(plugin, context);
            throw;
        }

        _running.Add(new RunningPlugin(plugin, null, "", context.Game));
        RememberName(plugin.Info);
    }

    /// <summary>
    /// A plugin failed in its Load: it is stopped (whatever it switched on goes off again) and what it registered so far is taken out, unless another
    /// plugin of the same id runs (its parts stay).
    /// </summary>
    private void Abandon(IPlugin plugin, HostContext context)
    {
        try { plugin.Unload(); }
        catch { /* a plugin failure must not block the rest */ }
        GameLink.CancelOwner(context.Game); // its game requests on their way end as cancelled
        var id = plugin.Info.Id;
        if (_running.Any(running => running.Instance.Info.Id == id)) return;
        RemoveParts(new HashSet<string> { id });
    }

    /// <summary>Takes the windows, settings and buttons of these plugins out (each list is replaced, the service may be reading the old one).</summary>
    private void RemoveParts(IReadOnlySet<string> ids)
    {
        _panels = _panels.Where(item => !ids.Contains(item.PluginId)).ToList();
        _steppers = _steppers.Where(item => !ids.Contains(item.PluginId)).ToList();
        _settings = _settings.Where(item => !ids.Contains(item.PluginId)).ToList();
        _meters = _meters.Where(item => !ids.Contains(item.PluginId)).ToList();
        _chats = _chats.Where(item => !ids.Contains(item.PluginId)).ToList();
        _frames = _frames.Where(item => !ids.Contains(item.PluginId)).ToList();
        _encounters = _encounters.Where(item => !ids.Contains(item.PluginId)).ToList();
        _icons = _icons.Where(item => !ids.Contains(item.PluginId)).ToList();
        _editors = _editors.Where(item => !ids.Contains(item.PluginId)).ToList();
        _forms = _forms.Where(item => !ids.Contains(item.PluginId)).ToList();
        _sizes = _sizes.Where(item => !ids.Contains(item.Key)).ToDictionary(item => item.Key, item => item.Value);
    }

    public void LoadDirectory(string gameDirectory, string pluginsDirectory)
    {
        if (!Directory.Exists(pluginsDirectory)) return;

        foreach (var folder in Directory.GetDirectories(pluginsDirectory))
        {
            foreach (var dll in Directory.GetFiles(folder, "*.dll"))
                LoadDll(gameDirectory, dll);
        }
    }

    /// <summary>
    /// Loads the plugin of one folder into the running host; the plugins that run stay as they are (nothing of them is built again, so their records, lists and
    /// timers go on). A plugin that is already running from this folder is left alone.
    /// </summary>
    public void LoadFolder(string gameDirectory, string folder)
    {
        if (!Directory.Exists(folder)) return;
        var name = Path.GetFileName(Path.GetFullPath(folder));
        if (_running.Any(running => running.Folder == name)) return;
        foreach (var dll in Directory.GetFiles(folder, "*.dll"))
            LoadDll(gameDirectory, dll);
    }

    /// <summary>
    /// Stops one plugin (by its folder name or its id) and takes only its parts out of the windows and settings; the other plugins keep running untouched.
    /// False when no such plugin runs.
    /// </summary>
    public bool Unload(string pluginOrFolder)
    {
        var gone = _running.Where(running => running.Folder == pluginOrFolder || running.Instance.Info.Id == pluginOrFolder).ToList();
        if (gone.Count == 0) return false;
        var ids = gone.Select(running => running.Instance.Info.Id).ToHashSet();
        foreach (var running in gone)
        {
            try { running.Instance.Unload(); }
            catch { /* a plugin failure must not block the rest */ }
            GameLink.CancelOwner(running.Game); // only this plugin's game requests on their way end (as cancelled)
            _running.Remove(running);
        }

        RemoveParts(ids);
        foreach (var context in gone.Select(running => running.Context).OfType<PluginLoadContext>().Distinct())
        {
            if (_running.Any(running => ReferenceEquals(running.Context, context))) continue; // another plugin of the same file still runs
            try { context.Unload(); }
            catch { /* collectible unload is best-effort */ }
        }

        return true;
    }

    public void Dispose()
    {
        foreach (var running in _running)
        {
            try { running.Instance.Unload(); }
            catch { /* a plugin failure must not block the rest */ }
            GameLink.CancelOwner(running.Game);
        }

        var contexts = _running.Select(running => running.Context).OfType<PluginLoadContext>().Distinct().ToArray();
        _running.Clear();
        _panels = [];
        _steppers = [];
        _settings = [];
        _meters = [];
        _chats = [];
        _frames = [];
        _icons = [];
        _editors = [];
        _forms = [];
        _sizes = [];
        _logs.Clear();
        _encounters = [];
        foreach (var context in contexts)
        {
            try { context.Unload(); }
            catch { /* collectible unload is best-effort */ }
        }
    }

    private void LoadDll(string gameDirectory, string dllPath)
    {
        var loadContext = new PluginLoadContext(dllPath);
        Assembly assembly;
        try
        {
            assembly = loadContext.LoadFromStream(new MemoryStream(File.ReadAllBytes(dllPath)));
        }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or FileNotFoundException)
        {
            _errors.Add(new PluginLoadError(dllPath, ex.Message));
            loadContext.Unload();
            return;
        }

        var plugins = PluginLoadContext.PluginTypes(assembly);
        if (plugins.Count == 0)
        {
            _errors.Add(new PluginLoadError(dllPath, "IPlugin을 구현한 클래스가 없습니다."));
            loadContext.Unload();
            return;
        }

        foreach (var type in plugins)
        {
            IPlugin? plugin = null;
            HostContext? context = null;
            var loading = false;
            try
            {
                plugin = Activator.CreateInstance(type) as IPlugin;
                if (plugin is null)
                    continue;
                context = new HostContext(gameDirectory, plugin.Info.Id, this, Path.GetDirectoryName(Path.GetFullPath(dllPath)) ?? "");
                loading = true;
                plugin.Load(context);
                loading = false;
                _running.Add(new RunningPlugin(plugin, loadContext, Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(dllPath))) ?? "", context.Game));
                RememberName(plugin.Info);
            }
            catch (Exception ex)
            {
                _errors.Add(new PluginLoadError(dllPath, ex.Message));
                if (loading && plugin is not null && context is not null) Abandon(plugin, context);
            }
        }

        if (!_running.Any(running => ReferenceEquals(running.Context, loadContext)))
        {
            try { loadContext.Unload(); }
            catch { /* collectible unload is best-effort */ }
        }
    }

    private void AddPanel(PluginPanel panel)
    {
        if (_panels.Any(existing => existing.PluginId == panel.PluginId && existing.Id == panel.Id))
            return;
        _panels = [.. _panels, panel];
    }

    private void AddMeter(PluginMeter meter)
    {
        if (_meters.Any(existing => existing.PluginId == meter.PluginId && existing.Id == meter.Id))
            return;
        _meters = [.. _meters, meter];
    }

    private void AddIcons(PluginIcons icons)
    {
        if (_icons.Any(existing => existing.PluginId == icons.PluginId && existing.Id == icons.Id)) return;
        _icons = [.. _icons, icons];
    }

    private void AddEditor(PluginEditor editor)
    {
        if (_editors.Any(existing => existing.PluginId == editor.PluginId && existing.Id == editor.Id)) return;
        _editors = [.. _editors, editor];
    }

    private void HintEditor(string pluginId, string id, string hint) =>
        _editors = [.. _editors.Select(editor => editor.PluginId == pluginId && editor.Id == id ? editor with { Hint = hint } : editor)];

    private void AddChat(PluginChat chat)
    {
        if (_chats.Any(existing => existing.PluginId == chat.PluginId && existing.Id == chat.Id))
            return;
        _chats = [.. _chats, chat];
    }

    private void AddFrameButton(PluginFrameButton button)
    {
        if (button.Slot < 0 || button.Slot >= FrameButtonSlots) return;
        if (_frames.Any(existing => existing.PluginId == button.PluginId && existing.Slot == button.Slot))
            return;
        _frames = [.. _frames, button];
    }

    private void AddLog(PluginEncounterLog log)
    {
        if (_encounters.Any(existing => existing.PluginId == log.PluginId && existing.Id == log.Id))
            return;
        _encounters = [.. _encounters, log];
    }

    private void SetHint(string pluginId, string key, string hint) =>
        _settings = _settings.Select(item => item.PluginId == pluginId && item.Key == key ? item with { Hint = hint } : item).ToList();

    private void SetShowWhen(string pluginId, string key, string toggleKey, IReadOnlyList<string>? values = null, bool unless = false) =>
        _settings = _settings.Select(item => item.PluginId == pluginId && item.Key == key ? item with { ShowWhen = toggleKey, ShowValues = values, ShowUnless = unless } : item).ToList();

    private void SetStatus(string pluginId, string key, Func<SettingStatus?> status) =>
        _settings = _settings.Select(item => item.PluginId == pluginId && item.Key == key ? item with { Status = status } : item).ToList();

    private void SetChoiceLabel(string pluginId, string key, Func<string, string> label) =>
        _settings = _settings.Select(item => item.PluginId == pluginId && item.Key == key ? item with { ChoiceLabel = label } : item).ToList();

    private void SetButtonLabel(string pluginId, string key, Func<string> text) =>
        _settings = _settings.Select(item => item.PluginId == pluginId && item.Key == key ? item with { ButtonLabel = text } : item).ToList();

    private void AddSetting(PluginSetting setting)
    {
        if (_settings.Any(existing => existing.PluginId == setting.PluginId && existing.Key == setting.Key))
            return;
        _settings = [.. _settings, setting];
    }

    private sealed record RunningPlugin(IPlugin Instance, PluginLoadContext? Context, string Folder, HostGame Game);

    private sealed class HostContext : IPluginContext
    {
        public HostContext(string gameDirectory, string pluginId, PluginHost host, string pluginDirectory)
        {
            GameDirectory = gameDirectory;
            PluginDirectory = pluginDirectory;
            Log = new HostLog(host);
            Ui = new HostUi(pluginId, host);
            Settings = JsonPluginSettings.Open(gameDirectory, pluginId);
            Controls = new HostSettings(pluginId, host, Settings);
            Game = new HostGame(pluginId);
        }

        public string GameDirectory { get; }

        public string PluginDirectory { get; }

        public IPluginLog Log { get; }

        public IUiRegistry Ui { get; }

        public IPluginSettings Settings { get; }

        public ISettingRegistry Controls { get; }

        public HostGame Game { get; }

        IGameCommands IPluginContext.Game => Game;
    }

    /// <summary>The game requests of one plugin instance (it is also the owner its requests are cancelled by when the plugin is unloaded).</summary>
    private sealed class HostGame(string pluginId) : IGameCommands
    {
        public Task<GameResult> RunLua(string code) => Run("lua", code);

        public Task<GameResult> Run(string name, string args = "") => GameLink.Request(this, pluginId, name, args);
    }

    private sealed class HostLog(PluginHost host) : IPluginLog
    {
        public void Info(string message) => host._logs.Add(message);
    }

    private sealed class HostUi(string pluginId, PluginHost host) : IUiRegistry
    {
        public void AddIcons(string id, Func<IReadOnlyList<IconView>> icons, Func<int>? size = null, Func<bool>? vertical = null, Action<string>? click = null, Action<string>? remove = null, Func<int>? gap = null, Func<int>? headerSize = null, Func<string>? badge = null) =>
            host.AddIcons(new PluginIcons(pluginId, id, icons, size, vertical, click, remove, gap, headerSize, badge));

        public void AddEditor(string id, string title, Func<IReadOnlyList<EditRowView>> rows, Func<IReadOnlyList<EditCandidateView>> candidates, Action<EditOp> changed, string candidatesTitle = "", string candidatesEmpty = "", string keypadTitle = "") =>
            host.AddEditor(new PluginEditor(pluginId, id, title, rows, candidates, changed, candidatesTitle, candidatesEmpty, keypadTitle));

        public void HintEditor(string id, string hint) => host.HintEditor(pluginId, id, hint);

        public void AddStepper(string id, string label, Func<string> value, Action<int> step)
        {
            if (host._steppers.Any(existing => existing.PluginId == pluginId && existing.Id == id)) return;
            host._steppers = [.. host._steppers, new PluginStepper(pluginId, id, label, value, step)];
        }

        public void AddLabel(string id, string title, Func<string> text) =>
            host.AddPanel(new PluginPanel(pluginId, id, title, text));

        public void AddForm(string id, Func<FormView> form, Action<string, string> pressed)
        {
            if (host._forms.Any(existing => existing.PluginId == pluginId && existing.Id == id)) return;
            host._forms = [.. host._forms, new PluginForm(pluginId, id, form, pressed)];
        }

        public void AddMeter(string id, Func<IReadOnlyList<MeterRowView>> rows, Func<int>? rowHeight = null, Func<int>? textSize = null) =>
            host.AddMeter(new PluginMeter(pluginId, id, rows, rowHeight, TextSize: textSize));

        public void AddList(string id, Func<IReadOnlyList<MeterRowView>> rows, string empty, Func<int>? rowHeight = null) =>
            host.AddMeter(new PluginMeter(pluginId, id, rows, rowHeight, empty, false));

        public void PressList(string id, Action<string> press) =>
            host._meters = [.. host._meters.Select(meter => meter.PluginId == pluginId && meter.Id == id ? meter with { Press = press } : meter)];

        public void FeedList(string id, Func<string>? epoch = null) =>
            host._meters = [.. host._meters.Select(meter => meter.PluginId == pluginId && meter.Id == id && !meter.Combat ? meter with { Feed = epoch ?? (() => "") } : meter)];

        public void AddChat(string id, Func<IReadOnlyList<ChatLineView>> lines, string empty, Func<int>? textSize = null, Func<int>? lineGap = null) =>
            host.AddChat(new PluginChat(pluginId, id, lines, empty, textSize, lineGap));

        public void AddEncounterLog(
            string id,
            Func<IReadOnlyList<EncounterView>> records,
            Func<string> folder,
            Func<string, bool>? delete = null,
            Func<IReadOnlyList<EncounterHead>>? heads = null,
            Func<string, EncounterView?>? open = null) =>
            host.AddLog(new PluginEncounterLog(pluginId, id, records, folder, delete, heads, open));

        public void SetDefaultSize(double width, double height)
        {
            if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;
            host._sizes = new Dictionary<string, (double, double)>(host._sizes) { [pluginId] = (Math.Min(width, 1), Math.Min(height, 1)) };
        }
    }

    private sealed class HostSettings(string pluginId, PluginHost host, IPluginSettings settings) : ISettingRegistry
    {
        public void AddText(string key, string label, string defaultValue, int minimum = 0, int maximum = 0, int step = 0) =>
            host.AddSetting(new PluginSetting(pluginId, key, label, "text", defaultValue, () => settings.Get(key), value => settings.Set(key, value), Minimum: minimum, Maximum: maximum, Step: step));

        public void AddChoice(string key, string label, IReadOnlyList<string> choices, string defaultValue) =>
            host.AddSetting(new PluginSetting(pluginId, key, label, "text", defaultValue, () => settings.Get(key), value => settings.Set(key, value), Choices: choices));

        public void AddToggle(string key, string label, bool defaultValue) =>
            AddToggle(key, label, defaultValue, null);

        public void AddToggle(string key, string label, bool defaultValue, Action<bool>? changed) =>
            host.AddSetting(new PluginSetting(pluginId, key, label, "toggle", defaultValue ? "true" : "false", () => settings.Get(key), value =>
            {
                settings.Set(key, value);
                changed?.Invoke(value == "true");
            }));

        public void AddGroup(string key, string label) =>
            host.AddSetting(new PluginSetting(pluginId, key, label, "group", "", () => null, _ => { }));

        public void Hint(string key, string text) => host.SetHint(pluginId, key, text);

        public void ShowWhen(string key, string toggleKey) => host.SetShowWhen(pluginId, key, toggleKey);

        public void ShowWhen(string key, string otherKey, string value, bool equal = true) => ShowWhen(key, otherKey, [value ?? ""], equal);

        public void ShowWhen(string key, string otherKey, IReadOnlyList<string> values, bool equal = true) => host.SetShowWhen(pluginId, key, otherKey, values.ToList(), !equal);

        public void AddSecret(string key, string label, Action<string>? changed = null, Action? register = null) =>
            host.AddSetting(new PluginSetting(pluginId, key, label, "secret", "", () => SecretStore.Unprotect(settings.Get(key)), value =>
            {
                settings.Set(key, SecretStore.Protect(value));
                changed?.Invoke(value);
            }, register));

        public void Status(string key, Func<SettingStatus?> status) => host.SetStatus(pluginId, key, status);

        public void ButtonText(string key, Func<string> text) => host.SetButtonLabel(pluginId, key, text);

        public void ChoiceLabels(string key, Func<string, string> label) => host.SetChoiceLabel(pluginId, key, label);

        public void AddButton(string key, string label, Action press) =>
            host.AddSetting(new PluginSetting(pluginId, key, label, "button", "", () => null, _ => { }, press));

        public void UseFrameButton(int slot, string glyph, bool opensSettings = false, Action? press = null) =>
            host.AddFrameButton(new PluginFrameButton(pluginId, slot, glyph, opensSettings, press));

        public void UsePromptButton(int slot, string glyph) =>
            host.AddFrameButton(new PluginFrameButton(pluginId, slot, glyph, false, null, true));
    }
}

public sealed class JsonPluginSettings : IPluginSettings
{
    private readonly string _path;
    private readonly Dictionary<string, string> _values;

    private JsonPluginSettings(string path, Dictionary<string, string> values)
    {
        _path = path;
        _values = values;
    }

    public static JsonPluginSettings Open(string gameDirectory, string pluginId)
    {
        var path = Path.Combine(gameDirectory, "bpsr", "config", pluginId + ".json");
        Dictionary<string, string> values = [];
        if (File.Exists(path))
        {
            try
            {
                values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [];
            }
            catch (JsonException)
            {
                values = [];
            }
        }

        return new JsonPluginSettings(path, values);
    }

    public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

    public void Set(string key, string value)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        _values[key] = value;
        File.WriteAllText(_path, JsonSerializer.Serialize(_values));
    }

    public int RemoveStartingWith(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return 0;
        var keys = _values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (keys.Count == 0) return 0;
        foreach (var key in keys) _values.Remove(key);
        if (File.Exists(_path)) File.WriteAllText(_path, JsonSerializer.Serialize(_values));
        return keys.Count;
    }
}
