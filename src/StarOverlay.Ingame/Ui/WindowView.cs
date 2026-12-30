using System;
using System.Collections.Generic;
using System.Text;
using StarOverlay.Ingame.Protocol;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace StarOverlay.Ingame.Ui;

/// <summary>One overlay window drawn in the game: header (title, buttons), body (widgets), resize handle.</summary>
internal sealed class WindowView
{
    const float Header = 30f;
    const float Pad = 6f;
    const float GripRoom = 10f; // the footer ends where the resize triangle in the corner begins (the body edge is 6 from the window edge, the triangle 16 wide)
    const float FootDrop = 3f;  // the footer line sits this much lower than the room it takes, close to the bottom edge

    static readonly Color Panel = new(0.07f, 0.08f, 0.1f, 0.88f);
    static readonly Color Bar = new(0.12f, 0.14f, 0.18f, 1f);
    static readonly Color Button = new(0.22f, 0.3f, 0.45f, 1f);
    static readonly Color Muted = new(0.62f, 0.68f, 0.76f, 1f);

    readonly UiRoot _root;
    readonly GameObject _window;
    readonly GameObject _panel;
    readonly CanvasGroup _panelGroup;
    readonly GameObject _header;
    readonly CanvasGroup _headerGroup;
    readonly TextMeshProUGUI _title;
    readonly GameObject _body;
    readonly GameObject _handle;
    readonly List<GameObject> _buttons = new();
    readonly List<RowView> _rows = new();
    readonly List<TextMeshProUGUI> _labels = new();
    ChatPanel _chatPanel;
    IconStrip _strip;
    FormPanel _formPanel;
    TextMeshProUGUI _footPlace;
    TextMeshProUGUI _footTime;
    GameObject _footReset;      // the meter's reset button at the end of the footer, shown while the header (and with it the header's reset button) is hidden
    int _footResetSlot;
    WindowDto _dto;
    LayoutDto _live; // the layout while the user drags (not yet confirmed by the service)
    string _buttonSignature = "";
    double _scroll; // the list is scrolled by pixels; the rows are drawn in a clipped viewport, so the one at the edge is cut instead of left out
    double _maxScroll;
    GameObject _viewport;
    bool _viewportUsed; // a list of this FillBody drew into the viewport (it is switched off only when none did, so its mask and letters are not switched off and on at every draw)
    double _rowStep = 24; // the height of one meter row (the drag distance that counts as one row)

    // the thin scroll bar at the right of a list that does not fit: where the list is, how many rows show of how many
    double _barTop, _barHeight;
    double _barVisible, _barTotal; // the height that shows and the height of the whole list
    Image _barTrack, _barThumb;
    readonly GameObject _grips; // lies like the body, but nothing in it is cut: the areas the scroll bars are dragged with
    ScrollGrip _barGrip;

    const double BarWidth = 3;     // the bar is this wide (as thin as the chat window's), at the right edge of the body
    const double BarRoom = 8;      // the rows of a list with a bar are this much narrower
    public int Failures;
    public bool Dead;

    public string Id { get; }

    public GameObject WindowObject => _window;

    public WindowView(UiRoot root, string id)
    {
        _root = root;
        Id = id;
        _window = UiKit.Node("Window_" + id, root.ParentOf(id));
        _panel = UiKit.Node("Panel", _window.transform);
        UiKit.Stretch(_panel);
        UiKit.Box("Background", _panel.transform, Panel, raycast: true); // catches the mouse wheel over empty areas
        UiKit.Stretch(_panel.transform.Find("Background").gameObject);
        UiKit.ScrollerPixels(_panel, () => _rowStep, Scrolled); // wheel and drag scroll the meter rows
        _panelGroup = _panel.AddComponent<CanvasGroup>();
        _body = UiKit.Node("Body", _panel.transform);
        _body.AddComponent<RectMask2D>();
        _grips = UiKit.Node("Grips", _panel.transform);
        _header = UiKit.Node("Header", _window.transform);
        UiKit.Box("Bar", _header.transform, Bar, raycast: true);
        UiKit.Stretch(_header.transform.Find("Bar").gameObject);
        _headerGroup = _header.AddComponent<CanvasGroup>();
        _title = UiKit.Text("Title", _header.transform, 15, Color.white, TextAlignmentOptions.MidlineLeft);
        _handle = UiKit.Node("Resize", _window.transform);
        var grip = UiKit.Box("Grip", _handle.transform, new Color(0.62f, 0.62f, 0.66f, 0.9f), raycast: true);
        grip.sprite = UiKit.Icon("grip"); // a grey right triangle in the corner
        UiKit.Stretch(grip.gameObject);

        // dragging the header moves the window, dragging the corner resizes it
        UiKit.Drag(_header.transform.Find("Bar").gameObject, delta =>
        {
            if (_dto == null) return;
            _live = LayoutMath.Moved(_live ?? _dto.Layout, delta.x, delta.y);
            ApplyLayout(_live);
        }, () =>
        {
            if (_live == null) return;
            _root.Send(new CommandDto { Window = Id, Action = CommandAction.Move, X = _live.X, Y = _live.Y });
            _live = null;
        });
        UiKit.Drag(grip.gameObject, delta =>
        {
            if (_dto == null) return;
            _live = LayoutMath.Resized(_live ?? _dto.Layout, delta.x, delta.y);
            ApplyLayout(_live);
        }, () =>
        {
            if (_live == null) return;
            _root.Send(new CommandDto { Window = Id, Action = CommandAction.Resize, W = _live.W, H = _live.H });
            _live = null;
        });
    }

    /// <summary>The wheel moved the meter rows (also called from the row icons: an object with its own event handler would otherwise swallow the wheel).</summary>
    /// <summary>Opens a page of our own repository in the browser. The game is the window in front when the button is pressed, so the browser comes up in front of it.</summary>
    static void OpenPage(string address)
    {
        if (address == null || !address.StartsWith("https://github.com/Miso-Nomika/", StringComparison.Ordinal)) return;
        try
        {
            AllowSetForegroundWindow(-1); // any program may now come to the front: Windows otherwise keeps a browser that is already running behind the game
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("foreground: " + e.Message);
        }

        Application.OpenURL(address);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);

    void Scrolled(double pixels)
    {
        if (_dto == null || _dto.Layout.Collapsed) return;
        var next = Math.Clamp(_scroll + pixels, 0, _maxScroll);
        if (Math.Abs(next - _scroll) < 0.5) return;
        _scroll = next;
        FillBody(_dto, _live ?? _dto.Layout);
    }

