using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using StarOverlay.Framework;
using StarOverlay.Ingame.Protocol;

namespace StarOverlay.Game.Ingame;

/// <summary>
/// Pipe server for the in-game agent. Sends a full UI snapshot when something changed (at most 10 per second),
/// applies the agent's commands, and forwards game messages the agent saw in the game's own network layer.
/// Only the current Windows user can open the pipe.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class IngameService : IDisposable
{
    public const int TickMilliseconds = 100;

    readonly IIngameHooks _hooks;
    readonly string _pipeName;
    readonly LayoutStore _layouts;
    readonly UiSnapshotBuilder _builder;
    readonly ChatFeed _chat = new();
    readonly RowFeed _feeds = new();
    readonly object _write = new();
    readonly object _state = new();
    readonly CancellationTokenSource _stop = new();
    NamedPipeServerStream? _server;
    StreamWriter? _writer;
    readonly Dictionary<string, string> _sentWindows = new(StringComparer.Ordinal); // the JSON of each window as the agent has it (guarded by _state)
    List<string> _sentOrder = [];
    int _rev;
    string _lastTickError = "";
    volatile bool _connected;
    volatile bool _dirty;
    Thread? _accept;
    Thread? _ticker;

    public IngameService(IIngameHooks hooks, string pipeName, string layoutPath, string? assetsRoot = null)
    {
        _hooks = hooks;
        _pipeName = pipeName;
        _layouts = new LayoutStore(layoutPath);
        _builder = new UiSnapshotBuilder(hooks, _layouts);
        AssetsRoot = assetsRoot;
        SkillRepeat.Changed += SendRepeat;
        QuickPreset.Changed += SendPreset;
        TargetAssist.Changed += SendTarget;
        LiveParty.Changed += SendParty;
#if DEV_TOOLS
        PacketDebug.Changed += SendDevLog;
#endif
        GameLink.Attach(SendCall);
    }

#if DEV_TOOLS
    /// <summary>Development build: tells the agent whether to write its development logs (only while the packet viewer is on; also right after it connects).</summary>
    void SendDevLog() =>
        Send(ProtocolJson.State(StateKey.DevLog, new DevLogDto { Active = PacketDebug.Active }));
#endif

    /// <summary>Hands one game request of a plugin to the agent; false while no agent is connected.</summary>
    bool SendCall(GameCall call)
    {
        if (!_connected) return false;
        return TrySend(new Envelope { T = MessageType.Call, Call = new CallDto { Id = call.Id, PluginId = call.PluginId, Name = call.Name, Args = call.Args } });
    }


    /// <summary>Tells the agent which skills to repeat while held (also right after it connects).</summary>
    void SendRepeat() =>
        Send(ProtocolJson.State(StateKey.Repeat, new RepeatDto { Active = SkillRepeat.Active, Skills = SkillRepeat.Skills.ToList(), IntervalMs = SkillRepeat.IntervalMs, Early = SkillRepeat.Early, Rules = SkillRepeat.Rules.ToList(), BuffRules = SkillRepeat.BuffRules.ToList() }));

    /// <summary>Tells the agent whether the targeting plugin is on and its key (also right after it connects).</summary>
    void SendTarget() =>
        Send(ProtocolJson.State(StateKey.Target, new TargetDto { Active = TargetAssist.Active, AirSkills = TargetAssist.AirSkills.ToList(), GroundSkills = TargetAssist.GroundSkills.ToList(), HeightSkills = TargetAssist.HeightSkills.ToList(),NoCounterFollowUp = TargetAssist.NoCounterFollowUp, DetectDistance = TargetAssist.DetectDistance, ReleaseDistance = TargetAssist.ReleaseDistance, ShowList = TargetAssist.ShowList, ShowOffscreen = TargetAssist.ShowOffscreen, CenterFix = TargetAssist.CenterFix, SwitchOnKill = TargetAssist.SwitchOnKill, HoldMs = TargetAssist.HoldMs, AimHeightPercent = TargetAssist.AimHeight, ShowAim = TargetAssist.ShowAim, AreaSelect = TargetAssist.AreaSelect, AcquirePx = TargetAssist.AcquirePx, ReleasePx = TargetAssist.ReleasePx, ShowCircles = TargetAssist.ShowCircles, ManualAim = TargetAssist.ManualAim, BlockGameAuto = TargetAssist.BlockGameAuto, SwitchMargin = TargetAssist.SwitchMargin }));

    /// <summary>Tells the agent whether the quick preset plugin is on and whether a refresh was asked for (also right after it connects).</summary>
    void SendPreset()
    {
        var (request, serial) = QuickPreset.Pending;
        Send(ProtocolJson.State(StateKey.Preset, new PresetDto { Active = QuickPreset.Active, Request = request, Serial = serial, HaveItems = QuickPreset.Items.Count > 0 }));
    }

    /// <summary>Tells the agent whether the party join plugin is on and whose master score it is to read (also right after it connects).</summary>
    void SendParty() =>
        Send(ProtocolJson.State(StateKey.Party, new PartyDto { Active = LiveParty.Active, Need = LiveParty.Need.ToList() }));

    public string? AssetsRoot { get; }

    /// <summary>Where the agent saves the game's tables; null: the service does not ask for them.</summary>
    public string? TablesRoot { get; init; }

    /// <summary>The agent saved new table files (raised on the pipe thread).</summary>
    public event Action? TablesWritten;

    public bool Connected => _connected;

    public int SnapshotsSent { get; private set; }

    /// <summary>Chat messages sent (full ones and changes).</summary>
    public int ChatMessagesSent { get; private set; }

    /// <summary>Row messages of the lists sent by changes (full ones and changes).</summary>
    public int RowMessagesSent { get; private set; }

    /// <summary>The next snapshot goes out even when it looks the same (tests: a command that changes nothing on the screen leaves it off).</summary>
    public bool Dirty => _dirty;

    public int ConnectionsAccepted { get; private set; }

    public string AgentGameHash { get; private set; } = "";

    public string AgentUnity { get; private set; } = "";

    public string AgentErrors { get; private set; } = "";

    /// <summary>Raised on the reader thread for each game message the agent forwarded (T35).</summary>
    public event Action<NetMessageDto>? NetMessage;

    /// <summary>Raised when a client connected (before the first snapshot).</summary>
    public event Action? AgentConnected;

    public event Action? AgentDisconnected;

    public static string DefaultPipeName(string gameFolder) => Protocol.PipeName(WindowsIdentity.GetCurrent().User?.Value ?? "unknown", gameFolder);

    public void Start()
    {
        _accept = new Thread(AcceptLoop) { IsBackground = true, Name = "ingame-accept" };
        _accept.Start();
        _ticker = new Thread(TickLoop) { IsBackground = true, Name = "ingame-ticker" };
        _ticker.Start();
    }

    public void Dispose()
    {
        SkillRepeat.Changed -= SendRepeat;
        TargetAssist.Changed -= SendTarget;
        QuickPreset.Changed -= SendPreset;
        LiveParty.Changed -= SendParty;
#if DEV_TOOLS
        PacketDebug.Changed -= SendDevLog;
#endif
        GameLink.Detach(SendCall);
        _stop.Cancel();
        CloseClient();
        try
        {
            _server?.Dispose();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The access rules of a pipe created with this user (tests check that only this user is allowed).</summary>
    public static PipeSecurity CreateSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        return security;
    }

    void AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                // real buffers matter: with size 0 a write waits for the other side to read, and when both sides
                // write first (hello) and read second they block each other forever
                _server = NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 64 * 1024, 64 * 1024, CreateSecurity());
                _server.WaitForConnectionAsync(_stop.Token).Wait(_stop.Token);
                Serve(_server);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (AggregateException ex) when (ex.InnerException is OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!_stop.IsCancellationRequested) Thread.Sleep(500);
            }
            finally
            {
                CloseClient();
                try
                {
                    _server?.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }
    }

    void Serve(NamedPipeServerStream server)
    {
        var reader = new StreamReader(server, new UTF8Encoding(false));
        lock (_write)
        {
            _writer = new StreamWriter(server, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        }

        ConnectionsAccepted++;
        AgentConnected?.Invoke();
        Send(new Envelope { T = MessageType.Hello, V = Protocol.Version });
        if (AssetsRoot is not null) Send(new Envelope { T = MessageType.Assets, Root = AssetsRoot });
        if (TablesRoot is not null) Send(new Envelope { T = MessageType.Tables, Root = TablesRoot });
        SendRepeat(); // a reconnecting agent learns the chosen skills again
        SendPreset();
        SendParty();
        SendTarget();
#if DEV_TOOLS
        SendDevLog();
#endif
        lock (_state)
        {
            _sentWindows.Clear(); // the new client gets everything again
            _sentOrder = [];
        }

        _chat.Reset(); // the chat lines too, whole
        _feeds.Reset(); // and the rows of the lists sent by changes
        _connected = true;
        _dirty = true;

        string? line;
        while (!_stop.IsCancellationRequested && (line = reader.ReadLine()) is not null)
        {
            var message = ProtocolJson.Read(line);
            if (message is null)
            {
                continue;
            }

            try
            {
                Handle(message);
            }
            catch (Exception ex)
            {
                AgentErrors = "명령 처리 오류: " + ex.Message;
            }
        }
    }

    void CloseClient()
    {
        var was = _connected;
        _connected = false;
        ChatSeen.Clear(); // the game's windows are gone: nothing is on the screen until a window reports again
        _chat.Reset();
        _feeds.Reset();
        lock (_write)
        {
            try
            {
                _writer?.Dispose();
            }
            catch (Exception)
            {
            }

            _writer = null;
        }

        if (was)
        {
            lock (_settingsShown)
            {
                _settingsShown.Clear();
                GpuMemory.Watching = false; // nobody looks at a settings window any more
            }

            GameLink.FailAll(GameLink.Disconnected); // no answer can come any more
            AgentDisconnected?.Invoke();
        }
    }

    void TickLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            Thread.Sleep(TickMilliseconds);
            if (!_connected) continue;
            try
            {
                PushSnapshot();
            }
            catch (Exception ex)
            {
                // a failing plugin callback or a closed pipe: try again next tick (logged once per kind)
                if (_lastTickError != ex.Message)
                {
                    _lastTickError = ex.Message;
                }
            }
        }
    }

    /// <summary>
    /// Builds the snapshot and sends it when it differs from the last one sent; then the chat lines that changed (apart from it: a change in
    /// another window never sends the chat again). True when the snapshot was sent. Public for tests.
    /// </summary>
    public bool PushSnapshot()
    {
#if DEV_TOOLS
        var t = HostPerf.Now(); // development build with the packet viewer on: what the snapshot costs (perf-host-diag.txt)
#endif
        var chats = new List<ChatSource>();
        var feeds = new List<RowSource>();
        var windows = _builder.Build(chats, feeds);
#if DEV_TOOLS
        HostPerf.Add("build", t);
        t = HostPerf.Now();
#endif
        var order = windows.ConvertAll(window => window.Id);
        var texts = windows.ConvertAll(ProtocolJson.WriteWindow);
#if DEV_TOOLS
        HostPerf.Add("compare-json", t);
        t = HostPerf.Now();
#endif
        var sent = false;
        lock (_state)
        {
            // only the windows that changed are sent whole, the others by their id: the game reads and draws only those
            var changed = !order.SequenceEqual(_sentOrder);
            for (var i = 0; i < texts.Count; i++)
            {
                if (_sentWindows.TryGetValue(order[i], out var before) && before == texts[i])
                {
                    texts[i] = ProtocolJson.WriteSame(order[i]);
                    continue;
                }

                _sentWindows[order[i]] = texts[i];
                changed = true;
            }

            if (_dirty || changed)
            {
                foreach (var gone in _sentOrder.Except(order).ToList()) _sentWindows.Remove(gone); // the agent forgets it too
                _sentOrder = order;
                _dirty = false;
                _rev++;
                sent = true;
            }
        }

        if (sent)
        {
            WriteLine(UiLine(_rev, "[" + string.Join(",", texts) + "]")); // built from the JSON already written to compare
            SnapshotsSent++;
        }

#if DEV_TOOLS
        HostPerf.Add("send-snapshot", t);
        t = HostPerf.Now();
#endif
        foreach (var chat in _chat.Changes(chats))
        {
            Send(new Envelope { T = MessageType.Chat, V = Protocol.Version, Chat = chat });
            ChatMessagesSent++;
        }

#if DEV_TOOLS
        HostPerf.Add("chat", t);
        t = HostPerf.Now();
#endif
        foreach (var rows in _feeds.Changes(feeds))
        {
            Send(new Envelope { T = MessageType.Rows, V = Protocol.Version, Rows = rows });
            RowMessagesSent++;
        }

#if DEV_TOOLS
        HostPerf.Add("rows", t);
        HostPerf.Tick();
#endif
        return sent;
    }

    /// <summary>The snapshot as it would be sent now (tests).</summary>
    public List<WindowDto> CurrentWindows() => _builder.Build();

    public void Send(Envelope message) => WriteLine(ProtocolJson.Write(message));

    /// <summary>The "ui" message of a snapshot whose windows are already written (<see cref="ProtocolJson.WriteWindows"/>). Public for tests.</summary>
    public static string UiLine(int rev, string windowsJson) =>
        string.Concat("{\"t\":\"", MessageType.Ui, "\",\"v\":", Protocol.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ",\"rev\":", rev.ToString(System.Globalization.CultureInfo.InvariantCulture), ",\"windows\":", windowsJson, "}");

    void WriteLine(string line)
    {
#if DEV_TOOLS
        HostPerf.Sent(line);
#endif
        lock (_write)
        {
            _writer?.WriteLine(line);
        }
    }

    /// <summary>As <see cref="Send"/>; false when there is no agent or the pipe failed.</summary>
    bool TrySend(Envelope message)
    {
        var line = ProtocolJson.Write(message);
        lock (_write)
        {
            if (_writer is null) return false;
            try
            {
                _writer.WriteLine(line);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Applies one message from the agent. Public so tests can drive it without a pipe.</summary>
    public void Handle(Envelope message)
    {
        switch (message.T)
        {
            case MessageType.Hello:
                AgentGameHash = message.GameHash ?? "";
                AgentUnity = message.Unity ?? "";
                if (message.V != Protocol.Version)
                {
                    AgentErrors = $"프로토콜 버전이 다릅니다(에이전트 {message.V}, 서비스 {Protocol.Version}).";
                    Send(new Envelope { T = MessageType.Err, Error = AgentErrors });
                    CloseClient();
                }

                break;
            case MessageType.Err:
                AgentErrors = message.Error ?? "";
                break;
            case MessageType.TablesDone:
                if (message.Written == true) TablesWritten?.Invoke();
                break;
            case MessageType.CallResult when message.CallResult is not null:
                GameLink.Complete(message.CallResult.Id, message.CallResult.Ok, message.CallResult.Result);
                break;
            case MessageType.Msg when message.Msg is not null:
                NetMessage?.Invoke(message.Msg);
                break;
            case MessageType.Cmd when message.Cmd is { Action: CommandAction.SkillPressed } pressed:
                if (int.TryParse(pressed.Key, out var skill)) RecentSkills.Note(skill, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                _dirty = true; // the candidate lists of the plugins changed
                break;
            case MessageType.Cmd when message.Cmd is { Action: CommandAction.PlayerSpec } spec:
                var specParts = (spec.Key ?? "").Split(':');
                if (specParts.Length == 2 && int.TryParse(specParts[0], out var specProfession) && int.TryParse(specParts[1], out var specTalent))
                    PlayerSpec.Set(specProfession, specTalent);
                break;
            case MessageType.Cmd when message.Cmd is { Action: CommandAction.Presets } listed:
                QuickPreset.SetItems(ParsePresets(listed.Value));
                _dirty = true;
                break;
            case MessageType.Cmd when message.Cmd is { Action: CommandAction.TargetList } enemies:
                TargetAssist.SetCandidates(enemies.Value);
                _dirty = true;
                break;
            case MessageType.Cmd when message.Cmd is { Action: CommandAction.PartyScores } scores:
                LiveParty.NoteMasters(ParseMasters(scores.Value));
                _dirty = true;
                break;
            case MessageType.Cmd when message.Cmd is { Action: CommandAction.PartyDealt } dealt:
                LiveParty.NoteDealt(dealt.Key, dealt.Value == "ok", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                _dirty = true;
                break;
            case MessageType.Cmd when message.Cmd is { Action: CommandAction.PresetFailed } failed:
                QuickPreset.NoteFailed(failed.Key, failed.Value, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                _dirty = true;
                break;
            case MessageType.Cmd when message.Cmd is { Action: CommandAction.ChatResync } resync:
                _chat.RequestFull(resync.Window, resync.Key ?? ""); // only the chat goes again, not the snapshot
                break;
            case MessageType.Cmd when message.Cmd is { Action: CommandAction.ClientNotice } notice:
                ChatPhrases.AddClientNotice(notice.Value ?? "");
                break;
            case MessageType.Cmd when message.Cmd is { Action: CommandAction.RowsResync } resync:
                _feeds.RequestFull(resync.Window, resync.Key ?? ""); // only the rows of that list go again, not the snapshot
                break;
            case MessageType.Cmd when message.Cmd is not null:
                Apply(message.Cmd);
                if (!LeavesScreen(message.Cmd.Action)) _dirty = true;
                break;
        }
    }

    /// <summary>
    /// Commands that change nothing the snapshot shows: they do not force the next snapshot out. The messages on the screen of a chat (a new
    /// translation for them comes with the chat lines) and a copy to the clipboard.
    /// </summary>
    static bool LeavesScreen(string action) => action is CommandAction.ChatSeen or CommandAction.Copy;

    /// <summary>The master scores the agent sent: one per line, "charId|score|shown" (a bad line is skipped).</summary>
    internal static IEnumerable<(long CharId, int Score, bool Shown)> ParseMasters(string? text)
    {
        foreach (var line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('|');
            if (parts.Length < 3 || !long.TryParse(parts[0], out var id) || id == 0 || !int.TryParse(parts[1], out var score)) continue;
            yield return (id, score, parts[2] != "0");
        }
    }

    /// <summary>The presets the agent sent: one per line, "kind|id|name|state|icon" (a bad line is skipped; the icon may be missing).</summary>
    internal static IEnumerable<PresetItem> ParsePresets(string? text)
    {
        foreach (var line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('|');
            if (parts.Length < 4 || parts[0] is not ("mind" or "char") || !int.TryParse(parts[1], out var id) || parts[3] is not ("current" or "ready" or "empty" or "locked")) continue;
            yield return new PresetItem(parts[0], id, parts[2], parts[3], parts.Length > 4 ? parts[4] : "");
        }
    }

    static LayoutDto Edited(LayoutDto layout, Action<LayoutDto> change)
    {
        var copy = layout.Copy();
        change(copy);
        return copy;
    }

    void ApplyEdit(CommandDto cmd)
    {
        var split = cmd.Key.IndexOf(':');
        if (split <= 0) return;
        var colon = cmd.Value.IndexOf(':');
        var prefixed = colon > 0 && cmd.Value[..colon] is "field" or "set" or "choice" or "choice-up" or "choice-down";
        var action = prefixed ? cmd.Value[..colon] : cmd.Value;
        var value = prefixed ? cmd.Value[(colon + 1)..] : "";
        if (_hooks.Host.ApplyEdit(cmd.Window, cmd.Key[..split], new EditOp(action, cmd.Key[(split + 1)..], value))) _dirty = true;
    }

    void Apply(CommandDto cmd)
    {
        var windows = _builder.Build();
        var current = cmd.Window.EndsWith(UiSnapshotBuilder.SettingsSuffix, StringComparison.Ordinal)
            ? windows.FirstOrDefault(w => w.Id + UiSnapshotBuilder.SettingsSuffix == cmd.Window)?.SettingsLayout
            : windows.FirstOrDefault(w => w.Id == cmd.Window)?.Layout;
        current ??= new LayoutDto { X = 0.05, Y = 0.1, W = 0.2, H = 0.2 };
        switch (cmd.Action)
        {
            case CommandAction.Move:
                _layouts.Update(cmd.Window, current, l => Edited(l, c => { c.X = cmd.X; c.Y = cmd.Y; }));
                break;
            case CommandAction.Resize:
                _layouts.Update(cmd.Window, current, l => Edited(l, c => { c.W = cmd.W; c.H = cmd.H; }));
                break;
            case CommandAction.Collapse:
                _layouts.Update(cmd.Window, current, l => Edited(l, c => c.Collapsed = cmd.Value == "true"));
                break;
            case CommandAction.Opacity:
                _layouts.Update(cmd.Window, current, l => Edited(l, c => { if (int.TryParse(cmd.Value, out var o)) c.Opacity = o; }));
                break;
            case CommandAction.Channels:
                _layouts.Update(cmd.Window, current, l => Edited(l, c => { if (int.TryParse(cmd.Value, out var mask)) c.Channels = mask & 63; }));
                break;            case CommandAction.Edit:
                ApplyEdit(cmd);
                break;
            case CommandAction.Toggle:
                Setting(cmd)?.Write(cmd.Value == "true" ? "true" : "false");
                break;
            case CommandAction.Set:
                ApplySet(cmd);
                break;
            case CommandAction.SettingsShown:
                lock (_settingsShown)
                {
                    if (cmd.Value == "true") _settingsShown.Add(cmd.Window);
                    else _settingsShown.Remove(cmd.Window);
                    GpuMemory.Watching = _settingsShown.Contains(GpuWatchWindow); // the card is read only while the chat settings window (its translation model row) is open
                }

                break;
            case CommandAction.Records:
                SendRecords(cmd.Window);
                break;
            case CommandAction.RecordOpen:
                SendRecord(cmd.Window, cmd.Key);
                break;
            case CommandAction.RecordDelete:
                DeleteRecords(cmd);
                break;
            case CommandAction.Press when cmd.Key.StartsWith("step:", StringComparison.Ordinal):
                var cut = cmd.Key.LastIndexOf(':');
                if (cut > "step:".Length && int.TryParse(cmd.Key[(cut + 1)..], out var direction))
                    _hooks.Host.PressStep(cmd.Window, cmd.Key["step:".Length..cut], direction);
                break;
            case CommandAction.Press when cmd.Key.StartsWith("form:", StringComparison.Ordinal):
                var formCut = cmd.Key.IndexOf(':', "form:".Length);
                if (formCut > "form:".Length && formCut < cmd.Key.Length - 1)
                    _hooks.Host.PressForm(cmd.Window, cmd.Key["form:".Length..formCut], cmd.Key[(formCut + 1)..], cmd.Value ?? "");
                break;
            case CommandAction.Press when cmd.Key.StartsWith("row:accept:", StringComparison.Ordinal):
                LiveParty.RequestDeal(cmd.Key["row:accept:".Length..], true);
                break;
            case CommandAction.Press when cmd.Key.StartsWith("row:reject:", StringComparison.Ordinal):
                LiveParty.RequestDeal(cmd.Key["row:reject:".Length..], false);
                break;
            case CommandAction.Press when cmd.Key.StartsWith("row:", StringComparison.Ordinal) && cmd.Key.Length > "row:".Length:
                _hooks.Host.PressRow(cmd.Window, cmd.Key["row:".Length..]); // a button of a list row of a plugin that listens (IUiRegistry.PressList)
                break;
            case CommandAction.Press when cmd.Key.StartsWith("icon-remove:", StringComparison.Ordinal):
                _hooks.Host.RemoveIcon(cmd.Window, cmd.Key["icon-remove:".Length..]);
                break;
            case CommandAction.Press when cmd.Key.StartsWith("icon:", StringComparison.Ordinal):
                _hooks.Host.PressIcon(cmd.Window, cmd.Key["icon:".Length..]);
                break;
            case CommandAction.Press when cmd.Key.StartsWith("frame:", StringComparison.Ordinal):
                PressFrame(cmd);
                break;
            case CommandAction.Press:
                Setting(cmd)?.Press?.Invoke();
                break;
            case CommandAction.Plugin when cmd.Window == UiSnapshotBuilder.RootWindowId:
                var state = cmd.Value is "true" ? "on" : cmd.Value is "false" ? "off" : cmd.Value;
                if (state is not ("on" or "hidden" or "invisible" or "off")) break;
                _hooks.SetPluginEnabled(cmd.Key, state != "off");
                if (state != "off")
                {
                    var plugin = windows.FirstOrDefault(w => w.Id == cmd.Key)?.Layout ?? new LayoutDto { X = 0.05, Y = 0.1, W = 0.2, H = 0.2 };
                    _layouts.Update(cmd.Key, plugin, l => Edited(l, c =>
                    {
                        c.HeaderHidden = state == "hidden";
                        c.WindowHidden = state == "invisible";
                    }));
                }

                break;
            case CommandAction.Settings:
                _hooks.OpenSettings(cmd.Window);
                break;
            case CommandAction.Copy:
                if (cmd.Value.Length > 0) _hooks.CopyText(cmd.Value.Length > 4000 ? cmd.Value[..4000] : cmd.Value);
                break;
            case CommandAction.ChatSeen:
                ChatSeen.Set(cmd.Window, cmd.Value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(part => long.TryParse(part, out var id) ? id : 0).Where(id => id > 0));
                break;
            case CommandAction.Prompt when cmd.Key.Length > 0:
                if (Setting(cmd) is { Kind: "secret" } secret) _hooks.OpenSecret(secret);
                break;
            case CommandAction.Prompt:
                _hooks.OpenPrompt();
                break;
        }
    }

    /// <summary>Writes a setting from the game. Only values the in-game controls can produce are accepted.</summary>
    void ApplySet(CommandDto cmd)
    {
        var setting = Setting(cmd);
        if (setting is null || setting.Kind != "text") return;
        var dto = new UiSnapshotBuilder(_hooks, _layouts).Build().FirstOrDefault(w => w.Id == cmd.Window)?.Settings.FirstOrDefault(s => s.Key == cmd.Key);
        if (dto is null) return;
        if (dto.Choices.Count > 0)
        {
            if (dto.Choices.Contains(cmd.Value)) setting.Write(cmd.Value);
            if (cmd.Key == "translate-device" && dto.Choices.Contains(cmd.Value)) TranslationDevice.Apply(cmd.Value); // the running translator follows at once
            if (cmd.Key == "translate-model" && dto.Choices.Contains(cmd.Value)) TranslationModel.Apply(cmd.Value);
        }
        else if (dto.Max > dto.Min)
        {
            if (int.TryParse(cmd.Value, out var number)) setting.Write(Math.Clamp(number, dto.Min, dto.Max).ToString());
        }
    }

    /// <summary>Key = one id, several ids separated by commas, or "oldest:N" for the N oldest records of the whole log.</summary>
    void DeleteRecords(CommandDto cmd)
    {
        var log = _hooks.Host.EncounterLogs.FirstOrDefault(l => l.PluginId == cmd.Window);
        if (log?.Delete is null) return;
        IEnumerable<string> ids = cmd.Key.StartsWith("oldest:", StringComparison.Ordinal)
            ? int.TryParse(cmd.Key.AsSpan("oldest:".Length), out var count) && count > 0 ? RecordMapper.OldestIds(log, Math.Min(count, 1000)) : new List<string>()
            : cmd.Key.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var any = false;
        foreach (var id in ids)
            if (log.Delete(id)) any = true;
        if (any) SendRecords(cmd.Window);
    }

    readonly HashSet<string> _settingsShown = new();

    /// <summary>The only settings window that shows the graphics memory (the hint under the chat's translation model, read only for a model on this PC).</summary>
    const string GpuWatchWindow = "chat";

    void SendRecords(string window)
    {
        var log = _hooks.Host.EncounterLogs.FirstOrDefault(l => l.PluginId == window);
        Send(new Envelope { T = MessageType.Records, Window = window, Records = log is null ? [] : RecordMapper.Heads(log) });
    }

    void SendRecord(string window, string id)
    {
        var log = _hooks.Host.EncounterLogs.FirstOrDefault(l => l.PluginId == window);
        Send(new Envelope { T = MessageType.Record, Window = window, Record = log is null ? null : RecordMapper.Open(log, id) });
    }

    PluginSetting? Setting(CommandDto cmd) =>
        _hooks.Host.Settings.FirstOrDefault(s => s.PluginId == cmd.Window && s.Key == cmd.Key);

    void PressFrame(CommandDto cmd)
    {
        if (!int.TryParse(cmd.Key.AsSpan("frame:".Length), out var slot)) return;
        var button = _hooks.Host.FrameButtons.FirstOrDefault(b => b.PluginId == cmd.Window && b.Slot == slot);
        if (button is null) return;
        if (button.OpensSettings) _hooks.OpenSettings(cmd.Window);
        else if (button.OpensPrompt) _hooks.OpenPrompt();
        else button.Press?.Invoke();
    }
}
