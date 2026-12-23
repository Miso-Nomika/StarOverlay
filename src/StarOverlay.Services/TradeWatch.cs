using System.Globalization;

namespace StarOverlay.Framework;

/// <summary>A favourite of the exchange ("관심"): <paramref name="Kind"/> 1 = items on sale, 2 = items in their notice time ("공시"). <paramref name="MinPrice"/> 0: none offered now.</summary>
public sealed record TradeFavorite(int ConfigId, string Name, int Kind, long MinPrice, long Num);

/// <summary>The favourites as the game gave them, with the game's clock (ms; 0 unknown).</summary>
public sealed record TradeFavorites(long NowMs, IReadOnlyList<TradeFavorite> Items);

/// <summary>
/// One offer of an item: <paramref name="Guid"/> ("" for an item that stacks: the offers of one price come as one group, <paramref name="Num"/> of them), the price, how many, and for an
/// offer in its notice time the game's time it goes on sale (<paramref name="NoticeEnd"/>, seconds as measured; 0 on sale).
/// </summary>
public sealed record TradeOffer(string Guid, long Price, long Num, long NoticeEnd);

public sealed record TradeOffers(long NowMs, IReadOnlyList<TradeOffer> Items);

/// <summary>One buy request of a burst: when it was planned and sent and its answer came (the game's clock, ms; 0 = no answer) and the game's answer ("0" = bought).</summary>
public sealed record TradeTry(long PlannedMs, long SentMs, long BackMs, string Code);

/// <summary>The end of a burst: whether one buy went through and how many requests were sent (at most one per planned time).</summary>
public sealed record TradeBurst(bool Won, int Sent, IReadOnlyList<TradeTry> Tries);

/// <summary>What the favourites need from the game (the in-game agent calls the game's own exchange functions).</summary>
public interface ITradeWatchGame
{
    /// <summary>The favourites of both kinds: <paramref name="ask"/> asks the server (two requests), else what the game holds.</summary>
    Task<TradeOutcome<TradeFavorites>> FavoritesAsync(bool ask);

    /// <summary>The offers of an item in its notice time (a server request).</summary>
    Task<TradeOutcome<TradeOffers>> OffersAsync(int configId);

    /// <summary>The first page of the offers of an item on sale (a server request).</summary>
    Task<TradeOutcome<TradeOffers>> ListingsAsync(int configId);

    /// <summary>Buys one of the offer <paramref name="guid"/> ("" for an item that stacks) at <paramref name="price"/> (a server request).</summary>
    Task<TradeOutcome<bool>> BuyAsync(int configId, string guid, long price);

    /// <summary>
    /// A burst of buy requests for one offer, timed in the game by the game's clock: one request (one of the offer <paramref name="guid"/> at <paramref name="price"/>, no page read) at each
    /// of <paramref name="atMs"/> (the game's clock, ms), without waiting for the answer of the one before; <paramref name="oneAtATime"/>: the next only after the answer of the one before
    /// (an offer of more than one, where two answers could both be a buy). The first buy that goes through stops the rest. Ends when every request sent has its answer.
    /// </summary>
    Task<TradeOutcome<TradeBurst>> BurstAsync(int configId, string guid, long price, IReadOnlyList<long> atMs, bool oneAtATime);
}

/// <summary>
/// The player's terms for a favourite: buy one at <see cref="Limit"/> or less while <see cref="On"/>. <see cref="Ordered"/>: one was bought since the last check (it switched off, one per
/// switching on; the window shows it green until the next check of the favourites clears it).
/// </summary>
public sealed record TradeWatchRule(long Limit, bool On, bool Ordered = false);

public enum TradeWatchStatus { Waiting, Checking, Buying, NoModule, Error }

/// <summary>
/// One favourite as the window shows it: the lowest price on sale and in the notice time (0: none), whether one was bought (it switched off), and when an offer in its notice time at the
/// limit goes on sale next and is bought (<paramref name="BuyAt"/>, the clock of <c>Step</c>; 0: none waiting) and how many such offers wait (<paramref name="Queued"/>, the one being bought counted).
/// <paramref name="Trouble"/>: a buy of it failed since the last check (cleared by the next check or a buy).
/// </summary>
public sealed record TradeWatchItem(int ConfigId, string Name, long MinPrice, bool OnSale, long NoticeMin, bool InNotice, bool Bought, long BuyAt = 0, int Queued = 0, bool Trouble = false);

