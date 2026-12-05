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
    /// <summary>
    /// The rules by a buff, each "B:N:d1,d2:a1,a2": the buff B, the stacks N it must have at least, the skills D in the order they are tried, and the skills A.
    /// </summary>
    static List<Rule> ParseBuffRules(List<string> lines)
    {
        var rules = new List<Rule>();
        foreach (var line in lines ?? new List<string>())
        {
            var parts = (line ?? "").Split(':');
            if (parts.Length != 4) continue;
            if (!int.TryParse(parts[0], out var buff) || buff <= 0) continue;
            if (!int.TryParse(parts[1], out var stacks) || stacks < 1) continue;
            var parsed = ParseRules(new List<string> { parts[2] + ":" + parts[3] });
            if (parsed.Count == 0) continue;
            parsed[0].Buff = buff;
            parsed[0].Stacks = stacks;
            rules.Add(parsed[0]);
        }

        return rules;
    }

    /// <summary>
    /// How many stacks of the buff (its table id) the player's own character has at this moment: 0 when it does not have it (or it cannot be read). Read from the game's own buff list of the character
    /// (BuffComp, the list the game keeps from the server's buff messages), so it is current at the very press; the stacks are the Layer of the buff entry (a buff without stacks counts as 1), and
    /// of several entries of the same buff the largest counts.
    /// </summary>
    static int BuffStacks(int buffId)
    {
        var best = 0;
        try
        {
            if (!StarOverlay.Ingame.Ui.GameLua.Ready) return 0;
            var list = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.BuffComp?.buffList_;
            if (list == null) return 0;
            var count = list.Count;
            for (var i = 0; i < count; i++)
            {
                var item = list[i];
                if (item != null && item.BuffBaseId == buffId) best = Math.Max(best, Math.Max(1, item.Layer));
            }
        }
        catch (Exception)
        {
        }

        return best;
    }
}
