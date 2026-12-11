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
            // shared with CombatForms (its prefix runs first, Priority.First; see there): this prefix may fire a condition skill in place of the skill and skip the original
            Hook(harmony, typeof(ZSkillInputMgr), "FirePlaySkillEvent", nameof(BeforeFire));
            Hook(harmony, typeof(ZSkillInputMgr), "updateSlotPress", nameof(BeforeSlotPress));
            Hook(harmony, typeof(ZSkillInputMgr), "cacheInput", nameof(BeforeRelease));
            Plugin.L.LogInfo("skill repeat: hooks are in");
        }
        catch (Exception e)
        {
            Fail("hooks failed: " + e.Message);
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
