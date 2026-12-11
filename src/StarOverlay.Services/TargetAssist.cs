using System.Globalization;

namespace StarOverlay.Framework;

/// <summary>
/// One enemy the targeting plugin sees: the in-game agent reads it from the game and sends it. <paramref name="Meters"/> is the distance from the player,
/// <paramref name="CenterPx"/> the distance of the enemy on the screen from the middle of the screen (in pixels; meaningless when not <paramref name="OnScreen"/>),
/// <paramref name="Current"/> the enemy the game targets now and <paramref name="Next"/> the one nearest to the middle of the screen.
/// </summary>
public sealed record TargetCandidate(long Uuid, string Name, int Level, long Hp, long MaxHp, double Meters, int CenterPx, bool OnScreen, bool Current, bool Next, long Break = 0, long MaxBreak = 0, int Kind = 0);

/// <summary>
/// The combat plugin ("전투 개선", the former "타게팅 개선"): whether it is on, its options, and the enemies the agent sees. The service sends the options to the in-game agent, which does the
/// targeting and reports the enemies; while the plugin is not loaded (<see cref="Active"/> false) the agent does nothing at all.
/// </summary>
public static class TargetAssist
{
    /// <summary>The detect distance (meters) is how near an enemy must be to be taken as the target; the release distance is how far the game keeps a target (it lets go beyond it; a boss
    /// is let go a little farther, its size is added). The detect distance is never above the release distance.</summary>
    public const int MinDetectDistance = 7;
    public const int MinReleaseDistance = 14;
    public const int MaxDetectDistance = 35;
    public const int MaxReleaseDistance = 42;
    public const int DistanceStep = 2; // both distances move in steps of 2 m from their smallest value
    public const int DefaultDetectDistance = 7;
    public const int DefaultReleaseDistance = 14;

    /// <summary>The distance of the game itself (meters), used while the area selection is off.</summary>
    public const int GameDistance = 14;

    /// <summary>How many pixels nearer to the middle of the screen another enemy must be before the centre correction leaves the current target for it (steps of <see cref="SwitchMarginStep"/>).</summary>
    public const int MinSwitchMargin = 10;
    public const int MaxSwitchMargin = 60;
    public const int SwitchMarginStep = 5;
    public const int DefaultSwitchMargin = 20;

    /// <summary>How long (milliseconds) the target is kept while the player attacks and after the last attack before the centre correction may change it.</summary>
    public const int MinHoldMs = 500;
    public const int MaxHoldMs = 5000;
    public const int HoldStepMs = 250;
    public const int DefaultHoldMs = 3000;

    /// <summary>How far above the middle of the screen the aim point is, in percent of the screen height (0 = the middle, 50 = the top edge).</summary>
    public const int MinAimHeight = 0;
    public const int MaxAimHeight = 50;
    public const int AimHeightStep = 5;
    public const int DefaultAimHeight = 10;

    /// <summary>The areas round the aim point, as a radius in pixels on a 1920x1080 screen (scaled with the screen's height): an enemy inside the acquire area is taken as the target, a
    /// target outside the release area is let go (the release area is never smaller than the acquire area).</summary>
    public const int MinAcquirePx = 50;
    public const int MaxAcquirePx = 500;
    public const int DefaultAcquirePx = 250;
    public const int MinReleasePx = 100;
    public const int MaxReleasePx = 800;
    public const int DefaultReleasePx = 400;
    public const int AreaStepPx = 10;

    private static readonly object Gate = new();
    private static bool _active;
    private static int _detectDistance = GameDistance;
    private static int _releaseDistance = GameDistance;
    private static bool _showList = true;
    private static bool _showOffscreen = true;
    private static bool _centerFix;
    private static int _switchMargin = DefaultSwitchMargin;
    private static bool _switchOnKill;
    private static int _holdMs = DefaultHoldMs;
    private static int _aimHeight = DefaultAimHeight;
    private static bool _showAim;
    private static bool _areaSelect;
    private static int _acquirePx = DefaultAcquirePx;
    private static int _releasePx = DefaultReleasePx;
    private static bool _showCircles;
    private static bool _manualAim;
    private static bool _blockGameAuto;
    private static int[] _airSkills = [];
    private static int[] _groundSkills = [];
    private static int[] _heightSkills = [];
    private static bool _noCounterFollowUp;
    private static TargetCandidate[] _candidates = [];
    private static int _holders;