    /// <summary>Every frame. The gauges, the times and the rows of a window that is not <paramref name="drawn"/> now (the canvas is hidden) wait: they are right in the frame it is shown again.</summary>
    public void Tick(bool drawn)
    {
        _chatPanel?.Tick();
        if (!drawn) return;
        // a list whose rows come by changes: new rows arrived (the snapshot itself did not change), so the body is drawn again
        if (_dto != null && _feedDrawn >= 0 && !_dto.Bare && !_dto.Layout.Collapsed && FeedVersion(_dto) != _feedDrawn) FillBody(_dto, _live ?? _dto.Layout);
        if (_dto != null && (_dto.Bare || !_dto.Layout.Collapsed)) _strip?.Tick();
        if (_dto != null && !_dto.Layout.Collapsed) _formPanel?.Tick();
    }

    // ---- bare window: only the icons and one small corner handle

    const float BareGrip = 18f;   // width of the move handle
    const float GripHeight = 24f; // its height (the drag icon: 2 x 3 dots)
    GameObject _bareGrip;
    float _bareDragged;

    /// <summary>The window size of a bare window: the handle column plus the icons in one row (or one column).</summary>
    static (double W, double H) BareSize(WindowDto dto)
    {
        var widget = dto.Widgets.Find(w => w.Kind == WidgetKind.Icons);
        var count = widget?.Icons.Count ?? 0;
        var size = widget != null && widget.IconSize > 0 ? widget.IconSize : 48;
        const double gap = 6;
        if (count == 0) return (BareGrip + 2, GripHeight + 2);
        return widget.IconsVertical
            ? (BareGrip + 2 + size, Math.Max(GripHeight + 2, count * (size + gap) - gap))
            : (BareGrip + 2 + count * (size + gap) - gap, Math.Max(GripHeight + 2, size));
    }

    void EnsureBareGrip()
    {
        if (_bareGrip != null) return;
        var label = UiKit.Button("BareGrip", _window.transform, "", new Color(0.05f, 0.06f, 0.09f, 0.55f), () =>
        {
            if (_bareDragged < 4f) _root.OpenSettings(Id); // a click (not a drag) opens the settings window
            _bareDragged = 0f;
        });
        _bareGrip = label.transform.parent.gameObject;
        UiKit.Place(_bareGrip, 0, 0, BareGrip, GripHeight); // at once: a new node is as large as the default rectangle and sits in the middle until a layout places it
        // the handle shows the drag icon: two columns of three round dots
        var dots = UiKit.Box("Dots", _bareGrip.transform, new Color(0.86f, 0.9f, 0.96f, 0.95f));
        dots.sprite = UiKit.Icon("drag");
        dots.preserveAspect = true;
        UiKit.Stretch(dots.gameObject, 3, 3, 3, 3);

        UiKit.Drag(_bareGrip, delta =>
        {
            if (_dto == null) return;
            _bareDragged += Math.Abs(delta.x) + Math.Abs(delta.y);
            _live = LayoutMath.Moved(_live ?? _dto.Layout, delta.x, delta.y);
            ApplyLayout(_live);
        }, () =>
        {
            if (_live == null) return;
            _root.Send(new CommandDto { Window = Id, Action = CommandAction.Move, X = _live.X, Y = _live.Y });
            _live = null;
        });
    }

    void ApplyBare(WindowDto dto, LayoutDto layout)
    {
        EnsureBareGrip();
        _bareGrip.SetActive(true);
        _header.SetActive(false);
        _handle.SetActive(false);
        _panel.transform.Find("Background").GetComponent<Image>().enabled = false;
        _panelGroup.blocksRaycasts = false;
        _panelGroup.alpha = 1f;
        _body.SetActive(true);
        _grips.SetActive(false);
        ApplyLayout(layout);
        FillBody(dto, layout);
    }

    /// <summary>Moves the window under another canvas (the chat window, once its camera canvas exists); a window already there stays.</summary>
    public void MoveTo(Transform canvas)
    {
        if (_window == null || _window.transform.parent == canvas) return;
        _window.transform.SetParent(canvas, false);
        UiKit.SetLayer(_window, canvas.gameObject.layer);
    }

    public void Destroy()
    {
        Dead = true;
        if (_window != null) UnityEngine.Object.Destroy(_window);
    }

    readonly HashSet<string> _feedsOpened = new(); // the lists of this window whose rows come by changes, already asked for
    int _feedDrawn = -1; // the rows of those lists drawn last (-1: the window has none)

    /// <summary>Where the lists of the window that get their rows by changes stand (-1: there are none); it grows with every message they take.</summary>
    int FeedVersion(WindowDto dto)
    {
        var version = -1;
        foreach (var widget in dto.Widgets)
            if (widget.RowFeed && widget.Kind == WidgetKind.List)
                version = Math.Max(version, 0) + RowStore.Of(Id, widget.Id).Version;
        return version;
    }

    /// <summary>Draws the window. With <paramref name="onlyNew"/> (a snapshot) nothing is done when it is the object drawn last: the service sends a window again only when it changed.</summary>
    public void Apply(WindowDto dto, bool onlyNew = false)
    {
        if (onlyNew && ReferenceEquals(dto, _dto)) return;
        // a list whose rows come by changes, seen for the first time by this window (made again): all its rows are asked for unless they came a moment ago
        foreach (var widget in dto.Widgets)
            if (widget.RowFeed && widget.Kind == WidgetKind.List && _feedsOpened.Add(widget.Id))
                RowStore.Opened(Id, widget.Id, _root.Link);

        _dto = dto;
        var layout = _live ?? dto.Layout;
        if (dto.Bare)
        {
            ApplyBare(dto, layout);
            return;
        }

        if (_bareGrip != null) // it was bare before (the plugin changed): back to a normal window
        {
            _bareGrip.SetActive(false);
            _header.SetActive(true);
            _panel.transform.Find("Background").GetComponent<Image>().enabled = true;
        }

        ApplyLayout(layout);
        UiKit.SetText(_title, dto.Title);
        BuildButtons(dto);
        _body.SetActive(!layout.Collapsed);
        _grips.SetActive(!layout.Collapsed);
        _handle.SetActive(!layout.Collapsed);
        // with the header hidden the window is still moved by a small corner handle (the resize triangle stays); the window stays clickable
        var hidden = layout.HeaderHidden && !layout.Collapsed;
        if (hidden)
        {
            EnsureBareGrip();
            _bareGrip.SetActive(true);
        }
        else if (_bareGrip != null) _bareGrip.SetActive(false);
        if (!layout.Collapsed) FillBody(dto, layout);
    }

