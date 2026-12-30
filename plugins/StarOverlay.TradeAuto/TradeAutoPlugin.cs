using System.Globalization;
using StarOverlay.Framework;

namespace StarOverlay.TradeExchange;

/// <summary>
/// "거래소" (still in development: the name carries "&lt;dev&gt;", so only the development build has it). Everything is done in the plugin's own window (a form with two tabs):
/// <list type="bullet">
/// <item>"위탁 판매": sells stones for runo through the consignment sale. The rate and the total are typed with the game's keypad, one button starts and stops, the bar shows what is sold,
/// a big count-down the time left of the sale that is up, a dot the state. The plugin puts the total up, takes back what ended (which also collects the proceeds) and puts the rest up again,
/// until the whole total is sold, it is stopped or the stock is below the amount (<see cref="TradeAuto"/>). A new mail, the trade record's red dot or a system line about the sale makes it read the list at once.</item>
/// <item>"즐겨찾기": the game's favourites with their lowest price on sale and in the notice time ("공시"); a favourite with a limit and switched on gets one bought at the limit or less: on
/// sale at once, in the notice time right when it goes on sale. Then it switches off (its dot stays green) until the player switches it on again (<see cref="TradeWatch"/>).</item>
/// </list>
/// What is sold so far is saved in the setting "progress" ("total/sold/listed"), so it goes on after a restart; a new total and a start after it was done sell anew. The settings window only
/// has the pauses. The game requests go through the in-game agent (the game operations "trade.start" / "trade.poll").
/// </summary>
public sealed class TradeAutoPlugin : IPlugin
{
    private const string FormId = "trade";
    private const string EnabledKey = "enabled"; // the sale runs (it goes on after a restart)
    private const string RateKey = "rate";
    private const string TotalKey = "total";
    private const string ProgressKey = "progress";
    private const string TabKey = "tab";
    private const string WatchKey = "watch";
    private const string GapKey = "gap";
    private const string MarginKey = "margin";
    private const string RetryKey = "retry";
    private const string EveryKey = "watch-every";
    private const string StopAfterBuyKey = "stop-after-buy"; // a favourite switches off at its first buy (default on)
    private const string BuyGapKey = "buy-gap";               // the ms between two buy requests of a notice offer
    private const string BuyBeforeKey = "buy-before";         // from how long before the end of the notice time (ms)
    private const string BuyAfterKey = "buy-after";           // until how long after it (ms)
    private const string RowHeightKey = "row-height"; // the look of the favourites (the settings window, "즐겨찾기 표시")
    private const string RowGapKey = "row-gap";
    private const string RowFontKey = "font-size";
    internal const int DefaultRowHeight = 44, MinRowHeight = 30, MaxRowHeight = 80;
    internal const int DefaultRowGap = 3, MaxRowGap = 24;
    internal const int DefaultRowFont = 14, MinRowFont = 10, MaxRowFont = 24;
    private const int MaxNumber = 1_000_000_000;
    private const long StockEveryMs = 30_000; // the stones owned are read this often (the game's bag: no server request)
    private const long MailEveryMs = 1_000;   // while a sale is up the game's new mails are looked at this often (the game's mail data: no server request)
    private const string SaleColor = "#7be39a", WaitColor = "#8ab4f8", WarnColor = "#ffd98a", ErrorColor = "#ff8a8a", IdleColor = "#9ea9bb";

