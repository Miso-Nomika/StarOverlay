using System.Globalization;
using StarOverlay.Framework;

namespace StarOverlay.CollectFinder;

/// <summary>
/// "수집품". Lists the treasure chests, the things to read and the event objects of the current map,
/// still to get, nearest first (the distance in a straight line, the height counted), then what was got (opened, read, picked up, automatically or by hand) see-through, nearest
/// first. On top
/// "남은 상자 n / 읽을거리 m" (what is left to get); the distance, the arrow of the way as seen along the camera and the height ("23m ↗ ▲12") stand in a column of their own at the right, lined up
/// from its left edge. The rows have no buttons. With "자동 열기/줍기" on (off by default) a collectable within 3.8 m is opened with the request the game's button sends, or, on a map
/// where the server refused one for its distance, by pressing the game's button within 2 m (<see cref="AutoOpener"/>, the agent's "collect.open" and "collect.result").
/// How an opened chest is known: <see cref="CollectTracker"/>.
/// <para>
/// What is read, so that the game is not kept busy: every <see cref="CalmMs"/> (every <see cref="CloseMs"/> while a collectable the game sent is within <see cref="CloseRange"/>)
/// the agent's "collect.look", which reads C# values only (where the player stands, the collectables the game sent). The agent reads nothing while the game is loading or the window is not drawn ("숨김", folded); a plugin switched off does not run at all. The map's
/// tables and the things already read are read with Lua once per map (when the game's main screen came back after a loading screen), the things read again only after a
/// pick-up; the server's states when the map came and when their mark in the look changed; whether the game would make each event object when the map came and once a minute.
/// The list is put together here (distances, order) and only when something changed: the player moved a metre or more, the game sent other collectables, the states, a press,
/// a setting (the distances and arrows between follow the player in the game itself). The automatic opening adds no look of its own: it decides on each look while it is on; an
/// opening asks the game's Lua once to send and once (seldom up to three times) to read the server's answer.
/// </para>
/// </summary>
public sealed class CollectFinderPlugin : IPlugin
{
    private const string ListId = "collect.list";
    private const string ChestsKey = "show-chests";
    private const string BooksKey = "show-books";
    private const string GotKey = "show-got";
    private const string EventsKey = "show-events";
    private const string RowHeightKey = "row-height";
    internal const string AutoKey = "auto-open";
    private const int DefaultRowHeight = 28, MinRowHeight = 18, MaxRowHeight = 60;
    // walking ~5 m/s, gliding or riding faster: in 2.5 s the distances are off by about a row's worth (10-15 m) on a map where the chests lie 50-100 m apart, which is fine for
    // "where next"; near a collectable (its button lights within a few metres) the look comes every second so the button lights in time
    internal const int CalmMs = 2500, CloseMs = 1000;
    internal const double CloseRange = 15;
    // the widest value a row can have: its width (measured in the window with the row's letters) is the width of the distance column, so no distance is ever cut
    internal const string ValueColumn = "999m ↖ ▼999";
    private const long FailShowMs = 6000;

    private readonly object _gate = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private IPluginSettings? _settings;
    private IGameCommands? _game;
    private CollectTracker? _tracker;
    private CollectMap? _map;
    private int _mapScreen = -1;
    private readonly StatesRead _statesRead = new(); // when the server's states are read
    private readonly AvailRead _availRead = new();   // when the game's own "would it be made now" is read
    private string _eventUids = ""; // the args of "collect.avail": the event objects of the map, put together once per map
    private CollectLook? _last;
    private Shown _shown;
    private readonly BookRecheck _books = new(); // after a pick-up: the handbook is read at most twice
    private readonly AutoOpener _auto = new();
    private long _pressedUntil;    // after any press the list is put together at each look until then (the item goes)
    private IReadOnlyList<MeterRowView> _rows = [];
#if DEV_TOOLS
    private string _eventsMade = "-"; // development log: the event objects the game made, written when they change
#endif
    private readonly RowOrder _order = new(); // the order of the rows stays while the player walks, until it really changed
    private string _epoch = "";               // the map and the settings the rows stand for: when it changes, the game gets all rows again
    private string _state = "게임 연결 대기";
    private string _failure = "";
    private long _failureAt;
    private CancellationTokenSource? _stop;

    public PluginInfo Info { get; } = new("collect.finder", "수집품", "0.4.17");

