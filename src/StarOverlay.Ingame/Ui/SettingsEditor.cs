using System;
using System.Linq;
using System.Text;
using StarOverlay.Ingame.Protocol;
using TMPro;
using UnityEngine;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// The "편집" tab of a plugin's settings window: the list of edited rows (picture, name, field buttons, up / down / delete), the candidates with a "+" button
/// and a number keypad. Everything is done with the mouse (no text input, so game keys are not mixed in). Every press is one <c>edit</c> command;
/// the plugin changes its data and the next snapshot redraws the tab.
/// </summary>
internal sealed partial class SettingsView
{
    const double EditRowHeight = 34;
    string _digits = "";
    double _eScroll; // the lists of the editor are scrolled by pixels: the row at the edge is cut by the region instead of left out
    double _cScroll;
    string _pickKey = "";   // the row whose picture is being picked (empty: the list is shown)
    string _pickTab = "Modules";
    double _pickScroll;
    static readonly System.Collections.Generic.Dictionary<string, string[]> PictureFiles = new();

    bool _help; // the whole note of the editor is shown over its rows (the "도움말" button)
    string _expanded = ""; // the row and the field whose checklist is open under it ("row\nfield"; empty: none)

    /// <summary>The group of the checklist a field opens: "choices" the lines without a group, "choices:&lt;group&gt;" the lines of that group; null: the field opens no checklist.</summary>
    static string ChoiceGroup(string field) =>
        field == "choices" ? "" : field.StartsWith("choices:", StringComparison.Ordinal) ? field.Substring(8) : field.StartsWith("pick:", StringComparison.Ordinal) ? field.Substring(5) : null; // "pick:<group>": a list of which one line is chosen, like a combo box (it closes once a line is pressed)

    static string Expanded(EditRowDto row, EditFieldDto field) => row.Key + "\n" + field.Name;

    int _editorIndex;   // which editor of the plugin is shown (a plugin may have several: they are chosen by the buttons above the list)

    WidgetDto EditorOf(WindowDto dto)
    {
        var editors = dto?.Widgets.Where(w => w.Kind == WidgetKind.Editor).ToList();
        return editors == null || editors.Count == 0 ? null : editors[Math.Clamp(_editorIndex, 0, editors.Count - 1)];
    }

    void ChooseEditor(int index)
    {
        _editorIndex = index;
        _expanded = "";
        _eScroll = 0;
        _cScroll = 0;
        _digits = "";
        Dirty();
    }

    string EditorSignature(WindowDto dto)
    {
        var editor = EditorOf(dto);
        if (editor == null) return "";
        var sb = new StringBuilder();
        sb.Append(GameImages.Version).Append(_editorIndex).Append(editor.Id).Append(_expanded).Append(_pickKey).Append(_pickTab).Append(_help ? "?" : "").Append('|').Append(_digits).Append('|').Append(editor.Text).Append('|');
        foreach (var row in editor.EditRows)
        {
            sb.Append(row.Key).Append(':').Append(row.Name).Append(':').Append(row.Image).Append(':').Append(row.Switch).Append(row.Child ? "c" : "");
            foreach (var field in row.Fields) sb.Append(',').Append(field.Name).Append('=').Append(field.Label).Append('=').Append(field.Value).Append(field.Stepper ? "~" : "").Append(field.Span > 1 ? "x" + field.Span : "").Append(field.Image.Length > 0 ? "@" + field.Image : "");
            foreach (var choice in row.Choices) sb.Append('#').Append(choice.Group).Append('/').Append(choice.Key).Append(choice.On ? '+' : '-').Append(choice.Order).Append(choice.Name);
            sb.Append(';');
        }

        return sb.ToString();
    }

    string _candidatesSignature = "";
    bool _candidatesDrawn;
    (double X, double Y, double W, double H) _candidatesPlace;
    readonly System.Collections.Generic.List<GameObject> _candidateExtras = new(); // what the candidate list put into the body besides its region (the ▲ ▼ buttons, the "nothing" line)

    /// <summary>The candidates alone: when only these change the rest of the editor stays and just this list is drawn again.</summary>
    string CandidatesSignature(WindowDto dto)
    {
        var editor = EditorOf(dto);
        if (editor == null) return "";
        var sb = new StringBuilder();
        foreach (var candidate in editor.Candidates) sb.Append(candidate.Key).Append(candidate.Detail).Append(';');
        return sb.ToString();
    }

    void DrawCandidates(WidgetDto editor, double x, double y, double w, double h)
    {
        _candidatesPlace = (x, y, w, h);
        var before = _body.transform.childCount;
        Candidates(editor, x, y, w, h);
        _candidateExtras.Clear();
        for (var i = before; i < _body.transform.childCount; i++)
        {
            var child = _body.transform.GetChild(i).gameObject;
            if (!_regions.ContainsValue(child)) _candidateExtras.Add(child);
        }

        _candidatesDrawn = true;
    }

    void RedrawCandidates(WindowDto dto)
    {
        var editor = EditorOf(dto);
        if (editor == null) return;
        foreach (var extra in _candidateExtras)
            if (extra != null) UnityEngine.Object.Destroy(extra);
        var (x, y, w, h) = _candidatesPlace;
        DrawCandidates(editor, x, y, w, h);
    }

    void Edit(WidgetDto editor, string rowKey, string value) =>
        _root.Send(new CommandDto { Window = _plugin, Action = CommandAction.Edit, Key = editor.Id + ":" + rowKey, Value = value });

