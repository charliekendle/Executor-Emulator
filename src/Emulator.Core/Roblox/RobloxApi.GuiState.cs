using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// <c>GuiObject.GuiState</c>, and what a button looks like while the mouse is on it.
/// </summary>
/// <remarks>
/// Measured in a Studio playtest with the MCP's mouse, the pixels read off its screen capture:
/// <list type="bullet">
/// <item>Every GuiObject has a state, a plain Frame with <c>Active</c> false included: Idle,
/// Hover while the mouse is on it, Press while a button pressed on it is held and the mouse is
/// on it, either button. Dragged off while held it is Idle, and Press again on the way back; a
/// release over it is Hover. <c>Interactable</c> false is NonInteractable.</item>
/// <item><c>AutoButtonColor</c> tints the background only, never the property: Hover is the
/// colour times 0.7, so (60, 110, 200) draws as (42, 78, 140) and white as (179, 179, 179);
/// Press is 30% of the way to white, so (60, 110, 200) draws as (118, 153, 217) and black as
/// (76, 76, 76). An opaque image on an ImageButton covers the tinted background, so an image
/// is not seen to change.</item>
/// </list>
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>The objects a held button was pressed on.</summary>
    private readonly HashSet<RobloxInstance> _pressedGui = new(ReferenceEqualityComparer.Instance);

    /// <summary>The state each object last reported, for the ones not Idle.</summary>
    private readonly Dictionary<RobloxInstance, string> _guiStates = new(ReferenceEqualityComparer.Instance);

    /// <summary>The UIScales an object is under, its own and its ScreenGui's included.</summary>
    private static double UiScaleOf(RobloxInstance instance)
    {
        double scale = 1;

        for (RobloxInstance? at = instance; at is not null; at = at.Parent)
        {
            scale *= ScaleOf(at);

            if (at.IsA("LayerCollector"))
                break;
        }

        return scale;
    }

    private string GuiStateOf(RobloxInstance instance)
    {
        if (!ReadBoolean(instance, "Interactable", true))
            return "NonInteractable";

        if (!_hovered.Contains(instance))
            return "Idle";

        return _pressedGui.Contains(instance) ? "Press" : "Hover";
    }

    private bool PushGuiState(Lua L, RobloxInstance self, string key)
    {
        if (key != "GuiState" || !self.IsA("GuiObject"))
            return false;

        PushEnumItem(L, "GuiState", GuiStateOf(self));
        return true;
    }

    /// <summary>Raises <c>Changed</c> for each object whose state has moved, and redraws it.</summary>
    private void RefreshGuiStates(IEnumerable<RobloxInstance> touched)
    {
        foreach (RobloxInstance instance in touched.Distinct())
        {
            if (!instance.IsA("GuiObject"))
                continue;

            string now = instance.IsDestroyed ? "Idle" : GuiStateOf(instance);

            if (now == _guiStates.GetValueOrDefault(instance, "Idle"))
                continue;

            if (now == "Idle")
                _guiStates.Remove(instance);
            else
                _guiStates[instance] = now;

            _sceneStale = true;
            instance.RaiseChanged("GuiState");
        }
    }

    /// <summary>A button press, which starts or ends Press on what is under the mouse.</summary>
    private void PressGuiStates(List<RobloxInstance> under, bool down)
    {
        RobloxInstance[] before = [.. _pressedGui];

        if (down && _pressedGui.Count == 0)
            _pressedGui.UnionWith(under);
        else if (!down && _input.PressedButtons.Count(button => button.StartsWith("MouseButton", StringComparison.Ordinal)) == 0)
            _pressedGui.Clear();

        RefreshGuiStates(before.Concat(_pressedGui));
    }

    /// <summary>What AutoButtonColor draws, from the colour the property still holds.</summary>
    private GuiColor TintFor(RobloxInstance instance, GuiColor color)
    {
        if (!instance.IsA("GuiButton") || !ReadBoolean(instance, "AutoButtonColor", true))
            return color;

        return _guiStates.GetValueOrDefault(instance) switch
        {
            "Hover" => new GuiColor(color.R * 0.7, color.G * 0.7, color.B * 0.7),
            "Press" => new GuiColor(color.R + ((1 - color.R) * 0.3), color.G + ((1 - color.G) * 0.3), color.B + ((1 - color.B) * 0.3)),
            _ => color,
        };
    }

    /// <summary>HoverImage or PressedImage in place of Image, where one is set.</summary>
    private static string StateImage(RobloxInstance instance, string state, string image)
    {
        string property = state switch { "Hover" => "HoverImage", "Press" => "PressedImage", _ => "" };

        return property.Length > 0 && instance.ClassName == "ImageButton" && ReadString(instance, property) is { Length: > 0 } swapped
            ? swapped
            : image;
    }
}
