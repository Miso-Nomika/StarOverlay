using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using StarOverlay.Ingame.Protocol;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// The settings window of one plugin, drawn in the game (no separate process or window): a settings tab with toggles,
/// number steppers, choices and buttons, and, for plugins with fight records, a records tab (list, details, delete).
/// The content is rebuilt only when it changes, so drags and clicks are never interrupted.
/// </summary>
internal sealed partial class SettingsView
{
    const float Header = 30f;
    const float Pad = 8f;
    const float RowHeight = 30f;
    const float GroupHeight = 28f;
    const float GroupInset = 12f; // the settings of a group are set in by this much, with a line down their left side
    const float GroupGap = 8f;    // the empty space above a group's heading (not above the first one)
    const float SubHeight = 24f;  // the heading of a group inside a group (a setting that depends on a toggle) is smaller
    const float SubGap = 6f;
    const float LevelStep = 16f;  // each step of depth (a toggle's settings, the settings of one of those) sets a row in by this much, with a line down the left for each step
    static readonly Color GroupAccent = new(0.4f, 0.7f, 1f, 1f);
    static readonly Color GroupBar = new(0.3f, 0.55f, 0.9f, 0.24f);

    static readonly Color Panel = new(0.07f, 0.08f, 0.1f, 0.94f);
    static readonly Color Bar = new(0.12f, 0.14f, 0.18f, 1f);
    static readonly Color Button = new(0.22f, 0.3f, 0.45f, 1f);
    static readonly Color ButtonOn = new(0.2f, 0.5f, 0.38f, 1f);
    static readonly Color ButtonWarn = new(0.6f, 0.25f, 0.25f, 1f);
    static readonly Color Row = new(1f, 1f, 1f, 0.06f);
    static readonly Color RowSelected = new(0.35f, 0.5f, 0.8f, 0.35f);

    readonly UiRoot _root;
    readonly string _plugin;
    readonly GameObject _window;
    readonly GameObject _panel;
    readonly GameObject _header;
    readonly TextMeshProUGUI _title;
    readonly GameObject _body;
    readonly GameObject _grips; // lies like the body, but nothing in it is cut or drawn anew: the areas the scroll bars are dragged with
    readonly GameObject _handle;
    readonly List<GameObject> _buttons = new();
    WindowDto _dto;
    LayoutDto _live;
    string _signature = "";
    string _headerSignature = "";
    string _tab = "settings";
    List<RecordHeadDto> _heads = new();
    readonly HashSet<string> _checked = new(); // records ticked for the bulk delete
    string _comboOpen = "";            // the key of the choice list that is open (a combo box)
    (SettingDto Setting, double Y, double Right, double Width)? _comboRow; // where its box is, so the list can be drawn under it
    RecordDto _record;
    string _selectedPlayer = "";
    string _detail = "damage";
    double _rScroll; // the lists of the records are scrolled by pixels too (each draws its rows in a clipped box)
    double _pScroll;
    double _sScroll;
    double _bScroll;
    double _scroll; // the settings list is scrolled by pixels: a row at the edge is cut by the body mask instead of waiting until it fits
    const double SettingsStep = 20; // the wheel moves three of these
    double _settingsMax;   // how far the settings list can be scrolled, as of the last time it was drawn
    Transform _settingsContent; // where the rows of the settings list are (the open choice list is drawn there too)

    public bool Dead;

    public SettingsView(UiRoot root, string plugin)
    {
        _root = root;
        _plugin = plugin;
        _window = UiKit.Node("Settings_" + plugin, root.SettingsParent);
        _panel = UiKit.Node("Panel", _window.transform);
        UiKit.Stretch(_panel);
        UiKit.Stretch(UiKit.Box("Background", _panel.transform, Panel, raycast: true).gameObject);
        _regionScroll["settings"] = pixels =>
        {
            if (_dto == null || _tab != "settings") return;
            var next = Math.Clamp(_scroll + pixels, 0, _settingsMax);
            if (next == _scroll) return;
            _scroll = next;
            if (!FastScroll("settings", next)) Redraw();
        };
        UiKit.ScrollerPixels(_panel, () => SettingsStep, _regionScroll["settings"]);
        _probe = UiKit.Text("Probe", _window.transform, 14, new Color(0f, 0f, 0f, 0f), TextAlignmentOptions.TopLeft);
        _probe.enableWordWrapping = true;
        _probe.overflowMode = TextOverflowModes.Overflow;
        UiKit.Place(_probe.gameObject, 0, 0, 10, 10);
        _body = UiKit.Node("Body", _panel.transform);
        _body.AddComponent<RectMask2D>();
        _grips = UiKit.Node("Grips", _panel.transform);
        _header = UiKit.Node("Header", _window.transform);
        var bar = UiKit.Box("Bar", _header.transform, Bar, raycast: true);
        UiKit.Stretch(bar.gameObject);
        _title = UiKit.Text("Title", _header.transform, 15, Color.white, TextAlignmentOptions.MidlineLeft);
        _handle = UiKit.Node("Resize", _window.transform);
        var grip = UiKit.Box("Grip", _handle.transform, new Color(0.62f, 0.62f, 0.66f, 0.9f), raycast: true);
        grip.sprite = UiKit.Icon("grip");
        UiKit.Stretch(grip.gameObject);

        UiKit.Drag(bar.gameObject, delta =>
        {
            if (_dto == null) return;
            _live = LayoutMath.Moved(_live ?? _dto.SettingsLayout, delta.x, delta.y);
            ApplyLayout(_live);
        }, () =>
        {
            if (_live == null) return;
            _root.Send(new CommandDto { Window = _plugin + ":settings", Action = CommandAction.Move, X = _live.X, Y = _live.Y });
            _live = null;
        });
        UiKit.Drag(grip.gameObject, delta =>
        {
            if (_dto == null) return;
            _live = LayoutMath.Resized(_live ?? _dto.SettingsLayout, delta.x, delta.y);
            ApplyLayout(_live);
        }, () =>
        {
            if (_live == null) return;
            _root.Send(new CommandDto { Window = _plugin + ":settings", Action = CommandAction.Resize, W = _live.W, H = _live.H });
            _live = null;
            Dirty(); // the body is laid out for the new size
        });
    }

    /// <summary>Moves the window under another canvas (once the shared camera canvas exists); a window already there stays.</summary>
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

    public void Apply(WindowDto dto)
    {
        _dto = dto;
        var layout = _live ?? dto.SettingsLayout;
        ApplyLayout(layout);
        UiKit.SetText(_title, dto.Title + (_tab == "records" ? " 기록" : _tab == "editor" ? " 편집" : " 설정"));
        BuildHeaderButtons(dto);

        var signature = Signature(dto, layout);
        if (signature == _signature)
        {
            // only the candidates changed: the rest of the editor stays, just that list is drawn again
            if (_tab == "editor" && _pickKey.Length == 0 && _candidatesDrawn && CandidatesSignature(dto) is var candidates && candidates != _candidatesSignature)
            {
                _candidatesSignature = candidates;
                RedrawCandidates(dto);
            }

            return;
        }

        _signature = signature;
        _candidatesSignature = _tab == "editor" ? CandidatesSignature(dto) : "";
        Rebuild(dto, layout);
    }

    /// <summary>Redraws at once (snapshots only arrive when plugin data changes, so a click must not wait for one).</summary>
    bool _redraw;

    /// <summary>Marks the window for a redraw in the next frame (many wheel / drag steps in one frame draw once).</summary>
    void Redraw() => _redraw = true;

    /// <summary>Called every frame by the root.</summary>
    public void Tick()
    {
        if (!_redraw) return;
        _redraw = false;
        Dirty();
    }

    void Dirty()
    {
        _signature = "";
        if (_dto != null) Apply(_dto);
    }

    public void OnRecords(List<RecordHeadDto> heads)
    {
        _heads = heads ?? new List<RecordHeadDto>();
        _checked.IntersectWith(_heads.Select(h => h.Id));
        _rScroll = Math.Max(0, _rScroll); // clamped to the length of the list when it is drawn
        Dirty();
    }

    public void OnRecord(RecordDto record)
    {
        _record = record;
        _selectedPlayer = record != null && record.Players.Count > 0 ? record.Players[0].Name : "";
        _pScroll = _sScroll = _bScroll = 0;
        Dirty();
    }

    string Signature(WindowDto dto, LayoutDto layout)
    {
        var sb = new StringBuilder();
        sb.Append(GameImages.Version).Append('|').Append(_tab).Append('|').Append(Math.Round(layout.W, 3)).Append('|').Append(Math.Round(layout.H, 3)).Append('|'); // no scroll offsets in it: scrolling moves the rows already there, or redraws by force
        if (_tab == "settings")
        {
            foreach (var s in dto.Settings) sb.Append(s.Key).Append('=').Append(s.Value).Append(';');
        }
        else if (_tab == "editor")
        {
            sb.Append(EditorSignature(dto));
        }
        else
        {
            foreach (var h in _heads) sb.Append(h.Id).Append(',');
            sb.Append('#').Append(string.Join(",", _checked.OrderBy(id => id))).Append('#');
            sb.Append('|').Append(_record?.Id).Append('|').Append(_selectedPlayer).Append('|').Append(_detail);
        }

        return sb.ToString();
    }