    void BuildEditor(WindowDto dto, double bw, double bh)
    {
        _candidatesDrawn = false; // set again when this build draws the candidate list
        _candidateExtras.Clear();
        var editor = EditorOf(dto);
        if (editor == null)
        {
            Text(_body.transform, "이 플러그인에는 편집할 항목이 없습니다.", 0, 0, bw, 24, 15, new Color(0.62f, 0.68f, 0.76f, 1f));
            return;
        }

        if (_pickKey.Length > 0)
        {
            BuildPicker(editor, bw, bh);
            return;
        }

        var listH = Math.Max(EditRowHeight * 2, bh * 0.5);
        var noteLines = string.IsNullOrEmpty(editor.Text) ? Array.Empty<string>() : editor.Text.Split('\n');
        var hasHelp = noteLines.Length > 1;
        var helpW = hasHelp ? 58.0 : 0.0; // the "도움말" button takes the far right end of the title line; the scroll buttons sit left of it
        if (!hasHelp) _help = false;
        var editors = dto.Widgets.Where(w => w.Kind == WidgetKind.Editor).ToList();
        if (editors.Count > 1)
        {
            // several editors: one button each, the shown one lit
            var bx = 0.0;
            for (var i = 0; i < editors.Count; i++)
            {
                var index = i;
                // every editor shows how many rows it has, not only the shown one (the count part is narrow: digits and brackets)
                var count = $" ({editors[i].EditRows.Count})";
                var width = 16 + editors[i].Title.Length * 13 + count.Length * 7;
                Btn(_body.transform, editors[i].Title + count, bx, 0, width, 22, editors[i] == editor ? ButtonOn : Button, () => ChooseEditor(index));
                bx += width + 4;
            }

            Hint(bx + 4);
        }
        else
        {
            var title = $"{editor.Title} ({editor.EditRows.Count})";
            Text(_body.transform, title, 0, 0, bw - helpW - 8, 22, 14, new Color(1f, 0.85f, 0.54f, 1f));
            Hint(12 + title.Length * 13);
        }

        // the editor's note beside the title (e.g. "위에 있을수록 먼저 적용됩니다"), up to the "도움말" button: its first line. A note of more lines has a "도움말" button that shows all of it over the rows
        void Hint(double x)
        {
            var end = bw - 4 - helpW;
            if (hasHelp) Btn(_body.transform, "도움말", bw - 52, 0, 52, 24, _help ? ButtonOn : Button, () => { _help = !_help; Dirty(); }); // the far right end of the title line
            if (noteLines.Length == 0 || end - x < 40) return;
            var note = Text(_body.transform, Esc(noteLines[0]), x, 0, end - x, 22, 12, new Color(0.62f, 0.68f, 0.76f, 1f));
            note.enableWordWrapping = false;
            note.overflowMode = TextOverflowModes.Ellipsis;
        }
        var top = 30.0; // the title line is 24 high: 6 of air before the rows
        var view = Math.Max(EditRowHeight, listH - top); // the height the rows are shown in; the one at its edge is cut
        // the lines of the list: every row, and under the open row its checklist (the list scrolls over all of them)
        var lines = new System.Collections.Generic.List<(EditRowDto Row, EditChoiceDto Choice, int Index)>();
        for (var r = 0; r < editor.EditRows.Count; r++)
        {
            var row = editor.EditRows[r];
            lines.Add((row, null, r));
            var open = row.Fields.FirstOrDefault(f => ChoiceGroup(f.Name) != null && Expanded(row, f) == _expanded);
            if (open != null)
            {
                var group = ChoiceGroup(open.Name);
                foreach (var choice in row.Choices)
                    if ((choice.Group ?? "") == group) lines.Add((row, choice, r));
            }
        }

        var content = lines.Count * EditRowHeight;
        var maxRows = Math.Max(0, content - view);
        _eScroll = Math.Clamp(_eScroll, 0, maxRows);
        if (editor.EditRows.Count == 0)
            Text(_body.transform, "추적 중인 항목이 없습니다. 아래에서 추가하세요.", 0, top, bw, 24, 14, new Color(0.62f, 0.68f, 0.76f, 1f));

        // the rows sit in a scroll region: the wheel and a drag over them move the list
        var rowRegion = Region("edit-rows", 0, top, bw, view, EditRowHeight, pixels =>
        {
            var next = Math.Clamp(_eScroll + pixels, 0, maxRows);
            if (Math.Abs(next - _eScroll) < 0.5) return;
            _eScroll = next;
            if (!FastScroll("edit-rows", next)) Redraw();
        });
        var rowsWindow = OpenList("edit-rows", rowRegion.transform, 0, bw, _eScroll, view, content);
        var ew = maxRows > 0 ? bw - 8 : bw;
        var scale = NamedScale(editor, ew);
        MeasureSentences(new[] { editor }, ew);
        var anySwitch = editor.EditRows.Any(r => r.Switch != 0);
        // a row moves among the rows that are not under another one (a row under another moves with it)
        bool Movable(int from, int step)
        {
            for (var r = from + step; r >= 0 && r < editor.EditRows.Count; r += step)
                if (!editor.EditRows[r].Child) return true;
            return false;
        }

        for (var i = (int)Math.Floor(rowsWindow.From / EditRowHeight); i < lines.Count; i++)
        {
            var rowTop = i * EditRowHeight - rowsWindow.From;
            if (rowTop >= rowsWindow.To - rowsWindow.From) break;
            var line = lines[i];
            if (line.Choice == null) EditorRow(rowsWindow.Content.transform, editor, line.Row, rowTop, ew, Movable(line.Index, -1), Movable(line.Index, 1), scale, anySwitch);
            else ChoiceLine(rowsWindow.Content.transform, editor, line.Row, line.Choice, rowTop, ew);
        }

        rowsWindow.Sync = ScrollBar("edit-rows", rowRegion.transform, bw, 0, view, content, EditRowHeight, () => _eScroll);

        if (_help && hasHelp)
        {
            // the whole note over the rows; pressing it (or "도움말" again) closes it
            Btn(_body.transform, "", 0, top, bw, view, new Color(0.07f, 0.09f, 0.12f, 0.97f), () => { _help = false; Dirty(); });
            var help = Text(_body.transform, Esc(string.Join("\n", noteLines)), 12, top + 8, bw - 24, view - 16, 16, new Color(0.85f, 0.89f, 0.95f, 1f));
            help.enableWordWrapping = true;
            help.alignment = TextAlignmentOptions.TopLeft;
            help.raycastTarget = false;
            _barsUsed.Remove("edit-rows"); // the note lies over the rows and their bar
        }

        var lower = listH + 10; // air between the rows and the lower part
        var lowerH = bh - lower;
        if (lowerH < 80) return;
        var split = Math.Floor(bw * 0.58);
        Text(_body.transform, editor.CandidatesTitle.Length > 0 ? editor.CandidatesTitle : "최근 본 버프", 0, lower, split - 8, 22, 14, new Color(1f, 0.85f, 0.54f, 1f));
        DrawCandidates(editor, 0, lower + 24, split - 8, lowerH - 24);
        Keypad(editor, split, lower, bw - split, lowerH);
    }

