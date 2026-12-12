using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Panda.ZGame;
using StarOverlay.Ingame.Ui;

namespace StarOverlay.Ingame.Collect;

/// <summary>
/// The agent's part of the plugin "수집품". "collect.look", which the plugin asks every few seconds, reads the game's own C# values only (no Lua): where the player stands
/// (ZBattleUtils.GetTargetPos) and which collectables the game sent for the area (ZEntityMgr.CollectionDict; the UId of the table is the uuid shifted 16 bits down, measured:
/// UId 133 = uuid 8717312). "collect.open" (the automatic opening) opens one of them, with the game's own button or with the request that button sends (<see cref="Open"/>). Nothing is read while the game shows no main screen (loading, the server selection)
/// or while the plugin's window is not drawn (switched to "숨김" or folded): the answer is then a single word. <see cref="Screens"/> counts how often the main screen came back:
/// every map change passes a loading screen, so the plugin reads the map's tables again only when it changes.
/// </summary>
static class CollectBridge
{
    const string PluginId = "collect.finder";
    const int CollectionType = 16; // EEntityType.EntCollection (measured: Z.PbEnum("EEntityType", "EntCollection") = 16)
    const float PressRange = 3f;   // the game offers a collectable's button within 2 m: farther away its buttons are not even looked for
    const float SendRange = 3.8f;  // the request: the server took 4.03 m (4.07 m in a straight line) and refused 10 m; a little inside what it took
    const float SendHeight = 2.5f;
    const int ChestTemplate = 1001, BookTemplate = 1006;

    static bool _shown;

    /// <summary>How often the game's main screen came back after it was gone (a loading screen, the server selection).</summary>
    internal static int Screens { get; private set; }

    /// <summary>Ten times a second: whether the game shows its main screen (the same test our windows are shown by).</summary>
    internal static void Shown(bool shown)
    {
        if (shown && !_shown) Screens++;
        _shown = shown;
    }

    /// <summary>
    /// "collect.look": "hidden" (no main screen: loading), "closed" (the plugin's window is not drawn), "wait" (no player yet), else the lines
    /// screen|n, pos|x|y|z, near|uid,uid,... (the collectables the game sent), yaw|degrees (where the camera looks; missing without a camera), states|n|mark (how many
    /// collectables the server told a state for and a mark of them: another mark means "collect.states" is worth reading again) and ms|time this took.
    /// </summary>
    internal static (bool Ok, string Result) Look()
    {
        if (!_shown) return (true, "hidden");
        if (UiRoot.Current?.WindowShown(PluginId) != true) return (true, "closed");
        var watch = Stopwatch.StartNew();
        var manager = Targeting.TargetAssistBridge.Manager();
        var player = manager?.PlayerEnt;
        var dict = manager?.CollectionDict;
        if (player == null || dict == null) return (true, "wait");
        var me = ZBattleUtils.GetTargetPos(player.Uuid, 0, false);
        var near = new List<string>();
        foreach (var pair in dict)
        {
            var uuid = pair.Key;
            if (((uuid >> 6) & 31) != CollectionType || pair.Value == null || pair.Value.EntityState != EEntityState.ERunning) continue;
            near.Add((uuid >> 16).ToString(CultureInfo.InvariantCulture));
        }

        var text = new StringBuilder()
            .Append("screen|").Append(Screens.ToString(CultureInfo.InvariantCulture)).Append('\n')
            .Append("pos|").Append(Num(me.x)).Append('|').Append(Num(me.y)).Append('|').Append(Num(me.z)).Append('\n')
            .Append("near|").Append(string.Join(",", near)).Append('\n')
            .Append(Yaw())
            .Append(StatesMark())
            .Append("ms|").Append(watch.Elapsed.TotalMilliseconds.ToString("0.000", CultureInfo.InvariantCulture));
        return (true, text.ToString());
    }

    /// <summary>"yaw|degrees" and a line break: where the game's camera looks on the ground (0 = +z, 90 = +x, as Unity turns), for the arrows of the list; empty when there is no camera.</summary>
    static string Yaw()
    {
        try
        {
            var camera = UnityEngine.Camera.main;
            if (camera == null) return "";
            return "yaw|" + camera.transform.eulerAngles.y.ToString("0.0", CultureInfo.InvariantCulture) + "\n";
        }
        catch (Exception)
        {
            return "";
        }
    }

    static System.Reflection.PropertyInfo _statesProperty;

