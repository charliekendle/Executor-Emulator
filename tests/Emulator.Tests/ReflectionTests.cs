using Emulator.Core.Roblox;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The reflection globals, and the database they answer from.
/// </summary>
/// <remarks>
/// These assert on real Roblox values — <c>Fire.Size</c> is 5, <c>Part.Transparency</c>
/// is 0, <c>size_xml</c> is an alias for <c>Size</c> — rather than on whatever the
/// emulator happens to return. That is the point of the exercise: if a refreshed
/// database moves one of them, a test says so instead of the change passing silently.
/// </remarks>
public sealed class ReflectionTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    // -------------------------------------------------------- the database

    [Fact]
    public void TheDatabaseLoadsAndCoversTheWholeClassTree()
    {
        // Enough classes that this is plainly the real thing and not a hand-written list.
        Assert.True(RobloxReflection.Classes.Count > 900);
        Assert.True(RobloxReflection.Enums.Count > 600);

        Assert.True(RobloxReflection.IsA("Part", "BasePart"));
        Assert.True(RobloxReflection.IsA("Part", "Instance"));
        Assert.False(RobloxReflection.IsA("Part", "Fire"));
    }

    /// <summary>
    /// A hidden property is an alias, and the value lives under the canonical name.
    /// </summary>
    [Fact]
    public void AHiddenPropertyResolvesToItsCanonicalProperty()
    {
        PropertyDescriptor? property = RobloxReflection.FindProperty("Fire", "size_xml");

        Assert.NotNull(property);
        Assert.Equal("Size", property.CanonicalName);
        Assert.Equal(Scriptability.None, property.Scriptability);
        Assert.True(property.IsHidden);
        Assert.Contains("NotScriptable", property.Tags);
    }

    // ------------------------------------------------- gethiddenproperty

    /// <summary>
    /// The documented example: a new Fire's <c>size_xml</c> reads 5 and reports hidden.
    /// </summary>
    [Fact]
    public void GetHiddenPropertyReadsAnUnscriptableProperty()
    {
        Assert.Equal("5 true", fixture.Single("""
            local fire = Instance.new("Fire")
            print(gethiddenproperty(fire, "size_xml"))
            """));
    }

    /// <summary>sUNC's own example: <c>DefinesCapabilities</c> is false and hidden.</summary>
    [Fact]
    public void GetHiddenPropertyReadsAHiddenBoolean()
    {
        Assert.Equal("false true", fixture.Single("""
            local part = Instance.new("Part")
            print(gethiddenproperty(part, "DefinesCapabilities"))
            """));
    }

    /// <summary>An ordinary property reads too, and reports that it was not hidden.</summary>
    [Fact]
    public void GetHiddenPropertyReportsAnOrdinaryPropertyAsNotHidden()
    {
        Assert.Equal("0 false", fixture.Single("""
            local part = Instance.new("Part")
            print(gethiddenproperty(part, "Transparency"))
            """));
    }

    [Fact]
    public void GetHiddenPropertyRejectsAPropertyThatDoesNotExist()
    {
        string error = fixture.Error("""
            gethiddenproperty(Instance.new("Part"), "NotARealProperty")
            """);

        Assert.Contains("is not a property of Part", error);
    }

    // ------------------------------------------------- sethiddenproperty

    /// <summary>
    /// Writing a hidden property is visible when reading it back.
    /// </summary>
    [Fact]
    public void SetHiddenPropertyWritesAndReportsThatItWasHidden()
    {
        Assert.Equal("true 42", fixture.Single("""
            local fire = Instance.new("Fire")
            local wasHidden = sethiddenproperty(fire, "size_xml", 42)
            print(wasHidden, (gethiddenproperty(fire, "size_xml")))
            """));
    }

    /// <summary>
    /// An alias and its canonical property are one value, so a write through either is
    /// visible through the other.
    /// </summary>
    [Fact]
    public void AnAliasAndItsCanonicalPropertyShareOneValue()
    {
        Assert.Equal("7 7", fixture.Single("""
            local fire = Instance.new("Fire")
            sethiddenproperty(fire, "size_xml", 7)
            print(fire.Size, (gethiddenproperty(fire, "Size")))
            """));
    }

    // ----------------------------------------- isscriptable / setscriptable

    [Fact]
    public void IsScriptableDistinguishesHiddenFromOrdinary()
    {
        Assert.Equal("false true nil", fixture.Single("""
            local fire = Instance.new("Fire")

            -- Asserting the natural state, so start from it: an override is global to the
            -- class and another test in this class may have left one.
            setscriptable(fire, "size_xml", false)

            print(
                isscriptable(fire, "size_xml"),
                isscriptable(fire, "Size"),
                tostring(isscriptable(fire, "NotARealProperty")))
            """));
    }

    /// <summary>
    /// The real test of <c>setscriptable</c>: the property becomes readable by ordinary
    /// indexing, which is what it is for.
    /// </summary>
    [Fact]
    public void SetScriptableExposesAHiddenPropertyToOrdinaryIndexing()
    {
        Assert.Equal("5", fixture.Single("""
            local fire = Instance.new("Fire")
            setscriptable(fire, "size_xml", true)
            print(fire.size_xml)

            -- Put it back: the override is global to the class, not to this Fire.
            setscriptable(fire, "size_xml", false)
            """));
    }

    [Fact]
    public void SetScriptableReturnsThePreviousState()
    {
        // Put the property into a known state first: setscriptable patches the class
        // descriptor, so an override another test in this class left behind would
        // otherwise decide the first answer.
        Assert.Equal("false true", fixture.Single("""
            local fire = Instance.new("Fire")
            setscriptable(fire, "heat_xml", false)
            print(setscriptable(fire, "heat_xml", true), setscriptable(fire, "heat_xml", false))
            """));
    }

    /// <summary>
    /// Turning it off makes an ordinary property fail the way an unscriptable one does.
    /// </summary>
    [Fact]
    public void SetScriptableCanHideAnOrdinaryProperty()
    {
        string error = fixture.Error("""
            local fire = Instance.new("Fire")
            setscriptable(fire, "Heat", false)
            return fire.Heat
            """);

        Assert.Contains("not a valid member", error);
    }

    // ------------------------------------------------------ thread identity

    [Fact]
    public void ThreadIdentityIsReportedAndCanBeSet()
    {
        Assert.Equal("8 3", fixture.Single("""
            local before = getthreadidentity()
            setthreadidentity(3)
            print(before, getthreadidentity())
            """));
    }

    /// <summary>
    /// Identity is per thread, which is what the documented example turns on.
    /// </summary>
    [Fact]
    public void ThreadIdentityIsPerThread()
    {
        // task.spawn resumes the new thread immediately, so both identities are read
        // while both threads are live. task.defer would not run until the chunk returned.
        Assert.Equal(["2", "3"], fixture.Output("""
            setthreadidentity(3)

            task.spawn(function()
                setthreadidentity(2)
                print(getthreadidentity())
            end)

            print(getthreadidentity())
            """));
    }

    /// <summary>
    /// Setting an identity is recorded as an approximation, because nothing enforces it.
    /// </summary>
    [Fact]
    public void SettingThreadIdentityIsReportedAsNotEnforced()
    {
        // Its own emulator: the note is raised once per run, and another test in this
        // class will already have spent the shared fixture's.
        using var isolated = new EmulatorFixture();
        isolated.Run("setthreadidentity(2)");

        Assert.Contains(
            isolated.Diagnostics,
            entry => entry.Text.Contains("setthreadidentity") && entry.Text.Contains("nothing is gated"));
    }

    // ------------------------------------------------------ property defaults

    /// <summary>
    /// An ordinary property read falls back to Roblox's recorded default instead of
    /// raising. These are the database's values, not numbers chosen here.
    /// </summary>
    [Fact]
    public void OrdinaryPropertiesReadBackTheirRobloxDefaults()
    {
        Assert.Equal("0 4, 1.2, 2 Enum.Material.Plastic true false", fixture.Single("""
            local part = Instance.new("Part")
            print(part.Transparency, tostring(part.Size), tostring(part.Material),
                  part.CanCollide, part.Anchored)
            """));
    }

    /// <summary>A write still wins over the default.</summary>
    [Fact]
    public void AnAssignedPropertyBeatsTheDefault()
    {
        Assert.Equal("0 0.5", fixture.Single("""
            local part = Instance.new("Part")
            local before = part.Transparency
            part.Transparency = 0.5
            print(before, part.Transparency)
            """));
    }

    /// <summary>
    /// A default that is a CFrame is built with the rotation in the right order.
    /// </summary>
    /// <remarks>
    /// <c>Camera.CFrame</c> is one of only two non-identity CFrame defaults in the
    /// database, which makes it the only thing in the file that can catch a transposed
    /// rotation - an identity matrix is symmetric and would pass either way. It is the
    /// Studio camera at (0, 20, 20) looking at the origin, so the look vector has to come
    /// back pointing down and inward.
    /// </remarks>
    [Fact]
    public void ACFrameDefaultIsNotTransposed()
    {
        Assert.Equal("0, 20, 20 1, -0, 0 0, 0.707107, -0.707107 0, -0.707107, -0.707107",
            fixture.Single("""
                local frame = Instance.new("Camera").CFrame
                print(tostring(frame.Position), tostring(frame.RightVector),
                      tostring(frame.UpVector), tostring(frame.LookVector))
                """));
    }

    /// <summary>
    /// A hidden property stays hidden. Defaults must not become a back door around the
    /// reflection globals.
    /// </summary>
    [Fact]
    public void DefaultsDoNotExposeHiddenProperties()
    {
        Assert.Contains(
            "not a valid member of Fire",
            fixture.Error("print(Instance.new('Fire').size_xml)"));

        // Custom scriptability is reachable only indirectly, so not by indexing either.
        Assert.Contains(
            "not a valid member of Part",
            fixture.Error("print(Instance.new('Part').Tags)"));

        // And a member Roblox genuinely does not define still says so.
        Assert.Contains(
            "not a valid member of Part",
            fixture.Error("print(Instance.new('Part').NotAProperty)"));
    }

    /// <summary>
    /// A default the emulator cannot convert raises and names the property, rather than
    /// reporting the property as absent.
    /// </summary>
    [Fact]
    public void AnUnconvertibleDefaultRaisesNamingTheProperty()
    {
        // Attributes is one of the encodings with no conversion, and is reached through
        // reflection because nothing indexes it. This was Beam.Transparency until
        // NumberSequence gained one, and ImageLabel.SliceCenter until Rect did.
        string error = fixture.Error("print(gethiddenproperty(Instance.new('Part'), 'Attributes'))");

        Assert.Contains("Attributes", error);
        Assert.Contains("cannot yet turn into a Luau value", error);
    }

    // ------------------------------------------------- the value-type defaults

    /// <summary>
    /// The encodings that used to raise now build the value type they name. Every one of
    /// these properties raised "cannot yet turn into a Luau value" before.
    /// </summary>
    [Fact]
    public void ARectDefaultReadsBackAsARect()
    {
        Assert.Equal("Rect 0 0 0 0 0 0", fixture.Single("""
            local rect = Instance.new("ImageLabel").SliceCenter
            print(typeof(rect), rect.Min.X, rect.Min.Y, rect.Max.X, rect.Max.Y,
                  rect.Width, rect.Height)
            """));
    }

    [Fact]
    public void AFontDefaultReadsBackAsAFont()
    {
        // TextLabel's own default: the legacy Arial family, Regular, Normal. The weight
        // and style arrive as names and have to come back as the real enum items.
        Assert.Equal("Font rbxasset://fonts/families/LegacyArial.json Regular Normal false", fixture.Single("""
            local font = Instance.new("TextLabel").FontFace
            print(typeof(font), font.Family, font.Weight.Name, font.Style.Name, font.Bold)
            """));
    }

    [Fact]
    public void AFontsBoldFlagFollowsItsWeight()
    {
        // "Becomes true if the weight is Enum.FontWeight.SemiBold or thicker." This expected
        // Bold as the threshold until the datatype audit read the Weight property's text.
        Assert.Equal("false true true true", fixture.Single("""
            local function bold(weight) return Font.new("rbxasset://x.json", weight).Bold end
            print(bold(Enum.FontWeight.Regular), bold(Enum.FontWeight.SemiBold),
                  bold(Enum.FontWeight.Bold), bold(Enum.FontWeight.Heavy))
            """));
    }

    [Fact]
    public void AnAxesDefaultReadsBackAsAxesWithItsFaces()
    {
        // ArcHandles defaults to all three axes, and an axis carries both of its faces.
        Assert.Equal("Axes true true true true true true", fixture.Single("""
            local axes = Instance.new("ArcHandles").Axes
            print(typeof(axes), axes.X, axes.Y, axes.Z, axes.Top, axes.Left, axes.Back)
            """));
    }

    [Fact]
    public void AFacesDefaultReadsBackAsFaces()
    {
        Assert.Equal("Faces true true true true true true", fixture.Single("""
            local faces = Instance.new("Handles").Faces
            print(typeof(faces), faces.Top, faces.Bottom, faces.Left, faces.Right,
                  faces.Front, faces.Back)
            """));
    }

    [Fact]
    public void AnAxesBuiltFromFacesAgreesWithOneBuiltFromAxes()
    {
        Assert.Equal("true true false", fixture.Single("""
            local fromFaces = Axes.new(Enum.NormalId.Top)
            print(fromFaces == Axes.new(Enum.Axis.Y), fromFaces.Bottom, fromFaces.X)
            """));
    }

    [Fact]
    public void ARayDefaultReadsBackAsARay()
    {
        Assert.Equal("Ray 0, 0, 0 0, 0, 0", fixture.Single("""
            local ray = Instance.new("RayValue").Value
            print(typeof(ray), tostring(ray.Origin), tostring(ray.Direction))
            """));
    }

    [Fact]
    public void AContentIdDefaultReadsBackAsAString()
    {
        Assert.Equal("string  0", fixture.Single("""
            local texture = Instance.new("FloorWire").Texture
            print(typeof(texture), texture, #texture)
            """));
    }

    [Fact]
    public void AVector3int16DefaultReadsBackThroughReflection()
    {
        // Not scriptable by indexing, so reflection is the only way to it.
        Assert.Equal("Vector3int16 0 0 0 true", fixture.Single("""
            local extents, hidden = gethiddenproperty(Instance.new("TerrainRegion"), "ExtentsMax")
            print(typeof(extents), extents.X, extents.Y, extents.Z, hidden)
            """));
    }

    [Fact]
    public void AnEmptyOptionalCFrameReadsAsNil()
    {
        // The one encoding where nil is the value rather than a failure to produce one: a
        // Model with no pivot set holds no CFrame.
        Assert.Equal("nil", fixture.Single("""
            print(typeof((gethiddenproperty(Instance.new("Model"), "WorldPivotData"))))
            """));
    }

    [Fact]
    public void AnUnsetPhysicalPropertiesReadsAsNil()
    {
        Assert.Equal("nil", fixture.Single("""
            print(typeof((gethiddenproperty(Instance.new("Part"), "CustomPhysicalProperties"))))
            """));
    }

    [Fact]
    public void ANetAssetRefDefaultReadsBackAsAString()
    {
        Assert.Equal("string 0", fixture.Single("""
            local holder = gethiddenproperty(Instance.new("UnionOperation"), "SolidMeshHolder")
            print(typeof(holder), #holder)
            """));
    }

    [Fact]
    public void MaterialColorsSaysItHasNoValueTypeRatherThanNotBeingConverted()
    {
        // Roblox reaches this one through Terrain:GetMaterialColor; there is no value a
        // script could have been handed, which is a different thing from an encoding
        // this emulator has not got round to.
        string error = fixture.Error("print(gethiddenproperty(Instance.new('Terrain'), 'MaterialColors'))");

        Assert.Contains("MaterialColors", error);
        Assert.Contains("through its own methods rather than as a value type", error);
    }

    [Fact]
    public void PhysicalPropertiesAndFontRefuseTheConstructorsTheyCannotAnswer()
    {
        // The material physics figures are published nowhere this emulator reads, and
        // Roblox's Enum.Font table leaves Arial out. Neither invents an answer.
        Assert.Equal("false true false true", fixture.Single("""
            local okMaterial, materialErr = pcall(PhysicalProperties.new, Enum.Material.Plastic)
            local okFont, fontErr = pcall(Font.fromEnum, Enum.Font.Arial)
            print(okMaterial, materialErr:find("not implemented") ~= nil,
                  okFont, fontErr:find("not implemented") ~= nil)
            """));
    }

    [Fact]
    public void PhysicalPropertiesCarriesTheWeightsRobloxDefaults()
    {
        Assert.Equal("PhysicalProperties 0.7 0.3 0.5 1 1 1", fixture.Single("""
            local props = PhysicalProperties.new(0.7, 0.3, 0.5)
            print(typeof(props), props.Density, props.Friction, props.Elasticity,
                  props.FrictionWeight, props.ElasticityWeight, props.AcousticAbsorption)
            """));
    }

    /// <summary>
    /// The sequence defaults build real sequences, keypoints and all, rather than
    /// raising. Beam carries both: Transparency is 0.5 flat and Color is white.
    /// </summary>
    [Fact]
    public void TheSequenceDefaultsReadBackAsSequences()
    {
        Assert.Equal("2 0 0.5 0 1 0.5 2 0 1, 1, 1 1 1, 1, 1", fixture.Single("""
            local beam = Instance.new("Beam")

            local transparency = beam.Transparency.Keypoints
            local colour = beam.Color.Keypoints

            print(#transparency,
                  transparency[1].Time, transparency[1].Value, transparency[1].Envelope,
                  transparency[2].Time, transparency[2].Value,
                  #colour,
                  colour[1].Time, tostring(colour[1].Value),
                  colour[2].Time, tostring(colour[2].Value))
            """));
    }

    /// <summary>
    /// A sequence default is the same kind of value a script builds itself, which is what
    /// makes it usable: the keypoint array constructor has to accept it back.
    /// </summary>
    [Fact]
    public void ASequenceDefaultIsTheSameShapeAsAScriptBuiltOne()
    {
        Assert.Equal("true true", fixture.Single("""
            local beam = Instance.new("Beam")

            local rebuilt = NumberSequence.new(beam.Transparency.Keypoints)
            local colours = ColorSequence.new({
                ColorSequenceKeypoint.new(0, Color3.new(1, 0, 0)),
                ColorSequenceKeypoint.new(1, Color3.new(0, 0, 1)),
            })

            print(#rebuilt.Keypoints == 2, #colours.Keypoints == 2)
            """));
    }

    // -------------------------------------------------- enum-valued properties

    /// <summary>
    /// A hidden property whose type is an enum reads back as an EnumItem, not a number.
    /// </summary>
    /// <remarks>
    /// This could not work while the emulator modelled 34 enums by hand: <c>FormFactor</c>
    /// was not one of them, so there was no item to return. It is the narrowest proof that
    /// the enum migration reaches the reflection getters, and <c>Brick</c> is the
    /// database's own default for the property rather than a value chosen here.
    /// </remarks>
    [Fact]
    public void AHiddenEnumPropertyReadsBackAsAnEnumItem()
    {
        using var isolated = new EmulatorFixture();

        Assert.Equal("Enum.FormFactor.Brick Enum.FormFactor.Brick", isolated.Single("""
            local part = Instance.new("Part")
            local hidden = gethiddenproperty(part, "formFactorRaw")

            setscriptable(part, "formFactorRaw", true)
            print(tostring(hidden), tostring(Instance.new("Part").formFactorRaw))
            """));
    }
}
