using System.Diagnostics;
using StarOverlay.Core.Mods;
using StarOverlay.Framework;
using StarOverlay.Game;
using StarOverlay.Game.Ingame;
using StarOverlay.Game.Packets;

namespace StarOverlay.Host;

/// <summary>
/// "--agent" mode: no windows of its own. Collects game data, runs the plugins and serves the in-game agent over a pipe.
/// The only window it ever opens is the small translation prompt input, when the user asks for it in game.
/// It ends by itself when its game is gone (<see cref="AgentLifetime"/>).
/// </summary>
internal sealed class AgentContext : ApplicationContext, IIngameHooks
{
    private readonly string _home;
    private readonly Form _owner;
    private readonly GameCapture _capture;
    private readonly IngameService _service;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private PromptWindow? _prompt;
    private SecretWindow? _secret;
    private PluginHost _host = new();
    private readonly AgentLifetime _lifetime = new(Environment.TickCount64);

    public AgentContext(string install, string home)
    {
        _home = home;
        _owner = new HiddenOwner
        {
            ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-4000, -4000),
            Size = new Size(1, 1),
            Opacity = 0,
        };
        _ = _owner.Handle; // a window handle for BeginInvoke; never shown, so it cannot appear in Alt+Tab
        _host.LoadDirectory(home, ModLayout.PluginsDirectory(home));
        _host.ReadNames(ModLayout.DisabledDirectory(home)); // the system window lists the plugins that are off by their names too

        StarOverlay.Core.Capture.CaptureSetup.StartHelper();
        _capture = new GameCapture(home, [new PipePacketSource(PipePacketSource.DefaultPipeName(install))]);
        _capture.Start();

        var config = Path.Combine(ModLayout.Root(home), "config");
        _service = new IngameService(this, IngameService.DefaultPipeName(install), Path.Combine(config, "ingame-layout.json"), ModLayout.PluginsDirectory(home))
        {
            TablesRoot = Path.Combine(home, "tables"), // the same folder GameCapture reads first
        };
        _service.TablesWritten += () => Task.Run(_capture.OnTablesWritten);
        _service.Start();

        CloudTranslator.Listen(); // the "등록" buttons of the API keys and the ChatGPT sign-in are answered here
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        UpdateCheck.Start(); // once per game start: the service lives as long as the game does
    }

    public PluginHost Host => _host;

    /// <summary>The plugin folders (the snapshot asks ten times a second): the disk is read once a second, and at once after a plugin was switched on or off.</summary>
    public IReadOnlyList<PluginFolder> Plugins()
    {
        var now = Environment.TickCount64;
        if (_folders is { } known && now - known.At < 1000) return known.List;
        var list = PluginFolders.List(_home);
        _folders = new FolderList(now, list);
        return list;
    }

    private sealed record FolderList(long At, IReadOnlyList<PluginFolder> List);

    private volatile FolderList? _folders;

    /// <summary>
    /// Switches one plugin on or off. Only that plugin is loaded or unloaded: the others keep running as they are (their records, lists and timers go on), so
    /// the plugins do not depend on each other and switching one does not touch another.
    /// </summary>
    public void SetPluginEnabled(string pluginId, bool enabled) =>
        _owner.BeginInvoke(() =>
        {
            var folder = Path.Combine(ModLayout.PluginsDirectory(_home), pluginId);
            if (!enabled) _host.Unload(pluginId); // it stops first, then its folder moves away
            if (!PluginFolders.TrySetEnabled(_home, pluginId, enabled, out _))
            {
                if (!enabled) _host.LoadFolder(_home, folder); // the folder could not be moved: it keeps running
                return;
            }

            _folders = null;
            if (enabled) _host.LoadFolder(_home, folder);
        });

    // settings and the translation prompt are drawn inside the game by the agent; the service opens no window of its own
    public void OpenSettings(string pluginId)
    {
    }

    // the long translation prompt is typed in a small window of the service (in-game text input and the IME do not mix);
    // it opens only when the user presses the in-game "입력하기" button
    public void OpenPrompt() =>
        _owner.BeginInvoke(() =>
        {
            var setting = _host.Settings.FirstOrDefault(item => item.Key == "translate-prompt");
            if (setting is null) return;
            JapaneseGloss.Listen();
            QwenTranslator.Listen();
            if (_prompt is null || _prompt.IsDisposed)
            {
                var device = _host.Settings.FirstOrDefault(item => item.Key == "translate-device");
                _prompt = new PromptWindow(_owner, setting, device);
            }

            _prompt.BringToTop();
        });

    // a secret (the Claude API key) is typed in a small window of the service, never in the game
    public void OpenSecret(PluginSetting setting) =>
        _owner.BeginInvoke(() =>
        {
            if (_secret is not null && !_secret.IsDisposed && !_secret.For(setting)) _secret.Close(); // another key: its own window
            if (_secret is null || _secret.IsDisposed) _secret = new SecretWindow(_owner, setting);
            _secret.BringToTop();
        });

    public void CopyText(string text) =>
        _owner.BeginInvoke(() =>
        {
            try
            {
                Clipboard.SetText(text); // the window thread is the one the clipboard needs
            }
            catch (Exception)
            {
                // the clipboard can be busy for a moment; the user just presses the button again
            }
        });

    public (string Roman, string Translation) Gloss(ChatLineView line, bool request)
    {
        var (romaji, korean) = JapaneseGloss.Parts(line.Text, line.At, request);
        return (romaji, korean);
    }

    private static bool GameRuns() => StarOverlay.Game.Packets.GameProcesses.Names.Any(name => Process.GetProcessesByName(name).Length > 0);

    private void Tick()
    {
        if (_lifetime.IsOver(_service.Connected, _service.ConnectionsAccepted > 0, GameRuns, Environment.TickCount64)) ExitThread();
    }

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        QwenTranslator.Stop();
        _service.Dispose();
        _capture.Dispose();
        _host.Dispose();
        _owner.Dispose();
        base.ExitThreadCore();
    }
}

/// <summary>The service's invisible message window: a tool window is left out of Alt+Tab and the taskbar.</summary>
internal sealed class HiddenOwner : Form
{
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080 | 0x08000000; // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;
}