    /// <summary>"#RRGGBB" as a colour (a "color" field of a row is drawn as a button of that colour).</summary>
    static bool TryColor(string value, out Color color)
    {
        color = default;
        if (string.IsNullOrEmpty(value) || value.Length != 7 || value[0] != '#'
            || !int.TryParse(value.Substring(1), System.Globalization.NumberStyles.HexNumber, null, out var rgb)) return false;
        color = new Color(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);
        return true;
    }

    const int ShortValue = 6; // the longest value shown on a field button (a longer picture name ends with "…")

    // the widths of a row with a name before they are scaled to the row (see NamedScale): the name, the delete button, the switch, an arrow
    // NameBase: a long original name such as "오의! 열공 충격파 액티브 효과 (2110154)" at the row-name size 14: 12 Korean letters * 14 + 4 spaces * 4 + "!" and two brackets ~ 15 + 7 digits * 8 = ~255
    const double NameBase = 260, DeleteBase = 38, SwitchBase = 44, ArrowBase = 26; // the switch says "켜짐" / "꺼짐": 2 Korean letters * 14 = 28 + padding 16

    /// <summary>The width of a field in a row with a name, by its kind (a longer caption is drawn smaller, the button does not grow), before it is scaled to the row.</summary>
    // button text is size 14 (UiKit.Button): a Korean letter ~14 wide, a digit ~8, plus ~12 of padding
    static double SlotOf(EditFieldDto field) =>
        field.Name.StartsWith("empty:", StringComparison.Ordinal) ? SlotOf(new EditFieldDto { Name = field.Name.Substring(6) + ":", Value = "" }) // "empty:<kind>": the place of a field of that kind, left empty
        : field.Stepper ? 56 + ((string.IsNullOrEmpty(field.Label) ? 0 : field.Label.Length + 1) + field.Value.Length) * 12
        : field.Name == "color" ? 48
        : field.Toggle ? 58 // "시간 표시" / "중첩 표시": 3 Korean letters * 14 + a space (4) = 46 + padding 12
        : field.Name == "image" ? 84 // "이미지 편집": 5 letters * 14 + a space (4) = 74 + padding 10
        : field.Name == "gauge" ? 56 // "줄어듦" / "차오름" (42) / "링 없음" (46) + padding
        : ChoiceGroup(field.Name) != null ? 84 // "바깥링 추가" = 74 + padding 10; an id of up to 8 digits (2110154x) is 8 * 8 = 64
        : 88;

    /// <summary>The width of a field over <see cref="EditFieldDto.Span"/> places: the places and the gaps between them.</summary>
    static double SlotWidth(EditFieldDto field)
    {
        var span = Math.Max(1, field.Span);
        return SlotOf(field) * span + 2 * (span - 1);
    }

    /// <summary>
    /// How much the rows with a name are scaled: the widest of them (its name, its fields, the switch when any row has one, the arrows and the delete button) fills the row exactly, and every row
    /// uses the same scale, so the name and every button grow and shrink together with the window and the buttons of the rows stay in line.
    /// </summary>
    static double NamedScale(WidgetDto editor, double rowWidth)
    {
        var anySwitch = editor.EditRows.Any(r => r.Switch != 0);
        var widest = editor.EditRows.Where(r => !string.IsNullOrEmpty(r.Name))
            .Select(r => NameBase + r.Fields.Sum(f => SlotWidth(f) + 2) + (anySwitch ? SwitchBase + 2 : 0) + 2 * (ArrowBase + 2) + DeleteBase)
            .DefaultIfEmpty(0).Max();
        return widest > 0 ? Math.Max(0.3, (rowWidth - 8 - EditRowHeight) / widest) : 1;
    }

    // for each set of places of the rows without a name (field names in order): the widest natural width of every place among the rows of the editor
    System.Collections.Generic.Dictionary<string, double[]> _sentenceWidths = new();

    const double IconSize = 20, IconRoom = 24; // the picture in a button (a square, 2 of air above and below in the 24 high button) and the room it takes from the caption

    /// <summary>The picture of a field right before its caption, inside the button: vertically centred, the caption starts after it.</summary>
    void Mark(TextMeshProUGUI label, string image)
    {
        if (string.IsNullOrEmpty(image)) return;
        Picture(label.transform.parent, image, 4, (EditRowHeight - 10 - IconSize) / 2, IconSize);
        label.rectTransform.offsetMin = new Vector2((float)IconRoom, label.rectTransform.offsetMin.y);
    }

