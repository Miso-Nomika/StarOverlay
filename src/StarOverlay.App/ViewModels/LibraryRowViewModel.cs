using CommunityToolkit.Mvvm.Input;

namespace StarOverlay.App.ViewModels;

/// <summary>Where a plugin of the library is for the chosen game: not applied yet, deactivated (not loaded, not listed in the game) or activated (listed in the game's system window, where it is switched on and off).</summary>
public enum PluginPresence
{
    LibraryOnly,
    Inactive,
    Active,
}

public sealed class LibraryRowViewModel
{
    public LibraryRowViewModel(string id, string name, string version, PluginPresence presence, bool canAct, Action<string> act)
    {
        Id = id;
        Name = name;
        Detail = string.IsNullOrWhiteSpace(version) ? id : $"{id} · {version}";
        Presence = presence;
        CanAct = canAct;
        ActCommand = new RelayCommand(() => act(id));
    }

    public string Id { get; }

    public string Name { get; }

    public string Detail { get; }

    public PluginPresence Presence { get; }

    public bool CanAct { get; }

    public string ActionLabel => Presence switch
    {
        PluginPresence.Active => "비활성화",
        _ => "활성화",
    };

    public IRelayCommand ActCommand { get; }
}
