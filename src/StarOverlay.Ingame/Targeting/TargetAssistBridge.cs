using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Panda.ZGame;
using Panda.ZInput;
using StarOverlay.Ingame.Protocol;
using StarOverlay.Ingame.Ui;
using UnityEngine;

namespace StarOverlay.Ingame.Targeting;

/// <summary>
/// The agent's part of the plugin "전투 개선" (its targeting). While the plugin is on and the centre correction is on, the plugin looks five times a second for the enemy nearest to the middle
/// of the screen and makes it the game's target (ForceSetTarget) when the current target is not it, unless the current target is still on the screen and not farther from the
/// centre than that enemy plus the margin the player chose. The candidates are the enemies of the area (the game's monster and boss lists) that are alive and within the
/// distance the player chose for a monster or a boss, each is turned into a screen position with the game's camera. The distances at which the game lets go of a selected
/// target are raised to the chosen distances (never below the game's own) so that the target is kept that far; they are put back when the plugin goes off. Twice a second
/// the same enemies are reported to the service (name, level, health, distance, place on the screen) for the plugin's window, while the plugin shows its list. While the
/// plugin is off, or the game is still starting, it does nothing at all.
/// </summary>
static class TargetAssistBridge
{
    const float ListEvery = 0.5f;  // seconds between two reports of the enemies
    const float AutoEvery = 0.2f;  // seconds between two looks of the centre correction
    static float _switchMargin = 20f; // pixels (settings): the centre correction leaves the current target for a nearer one only when it is this much nearer to the centre
    const int MaxReported = 12;
    static float _aimLift = 0.1f; // settings: the aim point is this share of the screen height above the middle (the screen's y grows upwards)
    static bool _showAim;
    static bool _areaSelect, _showCircles, _manualAim, _blockAuto;
    static float _acquirePx = 250f, _releasePx = 400f; // settings: radii of the areas, in pixels of a 1920x1080 screen

    static bool _active;
    static float _detectDistance = RangeDefault; // settings: how near an enemy must be to be taken, and how far the game keeps a target (meters)
    static float _releaseDistance = RangeDefault;
    static bool _showList = true;
    static bool _showOffscreen = true;
    static bool _centerFix;
    static bool _switchOnKill;
    static float _holdTime = 2f; // seconds (settings): how long after the last attack the centre correction may not change the target
    static ulong _attackAdd;
    static float _lastAttack = -100f; // when the game's addition-weight end time last advanced: it advances every frame while the player attacks
    static bool _killFired; // the loss of the target was already taken up by WatchKill (until a target is there again)
    static long _prevTarget; // the target that was in reach at the last look (0: none)
    static PipeLink _link;
    static float _nextList;
    static string _lastSent = "";
    static bool _failedLogged;
    static float _nextRange;
    static float _nextAuto;
#if DEV_TOOLS
    static float _verifyAt;
    static long _verifyUuid;
#endif

    const float RangeDefault = 14f;
    const float GameMonsterReach = 14f, GameBossReach = 28f; // the reach of the game itself: what is looked at while the area selection is off
    const float ListReach = 42f; // how far the list of the enemies shows (meters): the largest release distance

#if DEV_TOOLS
    // ---- development build only (reads values, hooks nothing): when the game's "addition weight" window of the current target opens and stops (it advances every frame while
    // the player attacks) and every change of the target with who made it; written to the diag file as target-probe lines
    static ulong _probeAdd;
    static long _probeTarget = -1;
    static float _probeLastAdvance = -1f;
    static bool _probeAttacking, _probePluginMove;
    static float _retargetAt = -100f;
    static bool _lockWas;
    static long _lockUuid;
    static long _retargetUuid;
    static bool _lockChecked;
    static bool _callsPatched;
    static float _clearedAt = -100f;

    // Which functions of the game choose a target after a kill: each call of the "choose again" functions is written with the time left of the game's interval, its next check time
    // and the target it has just then; the periodic one (innerSelectTarget) only within a second after the target was cleared. Read-only: the postfix changes nothing.
    static void ProbePatchCalls()
    {
        _callsPatched = true;
        try
        {
            var harmony = new Harmony("staroverlay.targetprobecalls");
            foreach (var name in new[] { "reSelectTarget", "selectNewTarget", "processTarget" })
                harmony.Patch(AccessTools.Method(typeof(TargetComp), name), postfix: new HarmonyMethod(typeof(TargetAssistBridge), nameof(ProbeCall)));
            harmony.Patch(AccessTools.Method(typeof(TargetComp), "innerSelectTarget"), postfix: new HarmonyMethod(typeof(TargetAssistBridge), nameof(ProbeInner)));
        }
        catch (Exception e)
        {
            StickerCache.Diag("target-probe: call hooks failed: " + e.Message + (char)10);
        }
    }

    static float _keyAt = -100f;
    static readonly HashSet<string> InnerSeen = new();

    // the arguments of the choosing function (a text, a number, a flag): every distinct set once, with whether it came just after the game's lock or change key or just after a clear
    static void ProbeInner(object[] __args, bool __result)
    {
        var now = Time.realtimeSinceStartup;
        var text = new StringBuilder();
        foreach (var arg in __args)
        {
            if (text.Length > 0) text.Append(", ");
            text.Append(arg == null ? "null" : arg is string ? "\"" + arg + "\"" : arg.ToString());
        }

        var when = now - _keyAt < 0.5f ? "right after Tab/wheel click" : now - _clearedAt < 1f ? "near a clear" : "otherwise";
        var line = $"innerSelectTarget({text}) = {__result}; {when}";
        if (InnerSeen.Count < 60 && InnerSeen.Add(line)) StickerCache.Diag("target-probe: args " + line + (char)10);
        if (now - _keyAt < 0.5f) StickerCache.Diag($"target-probe: t={now:0.00}s the choosing function ran right after Tab/wheel click: ({text}) = {__result}" + (char)10);
    }

    static void ProbeCall(MethodBase __originalMethod)
    {
        var now = Time.realtimeSinceStartup;
        var name = __originalMethod.Name;
        if (name == "innerSelectTarget" && now - _clearedAt > 1f) return;
        var player = Manager()?.PlayerEnt;
        var comp = player?.TargetComp;
        if (comp == null) return;
        var target = ZBattleUtils.GetTarget(player);
        StickerCache.Diag($"target-probe: t={now:0.00}s game calls {name}; target now {(target == null ? 0 : target.Uuid)}; curStDelta {comp.curStDelta_:0.000}; checkEnd {comp.checkEndTime_}; {(now - _clearedAt < 5f ? (now - _clearedAt).ToString("0.00") + " s after the target was cleared" : "not near a clear")}\n");
    }

