#if DEV_TOOLS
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

/// <summary>Development build only: the diagnostics of the targeting (probes, costs, logs); the declarations of the partial methods are in TargetAssistBridge.cs.</summary>
static partial class TargetAssistBridge
{
    static float _verifyAt;
    static long _verifyUuid;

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
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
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
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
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
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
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

    /// <summary>Every frame (also while the plugin is off): the probes (innerSelectTarget and the others, called for every entity) are taken out in the frame the packet viewer or the plugin goes off; ProbeTick puts them in again.</summary>
    static partial void ProbeWatch()
    {
        if (!_callsPatched || (_active && StickerCache.DevLogActive)) return;
        _callsPatched = false;
        UnpatchHooks("staroverlay.targetprobecalls");
    }

    static partial void ProbeTick()
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written (ProbeWatch takes the probes out)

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
        if (!StickerCache.DevLogActive)
        {
            action(); // the packet viewer is off: no measuring
            return;
        }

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

    static partial void LogCost()
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        if (Time.realtimeSinceStartup < _nextCostLog) return;
        _nextCostLog = Time.realtimeSinceStartup + 5f;
        var text = Line("centre-fix", CostFix) + Line("ranges", CostRanges) + Line("report", CostReport);
        if (text.Length == 0) return;
        StickerCache.Diag($"target: cost over 5 s - {text}enemies in the area avg {(_scanCalls == 0 ? 0 : _scanSum / _scanCalls)}, in reach avg {(_scanCalls == 0 ? 0 : _rangeSum / _scanCalls)}" + (char)10);
        foreach (var cost in new[] { CostFix, CostRanges, CostReport }) { cost.Calls = 0; cost.Ms = 0; cost.MaxMs = 0; cost.Bytes = 0; }
        _scanSum = _rangeSum = _scanCalls = 0;
    }

    static readonly HashSet<long> Flagged = new();

    /// <summary>
    /// Development log, once per enemy: what the game says about an enemy that is listed (is it in the view, in the player's scene dimension, a body part of another monster, being destroyed, in a cutscene, a summon, has it a model),
    /// to tell the listed enemies that are not really on the map from the real ones.
    /// </summary>
    static partial void LogFlags(Enemy enemy, string name, long hp, long maxHp)
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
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

    static int _blocked;
    static bool _attackShown;

    static string _lastSameNames = "";

    /// <summary>Development build: when two listed enemies have the same name, their ids, the list of the game that holds each one and their distances are logged (once per change).</summary>
    static partial void LogSameNames(List<Enemy> shown, Dictionary<long, (string Name, int Level, long Hp, long MaxHp, long Break, long MaxBreak)> details)
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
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

    static partial void DevScanned()
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        _scanned++;
    }

    static partial void DevScanReset()
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        _scanned = 0;
    }

    static partial void DevScanSum(int count)
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        _scanSum += _scanned;
        _rangeSum += count;
        _scanCalls++;
    }

    static partial void DevNameless(int monsterId, bool nameless)
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        if (nameless) StickerCache.Diag($"target: monster {monsterId} has no name in the monster table: left out of the enemies{(char)10}");
    }

    static partial void DevVerify()
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        if (_verifyAt > 0f && Time.realtimeSinceStartup >= _verifyAt)
        {
            _verifyAt = 0f;
            var held = Manager()?.PlayerEnt;
            var target = held == null ? null : ZBattleUtils.GetTarget(held);
            StickerCache.Diag($"target: 1.5s after the correction the game targets {(target == null ? "none" : target.Uuid.ToString())} (picked {_verifyUuid}) => {(target != null && target.Uuid == _verifyUuid ? "HELD" : "LOST")}\n");
        }
    }

    static partial void DevRetarget(TargetComp comp, long uuid, bool locked)
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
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
        _verifyUuid = uuid;
        _probePluginMove = true;
        _verifyAt = Time.realtimeSinceStartup + 1.5f;
    }

    static partial void DevBlocked()
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        if (++_blocked % 25 == 1) StickerCache.Diag($"target: the game's own choice was skipped ({_blocked} so far)\n"); // development build only
    }

    static partial void DevPatchCancelKey(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(PlayerInputController), "processCancelLockTarget"), postfix: new HarmonyMethod(typeof(TargetAssistBridge), nameof(AfterCancelKey)));
    }

    static void AfterCancelKey(InputActionEventArgs __0)
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        StickerCache.Diag($"target: game cancel-lock input (action {(__0 == null ? 0 : __0.ActionId)})\n");
    }

    static partial void DevLockInput(InputActionEventArgs __0, ZEntity target, Enemy best)
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        StickerCache.Diag($"target: game lock input (action {(__0 == null ? 0 : __0.ActionId)}): the game locked {target.Uuid}, nearest to the aim point {(best == null ? "none" : best.Uuid.ToString())}\n");
    }

    static partial void DevAttack(string by)
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        var attacking = Time.realtimeSinceStartup - _lastAttack < _holdTime;
        if (attacking != _attackShown)
        {
            _attackShown = attacking;
            StickerCache.Diag($"target: attack {(attacking ? "STARTED via " + by : "hold time over")} (hold {_holdTime:0.0} s)\n");
        }
    }

    static partial void DevUnseen(long current, Enemy pick)
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        StickerCache.Diag($"target: centre correction of an unseen target {current} -> {(pick == null ? "none (no enemy on the screen inside the detect distance)" : pick.Uuid + $" ({pick.Meters:0.0} m, {pick.Center:0} px)")}\n");
    }

    static string _keptShown = "";

    /// <summary>The centre correction's decision while resting, once each time the pair (target, nearest) or the outcome changes: why it did not switch.</summary>
    static partial void DevKept(Enemy now, Enemy best, int inDetect, int inRelease)
    {
        if (StickerCache.DevLogActive == false) return; // the packet viewer is off: nothing is read or written
        string why;
        if (best == null) why = $"no enemy on the screen inside the detect distance ({inDetect} inside it, {inRelease} inside the release distance)";
        else if (best.Uuid == now.Uuid) why = "the target is the nearest";
        else if (now.OnScreen && now.Center <= best.Center + _switchMargin) why = $"inside the margin";
        else why = "switch";
        var key = now.Uuid + "/" + (best?.Uuid ?? 0) + "/" + why;
        if (key == _keptShown) return;
        _keptShown = key;
        StickerCache.Diag($"target: centre look - target {now.Uuid} ({now.Meters:0.0} m, {(now.OnScreen ? now.Center.ToString("0") + " px" : "off the screen")}), nearest {(best == null ? "none" : best.Uuid + $" ({best.Meters:0.0} m, {best.Center:0} px)")}, margin {_switchMargin:0} px: {why}\n");
    }
}
#endif