/// <summary>
/// The favourites of the plugin "거래소": shows the lowest price of every favourite (on sale and in the notice time, "공시") and buys one at the player's limit or less, then switches the
/// favourite off (one per switching on; a buy that failed leaves it on).
/// <list type="bullet">
/// <item>On sale: when a check finds the lowest price at the limit or less, the first page of the offers is read and the cheapest at the limit or less bought at once (2 requests).</item>
/// <item>In the notice time: the game has no pre-order the player uses, an offer can only be bought once its notice time is over and it is on sale. A check lines up every offer at the limit
/// or less that is still in its notice time (its guid, price and end, measured in seconds: noticeTime), the one going on sale first at the front (the cheaper first at the same time). Each is
/// bought with a burst (<see cref="ITradeWatchGame.BurstAsync"/>): <see cref="AttemptOffsetsMs"/>.Length requests with its guid and price (no page read, an item that stacks with guid "") at
/// its end from <see cref="AttemptBeforeMs"/> before to <see cref="AttemptAfterMs"/> after it every <see cref="AttemptGapMs"/> (by default −0.4 s to +1.4 s every 0.2 s: 10), timed in the game by the game's clock (the burst is handed to the game <see cref="LeadMs"/> before). The first buy that goes through stops the burst,
/// switches the item off and drops the rest of the line; a burst without a buy gives the offer up and the next offer of the line is bought at its own time. The offers of one item are tried
/// one after another (never two bursts of one item at once: two could both buy). The next check lines the offers up anew (without those that failed or are over).</item>
/// </list>
/// Server requests: every check (default every 10 minutes) asks for the favourites once per kind (2 requests) and the offers of every favourite switched on whose lowest notice price is at
/// its limit or less (1 each); every offer tried costs at most one buy request per time of its burst (10 by default). A failed check is tried again sooner (10 s, doubled, never later than the next check).
/// </summary>
public sealed class TradeWatch
{
    public const long DefaultIntervalMs = 600_000;  // a notice time lasts an hour (StallDetail.PublicityTime = 3600): a check every 10 minutes sees every offer in time
    public const long MinIntervalMs = 5_000;        // the game itself asks for the favourites at most every 5 s (trade_data.RefreshCD)

    /// <summary>
    /// The times of the buy requests of a burst, from the end of the notice time (ms): −0.4 s to +1.4 s every 0.2 s, 10 requests at most per offer (measured: a real buy went through at
    /// +0.6 s, the tries at 0, +0.2 and +0.4 s did not; the server puts an offer on sale about 0.5 s after its noticeTime).
    /// </summary>
    public static readonly long[] AttemptOffsetsMs = [-400, -200, 0, 200, 400, 600, 800, 1000, 1200, 1400];

    public const long DefaultAttemptGapMs = 200, MinAttemptGapMs = 50, MaxAttemptGapMs = 500;
    public const long DefaultAttemptBeforeMs = 400, MaxAttemptBeforeMs = 3000, DefaultAttemptAfterMs = 1400, MaxAttemptAfterMs = 5000;

    /// <summary>The room between two buy requests of a burst (the setting "구매 요청 간격", 50 ~ 500 ms).</summary>
    public long AttemptGapMs
    {
        get => _attemptGapMs;
        set => _attemptGapMs = Math.Clamp(value, MinAttemptGapMs, MaxAttemptGapMs);
    }

    /// <summary>How long before the end of the notice time the first request goes (the setting "구매 시작 (공개 전)", 0 ~ 3000 ms).</summary>
    public long AttemptBeforeMs
    {
        get => _attemptBeforeMs;
        set => _attemptBeforeMs = Math.Clamp(value, 0, MaxAttemptBeforeMs);
    }

