using System;
using System.Collections.Generic;
using HarmonyLib;
using Panda.ZGame;
using Panda.ZInput;
using StarOverlay.Ingame.Protocol;
using UnityEngine;

namespace StarOverlay.Ingame.Skills;

static partial class HeldSkillRepeater
{
    static HashSet<int> _airSkills = new();      // the skill numbers (all forms) that are played in their sky form also on the ground
    static HashSet<int> _groundSkills = new();   // the skill numbers (all forms) that are played in their ground form also in the air
    static float _groundStageUntil;              // the "on the ground" stage condition of the player answers yes (once) until then: a fraction of a second after such a skill starts
    static float _stageUntil;                    // the "on the ground" stage condition of the player answers no (once) until then: a fraction of a second after such a skill starts
    static int _groundStageSkill;                // the skill that opened the window above (the stage check must be of the logic block of this skill)
    static int _stageSkill;                      // ... and the one that opened the sky window

    // How long the window of a fixed-form skill stays open for the first "on the ground" check of its own stage group. Measured (form-diag, one day, 652 skills): the first check came 0-49 ms after UseSkill in 651 cases
    // and at 54 ms once (a frame hitch), which a fixed 50 ms window missed (the skill went out in the wrong form). Only a check of the skill's own stage group uses the window up (StageOfSkill), so a longer window does not
    // leak to other skills; 200 ms is about four times the longest delay seen, a few frames at 20 fps, and still short enough that a skill whose stages never ask leaves nothing open for long.
    const float WindowSeconds = 0.2f;
    // A check whose block cannot be read counts as the skill's own only in the first 50 ms (the window before the measurement), so the longer window adds no leak through that path.
    const float UnreadableSeconds = 0.05f;

    static bool _spoofInFire;                    // the fire of such a skill runs now (the skill that goes out, so the condition skill D when it goes out in place of A): the game's check "may it be played in the air" says yes
    static int _checkAsked;                      // ... how many times it asked, and the first value it really gave
    static bool _checkWas;
    static System.Reflection.MethodInfo _inSkyMethod;
    static bool _airPatched;

    /// <summary>A skill of the fixed forms of "전투 개선" (the air list or the ground list).</summary>
    static bool FixedFormSkill(int id) => id > 0 && (_airSkills.Contains(id) || _groundSkills.Contains(id));

    /// <summary>Whether the player's actor state is the fall (PlayerCtrlFall): also the frame of the landing, while the character is grounded but the state has not changed yet.</summary>
    static bool PlayerFalling()
    {
        try
        {
            var current = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.CtrlComp?.CurrentCtrlBase;
            return current != null && current.TryCast<PlayerCtrlFall>() != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Whether the game says the player is in the air now (false when it cannot be read).</summary>
    static bool PlayerInSky(Hold hold)
    {
        try
        {
            var mgr = hold.Mgr ?? StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp?.SkillInputMgr;
            if (mgr == null) return false;
            _inSkyMethod ??= AccessTools.Method(typeof(ZSkillInputMgr), "playerIsInSky");
            return _inSkyMethod != null && _inSkyMethod.Invoke(mgr, null) is true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>While a skill of the air list is fired, it may be played in the air (the check that stops a skill played too low).</summary>
    static void AfterCheckSky(ref bool __result)
    {
        if (!_spoofInFire) return;
        if (_checkAsked++ == 0) _checkWas = __result;
        __result = true;
    }

    /// <summary>
    /// The fire of a skill (FirePlaySkillEvent), by the skill that really goes out: the check above is answered yes only while a skill of the air or ground list is fired. A fire inside another one (the condition skill D fired in place of A) decides
    /// again by its own skill and gives the earlier state back when it is over, also when the game throws. Runs first, so no other patch that turns the fire down skips it; independent of "연속 입력".
    /// </summary>
    static void BeforeFormFire(ZSkillInputMgr __instance, SkillControlData skillEnt, out bool __state)
    {
        __state = _spoofInFire;
        _spoofInFire = false;
        if (skillEnt == null || (_airSkills.Count == 0 && _groundSkills.Count == 0)) return; // no fixed form chosen (or "전투 개선" off): nothing is read
        if (!FixedFormSkill(RowId(skillEnt))) return;
        _spoofInFire = true;
        _checkAsked = 0;
        DevAirFire(__instance, skillEnt);
    }

    /// <summary>A finalizer: it runs whatever the fire did (also when it threw), so the low-height check is the game's own again.</summary>
    static void AfterFormFire(ZSkillInputMgr __instance, SkillControlData skillEnt, bool __result, bool __state)
    {
        if (_spoofInFire) DevAfterFireAir(__instance, skillEnt, __result);
        _spoofInFire = __state;
    }

    /// <summary>The patch of that check; put in when the setting is switched on the first time, so that nothing hooks it while it is off.</summary>
    static void PatchAir()
    {
        if (_airPatched) return;
        _airPatched = true;
        try
        {
            var harmony = new Harmony("staroverlay.skillrepeat.air");
            foreach (var type in new[] { typeof(PlayerCtrlSkill), typeof(PlayerCtrlComp) })
            {
                var check = AccessTools.Method(type, "CheckSkySkill");
                if (check != null) harmony.Patch(check, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(AfterCheckSky)));
            }
            var fire = AccessTools.Method(typeof(ZSkillInputMgr), "FirePlaySkillEvent");
            if (fire != null)
                harmony.Patch(fire, prefix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(BeforeFormFire)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(AfterFormFire)));
            try
            {
                var useSkill = AccessTools.Method(typeof(CharCtrlCompBase), "UseSkill");
                if (useSkill != null) harmony.Patch(useSkill, prefix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(BeforeCtrlUseSkill)));
                var helper = AccessTools.TypeByName("StageConditionHelper");
                var onGround = helper == null ? null : AccessTools.Method(helper, "conditionIsInGround");
                if (onGround != null) harmony.Patch(onGround, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(AfterStageOnGround)));
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("skill repeat: stage condition hook failed: " + e.Message);
            }

            PatchPlayLog();
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("skill repeat: air hooks failed: " + e.Message);
        }
    }

