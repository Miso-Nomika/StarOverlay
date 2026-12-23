using System.Globalization;

namespace StarOverlay.Framework;

/// <summary>One of the player's consignment sales on the game's exchange ("거래소"): <paramref name="EndMs"/> is the game's clock (ms) when the sale time ends.</summary>
public sealed record TradeEntry(string Guid, int Num, int Rate, long EndMs);

/// <summary>The player's sales as the game gave them, with the game's clock at that moment (<paramref name="NowMs"/>, 0 when the game did not tell).</summary>
public sealed record TradeListing(long NowMs, IReadOnlyList<TradeEntry> Entries);

public enum TradeOutcomeKind { Ok, NoModule, Failed }

/// <summary>What one game request gave: <see cref="TradeOutcomeKind.NoModule"/> = the game has not loaded the exchange yet, <see cref="TradeOutcomeKind.Failed"/> = anything else (<paramref name="Why"/>).</summary>
public sealed record TradeOutcome<T>(TradeOutcomeKind Kind, T? Value, string Why = "")
{
    public bool Ok => Kind == TradeOutcomeKind.Ok;

    public static TradeOutcome<T> Success(T value) => new(TradeOutcomeKind.Ok, value);

    public static TradeOutcome<T> Fail(string why) => new(TradeOutcomeKind.Failed, default, why);

    public static TradeOutcome<T> Missing() => new(TradeOutcomeKind.NoModule, default, "nomodule");
}

/// <summary>What the automatic sale needs from the game (the in-game agent calls the game's own exchange functions).</summary>
public interface ITradeGame
{
    /// <summary>How many of the item are owned.</summary>
    Task<TradeOutcome<long>> StockAsync();

    /// <summary>The player's sales now (a server request).</summary>
    Task<TradeOutcome<TradeListing>> ListAsync();

    /// <summary>The sales the game already holds (no server request).</summary>
    Task<TradeOutcome<TradeListing>> CachedListAsync();

    /// <summary>Puts <paramref name="num"/> up for sale at <paramref name="rate"/>.</summary>
    Task<TradeOutcome<bool>> SaleAsync(int num, int rate);

    /// <summary>Takes back (or collects the proceeds of) the sale <paramref name="guid"/>.</summary>
    Task<TradeOutcome<bool>> TakeAsync(string guid);
}

public enum TradeStatus { Off, Waiting, Selling, Taking, NoStock, NoModule, Error, BadInput, Done }

/// <summary>
/// The automatic consignment sale of the plugin "거래소": sells a total amount of the stone for runo. It puts the amount that is left up, waits for the end time of the sale,
/// takes back what ended (or sold out; that also collects the proceeds), counts what was sold and puts the rest up again at the same rate, until the whole total is sold
/// (<see cref="TradeStatus.Done"/>), it is stopped or the stock is below the amount. It stops by itself when it is done, when the stock is too low and when the numbers are missing
/// (<see cref="Enabled"/> turns false, the state stays). What is sold is counted from the sale in the game's list (its number is taken as the amount that is not sold yet: unverified)
/// and handed to <see cref="Persist"/>, so it goes on after a restart; started again after it was done, it sells the total anew.
/// Server requests are made only when needed: the list once when started, one sale when putting up, and at the end time of a sale the list, the take and the sale again once each
/// (after a sale the list is read from the game's own cache, which is no request, and only asked for when the new sale is not in it). Nothing is asked in between; a failed request is
/// tried again after a longer and longer pause. It knows no clock of its own (<c>Step</c> gets "now" in ms), so it can be tested.
/// </summary>
public sealed class TradeAuto
{
    public const long RequestGapMs = 3000;       // between two requests (default; Tune)
    public const long EndMarginMs = 3000;        // after the end time of a sale (default; Tune)
    public const long SaleHoldMs = 90_000;       // after a sale was put up: until then a sale missing in the list is not counted as sold
    public const long UnknownEndMs = 600_000;    // when the end time of a sale is not known, the game's own data (no request) is looked at again after this
    public const long MaxBackoffMs = 600_000;
    public const long FirstBackoffMs = 10_000;   // the first pause after a failure (default; Tune)
    public const long SaleMs = 3_600_000;        // how long a sale is up: StallRule.SaleEndTime = 3600 s (measured in the game's table)
    public const int MinRate = 400;              // the rate the game takes: StallRule.SaleMin / trade_data.MinDiamondTax ..
    public const int MaxRate = 600;              // .. StallRule.SaleMax / trade_data.MaxDiamondTax
    public const long MinPerSale = 10;           // one sale holds at least StallRule.SaleNumMin ..
    public const long MaxPerSale = 9999;         // .. and at most StallRule.SaleNumMax stones
    public const long SignalGapMs = 30_000;      // a hint that something was sold (a new mail, a system line) makes the list be read, at most this often