    static string SentenceKey(EditRowDto row) => string.Join("|", row.Fields.Select(f => f.Name));

    /// <summary>The natural width of a field in a row without a name (the same measures as the pieces drawn in EditorRow).</summary>
    static double NaturalOf(EditFieldDto field)
    {
        var label = string.IsNullOrEmpty(field.Label) ? "" : field.Label + " ";
        if (field.Name.StartsWith("empty:", StringComparison.Ordinal)) return 0;
        if (field.Name == "image") return 12 + (string.IsNullOrEmpty(field.Label) ? (field.Value.Length > ShortValue ? ShortValue : field.Value.Length) : field.Label.Length) * 13;
        if (field.Name.StartsWith("text", StringComparison.Ordinal)) return 6 + (label + field.Value).Sum(c => c > 0x7F ? 12.0 : 7.0); // 3 of air at each side, the rest of the gap is the 2 between places
        if (ChoiceGroup(field.Name) == null && field.Stepper) return 22 + 2 + 8 + (label + field.Value).Length * 12 + 2 + 22;
        if (field.Name == "color" && TryColor(field.Value, out _)) return 48;
        if (field.Toggle && !field.Name.StartsWith("chip", StringComparison.Ordinal) && ChoiceGroup(field.Name) == null) return 12 + field.Label.Length * 13;
        return (string.IsNullOrEmpty(field.Image) ? 0 : IconRoom) + 12 + (label + field.Value).Length * 13; // a button, a chip: with the room of its picture
    }

    // the one width of every name place (a chip, a skill or buff button) of the rows without a name (0: no such place)
    double _nameWidth;

    static bool IsNamePlace(EditFieldDto field) => field.Name.StartsWith("chip", StringComparison.Ordinal) || ChoiceGroup(field.Name) != null;

    /// <summary>
    /// Measures the rows without a name of the editor shown. A place is as wide as the widest of the rows with the same places (columns line up). Every name place of every such row
    /// gets one width: the room the tightest row has left once its other places (letters, stepper), the buttons at the right end and the gaps are given theirs, shared equally by the names of that row, so the names fill the row
    /// </summary>
    void MeasureSentences(System.Collections.Generic.IReadOnlyList<WidgetDto> editors, double rowWidth)
    {
        _sentenceWidths = new();
        var rows = editors.SelectMany(e => e.EditRows).Where(r => string.IsNullOrEmpty(r.Name)).ToList();
        foreach (var row in rows)
        {
            var key = SentenceKey(row);
            var own = row.Fields.Select(NaturalOf).ToArray();
            _sentenceWidths[key] = _sentenceWidths.TryGetValue(key, out var seen) ? seen.Zip(own, Math.Max).ToArray() : own;
        }

        _nameWidth = 0;
        var widest = 0.0;
        var room = double.MaxValue;
        foreach (var row in rows)
        {
            var names = row.Fields.Count(IsNamePlace);
            if (names == 0) continue;
            var common = _sentenceWidths[SentenceKey(row)];
            for (var p = 0; p < row.Fields.Count; p++)
                if (IsNamePlace(row.Fields[p])) widest = Math.Max(widest, NaturalOf(row.Fields[p]));
            var others = 0.0;
            for (var p = 0; p < row.Fields.Count; p++)
                if (!IsNamePlace(row.Fields[p])) others += common[p];
            var lead = string.IsNullOrEmpty(row.Image) ? 4.0 : EditRowHeight;
            var buttons = DeleteBase + 2 + 2 * (ArrowBase + 2) + (row.Switch != 0 ? SwitchBase + 2 : 0);
            var left = rowWidth - 4 - buttons - lead - 2 * (row.Fields.Count - 1) - others;
            room = Math.Min(room, left / names);
        }

        if (widest > 0 && room < double.MaxValue) _nameWidth = Math.Max(60, room); // the room left shared equally: the names fill the row (no cap: the user wants no empty space; the row is as wide as the window)
    }

