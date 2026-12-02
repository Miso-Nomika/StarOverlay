using System;
using System.Collections.Generic;
using UnityEngine;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// The players the user blocked in the game, by character id. The game keeps them in its chat data (chat_main_data:GetBlackList(), a list of character
/// ids, the same list its IsInBlack check reads) and keeps no message of a blocked player in any of its chat channels; our chat window hides their lines
/// the same way. Read again every second while the chat window is drawn, so a block or unblock shows at once (also on lines already shown).
/// </summary>
static class GameBlockList
{
    const float ReadEvery = 1f;

    const string Script = @"
local Z = _G.Z
if not Z or not Z.DataMgr then return '' end
local data = Z.DataMgr.Get('chat_main_data')
local list = data and data:GetBlackList()
if not list then return '' end
local ids = {}
for _, id in pairs(list) do ids[#ids + 1] = string.format('%d', id) end
return table.concat(ids, ',')
";

    static HashSet<long> _ids = new();
    static string _last = "";
    static float _next;

    /// <summary>Changes whenever the list changes (the chat window then draws its lines again).</summary>
    public static int Version { get; private set; }

    public static bool Contains(long charId) => charId != 0 && _ids.Contains(charId);

    /// <summary>Reads the game's list (at most once a second). Nothing changes while the game's Lua is not up.</summary>
    public static void Tick()
    {
        if (Time.realtimeSinceStartup < _next) return;
        _next = Time.realtimeSinceStartup + ReadEvery;
        if (!GameLua.Ready) return; // the game's Lua is not up yet: nothing is asked
        string text;
        try
        {
            text = GameLua.Query(Script);
        }
        catch (Exception)
        {
            return;
        }

        if (text == _last) return;
        _last = text;
        _ids = Parse(text);
        Version++;
    }

    /// <summary>"70044243,123" → the ids; anything that is not a number is left out.</summary>
    internal static HashSet<long> Parse(string text)
    {
        var ids = new HashSet<long>();
        foreach (var part in (text ?? "").Split(','))
            if (long.TryParse(part.Trim(), out var id) && id != 0) ids.Add(id);
        return ids;
    }
}
