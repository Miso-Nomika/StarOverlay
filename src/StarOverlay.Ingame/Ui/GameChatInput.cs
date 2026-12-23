using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// While our chat window is shown: the game's own chat list, bubbles and channel buttons are made invisible, its input bar (channel,
/// input field, cooldown) is placed right under our window, and its channel tab stays on "전체". Typing and sending are still done by
/// the game itself. When our window goes away everything is put back. Nothing is changed in the game's data, only where and whether
/// its pieces are drawn.
/// </summary>
static class GameChatInput
{
    static readonly string[] BarParts = { "img_channel", "input_field", "lab_cd", "node_channel" };
    static readonly Dictionary<Transform, Vector3> _moved = new();
    static readonly List<CanvasGroup> _hidden = new();
    static bool _listHidden;
    static bool _barMoved;
    static int _logged;

    /// <summary>Where our chat window is (set by the chat panel); the game's input bar goes right under its lower edge.</summary>
    internal static RectTransform Anchor;

    /// <summary>The world chat channel (0 = not known); shown as a badge at the right end of the input bar.</summary>
    internal static int WorldNumber;

    const float BadgeWidth = 78f; // in reference pixels (room for the crowd bullet at the left)
    static GameObject _badge;
    static Image _badgeBack;
    static TextMeshProUGUI _badgeText;
    static Image _badgeDot; // the crowd of the world channel: green low, orange hot, red high
    static float _badgeFailUntil;

    /// <summary>The badge flashes red for a moment (the world channel could not be changed).</summary>
    internal static void FlashBadgeRed() => _badgeFailUntil = Time.realtimeSinceStartup + 1.2f;

    /// <summary>
    /// Our chat window is on, not counting the switch of the whole canvas (that one only follows whether the game shows its chat bar):
    /// the game's own chat stays hidden and its bar stays in place the whole time our window is switched on.
    /// </summary>
    static bool Shown(RectTransform part)
    {
        if (part.gameObject.activeInHierarchy) return true; // the usual case
        for (Transform node = part, up = part.parent; up != null; node = up, up = up.parent)
            if (!node.gameObject.activeSelf) return false;
        return true;
    }

    public static void Poll()
    {
        try
        {
            // only while our chat window is really there: when it is switched off (the plugin is turned off in the system window,
            // or the window is hidden) the game's own chat comes back at once
            var ours = Anchor != null && Shown(Anchor);
            var wantHide = ours;
            var wantInput = ours;
            if (!ours) FullChatChannel.Update(false);
            if (!wantHide && _listHidden)
            {
                ShowList();
                _listHidden = false;
            }

            if (!wantInput && _barMoved)
            {
                RestoreBar();
                _barMoved = false;
            }

            if (!wantHide && !wantInput) return;
            var chat = GameChatUi.FindChat();
            if (chat == null)
            {
                if (_alone) OpenGameChat(); // the game closed its chat screen after the full screen came (it does so a moment later): opened again, at most every 2 s
                return;
            }

            FullChatChannel.Update(true);
            if (wantHide)
            {
                // the nodes are looked up once a second; between, only their opacity is held at zero (the game's animations may set it back)
                var now = Time.realtimeSinceStartup;
                if (!ReferenceEquals(chat, _hideChat) || now >= _hideBuilt + 1f)
                {
                    (_hideChat, _hideBuilt) = (chat, now);
                    HideList(chat);
                }
                else
                    foreach (var group in _hidden)
                        if (group != null && (group.alpha != 0f || group.blocksRaycasts))
                        {
                            group.alpha = 0f;
                            group.blocksRaycasts = false;
                        }

                _listHidden = true;
            }

            if (wantInput)
            {
                PlaceBar(chat);
                ChannelCycle.Poll(chat);
                if (_alone) WatchEnter(chat);
            }
        }
        catch (Exception e)
        {
            if (_logged++ < 5) Plugin.L.LogWarning("game chat input: " + e.Message);
        }
    }

    // ---- the message list