    void EditorRow(Transform parent, WidgetDto editor, EditRowDto row, double y, double bw, bool canUp, bool canDown, double scale, bool anySwitch)
    {
        var back = UiKit.Box("Edit_" + row.Key, parent, Row);
        UiKit.Place(back.gameObject, 0, y, bw, EditRowHeight - 2);
        var sentence = string.IsNullOrEmpty(row.Name);
        var s = sentence ? 1 : scale; // a row with a name: every width scaled with the window
        var indent = row.Child ? Math.Round(22 * s) : 0; // a row that belongs to the row above (a buff used by its combination) sits under it, moved in
        // a row that says a sentence without a picture of its own starts at the left edge (the picture of what it is about is in the field); every other row keeps the place of its picture
        var lead = sentence && string.IsNullOrEmpty(row.Image) ? 4.0 : EditRowHeight;
        if (lead > 4) Picture(back.transform, row.Image, 4 + indent, 3, EditRowHeight - 8);
        var right = bw - 4;
        double Put(string caption, double width, Color color, Action click)
        {
            width *= s;
            right -= width;
            if (click != null)
            {
                var text = Btn(back.transform, caption, right, 4, width, EditRowHeight - 10, color, click);
                text.enableWordWrapping = false; // a narrow button draws its word smaller instead of breaking it over two lines
                text.fontSizeMax = text.fontSize;
                text.fontSizeMin = 9f;
                text.enableAutoSizing = true;
            }
            right -= 2;
            return right;
        }

        Put("삭제", DeleteBase, ButtonWarn, () => Edit(editor, row.Key, "delete"));
        if (row.Switch == 0 && anySwitch && !sentence) Put("", SwitchBase, Button, null); // its place stays empty: the buttons of the rows stay in line
        if (row.Switch != 0)
        {
            // the on/off switch is the same button as the toggles of the settings tab: the word "켜짐" in the green of an "on" button, or "꺼짐" in the plain button colour.
            // An off row is kept but not used: the whole row is drawn dimmed, the switch itself stays clear
            var on = row.Switch == 1;
            var switchW = SwitchBase * s;
            right -= switchW;
            var label = Btn(back.transform, on ? "켜짐" : "꺼짐", right, 4, switchW, EditRowHeight - 10, on ? ButtonOn : Button, () => Edit(editor, row.Key, "toggle"));
            label.enableWordWrapping = false;
            label.fontSizeMax = label.fontSize;
            label.fontSizeMin = 9f;
            label.enableAutoSizing = true;
            var track = label.transform.parent;
            right -= 2;
            if (!on)
            {
                back.gameObject.AddComponent<CanvasGroup>().alpha = 0.45f;
                track.gameObject.AddComponent<CanvasGroup>().ignoreParentGroups = true;
            }
        }

        // a row that belongs to the row above moves with it: no arrows of its own (their place stays empty)
        Put("▼", ArrowBase, canDown ? Button : new Color(0.16f, 0.19f, 0.25f, 1f), row.Child ? null : () => { if (canDown) Edit(editor, row.Key, "down"); });
        Put("▲", ArrowBase, canUp ? Button : new Color(0.16f, 0.19f, 0.25f, 1f), row.Child ? null : () => { if (canUp) Edit(editor, row.Key, "up"); });

        // each field is one piece: its natural width, the part of it that never stretches (the arrows of a stepper) and how it is drawn at a left edge with a width.
        // A row without a name reads as a sentence: its pieces fill the row from the picture to the buttons, and a caption that does not fit is drawn smaller instead of cut
        var pieces = new System.Collections.Generic.List<(double Width, double Fixed, Action<double, double> Draw)>();
        TextMeshProUGUI Fit(TextMeshProUGUI text)
        {
            text.enableWordWrapping = false;
            text.fontSizeMax = text.fontSize;
            text.fontSizeMin = 9f;
            text.enableAutoSizing = true;
            return text;
        }

        foreach (var field in row.Fields)
        {
            var name = field.Name;
            var label = string.IsNullOrEmpty(field.Label) ? "" : field.Label + " "; // no label: the value alone ("공중 반격을 눌렀을 때")
            if (field.Name.StartsWith("empty:", StringComparison.Ordinal))
            {
                pieces.Add((0, 0, (x, w) => { })); // a place kept empty (e.g. the outer ring before there is a combination)
            }
            else if (field.Name == "image")
            {
                // with a label the button says only that ("아이콘 편집"): the value is the picture chosen now, for the picker; without one the (short) picture name is shown
                var shown = field.Value.Length > ShortValue ? field.Value.Substring(0, ShortValue - 1) + "…" : field.Value; // a long picture name would make the button wide
                var caption = string.IsNullOrEmpty(field.Label) ? shown : field.Label;
                pieces.Add((12 + caption.Length * 13, 0, (x, w) => Fit(Btn(back.transform, caption, x, 4, w, EditRowHeight - 10, Button, () => OpenPicker(row.Key)))));
            }
            else if (field.Name.StartsWith("text", StringComparison.Ordinal))
            {
                // words of a sentence: plain letters (no box), a little smaller than a button's (12 against 14), as wide as the letters only (they never stretch)
                var caption = label + field.Value;
                var natural = NaturalOf(field);
                pieces.Add((natural, natural, (x, w) =>
                {
                    var words = Text(back.transform, Esc(caption), x, 0, w, EditRowHeight - 2, 12, new Color(0.72f, 0.78f, 0.86f, 1f));
                    words.enableWordWrapping = false;
                    words.overflowMode = TextOverflowModes.Overflow;
                    words.alignment = TextAlignmentOptions.Center;
                }));
            }
            else if (field.Name.StartsWith("chip", StringComparison.Ordinal))
            {
                // the name in a sentence (the skill or buff the rule is about): nothing to press, but marked by a dark box; it shares the room left like a button
                // the name is drawn in the gold of the headings (a button is the white-on-blue of what can be pressed), so it reads as the subject of the sentence
                var caption = label + field.Value;
                pieces.Add((NaturalOf(field), 0, (x, w) =>
                {
                    var chip = Fit(Btn(back.transform, Esc(caption), x, 4, w, EditRowHeight - 10, new Color(0.1f, 0.13f, 0.18f, 1f), () => { }));
                    chip.color = new Color(1f, 0.85f, 0.54f, 1f);
                    Mark(chip, field.Image);
                }));
            }
            else if (ChoiceGroup(field.Name) != null)
            {
                var key = Expanded(row, field);
                var open = key == _expanded;
                var caption = label + field.Value; // the checklist of the field opens and closes under the row, the button lit while it is open (no command: the window keeps which one is open; one at a time)
                pieces.Add((NaturalOf(field), 0, (x, w) => Mark(Fit(Btn(back.transform, caption, x, 4, w, EditRowHeight - 10, open ? ButtonOn : Button, () => { _expanded = open ? "" : key; Dirty(); })), field.Image)));
            }
            else if (field.Stepper)
            {
                // "▼ 3중첩 이상이면 ▲": the arrows step the number, the value between them is only shown
                var caption = label + field.Value;
                pieces.Add((22 + 2 + 8 + caption.Length * 12 + 2 + 22, 48, (x, w) =>
                {
                    var middle = w - 48;
                    Btn(back.transform, "▼", x, 4, 22, EditRowHeight - 10, Button, () => Edit(editor, row.Key, "field:" + name + ":down"));
                    var shown = Fit(Btn(back.transform, caption, x + 24, 4, middle, EditRowHeight - 10, new Color(0.12f, 0.15f, 0.2f, 1f), () => { }));
                    shown.fontSize = 12; // the number between the arrows is a little smaller than the buttons
                    shown.fontSizeMax = 12;
                    Btn(back.transform, "▲", x + 26 + middle, 4, 22, EditRowHeight - 10, Button, () => Edit(editor, row.Key, "field:" + name + ":up"));
                }));
            }
            else if (field.Name == "color" && TryColor(field.Value, out var swatch))
            {
                // a colour: the button is drawn in it, with no words (pressing it goes on to the next colour)
                pieces.Add((48, 48, (x, w) => Btn(back.transform, "", x, 4, w, EditRowHeight - 10, swatch, () => Edit(editor, row.Key, "field:" + name))));
            }
            else if (field.Toggle)
            {
                var caption = field.Label; // on or off is told by the colour of the button alone
                pieces.Add((12 + caption.Length * 13, 0, (x, w) => Fit(Btn(back.transform, caption, x, 4, w, EditRowHeight - 10, field.Value == "on" ? ButtonOn : Button, () => Edit(editor, row.Key, "field:" + name)))));
            }
            else
            {
                var caption = label + field.Value;
                pieces.Add((NaturalOf(field), 0, (x, w) => Mark(Fit(Btn(back.transform, caption, x, 4, w, EditRowHeight - 10, Button, () => Edit(editor, row.Key, "field:" + name))), field.Image)));
            }
        }

        if (sentence)
        {
            // the room between the picture and the buttons is shared by the pieces in the ratio of their natural widths (bigger or smaller); the fixed parts keep their size.
            // The natural width of a place is the widest of the rows with the same places (the same field names in the same order), so the places of those rows stand in the same columns
            if (_sentenceWidths.TryGetValue(SentenceKey(row), out var common) && common.Length == pieces.Count)
                for (var p = 0; p < pieces.Count; p++)
                {
                    var piece = pieces[p];
                    var same = piece.Fixed == piece.Width && piece.Width > 0; // letters and a swatch keep their size: the widest one
                    pieces[p] = (Math.Max(piece.Width, common[p]), same ? Math.Max(piece.Width, common[p]) : piece.Fixed, piece.Draw);
                }

            // every name place has the one width of the window (the room left shared equally)
            var hasName = false;
            for (var p = 0; p < pieces.Count && _nameWidth > 0; p++)
                if (IsNamePlace(row.Fields[p]))
                {
                    pieces[p] = (_nameWidth, _nameWidth, pieces[p].Draw);
                    hasName = true;
                }

            var room = right - lead - 2 * Math.Max(0, pieces.Count - 1);
            var fixedSum = pieces.Sum(piece => piece.Fixed);
            var stretch = pieces.Sum(piece => piece.Width - piece.Fixed);
            var share = stretch > 0 ? Math.Max(0.1, (room - fixedSum) / stretch) : 1;
            if (hasName) share = Math.Min(1, share); // the stepper and the letters keep their natural size: the names take what is left
            var left = lead;
            foreach (var (width, fixedPart, draw) in pieces)
            {
                var w = fixedPart + (width - fixedPart) * share;
                draw(left, w);
                left += w + 2;
            }

            return;
        }

        for (var p = pieces.Count - 1; p >= 0; p--)
        {
            var span = Math.Max(1, row.Fields[p].Span);
            var w = SlotOf(row.Fields[p]) * span * s + 2 * (span - 1); // a field over several places also covers the gaps between them (the 2 between places is not scaled)
            right -= w;
            pieces[p].Draw(right, w);
            right -= 2;
        }

        var nameLeft = EditRowHeight + indent;
        var title = Text(back.transform, Esc(row.Name), nameLeft, 0, Math.Max(20, right - nameLeft), EditRowHeight - 2, 14, Color.white);
        title.enableWordWrapping = false;
        title.overflowMode = TextOverflowModes.Ellipsis;
    }

