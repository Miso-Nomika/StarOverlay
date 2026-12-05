namespace StarOverlay.Framework;

/// <summary>
/// The skills the player chose to keep firing while their key is held (plugin "연속 입력"), and the skills pressed lately (the candidates
/// to choose from). The service sends the choice to the in-game agent, which does the repeating.
/// </summary>
public static class SkillRepeat
{
    public const int MinInterval = 50;
    public const int MaxInterval = 500;
    public const int DefaultInterval = 100;
    public const int MinEarlyMs = 50;
    public const int MaxEarlyMs = 500;
    public const int EarlyStepMs = 50;
    public const int DefaultEarlyMs = 500;

    private static readonly object Gate = new();
    private static int[] _skills = [];
    private static int _interval = DefaultInterval;
    private static bool _early = true;
    private static int _earlyMs = DefaultEarlyMs;
    private static bool _active;
    private static readonly Dictionary<int, long> Pressed = [];

    /// <summary>Raised when the chosen skills or the interval changed (also with an empty list: the agent stops at once).</summary>
    public static event Action? Changed;

    /// <summary>The plugin is loaded: the agent watches the skill keys (and reports the skills pressed). Off: it does nothing at all.</summary>
    public static bool Active
    {
        get { lock (Gate) return _active; }
    }

    /// <summary>
    /// A plugin that is loaded switches this on, one that is unloaded switches it off. The service builds the plugins of a new host before it lets the old host go
    /// (switching any plugin on or off does that), so the old and the new instance of the same plugin are both there for a moment: the plugin counts as on
    /// while at least one instance holds it.
    /// </summary>
    public static void SetActive(bool active)
    {
        lock (Gate)
        {
            _holders = Math.Max(0, _holders + (active ? 1 : -1));
            var now = _holders > 0;
            if (_active == now) return;
            _active = now;
        }

        Changed?.Invoke();
    }

    private static int _holders;

    public static IReadOnlyList<int> Skills
    {
        get { lock (Gate) return _skills; }
    }

    public static int IntervalMs
    {
        get { lock (Gate) return _interval; }
    }

    /// <summary>The pre-input is on: a repeat the game turned down is tried again at the next frame (on by default).</summary>
    public static bool Early
    {
        get { lock (Gate) return _early; }
    }

    /// <summary>How long (milliseconds) after each input of the repeat (one every interval) the pre-input tries again at every frame; every input starts it again, so a time as long as the interval keeps it going.</summary>
    public static int EarlyMs
    {
        get { lock (Gate) return _earlyMs; }
    }

    /// <summary>Sets the chosen skills (ids above zero, each once), the repeat interval (kept between 50 and 500 ms) and the pre-input (with how long it tries).</summary>
    public static void Set(IEnumerable<int> skillIds, int intervalMs, bool early = true, int earlyMs = DefaultEarlyMs)
    {
        var skills = skillIds.Where(id => id > 0).Distinct().OrderBy(id => id).ToArray();
        var interval = Math.Clamp(intervalMs, MinInterval, MaxInterval);
        var window = Math.Clamp(earlyMs, MinEarlyMs, MaxEarlyMs);
        lock (Gate)
        {
            if (_skills.SequenceEqual(skills) && _interval == interval && _early == early && _earlyMs == window) return;
            _skills = skills;
            _interval = interval;
            _early = early;
            _earlyMs = window;
        }

        Changed?.Invoke();
    }

    private static string[] _rules = [];
    private static string[] _buffRules = [];

    /// <summary>The conditional rules of skills ("조건부 발동"), each "D:a1,a2,...": while the condition skill D shows in a slot and can be used, a press of skill A (one of the ids) goes out as D.</summary>
    public static IReadOnlyList<string> Rules
    {
        get { lock (Gate) return _rules; }
    }

    /// <summary>The conditional rules of buffs, each "B:N:d1,d2:a1,a2,...": while the player's own character has the buff B with at least N stacks, a press of skill A (one of the ids) goes out as the first skill D (in their order) that can be used.</summary>
    public static IReadOnlyList<string> BuffRules
    {
        get { lock (Gate) return _buffRules; }
    }

    /// <summary>Sets the conditional rules (skill rules and buff rules, in their order); the agent is told when they changed.</summary>
    public static void SetRules(IEnumerable<string>? rules, IEnumerable<string>? buffRules)
    {
        var skill = (rules ?? []).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        var buff = (buffRules ?? []).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        lock (Gate)
        {
            if (_rules.SequenceEqual(skill) && _buffRules.SequenceEqual(buff)) return;
            _rules = skill;
            _buffRules = buff;
        }

        Changed?.Invoke();
    }

    /// <summary>The agent saw this skill pressed.</summary>
    public static void NotePressed(int skillId, long nowMs)
    {
        if (skillId <= 0) return;
        lock (Gate) Pressed[skillId] = nowMs;
    }

    /// <summary>The skills pressed within the last <paramref name="maxAgeMs"/> ms, the latest first.</summary>
    public static IReadOnlyList<(int Skill, long Seen)> RecentlyPressed(long nowMs, long maxAgeMs)
    {
        lock (Gate)
        {
            return Pressed.Where(pair => nowMs - pair.Value <= maxAgeMs).OrderByDescending(pair => pair.Value).Select(pair => (pair.Key, pair.Value)).ToArray();
        }
    }

    /// <summary>Forgets the skills pressed (the spec changed: they are no skills of the new one). Nothing that was set (the skills to repeat, the rules) is touched.</summary>
    public static void ClearPressed()
    {
        lock (Gate) Pressed.Clear();
    }

    /// <summary>For tests: forget everything.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            _skills = [];
            _interval = DefaultInterval;
            _early = true;
            _earlyMs = DefaultEarlyMs;
            _active = false;
            _holders = 0;
            _rules = [];
            _buffRules = [];
            Pressed.Clear();
        }
    }
}
