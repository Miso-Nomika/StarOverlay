using System;
using System.Collections.Generic;
using HarmonyLib;
using Panda.ZGame;
using StarOverlay.Ingame.Protocol;
using UnityEngine;
using static StarOverlay.Ingame.Skills.SkillGame;

namespace StarOverlay.Ingame.Skills;

/// <summary>
/// The skill parts of the plugin "전투 개선" (its targeting is TargetAssistBridge): the skills played in a fixed form ("땅/공중 형태": 공중, 땅, 높이만) and "공중 반격 후속 끄기".
/// Independent of "연속 입력" (HeldSkillRepeater): each hook is put in when its setting is switched on the first time and afterwards only reads the state set here.
/// <para>
/// Shared hook: ZSkillInputMgr.FirePlaySkillEvent is also hooked by "연속 입력" (its prefix may fire a condition skill D in place of A, a FirePlaySkillEvent inside the first one, and skip the original).
/// <see cref="BeforeFormFire"/> runs first (Priority.First), so it decides by the skill A that was asked even when that prefix skips the original, and the inner fire of D runs it again by D;
/// each fire keeps the state of the fire around it (__state) and <see cref="AfterFormFire"/> (a finalizer) gives it back, also when the game throws.
/// </para>
/// </summary>
static partial class CombatForms
{
    static readonly object Gate = new();
    static bool _active;                         // the plugin "전투 개선" is on

    static HashSet<int> _airSkills = new();      // the skill numbers (all forms) that are played in their sky form also on the ground
    static HashSet<int> _groundSkills = new();   // the skill numbers (all forms) that are played in their ground form also in the air
    static HashSet<int> _heightSkills = new();   // "높이만": the skill numbers (all forms) that may be played low over the ground; their form stays the game's own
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
    static bool _firePatched;                    // the hooks of the fire (CheckSkySkill, FirePlaySkillEvent): in only while a list has a skill
    static bool _stagePatched;                   // the hooks of the start (UseSkill, conditionIsInGround, called for every entity): in only while the air or the ground list has a skill

    static volatile bool _noCounterFollowUp;     // "공중 반격 후속 끄기": the follow-up of 공중 반격 (stage 3 of 141901) is not chosen
    static bool _counterPatched;
    const int CounterStages = 141901;            // 공중 반격's stage group
    const int CounterFollowUpStage = 3;          // its follow-up (the jump back), set by the step that checks 용기 and another resource

    // the development build's logs live in CombatForms.Dev.cs; without it these calls are not in the program
    static partial void DevFormUse(int id, bool air, bool ground);
    // what DevFormCheck saw (the text is made in CombatForms.Dev.cs, only while the packet viewer is on)
    const int CheckNoWindow = 0, CheckRanOut = 1, CheckNoChange = 2, CheckOtherBlock = 3, CheckChanged = 4;
    static partial void DevFormCheck(ZEntity entity, bool original, int what, bool airOpen = false, bool groundOpen = false, LogicRuntimeBlock block = null, int opener = 0);
    static partial void DevStageOnGround(bool toAir);
    static partial void DevAirFire();
    static partial void DevCounterFollowUpOff();

    /// <summary>Development build: the low-height check is answered yes now (inside the fire of a skill of the lists).</summary>
    internal static bool SpoofInFire => _spoofInFire;

    /// <summary>
    /// The service told whether "전투 개선" is on, its skills of a fixed form and its options (called on the game's main thread). A hook is in only while what it serves is on (a list with a skill, the
    /// option); it is taken out again when that goes off, so the game's calls (some of them for every entity) cost nothing then.
    /// </summary>
    public static void Apply(TargetDto dto)
    {
        lock (Gate)
        {
            _active = dto.Active;
            _airSkills = _active ? new HashSet<int>(dto.AirSkills ?? new List<int>()) : new HashSet<int>();
            _groundSkills = _active ? new HashSet<int>(dto.GroundSkills ?? new List<int>()) : new HashSet<int>();
            _heightSkills = _active ? new HashSet<int>(dto.HeightSkills ?? new List<int>()) : new HashSet<int>();
            SetFireHooks(_airSkills.Count > 0 || _groundSkills.Count > 0 || _heightSkills.Count > 0);
            SetStageHooks(_airSkills.Count > 0 || _groundSkills.Count > 0);
            _noCounterFollowUp = _active && dto.NoCounterFollowUp;
            SetCounterHook(_noCounterFollowUp);
        }
    }

    /// <summary>A skill of the fixed forms (the air list or the ground list).</summary>
    static bool FixedFormSkill(int id) => id > 0 && (_airSkills.Contains(id) || _groundSkills.Contains(id));