    /// <summary>
    /// "collect.states": what the game keeps of the states the server told for the objects of the scene (ServerStateEntityMgr: personalStateDataDict_, the character's own,
    /// and serverStateDataDict_, shared). C# values only. One line per object: "p|uuid|uid|type|state|time" (personal) or "s|…" (shared). Measured 2026-12-12 (몽테놀 계곡, and
    /// again after another map): every chest and thing to read the character opened or picked up stands in the personal states with state 1 and the time (unix seconds) of it
    /// (chests 133, 138, 129 opened today, 140, 822, a luxury chest 219 opened three weeks before; books 944, 941, 928); the list holds the current map only.
    /// </summary>
    /// <summary>"states|n|mark" and a line break: the collectables (type 16) of the personal states and a mark of their uids, states and times; empty when there are none to read.</summary>
    static string StatesMark()
    {
        try
        {
            var dict = StatesManager()?.personalStateDataDict_;
            if (dict == null) return "";
            var count = 0;
            long mark = 17;
            foreach (var pair in dict)
            {
                if (((pair.Key >> 6) & 31) != CollectionType) continue;
                count++;
                mark += ((pair.Key >> 16) * 31 + pair.Value.ObjState) * 1_000_003 + pair.Value.InteractionTime; // the order of a dictionary does not matter: a sum
            }

            return "states|" + count.ToString(CultureInfo.InvariantCulture) + "|" + mark.ToString(CultureInfo.InvariantCulture) + "\n";
        }
        catch (Exception)
        {
            return "";
        }
    }

    static ServerStateEntityMgr StatesManager()
    {
        if (_statesProperty == null)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.FlattenHierarchy;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var property = assembly.GetType("Panda.ZGame.ServerStateEntityMgr")?.GetProperty("Instance", flags);
                if (property == null) continue;
                _statesProperty = property;
                break;
            }
        }

        return _statesProperty?.GetValue(null) as ServerStateEntityMgr;
    }

    internal static (bool Ok, string Result) States()
    {
        var states = StatesManager();
        if (states == null) return (true, "none");
        var text = new StringBuilder();
        void Add(string kind, ZUtil.Pool.Collections.ZDictionary<long, ServerStateData> dict)
        {
            if (dict == null) return;
            foreach (var pair in dict)
            {
                var uuid = pair.Key;
                text.Append(kind).Append('|').Append(uuid.ToString(CultureInfo.InvariantCulture)).Append('|').Append((uuid >> 16).ToString(CultureInfo.InvariantCulture))
                    .Append('|').Append(((uuid >> 6) & 31).ToString(CultureInfo.InvariantCulture)).Append('|').Append(pair.Value.ObjState.ToString(CultureInfo.InvariantCulture))
                    .Append('|').Append(pair.Value.InteractionTime.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
        }

        Add("p", states.personalStateDataDict_);
        Add("s", states.serverStateDataDict_);
        return (true, text.Length == 0 ? "empty" : text.ToString().TrimEnd('\n'));
    }

    static string Num(float value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>
    /// "collect.open": args "uid|template|mode". Only a collectable the server sent (ZEntityMgr.CollectionDict, type 16), only while the main screen and the plugin's window are shown.
    /// <list type="bullet">
    /// <item>mode "press": presses the game's own interaction button of it, exactly as the button on the screen does (interaction_data, the button with entityType_ 16 and
    /// entityId_ = uid; CheckCanBtn, then OnBtnClick). The game offers that button only within its reach (2 m); looked for only within <see cref="PressRange"/> on the ground.</item>
    /// <item>mode "send": sends the request the game's button sends, World.Interaction {type 1 (Begin), objectId = the uuid, templateId 1001/1006, seatGroupIndex -1}, through the
    /// game's own Lua function zproxy.world_proxy.Interaction (no packet is built here, the player is not moved); only within <see cref="SendRange"/> (straight line, measured now)
    /// and <see cref="SendHeight"/> up or down. The server's answer comes a moment later: "collect.result" reads it.</item>
    /// </list>
    /// Answers "ok" (pressed), "sent", "hidden", "closed", "gone" (not sent), "far" (too far, or the game offers no button), "cannot" (the game does not let it be pressed now),
    /// "error|why". Measured 2026-12-12 in 몽테놀 계곡: the game's button sends exactly that request (chest 138: ErrSuccess); sent from 4.03 m the server took it (944 picked up),
    /// from 10 m it answered ErrInteractionDistance (4952). BeginInteraction and DoInteractionWithoutCheck send nothing out of the button's reach.
    /// </summary>
    internal static (bool Ok, string Result) Open(string args)
    {
        var parts = (args ?? "").Split('|');
        if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) || uid <= 0
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var template) || parts[2] is not ("press" or "send"))
            return (false, "형식: uid|template|press 또는 send");
        var send = parts[2] == "send";
        if (send && template is not (ChestTemplate or BookTemplate)) return (false, "template: 1001 또는 1006");
        if (!_shown) return (true, "hidden");
        if (UiRoot.Current?.WindowShown(PluginId) != true) return (true, "closed");
        var manager = Targeting.TargetAssistBridge.Manager();
        var player = manager?.PlayerEnt;
        var dict = manager?.CollectionDict;
        if (player == null || dict == null) return (true, "gone");
        long uuid = 0;
        foreach (var pair in dict)
        {
            if (((pair.Key >> 6) & 31) != CollectionType || (pair.Key >> 16) != uid || pair.Value == null || pair.Value.EntityState != EEntityState.ERunning) continue;
            uuid = pair.Key;
            break;
        }

        if (uuid == 0) return (true, "gone");
        var me = ZBattleUtils.GetTargetPos(player.Uuid, 0, false);
        var at = ZBattleUtils.GetTargetPos(uuid, 0, false);
        var dx = at.x - me.x;
        var dy = at.y - me.y;
        var dz = at.z - me.z;
        if (send ? dx * dx + dy * dy + dz * dz > SendRange * SendRange || Math.Abs(dy) > SendHeight : dx * dx + dz * dz > PressRange * PressRange) return (true, "far");
        if (!GameLua.Ready) return (true, "far");
        try
        {
            var script = send
                ? SendScript.Replace("@UID@", uid.ToString(CultureInfo.InvariantCulture)).Replace("@UUID@", uuid.ToString(CultureInfo.InvariantCulture))
                    .Replace("@TPL@", template.ToString(CultureInfo.InvariantCulture))
                : PressScript.Replace("@UID@", uid.ToString(CultureInfo.InvariantCulture));
            return (true, GameLua.Query(script));
        }
        catch (Exception e)
        {
            return (true, "error|" + e.Message);
        }
    }

    /// <summary>
    /// "collect.result": args "uid". The server's answer to the last "send" of it, kept by the game's Lua: "answer|0" (ErrSuccess), "answer|4952" (ErrInteractionDistance), another
    /// error number, "answer|error|why" (the call failed), "answer|wait" (no answer yet) or "none" (nothing was sent). A read answer is forgotten.
    /// </summary>
    internal static (bool Ok, string Result) Result(string args)
    {
        if (!int.TryParse(args, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid) || uid <= 0) return (false, "형식: uid");
        if (!GameLua.Ready) return (true, "none");
        try
        {
            return (true, GameLua.Query(ResultScript.Replace("@UID@", uid.ToString(CultureInfo.InvariantCulture))));
        }
        catch (Exception e)
        {
            return (true, "error|" + e.Message);
        }
    }

    // the request of the game's button through the game's own function (a coroutine: the function waits for the server); its answer is kept for "collect.result"
    const string SendScript = @"
