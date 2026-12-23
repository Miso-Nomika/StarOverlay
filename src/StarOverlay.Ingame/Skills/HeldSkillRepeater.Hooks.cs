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

    const string PressHooks = "staroverlay.skillrepeat", BuffHook = "staroverlay.skillrepeat.buff";
    static bool _buffPatched;

    /// <summary>Takes the press hooks out again (neither "연속 입력" nor the report of the presses is on).</summary>
    static void Unhook()
    {
        _patched = false;
        Unpatch(PressHooks);
    }

    /// <summary>
    /// The hook of the buffs the server adds (BuffComp.OnAddBuff, called for every entity): in only while "연속 입력" is on and has a rule by a buff, so a big fight costs nothing without one. Without it the rules
    /// by a buff are tried at the next try of the interval, as before.
    /// </summary>
    static void SetBuffHook(bool on)
    {
        if (on == _buffPatched) return;
        _buffPatched = on;
        _buffAdded = false;
        if (!on)
        {
            Unpatch(BuffHook);
            return;
        }

        try
        {
            var harmony = new Harmony(BuffHook);
            var addBuff = AccessTools.Method(typeof(BuffComp), "OnAddBuff");
            if (addBuff != null) harmony.Patch(addBuff, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(AfterBuffAdded)));
        }
        catch (Exception e)
        {
            Trouble("buff hook failed: " + e.Message);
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
            Trouble("taking out " + id + " failed: " + e.Message);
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