    /// <summary>
    /// One line of the checklist under a row: a box (lit while checked), the picture and the name; pressing the line checks or unchecks it. A checked line with a place in the order of its group
    /// shows the number before the name ("1.") and ▲ / ▼ at its right end to move it.
    /// </summary>
    void ChoiceLine(Transform parent, WidgetDto editor, EditRowDto row, EditChoiceDto choice, double y, double bw)
    {
        const double indent = 26;
        var value = (string.IsNullOrEmpty(choice.Group) ? "" : choice.Group + ":") + choice.Key;
        var w = bw - indent;
        // the whole line is pressed (pressing a checked line again unchecks it); the box at its left is lit while it is checked (no mark).
        // In a list that picks one ("pick:" field) the list closes with the press
        var pick = _expanded.StartsWith(row.Key + "\npick:", StringComparison.Ordinal);
        var back = Btn(parent, "", indent, y, w, EditRowHeight - 2, choice.On ? new Color(0.2f, 0.5f, 0.38f, 0.22f) : new Color(1f, 1f, 1f, 0.04f), () =>
        {
            Edit(editor, row.Key, "choice:" + value);
            if (!pick) return;
            _expanded = "";
            Dirty();
        }).transform.parent;
        var box = UiKit.Box("Check", back, choice.On ? ButtonOn : Button);
        UiKit.Place(box.gameObject, 4, 4, EditRowHeight - 10, EditRowHeight - 10);
        Picture(back, choice.Image, EditRowHeight, 3, EditRowHeight - 8);
        var right = w - 4;
        if (choice.Order > 0)
        {
            Btn(back, "▼", right - 26, 4, 26, EditRowHeight - 10, Button, () => Edit(editor, row.Key, "choice-down:" + value));
            Btn(back, "▲", right - 54, 4, 26, EditRowHeight - 10, Button, () => Edit(editor, row.Key, "choice-up:" + value));
            right -= 58;
        }

        var name = choice.Order > 0 ? $"<color=#ffd98a><b>{choice.Order}.</b></color> " + Esc(choice.Name) : Esc(choice.Name);
        var text = Text(back, name, EditRowHeight * 2, 0, Math.Max(20, right - EditRowHeight * 2), EditRowHeight - 2, 13, choice.On ? Color.white : new Color(0.78f, 0.82f, 0.88f, 1f));
        text.raycastTarget = false; // a press on the name is a press on the line
    }