local Z = _G.Z
local uid = @UID@
local wp = package.loaded['zproxy.world_proxy']
if not wp or type(wp.Interaction) ~= 'function' then return 'error|no world_proxy.Interaction' end
local box = rawget(_G, '__starOverlayCollectAnswers')
if not box then box = {} rawset(_G, '__starOverlayCollectAnswers', box) end
local source = rawget(_G, '__starOverlayCollectSource')
if not source then source = Z.CancelSource.Rent() rawset(_G, '__starOverlayCollectSource', source) end
box[uid] = 'wait'
local co = coroutine.create(function()
  local ok, ret = pcall(wp.Interaction, { type = 1, objectId = @UUID@, templateId = @TPL@, seatGroupIndex = -1, petParam = {} }, source:CreateToken())
  box[uid] = ok and tostring(ret) or ('error|' .. tostring(ret))
end)
local ok, err = coroutine.resume(co)
if not ok then box[uid] = nil return 'error|' .. tostring(err) end
return 'sent'
";

    const string ResultScript = @"
local box = rawget(_G, '__starOverlayCollectAnswers')
local v = box and box[@UID@]
if v == nil then return 'none' end
if v ~= 'wait' then box[@UID@] = nil end
return 'answer|' .. tostring(v)
";

    // the game's own button of the collectable: found among the buttons the game offers now, pressed as the screen does (one cancel source of the game kept for all presses)
    const string PressScript = @"
local Z = _G.Z
local uid = @UID@
local target
local okD = pcall(function()
  for _, h in ipairs(Z.DataMgr.Get('interaction_data'):GetData()) do
    if h.entityType_ == 16 and h.entityId_ == uid then target = h break end
  end
end)
if not okD or not target then return 'far' end
local okC, yes = pcall(function() return target:CheckCanBtn() end)
if not okC or not yes then return 'cannot' end
local source = rawget(_G, '__starOverlayCollectSource')
if not source then source = Z.CancelSource.Rent() rawset(_G, '__starOverlayCollectSource', source) end
local result = 'ok'
local co = coroutine.create(function()
  local ok, err = pcall(function() target:OnBtnClick(source) end)
  if not ok then result = 'error|' .. tostring(err) end
end)
local ok, err = coroutine.resume(co)
if not ok then return 'error|' .. tostring(err) end
return result
";
}
