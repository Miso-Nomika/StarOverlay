using System;
using System.Collections.Generic;
using System.Text;
using StarOverlay.Ingame.Protocol;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// A form in the window of a plugin (<see cref="WidgetKind.Form"/>): tabs (when it has two or more), then the head line, the number boxes side by side, a progress bar, a big count-down,
/// the rows of a list (a dot, the name with small tags, a number box and an on/off switch), the state (a coloured dot, the state and a grey detail at the right) and one wide button.
/// When everything fits, the rows share the height of the window (they grow a little and the rest of the room is shared out evenly between them); when it does not, the part under the
/// tabs scrolls by pixels like the other lists (the wheel and a drag, a thin bar at the right, the row at the edge cut by a clipping box).
/// A number box opens a keypad right under it (under the boxes, or under its list row; what follows moves down and the rest of the form stays in sight, the part scrolls as usual and
/// is scrolled so the keypad shows whole). It is typed here with the mouse (no text input, so game keys are not mixed in); "확인" sends Press "form:&lt;id&gt;:&lt;key&gt;" with the number,
/// "취소" or a press anywhere else in the form closes it;
/// the button Press "form:&lt;id&gt;:action", a tab "form:&lt;id&gt;:tab" with its index, a switch "form:&lt;id&gt;:switch:&lt;row&gt;". What the plugin changes comes back with the next snapshot and
/// the form is drawn again (only when something it shows changed; the count-down is counted here every second).
/// </summary>
internal sealed class FormPanel
{
    static readonly Color Muted = new(0.62f, 0.68f, 0.76f, 1f);
    static readonly Color Cell = new(1f, 1f, 1f, 0.06f);
    static readonly Color Key = new(0.22f, 0.3f, 0.45f, 0.9f);
    static readonly Color KeyOff = new(0.22f, 0.3f, 0.45f, 0.45f);
    static readonly Color Confirm = new(0.2f, 0.45f, 0.36f, 1f);
    static readonly Color Start = new(0.2f, 0.45f, 0.36f, 1f);
    static readonly Color Stop = new(0.5f, 0.25f, 0.25f, 1f);
    static readonly Color Bar = new(0.29f, 0.56f, 0.85f, 0.55f);

    const double TabH = 26, HeadH = 20, FieldH = 46, ProgressH = 22, TimerH = 40, RowH = 44, StateH = 22, ButtonH = 32, MinGap = 6, RowGap = 3, EmptyH = 24;
    const double BarWidth = 3, BarRoom = 8;
    const double MinScale = 0.7, MaxScale = 1.6, ScaleWidth = 300; // a form without a list fits the window: its rows and text scale between these (wider than 300 px for more than 1)
    const string WidestLimit = "100,000,000"; // the limit a row's box is made wide enough for
    const double CompactBarH = 26, CompactFieldH = 50; // a compact form's bar and boxes (the boxes stay two-line down to MinScale)
    const double PadH = 164, PadLine = 26, PadInset = 6, PadKeyGap = 3;
    static readonly Color PadBack = new(0.07f, 0.08f, 0.1f, 0.98f);

    readonly UiRoot _root;
    readonly string _window;
    readonly GameObject _node;
    string _signature = "";
    string _structure = "";                       // what decides the layout of the form drawn last (see Structure): only its values changed when it is the same
    readonly List<Action> _updates = new();       // made with the form: each writes the current value of one part (a text, a colour, a bar) without drawing the form again
    string _formId = "";
    FormDto _form;
    string _open = ""; // the number box whose keypad is open (empty: none)
    string _openLabel = "";
    string _openValue = "";
    string _digits = "";
    int _shownTab = -1;
    double _scale = 1;            // the size of the rows and the text of a form without a list (1 = natural)
    double _rowH = RowH, _rowGap = RowGap, _rowFont = 14; // the look of the list rows (the plugin's settings)
    bool _reveal;                 // the keypad was just opened: the part is scrolled so it shows whole
    double _padTop = -1, _padBottom; // where the keypad is in the scrolling part (-1: not drawn)

    // the scrolling part under the tabs
    GameObject _view;
    GameObject _content;
    Image _barTrack, _barThumb;
    readonly ScrollGrip _barGrip; // drags the bar; not made anew with the form
    double _scroll, _maxScroll, _viewH, _contentH, _viewW;

    TextMeshProUGUI _timer;
    TextMeshProUGUI _measure; // a hidden text that measures how wide a text is drawn (the limit box of a row is as wide as "상한 100,000,000")
    string _timerLead = "", _timerTail = ""; // the words around the count-down ("남은 시간 " ... " · 추정" in the bar of a compact form)
    long _timerSecond = long.MinValue;

    public FormPanel(UiRoot root, string window, Transform parent, Transform grips)
    {
        _root = root;
        _window = window;
        _node = UiKit.Node("Form", parent);
        _barGrip = new ScrollGrip(grips, parent, () => _rowH, () => _scroll, Scrolled);
    }

    public void Hide()
    {
        _node.SetActive(false);
        _barGrip.Hide();
    }

    /// <summary>Draws the form from <paramref name="y"/> down over the rest of the body (<paramref name="h"/>); returns the height it takes.</summary>
    public double Apply(WidgetDto widget, double y, double w, double h)
    {
        _node.SetActive(true);
        UiKit.Place(_node, 0, y, w, h);
        _form = widget.Form ?? new FormDto();
        _formId = widget.Id;
        if (_form.Tab != _shownTab)
        {
            _shownTab = _form.Tab;
            _scroll = 0; // another tab starts at its top
        }

        if (_open.Length > 0 && !OpenStillThere()) Close(); // the box went away or cannot be changed any more
        var signature = Signature(w, h);
        if (signature != _signature)
        {
            _signature = signature;
            // only values changed (a state, a price, the bar): the parts already there are written again; destroying and making the form again made it blink
            if (_updates.Count > 0 && Structure(w, h) == _structure)
                foreach (var update in _updates) update();
            else Build(w, h);
        }

        if (!_barGrip.Shown) PlaceBar(_form.Tabs.Count >= 2 ? TabH + MinGap : 0); // the form was hidden and is shown again as it was

        return h;
    }

