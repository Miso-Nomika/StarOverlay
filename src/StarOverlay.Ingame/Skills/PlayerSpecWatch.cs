using System;
using HarmonyLib;
using Panda.ZGame;
using StarOverlay.Ingame.Protocol;
using StarOverlay.Ingame.Ui;
using UnityEngine;

namespace StarOverlay.Ingame.Skills;

/// <summary>
/// Tells the service the player's own class and spec ("자동 프리셋"). Works whatever plugin is on. The game says a class or spec changed (ZSkillShow.onProfessionChanged, a hook that sees
/// every entity's show, so it only starts a new read), and the value itself is read from the game's Lua view models: once as soon as the game's Lua is up (tried again every 5 s until
/// the game knows the class), then rarely as a safety net. Only a changed value is sent, plus once again when the service asks for the state again (<see cref="Resend"/>).
/// </summary>
static class PlayerSpecWatch
{
    const float FirstRetry = 1f;   // until the spec was read (right after the login the game gives it a few seconds late)
    const float SafetyPoll = 2f;   // afterwards: a change of spec calls no hook (measured), and one read takes about 0.1-0.3 ms
    const string ReadScript = @"
local function try(f, ...)
  local ok, v = pcall(f, ...)
  if ok then return v end
  return 'err'
end
local pv = package.loaded['ui.view_model.profession_vm']
local tv = package.loaded['ui.view_model.talent_skill_vm']
local p = pv and try(function() return pv:GetCurProfession() end)
local t = tv and try(function() return tv.GetCurTalentTagId() end)
local s = (tv and type(p) == 'number') and try(function() return tv.GetCurProfessionTalentStage(p) end)
return tostring(p) .. '|' .. tostring(t) .. '|' .. tostring(s)";

    static bool _hooked;
    static float _nextPoll;
    static float _checkAt1;
    static float _checkAt2;
    static string _last;       // the last key read ("<class>:<spec>")
    static bool _resend;
#if DEV_TOOLS
    static string _lastRaw;    // development build: the last raw read that was logged
#endif
    static float _resendAt;

    /// <summary>The service asked for the state again (e.g. after a reconnect): the last value is sent once more.</summary>
    internal static void Resend()
    {
        _resend = true;
    }

    internal static void Tick(PipeLink link)
    {
        if (link == null || !GameLua.Ready) return;
        var now = Time.realtimeSinceStartup;
        if (!_hooked)
        {
            _hooked = true;
            Hook();
        }

        var due = now >= _nextPoll;
        if (_checkAt1 > 0f && now >= _checkAt1) { _checkAt1 = 0f; due = true; }
        if (_checkAt2 > 0f && now >= _checkAt2) { _checkAt2 = 0f; due = true; }
        if (due)
        {
            _nextPoll = now + (_last == null ? FirstRetry : SafetyPoll);
            var key = Read();
            if (key != null && key != _last)
            {
                _last = key;
                Send(link, key);
                _resend = false;
            }
        }

        if (_resend && _last != null && now >= _resendAt)
        {
            _resend = false;
            _resendAt = now + 2f;
            Send(link, _last);
        }
    }

    static void Send(PipeLink link, string key)
    {
        link.Send(new Envelope { T = MessageType.Cmd, Cmd = new CommandDto { Window = "player-spec", Action = CommandAction.PlayerSpec, Key = key } });
        StickerCache.Diag($"spec: sent {key}{(char)10}");
    }

    /// <summary>The game's current class and spec as "class:spec", null when the class is not known (yet). The raw values are written to the development log.</summary>
    static string Read()
    {
        string raw;
#if DEV_TOOLS
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        try
        {
            raw = GameLua.Query(ReadScript);
        }
        catch (Exception e)
        {
            StickerCache.Diag($"spec: Lua read failed: {e.Message}{(char)10}");
            return null;
        }

#if DEV_TOOLS
        var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (raw != _lastRaw) StickerCache.Diag($"spec: Lua read (profession | GetCurTalentTagId | GetCurProfessionTalentStage) = {raw} in {ms:0.000} ms{(char)10}"); // only a changed value: it is read every 2 s
        _lastRaw = raw;
#endif
        var parts = raw.Split('|');
        if (parts.Length < 3 || !Number(parts[0], out var profession) || profession <= 0) return null;
        // the spec: GetCurProfessionTalentStage (measured: 107 질풍, 108 난무, the talent ids PartyJobs knows); 0 while the game gives none (right after the login)
        // a class without its spec yet (the game fills the spec a few seconds after the login) is no answer: the presets are per spec, so it is read again in a second
        if (!Number(parts[2], out var talent) || talent <= 0) return null;
        return profession + ":" + talent;
    }

    static bool Number(string text, out int value)
    {
        value = 0;
        if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)) return false;
        value = (int)number;
        return true;
    }

    static void Hook()
    {
        try
        {
            var method = AccessTools.Method(typeof(ZSkillShow), "onProfessionChanged");
            if (method == null)
            {
                Plugin.L.LogWarning("player spec: onProfessionChanged was not found");
                return;
            }

            new Harmony("staroverlay.playerspec").Patch(method, postfix: new HarmonyMethod(typeof(PlayerSpecWatch), nameof(AfterProfessionChanged)));
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("player spec: hook failed: " + e.Message);
        }
    }

    // ZSkillShow belongs to no entity that can be told here, so the arguments are not trusted: the change only makes the player's own value be read again (now, and once more a moment later)
    static void AfterProfessionChanged(int __0, int __1)
    {
        StickerCache.Diag($"spec: onProfessionChanged(professionId {__0}, talentID {__1}){(char)10}");
        var now = Time.realtimeSinceStartup;
        _checkAt1 = now + 0.3f;
        _checkAt2 = now + 3f;
    }
}
