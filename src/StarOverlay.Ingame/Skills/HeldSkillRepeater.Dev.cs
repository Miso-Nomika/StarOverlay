#if DEV_TOOLS
using System;
using System.Collections.Generic;
using HarmonyLib;
using Panda.ZGame;
using Panda.ZInput;
using StarOverlay.Ingame.Protocol;
using UnityEngine;
using static StarOverlay.Ingame.Skills.SkillGame;

namespace StarOverlay.Ingame.Skills;

static partial class HeldSkillRepeater
{
    static float _earlyFirstAt;
    static int _earlyCalls;
    static long _earlyTicks;
    static float _earlyLogAt;
    static string _lastReadyLog = "";
    static float _playWindowUntil;               // the game's play steps are logged until then (after a skill of "전투 개선"'s lists was fired, or a watched skill started)
    static System.Reflection.MethodInfo _inSkyMethod;

    sealed partial class KeyWatch
    {
        public string BindingText = ""; // the key setting as text, for the development log only
    }

    static string InputState(ZInputManager input, bool anyKey)
    {
        var state = $"focused {Application.isFocused}, any key {anyKey}";
        try
        {
            state += $", the game's input enabled {input.Enabled}";
            var controller = _gameController;
            if (controller != null) state += $", ignores keyboard {controller.IgnoreKeyboard}, window focus {controller.isFocusUI_}";
        }
        catch (Exception e)
        {
            state += ", unreadable: " + e.Message;
        }

        return state;
    }

    /// <summary>The development logs are off (the service turns them on only while the packet viewer plugin is on): every log hook returns at once, before it reads the game.</summary>
    internal static bool DevOff => !StarOverlay.Ingame.Ui.StickerCache.DevLogActive;

    // ---- the test of a slow game (development build, only while the packet viewer is on): Ctrl+Shift+F10 goes from the game's own frame rate to 10 fps, to 10 fps with frames of up to 300 ms
    // in between (a random pause of 0-200 ms in some frames), and back. Switching the packet viewer off gives the game its own frame rate back at once.
    static int _frameMode;       // 0: the game's own, 1: 10 fps, 2: 10 fps with uneven frames
    static int _savedFps, _savedVsync;
    static readonly System.Random FrameJitter = new();

