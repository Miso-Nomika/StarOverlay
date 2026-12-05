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
    static void Patch()
    {
        _patched = true;
        try
        {
            var harmony = new Harmony("staroverlay.skillrepeat");
            Hook(harmony, typeof(PlayerInputController), "processAttacksPressed", nameof(BeforeKeyDown), nameof(AfterKeyDown));
            Hook(harmony, typeof(PlayerInputController), "processAttacksReleased", nameof(BeforeKeyUp));
            Hook(harmony, typeof(ZSkillInputMgr), "FirePlaySkillEvent", nameof(BeforeFire), nameof(AfterFire));
            Hook(harmony, typeof(ZSkillInputMgr), "updateSlotPress", nameof(BeforeSlotPress));
            Hook(harmony, typeof(ZSkillInputMgr), "cacheInput", nameof(BeforeRelease));
            Plugin.L.LogInfo("skill repeat: hooks are in");
        }
        catch (Exception e)
        {
            Fail("hooks failed: " + e.Message);
            return;
        }

        try
        {
            // whether a repeat really starts the skill (the game's control plays it), not only takes the press into its input cache; without this hook the repeat works as before
            var useSkill = AccessTools.Method(typeof(CharCtrlCompBase), "UseSkill");
            if (useSkill != null)
            {
                var harmony = new Harmony("staroverlay.skillrepeat.start");
                harmony.Patch(useSkill, prefix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(NoteSkillStart)));
                _startHooked = true;
                // a UseSkill alone is no start: the skill starts when its first stage is entered (measured: in the same call, a millisecond after UseSkill). A UseSkill without a stage
                // (seen when the switch from the fall was forced) did not play the skill. Without this hook UseSkill counts, as before.
                var stageEnter = AccessTools.Method(typeof(CtrlSkillComp), "onStageEnter");
                if (stageEnter != null)
                {
                    harmony.Patch(stageEnter, prefix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(NoteStageEnter)));
                    _stageHooked = true;
                }
            }
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("skill repeat: skill start hook failed: " + e.Message);
        }
    }

    static bool _startHooked;    // the hook that sees a skill really start is in
    static bool _stageHooked;    // ... and the one that sees its first stage entered
    static bool _repeatUsed;     // set while our own repeat is made: the game's control called UseSkill
    static bool _repeatStaged;   // ... and the player's skill entered a stage
    static float _usedAt;        // when our own repeat last called UseSkill without a stage in the same call
    static bool _lateStage;      // a stage of the player's skill was entered shortly after such a UseSkill (outside our call): the skill did start
    static int _repeatSkill;     // the skill the game found for our own repeat (set in its fire)
    static int _airWaitTries;    // repeats in a row the game took into its input cache while the player was in the air, without starting the skill

    /// <summary>Whether our own repeat really started the skill: its first stage was entered (or, without the stage hook, UseSkill was called).</summary>
    static bool RepeatStarted => _stageHooked ? _repeatStaged : _repeatUsed;

    static void NoteSkillStart()
    {
        if (_repeating) _repeatUsed = true;
    }

    static void NoteStageEnter(CtrlSkillComp __instance)
    {
        try
        {
            if (_repeating)
            {
                _repeatStaged = true;
                return;
            }

            if (_usedAt <= 0f || Time.realtimeSinceStartup - _usedAt > 0.1f) return;
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (player != null && __instance?.Host != null && __instance.Host.Pointer == player.Pointer) _lateStage = true;
        }
        catch (Exception)
        {
        }
    }

    static void Hook(Harmony harmony, Type type, string method, string prefix, string postfix = null)
    {
        var original = AccessTools.Method(type, method) ?? throw new InvalidOperationException(type.Name + "." + method + " not found");
        harmony.Patch(original,
            prefix: new HarmonyMethod(typeof(HeldSkillRepeater), prefix),
            postfix: postfix == null ? null : new HarmonyMethod(typeof(HeldSkillRepeater), postfix));
    }
}