    static void HideList(Transform chat)
    {
        _hidden.RemoveAll((Predicate<CanvasGroup>)(group => group == null)); // of a chat the game has destroyed
        Hide(GameChatUi.Find(chat, "node_dialogue"));
        Hide(GameChatUi.Find(chat, "node_left_btn")); // the channel buttons on the left
        var root = chat.parent; // the always-on chat (bubbles and the short list) sits next to the full chat
        if (root == null) return;
        for (var i = 0; i < root.childCount; i++)
        {
            var other = root.GetChild(i);
            if (!other.name.StartsWith("main_chat_tpl_pc", StringComparison.Ordinal)) continue;
            Hide(GameChatUi.Find(other, "node_bullet_chat"));
            Hide(GameChatUi.Find(other, "anim_chat_content"));
        }
    }

    static void Hide(Transform node)
    {
        if (node == null) return;
        var group = node.GetComponent<CanvasGroup>();
        if (group == null) group = node.gameObject.AddComponent<CanvasGroup>(); // some nodes (the left channel buttons) have none
        if (!_hidden.Contains(group)) _hidden.Add(group);
        group.alpha = 0f; // the game's animations may set it back, so it is set every frame
        group.blocksRaycasts = false;
    }

    static Transform _hideChat;
    static float _hideBuilt;

    /// <summary>The game put its chat (made anew) into its layer, this frame (GameChatUi.LayerChanged): while our window is there, its own list goes at once.</summary>
    internal static void ChatMade(Transform chat)
    {
        if (Anchor == null || !Shown(Anchor)) return;
        (_hideChat, _hideBuilt) = (chat, Time.realtimeSinceStartup);
        HideList(chat);
        _listHidden = true;
    }

    static void ShowList()
    {
        _hideChat = null; // the nodes are looked up again the next time the list is hidden
        foreach (var group in _hidden)
        {
            if (group == null) continue;
            group.alpha = 1f;
            group.blocksRaycasts = true;
        }

        _hidden.Clear();
    }

    // ---- the input bar

    /// <summary>The box of a rect on the screen in pixels. (GetWorldCorners does not hand its result back on the game's IL2CPP objects, so the corners are computed.)</summary>
    static (float Left, float Bottom, float Right, float Top) ScreenBox(RectTransform rect)
    {
        var canvas = rect.GetComponentInParent<Canvas>();
        var root = canvas == null ? null : canvas.rootCanvas;
        var camera = root == null || root.renderMode == RenderMode.ScreenSpaceOverlay ? null : root.worldCamera;
        var box = rect.rect;
        var low = RectTransformUtility.WorldToScreenPoint(camera, rect.TransformPoint(new Vector3(box.xMin, box.yMin, 0f)));
        var high = RectTransformUtility.WorldToScreenPoint(camera, rect.TransformPoint(new Vector3(box.xMax, box.yMax, 0f)));
        return (Math.Min(low.x, high.x), Math.Min(low.y, high.y), Math.Max(low.x, high.x), Math.Max(low.y, high.y));
    }

    /// <summary>The window frame around a panel part (our windows are named "Window_..."), or the part itself.</summary>
    static RectTransform WindowOf(RectTransform part)
    {
        for (var up = part.parent; up != null; up = up.parent)
            if (up.name.StartsWith("Window_", StringComparison.Ordinal)) return up.GetComponent<RectTransform>() ?? part;
        return part;
    }

    static readonly Dictionary<RectTransform, Vector2> _sizes = new();

    /// <summary>
    /// The grey bar (img_channel) is as wide as our window and the input field fills what is left of it after the channel label.
    /// </summary>
    static void FitWidth(RectTransform back, RectTransform input, (float Left, float Bottom, float Right, float Top) ours, float badgePixels, float insetPixels)
    {
        if (input == null || back == null) return;
        var backBox = ScreenBox(back);
        var inputBox = ScreenBox(input);
        var wantBack = Math.Max(160f, ours.Right - ours.Left - insetPixels); // a little shorter on the left; the right end stays with our window
        var haveBack = backBox.Right - backBox.Left;
        Resize(back, haveBack, wantBack);
        var offset = inputBox.Left - backBox.Left; // the channel label in front of the field
        var wantInput = Math.Max(60f, wantBack - offset - 4f - badgePixels - 4f); // the badge takes the right end
        Resize(input, inputBox.Right - inputBox.Left, wantInput);
    }