    private readonly ITradeGame _game;
    private readonly Action<string>? _note;
    private readonly List<(TradeEntry Entry, long EndAt)> _entries = [];
    private readonly HashSet<string> _taken = [];
    private bool _enabled;
    private long _gapMs = RequestGapMs;
    private long _marginMs = EndMarginMs;
    private long _retryMs = FirstBackoffMs;
    private bool _needList = true;
    private bool _needCache;     // the end time of the sale that is up is not known: look at the game's own data (no server request)
    private bool _endUnknown;
    private bool _endEstimated;  // the end time shown is when the sale was put up plus the sale time (the game did not tell it)
    private long _listedAt;      // when the sale that is up was put up (0: not known, e.g. after a restart)
    private bool _signal;
    private long _signalNotBefore;
    private long _nextAt;
    private long _saleHoldUntil;
    private int _fails;
    private long _total;
    private long _sold;     // sold and counted
    private long _listed;   // the amount of the sale that is up now (not counted yet), 0 when none
    private bool _seenUp;   // the sale put up was seen in a list: missing from a later one, it was sold (no waiting for SaleHoldMs)
    private long _partial;  // of that, what the list shows as sold already (for the display)
    private int _rate;

    public TradeAuto(ITradeGame game, Action<string>? note = null)
    {
        _game = game;
        _note = note;
    }

    public TradeStatus Status { get; private set; } = TradeStatus.Off;

    /// <summary>The reason of the last <see cref="TradeStatus.Error"/>.</summary>
    public string Why { get; private set; } = "";

    /// <summary>Called when the counting changed: total, sold, listed (the plugin saves them in its settings).</summary>
    public Action<long, long, long>? Persist { get; set; }

    public bool Enabled => _enabled;

    public long Total => _total;

    public int Rate => _rate;

    /// <summary>What is left to sell: the total less what was sold, also what the list shows as sold in the sale that is up.</summary>
    public long Remaining => Math.Max(0, _total - _sold - _partial);

    /// <summary>What was sold of the total so far (also what the list shows as sold in the sale that is up).</summary>
    public long Sold => Math.Min(_total, _sold + _partial);

    /// <summary>When (the clock of <c>Step</c>) the next step is due: the end of the sale that is up, or the next try after a failure.</summary>
    public long NextAt => _nextAt;

    /// <summary>A sale is up whose end time the game did not tell (nor is it known when it was put up).</summary>
    public bool EndUnknown => _endUnknown;

    /// <summary>The amount of the sale that is up (0: none).</summary>
    public long Listed => _listed;

    /// <summary>When the sale that is up ends (the clock of <c>Step</c>; 0: no sale up or not known). It is taken back the margin (Tune) after that.</summary>
    public long SaleEndAt { get; private set; }

    /// <summary><see cref="SaleEndAt"/> is when the sale was put up plus the sale time (the game did not tell the end).</summary>
    public bool SaleEndEstimated => _endEstimated;

    /// <summary>
    /// A hint that something of the sale that is up may have been sold (a new mail, a system line): the list is read once at the next step (at most every <see cref="SignalGapMs"/>), so the
    /// count and the state follow at once and a sale that sold out is taken back (the proceeds collected) and the rest put up. Ignored while no sale is up.
    /// </summary>
    public void NoteSignal() => _signal = true;

    /// <summary>The stones owned as last read (<see cref="ReadStock"/> or before a sale); -1 while not known.</summary>
    public long Stock { get; private set; } = -1;

    /// <summary>The pauses the player can adjust: between two requests, after the end time of a sale and the first pause after a failure (ms).</summary>
    public void Tune(long gapMs, long marginMs, long retryMs)
    {
        _gapMs = Math.Clamp(gapMs, 500, 60_000);
        _marginMs = Math.Clamp(marginMs, 0, 120_000);
        _retryMs = Math.Clamp(retryMs, 1000, MaxBackoffMs);
    }

    /// <summary>Reads the stones owned (no server request: the game's bag).</summary>
    public async Task ReadStock()
    {
        var stock = await _game.StockAsync();
        if (stock.Ok) Stock = stock.Value;
    }