    void OpenPicker(string rowKey)
    {
        _pickKey = rowKey;
        _pickScroll = 0;
        PictureFiles.Remove(PictureDirectory("custom")); // the own pictures may have changed
        Dirty();
    }

    string PictureDirectory(string tab) =>
        System.IO.Path.Combine(_root.AssetsRoot, _plugin, "assets", tab == "custom" ? "custom" : System.IO.Path.Combine("library", tab));

    string[] PicturesOf(string tab)
    {
        var dir = PictureDirectory(tab);
        if (PictureFiles.TryGetValue(dir, out var cached)) return cached;
        string[] files;
        try
        {
            // the bundled pictures, and the pictures the game has (their names are in _game.txt next to them)
            var bundled = System.IO.Directory.Exists(dir)
                ? System.IO.Directory.GetFiles(dir, "*.png").Select(System.IO.Path.GetFileName)
                : Enumerable.Empty<string>();
            var list = System.IO.Path.Combine(dir, "_game.txt");
            var fromGame = System.IO.File.Exists(list)
                ? System.IO.File.ReadAllLines(list).Select(line => line.Trim()).Where(line => line.Length > 0).Select(line => line + ".png")
                : Enumerable.Empty<string>();
            files = bundled.Concat(fromGame).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception)
        {
            files = Array.Empty<string>();
        }

        PictureFiles[dir] = files;
        return files;
    }

    /// <summary>The picture picker: no picture (an empty picture), or one of the bundled buff / skill pictures, or one of the user's own.</summary>
    void BuildPicker(WidgetDto editor, double bw, double bh)
    {
        var row = editor.EditRows.FirstOrDefault(r => r.Key == _pickKey);
        Text(_body.transform, "이미지 선택" + (row == null ? "" : " - " + Esc(row.Name)), 0, 0, bw - 390, 26, 14, new Color(1f, 0.85f, 0.54f, 1f));
        var x = bw - 4;
        void Tab(string caption, string tab, double width)
        {
            x -= width;
            Btn(_body.transform, caption, x, 0, width, 26, _pickTab == tab ? ButtonOn : Button, () => { _pickTab = tab; _pickScroll = 0; Dirty(); });
            x -= 3;
        }

        x -= 0;
        Btn(_body.transform, "닫기", x - 46, 0, 46, 26, ButtonWarn, () => { _pickKey = ""; Dirty(); });
        x -= 49;
        Tab("내 그림", "custom", 62);
        Tab("스킬", "Skills", 46);
        Tab("이매진", "Imagines", 56);
        Tab("모듈", "Modules", 46);
        Btn(_body.transform, "그림 없음", x - 130, 0, 130, 26, Button, () =>
        {
            Edit(editor, _pickKey, "set:image=none");
            _pickKey = "";
            Dirty();
        });

        const double cell = 54;
        var files = PicturesOf(_pickTab);
        var cols = Math.Max(1, (int)((bw - 12) / cell)); // leaves a strip at the right edge for the bar
        var gridH = bh - 32;
        var totalRows = (files.Length + cols - 1) / cols;
        var gridView = Math.Max(cell, gridH);
        var gridContent = totalRows * cell;
        var maxScroll = Math.Max(0, gridContent - gridView);
        _pickScroll = Math.Clamp(_pickScroll, 0, maxScroll);
        var region = Region("picker", 0, 32, bw, gridH, cell, pixels =>
        {
            var next = Math.Clamp(_pickScroll + pixels, 0, maxScroll);
            if (Math.Abs(next - _pickScroll) < 0.5) return;
            _pickScroll = next;
            if (!FastScroll("picker", next)) Redraw();
        });
        var pickWindow = OpenList("picker", region.transform, 0, bw, _pickScroll, gridView, gridContent);
        if (files.Length == 0)
        {
            Text(region.transform, _pickTab == "custom" ? "플러그인 폴더의 assets\\custom 폴더에 PNG를 넣으면 여기에 나옵니다." : "그림이 없습니다.", 6, 6, bw - 12, 24, 13, new Color(0.62f, 0.68f, 0.76f, 1f));
            return;
        }

        var current = row?.Fields.FirstOrDefault(f => f.Name == "image")?.Value ?? "";
        for (var i = (int)Math.Floor(pickWindow.From / cell) * cols; i < files.Length; i++)
        {
            var file = files[i];
            var cellTop = i / cols * cell - pickWindow.From;
            if (cellTop >= pickWindow.To - pickWindow.From) break;
            var path = System.IO.Path.Combine(PictureDirectory(_pickTab), file);
            var selected = System.IO.Path.GetFileNameWithoutExtension(file) == current || file == current;
            var label = UiKit.Button("Pic_" + i, pickWindow.Content.transform, "", selected ? ButtonOn : new Color(1f, 1f, 1f, 0.08f), () =>
            {
                Edit(editor, _pickKey, "set:image=" + (_pickTab == "custom" ? "file:" : "lib:" + _pickTab + "/") + file);
                _pickKey = "";
                Dirty();
            });
            var holder = label.transform.parent.gameObject;
            UiKit.Place(holder, i % cols * cell + 2, cellTop + 2, cell - 4, cell - 4);
            var picture = UiKit.Box("Thumb", holder.transform, Color.white);
            picture.sprite = UiKit.LibraryPicture(path);
            picture.preserveAspect = true;
            UiKit.Stretch(picture.gameObject, 3, 3, 3, 3);
        }

        var pickBar = ScrollBar("picker", region.transform, bw, 0, gridView, gridContent, cell, () => _pickScroll);
        string PickNote(double position) => $"{(int)Math.Floor(position / cell) + 1}-{Math.Min(totalRows, (int)Math.Ceiling((position + gridView) / cell))} / {totalRows}줄 (휠·드래그로 넘기기)";
        TextMeshProUGUI pickNote = null;
        if (maxScroll > 0)
            pickNote = Text(_body.transform, PickNote(_pickScroll), bw - 260, bh - 16, 256, 16, 11, new Color(0.62f, 0.68f, 0.76f, 1f), TextAlignmentOptions.MidlineRight);
        pickWindow.Sync = position =>
        {
            pickBar?.Invoke(position);
            if (pickNote != null) pickNote.text = PickNote(position);
        };
    }