    /// <summary>How long after the end of the notice time the requests go on at most (the setting "구매 끝 (공개 후)", 0 ~ 5000 ms).</summary>
    public long AttemptAfterMs
    {
        get => _attemptAfterMs;
        set => _attemptAfterMs = Math.Clamp(value, 0, MaxAttemptAfterMs);
    }

    private long _attemptGapMs = DefaultAttemptGapMs, _attemptBeforeMs = DefaultAttemptBeforeMs, _attemptAfterMs = DefaultAttemptAfterMs;

    /// <summary>
    /// The times of the requests of a burst from the end of the notice time (ms): <paramref name="beforeMs"/> before it, then every <paramref name="gapMs"/> while not later than
    /// <paramref name="afterMs"/> after it (the defaults give −0.4 s ... +1.4 s, 10 requests).
    /// </summary>
    public static long[] AttemptOffsets(long gapMs, long beforeMs = DefaultAttemptBeforeMs, long afterMs = DefaultAttemptAfterMs)
    {
        gapMs = Math.Max(1, gapMs);
        var count = (int)((beforeMs + afterMs) / gapMs) + 1;
        return Enumerable.Range(0, count).Select(i => -beforeMs + i * gapMs).ToArray();
    }

    /// <summary>How long before the first request a burst is handed to the game (it times the requests itself; this only has to cover the way there).</summary>
    public const long LeadMs = 3_000;

    /// <summary>An offer whose last request time is this long over when its turn comes (the computer slept, the game did not answer) is given up without a request.</summary>
    public const long LateMs = 10_000;

    /// <summary>The times of the requests of a burst on the game's clock (ms) for an offer whose notice time ends at <paramref name="noticeEnd"/> (the game's noticeTime, seconds).</summary>
    public static IReadOnlyList<long> AttemptTimes(long noticeEnd, long gapMs = DefaultAttemptGapMs, long beforeMs = DefaultAttemptBeforeMs, long afterMs = DefaultAttemptAfterMs)
    {
        var end = TradeAuto.ToMs(noticeEnd);
        return AttemptOffsets(gapMs, beforeMs, afterMs).Select(offset => end + offset).ToArray();
    }

    private sealed record Target(string Guid, long Price, long Num, long EndAt, long Notice); // EndAt: the end on our clock; Notice: the game's noticeTime as given

    private sealed record Burst(Target Target, Task<TradeOutcome<TradeBurst>> Task);

    private readonly ITradeWatchGame _game;
    private readonly Action<string>? _note;
    private readonly object _gate = new();
    private readonly Dictionary<int, TradeWatchRule> _rules = [];
    private readonly Dictionary<int, List<Target>> _targets = []; // configId -> the offers in their notice time to buy when they go on sale, the first going on sale at the front
    private readonly Dictionary<int, Burst> _bursts = [];         // configId -> the burst on its way (one per item at a time; its offer is not in the line any more)
    private readonly Dictionary<int, HashSet<string>> _failed = []; // configId -> the offers ("guid" or "|price|end") that were tried and not bought: not lined up again
    private readonly HashSet<int> _trouble = [];                    // the favourites a buy of which failed since the last check (shown red)
    private IReadOnlyList<TradeFavorite> _items = [];
    private bool _cacheRead;
    private long _checkAt;
    private long _intervalMs = DefaultIntervalMs;
    private int _fails;
    private long _lastCheckAt = long.MinValue / 2;
    private long _lastStep;

    public TradeWatch(ITradeWatchGame game, Action<string>? note = null)
    {
        _game = game;
        _note = note;
    }

    public TradeWatchStatus Status { get; private set; } = TradeWatchStatus.Waiting;

    public string Why { get; private set; } = "";

    /// <summary>When (the clock of <c>Step</c>) the next check comes.</summary>
    public long CheckAt => _checkAt;

    /// <summary>When something is due next: a check, a burst to hand to the game, or (a burst on its way) a look at its end soon.</summary>
    public long NextAt
    {
        get
        {
            lock (_gate)
            {
                var due = _targets.Where(pair => !_bursts.ContainsKey(pair.Key) && pair.Value.Count > 0).Select(pair => pair.Value[0].EndAt - LeadMs)
                    .DefaultIfEmpty(long.MaxValue).Min();
                if (_bursts.Count > 0) due = Math.Min(due, _lastStep + 200);
                return Math.Min(_checkAt, due);
            }
        }
    }

