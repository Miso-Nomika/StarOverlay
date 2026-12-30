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
    /// <summary>"If skill D (a derived form) is showing in its slot, a press of skill A (any of its forms) is turned into a press of that slot."</summary>
    sealed class Rule
    {
        public int Buff; // a rule by a buff: only while the player's own character has this buff (its table id); 0: a rule by a skill
        public int Stacks = 1; // ... with at least this many stacks
        public List<int> D = new(); // the skills that may go out in place of A, in the order they are tried (a rule by a skill has one; a rule by a buff may list a skill and its derived form)
        public HashSet<int> A = new();
        public bool Spent; // a rule by a buff: its D has gone out (or was waited for in vain) since the buff appeared; until the buff is gone again, A is no longer held back for it
        public bool Met;   // a rule by a buff: its buff had the stacks at the last look (a try, or a buff added to the player)
    }

    /// <summary>Every frame: a rule by a buff whose buff is gone (or below its stacks) holds A back for its D again the next time the buff appears, also when A was not pressed in between.</summary>
    static void RearmBuffRules()
    {
        if (!_active) return;
        foreach (var rule in _rules)
            if (rule.Spent && BuffStacks(rule.Buff) < rule.Stacks) rule.Spent = false;
    }

    /// <summary>
    /// A skill D that shows in a slot and has nothing that keeps it from use for longer than a moment, so the game turns it down only because another skill is still running. IsInSkillCd alone is not enough: a D used
    /// seconds before (measured: 1431, 3.8 s after it went out) still said "not cooling down" while the game turned it down, so the slot's cooldown, the click cooldown, a disabled or silenced skill and its resources count too.
    /// </summary>
    static bool ConditionShownOffCooldown(int id)
    {
        try
        {
            if (!_slotShown.TryGetValue(id, out var data) || data == null) return false;
            if (data.IsInSkillCd || data.IsInClickCd || data.SlotIsInCD() || data.IsDisable || data.IsSilent()) return false;
            return data.CheckSkillResCanUsed(out _);
        }
        catch (Exception)
        {
            return false; // not readable: A is not held back
        }
    }

    static List<Rule> _rules = new();

    static bool _firingCondition;  // our own fire of a condition skill runs: the patches let it through (they must not learn from it or hold a key for it)

    /// <summary>
    /// What became of the condition skill D fired in place of a key. A D that the pre-check (<see cref="ConditionReady"/>) turns down is no D at all: the rule is skipped and the next rule or the skill itself goes out.
    /// What is kept here is for a D that the pre-check let through but the game then turned down (a skill running in that frame, or the pre-check could not ask): the key is tried again at the next frame and the skill
    /// does not take its place, but only for a second; a D the game has not taken for a whole second lets the skill go.
    /// </summary>
    static class Cond
    {
        public static bool Tried;      // a condition skill was fired instead of the skill that was about to go out (in the try that is made now)
        public static bool Fired;      // ... and the game took it and could start it
        static float _failSince;       // since when the game has turned the condition skill down in a row (0: it has not)
        static float _lastTryAt;       // when a condition skill was last fired (a turned-down streak that is older than half a second is over)

        /// <summary>Notes the game's answer to a fired D; true when the game has turned D down for over a second in a row, so the skill may go out.</summary>
        public static bool GaveUp(bool taken, float now)
        {
            if (now - _lastTryAt > Math.Max(Math.Max(0.5f, _interval / 1000f + 0.1f), FrameMargin)) _failSince = 0f; // the turned-down tries must follow each other (at every frame, or one per interval when the pre-input is off): an old one does not count; a slow frame does not break the streak
            _lastTryAt = now;
            if (taken)
            {
                _failSince = 0f;
                return false;
            }

            if (_failSince == 0f)
            {
                _failSince = now;
                return false;
            }

            return now - _failSince > 1f;
        }
    }

    static int _slotScanFrame = -1;
    static readonly Dictionary<int, SkillControlData> _slotShown = new(); // skill number to the data of the first slot (1 to 12) that shows it, as of the frame of the last scan

    static List<Rule> ParseRules(List<string> lines)
    {
        var rules = new List<Rule>();
        foreach (var line in lines ?? new List<string>())
        {
            // "d1,d2:a1,a2": the skills D in their order (a rule by a skill has one), then the skills A
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var rule = new Rule();
            foreach (var part in line.Substring(0, colon).Split(','))
                if (int.TryParse(part, out var d) && d > 0 && !rule.D.Contains(d)) rule.D.Add(d);
            foreach (var part in line.Substring(colon + 1).Split(','))
                if (int.TryParse(part, out var a) && a > 0) rule.A.Add(a);
            if (rule.D.Count > 0 && rule.A.Count > 0) rules.Add(rule);
        }

        return rules;
    }

    /// <summary>
    /// The skill data of a condition skill, found by its skill number: the data of the slot that shows that skill now (it shows in one of the slots 1 to 12 while it can be used), and whether the
    /// game would take it now (the game's own check: cooldown, resources, another skill running). No key and no slot number is looked at.
    /// </summary>
    static bool ConditionReady(int id, out SkillControlData data, out ZSkillInputMgr mgr)
    {
        data = null;
        mgr = null;
        try
        {
            if (!StarOverlay.Ingame.Ui.GameLua.Ready) return false;
            var comp = Player()?.SkillInputComp;
            if (comp == null) return false;
            mgr = comp.SkillInputMgr;
            if (_slotScanFrame != Time.frameCount)
            {
                // the slots are read once per frame, whatever the number of rules and skills D that ask
                _slotShown.Clear();
                for (var slot = 1; slot <= 12; slot++)
                    if (comp.dataMgr_.TryGetSkillDataBySlotId(slot, out var shown) && shown != null) _slotShown.TryAdd(RowId(shown), shown);
                _slotScanFrame = Time.frameCount;
            }

            _slotShown.TryGetValue(id, out data);
            if (data == null || mgr == null) return false;
            bool usable;
            try
            {
                usable = mgr.checkSkillCanUsed(data);
            }
            catch (Exception)
            {
                usable = true; // the game could not be asked: the fire itself finds out (see Cond)
            }

            DevConditionReady(id, data, usable);
            return usable;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Whether the game would let the skill start now (the running skill or the fall lets go of the character): the check its own fire makes. When it cannot be asked, true: its answer to the fire decides alone.</summary>
    static bool CanStart(int id)
    {
        try
        {
            return AskCanStart(id);
        }
        catch (Exception)
        {
            return true;
        }
    }

    // a method of its own: a name missing in another version of the game throws at the call of this one, inside the catch above
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static bool AskCanStart(int id) => Player()?.PlayerCtrlComp?.CanSwitchToSkillState(id) ?? true;

    /// <summary>
    /// The skill <paramref name="aData"/> is about to go out (a key press or a repeat): when its skill number is the A of a rule and the condition skill D of that rule can be used now, D is
    /// fired in its place by its skill number and A is not (true). Everything is by skill number: no key, slot or key event is involved, so a held key and a fast clicking behave alike.
    /// D turned down for a moment (another skill is running) is tried again by the caller, A does not take its place; only a D that the game has not taken for a whole second lets A go.
    /// </summary>
    static bool TryConditionFire(SkillControlData aData, bool mayWait = true)
    {
        if (_firingCondition || !_active || _rules.Count == 0 || aData == null) return false; // the rules belong to "연속 입력"
        var idA = RowId(aData);
        if (idA <= 0) return false;
        Rule waitFor = null; // a rule by a buff whose buff has just appeared and whose D the game turns down only for the moment: A waits for that D instead of going out
        foreach (var rule in _rules)
        {
            if (!rule.A.Contains(idA)) continue;
            var stacks = rule.Buff > 0 ? BuffStacks(rule.Buff) : 0;
            if (rule.Buff > 0) rule.Met = stacks >= rule.Stacks;
            if (rule.Buff > 0 && stacks < rule.Stacks) // a rule by a buff: only while the character has it (with enough stacks) at this press
            {
                rule.Spent = false; // the next time the buff appears, its D goes out first again
                continue;
            }

            // the first of the rule's skills D (in their order) that shows in a slot and can be used now: a skill and its derived form take turns as the slot changes
            SkillControlData dData = null;
            ZSkillInputMgr mgr = null;
            var idD = 0;
            foreach (var d in rule.D)
            {
                if (!ConditionReady(d, out dData, out mgr)) continue;
                idD = d;
                break;
            }

            if (idD == 0)
            {
                if (waitFor == null && rule.Buff > 0 && !rule.Spent)
                    foreach (var d in rule.D)
                    {
                        if (!ConditionShownOffCooldown(d)) continue;
                        waitFor = rule;
                        break;
                    }

                continue;
            }
            // the game answers "taken" also when the running skill does not let D start yet. A repeat does not send D then (the game would keep the press and could play it once more later) and counts as
            // turned down, so D goes out in the first frame it can start; a real press, or a repeat without the pre-input, is sent as ever
            var canStart = CanStart(idD);
            var fired = true;
            if (canStart || !_repeating || !_early)
            {
                _firingCondition = true;
                try
                {
                    fired = mgr.FirePlaySkillEvent(dData, true, false, false);
                }
                finally
                {
                    _firingCondition = false;
                }

                _slotScanFrame = -1; // a skill went out: the slots may differ now
                if (fired) Report(idD);
                DevConditionFired(idA, idD, fired, dData, aData);
            }

            if (fired && canStart && rule.Buff > 0) rule.Spent = true;
            if (Cond.GaveUp(fired, Time.realtimeSinceStartup))
            {
                DevConditionGiveUp(idD, idA);
                return false;
            }

            Cond.Tried = true;
            Cond.Fired = fired && canStart;
            return true;
        }

        if (waitFor != null && mayWait)
        {
            // the buff has just appeared and its D is in a slot, off cooldown, but the game turns it down for the moment: A does not go out (it would come once more before D), D is tried
            // again at the next frame. A D the game has not taken for a whole second lets A go, and A is not held back again until the buff is gone and comes back.
            if (Cond.GaveUp(false, Time.realtimeSinceStartup))
            {
                waitFor.Spent = true;
                return false;
            }

            Cond.Tried = true;
            Cond.Fired = false;
            return true;
        }

        return false;
    }
}
