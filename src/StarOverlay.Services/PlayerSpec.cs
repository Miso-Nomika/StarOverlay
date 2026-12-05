namespace StarOverlay.Framework;

/// <summary>
/// The player's own class and spec as the in-game agent read it from the game (e.g. "질풍"): the plugins keep their per-spec settings (buff tracker items, skill repeat
/// skills and rules, ground/sky forms) under this key and switch to them by themselves when it changes ("자동 프리셋"). Empty while it is not known yet; a plugin then keeps the
/// spec it used last.
/// </summary>
public static class PlayerSpec
{
    private static readonly object Gate = new();
    private static string _current = "";

    /// <summary>The key of the player's spec now ("질풍"), "" while it is not known.</summary>
    public static string Current
    {
        get { lock (Gate) return _current; }
    }

    /// <summary>Raised (on the caller's thread) when <see cref="Current"/> changes to another non-empty key.</summary>
    public static event Action? Changed;

    /// <summary>The agent read the player's class and spec from the game (talent id 0: the spec is not known, only the class).</summary>
    public static void Set(int professionId, int talentId) => Set(Key(professionId, talentId));

    /// <summary>Sets the key itself (an empty key is ignored: the last known spec stays).</summary>
    public static void Set(string key)
    {
        if (string.IsNullOrEmpty(key)) return;
        bool another;
        lock (Gate)
        {
            if (key == _current) return;
            another = _current.Length > 0; // from one spec to another (not the first time one is known)
            _current = key;
        }

        // the press memory of the skills knows no spec: what was pressed as the spec before is dropped here, before anyone hears of the change (the plugins read it when they are told)
        if (another) SkillRepeat.ClearPressed();
        Changed?.Invoke();
    }

    /// <summary>The spec alone ("질풍", by <see cref="PartyJobs"/>; a number it does not know is no spec): the presets are per spec, not per class. "" while the spec is not known (the class alone does not count).</summary>
    public static string Key(int professionId, int talentId)
    {
        // only a known spec: while the spec is being changed the game gives another number for a moment (measured: 106 between 108 난무 and 107 질풍), which is no preset
        if (professionId <= 0 || talentId <= 0) return "";
        return PartyJobs.Spec(talentId);
    }

    /// <summary>For tests: back to "not known".</summary>
    public static void Reset()
    {
        lock (Gate) _current = "";
    }
}
