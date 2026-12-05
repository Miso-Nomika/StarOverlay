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
    static volatile bool _noCounterFollowUp;     // "공중 반격 후속 끄기": the follow-up of 공중 반격 (stage 3 of 141901) is not chosen
    static bool _counterPatched;
    const int CounterStages = 141901;            // 공중 반격's stage group
    const int CounterFollowUpStage = 3;          // its follow-up (the jump back), set by the step that checks 용기 and another resource

    /// <summary>"공중 반격 후속 끄기": the stage step "set the next stage" (StageBehaveFuncHelper.behaveSetNextStageIdx); put in when the option is switched on the first time (nothing hooks it before), afterwards it returns at once while the option or "전투 개선" is off.</summary>
    static void PatchCounter()
    {
        if (_counterPatched) return;
        _counterPatched = true;
        try
        {
            var helper = AccessTools.TypeByName("StageBehaveFuncHelper");
            var step = helper == null ? null : AccessTools.Method(helper, "behaveSetNextStageIdx");
            if (step == null)
            {
                Plugin.L.LogWarning("skill repeat: the next-stage step of 공중 반격 was not found");
                return;
            }

            new Harmony("staroverlay.combat.counter").Patch(step, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(AfterCounterNextStage)));
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("skill repeat: counter hook failed: " + e.Message);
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
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (__0 == null || player == null || __0.Pointer != player.Pointer) return;
            data.NextStageIdx = -1;
            DevCounterFollowUpOff();
        }
        catch (Exception)
        {
        }
    }
}
