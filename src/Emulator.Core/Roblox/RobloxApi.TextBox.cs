using System.Text;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// A <c>TextBox</c> taking the focus and being typed in.
/// </summary>
/// <remarks>
/// Keys reach the emulated client only while one of its text boxes has the focus, and only
/// as that box's typing. The person at the window is reading an untrusted script; a key with
/// no box to go to is dropped rather than handed to the script.
/// <para>
/// Measured in a Studio playtest, with the Studio MCP's keyboard and mouse:
/// </para>
/// <list type="bullet">
/// <item>A press on a box focuses it at once, before the press's own <c>InputBegan</c>:
/// <c>ClearTextOnFocus</c> empties it, then <c>Focused</c>, then
/// <c>UserInputService.TextBoxFocused</c>. A press anywhere else releases it first, with
/// <c>FocusLost(false, thatPress)</c>, and the press is then not game-processed.</item>
/// <item>A key typed into a focused box is game-processed. A character moves
/// <c>CursorPosition</c> and then changes <c>Text</c>; Backspace edits before its own
/// <c>InputBegan</c>.</item>
/// <item>Return releases a single-line box with <c>FocusLost(true, input)</c> before its
/// <c>InputBegan</c>, whose <c>InputEnded</c> then is not processed. In a <c>MultiLine</c>
/// box it inserts a newline. Escape releases with <c>FocusLost(false, input)</c> and keeps
/// the text. Tab does nothing.</item>
/// <item><c>CursorPosition</c> is a byte offset from 1. It reads 1 on a box never focused and
/// -1 on one that lost the focus. <c>CaptureFocus</c> puts it at the end, honours
/// <c>ClearTextOnFocus</c>, and <c>IsFocused</c> is true at once.</item>
/// <item>A press puts the caret at the letter boundary nearest the click, and
/// <c>SelectionStart</c> on it; a release with the mouse not moved sets it back to -1, and a
/// drag moves <c>CursorPosition</c> with <c>SelectionStart</c> left where the press was.</item>
/// <item>Shift with Left, Right, Home or End moves <c>CursorPosition</c> first and then puts
/// <c>SelectionStart</c> where the caret was. Left or Right without Shift collapses a
/// selection to its start or its end. Home and End go to the ends of the caret's line.</item>
/// <item>Up and Down go to the boundary on the next line nearest the caret's x, with no
/// remembered column, and do nothing on the first or last line.</item>
/// </list>
/// </remarks>
public sealed partial class RobloxApi
{
    private RobloxInstance? _focusedBox;

    /// <summary>The box a held left button is selecting in, from its press.</summary>
    private RobloxInstance? _selectingBox;

    /// <summary>Letters past which a box's caret stops are not worked out, as each is laid out.</summary>
    private const int MaxCaretStops = 2_000;

    /// <summary>
    /// Where a caret goes before each letter of a text and after the last, in screen pixels,
    /// laid out as the window draws it. Called on the VM thread, so it must not wait for
    /// another, and null in the tests unless one sets it. Without it a click puts the caret
    /// at the end, and Up, Down, Home and End count letters between newlines.
    /// </summary>
    public Func<GuiText, IReadOnlyList<GuiBox>>? TextCaretLocator { get; set; }

    private int _textBoxMethodsRef = -1;

    private static bool IsTextBoxMethod(RobloxInstance self, string key) =>
        key is "CaptureFocus" or "ReleaseFocus" or "IsFocused" && self.ClassName == "TextBox";

    /// <summary>Whether a box has the focus, so the window knows whether to send it keys.</summary>
    internal bool HasTextFocus => _focusedBox is { IsDestroyed: false };

    /// <summary>
    /// Built once, so that a hook on <c>box.CaptureFocus</c> is a hook on what every box calls
    /// (landmine 20).
    /// </summary>
    private void InstallTextBoxMethods(Lua L)
    {
        L.CreateTable(0, 3);

        L.SetHostFunction(-1, "CaptureFocus", lua =>
        {
            RobloxInstance box = _bridge.CheckInstance(lua, 1);
            Focus(lua, box, BoxText(box).Length + 1, input: null, inline: false);
            return 0;
        });

        L.SetHostFunction(-1, "ReleaseFocus", lua =>
        {
            RobloxInstance box = _bridge.CheckInstance(lua, 1);

            if (_focusedBox == box)
                Unfocus(lua, lua.ToBoolean(2), input: null, inline: false);

            return 0;
        });

        L.SetHostFunction(-1, "IsFocused", lua =>
        {
            lua.PushBoolean(_focusedBox == _bridge.CheckInstance(lua, 1));
            return 1;
        });

        _textBoxMethodsRef = L.Ref(-1);
        L.Pop();
    }

