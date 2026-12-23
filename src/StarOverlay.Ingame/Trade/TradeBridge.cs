using System;
using StarOverlay.Ingame.Ui;

namespace StarOverlay.Ingame.Trade;

/// <summary>
/// The agent's part of the plugin "거래소": calls the game's own exchange functions (the trade view model, GetVM("trade")) for the consignment sale: put an amount up
/// (AsyncExchangeSale), read the player's sales (AsyncExchangeSaleData), take a sale back or collect its proceeds (AsyncExchangeSaleTake). The game operations
/// "trade.start" (starts one operation, answers a ticket at once; the game's server request goes on in a coroutine, like the other bridges) and "trade.poll" (the answer of
/// a ticket: empty while it is on its way). The agent does not decide anything: the plugin in the service keeps the loop and the pauses. Nothing runs unless the plugin asks.
/// The text of an answer is read by the service (TradePoll): "done" or "nomodule" or "error|why", then lines err|code, now|ms, stock|n, item|guid|num|rate|endTime, raw|dump.
/// </summary>
static class TradeBridge
{
    const int StockItem = 10003; // the stone ("장미석", measured in the game: trade_data.DiamondItem = 10003, 10002 is the runo): its count is checked before an amount is put up

    /// <summary>
    /// "trade.start": args "sale|num|rate", "list" (a server request), "cache" (the list the game holds, no request), "take|guid", "stock", and for the favourites "care" (two requests),
    /// "carecache" (no request), "offers|configId" (in the notice time), "page|configId" (on sale), "buy|configId|price|guid", "burst|configId|price|guid|oneAtATime(0/1)|t1,t2,..." (at most 200 buy requests, each at its time on the game's
    /// clock) and "mail" (no request). Answers (true, ticket) or (false, "nomodule" / why).
    /// </summary>
    internal static (bool Ok, string Result) Start(string args)
    {
        var parts = (args ?? "").Split('|');
        string script;
        switch (parts[0])
        {
            case "sale" when parts.Length == 3 && int.TryParse(parts[1], out var num) && int.TryParse(parts[2], out var rate) && num > 0 && rate > 0:
                script = Prelude + SaleJob.Replace("@NUM@", num.ToString()).Replace("@RATE@", rate.ToString());
                break;
            case "list" when parts.Length == 1:
                script = Prelude + ListJob.Replace("@CALL@", "vm:AsyncExchangeSaleData(token)"); // a server request
                break;
            case "cache" when parts.Length == 1:
                script = Prelude + ListJob.Replace("@CALL@", "true"); // what the game holds already: no server request
                break;
            case "take" when parts.Length == 2 && IsPlain(parts[1]):
                script = Prelude + TakeJob.Replace("@GUID@", parts[1]);
                break;
            case "stock" when parts.Length == 1:
                script = Prelude + StockJob.Replace("@ITEM@", StockItem.ToString());
                break;
            case "care" when parts.Length == 1:
                script = Prelude + CareJob.Replace("@ASK@", "true"); // the favourites of both kinds: two server requests
                break;
            case "carecache" when parts.Length == 1:
                script = Prelude + CareJob.Replace("@ASK@", "false"); // what the game holds: no request
                break;
            case "offers" when parts.Length == 2 && int.TryParse(parts[1], out var offerItem) && offerItem > 0:
                script = Prelude + OffersJob.Replace("@ITEM@", offerItem.ToString());
                break;
            case "page" when parts.Length == 2 && int.TryParse(parts[1], out var pageItem) && pageItem > 0:
                script = Prelude + PageJob.Replace("@ITEM@", pageItem.ToString());
                break;
            case "buy" when parts.Length == 4 && int.TryParse(parts[1], out var buyItem) && buyItem > 0 && int.TryParse(parts[2], out var buyPrice) && buyPrice > 0
                            && (parts[3].Length == 0 || IsPlain(parts[3])):
                script = Prelude + BuyJob.Replace("@ITEM@", buyItem.ToString()).Replace("@PRICE@", buyPrice.ToString()).Replace("@GUID@", parts[3]);
                break;
            case "burst" when parts.Length == 6 && int.TryParse(parts[1], out var burstItem) && burstItem > 0 && long.TryParse(parts[2], out var burstPrice) && burstPrice > 0
                              && (parts[3].Length == 0 || IsPlain(parts[3])) && parts[4] is "0" or "1" && Times(parts[5]) is { } times:
                script = Prelude + BurstJob.Replace("@ITEM@", burstItem.ToString()).Replace("@PRICE@", burstPrice.ToString()).Replace("@GUID@", parts[3])
                    .Replace("@SERIAL@", parts[4] == "1" ? "true" : "false").Replace("@TIMES@", times);
                break;
            case "mail" when parts.Length == 1:
                script = Prelude + MailJob; // the new mails the game was told of (no request)
                break;
            default:
                return (false, "알 수 없는 거래소 조작");
        }

        if (!GameLua.Ready) return (false, "게임 Lua가 아직 준비되지 않았습니다");
        string answer;
        try
        {
            answer = GameLua.Query(script);
        }
        catch (Exception e)
        {
            StickerCache.Diag("trade: start failed: " + e.Message + "\n"); // development build only
            return (false, e.Message);
        }

        if (answer == "nomodule") return (false, "nomodule");
        return (true, answer);
    }