    /// <summary>The offers waiting for their notice time to end or being bought (all favourites).</summary>
    public int Waiting
    {
        get { lock (_gate) return _targets.Values.Sum(line => line.Count) + _bursts.Count; }
    }

    /// <summary>Called when one was bought: item, guid, price (the plugin saves the rules and writes the development log).</summary>
    public Action<int, string, long>? OnBought { get; set; }

    /// <summary>Called when a check cleared the marks of the buys before it (the plugin saves the rules).</summary>
    public Action? OnRulesChanged { get; set; }

    public void Tune(long intervalMs) => _intervalMs = Math.Max(MinIntervalMs, intervalMs);

    /// <summary>
    /// The setting "구매하면 끄기" (default on): a favourite switches off at its first buy. Off: it stays on and buys on (one at a time) while offers at its limit or less come: every offer of a
    /// notice line is tried at its own time (a buy ends only the burst of that offer), and every check buys one on sale. The limit is what keeps it safe.
    /// </summary>
    public bool StopAfterBuy { get; set; } = true;

    /// <summary>The player switched a favourite on or changed its limit: the next check comes now (but not sooner than <see cref="MinIntervalMs"/> after the last one).</summary>
    public void CheckSoon() => _checkAt = Math.Min(_checkAt, _lastCheckAt + MinIntervalMs);

    public long IntervalMs => _intervalMs;

    public TradeWatchRule RuleOf(int configId)
    {
        lock (_gate) return _rules.TryGetValue(configId, out var rule) ? rule : new TradeWatchRule(0, false);
    }

    public void SetRule(int configId, TradeWatchRule rule)
    {
        lock (_gate) _rules[configId] = rule;
    }

    public IReadOnlyDictionary<int, TradeWatchRule> Rules
    {
        get { lock (_gate) return new Dictionary<int, TradeWatchRule>(_rules); }
    }

    /// <summary>The favourites by item: both kinds of one item in one row (in the order the game gave them).</summary>
    public IReadOnlyList<TradeWatchItem> Items
    {
        get
        {
            lock (_gate)
            {
                var rows = new List<TradeWatchItem>();
                foreach (var id in _items.Select(item => item.ConfigId).Distinct())
                {
                    var sale = _items.FirstOrDefault(item => item.ConfigId == id && item.Kind == 1);
                    var notice = _items.FirstOrDefault(item => item.ConfigId == id && item.Kind == 2);
                    var name = (sale?.Name ?? "").Length > 0 ? sale!.Name : notice?.Name ?? "";
                    var bought = _rules.TryGetValue(id, out var rule) && rule.Ordered;
                    var waiting = _targets.TryGetValue(id, out var line) ? line.ToList() : [];
                    if (_bursts.TryGetValue(id, out var burst)) waiting.Insert(0, burst.Target);
                    rows.Add(new TradeWatchItem(id, name.Length > 0 ? name : id.ToString(CultureInfo.InvariantCulture), sale?.MinPrice ?? 0, sale != null, notice?.MinPrice ?? 0, notice != null,
                        bought, waiting.Count > 0 ? waiting.Min(t => t.EndAt) : 0, waiting.Count, _trouble.Contains(id)));
                }

                return rows;
            }
        }
    }

    /// <summary>Does what is due: first what the game holds (no request), the bursts that ended, the bursts whose time came, then a check every interval.</summary>
    public async Task Step(long now)
    {
        _lastStep = now;
        if (!_cacheRead)
        {
            _cacheRead = true;
            var cached = await _game.FavoritesAsync(false);
            if (cached.Ok) lock (_gate) _items = cached.Value!.Items;
        }

        await Collect(now);
        await StartBursts(now);
        if (now >= _checkAt) await Check(now);
    }