    void Picture(Transform parent, string path, double x, double y, double size)
    {
        var image = UiKit.Box("Picture", parent, Color.white);
        image.sprite = UiKit.Picture(path);
        image.preserveAspect = true;
        if (image.sprite == null) image.color = new Color(1f, 1f, 1f, 0.15f);
        UiKit.Place(image.gameObject, x, y, size, size);
    }

    void Candidates(WidgetDto editor, double x, double y, double w, double h)
    {
        const double rowH = 30;
        var view = Math.Max(rowH, h);
        var content = editor.Candidates.Count * rowH;
        var maxCandidates = Math.Max(0, content - view);
        _cScroll = Math.Clamp(_cScroll, 0, maxCandidates);
        if (editor.Candidates.Count == 0)
            Text(_body.transform, editor.CandidatesEmpty.Length > 0 ? editor.CandidatesEmpty : "최근 1분 안에 걸린 내 버프가 없습니다.", x, y, w, 24, 13, new Color(0.62f, 0.68f, 0.76f, 1f));
        var region = Region("edit-candidates", x, y, w, view, rowH, pixels =>
        {
            var next = Math.Clamp(_cScroll + pixels, 0, maxCandidates);
            if (Math.Abs(next - _cScroll) < 0.5) return;
            _cScroll = next;
            if (!FastScroll("edit-candidates", next)) Redraw();
        });
        var candidatesWindow = OpenList("edit-candidates", region.transform, 0, w, _cScroll, view, content);
        var cw = maxCandidates > 0 ? w - 8 : w;
        for (var i = (int)Math.Floor(candidatesWindow.From / rowH); i < editor.Candidates.Count; i++)
        {
            var rowTop = i * rowH - candidatesWindow.From;
            if (rowTop >= candidatesWindow.To - candidatesWindow.From) break;
            var candidate = editor.Candidates[i];
            var row = UiKit.Box("Cand_" + candidate.Key, candidatesWindow.Content.transform, Row);
            UiKit.Place(row.gameObject, 0, rowTop, cw, rowH - 2);
            Picture(row.transform, candidate.Image, 3, 2, rowH - 6);
            Btn(row.transform, "+", cw - 30, 2, 28, rowH - 6, ButtonOn, () => Edit(editor, candidate.Key, "add"));
            Text(row.transform, Esc($"{candidate.Name} ({candidate.Key})"), rowH, 0, cw - rowH - 34, rowH - 2, 13, Color.white);
            if (candidate.Detail.Length > 0)
                Text(row.transform, Esc(candidate.Detail), cw * 0.5, 0, cw * 0.5 - 34, rowH - 2, 12, new Color(0.55f, 0.6f, 0.68f, 1f), TextAlignmentOptions.MidlineRight);
        }

        candidatesWindow.Sync = ScrollBar("edit-candidates", region.transform, w, 0, view, content, rowH, () => _cScroll);
    }

    void Keypad(WidgetDto editor, double x, double y, double w, double h)
    {
        Text(_body.transform, editor.KeypadTitle.Length > 0 ? editor.KeypadTitle : "UID 입력", x, y, w, 22, 14, new Color(1f, 0.85f, 0.54f, 1f));
        var display = UiKit.Box("Digits", _body.transform, new Color(0.04f, 0.05f, 0.07f, 1f));
        UiKit.Place(display.gameObject, x, y + 24, w, 30);
        Text(display.transform, _digits.Length == 0 ? "번호를 누르세요" : _digits, 8, 0, w - 16, 30, 17, _digits.Length == 0 ? new Color(0.5f, 0.55f, 0.62f, 1f) : Color.white);
        var cellW = (w - 6) / 3;
        var cellH = Math.Clamp((h - 62) / 5, 22, 34);
        var top = y + 60;
        string[] keys = { "1", "2", "3", "4", "5", "6", "7", "8", "9", "←", "0", "추가" };
        for (var i = 0; i < keys.Length; i++)
        {
            var key = keys[i];
            var color = key == "추가" ? ButtonOn : Button;
            Btn(_body.transform, key, x + i % 3 * (cellW + 3), top + i / 3 * (cellH + 3), cellW, cellH, color, () => Press(editor, key));
        }
    }

    void Press(WidgetDto editor, string key)
    {
        if (key == "←") _digits = _digits.Length > 0 ? _digits.Substring(0, _digits.Length - 1) : "";
        else if (key == "추가")
        {
            if (_digits.Length == 0) return;
            Edit(editor, _digits, "add");
            _digits = "";
        }
        else if (_digits.Length < 10) _digits += key;
        Dirty();
    }
}
