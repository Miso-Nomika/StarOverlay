using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using StarOverlay.Ingame.Ui;

namespace StarOverlay.Ingame.Targeting;

/// <summary>
/// What the targeting plugin draws on the screen: the aim point as a red cross (a dark one under it so that it can be seen on a bright ground) and, when wanted, two circles
/// round it: green for the area an enemy must be in to be taken as the target, orange for the area the target must leave to be let go. They live on the canvas that the windows
/// of the other plugins share (<see cref="UiRoot.SharedParent"/>), so they are shown and hidden together with those windows (the whole canvas is hidden while the game does not
/// show its main screen) and are drawn on the same layer. They take no clicks and are switched off, not destroyed, while they are not wanted.
/// </summary>
static class AimMarker
{
    const float Arm = 14f;  // reference pixels from the middle of the cross to the end of an arm
    const float Thick = 2f;
    const int Segments = 96; // a circle is drawn as this many short bars

    sealed class Ring
    {
        public RectTransform Root;
        public readonly List<RectTransform> Parts = new();
        public float Radius = -1f;
    }

    static RectTransform _cross, _rings;
    static Ring _acquire, _release;

    /// <summary>Shows the cross at the screen point (screen pixels from the lower left); false while the window canvas does not exist yet.</summary>
    public static bool Show(Vector2 screenPoint)
    {
        if (!Prepare(out var parent, out var canvas, out var area)) return false;
        if (_cross == null) BuildCross(parent);
        else if (_cross.parent != parent) Attach(_cross, parent);
        Place(_cross, screenPoint, canvas, area);
        return true;
    }

    /// <summary>Shows the two circles round the screen point; the radii are in screen pixels.</summary>
    public static bool ShowRings(Vector2 screenPoint, float acquireRadius, float releaseRadius)
    {
        if (!Prepare(out var parent, out var canvas, out var area)) return false;
        if (_rings == null) BuildRings(parent);
        else if (_rings.parent != parent) Attach(_rings, parent);
        Place(_rings, screenPoint, canvas, area);
        var factor = Screen.width > 0 ? area.rect.width / Screen.width : 1f; // canvas units per screen pixel
        Layout(_acquire, acquireRadius * factor);
        Layout(_release, releaseRadius * factor);
        return true;
    }

    public static void HideCross()
    {
        if (_cross != null && _cross.gameObject.activeSelf) _cross.gameObject.SetActive(false);
    }

    public static void HideRings()
    {
        if (_rings != null && _rings.gameObject.activeSelf) _rings.gameObject.SetActive(false);
    }

    public static void Hide()
    {
        HideCross();
        HideRings();
    }

    static bool Prepare(out Transform parent, out Canvas canvas, out RectTransform area)
    {
        parent = UiRoot.Current?.SharedParent;
        canvas = parent == null ? null : parent.GetComponent<Canvas>();
        area = parent == null ? null : parent.GetComponent<RectTransform>();
        return parent != null && area != null;
    }

    static void Place(RectTransform item, Vector2 screenPoint, Canvas canvas, RectTransform area)
    {
        if (!item.gameObject.activeSelf) item.gameObject.SetActive(true);
        if (RectTransformUtility.ScreenPointToLocalPointInRectangle(area, screenPoint, canvas != null ? canvas.worldCamera : null, out var local))
            item.anchoredPosition = local;
    }

    static void Attach(RectTransform item, Transform parent)
    {
        item.SetParent(parent, false); // the shared canvas moves from the overlay canvas to the game's camera canvas once the camera is known
        UiKit.SetLayer(item.gameObject, parent.gameObject.layer); // the game's camera draws only its UI layer
        item.SetAsLastSibling(); // over the windows of the canvas
    }

    static RectTransform Centered(string name, Transform parent)
    {
        var item = UiKit.Node(name, parent).GetComponent<RectTransform>();
        item.anchorMin = item.anchorMax = new Vector2(0.5f, 0.5f); // the canvas's middle is the origin of the position
        item.pivot = new Vector2(0.5f, 0.5f);
        item.sizeDelta = Vector2.zero;
        return item;
    }

    static void BuildCross(Transform parent)
    {
        _cross = Centered("StarOverlayAimCross", parent);
        Bar(_cross, "ShadeH", new Color(0f, 0f, 0f, 0.7f), (Arm * 2f) + 2f, Thick + 2f);
        Bar(_cross, "ShadeV", new Color(0f, 0f, 0f, 0.7f), Thick + 2f, (Arm * 2f) + 2f);
        Bar(_cross, "H", new Color(1f, 0.1f, 0.1f, 1f), Arm * 2f, Thick);
        Bar(_cross, "V", new Color(1f, 0.1f, 0.1f, 1f), Thick, Arm * 2f);
        Attach(_cross, parent);
    }

    static void BuildRings(Transform parent)
    {
        _rings = Centered("StarOverlayAimRings", parent);
        _acquire = MakeRing("Acquire", new Color(0.3f, 1f, 0.3f, 0.9f));
        _release = MakeRing("Release", new Color(1f, 0.65f, 0.1f, 0.9f));
        Attach(_rings, parent);
    }

    static Ring MakeRing(string name, Color color)
    {
        var ring = new Ring { Root = Centered(name, _rings) };
        for (var i = 0; i < Segments; i++)
        {
            var part = UiKit.Box("s" + i, ring.Root, color).rectTransform; // raycastTarget off: it never takes a click
            part.anchorMin = part.anchorMax = new Vector2(0.5f, 0.5f);
            part.pivot = new Vector2(0.5f, 0.5f);
            ring.Parts.Add(part);
        }

        return ring;
    }

    /// <summary>Puts the bars of a circle on the circle of that radius (canvas units); nothing is done while the radius is the same.</summary>
    static void Layout(Ring ring, float radius)
    {
        if (Mathf.Abs(ring.Radius - radius) < 0.5f) return;
        ring.Radius = radius;
        var chord = (2f * Mathf.PI * radius / Segments) + 1.5f;
        for (var i = 0; i < Segments; i++)
        {
            var angle = i * 2f * Mathf.PI / Segments;
            var part = ring.Parts[i];
            part.anchoredPosition = new Vector2(Mathf.Cos(angle) * radius, Mathf.Sin(angle) * radius);
            part.localRotation = Quaternion.Euler(0f, 0f, angle * Mathf.Rad2Deg); // a bar that is tall along its own y lies along the tangent at that angle
            part.sizeDelta = new Vector2(Thick, chord);
        }
    }

    static void Bar(RectTransform parent, string name, Color color, float width, float height)
    {
        var image = UiKit.Box(name, parent, color); // raycastTarget off: it never takes a click
        var rect = image.rectTransform;
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition = Vector2.zero;
        rect.sizeDelta = new Vector2(width, height);
    }
}