    /// <summary>"trade.poll": args = the ticket. Answers (true, "") while the game has not answered, else (true, the answer text).</summary>
    internal static (bool Ok, string Result) Poll(string args)
    {
        if (!int.TryParse(args, out var ticket)) return (false, "잘못된 번호");
        try
        {
            return (true, GameLua.Query(PollScript.Replace("@TICKET@", ticket.ToString())));
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }

    /// <summary>A guid is letters, digits and the hyphen, underscore and colon: it is written into a Lua string, so nothing else gets in.</summary>
    static bool IsPlain(string text)
    {
        if (text.Length == 0 || text.Length > 80) return false;
        foreach (var c in text)
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is ':' or '-' or '_')) return false;
        return true;
    }

    /// <summary>
    /// The times of a burst ("t1,t2,...", the game's clock in ms): 1 to 200 whole numbers (the plugin's window and gap give at most 161: 3 s before to 5 s after every 50 ms), written into
    /// a Lua table as they are; null when anything else is in it.
    /// </summary>
    static string? Times(string text)
    {
        var bits = text.Split(',');
        if (bits.Length is < 1 or > 200) return null;
        foreach (var bit in bits)
            if (!long.TryParse(bit, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var at) || at <= 0) return null;
        return string.Join(", ", bits);
    }

    // Shared by every job. The job table lives in the game's Lua state (_G.__starOverlayTrade); a job ends with box.jobs[id].done = true. 'trade' is the game's trade view
    // model; when the game has not loaded it (the exchange screen was never opened) the job is not started and the answer is 'nomodule'. raw is a short dump of the answer for the development log.
    const string Prelude = @"