    public void Load(IPluginContext context)
    {
        _settings = context.Settings;
        _game = context.Game;
        _tracker = new CollectTracker();
        context.Settings.RemoveStartingWith(CollectTracker.OldPrefix); // the plugin's own guesses of the opened chests of an earlier version: only the game's records count now
        context.Ui.SetDefaultSize(0.1786458, 0.2240741);
        context.Controls.UseFrameButton(0, "⚙️", opensSettings: true);
        context.Controls.AddGroup("group-list", "목록");
        context.Controls.AddToggle(ChestsKey, "보물 상자 보기", true);
        context.Controls.Hint(ChestsKey, "보물 상자를 목록에 보여 줍니다");
        context.Controls.AddToggle(BooksKey, "읽을거리 보기", true);
        context.Controls.Hint(BooksKey, "읽을거리를 목록에 보여 줍니다");
        context.Controls.AddToggle(GotKey, "획득한 것 보기", true);
        context.Controls.AddToggle(EventsKey, "이벤트 보기", true);
        context.Controls.Hint(EventsKey, "이벤트 오브젝트를 목록에 보여 줍니다");
        context.Controls.Hint(GotKey, "이미 얻은 것도 흐리게 보여 줍니다");
        context.Controls.AddText(RowHeightKey, "줄 높이", DefaultRowHeight.ToString(CultureInfo.InvariantCulture), MinRowHeight, MaxRowHeight);
        context.Controls.Hint(RowHeightKey, "목록 한 줄의 높이입니다");
        context.Controls.AddGroup("group-auto", "자동");
        context.Controls.AddToggle(AutoKey, "자동 열기/줍기", false);
        context.Controls.Hint(AutoKey, "켜면 4m 이내에 있는 보물 상자와 읽을거리를 자동으로 열거나 줍습니다");
        context.Ui.AddList(ListId, Rows, "게임 연결 대기", RowHeight);
        context.Ui.FeedList(ListId, Epoch); // a long list that changes little: all rows once, then only what changed
        _rows = [Header(_state, "")];
        _stop = new CancellationTokenSource();
        _ = Loop(_stop.Token);
    }

    public void Unload()
    {
        _stop?.Cancel();
        _stop = null;
    }

    private string? Read(string key)
    {
        lock (_gate) return _settings?.Get(key);
    }

    private bool On(string key) => Read(key) != "false";

    /// <summary>Which kinds the settings show (read once per look).</summary>
    private readonly record struct Shown(bool Chests, bool Books, bool Got, bool Events);

    private Shown ReadShown() => new(On(ChestsKey), On(BooksKey), On(GotKey), On(EventsKey));