    /// <summary>The bursts that ended: a buy switches the item off and drops its line, none gives the offer up (the next of the line goes at its own time).</summary>
    private async Task Collect(long now)
    {
        List<(int Id, Burst Burst)> ended;
        lock (_gate) ended = _bursts.Where(pair => pair.Value.Task.IsCompleted).Select(pair => (pair.Key, pair.Value)).ToList();
        foreach (var (id, burst) in ended)
        {
            var outcome = await burst.Task;
            lock (_gate) _bursts.Remove(id);
            Settle(id, burst.Target, outcome, now);
        }

        lock (_gate)
            if (_bursts.Count == 0 && Status == TradeWatchStatus.Buying) Status = TradeWatchStatus.Waiting;
    }

    /// <summary>Hands the game a burst for the first offer of every line whose time came (one burst per item at a time).</summary>
    private async Task StartBursts(long now)
    {
        while (true)
        {
            (int Id, Target Target)? next;
            lock (_gate)
            {
                next = _targets.Where(pair => !_bursts.ContainsKey(pair.Key) && pair.Value.Count > 0 && pair.Value[0].EndAt - LeadMs <= now)
                    .Select(pair => ((int, Target)?)(pair.Key, pair.Value[0]))
                    .OrderBy(x => x!.Value.Item2.EndAt).ThenBy(x => x!.Value.Item2.Price)
                    .FirstOrDefault();
            }

            if (next is not { } pick) return;
            var (id, target) = pick;
            lock (_gate) Drop(id, target);
            var rule = RuleOf(id);
            if (rule is not { On: true, Limit: > 0 } || target.Price > rule.Limit) continue; // switched off or the limit lowered meanwhile
            var (gapMs, beforeMs, afterMs) = (AttemptGapMs, AttemptBeforeMs, AttemptAfterMs);
            if (now > target.EndAt + afterMs + LateMs)
            {
                Note($"burst {id} {target.Guid} at {target.Price}: too late, given up without a request");
                GiveUp(id, target, "공개 시각을 놓침");
                continue;
            }

            Status = TradeWatchStatus.Buying;
            var oneAtATime = target.Guid.Length == 0 || target.Num > 1; // an offer of more than one: two answers could both be a buy
            var times = AttemptTimes(target.Notice, gapMs, beforeMs, afterMs);
            var task = _game.BurstAsync(id, target.Guid, target.Price, times, oneAtATime);
            Note($"burst {id} {target.Guid} at {target.Price} (num {target.Num}{(oneAtATime ? ", one at a time" : "")}): -{beforeMs}..+{afterMs} ms every {gapMs} ms, {times.Count} requests, on sale in {(target.EndAt - now) / 1000.0:0.0} s");
            lock (_gate) _bursts[id] = new Burst(target, task);
            if (task.IsCompleted) await Collect(now); // (a test's game answers at once)
        }
    }

    private void Settle(int id, Target target, TradeOutcome<TradeBurst> outcome, long now)
    {
        if (!outcome.Ok)
        {
            // the end of the burst is not known (the game did not answer in time): a buy may have gone through, so this item tries nothing more until the next check
            Note($"burst {id} {target.Guid}: no end known ({outcome.Why}), the line waits for the next check");
            lock (_gate)
            {
                _targets.Remove(id);
                Failed(id).Add(KeyOf(target));
                _trouble.Add(id);
                Why = "구매 결과를 모름: " + outcome.Why;
                Status = TradeWatchStatus.Error;
            }

            return;
        }

        var burst = outcome.Value!;
        Note($"burst {id} {target.Guid} at {target.Price}: {(burst.Won ? "bought" : "not bought")}, {burst.Sent} requests");
        if (burst.Won)
        {
            lock (_gate)
            {
                if (StopAfterBuy) _targets.Remove(id); // the rest of the line is dropped
                Failed(id).Add(KeyOf(target)); // (bought: not lined up again either)
            }

            Bought(id, target.Guid, target.Price); // switched off, or (buying on) the next offer of the line goes at its own time
            return;
        }

        var last = burst.Tries.LastOrDefault(t => t.Code.Length > 0)?.Code ?? "";
        GiveUp(id, target, burst.Sent == 0 ? "보낸 요청 없음" : $"{burst.Sent}회 모두 실패" + (last.Length > 0 ? $" ({last})" : ""));
    }