    void ApplyLayout(LayoutDto layout)
    {
        if (_dto != null && _dto.Bare)
        {
            var (bx, by, _, _) = LayoutMath.ToReferencePixels(layout);
            var (bw, bh) = BareSize(_dto);
            UiKit.Place(_window, bx, by, bw, bh);
            UiKit.Place(_body, BareGrip + 2, 0, Math.Max(1, bw - BareGrip - 2), bh);
            UiKit.Place(_bareGrip, 0, 0, BareGrip, GripHeight);
            return;
        }

        var (x, y, w, h) = LayoutMath.ToReferencePixels(layout);
        var height = layout.Collapsed ? Header : h;
        if (layout.Collapsed && _dto != null) w = CollapsedWidth(_dto);
        UiKit.Place(_window, x, y, w, height);
        _panelGroup.alpha = layout.Opacity / 100f;
        var hidden = layout.HeaderHidden && !layout.Collapsed; // title and buttons hidden: only the content is drawn
        _panelGroup.blocksRaycasts = true; // the window can always be clicked
        _header.SetActive(!hidden);
        if (hidden && _bareGrip != null) UiKit.Place(_bareGrip, 0, 0, BareGrip, GripHeight);
        _headerGroup.alpha = Math.Max(0.5f, layout.Opacity / 100f);
        UiKit.Place(_header, 0, 0, w, Header);
        UiKit.Place(_title.gameObject, 8, 0, Math.Max(10, w - 16), Header);
        var top = hidden ? 4 : Header + 2;
        UiKit.Place(_body, Pad, top, Math.Max(10, w - Pad * 2), Math.Max(10, height - top - 4));
        UiKit.Place(_grips, Pad, top, Math.Max(10, w - Pad * 2), Math.Max(10, height - top - 4));
        UiKit.Place(_handle, w - 16, height - 16, 16, 16);
        if (_buttons.Count > 0) PlaceButtons(w);
    }

    // ---- header buttons

    void BuildButtons(WindowDto dto)
    {
        var signature = string.Join("|", dto.FrameButtons.ConvertAll(b => b.Slot + b.Glyph + b.OpensSettings + b.OpensPrompt)) + dto.Layout.Collapsed + dto.Title;
        if (signature == _buttonSignature) return;
        _buttonSignature = signature;
        foreach (var button in _buttons) UnityEngine.Object.Destroy(button);
        _buttons.Clear();

        var layout = dto.Layout;
        if (layout.Collapsed)
        {
            // folded: only the name and a tiny "펼침"
            Add("icon:expand", () => _root.Send(new CommandDto { Window = Id, Action = CommandAction.Collapse, Value = "false" }));
            PlaceButtons(CollapsedWidth(dto));
            return;
        }

        Add("icon:dim", () => _root.Send(new CommandDto { Window = Id, Action = CommandAction.Opacity, Value = Math.Max(20, (_dto?.Layout.Opacity ?? 90) - 10).ToString() }));
        Add("icon:bright", () => _root.Send(new CommandDto { Window = Id, Action = CommandAction.Opacity, Value = Math.Min(100, (_dto?.Layout.Opacity ?? 90) + 10).ToString() }));
        var settingsShown = false;
        string settingsCaption = null;
        foreach (var frame in dto.FrameButtons)
        {
            var slot = frame.Slot;
            var caption = Caption(frame);
            if (caption.Length == 0) continue; // no caption: the button is not shown
            if (frame.OpensSettings || frame.OpensPrompt)
            {
                // settings and the translation prompt are one "설정" window drawn in the game
                if (settingsShown) continue;
                settingsShown = true;
                settingsCaption = caption; // placed right before the fold button, below
            }
            else
            {
                Add(caption, () => _root.Send(new CommandDto { Window = Id, Action = CommandAction.Press, Key = "frame:" + slot }));
            }
        }

        // opacity, then the plugin's own buttons (reset, clear), settings, and the fold button at the far right
        if (settingsCaption != null) Add(settingsCaption, () => _root.OpenSettings(Id));
        Add("icon:collapse", () => _root.Send(new CommandDto { Window = Id, Action = CommandAction.Collapse, Value = "true" }));

        PlaceButtons(LayoutMath.ToReferencePixels(layout).W);
    }

    void Add(string caption, Action click, Color? color = null)
    {
        var icon = caption.StartsWith("icon:", StringComparison.Ordinal) ? caption.Substring(5) : null;
        var sprite = icon != null ? UiKit.Icon(icon) : null;
        if (icon != null && sprite == null) caption = IconWords(icon); // no image: fall back to words
        var label = UiKit.Button("Btn_" + caption, _header.transform, sprite != null ? "" : caption, color ?? Button, click);
        if (sprite != null) UiKit.SetIcon(label, sprite);
        if (_dto != null && _dto.Layout.Collapsed) label.fontSize = 11;
        _buttons.Add(label.transform.parent.gameObject);
    }

    static string IconWords(string icon) => icon switch
    {
        "reset" => "초기화",
        "settings" => "설정",
        "trash" => "비움",
        "dim" => "투명-",
        "bright" => "투명+",
        "collapse" => "접기",
        "expand" => "펼침",
        _ => icon,
    };

    /// <summary>Width of a folded window: just the name and the small unfold button.</summary>
    static double CollapsedWidth(WindowDto dto) => Math.Min(LayoutMath.ToReferencePixels(dto.Layout).W, dto.Title.Length * 14 + 70);

    static string Caption(FrameButtonDto frame)
    {
        if (frame.OpensSettings || frame.OpensPrompt) return "icon:settings";
        return frame.Glyph switch
        {
            "\U0001F504" => "icon:reset", // the meter's reset button (its emoji is not in the font)
            "↻" => "icon:reset",
            "🗑️" or "🗑" => "icon:trash",
            _ => frame.Glyph,
        };
    }

    void PlaceButtons(double width)
    {
        // right to left; each button is as wide as its caption needs
        var x = width - 4;
        for (var i = _buttons.Count - 1; i >= 0; i--)
        {
            var label = _buttons[i].GetComponentInChildren<TextMeshProUGUI>();
            var w = Math.Max(34, label.text.Length * 13 + 14);
            x -= w;
            UiKit.Place(_buttons[i], x, 3, w, Header - 6);
            x -= 3;
        }

        // the title stops where the buttons start
        UiKit.Place(_title.gameObject, 8, 0, Math.Max(10, x - 8), Header);
    }

    // ---- body

    const double FootResetWidth = 22;

    /// <summary>The same reset button as the header's, at the end of the footer: only while the header is hidden (frame is null otherwise).</summary>
    void ShowFootReset(FrameButtonDto frame, double x, double y)
    {
        if (frame == null)
        {
            if (_footReset != null) _footReset.SetActive(false);
            return;
        }

        _footResetSlot = frame.Slot;
        if (_footReset == null)
        {
            var label = UiKit.Button("FootReset", _body.transform, "", Button, () => _root.Send(new CommandDto { Window = Id, Action = CommandAction.Press, Key = "frame:" + _footResetSlot }));
            var sprite = UiKit.Icon("reset");
            if (sprite != null) UiKit.SetIcon(label, sprite);
            else label.text = IconWords("reset");
            _footReset = label.transform.parent.gameObject;
        }

        _footReset.SetActive(true);
        UiKit.Place(_footReset, x, y + 1, FootResetWidth, 16);
    }

