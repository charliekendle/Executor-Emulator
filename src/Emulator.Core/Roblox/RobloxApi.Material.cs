using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// MaterialService's two scriptable methods: the base-material overrides and the variant
/// lookup.
/// </summary>
/// <remarks>
/// Roblox's forty <c>*Name</c> properties are <c>NotScriptable</c>, and its own class
/// description points a script at <c>GetBaseMaterialOverride</c> and
/// <c>SetBaseMaterialOverride</c> instead - so those two are the whole scriptable surface,
/// and the thing behind them is a string per material. There is no renderer to honour an
/// override here, but nothing a script can observe of these two depends on one: what it
/// sets is what it reads back, which is the same line <c>DebugApi.Engine</c>'s memory
/// categories sit on.
///
/// They are here because three of the anti-tamper suites measured in the twenty-ninth
/// round use them as a probe - set twice, read back, and check the second write won.
/// MaterialService was a bare service, so the read raised
/// "'SetBaseMaterialOverride' is not implemented", which for a plainly real member is the
/// shape this project calls a refusal that names the wrong reason.
/// </remarks>
public sealed partial class RobloxApi
{
    /// <summary>The MaterialVariant name overriding each base material.</summary>
    /// <remarks>
    /// Keyed by <c>Enum.Material</c> item name. A material with no entry reads as the empty
    /// string: the properties behind this are strings whose default is empty, and Roblox's
    /// page documents no other answer for an override nobody set. Not checked against a
    /// client.
    /// </remarks>
    private readonly Dictionary<string, string> _materialOverrides = new(StringComparer.Ordinal);

    private void ConfigureMaterialService(RobloxInstance materialService)
    {
        CustomMethod(materialService, "SetBaseMaterialOverride", lua =>
        {
            if (ResolveEnumArgument(lua, 2, "Material") is not { } material)
                return -1;

            _materialOverrides[material] = lua.CheckString(3);
            return 0;
        });

        CustomMethod(materialService, "GetBaseMaterialOverride", lua =>
        {
            if (ResolveEnumArgument(lua, 2, "Material") is not { } material)
                return -1;

            lua.PushString(_materialOverrides.GetValueOrDefault(material, ""));
            return 1;
        });

        // Documented as returning nil when no matching instance exists, and none can:
        // MaterialVariant is creatable, but the lookup only sees descendants of
        // MaterialService, and nothing parents one there. nil is the true answer rather
        // than a stub - the same position GetArrivingTeleportGui is in.
        CustomMethod(materialService, "GetMaterialVariant", lua =>
        {
            if (ResolveEnumArgument(lua, 2, "Material") is not { } material)
                return -1;

            string name = lua.CheckString(3);

            RobloxInstance? variant = materialService.GetDescendants().FirstOrDefault(child =>
                child.ClassName == "MaterialVariant"
                && child.Name == name
                && ReadEnum(lua, child, "BaseMaterial") == material);

            if (variant is null)
            {
                lua.PushNil();
                return 1;
            }

            _bridge.PushInstance(lua, variant);
            return 1;
        });
    }
}