    /// <summary>The offer is given up (not lined up again); the next one waits for its own time (the item stays on).</summary>
    private void GiveUp(int id, Target target, string why)
    {
        lock (_gate)
        {
            Failed(id).Add(KeyOf(target));
            _trouble.Add(id);
            Why = "구매 실패: " + why;
            if (!_targets.ContainsKey(id)) Status = TradeWatchStatus.Error;
        }
    }

    private HashSet<string> Failed(int id)
    {
        if (!_failed.TryGetValue(id, out var failed)) _failed[id] = failed = [];
        return failed;
    }

    private async Task Check(long now)
    {
        _lastCheckAt = now;
        var buying = Status == TradeWatchStatus.Buying;
        Status = TradeWatchStatus.Checking;
        var favorites = await _game.FavoritesAsync(true);
        Note($"favorites: {(favorites.Ok ? favorites.Value!.Items.Count + " items" : favorites.Why)}");
        if (!Accept(favorites, now)) return;
        _checkAt = now + _intervalMs;
        var cleared = false;
        lock (_gate)
        {
            _items = favorites.Value!.Items;
            // the marks of the check before: a buy shows green and a failure red until this check (what this check buys or fails shows until the next)
            _trouble.Clear();
            foreach (var (id, rule) in _rules.Where(pair => pair.Value.Ordered).ToList())
            {
                _rules[id] = rule with { Ordered = false };
                cleared = true;
            }
        }

        if (cleared) OnRulesChanged?.Invoke();
        var failed = "";

        // on sale at the limit or less: buy one now (not an item whose burst is on its way: both could buy)
        foreach (var (id, limit) in Candidates(1))
        {
            if (InBurst(id)) continue;
            var page = await _game.ListingsAsync(id);
            if (!page.Ok)
            {
                failed = page.Why;
                continue;
            }

            var pick = Cheapest(page.Value!.Items, limit);
            if (pick is null) continue;
            var bought = await _game.BuyAsync(id, pick.Guid, pick.Price);
            Note($"buy {id} on sale {pick.Guid} at {pick.Price}: {(bought.Ok ? "ok" : bought.Why)}");
            if (bought.Ok)
            {
                if (StopAfterBuy) lock (_gate) _targets.Remove(id);
                Bought(id, pick.Guid, pick.Price);
            }
            else
            {
                failed = bought.Why;
                lock (_gate) _trouble.Add(id);
            }
        }

        // in the notice time at the limit or less: line up every such offer still in its notice time, to buy each when it goes on sale
        foreach (var (id, limit) in Candidates(2))
        {
            if (!RuleOf(id).On) continue; // bought on sale a moment ago
            var offers = await _game.OffersAsync(id);
            Note($"offers {id}: {(offers.Ok ? offers.Value!.Items.Count + " offers" : offers.Why)}");
            if (!offers.Ok)
            {
                failed = offers.Why;
                continue;
            }

            var basis = TradeAuto.ToMs(offers.Value!.NowMs);
            if (basis <= 0) continue;
            lock (_gate)
            {
                var given = _failed.TryGetValue(id, out var known) ? known : [];
                var trying = _bursts.TryGetValue(id, out var burst) ? KeyOf(burst.Target) : null;
                var line = offers.Value.Items
                    .Where(offer => offer.Num > 0 && offer.Price > 0 && offer.Price <= limit && TradeAuto.ToMs(offer.NoticeEnd) > basis)
                    .Select(offer => new Target(offer.Guid, offer.Price, offer.Num, now + (TradeAuto.ToMs(offer.NoticeEnd) - basis), offer.NoticeEnd)) // the game's time on our clock
                    .Where(target => !given.Contains(KeyOf(target)) && KeyOf(target) != trying)
                    .OrderBy(target => target.EndAt).ThenBy(target => target.Price)
                    .ToList();
                if (line.Count > 0) _targets[id] = line;
                else _targets.Remove(id);
                Note($"waiting for {id}: {line.Count} offers, the first on sale in {(line.Count > 0 ? (line[0].EndAt - now) / 1000 : 0)} s");
            }
        }

        if (failed.Length > 0)
        {
            Status = TradeWatchStatus.Error;
            Why = failed;
        }
        else Status = buying || HasBursts() ? TradeWatchStatus.Buying : TradeWatchStatus.Waiting;
    }