    void FillBody(WindowDto dto, LayoutDto layout)
    {
        var (_, _, width, height) = LayoutMath.ToReferencePixels(layout);
        var bodyWidth = Math.Max(10, width - Pad * 2);
        var bodyHeight = Math.Max(10, height - (layout.HeaderHidden && !layout.Collapsed ? 8 : Header + 6));
        double y = 0;
        _barTotal = _barVisible = 0;
        _feedDrawn = FeedVersion(dto);
        _viewportUsed = false;
        var rowIndex = 0;
        var labelIndex = 0;
        var chatShown = false;
        var iconsShown = false;
        var formShown = false;
        var footerShown = false;

        if (dto.Id == UiRoot.RootId)
        {
            // the system window lists the plugins as toggles; when the window is too small for all of them the wheel and a drag scroll the list,
            // and the "new version" line stays at the bottom
            const double step = 26, noticeHeight = 30;
            var plugins = dto.Settings.FindAll(item => item.Kind != "notice");
            var notice = dto.Settings.Find(item => item.Kind == "notice");
            _rowStep = step;
            var listHeight = bodyHeight - (notice != null ? noticeHeight : 0);
            var content = Math.Max(0, plugins.Count * step - 2);
            _maxScroll = Math.Max(0, content - listHeight);
            _scroll = Math.Clamp(_scroll, 0, _maxScroll);
            var rowWidth = bodyWidth;
            if (_maxScroll > 0)
            {
                rowWidth = bodyWidth - BarRoom;
                (_barTop, _barHeight, _barVisible, _barTotal) = (0, listHeight, listHeight, content);
            }

            var view = ListViewport(0, bodyWidth, listHeight);
            for (var i = Math.Max(0, (int)Math.Floor(_scroll / step)); i < plugins.Count; i++)
            {
                var plugin = plugins[i];
                var top = i * step - _scroll;
                if (top >= listHeight) break;
                var row = Row(rowIndex++, view);
                row.Place(0, top, rowWidth, 24);
                row.ShowChoice(plugin.Label, plugin.Value, state => _root.Send(new CommandDto { Window = UiRoot.RootId, Action = CommandAction.Plugin, Key = plugin.Key, Value = state }));
            }

            y = Math.Min(content, listHeight);
            if (notice != null)
            {
                // pressing it opens the release page in the browser
                var note = Row(rowIndex++);
                note.Place(0, Math.Max(y, bodyHeight - noticeHeight) + 4, bodyWidth, 24);
                var page = notice.Value;
                note.ShowLink("<color=#f2c94c>" + notice.Label + "</color>  <color=#9ea9bb>(눌러서 열기)</color>", () => OpenPage(page));
                y += noticeHeight;
            }
        }

        foreach (var widget in dto.Widgets)
        {
            switch (widget.Kind)
            {
                case WidgetKind.Label:
                {
                    if (widget.Text.Length == 0) break; // nothing to say: no empty line
                    var label = Label(labelIndex++);
                    var lines = widget.Text.Split('\n').Length;
                    var h = Math.Max(20, lines * 19);
                    UiKit.Place(label.gameObject, 0, y, bodyWidth, h);
                    UiKit.SetText(label, widget.Text);
                    label.gameObject.SetActive(true);
                    y += h + 2;
                    break;
                }
                case WidgetKind.Stepper:
                {
                    var stepperId = widget.Id;
                    var row = Row(rowIndex++);
                    row.Place(0, y, bodyWidth, 26);
                    row.ShowStepper(widget.Title, widget.Text, direction => _root.Send(new CommandDto { Window = Id, Action = CommandAction.Press, Key = "step:" + stepperId + ":" + direction }));
                    y += 30;
                    break;
                }
                case WidgetKind.Form when !formShown:
                {
                    // a form takes the rest of the body: its rows share that height
                    formShown = true;
                    _formPanel ??= new FormPanel(_root, Id, _body.transform, _grips.transform);
                    y += _formPanel.Apply(widget, y, bodyWidth, Math.Max(40, bodyHeight - y));
                    break;
                }
                case WidgetKind.Meter:
                case WidgetKind.List:
                {
                    var rows = widget.RowFeed ? RowStore.Of(Id, widget.Id).Rows : widget.Rows; // rows that come by changes are kept apart from the snapshot
                    var step = widget.RowHeight > 0 ? widget.RowHeight : 26;
                    _rowStep = step;
                    if (rows.Count == 0 && widget.Empty.Length > 0)
                    {
                        var label = Label(labelIndex++);
                        UiKit.Place(label.gameObject, 0, y, bodyWidth, 22);
                        UiKit.SetText(label, "<color=#9ea9bb>" + widget.Empty + "</color>");
                        label.gameObject.SetActive(true);
                        y += 24;
                    }

                    // the mouse wheel scrolls the rows when there are more than fit
                    var footerHeight = widget.Place.Length > 0 ? 18 : 0; // place, channel, coordinates and the fight clock
                    var listHeight = bodyHeight - footerHeight;
                    var size = widget.TextSize > 0 ? widget.TextSize : 15;
                    int StepOf(int index) => rows[index].Height > 0 ? rows[index].Height : step; // a row can be thinner than the rest
                    var viewHeight = Math.Max(1, listHeight - y); // the list has its own clipped viewport that ends above the footer
                    double content = 0;
                    for (var i = 0; i < rows.Count; i++) content += StepOf(i);
                    _maxScroll = Math.Max(0, content - viewHeight);
                    _scroll = Math.Clamp(_scroll, 0, _maxScroll);
                    var meterWidth = bodyWidth;
                    if (_maxScroll > 0)
                    {
                        meterWidth = bodyWidth - BarRoom;
                        (_barTop, _barHeight, _barVisible, _barTotal) = (y, viewHeight, viewHeight, content);
                    }

                    var meterView = ListViewport(y, bodyWidth, viewHeight);
                    double top = -_scroll;
                    for (var i = 0; i < rows.Count; i++)
                    {
                        var data = rows[i];
                        var rowStep = StepOf(i);
                        var rowTop = top;
                        top += rowStep;
                        if (rowTop + rowStep <= 0) continue; // above the viewport
                        if (rowTop >= viewHeight) break; // below it
                        var row = Row(rowIndex++, meterView);
                        row.Place(0, rowTop, meterWidth, rowStep - (data.Gap >= 0 ? data.Gap : 2));
                        var rowSize = data.Height > 0 ? Math.Min(size, Math.Max(9, rowStep - 7)) : size; // a thinner row has smaller letters
                        row.ShowMeter(data, rowSize, System.IO.Path.Combine(_root.AssetsRoot, Id, "assets"), key => _root.Send(new CommandDto { Window = Id, Action = CommandAction.Press, Key = "row:" + key }));
                    }

                    y += Math.Min(content, viewHeight);

                    if (footerHeight > 0)
                    {
                        footerShown = true;
                        _footPlace ??= UiKit.Text("FootPlace", _body.transform, 13, Muted, TextAlignmentOptions.MidlineLeft);
                        _footTime ??= UiKit.Text("FootTime", _body.transform, 13, Color.white, TextAlignmentOptions.MidlineRight);
                        _footPlace.fontSize = _footTime.fontSize = Math.Max(10, size - 2);
                        var timeWidth = Math.Max(60, widget.Elapsed.Length * size * 0.7);
                        var resetFrame = layout.HeaderHidden && !layout.Collapsed ? dto.FrameButtons.Find(frame => Caption(frame) == "icon:reset") : null;
                        var resetRoom = resetFrame != null ? FootResetWidth + 4 : 0; // the clock moves left and the button takes its place
                        UiKit.Place(_footPlace.gameObject, 4, bodyHeight - footerHeight + FootDrop, Math.Max(10, bodyWidth - timeWidth - GripRoom - resetRoom - 8), footerHeight);
                        UiKit.Place(_footTime.gameObject, bodyWidth - timeWidth - GripRoom - resetRoom, bodyHeight - footerHeight + FootDrop, timeWidth, footerHeight); // left of the resize triangle
                        ShowFootReset(resetFrame, bodyWidth - GripRoom - FootResetWidth, bodyHeight - footerHeight + FootDrop);
                        UiKit.SetText(_footPlace, Escape(widget.Place));
                        UiKit.SetText(_footTime, widget.Elapsed);
                        _footPlace.gameObject.SetActive(true);
                        _footTime.gameObject.SetActive(true);
                    }

                    break;
                }
                case WidgetKind.Icons when !iconsShown:
                {
                    iconsShown = true;
                    _strip ??= new IconStrip(_body.transform, key => _root.Send(new CommandDto { Window = Id, Action = CommandAction.Press, Key = "icon:" + key }), key => _root.Send(new CommandDto { Window = Id, Action = CommandAction.Press, Key = "icon-remove:" + key }), _root);
                    if (widget.IconsClickable && dto.Widgets.Exists(w => w.Kind is WidgetKind.Meter or WidgetKind.List))
                    {
                        // icons above a list of rows (the targeting window): all of them are drawn, and the scrolling stays with the list of rows below
                        y += _strip.Apply(widget, y, bodyWidth);
                    }
                    else if (widget.IconsClickable)
                    {
                        // a list of skills: the wheel and a drag move it by rows when more rows are there than fit
                        var (size, step) = IconStrip.ListMetrics(widget);
                        _rowStep = step;
                        var head = IconStrip.HeaderHeightOf(widget); // columns have their titles above the rows
                        var total = IconStrip.TotalRows(widget);
                        var room = Math.Max(step, bodyHeight - y - head);
                        var content = Math.Max(0, total * step - (step - size));
                        _maxScroll = Math.Max(0, content - room);
                        _scroll = Math.Clamp(_scroll, 0, _maxScroll);
                        var listWidth = bodyWidth;
                        if (_maxScroll > 0)
                        {
                            listWidth = bodyWidth - BarRoom;
                            (_barTop, _barHeight, _barVisible, _barTotal) = (y + head, room, room, content);
                        }

                        var stripView = ListViewport(y + head, bodyWidth, room);
                        y += _strip.Apply(widget, y, listWidth, _scroll, room, stripView, layout.HeaderHidden ? BareGrip - Pad : 0); // the column title steps right of the move handle
                    }
                    else
                    {
                        y += _strip.Apply(widget, y, dto.Bare ? 100000 : bodyWidth);
                    }

                    break;
                }
                case WidgetKind.Chat when !chatShown:
                {
                    chatShown = true;
                    _chatPanel ??= new ChatPanel(_root, Id, _body.transform);
                    _chatPanel.Apply(widget, 0, y, bodyWidth, Math.Max(40, bodyHeight - y), layout.Channels, widget.LineGap);
                    break;
                }
            }
        }

        UpdateScrollBar(bodyWidth);

        // hide what this snapshot does not use
        for (var i = rowIndex; i < _rows.Count; i++) _rows[i].Hide();
        for (var i = labelIndex; i < _labels.Count; i++) _labels[i].gameObject.SetActive(false);
        if (!chatShown && _chatPanel != null) _chatPanel.Hide();
        if (!iconsShown && _strip != null) _strip.Hide();
        if (!formShown && _formPanel != null) _formPanel.Hide();
        if (!_viewportUsed && _viewport != null && _viewport.activeSelf) _viewport.SetActive(false);
        if (!footerShown && _footPlace != null)
        {
            _footPlace.gameObject.SetActive(false);
            _footTime.gameObject.SetActive(false);
            if (_footReset != null) _footReset.SetActive(false);
        }

    }