    /// <summary>The counting saved earlier, for the same total (call before <see cref="Configure"/>).</summary>
    public void Restore(long total, long sold, long listed)
    {
        _total = total;
        _sold = Math.Clamp(sold, 0, total);
        _listed = Math.Clamp(listed, 0, Math.Max(0, total - _sold));
        _partial = 0;
    }

    /// <summary>The terms: the total to sell and the rate. A new total counts from the start; a new rate counts from the next sale.</summary>
    public void Configure(long total, int rate)
    {
        var changed = false;
        if (total != _total)
        {
            _total = total;
            _sold = _listed = _partial = 0;
            _listedAt = SaleEndAt = 0;
            _endEstimated = false;
            Persist?.Invoke(_total, 0, 0);
            changed = true;
        }

        if (rate != _rate)
        {
            _rate = rate;
            changed = true;
        }

        // stopped after it was done, short of stones or without numbers: new numbers clear that state
        if (changed && !_enabled && Status is TradeStatus.Done or TradeStatus.NoStock or TradeStatus.BadInput) Status = TradeStatus.Off;
    }

    /// <summary>Starts or stops. Starting reads the list once; started again after the whole total was sold, it sells the total anew (before that, the counting goes on).</summary>
    public void Enable(bool on)
    {
        if (!on)
        {
            _enabled = false;
            Status = TradeStatus.Off;
            return;
        }

        if (!ValidTerms)
        {
            _enabled = false;
            Status = TradeStatus.BadInput; // nothing is asked without both numbers (the rate in the range of the game, the total at least one sale)
            return;
        }

        if (Finished)
        {
            _sold = _listed = _partial = 0;
            Persist?.Invoke(_total, 0, 0);
        }

        _enabled = true;
        Resume();
    }

    /// <summary>The whole total was sold (or what is left is less than one sale may hold) and nothing is up any more.</summary>
    public bool Finished => _total > 0 && _listed == 0 && _total - _sold < MinPerSale;

    /// <summary>The rate is one the game takes and the total is at least one sale.</summary>
    public bool ValidTerms => _rate >= MinRate && _rate <= MaxRate && _total >= MinPerSale;

    /// <summary>Stops by itself; the state says why.</summary>
    private void Halt(TradeStatus why)
    {
        _enabled = false;
        Status = why;
    }

    private void Resume()
    {
        _needList = true;
        _needCache = false;
        _endUnknown = false;
        _entries.Clear();
        _nextAt = 0;
        _fails = 0;
        _saleHoldUntil = 0;
        Why = "";
        if (_enabled) Status = TradeStatus.Waiting;
    }

    /// <summary>The time to wait after <paramref name="fails"/> failures in a row: <paramref name="firstMs"/> (10 s), doubled each time, at most 10 minutes.</summary>
    public static long Backoff(int fails, long firstMs = FirstBackoffMs)
    {
        if (fails <= 0) return 0;
        var shift = Math.Min(fails - 1, 10);
        return Math.Min(MaxBackoffMs, firstMs << shift);
    }

    /// <summary>A time of the game as ms: the game gives ms (a value that looks like seconds is taken as seconds).</summary>
    public static long ToMs(long value) => value <= 0 ? 0 : value < 100_000_000_000L ? value * 1000 : value;

    private static bool Takeable((TradeEntry Entry, long EndAt) item, long now) => item.Entry.Num <= 0 || (item.EndAt > 0 && item.EndAt <= now);