    private int RowHeight() =>
        int.TryParse(Read(RowHeightKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, MinRowHeight, MaxRowHeight) : DefaultRowHeight;

    private async Task Loop(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var wait = await Refresh();
                await _wake.WaitAsync(wait, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                if (CollectDiag.On) CollectDiag.Write("loop error: " + e.Message);
                try { await Task.Delay(5000, stop); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>One look at the game (see the class); returns how long to wait before the next one.</summary>
    private async Task<int> Refresh()
    {
        var game = _game;
        var tracker = _tracker;
        if (game is null || tracker is null) return CalmMs;
        var auto = Read(AutoKey) == "true";
        var answer = await game.Run(CollectScripts.Look);
        var look = answer.Ok ? CollectLook.Parse(answer.Result) : null;
        if (look is null)
        {
            SetState("게임 연결 대기");
            return CalmMs;
        }

        if (look.IsIdle) return CalmMs; // loading, the window not drawn, no player: nothing was read, the list stays as it was

        var changed = false;
        if (_map is null || look.Screen != _mapScreen)
        {
            // the main screen came back (after a loading screen): the map may be another one, its tables are read once
            var tables = await game.RunLua(CollectScripts.Tables);
            var map = tables.Ok ? CollectMap.Parse(tables.Result) : null;
            if (map is null)
            {
                SetState("맵 읽는 중");
                return CloseMs;
            }

            _map = map;
            _mapScreen = look.Screen;
            _eventUids = string.Join(",", map.Entries.Where(e => e.Kind == CollectItem.Event).Select(e => e.Uid.ToString(CultureInfo.InvariantCulture)));
            _order.Reset();
            changed = true;
            if (CollectDiag.On) CollectDiag.Write($"map {map.Scene} char {map.CharId}: {map.Entries.Count} items, {map.Read.Count} read (look {look.Ms:0.000} ms)");
            _statesRead.NewMap(); // the states are read for the new map
            _availRead.NewMap();
        }

        if (_statesRead.Due(look.States, _clock.ElapsedMilliseconds))
        {
            // the server's personal states of the map: read when the map came and when their mark changed (a chest or a thing to read was opened)
            IReadOnlySet<int>? opened = null;
            if (look.States.Length > 0)
            {
                var states = await game.Run(CollectScripts.States);
                opened = states.Ok ? CollectMap.ParseStates(states.Result) : null;
            }

            _statesRead.Done(look.States, opened is not null, _clock.ElapsedMilliseconds);
            if (!SameSet(opened, _map.Opened)) changed = true;
            _map = _map with { Opened = opened };
            if (CollectDiag.On) CollectDiag.Write($"states {look.States}: {(opened is null ? "not known" : opened.Count + " opened")}");
        }

        if (_eventUids.Length > 0 && _availRead.Due(_clock.ElapsedMilliseconds))
        {
            // which event objects the game would make now (their times): when the map came, then once a minute; C# in the game, nothing changed there; not on a map without them
            var availAnswer = await game.Run(CollectScripts.Avail, _eventUids);
            var avail = availAnswer.Ok ? CollectMap.ParseAvail(availAnswer.Result) : null;
            _availRead.Done(avail is not null, _clock.ElapsedMilliseconds);
            if (avail is not null)
            {
                if (!CollectMap.SameAvail(avail, _map.Avail)) changed = true;
                _map = _map with { Avail = avail };
            }

            if (CollectDiag.On) CollectDiag.Write($"avail: {(avail is null ? "not read (" + availAnswer.Result + ")" : avail.Count(pair => pair.Value > 0) + " would be made, " + avail.Count(pair => pair.Value < 0) + " not, " + avail.Count(pair => pair.Value == 0) + " set off only or not told" + ErrorOf(availAnswer.Result))}");
        }

        var now = _clock.ElapsedMilliseconds;
        if (_books.Due(now))
        {
            var books = await game.RunLua(CollectScripts.Books);
            var read = books.Ok ? CollectMap.ParseRead(books.Result) : null;
            if (read is not null)
            {
                if (!read.SetEquals(_map.Read)) changed = true;
                _map = _map with { Read = read };
            }

            _books.Done(read, now);
            if (CollectDiag.On) CollectDiag.Write($"books read after pick-up of {_books.Uid}: {(read is null ? "failed" : read.Contains(_books.Uid) ? "in the handbook" : "not in the handbook yet")} ({read?.Count ?? 0} read), {(_books.Active ? "once more later" : "done")}");
        }

        var shown = ReadShown();
        if (shown != _shown) changed = true;
        var wait = look.Nearest(_map) <= CloseRange ? CloseMs : CalmMs;
        if (_books.Active) wait = (int)Math.Clamp(_books.NextAt - now, 50, wait); // the second read of the handbook comes on time
        var rebuild = changed || !look.SameAs(_last) || now < _pressedUntil;
        if (!rebuild && !auto) return wait; // the player stood still and the game sent the same: the list stays, nothing is put together
        var snapshot = CollectSnapshot.Compose(_map, look);
#if DEV_TOOLS
        var made = CollectDiag.On ? string.Join(",", snapshot.Items.Where(item => item.IsEvent && item.Spawned).Select(item => $"{item.Uid}({item.ConfigId}{(item.Opened ? " opened" : "")})")) : "-";
        if (made != _eventsMade)
        {
            // when one comes or goes: how far it is (the distance the game makes them at) and the nearest not made
            _eventsMade = made;
            if (made != "-") CollectDiag.Write("events made by the game: " + (made.Length == 0 ? "none" : made)
                + " | made at " + string.Join(",", snapshot.Items.Where(item => item.IsEvent && item.Spawned).Select(item => $"{item.Uid}:{snapshot.Distance(item):0}m"))
                + " | made, rule says not " + string.Join(",", snapshot.Items.Where(item => item.IsEvent && item.Spawned && item.Avail <= 0).Select(item => $"{item.Uid}:{item.Avail}")));
        }
#endif
        AutoOpen? open;
        lock (_gate) open = _auto.Next(auto, snapshot, tracker, now);
        if (open is not null)
        {
            var item = open.Item;
            if (CollectDiag.On) CollectDiag.Write($"auto open {item.Uid} ({item.Name}) {(open.Send ? "request" : "button")} at {snapshot.Distance(item):0.00} m, height {item.Y - snapshot.Y:0.0} m, try {_auto.TriesOf(item.Uid)}");
            await Open(open, snapshot.Scene);
        }

        if (!rebuild) return wait;

        lock (_gate)
        {
            tracker.Update(snapshot, now);
            _last = look;
            _shown = shown;
            _state = "";
            Build(snapshot, shown, now);
        }

        return wait;
    }

    private static string ErrorOf(string answer) =>
        answer.Split('\n').FirstOrDefault(line => line.StartsWith("err|", StringComparison.Ordinal)) is { } error ? " (" + error[4..] + ")" : "";

    private static bool SameSet(IReadOnlySet<int>? a, IReadOnlySet<int>? b) => a is null || b is null ? a is null && b is null : a.SetEquals(b);

    private void SetState(string state)
    {
        lock (_gate)
        {
            _state = state;
            if (_map is null) _rows = [Header(state, "")];
        }
    }

    // after a request was sent: when the server's answer is read (it came within 0.1 s when measured)
    private static readonly int[] AnswerWaitsMs = [300, 700, 1500];

    /// <summary>
    /// One automatic opening (the agent's "collect.open"): the request with the server's answer read back ("collect.result"), or the game's button. What came of it goes to the
    /// development log; a refusal is shown on the head line for a few seconds.
    /// </summary>
    private async Task Open(AutoOpen open, int scene)
    {
        var game = _game;
        var tracker = _tracker;
        if (game is null || tracker is null) return;
        var item = open.Item;
        var uid = item.Uid;
        var id = uid.ToString(CultureInfo.InvariantCulture);
        var answer = await game.Run(CollectScripts.Open, id + "|" + item.Template.ToString(CultureInfo.InvariantCulture) + "|" + (open.Send ? "send" : "press"));
        var result = answer.Ok ? answer.Result : "error|" + answer.Result;
        if (CollectDiag.On) CollectDiag.Write($"auto open {uid}: {result}");
        var reply = OpenAnswer.Unknown;
        if (result == "sent")
        {
            var text = "none";
            foreach (var wait in AnswerWaitsMs)
            {
                await Task.Delay(wait);
                var read = await game.Run(CollectScripts.Result, id);
                text = read.Ok ? read.Result : "error|" + read.Result;
                if (text != "answer|wait") break;
            }

            reply = AutoOpener.Classify(text);
            if (CollectDiag.On) CollectDiag.Write($"auto open {uid}: server {text} -> {reply}");
        }

        lock (_gate)
        {
            var now = _clock.ElapsedMilliseconds;
            if (result == "sent") _auto.Answer(scene, uid, reply);
            var taken = result == "ok" || (result == "sent" && reply is OpenAnswer.Opened or OpenAnswer.Unknown); // no answer: whether it went decides (the tracker)
            if (taken)
            {
                tracker.Pressed(uid, now);
                _failure = "";
                _pressedUntil = now + CollectTracker.PendingMs;
                if (!item.IsChest) _books.Start(uid, now); // a thing to read: the handbook is read again (at most twice)
            }
            else
            {
                _failure = result switch
                {
                    "sent" when reply == OpenAnswer.DistanceRefused => "자동 열기: 서버가 거리로 거절 — 이 맵은 2m 버튼 방식",
                    "sent" => "자동 열기: 서버가 거절",
                    "far" or "gone" or "hidden" or "closed" => "", // moved away, gone or no button meanwhile: tried again later (a try is counted)
                    "cannot" => "자동 열기: 지금은 열 수 없습니다",
                    _ => "자동 열기 실패",
                };
                _failureAt = now;
            }

            if (_map is { } map && _last is { } last) Build(CollectSnapshot.Compose(map, last), _shown, now); // the opened row goes at once
        }
    }

    /// <summary>Puts the rows together (under the lock): the head line, then the items still to get, nearest first.</summary>
    private void Build(CollectSnapshot snapshot, Shown shown, long now)
    {
        var tracker = _tracker!;
        var rows = _order.Arrange(tracker.Rows(snapshot, now, shown.Chests, shown.Books, shown.Got, shown.Events));
        _epoch = $"{snapshot.Scene}:{_mapScreen}|{shown.Chests}{shown.Books}{shown.Got}{shown.Events}";
        var (chests, books) = tracker.Left(snapshot, now);
        var events = shown.Events ? tracker.EventsLeft(snapshot, now) : -1;
        var note = _state.Length > 0 ? _state : now - _failureAt < FailShowMs ? _failure : "";
        var list = new List<MeterRowView>(rows.Count + 1) { Header($"남은 상자 {chests} / 읽을거리 {books}" + (events >= 0 ? $" / 이벤트 {events}" : ""), note) };
        list.AddRange(rows.Select(Row));
        _rows = list;
    }

    /// <summary>The rows put together at the last change (asked by the window often; nothing is worked out here).</summary>
    public IReadOnlyList<MeterRowView> Rows()
    {
        lock (_gate) return _rows;
    }

    private string Epoch()
    {
        lock (_gate) return _epoch;
    }

    private static MeterRowView Header(string text, string note) =>
        new("", text, -1, note.Length > 0 ? "<color=#ffd98a>" + note + "</color>" : "", 0, false, 0, [], Key: "head");

    /// <summary>A row: the name, the distance with the arrow of its way and the height, and the stripe of its kind; a row got already is all see-through (no words added).</summary>
    internal static MeterRowView Row(CollectRow row)
    {
        var item = row.Item;
        var distance = CollectText.Distance(row.Distance, row.Rise, row.Arrow);
        return new MeterRowView("", CollectText.Name(item), -1, distance, 0, false, 0, [], StripeColor: CollectText.Stripe(item), ValueColumn: ValueColumn, FitName: true, Faded: row.Got, LivePoint: [item.X, item.Y, item.Z], Key: item.Uid.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Development build only, and only while the packet viewer is on (PacketDebug.Active, as the other development logs): %LOCALAPPDATA%\StarOverlay\collect-diag.txt gets
/// what the plugin saw and what the game answered to a press. The callers ask <see cref="On"/> first, so nothing is put together for it while it is off.
/// </summary>
internal static class CollectDiag
{
#if DEV_TOOLS
    private static int _lines;
    private static Func<bool>? _active;
#endif

    /// <summary>Whether the log is written now: a development build with the packet viewer on.</summary>
    internal static bool On
    {
        get
        {
#if DEV_TOOLS
            // the plugin is not built against the service: its PacketDebug.Active (development builds only) is found once in the app's own load context
            if (_active is null)
            {
                var getter = System.Runtime.Loader.AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => a.GetName().Name == "StarOverlay.Services")
                    ?.GetType("StarOverlay.Framework.PacketDebug")?.GetProperty("Active")?.GetMethod;
                _active = getter is null ? () => false : getter.CreateDelegate<Func<bool>>();
            }

            return _active();
#else
            return false;
#endif
        }
    }

    [System.Diagnostics.Conditional("DEV_TOOLS")]
    internal static void Write(string text)
    {
#if DEV_TOOLS
        if (!On || _lines >= 2000) return;
        _lines++;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
            Directory.CreateDirectory(folder);
            using var file = new FileStream(Path.Combine(folder, "collect-diag.txt"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
            file.Write(bytes, 0, bytes.Length);
        }
        catch (Exception)
        {
            // a log that cannot be written must not disturb the list
        }
#endif
    }
}

/// <summary>
/// After a thing to read was picked up, the handbook is read again at most <see cref="Reads"/> times: at the next look, then once more <see cref="GapMs"/> later when the item was
/// not in it yet (the game may write it a moment after the pick-up). It stops as soon as the item is there.
/// </summary>
internal sealed class BookRecheck
{
    internal const int Reads = 2;
    internal const long GapMs = 3000;

    private int _left;

    /// <summary>The thing to read that was picked up (-1: none).</summary>
    internal int Uid { get; private set; } = -1;

    internal bool Active => Uid >= 0 && _left > 0;

    /// <summary>When the next read is due (only while <see cref="Active"/>).</summary>
    internal long NextAt { get; private set; }

    internal void Start(int uid, long nowMs)
    {
        Uid = uid;
        _left = Reads;
        NextAt = nowMs; // the next look
    }

    internal bool Due(long nowMs) => Active && nowMs >= NextAt;

    /// <summary>A read was made (<paramref name="read"/>: the uids the handbook has; null: the read failed).</summary>
    internal void Done(IReadOnlySet<int>? read, long nowMs)
    {
        if (!Active) return;
        _left--;
        if (read is not null && read.Contains(Uid)) _left = 0;
        if (_left <= 0) Uid = -1;
        else NextAt = nowMs + GapMs;
    }
}