    /// <summary>The thin bar at the right: its thumb is as long as the share of the rows that shows and sits where the list is scrolled to.</summary>
    void UpdateScrollBar(double bodyWidth)
    {
        if (_barTotal <= _barVisible || _barHeight < 24)
        {
            if (_barTrack != null)
            {
                _barTrack.gameObject.SetActive(false);
                _barThumb.gameObject.SetActive(false);
            }

            _barGrip?.Hide();

            return;
        }

        _barTrack ??= UiKit.Box("ScrollTrack", _body.transform, new Color(1f, 1f, 1f, 0.10f));
        _barThumb ??= UiKit.Box("ScrollThumb", _body.transform, new Color(1f, 1f, 1f, 0.5f));
        var thumb = Math.Min(_barHeight, Math.Max(18, _barHeight * _barVisible / _barTotal));
        var offset = ScrollBarMath.ThumbTop(_scroll, _maxScroll, _barHeight - thumb);
        UiKit.Place(_barTrack.gameObject, bodyWidth - BarWidth, _barTop, BarWidth, _barHeight);
        UiKit.Place(_barThumb.gameObject, bodyWidth - BarWidth, _barTop + offset, BarWidth, thumb);
        _barTrack.gameObject.SetActive(true);
        _barThumb.gameObject.SetActive(true);
        _barTrack.transform.SetAsLastSibling(); // above the rows
        _barThumb.transform.SetAsLastSibling();
        _barGrip ??= new ScrollGrip(_grips.transform, _body.transform, () => _rowStep, () => _scroll, Scrolled);
        _barGrip.Place(_body.transform, bodyWidth, _barTop, _barHeight, thumb, _maxScroll);
    }

    /// <summary>The rows of this window whose value follows the player are written again (<see cref="LiveView"/>).</summary>
    public void RefreshLive()
    {
        foreach (var row in _rows) row.RefreshLive();
    }

    public bool AnyLive()
    {
        foreach (var row in _rows)
            if (row.IsLive) return true;
        return false;
    }

    RowView Row(int index, Transform parent = null)
    {
        while (_rows.Count <= index) _rows.Add(new RowView(_root, _body.transform, Scrolled));
        _rows[index].SetParent(parent ?? _body.transform);
        return _rows[index];
    }

