namespace StarOverlay.Framework;

/// <summary>
/// The skills the player pressed lately, as the in-game agent saw them: the candidates of "연속 입력" (its list of skills) and of "전투 개선" (its skills of a fixed form).
/// The agent reports them while either plugin is on. Emptied when the spec changes (<see cref="PlayerSpec"/>).
/// </summary>
public static class RecentSkills
{
    private static readonly object Gate = new();
    private static readonly Dictionary<int, long> Pressed = [];

    /// <summary>The agent saw this skill pressed.</summary>
    public static void Note(int skillId, long nowMs)
    {
        if (skillId <= 0) return;
        lock (Gate) Pressed[skillId] = nowMs;
    }

    /// <summary>The skills pressed within the last <paramref name="maxAgeMs"/> ms, the latest first.</summary>
    public static IReadOnlyList<(int Skill, long Seen)> Recent(long nowMs, long maxAgeMs)
    {
        lock (Gate)
        {
            return Pressed.Where(pair => nowMs - pair.Value <= maxAgeMs).OrderByDescending(pair => pair.Value).Select(pair => (pair.Key, pair.Value)).ToArray();
        }
    }

    /// <summary>Forgets the skills pressed (the spec changed: they are no skills of the new one).</summary>
    public static void Clear()
    {
        lock (Gate) Pressed.Clear();
    }

    /// <summary>For tests: forget everything.</summary>
    public static void Reset() => Clear();
}