    /// <summary>Does at most one request when one is due.</summary>
    public async Task Step(long now)
    {
        if (!_enabled) return;
        if (_signal)
        {
            // something may have been sold: read the list now (once), unless no sale is up or it was read a moment ago
            if (_listed > 0 && now >= _signalNotBefore)
            {
                _signal = false;
                _signalNotBefore = now + SignalGapMs;
                _needList = true;
                _needCache = false;
                _nextAt = Math.Min(_nextAt, now);
                Note("sold hint: the list is read");
            }
            else if (_listed == 0) _signal = false;
        }

        if (now < _nextAt) return;
        if (!ValidTerms)
        {
            Halt(TradeStatus.BadInput);
            return;
        }

        if (Finished && _entries.All(item => item.Entry.Rate != _rate))
        {
            Halt(TradeStatus.Done);
            return;
        }

        if (_needList)
        {
            var list = await _game.ListAsync();
            Note($"list: {(list.Ok ? list.Value!.Entries.Count + " sales" : list.Why)}");
            if (!Accept(list, now)) return;
            _needList = false;
            Adopt(list.Value!, now, fromServer: true);
            _nextAt = now + _gapMs;
            return;
        }

        if (_needCache)
        {
            var cached = await _game.CachedListAsync(); // what the game holds: not a server request
            _needCache = false;
            if (Accept(cached, now))
            {
                Adopt(cached.Value!, now);
                _nextAt = now + _gapMs;
            }

            return;
        }

        var due = _entries.FindIndex(item => Takeable(item, now));
        if (due >= 0)
        {
            Status = TradeStatus.Taking;
            var item = _entries[due];
            var taken = await _game.TakeAsync(item.Entry.Guid);
            Note($"take {item.Entry.Guid}: {(taken.Ok ? "ok" : taken.Why)}");
            if (!Accept(taken, now)) return;
            _entries.RemoveAt(due);
            _taken.Add(item.Entry.Guid);
            if (item.Entry.Rate == _rate && _listed > 0) Count(_listed - Math.Max(0, item.Entry.Num));
            _nextAt = now + _gapMs;
            return;
        }

        if (Finished)
        {
            SaleEndAt = 0;
            Halt(TradeStatus.Done);
            return;
        }

        var running = _entries.Where(item => item.Entry.Rate == _rate).ToList();
        if (running.Count > 0 || (_listed > 0 && now < _saleHoldUntil))
        {
            // nothing to ask until the sale ends: wake at its end time (then the list is read, the sale taken back and the rest put up)
            Status = TradeStatus.Selling;
            var ends = running.Where(item => item.EndAt > 0).Select(item => item.EndAt).ToList();
            _endUnknown = running.Count > 0 && ends.Count == 0;
            SaleEndAt = ends.Count > 0 ? ends.Min() : _listedAt > 0 ? _listedAt + SaleMs : 0;
            if (ends.Count > 0)
            {
                // the timer of the sale ends: then (and the margin) the list is read, the sale taken back and the rest put up
                _nextAt = Math.Max(ends.Min() + _marginMs, now + _gapMs);
                _needList = true;
            }
            else if (running.Count > 0)
            {
                // the end time is not known: no server request is made for it; the game's own data is looked at now and then, else it just waits
                _nextAt = now + UnknownEndMs;
                _needCache = true;
            }
            else
            {
                _nextAt = _saleHoldUntil;
                _needList = true;
            }

            return;
        }

        await PutUp(now);
    }

    /// <summary>Takes the list of sales as it is now: the sales, the counting of the sale that is up.</summary>
    private void Adopt(TradeListing listing, long now, bool fromServer = false)
    {
        var basis = ToMs(listing.NowMs);
        _entries.Clear();
        var told = false;
        var guessed = false;
        foreach (var entry in listing.Entries)
        {
            var end = ToMs(entry.EndMs);
            // the end time on the game's clock becomes a time on ours (when the game's clock is unknown the end time is not used: the entry is only taken when its number is 0)
            var endAt = end > 0 && basis > 0 ? now + (end - basis) : 0;
            if (entry.Rate == _rate && entry.Num > 0)
            {
                if (endAt > 0) told = true;
                else if (_listedAt > 0)
                {
                    // the game did not tell the end of the sale put up here: it ends the sale time after that (StallRule.SaleEndTime)
                    endAt = _listedAt + SaleMs;
                    guessed = true;
                }
            }

            _entries.Add((entry, endAt));
        }

        _endEstimated = guessed && !told;

        var ours = _entries.Where(item => item.Entry.Rate == _rate).ToList();
        if (_listed > 0 && ours.Count > 0)
        {
            var open = ours.FirstOrDefault(item => item.Entry.Num > 0);
            _partial = open.Entry is null ? 0 : Math.Clamp(_listed - open.Entry.Num, 0, _listed);
            if (open.Entry is not null) _seenUp = true;
        }
        else if (_listed > 0 && ((_seenUp && fromServer) || now >= _saleHoldUntil))
        {
            // a sale sold whole is gone from the list (its runo come by mail, measured: mail 1102 with the runo attached). Once it was seen up, missing from the server's list means sold
            // at once (the game's cache is not renewed by a sale, so it does not count); right after it was put up (not seen yet) the list may not show it yet: only after SaleHoldMs
            Count(_listed); // the sale is gone from the list: all of it was sold (a sale taken back by hand is not told apart: unverified)
        }
    }

