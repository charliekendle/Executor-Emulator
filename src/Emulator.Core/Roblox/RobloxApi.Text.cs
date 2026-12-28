using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// Measuring text: for the layout, for <c>TextBounds</c> and for <c>TextService</c>.
/// </summary>
/// <remarks>
/// How wide a letter is depends on the fonts, and those belong to whatever draws. So the
/// measuring is given to this class by the window, which uses the code it draws with.
/// </remarks>
public sealed partial class RobloxApi
{
    private const string NoMeasurer =
        "text is not measured, because nothing that draws it is attached to this environment";

    /// <summary>
    /// Letters measured in one layout. It runs where neither Stop nor the timeout reaches, and
    /// this is about a second of it.
    /// </summary>
    private const int MaxTextMeasured = 1_000_000;

    /// <summary>Sizes kept for each text. A tweened width asks for a new one every frame.</summary>
    private const int MaxMeasuredSizes = 32;

    private static readonly Dictionary<string, string> TextServiceRefusals = new(StringComparer.Ordinal)
    {
        ["FilterStringAsync"] =
            "the filtering is done by Roblox's servers for a player in a running game. Returning the " +
            "text unchanged would say that it had passed",
        ["FilterAndTranslateStringAsync"] =
            "Roblox has withdrawn it, and its calls return an empty object there",
        ["GetFamilyInfoAsync"] =
            "it reads a font family file out of Roblox's content, and this emulator draws with the " +
            "nearest installed fonts instead",
        ["GetTextSizeOffsetAsync"] =
            "it depends on the text size the player chose in Roblox's own menu, and there is no such menu here",
    };

    private Func<GuiText, GuiVector>? _textMeasurer;
    private int _textBudget;

    /// <summary>
    /// The size of a text in its <see cref="GuiText.Area"/>. Called on the VM thread, so it must
    /// not wait for another. Set it from there too.
    /// </summary>
    public Func<GuiText, GuiVector>? TextMeasurer
    {
        get => _textMeasurer;
        set
        {
            _textMeasurer = value;
            _guiNodes.Clear();
            _layoutStale = true;
        }
    }

    /// <summary>
    /// All of a text object's text. <c>MaxVisibleGraphemes</c> hides letters without moving the
    /// others, so it does not count here.
    /// </summary>
    private GuiText? ReadWholeText(Lua L, RobloxInstance instance)
    {
        string text = ReadString(instance, "Text");

        if (instance.ClassName == "TextBox" && text.Length == 0)
            text = ReadString(instance, "PlaceholderText");

        return text.Length == 0 ? null : ReadText(L, instance, text);
    }

    private GuiText ReadText(Lua L, RobloxInstance instance, string text)
    {
        IReadOnlyList<GuiTextSpan> spans = [];
        text = Shorten(text, MaxTextLength);

        if (ReadBoolean(instance, "RichText", false))
            (text, spans) = GuiRichText.Parse(text);

        return ReadStyle(L, instance, text, spans);
    }

    private GuiVector MeasureText(GuiNode node, GuiVector area, double uiScale, bool whole)
    {
        if (_textMeasurer is null || node.Text is not { Text.Length: > 0 } text)
            return default;

        if (node.MeasuredText.TryGetValue((area, uiScale, whole), out GuiVector known))
            return known;

        // Scaled text is laid out about once for each halving of the sizes it may have.
        _textBudget -= (text.Text.Length + 20) * (text.Scaled ? 8 : 1);

        if (_textBudget < 0)
        {
            _layoutGaps["TextLabel.TextBounds"] = "there was too much text to measure at once, so some reads as zero";
            return default;
        }

        GuiNode? limits = node.Modifier(GuiKind.TextSizeConstraint);

        GuiVector size = Measure(Scaled(text, uiScale) with
        {
            MinSize = limits?.MinTextSize ?? 1,
            MaxSize = limits?.MaxTextSize ?? 100,
            Truncated = text.Truncated && !whole,
            Area = AreaOf(area.X, area.Y),
        });

        if (node.MeasuredText.Count >= MaxMeasuredSizes)
            node.MeasuredText.Clear();

        node.MeasuredText[(area, uiScale, whole)] = size;
        return size;
    }

    private GuiVector Measure(GuiText text) =>
        text.Text.Length == 0 || !double.IsFinite(text.Size) || text.Size is <= 0 or > GuiLayout.Unlimited / 100
            ? default
            : _textMeasurer!(text);

    private static GuiBox AreaOf(double width, double height)
    {
        // Infinity is how a script says that it does not want the text wrapped.
        static double Length(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, GuiLayout.Unlimited);
        return new GuiBox(0, 0, Length(width), Length(height));
    }

    // -------------------------------------------------------- TextService

    private void ConfigureTextService(RobloxInstance textService)
    {
        CustomMethod(textService, "GetTextSize", lua =>
        {
            string text = lua.CheckString(2);
            double size = lua.CheckNumber(3);

            if (ResolveEnumArgument(lua, 4, "Font") is not { } font)
                return -1;

            if (_bridge.ReadValueAt(lua, 5) is not { TypeName: "Vector2" } frame)
                return lua.RaiseError($"expected a Vector2 for frameSize, got {lua.TypeName(5)}");

            return PushTextSize(lua, "GetTextSize", new GuiText(
                Shorten(text, MaxTextLength), default, 1, Math.Clamp(Finite(size), 1, 100), FontNamed(font))
            {
                Wrapped = true,
                Area = AreaOf(frame.Components[0], frame.Components[1]),
            }, text.Length);
        });

        CustomMethod(textService, "GetTextBoundsAsync", lua =>
        {
            RobloxInstance parameters = _bridge.CheckInstance(lua, 2);

            if (parameters.ClassName != "GetTextBoundsParams")
                return lua.RaiseError($"expected a GetTextBoundsParams, got a {parameters.ClassName}");

            if (!parameters.Properties.ContainsKey("Size"))
            {
                return lua.RaiseError(
                    "GetTextBoundsParams.Size was not set. Roblox does not document what it is then, so set it");
            }

            string text = ReadString(parameters, "Text");
            IReadOnlyList<GuiTextSpan> spans = [];
            string measured = Shorten(text, MaxTextLength);

            if (ReadBoolean(parameters, "RichText", false))
                (measured, spans) = GuiRichText.Parse(measured);

            return PushTextSize(lua, "GetTextBoundsAsync", new GuiText(
                measured, default, 1, Math.Clamp(ReadNumber(parameters, "Size"), 1, 100),
                ReadFont(lua, parameters, "Font"))
            {
                Wrapped = true,
                Spans = spans,
                Area = AreaOf(ReadNumber(parameters, "Width"), 0),
            }, text.Length);
        });
    }

    private int PushTextSize(Lua L, string method, GuiText text, int length)
    {
        string api = $"TextService:{method}";

        if (_textMeasurer is null)
            return L.RaiseError($"{api} is not available: {NoMeasurer}");

        if (length > MaxTextLength)
            _context.NoteApproximated(api, $"only the first {MaxTextLength:N0} characters are measured");

        _context.NoteApproximated(
            api, "measured in the nearest installed font, which is a slightly different width from Roblox's");

        GuiVector size = Measure(text);
        CallConstructor(L, "Vector2", "new", [size.X, size.Y]);
        return 1;
    }
}