    void ApplyLayout(LayoutDto layout)
    {
        var (x, y, w, h) = LayoutMath.ToReferencePixels(layout);
        UiKit.Place(_window, x, y, w, h);
        UiKit.Place(_header, 0, 0, w, Header);
        UiKit.Place(_body, Pad, Header + 4, Math.Max(10, w - Pad * 2), Math.Max(10, h - Header - 10));
        UiKit.Place(_grips, Pad, Header + 4, Math.Max(10, w - Pad * 2), Math.Max(10, h - Header - 10));
        UiKit.Place(_handle, w - 16, h - 16, 16, 16);
        if (_buttons.Count > 0) PlaceHeaderButtons(w);
    }

    // ---- header: tabs and close

    const double TabWidth = 60;   // one tab of the header ("설정", "편집", "기록")
    const double CloseWidth = 56;
    static readonly Color TabStrip = new(0.05f, 0.06f, 0.08f, 1f);           // the dark strip the tabs sit in
    static readonly Color TabCurrent = new(0.3f, 0.55f, 0.9f, 1f);           // the tab that is shown: the accent colour of the group headings, with a bright line under it
    static readonly Color TabOther = new(0.16f, 0.2f, 0.28f, 1f);            // a tab that can be pressed
    readonly List<bool> _isTab = new();
    GameObject _tabStrip;

    /// <summary>
    /// The header of every settings window: when a plugin has more than one view (the settings, and the editor and / or the records), all of them are tabs side by side in a dark strip, the one shown
    /// lit in the accent colour with bold letters and a bright line under it, the others plain buttons to press; then "닫기". A window with only its settings shows only "닫기".
    /// </summary>
    void BuildHeaderButtons(WindowDto dto)
    {
        var signature = dto.HasRecords + "|" + _tab + "|" + (EditorOf(dto) != null);
        if (signature == _headerSignature) return;
        _headerSignature = signature;
        foreach (var button in _buttons) UnityEngine.Object.Destroy(button);
        _buttons.Clear();
        _isTab.Clear();
        if (_tabStrip != null) UnityEngine.Object.Destroy(_tabStrip);
        _tabStrip = null;
        var tabs = new List<(string Caption, string Tab)> { ("설정", "settings") };
        if (EditorOf(dto) != null) tabs.Add(("편집", "editor"));
        if (dto.HasRecords) tabs.Add(("기록", "records"));
        if (tabs.Count > 1)
        {
            _tabStrip = UiKit.Box("TabStrip", _header.transform, TabStrip).gameObject;
            foreach (var (caption, tab) in tabs) AddTab(caption, tab);
        }

        AddHeader("닫기", ButtonWarn, () => _root.CloseSettings(_plugin));
        PlaceHeaderButtons(LayoutMath.ToReferencePixels(dto.SettingsLayout).W);
    }

    void AddTab(string caption, string tab)
    {
        var current = _tab == tab;
        var label = UiKit.Button("Tab_" + tab, _header.transform, current ? "<b>" + caption + "</b>" : caption, current ? TabCurrent : TabOther, () => SwitchTab(tab));
        label.color = current ? Color.white : new Color(0.82f, 0.87f, 0.94f, 1f);
        var box = label.transform.parent.gameObject;
        if (current)
        {
            var line = UiKit.Box("TabLine", box.transform, new Color(0.75f, 0.88f, 1f, 1f));
            var rt = UiKit.Rt(line.gameObject);
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = new Vector2(1f, 0f);
            rt.offsetMin = new Vector2(4f, 1f);
            rt.offsetMax = new Vector2(-4f, 3f);
        }

        _buttons.Add(box);
        _isTab.Add(true);
    }

    void AddHeader(string caption, Color color, Action click)
    {
        var label = UiKit.Button("Hdr_" + caption, _header.transform, caption, color, click);
        _buttons.Add(label.transform.parent.gameObject);
        _isTab.Add(false);
    }

    void PlaceHeaderButtons(double width)
    {
        var x = width - 4;
        double tabsLeft = -1, tabsRight = -1;
        for (var i = _buttons.Count - 1; i >= 0; i--)
        {
            var tab = i < _isTab.Count && _isTab[i];
            var w = tab ? TabWidth : CloseWidth;
            if (tab && tabsRight < 0)
            {
                x -= 6; // a gap between the tabs and "닫기"
                tabsRight = x;
            }

            x -= w;
            UiKit.Place(_buttons[i], x, 4, w, Header - 8);
            if (tab) tabsLeft = x;
            x -= tab ? 2 : 3;
        }

        if (_tabStrip != null && tabsLeft >= 0)
        {
            UiKit.Place(_tabStrip, tabsLeft - 2, 2, tabsRight - tabsLeft + 4, Header - 4); // the tabs sit in it with a small margin (made before them, so it lies under them)
            x = tabsLeft - 2 - 3;
        }

        UiKit.Place(_title.gameObject, 8, 0, Math.Max(10, x - 8), Header);
    }

    public void ShowSettingsTab() => SwitchTab("settings");