    /// <summary>A skill whose low-height check is passed while it is fired: a skill of a fixed form, or one of "높이만".</summary>
    static bool LowHeightSkill(int id) => FixedFormSkill(id) || (id > 0 && _heightSkills.Contains(id));

    // ---- 땅/공중 형태 ----

    const string FireHooks = "staroverlay.combat.forms", StageHooks = "staroverlay.combat.stages", CounterHook = "staroverlay.combat.counter";

    /// <summary>The hooks of the fire of a skill (the low-height check): put in when a list gets its first skill, taken out when all lists are empty.</summary>
    static void SetFireHooks(bool on)
    {
        if (on == _firePatched) return;
        _firePatched = on;
        if (!on)
        {
            Unpatch(FireHooks);
            _spoofInFire = false;
            return;
        }

        try
        {
            var harmony = new Harmony(FireHooks);
            foreach (var type in new[] { typeof(PlayerCtrlSkill), typeof(PlayerCtrlComp) })
            {
                var check = AccessTools.Method(type, "CheckSkySkill");
                if (check != null) harmony.Patch(check, postfix: new HarmonyMethod(typeof(CombatForms), nameof(AfterCheckSky)));
            }
            var fire = AccessTools.Method(typeof(ZSkillInputMgr), "FirePlaySkillEvent");
            if (fire != null)
                harmony.Patch(fire, prefix: new HarmonyMethod(typeof(CombatForms), nameof(BeforeFormFire)) { priority = Priority.First }, // before the prefix of "연속 입력" (see the class summary)
                    finalizer: new HarmonyMethod(typeof(CombatForms), nameof(AfterFormFire)));
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("combat: form hooks failed: " + e.Message);
        }
    }

    /// <summary>The hooks of the start of a skill and of the stage condition "on the ground" (both called for every entity): in only while the air or the ground list has a skill.</summary>
    static void SetStageHooks(bool on)
    {
        if (on == _stagePatched) return;
        _stagePatched = on;
        if (!on)
        {
            Unpatch(StageHooks);
            _stageUntil = _groundStageUntil = 0f;
            return;
        }

        try
        {
            var harmony = new Harmony(StageHooks);
            var useSkill = AccessTools.Method(typeof(CharCtrlCompBase), "UseSkill");
            if (useSkill != null) harmony.Patch(useSkill, prefix: new HarmonyMethod(typeof(CombatForms), nameof(BeforeCtrlUseSkill)));
            var helper = AccessTools.TypeByName("StageConditionHelper");
            var onGround = helper == null ? null : AccessTools.Method(helper, "conditionIsInGround");
            // Priority.First: the development play log's postfix of the same call (Priority.Last) sees the answer after this change
            if (onGround != null) harmony.Patch(onGround, postfix: new HarmonyMethod(typeof(CombatForms), nameof(AfterStageOnGround)) { priority = Priority.First });
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("combat: stage condition hook failed: " + e.Message);
        }
    }

    static void Unpatch(string id)
    {
        try
        {
            new Harmony(id).UnpatchSelf();
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("combat: taking out " + id + " failed: " + e.Message);
        }
    }

    /// <summary>While a skill of the lists is fired, it may be played in the air (the check that stops a skill played too low).</summary>
    static void AfterCheckSky(ref bool __result)
    {
        if (_spoofInFire) __result = true;
    }

    /// <summary>
    /// The fire of a skill (FirePlaySkillEvent), by the skill that really goes out: the check above is answered yes only while a skill of the lists is fired. A fire inside another one (the condition skill D of "연속 입력" fired in place
    /// of A) decides again by its own skill and gives the earlier state back when it is over (see the class summary).
    /// </summary>
    static void BeforeFormFire(SkillControlData skillEnt, out bool __state)
    {
        __state = _spoofInFire;
        _spoofInFire = false;
        if (skillEnt == null || (_airSkills.Count == 0 && _groundSkills.Count == 0 && _heightSkills.Count == 0)) return; // no skill chosen (or "전투 개선" off): nothing is read
        if (!LowHeightSkill(RowId(skillEnt))) return;
        _spoofInFire = true;
        DevAirFire();
    }

    /// <summary>A finalizer: it runs whatever the fire did (also when it threw), so the low-height check is the game's own again (or that of the fire around this one).</summary>
    static void AfterFormFire(bool __state)
    {
        _spoofInFire = __state;
    }

