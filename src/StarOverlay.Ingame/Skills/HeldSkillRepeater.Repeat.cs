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
    // ---- what the game does when a key is pressed: key down -> fire the skill -> mark the slot as pressed; key up -> clear the slot, cache the input

    static bool BeforeKeyDown(PlayerInputController __instance, InputActionEventArgs inputActionEventData)
    {
        _pressController = __instance;
        _pressArgs = inputActionEventData;
        _pressInProgress = true;
        PressHolds.Clear();
        if (!_injecting) LearnAttackAction(__instance, inputActionEventData);
        return true;
    }

    /// <summary>The skill id a slot shows now (a derived form while there is one): 0 when the slot holds no skill, -1 when it cannot be read.</summary>
    static int SlotSkillId(int slot)
    {
        try
        {
            if (!StarOverlay.Ingame.Ui.GameLua.Ready) return -1;
            var comp = Player()?.SkillInputComp;
            if (comp == null) return -1;
            return comp.dataMgr_.TryGetSkillDataBySlotId(slot, out var data) && data != null ? RowId(data) : 0;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>
    /// True when the key of the hold would press a slot that holds no skill now (a derived skill that has gone and left nothing): there is nothing to press, so nothing is called and
    /// nothing is tried again at every frame; the repeat goes on by itself when a skill shows in the slot again. A slot that cannot be read counts as not empty.
    /// </summary>

    // the real key up: the hold of that key ends. The game's own release of a slot (cacheInput) does not come when the game turned the press down
    // (e.g. gliding), so without this a key let go in the air would be repeated on after landing
    static bool BeforeKeyUp(PlayerInputController __instance, InputActionEventArgs inputActionEventData)
    {
        if (_repeating || Held.Count == 0) return true;
        try
        {
            // only a hold whose physical key is unknown ends here, by the action of the key up. The others end when their own key is up (Tick): the slot the
            // controller names at a key up is the one pressed LAST, so a key let go just after the next one was pressed must not end the next one
            var action = inputActionEventData == null ? 0 : inputActionEventData.ActionId;
            if (action != 0)
            {
                DevKeyUpEnded(action);
                Held.RemoveAll(hold => hold.Keys.Length == 0 && hold.ActionId == action);
            }
        }
        catch (Exception)
        {
        }

        return true;
    }

    // the game says which slot the pressed key is (AttackPressIdx, the same number as the slot of updateSlotPress), also when it cannot use the skill now:
    // that is the key's identity for the release. A press that is no skill key (nothing pressed, no slot) does not hold anything.
    static void AfterKeyDown(PlayerInputController __instance)
    {
        _pressInProgress = false;
        if (!_active)
        {
            PressHolds.Clear(); // only the report of the presses ("전투 개선") is on: no key is held on for a repeat
            return;
        }

        try
        {
            var slot = __instance.AttackPressIdx;
            var pressing = __instance.IsAttackPress;
            var keysDown = pressing && slot > 0 && !_injecting ? KeysPressedThisFrame() : Array.Empty<KeyCode>(); // our stand-in press of an unhandled key: no key went down in this frame

            if (pressing && slot > 0 && PressHolds.Count == 0)
            {
                // the game turned the key down before it looked for the skill (e.g. in the air): the key is held all the same, so it is tried again until the game takes it
                SkillOfSlot.TryGetValue(slot, out var known);
                var waiting = new Hold { Controller = __instance, Args = _pressArgs, ActionId = ActionOf(_pressArgs), Keys = keysDown, Slot = slot, Skill = known, Repeat = known > 0 ? _skills.Contains(known) : _skills.Count > 0, Since = Time.realtimeSinceStartup }; // a slot never taken before has no known skill: it is tried, and a skill that is not switched on is stopped when the game gives it
                Held.RemoveAll(other => other.Slot == slot);
                Held.Add(waiting);
                DevNoFire(slot, known, waiting);
            }

            foreach (var hold in PressHolds.ToArray())
            {
                if (!pressing || slot <= 0)
                {
                    Held.Remove(hold);
                    continue;
                }

                hold.Slot = slot;
                hold.Controller = __instance;
                hold.Args = _pressArgs;
                hold.ActionId = ActionOf(_pressArgs);
                hold.Keys = keysDown;
                Held.RemoveAll(other => !ReferenceEquals(other, hold) && other.Slot == slot); // an older hold of the same key is replaced
            }
        }
        catch (Exception)
        {
        }

        PressHolds.Clear();
    }

    // the game fires the skill of a pressed key whether it can be used now or not (a cooldown, another skill still running): the key is held from
    // here on, so it keeps being fired like a fast clicking until the game takes it, also when the first input found no use
    static bool BeforeFire(ZSkillInputMgr __instance, SkillControlData skillEnt, ref bool __result)
    {
        try
        {
            DevOpenGate(skillEnt);
            if (_firingCondition) return true;
            if (!_active && !_pressReport) return true; // neither the repeat nor the report is on (the hooks stay in): nothing to do, and no reading of the skill
            // the low-height check of "전투 개선" is set by CombatForms.BeforeFormFire (a prefix that runs before this one), not here
            if (_repeating)
            {
                // the skill that is about to go out is the A of a rule and its condition skill can be used: the condition skill goes out instead. The game is told the skill was fired, so that it does
                // not keep the turned-down input in its own input cache and fire it by itself later
                if (TryConditionFire(skillEnt))
                {
                    __result = true;
                    return false;
                }

                // our own repeat: the game found the skill the key means now; one that is not switched on is not fired
                var id = RowId(skillEnt);
                if (id > 0 && !_skills.Contains(id))
                {
                    _skipped = true;
                    return false;
                }

                return true;
            }

            if (!_pressInProgress)
            {
                // neither a key press nor our repeat: the game replays a press it kept in its own input cache (a press made before the buff appeared). The rules apply to it as well, so the skill
                // does not go out once more after the buff appeared. It waits for the condition skill only while a key is still held (its repeat tries the condition skill again); with no key
                // held, nothing would try again, so a condition skill that cannot go out right now lets the skill go
                DevOutsideFire(skillEnt);
                if (skillEnt != null && TryConditionFire(skillEnt, Held.Count > 0))
                {
                    __result = true;
                    return false;
                }

                return true;
            }

            if (skillEnt == null) return true;
            if (_injecting)
            {
                _injectFired = true;
                _injectSkill = RowId(skillEnt);
            }
            _lastFire = skillEnt;
            if (!_active && !_pressReport) return true;
            Report(RowId(skillEnt)); // a press is a use also when the game does not take it here (e.g. the skill is swapped for a condition skill)
            if (_active)
            {
                var key = skillEnt.Pointer.ToInt64();
                SlotOfData.TryGetValue(key, out var slot);
                if (!SlotOfData.ContainsKey(key)) slot = -1; // not known yet: it is learned when the game takes a press of it
                if (!SkillOfData.TryGetValue(key, out var skill)) skill = RowId(skillEnt);
                var hold = new Hold { Mgr = __instance, Data = skillEnt, Slot = slot, Skill = skill, Repeat = _skills.Contains(skill), Since = Time.realtimeSinceStartup };
                AddHold(hold);
                PressHolds.Add(hold);
                DevHoldPress(skillEnt, slot, skill, hold);
            }

            if (TryConditionFire(skillEnt))
            {
                __result = true; // a real press of the A of a rule (the key is held from here on as before: its repeat goes through the same swap)
                return false;
            }

        }
        catch (Exception e)
        {
            Trouble("fire: " + e.Message); // the game's own fire goes on; nothing is switched off
        }

        return true;
    }

    /// <summary>The keys and mouse buttons that went down in this frame (the press the game is handling now).</summary>
    static KeyCode[] KeysPressedThisFrame()
    {
        try
        {
            _allKeys ??= (KeyCode[])Enum.GetValues(typeof(KeyCode));
            var down = new List<KeyCode>();
            foreach (var key in _allKeys)
                if (key != KeyCode.None && Input.GetKeyDown(key)) down.Add(key);
            return down.ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<KeyCode>();
        }
    }

    /// <summary>
    /// Whether the key of the hold is still down. The keys seen going down in the frame of the press are asked first (cheap); when none of them is down, the game's own input of the key's action
    /// decides (its key setting, or a key it binds to the action that is physically down). In a lag the frame the game handles a press may not be the frame its key went down, so the keys seen
    /// then can be other keys (a move key pressed in the same long frame): such a hold must not end while the skill key is still held.
    /// </summary>
    static bool IsStillDown(Hold hold)
    {
        if (hold.ByGame) return ActionDown(hold.ActionId); // made by our stand-in press: the game's input (or a key its setting binds to the action) says whether its action is down
        if (hold.Keys.Length == 0) return hold.ActionId != 0 ? ActionDown(hold.ActionId) : Input.anyKey; // the key could not be told: its action decides (Windows is asked too); unknown action: some key is down

        foreach (var key in hold.Keys)
            if (Input.GetKey(key)) return true;
        return hold.ActionId != 0 && ActionDown(hold.ActionId);
    }

    static int ActionOf(object args)
    {
        try
        {
            return args is InputActionEventArgs typed ? typed.ActionId : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    static void AddHold(Hold hold)
    {
        Held.RemoveAll(h => (h.Data != null && (ReferenceEquals(h.Data, hold.Data) || h.Data.Pointer == hold.Data.Pointer)) || (hold.Slot >= 0 && h.Slot == hold.Slot));
        Held.Add(hold);
    }

    static void BeforeSlotPress(ZSkillInputMgr __instance, int slotId, int skillId)
    {
        try
        {
            if (_repeating)
            {
                _repeatTaken = true; // the game took our repeat: the key was usable
                return;
            }

            if (_firingCondition) return; // our own fire of a condition skill D is no press of the key: it must not teach the key a slot or a skill, nor make a hold for it
            if ((!_active && !_pressReport) || !_pressInProgress || _lastFire == null) return; // a replay of the game's input cache is no key press
            Report(skillId);
            if (!_active) return;
            var key = _lastFire.Pointer.ToInt64();
            if (SlotOfData.Count > 256) { SlotOfData.Clear(); SkillOfData.Clear(); } // the game makes new skill data now and then: the old pointers are not kept for ever
            SkillOfSlot[slotId] = skillId;
            SlotOfData[key] = slotId; // learned: the slot of this skill's data and the real skill id of this press
            SkillOfData[key] = skillId;
            var hold = new Hold { Mgr = __instance, Data = _lastFire, Slot = slotId, Skill = skillId, Repeat = _skills.Contains(skillId), Since = Time.realtimeSinceStartup };
            AddHold(hold);
            PressHolds.Clear();
            PressHolds.Add(hold);
        }
        catch (Exception e)
        {
            Trouble("press: " + e.Message);
        }
    }

    // the game reports the key that was let go with its slot: the key held before it carries on
    static void BeforeRelease(int slotId)
    {
        if (_repeating || Held.Count == 0) return; // nothing is held: nothing to end
        // The game calls this to put the input of a slot in its cache: when the key is let go, but also while it is still held (the basic attack held for its combo, measured: the call came 180 ms after the press).
        // A key that is still down is not let go, so only a hold whose key is up (or whose key is not known) is ended here; the others end by themselves when their key is up (Tick).
        DevCacheInput(slotId);
        Held.RemoveAll(hold => hold.Slot == slotId && ((hold.Keys.Length == 0 && hold.ActionId == 0 && !hold.ByGame) || !IsStillDown(hold))); // a hold whose key and action are both unknown ends here
    }

    /// <summary>Every frame: fires the key that decides again when its interval is over.</summary>
    public static void Tick()
    {
        BuffsOfTick.Clear();
        _inTick = true;
        try
        {
            TickHeld();
        }
        finally
        {
            _inTick = false;
        }
    }

    static void TickHeld()
    {
        DevFrameTest();
        WatchUnhandledKeys();
        RearmBuffRules();
        if (Held.Count == 0) return;

        var now = Time.realtimeSinceStartup;
        if (!_active || !Application.isFocused)
        {
            Stop();
            return;
        }

        // a hold lasts only while its own key or mouse button is physically down. What the game did not tell us (a key let go while the character was
        // dead or the input was cut off) must not be repeated on. A short moment of grace covers the frame of the press itself.
        for (var i = Held.Count - 1; i >= 0; i--)
        {
            var hold = Held[i];
            if (IsStillDown(hold)) hold.NoKeySince = -1f;
            else if (hold.Keys.Length > 0)
            {
                DevHoldEnded(hold);
                Held.RemoveAt(i); // its own key is up: it ends at once
            }
            else if (hold.NoKeySince < 0f) hold.NoKeySince = now;
            else if (now - hold.NoKeySince > Math.Max(0.15f, FrameMargin)) // at least two frames: a slow frame is no key let go
            {
                DevHoldEndedNoKey(hold);
                Held.RemoveAt(i); // the key is unknown: no key at all for a moment
            }
        }

        if (Held.Count == 0)
        {
            _target = null;
            return;
        }

        var top = Held[Held.Count - 1];
        if (!top.Repeat && top.Slot > 0 && now >= top.LookAt)
        {
            // a held key whose slot showed a skill that is not switched on: once an interval its slot is looked at again (only while such a key is held), and when it shows a switched-on skill
            // again (a derived form came back after a moment, a lag), the key repeats on. It never ends a hold: only the key let go does
            top.LookAt = now + Math.Max(_interval / 1000f, 0.1f);
            var shown = SlotSkillId(top.Slot);
            if (shown > 0 && _skills.Contains(shown))
            {
                top.Repeat = true;
                top.Skill = shown;
            }
        }

        if (!top.Repeat)
        {
            DevNotRepeated(top, now);
            _target = null; // this key (or none) decides: nothing is repeated, the one before it waits
            return;
        }

        if (!ReferenceEquals(top, _target))
        {
            _target = top; // another key took over (or the first one starts): its first repeat comes one interval later, as a smooth carry on
            _next = now + _interval / 1000f;
            _earlyTries = 0;
            _retry = false;
            return;
        }

        // the inputs of the repeat come at the interval (the pre-input never moves them); a turned-down try inside the window of the last input is tried again at the next frame
        var regular = now >= _next;
        if (BuffRuleJustMet(top, now) && !regular) _retry = true; // a buff of a rule of this skill came just now: tried in this frame
        if (!regular && !_retry) return;
        if (regular)
        {
            _next = now + _interval / 1000f;
            _inputAt = now; // every input starts the window again
        }

        var current = top;
        DevEventKept(current);
        var slotSkill = current.Slot > 0 ? SlotSkillId(current.Slot) : -1;
        if (slotSkill == 0)
        {
            DevSlotEmpty();
            _earlyTries = 0;
            _retry = false;
            return;
        }

        _repeating = true;
        _repeatTaken = false;
        Cond.Tried = false;
#if DEV_TOOLS
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        try
        {
            _skipped = false;
            if (current.Controller != null && current.Args != null)
            {
                // a fast clicking: let go, then press again. A key that stays down never lets the game go on to the next step of a skill
                // (the chase 질풍 찌르기 → 공중 반격), a click does. The press finds the skill of the key as it is now (a derived skill that is gone is not fired).
                var processAttacks = _processAttacks ??= AccessTools.Method(typeof(PlayerInputController), "processAttacks");
                processAttacks.Invoke(current.Controller, new[] { current.Args, false });
                processAttacks.Invoke(current.Controller, new[] { current.Args, true });
            }
            else if (current.Mgr != null && current.Data != null)
                current.Mgr.FirePlaySkillEvent(current.Data, true, false, false);
            else
                current.Stale = true; // nothing to call: the hold stays, a fresh press of the key is made for the game (WatchUnhandledKeys)
            if (_skipped)
            {
                DevSkipped(current);
                current.Repeat = false; // looked at again once an interval (above)
                current.LookAt = now + Math.Max(_interval / 1000f, 0.1f);
            }
            if (Cond.Tried) _repeatTaken = Cond.Fired; // a condition skill went out in place of the key: whether the game took IT decides, so a turned-down one is tried again at the next frame
            // pre-input: a repeat the game turned down (a cooldown, another skill still running) is tried again at the very next frame as long as the window of the last input has not run out,
            // so the skill goes out in the first frame it is usable and not up to one interval late. Every input of the interval starts the window again, so a window as long as the interval
            // keeps it going whatever the cooldown. Only a key whose slot the game has taken before is tried so (it is known to reach updateSlotPress). When the game takes the repeat,
            // the interval goes on from that moment.
            if (_repeatTaken)
            {
                _next = now + _interval / 1000f;
                _inputAt = now;
                _retry = false;
                DevEarlyTaken(current, now);
                _earlyTries = 0;
            }
            else if (_early && !_skipped && current.Slot > 0 && now - _inputAt <= _interval / 1000f + Time.unscaledDeltaTime) // for an interval and a frame after each input: while the key is held, a turned-down try is made again at every frame
            {
                _retry = true;
                _earlyTries++;
#if DEV_TOOLS
                if (_earlyTries == 1) _earlyFirstAt = now;
                _earlyCalls++;
                _earlyTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
#endif
            }
            else
            {
                _retry = false;
                _earlyTries = 0;
            }
        }
        catch (Exception e)
        {
            // the hold stays while its key is down (only the key let go ends it). A key event that threw (a scene change, a lag) is not used again: the next try goes by the skill's data; when there
            // is none either, the hold is stale and the watch of unhandled keys makes a fresh one from the game's current input
            current.Controller = null;
            current.Args = null;
            if (current.Mgr == null || current.Data == null) current.Stale = true;
            _retry = false;
            Trouble("repeat call failed: " + e.Message);
        }
        finally
        {
            _repeating = false;
        }

        DevEarlyReport(now);
    }
}