    /// <summary>What was sold of the sale that is up now counts; the sale is over.</summary>
    private void Count(long sold)
    {
        _sold = Math.Min(_total, _sold + Math.Max(0, sold));
        _listed = 0;
        _seenUp = false;
        _partial = 0;
        _listedAt = 0;
        _endEstimated = false;
        SaleEndAt = 0;
        Persist?.Invoke(_total, _sold, 0);
    }

    private async Task PutUp(long now)
    {
        var amount = Math.Min(_total - _sold, MaxPerSale); // one sale holds at most 9999 (the rest goes up after it)
        var stock = await _game.StockAsync();
        if (stock.Ok) Stock = stock.Value;
        if (stock.Ok && stock.Value < amount)
        {
            Halt(TradeStatus.NoStock);
            Note($"stock {stock.Value} < {amount}: stopped");
            return;
        }

        Status = TradeStatus.Selling;
        var sale = await _game.SaleAsync((int)Math.Min(amount, int.MaxValue), _rate);
        Note($"sale {amount} at {_rate}: {(sale.Ok ? "ok" : sale.Why)}");
        if (!Accept(sale, now)) return;
        _listed = amount;
        _seenUp = false;
        _partial = 0;
        _listedAt = now;
        _endEstimated = true;
        SaleEndAt = now + SaleMs; // until the game tells the end
        _saleHoldUntil = now + SaleHoldMs;
        Persist?.Invoke(_total, _sold, _listed);
        _nextAt = now + _gapMs;
        // the end time and the guid of the new sale: from the game's own cache when it is in it (no request), else the list is asked once
        var cached = await _game.CachedListAsync();
        if (cached.Ok && cached.Value!.Entries.Any(entry => entry.Rate == _rate && entry.Num > 0 && !_taken.Contains(entry.Guid)))
        {
            Adopt(cached.Value, now);
            _needList = false;
            Note("sale found in the game's cache");
        }
        else _needList = true;
    }

    /// <summary>A request that worked clears the failures; one that did not makes the pause longer.</summary>
    private bool Accept<T>(TradeOutcome<T> outcome, long now)
    {
        if (outcome.Ok)
        {
            _fails = 0;
            return true;
        }

        _fails++;
        _nextAt = now + Backoff(_fails, _retryMs);
        if (outcome.Kind == TradeOutcomeKind.NoModule) Status = TradeStatus.NoModule;
        else
        {
            Status = TradeStatus.Error;
            Why = outcome.Why;
        }

        return false;
    }

    private void Note(string text) => _note?.Invoke(text);

    /// <summary>The state as the window shows it (short: the colour of its dot says the rest).</summary>
    public static string Describe(TradeStatus status, string why) => status switch
    {
        TradeStatus.Off => "대기",
        TradeStatus.Waiting => "확인 중",
        TradeStatus.Selling => "판매 중",
        TradeStatus.Taking => "회수 중",
        TradeStatus.NoStock => "장미석 부족",
        TradeStatus.NoModule => "거래소를 한 번 열어 주세요",
        TradeStatus.BadInput => "환율과 총량을 입력해 주세요",
        TradeStatus.Done => "판매 완료",
        _ => why.Length > 0 ? "오류: " + why : "오류",
    };

    /// <summary>The colour of the state dot: grey idle, green selling or done, blue taking back, yellow when the player has to do something, red on an error.</summary>
    public static string ColorOf(TradeStatus status) => status switch
    {
        TradeStatus.Selling or TradeStatus.Done => "#7be39a",
        TradeStatus.Taking or TradeStatus.Waiting => "#8ab4f8",
        TradeStatus.NoStock or TradeStatus.NoModule or TradeStatus.BadInput => "#ffd98a",
        TradeStatus.Error => "#ff8a8a",
        _ => "#9ea9bb",
    };
}

/// <summary>
/// The answer text of the agent's "trade.poll" and how to read it. First line: <c>done</c>, <c>nomodule</c> or <c>error|why</c>; then lines <c>err|code</c>, <c>now|ms</c>,
/// <c>stock|n</c>, <c>item|guid|num|rate|endTime</c> and <c>raw|dump of the game's answer</c> (for the development log).
/// </summary>
public sealed record TradePoll(string Kind, string Why, string Err, long NowMs, long Stock, bool HasStock, IReadOnlyList<TradeEntry> Items, string Raw, IReadOnlyList<string[]> Rows)
{
    /// <summary>The game says it worked: no error code, or 0.</summary>
    public bool ErrorFree => Err.Length == 0 || Err == "0";

