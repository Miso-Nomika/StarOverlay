namespace StarOverlay.Game.Ingame;

/// <summary>
/// When the service of one game ends. The game's process names are the same for every folder, so while another game runs they say nothing about this one: once the agent of this game was connected, its
/// connection decides. If the service ended although its game still runs, the agent starts it again within seconds (Ingame/Service.cs).
/// </summary>
public sealed class AgentLifetime(long now)
{
    /// <summary>No agent and no game of any folder.</summary>
    public const long IdleMs = 3_000;

    /// <summary>The agent was connected and does not come back, though some game runs (an agent that lost its pipe tries again every 2 to 4 seconds).</summary>
    public const long LostMs = 10_000;

    private long _wanted = now;    // the last moment there was an agent or a game
    private long _connected = now; // the last moment the agent was connected

    /// <param name="connected">The agent is connected now.</param>
    /// <param name="wasConnected">It was connected at least once since the service started (before that the game may still be starting).</param>
    /// <param name="gameRuns">A game process of any folder runs; asked only when no agent is connected.</param>
    /// <param name="at">A clock in milliseconds that only goes on (Environment.TickCount64).</param>
    public bool IsOver(bool connected, bool wasConnected, Func<bool> gameRuns, long at)
    {
        if (connected)
        {
            _wanted = _connected = at;
            return false;
        }

        if (wasConnected && at - _connected >= LostMs) return true;
        if (gameRuns())
        {
            _wanted = at;
            return false;
        }

        return at - _wanted >= IdleMs;
    }
}
