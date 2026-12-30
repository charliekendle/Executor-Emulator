namespace Emulator.Core.Roblox;

internal readonly record struct MaterialPhysics(
    double Density, double Elasticity, double ElasticityWeight, double Friction, double FrictionWeight)
{
    /// <summary>
    /// The table in Roblox's documentation (parts/materials), which is not in the reflection
    /// database. It leaves out Air and Water, and so does this.
    /// </summary>
    private static readonly Dictionary<string, MaterialPhysics> Table = new(StringComparer.Ordinal)
    {
        ["Asphalt"] = new(2.36, 0.2, 1, 0.8, 0.3),
        ["Basalt"] = new(2.691, 0.15, 1, 0.7, 0.3),
        ["Brick"] = new(1.922, 0.15, 1, 0.8, 0.3),
        ["Cardboard"] = new(0.7, 0.05, 2, 0.5, 1),
        ["Carpet"] = new(1.1, 0.25, 2, 0.4, 1),
        ["CeramicTiles"] = new(2.4, 0.2, 1, 0.51, 1),
        ["ClayRoofTiles"] = new(2, 0.2, 1, 0.51, 1),
        ["Cobblestone"] = new(2.691, 0.17, 1, 0.5, 1),
        ["Concrete"] = new(2.403, 0.2, 1, 0.7, 0.3),
        ["CorrodedMetal"] = new(7.85, 0.2, 1, 0.7, 1),
        ["CrackedLava"] = new(2.691, 0.15, 1, 0.65, 1),
        ["DiamondPlate"] = new(7.85, 0.25, 1, 0.35, 1),
        ["Fabric"] = new(0.7, 0.05, 1, 0.35, 1),
        ["Foil"] = new(2.7, 0.25, 1, 0.4, 1),
        ["ForceField"] = new(2.403, 0.2, 1, 0.25, 1),
        ["Glacier"] = new(0.919, 0.15, 1, 0.05, 2),
        ["Glass"] = new(2.403, 0.2, 1, 0.25, 1),
        ["Granite"] = new(2.691, 0.2, 1, 0.4, 1),
        ["Grass"] = new(0.9, 0.1, 1.5, 0.4, 1),
        ["Ground"] = new(0.9, 0.1, 1, 0.45, 1),
        ["Ice"] = new(0.919, 0.15, 1, 0.02, 3),
        ["LeafyGrass"] = new(0.9, 0.1, 2, 0.4, 2),
        ["Leather"] = new(0.86, 0.25, 1, 0.35, 1),
        ["Limestone"] = new(2.691, 0.15, 1, 0.5, 1),
        ["Marble"] = new(2.563, 0.17, 1, 0.2, 1),
        ["Metal"] = new(7.85, 0.25, 1, 0.4, 1),
        ["Mud"] = new(0.9, 0.07, 4, 0.3, 3),
        ["Neon"] = new(0.7, 0.2, 1, 0.3, 1),
        ["Pavement"] = new(2.691, 0.17, 1, 0.5, 0.3),
        ["Pebble"] = new(2.403, 0.17, 1.5, 0.4, 1),
        ["Plaster"] = new(0.75, 0.2, 1, 0.6, 0.3),
        ["Plastic"] = new(0.7, 0.5, 1, 0.3, 1),
        ["Rock"] = new(2.691, 0.17, 1, 0.5, 1),
        ["RoofShingles"] = new(2.36, 0.2, 1, 0.8, 0.3),
        ["Rubber"] = new(1.3, 0.95, 2, 1.5, 3),
        ["Salt"] = new(2.165, 0.05, 1, 0.5, 1),
        ["Sand"] = new(1.602, 0.05, 2.5, 0.5, 5),
        ["Sandstone"] = new(2.691, 0.15, 1, 0.5, 5),
        ["SmoothPlastic"] = new(0.7, 0.5, 1, 0.2, 1),
        ["Slate"] = new(2.691, 0.2, 1, 0.4, 1),
        ["Snow"] = new(0.9, 0.03, 4, 0.3, 3),
        ["Wood"] = new(0.35, 0.2, 1, 0.48, 1),
        ["WoodPlanks"] = new(0.35, 0.2, 1, 0.48, 1),
    };

    public static MaterialPhysics? For(string material) =>
        Table.TryGetValue(material, out MaterialPhysics found) ? found : null;
}