    /// <summary>
    /// What decides which parts the form has and where they are: the size, the open keypad, the tabs, which lines are there, the lengths that set the widths of the note, the detail,
    /// the count-down and the button's letters, the boxes and the rows with their keys. The rest (texts, colours, the bar, the values in the boxes, a switch's state) is written by <see cref="_updates"/>.
    /// </summary>
    string Structure(double w, double h)
    {
        var sb = new StringBuilder();
        sb.Append((int)w).Append('x').Append((int)h).Append('|').Append(_open).Append('|').Append(_digits).Append('|')
            .Append(string.Join(",", _form.Tabs)).Append('@').Append(_form.Tab).Append('|')
            .Append(_form.Title.Length > 0).Append(_form.Note.Length).Append(',').Append(_form.State.Length > 0).Append(_form.Detail.Length).Append(',')
            .Append(_form.Progress >= 0).Append(_form.ProgressText.Length > 0).Append('|').Append(_form.TimerEndsAtMs > 0).Append(_form.TimerLabel).Append('|').Append(_form.TimerNote).Append('|')
            .Append(_form.RowsEmpty).Append('|').Append(_form.Action.Length).Append('|').Append(_form.RowHeight).Append(',').Append(_form.RowGap).Append(',').Append(_form.RowFont);
        foreach (var field in _form.Fields) sb.Append('#').Append(field.Key).Append('=').Append(field.Label).Append(field.Locked ? "L" : "");
        foreach (var row in _form.Rows)
            sb.Append('~').Append(row.Key).Append('=').Append(row.Field).Append('=').Append(row.FieldLabel).Append('=').Append(row.Switch != 0).Append(TryColor(row.Mark, out _));
        return sb.ToString();
    }

    /// <summary>The value of a number box as the form says now (a box or a list row's box).</summary>
    string CurrentValue(string key)
    {
        var field = _form?.Fields.Find(f => f.Key == key);
        if (field != null) return field.Value;
        return _form?.Rows.Find(r => r.Field == key)?.FieldValue ?? "";
    }