    public static TradePoll Parse(string? text)
    {
        var lines = (text ?? "").Replace("\r", "").Split('\n');
        var head = lines.Length > 0 ? lines[0] : "";
        var items = new List<TradeEntry>();
        string err = "", raw = "";
        long now = 0, stock = 0;
        var hasStock = false;
        var rows = new List<string[]>();
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split('|');
            if (line.Length > 0) rows.Add(parts);
            switch (parts[0])
            {
                case "err" when parts.Length > 1: err = parts[1]; break;
                case "now" when parts.Length > 1: long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out now); break;
                case "stock" when parts.Length > 1: hasStock = long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out stock); break;
                case "raw": raw = line.Length > 4 ? line[4..] : ""; break;
                case "item" when parts.Length >= 5:
                    int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var num);
                    int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rate);
                    long.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var end);
                    items.Add(new TradeEntry(parts[1], num, rate, end));
                    break;
            }
        }

        var kind = head.Split('|')[0];
        var why = head.StartsWith("error|", StringComparison.Ordinal) ? head[6..] : "";
        return new TradePoll(kind, why, err, now, stock, hasStock, items, raw, rows);
    }
}

/// <summary>
/// <see cref="ITradeGame"/> through the plugin's game requests: "trade.start" hands one operation to the agent (it answers a ticket at once, the game's request goes on in
/// the background), "trade.poll" asks for its end (empty = not yet). The answers are written to the development log (<see cref="TradeDiag"/>).
/// </summary>
public sealed class TradeGameLink : ITradeGame, ITradeWatchGame
{
    private readonly IGameCommands _game;
    private readonly TimeSpan _patience;
    private readonly TimeSpan _look;

    public TradeGameLink(IGameCommands game, TimeSpan? patience = null, TimeSpan? look = null)
    {
        _game = game;
        _patience = patience ?? TimeSpan.FromSeconds(30);
        _look = look ?? TimeSpan.FromMilliseconds(400);
    }

    public async Task<TradeOutcome<long>> StockAsync()
    {
        var poll = await RunAsync("stock");
        if (poll.Outcome is { } failed) return Copy<long>(failed);
        var reply = poll.Reply!;
        return reply.HasStock ? TradeOutcome<long>.Success(reply.Stock) : TradeOutcome<long>.Fail("보유 수를 읽지 못함");
    }

    public Task<TradeOutcome<TradeListing>> ListAsync() => ReadListAsync("list");

    public Task<TradeOutcome<TradeListing>> CachedListAsync() => ReadListAsync("cache");

    private async Task<TradeOutcome<TradeListing>> ReadListAsync(string operation)
    {
        var poll = await RunAsync(operation);
        if (poll.Outcome is { } failed) return Copy<TradeListing>(failed);
        var reply = poll.Reply!;
        if (!reply.ErrorFree) return TradeOutcome<TradeListing>.Fail("목록 오류 " + reply.Err);
        return TradeOutcome<TradeListing>.Success(new TradeListing(reply.NowMs, reply.Items));
    }

    public async Task<TradeOutcome<bool>> SaleAsync(int num, int rate)
    {
        var poll = await RunAsync("sale|" + num.ToString(CultureInfo.InvariantCulture) + "|" + rate.ToString(CultureInfo.InvariantCulture));
        if (poll.Outcome is { } failed) return Copy<bool>(failed);
        return poll.Reply!.ErrorFree ? TradeOutcome<bool>.Success(true) : TradeOutcome<bool>.Fail("등록 오류 " + poll.Reply.Err);
    }

    public async Task<TradeOutcome<bool>> TakeAsync(string guid)
    {
        var poll = await RunAsync("take|" + guid);
        if (poll.Outcome is { } failed) return Copy<bool>(failed);
        return poll.Reply!.ErrorFree ? TradeOutcome<bool>.Success(true) : TradeOutcome<bool>.Fail("회수 오류 " + poll.Reply.Err);
    }