    // The moment the game's lock lets go while the target stays: what was true then (the distance to the target as the game measures it from the same positions this agent uses,
    // the distances at which the game lets go of a lock, whether a ray from the player to it is blocked, whether the player attacks, how long ago this plugin set the target).
    static void ProbeLock(PlayerEnt player, ZEntity target, float now)
    {
        var lockNow = PureEntityAttrPlayerTargetExtensions.GetAttrIsLock(player);
        var uuid = target == null ? 0L : target.Uuid;
        if (_lockWas && !lockNow && uuid != 0 && uuid == _lockUuid)
        {
            var comp = player.TargetComp;
            var meters = (ZBattleUtils.GetTargetPos(uuid, 0, false) - ZBattleUtils.GetTargetPos(player.Uuid, 0, false)).magnitude;
            var manager = Manager();
            var boss = manager != null && manager.BossDict != null && manager.BossDict.ContainsKey(uuid);
            var ray = "?";
            try
            {
                ray = comp.checkTargetCollideRayCast(target).ToString();
            }
            catch (Exception)
            {
            }

            StickerCache.Diag($"target-probe: t={now:0.00}s the game's lock let go of {uuid} (it stays the target): {meters:0.0} m away ({(boss ? "boss" : "monster")}); the game lets go of a lock at {Math.Sqrt(comp.sqrLockCancelRange_):0.#}/{Math.Sqrt(comp.sqrLargeLockCancelRange_):0.#} m and of a selection at {Math.Sqrt(comp.sqrSelectCancelRange_):0.#}/{Math.Sqrt(comp.sqrLargeSelectCancelRange_):0.#} m; ray blocked {ray}; {now - _retargetAt:0.00} s after our retarget; {(now - _lastAttack < 0.3f ? "attacking" : "not attacking")}" + (char)10);
        }

        _lockWas = lockNow;
        _lockUuid = lockNow ? uuid : 0;
    }

    static void ProbeTick()
    {
        if (!_lockChecked && _retargetUuid != 0 && Time.realtimeSinceStartup - _retargetAt >= 0.25f)
        {
            _lockChecked = true;
            try
            {
                var p = Manager()?.PlayerEnt;
                var t = p == null ? null : ZBattleUtils.GetTarget(p);
                StickerCache.Diag($"target: 0.25 s after the retarget of {_retargetUuid}: the game's lock state {(p == null ? "?" : PureEntityAttrPlayerTargetExtensions.GetAttrIsLock(p).ToString())}; its target {(t == null ? 0 : t.Uuid)}" + (char)10);
            }
            catch (Exception)
            {
            }
        }

        if (Input.GetKeyDown(KeyCode.Tab) || Input.GetKeyDown(KeyCode.Mouse2)) _keyAt = Time.realtimeSinceStartup;
        if (!_callsPatched) ProbePatchCalls();
        var comp = Manager()?.PlayerEnt?.TargetComp;
        if (comp == null) return;
        var target = ZBattleUtils.GetTarget(Manager().PlayerEnt);
        var uuid = target == null ? 0L : target.Uuid;
        var add = comp.additionalWeightEndTime_;
        var now = Time.realtimeSinceStartup;
        ProbeLock(Manager().PlayerEnt, target, now);
        if (add != _probeAdd && add != 0)
        {
            if (!_probeAttacking)
            {
                StickerCache.Diag($"target-probe: t={now:0.00}s addition-weight window OPENED (target {uuid})\n");
                _probeAttacking = true;
            }

            _probeLastAdvance = now;
        }
        else if (_probeAttacking && now - _probeLastAdvance > 0.15f)
        {
            StickerCache.Diag($"target-probe: t={now:0.00}s addition-weight window STOPPED advancing (last advance at {_probeLastAdvance:0.00}s, target {uuid})\n");
            _probeAttacking = false;
        }

        _probeAdd = add;
        if (uuid != _probeTarget)
        {
            if (uuid == 0 && _probeTarget > 0) _clearedAt = now;
            if (_probeTarget != -1)
                StickerCache.Diag($"target-probe: t={now:0.00}s target {_probeTarget} -> {uuid} by {(_probePluginMove ? "this plugin" : "the game or the player")}{(uuid == 0 && now - _retargetAt < 2f ? $" ({now - _retargetAt:0.00} s after our own retarget)" : "")}; {(_probeAttacking ? "inside the window (advancing)" : $"{now - _probeLastAdvance:0.00} s after the last advance")}\n");
            _probeTarget = uuid;
            _probePluginMove = false;
        }
    }
#endif

#if DEV_TOOLS
    // development build only: what the checks cost (time and managed allocations per call), written to the diag file every 5 seconds
    sealed class Cost
    {
        public int Calls;
        public double Ms, MaxMs;
        public long Bytes;
    }

    static readonly Cost CostFix = new(), CostRanges = new(), CostReport = new();
    static int _scanned, _inRange, _scanSum, _rangeSum, _scanCalls;
    static float _nextCostLog;

    static void Measure(Cost cost, Action action)
    {
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        action();
        watch.Stop();
        var ms = watch.Elapsed.TotalMilliseconds;
        cost.Calls++;
        cost.Ms += ms;
        if (ms > cost.MaxMs) cost.MaxMs = ms;
        cost.Bytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
    }

    static string Line(string name, Cost cost) => cost.Calls == 0 ? "" : $"{name}: {cost.Calls} calls, avg {cost.Ms / cost.Calls:0.000} ms, max {cost.MaxMs:0.000} ms, {cost.Bytes / cost.Calls} bytes/call; ";

    static void LogCost()
    {
        if (Time.realtimeSinceStartup < _nextCostLog) return;
        _nextCostLog = Time.realtimeSinceStartup + 5f;
        var text = Line("centre-fix", CostFix) + Line("ranges", CostRanges) + Line("report", CostReport);
        if (text.Length == 0) return;
        StickerCache.Diag($"target: cost over 5 s - {text}enemies in the area avg {(_scanCalls == 0 ? 0 : _scanSum / _scanCalls)}, in reach avg {(_scanCalls == 0 ? 0 : _rangeSum / _scanCalls)}" + (char)10);
        foreach (var cost in new[] { CostFix, CostRanges, CostReport }) { cost.Calls = 0; cost.Ms = 0; cost.MaxMs = 0; cost.Bytes = 0; }
        _scanSum = _rangeSum = _scanCalls = 0;
    }
#endif

    /// <summary>One distance of the game (squared meters) that this plugin raised: what it set (0: none set; a value that differs from it is the game's own) and the game's own, to put back.</summary>
    sealed class Reach
    {
        public float Set;
        public float Game;
    }

    static readonly Reach SelectNormal = new(), SelectLarge = new(), LockNormal = new(), LockLarge = new();

    sealed class Enemy
    {
        public long Uuid;
        public double Meters;
        public bool OnScreen;
        public float Center;
        public int Kind; // 0 a monster, 1 an elite, 2 a boss (the game's own: ZEntity.IsElite, IsBoss)
    }

