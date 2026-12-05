namespace StarOverlay.Framework;

/// <summary>
/// The per-spec settings of one plugin ("자동 프리셋"): the setting keys it was given are stored as <c>key@preset</c> (e.g. "items@질풍") where the preset is the
/// player's spec (<see cref="PlayerSpec.Current"/>). While the spec is not known yet the preset used last ("spec-last") is kept; with none the plain keys are used (what the plugin did before).
/// The first preset takes over the plain keys, so nothing a player had set up is lost; every other spec seen for the first time starts empty. Reading and writing go through <see cref="Read"/> and <see cref="Write"/>;
/// every other key passes through unchanged.
/// </summary>
public sealed class SpecPresets(IPluginSettings settings, params string[] keys)
{
    public const string LastKey = "spec-last";

    private readonly object _gate = new();
    private string? _preset; // null: not resolved yet

    /// <summary>The preset in use ("" = none: the plain keys).</summary>
    public string Preset
    {
        get { lock (_gate) return _preset ?? ""; }
    }

    /// <summary>The key a setting is stored under for a preset.</summary>
    public static string KeyFor(string key, string preset) => preset.Length == 0 ? key : key + "@" + preset;

    /// <summary>"자동 프리셋: 질풍", or "자동 프리셋: 확인 전" while the spec is not known.</summary>
    public static string Describe() => "자동 프리셋: " + (PlayerSpec.Current.Length > 0 ? PlayerSpec.Current : "확인 전");

    /// <summary>The value of a setting: for a per-spec key that of the preset in use.</summary>
    public string? Read(string key) => settings.Get(Resolve(key));

    /// <summary>Stores a setting: a per-spec key under the preset in use.</summary>
    public void Write(string key, string value) => settings.Set(Resolve(key), value);

    private string Resolve(string key)
    {
        lock (_gate) return _preset is { Length: > 0 } preset && keys.Contains(key) ? KeyFor(key, preset) : key;
    }

    /// <summary>
    /// Takes the preset that is due now (the spec when known, else the last one used, else none) into use; a preset with no value for one of the keys gets the value that was in use before.
    /// Returns true when the preset in use changed.
    /// </summary>
    public bool Refresh()
    {
        lock (_gate)
        {
            var last = settings.Get(LastKey) ?? "";
            var next = PlayerSpec.Current.Length > 0 ? PlayerSpec.Current : last;
            if (next == _preset) return false;
            var before = _preset ?? last; // the first time: what was used when the plugin last ran
            if (next.Length > 0)
            {
                foreach (var key in keys)
                {
                    var target = KeyFor(key, next);
                    if (!string.IsNullOrWhiteSpace(settings.Get(target))) continue;
                    // the first preset ever takes over the plain keys (the setup from before the presets), also after a preset that was no spec (a class alone, kept by an
                    // earlier development build); every other spec seen for the first time starts empty
                    string? from = null;
                    if (before.Length == 0) from = settings.Get(key);
                    else if (before != next && !PartyJobs.IsSpec(before))
                    {
                        from = settings.Get(KeyFor(key, before));
                        if (string.IsNullOrWhiteSpace(from)) from = settings.Get(key);
                    }

                    if (!string.IsNullOrWhiteSpace(from)) settings.Set(target, from);
                }

                if (next != last) settings.Set(LastKey, next);
            }

            var changed = (_preset ?? "") != next;
            _preset = next;
            return changed;
        }
    }
}