    public async Task<TradeOutcome<TradeFavorites>> FavoritesAsync(bool ask)
    {
        var poll = await RunAsync(ask ? "care" : "carecache");
        if (poll.Outcome is { } failed) return Copy<TradeFavorites>(failed);
        var reply = poll.Reply!;
        if (!reply.ErrorFree) return TradeOutcome<TradeFavorites>.Fail("관심 목록 오류 " + reply.Err);
        var items = reply.Rows.Where(row => row[0] == "fav" && row.Length >= 6 && int.TryParse(row[1], out _) && int.TryParse(row[2], out _))
            .Select(row => new TradeFavorite(int.Parse(row[2], CultureInfo.InvariantCulture), string.Join("|", row.Skip(5)), int.Parse(row[1], CultureInfo.InvariantCulture), Long(row[3]), Long(row[4])))
            .ToList();
        return TradeOutcome<TradeFavorites>.Success(new TradeFavorites(reply.NowMs, items));
    }

    public Task<TradeOutcome<TradeOffers>> OffersAsync(int configId) => ReadOffersAsync("offers|" + configId.ToString(CultureInfo.InvariantCulture));

    public Task<TradeOutcome<TradeOffers>> ListingsAsync(int configId) => ReadOffersAsync("page|" + configId.ToString(CultureInfo.InvariantCulture));

    private async Task<TradeOutcome<TradeOffers>> ReadOffersAsync(string operation)
    {
        var poll = await RunAsync(operation);
        if (poll.Outcome is { } failed) return Copy<TradeOffers>(failed);
        var items = poll.Reply!.Rows.Where(row => row[0] == "offer" && row.Length >= 5)
            .Select(row => new TradeOffer(row[1], Long(row[2]), Long(row[3]), Long(row[4]))).ToList();
        return TradeOutcome<TradeOffers>.Success(new TradeOffers(poll.Reply.NowMs, items));
    }

    public async Task<TradeOutcome<bool>> BuyAsync(int configId, string guid, long price)
    {
        var poll = await RunAsync("buy|" + configId.ToString(CultureInfo.InvariantCulture) + "|" + price.ToString(CultureInfo.InvariantCulture) + "|" + guid);
        if (poll.Outcome is { } failed) return Copy<bool>(failed);
        // only a plain "true" counts as bought (the game's sale answers true when it went through, measured); anything else keeps the favourite on
        return poll.Reply!.Err == "0" ? TradeOutcome<bool>.Success(true) : TradeOutcome<bool>.Fail("구매 오류 " + (poll.Reply.Err.Length > 0 ? poll.Reply.Err : "응답 없음"));
    }

    public async Task<TradeOutcome<TradeBurst>> BurstAsync(int configId, string guid, long price, IReadOnlyList<long> atMs, bool oneAtATime)
    {
        var times = string.Join(",", atMs.Select(at => at.ToString(CultureInfo.InvariantCulture)));
        var operation = "burst|" + configId.ToString(CultureInfo.InvariantCulture) + "|" + price.ToString(CultureInfo.InvariantCulture) + "|" + guid + "|" + (oneAtATime ? "1" : "0") + "|" + times;
        // the game holds the burst until its first time and every answer came (at most 15 s after the last time): a longer patience than one request
        var poll = await RunAsync(operation, patience: _patience + TimeSpan.FromSeconds(30));
        if (poll.Outcome is { } failed) return Copy<TradeBurst>(failed);
        var reply = poll.Reply!;
        var won = reply.Rows.Any(row => row[0] == "won" && row.Length >= 2 && row[1] == "1");
        var sent = reply.Rows.Where(row => row[0] == "sent" && row.Length >= 2).Select(row => (int)Long(row[1])).FirstOrDefault();
        var tries = reply.Rows.Where(row => row[0] == "try" && row.Length >= 6)
            .Select(row => new TradeTry(Long(row[2]), Long(row[3]), Long(row[4]), string.Join("|", row.Skip(5)))).ToList();
        return TradeOutcome<TradeBurst>.Success(new TradeBurst(won, sent, tries));
    }

    /// <summary>
    /// The hints of a sold sale the game holds (no server request): the uuids of the mails the server announced as new or unread, and the count of the red dot of the trade record
    /// ("거래 기록", E.RedType.TradeItemPreBuy).
    /// </summary>
    public async Task<TradeOutcome<TradeHints>> HintsAsync()
    {
        var poll = await RunAsync("mail", log: false);
        if (poll.Outcome is { } failed) return Copy<TradeHints>(failed);
        var rows = poll.Reply!.Rows;
        IReadOnlyList<string> uuids = rows.Where(row => row[0] == "mail" && row.Length >= 2).Select(row => row[1]).ToList();
        var red = rows.Where(row => row[0] == "red" && row.Length >= 2).Select(row => Long(row[1])).FirstOrDefault();
        return TradeOutcome<TradeHints>.Success(new TradeHints(uuids, red));
    }

