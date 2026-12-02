using StarOverlay.Core.Model;

namespace StarOverlay.Core.Mods;

/// <summary>
/// A plugin folder. <paramref name="Active"/> false is a deactivated plugin (folder <c>plugins-inactive</c>): not loaded and not listed in the game. An activated plugin is
/// <paramref name="Enabled"/> (on, folder <c>plugins</c>) or not (off in the system window, folder <c>plugins-disabled</c>).
/// </summary>
public sealed record PluginFolder(string Id, bool Enabled, IReadOnlyList<string> Dlls, bool Active = true);

public enum PluginFolderError
{
    GameDirectoryMissing,
    InvalidId,
    SourceMissing,
    NotDll,
    AlreadyExists,
    Missing,
}

public static class PluginFolders
{
    /// <summary>The activated plugins (what the game lists and loads): the ones that are on and the ones that are off. Deactivated plugins are not in it.</summary>
    public static IReadOnlyList<PluginFolder> List(string gameDirectory)
    {
        var found = new List<PluginFolder>();
        AddRange(found, ModLayout.PluginsDirectory(gameDirectory), enabled: true);
        AddRange(found, ModLayout.DisabledDirectory(gameDirectory), enabled: false);
        return found;
    }

    /// <summary>The activated plugins and the deactivated ones (for the installer).</summary>
    public static IReadOnlyList<PluginFolder> ListAll(string gameDirectory)
    {
        var found = new List<PluginFolder>(List(gameDirectory));
        AddRange(found, ModLayout.InactiveDirectory(gameDirectory), enabled: false, active: false);
        return found;
    }

    /// <summary>Where the folder of this plugin is.</summary>
    public static string PathOf(string gameDirectory, PluginFolder folder) =>
        Path.Combine(!folder.Active ? ModLayout.InactiveDirectory(gameDirectory) : folder.Enabled ? ModLayout.PluginsDirectory(gameDirectory) : ModLayout.DisabledDirectory(gameDirectory), folder.Id);

    /// <summary>
    /// Deactivates (the folder goes to <c>plugins-inactive</c>, from wherever it is: on or off) or activates (it comes back as an activated plugin that is on). A deactivated
    /// plugin is not loaded and not listed in the game; the game uses it again after the next start.
    /// </summary>
    public static bool TrySetActive(string gameDirectory, string pluginId, bool active, out PluginFolderError error)
    {
        if (!ModId.TryParse(pluginId, out var id))
        {
            error = PluginFolderError.InvalidId;
            return false;
        }

        var source = active
            ? InactiveFolder(gameDirectory, id.Value)
            : Folder(gameDirectory, id.Value, enabled: true) ?? Folder(gameDirectory, id.Value, enabled: false);
        if (source is null)
        {
            error = PluginFolderError.Missing;
            return false;
        }

        var destinationRoot = active ? ModLayout.PluginsDirectory(gameDirectory) : ModLayout.InactiveDirectory(gameDirectory);
        var destination = Path.Combine(destinationRoot, id.Value);
        if (Directory.Exists(destination))
        {
            error = PluginFolderError.AlreadyExists;
            return false;
        }

        Directory.CreateDirectory(destinationRoot);
        Directory.Move(source, destination);
        error = default;
        return true;
    }

    public static bool TryImport(string gameDirectory, string? pluginId, string dllSource, out PluginFolderError error)
    {
        if (!Directory.Exists(gameDirectory))
        {
            error = PluginFolderError.GameDirectoryMissing;
            return false;
        }

        if (!ModId.TryParse(pluginId, out var id))
        {
            error = PluginFolderError.InvalidId;
            return false;
        }

        if (!File.Exists(dllSource))
        {
            error = PluginFolderError.SourceMissing;
            return false;
        }

        var fileName = Path.GetFileName(dllSource);
        if (!fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            error = PluginFolderError.NotDll;
            return false;
        }

        if (Folder(gameDirectory, id.Value, enabled: false) is not null)
        {
            error = PluginFolderError.AlreadyExists;
            return false;
        }

        var destinationDir = Path.Combine(ModLayout.PluginsDirectory(gameDirectory), id.Value);
        Directory.CreateDirectory(destinationDir);
        var destination = Path.Combine(destinationDir, fileName);
        if (!ModLayout.IsInsideRoot(gameDirectory, destination))
        {
            error = PluginFolderError.InvalidId;
            return false;
        }

        File.Copy(dllSource, destination, overwrite: true);
        PluginLibrary.MirrorAssets(Path.GetDirectoryName(dllSource), destinationDir);
        error = default;
        return true;
    }

    public static bool TrySetEnabled(string gameDirectory, string pluginId, bool enabled, out PluginFolderError error)
    {
        if (!ModId.TryParse(pluginId, out var id))
        {
            error = PluginFolderError.InvalidId;
            return false;
        }

        var source = Folder(gameDirectory, id.Value, enabled: !enabled);
        if (source is null)
        {
            error = PluginFolderError.Missing;
            return false;
        }

        var destinationRoot = enabled ? ModLayout.PluginsDirectory(gameDirectory) : ModLayout.DisabledDirectory(gameDirectory);
        var destination = Path.Combine(destinationRoot, id.Value);
        if (Directory.Exists(destination))
        {
            error = PluginFolderError.AlreadyExists;
            return false;
        }

        Directory.CreateDirectory(destinationRoot);
        Directory.Move(source, destination);
        error = default;
        return true;
    }

    private static void AddRange(List<PluginFolder> found, string root, bool enabled, bool active = true)
    {
        if (!Directory.Exists(root)) return;
        foreach (var directory in Directory.GetDirectories(root).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(directory);
            if (!ModId.TryParse(name, out var id)) continue;
            var dlls = Directory.GetFiles(directory, "*.dll").Select(Path.GetFileName).Where(file => file is not null).Cast<string>().ToArray();
            found.Add(new PluginFolder(id.Value, enabled, dlls, active));
        }
    }

    private static string? InactiveFolder(string gameDirectory, string id)
    {
        var path = Path.Combine(ModLayout.InactiveDirectory(gameDirectory), id);
        return Directory.Exists(path) ? path : null;
    }

    private static string? Folder(string gameDirectory, string id, bool enabled)
    {
        var path = Path.Combine(enabled ? ModLayout.PluginsDirectory(gameDirectory) : ModLayout.DisabledDirectory(gameDirectory), id);
        return Directory.Exists(path) ? path : null;
    }
}
