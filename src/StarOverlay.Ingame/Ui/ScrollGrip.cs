using System;
using StarOverlay.Ingame.Protocol;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// The clear area over the thumb of a scroll bar with which the bar is dragged: the thumb itself is only 3 wide. It is no child of what is drawn anew (a drag ends when its object is destroyed),
/// it lies over the thumb and is moved with it. Nothing runs except while it is dragged.
/// </summary>
internal sealed class ScrollGrip
{
    const double Inside = 8;   // from the right edge of the list to the left: the strip the rows keep free for the bar
    const double Outside = 4;  // and to the right of it

    readonly GameObject _go;
    readonly Transform _origin;
    readonly double _inside, _outside;
    readonly Func<double> _position;
    double _x, _y, _length, _travel, _max;
    double _startTop;
    bool _held, _shown;

    /// <param name="host">What the area is drawn in; its top left corner is that of <paramref name="origin"/>.</param>
    /// <param name="origin">The object the bar's own parent lies in (or is).</param>
    /// <param name="position">Where the list is now, counted from its top.</param>
    /// <param name="pixels">Moves the list by pixels (positive = further down), the same as for the wheel and the drag of the list.</param>
    public ScrollGrip(Transform host, Transform origin, Func<double> rowHeight, Func<double> position, Action<double> pixels, double inside = Inside, double outside = Outside)
    {
        _origin = origin;
        _position = position;
        _inside = inside;
        _outside = outside;
        _go = UiKit.Box("ScrollGrip", host, new Color(0f, 0f, 0f, 0.001f), raycast: true).gameObject;
        _go.SetActive(false);
        UiKit.Wheel(_go, rowHeight, pixels);
        UiKit.On(_go, EventTriggerType.BeginDrag, _ =>
        {
            _held = true;
            _startTop = ScrollBarMath.ThumbTop(_position(), _max, _travel);
        });
        UiKit.On(_go, EventTriggerType.Drag, pointer =>
        {
            if (!_held) return;
            // counted from the press, not from the moment the drag was noticed: the point that was grabbed stays under the pointer
            var (_, moved) = LayoutMath.FromPointerDelta(0, pointer.position.y - pointer.pressPosition.y, UiRoot.Scale);
            var by = ScrollBarMath.PositionAt(_startTop, moved, _max, _travel) - _position();
            if (by != 0) pixels(by);
        });
        UiKit.On(_go, EventTriggerType.EndDrag, _ => _held = false);
    }

    public bool Shown => _shown;

    /// <summary>
    /// Lays the area over a thumb: <paramref name="right"/> and <paramref name="top"/> are the right edge of the list and the top of the bar in <paramref name="space"/>,
    /// <paramref name="length"/> the thumb's, <paramref name="max"/> how far the list can be scrolled.
    /// </summary>
    public void Place(Transform space, double right, double top, double height, double length, double max)
    {
        if (max <= 0 || height <= length)
        {
            Hide();
            return;
        }

        _x = right - _inside;
        _y = top;
        for (var t = space; t != null && t != _origin; t = t.parent)
        {
            var at = UiKit.Rt(t.gameObject).anchoredPosition;
            _x += at.x;
            _y -= at.y;
        }

        _length = length;
        _travel = height - length;
        _max = max;
        Follow();
        if (_shown) return;
        _shown = true;
        _go.SetActive(true);
    }

    /// <summary>Over everything else in its host (needed where the list draws in the same object).</summary>
    public void ToFront() => _go.transform.SetAsLastSibling();

    /// <summary>The list was moved: the area goes where the thumb is now.</summary>
    public void Follow() =>
        UiKit.Place(_go, _x, _y + ScrollBarMath.ThumbTop(_position(), _max, _travel), _inside + _outside, _length);

    /// <summary>Nothing to scroll, or the list is not drawn: there is no area, and a drag that was going on is over.</summary>
    public void Hide()
    {
        _held = false;
        if (!_shown) return;
        _shown = false;
        _go.SetActive(false);
    }
}
