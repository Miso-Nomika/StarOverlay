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

    // A buff the server adds to the player is seen when it comes (a postfix of BuffComp.OnAddBuff, which only compares a pointer), so a rule by a buff that it meets is tried in that frame and not
    // at the next try of the interval: the condition skill can still go out in the air (measured: 공중 반격 ended at the buff, the try 100 ms later was 0.3 m over the ground, where the game takes
    // the press into its cache but plays it only after the landing).
    static IntPtr _playerBuffs;      // the player's BuffComp, looked up once a second while a key with a rule by a buff is held
    static float _playerBuffsAt = -10f;
    static volatile bool _buffAdded; // a buff was added to the player since the last frame

    static void AfterBuffAdded(BuffComp __instance)
    {
        if (_playerBuffs != IntPtr.Zero && __instance != null && __instance.Pointer == _playerBuffs) _buffAdded = true;
    }

    /// <summary>Every frame while a key repeats: whether a buff added to the player just now meets a rule by a buff of the held skill (it did not before). Reads the buffs only in a frame a buff came.</summary>
    static bool BuffRuleJustMet(Hold top, float now)
    {
        if (!_buffRules) return false;
        if (now - _playerBuffsAt >= 1f)
        {
            _playerBuffsAt = now;
            try
            {
                _playerBuffs = Player()?.BuffComp?.Pointer ?? IntPtr.Zero;
            }
            catch (Exception)
            {
                _playerBuffs = IntPtr.Zero;
            }
        }

        if (!_buffAdded) return false;
        _buffAdded = false;
        var met = false;
        foreach (var rule in _rules)
        {
            if (rule.Buff <= 0 || (top.Skill > 0 && !rule.A.Contains(top.Skill))) continue;
            var now2 = BuffStacks(rule.Buff) >= rule.Stacks;
            if (now2 && !rule.Met) met = true;
            rule.Met = now2;
        }

        return met;
    }

    /// <summary>
    /// How many stacks of the buff (its table id) the player's own character has at this moment: 0 when it does not have it (or it cannot be read). Read from the game's own buff list of the character
    /// (BuffComp, the list the game keeps from the server's buff messages), so it is current at the very press; the stacks are the Layer of the buff entry (a buff without stacks counts as 1), and
    /// of several entries of the same buff the largest counts.
    /// </summary>
    static int BuffStacks(int buffId)
    {
        if (!_inTick) return ReadBuffStacks(buffId);
        if (!BuffsOfTick.TryGetValue(buffId, out var stacks)) BuffsOfTick[buffId] = stacks = ReadBuffStacks(buffId);
        return stacks;
    }

    // Inside one Tick the list of the buffs cannot change (the server's messages are handled elsewhere), so each buff is read once there, whatever the number of rules that ask for it
    static bool _inTick;
    static readonly Dictionary<int, int> BuffsOfTick = new();

    static int ReadBuffStacks(int buffId)
    {
        var best = 0;
        try
        {
            if (!StarOverlay.Ingame.Ui.GameLua.Ready) return 0;
            var list = Player()?.BuffComp?.buffList_;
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