    /// <summary>The clipped box a scrolling list is drawn in: from <paramref name="y"/> down for <paramref name="height"/> (what is under its edge is cut, never drawn over what lies beside it).</summary>
    Transform ListViewport(double y, double width, double height)
    {
        _viewport ??= UiKit.Viewport("ListViewport", _body.transform);
        UiKit.Place(_viewport, 0, y, width, Math.Max(1, height));
        if (!_viewport.activeSelf) _viewport.SetActive(true);
        _viewportUsed = true;
        return _viewport.transform;
    }

    TextMeshProUGUI Label(int index)
    {
        while (_labels.Count <= index)
            _labels.Add(UiKit.Text("Label", _body.transform, 15, Color.white, TextAlignmentOptions.TopLeft));
        var text = _labels[index];
        text.enableWordWrapping = true;
        text.overflowMode = TextOverflowModes.Overflow;
        return text;
    }

    // user text must not open TMP tags
    static string Escape(string text) => text.Replace("<", "<​");

    /// <summary>The number of letters of a text that are drawn: what stands between "&lt;" and "&gt;" is a tag.</summary>
    static int VisibleLength(string text)
    {
        var count = 0;
        var tag = false;
        foreach (var letter in text)
        {
            if (letter == '<') tag = true;
            else if (letter == '>' && tag) tag = false;
            else if (!tag) count++;
        }

        return count;
    }

    /// <summary>One reusable row: meter bar with rank, job icon, imagine icons, name and value (or a toggle line in the system window).</summary>
    sealed class RowView
    {
        readonly GameObject _root;
        readonly Image _fill;
        readonly Image _back;
        Image _stripe; // a thin colour stripe at the left edge, made when a row asks for it
        CanvasGroup _group; // the see-through of the whole row, made when a row asks for it
        System.Collections.Generic.List<double> _live; // the place the value tells the way to (null: a plain value)

        string LiveText() => StarOverlay.Ingame.Protocol.LiveDistance.Text(_live[0] - LiveView.X, _live[1] - LiveView.Y, _live[2] - LiveView.Z, LiveView.Yaw);

        public bool IsLive => _live != null && _root.activeInHierarchy;

        /// <summary>A row whose value follows the player: written again from where the player stands now (only the letters change; nothing else is laid out).</summary>
        public void RefreshLive()
        {
            if (_live == null || !LiveView.Known || !_root.activeInHierarchy) return;
            UiKit.SetText(_right, LiveText());
        }
        readonly TextMeshProUGUI _rank;
        readonly TextMeshProUGUI _left;
        readonly TextMeshProUGUI _right;
        readonly Image[] _icons = new Image[5]; // job, imagine 1, imagine 2, cuisine, syrup
        readonly string[] _tips = new string[5];
        readonly UiRoot _ui;
        readonly Action<double> _scrolled;
        readonly GameObject[] _actionButtons = new GameObject[2]; // the buttons at the right end of a row (accept, reject)
        readonly TextMeshProUGUI[] _actionLabels = new TextMeshProUGUI[2];
        readonly Image[] _actionBacks = new Image[2];
        readonly Image[] _actionMarks = new Image[2]; // the check or the cross on a button
        readonly string[] _actionKeys = new string[2];
        Action<string> _press;
        UnityEngine.Events.UnityAction _action;
        readonly UnityEngine.UI.Button _button;
        double _w;
        double _h;

        public RowView(UiRoot ui, Transform parent, Action<double> scrolled)
        {
            _ui = ui;
            _scrolled = scrolled;
            _root = UiKit.Node("Row", parent);
            _back = UiKit.Box("Back", _root.transform, new Color(1f, 1f, 1f, 0.06f));
            UiKit.Stretch(_back.gameObject);
            _fill = UiKit.Box("Fill", _root.transform, Color.gray);
            _rank = UiKit.Text("Rank", _root.transform, 15, Color.white, TextAlignmentOptions.MidlineLeft);
            for (var i = 0; i < _icons.Length; i++)
            {
                var image = _icons[i] = UiKit.Box("Icon" + i, _root.transform, Color.white, raycast: true);
                var slot = i;
                var target = image.gameObject;
                UiKit.Hover(target, () => _ui.ShowTip(target, _tips[slot]), () => _ui.HideTip(target)); // the note appears while the cursor rests on the icon
            }
            _left = UiKit.Text("Left", _root.transform, 15, Color.white, TextAlignmentOptions.MidlineLeft);
            _right = UiKit.Text("Right", _root.transform, 14, Color.white, TextAlignmentOptions.MidlineRight);
            _button = _root.AddComponent<UnityEngine.UI.Button>();
            _root.AddComponent<Image>().color = new Color(0, 0, 0, 0.001f);
            _button.interactable = false;
        }

        /// <summary>Moves the row under another parent (the clipped viewport of a scrolling list, or the body).</summary>
        public void SetParent(Transform parent)
        {
            if (_root.transform.parent != parent) _root.transform.SetParent(parent, false);
        }

        public void Place(double x, double y, double w, double h)
        {
            _w = w;
            _h = h;
            UiKit.Place(_root, x, y, w, h);
            UiKit.Stretch(_back.gameObject);
            _back.color = new Color(1f, 1f, 1f, 0.06f); // the usual look: a row may have asked for another one before
            if (_stripe != null) _stripe.gameObject.SetActive(false);
            if (_group != null) _group.alpha = 1f; // the usual look: a row may have been faded before
            _live = null; // a row that follows the player says so again in ShowMeter
            _root.SetActive(true);
        }

        /// <summary>The buttons at the right end of the row; returns the width they take (0 when the row has none).</summary>
        double ShowActions(List<RowActionDto> actions)
        {
            for (var i = 0; i < _actionButtons.Length; i++)
                if (_actionButtons[i] != null) _actionButtons[i].SetActive(false);
            if (actions == null || actions.Count == 0) return 0;
            var count = Math.Min(actions.Count, _actionButtons.Length);
            var width = Math.Max(30, _h * 1.5);
            var height = Math.Max(14, _h - 6);
            for (var i = 0; i < count; i++)
            {
                if (_actionButtons[i] == null)
                {
                    var slot = i;
                    var label = UiKit.Button("Action" + i, _root.transform, "", Color.gray, () =>
                    {
                        if (_actionKeys[slot] != null) _press?.Invoke(_actionKeys[slot]);
                    });
                    _actionButtons[i] = label.transform.parent.gameObject;
                    _actionLabels[i] = label;
                    _actionBacks[i] = _actionButtons[i].GetComponent<Image>();
                    var mark = UiKit.Box("Mark", _actionButtons[i].transform, Color.white);
                    mark.preserveAspect = true;
                    UiKit.Stretch(mark.gameObject, 4, 3, 4, 3);
                    _actionMarks[i] = mark;
                    UiKit.ScrollerPixels(_actionButtons[i], () => 24, _scrolled); // the wheel and a drag over a button still move the list
                }

                _actionKeys[i] = actions[i].Key;
                _actionBacks[i].color = UiKit.Rgb(actions[i].Color == 0 ? 0x4A90D9 : actions[i].Color, 0.9f);
                _actionLabels[i].fontSize = (float)Math.Max(10, height * 0.5);
                var picture = actions[i].Icon == "check" ? MarkArt.Check : actions[i].Icon == "cross" ? MarkArt.Cross : null;
                _actionMarks[i].gameObject.SetActive(picture != null);
                _actionMarks[i].sprite = picture;
                UiKit.SetText(_actionLabels[i], picture != null ? "" : Escape(actions[i].Label));
                UiKit.Place(_actionButtons[i], _w - 4 - (count - i) * (width + 3) + 3, (_h - height) / 2, width, height);
                _actionButtons[i].SetActive(true);
            }

            return count * (width + 3);
        }

