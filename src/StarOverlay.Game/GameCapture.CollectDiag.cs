using Zproto;

namespace StarOverlay.Game;

/// <summary>
/// Development builds only, while the packet viewer is on (scene-diag.txt in %LOCALAPPDATA%\StarOverlay): what decides when a fight ends (lines "fight") and what tells the death of a player
/// (lines "life"). The lines "party" of GameCapture.TeamDiag.cs go to the same file. Each kind has a limit of its own.
/// </summary>
public sealed partial class GameCapture
{
#if DEV_TOOLS
    static int _fightTraceLines;
    string _bossesLeft = "";
#endif

    /// <summary>What decides when a fight ends (bosses coming, going, dying, and the end itself), with a limit of its own.</summary>
    [System.Diagnostics.Conditional("DEV_TOOLS")]
    void TraceFight(string text)
    {
#if DEV_TOOLS
        if (!StarOverlay.Framework.PacketDebug.Active || _fightTraceLines >= 4000) return;
        _fightTraceLines++;
        WriteScene($"fight scene={_sceneId} {text}");
#endif
    }

    [System.Diagnostics.Conditional("DEV_TOOLS")]
    void TraceBoss(string what, long uuid, Monster monster, long before = -1)
    {
#if DEV_TOOLS
        if (!StarOverlay.Framework.PacketDebug.Active || !_bosses.Contains(monster.Id)) return;
        TraceFight($"boss {monster.Id} uuid {uuid} {what} (health {monster.Hp}{(before >= 0 ? " before " + before : "")} of {monster.MaxHp}, lowest {monster.Lowest:P0}, seenAlive={monster.SeenAlive} dead={monster.Dead} closed={monster.Closed})");
#endif
    }

    /// <summary>A kill that does not end the fight: the bosses that are still there, with their last health (written when the list changes).</summary>
    [System.Diagnostics.Conditional("DEV_TOOLS")]
    void TraceBossesLeft()
    {
#if DEV_TOOLS
        if (!StarOverlay.Framework.PacketDebug.Active) return;
        var left = _monsters.Where(pair => pair.Value is { SeenAlive: true, Dead: false, Gone: false } && _bosses.Contains(pair.Value.Id)).ToList();
        var ids = string.Join(",", left.Select(pair => pair.Key));
        if (_bossesLeft == ids) return;
        _bossesLeft = ids;
        TraceFight("a boss is dead, the end waits for " + string.Join(", ", left.Select(pair => $"{pair.Value.Id} uuid {pair.Key} health {pair.Value.Hp}")));
#endif
    }

    /// <summary>
    /// What tells that a player is dead or alive again, in the order it comes: the health, the state and the killing hit around a death (nothing about a living player), with a limit of its own.
    /// People are told apart by a hash of this run.
    /// </summary>
    partial void TraceLife(long uuid, Fighter fighter, string what, long value, bool before);

#if DEV_TOOLS
    int _lifeTraceLines;
    static readonly byte[] LifeSalt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);

    static string Anonymous(long charId) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([.. LifeSalt, .. BitConverter.GetBytes(charId)]), 0, 4);

    partial void TraceLife(long uuid, Fighter fighter, string what, long value, bool before)
    {
        if (!before && !fighter.Dead || !StarOverlay.Framework.PacketDebug.Active || _lifeTraceLines >= 2000) return;
        _lifeTraceLines++;
        var text = what switch
        {
            "state" => ((EActorState)value).ToString(),
            "gone" => ((EDisappearType)value).ToString(),
            _ => value.ToString(),
        };
        WriteScene($"life scene={_sceneId} {Anonymous(uuid >> 16)}{(uuid == _self ? " (me)" : "")} {what} {text}: dead {before} -> {fighter.Dead} (last state {fighter.State})");
    }

    /// <summary>The file the lines go to (tests use one of their own).</summary>
    static string SceneTraceFile { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay", "scene-diag.txt");

    static void WriteScene(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SceneTraceFile)!);
            using var file = new FileStream(SceneTraceFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
            file.Write(bytes, 0, bytes.Length);
        }
        catch (Exception)
        {
        }
    }
#endif
}