    /// <summary>The two caret properties, which serialise in no file and so have no database default.</summary>
    private bool PushTextBoxProperty(Lua L, RobloxInstance self, string key)
    {
        if (self.ClassName != "TextBox" || key is not ("CursorPosition" or "SelectionStart"))
            return false;

        L.PushNumber(self.Properties.TryGetValue(key, out object? stored) && stored is double number
            ? number
            : key == "CursorPosition" ? 1 : -1);

        return true;
    }

    // -------------------------------------------------------------- focus

    /// <param name="cursor">Where the caret goes, as a byte offset from 1.</param>
    /// <param name="inline">
    /// Whether to run the handlers now, as input does, or queue them as a call from a script must:
    /// running a script's handlers inside its own host call is landmine 1's territory.
    /// </param>
    private void Focus(Lua L, RobloxInstance box, int cursor, RobloxInstance? input, bool inline)
    {
        if (_focusedBox == box)
            return;

        if (_focusedBox is not null)
            Unfocus(L, enterPressed: false, input, inline);

        _focusedBox = box;

        if (ReadBoolean(box, "ClearTextOnFocus", true))
        {
            WriteText(L, box, "");
            cursor = 1;
        }

        WriteNumber(L, box, "CursorPosition", cursor);
        WriteNumber(L, box, "SelectionStart", -1);

        Raise(L, box, "Focused", inline);
        Raise(L, DataModel.FindFirstChildOfClass("UserInputService")!, "TextBoxFocused", inline, box);
    }

    private void Unfocus(Lua L, bool enterPressed, RobloxInstance? input, bool inline)
    {
        if (_focusedBox is not { } box)
            return;

        _focusedBox = null;

        if (box.IsDestroyed)
            return;

        WriteNumber(L, box, "CursorPosition", -1);
        WriteNumber(L, box, "SelectionStart", -1);

        Raise(L, box, "FocusLost", inline, enterPressed, input);
        Raise(L, DataModel.FindFirstChildOfClass("UserInputService")!, "TextBoxFocusReleased", inline, box);
    }

    private void Raise(Lua L, RobloxInstance instance, string name, bool inline, params object?[] arguments)
    {
        if (inline)
        {
            Fire(L, instance, name, arguments!);
            return;
        }

        if (instance.Signals.TryGetValue(name, out RobloxSignal? signal))
        {
            signal.Queue(arguments);
            _bridge.MarkDirty(signal);
        }
    }

    /// <summary>
    /// What a press does to the focus, before any of its handlers run. A press on a box
    /// focuses it with the caret where the press landed and starts a selection there; a press
    /// anywhere else releases it.
    /// </summary>
    private void PressFocus(Lua L, List<RobloxInstance> reached, RobloxInstance input, double x, double y)
    {
        RobloxInstance? box = reached.FirstOrDefault(target =>
            target.ClassName == "TextBox" && ReadBoolean(target, "Interactable", true));

        _selectingBox = null;

        if (box is null)
        {
            Unfocus(L, enterPressed: false, input, inline: true);
            return;
        }

        string text = BoxText(box);
        int index = CaretIndexAt(L, box, x, y) ?? text.Length;

        if (_focusedBox == box)
            WriteNumber(L, box, "CursorPosition", ByteOffset(text, index));
        else
            Focus(L, box, ByteOffset(text, index), input, inline: true);

        // Focused ran inline, and may have moved the focus on.
        if (_focusedBox != box || box.IsDestroyed)
            return;

        WriteNumber(L, box, "SelectionStart", ReadNumber(box, "CursorPosition"));
        _selectingBox = box;
    }

    /// <summary>A held left button dragged over the box it pressed, which selects.</summary>
    private void DragSelect(Lua L, double x, double y)
    {
        if (_selectingBox is not { } box || _focusedBox != box || box.IsDestroyed ||
            CaretIndexAt(L, box, x, y) is not { } index)
        {
            return;
        }

        double cursor = ByteOffset(BoxText(box), index);

        if (cursor != ReadNumber(box, "CursorPosition"))
            WriteNumber(L, box, "CursorPosition", cursor);
    }

