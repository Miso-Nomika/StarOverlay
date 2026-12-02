using System;
using LuaInterface;
using UnityEngine;

namespace StarOverlay.Ingame.Ui;

/// <summary>The game's screens are written in Lua. This runs a short piece of Lua in the game's own Lua state (to call one of the game's functions).</summary>
static class GameLua
{
    static bool _ready;
    static float _nextCheck;

    /// <summary>
    /// True once the game's Lua is up, which is after the game has made its own managers (its resource loader, its texts). Nothing of ours may ask the game for a picture
    /// before that: a picture request makes the game's loader on the spot, and the game then finds it "duplicated" while it starts and stops at "시스템 초기화중".
    /// Looked at twice a second until it is true.
    /// </summary>
    internal static bool Ready
    {
        get
        {
            if (_ready) return true;
            var now = Time.realtimeSinceStartup;
            if (now < _nextCheck) return false;
            _nextCheck = now + 0.5f;
            try
            {
                _ready = LuaClient.GetMainState() != null;
            }
            catch (Exception)
            {
            }

            return _ready;
        }
    }

    /// <summary>Runs the script in the game's main Lua state and gives back what it returns (a string; empty when it returns nothing). Throws when the game's Lua is not up or the script fails.</summary>
    internal static string Query(string script)
    {
        var state = LuaClient.GetMainState() ?? throw new InvalidOperationException("the game's Lua is not up");
        return state.DoString<string>(script, "StarOverlay") ?? "";
    }

    /// <summary>Runs the script in the game's main Lua state. Throws when the game's Lua is not up or the script fails.</summary>
    internal static void Execute(string script)
    {
        var state = LuaClient.GetMainState() ?? throw new InvalidOperationException("the game's Lua is not up");
        state.DoString(script, "StarOverlay");
    }
}