    /// <summary>Sets the width of a rect (measured in screen pixels) by changing its size, remembering the game's own size.</summary>
    static void Resize(RectTransform rect, float havePx, float wantPx)
    {
        if (havePx <= 1f || Math.Abs(wantPx - havePx) < 1f) return;
        var perPixel = rect.rect.width / havePx; // the game canvas's units per screen pixel
        if (!_sizes.ContainsKey(rect)) _sizes[rect] = rect.sizeDelta;
        var size = rect.sizeDelta;
        size.x += (wantPx - havePx) * perPixel;
        rect.sizeDelta = size;
    }

    /// <summary>"월드 3": a bright badge at the right end of the grey input bar, so the world chat channel can be read at a glance.</summary>
    static void ShowBadge(RectTransform back, (float Left, float Bottom, float Right, float Top) ours, float scale, RectTransform anchor)
    {
        if (back == null) return;
        if (_badge == null)
        {
            var root = anchor.GetComponentInParent<Canvas>().rootCanvas.transform;
            _badge = UiKit.Node("WorldBadge", root);
            _badgeBack = UiKit.Box("Back", _badge.transform, Color.white, raycast: true);
            UiKit.Stretch(_badgeBack.gameObject);
            // pressing the badge opens the number pad for the world channel (above it)
            var press = _badgeBack.gameObject.AddComponent<Button>();
            press.onClick.AddListener((UnityAction)(() => ChannelKeypad.Toggle(_badge.transform.parent)));
            _badgeText = UiKit.Text("Text", _badge.transform, 18, Color.white, TextAlignmentOptions.Center);
            _badgeText.enableWordWrapping = false;
            _badgeDot = UiKit.Box("Crowd", _badge.transform, Color.white);
            _badgeDot.sprite = IconStrip.Disc();
        }

        if (!_badge.activeSelf) _badge.SetActive(true);
        _badge.transform.SetAsLastSibling();
        var known = WorldNumber > 0;
        // small and quiet: a dark chip with soft orange letters (grey while the number is not known)
        _badgeBack.color = Time.realtimeSinceStartup < _badgeFailUntil ? new Color(0.7f, 0.2f, 0.2f, 0.95f) : new Color(0.17f, 0.15f, 0.12f, 0.92f);
        _badgeText.color = known ? new Color(1f, 0.78f, 0.45f, 1f) : new Color(0.62f, 0.64f, 0.7f, 1f);
        UiKit.SetText(_badgeText, known ? $"월드 ch{WorldNumber}" : "월드 ch?");
        WorldChannelState.Poll(WorldNumber);
        _badgeDot.color = WorldChannelState.Colour;
        _badgeDot.gameObject.SetActive(known && WorldChannelState.Level > 0);
        var box = ScreenBox(back);
        var heightRef = Math.Max(16f, (box.Top - box.Bottom) / scale - 2f);
        _badgeText.fontSize = Math.Clamp(heightRef * 0.6f, 10f, 15f);
        var barTop = ours.Bottom - Gap; // where the bar's top edge is
        var x = (ours.Right - 3f * scale - BadgeWidth * scale) / scale;
        var y = (Screen.height - (barTop - 1f * scale)) / scale;
        UiKit.Place(_badge, x, y, BadgeWidth, heightRef);
        const float dot = 8f;
        UiKit.Place(_badgeDot.gameObject, 8f, (heightRef - dot) / 2f, dot, dot);
        UiKit.Place(_badgeText.gameObject, 8f + dot + 2f, 0f, BadgeWidth - 8f - dot - 6f, heightRef); // the text takes what is right of the bullet
        ChannelKeypad.Follow(x, y);
    }

