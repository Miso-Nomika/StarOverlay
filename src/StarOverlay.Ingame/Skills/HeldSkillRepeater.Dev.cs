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
        if (_pressLogPatched ? DevOff || !_pressLogNeeded : !DevOff && _pressLogNeeded) SyncPressLog(_pressLogNeeded); // the packet viewer was switched on or off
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

    static bool _pressLogPatched;
    static bool _pressLogNeeded;

    /// <summary>
    /// The hook that logs the game's answer to a press (<see cref="AfterFire"/>) is in only while the packet viewer is on and "연속 입력" or "전투 개선" is on, and is taken out when either goes off
    /// (looked at every frame by DevFrameTest, a comparison of two flags).
    /// </summary>
    static partial void SyncPressLog(bool needed)
    {
        _pressLogNeeded = needed;
        var on = needed && !DevOff;
        if (on == _pressLogPatched) return;
        _pressLogPatched = on;
        if (!on)
        {
            Unpatch("staroverlay.skillrepeat.presslog");
            return;
        }

        try
        {
            // after the prefixes of "연속 입력" and "전투 개선"
            var fire = AccessTools.Method(typeof(ZSkillInputMgr), "FirePlaySkillEvent");
            if (fire != null) new Harmony("staroverlay.skillrepeat.presslog").Patch(fire, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(AfterFire)));
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("skill repeat: press log hook failed: " + e.Message);
        }
    }

    /// <summary>The clock and whether the game says the player is in the air, for the lines of form-diag.txt (read only).</summary>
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

    static partial void DevConditionGiveUp(int idD, int idA)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
        StarOverlay.Ingame.Ui.StickerCache.Diag($"rule: the game has not taken the condition skill {idD} for a second, the skill {idA} goes out{(char)10}");
    }

    static partial void DevConditionFired(int idA, int idD, bool fired, SkillControlData dData, SkillControlData aData)
    {
        if (DevOff) return; // the packet viewer is off: nothing is read or written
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