    static partial void DevFrameTest()
    {
        if (_playLogPatched ? DevOff || !_playLogNeeded : !DevOff && _playLogNeeded) SyncPlayLog(_playLogNeeded); // the packet viewer was switched on or off
        if (DevOff)
        {
            if (_frameMode != 0) SetFrameMode(0);
            return;
        }

        if (_frameMode == 2 && FrameJitter.Next(3) == 0) System.Threading.Thread.Sleep(FrameJitter.Next(0, 200)); // an uneven frame now and then
        if (!Input.GetKeyDown(KeyCode.F10)) return;
        if (!(Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) || !(Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))) return;
        SetFrameMode((_frameMode + 1) % 3);
    }

    static void SetFrameMode(int mode)
    {
        try
        {
            if (_frameMode == 0 && mode != 0)
            {
                _savedFps = Application.targetFrameRate;
                _savedVsync = QualitySettings.vSyncCount;
            }

            if (mode == 0)
            {
                QualitySettings.vSyncCount = _savedVsync;
                Application.targetFrameRate = _savedFps;
            }
            else
            {
                QualitySettings.vSyncCount = 0; // a frame rate is kept only without vsync
                Application.targetFrameRate = 10;
            }

            _frameMode = mode;
            var text = mode switch { 0 => $"the game's own frame rate again ({_savedFps}, vsync {_savedVsync})", 1 => "10 fps", _ => "10 fps with uneven frames (up to about 300 ms)" };
            Plugin.L.LogInfo("frame test: " + text);
            StarOverlay.Ingame.Ui.StickerCache.Diag($"frame test: {text}{(char)10}");
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("frame test failed: " + e.Message);
        }
    }

    static bool _playLogPatched;

    static bool _playLogNeeded;

    /// <summary>
    /// Development build: the read-only hooks of the play log (skill use, stages, the stage conditions, hits; many of them called for every entity) are in only while the packet viewer is on and
    /// "연속 입력" or "전투 개선" is on, and are taken out when either goes off (looked at every frame by DevFrameTest, a comparison of two flags).
    /// </summary>
    static partial void SyncPlayLog(bool needed)
    {
        _playLogNeeded = needed;
        var on = needed && !DevOff;
        if (on == _playLogPatched) return;
        if (!on)
        {
            _playLogPatched = false;
            Unpatch("staroverlay.skillrepeat.playlog");
            return;
        }

        PatchPlayLog();
    }

    static void PatchPlayLog()
    {
        if (_playLogPatched) return;
        _playLogPatched = true;
        try
        {
            var harmony = new Harmony("staroverlay.skillrepeat.playlog");
            var installed = "";
            foreach (var (type, name, handler) in new[]
            {
                (typeof(PlayerSkillInputComp), "OnUseSkillSuccess", nameof(LogUseSuccess)),
                (typeof(CharCtrlCompBase), "UseSkill", nameof(LogCtrlUseSkill)),
                (typeof(ZSkillShow), "PlaySkillStage", nameof(LogShowStage)),
                (typeof(ZEntityHelper), "PlaySkillStage", nameof(LogPlayStage)),
                (typeof(ZEntityHelper), "SkillPlayBeHit", nameof(LogSkillHit)),
                (typeof(ZEntityHelper), "BulletPlayBeHit", nameof(LogBulletHit)),
                (typeof(ZEntityHelper), "PlayBullet", nameof(LogPlayBullet)),
            })
            {
                try
                {
                    var method = AccessTools.Method(type, name);
                    if (method == null)
                    {
                        installed += $" {type.Name}.{name}=missing";
                        continue;
                    }

                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(HeldSkillRepeater), handler));
                    installed += $" {type.Name}.{name}=in";
                }
                catch (Exception e)
                {
                    installed += $" {type.Name}.{name}=failed({e.Message})";
                }
            }

            try
            {
                // the game's answer to a fire (a press, our repeat, a condition skill): after the prefixes of "연속 입력" and "전투 개선"
                var fire = AccessTools.Method(typeof(ZSkillInputMgr), "FirePlaySkillEvent");
                if (fire != null) harmony.Patch(fire, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(AfterFire)));
                installed += fire == null ? " FirePlaySkillEvent=missing" : " FirePlaySkillEvent=in";
            }
            catch (Exception e)
            {
                installed += $" FirePlaySkillEvent=failed({e.Message})";
            }

            foreach (var (name, handler) in new[] { ("conditionIsInAir", nameof(LogStageInAir)), ("conditionIsInGround", nameof(LogStageInGround)) })
            {
                try
                {
                    var helper = AccessTools.TypeByName("StageConditionHelper");
                    var condition = helper == null ? null : AccessTools.Method(helper, name);
                    if (condition == null)
                    {
                        installed += $" {name}=missing";
                        continue;
                    }

                    harmony.Patch(condition, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), handler) { priority = Priority.Last }); // the final answer: after CombatForms' change of "on the ground" (Priority.First)
                    installed += $" {name}=in";
                }
                catch (Exception e)
                {
                    installed += $" {name}=failed({e.Message})";
                }
            }

            // 찰나 진단: the stage steps (enter/exit, the conditions and steps of the stage triggers, the stage messages to the server, a forced change from the server)
            foreach (var (typeName, name, handler, after) in new[]
            {
                ("Panda.ZGame.CtrlSkillComp", "onStageEnter", nameof(LogStageEnter), false),
                ("Panda.ZGame.CtrlSkillComp", "OnStageExit", nameof(LogStageExit), false),
                ("Panda.ZGame.CtrlSkillComp", "onSkillStop", nameof(LogSkillStop), false),
                ("Panda.ZGame.CtrlSkillComp", "SwitchToNextStage", nameof(LogSwitchStage), false),
                ("Panda.ZGame.CtrlSkillComp", "onSyncSkillStageTrigger", nameof(LogSyncTrigger), false),
                ("Panda.ZGame.CtrlSkillComp", "syncSkillStageEnd", nameof(LogSyncStageEnd), false),
                ("Panda.ZGame.CtrlSkillComp", "forceSyncBtnState", nameof(LogBtnState), false),
                ("Panda.ZGame.LogicRuntimeBlock", "ForceSwitchStage", nameof(LogForceSwitch), false),
                ("Panda.ZGame.LogicRuntimeBlock", "Run", nameof(LogBlockRun), false),
                ("Panda.ZGame.PlayerCtrlSkill", "ForceChangeSkill", nameof(LogForceChange), false),
                ("Panda.ZGame.PlayerCtrlComp", "ForceChangeSkill", nameof(LogForceChange), false),
                ("Panda.ZGame.BattleLogicHelper", "GetConditionRes", nameof(LogCondition), true),
                ("Panda.ZGame.BattleLogicHelper", "DoBehave", nameof(LogBehave), false),
                ("Panda.ZGame.BattleLogicHelper", "GetTiming", nameof(LogTiming), false),
                ("Panda.ZGame.BattleLogicHelper", "FireEventTrigger", nameof(LogFireTrigger), false),
                ("StageBehaveFuncHelper", "behaveSetNextStageIdx", nameof(LogSetNextStage), true),
                ("StageBehaveFuncHelper", "behaveStageEnd", nameof(LogBehaveStageEnd), true),
                ("StageBehaveFuncHelper", "behaveEnterFixedStage", nameof(LogFixedStage), true),
                // the gates between a press the game took (FirePlaySkillEvent) and the real start (UseSkill): logged only around a fire of 공중 반격 / 찰나
                ("Panda.ZGame.PlayerCtrlComp", "onInputSkill", nameof(LogGateInput), false),
                ("Panda.ZGame.PlayerCtrlComp", "onInputSkillForceUsed", nameof(LogGateInputForced), false),
                ("Panda.ZGame.PlayerCtrlComp", "CheckSkySkill", nameof(LogGateSkyComp), true),
                ("Panda.ZGame.PlayerCtrlSkill", "CheckSkySkill", nameof(LogGateSkySkill), true),
                ("Panda.ZGame.CharCtrlCompBase", "CanSwitchToSkillState", nameof(LogGateCanSwitch), true),
                ("Panda.ZGame.PlayerCtrlSkill", "CanSwitchToNewSkill", nameof(LogGateNewSkill), true),
                ("Panda.ZGame.CtrlCompBase", "CanEnterState", nameof(LogGateCanEnter), true),
                ("Panda.ZGame.CtrlCompBase", "TrySwitchState", nameof(LogGateTrySwitch), false),
                ("Panda.ZGame.PlayerCtrlComp", "OnStateChanged", nameof(LogGateStateChanged), false),
                ("Panda.ZGame.ZSkillInputMgr", "checkCantInput", nameof(LogGateCantInput), true),
                ("Panda.ZGame.ZSkillInputMgr", "checkSkillCanUsed", nameof(LogGateCanUsed), true),
                // when a buff reaches the player: the server's (BuffComp.OnAddBuff) and a buff the client adds by itself (ClientBuffComp.AddBuff), against the stage clock
                ("Panda.ZGame.BuffComp", "OnAddBuff", nameof(LogServerBuff), false),
                ("Panda.ZGame.ClientBuffComp", "AddBuff", nameof(LogClientBuff), false),
            })
            {
                try
                {
                    var type = AccessTools.TypeByName(typeName);
                    var method = type == null ? null : AccessTools.Method(type, name);
                    if (method == null)
                    {
                        installed += $" {typeName}.{name}=missing";
                        continue;
                    }

                    var patch = new HarmonyMethod(typeof(HeldSkillRepeater), handler);
                    if (after) harmony.Patch(method, postfix: patch);
                    else harmony.Patch(method, prefix: patch);
                    installed += $" {type.Name}.{name}=in";
                }
                catch (Exception e)
                {
                    installed += $" {typeName}.{name}=failed({e.Message})";
                }
            }

            PlayLog($"play: hooks:{installed}");
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("skill repeat: play log hooks failed: " + e.Message);
        }
    }

    /// <summary>Development log of what the game does after a skill was sent (read only): the game tells the skill use succeeded, and the skill stage of the player starts.</summary>
    internal static string PlayState()
    {
        try
        {
            var mgr = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp?.SkillInputMgr;
            _inSkyMethod ??= AccessTools.Method(typeof(ZSkillInputMgr), "playerIsInSky");
            var inSky = mgr != null && _inSkyMethod != null && (bool)_inSkyMethod.Invoke(mgr, null);
            return $"t {Time.realtimeSinceStartup:0.000}, game says in the air {inSky}";
        }
        catch (Exception)
        {
            return $"t {Time.realtimeSinceStartup:0.000}";
        }
    }

    static int _conditionLogs;

    /// <summary>The stage conditions "is the entity in the air / on the ground" (the steps that may pick the sky or the ground stages of a skill): what they answered, read only. The player's own only.</summary>
    static void LogStageCondition(string name, ZEntity entity, bool result)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!InPlayWindow() || _conditionLogs > 60) return;
        try
        {
            if (!IsPlayer(entity)) return;
            _conditionLogs++;
            PlayLog($"play: stage condition {name} answered {result} for the player; {PlayState()}");
        }
        catch (Exception)
        {
        }
    }

    static void LogStageInAir(ZEntity __0, bool __result) => LogStageCondition("in the air", __0, __result);

    static void LogStageInGround(ZEntity __0, bool __result) => LogStageCondition("on the ground", __0, __result);

    static bool InPlayWindow() => Time.realtimeSinceStartup <= _playWindowUntil;

    /// <summary>The play log is open for the next <paramref name="seconds"/> (CombatForms: a skill of its lists was fired).</summary>
    internal static void OpenPlayWindow(float seconds)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        _playWindowUntil = Time.realtimeSinceStartup + seconds;
        _conditionLogs = 0;
    }

    static void LogUseSuccess(int __0)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow()) PlayLog($"play: the game says the skill use succeeded: {__0}; {PlayState()}");
    }

    // the skills whose plays are always logged, and their stage groups: 찰나 (which stage makes a tornado), 공중 반격 (why its follow-up does not come out at low 용기)
    static readonly HashSet<int> WatchSkills = new() { 1424, 1419 };
    static readonly HashSet<int> WatchStages = new() { 142401, 141901 };
    const int FightResCondition = 106;   // Zproto.EConditionType.Condition_FightRes
    static readonly string[] CompareNames = { "ENone", "EEqual", "EUnequal", "EGreater", "EGreaterAndEqual", "ELess", "ELessAndEqual" }; // Zproto.ECompareType

    static string CompareName(object compare)
    {
        try
        {
            var n = Convert.ToInt32(compare);
            return n >= 0 && n < CompareNames.Length ? CompareNames[n] : n.ToString();
        }
        catch (Exception)
        {
            return Value(compare, 0);
        }
    }

    static int IntOf(object value)
    {
        try
        {
            return value == null ? 0 : Convert.ToInt32(value);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    static object FirstItem(object list)
    {
        try
        {
            var count = list?.GetType().GetProperty("Count") ?? list?.GetType().GetProperty("Length");
            var item = list?.GetType().GetProperty("Item", new[] { typeof(int) });
            return count != null && item != null && IntOf(count.GetValue(list)) > 0 ? item.GetValue(list, new object[] { 0 }) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The player's fight resource now (ZBattleUtils.GetFightResource), and what the player's BattleResComp says for the same key when it can be found: "now X (res comp Y)".</summary>
    static string FightResource(int id)
    {
        var text = "";
        try
        {
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (player == null) return "no player";
            text = "now " + ZBattleUtils.GetFightResource(player, id);
            foreach (var prop in player.GetType().GetProperties())
            {
                if (prop.PropertyType.Name != "BattleResComp" || prop.GetIndexParameters().Length != 0) continue;
                var comp = prop.GetValue(player);
                var byKey = comp?.GetType().GetMethod("GetBattleResByKey");
                if (byKey != null) text += $" (BattleResComp.{prop.Name} {byKey.Invoke(comp, new object[] { id })})";
                break;
            }
        }
        catch (Exception e)
        {
            text += " (unreadable: " + e.Message + ")";
        }

        return text;
    }

    /// <summary>The index of the block's stage (LogicStage.StageIdx).</summary>
    static string StageIdx(object block) => Value(Prop(Prop(block, "stage_"), "StageIdx"), 0);
    static int _hitLogs;

    /// <summary>찰나 starts or plays a stage: the play log is open for 1.5 s from now (also without an air list).</summary>
    static void OpenFlashWindow()
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        var until = Time.realtimeSinceStartup + 3f; // long enough for the longest stage of an ultimate or an imagine
        if (!InPlayWindow()) _stageTablesShown.Clear();
        // the line limits count from each use or stage, not from the window: skills chained without a pause keep one window open, and a limit per window cut the log off
        _hitLogs = 0;

        if (until > _playWindowUntil) _playWindowUntil = until;
    }

    /// <summary>One line of the play log: into %LOCALAPPDATA%\StarOverlay\tornado-diag.txt only (the file the service writes the hits of 찰나 and the tornadoes to, so both are in one file by the clock).</summary>
    internal static void PlayLog(string text)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        TornadoLine(text);
    }

    static int _tornadoLogs;
    static string _tornadoLast = "";
    static int _tornadoRepeats;
    static string _tornadoPath;

    /// <summary>
    /// A line of tornado-diag.txt ("HH:mm:ss.fff [game] text"), at most 3000 per run of the game (with the 3000 of the service: the file stays small). The same line again (a condition asked at every frame) is counted and written once as "(the line above N more times)".
    /// The service appends to the same file, so it is opened shared and a busy file is tried again.
    /// </summary>
    static void TornadoLine(string text)
    {
        if (text == _tornadoLast)
        {
            _tornadoRepeats++;
            return;
        }

        if (_tornadoRepeats > 0) AppendTornado($"(the line above {_tornadoRepeats} more times)");
        _tornadoRepeats = 0;
        _tornadoLast = text;
        AppendTornado(text);
    }

    static void AppendTornado(string text)
    {
        if (!StarOverlay.Ingame.Ui.StickerCache.DevLogActive || _tornadoLogs >= 3000) return; // written only while the packet viewer is on; at most 3000 lines per run of the game
        _tornadoLogs++;
        var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:HH:mm:ss.fff} [game] {text}{Environment.NewLine}");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (_tornadoPath == null)
                {
                    var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
                    System.IO.Directory.CreateDirectory(folder);
                    _tornadoPath = System.IO.Path.Combine(folder, "tornado-diag.txt");
                }

                using (var file = new System.IO.FileStream(_tornadoPath, System.IO.FileMode.Append, System.IO.FileAccess.Write, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                    file.Write(bytes, 0, bytes.Length);
                Perf.Add(Perf.Slot.DiagWrite, started);
                return;
            }
            catch (System.IO.IOException)
            {
            }
            catch (Exception)
            {
                return;
            }
        }
    }

    // ---- 찰나 진단: the stage steps of the player's skill (which stage comes next and why) ----

    static readonly HashSet<string> _stageTablesShown = new();
    static float _stageEnteredAt;
    static readonly Dictionary<Type, System.Reflection.PropertyInfo[]> _props = new();
    static readonly HashSet<string> _skipProps = new() { "Pointer", "ObjectClass", "WasCollected", "isWrapped", "pooledPtr" };

    static object Prop(object o, string name)
    {
        try
        {
            return o?.GetType().GetProperty(name)?.GetValue(o);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The readable properties of a game object as "name=value" (numbers, flags, enums, strings, lists of up to 12, objects of the game down to <paramref name="depth"/> levels); delegates are left out.</summary>
    static string Describe(object o, int depth)
    {
        if (o == null) return "null";
        try
        {
            var type = o.GetType();
            if (!_props.TryGetValue(type, out var props))
            {
                props = Array.FindAll(type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly),
                    p => p.CanRead && p.GetIndexParameters().Length == 0 && !_skipProps.Contains(p.Name) && !typeof(Delegate).IsAssignableFrom(p.PropertyType) && !IsDelegateLike(p.PropertyType));
                _props[type] = props;
            }

            var parts = new List<string>();
            foreach (var prop in props)
            {
                string value;
                try
                {
                    value = Value(prop.GetValue(o), depth);
                }
                catch (Exception)
                {
                    value = "?";
                }

                parts.Add(prop.Name + "=" + value);
            }

            return string.Join(" ", parts);
        }
        catch (Exception e)
        {
            return "unreadable: " + e.Message;
        }
    }

    static bool IsDelegateLike(Type type)
    {
        var name = type.FullName ?? type.Name;
        return name.Contains("Action") || name.Contains("Func`") || name.Contains("Delegate") || name.Contains("EventHandler") || name.Contains("ZEvent");
    }

    static string Value(object v, int depth)
    {
        if (v == null) return "null";
        if (v is string s) return s;
        var type = v.GetType();
        if (type.IsPrimitive || type.IsEnum) return v.ToString();
        if (type.FullName == "Il2CppSystem.String") return v.ToString();
        if (depth <= 0) return type.Name;
        var count = type.GetProperty("Count") ?? type.GetProperty("Length");
        var item = type.GetProperty("Item", new[] { typeof(int) });
        if (count != null && item != null)
        {
            var n = Convert.ToInt32(count.GetValue(v));
            var items = new List<string>();
            for (var i = 0; i < n && i < 12; i++) items.Add(Value(item.GetValue(v, new object[] { i }), depth - 1));
            return "[" + string.Join(", ", items) + (n > 12 ? $", … {n}" : "") + "]";
        }

        if ((type.Namespace ?? "").StartsWith("Panda") || type.Namespace == null || type.Namespace.Length == 0) return "{" + Describe(v, depth - 1) + "}";
        return type.Name;
    }

    /// <summary>A short line about a logic block: its stage now, the data of the block (next stage, the trigger and condition group that passed last, uuid, logic data id, run counts).</summary>
    static string BlockText(object block) =>
        block == null ? "block null" : $"block stage {StageIdx(block)} end {Value(Prop(block, "LogicIsEnd"), 0)} listenServer {Value(Prop(block, "IsListenServer"), 0)} data {{{Describe(Prop(block, "BlockData"), 1)}}}";

    /// <summary>The stage table of the block's stage (its triggers, their conditions and steps), once per stage in a window of 찰나: what the game reads to pick the next stage.</summary>
    static void ShowStageTable(object block)
    {
        try
        {
            var data = Prop(block, "BlockData");
            var key = $"{Value(Prop(data, "LogicDataId"), 0)}/{StageIdx(block)}";
            if (!_stageTablesShown.Add(key)) return;
            var stage = Prop(block, "StageData");
            var info = Prop(stage, "CurStageInfo");
            var logic = Prop(Prop(info, "LogicData"), "StageLogicInfo");
            PlayLog($"stage table {key}: stage {Value(Prop(logic, "StageId"), 0)} type {Value(Prop(logic, "StageType"), 0)} duration {Value(Prop(stage, "Duration"), 0)} events {{{Describe(Prop(info, "EventData"), 2)}}}");
            var triggers = Prop(logic, "StageTriggerList");
            var count = IntOf(triggers?.GetType().GetProperty("Count")?.GetValue(triggers));
            var item = triggers?.GetType().GetProperty("Item", new[] { typeof(int) });
            for (var i = 0; i < count && item != null; i++)
                PlayLog($"stage table {key} trigger: {Describe(item.GetValue(triggers, new object[] { i }), 6)}");
        }
        catch (Exception)
        {
        }
    }

    static bool IsFlashBlock(object block) => WatchStages.Contains(IntOf(Prop(Prop(block, "BlockData"), "LogicDataId")));

    static object _playerSkillComp;    // the player's CtrlSkillComp (seen by a hook of its own): its logic block is the player's
    static long _playerStageUuid;      // the uuid of the stage the player started last (ZEntityHelper.PlaySkillStage): the skill show of that uuid is the player's

    /// <summary>A component of the game (ZComponent / StateCtrlBase: CtrlSkillComp, CharCtrlCompBase, PlayerCtrlComp, PlayerCtrlSkill) whose owner (Host) is the player; the player's CtrlSkillComp is kept.</summary>
    static bool OwnedByPlayer(object component)
    {
        if (!IsPlayer(Prop(component, "Host") as ZEntity)) return false;
        if (component is CtrlSkillComp) _playerSkillComp = component;
        return true;
    }

    /// <summary>A logic block has no owner: it is the player's when it is the block of the player's CtrlSkillComp (logicRuntimeBlock_).</summary>
    static bool IsPlayerBlock(object block)
    {
        try
        {
            return block is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase mine && Prop(_playerSkillComp, "logicRuntimeBlock_") is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase theirs && mine.Pointer == theirs.Pointer;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static void LogStageEnter(object __instance, object __0)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!OwnedByPlayer(__instance)) return;
        if (IsFlashBlock(__0)) OpenFlashWindow();
        if (!InPlayWindow()) return;
        _stageEnteredAt = Time.realtimeSinceStartup;
        PlayLog($"stage: enter, {BlockText(__0)}; {PlayState()}");
        ShowStageTable(__0);
    }

    static void LogStageExit(object __instance, object __0)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!InPlayWindow() || !OwnedByPlayer(__instance)) return;
        PlayLog($"stage: exit after {(Time.realtimeSinceStartup - _stageEnteredAt) * 1000f:0} ms, {BlockText(__0)}; {PlayState()}");
    }

    static void LogSkillStop(object __instance, object __0)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: the skill stops, {BlockText(__0)}; {PlayState()}");
    }

    static void LogSwitchStage(object __instance, int __0)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: CtrlSkillComp.SwitchToNextStage({__0}); {PlayState()}");
    }

    static void LogSyncTrigger(object __instance, int __0, int __1)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: CtrlSkillComp.onSyncSkillStageTrigger exitType {__0} uuid {__1}; {PlayState()}");
    }

    static void LogSyncStageEnd(object __instance, int __0)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: CtrlSkillComp.syncSkillStageEnd uuid {__0} (the client tells the stage end); {PlayState()}");
    }

    static void LogBtnState(object __instance, int __0, bool __1, bool __2)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: CtrlSkillComp.forceSyncBtnState uuid {__0} press {__1} fire trigger {__2}; {PlayState()}");
    }

    static void LogForceSwitch(object __instance, int __0)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && IsPlayerBlock(__instance)) PlayLog($"stage: LogicRuntimeBlock.ForceSwitchStage({__0}), {BlockText(__instance)}; {PlayState()}");
    }

    static void LogBlockRun(object __instance, int __0)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && IsPlayerBlock(__instance)) PlayLog($"stage: LogicRuntimeBlock.Run(start stage {__0}), {BlockText(__instance)}; {PlayState()}");
    }

    static void LogForceChange(object __instance, object __0)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: ForceChangeSkill (from the server) {Describe(__0, 0)}; {PlayState()}");
    }

    static void LogCondition(ZEntity __0, object __1, object __2, bool __result)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!InPlayWindow() || !IsPlayer(__0)) return;
        var type = IntOf(Prop(__1, "ConditionType"));
        var compare = CompareName(Prop(__1, "CompareType"));
        var extra = "";
        if (type == FightResCondition)
        {
            var id = IntOf(FirstItem(Prop(__1, "ConditionParams")));
            extra = $" | FightRes: resource {id} {FightResource(id)} {compare} threshold (condition Value) {Value(Prop(__1, "Value"), 0)}";
        }

        PlayLog($"condition: {Describe(__1, 2)} compare {compare} => {__result}{extra}; block {Value(Prop(Prop(__2, "BlockData"), "LogicDataId"), 0)} stage {StageIdx(__2)} trigger passed before {Value(Prop(Prop(__2, "BlockData"), "BeforePassTriggerIdx"), 0)}");
    }

    static void LogBehave(ZEntity __0, object __1, object __2)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!InPlayWindow() || !IsPlayer(__0)) return;
        PlayLog($"behave: {Describe(__1, 2)}; {BlockText(__2)}");
    }

    static void LogTiming(ZEntity __0, object __1, object __2)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!InPlayWindow() || !IsPlayer(__0)) return;
        PlayLog($"timing: {Describe(__1, 2)}; block {Value(Prop(Prop(__2, "BlockData"), "LogicDataId"), 0)} stage {StageIdx(__2)}");
    }

    static void LogFireTrigger(int __0, int __1, ZEntity __2)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!InPlayWindow() || !IsPlayer(__2)) return;
        PlayLog($"trigger fired: stage trigger type {__0} param {__1}");
    }

    static void LogSetNextStage(ZEntity __0, object __1, object __2)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && IsPlayer(__0)) PlayLog($"behave done: set next stage, params {Value(__1, 1)}, {BlockText(__2)}");
    }

    static void LogBehaveStageEnd(ZEntity __0, object __1, object __2)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && IsPlayer(__0)) PlayLog($"behave done: stage end, params {Value(__1, 1)}, {BlockText(__2)}");
    }

    static void LogFixedStage(ZEntity __0, object __1, object __2)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (InPlayWindow() && IsPlayer(__0)) PlayLog($"behave done: enter fixed stage, params {Value(__1, 1)}, {BlockText(__2)}");
    }

    static void LogCtrlUseSkill(object __instance, int __0, SkillControlData __1, bool __2, bool __3, bool __4, bool __5, bool __6)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!OwnedByPlayer(__instance)) return;
        var data = __1 == null ? 0 : RowId(__1);

        if (__0 >= 6 && data > 0 && !WatchSkills.Contains(data))
        {
            // the ultimate (slot 6), the imagines and every later slot: the skill there is watched from now on (its stage group too), to see what in its stages holds the motion
            WatchSkills.Add(data);
            var effect = IntOf(Prop(__1, "SkillEffectId"));
            if (effect > 0) WatchStages.Add(effect);
            WatchStages.Add(data * 100 + 1);
            PlayLog($"watch: slot {__0} skill {data} ({Value(Prop(Prop(__1, "SkillRow"), "Name"), 0)}), stage group {effect} is watched from now on; {PlayState()}");
        }

        if (WatchSkills.Contains(__0) || WatchSkills.Contains(data)) OpenFlashWindow();
        if (InPlayWindow()) PlayLog($"play: the player's control plays skill {__0} (data {data}) isActive {__2} noSlot {__3} switchSkill {__4} forceUsed {__5} isIndicator {__6}; fight resource 14011 {FightResource(14011)}; {PlayState()}");
        if (GateOpen()) GateLog($"started (UseSkill {__0}, data {data}); {PlayerState(__instance)}");
        _gateUntil = 0f;
        _gateLogs = 0; // every start begins a new count of lines
    }

    // ---- the gates of a fire of 공중 반격 / 찰나: what the game checks between taking the press and starting the skill (development build, read only) ----

    static float _gateUntil;   // the gate log is open until then (a fraction of a second after each fire of a watched skill)
    static float _gateLastAt;  // the last fire that opened it: a pause of a second starts a new count of lines
    static int _gateLogs;
    static int _gateSkill;     // the skill of the fire that opened it
    static object _playerCtrl; // the player's PlayerCtrlComp (seen by onInputSkill / OnStateChanged)

    /// <summary>A fire of a watched skill (공중 반격 1419, 찰나 1424) is made: the gate log is open for 0.15 s, with one line of the player's state.</summary>
    static void OpenGate(SkillControlData data, bool ours)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        var id = data == null ? 0 : RowId(data);
        if (!WatchSkills.Contains(id)) return;
        var now = Time.realtimeSinceStartup;
        if (ours && now - _gateLastAt < 0.05f) return; // a repeat tried at every frame: about every third frame is logged
        if (now - _gateLastAt > 1f) _gateLogs = 0;
        _gateLastAt = now;
        _gateUntil = now + 0.15f;
        _gateSkill = id;
        GateLog($"fire of {id} ({(ours ? "repeat" : "key press")}); {SkillState(data)}; {PlayerState(_playerCtrl)}");
    }

    static bool GateOpen() => _gateUntil > 0f && Time.realtimeSinceStartup <= _gateUntil;

    static void GateLog(string text)
    {
        if (_gateLogs >= 200) return;
        _gateLogs++;
        PlayLog("gate: " + text);
    }

    static string Il2CppName(object o)
    {
        try
        {
            return o is Il2CppSystem.Object obj ? obj.GetIl2CppType().Name : o?.GetType().Name ?? "null";
        }
        catch (Exception)
        {
            return "?";
        }
    }

    /// <summary>The table values of the skill that decide a sky start: may it be played in the sky, the least height for its sky form, cooling down, the game's own "can it be used".</summary>
    static string SkillState(SkillControlData data)
    {
        try
        {
            var row = Prop(data, "SkillRow");
            var mgr = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp?.SkillInputMgr;
            bool? usable = null;
            if (mgr != null)
            {
                var opened = _gateUntil;
                _gateUntil = 0f; // our own question is not logged as a gate
                try
                {
                    usable = mgr.checkSkillCanUsed(data);
                }
                finally
                {
                    _gateUntil = opened;
                }
            }

            // the skill's state bits (ESkillControlStateBit: ENoEngry 1, ECDNow 2, EContinuousDelay 4, EChargeNow 32, ENoChargeCount 64, EClickCDNow 128, EAlwaysCDNow 256, ESilent 512) and its charges (비범한 풍모 has 2)
            var bits = IntOf(Prop(data, "stateTag_"));
            var names = new List<string>();
            foreach (var (bit, name) in new[] { (1, "ENoEngry"), (2, "ECDNow"), (4, "EContinuousDelay"), (32, "EChargeNow"), (64, "ENoChargeCount"), (128, "EClickCDNow"), (256, "EAlwaysCDNow"), (512, "ESilent") })
                if ((bits & bit) != 0) names.Add(name);
            return $"table: sky play {data.CanPlayInSky}, sky height {Value(Prop(row, "PlayInSkyHeight"), 0)}, cooling down {data.IsInSkillCd}, checkSkillCanUsed {usable?.ToString() ?? "-"}; state bits 0x{bits:X} [{string.Join(" ", names)}], max charges {Value(Prop(data, "MaxChargeLayer"), 0)}, cd {Value(Prop(data, "cdHandler_"), 1)}";
        }
        catch (Exception e)
        {
            return "table unreadable: " + e.Message;
        }
    }

    /// <summary>The player's state: in the air (the game's skill input), grounded (the character controller), the height (y), the actor state and its controller.</summary>
    static string PlayerState(object ctrl)
    {
        var text = "";
        try
        {
            var mgr = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp?.SkillInputMgr;
            _inSkyMethod ??= AccessTools.Method(typeof(ZSkillInputMgr), "playerIsInSky");
            if (mgr != null && _inSkyMethod != null) text += $"in the air {_inSkyMethod.Invoke(mgr, null)}";
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (player != null) text += $", y {ZBattleUtils.GetTargetPos(player.Uuid, 0, false).y:0.00}";
            var current = Prop(ctrl, "CurrentCtrlBase");
            if (current != null)
            {
                text += $", actor state {Il2CppName(current)}";
                var charCtrl = Prop(current, "CharCtrl");
                if (charCtrl != null) text += $", grounded {Value(Prop(charCtrl, "IsGrounded"), 0)}";
            }

            if (ctrl is CharCtrlCompBase comp)
            {
                var opened = _gateUntil;
                _gateUntil = 0f;
                try
                {
                    text += $", CheckOnGround {comp.CheckOnGround()}";
                }
                finally
                {
                    _gateUntil = opened;
                }
            }
        }
        catch (Exception e)
        {
            text += " unreadable: " + e.Message;
        }

        return text;
    }

    static bool GatePlayer(object instance)
    {
        if (!GateOpen() || !OwnedByPlayer(instance)) return false;
        if (instance is PlayerCtrlComp) _playerCtrl = instance;
        return true;
    }

    static void LogGateInput(object __instance, int __0, SkillControlData __1, bool __2, bool __3)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (OwnedByPlayer(__instance) && __instance is PlayerCtrlComp) _playerCtrl = __instance;
        if (GatePlayer(__instance)) GateLog($"PlayerCtrlComp.onInputSkill(slot {__0}, data {(__1 == null ? 0 : RowId(__1))}, active {__2}, indicator {__3}); {PlayerState(__instance)}");
    }

    static void LogGateInputForced(object __instance, int __0, SkillControlData __1, bool __2, bool __3)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (GatePlayer(__instance)) GateLog($"PlayerCtrlComp.onInputSkillForceUsed(slot {__0}, data {(__1 == null ? 0 : RowId(__1))}, active {__2}, forced {__3})");
    }

    static void LogGateSkyComp(object __instance, SkillControlData __0, bool __result)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (GatePlayer(__instance)) GateLog($"PlayerCtrlComp.CheckSkySkill(data {(__0 == null ? 0 : RowId(__0))}) => {__result}{(CombatForms.SpoofInFire ? " (inside the fire of an air/ground-list skill: 땅/공중 형태 answers true)" : "")}");
    }

    static void LogGateSkySkill(object __instance, SkillControlData __0, bool __result)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (GatePlayer(__instance)) GateLog($"PlayerCtrlSkill.CheckSkySkill(data {(__0 == null ? 0 : RowId(__0))}) => {__result}{(CombatForms.SpoofInFire ? " (inside the fire of an air/ground-list skill: 땅/공중 형태 answers true)" : "")}");
    }

    static void LogGateCanSwitch(object __instance, int __0, bool __result)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (GatePlayer(__instance)) GateLog($"CharCtrlCompBase.CanSwitchToSkillState({__0}) => {__result}");
    }

    static void LogGateNewSkill(object __instance, int __0, bool __result)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (GatePlayer(__instance)) GateLog($"PlayerCtrlSkill.CanSwitchToNewSkill({__0}) => {__result}");
    }

    static void LogGateCanEnter(object __instance, Zproto.EActorState __0, ECheckEnterResult __result)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (GatePlayer(__instance)) GateLog($"CtrlCompBase.CanEnterState({__0}) => {__result} (current {Il2CppName(Prop(__instance, "CurrentCtrlBase"))})");
    }

    static void LogGateTrySwitch(object __instance, Zproto.EActorState __0)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (GatePlayer(__instance)) GateLog($"CtrlCompBase.TrySwitchState({__0}) (current {Il2CppName(Prop(__instance, "CurrentCtrlBase"))})");
    }

    static void LogGateStateChanged(object __instance, Zproto.EActorState __0, Zproto.EActorState __1)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (OwnedByPlayer(__instance)) _playerCtrl = __instance;
        if (GatePlayer(__instance)) GateLog($"actor state {__0} -> {__1}");
    }

    static void LogGateCantInput(int __0, bool __result)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (GateOpen()) GateLog($"ZSkillInputMgr.checkCantInput({__0}) => {__result}");
    }

    static void LogGateCanUsed(SkillControlData __0, bool __result)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (GateOpen()) GateLog($"ZSkillInputMgr.checkSkillCanUsed(data {(__0 == null ? 0 : RowId(__0))}) => {__result}");
    }

    /// <summary>ZSkillShow has no owner entity (its Source is a data type): the show is the player's when its uuid is the one the player's stage just started with (ZEntityHelper.PlaySkillStage, checked by entity). It does not open the window.</summary>
    static void LogShowStage(int __0, int __1, long __2, bool __4)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        // also a show of a watched stage group (the player's own skill may be shown without ZEntityHelper.PlaySkillStage, which sets the uuid)
        if (InPlayWindow() && ((__2 != 0 && __2 == _playerStageUuid) || WatchStages.Contains(__0))) PlayLog($"play: skill show stage effect {__0}, stage {__1}, uuid {__2}, passive {__4}; {PlayState()}");
    }

    /// <summary>"N ms after the last stage entered" while the play log is open: to tell which step of a stage the buff came with.</summary>
    static string StageClock() => InPlayWindow() ? $"{(Time.realtimeSinceStartup - _stageEnteredAt) * 1000f:0} ms after the last stage entered" : "outside the play log";

    static void LogServerBuff(object __instance, object __0, bool __1)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        try
        {
            if (!OwnedByPlayer(__instance)) return;
            // Zproto.BuffInfo: BuffUuid 1, BaseId 2, Level 3, HostUuid 4, TableUuid 5, CreateTime 6, FireUuid 7, Layer 8, PartId 9, Count 10, Duration 11
            var id = IntOf(Prop(__0, "BaseId"));
            DevRuleBuff(id, $"buff {id}: the server adds it to the player (layer {Value(Prop(__0, "Layer"), 0)}); the game's own list says {BuffStacks(id)} stack(s) now (before its own update)");
            if (InPlayWindow())
                PlayLog($"buff: the server adds buff {id} to the player (layer {Value(Prop(__0, "Layer"), 0)}, duration {Value(Prop(__0, "Duration"), 0)}, fire uuid {Value(Prop(__0, "FireUuid"), 0)}, create time {Value(Prop(__0, "CreateTime"), 0)}, from appear {__1}), {StageClock()}; {PlayState()}");
        }
        catch (Exception)
        {
        }
    }

    static void LogClientBuff(object __instance, object __0, int __1, int __2, float __3)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        try
        {
            if (!OwnedByPlayer(__instance)) return;
            DevRuleBuff(__1, $"buff {__1}: the client adds it to the player by itself (life {__3:0.##} s); the game's own list says {BuffStacks(__1)} stack(s) now (before its own update)");
            if (InPlayWindow()) PlayLog($"buff: the client adds buff {__1} to the player by itself (param {__2}, life {__3:0.##} s), {StageClock()}; {PlayState()}");
        }
        catch (Exception)
        {
        }
    }

    static void LogPlayStage(ZEntity __0, int __1, int __2, long __3, bool __5)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        try
        {
            if (!IsPlayer(__0)) return;
            _playerStageUuid = __3;
            if (WatchStages.Contains(__1)) OpenFlashWindow();
            if (!InPlayWindow()) return;
            PlayLog($"play: skill stage of the player starts: {__1}, {__2}, {__3}, {__5}; {PlayState()}");
        }
        catch (Exception)
        {
        }
    }

    /// <summary>A hit the client shows (ZEntityHelper.SkillPlayBeHit / BulletPlayBeHit) while the play log is open: the hit entity, the show id, the category, the attacker (the player or another uuid: a bullet or summon), the hit index, client hit. At most 80 per window.</summary>
    static void LogHit(string kind, ZEntity entity, long showId, int category, long attacker, int hitIndex, bool clientHit)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!InPlayWindow() || _hitLogs >= 80) return;
        try
        {
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            var self = player == null ? 0L : player.Uuid;
            if (kind == "skill" && attacker != self) return; // skill hits of others are not of interest; bullet hits are all kept (a tornado may be a bullet with its own uuid)
            _hitLogs++;
            PlayLog($"play: {kind} hit shown: target {(entity == null ? 0 : entity.Uuid)}, show {showId}, category {category}, attacker {(attacker == self ? "the player" : attacker.ToString())}, hit index {hitIndex}, client hit {clientHit}; {PlayState()}");
        }
        catch (Exception)
        {
        }
    }

    static void LogSkillHit(ZEntity __0, long __1, int __2, long __3, int __5, bool __9) => LogHit("skill", __0, __1, __2, __3, __5, __9);

    static void LogBulletHit(ZEntity __0, long __1, int __2, long __3, int __5, bool __9) => LogHit("bullet", __0, __1, __2, __3, __5, __9);

    /// <summary>A bullet entity starts its show (ZEntityHelper.PlayBullet) while the play log is open: its uuid and the bullet uuid.</summary>
    static void LogPlayBullet(ZEntity __0, long __1)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!InPlayWindow() || _hitLogs >= 80) return;
        try
        {
            _hitLogs++;
            PlayLog($"play: bullet show starts: entity {(__0 == null ? 0 : __0.Uuid)}, bullet {__1}; {PlayState()}");
        }
        catch (Exception)
        {
        }
    }

    static partial void DevProveKeyIds(int action, KeyWatch watch, bool down, bool mouse)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the game's key setting of action {action} ({watch.BindingText}) {(down ? "matches" : "does NOT match")} the {(mouse ? "mouse button" : "key")} that is down: the physical {(mouse ? "mouse buttons" : "keys")} {(down ? "are" : "are not")} used for a key the game did not handle{(char)10}");
    }

    static partial void DevFocusBack(bool focusBack, ZInputManager input, bool anyKey)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (focusBack) StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the game has the focus again; {InputState(input, anyKey)}; holds {Held.Count}{(char)10}");
    }

    static partial void DevUnhandledLog(float now, int action, KeyWatch watch, bool gameDown, bool physicalDown, ZInputManager input, bool anyKey)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (now >= watch.LogAt)
        {
            watch.LogAt = now + 0.5f;
            StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the key of action {action} is down without a hold (the game's input says down {gameDown}, physical key down {physicalDown}; setting {watch.BindingText}); {InputState(input, anyKey)}: {watch.Result}{(char)10}");
        }
    }

    static partial void DevPressForGame(string result, int action, bool gameDown)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: {result} (action {action}, the game's input says down {gameDown}){(char)10}");
    }

    static partial void DevConditionReady(int id, SkillControlData data, bool usable)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        var inSky = false;
        var inCd = false;
        try
        {
            inSky = data.CanPlayInSky;
            inCd = data.IsInSkillCd;
        }
        catch (Exception)
        {
        }

        var state = $"rule: condition skill {id} shows, the game takes it {usable} (the table lets it be played in the sky: {inSky}; cooling down: {inCd}){(char)10}";
        if (state != _lastReadyLog)
        {
            _lastReadyLog = state;
            StarOverlay.Ingame.Ui.StickerCache.Diag(state);
        }
    }

    /// <summary>The game's answer to a fire (a postfix of FirePlaySkillEvent, development build only).</summary>
    static void AfterFire(SkillControlData skillEnt, bool __result)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (_pressInProgress && !_repeating && !_firingCondition) StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the game's answer to the press of skill {RowId(skillEnt)}: took {__result}{(char)10}");
        if (GateOpen()) GateLog($"FirePlaySkillEvent(data {RowId(skillEnt)}) returned {__result}; {PlayerState(_playerCtrl)}");
    }

    static bool SafeSky(SkillControlData data)
    {
        try
        {
            return data != null && data.CanPlayInSky;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---- 조건부 발동 진단: why the pressed skill went out instead of the condition skill (written only while the packet viewer is on) ----

    static readonly Dictionary<int, float> _condLastSent = new(); // when each condition skill D was last taken by the game (to see a hidden cooldown: refused although "cooling down False")

    static string CondSince(int id) => _condLastSent.TryGetValue(id, out var at) ? $"last taken {Time.realtimeSinceStartup - at:0.00} s ago" : "not taken yet";

    static int _condDiagLines;
    static string _condDiagPath;

    /// <summary>One line of condition-diag.txt (%LOCALAPPDATA%\StarOverlay): "HH:mm:ss.fff t&lt;game seconds&gt; text", at most 3000 lines per run of the game.</summary>
    static void CondLog(string text)
    {
        if (!StarOverlay.Ingame.Ui.StickerCache.DevLogActive || _condDiagLines >= 3000) return;
        _condDiagLines++;
        try
        {
            if (_condDiagPath == null)
            {
                var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
                System.IO.Directory.CreateDirectory(folder);
                _condDiagPath = System.IO.Path.Combine(folder, "condition-diag.txt");
            }

            var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:HH:mm:ss.fff} t{Time.realtimeSinceStartup:0.000} {text}{Environment.NewLine}");
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            using (var file = new System.IO.FileStream(_condDiagPath, System.IO.FileMode.Append, System.IO.FileAccess.Write, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                file.Write(bytes, 0, bytes.Length);
            Perf.Add(Perf.Slot.DiagWrite, started);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>"slot 3, takes True, cooling down False" / "not in slots 1-12": what a condition skill D looks like now (read only; the same reads as ConditionReady).</summary>
    static string CondSkillState(int id)
    {
        try
        {
            var comp = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp;
            if (comp == null) return "no player";
            for (var slot = 1; slot <= 12; slot++)
            {
                if (!comp.dataMgr_.TryGetSkillDataBySlotId(slot, out var shown) || shown == null || RowId(shown) != id) continue;
                var takes = "?";
                var cooling = "?";
                try { takes = comp.SkillInputMgr.checkSkillCanUsed(shown).ToString(); } catch (Exception) { }
                try { cooling = shown.IsInSkillCd.ToString(); } catch (Exception) { }
                return $"slot {slot}, the game takes it {takes}, cooling down {cooling}";
            }

            return "not in slots 1-12";
        }
        catch (Exception e)
        {
            return "unreadable: " + e.Message;
        }
    }

    static string CondSlots()
    {
        try
        {
            var comp = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp;
            if (comp == null) return "no player";
            var text = "";
            for (var slot = 1; slot <= 12; slot++)
                if (comp.dataMgr_.TryGetSkillDataBySlotId(slot, out var shown) && shown != null) text += (text.Length > 0 ? " " : "") + slot + "=" + RowId(shown);
            return text;
        }
        catch (Exception)
        {
            return "unreadable";
        }
    }

    static partial void DevConditionRule(int idA, int index, Rule rule, int stacks, int idD)
    {
        if (DevOff || _condDiagLines >= 3000) return; // the packet viewer is off, or the log is full: nothing is read or written
        var source = _repeating ? "repeat" : _pressInProgress ? "press" : "other";
        var head = $"rule #{index} for skill {idA} ({source}): ";
        var buff = rule.Buff > 0 ? $"buff {rule.Buff} has {stacks} stack(s), needs {rule.Stacks}: {(stacks >= rule.Stacks ? "met" : "NOT met, rule skipped")}; " : "by skill; ";
        if (rule.Buff > 0 && stacks < rule.Stacks)
        {
            CondLog(head + buff);
            return;
        }

        var ds = "";
        foreach (var d in rule.D) ds += (ds.Length > 0 ? " | " : "") + $"D {d}: {CondSkillState(d)}, {CondSince(d)}";
        CondLog(head + buff + ds + (idD > 0 ? $"; chosen D {idD}" : "; no D can be used now") + $"; {PlayState()}; slots {CondSlots()}");
    }

    static partial void DevConditionOutcome(int idA, int what, int idD, bool fired)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        CondOutcome(idA, what switch
        {
            OutcomeGaveUp => "gave up: the game has turned the condition skill " + idD + " down for over a second, the skill goes out as itself",
            OutcomeFired => "the condition skill " + idD + " goes out in place (the game took it: " + fired + ")",
            OutcomeGaveUpWait => "gave up waiting for the condition skill " + idD + " of the new buff for over a second: the skill goes out as itself",
            _ => "no rule gave a condition skill: the skill goes out as itself",
        });
    }

    static void CondOutcome(int idA, string outcome)
    {
        CondLog($"press of skill {idA} ({(_repeating ? "repeat" : _pressInProgress ? "key press" : "other")}): {outcome}");
    }

    static string _lastWaitCheck; // the last line of DevWaitCheck without its time: the same answer again is not written

    /// <summary>
    /// The check whether A waits for the D of a new buff (ConditionShownOffCooldown), part by part, at a try in which the game turned D down: "wait check for D 1431 (A 1419): waits False; cd False, click cd True, ...".
    /// Written also when A does not wait, so a line with "waits False" right before an A that went out once more shows which part stopped the wait. The same line again is not written.
    /// </summary>
    static partial void DevWaitCheck(int idA, int idD, bool shownOff)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        var flags = "not shown in a slot";
        try
        {
            if (_slotShown.TryGetValue(idD, out var data) && data != null)
                flags = $"cd {data.IsInSkillCd}, click cd {data.IsInClickCd}, slot cd {data.SlotIsInCD()}, disabled {data.IsDisable}, silent {data.IsSilent()}, resources {data.CheckSkillResCanUsed(out _)}";
        }
        catch (Exception e)
        {
            flags = "unreadable: " + e.Message;
        }

        var text = $"wait check for D {idD} (A {idA}): waits {shownOff}; {flags}";
        if (text == _lastWaitCheck) return;
        _lastWaitCheck = text;
        CondLog(text + $"; {CondSince(idD)}");
    }

    /// <summary>A waits for the D of a new buff: what the game says of D (to see why it turns D down, if the wait was wrong).</summary>
    static partial void DevConditionWait(int idA, int idD)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        var flags = "unreadable";
        try
        {
            if (_slotShown.TryGetValue(idD, out var data) && data != null)
                flags = $"cd {data.IsInSkillCd}, click cd {data.IsInClickCd}, slot cd {data.SlotIsInCD()}, disabled {data.IsDisable}, silent {data.IsSilent()}, resources {data.CheckSkillResCanUsed(out _)}, max charges {data.MaxChargeLayer}";
        }
        catch (Exception)
        {
        }

        CondOutcome(idA, $"the buff has just appeared: the skill waits for the condition skill {idD} (the game turns it down for the moment; {flags})");
    }

    static partial void DevOutsideFire(SkillControlData skillEnt)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!_active || _rules.Count == 0 || skillEnt == null) return;
        var id = RowId(skillEnt);
        foreach (var rule in _rules)
        {
            if (!rule.A.Contains(id)) continue;
            var stacks = rule.Buff > 0 ? BuffStacks(rule.Buff) : 0;
            var ds = "";
            foreach (var d in rule.D) ds += (ds.Length > 0 ? " | " : "") + $"D {d}: {CondSkillState(d)}";
            CondLog($"skill {id} is fired by the game outside a key press and our repeat (its own input cache?): the rules are applied to it (see the next line); rule buff {rule.Buff} has {stacks} (needs {rule.Stacks}); {ds}; {PlayState()}");
            return;
        }
    }

    static partial void DevRuleBuff(int buffId, string text)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        foreach (var rule in _rules)
            if (rule.Buff == buffId)
            {
                CondLog(text);
                return;
            }
    }

    static partial void DevConditionGiveUp(int idD, int idA)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        StarOverlay.Ingame.Ui.StickerCache.Diag($"rule: the game has not taken the condition skill {idD} for a second, the skill {idA} goes out{(char)10}");
    }

    static partial void DevConditionFired(int idA, int idD, bool fired, SkillControlData dData, SkillControlData aData)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (fired) _condLastSent[idD] = Time.realtimeSinceStartup;
        StarOverlay.Ingame.Ui.StickerCache.Diag($"rule: the skill {idA} was about to go out, the condition skill {idD} was fired instead: the game took it {fired}{(char)10}");
        if (!fired) StarOverlay.Ingame.Ui.StickerCache.Diag($"rule: turned down: condition skill {idD} (play in sky {SafeSky(dData)}), skill {idA} (play in sky {SafeSky(aData)}){(char)10}");
    }

    static partial void DevKeyUpEnded(int action)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        foreach (var hold in Held)
            if (hold.Keys.Length == 0 && hold.ActionId == action)
                StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: ended by a key up of its action {action} (slot {hold.Slot}, skill {hold.Skill}, key unknown){(char)10}");
    }

    static partial void DevNoFire(int slot, int known, Hold waiting)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the game gave no fire for the press of slot {slot} (the skill last taken there: {known}); repeat {waiting.Repeat}{(char)10}");
    }

    static partial void DevOpenGate(SkillControlData skillEnt)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (_active || _pressReport) OpenGate(skillEnt, _repeating || _firingCondition);
    }

    static partial void DevHoldPress(SkillControlData skillEnt, int slot, int skill, Hold hold)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: press of skill {RowId(skillEnt)} (slot {slot}, learned skill {skill}); repeat {hold.Repeat}{(char)10}");
    }

    static partial void DevCacheInput(int slotId)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        foreach (var hold in Held)
            if (hold.Slot == slotId && hold.Keys.Length > 0 && IsStillDown(hold))
                StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: kept, the game's cacheInput (slot {slotId}, skill {hold.Skill}) came while its key is still down{(char)10}");
    }

    static partial void DevHoldEnded(Hold hold)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: ended, its key is up (slot {hold.Slot}, skill {hold.Skill}){(char)10}");
    }

    static partial void DevHoldEndedNoKey(Hold hold)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: ended, no key is down for 0.15 s and its key is unknown (slot {hold.Slot}, skill {hold.Skill}){(char)10}");
    }

    static partial void DevNotRepeated(Hold top, float now)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!top.Noted)
        {
            top.Noted = true;
            StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: not repeated (slot {top.Slot}, skill {top.Skill}): repeat {top.Repeat}, held {now - top.Since:0.0}s{(char)10}");
        }
    }

    static partial void DevEventKept(Hold current)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (!current.Noted && current.Args != null && ActionOf(current.Args) != current.ActionId)
        {
            current.Noted = true;
            StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the event kept from the key down now says action {ActionOf(current.Args)}, it said {current.ActionId} at the press (slot {current.Slot}, skill {current.Skill}){(char)10}");
        }
    }

    static partial void DevSlotEmpty()
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        StarOverlay.Ingame.Ui.StickerCache.Diag($"repeat: the slot of the held key shows no skill, nothing is pressed{(char)10}");
    }

    static partial void DevSkipped(Hold current)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: stops repeating, the slot {current.Slot} shows a skill that is not switched on{(char)10}");
    }

    static partial void DevEarlyTaken(Hold current, float now)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (_earlyTries > 0) StarOverlay.Ingame.Ui.StickerCache.Diag($"repeat: skill {current.Skill} was taken after {_earlyTries} early tries in {(now - _earlyFirstAt) * 1000f:0} ms{(char)10}");
    }

    static partial void DevEarlyReport(float now)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        if (_earlyCalls > 0 && now >= _earlyLogAt)
        {
            _earlyLogAt = now + 2f;
            var microseconds = _earlyTicks * 1_000_000.0 / System.Diagnostics.Stopwatch.Frequency;
            StarOverlay.Ingame.Ui.StickerCache.Diag($"repeat: {_earlyCalls} early tries, {microseconds / _earlyCalls:0} us each, {microseconds / 1000.0:0.0} ms in all{(char)10}");
            _earlyCalls = 0;
            _earlyTicks = 0;
        }
    }
}
#endif
