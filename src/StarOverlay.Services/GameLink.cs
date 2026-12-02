namespace StarOverlay.Framework;

/// <summary>One game request on its way to the in-game agent: <paramref name="Id"/> matches the answer.</summary>
public sealed record GameCall(int Id, string PluginId, string Name, string Args);

/// <summary>
/// The game requests of the plugins (<see cref="IGameCommands"/>) and their answers. The service of the game attaches the way out to the agent
/// (<see cref="Attach"/>) and hands each answer back (<see cref="Complete"/>); every request ends with a result, never an exception: not connected,
/// no answer in time, the connection lost or the plugin unloaded all end it as failed.
/// </summary>
public static class GameLink
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    public const string NotConnected = "게임에 연결되어 있지 않습니다";
    public const string TimedOut = "시간 초과";
    public const string Cancelled = "취소됨";
    public const string Disconnected = "게임 연결이 끊겼습니다";

    private static readonly object Gate = new();
    private static readonly Dictionary<int, Waiting> Pending = [];
    private static Func<GameCall, bool>? _send;
    private static int _nextId;

    private sealed class Waiting(object owner)
    {
        public object Owner { get; } = owner;

        public TaskCompletionSource<GameResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource? Timer { get; set; }
    }

    /// <summary>The way out to the agent of the connected game: false when the request could not be sent.</summary>
    public static void Attach(Func<GameCall, bool> send)
    {
        lock (Gate) _send = send;
    }

    /// <summary>The service stops: only its own way out is taken away.</summary>
    public static void Detach(Func<GameCall, bool> send)
    {
        lock (Gate)
            if (_send is not null && _send.Equals(send)) _send = null;
    }

    /// <summary>Requests that are waiting for their answer (tests).</summary>
    public static int PendingCount
    {
        get { lock (Gate) return Pending.Count; }
    }

    /// <summary>Sends one request; <paramref name="owner"/> is who may cancel it (<see cref="CancelOwner"/>, the context of a plugin).</summary>
    public static Task<GameResult> Request(object owner, string pluginId, string name, string? args, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return Task.FromResult(new GameResult(false, "조작 이름이 비어 있습니다"));
        var waiting = new Waiting(owner);
        Func<GameCall, bool>? send;
        int id;
        lock (Gate)
        {
            send = _send;
            if (send is null) return Task.FromResult(new GameResult(false, NotConnected));
            id = ++_nextId;
            if (id <= 0) id = _nextId = 1;
            Pending[id] = waiting;
        }

        var timer = new CancellationTokenSource(timeout ?? DefaultTimeout);
        waiting.Timer = timer;
        timer.Token.Register(() => Finish(id, new GameResult(false, TimedOut), false));
        bool sent;
        try
        {
            sent = send(new GameCall(id, pluginId ?? "", name, args ?? ""));
        }
        catch (Exception)
        {
            sent = false;
        }

        if (!sent) Finish(id, new GameResult(false, NotConnected));
        return waiting.Done.Task;
    }

    /// <summary>The agent's answer to request <paramref name="id"/>; false when nobody waits for it (any more).</summary>
    public static bool Complete(int id, bool ok, string? result) => Finish(id, new GameResult(ok, result ?? ""));

    /// <summary>The plugin was unloaded: its waiting requests end as cancelled, a later answer is dropped.</summary>
    public static int CancelOwner(object owner)
    {
        int[] ids;
        lock (Gate) ids = Pending.Where(item => ReferenceEquals(item.Value.Owner, owner)).Select(item => item.Key).ToArray();
        foreach (var id in ids) Finish(id, new GameResult(false, Cancelled));
        return ids.Length;
    }

    /// <summary>The connection to the agent was lost: every waiting request ends as failed.</summary>
    public static void FailAll(string why)
    {
        int[] ids;
        lock (Gate) ids = Pending.Keys.ToArray();
        foreach (var id in ids) Finish(id, new GameResult(false, why));
    }

    private static bool Finish(int id, GameResult result, bool stopTimer = true)
    {
        Waiting? waiting;
        lock (Gate)
        {
            if (!Pending.Remove(id, out waiting)) return false;
        }

        if (stopTimer)
        {
            try { waiting.Timer?.Dispose(); }
            catch (Exception) { /* the timer is gone either way */ }
        }

        waiting.Done.TrySetResult(result);
        return true;
    }

    /// <summary>For tests: forget every request and the way out.</summary>
    public static void Reset()
    {
        FailAll(Cancelled);
        lock (Gate) _send = null;
    }
}