    /// <summary>
    /// The game really starts a skill (CharCtrlCompBase.UseSkill, a few milliseconds before its first "on the ground" check): when it is a skill of the air list, the answer "not on the ground" is open for that check. A try that the game only keeps
    /// in its input cache (a held key tries at every frame) does not get here, so the checks of the skill that is running (the landing that ends 예리한 찌르기) stay the game's own.
    /// </summary>
    static void BeforeCtrlUseSkill(CharCtrlCompBase __instance, SkillControlData __1)
    {
        if (__1 == null || (_airSkills.Count == 0 && _groundSkills.Count == 0)) return; // no fixed form chosen (or "전투 개선" off): the skill is not read
        if (!IsPlayer(__instance?.Host)) return; // another entity's skill (a party member with the same skill) opens no window for the player
        var id = RowId(__1);
        DevFormUse(id, _airSkills.Contains(id), _groundSkills.Contains(id));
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
            DevFormCheck(__0, original, CheckNoWindow); // development build only: the call is logged for a moment after a fixed-form skill started
            return; // no fixed-form skill is starting: the game's answer stays, without asking the clock
        }

        var now = Time.realtimeSinceStartup;
        var airOpen = _stageUntil > 0f && now <= _stageUntil;           // the windows as they were at this call (for the development log)
        var groundOpen = _groundStageUntil > 0f && now <= _groundStageUntil;
        if (now > _stageUntil) _stageUntil = 0f;             // a window that ran out unused is closed, so the next checks return at once
        if (now > _groundStageUntil) _groundStageUntil = 0f;
        var toAir = __result && now <= _stageUntil;          // a sky-form skill starts: not on the ground
        var toGround = !__result && now <= _groundStageUntil; // a ground-form skill starts: on the ground
        if (!toAir && !toGround)
        {
            DevFormCheck(__0, original, airOpen || groundOpen ? CheckNoChange : CheckRanOut, airOpen, groundOpen);
            return;
        }

        try
        {
            if (!IsPlayer(__0)) return; // not the player: not logged, not a change
            var opener = toAir ? _stageSkill : _groundStageSkill;
            var sinceUse = now - ((toAir ? _stageUntil : _groundStageUntil) - WindowSeconds);
            if (!StageOfSkill(__2, opener, sinceUse))
            {
                DevFormCheck(__0, original, CheckOtherBlock, airOpen, groundOpen, __2, opener);
                return; // another block's check: the window stays for the skill's own
            }

            __result = !__result;
            if (toAir) _stageUntil = 0f; // once: the later checks of the skill (landing) are the game's own
            else _groundStageUntil = 0f;
            DevStageOnGround(toAir);
            DevFormCheck(__0, original, CheckChanged, airOpen, groundOpen);
        }
        catch (Exception)
        {
        }
    }

    // ---- 공중 반격 후속 끄기 ----

    /// <summary>"공중 반격 후속 끄기": the stage step "set the next stage" (StageBehaveFuncHelper.behaveSetNextStageIdx, called for every entity); in only while the option (and "전투 개선") is on.</summary>
    static void SetCounterHook(bool on)
    {
        if (on == _counterPatched) return;
        _counterPatched = on;
        if (!on)
        {
            Unpatch(CounterHook);
            return;
        }

        try
        {
            var helper = AccessTools.TypeByName("StageBehaveFuncHelper");
            var step = helper == null ? null : AccessTools.Method(helper, "behaveSetNextStageIdx");
            if (step == null)
            {
                Plugin.L.LogWarning("combat: the next-stage step of 공중 반격 was not found");
                return;
            }

            new Harmony(CounterHook).Patch(step, postfix: new HarmonyMethod(typeof(CombatForms), nameof(AfterCounterNextStage)));
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("combat: counter hook failed: " + e.Message);
        }
    }

    /// <summary>
    /// The stage step of 공중 반격 (141901) that picks its follow-up: while 용기 or another resource is enough (the game's own conditions, left as they are) it sets the next stage to 3 (the jump back), else to -1 and the skill ends.
    /// With "공중 반격 후속 끄기" on, a next stage 3 of the player's own 141901 block becomes -1 right after the game set it, so the skill ends at that moment (its StopStage step follows as before); the table itself, any other
    /// skill, entity or value stays the game's own.
    /// </summary>
    static void AfterCounterNextStage(ZEntity __0, LogicRuntimeBlock __2)
    {
        if (!_noCounterFollowUp) return;
        try
        {
            var data = __2?.BlockData;
            if (data == null || data.NextStageIdx != CounterFollowUpStage || data.LogicDataId != CounterStages) return;
            if (!IsPlayer(__0)) return;
            data.NextStageIdx = -1;
            DevCounterFollowUpOff();
        }
        catch (Exception)
        {
        }
    }
}