    const float Gap = 4f; // a few pixels of air between our window and the bar
    const float SideInset = 10f; // the bar is this much shorter on the left (reference pixels)

    static readonly List<RectTransform> BarList = new(); // the parts that are on, reused
    // the parts of the bar in the order of BarParts: the grey bar, the input field, the cooldown, the channel list
    static readonly GameObject[] PartNodes = new GameObject[4];
    static readonly RectTransform[] PartRects = new RectTransform[4];
    static Transform _barChat;
    static RectTransform _barAnchor, _barWindow, _notice;
    static TMP_InputField _barField;
    static float _barBuilt;
    static Canvas _barCanvas, _anchorCanvas;
    static RectTransform _barCanvasRect;

    /// <summary>
    /// The bar under our window. The parts are looked up and the whole placing is done once a second; in the frames between only where the bar and our window are is
    /// read, and the placing follows in the same frame when any of it changed (the game moved its bar, our window was dragged, the badge says something else).
    /// </summary>
    static void PlaceBar(Transform chat)
    {
        var anchor = Anchor;
        var now = Time.realtimeSinceStartup;
        var due = !ReferenceEquals(chat, _barChat) || now >= _barBuilt + 1f || anchor != _barAnchor;
        if (due)
        {
            (_barChat, _barBuilt, _barAnchor) = (chat, now, anchor);
            LookUp(chat, anchor);
        }

        if (BarChanged(now, out var on) || due) Place(chat, anchor, on);
        KeepImeInLine();
    }

    static void LookUp(Transform chat, RectTransform anchor)
    {
        for (var i = 0; i < BarParts.Length; i++)
        {
            var node = GameChatUi.Find(chat, BarParts[i]);
            PartRects[i] = node == null ? null : node.GetComponent<RectTransform>(); // "is RectTransform" does not work on the game's IL2CPP objects
            PartNodes[i] = PartRects[i] == null ? null : node.gameObject;
        }

        _barField = PartNodes[1] == null ? null : PartNodes[1].GetComponent<TMP_InputField>();
        var info = GameChatUi.Find(chat, "node_info");
        var reference = info == null ? null : GameChatUi.Find(info, "img_system") ?? GameChatUi.Find(info, "img_friend");
        _notice = reference == null ? null : reference.GetComponent<RectTransform>();
        _barWindow = WindowOf(anchor); // the whole window (its lower edge), not just the chat area inside it
        var own = chat.GetComponentInParent<Canvas>();
        _barCanvas = own == null ? null : own.rootCanvas;
        _barCanvasRect = _barCanvas == null ? null : _barCanvas.GetComponent<RectTransform>();
        var anchored = anchor.GetComponentInParent<Canvas>();
        _anchorCanvas = anchored == null ? null : anchored.rootCanvas;
    }

    static readonly float[] Seen = new float[20]; // what the bar's place depends on, as it was in the last frame

    /// <summary>
    /// Whether anything the bar's place or the badge depends on is different from the last frame; <paramref name="on"/>: which parts are switched on (one bit each).
    /// It is read before the placing, so a placing that moved something is followed by one more look in the next frame, until nothing moves.
    /// </summary>
    static bool BarChanged(float now, out int on)
    {
        on = 0;
        for (var i = 0; i < PartNodes.Length; i++)
            if (PartNodes[i] is { } node && node.activeInHierarchy) on |= 1 << i;

        var at = 0;
        var changed = false;
        See(on, ref at, ref changed);
        See(WorldNumber, ref at, ref changed);
        See((now < _badgeFailUntil ? 1 : 0) + (ChannelKeypad.IsOpen ? 2 : 0) + (_alone ? 4 : 0), ref at, ref changed);
        SeeBox((on & 1) != 0 ? PartRects[0] : null, ref at, ref changed);
        SeeBox((on & 2) != 0 ? PartRects[1] : null, ref at, ref changed);
        SeeBox(on != 0 ? _barWindow : null, ref at, ref changed);
        SeeBox(on != 0 ? _notice : null, ref at, ref changed);
        return changed;
    }

