using System;
using System.Collections.Generic;
using System.Text;
using StarOverlay.Ingame.Protocol;
using StarOverlay.Ingame.Ui;

namespace StarOverlay.Ingame;

/// <summary>
/// The named game operations plugins may ask for (the call message; the Framework's IGameCommands). One table: a new operation is one line here and the
/// game details stay in the agent, so a plugin keeps its name when the game changes. Runs on the game's main thread (AgentBehaviour.Update) and answers
/// every call with call-result (same id); a failure never reaches the game.
/// </summary>
static class GameCommands
{
    const int MaxResult = 1_000_000; // characters of an answer (a pipe line takes a few MB)

    static readonly Dictionary<string, Func<CallDto, (bool Ok, string Result)>> Table = new()
    {
        ["lua"] = call => RunLua(call.PluginId, call.Args),
        ["preset.apply"] = call => Answer(Presets.PresetBridge.Switch(call.Args)),
        ["party.accept"] = call => Answer(Party.PartyBridge.Deal(true, call.Args)),
        ["party.reject"] = call => Answer(Party.PartyBridge.Deal(false, call.Args)),
        ["trade.start"] = call => Trade.TradeBridge.Start(call.Args),
        ["trade.poll"] = call => Trade.TradeBridge.Poll(call.Args),
        ["map.open-position"] = call => OpenPosition(call.Args),
        ["collect.look"] = _ => Collect.CollectBridge.Look(),
        ["collect.open"] = call => Collect.CollectBridge.Open(call.Args),
        ["collect.result"] = call => Collect.CollectBridge.Result(call.Args),
        ["collect.states"] = _ => Collect.CollectBridge.States(),
        ["collect.avail"] = call => Collect.CollectBridge.Available(call.Args),
    };

    internal static void Run(CallDto call, PipeLink link)
    {
        (bool Ok, string Result) answer;
        try
        {
            answer = Table.TryGetValue(call.Name ?? "", out var handler) ? handler(call) : (false, "알 수 없는 조작: " + call.Name);
        }
        catch (Exception e)
        {
            answer = (false, e.Message);
        }

        var result = answer.Result ?? "";
        if (result.Length > MaxResult) result = result.Substring(0, MaxResult);
        link?.Send(new Envelope { T = MessageType.CallResult, CallResult = new CallResultDto { Id = call.Id, Ok = answer.Ok, Result = result } });
    }

    /// <summary>The answer of a bridge: "ok" is a success, anything else ("changed", "failed") a failure with that word.</summary>
    static (bool, string) Answer(string word) => (word == "ok", word ?? "failed");

    /// <summary>
    /// Runs a plugin's Lua in the game's main Lua state, only once the game's Lua is up. The code is loaded as one chunk (so it may return anything) and its
    /// return value comes back through tostring (nothing = empty); a syntax or run error comes back as a failure with the Lua message.
    /// </summary>
    static (bool, string) RunLua(string pluginId, string code)
    {
        if (!GameLua.Ready) return (false, "게임 Lua가 아직 준비되지 않았습니다");
        if (string.IsNullOrWhiteSpace(code)) return (true, "");
        var level = 1;
        while (code.Contains("]" + new string('=', level) + "]")) level++;
        var eq = new string('=', level);
        var script = new StringBuilder()
            .Append("local chunk, err = (loadstring or load)([").Append(eq).Append("[\n").Append(code).Append("\n]").Append(eq).Append("], '=").Append(ChunkName(pluginId)).Append("')\n")
            .Append("if not chunk then error(err, 0) end\n")
            .Append("local result = chunk()\n")
            .Append("if result == nil then return '' end\n")
            .Append("return tostring(result)\n")
            .ToString();
        try
        {
            return (true, GameLua.Query(script));
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }

    /// <summary>The name a Lua error of the plugin carries: its id, only letters, digits, dot, hyphen and underscore (it is written into a Lua string).</summary>
    static string ChunkName(string pluginId)
    {
        var sb = new StringBuilder("plugin:");
        foreach (var c in pluginId ?? "")
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '.' or '-' or '_') sb.Append(c);
        return sb.ToString();
    }

    /// <summary>"channel|message id|n-th position of the message": the game's map opens at a position shared in chat.</summary>
    static (bool, string) OpenPosition(string args)
    {
        var parts = (args ?? "").Split('|');
        if (parts.Length < 3 || !long.TryParse(parts[1], out var msgId) || !int.TryParse(parts[2], out var ordinal)) return (false, "형식: 채널|메시지 id|순번");
        return ItemLink.OpenShared(parts[0], msgId, ordinal, master: false) ? (true, "ok") : (false, "failed");
    }
}