    /// <summary>Measured: a press released where it was leaves no selection.</summary>
    private void EndSelect(Lua L)
    {
        if (_selectingBox is { } box && _focusedBox == box && !box.IsDestroyed &&
            ReadNumber(box, "SelectionStart") == ReadNumber(box, "CursorPosition"))
        {
            WriteNumber(L, box, "SelectionStart", -1);
        }

        _selectingBox = null;
    }

    // -------------------------------------------------------- caret stops

    /// <summary>Where the caret can go in a box, laid out as the Viewport draws it, or null.</summary>
    private IReadOnlyList<GuiBox>? CaretStops(Lua L, RobloxInstance box)
    {
        if (TextCaretLocator is not { } locate)
            return null;

        UpdateLayout(L);

        if (!_guiRects.TryGetValue(box, out GuiRect? rect) || !IsDrawable(rect))
            return null;

        double scale = UiScaleOf(box);
        var area = new GuiBox(rect.Position.X, rect.Position.Y + TopBarHeight, rect.Size.X, rect.Size.Y);

        // The scene's own reading, so that the stops are where the letters are drawn. It reads
        // stored values only, and runs none of the script's code (landmine 17).
        int counted = _sceneText;
        GuiText? text = ReadText(L, box, area, scale, outline: null);
        _sceneText = counted;

        if (text is null || text.ShowsPlaceholder || text.Text.Length > MaxCaretStops)
            return null;

        IReadOnlyList<GuiBox> stops = locate(text with { Caret = -1, SelectionStart = -1 });
        return stops.Count == text.Text.Length + 1 ? stops : null;
    }

    /// <summary>The letter boundary nearest a point, on the line it is level with.</summary>
    private int? CaretIndexAt(Lua L, RobloxInstance box, double x, double y)
    {
        if (BoxText(box).Length == 0)
            return 0;

        return CaretStops(L, box) is { } stops ? NearestOnLine(stops, NearestLine(stops, y), x) : null;
    }

    /// <summary>The top of the line a height is on, or of the nearest line to it.</summary>
    private static double NearestLine(IReadOnlyList<GuiBox> stops, double y)
    {
        double best = stops[0].Y, distance = double.MaxValue;

        foreach (GuiBox stop in stops)
        {
            double away = y < stop.Y ? stop.Y - y : y >= stop.Bottom ? y - stop.Bottom + 0.5 : 0;

            if (away < distance)
                (best, distance) = (stop.Y, away);
        }

        return best;
    }

    private static int NearestOnLine(IReadOnlyList<GuiBox> stops, double line, double x)
    {
        int best = 0;
        double distance = double.MaxValue;

        for (int index = 0; index < stops.Count; index++)
        {
            if (stops[index].Y == line && Math.Abs(stops[index].X - x) < distance)
                (best, distance) = (index, Math.Abs(stops[index].X - x));
        }

        return best;
    }

    /// <summary>
    /// The caret's place on the line above or below, or null on the first or last line. By
    /// letters between newlines when nothing measures the text.
    /// </summary>
    private int? LineStep(Lua L, RobloxInstance box, string text, int caret, int direction)
    {
        if (CaretStops(L, box) is { } stops)
        {
            GuiBox here = stops[Math.Min(caret, stops.Count - 1)];
            double? next = null;

            foreach (GuiBox stop in stops)
            {
                bool beyond = direction < 0 ? stop.Y < here.Y : stop.Y > here.Y;

                if (beyond && (next is null || Math.Abs(stop.Y - here.Y) < Math.Abs(next.Value - here.Y)))
                    next = stop.Y;
            }

            return next is { } line ? NearestOnLine(stops, line, here.X) : null;
        }

        int start = LineEdge(L, box, text, caret, end: false), column = caret - start;

        if (direction < 0)
        {
            if (start == 0)
                return null;

            int above = LineEdge(L, box, text, start - 1, end: false);
            return Math.Min(above + column, start - 1);
        }

        int finish = LineEdge(L, box, text, caret, end: true);

        if (finish == text.Length)
            return null;

        return Math.Min(finish + 1 + column, LineEdge(L, box, text, finish + 1, end: true));
    }