    void SwitchTab(string tab)
    {
        if (_tab == tab) return;
        _tab = tab;
        _scroll = 0;
        _comboOpen = "";
        Dirty();
        _headerSignature = "";
        if (tab == "records") _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Records });
    }

    // ---- body

    void Rebuild(WindowDto dto, LayoutDto layout)
    {
        for (var i = _body.transform.childCount - 1; i >= 0; i--)
        {
            var child = _body.transform.GetChild(i).gameObject;
            if (!_regions.ContainsValue(child)) UnityEngine.Object.Destroy(child); // a region is kept (and stays on while this drawing uses it: switching its clipping off and on made the rows blink)
        }

        _regionsUsed.Clear();
        _barsUsed.Clear();
        var (_, _, width, height) = LayoutMath.ToReferencePixels(layout);
        var bw = Math.Max(10, width - Pad * 2);
        var bh = Math.Max(10, height - Header - 10);
        if (_tab == "settings") BuildSettings(dto, bw, bh);
        else if (_tab == "editor") BuildEditor(dto, bw, bh);
        else BuildRecords(bw, bh);
        foreach (var pair in _regions)
            if (pair.Value != null && pair.Value.activeSelf && !_regionsUsed.Contains(pair.Key)) pair.Value.SetActive(false); // not used by this drawing (another tab)
        foreach (var pair in _barGrips)
            if (!_barsUsed.Contains(pair.Key)) pair.Value.Hide();
    }

    double _listW, _listH; // size of the settings list when it was last drawn

    /// <summary>The empty space above a group's heading: more for a main group than for one inside a group.</summary>
    static double GapAbove(SettingDto setting) => setting.Kind != "group" ? 0 : setting.Level > 0 ? SubGap : GroupGap;

    /// <summary>
    /// The height of one row of the settings list, from the heights of the texts in it when wrapped to <paramref name="width"/> (the width the row is really drawn in, set in
    /// by its level): the name line, then the bands under it, one after the other, so that no text lies over another. A long text gets as many lines as it has, up to what the window can show.
    /// </summary>
    double SettingHeight(SettingDto setting, double width, double bh)
    {
        if (setting.Kind == "group") return setting.Level > 0 ? SubHeight : GroupHeight;
        var hint = setting.Hint.Length > 0 && setting.Kind != "secret" ? HintHeight(setting, width) : 0; // a secret's line is its status, beside the buttons
        if (setting.Multiline)
        {
            var top = HintTop + (hint > 0 ? hint : 2); // the name, the grey line, then the text
            return Math.Min(top + TextHeight(setting.Value, width) + MultilineFoot, Math.Max(top + 20 + MultilineFoot, bh));
        }

        if (setting.Kind == "tool") return HintTop + ToolValueHeight(setting, width) + hint + 2; // the name, the state line, the grey line
        if (setting.Kind == "secret") return RowHeight + 22;
        var plain = hint > 0 ? RowHeight + hint : RowHeight;
        return setting.Keypad && _comboOpen == setting.Key ? plain + PadHeight : plain; // an open keypad is part of the row
    }

    const double PadHeight = 4 * 29 + 38; // the typed number and four rows of keys
    string _pad = ""; // the digits typed on the keypad of the open number setting

    const double HintTop = 28;       // the line(s) under the name start here
    const double MultilineFoot = 34; // the room under a long text for its button

    /// <summary>The height of the state line of the translation tool: one line, or as many as a long state wraps to.</summary>
    double ToolValueHeight(SettingDto setting, double width) => Math.Max(22, TextHeight(setting.Value, width, 13));

    /// <summary>The width a setting's row is drawn in at most: the list's width without the strip of its bar, set in by the level of the row and the group it is in.</summary>
    static double RowWidthFor(double listWidth, double inset) => Math.Max(80, listWidth - 8 - inset);

    /// <summary>Where every row of the list is (its height, the space above it, how far it is set in); the heights are those of the width each row is drawn in.</summary>
    List<(double H, double Gap, double Inset, bool InGroup)> RowSlots(WindowDto dto, double width, double bh)
    {
        var slots = new List<(double, double, double, bool)>(dto.Settings.Count);
        var inGroup = false;
        for (var i = 0; i < dto.Settings.Count; i++)
        {
            var setting = dto.Settings[i];
            var isGroup = setting.Kind == "group";
            if (isGroup && setting.Level == 0) inGroup = true;
            var inset = isGroup ? (setting.Level == 0 ? 0f : GroupInset + (setting.Level - 1) * LevelStep) : (inGroup ? GroupInset : 0f) + setting.Level * LevelStep;
            slots.Add((SettingHeight(setting, RowWidthFor(width, inset), bh), i > 0 ? GapAbove(setting) : 0, inset, inGroup));
        }

        return slots;
    }

    /// <summary>The height of the grey line(s) under a setting: one line, or as many as a long description wraps to.</summary>
    double HintHeight(SettingDto setting, double width) => Math.Max(22, TextHeight(setting.Hint, width, 12) + 4);

    void BuildSettings(WindowDto dto, double bw, double bh)
    {
        _listW = bw;
        _listH = bh;
        var slots = RowSlots(dto, bw, bh); // the heights of the rows, from their texts wrapped to the width each is drawn in
        var total = dto.Settings.Count == 0 ? 0 : slots.Sum(slot => slot.H + slot.Gap) + 4 * (dto.Settings.Count - 1);
        var maxScroll = Math.Max(0, total - bh);
        _settingsMax = maxScroll;
        _scroll = Math.Clamp(_scroll, 0, maxScroll); // a window that grew may have room for everything now
        var rowW = maxScroll > 0 ? bw - 8 : bw; // a list that scrolls keeps a strip free for its bar
        var window = OpenList("settings", _body.transform, 0, bw, _scroll, bh, total);
        var parent = window.Content.transform;
        _settingsContent = parent;
        var pos = 0.0; // the top of the row in the whole list
        for (var i = 0; i < dto.Settings.Count; i++)
        {
            var setting = dto.Settings[i];
            var (h, gap, inset, inGroup) = slots[i]; // inGroup: a main heading came before, the rows are set in with a line at their left
            var isGroup = setting.Kind == "group";
            var end = pos + gap + h + 4;
            if (end <= window.From)
            {
                pos = end; // above the rows that are drawn (the state of the group above went on)
                continue;
            }

            if (pos + gap >= window.To) break; // below them
            var y = pos - window.From; // in the container
            // a line down the left for the group and for every step of depth, over the gap above too so that it does not break (a heading of the main level has none)
            if (inGroup && !(isGroup && setting.Level == 0))
            {
                var lines = isGroup ? setting.Level : setting.Level + 1; // a heading is drawn inside its parent's lines, a row inside its own too
                for (var l = 0; l < lines; l++)
                {
                    var line = UiKit.Box("GroupLine_" + setting.Key + "_" + l, parent, new Color(GroupAccent.r, GroupAccent.g, GroupAccent.b, l == 0 ? 0.45f : 0.3f));
                    UiKit.Place(line.gameObject, 4 + l * LevelStep, y, 2, gap + h + 4);
                }
            }

            y += gap;
            if (isGroup)
            {
                var headIn = setting.Level == 0 ? 0f : GroupInset + (setting.Level - 1) * LevelStep;
                GroupHeader(parent, setting, y, rowW - headIn, h, headIn);
            }
            else
            {
                var hasChildren = i + 1 < dto.Settings.Count && dto.Settings[i + 1].Level > setting.Level; // the next row hangs under this one: its name is bold
                SettingRow(parent, setting, y, rowW - inset, h, inset, hasChildren);
            }

            pos = end;
        }

        DrawComboList();
        window.Sync = ScrollBar("settings", _body.transform, bw, 0, bh, total, SettingsStep, () => _scroll);
        if (dto.Settings.Count == 0)
            Text(_body.transform, "이 플러그인에는 설정이 없습니다.", 0, 0, bw, 24, 15, new Color(0.62f, 0.68f, 0.76f, 1f));
    }

    /// <summary>
    /// The heading of a group: a bar with an accent stripe at its left and the title in the accent colour. The heading of a group inside a group (level 1 and more) is smaller and
    /// paler, set in by its level, so that it reads as a part of the group above it.
    /// </summary>
    void GroupHeader(Transform parent, SettingDto setting, double y, double bw, double h, double x)
    {
        var sub = setting.Level > 0;
        var back = UiKit.Box("Group_" + setting.Key, parent, sub ? new Color(GroupBar.r, GroupBar.g, GroupBar.b, 0.1f) : GroupBar);
        UiKit.Place(back.gameObject, x, y, bw, h);
        var stripe = UiKit.Box("Stripe", back.transform, sub ? new Color(GroupAccent.r, GroupAccent.g, GroupAccent.b, 0.7f) : GroupAccent);
        UiKit.Place(stripe.gameObject, 0, 0, sub ? 2 : 4, h);
        Text(back.transform, "<b>" + setting.Label + "</b>", sub ? 10 : 14, 0, bw - 20, h, sub ? 14 : 15, sub ? new Color(0.78f, 0.88f, 0.97f, 1f) : new Color(0.82f, 0.93f, 1f, 1f));
    }

    void SettingRow(Transform parent, SettingDto setting, double y, double bw, double h, double x = 0, bool bold = false)
    {
        var back = UiKit.Box("Row_" + setting.Key, parent, Row);
        UiKit.Place(back.gameObject, x, y, bw, h);
        // The name of a setting gets all the room up to its control (not just under half of the row): the control is at the right, so a long name reaches it. What still does not
        // fit is made smaller (down to 11) before it is cut with "...".
        var labelW = bw * 0.46;
        if (setting.Kind == "toggle") labelW = Math.Max(labelW, bw - 102);
        else if (setting.Kind == "button") labelW = bw - 22 - Math.Max(80, setting.ButtonText.Length * 8.5 + 24); // up to its button (a long label like "Continue with ChatGPT" takes more room)
        else if (setting.Kind != "tool" && setting.Choices.Count == 0 && setting.Max > setting.Min) labelW = Math.Max(labelW, bw - 142); // - and + buttons and the value
        var name = Text(back.transform, bold ? "<b>" + setting.Label + "</b>" : setting.Label, 8, 0, labelW, 30, 15, Color.white);
        name.enableWordWrapping = false;
        name.enableAutoSizing = true;
        name.fontSizeMin = 11f;
        name.fontSizeMax = 15f;
        name.overflowMode = TextOverflowModes.Ellipsis;
        var right = bw - 8;
        var hintInk = setting.HintColor.Length == 7 && int.TryParse(setting.HintColor.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out var hintColor) ? UiKit.Rgb(hintColor) : new Color(0.55f, 0.6f, 0.68f, 1f); // grey, or the status colour
        // the bands under the name, one after the other: the grey line (for the translation tool the state line comes first, for a long text the text comes after it)
        var hintY = setting.Kind == "tool" ? HintTop + ToolValueHeight(setting, bw) : HintTop;
        if (setting.Hint.Length > 0 && setting.Kind != "secret") // a secret's line under the control is the key itself; its status goes next to the buttons
        {
            var hint = Text(back.transform, Esc(setting.Hint), 8, hintY, bw - 16, HintHeight(setting, bw), 12, hintInk);
            hint.enableWordWrapping = true;
            hint.alignment = TextAlignmentOptions.TopLeft;
        }
        if (setting.Kind == "toggle")
        {
            var on = setting.Value == "true";
            Btn(back.transform, on ? "켜짐" : "꺼짐", right - 80, 3, 80, 24, on ? ButtonOn : Button, () =>
                _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Toggle, Key = setting.Key, Value = on ? "false" : "true" }));
        }
        else if (setting.Kind == "tool")
        {
            // the translation tool: one row for its state and both actions (download, delete the model in use)
            var live = setting.Value.StartsWith("받는 중", StringComparison.Ordinal);
            var state = Text(back.transform, Esc(setting.Value), 8, HintTop, bw - 16, ToolValueHeight(setting, bw), 13, live ? new Color(1f, 0.85f, 0.54f, 1f) : new Color(0.8f, 0.85f, 0.92f, 1f));
            state.enableWordWrapping = true;
            state.alignment = TextAlignmentOptions.TopLeft;
            // a model is there: the delete button; something is missing (or a download runs): the download button
            var buttonRight = right;
            if (setting.CanDelete)
            {
                Btn(back.transform, "모델 삭제", buttonRight - 96, 3, 96, 24, ButtonWarn, () =>
                    _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Press, Key = setting.Default }));
                buttonRight -= 96 + 8;
            }

            if (setting.CanDownload)
                Btn(back.transform, live ? "받는 중" : "받기", buttonRight - 80, 3, 80, 24, live ? ButtonOn : Button, () =>
                    _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Press, Key = setting.Key }));
        }
        else if (setting.Kind == "button")
        {
            var label = setting.ButtonText.Length > 0 ? setting.ButtonText : "실행";
            var width = Math.Max(80, label.Length * 8.5 + 24);
            Btn(back.transform, label, right - width, 3, width, 24, Button, () =>
                _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Press, Key = setting.Key }));
        }
        else if (setting.Kind == "secret")
        {
            // a secret (an API key): shown whole so it can be checked; it is typed in the service's small window, never in the game
            var buttonRight = right;
            if (setting.CanRegister)
            {
                var registered = setting.ButtonText == "등록해제"; // a registered key: the button forgets it
                Btn(back.transform, setting.ButtonText.Length > 0 ? setting.ButtonText : "등록", buttonRight - 80, 3, 80, 24, registered ? ButtonWarn : Button, () =>
                    _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Press, Key = setting.Key }));
                buttonRight -= 80 + 8;
            }

            Btn(back.transform, "입력하기", buttonRight - 90, 3, 90, 24, Button, () =>
                _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Prompt, Key = setting.Key }));
            buttonRight -= 90 + 8;
            if (setting.Hint.Length > 0) // the status (등록됨, 키 오류, ...) in its colour, left of the buttons: one line, made smaller and then cut before it reaches them
            {
                var status = Text(back.transform, Esc(setting.Hint), labelW, 0, Math.Max(0, buttonRight - labelW - 4), 30, 13, hintInk, TextAlignmentOptions.MidlineRight);
                status.enableAutoSizing = true;
                status.fontSizeMin = 9f;
                status.fontSizeMax = 13f;
            }
            // the key itself, whole, on the line under: made smaller to fit the row before it is cut
            var key = Text(back.transform, Esc(setting.Value), 8, 28, bw - 16, 22, 12, new Color(0.8f, 0.85f, 0.92f, 1f));
            key.enableWordWrapping = false;
            key.enableAutoSizing = true;
            key.fontSizeMin = 7f;
            key.fontSizeMax = 12f;
            key.overflowMode = TextOverflowModes.Ellipsis;
        }
        else if (setting.Choices.Count > 0)
        {
            // a combo box: the box shows the current choice, a click opens the list under it (short choices read as capitals;
            // a file name, the translation model, is shown without ".gguf")
            var choiceLabel = Short(LabelOf(setting, setting.Value));
            var choiceWidth = Math.Clamp(Math.Max(choiceLabel.Length * 8.5, setting.Choices.Select(c => Short(LabelOf(setting, c)).Length * 8.5).DefaultIfEmpty(0).Max()) + 40, 110, Math.Max(110, bw * 0.54 - 8));
            var open = _comboOpen == setting.Key;
            Btn(back.transform, choiceLabel + (open ? "  ▲" : "  ▼"), right - choiceWidth, 3, choiceWidth, 24, open ? ButtonOn : Button, () =>
            {
                _comboOpen = open ? "" : setting.Key;
                Dirty();
            });
            if (open) _comboRow = (setting, y, right + x, choiceWidth);
        }
        else if (setting.Max > setting.Min && setting.Keypad)
        {
            // a big number: the value is a button that opens a keypad in the row (typed here in the game, not in a window of the service)
            var open = _comboOpen == setting.Key;
            Btn(back.transform, (setting.Value.Length > 0 ? setting.Value : "입력") + (open ? "  ▲" : "  ▼"), right - 150, 3, 150, 24, open ? ButtonOn : Button, () =>
            {
                _comboOpen = open ? "" : setting.Key;
                _pad = "";
                Dirty();
            });
            if (open) Keypad(back.transform, setting, h - PadHeight + 4, right);
        }
        else if (setting.Max > setting.Min)
        {
            int.TryParse(setting.Value, out var current);
            var step = setting.Step > 0 ? setting.Step : Math.Max(1, (setting.Max - setting.Min) / 20);
            Btn(back.transform, "+", right - 28, 3, 28, 24, Button, () => Step(setting, current + step));
            Text(back.transform, setting.Value, right - 90, 0, 56, 30, 15, Color.white, TextAlignmentOptions.MidlineRight);
            Btn(back.transform, "-", right - 120, 3, 28, 24, Button, () => Step(setting, current - step));
        }
        else if (setting.Multiline)
        {
            // the name, the grey line, then the text in a band of its own (the height of the row left over after them and the button under the text)
            var previewTop = HintTop + (setting.Hint.Length > 0 ? HintHeight(setting, bw) : 2);
            var preview = Text(back.transform, Esc(setting.Value), 8, previewTop, bw - 16, Math.Max(20, h - previewTop - MultilineFoot), 14, new Color(0.8f, 0.85f, 0.92f, 1f));
            preview.enableWordWrapping = true;
            preview.overflowMode = TextOverflowModes.Ellipsis;
            preview.alignment = TextAlignmentOptions.TopLeft;
            Btn(back.transform, "입력하기", right - 110, h - 28, 110, 22, Button, () =>
                _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Prompt }));
        }
        else
        {
            var value = Text(back.transform, setting.Value, labelW, 0, bw - labelW - 8, 30, 15, new Color(0.8f, 0.85f, 0.92f, 1f), TextAlignmentOptions.MidlineRight);
            value.enableAutoSizing = true; // a long value is made smaller and then cut: it stays in its own half of the row, away from the name
            value.fontSizeMin = 10f;
            value.fontSizeMax = 15f;
        }
    }

    /// <summary>The number keypad of a number setting, at the bottom of its row: the typed number, the keys 1-9, delete, 0 and OK (OK sends the number; the service keeps it in the range).</summary>
    void Keypad(Transform row, SettingDto setting, double top, double right)
    {
        const double width = 200;
        var left = right - width;
        var display = UiKit.Box("Pad", row, new Color(0.04f, 0.05f, 0.07f, 1f));
        UiKit.Place(display.gameObject, left, top, width, 30);
        Text(display.transform, _pad.Length == 0 ? "숫자를 누르세요" : _pad, 8, 0, width - 16, 30, 17, _pad.Length == 0 ? new Color(0.5f, 0.55f, 0.62f, 1f) : Color.white, TextAlignmentOptions.MidlineRight);
        var cell = (width - 6) / 3;
        string[] keys = { "1", "2", "3", "4", "5", "6", "7", "8", "9", "←", "0", "확인" };
        for (var i = 0; i < keys.Length; i++)
        {
            var key = keys[i];
            Btn(row, key, left + i % 3 * (cell + 3), top + 34 + i / 3 * 29, cell, 26, key == "확인" ? ButtonOn : Button, () => PadPress(setting, key));
        }
    }

    void PadPress(SettingDto setting, string key)
    {
        if (key == "←") _pad = _pad.Length > 0 ? _pad[..^1] : "";
        else if (key == "확인")
        {
            if (_pad.Length == 0) return;
            long.TryParse(_pad, out var number);
            _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Set, Key = setting.Key, Value = Math.Clamp(number, setting.Min, setting.Max).ToString() });
            _comboOpen = "";
            _pad = "";
        }
        else if (_pad.Length < 10) _pad = (_pad == "0" ? "" : _pad) + key;
        Dirty();
    }

    /// <summary>The text of a choice as shown: a file name without ".gguf", very short ones (cpu / gpu) in capitals.</summary>
    /// <summary>How a choice reads: its label from the service when there is one (the value sent back stays the choice).</summary>
    static string LabelOf(SettingDto setting, string choice)
    {
        var index = setting.Choices.IndexOf(choice);
        return index >= 0 && index < setting.ChoiceLabels.Count && setting.ChoiceLabels[index].Length > 0 ? setting.ChoiceLabels[index] : choice;
    }

    static string Short(string value) =>
        value.Length <= 4 ? value.ToUpperInvariant() : value.Replace(".gguf", "", StringComparison.OrdinalIgnoreCase);

    /// <summary>The open choice list of a combo box, drawn last so it lies over the rows below it.</summary>
    void DrawComboList()
    {
        if (_comboOpen.Length == 0 || _comboRow is null) return;
        var (setting, y, right, width) = _comboRow.Value;
        _comboRow = null;
        var list = UiKit.Box("ComboList", _settingsContent, new Color(0.05f, 0.06f, 0.08f, 0.98f), raycast: true);
        const double item = 26;
        UiKit.Place(list.gameObject, right - width, y + 28, width, setting.Choices.Count * item + 6); // lies over the hint line and the rows below
        for (var i = 0; i < setting.Choices.Count; i++)
        {
            var choice = setting.Choices[i];
            var current = choice == setting.Value;
            Btn(list.transform, Short(LabelOf(setting, choice)), 3, 3 + i * item, width - 6, item - 2, current ? ButtonOn : Button, () =>
            {
                _comboOpen = "";
                if (!current) _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Set, Key = setting.Key, Value = choice });
                Dirty();
            });
        }
    }

    TextMeshProUGUI _probe; // an invisible label the text is measured with (it has to be active for the text engine)
    readonly Dictionary<string, double> _textHeights = new();

    /// <summary>The height the text really needs when wrapped to the row width (measured with the same font and size it is drawn with).</summary>
    double TextHeight(string text, double width, int size = 14)
    {
        var shown = Esc(text);
        var key = shown.GetHashCode() + "|" + shown.Length + "|" + (int)width + "|" + size;
        if (_textHeights.TryGetValue(key, out var known)) return known;
        _probe.fontSize = size;
        var height = Math.Max(18, _probe.GetPreferredValues(shown, (float)(width - 16), 0f).y + 2);
        if (_textHeights.Count > 200) _textHeights.Clear();
        _textHeights[key] = height;
        return height;
    }

    void Step(SettingDto setting, int value) =>
        _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Set, Key = setting.Key, Value = Math.Clamp(value, setting.Min, setting.Max).ToString() });

    void BuildRecords(double bw, double bh)
    {
        var muted = new Color(0.62f, 0.68f, 0.76f, 1f);
        // top to bottom: record choice, the people of that record, the damage curve, then the damage / buff tabs
        const double rowH = 22;
        const double listRowH = 26;
        var w = bw;
        var visibleRecords = Math.Clamp(_heads.Count, 1, 6);
        var recordsH = 22 + visibleRecords * listRowH;

        // 1. record choice (a list that scrolls with the wheel and by dragging)
        Text(_body.transform, $"기록 선택 ({_heads.Count})", 0, 0, 200, 22, 13, muted);
        // delete at once: no second question. Ticked records go together; with none ticked the opened record goes.
        var infoRight = 0.0;
        if (_checked.Count > 0 || _record != null)
        {
            Btn(_body.transform, _checked.Count > 0 ? $"삭제 ({_checked.Count})" : "삭제", w - 80, 0, 80, 22, ButtonWarn, () =>
            {
                var ids = _checked.Count > 0 ? string.Join(",", _checked) : _record!.Id;
                if (_record != null && ids.Split(',').Contains(_record.Id)) _record = null;
                _checked.Clear();
                _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.RecordDelete, Key = ids });
                Dirty();
            });
            infoRight = 88;
        }

        if (_heads.Count > 0)
        {
            Btn(_body.transform, "오래된 10개 삭제", w - 80 - 8 - 130 + (infoRight == 0 ? 80 + 8 : 0), 0, 130, 22, ButtonWarn, () =>
            {
                if (_record != null && _heads.OrderBy(h => h.Started).Take(10).Any(h => h.Id == _record.Id)) _record = null;
                _checked.Clear();
                _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.RecordDelete, Key = "oldest:10" });
                Dirty();
            });
            infoRight += 138;
        }

        if (_record != null)
            Text(_body.transform, $"{Esc(_record.Name)}  <color=#9ea9bb>{_record.Started}{(_record.EndReason.Length > 0 ? " · </color><color=" + ReasonColor(_record.EndReason) + ">" + _record.EndReason + "</color><color=#9ea9bb>" : "")}{(_record.Elapsed.Length > 0 ? " · " + _record.Elapsed : "")}  ·  총 피해 {UnitFormat.Short(_record.TotalDamage)}</color>", 200, 0, Math.Max(40, w - 200 - infoRight - 8), 22, 13, Color.white);

        var recordsView = visibleRecords * listRowH;
        var recordsContent = _heads.Count * listRowH;
        var maxRecordScroll = Math.Max(0, recordsContent - recordsView);
        _rScroll = Math.Clamp(_rScroll, 0, maxRecordScroll);
        var recordRegion = Region("records", 0, 22, w, recordsView, listRowH, pixels =>
        {
            var next = Math.Clamp(_rScroll + pixels, 0, maxRecordScroll);
            if (Math.Abs(next - _rScroll) < 0.5) return;
            _rScroll = next;
            if (!FastScroll("records", next)) Redraw();
        });
        var recordsWindow = OpenList("records", recordRegion.transform, 0, w, _rScroll, recordsView, recordsContent);
        if (_heads.Count == 0) Text(recordRegion.transform, "저장된 기록이 없습니다.", 8, 0, w - 16, listRowH, 14, muted);
        var rw = maxRecordScroll > 0 ? w - 8 : w; // the bar has its own strip at the right edge: nothing is drawn under it
        for (var i = (int)Math.Floor(recordsWindow.From / listRowH); i < _heads.Count; i++)
        {
            var ry = i * listRowH - recordsWindow.From;
            if (ry >= recordsWindow.To - recordsWindow.From) break; // below the rows that are drawn; a row at the edge is cut by the region
            var head = _heads[i];
            var selected = _record != null && _record.Id == head.Id;
            var item = UiKit.Button("Rec_" + head.Id, recordsWindow.Content.transform, "", selected ? RowSelected : Row, () =>
                _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.RecordOpen, Key = head.Id }));
            var box = item.transform.parent.gameObject;
            UiKit.Place(box, 0, ry, rw, listRowH - 2);
            item.text = "";
            // two columns without a line between them: why the fight ended (yellow, always the same width so the titles line up), then the title
            const double reasonColumn = 100;
            if (head.EndReason.Length > 0)
                Text(box.transform, "<color=" + ReasonColor(head.EndReason) + ">" + Esc(Fit(head.EndReason, reasonColumn - 8)) + "</color>", 8, 0, reasonColumn - 8, listRowH - 2, 13, Color.white);
            Text(box.transform, Esc(Fit(head.Name, rw - 350 - reasonColumn)), 8 + reasonColumn, 0, rw - 350 - reasonColumn, listRowH - 2, 13, Color.white);
            Text(box.transform, head.Started + (head.Current ? "  <color=#8fe0a8>진행 중</color>" : ""), rw - 322, 0, 270, listRowH - 2, 13, muted, TextAlignmentOptions.MidlineRight);
            if (!head.Current)
            {
                Text(box.transform, head.Elapsed, rw - 222, 0, 72, listRowH - 2, 13, muted, TextAlignmentOptions.MidlineRight); // in the free part left of the start time (about 80 wide, it ends at rw - 52)
                var ticked = _checked.Contains(head.Id);
                var tick = UiKit.Button("Tick_" + head.Id, box.transform, ticked ? "V" : "", ticked ? ButtonOn : new Color(0.16f, 0.19f, 0.25f, 1f), () =>
                {
                    if (!_checked.Add(head.Id)) _checked.Remove(head.Id);
                    Dirty();
                });
                UiKit.Place(tick.transform.parent.gameObject, rw - 32, (listRowH - 2 - 20) / 2, 24, 20);
            }

        }

        var recordsBar = ScrollBar("records", recordRegion.transform, w, 0, recordsView, recordsContent, listRowH, () => _rScroll);
        TextMeshProUGUI recordsNote = null;
        if (maxRecordScroll > 0)
            recordsNote = Text(_body.transform, RangeNote(_rScroll, listRowH, recordsView, _heads.Count), w - 260, 22 + visibleRecords * listRowH, 252, 16, 11, muted, TextAlignmentOptions.MidlineRight);
        recordsWindow.Sync = position =>
        {
            recordsBar?.Invoke(position);
            if (recordsNote != null) recordsNote.text = RangeNote(position, listRowH, recordsView, _heads.Count);
        };

        var top = 22 + visibleRecords * listRowH + 16 + 8; // the page note sits in its own strip under the list
        if (_record == null)
        {
            Text(_body.transform, _heads.Count == 0 ? "" : "위에서 기록을 고르세요.", 0, top, w, 24, 15, muted);
            return;
        }

        // 2. the people of the record: UID, name, job, power, cuisine, syrup, damage, dps, share (the wheel scrolls when there are many)
        var shownPlayers = Math.Clamp(_record.Players.Count, 1, 10); // ten people at most; the rest of the height goes to the skill / buff rows below
        var playersView = shownPlayers * rowH;
        var playersContent = _record.Players.Count * rowH;
        var maxPlayerScroll = Math.Max(0, playersContent - playersView);
        _pScroll = Math.Clamp(_pScroll, 0, maxPlayerScroll);
        var playerRegion = Region("players", 0, top, w, 20 + playersView + 16, rowH, pixels =>
        {
            var next = Math.Clamp(_pScroll + pixels, 0, maxPlayerScroll);
            if (Math.Abs(next - _pScroll) < 0.5) return;
            _pScroll = next;
            if (!FastScroll("players", next)) Redraw();
        });
        var playerBox = ListBox(playerRegion.transform, 0, 20, w, playersView); // the rows are cut at the header above and the note below
        var playersWindow = OpenList("players", playerBox, 0, w, _pScroll, playersView, playersContent);
        var pw = maxPlayerScroll > 0 ? w - 8 : w;
        var pc = Columns(pw, 9, 16, 8, 8, 15, 5, 5, 12, 12, 9);
        var ph = new[] { "UID", "이름", "직업", "이매진", "전투력", "요리", "시럽", "총 피해", "DPS", "지분" };
        for (var c = 0; c < ph.Length; c++)
            Text(playerRegion.transform, ph[c], pc[c].X + 4, 0, pc[c].W - 8, 20, 12, muted, c is 3 or 5 or 6 ? TextAlignmentOptions.Midline : c >= 4 ? TextAlignmentOptions.MidlineRight : TextAlignmentOptions.MidlineLeft); // cuisine and syrup: header and icon both centred
        TextMeshProUGUI playersNote = null;
        var playerCount = _record.Players.Count;
        if (maxPlayerScroll > 0)
            playersNote = Text(playerRegion.transform, RangeNote(_pScroll, rowH, playersView, playerCount), w - 260, 20 + playersView, 252, 16, 11, muted, TextAlignmentOptions.MidlineRight);
        for (var i = (int)Math.Floor(playersWindow.From / rowH); i < _record.Players.Count; i++)
        {
            var py = i * rowH - playersWindow.From;
            if (py >= playersWindow.To - playersWindow.From) break;
            var player = _record.Players[i];
            var selected = player.Name == _selectedPlayer;
            var row = UiKit.Button("P_" + i, playersWindow.Content.transform, "", selected ? RowSelected : Row, () =>
            {
                _selectedPlayer = player.Name;
                _sScroll = 0;
                _bScroll = 0;
                Dirty();
            });
            var box = row.transform.parent.gameObject;
            UiKit.Place(box, 0, py, pw, rowH - 2);
            row.text = "";
            var share = UiKit.Box("Share", box.transform, UiKit.Rgb(player.BarColor == 0 ? 0x4A90D9 : player.BarColor, 0.55f));
            var rt = UiKit.Rt(share.gameObject);
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = new Vector2((float)Math.Clamp(player.Bar, 0, 1), 1f);
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            share.transform.SetAsFirstSibling();
            var cells = new[]
            {
                player.CharId == 0 ? "" : player.CharId.ToString(),
                (player.Self ? "★ " : "") + Esc(Fit(player.Name, pc[1].W - 8 - (player.FirstAttacker ? 20 : 0))),
                Esc(Fit(player.Profession, pc[2].W - 8)),
                "", // the imagines are icons (below), like in the meter
                player.FightPoint == 0 ? "" : player.FightPoint.ToString("N0") + (player.SeasonStrength > 0 ? "+" + player.SeasonStrength : ""), // power+season strength, like the meter
                "", // the cuisine and syrup are icons (below), like in the meter
                "",
                UnitFormat.Short(player.Total),
                UnitFormat.Short(player.PerSecond),
                UnitFormat.Percent(player.Share),
            };
            for (var c = 0; c < cells.Length; c++)
                Text(box.transform, cells[c], pc[c].X + 4, 0, pc[c].W - 8, rowH, 13, player.TextColor != 0 ? UiKit.Rgb(player.TextColor) : Color.white, c is 3 or 5 or 6 ? TextAlignmentOptions.Midline : c >= 4 ? TextAlignmentOptions.MidlineRight : TextAlignmentOptions.MidlineLeft);
            if (player.FirstAttacker) FirstFlag(box.transform, pc[1], rowH);
            ImagineIcons(box.transform, pc[3], rowH, player.Imagines);
            MealIcon(box.transform, "food", pc[5], rowH, player.Cuisine, player.CuisineEffect, "요리");
            MealIcon(box.transform, "syrup", pc[6], rowH, player.Syrup, player.SyrupEffect, "시럽");
        }

        var playersBar = ScrollBar("players", playerRegion.transform, w, 20, playersView, playersContent, rowH, () => _pScroll);
        playersWindow.Sync = position =>
        {
            playersBar?.Invoke(position);
            if (playersNote != null) playersNote.text = RangeNote(position, rowH, playersView, playerCount);
        };
        var chosen = _record.Players.FirstOrDefault(p => p.Name == _selectedPlayer);
        top += 20 + playersView + 16 + 8;
        if (chosen == null) return;

        // 3. damage per second over the fight
        var graphH = 70.0; // fixed, so a taller window shows more skill / buff rows instead of a taller graph
        DrawGraph(0, top, w, graphH, chosen.Samples);
        top += graphH + 8;

        // 4. one area for the player's skills and buffs, picked with the tabs at its top left
        var lowerH = bh - top;
        if (lowerH < 60) return;
        Btn(_body.transform, "피해", 0, top, 70, 24, _detail == "damage" ? ButtonOn : Button, () => SwitchDetail("damage"));
        Btn(_body.transform, "버프", 74, top, 70, 24, _detail == "buff" ? ButtonOn : Button, () => SwitchDetail("buff"));
        Text(_body.transform, Esc(chosen.Name), 156, top, w - 156, 24, 14, new Color(1f, 0.85f, 0.54f, 1f));
        top += 28;
        if (_detail == "damage") DrawSkills(0, top, w, bh - top, chosen);
        else DrawBuffs(0, top, w, bh - top, chosen);
    }
    /// <summary>A small flag at the right end of the name cell of the one who attacked first, with a note on hover.</summary>
    void FirstFlag(Transform row, (double X, double W) column, double rowH)
    {
        const double size = 16;
        var image = UiKit.Box("FirstFlag", row, new Color(1f, 0.8f, 0.3f, 1f), raycast: true);
        image.sprite = UiKit.Icon("flag");
        image.preserveAspect = true;
        UiKit.Place(image.gameObject, column.X + column.W - size - 4, (rowH - 2 - size) / 2, size, size);
        var target = image.gameObject;
        UiKit.Hover(target, () => _root.ShowTip(target, "가장 먼저 공격"), () => _root.HideTip(target));
    }

    /// <summary>The two imagines worn in a record's fight as pictures, with name (tier) shown while the cursor rests on one, like in the meter.</summary>
    void ImagineIcons(Transform row, (double X, double W) column, double rowH, List<ImagineDto> imagines)
    {
        var size = Math.Min(rowH - 6, (column.W - 6) / 2);
        if (size < 8) return;
        var left = column.X + (column.W - (size * 2 + 2)) / 2;
        for (var i = 0; i < Math.Min(2, imagines.Count); i++)
        {
            var imagine = imagines[i];
            var file = System.IO.Path.GetFileName((imagine.Icon ?? "").Replace('\\', '/'));
            if (file.Length == 0) continue; // nothing worn in that slot: leave it empty
            if (!file.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) file += ".png";
            var image = UiKit.Box("Imagine_" + i, row, Color.white, raycast: true);
            image.sprite = UiKit.LibraryPicture(System.IO.Path.Combine(_root.AssetsRoot, _plugin, "assets", "imagines", file));
            image.preserveAspect = true;
            if (image.sprite == null) image.color = new Color(1f, 1f, 1f, 0.35f);
            UiKit.Place(image.gameObject, left + i * (size + 2), (rowH - 2 - size) / 2, size, size);
            var tip = imagine.Name.Length == 0 ? null : imagine.Tier > 0 ? $"{imagine.Name} ({imagine.Tier})" : imagine.Name;
            var target = image.gameObject;
            if (tip != null) UiKit.Hover(target, () => _root.ShowTip(target, tip), () => _root.HideTip(target));
        }
    }

    /// <summary>The cuisine / syrup icon of a person in a record, with what it did shown while the cursor rests on it (like in the meter).</summary>
    void MealIcon(Transform row, string icon, (double X, double W) column, double rowH, bool present, string effect, string fallback)
    {
        if (!present) return;
        var size = Math.Min(rowH - 6, 22);
        var image = UiKit.Box("Meal_" + icon, row, Color.white, raycast: true);
        image.sprite = UiKit.Icon(icon);
        image.preserveAspect = true;
        UiKit.Place(image.gameObject, column.X + (column.W - size) / 2, (rowH - 2 - size) / 2, size, size);
        var tip = effect.Length > 0 ? effect : fallback;
        var target = image.gameObject;
        UiKit.Hover(target, () => _root.ShowTip(target, tip), () => _root.HideTip(target));
    }

    void SwitchDetail(string tab)
    {
        if (_detail == tab) return;
        _detail = tab;
        _sScroll = 0;
        _bScroll = 0;
        Dirty();
    }

    /// <summary>
    /// Column positions for a table of <paramref name="total"/> pixels. Every column gets its share of the width by the given
    /// ratio, so widening the window widens all of them in the same proportion (and narrowing squeezes all of them alike).
    /// </summary>
    static (double X, double W)[] Columns(double total, params double[] ratios)
    {
        var sum = ratios.Sum();
        var result = new (double X, double W)[ratios.Length];
        double x = 0;
        for (var i = 0; i < ratios.Length; i++)
        {
            var width = total * ratios[i] / sum;
            result[i] = (x, width);
            x += width;
        }

        return result;
    }
    void DrawGraph(double x, double y, double w, double h, List<RecordSampleDto> samples)
    {
        var back = UiKit.Box("Graph", _body.transform, new Color(1f, 1f, 1f, 0.05f));
        UiKit.Place(back.gameObject, x, y, w, h);
        if (samples.Count == 0)
        {
            Text(back.transform, "기록 없음", 0, 0, w, h, 14, new Color(0.62f, 0.68f, 0.76f, 1f), TextAlignmentOptions.Midline);
            return;
        }

        var peak = Math.Max(1, samples.Max(s => s.PerSecond));
        var last = Math.Max(1, samples.Max(s => s.Second));
        var plotX = 8.0;
        var plotW = w - 16;
        var plotH = h - 22;
        // continuous area: one column per few pixels, each with the damage rate at that moment (straight between the samples),
        // so seconds without a sample do not leave holes
        var ordered = samples.OrderBy(s => s.Second).ToList();
        var columns = Math.Clamp((int)(plotW / 3), 40, 400);
        var colW = plotW / columns;
        for (var c = 0; c < columns; c++)
        {
            var value = RateAt(ordered, last * (c + 0.5) / columns);
            var height = Math.Max(1, plotH * value / peak);
            var left = plotX + c * colW;
            var fill = UiKit.Box("C" + c, back.transform, new Color(0.31f, 0.86f, 0.47f, 0.45f));
            UiKit.Place(fill.gameObject, left, 16 + plotH - height, colW + 0.5, height);
            var edge = UiKit.Box("E" + c, back.transform, new Color(0.45f, 1f, 0.62f, 1f));
            UiKit.Place(edge.gameObject, left, 16 + plotH - height, colW + 0.5, Math.Min(2, height));
        }
        Text(back.transform, $"DPS 최고 {UnitFormat.Short(peak)}", 8, 0, w * 0.5, 16, 12, new Color(0.62f, 0.68f, 0.76f, 1f));
        Text(back.transform, last + "초", w - 68, h - 18, 60, 16, 12, new Color(0.62f, 0.68f, 0.76f, 1f), TextAlignmentOptions.MidlineRight);
    }

    /// <summary>The damage rate at <paramref name="second"/>: before the first sample the first value, after the last the last, in between a straight line.</summary>
    static double RateAt(List<RecordSampleDto> ordered, double second)
    {
        if (second <= ordered[0].Second) return ordered[0].PerSecond;
        for (var i = 1; i < ordered.Count; i++)
        {
            var right = ordered[i];
            if (second > right.Second) continue;
            var left = ordered[i - 1];
            var span = right.Second - left.Second;
            return span <= 0 ? right.PerSecond : left.PerSecond + (right.PerSecond - left.PerSecond) * (second - left.Second) / span;
        }

        return ordered[^1].PerSecond;
    }

    void DrawSkills(double x, double y, double w, double h, RecordPlayerDto player)
    {
        var muted = new Color(0.62f, 0.68f, 0.76f, 1f);
        const double rowH = 22;
        var view = Math.Max(rowH, h - 22 - 16);
        var content = player.Skills.Count * rowH;
        var maxScroll = Math.Max(0, content - view);
        _sScroll = Math.Clamp(_sScroll, 0, maxScroll);
        var region = Region("skills", x, y, w, h, rowH, pixels =>
        {
            var next = Math.Clamp(_sScroll + pixels, 0, maxScroll);
            if (Math.Abs(next - _sScroll) < 0.5) return;
            _sScroll = next;
            if (!FastScroll("skills", next)) Redraw();
        });
        var box = ListBox(region.transform, 0, 22, w, view);
        var window = OpenList("skills", box, 0, w, _sScroll, view, content);
        // UID | skill | damage | hits | crit | lucky | share
        var sw = maxScroll > 0 ? w - 8 : w;
        var cols = Columns(sw, 10, 30, 14, 10, 12, 12, 12);
        var names = new[] { "UID", "스킬", "피해", "타수", "치명", "행운", "지분" };
        for (var c = 0; c < names.Length; c++)
            Text(region.transform, names[c], cols[c].X + 4, 0, cols[c].W - 8, 20, 12, muted, c >= 2 ? TextAlignmentOptions.MidlineRight : TextAlignmentOptions.MidlineLeft);
        TextMeshProUGUI note = null;
        var count = player.Skills.Count;
        if (maxScroll > 0)
            note = Text(region.transform, RangeNote(_sScroll, rowH, view, count), w - 260, h - 17, 252, 16, 11, muted, TextAlignmentOptions.MidlineRight);
        var total = Math.Max(1, player.Total);
        for (var i = (int)Math.Floor(window.From / rowH); i < player.Skills.Count; i++)
        {
            var yy = i * rowH - window.From;
            if (yy >= window.To - window.From) break;
            var s = player.Skills[i];
            var share = (double)s.Damage / total;
            var row = UiKit.Box("S" + i, window.Content.transform, Row);
            UiKit.Place(row.gameObject, 0, yy, sw, rowH - 1);
            var bar = UiKit.Box("Bar", row.transform, new Color(0.9f, 0.6f, 0.2f, 0.35f));
            var rt = UiKit.Rt(bar.gameObject);
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = new Vector2((float)Math.Clamp(share, 0.005, 1), 1f);
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            var hits = Math.Max(1, s.Hits);
            var cells = new[]
            {
                s.Id == 0 ? "-" : s.Id.ToString(),
                Esc(Fit(s.Name, cols[1].W - 8)),
                UnitFormat.Short(s.Damage),
                s.Hits.ToString(),
                UnitFormat.Percent((double)s.Crits / hits, 1),
                UnitFormat.Percent((double)s.Luckies / hits, 1),
                UnitFormat.Percent(share, 2),
            };
            for (var c = 0; c < cells.Length; c++)
                Text(row.transform, cells[c], cols[c].X + 4, 0, cols[c].W - 8, rowH, 13, c == 0 ? muted : Color.white, c >= 2 ? TextAlignmentOptions.MidlineRight : TextAlignmentOptions.MidlineLeft);
        }

        var skillBar = ScrollBar("skills", region.transform, w, 22, view, content, rowH, () => _sScroll);
        window.Sync = position =>
        {
            skillBar?.Invoke(position);
            if (note != null) note.text = RangeNote(position, rowH, view, count);
        };
        if (player.Skills.Count == 0) Text(region.transform, "사용한 스킬 기록이 없습니다.", 6, 22, w - 12, 22, 13, muted);
    }

    void DrawBuffs(double x, double y, double w, double h, RecordPlayerDto player)
    {
        var muted = new Color(0.62f, 0.68f, 0.76f, 1f);
        const double rowH = 22;
        var view = Math.Max(rowH, h - 22 - 16);
        var content = player.Buffs.Count * rowH;
        var maxScroll = Math.Max(0, content - view);
        _bScroll = Math.Clamp(_bScroll, 0, maxScroll);
        var region = Region("buffs", x, y, w, h, rowH, pixels =>
        {
            var next = Math.Clamp(_bScroll + pixels, 0, maxScroll);
            if (Math.Abs(next - _bScroll) < 0.5) return;
            _bScroll = next;
            if (!FastScroll("buffs", next)) Redraw();
        });
        var box = ListBox(region.transform, 0, 22, w, view);
        var window = OpenList("buffs", box, 0, w, _bScroll, view, content);
        // time | UID | buff | stacks | duration | cooldown | state
        var fw = maxScroll > 0 ? w - 8 : w;
        var cols = Columns(fw, 8, 10, 30, 8, 12, 12, 8);
        var names = new[] { "시간", "UID", "버프", "중첩", "지속", "쿨타임", "상태" };
        for (var c = 0; c < names.Length; c++)
            Text(region.transform, names[c], cols[c].X + 4, 0, cols[c].W - 8, 20, 12, muted, c >= 3 ? TextAlignmentOptions.MidlineRight : TextAlignmentOptions.MidlineLeft);
        TextMeshProUGUI note = null;
        var count = player.Buffs.Count;
        if (maxScroll > 0)
            note = Text(region.transform, RangeNote(_bScroll, rowH, view, count), w - 260, h - 17, 252, 16, 11, muted, TextAlignmentOptions.MidlineRight);
        for (var i = (int)Math.Floor(window.From / rowH); i < player.Buffs.Count; i++)
        {
            var yy = i * rowH - window.From;
            if (yy >= window.To - window.From) break;
            var b = player.Buffs[i];
            var row = UiKit.Box("F" + i, window.Content.transform, b.Active ? new Color(0.2f, 0.5f, 0.38f, 0.22f) : Row, raycast: true);
            UiKit.Place(row.gameObject, 0, yy, fw, rowH - 1);
            var description = _record.BuffInfo.FirstOrDefault(info => info.Name == b.Name)?.Description ?? "";
            if (description.Length > 0)
            {
                var target = row.gameObject;
                UiKit.Hover(target, () => _root.ShowTip(target, description), () => _root.HideTip(target)); // what the buff does, while the cursor rests on the row
            }

            var cells = new[]
            {
                b.Second + "초",
                b.Id == 0 ? "-" : b.Id.ToString(),
                Esc(Fit(b.Name, cols[2].W - 8)),
                b.Stacks > 0 ? b.Stacks.ToString() : "",
                b.Duration > 0 ? b.Duration.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "초" : "",
                b.Cooldown > 0 ? b.Cooldown.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "초" : "",
                b.Active ? "<color=#8fe0a8>시작</color>" : "<color=#ff9a9a>종료</color>",
            };
            for (var c = 0; c < cells.Length; c++)
                Text(row.transform, cells[c], cols[c].X + 4, 0, cols[c].W - 8, rowH, 13, c == 1 ? muted : Color.white, c >= 3 ? TextAlignmentOptions.MidlineRight : TextAlignmentOptions.MidlineLeft);
        }

        var buffBar = ScrollBar("buffs", region.transform, w, 22, view, content, rowH, () => _bScroll);
        window.Sync = position =>
        {
            buffBar?.Invoke(position);
            if (note != null) note.text = RangeNote(position, rowH, view, count);
        };
        if (player.Buffs.Count == 0) Text(region.transform, "얻은 버프 기록이 없습니다.", 6, 22, w - 12, 22, 13, muted);
    }
    /// <summary>A panel inside the body that scrolls with the mouse wheel.</summary>
    // The list areas live as long as the window: a redraw in the middle of a drag must not destroy the object being dragged.
    readonly Dictionary<string, GameObject> _regions = new();
    readonly HashSet<string> _regionsUsed = new(); // the regions the drawing that runs now uses
    readonly Dictionary<string, Action<double>> _regionScroll = new();

    const double ListBarWidth = 3; // the thin bar at the right edge of every list that scrolls (as thin as the chat window's)

    /// <summary>
    /// The thin bar at the right edge of a list: its thumb is as long as the share of the rows that shows and sits where the list is scrolled to.
    /// Nothing is drawn when every row fits. Call it after the rows are made, so the bar lies above them. The thumb can be dragged: the area for it is kept under the list's
    /// <paramref name="key"/> over the drawings, and it moves the list the same way as the wheel (<see cref="_regionScroll"/>).
    /// </summary>
    Action<double> ScrollBar(string key, Transform parent, double right, double y, double view, double total, double rowHeight, Func<double> position)
    {
        _barGrips.TryGetValue(key, out var grip);
        var max = total - view;
        if (max <= 0 || view < 24)
        {
            grip?.Hide();
            return null;
        }

        var track = UiKit.Box("ScrollTrack", parent, new Color(1f, 1f, 1f, 0.10f));
        var thumb = UiKit.Box("ScrollThumb", parent, new Color(1f, 1f, 1f, 0.5f));
        var length = Math.Max(18, view * view / total);
        UiKit.Place(track.gameObject, right - ListBarWidth, y, ListBarWidth, view);
        grip ??= _barGrips[key] = new ScrollGrip(_grips.transform, _body.transform, () => rowHeight, position, pixels => _regionScroll[key]?.Invoke(pixels));
        _barsUsed.Add(key);
        grip.Place(parent, right, y, view, length, max);
        void Move(double at) => UiKit.Place(thumb.gameObject, right - ListBarWidth, y + ScrollBarMath.ThumbTop(at, max, view - length), ListBarWidth, length);
        Move(position());
        return at =>
        {
            Move(at);
            grip.Follow();
        };
    }

    readonly Dictionary<string, ScrollGrip> _barGrips = new();
    readonly HashSet<string> _barsUsed = new(); // the bars the drawing that runs now has

    /// <summary>
    /// A list scrolled by pixels draws only the rows in a window around the part in view (one viewport above and below) into a container; scrolling then only moves the container,
    /// and the rows are drawn again only when the scroll leaves that window (or when the content itself changes).
    /// </summary>
    sealed class ScrollWindow
    {
        public GameObject Content;
        public double From, To, Total, View, Top, Width, Max, Scroll;
        public Action<double> Sync; // moves what shows the position (the thumb of the bar, the "n-m / total" note)
    }

    readonly Dictionary<string, ScrollWindow> _lists = new();

    ScrollWindow OpenList(string key, Transform parent, double top, double width, double scroll, double view, double total)
    {
        var from = Math.Max(0, scroll - view);
        var to = Math.Min(total, scroll + view * 2);
        var content = UiKit.Node("Content", parent);
        UiKit.Place(content, 0, top + from - scroll, width, Math.Max(1, to - from));
        var window = new ScrollWindow { Content = content, From = from, To = to, Total = total, View = view, Top = top, Width = width, Scroll = scroll, Max = Math.Max(0, total - view) };
        _lists[key] = window;
        return window;
    }

    /// <summary>Moves the list to <paramref name="next"/> without drawing its rows again; false when the rows in the window do not cover it (the caller redraws).</summary>
    bool FastScroll(string key, double next)
    {
        if (!_lists.TryGetValue(key, out var w) || w.Content == null) return false;
        if (!(next >= w.From || w.From <= 0) || !(next + w.View <= w.To || w.To >= w.Total)) return false;
        UiKit.Place(w.Content, 0, w.Top + w.From - next, w.Width, Math.Max(1, w.To - w.From));
        w.Scroll = next;
        w.Sync?.Invoke(next);
        return true;
    }

    static string RangeNote(double scroll, double rowH, double view, int count) =>
        $"{(int)Math.Floor(scroll / rowH) + 1}-{Math.Min(count, (int)Math.Ceiling((scroll + view) / rowH))} / {count}  (휠·드래그로 넘기기)";

    /// <summary>A box inside a region that clips its rows to its own rectangle (so a row scrolled past the header above it is cut there).</summary>
    static Transform ListBox(Transform parent, double x, double y, double w, double h)
    {
        var box = UiKit.Viewport("ListBox", parent);
        UiKit.Place(box, x, y, w, Math.Max(1, h));
        return box.transform;
    }

    GameObject Region(string key, double x, double y, double w, double h, double rowHeight, Action<double> scroll)
    {
        if (!_regions.TryGetValue(key, out var go) || go == null)
        {
            go = UiKit.Box("Region_" + key, _body.transform, new Color(1f, 1f, 1f, 0.03f), raycast: true).gameObject;
            _regions[key] = go;
            go.AddComponent<RectMask2D>(); // what a list draws past its edge is cut
            UiKit.ScrollerPixels(go, () => rowHeight, pixels => _regionScroll[key]?.Invoke(pixels)); // wheel and drag, by pixels
        }

        _regionScroll[key] = scroll; // the newest drawing knows the current limits
        for (var i = go.transform.childCount - 1; i >= 0; i--)
            UnityEngine.Object.Destroy(go.transform.GetChild(i).gameObject);
        UiKit.Place(go, x, y, w, h);
        if (!go.activeSelf) go.SetActive(true);
        _regionsUsed.Add(key);
        return go;
    }
    // ---- small builders

    TextMeshProUGUI _fitProbe;
    readonly Dictionary<string, string> _fitted = new();

    /// <summary>
    /// Shortens a text with an ellipsis only as far as it really has to be: the longest start of the text that is no wider than
    /// <paramref name="pixels"/>, measured with the same font and size it is drawn with (a guess of a fixed width per character
    /// cut names far too early, leaving empty space).
    /// </summary>
    string Fit(string text, double pixels, int fontSize = 13)
    {
        if (text.Length == 0) return text;
        var key = fontSize + "|" + (int)pixels + "|" + text;
        if (_fitted.TryGetValue(key, out var known)) return known;
        if (_fitProbe == null)
        {
            _fitProbe = UiKit.Text("FitProbe", _window.transform, fontSize, new Color(0f, 0f, 0f, 0f), TextAlignmentOptions.TopLeft); // invisible, but active so the text engine can measure
            _fitProbe.enableWordWrapping = false;
            _fitProbe.overflowMode = TextOverflowModes.Overflow;
            UiKit.Place(_fitProbe.gameObject, 0, 0, 10, 10);
        }

        _fitProbe.fontSize = fontSize;
        double Width(string s) => _fitProbe.GetPreferredValues(s, 100000f, 0f).x;
        string result;
        if (Width(text) <= pixels)
        {
            result = text;
        }
        else
        {
            int low = 0, high = text.Length - 1; // the longest prefix (plus the ellipsis) that fits
            while (low < high)
            {
                var mid = (low + high + 1) / 2;
                if (Width(text.Substring(0, mid) + "…") <= pixels) low = mid;
                else high = mid - 1;
            }

            result = low <= 0 ? "…" : text.Substring(0, low) + "…";
        }

        if (_fitted.Count > 3000) _fitted.Clear();
        _fitted[key] = result;
        return result;
    }
    /// <summary>Blue for a move to another place or a reset by hand, red for a failure, yellow for a clear (section, boss, dungeon) and the rest.</summary>
    static string ReasonColor(string reason) => reason switch
    {
        "장소 이동" or "직접 초기화" => "#6fb4ff",
        "전멸" or "던전 실패" => "#ff6b6b",
        _ => "#e8c27a",
    };

    static string Esc(string text) => text.Replace("<", "<​");

    TextMeshProUGUI Text(Transform parent, string text, double x, double y, double w, double h, float size, Color color,
        TextAlignmentOptions align = TextAlignmentOptions.MidlineLeft)
    {
        var t = UiKit.Text("Text", parent, size, color, align);
        UiKit.Place(t.gameObject, x, y, w, h);
        t.text = text;
        return t;
    }

    TextMeshProUGUI Btn(Transform parent, string caption, double x, double y, double w, double h, Color color, Action click)
    {
        var label = UiKit.Button("Btn_" + caption, parent, caption, color, click);
        UiKit.Place(label.transform.parent.gameObject, x, y, w, h);
        return label;
    }

}
