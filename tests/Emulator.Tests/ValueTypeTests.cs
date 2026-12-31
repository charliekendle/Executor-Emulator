using System.Globalization;
using System.Numerics;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The older value types against Roblox's datatype pages: CFrame, the vectors, Color3,
/// BrickColor, Random, Font and the small ones.
/// </summary>
/// <remarks>
/// Written from the 2026-12-27 datatype audit. Expected values are the pages' own worked
/// examples and stated rules, or are worked out independently here. Nothing was compared
/// with a live Roblox client.
/// </remarks>
public sealed class ValueTypeTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    private const string Helpers = """
        local r = math.rad
        local function near(a, b) return math.abs(a - b) < 1e-9 end
        local function same(a, b)
            local x, y = { a:GetComponents() }, { b:GetComponents() }
            for i = 1, 12 do if not near(x[i], y[i]) then return false end end
            return true
        end
        local function degrees(...)
            local out = {}
            for i, v in { ... } do out[i] = string.format("%.2f", math.deg(v)) end
            return table.concat(out, " ")
        end

        """;

    private void Prints(string expected, string expression) =>
        Assert.Equal(expected, fixture.Single($"{Helpers}print({expression})"));

    private void Raises(string expected, string source)
    {
        string error = fixture.Error(source);
        Assert.Contains(expected, error);

        // Blamed on the script's own line, not on the prelude's.
        Assert.DoesNotContain("RobloxPrelude", error);
    }

    // ------------------------------------------------------------ CFrame rotation

    [Theory]
    [InlineData("CFrame.fromEulerAnglesYXZ(r(30), r(45), r(60)):ToOrientation()")]
    [InlineData("CFrame.fromEulerAnglesYXZ(r(30), r(45), r(60)):ToEulerAnglesYXZ()")]
    [InlineData("CFrame.fromOrientation(r(30), r(45), r(60)):ToEulerAngles(Enum.RotationOrder.YXZ)")]
    [InlineData("CFrame.fromEulerAngles(r(30), r(45), r(60)):ToEulerAngles()")]
    public void EulerAnglesComeBackOutInTheOrderTheyWentIn(string expression) =>
        Prints("30.00 45.00 60.00", $"degrees({expression})");

    [Fact]
    public void EveryRotationOrderMultipliesInItsOwnOrderAndRoundTrips()
    {
        // The product is written out here from single-axis rotations, as the page does, so
        // the constructor is not being compared with itself. The last two angles put the middle
        // rotation at 90 degrees, where the angles are not unique but the rotation still is.
        Assert.Equal("6 true true", fixture.Single(Helpers + """
            local orders = Enum.RotationOrder:GetEnumItems()
            local built, returned = true, true
            for _, order in orders do
                for _, a in { {30, 45, 60}, {-100, 20, 170}, {5, -80, -5}, {90, 90, 90}, {-90, -90, 40} } do
                    local x, y, z = r(a[1]), r(a[2]), r(a[3])
                    local single = { X = CFrame.Angles(x, 0, 0), Y = CFrame.Angles(0, y, 0), Z = CFrame.Angles(0, 0, z) }
                    local n = order.Name
                    local expected = single[n:sub(1, 1)] * single[n:sub(2, 2)] * single[n:sub(3, 3)]
                    local cf = CFrame.fromEulerAngles(x, y, z, order)
                    built = built and same(cf, expected)
                    local ex, ey, ez = cf:ToEulerAngles(order)
                    returned = returned and cf:FuzzyEq(CFrame.fromEulerAngles(ex, ey, ez, order), 1e-3)
                end
            end
            print(#orders, built, returned)
            """));
    }

    [Fact]
    public void LerpTurnsAtAConstantSpeed()
    {
        // The angles are read by hand from the matrix, so this does not lean on the members
        // that were missing.
        Assert.Equal("22.50 90.00", fixture.Single(Helpers + """
            local quarter = CFrame.identity:Lerp(CFrame.Angles(0, r(90), 0), 0.25)
            local half = CFrame.identity:Lerp(CFrame.Angles(0, r(180), 0), 0.5)
            print(degrees(math.acos(quarter.LookVector:Dot(-Vector3.zAxis)), math.acos(half.LookVector:Dot(-Vector3.zAxis))))
            """));
    }

    [Fact]
    public void LerpAgreesWithAnIndependentSlerp()
    {
        Quaternion from = Quaternion.CreateFromYawPitchRoll(0.4f, -0.9f, 0.2f);
        Quaternion to = Quaternion.CreateFromYawPitchRoll(-2.1f, 0.5f, 1.3f);

        foreach (float alpha in new[] { 0.1f, 0.5f, 0.8f })
        {
            Vector3 expected = Vector3.Transform(new Vector3(1, 2, 3), Quaternion.Slerp(from, to, alpha));

            string[] actual = fixture.Single(FormattableString.Invariant($"""
                local a = CFrame.new(0, 0, 0, {from.X}, {from.Y}, {from.Z}, {from.W})
                local b = CFrame.new(0, 0, 0, {to.X}, {to.Y}, {to.Z}, {to.W})
                local v = a:Lerp(b, {alpha}) * Vector3.new(1, 2, 3)
                print(v.X, v.Y, v.Z)
                """)).Split(' ');

            Assert.Equal(expected.X, float.Parse(actual[0], CultureInfo.InvariantCulture), 1e-4);
            Assert.Equal(expected.Y, float.Parse(actual[1], CultureInfo.InvariantCulture), 1e-4);
            Assert.Equal(expected.Z, float.Parse(actual[2], CultureInfo.InvariantCulture), 1e-4);
        }
    }

    [Fact]
    public void LerpIsExactAtBothEndsAndMovesThePositionLinearly()
    {
        Assert.Equal("true true 2.5, 5, 7.5", fixture.Single("""
            local a = CFrame.Angles(0.3, 0.2, 0.1)
            local b = CFrame.new(10, 20, 30) * CFrame.Angles(math.pi, 0, 0)
            print(a:Lerp(b, 0) == a, a:lerp(b, 1) == b, a:Lerp(b, 0.25).Position)
            """));
    }

    [Theory]
    [InlineData("0, 1, 0", 90)]
    [InlineData("1, 0, 0", 180)]
    [InlineData("0, 1, 0", 180)]
    [InlineData("0, 0, 1", 180)]
    [InlineData("0, 0, 1", 0.001)]
    public void ToAxisAngleInvertsFromAxisAngle(string axis, double angle) =>
        Assert.Equal("true true", fixture.Single(Helpers + FormattableString.Invariant($"""
            local axis, angle = CFrame.fromAxisAngle(Vector3.new({axis}), r({angle})):ToAxisAngle()
            print(axis:FuzzyEq(Vector3.new({axis}), 1e-6), math.abs(angle - r({angle})) < 1e-6)
            """)));

    [Fact]
    public void NoRotationStillHasAUnitAxis() =>
        Prints("1 0", "(function() local axis, angle = CFrame.new(1, 2, 3):toAxisAngle() return axis.Magnitude, angle end)()");

    [Fact]
    public void AngleBetweenIgnoresPosition() =>
        Prints("150.00", "degrees(CFrame.new(9, 9, 9):AngleBetween(CFrame.Angles(0, r(210), 0)))");

    [Fact]
    public void FuzzyEqLooksAtBothPositionAndRotation() =>
        Prints("true false false true", """
            CFrame.identity:FuzzyEq(CFrame.new(1e-6, 0, 0)),
            CFrame.identity:FuzzyEq(CFrame.new(1e-3, 0, 0)),
            CFrame.identity:FuzzyEq(CFrame.Angles(0, 0.01, 0)),
            CFrame.identity:FuzzyEq(CFrame.Angles(0, 0.01, 0), 0.02)
            """);

    [Fact]
    public void OrthonormalizeMakesARotationOutOfADriftedMatrix()
    {
        Assert.Equal("1, 2, 3 true true", fixture.Single((Helpers + """
            local cf = CFrame.new(1, 2, 3, 1.1, 0.1, 0, 0, 0.9, 0.05, 0.02, 0, 1.2):Orthonormalize()
            print(cf.Position,
                near(cf.XVector.Magnitude, 1) and near(cf.YVector.Magnitude, 1) and near(cf.ZVector.Magnitude, 1),
                near(cf.XVector:Dot(cf.YVector), 0) and near(cf.XVector:Cross(cf.YVector):Dot(cf.ZVector), 1))
            """).Replace("< 1e-9", "< 1e-6")));
    }

    [Theory]
    [InlineData("0, 1, 0", "1, 0, 0")] // The page's example.
    [InlineData("0, 3, 0", "0, 5, 0")]
    [InlineData("1, 2, 3", "-1, -2, -3")]
    [InlineData("1, 0, 0", "-1, 0, 0")]
    [InlineData("1, 2, 3", "-4, 0, 2")]
    public void FromRotationBetweenVectorsTakesTheShortestArc(string from, string to)
    {
        Assert.Equal("true true 0, 0, 0", fixture.Single(Helpers + $$"""
            local from, to = Vector3.new({{from}}), Vector3.new({{to}})
            local cf = CFrame.fromRotationBetweenVectors(from, to)
            print((cf * from.Unit):FuzzyEq(to.Unit, 1e-6),
                math.abs(cf:AngleBetween(CFrame.identity) - from:Angle(to)) < 1e-6, cf.Position)
            """));
    }

    [Fact]
    public void LookAlongFacesTheDirection() =>
        Prints("5, 0, 0 true true", """
            CFrame.lookAlong(Vector3.new(5, 0, 0), Vector3.new(0, 0, 7)).Position,
            CFrame.lookAlong(Vector3.new(5, 0, 0), Vector3.new(1, 2, 3)).LookVector:FuzzyEq(Vector3.new(1, 2, 3).Unit),
            CFrame.lookAlong(Vector3.zero, Vector3.xAxis, Vector3.zAxis).UpVector:FuzzyEq(Vector3.zAxis)
            """);

    [Fact]
    public void FromMatrixNormalisesTheAxisItWorksOut() =>
        Prints("0, 0, 1", "CFrame.fromMatrix(Vector3.zero, Vector3.xAxis * 2, Vector3.yAxis).ZVector");

    // ------------------------------------------------------------ CFrame spaces

    [Theory]
    [InlineData("ToWorldSpace", "CFrame.new(0, 2, 0), CFrame.new(1, 0, 0)", "5, 12, 0 6, 10, 0")]
    [InlineData("ToObjectSpace", "CFrame.new(5, 12, 0), CFrame.new(6, 10, 0)", "0, 2, 0 1, 0, 0")]
    [InlineData("PointToWorldSpace", "Vector3.new(0, 4, 0), Vector3.one", "5, 14, 0 6, 11, 1")]
    [InlineData("PointToObjectSpace", "Vector3.new(5, 14, 0), Vector3.zero", "0, 4, 0 -5, -10, 0")]
    [InlineData("VectorToWorldSpace", "Vector3.new(0, 4, 0), Vector3.one", "0, 4, 0 1, 1, 1")]
    [InlineData("VectorToObjectSpace", "Vector3.new(0, 4, 0), Vector3.one", "0, 4, 0 1, 1, 1")]
    public void TheSpaceMethodsTakeAndReturnTuples(string method, string arguments, string expected)
    {
        Assert.Equal(expected, fixture.Single($$"""
            local out = { CFrame.new(5, 10, 0):{{method}}({{arguments}}) }
            for i, v in out do out[i] = tostring(typeof(v) == "CFrame" and v.Position or v) end
            print(table.concat(out, " "))
            """));
    }

    [Fact]
    public void PointToWorldSpaceWithNoPointIsThePosition() =>
        Prints("5, 10, 0", "CFrame.new(5, 10, 0):PointToWorldSpace()");

    [Fact]
    public void VectorToWorldSpaceRotatesAndDoesNotTranslate() =>
        Prints("true true", """
            (CFrame.new(5, 5, 5) * CFrame.Angles(0, r(90), 0)):vectorToWorldSpace(Vector3.xAxis):FuzzyEq(-Vector3.zAxis),
            (CFrame.new(5, 5, 5) * CFrame.Angles(0, r(90), 0)):vectorToObjectSpace(-Vector3.zAxis):FuzzyEq(Vector3.xAxis)
            """);

    [Fact]
    public void TheLowercaseCFrameNamesAreTheSameMembers()
    {
        Assert.Equal("1 2 3 true true true true", fixture.Single("""
            local cf = CFrame.new(1, 2, 3) * CFrame.Angles(0.1, 0.2, 0.3)
            local all = true
            for _, name in { "Inverse", "Lerp", "PointToObjectSpace", "PointToWorldSpace", "ToAxisAngle",
                "ToEulerAngles", "ToEulerAnglesXYZ", "ToEulerAnglesYXZ", "ToObjectSpace", "ToOrientation",
                "ToWorldSpace", "VectorToObjectSpace", "VectorToWorldSpace" } do
                local lower = name:sub(1, 1):lower() .. name:sub(2)
                all = all and cf[lower] ~= nil and cf[lower] == cf[name]
            end
            print(cf.x, cf.y, cf.z, cf.lookVector == cf.LookVector, cf.rightVector == cf.RightVector,
                cf.upVector == cf.UpVector, all)
            """));
    }

    [Theory]
    [InlineData("CFrame.new('x')", "invalid argument #1 to 'new' (number expected, got string)")]
    [InlineData("CFrame.new(1, 2, {})", "invalid argument #3 to 'new' (number expected, got table)")]
    [InlineData("CFrame.new(Vector3.zero, 5)", "invalid argument #2 to 'new' (Vector3 expected, got number)")]
    [InlineData("CFrame.fromEulerAngles(0, 0, 0, Enum.Axis.X)", "Enum.RotationOrder item expected, got EnumItem")]
    public void CFrameRefusesWhatIsNotAComponent(string source, string expected) => Raises(expected, source);

    /// <summary>
    /// An operator a value type lacks fails naming the type, as on a client's userdata, and
    /// not as "table". Luraph v15.2 reads the text of a `Vector2 // x` error.
    /// </summary>
    [Fact]
    public void AMissingOperatorNamesTheTypeAsAUserdataWould()
    {
        (string Source, string Expected)[] cases =
        [
            ("return UDim.new() // UDim.new()", "Test:1: attempt to perform arithmetic (idiv) on UDim"),
            ("return CFrame.new() // 2", "Test:1: attempt to perform arithmetic (idiv) on CFrame and number"),
            ("return 2 % Color3.new()", "Test:1: attempt to perform arithmetic (mod) on number and Color3"),
            ("return CFrame.new() // Vector3.one", "Test:1: attempt to perform arithmetic (idiv) on CFrame and Vector3"),
            ("return Vector2.one < Vector2.one", "Test:1: attempt to compare Vector2 < Vector2"),
            ("return Vector2.one .. 'x'", "Test:1: attempt to concatenate Vector2 with string"),
            ("return #Vector2.one", "Test:1: attempt to get length of a Vector2 value"),
            ("return Vector2.one()", "Test:1: attempt to call a Vector2 value"),
        ];

        foreach ((string source, string expected) in cases)
            Assert.Equal(expected, fixture.Error(source));
    }

    [Fact]
    public void ANumericStringBecomesANumberInACFrame() =>
        Prints("number 7", "type(CFrame.new('5', 0, 0).X), CFrame.new('5', 0, 0).X + 2");

    // ------------------------------------------------------------ vectors

    [Theory]
    [InlineData("Vector3.new(1, 2, 3):Max(Vector3.new(0, 5, 0), Vector3.new(0, 0, 9))", "1, 5, 9")]
    [InlineData("Vector3.new(1, 2, 3):Min(Vector3.new(0, 5, 5), Vector3.new(5, 5, -9))", "0, 2, -9")]
    [InlineData("Vector3.max(Vector3.new(1, 2, 3), Vector3.new(3, 2, 1))", "3, 2, 3")]
    [InlineData("Vector3.min(Vector3.new(1, 2, 3), Vector3.new(3, 2, 1))", "1, 2, 1")]
    [InlineData("Vector3.new(7, -7, 9) // 2", "3, -4, 4")]
    [InlineData("Vector3.new(7, -7, 9) // Vector3.new(2, 2, -2)", "3, -4, -5")]
    [InlineData("9 // Vector3.new(2, 4, -2)", "4, 2, -5")]
    [InlineData("Vector3.zero:lerp(Vector3.one, 2)", "2, 2, 2")]
    [InlineData("Vector3.fromNormalId(Enum.NormalId.Front), Vector3.fromAxis(Enum.Axis.Y)", "0, 0, -1 0, 1, 0")]
    [InlineData("Vector3.new(1, 2, 3).x, Vector3.new(1, 2, 3).y, Vector3.new(1, 2, 3).z", "1 2 3")]
    [InlineData("Vector3.new(0, 3, 4).magnitude, Vector3.new(0, 0, 4).unit", "5 0, 0, 1")]
    [InlineData("Vector2.new(-2, 4):Abs(), Vector2.new(-2.6, 5.1):Ceil(), Vector2.new(-2.6, 5.1):Floor()", "2, 4 -2, 6 -3, 5")]
    [InlineData("Vector2.new(-2.6, 5.1):Sign(), Vector2.new(1, 2):Cross(Vector2.new(3, 4))", "-1, 1 -2")]
    [InlineData("Vector2.new(1, 5):Max(Vector2.new(3, 0), Vector2.new(0, 9)), Vector2.new(1, 5):Min(Vector2.new(3, 0))", "3, 9 1, 0")]
    [InlineData("Vector2.max(Vector2.new(1, 5), Vector2.new(3, 0)), Vector2.min(Vector2.new(1, 5), Vector2.new(3, 0))", "3, 5 1, 0")]
    [InlineData("Vector2.zero:lerp(Vector2.one, 0.5), Vector2.new(3, 4).magnitude, Vector2.new(0, 4).unit", "0.5, 0.5 5 0, 1")]
    [InlineData("Vector2.new(1, 2).x, Vector2.new(1, 2).y", "1 2")]
    [InlineData("Vector2.new(7, -7) // Vector2.new(2, 2), Vector2.new(7, 9) // 4, 9 // Vector2.new(2, 4)", "3, -4 1, 2 4, 2")]
    public void VectorMembersAnswerAsDocumented(string expression, string expected) => Prints(expected, expression);

    [Fact]
    public void AVector3AngleIsSignedOnlyWithAnAxis() =>
        Prints("90.00 90.00 -90.00 180.00", """
            degrees(Vector3.zAxis:Angle(Vector3.xAxis * 5), Vector3.zAxis:Angle(Vector3.xAxis, Vector3.yAxis),
                Vector3.xAxis:Angle(Vector3.zAxis, Vector3.yAxis), Vector3.xAxis:Angle(-Vector3.xAxis))
            """);

    [Fact]
    public void AVector2AngleIsSignedOnlyWhenAsked() =>
        Prints("90.00 -90.00 90.00", """
            degrees(Vector2.yAxis:Angle(Vector2.xAxis), Vector2.yAxis:Angle(Vector2.xAxis, true),
                Vector2.xAxis:Angle(Vector2.yAxis, true))
            """);

    [Fact]
    public void Vector3FuzzyEqScalesWithTheComponentAndVector2sDoesNot() =>
        Prints("true false true false true", """
            Vector3.new(1e6, 0, 0):FuzzyEq(Vector3.new(1e6 + 1, 0, 0)),
            Vector3.new(1, 0, 0):FuzzyEq(Vector3.new(1.001, 0, 0)),
            Vector3.zero:isClose(Vector3.new(1e-6, 0, 0)),
            Vector2.new(1e6, 0):FuzzyEq(Vector2.new(1e6 + 1, 0)),
            Vector2.zero:FuzzyEq(Vector2.new(0.05, 0), 0.1)
            """);

    [Theory]
    [InlineData("Vector3.FromNormalId(Enum.KeyCode.A)", "Enum.NormalId item expected, got Enum.KeyCode.A")]
    [InlineData("Vector3.FromAxis(Enum.KeyCode.X)", "Enum.Axis item expected, got Enum.KeyCode.X")]
    [InlineData("Vector3.FromNormalId(1)", "Enum.NormalId item expected, got number")]
    [InlineData("Vector2.zero:FuzzyEq(Vector2.zero, 0.2)", "no greater than 0.1")]
    public void VectorsRefuseWhatIsOutOfRange(string source, string expected) => Raises(expected, source);

    // ------------------------------------------------------------ Color3

    [Theory]
    [InlineData("Color3.new(1, 0.5, 0.25).r, Color3.new(1, 0.5, 0.25).g, Color3.new(1, 0.5, 0.25).b", "1 0.5 0.25")]
    [InlineData("Color3.new():lerp(Color3.new(1, 1, 1), 0.5)", "0.5, 0.5, 0.5")]
    [InlineData("Color3.new(1, 1, 1):GetLuminance(), Color3.new():GetLuminance(), Color3.new(5, -1, 0):GetLuminance()", "1 0 0.2126")]
    [InlineData("string.format('%.4f', Color3.new(0.5, 0.5, 0.5):GetLuminance())", "0.2140")]
    [InlineData("Color3.new():GetContrastRatio(Color3.new(1, 1, 1)), Color3.new(1, 1, 1):GetContrastRatio(Color3.new())", "21 21")]
    [InlineData("Color3.new(1, 1, 0):GetContrastingColor(), Color3.new(0, 0, 0.5):GetContrastingColor()", "0, 0, 0 1, 1, 1")]
    [InlineData("Color3.new():GetContrastingColor(Color3.new(0.1, 0, 0), Color3.new(0, 1, 0), Color3.new(0, 0, 1))", "0, 1, 0")]
    public void Color3MembersAnswerAsDocumented(string expression, string expected) => Prints(expected, expression);

    [Theory]
    [InlineData("zzz")]
    [InlineData("#12345")]
    [InlineData("")]
    [InlineData("0x1234")]
    public void FromHexRefusesWhatIsNotAHexColour(string hex) =>
        Raises("three or six hexadecimal digits", $"Color3.fromHex('{hex}')");

    // ------------------------------------------------------------ UDim

    [Fact]
    public void AnOffsetIsAnInteger() =>
        Prints("1 -1 2 3", "UDim.new(0, 1.7).Offset, UDim.new(0, -1.7).Offset, UDim2.new(0, 2.9, 0, 3.1).X.Offset, UDim2.new(0, 2.9, 0, 3.1).Y.Offset");

    [Fact]
    public void UDim2NamesItsAxesWidthAndHeightToo() =>
        Prints("true true {0.5, 5}, {0.5, 5}", """
            UDim2.new(1, 2, 3, 4).Width == UDim.new(1, 2), UDim2.new(1, 2, 3, 4).Height == UDim.new(3, 4),
            UDim2.new():lerp(UDim2.new(1, 10, 1, 10), 0.5)
            """);

    [Fact]
    public void ATweenedOffsetStaysWholeAndReachesItsGoal()
    {
        // Back's curve ends a rounding error away from 1, which truncating would turn into a
        // missing pixel.
        Assert.Equal("true 100 100", fixture.Single("""
            local frame = Instance.new("Frame")
            frame.Size = UDim2.new(0, 0, 0, 0)
            local whole = true
            frame.Changed:Connect(function() whole = whole and frame.Size.X.Offset % 1 == 0 end)
            for _, direction in { "In", "Out", "InOut" } do
                frame.Size = UDim2.new(0, 0, 0, 0)
                game:GetService("TweenService"):Create(frame,
                    TweenInfo.new(0.05, Enum.EasingStyle.Back, Enum.EasingDirection[direction]),
                    { Size = UDim2.fromOffset(100, 100) }):Play()
                task.wait(0.15)
                if frame.Size.X.Offset ~= 100 then whole = direction end
            end
            print(whole, frame.Size.X.Offset, frame.Size.Y.Offset)
            """));
    }

    // ------------------------------------------------------------ BrickColor

    [Theory]
    [InlineData("BrickColor.new('Really red').Number, BrickColor.new('Really red').Color", "1004 1, 0, 0")]
    [InlineData("BrickColor.new(21).Name, BrickColor.new(21).name, BrickColor.new(21).number", "Bright red Bright red 21")]
    [InlineData("BrickColor.new('Nope').Name, BrickColor.new(4).Number", "Medium stone grey 194")]
    [InlineData("BrickColor.new(Color3.new(1, 0, 0)), BrickColor.new(1, 0, 0), BrickColor.New(0.99, 0.01, 0)", "Really red Really red Really red")]
    [InlineData("BrickColor.new('Black') == BrickColor.new(26), BrickColor.new('Black') == BrickColor.new(1)", "true false")]
    [InlineData("BrickColor.new(1004).r, BrickColor.new(1004).g, BrickColor.new(1004).b", "1 0 0")]
    [InlineData("BrickColor.White(), BrickColor.Gray(), BrickColor.DarkGray(), BrickColor.Black()", "White Medium stone grey Dark stone grey Black")]
    [InlineData("BrickColor.Red(), BrickColor.Yellow(), BrickColor.Green(), BrickColor.Blue()", "Bright red Bright yellow Dark green Bright blue")]
    [InlineData("BrickColor.palette(87), BrickColor.palette(123)", "White Medium stone grey")]
    [InlineData("BrickColor.new('Gold').Number, BrickColor.new('Deep orange').Number", "333 1005")]
    public void BrickColorsComeFromRobloxsTable(string expression, string expected) => Prints(expected, expression);

    [Fact]
    public void TheWholePaletteIsThereAndEveryColourIsItsOwnClosestMatch()
    {
        Assert.Equal("128 208 true", fixture.Single("""
            local palette, count, closest = {}, 0, true
            for i = 0, 127 do palette[BrickColor.palette(i).Number] = true end
            local distinct = 0
            for _ in palette do distinct += 1 end
            for number = 1, 1100 do
                local c = BrickColor.new(number)
                if c.Number == number then
                    count += 1
                    closest = closest and BrickColor.new(c.Color) == c
                end
            end
            print(distinct, count, closest)
            """));
    }

    [Fact]
    public void RandomPicksFromThePaletteWithoutDisturbingMathRandom()
    {
        Assert.Equal("true true true", fixture.Single("""
            local palette = {}
            for i = 0, 127 do palette[BrickColor.palette(i).Number] = true end
            local seen, distinct, inside = {}, 0, true
            math.randomseed(7)
            for _ = 1, 200 do
                local n = BrickColor.random().Number
                inside = inside and palette[n] == true
                if not seen[n] then seen[n] = true distinct += 1 end
            end
            local after = math.random()
            math.randomseed(7)
            print(inside, distinct > 20, after == math.random())
            """));
    }

    [Theory]
    [InlineData("BrickColor.palette(128)", "from 0 to 127")]
    [InlineData("BrickColor.palette(-1)", "from 0 to 127")]
    [InlineData("BrickColor.new(true)", "number, string or Color3 expected, got boolean")]
    [InlineData("BrickColor.new(1, 0)", "invalid argument #3 to 'new' (number expected, got nil)")]
    public void BrickColorRefusesWhatIsNotAColour(string source, string expected) => Raises(expected, source);

    [Fact]
    public void BrickColorDefaultsAreBrickColors() =>
        Prints("BrickColor Medium stone grey White", """
            typeof(Instance.new("BrickColorValue").Value), Instance.new("SpawnLocation").TeamColor, Instance.new("Team").TeamColor
            """);

    [Fact]
    public void APartsUnsetBrickColorFollowsItsColor()
    {
        Assert.Equal("Medium stone grey Really red Really red", fixture.Single("""
            local part = Instance.new("Part")
            local before = part.BrickColor
            part.Color = Color3.new(1, 0, 0)
            print(before, part.BrickColor, part.brickColor)
            """));
    }

    // ------------------------------------------------------------ Random

    [Fact]
    public void ASeedGivesOneSequence()
    {
        Assert.Equal("true true true true", fixture.Single("""
            local function sequence(seed)
                local random, out = Random.new(seed), {}
                for i = 1, 20 do out[i] = random:NextInteger(1, 1e9) end
                return table.concat(out, ",") .. random:NextNumber() .. tostring(random:NextUnitVector())
            end
            print(sequence(5) == sequence(5), sequence(5) ~= sequence(6),
                sequence(0) == sequence(0.99), sequence(5) ~= sequence(5 + 2 ^ 32))
            """));
    }

    /// <summary>
    /// Random is PCG32 as Luau's math.random is. The values are what a client gives, as Luraph's
    /// anti-tamper records them: a seed, its clones and both kinds of draw, interleaved.
    /// </summary>
    [Fact]
    public void ASeedGivesTheSequenceAClientGives()
    {
        Assert.Equal(
            "0.9598971928030796 889 0.027539190730015265 0.3377740061710911 340 1338 0.010722157288309652 " +
            "0.9163096810250362 0.7297156848095374 0.17877278448733477 665 0.17877278448733477 785 826 22",
            fixture.Single("""
                local o = Random.new(177465824)
                local r = { o:NextNumber(), o:NextInteger(189, 1164), o:NextNumber(), o:NextNumber(), o:NextInteger(75, 497) }
                local c1 = o:Clone()
                table.insert(r, o:NextInteger(979, 1379))
                table.insert(r, c1:NextNumber())
                local c2 = o:Clone()
                table.insert(r, c2:NextNumber())
                table.insert(r, c2:NextNumber())
                local c3 = c2:Clone()
                table.insert(r, c3:NextNumber())
                table.insert(r, c3:NextInteger(35, 888))
                table.insert(r, c2:NextNumber())
                table.insert(r, c2:NextInteger(721, 807))
                table.insert(r, c3:NextInteger(353, 1335))
                table.insert(r, Random.new(-5):NextInteger(1, 100))
                for i, v in r do r[i] = tostring(v) end
                print(table.concat(r, " "))
                """));
    }

    [Fact]
    public void SeedsOutsideTheRangeAreZero() =>
        Prints("true true true", """
            Random.new(2 ^ 53):NextNumber() == Random.new(0):NextNumber(),
            Random.new(-math.huge):NextNumber() == Random.new(0):NextNumber(),
            Random.new(2 ^ 53 - 1):NextNumber() ~= Random.new(0):NextNumber()
            """);

    [Fact]
    public void TwoUnseededGeneratorsDiffer() =>
        Prints("false", "Random.new():NextInteger(1, 2 ^ 50) == Random.new():NextInteger(1, 2 ^ 50)");

    [Fact]
    public void ACloneContinuesFromTheSameStateIndependently()
    {
        Assert.Equal("true true false", fixture.Single("""
            local a = Random.new(5)
            a:NextNumber()
            local b = a:Clone()
            local first = b:NextNumber()
            b:NextNumber()
            print(a:NextNumber() == first, a:NextNumber() ~= first, a:NextNumber() == Random.new(5):NextNumber())
            """));
    }

    [Fact]
    public void NextIntegerSwapsTruncatesAndCoversItsRangeEvenly()
    {
        Assert.Equal("true true true", fixture.Single("""
            local random, counts, inside = Random.new(1), {}, true
            for _ = 1, 6000 do
                local v = random:NextInteger(3.9, -2.9)
                inside = inside and v >= -2 and v <= 3 and v % 1 == 0
                counts[v] = (counts[v] or 0) + 1
            end
            local even = true
            for v = -2, 3 do even = even and math.abs((counts[v] or 0) - 1000) < 200 end
            local wide = random:NextInteger(-(2 ^ 53 - 1), 2 ^ 53 - 1)
            print(inside, even, wide % 1 == 0)
            """));
    }

    [Fact]
    public void NextNumberFillsItsRange()
    {
        Assert.Equal("true true", fixture.Single("""
            local random, low, high, sum = Random.new(3), math.huge, -math.huge, 0
            for _ = 1, 5000 do
                local v = random:NextNumber(10, 20)
                low, high, sum = math.min(low, v), math.max(high, v), sum + v
            end
            print(low >= 10 and low < 10.1 and high <= 20 and high > 19.9 and math.abs(sum / 5000 - 15) < 0.2,
                Random.new(3):NextNumber(10, 20) == Random.new(3):NextNumber(10, 20))
            """));
    }

    [Fact]
    public void ShuffleRearrangesTheArrayInPlace()
    {
        Assert.Equal("true true true kept nil", fixture.Single("""
            local function make() local t = { key = "kept" } for i = 1, 50 do t[i] = i end return t end
            local a, b = make(), make()
            local returned = Random.new(9):Shuffle(a)
            Random.new(9):Shuffle(b)
            local moved, sum = false, 0
            for i = 1, 50 do moved = moved or a[i] ~= i sum += a[i] end
            print(moved, sum == 1275, table.concat(a, ",") == table.concat(b, ","), a.key, returned)
            """));
    }

    [Theory]
    [InlineData("Random.new(1):Shuffle({ 1, nil, 3 })", "nil hole at index 2")]
    [InlineData("Random.new(1):Shuffle(5)", "table expected, got number")]
    [InlineData("Random.new('x')", "number expected, got string")]
    [InlineData("Random.new(1):NextInteger(1)", "invalid argument #2 to 'NextInteger' (number expected, got nil)")]
    [InlineData("Random.new(1):NextInteger(1, math.huge)", "within 2^53 of zero")]
    public void RandomRefusesWhatItCannotUse(string source, string expected) => Raises(expected, source);

    // ------------------------------------------------------------ equality

    [Theory]
    [InlineData("ColorSequence.new(Color3.new({0}, 0, 0))")]
    [InlineData("NumberSequence.new({0})")]
    [InlineData("NumberRange.new({0})")]
    [InlineData("Region3.new(Vector3.zero, Vector3.new({0}, 0, 0))")]
    [InlineData("ColorSequenceKeypoint.new(0, Color3.new({0}, 0, 0))")]
    [InlineData("NumberSequenceKeypoint.new(0, 1, {0})")]
    [InlineData("Ray.new(Vector3.zero, Vector3.new({0}, 0, 0))")]
    public void EqualValuesAreEqualAndDifferentOnesAreNot(string constructor)
    {
        string one = constructor.Replace("{0}", "1");
        Prints("true false", $"{one} == {one}, {one} == {constructor.Replace("{0}", "2")}");
    }

    [Fact]
    public void SequencesOfDifferentLengthsAreNotEqual() =>
        Prints("true false", """
            NumberSequence.new(1) == NumberSequence.new({ NumberSequenceKeypoint.new(0, 1), NumberSequenceKeypoint.new(1, 1) }),
            NumberSequence.new(1) == NumberSequence.new({ NumberSequenceKeypoint.new(0, 1),
                NumberSequenceKeypoint.new(0.5, 1), NumberSequenceKeypoint.new(1, 1) })
            """);

    // ------------------------------------------------------------ ranges and sequences

    [Theory]
    [InlineData("NumberRange.new(5, 1)", "the minimum (5) must be less than or equal to the maximum (1)")]
    [InlineData("NumberSequence.new({ NumberSequenceKeypoint.new(0, 1) })", "between 2 and 20 keypoints, got 1")]
    [InlineData("local k = {} for i = 0, 20 do k[i + 1] = NumberSequenceKeypoint.new(i / 20, 1) end NumberSequence.new(k)", "between 2 and 20 keypoints, got 21")]
    [InlineData("local n = NumberSequenceKeypoint.new NumberSequence.new({ n(0, 1), n(0.8, 1), n(0.2, 1), n(1, 1) })", "keypoint 3 is earlier")]
    [InlineData("local c = ColorSequenceKeypoint.new ColorSequence.new({ c(0.2, Color3.new()), c(1, Color3.new()) })", "first keypoint must be at time 0")]
    [InlineData("local c = ColorSequenceKeypoint.new ColorSequence.new({ c(0, Color3.new()), c(0.5, Color3.new()) })", "last at time 1")]
    [InlineData("local n = NumberSequenceKeypoint.new ColorSequence.new({ n(0, 1), n(1, 1) })", "keypoint 1 is a NumberSequenceKeypoint, not a ColorSequenceKeypoint")]
    public void RangesAndSequencesHoldTheirDocumentedRules(string source, string expected) => Raises(expected, source);

    [Fact]
    public void ASequenceDoesNotShareTheScriptsTable()
    {
        Assert.Equal("2 3", fixture.Single("""
            local keypoints = { NumberSequenceKeypoint.new(0, 1), NumberSequenceKeypoint.new(1, 1) }
            local sequence = NumberSequence.new(keypoints)
            table.insert(keypoints, NumberSequenceKeypoint.new(0.5, 1))
            print(#sequence.Keypoints, #keypoints)
            """));
    }

    // ------------------------------------------------------------ Ray, Region3, Rect

    [Fact]
    public void ARayStopsAtItsOrigin() =>
        Prints("0, 0, 0 5 3, 0, 0 1, 1, 1", """
            Ray.new(Vector3.zero, Vector3.xAxis):ClosestPoint(Vector3.new(-5, 0, 0)),
            Ray.new(Vector3.zero, Vector3.xAxis):Distance(Vector3.new(-5, 0, 0)),
            Ray.new(Vector3.zero, Vector3.xAxis):ClosestPoint(Vector3.new(3, 4, 0)),
            Ray.new(Vector3.one):ClosestPoint(Vector3.zero)
            """);

    [Fact]
    public void ARayDefaultsToZeroAndHasAUnit() =>
        Prints("0, 0, 0 0, 0, 0 1, 0, 0 0, 1, 0 0, 1, 0", """
            Ray.new().Origin, Ray.new().Direction, Ray.new(Vector3.xAxis, Vector3.yAxis * 9).Unit.Origin,
            Ray.new(Vector3.xAxis, Vector3.yAxis * 9).Unit.Direction, Ray.new(Vector3.xAxis, Vector3.yAxis * 9).unit.Direction
            """);

    [Fact]
    public void ARegion3DefaultsToZero() =>
        Prints("0, 0, 0 0, 0, 0", "Region3.new().Size, Region3.new().CFrame.Position");

    [Theory]
    [InlineData("1, 1, 1", "5, 9, 4", 4, "8, 12, 4 4, 6, 2")]
    [InlineData("0, 4, -8", "4, 8, 8", 4, "4, 4, 16 2, 6, 0")]
    [InlineData("5, 0, 0", "1, 4, 4", 4, "-8, 4, 4 4, 2, 2")]
    [InlineData("0, 0, 0", "0.3, 0.1, 0.25", 0.1, "0.3, 0.1, 0.3 0.15, 0.05, 0.15")]
    public void ExpandToGridGrowsOutwardToTheGrid(string min, string max, double resolution, string expected) =>
        Prints(expected, FormattableString.Invariant(
            $"Region3.new(Vector3.new({min}), Vector3.new({max})):ExpandToGrid({resolution}).Size, Region3.new(Vector3.new({min}), Vector3.new({max})):ExpandToGrid({resolution}).CFrame.Position"));

    [Fact]
    public void ExpandToGridNeedsAPositiveResolution() =>
        Raises("must be a positive number", "Region3.new():ExpandToGrid(0)");

    [Fact]
    public void ARectPutsItsCornersInOrder() =>
        Prints("1, 2, 5, 6 1, 2, 5, 6 4 4", """
            Rect.new(5, 6, 1, 2), Rect.new(Vector2.new(5, 2), Vector2.new(1, 6)),
            Rect.new(5, 6, 1, 2).Width, Rect.new(5, 6, 1, 2).Height
            """);

    // ------------------------------------------------------------ Font, PhysicalProperties, Faces

    [Fact]
    public void WritingBoldSetsTheWeight()
    {
        Assert.Equal("Bold true Regular false", fixture.Single("""
            local font = Font.new("rbxasset://x.json")
            font.Bold = true
            local weight, bold = font.Weight.Name, font.Bold
            font.Bold = false
            print(weight, bold, font.Weight.Name, font.Bold)
            """));
    }

    [Theory]
    [InlineData("SciFi", "Zekton.json Regular Normal")]
    [InlineData("SourceSansItalic", "SourceSansPro.json Regular Italic")]
    [InlineData("BuilderSansExtraBold", "BuilderSans.json ExtraBold Normal")]
    public void FromEnumUsesTheDocumentedFamily(string font, string expected) =>
        Prints("rbxasset://fonts/families/" + expected,
            $"Font.fromEnum(Enum.Font.{font}).Family, Font.fromEnum(Enum.Font.{font}).Weight.Name, Font.fromEnum(Enum.Font.{font}).Style.Name");

    [Fact]
    public void EveryFontEitherConvertsOrIsOneRobloxsTableOmits()
    {
        Assert.Equal("46 Arial ArialBold Gotham GothamBlack GothamBold GothamMedium Unknown", fixture.Single("""
            local converted, refused = 0, {}
            for _, font in Enum.Font:GetEnumItems() do
                if pcall(Font.fromEnum, font) then converted += 1 else table.insert(refused, font.Name) end
            end
            table.sort(refused)
            print(converted, table.concat(refused, " "))
            """));
    }

    [Theory]
    [InlineData("Font.fromEnum(Enum.Font.Unknown)", "cannot make a font from Enum.Font.Unknown")]
    [InlineData("Font.fromEnum(Enum.Font.Gotham)", "not implemented for Enum.Font.Gotham")]
    [InlineData("Font.fromEnum(Enum.KeyCode.A)", "Enum.Font item expected")]
    [InlineData("Font.fromName('Two Words')", "can only contain letters, digits, _ and -")]
    [InlineData("Font.fromName('')", "can only contain letters, digits, _ and -")]
    public void FontRefusesWhatHasNoFamily(string source, string expected) => Raises(expected, source);

    [Fact]
    public void PhysicalPropertiesClampsToTheDocumentedRanges() =>
        Assert.Equal("100 2 1 100 100 1 | 0.0001 0 0 0 0 0", fixture.Single("""
            local function show(p)
                return table.concat({ p.Density, p.Friction, p.Elasticity, p.FrictionWeight, p.ElasticityWeight, p.AcousticAbsorption }, " ")
            end
            print(show(PhysicalProperties.new(500, 9, 9, 500, 500, 9)) .. " | " .. show(PhysicalProperties.new(-1, -1, -1, -1, -1, -1)))
            """));

    [Fact]
    public void FacesIgnoresWhatIsNotAFace() =>
        Prints("true false", "Faces.new(5, Enum.NormalId.Top, Enum.Axis.X, 'Left').Top, Faces.new(5, Enum.NormalId.Top, 'Left').Left");

    // ------------------------------------------------------------ Enum

    [Theory]
    [InlineData("Enum.KeyCode:FromName('Space'), Enum.KeyCode:FromName('Nope')", "Enum.KeyCode.Space nil")]
    [InlineData("Enum.KeyCode:FromValue(32), Enum.KeyCode:FromValue(-5), Enum.KeyCode:FromValue(32.5)", "Enum.KeyCode.Space nil nil")]
    [InlineData("Enum.KeyCode:FromName('Space') == Enum.KeyCode.Space, Enum.KeyCode:FromName('GetEnumItems')", "true nil")]
    public void EnumsLookItemsUpWithoutRaising(string expression, string expected) => Prints(expected, expression);

    [Fact]
    public void GetEnumsListsEveryEnum()
    {
        Assert.Equal("true true true", fixture.Single("""
            local enums, found, complete = Enum:GetEnums(), false, true
            for i = 1, #enums do
                found = found or enums[i] == Enum.KeyCode
                complete = complete and #enums[i]:GetEnumItems() >= 0
            end
            print(#enums > 600, found, complete)
            """));
    }

    /// <remarks>
    /// Over every enum rather than one: <c>EnumType</c> is set where the item is built, so
    /// a mistake there would be uniform, but the name the metatable carries is what a
    /// reparented or renamed enum would get wrong. The <c>pairs</c> walk is here because
    /// the name sits on the metatable precisely so that it does not join the items; that
    /// the walk also meets GetEnumItems, FromName and FromValue is older than this and is
    /// in <c>docs/fidelity.md</c>.
    /// </remarks>
    [Fact]
    public void EveryEnumItemPointsAtItsOwnEnumAndTheEnumNamesItself()
    {
        Assert.Equal("true true true", fixture.Single("""
            local matched, named = true, true
            for _, enum in Enum:GetEnums() do
                local items = enum:GetEnumItems()
                if items[1] then
                    matched = matched and items[1].EnumType == enum
                    named = named and tostring(items[1]) == tostring(enum) .. "." .. items[1].Name
                end
            end

            local hidden = true
            for key in pairs(Enum.KeyCode) do
                hidden = hidden and key ~= "__enumName"
            end

            print(matched, named, hidden)
            """));
    }

    // ------------------------------------------------------------ sealed values

    /// <remarks>
    /// One test over the eight types rather than a row each: all eight take the same path
    /// through <c>sealFields</c> and the two <c>__index</c> shapes, and the field named is
    /// only there to have something documented read-only to write to.
    /// <para>
    /// A stored field is refused by the value being frozen, so the message is Luau's own;
    /// an alias, a derived property or a name the type does not have goes through
    /// <c>__newindex</c> and is named. Asserting both is the point - the first version of
    /// this installed only <c>__newindex</c>, which never runs for a key the table holds.
    /// </para>
    /// </remarks>
    [Fact]
    public void AValueTypeRaisesOnAnUnknownMemberAndRefusesAWrite()
    {
        (string Type, string Constructor, string Field)[] types =
        [
            ("Vector2", "Vector2.new(1, 2)", "Y"),
            ("CFrame", "CFrame.new(1, 2, 3)", "R00"),
            ("Color3", "Color3.new(1, 1, 1)", "R"),
            ("UDim", "UDim.new(0.5, 20)", "Scale"),
            ("UDim2", "UDim2.new(0.5, 20, 0.5, 20)", "X"),
            ("Region3", "Region3.new(Vector3.zero, Vector3.one)", "Size"),
            ("BrickColor", "BrickColor.new('Really red')", "Number"),
        ];

        foreach ((string type, string constructor, string field) in types)
        {
            Raises($"Nope is not a valid member of {type}", $"local v = {constructor}\nreturn v.Nope");
            Raises("attempt to modify a readonly table", $"local v = {constructor}\nv.{field} = 0");

            // A write to a member that does not exist is the other mistake, and says so.
            Raises($"Nope is not a valid member of {type}", $"local v = {constructor}\nv.Nope = 0");
        }

        // A Vector3 is Luau's own vector, not a table, so its metatable refuses every write.
        Raises("Nope is not a valid member of Vector3", "return Vector3.one.Nope");
        Raises("Vector3.X is read-only", "local v = Vector3.one\nv.X = 0");
        Raises("Nope is not a valid member of Vector3", "local v = Vector3.one\nv.Nope = 0");
    }

    /// <summary>
    /// A deprecated alias and a derived property refuse a write as the stored field does,
    /// and the members themselves still read.
    /// </summary>
    [Fact]
    public void AnAliasAndADerivedPropertyAreReadOnlyToo()
    {
        Raises("Vector3.x is read-only", "local v = Vector3.new(1, 2, 3)\nv.x = 9");
        Raises("Vector3.Unit is read-only", "local v = Vector3.new(1, 2, 3)\nv.Unit = Vector3.zero");
        Raises("CFrame.p is read-only", "local c = CFrame.new(1, 2, 3)\nc.p = Vector3.zero");
        Prints("1 3 true", "Vector3.new(1, 2, 3).x, Vector3.new(1, 2, 3).Magnitude // 1, Vector3.new(0, 2, 0).Unit == Vector3.yAxis");
    }
}