    static void SeeBox(RectTransform rect, ref int at, ref bool changed)
    {
        if (rect is null)
        {
            at += 4;
            return;
        }

        var place = rect.position;
        var size = rect.rect;
        See(place.x, ref at, ref changed);
        See(place.y, ref at, ref changed);
        See(size.m_Width, ref at, ref changed);
        See(size.m_Height, ref at, ref changed);
    }

    static void See(float value, ref int at, ref bool changed)
    {
        if (Seen[at] != value)
        {
            Seen[at] = value;
            changed = true;
        }

        at++;
    }

    static void Place(Transform chat, RectTransform anchor, int on)
    {
        var parts = BarList;
        parts.Clear();
        for (var i = 0; i < PartRects.Length; i++)
            if ((on & (1 << i)) != 0) parts.Add(PartRects[i]);

        Lift(parts, _alone);
        var back = (on & 1) != 0 ? PartRects[0] : null;
        var input = (on & 2) != 0 ? PartRects[1] : null;
        if ((back == null && input == null) || _barCanvas == null || _anchorCanvas == null)
        {
            if (_badge != null && _badge.activeSelf) _badge.SetActive(false); // the game switched its bar off (a full screen): the badge does not stay behind alone
            return;
        }
        var canvas = _barCanvas;
        var camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
        var canvasRect = _barCanvasRect;

        // our window: the bar is as wide as it, and sits right under it
        var ours = ScreenBox(_barWindow);
        var scale = Math.Max(0.1f, _anchorCanvas.scaleFactor);
        FitWidth(back, input, ours, BadgeWidth * scale, SideInset * scale);
        PlaceNotice(chat, ours, scale, canvasRect, camera);

        // the bar's current box on the screen: the grey bar and the input field (the channel pop-up list opens upward and is far taller than the bar, so it
        // moves with the bar but is left out of the measured box)
        float left = float.MaxValue, top = float.MinValue;
        if (back != null)
        {
            var box = ScreenBox(back);
            (left, top) = (box.Left, box.Top);
        }

        if (input != null)
        {
            var box = ScreenBox(input);
            (left, top) = (Math.Min(left, box.Left), Math.Max(top, box.Top));
        }

        // the bar's top-left goes to our window's lower left corner, a few pixels below it
        var dx = ours.Left + SideInset * scale - left; // the bar starts a little to the right of our window's left edge
        var dy = ours.Bottom - Gap - top;
        if (Math.Abs(dx) >= 0.5f || Math.Abs(dy) >= 0.5f)
        {
            RectTransformUtility.ScreenPointToWorldPointInRectangle(canvasRect, new Vector2(left, top), camera, out var worldFrom);
            RectTransformUtility.ScreenPointToWorldPointInRectangle(canvasRect, new Vector2(left + dx, top + dy), camera, out var worldTo);
            var delta = worldTo - worldFrom;
            foreach (var part in parts)
            {
                if (!_moved.ContainsKey(part)) _moved[part] = part.position; // where the game had it, to put it back
                part.position += delta;
            }
        }

        _barMoved = true;
        ShowBadge(back, ours, scale, anchor);
        FindImePoint(back, input, scale);
    }

    /// <summary>
    /// The game's notice lines (node_info: a friend's message and the system notice, mail included) sit just above its chat. Our window can cover them,
    /// so while it is shown they are moved to its upper edge (left aligned). They are put back with the input bar when our window goes away.
    /// </summary>
    static void PlaceNotice(Transform chat, (float Left, float Bottom, float Right, float Top) ours, float scale, RectTransform canvasRect, Camera camera)
    {
        var info = _notice == null ? null : GameChatUi.Find(chat, "node_info");
        if (info == null) return;
        var box = ScreenBox(_notice);
        var height = box.Top - box.Bottom;
        var wantBottom = Math.Min(ours.Top + Gap * scale, Screen.height - height); // above our window, but never out of the screen
        var dx = ours.Left - box.Left;
        var dy = wantBottom - box.Bottom;
        if (Math.Abs(dx) < 0.5f && Math.Abs(dy) < 0.5f) return;
        RectTransformUtility.ScreenPointToWorldPointInRectangle(canvasRect, new Vector2(box.Left, box.Bottom), camera, out var worldFrom);
        RectTransformUtility.ScreenPointToWorldPointInRectangle(canvasRect, new Vector2(box.Left + dx, box.Bottom + dy), camera, out var worldTo);
        if (!_moved.ContainsKey(info)) _moved[info] = info.position; // where the game had it, to put it back
        info.position += worldTo - worldFrom;
    }

