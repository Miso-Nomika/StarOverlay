using StarOverlay.Core.Mods;
using CommunityToolkit.Mvvm.Input;

namespace StarOverlay.App.ViewModels;

public sealed class PluginRowViewModel
{
    public PluginRowViewModel(PluginFolder folder, Action<string> toggle)
    {
        Id = folder.Id;
        Enabled = folder.Enabled;
        Active = folder.Active;
        Summary = folder.Dlls.Count == 0 ? "DLL 없음" : string.Join(", ", folder.Dlls);
        ToggleCommand = new RelayCommand(() => toggle(Id));
    }

    public string Id { get; }

    public bool Enabled { get; }

    public bool Active { get; }

    public string Summary { get; }

    public string ToggleLabel => Active ? "비활성화" : "활성화";

    public IRelayCommand ToggleCommand { get; }
}