    private readonly object _save = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly long _unixAtStart = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); // the PC clock when _clock started: a time of _clock as Unix ms stays the same from snapshot to snapshot
    private readonly TradeSaleHints _hints = new();
    private string _hintsSeen = "";
    private CancellationTokenSource? _stop;
    private IPluginSettings? _settings;
    private TradeWatch? _watch;
    private volatile bool _want;      // what the player wants (the button): the loop starts or stops the sale to match
    private volatile int _tab;
    private long _rate;
    private long _total;
    private int _chatSeen;
    private DateTime _chatSince = DateTime.Now;

    public PluginInfo Info { get; } = new("trade.auto", "거래소 <dev>", "0.4.17");

    public void Load(IPluginContext context)
    {
        _settings = context.Settings;
        var link = new TradeGameLink(context.Game);
        var auto = new TradeAuto(link, text => TradeDiag.Write(text));
        var watch = _watch = new TradeWatch(link, text => TradeDiag.Write("[watch] " + text));
        foreach (var (id, rule) in TradeWatch.Read(context.Settings.Get(WatchKey))) watch.SetRule(id, rule);
        watch.OnBought = (id, guid, price) =>
        {
            TradeDiag.Write($"[watch] bought {id} {guid} at {price}: switched off");
            Save(WatchKey, TradeWatch.Write(watch.Rules)); // the favourite is off now (one buy per switching on)
        };
        watch.OnRulesChanged = () => Save(WatchKey, TradeWatch.Write(watch.Rules)); // a check cleared the green marks of the buys before it
        _rate = Number(context.Settings.Get(RateKey));
        _total = Number(context.Settings.Get(TotalKey));
        _want = context.Settings.Get(EnabledKey) == "true";
        _tab = context.Settings.Get(TabKey) == "1" ? 1 : 0;

        context.Ui.SetDefaultSize(0.1845833, 0.1961111);
        context.Ui.AddForm(FormId, () => _tab == 1 ? Favorites(watch) : Sale(auto), (name, value) => Pressed(name, value));
        context.Controls.UseFrameButton(0, "⚙️", opensSettings: true);
        // the settings window: only the pauses and the look of the favourites (switching and the numbers stay in the window)
        context.Controls.AddGroup("group-timing", "동작");
        context.Controls.AddText(GapKey, "요청 간격 (초)", "3", 1, 30, 1);
        context.Controls.Hint(GapKey, "판매가 끝났을 때 목록 확인, 회수, 다시 올리기 사이에 쉬는 시간");
        context.Controls.AddText(MarginKey, "회수 여유 시간 (초)", "3", 0, 60, 1);
        context.Controls.Hint(MarginKey, "남은 시간이 끝나고 이만큼 지난 뒤 회수합니다");
        context.Controls.AddText(RetryKey, "실패 후 다시 시도 (초)", "10", 5, 300, 5);
        context.Controls.Hint(RetryKey, "요청이 실패하면 이만큼 쉬고, 계속 실패하면 두 배씩 늘려 최대 10분까지 쉽니다");
        context.Controls.AddText(EveryKey, "즐겨찾기 확인 간격 (초)", "600", (int)(TradeWatch.MinIntervalMs / 1000), 3600, -1);
        context.Controls.Hint(EveryKey, "즐겨찾기의 최저가를 이 간격으로 확인합니다 (공시는 1시간이라 10분이면 충분, 최소 5초)");
        context.Controls.AddText(BuyGapKey, "구매 요청 간격 (ms)", TradeWatch.DefaultAttemptGapMs.ToString(CultureInfo.InvariantCulture),
            (int)TradeWatch.MinAttemptGapMs, (int)TradeWatch.MaxAttemptGapMs, 10);
        context.Controls.Hint(BuyGapKey, "공시 매물이 공개될 때 보내는 구매 요청 사이의 간격입니다");
        context.Controls.AddText(BuyBeforeKey, "구매 시작 (공개 전, ms)", TradeWatch.DefaultAttemptBeforeMs.ToString(CultureInfo.InvariantCulture), 0, (int)TradeWatch.MaxAttemptBeforeMs, 100);
        context.Controls.Hint(BuyBeforeKey, "공개 시각보다 이만큼 먼저 첫 구매 요청을 보냅니다");
        context.Controls.AddText(BuyAfterKey, "구매 끝 (공개 후, ms)", TradeWatch.DefaultAttemptAfterMs.ToString(CultureInfo.InvariantCulture), 0, (int)TradeWatch.MaxAttemptAfterMs, 100);
        context.Controls.Hint(BuyAfterKey, "공개 시각 뒤 이만큼까지 간격마다 구매 요청을 보내고, 사면 바로 멈춥니다");
        context.Controls.AddToggle(StopAfterBuyKey, "구매하면 끄기", true);
        context.Controls.Hint(StopAfterBuyKey, "켜짐: 1개 사면 그 항목을 끕니다. 꺼짐: 상한 이하 매물이 올라오는 동안 1개씩 계속 삽니다 (상한 가격이 안전장치)");
        context.Controls.AddGroup("group-look", "즐겨찾기 표시");
        context.Controls.AddText(RowHeightKey, "줄 높이", DefaultRowHeight.ToString(CultureInfo.InvariantCulture), MinRowHeight, MaxRowHeight);
        context.Controls.Hint(RowHeightKey, "즐겨찾기 한 줄의 높이입니다 (상한 칸과 켜짐/꺼짐 버튼도 같이 커집니다)");
        context.Controls.AddText(RowGapKey, "줄 간격", DefaultRowGap.ToString(CultureInfo.InvariantCulture), 0, MaxRowGap);
        context.Controls.AddText(RowFontKey, "글자 크기", DefaultRowFont.ToString(CultureInfo.InvariantCulture), MinRowFont, MaxRowFont);
        context.Controls.Hint(RowFontKey, "항목 이름의 글자 크기입니다 (가격 줄은 조금 작게)");

        auto.Persist = (total, sold, listed) => Save(ProgressKey, $"{total}/{sold}/{listed}");
        var saved = (context.Settings.Get(ProgressKey) ?? "").Split('/');
        if (_total > 0 && saved.Length == 3 && long.TryParse(saved[0], out var savedTotal) && savedTotal == _total
            && long.TryParse(saved[1], out var sold) && long.TryParse(saved[2], out var listed))
            auto.Restore(_total, sold, listed); // the same total as before: the counting goes on

        _stop = new CancellationTokenSource();
        _ = Loop(link, auto, watch, _stop.Token);
    }

    public void Unload()
    {
        _stop?.Cancel();
        _stop = null;
    }

    /// <summary>
    /// What the player pressed: a tab, a number typed into a box (kept and saved at once; the loop hands it on), the sale's button (start / stop; the boxes cannot be changed while the sale
    /// runs), the limit of a favourite or its switch.
    /// </summary>
    private void Pressed(string name, string value)
    {
        if (name == "tab")
        {
            _tab = value == "1" ? 1 : 0;
            Save(TabKey, _tab.ToString(CultureInfo.InvariantCulture));
            return;
        }

        if (name.StartsWith("limit:", StringComparison.Ordinal) || name.StartsWith("switch:", StringComparison.Ordinal))
        {
            var watch = _watch;
            if (watch is null || !int.TryParse(name[(name.IndexOf(':') + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return;
            var rule = watch.RuleOf(id);
            rule = name.StartsWith("limit:", StringComparison.Ordinal) ? rule with { Limit = Math.Min(MaxNumber, Number(value)) } : rule with { On = !rule.On, Ordered = false }; // switched by hand: no longer "off because one was bought"
            watch.SetRule(id, rule);
            Save(WatchKey, TradeWatch.Write(watch.Rules));
            if (rule is { On: true, Limit: > 0 }) watch.CheckSoon(); // switched on: look now, not in ten minutes
            Wake();
            return;
        }

        switch (name)
        {
            case "action":
                _want = !_want;
                Save(EnabledKey, _want ? "true" : "false");
                break;
            case RateKey when !_want:
                Interlocked.Exchange(ref _rate, Math.Min(MaxNumber, Number(value)));
                Save(RateKey, Interlocked.Read(ref _rate).ToString(CultureInfo.InvariantCulture));
                break;
            case TotalKey when !_want:
                Interlocked.Exchange(ref _total, Math.Min(MaxNumber, Number(value)));
                Save(TotalKey, Interlocked.Read(ref _total).ToString(CultureInfo.InvariantCulture));
                break;
            default:
                return;
        }

        Wake();
    }

    private void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { } // the loop acts now, not at its next second
    }

    private void Save(string key, string value)
    {
        lock (_save) _settings?.Set(key, value);
    }

    private string? Read(string key)
    {
        lock (_save) return _settings?.Get(key);
    }

    /// <summary>"Not yet": a time far enough back that <see cref="Due"/> says due at once and nothing overflows (long.MinValue did: now - long.MinValue wraps to a negative
    /// number, so the mail look and the stock read never came).</summary>
    internal const long Never = long.MinValue / 4;

    /// <summary>Whether something done at <paramref name="last"/> is due again at <paramref name="now"/> (every <paramref name="every"/> ms).</summary>
    internal static bool Due(long now, long last, long every) => now - last >= every;

    private async Task Loop(TradeGameLink link, TradeAuto auto, TradeWatch watch, CancellationToken stop)
    {
        var applied = false; // what was last handed to the sale (it may stop by itself: done, too few stones, no numbers)
        var stockAt = Never;
        var mailAt = Never;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                auto.Tune(Seconds(GapKey, 3) * 1000, Seconds(MarginKey, 3) * 1000, Seconds(RetryKey, 10) * 1000);
                watch.Tune(Seconds(EveryKey, TradeWatch.DefaultIntervalMs / 1000) * 1000);
                watch.StopAfterBuy = (Read(StopAfterBuyKey) ?? "true") == "true";
                watch.AttemptGapMs = Look(BuyGapKey, (int)TradeWatch.DefaultAttemptGapMs, (int)TradeWatch.MinAttemptGapMs, (int)TradeWatch.MaxAttemptGapMs);
                watch.AttemptBeforeMs = Look(BuyBeforeKey, (int)TradeWatch.DefaultAttemptBeforeMs, 0, (int)TradeWatch.MaxAttemptBeforeMs);
                watch.AttemptAfterMs = Look(BuyAfterKey, (int)TradeWatch.DefaultAttemptAfterMs, 0, (int)TradeWatch.MaxAttemptAfterMs);
                auto.Configure(Interlocked.Read(ref _total), (int)Math.Min(int.MaxValue, Interlocked.Read(ref _rate)));
                var want = _want;
                if (want != applied)
                {
                    auto.Enable(want);
                    applied = want;
                }

                // hints that something of the sale was sold: a new mail, the trade record's red dot (the game's data) or a system line in the chat; none is a server request
                if (auto.Enabled && auto.Listed > 0 && Due(_clock.ElapsedMilliseconds, mailAt, MailEveryMs))
                {
                    mailAt = _clock.ElapsedMilliseconds;
                    if (await NewMail(link)) auto.NoteSignal();
                }

                if (ChatHint() && auto.Enabled && auto.Listed > 0) auto.NoteSignal();

                await auto.Step(_clock.ElapsedMilliseconds);
                if (applied && !auto.Enabled)
                {
                    // it stopped by itself (the state says why): the button shows "start" again
                    applied = false;
                    if (_want)
                    {
                        _want = false;
                        Save(EnabledKey, "false");
                    }
                }

                await watch.Step(_clock.ElapsedMilliseconds);
                if (Due(_clock.ElapsedMilliseconds, stockAt, StockEveryMs))
                {
                    stockAt = _clock.ElapsedMilliseconds;
                    await auto.ReadStock();
                }

                // a buy due at the end of a notice time is not late: the loop wakes for it, else once a second
                var wait = (int)Math.Clamp(watch.NextAt - _clock.ElapsedMilliseconds, 10, 1000);
                await _wake.WaitAsync(wait, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                TradeDiag.Write("loop error: " + e.Message);
                try { await Task.Delay(5000, stop); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>A hint the game holds that something of the sale was sold (a new mail or the trade record's red dot counting up; no server request).</summary>
    private async Task<bool> NewMail(TradeGameLink link)
    {
        var hints = await link.HintsAsync();
        if (!hints.Ok) return false;
        var seen = $"mails={string.Join(",", hints.Value!.Mails)} red={hints.Value.Red}";
        if (seen != _hintsSeen)
        {
            _hintsSeen = seen;
            TradeDiag.Write("sale hints: " + seen); // only when they change (the look comes every second)
        }

        if (!_hints.Look(hints.Value)) return false;
        TradeDiag.Write("sale hint while selling: " + _hints.Last);
        return true;
    }

    /// <summary>
    /// A new system or notice line of the chat that speaks of the sale ("위탁", "장미석", "판매", "거래소"): written to the development log (its exact words are not known yet) and taken as a hint
    /// when it says "위탁" and "판매".
    /// </summary>
    private bool ChatHint()
    {
        var generation = LiveChat.Generation;
        if (generation == _chatSeen) return false;
        _chatSeen = generation;
        var hint = false;
        var newest = _chatSince;
        foreach (var line in LiveChat.Lines)
        {
            if (line.At <= _chatSince || line.Channel is not ("시스템" or "공지")) continue;
            if (line.At > newest) newest = line.At;
            var text = line.Text;
            if (!(text.Contains("위탁") || text.Contains("장미석") || text.Contains("판매") || text.Contains("거래소"))) continue;
            TradeDiag.Write($"chat [{line.Channel}] {line.Name}: {text}");
            if (text.Contains("위탁") && text.Contains("판매")) hint = true;
        }

        _chatSince = newest;
        return hint;
    }

    /// <summary>A number of the look from the settings, in its range (the default when it is not a number).</summary>
    private int Look(string key, int fallback, int min, int max) =>
        int.TryParse(Read(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, min, max) : fallback;

    private long Seconds(string key, long fallback)
    {
        var value = Number(Read(key));
        return value > 0 ? value : fallback;
    }

    private static readonly IReadOnlyList<string> TabNames = ["위탁 판매", "즐겨찾기"];

    /// <summary>
    /// The sale tab, three lines in the window: the state (with the next check when there is no count-down) and the stones owned; the two boxes with the button at their end; the bar of
    /// what is sold with the count-down of the sale that is up ("남은 시간 42:13 · 추정").
    /// </summary>
    internal FormView Sale(TradeAuto auto)
    {
        var running = _want;
        var total = Interlocked.Read(ref _total);
        var rate = Interlocked.Read(ref _rate);
        // the sale is about to start or stop (the loop has not got to it yet): the window already shows where it goes
        var status = running && !auto.Enabled && auto.Status is not (TradeStatus.Done or TradeStatus.NoStock or TradeStatus.BadInput) ? TradeStatus.Waiting
            : !running && auto.Enabled ? TradeStatus.Off
            : auto.Status;
        var sold = auto.Total == total ? auto.Sold : 0;
        var finished = auto.Total == total && auto.Finished;
        var timer = auto.Listed > 0 && auto.SaleEndAt > 0 && auto.Total == total;
        return new FormView
        {
            Tabs = TabNames,
            Tab = 0,
            Title = "장미석 위탁 판매",
            Note = auto.Stock >= 0 ? $"보유 {auto.Stock:N0}" : "",
            Fields =
            [
                new FormFieldView(RateKey, "환율", rate > 0 ? rate.ToString("N0", CultureInfo.InvariantCulture) : "", running),
                new FormFieldView(TotalKey, "판매할 총량", total > 0 ? total.ToString("N0", CultureInfo.InvariantCulture) : "", running),
            ],
            Progress = total > 0 ? (double)sold / total : 0,
            ProgressText = total > 0 ? $"판매 {sold:N0} / {total:N0}" : "총량을 입력하세요",
            ProgressColor = finished ? SaleColor : "",
            TimerEndsAtMs = timer ? _unixAtStart + auto.SaleEndAt : 0,
            TimerLabel = "남은 시간",
            TimerNote = timer && auto.SaleEndEstimated ? "추정" : "",
            State = status == TradeStatus.BadInput ? BadInputText(rate, total) : TradeAuto.Describe(status, auto.Why),
            StateColor = TradeAuto.ColorOf(status),
            Detail = timer ? "" : Detail(auto, status),
            Action = running ? "정지" : finished ? "새로 판매 시작" : sold > 0 ? "이어서 판매" : "판매 시작",
            ActionStops = running,
        };
    }

    /// <summary>Why the numbers are not taken: the rate the game allows (400 ~ 600) or a total below one sale (10).</summary>
    private static string BadInputText(long rate, long total) =>
        rate > 0 && (rate < TradeAuto.MinRate || rate > TradeAuto.MaxRate) ? $"환율은 {TradeAuto.MinRate}~{TradeAuto.MaxRate} 사이로 입력해 주세요"
        : total > 0 && total < TradeAuto.MinPerSale ? $"총량은 {TradeAuto.MinPerSale}개 이상 입력해 주세요"
        : TradeAuto.Describe(TradeStatus.BadInput, "");

    /// <summary>
    /// The favourites tab: a row per favourite (its lowest prices on sale and in the notice time, "공개 12:34 후 구매" while an offer at the limit waits for its notice time to end, the limit
    /// and the switch), the state and the next check. The dot: see MarkOf.
    /// </summary>
    private static readonly StringComparer KoreanNames = StringComparer.Create(CultureInfo.GetCultureInfo("ko-KR"), ignoreCase: true);

    /// <summary>The order of the rows on the screen only (the buys keep their own order): the favourites switched on first, then those off (one bought counts as off), each by name (가나다).</summary>
    internal static IReadOnlyList<TradeWatchItem> Ordered(TradeWatch watch) =>
        watch.Items.OrderBy(item => watch.RuleOf(item.ConfigId).On ? 0 : 1).ThenBy(item => item.Name, KoreanNames).ThenBy(item => item.ConfigId).ToList();

    /// <summary>
    /// The dot of a favourite (the colours of the sale's state dot): green = one was bought (until the next check), red = a buy failed (until the next check), yellow = switched on and an
    /// offer at the limit or less is there or waits for its notice time to end (being bought), blue = switched on and watching, grey = everything else (off, or no limit).
    /// </summary>
    internal static string MarkOf(TradeWatchItem item, TradeWatchRule rule)
    {
        if (item.Bought) return SaleColor;
        if (item.Trouble) return ErrorColor;
        if (rule is not { On: true, Limit: > 0 }) return IdleColor;
        var fits = item.BuyAt > 0 || (item.MinPrice > 0 && item.MinPrice <= rule.Limit) || (item.NoticeMin > 0 && item.NoticeMin <= rule.Limit);
        return fits ? WarnColor : WaitColor;
    }

    internal FormView Favorites(TradeWatch watch)
    {
        var now = _clock.ElapsedMilliseconds;
        var rows = new List<FormRowView>();
        foreach (var item in Ordered(watch))
        {
            var rule = watch.RuleOf(item.ConfigId);
            var tags = new List<FormTagView>();
            if (item.OnSale) tags.Add(new FormTagView("일반", item.MinPrice > 0 ? item.MinPrice.ToString("N0", CultureInfo.InvariantCulture) : "없음"));
            if (item.InNotice) tags.Add(new FormTagView("공시", item.NoticeMin > 0 ? item.NoticeMin.ToString("N0", CultureInfo.InvariantCulture) : "없음", WarnColor));
            if (item.BuyAt > 0) tags.Add(new FormTagView("공개", (item.BuyAt > now ? Clock(item.BuyAt - now) + " 후 구매" : "구매 중") + (item.Queued > 0 ? $" · {item.Queued}개 대기" : ""), WaitColor));
            var id = item.ConfigId.ToString(CultureInfo.InvariantCulture);
            rows.Add(new FormRowView(id, item.Name)
            {
                Mark = MarkOf(item, rule),
                Tags = tags,
                Field = "limit:" + id,
                FieldLabel = "상한",
                FieldValue = rule.Limit > 0 ? rule.Limit.ToString("N0", CultureInfo.InvariantCulture) : "",
                On = rule.On,
            });
        }

        var (state, color) = watch.Status switch
        {
            TradeWatchStatus.Checking => ("확인 중", WaitColor),
            TradeWatchStatus.Buying => ("구매 중", WaitColor),
            TradeWatchStatus.NoModule => ("거래소를 한 번 열어 주세요", WarnColor),
            TradeWatchStatus.Error => (watch.Why.Length > 0 ? "오류: " + watch.Why : "오류", ErrorColor),
            _ => ("대기", IdleColor),
        };
        var left = watch.CheckAt - now;
        return new FormView
        {
            Tabs = TabNames,
            Tab = 1, // no title: the tab says it
            Rows = rows,
            RowsEmpty = "게임 거래소에서 즐겨찾기한 항목이 여기에 보입니다",
            RowHeight = Look(RowHeightKey, DefaultRowHeight, MinRowHeight, MaxRowHeight),
            RowGap = Look(RowGapKey, DefaultRowGap, 0, MaxRowGap),
            RowFont = Look(RowFontKey, DefaultRowFont, MinRowFont, MaxRowFont),
            State = state,
            StateColor = color,
            Detail = watch.Status is TradeWatchStatus.Waiting or TradeWatchStatus.Error && left > 0 ? "다음 확인 " + After(left) : "",
        };
    }

    /// <summary>"12:34" (minutes and seconds), "1:02:03" from an hour on.</summary>
    internal static string Clock(long ms)
    {
        var seconds = Math.Max(0, (long)Math.Ceiling(ms / 1000.0));
        return seconds >= 3600 ? $"{seconds / 3600}:{seconds % 3600 / 60:00}:{seconds % 60:00}" : $"{seconds / 60:00}:{seconds % 60:00}";
    }
    /// <summary>The grey text at the right of the state: when the next check comes (while selling with no count-down, or the next try after a failure).</summary>
    private string Detail(TradeAuto auto, TradeStatus status)
    {
        if (status == TradeStatus.Selling && auto.EndUnknown) return "종료 시각 모름";
        if (status is not (TradeStatus.Selling or TradeStatus.Error or TradeStatus.NoModule)) return "";
        var left = auto.NextAt - _clock.ElapsedMilliseconds;
        if (left <= 0) return "";
        return (status == TradeStatus.Selling ? "다음 확인 " : "다시 시도 ") + After(left);
    }

    /// <summary>"1시간 5분 후", "32분 후", "40초 후".</summary>
    internal static string After(long ms)
    {
        var seconds = (long)Math.Ceiling(ms / 1000.0);
        if (seconds >= 3600) return $"{seconds / 3600}시간 {seconds % 3600 / 60}분 후";
        if (seconds >= 60) return $"{(seconds + 59) / 60}분 후";
        return $"{seconds}초 후";
    }

    /// <summary>The number the player typed (spaces and commas allowed); 0 when it is not a positive whole number.</summary>
    internal static long Number(string? text) =>
        long.TryParse((text ?? "").Replace(",", "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : 0;
}