    /// <summary>The count-down, every frame: the text changes once a second.</summary>
    public void Tick()
    {
        if (_timer == null || _form == null || _form.TimerEndsAtMs <= 0 || !_node.activeInHierarchy) return;
        var left = (_form.TimerEndsAtMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000;
        if (left == _timerSecond) return;
        _timerSecond = left;
        _timer.text = _timerLead + TimerText(left) + _timerTail;
    }

    bool OpenStillThere()
    {
        var field = _form.Fields.Find(f => f.Key == _open);
        if (field != null) return !field.Locked;
        return _form.Rows.Exists(r => r.Field == _open);
    }

    string Signature(double w, double h)
    {
        var sb = new StringBuilder();
        sb.Append((int)w).Append('x').Append((int)h).Append('|').Append(_open).Append('|').Append(_digits).Append('|')
            .Append(_form.Title).Append('|').Append(_form.Note).Append('|').Append(_form.Progress).Append('|').Append(_form.ProgressText).Append('|').Append(_form.ProgressColor).Append('|')
            .Append(_form.State).Append('|').Append(_form.StateColor).Append('|').Append(_form.Detail).Append('|').Append(_form.Action).Append(_form.ActionStops ? "!" : "").Append('|')
            .Append(string.Join(",", _form.Tabs)).Append('@').Append(_form.Tab).Append('|').Append(_form.TimerEndsAtMs).Append(_form.TimerLabel).Append(_form.TimerNote).Append('|').Append(_form.RowsEmpty)
            .Append('|').Append(_form.RowHeight).Append(',').Append(_form.RowGap).Append(',').Append(_form.RowFont);
        foreach (var field in _form.Fields) sb.Append('#').Append(field.Key).Append('=').Append(field.Label).Append('=').Append(field.Value).Append(field.Locked ? "L" : "");
        foreach (var row in _form.Rows)
        {
            sb.Append('~').Append(row.Key).Append('=').Append(row.Name).Append('=').Append(row.Mark).Append('=').Append(row.Field).Append('=').Append(row.FieldLabel).Append('=').Append(row.FieldValue).Append('=').Append(row.Switch);
            foreach (var tag in row.Tags) sb.Append('+').Append(tag.Label).Append(':').Append(tag.Value).Append(':').Append(tag.Color);
        }

        return sb.ToString();
    }

    void Clear()
    {
        // the clipping box under the tabs is kept (a new one each time could draw its rows unclipped for a frame); what is in it and everything else goes
        for (var i = _node.transform.childCount - 1; i >= 0; i--)
        {
            var child = _node.transform.GetChild(i).gameObject;
            if (child != _view) UnityEngine.Object.Destroy(child);
        }

        if (_view != null)
            for (var i = _view.transform.childCount - 1; i >= 0; i--) UnityEngine.Object.Destroy(_view.transform.GetChild(i).gameObject);
        _content = null;
        _barTrack = _barThumb = null;
        _timer = null;
        _measure = null;
        _timerSecond = long.MinValue;
    }

    /// <summary>How wide <paramref name="text"/> is drawn at <paramref name="size"/> (the game's font, measured).</summary>
    double Measure(string text, double size)
    {
        if (_measure == null)
        {
            _measure = UiKit.Text("Measure", _node.transform, 14, new Color(0, 0, 0, 0), TextAlignmentOptions.MidlineLeft);
            _measure.raycastTarget = false;
            UiKit.Place(_measure.gameObject, 0, 0, 1, 1);
        }

        _measure.fontSize = (float)size;
        return _measure.GetPreferredValues(text, 10000f, 1000f).x;
    }

    void Build(double w, double h)
    {
        Clear();
        _updates.Clear();
        _structure = Structure(w, h);
        _padTop = -1;
        var top = 0.0;
        if (_form.Tabs.Count >= 2)
        {
            Tabs(w);
            top = TabH + MinGap;
        }

        _rowH = _form.RowHeight > 0 ? Math.Clamp(_form.RowHeight, 24, 120) : RowH;
        _rowGap = _form.RowGap >= 0 ? Math.Min(_form.RowGap, 40) : RowGap;
        _rowFont = _form.RowFont > 0 ? Math.Clamp(_form.RowFont, 8, 30) : 14;

        // the rows that are there, with their natural heights; the boxes, the button and the list rows grow up to half again when there is room, the rest is shared out as gaps.
        // A form without a list (the sale) is compact: three lines (the state with the note, the boxes with the button at their end, the bar with what is sold and the count-down)
        var compact = _form.Rows.Count == 0 && _form.RowsEmpty.Length == 0;
        var rows = new List<(string Kind, double H, bool Grows)>();
        if (compact)
        {
            if (_form.State.Length > 0 || _form.Detail.Length > 0 || _form.Note.Length > 0 || (_form.Title.Length > 0 && _form.Tabs.Count < 2)) rows.Add(("status", HeadH, false));
            if (_form.Fields.Count > 0 || _form.Action.Length > 0) rows.Add(("fields", CompactFieldH, true));
            if (_open.Length > 0 && _form.Fields.Exists(f => f.Key == _open)) rows.Add(("pad", PadH, false));
            if (_form.Progress >= 0 || _form.TimerEndsAtMs > 0) rows.Add(("meter", CompactBarH, false));
        }
        else if ((_form.Title.Length > 0 && _form.Tabs.Count < 2) || _form.Note.Length > 0) rows.Add(("head", HeadH, false)); // a title only without tabs (the tab says it)
        if (!compact)
        {
            if (_form.Fields.Count > 0) rows.Add(("fields", FieldH, true));
            if (_open.Length > 0 && _form.Fields.Exists(f => f.Key == _open)) rows.Add(("pad", PadH, false)); // the keypad of a box: right under the boxes
            if (_form.Progress >= 0) rows.Add(("progress", ProgressH, false));
            if (_form.TimerEndsAtMs > 0) rows.Add(("timer", TimerH, false));
            if (_form.Rows.Count > 0) rows.Add(("list", _form.Rows.Count * (_rowH + _rowGap) - _rowGap + (_form.Rows.Exists(r => r.Field.Length > 0 && r.Field == _open) ? PadH + _rowGap : 0), false));
            else if (_form.RowsEmpty.Length > 0) rows.Add(("empty", EmptyH, false));
            if (_form.State.Length > 0 || _form.Detail.Length > 0) rows.Add(("state", StateH, false));
            if (_form.Action.Length > 0) rows.Add(("button", ButtonH, true));
        }

        if (rows.Count == 0)
        {
            if (_view != null && _view.activeSelf) _view.SetActive(false); // nothing to show in it
            return;
        }

        // a form without a list (the sale) fits the window: everything but the keypad scales with the room, text and gaps too, down to MinScale (then it scrolls) and up to MaxScale
        // (and no larger than the width carries); the keypad is not counted, so opening it does not change the sizes (it moves what follows down and the part scrolls)
        _scale = 1;
        if (compact)
        {
            var bare = 0.0;
            var count = 0;
            foreach (var row in rows)
            {
                if (row.Kind == "pad") continue;
                bare += row.H;
                count++;
            }

            bare += MinGap * Math.Max(0, count - 1);
            var room = Math.Max(10, h - top);
            _scale = Math.Clamp(room / bare, MinScale, Math.Max(MinScale, Math.Min(MaxScale, w / ScaleWidth)));
            for (var i = 0; i < rows.Count; i++)
                if (rows[i].Kind != "pad") rows[i] = (rows[i].Kind, rows[i].H * _scale, rows[i].Grows);
        }

        var minGap = MinGap * _scale;
        var natural = 0.0;
        var growing = 0.0;
        foreach (var row in rows)
        {
            natural += row.H;
            if (row.Grows) growing += row.H;
        }

        _viewH = Math.Max(10, h - top);
        _contentH = natural + minGap * (rows.Count - 1);
        _maxScroll = Math.Max(0, _contentH - _viewH);
        _scroll = Math.Clamp(_scroll, 0, _maxScroll);
        var scrolls = _maxScroll > 0;
        _viewW = w;
        var cw = scrolls ? w - BarRoom : w; // a part that scrolls keeps a strip free for its bar

        if (_view == null)
        {
            _view = UiKit.Viewport("FormView", _node.transform);
            var catcher = _view.AddComponent<Image>();
            catcher.color = new Color(0, 0, 0, 0.001f); // the wheel and a drag over empty room scroll too
            catcher.raycastTarget = true;
            UiKit.ScrollerPixels(_view, () => _rowH, Scrolled);
        }
        else if (!_view.activeSelf) _view.SetActive(true);
        UiKit.Place(_view, 0, top, w, _viewH);
        _content = UiKit.Node("FormContent", _view.transform);
        UiKit.Place(_content, 0, -_scroll, cw, Math.Max(_contentH, _viewH));

        var spare = scrolls ? 0 : Math.Max(0, _viewH - _contentH);
        var grow = growing > 0 ? Math.Min(0.5, spare * 0.5 / growing) : 0; // at most half of the spare room makes the boxes and the button taller
        spare -= growing * grow;
        // a compact form keeps its lines together in the middle of the room; the others share the room out between their rows
        var gap = compact || rows.Count <= 1 ? minGap : minGap + spare / (rows.Count - 1);
        var y = compact || rows.Count <= 1 ? spare / 2 : 0.0;
        var parent = _content.transform;
        foreach (var row in rows)
        {
            var rh = row.Grows ? row.H * (1 + grow) : row.H;
            switch (row.Kind)
            {
                case "head": Head(parent, y, cw, rh); break;
                case "fields": Fields(parent, y, cw, rh, compact); break;
                case "pad": Keypad(parent, y, cw); break;
                case "progress": Progress(parent, y, cw, rh); break;
                case "timer": Timer(parent, y, cw, rh); break;
                case "list": List(parent, y, cw); break;
                case "empty": Empty(parent, y, cw, rh); break;
                case "state": State(parent, y, cw, rh); break;
                case "button": Button(parent, y, cw, rh); break;
                case "status": Status(parent, y, cw, rh); break;
                case "meter": Meter(parent, y, cw, rh); break;
            }

            y += rh + gap;
        }

        if (_padTop >= 0) Catcher(parent, cw);
        if (scrolls)
        {
            _barTrack = UiKit.Box("FormScrollTrack", _node.transform, new Color(1f, 1f, 1f, 0.10f));
            _barThumb = UiKit.Box("FormScrollThumb", _node.transform, new Color(1f, 1f, 1f, 0.5f));
            PlaceBar(top);
        }
        else _barGrip.Hide();

        if (_reveal && _padTop >= 0)
        {
            // just opened: scrolled so the keypad shows whole (and the box over it when there is room), never further than the part goes
            _reveal = false;
            var want = _scroll;
            if (_padBottom > want + _viewH) want = _padBottom - _viewH;
            if (_padTop - _rowH < want) want = Math.Max(_padTop - _rowH, _padBottom - _viewH);
            want = Math.Clamp(want, 0, _maxScroll);
            if (Math.Abs(want - _scroll) >= 0.5) Scrolled(want - _scroll);
        }
    }

    /// <summary>
    /// While a keypad is open, a clear layer over the rest of the scrolling part: a press there closes the keypad (the form under it stays in sight; the wheel and a drag still scroll, they go
    /// on to the part). The keypad itself is put over it.
    /// </summary>
    void Catcher(Transform parent, double w)
    {
        var label = UiKit.Button("FormPadCatcher", parent, "", new Color(0f, 0f, 0f, 0.001f), Close);
        var catcher = label.transform.parent.gameObject;
        UiKit.Place(catcher, 0, 0, w, Math.Max(_contentH, _viewH));
        var pad = parent.Find("FormPad");
        if (pad != null) pad.SetAsLastSibling();
    }

    void Scrolled(double pixels)
    {
        if (_content == null || _maxScroll <= 0) return;
        var next = Math.Clamp(_scroll + pixels, 0, _maxScroll);
        if (Math.Abs(next - _scroll) < 0.5) return;
        _scroll = next;
        var rt = UiKit.Rt(_content);
        rt.anchoredPosition = new Vector2(0f, (float)_scroll); // moved, not drawn again
        var top = _form.Tabs.Count >= 2 ? TabH + MinGap : 0;
        PlaceBar(top);
    }

    /// <summary>The thin bar at the right: its thumb is as long as the share that shows and sits where the part is scrolled to (as the bar of the other lists).</summary>
    void PlaceBar(double top)
    {
        if (_barTrack == null) return;
        var thumb = Math.Min(_viewH, Math.Max(18, _viewH * _viewH / _contentH));
        var offset = ScrollBarMath.ThumbTop(_scroll, _maxScroll, _viewH - thumb);
        UiKit.Place(_barTrack.gameObject, _viewW - BarWidth, top, BarWidth, _viewH);
        UiKit.Place(_barThumb.gameObject, _viewW - BarWidth, top + offset, BarWidth, thumb);
        _barGrip.Place(_node.transform, _viewW, top, _viewH, thumb, _maxScroll);
    }

    void Tabs(double w)
    {
        const double between = 4;
        var count = _form.Tabs.Count;
        var tw = (w - between * (count - 1)) / count;
        for (var i = 0; i < count; i++)
        {
            var index = i;
            var on = i == _form.Tab;
            var label = UiKit.Button("FormTab_" + i, _node.transform, _form.Tabs[i], on ? Key : KeyOff, () =>
            {
                if (index != _form.Tab) Send("tab", index.ToString());
            });
            label.fontSize = 14;
            label.color = on ? Color.white : Muted;
            UiKit.Place(label.transform.parent.gameObject, i * (tw + between), 0, tw, TabH);
        }
    }

    void Head(Transform parent, double y, double w, double h)
    {
        var noteW = _form.Note.Length > 0 ? Math.Min(w * 0.5, 16 + _form.Note.Length * 8.5 * _scale) : 0;
        var title = UiKit.Text("FormTitle", parent, (float)(15 * _scale), Color.white, TextAlignmentOptions.MidlineLeft);
        UiKit.Place(title.gameObject, 2, y, Math.Max(10, w - noteW - 6), h);
        title.text = _form.Tabs.Count < 2 ? _form.Title : "";
        _updates.Add(() => UiKit.SetText(title, _form.Tabs.Count < 2 ? _form.Title : ""));
        if (noteW <= 0) return;
        var note = UiKit.Text("FormNote", parent, (float)(13 * _scale), Muted, TextAlignmentOptions.MidlineRight);
        UiKit.Place(note.gameObject, w - noteW - 2, y, noteW, h);
        note.text = _form.Note;
        _updates.Add(() => UiKit.SetText(note, _form.Note));
    }

    void Fields(Transform parent, double y, double w, double h, bool withButton = false)
    {
        const double between = 6;
        if (withButton && _form.Action.Length > 0)
        {
            // the button at the end of the boxes' line (the whole line when there are no boxes)
            var bw = _form.Fields.Count == 0 ? w : Math.Clamp(w * 0.28, 64, 160);
            Button(parent, y, w, h, w - bw, bw);
            w -= bw + between;
        }

        var count = _form.Fields.Count;
        if (count == 0) return;
        var cw = (w - between * (count - 1)) / count;
        for (var i = 0; i < count; i++)
        {
            var field = _form.Fields[i];
            var fieldKey = field.Key;
            var box = NumberBox(parent, field.Key, field.Label, field.Value, field.Locked, i * (cw + between), y, cw, h, withButton ? 34 : 40, -1, () => _form.Fields.Find(f => f.Key == fieldKey)?.Value ?? "");
            box.name = "FormField_" + field.Key;
        }
    }

    /// <summary>A number box: its small name at the top left and the value (or a grey "입력") at the bottom right; pressing it opens the keypad unless it is locked.</summary>
    GameObject NumberBox(Transform parent, string key, string caption, string value, bool locked, double x, double y, double w, double h, double oneLineBelow = 40, double captionW = -1, Func<string> current = null)
    {
        current ??= () => CurrentValue(key); // the value the form says now (written again by an update, read again when the keypad opens)
        var label = UiKit.Button("Box_" + key, parent, "", Cell, () =>
        {
            if (locked) return;
            _open = key;
            _openLabel = caption;
            _openValue = current(); // the value now (it may have been written again since the box was made)
            _digits = "";
            _reveal = true;
            Rebuild();
        });
        var box = label.transform.parent.gameObject;
        UiKit.Place(box, x, y, w, h);
        var small = h < oneLineBelow; // low: the name and the value side by side
        var captionSize = Math.Clamp(h * 0.26, 11, 16);
        var name = UiKit.Text("Caption", box.transform, (float)(small ? 11 : captionSize), Muted, small ? TextAlignmentOptions.MidlineLeft : TextAlignmentOptions.TopLeft);
        var sideBySide = small && captionW > 0; // a measured box: the name as wide as it is, the value in the rest
        UiKit.Place(name.gameObject, small ? 6 : 8, small ? 0 : 5, sideBySide ? captionW + 2 : small ? w * 0.45 : w - 16, small ? h : captionSize + 4);
        name.text = caption;
        var empty = value.Length == 0;
        var text = UiKit.Text("Value", box.transform, (float)Math.Clamp(h * 0.4, small ? 13 : 16, 30), empty ? Muted : Color.white, small ? TextAlignmentOptions.MidlineRight : TextAlignmentOptions.BottomRight);
        if (sideBySide) UiKit.Place(text.gameObject, 6 + captionW + 4, 0, Math.Max(10, w - captionW - 16), h);
        else if (small) UiKit.Place(text.gameObject, w * 0.4, 0, w * 0.6 - 6, h);
        else UiKit.Place(text.gameObject, 8, captionSize + 6, w - 16, h - captionSize - 10);
        text.enableAutoSizing = true;
        text.fontSizeMin = 10f;
        text.fontSizeMax = text.fontSize;
        text.text = empty ? "입력" : value;
        _updates.Add(() =>
        {
            var now = current();
            UiKit.SetText(text, now.Length == 0 ? "입력" : now);
            text.color = now.Length == 0 ? Muted : Color.white;
            if (locked) text.alpha = 0.6f; // a new colour brings the alpha back to 1
        });
        if (locked)
        {
            name.alpha = 0.6f;
            text.alpha = 0.6f;
        }

        return box;
    }

    void Progress(Transform parent, double y, double w, double h)
    {
        var back = UiKit.Box("FormBar", parent, Cell);
        UiKit.Place(back.gameObject, 0, y, w, h);
        Fill(back.transform, w, h);
        var text = UiKit.Text("Text", back.transform, (float)(13 * _scale), Color.white, TextAlignmentOptions.Center);
        UiKit.Stretch(text.gameObject, 6, 0, 6, 0);
        text.text = _form.ProgressText;
        _updates.Add(() => UiKit.SetText(text, _form.ProgressText));
    }

    /// <summary>The filled part of a bar (as much of <paramref name="w"/> as the progress says, in its colour); written again by an update, hidden while it is empty.</summary>
    void Fill(Transform back, double w, double h)
    {
        var fill = UiKit.Box("Fill", back, Bar);
        void Show()
        {
            var share = _form.Progress >= 0 ? Math.Clamp(_form.Progress / 1000.0, 0, 1) : 0;
            fill.color = TryColor(_form.ProgressColor, out var color) ? new Color(color.r, color.g, color.b, 0.55f) : Bar;
            UiKit.Place(fill.gameObject, 0, 0, w * share, h);
            if (fill.gameObject.activeSelf != share > 0) fill.gameObject.SetActive(share > 0);
        }

        Show();
        _updates.Add(Show);
    }

    /// <summary>The count-down: its small grey name at the left, the time big in the middle and the grey note ("추정") at the right.</summary>
    void Timer(Transform parent, double y, double w, double h)
    {
        var caption = UiKit.Text("TimerLabel", parent, (float)(13 * _scale), Muted, TextAlignmentOptions.MidlineLeft);
        UiKit.Place(caption.gameObject, 2, y, w * 0.3, h);
        caption.text = _form.TimerLabel;
        _timer = UiKit.Text("Timer", parent, (float)(28 * _scale), Color.white, TextAlignmentOptions.Center);
        _timerLead = _timerTail = "";
        UiKit.Place(_timer.gameObject, w * 0.25, y, w * 0.5, h);
        _timerSecond = long.MinValue;
        Tick();
        _updates.Add(TimerAgain);
        if (_form.TimerNote.Length == 0) return;
        var note = UiKit.Text("TimerNote", parent, (float)(13 * _scale), Muted, TextAlignmentOptions.MidlineRight);
        UiKit.Place(note.gameObject, w * 0.75, y, w * 0.25 - 2, h);
        note.text = _form.TimerNote;
    }

    static string TimerText(long seconds)
    {
        if (seconds < 0) seconds = 0;
        return seconds >= 3600 ? $"{seconds / 3600}:{seconds % 3600 / 60:00}:{seconds % 60:00}" : $"{seconds / 60:00}:{seconds % 60:00}";
    }

    void List(Transform parent, double y, double w)
    {
        foreach (var row in _form.Rows)
        {
            Row(parent, row, y, w);
            y += _rowH + _rowGap;
            if (row.Field.Length == 0 || row.Field != _open) continue;
            Keypad(parent, y, w); // the keypad of the row's box: right under the row, the rows after it move down
            y += PadH + _rowGap;
        }
    }

    /// <summary>A list row: the dot, the name (top) and the tags (bottom) at the left, the number box and the switch at the right.</summary>
    void Row(Transform parent, FormRowDto row, double y, double w)
    {
        var back = UiKit.Box("FormRow_" + row.Key, parent, Cell);
        UiKit.Place(back.gameObject, 0, y, w, _rowH);
        var right = w - 4;
        if (row.Switch != 0)
        {
            var on = row.Switch == 1;
            var key = row.Key;
            var label = UiKit.Button("Switch", back.transform, on ? "켜짐" : "꺼짐", on ? Start : KeyOff, () => Send("switch:" + key, ""));
            label.fontSize = (float)Math.Clamp(_rowFont - 1, 10, 18);
            label.color = on ? Color.white : Muted;
            var plate = label.transform.parent.GetComponent<Image>();
            _updates.Add(() =>
            {
                var now = _form.Rows.Find(r => r.Key == key)?.Switch == 1;
                UiKit.SetText(label, now ? "켜짐" : "꺼짐");
                label.color = now ? Color.white : Muted;
                if (plate != null) plate.color = now ? Start : KeyOff;
            });
            var sw = Math.Clamp(_rowH * 1.2, 46, 72);
            var sh = Math.Max(16, _rowH - Math.Clamp(_rowH * 0.36, 8, 20));
            UiKit.Place(label.transform.parent.gameObject, right - sw, (_rowH - sh) / 2, sw, sh);
            right -= sw + 4;
        }

        if (row.Field.Length > 0)
        {
            // as wide as the name and a limit of 100,000,000 at the size they are drawn (measured; it follows the row height), the room left goes to the name and the prices
            var bh = Math.Max(16, _rowH - Math.Clamp(_rowH * 0.27, 6, 16));
            var oneLine = bh < 40;
            var label = row.FieldLabel.Length > 0 ? row.FieldLabel : "상한";
            double bw, captionW = -1;
            if (oneLine)
            {
                captionW = Measure(label, 11);
                bw = 6 + captionW + 4 + Measure(WidestLimit, Math.Clamp(bh * 0.4, 13, 30)) + 10;
            }
            else bw = Math.Max(Measure(label, Math.Clamp(bh * 0.26, 11, 16)), Measure(WidestLimit, Math.Clamp(bh * 0.4, 16, 30))) + 20;
            bw = Math.Min(bw, w * 0.45);
            var rowKey = row.Key;
            NumberBox(back.transform, row.Field, row.FieldLabel, row.FieldValue, false, right - bw, (_rowH - bh) / 2, bw, bh, 40, captionW, () => _form.Rows.Find(r => r.Key == rowKey)?.FieldValue ?? "");
            right -= bw + 6;
        }

        var x = 8.0;
        if (row.Mark.Length > 0 && TryColor(row.Mark, out var mark))
        {
            var dot = UiKit.Box("Dot", back.transform, mark);
            dot.sprite = MarkArt.Dot;
            dot.preserveAspect = true;
            var markKey = row.Key;
            _updates.Add(() =>
            {
                if (TryColor(_form.Rows.Find(r => r.Key == markKey)?.Mark, out var now)) dot.color = now;
            });
            var size = Math.Clamp(_rowFont * 0.72, 7, 18); // with the size of the name (the setting "글자 크기")
            UiKit.Place(dot.gameObject, x, (_rowH - size) / 2, size, size);
            x += size + 6;
        }

        var name = UiKit.Text("Name", back.transform, (float)_rowFont, Color.white, TextAlignmentOptions.BottomLeft);
        UiKit.Place(name.gameObject, x, 3, Math.Max(10, right - x - 4), _rowH / 2 - 1);
        name.text = row.Name;
        var line = UiKit.Text("Tags", back.transform, (float)Math.Max(9, _rowFont - 2), Color.white, TextAlignmentOptions.TopLeft);
        UiKit.Place(line.gameObject, x, _rowH / 2 + 1, Math.Max(10, right - x - 4), _rowH / 2 - 3);
        line.text = TagsText(row);
        var nameKey = row.Key;
        _updates.Add(() =>
        {
            var now = _form.Rows.Find(r => r.Key == nameKey);
            if (now == null) return;
            UiKit.SetText(name, now.Name);
            UiKit.SetText(line, TagsText(now));
        });
    }

    /// <summary>The small tags under a row's name: "label value" pairs, the value in its colour.</summary>
    static string TagsText(FormRowDto row)
    {
        var tags = new StringBuilder();
        foreach (var tag in row.Tags)
        {
            if (tags.Length > 0) tags.Append("   ");
            tags.Append("<color=#9ea9bb>").Append(tag.Label).Append("</color> ");
            tags.Append(TryColor(tag.Color, out _) ? "<color=" + tag.Color + ">" + tag.Value + "</color>" : tag.Value);
        }

        return tags.ToString();
    }

    void Empty(Transform parent, double y, double w, double h)
    {
        var text = UiKit.Text("FormEmpty", parent, 13, Muted, TextAlignmentOptions.MidlineLeft);
        UiKit.Place(text.gameObject, 4, y, w - 8, h);
        text.text = _form.RowsEmpty;
    }

    void State(Transform parent, double y, double w, double h)
    {
        var ink = TryColor(_form.StateColor, out var color) ? color : Muted;
        var dot = UiKit.Box("FormDot", parent, ink);
        dot.sprite = MarkArt.Dot;
        dot.preserveAspect = true;
        var size = 12 * _scale;
        UiKit.Place(dot.gameObject, 3, y + (h - size) / 2, size, size);
        var detailW = _form.Detail.Length > 0 ? Math.Min(w * 0.5, 16 + _form.Detail.Length * 8 * _scale) : 0;
        var state = UiKit.Text("FormState", parent, (float)(14 * _scale), Color.white, TextAlignmentOptions.MidlineLeft);
        UiKit.Place(state.gameObject, 3 + size + 7, y, Math.Max(10, w - detailW - size - 14), h);
        state.enableAutoSizing = true;
        state.fontSizeMin = 10f;
        state.fontSizeMax = (float)(14 * _scale);
        state.text = _form.State;
        _updates.Add(() =>
        {
            dot.color = TryColor(_form.StateColor, out var now) ? now : Muted;
            UiKit.SetText(state, _form.State);
        });
        if (detailW <= 0) return;
        var detail = UiKit.Text("FormDetail", parent, (float)(13 * _scale), Muted, TextAlignmentOptions.MidlineRight);
        UiKit.Place(detail.gameObject, w - detailW - 2, y, detailW, h);
        detail.text = _form.Detail;
        _updates.Add(() => UiKit.SetText(detail, _form.Detail));
    }

    void Button(Transform parent, double y, double w, double h, double x = 0, double bw = -1)
    {
        if (bw < 0) bw = w;
        var label = UiKit.Button("FormAction", parent, _form.Action, _form.ActionStops ? Stop : Start, () => Send("action", ""));
        label.fontSize = (float)Math.Clamp(Math.Min(h * 0.36, bw / Math.Max(3, _form.Action.Length) * 0.85), 11, 22);
        label.enableAutoSizing = true;
        label.fontSizeMin = 10f;
        label.fontSizeMax = label.fontSize;
        UiKit.Place(label.transform.parent.gameObject, x, y, bw, h);
        var plate = label.transform.parent.GetComponent<Image>();
        _updates.Add(() =>
        {
            UiKit.SetText(label, _form.Action);
            if (plate != null) plate.color = _form.ActionStops ? Stop : Start;
        });
    }

    /// <summary>The first line of a compact form: the coloured dot and the state (the grey detail after it), the note at the right (the title only when there are no tabs to say it).</summary>
    void Status(Transform parent, double y, double w, double h)
    {
        var noteW = _form.Note.Length > 0 ? Math.Min(w * 0.45, 12 + _form.Note.Length * 8 * _scale) : 0;
        var x = 2.0;
        Image dot = null;
        if (_form.State.Length > 0)
        {
            var ink = TryColor(_form.StateColor, out var color) ? color : Muted;
            dot = UiKit.Box("FormDot", parent, ink);
            dot.sprite = MarkArt.Dot;
            dot.preserveAspect = true;
            var size = 10 * _scale;
            UiKit.Place(dot.gameObject, x, y + (h - size) / 2, size, size);
            x += size + 6;
        }

        var state = UiKit.Text("FormState", parent, (float)(14 * _scale), Color.white, TextAlignmentOptions.MidlineLeft);
        UiKit.Place(state.gameObject, x, y, Math.Max(10, w - noteW - x - 4), h);
        state.enableAutoSizing = true;
        state.fontSizeMin = 10f;
        state.fontSizeMax = (float)(14 * _scale);
        state.text = StatusWords();
        _updates.Add(() =>
        {
            if (dot != null) dot.color = TryColor(_form.StateColor, out var now) ? now : Muted;
            UiKit.SetText(state, StatusWords());
        });
        if (noteW <= 0) return;
        var note = UiKit.Text("FormNote", parent, (float)(13 * _scale), Muted, TextAlignmentOptions.MidlineRight);
        UiKit.Place(note.gameObject, w - noteW - 2, y, noteW, h);
        note.text = _form.Note;
        _updates.Add(() => UiKit.SetText(note, _form.Note));
    }

    /// <summary>The words of a compact form's first line: the state (or the title when there are no tabs to say it), then the grey detail.</summary>
    string StatusWords()
    {
        var words = new StringBuilder();
        if (_form.State.Length > 0) words.Append(_form.State);
        else if (_form.Tabs.Count < 2) words.Append(_form.Title);
        if (_form.Detail.Length > 0) words.Append(words.Length > 0 ? "  " : "").Append("<color=#9ea9bb>").Append(_form.Detail).Append("</color>");
        return words.ToString();
    }

    /// <summary>The bar of a compact form: what is sold at the left inside it, the count-down at the right ("남은 시간 42:13 · 추정").</summary>
    void Meter(Transform parent, double y, double w, double h)
    {
        var back = UiKit.Box("FormBar", parent, Cell);
        UiKit.Place(back.gameObject, 0, y, w, h);
        Fill(back.transform, w, h);
        var font = (float)(13 * _scale);
        var timed = _form.TimerEndsAtMs > 0;
        var timerW = timed ? Math.Min(w * 0.55, (_form.TimerLabel.Length + 9 + (_form.TimerNote.Length > 0 ? _form.TimerNote.Length + 3 : 0)) * font * 0.62 + 12) : 0;
        if (_form.ProgressText.Length > 0)
        {
            var text = UiKit.Text("Text", back.transform, font, Color.white, TimerAlign(timed));
            UiKit.Place(text.gameObject, 8, 0, Math.Max(10, w - timerW - 12), h);
            text.enableAutoSizing = true;
            text.fontSizeMin = 9f;
            text.fontSizeMax = font;
            text.text = _form.ProgressText;
            _updates.Add(() => UiKit.SetText(text, _form.ProgressText));
        }

        if (!timed) return;
        _timer = UiKit.Text("Timer", back.transform, font, Color.white, TextAlignmentOptions.MidlineRight);
        UiKit.Place(_timer.gameObject, w - timerW - 6, 0, timerW, h);
        _timer.enableAutoSizing = true;
        _timer.fontSizeMin = 9f;
        _timer.fontSizeMax = font;
        _timerLead = _form.TimerLabel.Length > 0 ? "<color=#c5cedb>" + _form.TimerLabel + "</color> " : "";
        _timerTail = _form.TimerNote.Length > 0 ? " <color=#9ea9bb>· " + _form.TimerNote + "</color>" : "";
        _timerSecond = long.MinValue;
        Tick();
        _updates.Add(TimerAgain);
    }

    /// <summary>The end of the count-down may have moved: the time is written again now, not at the next second.</summary>
    void TimerAgain()
    {
        _timerSecond = long.MinValue;
        Tick();
    }

    static TextAlignmentOptions TimerAlign(bool timed) => timed ? TextAlignmentOptions.MidlineLeft : TextAlignmentOptions.Center;

    /// <summary>
    /// The keypad of the open number box, right under it across the width: a line with its name, the typed number and "취소", then the keys 1-9, delete, 0 and OK in four rows. It takes
    /// <see cref="PadH"/> of the scrolling part (what follows moves down).
    /// </summary>
    void Keypad(Transform parent, double y, double w)
    {
        _padTop = y;
        _padBottom = y + PadH;
        var pad = UiKit.Box("FormPad", parent, PadBack, raycast: true); // a press on its own room does not close it
        UiKit.Place(pad.gameObject, 0, y, w, PadH);
        var iw = w - PadInset * 2;
        var titleW = Math.Min(iw * 0.34, 16 + (_openLabel.Length + 3) * 13);
        var title = UiKit.Text("PadTitle", pad.transform, 13, new Color(1f, 0.85f, 0.54f, 1f), TextAlignmentOptions.MidlineLeft);
        UiKit.Place(title.gameObject, PadInset, PadInset, titleW, PadLine);
        title.text = _openLabel + " 입력";
        title.enableAutoSizing = true;
        title.fontSizeMin = 10f;
        title.fontSizeMax = 13f;
        const double cancelW = 52;
        var cancel = UiKit.Button("PadCancel", pad.transform, "취소", Key, Close);
        cancel.fontSize = 13;
        UiKit.Place(cancel.transform.parent.gameObject, w - PadInset - cancelW, PadInset, cancelW, PadLine);

        var display = UiKit.Box("PadDisplay", pad.transform, new Color(0.04f, 0.05f, 0.07f, 1f));
        var dx = PadInset + titleW + 4;
        UiKit.Place(display.gameObject, dx, PadInset, Math.Max(20, w - PadInset - cancelW - 4 - dx), PadLine);
        var typed = UiKit.Text("Typed", display.transform, 16, _digits.Length == 0 ? new Color(0.5f, 0.55f, 0.62f, 1f) : Color.white, TextAlignmentOptions.MidlineRight);
        UiKit.Stretch(typed.gameObject, 8, 0, 8, 0);
        typed.enableAutoSizing = true;
        typed.fontSizeMin = 10f;
        typed.fontSizeMax = 16f;
        typed.text = _digits.Length == 0 ? (_openValue.Length > 0 ? _openValue : "숫자를 누르세요") : Grouped(_digits);

        var top = PadInset + PadLine + 4;
        var keyH = (PadH - top - PadInset - PadKeyGap * 3) / 4;
        var keyW = (iw - PadKeyGap * 2) / 3;
        string[] keys = { "1", "2", "3", "4", "5", "6", "7", "8", "9", "←", "0", "확인" };
        for (var i = 0; i < keys.Length; i++)
        {
            var key = keys[i];
            var label = UiKit.Button("PadKey_" + key, pad.transform, key, key == "확인" ? Confirm : Key, () => Press(key));
            label.fontSize = (float)Math.Clamp(keyH * 0.5, 13, 16);
            UiKit.Place(label.transform.parent.gameObject, PadInset + i % 3 * (keyW + PadKeyGap), top + i / 3 * (keyH + PadKeyGap), keyW, keyH);
        }
    }

    void Press(string key)
    {
        if (key == "←") _digits = _digits.Length > 0 ? _digits.Substring(0, _digits.Length - 1) : "";
        else if (key == "확인")
        {
            if (_digits.Length == 0) return;
            Send(_open, _digits);
            Close();
            return;
        }
        else if (_digits.Length < 10) _digits = (_digits == "0" ? "" : _digits) + key;
        Rebuild();
    }

    void Close()
    {
        _open = "";
        _digits = "";
        Rebuild();
    }

    void Rebuild()
    {
        if (_form == null) return;
        var rt = UiKit.Rt(_node);
        var w = rt.sizeDelta.x;
        var h = rt.sizeDelta.y;
        _signature = Signature(w, h);
        Build(w, h);
    }

    void Send(string name, string value) =>
        _root.Send(new CommandDto { Window = _window, Action = CommandAction.Press, Key = "form:" + _formId + ":" + name, Value = value });

    /// <summary>"1234567" as "1,234,567".</summary>
    static string Grouped(string digits) => long.TryParse(digits, out var number) ? number.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) : digits;

    /// <summary>"#RRGGBB" as a colour.</summary>
    static bool TryColor(string value, out Color color)
    {
        color = default;
        if (string.IsNullOrEmpty(value) || value.Length != 7 || value[0] != '#'
            || !int.TryParse(value.Substring(1), System.Globalization.NumberStyles.HexNumber, null, out var rgb)) return false;
        color = new Color(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);
        return true;
    }
}