local Z = _G.Z
local box = rawget(_G, '__starOverlayTrade')
if not box then box = { last = 0, jobs = {} } rawset(_G, '__starOverlayTrade', box) end
local okvm, vm = pcall(function() return Z.VMMgr.GetVM('trade') end)
if not okvm or not vm then return 'nomodule' end
-- The functions of the trade view model have 'self' as their first parameter (measured in the game: AsyncExchangeSaleData has 2 parameters, AsyncExchangeSale 4,
-- AsyncExchangeSaleTake 3, trade_vm.lua), so they are called as vm:Name(...). Without it the cancel token took the place of self and the game's async wrapper
-- (zutil.coro_util.async_to_sync) failed with 'bad argument #2 to insert (position out of bounds)'.
local function clean(text) return (tostring(text):gsub('[|\r\n]', ' ')) end
local function dump(v, depth)
  if type(v) ~= 'table' then return clean(v) end
  if depth >= 3 then return '{...}' end
  local parts, n = {}, 0
  for k, x in pairs(v) do
    n = n + 1
    if n > 40 then parts[#parts + 1] = '...' break end
    parts[#parts + 1] = clean(k) .. '=' .. dump(x, depth + 1)
  end
  return '{' .. table.concat(parts, ',') .. '}'
end
local function begin(kind, work)
  box.last = box.last + 1
  local id = box.last
  local job = { kind = kind, done = false, text = '' }
  box.jobs[id] = job
  local old = id - 20
  if box.jobs[old] then box.jobs[old] = nil end
  -- a token serves one server request only: a second request with the same token fails with '[ZRpc] invalid cancelToken on ProxyCall' (measured with
  -- AsyncExchangeCareList(1) then (2) on one token), so a job that asks twice takes a new token from its source for every request (fresh()), as the game does
  local source = Z.CancelSource.Rent()
  local token = source:CreateToken()
  local function fresh() return source:CreateToken() end
  local co = coroutine.create(function()
    local ok, a = pcall(work, token, fresh)
    if not ok then job.text = 'error|' .. clean(a)
    else job.text = 'done\n' .. a end
    job.done = true
    pcall(function() source:Recycle() end)
  end)
  local ok, err = coroutine.resume(co)
  if not ok then job.text = 'error|' .. clean(err) job.done = true end
  return tostring(id)
end
local function errLine(reply)
  -- the game's functions answer true when the request went through (measured for AsyncExchangeSaleData), false or an error code number otherwise
  local code = reply == true and '0' or reply == false and 'false' or type(reply) == 'number' and tostring(reply) or ''
  return 'err|' .. code .. '\nraw|' .. dump(reply, 0)
end
";

    const string SaleJob = @"
if not vm.AsyncExchangeSale then return 'nomodule' end
return begin('sale', function(token)
  local reply = vm:AsyncExchangeSale(@NUM@, @RATE@, token)
  return errLine(reply)
end)
";

    const string TakeJob = @"
if not vm.AsyncExchangeSaleTake then return 'nomodule' end
return begin('take', function(token)
  local reply = vm:AsyncExchangeSaleTake('@GUID@', token)
  return errLine(reply)
end)
";

    const string ListJob = @"
if not vm.AsyncExchangeSaleData then return 'nomodule' end
return begin('list', function(token)
  local reply = @CALL@
  -- the answer is stored in the game's trade data (measured): the sales in ConsignmentItemDataList, the lowest rate in ConsignmentMinRate
  local data = Z.DataMgr.Get('trade_data')
  local out = { 'now|' .. clean(Z.TimeTools.Now()) }
  local items = data and data.ConsignmentItemDataList
  if type(items) == 'table' then
    for _, it in pairs(items) do
      out[#out + 1] = 'item|' .. clean(it.guid) .. '|' .. clean(it.num) .. '|' .. clean(it.rate) .. '|' .. clean(it.endTime)
    end
  end
  out[#out + 1] = 'err|' .. (reply == true and '0' or reply == false and 'false' or type(reply) == 'number' and tostring(reply) or '')
  out[#out + 1] = 'raw|' .. dump(items, 0) .. ' minRate=' .. clean(data and data.ConsignmentMinRate)
  return table.concat(out, '\n')
end)
";

    const string StockJob = @"
local items = Z.VMMgr.GetVM('items')
if not items or not items.GetItemTotalCount then return 'nomodule' end
local data = Z.DataMgr.Get('trade_data')
local stone = data and data.DiamondItem or @ITEM@
return begin('stock', function(token)
  return 'stock|' .. clean(items.GetItemTotalCount(stone))
end)
";

    // The favourites ("관심"): AsyncExchangeCareList(type) asks the server for the cared items of one kind (1 = items for sale, 2 = items in their notice time, "공시"; measured:
    // E.EExchangeItemType) and keeps them in trade_data.ExchangeItemDict / ExchangeNoticeItemDict ({configId, num, minPrice, isCare}). The game itself asks at most every 5 s
    // (trade_data.RefreshCD); within that it answers from what it holds. Lines: fav|kind|configId|minPrice|num|name.
    const string CareJob = @"
if not vm.AsyncExchangeCareList then return 'nomodule' end
return begin('care', function(token, fresh)
  local data = Z.DataMgr.Get('trade_data')
  local errs = {}
  if @ASK@ then
    for _, kind in ipairs({ 1, 2 }) do
      local ok, r = pcall(function() return vm:AsyncExchangeCareList(kind, fresh()) end) -- one token per request
      if not ok then errs[#errs + 1] = clean(r) end
    end
  end
  local items = Z.TableMgr.GetTable('ItemTableMgr')
  local out = { 'now|' .. clean(Z.TimeTools.Now()) }
  local function add(kind, dict)
    for id, it in pairs(dict or {}) do
      if type(it) == 'table' and it.isCare then
        local name = ''
        pcall(function() local row = items.GetRow(it.configId or id) if row then name = row.Name end end)
        out[#out + 1] = 'fav|' .. kind .. '|' .. clean(it.configId or id) .. '|' .. clean(it.minPrice or 0) .. '|' .. clean(it.num or 0) .. '|' .. clean(name)
      end
    end
  end
  add(1, data and data.ExchangeItemDict)
  add(2, data and data.ExchangeNoticeItemDict)
  out[#out + 1] = 'err|' .. (#errs == 0 and '0' or table.concat(errs, ' '))
  return table.concat(out, '\n')
end)
";

    // The offers of one item in its notice time: AsyncExchangeNoticeDetail(configId, filter, nextPage) keeps the first page in trade_data.ExchangeNoticePriceItemList[configId]
    // ({price, num, itemInfo, guid, noticeTime}; the reply is zproto.ExchangeNoticeDetailReply). Lines: offer|guid|price|num|noticeTime.
    const string OffersJob = @"
if not vm.AsyncExchangeNoticeDetail then return 'nomodule' end
return begin('offers', function(token)
  local reply = vm:AsyncExchangeNoticeDetail(@ITEM@, {}, false, token)
  local data = Z.DataMgr.Get('trade_data')
  local out = { 'now|' .. clean(Z.TimeTools.Now()) }
  local list = data and data.ExchangeNoticePriceItemList and data.ExchangeNoticePriceItemList[@ITEM@]
  if type(list) == 'table' then
    for _, it in pairs(list) do
      out[#out + 1] = 'offer|' .. clean(it.guid) .. '|' .. clean(it.price) .. '|' .. clean(it.num) .. '|' .. clean(it.noticeTime)
    end
  end
  out[#out + 1] = 'raw|' .. dump(list, 0)
  return table.concat(out, '\n')
end)
";

    // The offers of one item on sale: AsyncExchangeItem(configId, filter, nextPage) keeps the first page in trade_data.ExchangePriceItemList[configId] (the same
    // ExchangePriceItemData; measured: an item that stacks comes in price groups without a guid, guid='' and num = how many at that price; any other item one offer per guid).
    // Lines: offer|guid|price|num|noticeTime.
    const string PageJob = @"
if not vm.AsyncExchangeItem then return 'nomodule' end
return begin('page', function(token)
  local reply = vm:AsyncExchangeItem(@ITEM@, {}, false, token)
  local data = Z.DataMgr.Get('trade_data')
  local out = { 'now|' .. clean(Z.TimeTools.Now()) }
  local list = data and data.ExchangePriceItemList and data.ExchangePriceItemList[@ITEM@]
  if type(list) == 'table' then
    for _, it in pairs(list) do
      out[#out + 1] = 'offer|' .. clean(it.guid) .. '|' .. clean(it.price) .. '|' .. clean(it.num) .. '|' .. clean(it.noticeTime)
    end
  end
  return table.concat(out, '\n')
end)
";

    // Buys one of an offer on sale: AsyncExchangeBuyItem(uuid, configId, num, price) (zproto.ExchangeBuyItemRequest{uuid, configId, num, price}; the game's own buy button calls it
    // with the guid of the offer, '' for an item that stacks). One at a time: num = 1.
    const string BuyJob = @"
if not vm.AsyncExchangeBuyItem then return 'nomodule' end
return begin('buy', function(token)
  local reply = vm:AsyncExchangeBuyItem('@GUID@', @ITEM@, 1, @PRICE@, token)
  return errLine(reply)
end)
";
    // A burst of buy requests for one offer whose notice time ends: one AsyncExchangeBuyItem (as BuyJob: its guid, '' for an item that stacks, num 1, its price; no page read) at each of
    // @TIMES@ (the game's clock, Z.TimeTools.Now, ms), timed here in the game, not in the service: the way between the two (a request and the poll) does not move the times. The game's
    // global frame timer (Z.GlobalTimerMgr:StartFrameTimer(key, func, 1, -1): func every frame until StopFrameTimer; measured: about every 33 ms) looks at the clock; a request is sent
    // in a coroutine of its own with a token of its own (a token serves one request) and the next is not held up by its answer, unless @SERIAL@ (an offer of more than one: then the
    // next goes only after the answer of the one before, so two buys cannot both go through). At most one request a frame (a burst started late does not send everything at once);
    // a time more than 3 s over is skipped. The first answer true stops the rest. The job ends when every request sent has its answer (at most 15 s after the last time).
    // Lines: now|ms, won|1/0, sent|n, try|i|planned|sent|answered|code (code '0' = bought).
    const string BurstJob = @"
if not vm.AsyncExchangeBuyItem then return 'nomodule' end
local timers = Z.GlobalTimerMgr
if not timers or not timers.StartFrameTimer then return 'nomodule' end
return begin('burst', function(token, fresh)
  local times = { @TIMES@ }
  local serial = @SERIAL@
  local st = { next = 1, sent = 0, back = 0, won = false, busy = false, tries = {}, why = '' }
  local me = coroutine.running()
  box.burst = (box.burst or 0) + 1
  local key = 'starOverlayTradeBurst' .. box.burst
  local finished = false
  local function fire(i, now)
    local try = { i = i, at = times[i], sent = now, back = 0, code = '' }
    st.tries[#st.tries + 1] = try
    st.sent = st.sent + 1
    st.busy = true
    local tk = st.sent == 1 and token or fresh()
    local co = coroutine.create(function()
      local ok, r = pcall(function() return vm:AsyncExchangeBuyItem('@GUID@', @ITEM@, 1, @PRICE@, tk) end)
      try.back = Z.TimeTools.Now()
      if ok then try.code = (r == true and '0' or r == false and 'false' or clean(r)) else try.code = 'x ' .. clean(r) end
      if ok and r == true then st.won = true end
      st.back = st.back + 1
      st.busy = false
    end)
    local okr, e = coroutine.resume(co)
    if not okr then try.code = 'x ' .. clean(e) st.back = st.back + 1 st.busy = false end
  end
  local function finish()
    if finished then return end
    finished = true
    pcall(function() timers:StopFrameTimer(key) end)
    if coroutine.status(me) == 'suspended' then coroutine.resume(me) end
  end
  local function tick()
    if finished then return end
    local now = Z.TimeTools.Now()
    while not st.won and st.next <= #times and now - times[st.next] > 3000 do st.next = st.next + 1 end -- too late: not sent
    if not st.won and st.next <= #times and now >= times[st.next] and not (serial and st.busy) then
      local i = st.next
      st.next = st.next + 1
      fire(i, now)
    end
    local over = st.won or st.next > #times
    if (over and st.back >= st.sent) or now > times[#times] + 15000 then finish() end
  end
  timers:StartFrameTimer(key, function()
    local ok, e = pcall(tick)
    if not ok then st.why = clean(e) finish() end
  end, 1, -1)
  if not finished then coroutine.yield() end -- resumed by finish()
  local out = { 'now|' .. clean(Z.TimeTools.Now()), 'won|' .. (st.won and '1' or '0'), 'sent|' .. st.sent }
  for _, t in ipairs(st.tries) do
    out[#out + 1] = 'try|' .. t.i .. '|' .. clean(t.at) .. '|' .. clean(t.sent) .. '|' .. clean(t.back) .. '|' .. t.code
  end
  if st.why ~= '' then out[#out + 1] = 'raw|tick error ' .. st.why end
  return table.concat(out, '\n')
end)
";

    // The mails the server announced (zproto.MailNtf.SyncNewMail carries only the uuid; mail_vm.ReceiveNewMail keeps it in mail_data.newUuidList_ and unReadUuIdList_). A sold sale is
    // announced with mail 1102 ("위탁 판매 성공", StallRule.SaleMailId); which mail a uuid is, is only known after asking the server, so every new uuid is a hint. Lines: mail|uuid, red|count.
    const string MailJob = @"
local md = Z.DataMgr.Get('mail_data')
return begin('mail', function(token)
  local out = {}
  local seen = {}
  for _, list in ipairs({ md and md.newUuidList_, md and md.unReadUuIdList_ }) do
    for k, v in pairs(list or {}) do
      local id = (type(v) == 'boolean') and k or v
      local text = clean(id)
      if not seen[text] then seen[text] = true out[#out + 1] = 'mail|' .. text end
    end
  end
  -- the red dot of the exchange's trade record ('거래 기록', E.RedType.TradeItemPreBuy = 1212; trading_ring_main_view puts it on binder_trading_record): the server keeps its count in the
  -- player's container (CharSerialize.redDot.redDotCount, pushed; red_service hands it to Z.RedPointMgr). Measured: on after a consignment sale was sold, still on after the mailbox was
  -- opened, off once the trade record is opened (AsyncCancelRedDot). Line: red|count (the larger of the container's count and the red dot node's).
  local red = 0
  pcall(function()
    local id = E.RedType.TradeItemPreBuy
    local count = Z.ContainerMgr.CharSerialize.redDot.redDotCount[id]
    if type(count) == 'number' and count > red then red = count end
    local node = Z.RedPointMgr.redPointData[id]
    if node and type(node.Num) == 'number' and node.Num > red then red = node.Num end
  end)
  out[#out + 1] = 'red|' .. clean(red)
  return table.concat(out, '\n')
end)
";

    const string PollScript = @"
local box = rawget(_G, '__starOverlayTrade')
local job = box and box.jobs[@TICKET@]
if not job then return 'error|no such ticket' end
if not job.done then return '' end
box.jobs[@TICKET@] = nil
return job.text
";
}