    // The letters being composed and the suggestion list of the system's input method are drawn by the system from the point the game gives it
    // (Input.compositionCursorPos, counted from the top left of the screen). The game's input line writes to its RIGHT end (the composed letters
    // end at the point, the list opens from it to the right), so the point's x is the right end of the field as the game gives it. The game also gives the
    // lower edge of the field as the height, which put the letters below the bar and the list over it. The height is the upper edge of the line: the
    // letters lie in the line and the list opens above the bar.
    static Vector2? _imePoint;

    static void FindImePoint(RectTransform back, RectTransform input, float scale)
    {
        _imePoint = null;
        if (input == null) return;
        var box = ScreenBox(input);
        // the point is on the world channel badge, a bit right of its middle (65% of its width from its left edge); without the badge, at the bar's right end
        float x;
        if (_badge != null && _badge.activeSelf)
        {
            var badge = ScreenBox(_badge.GetComponent<RectTransform>());
            x = badge.Left + (badge.Right - badge.Left) * 0.65f;
        }
        else
        {
            x = (back != null ? ScreenBox(back).Right : box.Right) - 2f * Math.Max(1f, scale);
        }

        _imePoint = new Vector2(x, Screen.height - box.Top);
    }

    /// <summary>Only while the line is being typed in, and then every frame: the game writes its own point every frame.</summary>
    static void KeepImeInLine()
    {
        if (_imePoint is { } point && _barField is { } field && field.isFocused && Input.imeIsSelected) Input.compositionCursorPos = point;
    }

    // ---- "항상 표시" over a full screen of the game (the bag, a mini game ...)

    static bool _alone;

    /// <summary>
    /// The chat's "항상 표시" holds our chat over a full screen of the game, or lets it go (UiRoot, only when that changes). A full screen makes the game close its
    /// chat screen (main_chat_pc) and with it the input bar; it is opened again the game's way, and its bar goes under our chat as always, drawn over the full
    /// screen (by Poll, so only while our chat is not folded; unfolded over the full screen, it is opened then). When the full screen closes the game opens its chat screen itself (one, measured), so nothing is closed here. Not while a loading screen is up.
    /// </summary>
    internal static void SetAlone(bool alone)
    {
        _alone = alone;
        _nextOpen = 0f;
        _wasTyping = false;
        _sendFrame = -1;
    }

    static float _nextOpen;

    /// <summary>Opens the game's chat screen when it is not open (the game's own check), at most every 2 seconds, not while a loading screen is up.</summary>
    static void OpenGameChat()
    {
        var now = Time.realtimeSinceStartup;
        if (now < _nextOpen || GameChatUi.LoadingScreenOn() || !GameLua.Ready) return;
        _nextOpen = now + 2f;
        try
        {
            var opened = GameLua.Query(OpenChatScript);
            StickerCache.Diag("chat always-show: game chat screen " + (opened == "1" ? "opened again" : "was still open") + "\n");
        }
        catch (Exception e)
        {
            StickerCache.Diag("chat always-show: the game chat screen could not be opened: " + e.Message + "\n");
        }
    }

    const string OpenChatScript = @"
local mgr = _G.Z.UIMgr
if mgr:GetView('main_chat_pc') ~= nil then return '0' end
mgr:OpenView('main_chat_pc')
return '1'
";