    /// <summary>Raised when the plugin is switched on or off or an option changed (the agent is told).</summary>
    public static event Action? Changed;

    public static bool Active
    {
        get { lock (Gate) return _active; }
    }

    /// <summary>How far (meters) a monster may be to be picked (the game's own reach is 14 m).</summary>
    public static int DetectDistance
    {
        get { lock (Gate) return _detectDistance; }
    }

    /// <summary>How far (meters) a boss may be to be picked (the game's own reach for a boss is 28 m).</summary>
    public static int ReleaseDistance
    {
        get { lock (Gate) return _releaseDistance; }
    }

    /// <summary>Whether the agent reports the enemies it sees (for the window).</summary>
    public static bool ShowList
    {
        get { lock (Gate) return _showList; }
    }

    /// <summary>Whether the window also lists enemies that are not on the screen.</summary>
    public static bool ShowOffscreen
    {
        get { lock (Gate) return _showOffscreen; }
    }

    /// <summary>Whether the agent keeps the target on the enemy nearest to the middle of the screen (the "중앙 보정"): it looks five times a second and switches when another enemy is nearer to the centre by more than the margin.</summary>
    public static bool CenterFix
    {
        get { lock (Gate) return _centerFix; }
    }

    /// <summary>Whether the agent takes a new target at once when the current one is gone (killed, or out of reach): the enemy nearest to the aim point.</summary>
    public static bool SwitchOnKill
    {
        get { lock (Gate) return _switchOnKill; }
    }

    /// <summary>The time (milliseconds) after the last attack before the centre correction may change the target: while the player attacks the target is kept.</summary>
    public static int HoldMs
    {
        get { lock (Gate) return _holdMs; }
    }

    /// <summary>The height of the aim point above the middle of the screen (percent of the screen height).</summary>
    public static int AimHeight
    {
        get { lock (Gate) return _aimHeight; }
    }

    /// <summary>Whether the aim point is drawn on the screen (a red cross).</summary>
    public static bool ShowAim
    {
        get { lock (Gate) return _showAim; }
    }

    /// <summary>Whether enemies are taken and let go by the screen areas round the aim point (taken inside the acquire area, let go outside the release area, never while attacking).</summary>
    public static bool AreaSelect
    {
        get { lock (Gate) return _areaSelect; }
    }

    /// <summary>The radius (pixels on a 1920x1080 screen) of the area an enemy must be in to be taken as the target.</summary>
    public static int AcquirePx
    {
        get { lock (Gate) return _acquirePx; }
    }

    /// <summary>The radius (pixels on a 1920x1080 screen) of the area the target must leave to be let go.</summary>
    public static int ReleasePx
    {
        get { lock (Gate) return _releasePx; }
    }

    /// <summary>Whether the two areas are drawn as circles on the screen.</summary>
    public static bool ShowCircles
    {
        get { lock (Gate) return _showCircles; }
    }

    /// <summary>Whether the game's own lock key (the "고정" input, Tab or the wheel click by default) locks the enemy nearest to the aim point instead of the one the game picks.</summary>
    public static bool ManualAim
    {
        get { lock (Gate) return _manualAim; }
    }

    /// <summary>Whether the game's own automatic choice of a target (the one that appears when the player comes near an enemy) is switched off while the screen areas are on.</summary>
    public static bool BlockGameAuto
    {
        get { lock (Gate) return _blockGameAuto; }
    }

    /// <summary>The skills (all forms) that are played in their sky form also while the player stands on the ground.</summary>
    public static IReadOnlyList<int> AirSkills
    {
        get { lock (Gate) return _airSkills; }
    }

    /// <summary>The skills (all forms) that are played in their ground form also while the player is in the air.</summary>
    public static IReadOnlyList<int> GroundSkills
    {
        get { lock (Gate) return _groundSkills; }
    }

    /// <summary>The skills (all forms) that may be played low over the ground, their form left to the game ("높이만").</summary>
    public static IReadOnlyList<int> HeightSkills
    {
        get { lock (Gate) return _heightSkills; }
    }

