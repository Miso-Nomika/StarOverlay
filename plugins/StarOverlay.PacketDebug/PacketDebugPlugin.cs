using StarOverlay.Framework;

namespace StarOverlay.PacketView;

/// <summary>
/// "패킷 보기" (development build only): shows what the game client sends to the server — how many packets of each kind went out in the last second and in
/// total, and the latest skill and target packets with their skill, target and position — to see whether a held button sends a packet every frame or only when a skill fires.
/// </summary>
public sealed class PacketDebugPlugin : IPlugin
{
    private const int Lines = 14;

    public PluginInfo Info { get; } = new("packet.debug", "패킷 보기 <dev>", "0.4.15");

    public void Load(IPluginContext context)
    {
        context.Ui.SetDefaultSize(0.2221875, 0.3431481);
        context.Ui.AddLabel("packet.debug.list", "패킷 보기", () => PacketDebug.Summary(Lines));
        PacketDebug.SetActive(true);
    }

    public void Unload() => PacketDebug.SetActive(false);
}
