using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// The executor's <c>Drawing</c> library: <c>Drawing.new</c>, <c>isrenderobj</c>,
/// <c>getrenderproperty</c>, <c>setrenderproperty</c> and <c>cleardrawcache</c>.
/// </summary>
/// <remarks>
/// Drawn in the Viewport, over the GUI. An object is there until it is destroyed, whether or
/// not the script still holds it. sUNC gives the properties and not what they start as, apart
/// from Visible, so the rest of the starting values are this emulator's.
/// </remarks>
public sealed partial class RobloxApi
{
    private sealed class DrawingObject(string kind, int id)
    {
        public string Kind { get; } = kind;

        public int Id { get; } = id;

        /// <summary>A double, a bool, bytes, a GuiVector or a GuiColor, by property.</summary>
        public Dictionary<string, object> Values { get; } = new(DrawingDefaults(kind), StringComparer.Ordinal);

        /// <summary>The Data of an Image as something the window can load.</summary>
        public string? ImageUri { get; set; }
    }

    private static readonly Dictionary<string, (string Name, object Start)[]> DrawingKinds = new(StringComparer.Ordinal)
    {
        ["Line"] = [("From", default(GuiVector)), ("To", default(GuiVector)), ("Thickness", 1.0)],
        ["Text"] =
        [
            ("Text", Array.Empty<byte>()), ("Font", 0.0), ("Size", 16.0), ("Position", default(GuiVector)),
            ("Center", false), ("Outline", false), ("OutlineColor", default(GuiColor)),
        ],
        ["Image"] =
        [
            ("Data", Array.Empty<byte>()), ("Size", default(GuiVector)), ("Position", default(GuiVector)),
            ("Rounding", 0.0),
        ],
        ["Circle"] =
        [
            ("NumSides", 64.0), ("Radius", 0.0), ("Position", default(GuiVector)), ("Thickness", 1.0), ("Filled", false),
        ],
        ["Square"] =
        [
            ("Size", default(GuiVector)), ("Position", default(GuiVector)), ("Thickness", 1.0), ("Filled", false),
        ],
        ["Quad"] =
        [
            ("PointA", default(GuiVector)), ("PointB", default(GuiVector)), ("PointC", default(GuiVector)),
            ("PointD", default(GuiVector)), ("Thickness", 1.0), ("Filled", false),
        ],
        ["Triangle"] =
        [
            ("PointA", default(GuiVector)), ("PointB", default(GuiVector)), ("PointC", default(GuiVector)),
            ("Thickness", 1.0), ("Filled", false),
        ],
    };

    /// <summary>Drawing.Fonts, and what the Viewport has that is nearest to each.</summary>
    private static readonly (string Name, GuiFont Font)[] DrawingFonts =
    [
        ("UI", new("SourceSansPro", 400, false)), ("System", new("LegacyArial", 400, false)),
        ("Plex", new("BuilderSans", 400, false)), ("Monospace", new("Inconsolata", 400, false)),
    ];

    private readonly SortedDictionary<int, DrawingObject> _drawings = [];
    private int _drawingCount;
    private int _drawingMethodsRef = -1;