    /// <summary>The start or the end of the caret's line, as Home and End go to.</summary>
    private int LineEdge(Lua L, RobloxInstance box, string text, int caret, bool end)
    {
        if (CaretStops(L, box) is { } stops)
        {
            double line = stops[Math.Min(caret, stops.Count - 1)].Y;
            int edge = Math.Min(caret, stops.Count - 1);

            if (end)
            {
                while (edge + 1 < stops.Count && stops[edge + 1].Y == line)
                    edge++;
            }
            else
            {
                while (edge > 0 && stops[edge - 1].Y == line)
                    edge--;
            }

            return edge;
        }

        if (end)
        {
            int newline = text.IndexOf('\n', caret);
            return newline < 0 ? text.Length : newline;
        }

        return caret == 0 ? 0 : text.LastIndexOf('\n', caret - 1) + 1;
    }

    // ------------------------------------------------------------- typing

    /// <summary>A key from the window. Dropped unless a box has the focus.</summary>
    private void PressKey(Lua L, string keyCode, bool down, bool control, bool shift)
    {
        if (down)
        {
            if (_focusedBox is not { IsDestroyed: false } box)
            {
                _focusedBox = null;
                return;
            }

            if (!_input.PressedKeys.Add(keyCode))
                return;

            _input.LastInputType = "Keyboard";

            // Built before the edit, as FocusLost hands it over and Return's release comes first.
            RobloxInstance input = BuildInputObject("Keyboard", "Begin", keyCode);
            EditKey(L, box, keyCode, control, shift, input);

            RaiseInput(L, "Keyboard", "Begin", keyCode, processed: true, toActions: false);
            return;
        }

        if (!_input.PressedKeys.Remove(keyCode))
            return;

        // Measured: Return's release is not processed once it has released the box, and
        // Escape's still is.
        RaiseInput(L, "Keyboard", "End", keyCode, processed: _focusedBox is not null || keyCode == "Escape", toActions: false);
    }

    private void EditKey(Lua L, RobloxInstance box, string keyCode, bool control, bool shift, RobloxInstance input)
    {
        string text = BoxText(box);
        (int caret, int anchor) = Caret(box, text);
        int start = Math.Min(caret, anchor), end = Math.Max(caret, anchor);
        bool editable = ReadBoolean(box, "TextEditable", true);

        switch (keyCode)
        {
            case "Return" or "KeypadEnter" when ReadBoolean(box, "MultiLine", false):
                if (editable)
                    Replace(L, box, text, start, end, "\n");
                break;
            case "Return" or "KeypadEnter":
                Unfocus(L, enterPressed: true, input, inline: true);
                break;
            case "Escape":
                Unfocus(L, enterPressed: false, input, inline: true);
                break;
            case "Backspace" when editable:
                if (start != end)
                    Replace(L, box, text, start, end, "");
                else if (start > 0)
                    Replace(L, box, text, PreviousStop(text, start), start, "");
                break;
            case "Delete" when editable:
                if (start != end)
                    Replace(L, box, text, start, end, "");
                else if (start < text.Length)
                    Replace(L, box, text, start, NextStop(text, start), "");
                break;
            case "Left" when shift:
                Extend(L, box, text, caret, anchor, PreviousStop(text, caret));
                break;
            case "Left":
                MoveCaret(L, box, text, start != end ? start : PreviousStop(text, caret));
                break;
            case "Right" when shift:
                Extend(L, box, text, caret, anchor, NextStop(text, caret));
                break;
            case "Right":
                MoveCaret(L, box, text, start != end ? end : NextStop(text, caret));
                break;
            case "Home" or "End":
                int edge = LineEdge(L, box, text, caret, end: keyCode == "End");

                if (shift)
                    Extend(L, box, text, caret, anchor, edge);
                else
                    MoveCaret(L, box, text, edge);

                break;
            case "Up" or "Down":
                if (LineStep(L, box, text, caret, keyCode == "Up" ? -1 : 1) is not { } step)
                    break;

                if (shift)
                    Extend(L, box, text, caret, anchor, step);
                else
                    MoveCaret(L, box, text, step);

                break;
            case "X" when control && editable && start != end:
                Replace(L, box, text, start, end, "");
                break;
            case "A" when control:
                WriteNumber(L, box, "CursorPosition", ByteOffset(text, text.Length));
                WriteNumber(L, box, "SelectionStart", 1);
                break;
        }
    }

