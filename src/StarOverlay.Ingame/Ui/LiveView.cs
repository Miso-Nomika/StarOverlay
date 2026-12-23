using System;
using Panda.ZGame;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// Where the player stands and where the camera looks, for the row values that follow the player ("23m ↗ ▲12", RowDto.Live). Read <see cref="Interval"/> seconds apart while the
/// game shows its main screen (C# values only, no Lua), and then the rows shown are written again; nothing is read while no row asks for it.
/// </summary>
static class LiveView
{
    internal const float Interval = 0.25f;

    internal static bool Known { get; private set; }
    internal static double X { get; private set; }
    internal static double Y { get; private set; }
    internal static double Z { get; private set; }
    internal static double? Yaw { get; private set; }

    static float _next;
    static bool _wasShown;

    /// <summary>Every frame: when it is time, reads the player and the camera and writes the rows again (<paramref name="shown"/>: the main screen is shown).</summary>
    internal static void Tick(UiRoot ui, bool shown)
    {
        if (shown && !_wasShown) _next = 0f; // the main screen is back (after a loading screen or a full screen of the game): the values are written at once, not up to a quarter second late from where the player stood before
        _wasShown = shown;
        if (!shown || ui == null || UnityEngine.Time.realtimeSinceStartup < _next) return;
        _next = UnityEngine.Time.realtimeSinceStartup + Interval;
        if (!ui.AnyLive()) return;
        try
        {
            var player = Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (player == null)
            {
                Known = false;
                return;
            }

            var me = ZBattleUtils.GetTargetPos(player.Uuid, 0, false);
            var camera = UnityEngine.Camera.main;
            X = me.x;
            Y = me.y;
            Z = me.z;
            Yaw = camera != null ? camera.transform.eulerAngles.y : null;
            Known = true;
            ui.RefreshLive();
        }
        catch (Exception)
        {
            Known = false;
        }
    }
}