    /// <summary>The service says whether the plugin is on and the options of the settings window.</summary>
    public static void Apply(TargetDto dto, PipeLink link)
    {
        _link = link;
        _active = dto.Active;
        _releaseDistance = Mathf.Clamp(dto.ReleaseDistance, 1, 60);
        _detectDistance = Mathf.Clamp(dto.DetectDistance, 1, _releaseDistance);
        _showList = dto.ShowList;
        _showOffscreen = dto.ShowOffscreen;
        _centerFix = dto.CenterFix;
        _switchOnKill = dto.SwitchOnKill;
        _holdTime = Mathf.Clamp(dto.HoldMs, 500, 5000) / 1000f;
        _aimLift = Mathf.Clamp(dto.AimHeightPercent, 0, 50) / 100f;
        _showAim = dto.ShowAim;
        _areaSelect = dto.AreaSelect;
        _showCircles = dto.ShowCircles;
        _manualAim = dto.ManualAim;
        _blockAuto = dto.BlockGameAuto;
        if (_active && (_manualAim || (_areaSelect && _blockAuto))) PatchLockKey(); // the lock key's time is also what the block of the game's own choosing needs
        _acquirePx = Mathf.Clamp(dto.AcquirePx, 50, 500);
        _releasePx = Mathf.Max(Mathf.Clamp(dto.ReleasePx, 100, 800), _acquirePx);
        _switchMargin = Mathf.Clamp(dto.SwitchMargin, 10, 60);
        if (!_showList || !_active) _lastSent = ""; // the window clears its list itself; a list shown again is sent again
        if (!_active) AimMarker.Hide();
        if (_active && _areaSelect && _blockAuto) PatchBlockAuto();
        if (!_active || !_areaSelect) RestoreRanges(); // the game's own distances are back as soon as the plugin or the distance setting goes off
    }

    /// <summary>Every frame: five times a second the centre correction, twice a second the distances and the report of the enemies.</summary>
    public static void Tick()
    {
        if (!_active || !GameLua.Ready) return;
        try
        {
            if (Time.realtimeSinceStartup >= _nextRange)
            {
                _nextRange = Time.realtimeSinceStartup + ListEvery;
#if DEV_TOOLS
                Measure(CostRanges, ApplyRanges);
#else
                ApplyRanges();
#endif

            }

#if DEV_TOOLS
            ProbeTick();
#endif
            UpdateAim();
            if ((_centerFix || _areaSelect)) TrackAttack();
            if (_switchOnKill && Application.isFocused) WatchKill();

            if ((_centerFix || _switchOnKill || _areaSelect) && Time.realtimeSinceStartup >= _nextAuto && Application.isFocused)
            {
                _nextAuto = Time.realtimeSinceStartup + AutoEvery;
#if DEV_TOOLS
                Measure(CostFix, Check);
#else
                Check();
#endif
            }

#if DEV_TOOLS
            if (_verifyAt > 0f && Time.realtimeSinceStartup >= _verifyAt)
            {
                _verifyAt = 0f;
                var held = Manager()?.PlayerEnt;
                var target = held == null ? null : ZBattleUtils.GetTarget(held);
                StickerCache.Diag($"target: 1.5s after the correction the game targets {(target == null ? "none" : target.Uuid.ToString())} (picked {_verifyUuid}) => {(target != null && target.Uuid == _verifyUuid ? "HELD" : "LOST")}\n");
            }
#endif
            if (_showList && Time.realtimeSinceStartup >= _nextList)
            {
                _nextList = Time.realtimeSinceStartup + ListEvery;
#if DEV_TOOLS
                Measure(CostReport, Report);
#else
                Report();
#endif
            }

#if DEV_TOOLS
            LogCost();
#endif
        }
        catch (Exception e)
        {
            if (_failedLogged) return;
            _failedLogged = true;
            Plugin.L.LogWarning("targeting: " + e.Message);
        }
    }

    static PropertyInfo _managerProperty;

    /// <summary>The game's entity manager (its static Instance property is looked up once: this is also asked every frame).</summary>
    internal static ZEntityMgr Manager()
    {
        if (_managerProperty == null)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var property = assembly.GetType("Panda.ZGame.ZEntityMgr")?.GetProperty("Instance", flags);
                if (property == null) continue;
                _managerProperty = property;
                break;
            }
        }

        return _managerProperty?.GetValue(null) as ZEntityMgr;
    }

    static object Instance(string typeName)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var type = assembly.GetType(typeName);
            if (type == null) continue;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
            var property = type.GetProperty("Instance", flags);
            if (property != null) return property.GetValue(null);
        }

        return null;
    }

    /// <summary>The enemies within the distance the player chose for a monster or a boss (alive ones), with their place on the screen.</summary>
    static List<Enemy> Gather(out PlayerEnt player, out TargetComp comp, float meters = -1f)
    {
        var manager = Manager();
        player = manager?.PlayerEnt;
        comp = player?.TargetComp;
        var enemies = new List<Enemy>();
        var camera = Camera.main;
        if (comp == null || camera == null) return enemies;
        var centre = new Vector2(Screen.width / 2f, Screen.height / 2f + Screen.height * _aimLift); // the aim point is above the middle: the fight is seen from above, so the enemies are mostly above the middle of the screen
        var playerPos = ZBattleUtils.GetTargetPos(player.Uuid, 0, false);
        // the distance asked for; else the detect distance while the area selection is on, and the game's own reach (monsters 14 m, bosses 28 m) while it is off
        var taken = new HashSet<long>();
        void Take(Il2CppSystem.Collections.Generic.Dictionary<long, ZEntity> dict, float own)
        {
            if (dict == null) return;
            var reach = (meters >= 0f ? meters : _areaSelect ? _detectDistance : own) * (meters >= 0f ? meters : _areaSelect ? _detectDistance : own);
            foreach (var pair in dict)
            {
#if DEV_TOOLS
                _scanned++;
#endif
                var entity = pair.Value;
                if (entity == null || entity.EntityState != EEntityState.ERunning || KnownDead(pair.Key) || !taken.Add(pair.Key)) continue; // an enemy is listed once, also when the game keeps it in both lists; // gone or going, or a corpse (the game keeps a dead monster's state at ERunning for a while)
                if (IsNameless(entity.BaseId)) continue; // a monster with no name in the game's monster table is not one of the fight (an invisible helper, a trigger): it is not on the map for the player
                var world = ZBattleUtils.GetTargetPos(pair.Key, 0, false);
                var sqr = (world - playerPos).sqrMagnitude;
                if (sqr > reach) continue; // beyond the chosen distance
                var camp = EntityAttrExtensions.GetCampWithPlayer(entity); // the game's own camp relation to the player
                if (camp != ECampRelation.Hostile) continue; // only a hostile enemy is a target: the game lets go of an ally at once (a dummy of the allies was locked again every 0.07 s)
                var screen = camera.WorldToScreenPoint(world);
                var onScreen = screen.z > 0f && screen.x >= 0f && screen.x <= Screen.width && screen.y >= 0f && screen.y <= Screen.height;
                enemies.Add(new Enemy { Kind = entity.IsBoss ? 2 : entity.IsElite ? 1 : 0, Uuid = pair.Key, Meters = Math.Sqrt(sqr), OnScreen = onScreen, Center = onScreen ? Vector2.Distance(new Vector2(screen.x, screen.y), centre) : float.MaxValue });
            }
        }

#if DEV_TOOLS
        _scanned = 0;
#endif
        // the game's own target lists are only filled for the moment of its own choice, so the enemies of the area are taken: monsters, and bosses with their own distance
        Take(manager.MonsterDict, GameMonsterReach);
        Take(manager.BossDict, GameBossReach);
#if DEV_TOOLS
        _scanSum += _scanned;
        _rangeSum += enemies.Count;
        _scanCalls++;
#endif
        return enemies;
    }

    // The monster table gives a name to every monster the player fights; the monsters of the list that have none (33404, 70503 ...) are not on the map: no model is drawn for them and the game shows no health bar. The table is asked once
    // for each monster number (the game's Lua, one call); a number the table could not be asked about counts as named (it is asked again later).
    static readonly Dictionary<int, bool> NamelessMonsters = new();

    const string NameScript = @"
