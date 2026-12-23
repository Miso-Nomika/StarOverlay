using Zproto;

namespace StarOverlay.Game;

/// <summary>
/// Development builds only, while the packet viewer is on (scene-diag.txt in %LOCALAPPDATA%\StarOverlay): what the server tells about a scene and its collectables, to find out whether it says anywhere which
/// treasure chests a character opened. Written: every attribute of the scene when a scene is entered (id, name, length and the first bytes), every collectable
/// (entity type 16) the server sends with its attributes, and every collectable it takes away with the reason. At most 4000 lines per run.
/// </summary>
public sealed partial class GameCapture
{
#if DEV_TOOLS
    static int _sceneTraceLines;
#endif

    [System.Diagnostics.Conditional("DEV_TOOLS")]
    static void TraceSceneAttrs(string where, AttrCollection? attrs)
    {
#if DEV_TOOLS
        if (!StarOverlay.Framework.PacketDebug.Active) return; // written only while the packet viewer is on: nothing is read for it otherwise
#endif
        if (attrs?.Attrs == null) return;
        TraceScene($"{where}: {attrs.Attrs.Count} attrs");
        foreach (var attr in attrs.Attrs)
        {
            var raw = attr.RawData?.ToByteArray() ?? [];
            TraceScene($"  attr {attr.Id} {(EAttrType)attr.Id} len {raw.Length} {Convert.ToHexString(raw, 0, Math.Min(raw.Length, 64))}");
        }
    }

    [System.Diagnostics.Conditional("DEV_TOOLS")]
    static void TraceCollectAppear(Entity entity)
    {
#if DEV_TOOLS
        if (!StarOverlay.Framework.PacketDebug.Active) return; // written only while the packet viewer is on: nothing is read for it otherwise
#endif
        if (((entity.Uuid >> 6) & 31) != (long)EEntityType.EntCollection) return;
        var attrs = entity.Attrs?.Attrs;
        var text = attrs == null ? "" : string.Join(" ", attrs.Select(a => $"{a.Id}:{(EAttrType)a.Id}={Convert.ToHexString(a.RawData?.ToByteArray() ?? [], 0, Math.Min(a.RawData?.Length ?? 0, 16))}"));
        TraceScene($"collect appear uid {entity.Uuid >> 16} uuid {entity.Uuid} type {entity.AppearType} {text}");
    }

    [System.Diagnostics.Conditional("DEV_TOOLS")]
    static void TraceCollectGone(DisappearEntity gone)
    {
#if DEV_TOOLS
        if (!StarOverlay.Framework.PacketDebug.Active) return; // written only while the packet viewer is on: nothing is read for it otherwise
#endif
        if (((gone.Uuid >> 6) & 31) != (long)EEntityType.EntCollection) return;
        TraceScene($"collect gone uid {gone.Uuid >> 16} uuid {gone.Uuid} type {gone.Type}");
    }

#if DEV_TOOLS
    /// <summary>
    /// Development builds only: the interaction calls the client sends (World.Interaction, InteractionActionEnd, PersonalObjectAction) with every field, and the
    /// server's answer (error code) to each, to scene-diag.txt. Also counted in the packet viewer as before (a handled call no longer reaches its catch-all).
    /// </summary>
    static void RegisterCollectDiag(BPSR_ZDPSLib.NetCap cap)
    {
        uint world = (uint)BPSR_ZDPSLib.EProxyServiceId.World;
        var calls = new (BPSR_ZDPSLib.ServiceMethods.WorldProxy Method, Func<byte[], string> Read)[]
        {
            (BPSR_ZDPSLib.ServiceMethods.WorldProxy.Interaction, b => World.Types.Interaction.Parser.ParseFrom(b).ToString()),
            (BPSR_ZDPSLib.ServiceMethods.WorldProxy.InteractionActionEnd, b => World.Types.InteractionActionEnd.Parser.ParseFrom(b).ToString()),
            (BPSR_ZDPSLib.ServiceMethods.WorldProxy.PersonalObjectAction, b => World.Types.PersonalObjectAction.Parser.ParseFrom(b).ToString()),
        };
        foreach (var (method, read) in calls)
        {
            var name = method.ToString();
            cap.RegisterProxyHandler(world, (uint)method, (payload, returnUid, extra) =>
            {
                if (!StarOverlay.Framework.PacketDebug.Active) return; // the packet viewer off: nothing is read or counted
                var bytes = payload.ToArray();
                string text;
                try { text = read(bytes); } catch (Exception) { text = "(unreadable)"; }
                TraceScene($"call {name} #{returnUid} {text} bytes {Convert.ToHexString(bytes)}");
                StarOverlay.Framework.PacketDebug.Record("호출 " + name, "", extra.ArrivalTime);
            });
            cap.RegisterProxyReturnHandler(world, (uint)method, (payload, returnUid, _) =>
            {
                if (!StarOverlay.Framework.PacketDebug.Active) return;
                var bytes = payload.ToArray();
                string text;
                try { text = World.Types.Interaction_Ret.Parser.ParseFrom(bytes).Ret.ToString(); } catch (Exception) { text = "(unreadable)"; }
                TraceScene($"return {name} #{returnUid} {text} bytes {Convert.ToHexString(bytes)}");
            });
        }
    }
#endif

    [System.Diagnostics.Conditional("DEV_TOOLS")]
    static void TraceScene(string text)
    {
#if DEV_TOOLS
        if (!StarOverlay.Framework.PacketDebug.Active || _sceneTraceLines >= 4000) return;
        _sceneTraceLines++;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
            Directory.CreateDirectory(folder);
            using var file = new FileStream(Path.Combine(folder, "scene-diag.txt"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
            file.Write(bytes, 0, bytes.Length);
        }
        catch (Exception)
        {
        }
#endif
    }
}