    /// <summary>"공중 반격 후속 끄기": 공중 반격 ends after its hit, without the follow-up that jumps back (off by default).</summary>
    public static bool NoCounterFollowUp
    {
        get { lock (Gate) return _noCounterFollowUp; }
    }

    /// <summary>The margin (pixels) of the centre correction before it switches to an enemy nearer to the middle of the screen.</summary>
    public static int SwitchMargin
    {
        get { lock (Gate) return _switchMargin; }
    }

    /// <summary>The enemies the agent saw last (the one nearest to the middle of the screen is marked <see cref="TargetCandidate.Next"/>).</summary>
    public static IReadOnlyList<TargetCandidate> Candidates
    {
        get { lock (Gate) return _candidates; }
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
            if (!now) _candidates = [];
        }

        Changed?.Invoke();
    }

    /// <summary>Back to the start state (tests).</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            _active = false;
            _holders = 0;
            _detectDistance = GameDistance;
            _releaseDistance = GameDistance;
            _showList = true;
            _showOffscreen = true;
            _centerFix = false;
            _switchMargin = DefaultSwitchMargin;
            _switchOnKill = false;
            _holdMs = DefaultHoldMs;
            _aimHeight = DefaultAimHeight;
            _showAim = false;
            _areaSelect = false;
            _acquirePx = DefaultAcquirePx;
            _releasePx = DefaultReleasePx;
            _showCircles = false;
            _manualAim = false;
            _blockGameAuto = false;
            _airSkills = [];
            _groundSkills = [];
            _heightSkills = [];
            _noCounterFollowUp = false;
            _candidates = [];
        }
    }

    /// <summary>The value kept between the smallest and the largest and on the steps of <see cref="DistanceStep"/> counted from the smallest (a step that would pass the largest goes one step back).</summary>
    private static int SnapDistance(int value, int min, int max)
    {
        var snapped = min + (int)Math.Round((Math.Clamp(value, min, max) - min) / (double)DistanceStep, MidpointRounding.AwayFromZero) * DistanceStep;
        return snapped > max ? snapped - DistanceStep : snapped;
    }

    /// <summary>
    /// Sets the options of the settings window (the release distance is kept between <see cref="MinReleaseDistance"/> and <see cref="MaxReleaseDistance"/>, the detect distance between
    /// <see cref="MinDetectDistance"/> and the release distance); the agent is told when one changed.
    /// </summary>
    public static void SetOptions(int detectDistance, int releaseDistance, bool showList, bool showOffscreen, bool centerFix = false, int switchMargin = DefaultSwitchMargin, bool switchOnKill = false, int holdMs = DefaultHoldMs, int aimHeight = DefaultAimHeight, bool showAim = false, bool areaSelect = false, int acquirePx = DefaultAcquirePx, int releasePx = DefaultReleasePx, bool showCircles = false, bool manualAim = false, bool blockGameAuto = false)
    {
        // The area selection is the main switch: its distances, its areas and everything that works with the aim point (the centre correction, the switch on a kill, the lock key,
        // the aim point and its circles, the game's own choice) only count while it is on. Only the list of the enemies around is independent of it.
        var hold = Math.Clamp((int)Math.Round(holdMs / (double)HoldStepMs) * HoldStepMs, MinHoldMs, MaxHoldMs);
        var aim = areaSelect ? Math.Clamp((int)Math.Round(aimHeight / (double)AimHeightStep) * AimHeightStep, MinAimHeight, MaxAimHeight) : DefaultAimHeight;
        var acquire = Math.Clamp((int)Math.Round(acquirePx / (double)AreaStepPx) * AreaStepPx, MinAcquirePx, MaxAcquirePx);
        var release = Math.Max(Math.Clamp((int)Math.Round(releasePx / (double)AreaStepPx) * AreaStepPx, MinReleasePx, MaxReleasePx), acquire);
        var margin = Math.Clamp((int)Math.Round(switchMargin / (double)SwitchMarginStep) * SwitchMarginStep, MinSwitchMargin, MaxSwitchMargin);
        var releaseDist = areaSelect ? SnapDistance(releaseDistance, MinReleaseDistance, MaxReleaseDistance) : GameDistance;
        var detect = areaSelect ? SnapDistance(detectDistance, MinDetectDistance, Math.Min(MaxDetectDistance, releaseDist)) : GameDistance;
        centerFix &= areaSelect;
        switchOnKill &= areaSelect;
        showAim &= areaSelect;
        showCircles &= areaSelect;
        manualAim &= areaSelect;
        blockGameAuto &= areaSelect;
        lock (Gate)
        {
            if (_detectDistance == detect && _releaseDistance == releaseDist && _showList == showList && _showOffscreen == showOffscreen && _centerFix == centerFix && _switchMargin == margin && _switchOnKill == switchOnKill && _holdMs == hold && _aimHeight == aim && _showAim == showAim && _areaSelect == areaSelect && _acquirePx == acquire && _releasePx == release && _showCircles == showCircles && _manualAim == manualAim && _blockGameAuto == blockGameAuto) return;
            _detectDistance = detect;
            _releaseDistance = releaseDist;
            _showList = showList;
            _showOffscreen = showOffscreen;
            _centerFix = centerFix;
            _switchMargin = margin;
            _switchOnKill = switchOnKill;
            _holdMs = hold;
            _aimHeight = aim;
            _showAim = showAim;
            _areaSelect = areaSelect;
            _acquirePx = acquire;
            _releasePx = release;
            _showCircles = showCircles;
            _manualAim = manualAim;
            _blockGameAuto = blockGameAuto;
            if (!showList) _candidates = [];
        }

        Changed?.Invoke();
    }

    /// <summary>Sets the skills played in a fixed form, sky ("땅에서도 공중") or ground ("공중에서도 땅"); the agent is told when one changed. Ids above zero, each once. (The conditional rules moved to "연속 입력": <see cref="SkillRepeat.SetRules"/>.)</summary>
    public static void SetSkillForms(IEnumerable<int>? airSkills, IEnumerable<int>? groundSkills, IEnumerable<int>? heightSkills = null)
    {
        var air = (airSkills ?? []).Where(id => id > 0).Distinct().OrderBy(id => id).ToArray();
        var ground = (groundSkills ?? []).Where(id => id > 0).Distinct().OrderBy(id => id).ToArray();
        var height = (heightSkills ?? []).Where(id => id > 0).Distinct().OrderBy(id => id).ToArray();
        lock (Gate)
        {
            if (_airSkills.SequenceEqual(air) && _groundSkills.SequenceEqual(ground) && _heightSkills.SequenceEqual(height)) return;
            _airSkills = air;
            _groundSkills = ground;
            _heightSkills = height;
        }

        Changed?.Invoke();
    }

    /// <summary>Sets "공중 반격 후속 끄기"; the agent is told when it changed.</summary>
    public static void SetNoCounterFollowUp(bool on)
    {
        lock (Gate)
        {
            if (_noCounterFollowUp == on) return;
            _noCounterFollowUp = on;
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// The enemies the agent reported, one per line: "uuid|name|level|hp|maxHp|metersTimes10|centerPx|flags" (flags: o on the screen, c the game's current target, n the one nearest to the
    /// middle of the screen). Lines that cannot be read are dropped; an empty text means no enemy.
    /// </summary>
    public static void SetCandidates(string? text)
    {
        var list = new List<TargetCandidate>();
        foreach (var line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = line.Split('|');
            if (part.Length < 8) continue;
            if (!long.TryParse(part[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uuid)) continue;
            _ = int.TryParse(part[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var level);
            _ = long.TryParse(part[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hp);
            _ = long.TryParse(part[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxHp);
            _ = int.TryParse(part[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tenths);
            _ = int.TryParse(part[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var center);
            long brk = 0, maxBrk = 0;
            var kind = 0;
            if (part.Length >= 11) _ = int.TryParse(part[10], NumberStyles.Integer, CultureInfo.InvariantCulture, out kind);
            if (part.Length >= 10)
            {
                _ = long.TryParse(part[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out brk);
                _ = long.TryParse(part[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out maxBrk);
            }

            list.Add(new TargetCandidate(uuid, part[1], level, hp, maxHp, tenths / 10.0, center, part[7].Contains('o'), part[7].Contains('c'), part[7].Contains('n'), brk, maxBrk, Math.Clamp(kind, 0, 2)));
        }

        lock (Gate) _candidates = list.ToArray();
    }
}
