using System;
using System.Globalization;

namespace StarOverlay.Ingame.Protocol;

/// <summary>
/// The value of a row that follows the player (<see cref="RowDto.Live"/>): "23m ↗ ▲12" — the distance in a straight line (the height counted), the arrow of the way as seen
/// along the camera (↑ ahead, → right, ↓ behind, ← left and the four between, 45 degrees each; none without a camera) and the height when it is 3 m or more (▲ up, ▼ down).
/// The game's agent writes it again several times a second from where the player stands; the plugin writes the same at its own pace (the collectables plugin's CollectText).
/// </summary>
public static class LiveDistance
{
    static readonly string[] Arrows = { "↑", "↗", "→", "↘", "↓", "↙", "←", "↖" };

    public static string Text(double dx, double dy, double dz, double? yaw)
    {
        var text = Math.Round(Math.Sqrt(dx * dx + dy * dy + dz * dz)).ToString("0", CultureInfo.InvariantCulture) + "m";
        var arrow = Arrow(dx, dz, yaw);
        if (arrow.Length > 0) text += " " + arrow;
        if (Math.Abs(dy) < 3) return text;
        return text + (dy > 0 ? " ▲" : " ▼") + Math.Round(Math.Abs(dy)).ToString("0", CultureInfo.InvariantCulture);
    }

    /// <summary>The way to a point dx, dz away on the ground as seen along a camera looking at <paramref name="yaw"/> degrees (Unity: 0 = +z, 90 = +x); empty without a camera.</summary>
    public static string Arrow(double dx, double dz, double? yaw)
    {
        if (yaw == null || dx * dx + dz * dz < 0.01) return "";
        var bearing = Math.Atan2(dx, dz) * 180 / Math.PI;
        var turn = ((bearing - yaw.Value) % 360 + 360) % 360;
        return Arrows[(int)Math.Floor((turn + 22.5) / 45) % 8];
    }
}
