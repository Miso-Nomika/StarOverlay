using System;

namespace StarOverlay.Ingame.Ui;

/// <summary>The sums of a scroll bar (no Unity in it, so the tests can use the same file).</summary>
internal static class ScrollBarMath
{
    /// <summary>Where the top of the thumb sits on its way of <paramref name="travel"/> (the height of the bar without the thumb) when the list is at <paramref name="position"/> of <paramref name="max"/>.</summary>
    public static double ThumbTop(double position, double max, double travel) =>
        max <= 0 || travel <= 0 ? 0 : travel * Math.Clamp(position / max, 0, 1);

    /// <summary>
    /// Where the list has to be so that the grabbed point of the thumb stays under the pointer: the thumb began at <paramref name="startTop"/> and the pointer moved by
    /// <paramref name="moved"/> since the press (down = positive). Never outside 0 .. <paramref name="max"/>; the way past an end is not lost, so the point is met again on the way back.
    /// </summary>
    public static double PositionAt(double startTop, double moved, double max, double travel) =>
        max <= 0 || travel <= 0 ? 0 : max * Math.Clamp((startTop + moved) / travel, 0, 1);
}