        public void ShowMeter(RowDto row, int size, string assets, Action<string> press = null)
        {
            HideChoices();
            _press = press;
            var actionsWidth = ShowActions(row.Actions);
            if (row.Faded && _group == null) _group = _root.AddComponent<CanvasGroup>();
            if (_group != null) _group.alpha = row.Faded ? 0.4f : 1f;
            var bar = UiKit.Rt(_fill.gameObject);
            bar.anchorMin = Vector2.zero;
            bar.anchorMax = new Vector2((float)Math.Clamp(row.Bar, 0, 1), 1f); // exactly the ratio: 0% damage is an empty bar
            bar.offsetMin = Vector2.zero;
            bar.offsetMax = Vector2.zero;
            _fill.color = UiKit.Rgb(row.BarColor == 0 ? 0x4A90D9 : row.BarColor, row.Dead ? 0.25f : row.FillOpacity > 0 ? row.FillOpacity / 100f : 0.55f);
            if (row.BackOpacity > 0) _back.color = UiKit.Rgb(row.BackColor == 0 ? 0xFFFFFF : row.BackColor, row.BackOpacity / 100f);
            if (row.StripeColor != 0)
            {
                if (_stripe == null)
                {
                    _stripe = UiKit.Box("Stripe", _root.transform, Color.white);
                    _stripe.transform.SetSiblingIndex(_fill.transform.GetSiblingIndex() + 1); // above the bar, under the texts
                }

                UiKit.Place(_stripe.gameObject, 0, 0, 3, _h);
                _stripe.color = UiKit.Rgb(row.StripeColor, 1f);
                _stripe.gameObject.SetActive(true);
            }

            _rank.gameObject.SetActive(true);
            _left.gameObject.SetActive(true);
            var ink = row.TextColor != 0 ? UiKit.Rgb(row.TextColor) : Color.white; // the colour of a dead person comes with the row (MeterColors.Dead)
            var icon = Math.Max(14, _h - 8);
            var x = row.StripeColor != 0 ? 8.0 : 4.0;
            _rank.fontSize = size;
            _rank.color = ink;
            UiKit.SetText(_rank, row.Rank);
            var rankWidth = row.Rank.Length == 0 ? 0 : size * 0.62 * Math.Max(3, row.Rank.Length); // a row without a rank text (the party list) starts at the left edge
            UiKit.Place(_rank.gameObject, x, 0, rankWidth, _h);
            x += rankWidth + (row.Rank.Length == 0 ? 0 : 4);

            if (row.ProfessionId >= 0)
            {
                var sprite = GameImages.Profession(row.ProfessionId); // the game's own class picture
                _tips[0] = null;
                x = Icon(0, x, icon, sprite, row.IconColor != 0 ? UiKit.Rgb(row.IconColor) : Color.white, row.ProfessionId == 0);
            }
            else
            {
                _icons[0].gameObject.SetActive(false);
            }

            for (var i = 0; i < 2; i++)
            {
                if (i < row.Imagines.Count)
                {
                    var file = System.IO.Path.GetFileName(row.Imagines[i].Icon.Replace('\\', '/'));
                    if (file.Length > 0 && !file.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) file += ".png";
                    var sprite = file.Length == 0 ? null : UiKit.LibraryPicture(System.IO.Path.Combine(assets, "imagines", file));
                    var imagine = row.Imagines[i];
                    _tips[1 + i] = imagine.Name.Length == 0 ? null : imagine.Tier > 0 ? $"{imagine.Name} ({imagine.Tier})" : imagine.Name;
                    x = Icon(1 + i, x, icon, sprite, Color.white, file.Length == 0); // not equipped: an invisible placeholder keeps the columns aligned
                }
                else
                {
                    _icons[1 + i].gameObject.SetActive(false);
                }
            }

            _right.fontSize = Math.Max(8, size - 1);
            _right.color = ink;
            _live = row.Live is { Count: 3 } live ? live : null;
            UiKit.SetText(_right, _live != null && LiveView.Known ? LiveText() : row.Value); // a value that follows the player: written from where the player stands now
            var column = !string.IsNullOrEmpty(row.ValueColumn);
            _right.alignment = column ? TextAlignmentOptions.MidlineLeft : TextAlignmentOptions.MidlineRight; // the rows are reused: set every time
            var valueWidth = column
                ? Math.Min(_w * 0.7 - actionsWidth, _right.GetPreferredValues(row.ValueColumn, 100000f, 0f).x + 6) // the measured width of the widest value: every row's value starts at the same line and is never cut
                : Math.Min(_w * 0.62 - actionsWidth * 0.5, Math.Max(40, VisibleLength(row.Value) * (size - 1) * 0.56 + 8)); // the tags are not drawn: only the letters count
            UiKit.Place(_right.gameObject, _w - actionsWidth - valueWidth - 6, 0, valueWidth, _h);

            // cuisine and syrup icons sit left of the value
            var mealX = _w - actionsWidth - valueWidth - 10;
            var meals = 0;
            if (row.Syrup)
            {
                mealX -= icon + 2;
                _tips[4] = row.SyrupEffect.Length > 0 ? row.SyrupEffect : "시럽";
                Icon(4, mealX, icon, UiKit.Icon("syrup"), Color.white, false);
                meals++;
            }
            else
            {
                _icons[4].gameObject.SetActive(false);
            }

            if (row.Cuisine)
            {
                mealX -= icon + 2;
                _tips[3] = row.CuisineEffect.Length > 0 ? row.CuisineEffect : "요리";
                Icon(3, mealX, icon, UiKit.Icon("food"), Color.white, false);
                meals++;
            }
            else
            {
                _icons[3].gameObject.SetActive(false);
            }
            _left.fontSize = size;
            // a name that must not be cut: the letters shrink to fit (down to about two thirds) and may wrap to a second line; the rows are reused, so this is set every time
            _left.enableAutoSizing = row.FitName;
            _left.fontSizeMax = size;
            _left.fontSizeMin = row.FitName ? Math.Max(8, (int)Math.Round(size * 0.65)) : size;
            _left.enableWordWrapping = row.FitName;
            _left.overflowMode = row.FitName ? TextOverflowModes.Overflow : TextOverflowModes.Ellipsis;
            _left.color = ink;
            UiKit.SetText(_left, row.RichName ? row.Name : Escape(row.Name));
            UiKit.Place(_left.gameObject, x, 0, Math.Max(8, _w - actionsWidth - valueWidth - 10 - meals * (icon + 2) - x), _h);
            _left.alpha = row.Dead ? 0.55f : 1f;
            _button.interactable = false;
        }