local Z = _G.Z
local ok, tbl = pcall(function() return Z.TableMgr.GetTable('MonsterTableMgr') end)
if not ok or tbl == nil then return '?' end
local okR, row = pcall(tbl.GetRow, tonumber('@ID@'), true)
if not okR or row == nil then return '?' end
local okN, name = pcall(function() return row.Name end)
if not okN then return '?' end
if name ~= nil and tostring(name) ~= '' then return '1' end
return '0'
";

    static bool IsNameless(int monsterId)
    {
        if (monsterId <= 0) return false;
        if (NamelessMonsters.TryGetValue(monsterId, out var known)) return known;
        try
        {
            var answer = GameLua.Query(NameScript.Replace("@ID@", monsterId.ToString(CultureInfo.InvariantCulture))).Trim();
            if (answer != "0" && answer != "1") return false; // not known yet: asked again at the next look
            var nameless = answer == "0";
            NamelessMonsters[monsterId] = nameless;
#if DEV_TOOLS
            if (nameless) StickerCache.Diag($"target: monster {monsterId} has no name in the monster table: left out of the enemies{(char)10}");
#endif
            return nameless;
        }
        catch (Exception)
        {
            return false; // the game's Lua is not ready
        }
    }

    // A killed monster stays in the game's monster list with the state ERunning for a while, so its state does not say that it is dead; its health does. An enemy about to be
    // taken as the target is asked for its health (the game's Lua, one call, only when something is taken); one with no health left is put in this set and left out for good.
    // The exclusion lasts a short time only: a monster that has just appeared may have no health yet (the value arrives a moment after it spawns), and it must not be
    // left out for good; a corpse that is asked again later is found dead again.
    static readonly Dictionary<long, float> Dead = new();
    const float DeadFor = 1.5f; // seconds

    static bool KnownDead(long uuid) => Dead.TryGetValue(uuid, out var until) && Time.realtimeSinceStartup < until;

    static void MarkDead(long uuid)
    {
        if (Dead.Count > 300) Dead.Clear();
        Dead[uuid] = Time.realtimeSinceStartup + DeadFor;
    }

    const string HealthScript = @"
local Z = _G.Z
local okE, e = pcall(function() return Z.EntityMgr:GetEntity(tonumber('@ID@')) end)
if not okE or e == nil then return '-1' end
local okA, a = pcall(function() return e:GetLuaAttr(Z.PbAttrEnum('AttrHp')) end)
if not okA or a == nil then return '-1' end
local okV, v = pcall(function() return a.Value end)
if not okV or type(v) ~= 'number' then return '-1' end
return tostring(math.floor(v))
";

    /// <summary>True when the game says the enemy has no health left (an enemy whose health cannot be read counts as alive).</summary>
    static bool IsDead(long uuid)
    {
        if (KnownDead(uuid)) return true;
        try
        {
            var answer = GameLua.Query(HealthScript.Replace("@ID@", uuid.ToString(CultureInfo.InvariantCulture))).Trim();
            if (!long.TryParse(answer, NumberStyles.Integer, CultureInfo.InvariantCulture, out var health) || health != 0) return false;
            MarkDead(uuid);
            StickerCache.Diag($"target: {uuid} has no health left: left out\n"); // development build only
            return true;
        }
        catch (Exception)
        {
            return false; // the game's Lua is not ready
        }
    }

#if DEV_TOOLS
    static readonly HashSet<long> Flagged = new();

    /// <summary>
    /// Development log, once per enemy: what the game says about an enemy that is listed (is it in the view, in the player's scene dimension, a body part of another monster, being destroyed, in a cutscene, a summon, has it a model),
    /// to tell the listed enemies that are not really on the map from the real ones.
    /// </summary>
    static void LogFlags(Enemy enemy, string name, long hp, long maxHp)
    {
        if (Flagged.Count > 400) Flagged.Clear();
        if (!Flagged.Add(enemy.Uuid)) return;
        try
        {
            var manager = Manager();
            ZEntity entity = null;
            if (manager?.MonsterDict == null || !manager.MonsterDict.TryGetValue(enemy.Uuid, out entity))
                if (manager?.BossDict != null) manager.BossDict.TryGetValue(enemy.Uuid, out entity);
            if (entity == null) return;
            string Read(Func<object> get)
            {
                try
                {
                    return Convert.ToString(get(), CultureInfo.InvariantCulture);
                }
                catch (Exception)
                {
                    return "?";
                }
            }

            StickerCache.Diag($"target-flags: {enemy.Uuid} {name} base {Read(() => entity.BaseId)} model {Read(() => entity.ModelId)} hp {hp}/{maxHp} {enemy.Meters:0.0}m onScreen {enemy.OnScreen} | inView {Read(() => entity.IsInView)} sameDimension {Read(() => entity.IsSameSceneDimension)} bodyPart {Read(() => entity.IsBodyPart)} destroying {Read(() => entity.IsDestroying)} cutscene {Read(() => entity.InCutscene)} summon {Read(() => entity.IsSummon)} static {Read(() => entity.IsStatic)} noModel {Read(() => entity.Model == null)} type {Read(() => entity.EntType)} source {Read(() => entity.SourceType)}{(char)10}");
        }
        catch (Exception)
        {
        }
    }