    private static long Long(string text) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value
        : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) ? (long)real : 0;

    private static TradeOutcome<T> Copy<T>(TradeOutcome<bool> failed) => new(failed.Kind, default, failed.Why);

    private async Task<(TradeOutcome<bool>? Outcome, TradePoll? Reply)> RunAsync(string operation, bool log = true, TimeSpan? patience = null)
    {
        var started = await _game.Run("trade.start", operation);
        if (!started.Ok)
        {
            TradeDiag.Write($"[{operation}] start failed: {started.Result}");
            return (started.Result == "nomodule" ? TradeOutcome<bool>.Missing() : TradeOutcome<bool>.Fail(started.Result), null);
        }

        var ticket = started.Result;
        var until = DateTime.UtcNow + (patience ?? _patience);
        while (DateTime.UtcNow < until)
        {
            var polled = await _game.Run("trade.poll", ticket);
            if (!polled.Ok)
            {
                TradeDiag.Write($"[{operation}] poll failed: {polled.Result}");
                return (TradeOutcome<bool>.Fail(polled.Result), null);
            }

            if (polled.Result.Length == 0)
            {
                await Task.Delay(_look);
                continue;
            }

            if (log) TradeDiag.Write($"[{operation}] {polled.Result}"); // the mail look every few seconds is not logged
            var reply = TradePoll.Parse(polled.Result);
            if (reply.Kind == "nomodule") return (TradeOutcome<bool>.Missing(), null);
            if (reply.Kind == "error") return (TradeOutcome<bool>.Fail(reply.Why), null);
            return (null, reply);
        }

        TradeDiag.Write($"[{operation}] no answer in time");
        return (TradeOutcome<bool>.Fail("응답 없음"), null);
    }
}

/// <summary>The hints of a sold sale: the new or unread mails (uuids) and the count of the trade record's red dot.</summary>
public sealed record TradeHints(IReadOnlyList<string> Mails, long Red);

/// <summary>
/// Tells from the hints whether something of the sale was sold since the last look: a mail not seen before (the first look only learns the mails there; opening the mailbox clears them),
/// or the trade record's red dot counting up (measured: on after a sale was sold, it stays on when the mailbox is opened and goes off only when the trade record is opened). A red dot
/// already on at the first look counts too (a sale sold while nobody looked): one list read, which finds out.
/// </summary>
public sealed class TradeSaleHints
{
    private readonly HashSet<string> _mails = [];
    private bool _known;
    private long _red;

    /// <summary>What the last look found new ("mail 72", "red 0->1"), for the development log.</summary>
    public string Last { get; private set; } = "";

    public bool Look(TradeHints hints)
    {
        var fresh = hints.Mails.Where(uuid => _mails.Add(uuid)).ToList();
        var first = !_known;
        _known = true;
        var redUp = hints.Red > _red || (first && hints.Red > 0);
        var parts = new List<string>();
        if (!first && fresh.Count > 0) parts.Add("mail " + string.Join(",", fresh));
        if (redUp) parts.Add($"red {_red}->{hints.Red}");
        _red = hints.Red;
        Last = string.Join(", ", parts);
        return parts.Count > 0;
    }
}

/// <summary>
/// Development build only, and only while the packet viewer is on (<see cref="PacketDebug.Active"/>): %LOCALAPPDATA%\StarOverlay\trade-diag.txt gets what the game answered (a release build
/// has neither the calls nor the writer).
/// </summary>
public static class TradeDiag
{
#if DEV_TOOLS
    private static int _lines;
#endif

    [System.Diagnostics.Conditional("DEV_TOOLS")]
    public static void Write(string text)
    {
#if DEV_TOOLS // the whole writer is in the development build only: a release dll carries no logging code (as StickerCache.Diag)
        if (!PacketDebug.Active) return; // written only while the packet viewer is on (the sale and the buys go on the same either way)
        if (_lines >= 3000) return;
        _lines++;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
            Directory.CreateDirectory(folder);
            using var file = new FileStream(Path.Combine(folder, "trade-diag.txt"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
            file.Write(bytes, 0, bytes.Length);
        }
        catch (Exception)
        {
            // a log that cannot be written must not disturb the sale
        }
#endif
    }
}