    /// <summary>Typed or pasted text, inserted at the caret over any selection.</summary>
    private void TypeText(Lua L, string typed)
    {
        if (_focusedBox is not { IsDestroyed: false } box || !ReadBoolean(box, "TextEditable", true))
            return;

        bool multiLine = ReadBoolean(box, "MultiLine", false);
        var kept = new StringBuilder(typed.Length);

        foreach (char letter in typed.ReplaceLineEndings("\n"))
        {
            if (letter == '\n' ? multiLine : !char.IsControl(letter))
                kept.Append(letter);
        }

        if (kept.Length == 0)
            return;

        string text = BoxText(box);
        (int caret, int anchor) = Caret(box, text);
        Replace(L, box, text, Math.Min(caret, anchor), Math.Max(caret, anchor), kept.ToString());
    }

    /// <summary>The caret and the selection's other end, as indexes into the string.</summary>
    private static (int Caret, int Anchor) Caret(RobloxInstance box, string text)
    {
        int caret = CharIndex(text, ReadNumber(box, "CursorPosition"));
        double selection = box.Properties.TryGetValue("SelectionStart", out object? stored) && stored is double number ? number : -1;

        return (caret, selection < 1 ? caret : CharIndex(text, selection));
    }

    /// <summary>Measured order: the caret moves, then the text changes.</summary>
    private void Replace(Lua L, RobloxInstance box, string text, int start, int end, string with)
    {
        string edited = string.Concat(text.AsSpan(0, start), with, text.AsSpan(end));
        WriteNumber(L, box, "CursorPosition", ByteOffset(edited, start + with.Length));
        WriteNumber(L, box, "SelectionStart", -1);
        WriteText(L, box, edited);
    }

    /// <summary>Measured order: the caret moves, then the selection's other end is set.</summary>
    private void Extend(Lua L, RobloxInstance box, string text, int caret, int anchor, int index)
    {
        if (index == caret)
            return;

        WriteNumber(L, box, "CursorPosition", ByteOffset(text, index));
        WriteNumber(L, box, "SelectionStart", ByteOffset(text, anchor));
    }

    private void MoveCaret(Lua L, RobloxInstance box, string text, int index)
    {
        WriteNumber(L, box, "CursorPosition", ByteOffset(text, index));
        WriteNumber(L, box, "SelectionStart", -1);
    }

    /// <summary>A byte offset from 1, which is what Roblox documents CursorPosition as.</summary>
    private static int ByteOffset(string text, int index) =>
        Encoding.UTF8.GetByteCount(text.AsSpan(0, Math.Clamp(index, 0, text.Length))) + 1;

    private static int CharIndex(string text, double offset)
    {
        int bytes = (int)offset - 1;

        if (bytes <= 0)
            return 0;

        for (int index = 0; index < text.Length; index = NextStop(text, index))
        {
            if (Encoding.UTF8.GetByteCount(text.AsSpan(0, index)) >= bytes)
                return index;
        }

        return text.Length;
    }

    private static int PreviousStop(string text, int index) =>
        index >= 2 && char.IsLowSurrogate(text[index - 1]) && char.IsHighSurrogate(text[index - 2]) ? index - 2 : Math.Max(0, index - 1);

    private static int NextStop(string text, int index) =>
        index + 1 < text.Length && char.IsHighSurrogate(text[index]) && char.IsLowSurrogate(text[index + 1]) ? index + 2 : Math.Min(text.Length, index + 1);

    private static string BoxText(RobloxInstance box) =>
        box.Properties.GetValueOrDefault("Text") as string ?? "";

    private void WriteText(Lua L, RobloxInstance box, string text)
    {
        int top = L.Top;
        L.PushString(text);
        WriteProperty(L, box, "Text", -1);
        L.Top = top;
    }

    /// <summary>Only a change is written, as only a change raises <c>Changed</c> in Roblox.</summary>
    private void WriteNumber(Lua L, RobloxInstance box, string property, double value)
    {
        double current = box.Properties.TryGetValue(property, out object? stored) && stored is double number
            ? number
            : property switch { "CursorPosition" => 1, "SelectionStart" => -1, _ => double.NaN };

        if (current == value)
            return;

        int top = L.Top;
        L.PushNumber(value);
        WriteProperty(L, box, property, -1);
        L.Top = top;
    }
}
