using StarOverlay.Core.Model;
using StarOverlay.Core.Platform;

namespace StarOverlay.Core.Mods;

public static class ModLayout
{
    public const string RootFolder = "bpsr";

    public static string Root(string gameDirectory) => Path.Combine(gameDirectory, RootFolder);




    public static string PluginsDirectory(string gameDirectory) => Path.Combine(Root(gameDirectory), "plugins");

    /// <summary>Activated plugins that are switched off in the game (still listed in the system window).</summary>
    public static string DisabledDirectory(string gameDirectory) => Path.Combine(Root(gameDirectory), "plugins-disabled");

    /// <summary>Deactivated plugins ("비활성화"): not loaded and not listed anywhere in the game, so they cost no memory.</summary>
    public static string InactiveDirectory(string gameDirectory) => Path.Combine(Root(gameDirectory), "plugins-inactive");

    public static bool IsInsideRoot(string gameDirectory, string candidate)
    {
        if (!AbsolutePath.TryNormalize(gameDirectory, out var game, out _)) return false;
        if (!AbsolutePath.TryNormalize(candidate, out var full, out _)) return false;
        var root = Path.Combine(game, RootFolder);
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var comparison = HostPlatform.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(prefix, comparison);
    }
}