    /// <summary>
    /// The game really starts a skill (CharCtrlCompBase.UseSkill, a few milliseconds before its first "on the ground" check): when it is a skill of the air list, the answer "not on the ground" is open for that check. A try that the game only keeps
    /// in its input cache (a held key tries at every frame) does not get here, so the checks of the skill that is running (the landing that ends 예리한 찌르기) stay the game's own.
    /// </summary>
    static void BeforeCtrlUseSkill(CharCtrlCompBase __instance, SkillControlData __1)
    {
        if (__1 == null || (_airSkills.Count == 0 && _groundSkills.Count == 0)) return; // no fixed form chosen (or "전투 개선" off): the skill is not read
        if (!OwnCharacter(__instance)) return; // another entity's skill (a party member with the same skill) opens no window for the player
        var id = RowId(__1);
        DevFormUse(__instance, id, _airSkills.Contains(id), _groundSkills.Contains(id));
        if (_airSkills.Contains(id))
        {
            _stageUntil = Time.realtimeSinceStartup + WindowSeconds;
            _stageSkill = id;
        }
        else if (_groundSkills.Contains(id))
        {
            _groundStageUntil = Time.realtimeSinceStartup + WindowSeconds;
            _groundStageSkill = id;
        }
    }

    /// <summary>Whether the component belongs to the player's own character (false when it cannot be read).</summary>
    static bool OwnCharacter(CharCtrlCompBase comp)
    {
        try
        {
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            var host = comp?.Host;
            return player != null && host != null && host.Pointer == player.Pointer;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the stage check is of the logic block of the skill that opened the window: the stage group of a skill is its number with two digits after it (141901 of 1419). A block that cannot be read counts as a match only in the first UnreadableSeconds; a check of another block (a buff, another skill) is left alone and does not use up the window.
    /// </summary>
    static bool StageOfSkill(LogicRuntimeBlock block, int skill, float sinceUse)
    {
        try
        {
            var group = block?.BlockData?.LogicDataId ?? 0;
            if (group > 0 && skill > 0) return group / 100 == skill || group == skill;
            return sinceUse <= UnreadableSeconds; // not readable: only the early checks, as with the window before the measurement
        }
        catch (Exception)
        {
            return sinceUse <= UnreadableSeconds;
        }
    }

    /// <summary>The game's stage condition "is the entity on the ground": while a skill of the sky list starts, the answer for the player is no (once), so the skill plays its sky stages; while a skill of the ground list starts, it is yes (once), so the skill plays its ground stages.</summary>
    static void AfterStageOnGround(ZEntity __0, LogicRuntimeBlock __2, ref bool __result)
    {
        var original = __result;
        if (_stageUntil <= 0f && _groundStageUntil <= 0f)
        {
            DevFormCheck(__0, original, false, "no window"); // development build only: the call is logged for a moment after a fixed-form skill started
            return; // no fixed-form skill is starting: the game's answer stays, without asking the clock
        }

        var now = Time.realtimeSinceStartup;
        var windows = (_stageUntil > 0f && now <= _stageUntil ? "air-window open " : "") + (_groundStageUntil > 0f && now <= _groundStageUntil ? "ground-window open" : "");
        if (now > _stageUntil) _stageUntil = 0f;             // a window that ran out unused is closed, so the next checks return at once
        if (now > _groundStageUntil) _groundStageUntil = 0f;
        var toAir = __result && now <= _stageUntil;          // a sky-form skill starts: not on the ground
        var toGround = !__result && now <= _groundStageUntil; // a ground-form skill starts: on the ground
        if (!toAir && !toGround)
        {
            DevFormCheck(__0, original, false, windows.Length > 0 ? windows + " (the answer did not need a change)" : "window ran out");
            return;
        }

        try
        {
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (__0 == null || player == null || __0.Pointer != player.Pointer) return; // not the player: not logged, not a change
            var opener = toAir ? _stageSkill : _groundStageSkill;
            var sinceUse = now - ((toAir ? _stageUntil : _groundStageUntil) - WindowSeconds);
            if (!StageOfSkill(__2, opener, sinceUse))
            {
                DevFormCheck(__0, original, false, windows + " (ignored: the check is of the stage group " + (__2?.BlockData?.LogicDataId ?? 0) + ", not of skill " + opener + ")");
                return; // another block's check: the window stays for the skill's own
            }

            __result = !__result;
            if (toAir) _stageUntil = 0f; // once: the later checks of the skill (landing) are the game's own
            else _groundStageUntil = 0f;
            DevStageOnGround(toAir);
            DevFormCheck(__0, original, true, windows);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The fire of a skill is over (the log only: the low-height check is given back by AfterFormFire).</summary>
    static void AfterFire(ZSkillInputMgr __instance, SkillControlData skillEnt, ref bool __result)
    {
        DevAfterFire(skillEnt, __result);
    }
}