    private static Dictionary<string, object> DrawingDefaults(string kind)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["Visible"] = false,
            ["ZIndex"] = 0.0,
            ["Transparency"] = 0.0,
            ["Color"] = new GuiColor(1, 1, 1),
        };

        foreach ((string name, object start) in DrawingKinds[kind])
            values[name] = start;

        return values;
    }

    private void InstallDrawing(Lua L)
    {
        _context.Vm.HostFunctionScope = "Drawing";
        L.NewTable();

        L.SetHostFunction(-1, "new", lua =>
        {
            string kind = lua.CheckString(1);

            if (!DrawingKinds.ContainsKey(kind))
                return lua.RaiseError($"Drawing.new: '{kind}' is not a Drawing type");

            var drawing = new DrawingObject(kind, ++_drawingCount);
            _drawings[drawing.Id] = drawing;
            PushDrawing(lua, drawing.Id);
            return 1;
        });

        L.CreateTable(0, DrawingFonts.Length);

        for (int i = 0; i < DrawingFonts.Length; i++)
        {
            L.PushInteger(i);
            L.SetField(-2, DrawingFonts[i].Name);
        }

        L.SetField(-2, "Fonts");
        L.SetGlobal("Drawing");

        // One of each for every object, so that hooking one hooks it.
        L.CreateTable(0, 2);
        L.SetHostFunction(-1, "Destroy", DestroyDrawing);
        L.SetHostFunction(-1, "Remove", DestroyDrawing);
        _drawingMethodsRef = L.Ref(-1);
        L.Pop();

        _context.Vm.HostFunctionScope = null;

        L.CreateTable(0, 4);
        L.SetHostFunction(-1, "__index", ReadDrawing);
        L.SetHostFunction(-1, "__newindex", WriteDrawing);
        L.SetHostFunction(-1, "__tostring", static lua =>
        {
            lua.PushString("Drawing");
            return 1;
        });
        L.PushString("The metatable is locked");
        L.SetField(-2, "__metatable");
        L.SetUserdataMetatable(RobloxBridge.DrawingTag);

        L.SetGlobalHostFunction("isrenderobj", static lua =>
        {
            lua.PushBoolean(DrawingId(lua, 1) is not null);
            return 1;
        });

        L.SetGlobalHostFunction("getrenderproperty", ReadDrawing);
        L.SetGlobalHostFunction("setrenderproperty", WriteDrawing);

        L.SetGlobalHostFunction("cleardrawcache", _ =>
        {
            _drawings.Clear();
            _sceneStale = true;
            return 0;
        });
    }

    private static unsafe void PushDrawing(Lua L, int id) =>
        *(int*)L.NewUserdataWithMetatable(sizeof(int), RobloxBridge.DrawingTag) = id;

    private static unsafe int? DrawingId(Lua L, int idx)
    {
        IntPtr block = L.ToUserdataTagged(idx, RobloxBridge.DrawingTag);
        return block == IntPtr.Zero ? null : *(int*)block;
    }

    private static int CheckDrawing(Lua L) =>
        DrawingId(L, 1) ?? throw new LuauArgumentException(1, "Drawing", L.TypeName(1));

    private int DestroyDrawing(Lua L)
    {
        _drawings.Remove(CheckDrawing(L));
        _sceneStale = true;
        return 0;
    }

    private int ReadDrawing(Lua L)
    {
        int id = CheckDrawing(L);
        string key = L.CheckString(2);

        if (key is "Destroy" or "Remove")
        {
            L.GetRef(_drawingMethodsRef);
            L.RawGetField(-1, key);
            return 1;
        }

        bool exists = _drawings.TryGetValue(id, out DrawingObject? drawing);

        if (key == "__OBJECT_EXISTS")
        {
            L.PushBoolean(exists);
            return 1;
        }

        if (!exists)
            return L.RaiseError($"cannot read {key}: the Drawing object has been destroyed");

        if (key == "TextBounds" && drawing!.Kind == "Text")
        {
            if (_textMeasurer is null)
            {
                _context.NoteApproximated("Drawing Text.TextBounds", NoMeasurer);
                L.PushNil();
                return 1;
            }

            GuiVector bounds = _textMeasurer(DrawingText(drawing));
            CallConstructor(L, "Vector2", "new", [bounds.X, bounds.Y]);
            return 1;
        }

        if (!drawing!.Values.TryGetValue(key, out object? value))
            return L.RaiseError($"{key} is not a valid member of a {drawing.Kind} Drawing object");

        switch (value)
        {
            case double number:
                L.PushNumber(number);
                break;
            case bool flag:
                L.PushBoolean(flag);
                break;
            case byte[] bytes:
                L.PushBytes(bytes);
                break;
            case GuiVector vector:
                CallConstructor(L, "Vector2", "new", [vector.X, vector.Y]);
                break;
            case GuiColor color:
                CallConstructor(L, "Color3", "new", [color.R, color.G, color.B]);
                break;
        }

        return 1;
    }

    private int WriteDrawing(Lua L)
    {
        int id = CheckDrawing(L);
        string key = L.CheckString(2);

        if (!_drawings.TryGetValue(id, out DrawingObject? drawing))
            return L.RaiseError($"cannot set {key}: the Drawing object has been destroyed");

        if (key == "__OBJECT_EXISTS" || (key == "TextBounds" && drawing.Kind == "Text"))
            return L.RaiseError($"{key} is a read-only property");

        if (!drawing.Values.TryGetValue(key, out object? current))
            return L.RaiseError($"{key} is not a valid member of a {drawing.Kind} Drawing object");

        (object? value, string expected) = current switch
        {
            double => (L.TypeOf(3) == LuaType.Number ? L.ToNumber(3) : (object?)null, "number"),
            bool => (L.TypeOf(3) == LuaType.Boolean ? L.ToBoolean(3) : (object?)null, "boolean"),
            byte[] => (L.TypeOf(3) == LuaType.String ? L.ToBytes(3) : null, "string"),
            GuiVector => (ValueComponents(L, 3, "Vector2") is { } v ? new GuiVector(v[0], v[1]) : (object?)null, "Vector2"),
            _ => (ValueComponents(L, 3, "Color3") is { } c ? new GuiColor(c[0], c[1], c[2]) : (object?)null, "Color3"),
        };

        if (value is null)
            return L.RaiseError($"cannot set {key} of a {drawing.Kind} Drawing object: {expected} expected, got {ValueTypeName(L, 3)}");

        drawing.Values[key] = value;

        if (key == "Data")
            drawing.ImageUri = KeepDrawingImage((byte[])value);

        _sceneStale = true;
        return 0;
    }

    private readonly Dictionary<string, string> _drawingImages = new(StringComparer.Ordinal);

    /// <summary>The same bytes are kept once, so a script swapping between images does not add to them.</summary>
    private string? KeepDrawingImage(byte[] bytes)
    {
        if (bytes.Length == 0)
            return null;

        string hash = Convert.ToHexString(SHA256.HashData(bytes));

        if (!_drawingImages.TryGetValue(hash, out string? uri))
        {
            uri = AddCustomAsset("drawing", bytes);

            if (uri is not null)
                _drawingImages[hash] = uri;
        }

        return uri;
    }

    // ----------------------------------------------------------- the scene

    /// <summary>Adds the visible objects, in ZIndex order and then the order they were made in.</summary>
    private void AddDrawings(List<GuiItem> items)
    {
        foreach (DrawingObject drawing in _drawings.Values
            .Where(drawing => drawing.Values["Visible"] is true)
            .OrderBy(drawing => (double)drawing.Values["ZIndex"]))
        {
            if (_sceneItems >= MaxSceneItems)
            {
                _notDrawn.Add($"objects after the first {MaxSceneItems:N0}");
                return;
            }

            if (DrawingItem(drawing) is { } item)
            {
                items.Add(item);
                _sceneItems++;
            }
        }
    }

    private GuiItem? DrawingItem(DrawingObject drawing)
    {
        double opacity = 1 - Math.Clamp(Number("Transparency"), 0, 1);
        GuiColor color = Tint("Color");

        if (!(opacity > 0))
            return null;

        switch (drawing.Kind)
        {
            case "Text":
            {
                if (_sceneText >= MaxSceneText)
                {
                    _notDrawn.Add($"text after the first {MaxSceneText:N0} letters");
                    return null;
                }

                GuiText text = DrawingText(drawing);
                _sceneText += text.Text.Length;
                return text.Text.Length == 0 ? null : Item(text.Area) with { Text = text };
            }

            case "Image":
            {
                GuiVector at = Point("Position"), size = Point("Size");
                var box = new GuiBox(at.X, at.Y, Math.Max(0, size.X), Math.Max(0, size.Y));

                if (drawing.ImageUri is null || box.Width == 0 || box.Height == 0)
                {
                    if (((byte[])drawing.Values["Data"]).Length > 0 && drawing.ImageUri is null)
                        _notDrawn.Add("a Drawing Image, because too many images are already kept");

                    return null;
                }

                double radius = Math.Clamp(Number("Rounding"), 0, Math.Min(box.Width, box.Height) / 2);
                return Item(box) with
                {
                    Picture = new GuiPicture(drawing.ImageUri, color, opacity),
                    Corners = new GuiCorners(radius, radius, radius, radius),
                };
            }

            case "Line":
                return Shape([Point("From"), Point("To")], closed: false, filled: false);

            case "Circle":
            {
                GuiVector centre = Point("Position");
                double radius = Math.Clamp(Number("Radius"), 0, MaxCoordinate);
                int sides = (int)Math.Clamp(Number("NumSides"), 3, 360);

                return radius == 0 ? null : Shape(
                    [.. Enumerable.Range(0, sides).Select(side => side * 2 * Math.PI / sides).Select(angle =>
                        new GuiVector(centre.X + (radius * Math.Cos(angle)), centre.Y + (radius * Math.Sin(angle))))],
                    closed: true, drawing.Values["Filled"] is true);
            }

            case "Square":
            {
                GuiVector at = Point("Position"), size = Point("Size");
                return Shape(
                    [at, new(at.X + size.X, at.Y), new(at.X + size.X, at.Y + size.Y), new(at.X, at.Y + size.Y)],
                    closed: true, drawing.Values["Filled"] is true);
            }

            default:
            {
                List<GuiVector> corners = [Point("PointA"), Point("PointB"), Point("PointC")];

                if (drawing.Kind == "Quad")
                    corners.Add(Point("PointD"));

                return Shape(corners, closed: true, drawing.Values["Filled"] is true);
            }
        }

        GuiItem Item(GuiBox box) => new("Drawing", drawing.Kind, box, Matrix3x2.Identity, ScreenBox, 1);

        GuiItem Shape(IReadOnlyList<GuiVector> points, bool closed, bool filled)
        {
            double left = points.Min(point => point.X), top = points.Min(point => point.Y);
            var box = new GuiBox(left, top, points.Max(point => point.X) - left, points.Max(point => point.Y) - top);
            double thickness = filled ? 0 : Math.Clamp(Number("Thickness"), 0, 1000);
            return Item(box) with { Shape = new GuiShape(points, closed, filled, color, opacity, thickness) };
        }

        double Number(string property) => Finite((double)drawing.Values[property]);

        GuiVector Point(string property)
        {
            var point = (GuiVector)drawing.Values[property];
            return new(Limited(point.X), Limited(point.Y));
        }

        GuiColor Tint(string property)
        {
            var tint = (GuiColor)drawing.Values[property];
            return new(Math.Clamp(Finite(tint.R), 0, 1), Math.Clamp(Finite(tint.G), 0, 1), Math.Clamp(Finite(tint.B), 0, 1));
        }
    }

    private static double Limited(double value) => Math.Clamp(Finite(value), -MaxCoordinate, MaxCoordinate);

    private static GuiText DrawingText(DrawingObject drawing)
    {
        string text = Shorten(Encoding.UTF8.GetString((byte[])drawing.Values["Text"]), MaxTextLength);
        var at = (GuiVector)drawing.Values["Position"];
        var color = (GuiColor)drawing.Values["Color"];
        var outline = (GuiColor)drawing.Values["OutlineColor"];
        double opacity = 1 - Math.Clamp(Finite((double)drawing.Values["Transparency"]), 0, 1);
        int font = (int)Math.Clamp(Finite((double)drawing.Values["Font"]), 0, DrawingFonts.Length - 1);

        return new GuiText(text, Clamped(color), opacity, Math.Clamp(Finite((double)drawing.Values["Size"]), 1, 500),
            DrawingFonts[font].Font)
        {
            // No width, so that text is aligned about the point.
            Area = new GuiBox(Limited(at.X), Limited(at.Y), 0, 0),
            AlignX = drawing.Values["Center"] is true ? 0.5 : 0,
            Outline = drawing.Values["Outline"] is true
                ? new GuiStroke(Clamped(outline), opacity, 1, 0, "Round")
                : null,
        };

        static GuiColor Clamped(GuiColor value) =>
            new(Math.Clamp(Finite(value.R), 0, 1), Math.Clamp(Finite(value.G), 0, 1), Math.Clamp(Finite(value.B), 0, 1));
    }
}