    // the bar under our chat (2700, UiRoot) and its world badge over it; the channel list opens upward over our chat, so it goes above it
    const int AloneBar = 2699;
    const int AlonePopup = 2705;
    static readonly Dictionary<GameObject, (Canvas Canvas, bool Added, bool Override, int Order, GraphicRaycaster Raycaster)> _lifted = new();

    /// <summary>
    /// The game's chat screen is drawn in its main layer, under the full screens: while "항상 표시" holds our chat over one, each part of the bar draws (and takes
    /// clicks) at its own order by a canvas of its own; put back as the game had it afterwards.
    /// </summary>
    static void Lift(List<RectTransform> parts, bool on)
    {
        if (!on)
        {
            UnhookClick();
            if (_lifted.Count == 0) return;
            foreach (var pair in _lifted)
            {
                var (canvas, added, overrideSorting, order, raycaster) = pair.Value;
                if (pair.Key == null) continue; // the game made its chat screen anew: the old parts are gone
                if (raycaster != null) UnityEngine.Object.Destroy(raycaster);
                if (canvas == null) continue;
                if (added) UnityEngine.Object.Destroy(canvas);
                else
                {
                    canvas.overrideSorting = overrideSorting;
                    canvas.sortingOrder = order;
                }
            }

            _lifted.Clear();
            return;
        }

        foreach (var part in parts)
        {
            var node = part.gameObject;
            if (!_lifted.ContainsKey(node))
            {
                var canvas = node.GetComponent<Canvas>();
                var added = canvas == null;
                if (added) canvas = node.AddComponent<Canvas>();
                var raycaster = node.GetComponent<GraphicRaycaster>() == null ? node.AddComponent<GraphicRaycaster>() : null; // its own canvas needs its own raycaster for the clicks
                _lifted[node] = (canvas, added, !added && canvas.overrideSorting, added ? 0 : canvas.sortingOrder, raycaster);
                if (part.name == "input_field") HookClick(node);
            }

            var own = _lifted[node].Canvas;
            if (own == null) continue;
            var want = part.name == "node_channel" ? AlonePopup : AloneBar;
            if (!own.overrideSorting) own.overrideSorting = true;
            if (own.sortingOrder != want) own.sortingOrder = want;
        }
    }

    // The game's input line takes letters only after its chat screen made it active (activeChatInput; Enter or the game's own click does it). Over a full screen the
    // game hands the input to that screen (measured: the focus view is the mini game), so the chat screen never does it: a click on the field does it here.
    static EventTrigger _clickTrigger;
    static EventTrigger.Entry _clickEntry;
    static bool _clickTriggerAdded;

    static void HookClick(GameObject field)
    {
        UnhookClick();
        _clickTrigger = field.GetComponent<EventTrigger>();
        _clickTriggerAdded = _clickTrigger == null;
        if (_clickTriggerAdded) _clickTrigger = field.AddComponent<EventTrigger>();
        _clickEntry = new EventTrigger.Entry { eventID = EventTriggerType.PointerClick };
        _clickEntry.callback.AddListener((UnityAction<BaseEventData>)(_ => ActivateGameInput()));
        _clickTrigger.triggers.Add(_clickEntry);
    }

    static void UnhookClick()
    {
        if (_clickTrigger != null)
        {
            if (_clickTriggerAdded) UnityEngine.Object.Destroy(_clickTrigger);
            else _clickTrigger.triggers.Remove(_clickEntry);
        }

        _clickTrigger = null;
        _clickEntry = null;
    }

    // The game's Enter (send) is one of its key actions; over a full screen that screen holds the input (measured: the chat's handler checks the game's input
    // block first), so Enter never reaches the chat. Here: Enter on the closed line opens it (activeChatInput, the cursor in it); Enter on the open line sends
    // with the chat screen's own send (onClickSend, what Enter and the send button do), one thing per press. The last Korean letter is often still being
    // composed when Enter is pressed (measured: the line kept "아니" unsent, and the field closed itself on that Enter), so the send waits two frames for the
    // composed letter to land in the text, and an open line is told by the frame before as well (the field may have closed itself on this Enter).
    static TMP_InputField _enterField;
    static Transform _enterChat;
    static bool _wasTyping;
    static int _sendFrame = -1; // the frame the send of the last Enter is made at (-1: none waiting)