    private bool InBurst(int id)
    {
        lock (_gate) return _bursts.ContainsKey(id);
    }

    private bool HasBursts()
    {
        lock (_gate) return _bursts.Count > 0;
    }

    /// <summary>Takes one offer out of the line of its item (the item has no line when it was the last).</summary>
    private void Drop(int id, Target target)
    {
        if (!_targets.TryGetValue(id, out var line)) return;
        line.Remove(target);
        if (line.Count == 0) _targets.Remove(id);
    }

    /// <summary>What tells an offer apart across checks: its guid (an item that stacks has none: its price and the game's end time).</summary>
    private static string KeyOf(Target target) => target.Guid.Length > 0 ? target.Guid : $"|{target.Price}|{target.Notice}";

    /// <summary>Of the offers on sale (the first page), the cheapest at the limit or less.</summary>
    private static TradeOffer? Cheapest(IReadOnlyList<TradeOffer> offers, long limit) =>
        offers.Where(offer => offer.Num > 0 && offer.Price > 0 && offer.Price <= limit).OrderBy(offer => offer.Price).FirstOrDefault();

    /// <summary>One was bought: the favourite switches off (one per switching on; with <see cref="StopAfterBuy"/> off it stays on). Either way it shows green until the next check.</summary>
    private void Bought(int id, string guid, long price)
    {
        lock (_gate)
        {
            if (_rules.TryGetValue(id, out var rule)) _rules[id] = rule with { On = rule.On && !StopAfterBuy, Ordered = true };
            _trouble.Remove(id);
        }

        OnBought?.Invoke(id, guid, price);
    }

    /// <summary>The favourites of one kind that are switched on, have a limit and show a lowest price at it or less (the furthest under its limit first).</summary>
    private List<(int Id, long Limit)> Candidates(int kind)
    {
        lock (_gate)
        {
            return _items.Where(item => item.Kind == kind && item.MinPrice > 0)
                .Select(item => (item.ConfigId, item.MinPrice, Rule: _rules.TryGetValue(item.ConfigId, out var rule) ? rule : null))
                .Where(x => x.Rule is { On: true, Limit: > 0 } && x.MinPrice <= x.Rule.Limit)
                .OrderBy(x => (double)x.MinPrice / x.Rule!.Limit)
                .Select(x => (x.ConfigId, x.Rule!.Limit))
                .ToList();
        }
    }

    private bool Accept<T>(TradeOutcome<T> outcome, long now)
    {
        if (outcome.Ok)
        {
            _fails = 0;
            return true;
        }

        _fails++;
        _checkAt = now + Math.Min(_intervalMs, TradeAuto.Backoff(_fails)); // tried again sooner than the next check, never later
        if (outcome.Kind == TradeOutcomeKind.NoModule) Status = TradeWatchStatus.NoModule;
        else
        {
            Status = TradeWatchStatus.Error;
            Why = outcome.Why;
        }

        return false;
    }

    private void Note(string text) => _note?.Invoke(text);

    /// <summary>The rules as one text for the settings: "id:limit:on[:bought];..." (1 = yes).</summary>
    public static string Write(IReadOnlyDictionary<int, TradeWatchRule> rules) =>
        string.Join(";", rules.Where(pair => pair.Value.Limit > 0 || pair.Value.On || pair.Value.Ordered)
            .Select(pair => $"{pair.Key}:{pair.Value.Limit}:{(pair.Value.On ? 1 : 0)}" + (pair.Value.Ordered ? ":1" : "")));

    public static Dictionary<int, TradeWatchRule> Read(string? text)
    {
        var rules = new Dictionary<int, TradeWatchRule>();
        foreach (var part in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var bits = part.Split(':');
            if (bits.Length is 3 or 4 && int.TryParse(bits[0], out var id) && long.TryParse(bits[1], out var limit))
                rules[id] = new TradeWatchRule(Math.Max(0, limit), bits[2] == "1", bits.Length == 4 && bits[3] == "1");
        }

        return rules;
    }
}