        double Icon(int slot, double x, double size, Sprite sprite, Color tint, bool blank)
        {
            var image = _icons[slot];
            image.gameObject.SetActive(true);
            image.sprite = sprite;
            image.preserveAspect = true;
            image.color = sprite != null ? tint : blank ? new Color(1f, 1f, 1f, 0f) : new Color(tint.r, tint.g, tint.b, 0.35f); // blank = nothing to show: fully transparent
            UiKit.Place(image.gameObject, x, (_h - size) / 2, size, size);
            return x + size + 3;
        }

        public void ShowToggle(string label, bool on, Action click)
        {
            HideChoices(); // a row that was a choice or a stepper before is a plain row again
            var bar = UiKit.Rt(_fill.gameObject);
            bar.anchorMin = Vector2.zero;
            bar.anchorMax = new Vector2(1f, 1f);
            bar.offsetMin = Vector2.zero;
            bar.offsetMax = Vector2.zero;
            _fill.color = on ? new Color(0.2f, 0.5f, 0.35f, 0.55f) : new Color(0.35f, 0.35f, 0.4f, 0.35f);
            _rank.gameObject.SetActive(false);
            foreach (var icon in _icons) icon.gameObject.SetActive(false);
            _left.fontSize = 15;
            _left.color = Color.white;
            _left.gameObject.SetActive(true);
            UiKit.Place(_left.gameObject, 6, 0, _w * 0.58, _h);
            UiKit.SetText(_left, (on ? "켜짐  " : "꺼짐  ") + Escape(label));
            UiKit.SetText(_right, "");
            _button.onClick.RemoveAllListeners();
            _action = (UnityEngine.Events.UnityAction)(() =>
            {
                try
                {
                    click();
                }
                catch (Exception e)
                {
                    Plugin.L.LogWarning("toggle: " + e.Message);
                }
            });
            _button.onClick.AddListener(_action);
            _button.interactable = true;
        }

        /// <summary>A line that is a link: text already formatted, no on/off look, pressing it runs <paramref name="click"/>.</summary>
        public void ShowLink(string text, Action click)
        {
            ShowToggle("", true, click);
            _fill.color = new Color(0.95f, 0.78f, 0.3f, 0.18f);
            UiKit.Place(_left.gameObject, 6, 0, _w - 12, _h);
            UiKit.SetText(_left, text);
        }

        public void Hide() => _root.SetActive(false);

        static readonly string[] States = { "on", "hidden", "invisible", "off" };
        static readonly string[] StateCaptions = { "켜기", "상단탭 숨김", "숨김", "끄기" };
        readonly GameObject[] _stateButtons = new GameObject[4];
        readonly Image[] _stateBack = new Image[4];

        /// <summary>A plugin line of the system window: its name on the left and, on the right, three buttons: on, header hidden, off.</summary>
        public void ShowChoice(string label, string state, Action<string> pick)
        {
            ShowToggle(label, state != "off", () => { });
            UiKit.Place(_left.gameObject, 6, 0, Math.Max(40, _w - 216), _h);
            UiKit.SetText(_left, Escape(label));
            _button.interactable = false; // only the four buttons act
            var widths = new[] { 40.0, 76.0, 40.0, 40.0 };
            var x = _w - 4;
            for (var i = States.Length - 1; i >= 0; i--)
            {
                x -= widths[i];
                var index = i;
                if (_stateButtons[i] == null)
                {
                    var caption = UiKit.Button("State_" + States[i], _root.transform, StateCaptions[i], Color.gray, () => _statePick?.Invoke(States[index]));
                    _stateButtons[i] = caption.transform.parent.gameObject;
                    _stateBack[i] = _stateButtons[i].GetComponent<Image>();
                    caption.fontSize = 12;
                }

                _stateButtons[i].SetActive(true);
                _stateBack[i].color = States[i] == state ? (States[i] == "off" ? new Color(0.6f, 0.25f, 0.25f, 1f) : new Color(0.2f, 0.5f, 0.38f, 1f)) : new Color(0.22f, 0.3f, 0.45f, 0.75f);
                UiKit.Place(_stateButtons[i], x, 2, widths[i], Math.Max(10, _h - 4));
                x -= 3;
            }

            _statePick = pick;
        }

        Action<string> _statePick;

        void HideChoices()
        {
            foreach (var button in _actionButtons)
                if (button != null) button.SetActive(false);
            foreach (var button in _stateButtons)
                if (button != null) button.SetActive(false);
            foreach (var button in _stepButtons)
                if (button != null) button.SetActive(false);
            if (_stepValue != null) _stepValue.gameObject.SetActive(false);
        }

        readonly GameObject[] _stepButtons = new GameObject[2];
        TextMeshProUGUI _stepValue;
        Action<int> _stepPick;

        const double StepButton = 26, StepValue = 64;

        /// <summary>A row "label  [-] value [+]": the buttons step a value of the plugin down or up.</summary>
        public void ShowStepper(string label, string value, Action<int> step)
        {
            ShowToggle("", true, () => { });
            _fill.color = new Color(0.22f, 0.3f, 0.45f, 0.3f);
            _button.interactable = false; // only the two buttons act
            UiKit.Place(_left.gameObject, 6, 0, Math.Max(30, _w - (StepButton * 2 + StepValue + 14)), _h);
            UiKit.SetText(_left, Escape(label));
            if (_stepValue == null)
            {
                _stepValue = UiKit.Text("StepValue", _root.transform, 14, Color.white, TextAlignmentOptions.Center);
                for (var i = 0; i < 2; i++)
                {
                    var direction = i == 0 ? -1 : 1;
                    var caption = UiKit.Button("Step_" + (i == 0 ? "minus" : "plus"), _root.transform, i == 0 ? "−" : "+", new Color(0.22f, 0.3f, 0.45f, 0.9f), () => _stepPick?.Invoke(direction));
                    caption.fontSize = 16;
                    _stepButtons[i] = caption.transform.parent.gameObject;
                }
            }

            var plusX = _w - 4 - StepButton;
            var valueX = plusX - 3 - StepValue;
            var minusX = valueX - 3 - StepButton;
            UiKit.Place(_stepButtons[0], minusX, 2, StepButton, Math.Max(10, _h - 4));
            UiKit.Place(_stepButtons[1], plusX, 2, StepButton, Math.Max(10, _h - 4));
            UiKit.Place(_stepValue.gameObject, valueX, 0, StepValue, _h);
            UiKit.SetText(_stepValue, Escape(value));
            foreach (var button in _stepButtons) button.SetActive(true);
            _stepValue.gameObject.SetActive(true);
            _stepPick = step;
        }
    }
}