#endif

    /// <summary>The nearest enemy (within the pixels given) that is alive: a dead one found on the way is taken out of the list and the next one is tried.</summary>
    static Enemy Alive(List<Enemy> enemies, float within = float.MaxValue)
    {
        for (var i = 0; i < 5; i++)
        {
            var pick = Nearest(enemies, within);
            if (pick == null) return null;
            if (!IsDead(pick.Uuid)) return pick;
            enemies.RemoveAll(e => e.Uuid == pick.Uuid);
        }

        return null;
    }

    /// <summary>The enemy on the screen nearest to the aim point (only those within <paramref name="within"/> pixels of it when that is given).</summary>
    static Enemy Nearest(List<Enemy> enemies, float within = float.MaxValue)
    {
        Enemy best = null;
        foreach (var enemy in enemies)
            if (enemy.OnScreen && enemy.Center <= within && (best == null || enemy.Center < best.Center)) best = enemy;
        return best;
    }

    /// <summary>A radius that is set for a 1920x1080 screen, in pixels of the screen the game runs on now.</summary>
    static float ScreenPx(float px) => px * Screen.height / 1080f;

    static float Raise(float current, float meters, Reach reach)
    {
        if (current != reach.Set) reach.Game = current; // not what we set: the game's own value (the first time, or a new character that was just made)
        var target = meters * meters; // exactly the chosen reach, which can be below the game's own
        reach.Set = target;
        return target;
    }

    static float Restore(float current, Reach reach)
    {
        var back = reach.Set != 0f && current == reach.Set ? reach.Game : current;
        reach.Set = 0f;
        return back;
    }

    /// <summary>
    /// Sets the distances at which the game lets go of a selected target and of a locked target to the chosen release distance (it can be below the game's own), so that a target is
    /// kept exactly as far as the player chose.
    /// </summary>
    static void ApplyRanges()
    {
        if (!_areaSelect) return; // the game's own distances stay
        var comp = Manager()?.PlayerEnt?.TargetComp;
        if (comp == null) return;
        var selectNormal = comp.sqrSelectCancelRange_;
        var selectLarge = comp.sqrLargeSelectCancelRange_;
        var lockNormal = comp.sqrLockCancelRange_;
        var lockLarge = comp.sqrLargeLockCancelRange_;
        // all four distances at which the game lets go are the chosen release distance (a target is taken inside the nearer detect distance, so a hit enemy that is pushed back some 6 m
        // does not lose the lock); the game seems to let go of a boss a few meters farther than that (17.6 m at 14 m, measured, not explained)
        var newSelectNormal = Raise(selectNormal, _releaseDistance, SelectNormal);
        var newSelectLarge = Raise(selectLarge, _releaseDistance, SelectLarge);
        var newLockNormal = Raise(lockNormal, _releaseDistance, LockNormal);
        var newLockLarge = Raise(lockLarge, _releaseDistance, LockLarge);
        if (newSelectNormal != selectNormal) comp.sqrSelectCancelRange_ = newSelectNormal;
        if (newSelectLarge != selectLarge) comp.sqrLargeSelectCancelRange_ = newSelectLarge;
        if (newLockNormal != lockNormal) comp.sqrLockCancelRange_ = newLockNormal;
        if (newLockLarge != lockLarge) comp.sqrLargeLockCancelRange_ = newLockLarge;
        if (newSelectNormal != selectNormal || newSelectLarge != selectLarge || newLockNormal != lockNormal || newLockLarge != lockLarge)
            StickerCache.Diag($"target: distances now select {Math.Sqrt(newSelectNormal):0}/{Math.Sqrt(newSelectLarge):0} m, lock {Math.Sqrt(newLockNormal):0}/{Math.Sqrt(newLockLarge):0} m (the game's own: select {Math.Sqrt(SelectNormal.Game):0}/{Math.Sqrt(SelectLarge.Game):0}, lock {Math.Sqrt(LockNormal.Game):0}/{Math.Sqrt(LockLarge.Game):0} m)\n"); // development build only
    }

    /// <summary>Puts the game's own distances back.</summary>
    static void RestoreRanges()
    {
        try
        {
            var comp = GameLua.Ready ? Manager()?.PlayerEnt?.TargetComp : null;
            if (comp != null)
            {
                comp.sqrSelectCancelRange_ = Restore(comp.sqrSelectCancelRange_, SelectNormal);
                comp.sqrLargeSelectCancelRange_ = Restore(comp.sqrLargeSelectCancelRange_, SelectLarge);
                comp.sqrLockCancelRange_ = Restore(comp.sqrLockCancelRange_, LockNormal);
                comp.sqrLargeLockCancelRange_ = Restore(comp.sqrLargeLockCancelRange_, LockLarge);
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Makes the enemy the game's target and locks it: the game's lock call switches between locked and free and the lock state cannot be read here, so freeing first makes
    /// the one call after the target is set always lock; a lock keeps the game's own automatic choice from taking the target back.
    /// </summary>
    static void Retarget(TargetComp comp, long uuid)
    {
        comp.CancelLock();
        comp.ForceSetTarget(uuid);
        var locked = comp.LockTargetOrCancel();
        _prevTarget = uuid; // what this plugin set: a change of the target that the watch sees from here on is not its own
#if DEV_TOOLS
        // what the game says right after the calls: what the lock call returned, the target it has now, and whether a ray from the player to it is blocked (the game cancels such a target)
        var player = Manager()?.PlayerEnt;
        var now = player == null ? null : ZBattleUtils.GetTarget(player);
        var ray = "?";
        try
        {
            if (now != null) ray = comp.checkTargetCollideRayCast(now).ToString();
        }
        catch (Exception)
        {
        }

        _retargetAt = Time.realtimeSinceStartup;
        var lockNow = "?";
        try
        {
            if (player != null) lockNow = PureEntityAttrPlayerTargetExtensions.GetAttrIsLock(player).ToString();
        }
        catch (Exception)
        {
        }

        _retargetUuid = uuid;
        _lockChecked = false;
        var retMeters = player == null ? -1f : (ZBattleUtils.GetTargetPos(uuid, 0, false) - ZBattleUtils.GetTargetPos(player.Uuid, 0, false)).magnitude;
        StickerCache.Diag($"target: retarget {uuid}: the lock call returned {locked}; the game's lock state right after: {lockNow}; the game's target now {(now == null ? 0 : now.Uuid)}; {retMeters:0.0} m away; ray blocked {ray}\n");
#endif
#if DEV_TOOLS
        _verifyUuid = uuid;
        _probePluginMove = true;
        _verifyAt = Time.realtimeSinceStartup + 1.5f;
#endif
    }

    /// <summary>
    /// The look five times a second (when the centre correction or the switch on a kill is on). The centre correction: the target is moved to the enemy nearest to the aim point
    /// unless the current target is still on the screen and not farther from the aim point than that enemy plus the margin (so that it does not jump between two enemies that
    /// are about as near). The switch on a kill: when the target that was in reach a moment ago is gone (killed, or out of reach) the enemy nearest to the aim point is taken at once.
    /// </summary>
    static void Check()
    {
        var kept = Gather(out var player, out var comp, _releaseDistance); // the target is kept as far as the release distance, another one is only taken inside the detect distance
        if (player == null) return;
        var enemies = kept.FindAll(e => e.Meters <= _detectDistance);
        var current = ZBattleUtils.GetTarget(player);
        var now = current == null ? null : kept.Find(e => e.Uuid == current.Uuid);
        var acquireRange = _areaSelect ? ScreenPx(_acquirePx) : float.MaxValue; // a new target is taken from inside the acquire area when the areas are on
        if (now == null)
        {
            // no target in reach: it is gone when there was one a moment ago
            if (_prevTarget == 0)
            {
                // no target at all: with the distance setting or the areas on, the enemy nearest to the aim point (inside the acquire area) within the chosen distance is taken
                if (_areaSelect && current == null && Nearest(enemies, acquireRange) != null)
                {
                    var take = Alive(enemies, acquireRange); // a corpse is not taken
                    if (take != null)
                    {
                        StickerCache.Diag($"target: acquire {take.Uuid} ({take.Meters:0.0} m, {take.Center:0} px from the aim point)\n"); // development build only
                        Retarget(comp, take.Uuid);
                    }
                }

                return;
            }

            if (!_switchOnKill)
            {
                _prevTarget = 0;
                return;
            }

            var keepRange = ScreenPx(_releasePx); // after a kill the next enemy is taken from anywhere inside the release area (the area the target would have been kept in), not only the smaller acquire area
            if (Nearest(enemies, keepRange) == null) return; // nobody to take yet: tried again at the next look
            var next = Alive(enemies, keepRange); // the killed enemy is still in the game's list for a while: it is left out (no health), the next one is taken
            if (next == null) return;
            StickerCache.Diag($"target: switch on a kill {_prevTarget} -> {next.Uuid}\n"); // development build only
            _prevTarget = 0;
            Retarget(comp, next.Uuid);
            return;
        }

        _prevTarget = current.Uuid;
        _killFired = false;
        var resting = Time.realtimeSinceStartup - _lastAttack >= _holdTime; // false while the player attacks (or stopped less than the chosen time ago): the target is kept
        if (_areaSelect && resting && (!now.OnScreen || now.Center > ScreenPx(_releasePx)))
        {
            // the target is outside the release area (or off the screen) and the hold time is over: it is let go
            StickerCache.Diag($"target: release {current.Uuid} ({(now.OnScreen ? now.Center.ToString("0") + " px from the aim point" : "off the screen")})\n"); // development build only
            comp.CancelLock();
            comp.CancelTarget();
            _prevTarget = 0;
            return;
        }

        if (!_centerFix || !resting) return;
        var best = Nearest(enemies);
        if (best == null || current.Uuid == best.Uuid || (now.OnScreen && now.Center <= best.Center + _switchMargin)) return;
        best = Alive(enemies); // only an enemy that is about to be taken is asked for its health
        if (best == null || current.Uuid == best.Uuid || (now.OnScreen && now.Center <= best.Center + _switchMargin)) return;
        StickerCache.Diag($"target: centre correction {current.Uuid} -> {best.Uuid}\n"); // development build only
        Retarget(comp, best.Uuid);
    }

    static bool _blockPatched;
#if DEV_TOOLS
    static int _blocked;
#endif

    /// <summary>
    /// The game chooses a target by itself with TargetComp.innerSelectTarget(text, number, flag): the call whose flag is true is its own choosing (every 0.3 s, and the one that picks a
    /// new target right after the target died); the calls made for a skill have the flag false and the game's lock and change keys call it with (null, 0, false) (measured with the
    /// development build). While the screen areas and "game's own target off" are on, the calls with the flag true are skipped (the function answers "no target chosen"), so the
    /// game picks nothing by itself and this agent's own choices (and the keys and the skills) are the only ones. The hook is put in once, the first time the option is on,
    /// and lets every call through while the option or the plugin is off.
    /// </summary>
    static void PatchBlockAuto()
    {
        if (_blockPatched) return;
        _blockPatched = true;
        try
        {
            var harmony = new Harmony("staroverlay.targetblockauto");
            harmony.Patch(AccessTools.Method(typeof(TargetComp), "innerSelectTarget"), prefix: new HarmonyMethod(typeof(TargetAssistBridge), nameof(BeforeInnerSelect)));
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("targeting: auto choice hook failed: " + e.Message);
        }
    }

    static float _lockKeyAt = -100f;

    /// <summary>The game's lock key (Tab or the wheel click) is being handled: its own call of the choosing function that follows is the player's.</summary>
    static void BeforeLockKey() => _lockKeyAt = Time.realtimeSinceStartup;

    static bool BeforeInnerSelect(string __0, int __1, bool __2, ref bool __result)
    {
        if (!_active || !_areaSelect || !_blockAuto) return true; // the option is off: the game goes on
        // the calls with the flag are the game's own choosing (every 0.3 s and the one that picks a new target right after the target died); the game's pick after a target was let
        // go (also by this agent) is made with the arguments of the lock key (null, 0, false), so such a call counts as the player's only within a moment of the key (measured with the
        // development build); a skill's call carries its own name and number
        if (!__2 && !(__0 == null && __1 == 0 && Time.realtimeSinceStartup - _lockKeyAt > 0.3f)) return true;
        __result = false;
#if DEV_TOOLS
        if (++_blocked % 25 == 1) StickerCache.Diag($"target: the game's own choice was skipped ({_blocked} so far)\n"); // development build only
#endif
        return false;
    }

    static bool _lockKeyPatched;

    /// <summary>
    /// The game's own lock key (the "고정" input, Tab or the wheel click by default) is handled by PlayerInputController.processLockTarget. The hook is put in once, the first time the
    /// option is on, and does nothing while the option or the plugin is off.
    /// </summary>
    static void PatchLockKey()
    {
        if (_lockKeyPatched) return;
        _lockKeyPatched = true;
        try
        {
            var harmony = new Harmony("staroverlay.targetlockkey");
            harmony.Patch(AccessTools.Method(typeof(PlayerInputController), "processLockTarget"), prefix: new HarmonyMethod(typeof(TargetAssistBridge), nameof(BeforeLockKey)), postfix: new HarmonyMethod(typeof(TargetAssistBridge), nameof(AfterLockKey)));
#if DEV_TOOLS
            harmony.Patch(AccessTools.Method(typeof(PlayerInputController), "processCancelLockTarget"), postfix: new HarmonyMethod(typeof(TargetAssistBridge), nameof(AfterCancelKey)));
#endif
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("targeting: lock key hook failed: " + e.Message);
        }
    }

#if DEV_TOOLS
    static void AfterCancelKey(InputActionEventArgs __0) => StickerCache.Diag($"target: game cancel-lock input (action {(__0 == null ? 0 : __0.ActionId)})\n");
#endif

    /// <summary>
    /// After the game handled its lock key: when it has locked a target (there is one now), the enemy nearest to the aim point (one that is alive) is locked instead, at once, whatever
    /// the hold time (the player asked for it). When there is no target the game let go (a second press unlocks), which is left alone. The next automatic change waits for the hold time.
    /// </summary>
    static void AfterLockKey(InputActionEventArgs __0)
    {
        if (!_active || !_manualAim) return;
        try
        {
            var player = Manager()?.PlayerEnt;
            var comp = player?.TargetComp;
            if (comp == null) return;
            var target = ZBattleUtils.GetTarget(player);
            if (target == null) return; // the game let go
            _lastAttack = Time.realtimeSinceStartup;
            var enemies = Gather(out _, out _);
            var best = Alive(enemies); // a corpse is not locked
#if DEV_TOOLS
            StickerCache.Diag($"target: game lock input (action {(__0 == null ? 0 : __0.ActionId)}): the game locked {target.Uuid}, nearest to the aim point {(best == null ? "none" : best.Uuid.ToString())}\n");
#endif
            if (best == null || best.Uuid == target.Uuid) return;
            Retarget(comp, best.Uuid);
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("targeting: lock key: " + e.Message);
        }
    }

    static float _nextAim;

    /// <summary>Four times a second: the red cross of the aim point is drawn (or taken away) and put at the aim point of the screen's size and the chosen height.</summary>
    static void UpdateAim()
    {
        if (Time.realtimeSinceStartup < _nextAim) return;
        _nextAim = Time.realtimeSinceStartup + 0.25f;
        var point = new Vector2(Screen.width / 2f, Screen.height / 2f + Screen.height * _aimLift);
        if (_showAim) AimMarker.Show(point);
        else AimMarker.HideCross();
        if (_areaSelect && _showCircles) AimMarker.ShowRings(point, ScreenPx(_acquirePx), ScreenPx(_releasePx));
        else AimMarker.HideRings();
    }

    static int _attackSlot;
#if DEV_TOOLS
    static bool _attackShown;
#endif

    /// <summary>
    /// Every frame while the centre correction is on: whether the player attacks right now, from the game's skill input (one read of three values): an attack button is held
    /// (<c>IsPress</c>), a skill of another slot was just used (<c>LastUsedSlotId</c> changed), or the game renews the end time of its addition weight of the current target
    /// (<c>additionalWeightEndTime_</c>, which it stops doing while the target is locked, so it alone cannot be relied on). The time of the last such moment is kept.
    /// </summary>
    static void TrackAttack()
    {
        var player = Manager()?.PlayerEnt;
        if (player == null) return;
        var comp = player.TargetComp;
        var input = player.SkillInputComp?.SkillInputMgr;
        var by = "";
        if (input != null)
        {
            if (input.IsPress) by = "press";
            var slot = input.LastUsedSlotId;
            if (slot != _attackSlot)
            {
                _attackSlot = slot;
                if (by.Length == 0) by = "slot";
            }
        }

        if (comp != null)
        {
            var add = comp.additionalWeightEndTime_;
            if (add != _attackAdd && add != 0 && by.Length == 0) by = "weight";
            _attackAdd = add;
        }

        if (by.Length > 0) _lastAttack = Time.realtimeSinceStartup;
#if DEV_TOOLS
        var attacking = Time.realtimeSinceStartup - _lastAttack < _holdTime;
        if (attacking != _attackShown)
        {
            _attackShown = attacking;
            StickerCache.Diag($"target: attack {(attacking ? "STARTED via " + by : "hold time over")} (hold {_holdTime:0.0} s)\n");
        }
#endif
    }

    /// <summary>
    /// Every frame while the switch on a kill is on: only the game's current target is looked at (one entity, no list). The frame it is gone (dead, or the game cleared it) the
    /// full look is made at once, so the next enemy is taken in that frame and not at the next periodic look; the periodic look still tries again when there was nobody to take.
    /// </summary>
    static void WatchKill()
    {
        var player = Manager()?.PlayerEnt;
        if (player == null) return;
        var current = ZBattleUtils.GetTarget(player);
        if (current != null && current.EntityState == EEntityState.ERunning)
        {
            // The game does not leave the target empty when it dies: in the same update it picks a target of its own (not locked), so the target is never empty and the loss is not
            // seen below. A target that changed without this plugin (it keeps _prevTarget up to date) while the one before it is dead is such a pick: the enemy nearest to the aim point
            // inside the release area is taken and locked in its place.
            if (_prevTarget != 0 && current.Uuid != _prevTarget && IsDead(_prevTarget) && TakeAfterKill(current)) return;
            _prevTarget = current.Uuid;
            _killFired = false;
            return;
        }

        if (_prevTarget == 0 || _killFired) return;
        _killFired = true;
        _nextAuto = Time.realtimeSinceStartup + AutoEvery; // the periodic look does not repeat it right away
        Check();
    }

    /// <summary>The game picked a target of its own right after the target died: the enemy nearest to the aim point inside the release area (alive) is locked instead (also when it is the one the game picked, which is not locked).</summary>
    static bool TakeAfterKill(ZEntity picked)
    {
        var enemies = Gather(out _, out var comp);
        if (comp == null) return false;
        var next = Alive(enemies, ScreenPx(_releasePx));
        if (next == null) return false;
        StickerCache.Diag($"target: the game picked {picked.Uuid} on its own after the kill of {_prevTarget}: {next.Uuid} is locked\n"); // development build only
        Retarget(comp, next.Uuid);
        return true;
    }

#if DEV_TOOLS
    static string _lastSameNames = "";

    /// <summary>Development build: when two listed enemies have the same name, their ids, the list of the game that holds each one and their distances are logged (once per change).</summary>
    static void LogSameNames(List<Enemy> shown, Dictionary<long, (string Name, int Level, long Hp, long MaxHp, long Break, long MaxBreak)> details)
    {
        var manager = Manager();
        var text = new StringBuilder();
        foreach (var group in shown.Where(e => details.ContainsKey(e.Uuid)).GroupBy(e => details[e.Uuid].Name).Where(g => g.Count() > 1))
        {
            text.Append(group.Key).Append(':');
            foreach (var e in group)
                text.Append(' ').Append(e.Uuid).Append(manager != null && manager.BossDict != null && manager.BossDict.ContainsKey(e.Uuid) ? "(boss list" : "(monster list").Append(manager != null && manager.MonsterDict != null && manager.MonsterDict.ContainsKey(e.Uuid) && manager.BossDict != null && manager.BossDict.ContainsKey(e.Uuid) ? " and monster list" : "").Append(", hp ").Append(details[e.Uuid].Hp).Append('/').Append(details[e.Uuid].MaxHp).Append(", ").Append(e.Meters.ToString("0.0")).Append(" m)");
            text.Append(" | ");
        }

        var now = text.ToString();
        if (now.Length == 0 || now == _lastSameNames) return;
        _lastSameNames = now;
        StickerCache.Diag("target: the same name is listed twice: " + now + ""+"\n");
    }
#endif

    /// <summary>Tells the service which enemies there are (only when the list changed).</summary>
    static void Report()
    {
        var enemies = Gather(out var player, out _, ListReach); // the list always shows the enemies up to the largest release distance, whatever the settings are
        var text = "";
        if (enemies.Count > 0)
        {
            var next = Nearest(enemies);
            var current = player == null ? null : ZBattleUtils.GetTarget(player);
            var shown = new List<Enemy>(enemies.FindAll(e => e.OnScreen || _showOffscreen));
            // bosses first, then elites, then the others; in each kind the enemies on the screen by the distance from the aim point, then those off the screen by the distance to the player
            shown.Sort((a, b) => a.Kind != b.Kind ? b.Kind.CompareTo(a.Kind) : a.OnScreen != b.OnScreen ? (a.OnScreen ? -1 : 1) : a.OnScreen ? a.Center.CompareTo(b.Center) : a.Meters.CompareTo(b.Meters));
            if (shown.Count > MaxReported) shown.RemoveRange(MaxReported, shown.Count - MaxReported);
            var details = Details(shown);
#if DEV_TOOLS
            LogSameNames(shown, details);
#endif
            var sb = new StringBuilder();
            foreach (var enemy in shown)
            {
                if (!details.TryGetValue(enemy.Uuid, out var info)) info = ("몬스터", 0, 0L, 0L, 0L, 0L);
#if DEV_TOOLS
                LogFlags(enemy, info.Name, info.Hp, info.MaxHp);
#endif
                if (info.MaxHp > 0 && info.Hp == 0)
                {
                    MarkDead(enemy.Uuid); // a corpse: not listed, and left out of the choices for a moment
                    continue;
                }

                var flags = (enemy.OnScreen ? "o" : "") + (current != null && current.Uuid == enemy.Uuid ? "c" : "") + (enemy == next ? "n" : "");
                sb.Append(enemy.Uuid.ToString(CultureInfo.InvariantCulture)).Append('|').Append(info.Name).Append('|').Append(info.Level).Append('|').Append(info.Hp).Append('|').Append(info.MaxHp)
                    .Append('|').Append((int)Math.Round(enemy.Meters * 10)).Append('|').Append(enemy.OnScreen ? (int)enemy.Center : 0).Append('|').Append(flags).Append('|').Append(info.Break).Append('|').Append(info.MaxBreak).Append('|').Append(enemy.Kind).Append('\n');
            }

            text = sb.ToString();
        }

        if (text == _lastSent) return;
        _lastSent = text;
        _link?.Send(new Envelope { T = MessageType.Cmd, Cmd = new CommandDto { Window = "target.assist", Action = CommandAction.TargetList, Value = text } });
    }

    static readonly Dictionary<long, (string Name, int Level)> Identities = new(); // the name and level of an enemy do not change: asked for once

    /// <summary>The game's own name (monster table) and level of the enemies not met before, then the health and toughness of all of them: the names are read once, the numbers (four
    /// attributes of an enemy) each time, with the game's Lua.</summary>
    static Dictionary<long, (string Name, int Level, long Hp, long MaxHp, long Break, long MaxBreak)> Details(List<Enemy> enemies)
    {
        var result = new Dictionary<long, (string, int, long, long, long, long)>();
        try
        {
            var unknown = new StringBuilder();
            foreach (var enemy in enemies)
                if (!Identities.ContainsKey(enemy.Uuid)) unknown.Append(enemy.Uuid.ToString(CultureInfo.InvariantCulture)).Append(' ');
            if (unknown.Length > 0)
            {
                if (Identities.Count > 600) Identities.Clear();
                foreach (var line in GameLua.Query(IdentityScript.Replace("@IDS@", unknown.ToString())).Split('\n'))
                {
                    var part = line.Split('|');
                    if (part.Length < 3 || !long.TryParse(part[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uuid)) continue;
                    _ = int.TryParse(part[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var level);
                    Identities[uuid] = (part[1], level);
                }
            }

            var ids = new StringBuilder();
            foreach (var enemy in enemies) ids.Append(enemy.Uuid.ToString(CultureInfo.InvariantCulture)).Append(' ');
            foreach (var line in GameLua.Query(StatScript.Replace("@IDS@", ids.ToString())).Split('\n'))
            {
                var part = line.Split('|');
                if (part.Length < 5 || !long.TryParse(part[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uuid)) continue;
                _ = long.TryParse(part[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hp);
                _ = long.TryParse(part[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxHp);
                _ = long.TryParse(part[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var brk);
                _ = long.TryParse(part[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxBrk);
                var known = Identities.TryGetValue(uuid, out var identity);
                result[uuid] = (known ? identity.Name : "몬스터", known ? identity.Level : 0, hp, maxHp, brk, maxBrk);
            }
        }
        catch (Exception)
        {
            return result; // the game's Lua is not ready: the lines carry no names this time
        }

        return result;
    }

    // The attributes are read through one function that is made once (a pcall of it per attribute, no new function per attribute); the toughness is AttrStunned of AttrMaxStunned (it fell
    // from 40000 while a dummy was hit, measured with the development build)
    const string IdentityScript = @"
local Z = _G.Z
local mgr = Z.EntityMgr
local nl = string.char(10)
local out = {}
local ok, tbl = pcall(function() return Z.TableMgr.GetTable('MonsterTableMgr') end)
local A_ID, A_LEVEL = Z.PbAttrEnum('AttrId'), Z.PbAttrEnum('AttrMonsterLevel')
local function read(e, id) return math.floor(e:GetLuaAttr(id).Value) end
local function get(m, id) return m:GetEntity(id) end
for uuid in string.gmatch('@IDS@', '%d+') do
  local okE, e = pcall(get, mgr, tonumber(uuid))
  if okE and e ~= nil then
    local okI, id = pcall(read, e, A_ID)
    if not okI then id = 0 end
    local okL, level = pcall(read, e, A_LEVEL)
    if not okL then level = 0 end
    local name = ''
    if ok and tbl and id ~= 0 then
      local okR, row = pcall(tbl.GetRow, id, true)
      if okR and row and row.Name then name = tostring(row.Name) end
    end
    if name == '' then name = '몬스터 ' .. id end
    name = name:gsub('|', ' '):gsub(nl, ' ')
    out[#out + 1] = uuid .. '|' .. name .. '|' .. level
  end
end
return table.concat(out, nl)
";

    // One line per enemy: uuid|health|maxHealth|toughness|maxToughness (a number the game does not give is 0)
    const string StatScript = @"
local Z = _G.Z
local mgr = Z.EntityMgr
local nl = string.char(10)
local out = {}
local A_HP, A_MAXHP, A_ST, A_MAXST = Z.PbAttrEnum('AttrHp'), Z.PbAttrEnum('AttrMaxHp'), Z.PbAttrEnum('AttrStunned'), Z.PbAttrEnum('AttrMaxStunned')
local function read(e, id) return math.floor(e:GetLuaAttr(id).Value) end
local function get(m, id) return m:GetEntity(id) end
local function val(e, id) local ok, v = pcall(read, e, id) if ok then return v end return 0 end
for uuid in string.gmatch('@IDS@', '%d+') do
  local okE, e = pcall(get, mgr, tonumber(uuid))
  if okE and e ~= nil then
    out[#out + 1] = uuid .. '|' .. val(e, A_HP) .. '|' .. val(e, A_MAXHP) .. '|' .. val(e, A_ST) .. '|' .. val(e, A_MAXST)
  end
end
return table.concat(out, nl)
";
}