    static void WatchEnter(Transform chat)
    {
        if (chat != _enterChat || _enterField == null)
        {
            _enterChat = chat;
            _enterField = GameChatUi.Find(chat, "input_field")?.GetComponent<TMP_InputField>();
        }

        if (_enterField == null) return;
        var typing = _enterField.isFocused;
        if (_sendFrame >= 0)
        {
            if (Time.frameCount < _sendFrame) return;
            _sendFrame = -1;
            Run(!string.IsNullOrWhiteSpace(_enterField.text) ? "onClickSend" : null); // an empty line only closes, as the field does by itself on Enter
            _wasTyping = false; // after sending the next Enter is read from the field's own state again
            return;
        }

        var enter = Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter);
        if (enter && (typing || _wasTyping))
            _sendFrame = Time.frameCount + (string.IsNullOrEmpty(Input.compositionString) ? 1 : 2);
        else if (enter && !OtherFieldTakesEnter())
        {
            Run("activeChatInput");
            _enterField.ActivateInputField(); // the cursor goes into the line (from the next frame: this Enter is not taken by it)
            typing = true;
        }

        _wasTyping = typing;
    }

    static GameObject _selected, _selectedBefore;

    /// <summary>What Unity's event system had selected in this frame's Update (UiRoot reads it there anyway); the frame before is kept too.</summary>
    internal static void SelectionSeen(GameObject selected) => (_selectedBefore, _selected) = (_selected, selected);

    /// <summary>
    /// Whether the Enter pressed now belongs to another input field of the game (a search, an amount, a name). Not told by isFocused: a field lets go of the
    /// focus while it takes the Enter, before this runs (LateUpdate), but it stays selected, and a selected field takes the next Enter as well (Unity's Submit
    /// opens it again). The game may also drop the selection on that Enter, so what was selected just before counts too.
    /// </summary>
    static bool OtherFieldTakesEnter()
    {
        var system = EventSystem.current;
        return IsOtherField(system == null ? null : system.currentSelectedGameObject) || IsOtherField(_selected) || IsOtherField(_selectedBefore);
    }

    static bool IsOtherField(GameObject node) =>
        node != null && node != _enterField.gameObject && (node.GetComponent<TMP_InputField>() != null || node.GetComponent<InputField>() != null);

    /// <summary>Calls one function of the game's chat screen (null: closes the line).</summary>
    static void Run(string function)
    {
        try
        {
            if (function == null) _enterField.DeactivateInputField();
            else GameLua.Execute("local view = _G.Z.UIMgr:GetView('main_chat_pc') if view then view:" + function + "() end");
            StickerCache.Diag("chat always-show: Enter -> " + (function ?? "close") + "\n");
        }
        catch (Exception e)
        {
            StickerCache.Diag("chat always-show: Enter -> " + function + " failed: " + e.Message + "\n");
        }
    }

    static void ActivateGameInput()
    {
        try
        {
            GameLua.Execute("local view = _G.Z.UIMgr:GetView('main_chat_pc') if view then view:activeChatInput() end");
        }
        catch (Exception e)
        {
            StickerCache.Diag("chat always-show: the game input could not be made active: " + e.Message + "\n");
        }
    }

    static void RestoreBar()
    {
        _barChat = null; // placed anew when our window comes back
        _wasTyping = false;
        _sendFrame = -1;
        _imePoint = null;
        Lift(BarList, false);
        if (_badge != null) _badge.SetActive(false);
        ChannelKeypad.Close();
        foreach (var pair in _moved)
            if (pair.Key != null) pair.Key.position = pair.Value;
        _moved.Clear();
        foreach (var pair in _sizes)
            if (pair.Key != null) pair.Key.sizeDelta = pair.Value;
        _sizes.Clear();
    }
}
