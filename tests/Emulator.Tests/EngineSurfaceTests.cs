using Xunit;

namespace Emulator.Tests;

/// <summary>
/// Engine members a protected script measured one by one: EncodingService, the curves, Path2D,
/// the spatial queries, and what <c>type</c> says of an engine value.
/// </summary>
public sealed class EngineSurfaceTests(EmulatorFixture fixture) : IClassFixture<EmulatorFixture>
{
    /// <summary>
    /// The prelude's functions are C closures, as a client's engine functions are, and still
    /// behave: debug.info says "[C]", -1, the name, no parameters and a vararg; isexecutorclosure
    /// says no; an error from the Luau body is positioned at the caller; hook and clone work;
    /// and two names that were one function still are.
    /// </summary>
    [Fact]
    public void EngineFunctionsAreCClosuresAsAClientsAre()
    {
        Assert.Equal(
            ["[C] -1 new 0 true true false false", "[C] -1 fromRGB 0 true true false false",
             "[C] -1 NextInteger 0 true true false false", "[C] -1 __index 0 true true false false",
             "Test:9: Nope is not a valid member of Vector2", "true", "hooked 2, 3", "4, 6"],
            fixture.Output("""
                local function describe(f)
                    local s, l, n, a, v = debug.info(f, "slna")
                    print(s, l, n, a, v, iscclosure(f), islclosure(f), isexecutorclosure(f))
                end
                describe(Vector2.new)
                describe(Color3.fromRGB)
                describe(Random.new(1).NextInteger)
                describe(getrawmetatable(Vector2.one).__index)
                print(select(2, pcall(function() return Vector2.one.Nope end)))
                local cf = CFrame.new()
                print(cf.lerp == cf.Lerp)
                local copy = clonefunction(Vector2.new)
                hookfunction(Vector2.new, function() return "hooked" end)
                print(Vector2.new(), copy(2, 3))
                restorefunction(Vector2.new) -- the fixture is shared
                print(Vector2.new == Vector2.new and copy(1, 2) + copy(3, 4))
                """));
    }

    /// <summary>
    /// A bad call fails with a client's exact text. Every one of these is a line in Luraph's
    /// anti-tamper, which compares the message after taking out the function's name, and
    /// reads the line number from the position in front of it: luaL_error's, which no host
    /// function here carried before.
    /// </summary>
    [Fact]
    public void ABadCallFailsWithAClientsTextAndPosition()
    {
        (string Source, string Expected)[] cases =
        [
            ("task.wait({})", "Test:1: invalid argument #1 to 'wait' (number expected, got table)"),
            ("typeof()", "Test:1: missing argument #1"),
            ("task.cancel()", "Test:1: missing argument #1 to 'cancel' (thread expected)"),
            ("task.spawn()", "Test:1: invalid argument #1 to 'spawn' (function or thread expected)"),
            ("task.defer(5)", "Test:1: invalid argument #1 to 'defer' (function or thread expected)"),
            ("task.delay()", "Test:1: invalid argument #2 to 'delay' (function or thread expected)"),
            ("loadstring()", "Test:1: missing argument #1 to 'loadstring' (string expected)"),
            ("Instance.new(nil)", "Test:1: invalid argument #1 to 'new' (string expected, got nil)"),
            ("workspace.WaitForChild()", "Test:1: Expected ':' not '.' calling member function WaitForChild"),
            ("game.GetChildren(nil)", "Test:1: Expected ':' not '.' calling member function GetChildren"),
            ("game:GetService('RunService').IsStudio()", "Test:1: Expected ':' not '.' calling member function IsStudio"),
            ("game.Changed:Connect(print).Disconnect(nil)",
                "Test:1: invalid argument #1 to 'Disconnect' (RBXScriptConnection expected, got nil)"),
            ("Enum.Axis.X.IsA()", "Test:1: missing argument #1 to 'IsA' (EnumItem expected)"),
            ("Enum.Axis.FromName()", "Test:1: missing argument #1 to 'FromName' (Enum expected)"),
            ("Enum.Axis.FromValue()", "Test:1: missing argument #1 to 'FromValue' (Enum expected)"),
            ("Path2DControlPoint.new(nil)", "Test:1: invalid argument #1 to 'new' (UDim2 expected, got nil)"),
        ];

        foreach ((string source, string expected) in cases)
            Assert.Equal(expected, fixture.Error(source));

        // No Luau caller, no position, as luaL_where says; and an error a script raised is
        // passed on as it was, not given a second position.
        Assert.Equal(
            ["invalid argument #1 to 'wait' (number expected, got table)", "boom", "true false"],
            fixture.Output("""
                print(select(2, pcall(task.wait, {})))
                print(select(2, pcall(newcclosure(function() error("boom", 0) end))))
                print(Enum.Axis.X:IsA("Axis"), Enum.Axis.X:IsA("NormalId"))
                """));
    }

    private const string Hashing = """
        local service = game:GetService("EncodingService")
        local function hex(bytes) return (bytes:gsub(".", function(c) return string.format("%02x", c:byte()) end)) end
        local function input(length)
            local data = buffer.create(length)
            for i = 0, length - 1 do buffer.writeu8(data, i, i % 251) end
            return data
        end
        local function check(algorithm, vectors)
            for length, expected in vectors do
                local data = input(length)
                assert(hex(buffer.tostring(service:ComputeBufferHash(data, algorithm))) == expected, algorithm.Name .. length)
                assert(hex(service:ComputeStringHash(buffer.tostring(data), algorithm)) == expected, algorithm.Name .. length)
            end
        end
        """;

    /// <summary>
    /// The published BLAKE3 vectors, and BLAKE2b-256 from Python's hashlib. The lengths are
    /// either side of a block, a chunk and a power of two of chunks.
    /// </summary>
    [Fact]
    public void TheHashesMatchTheirReferenceVectors() =>
        Assert.Equal("ok", fixture.Single(Hashing + """

            check(Enum.HashAlgorithm.Blake3, {
                [0] = "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262",
                [1] = "2d3adedff11b61f14c886e35afa036736dcd87a74d27b5c1510225d0f592e213",
                [64] = "4eed7141ea4a5cd4b788606bd23f46e212af9cacebacdc7d1f4c6dc7f2511b98",
                [65] = "de1e5fa0be70df6d2be8fffd0e99ceaa8eb6e8c93a63f2d8d1c30ecb6b263dee",
                [1023] = "10108970eeda3eb932baac1428c7a2163b0e924c9a9e25b35bba72b28f70bd11",
                [1024] = "42214739f095a406f3fc83deb889744ac00df831c10daa55189b5d121c855af7",
                [1025] = "d00278ae47eb27b34faecf67b4fe263f82d5412916c1ffd97c8cb7fb814b8444",
                [2049] = "5f4d72f40d7a5f82b15ca2b2e44b1de3c2ef86c426c95c1af0b6879522563030",
                [3073] = "7124b49501012f81cc7f11ca069ec9226cecb8a2c850cfe644e327d22d3e1cd3",
                [102400] = "bc3e3d41a1146b069abffad3c0d44860cf664390afce4d9661f7902e7943e085",
            })
            check(Enum.HashAlgorithm.Blake2b, {
                [0] = "0e5751c026e543b2e8ab2eb06099daa1d1e5df47778f7787faab45cdf12fe3a8",
                [3] = "3d8c3d594928271f44aad7a04b177154806867bcf918e1549c0bc16f9da2b09b",
                [128] = "c3582f71ebb2be66fa5dd750f80baae97554f3b015663c8be377cfcb2488c1d1",
                [129] = "f7f3c46ba2564ff4c4c162da1f5b605f9f1c4aa6a20652a9f9a337c1a2f5b9c9",
                [300] = "940563f11807c8ba3192299e05cf544b82463742c8a5e80c2a5d81751cd8b0ca",
            })
            check(Enum.HashAlgorithm.Md5, { [0] = "d41d8cd98f00b204e9800998ecf8427e" })
            check(Enum.HashAlgorithm.Sha1, { [0] = "da39a3ee5e6b4b0d3255bfef95601890afd80709" })
            check(Enum.HashAlgorithm.Sha256, { [0] = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" })
            print("ok")
            """));

    [Fact]
    public void EncodingServiceRoundTripsBuffers() =>
        Assert.Equal("aGk= hi true true 5000 false", fixture.Single("""
            local service = game:GetService("EncodingService")
            local zstd = Enum.CompressionAlgorithm.Zstd
            local encoded = service:Base64Encode(buffer.fromstring("hi"))
            local text = string.rep("a", 5000)
            local packed = service:CompressBuffer(buffer.fromstring(text), zstd, 3)
            print(buffer.tostring(encoded), buffer.tostring(service:Base64Decode(encoded)),
                buffer.len(packed) < 100, buffer.tostring(service:DecompressBuffer(packed, zstd)) == text,
                service:GetDecompressedBufferSize(packed, zstd),
                (pcall(service.DecompressBuffer, service, buffer.fromstring("junk"), zstd)))
            """));

    /// <summary>An engine value is a userdata to `type`, its metatable is locked, and a Vector3 is Luau's vector.</summary>
    [Fact]
    public void TypeAndTheMetatablesAnswerAsTheEngines()
    {
        Assert.Equal("ok", fixture.Single("""
            local values = {
                CFrame = CFrame.identity, Color3 = Color3.new(), UDim2 = UDim2.new(), Vector2 = Vector2.zero,
                BrickColor = BrickColor.new(1), TweenInfo = TweenInfo.new(), NumberRange = NumberRange.new(1),
                Enums = Enum, Enum = Enum.Material, EnumItem = Enum.Material.Wood, Instance = workspace,
                PhysicalProperties = PhysicalProperties.new(1, 1, 1),
            }
            for name, value in values do
                assert(type(value) == "userdata" and typeof(value) == name, name .. " " .. type(value) .. " " .. typeof(value))
                assert(getmetatable(value) == "The metatable is locked", name)
            end
            assert(type({}) == "table" and type(setmetatable({}, { __type = "x" })) == "table" and not pcall(type))
            assert(not isexecutorclosure(type) and debug.info(type, "n") == "type")
            print("ok")
            """));

        Assert.Equal("vector Vector3 true hit true", fixture.Single("""
            local v = Vector3.new(0.1, 2, 3)
            print(type(v), typeof(v), rawequal(v, Vector3.new(0.1, 2, 3)), ({ [v] = "hit" })[Vector3.new(0.1, 2, 3)], v.X ~= 0.1)
            """));
    }

    /// <summary>The database marks a property read-only, on every class, and a Sound says it has not loaded.</summary>
    [Fact]
    public void AReadOnlyPropertyCannotBeWritten()
    {
        foreach (string write in new[] { "Instance.new('Sound').IsLoaded = true", "Instance.new('Part').AssemblyMass = 1", "game.PlaceId = 1" })
            Assert.Contains("is a read-only property", fixture.Error(write));

        Assert.Equal("false 0 0 false true", fixture.Single("""
            local sound = Instance.new("Sound")
            print(sound.IsLoaded, sound.TimeLength, sound.PlaybackLoudness, sound.IsPlaying, sound.IsPaused)
            """));
    }

    [Fact]
    public void AnAttributeTakesOnlyTheDocumentedTypes()
    {
        foreach (string value in new[] { "{}", "workspace", "print", "Ray.new(Vector3.zero, Vector3.one)" })
            Assert.Contains("is not a supported attribute type", fixture.Error($"workspace:SetAttribute('k', {value})"));

        Assert.Equal("ok", fixture.Single("""
            for _, value in { "s", true, 1, UDim.new(), UDim2.new(), BrickColor.new(1), Color3.new(), Vector2.zero, Vector3.one,
                CFrame.identity, NumberSequence.new(1), ColorSequence.new(Color3.new()), NumberRange.new(1), Rect.new(), Font.new("x") } do
                workspace:SetAttribute("k", value)
                assert(workspace:GetAttribute("k") == value, typeof(value))
            end
            workspace:SetAttribute("k", nil)
            print("ok")
            """));
    }

    [Fact]
    public void ACurveInterpolatesItsKeysAndACloneHasItsOwn() =>
        Assert.Equal("3 5 10 20 2 3 / 1 2 3 / 45", fixture.Single("""
            local mode = Enum.KeyInterpolationMode
            local curve = Instance.new("FloatCurve")
            curve:SetKeys({ FloatCurveKey.new(4, 20), FloatCurveKey.new(0, 0, mode.Linear), FloatCurveKey.new(2, 10, mode.Constant) })
            local copy = curve:Clone()
            copy:RemoveKeyAtIndex(1)

            local vector = Instance.new("Vector3Curve")
            for axis, value in { X = 1, Y = 2, Z = 3 } do vector[axis](vector):InsertKey(FloatCurveKey.new(0, value)) end
            local at = vector:GetValueAtTime(5)

            local turn = Instance.new("RotationCurve")
            turn:InsertKey(RotationCurveKey.new(0, CFrame.identity, mode.Linear))
            turn:InsertKey(RotationCurveKey.new(1, CFrame.Angles(0, math.rad(90), 0), mode.Linear))
            local _, y = turn:GetValueAtTime(0.5):ToOrientation()

            print(curve.Length, curve:GetValueAtTime(1), curve:GetValueAtTime(3), curve:GetValueAtTime(9), copy.Length, curve.Length,
                "/", at[1], at[2], at[3], "/", math.round(math.deg(y)))
            """));

    [Fact]
    public void APath2DIsMeasuredAlongItsLength() =>
        Assert.Equal("50 0.150 0.200 2 1 false", fixture.Single("""
            local frame = Instance.new("Frame")
            frame.Size = UDim2.fromOffset(100, 100)
            frame.Parent = Instance.new("ScreenGui")
            local path = Instance.new("Path2D")
            path.Parent = frame
            path:SetControlPoints({
                Path2DControlPoint.new(UDim2.fromOffset(0, 0)), Path2DControlPoint.new(UDim2.fromOffset(30, 40)) })
            local copy = path:Clone()
            copy:RemoveControlPoint(1)
            local half = path:GetPositionOnCurveArcLength(0.5)
            print(math.round(path:GetLength()), string.format("%.3f %.3f", half.X.Scale, half.Y.Scale), #path:GetControlPoints(),
                #copy:GetControlPoints(), (pcall(copy.GetPositionOnCurve, copy, 0.5)))
            """));

    /// <summary>
    /// A client's answers for one path, which a protected script compares to 1e-6: below a float32 step
    /// for a length or a tangent, so these hold only if the maths is float32 in the client's order. The
    /// first point's zero tangent makes the first segment a quadratic raised to a cubic. The two
    /// tangents at a length a client gives, (40.919342, -5.612366) at 0.5 and (-65.674934, -27.523512)
    /// at 0.8, are not reproduced yet and are left out rather than asserted wrong (docs/fidelity.md).
    /// </summary>
    [Fact]
    public void APath2DAnswersInFloat32AsAClientDoes() =>
        Assert.Equal("", fixture.Single("""
            local gui = Instance.new("ScreenGui")
            local frame = Instance.new("Frame")
            frame.Size = UDim2.fromOffset(130, 231)
            frame.Parent = gui
            local path = Instance.new("Path2D")
            path.Parent = frame
            path:SetControlPoints({
                Path2DControlPoint.new(UDim2.new(0, 3, 0, 8), UDim2.new(), UDim2.new()),
                Path2DControlPoint.new(UDim2.new(0.5, 0, 0.125, -9), UDim2.new(0, 2, 0.0625, 7), UDim2.new(0, 6, 0, -5)),
                Path2DControlPoint.new(UDim2.new(0.3125, -6, 0, -4), UDim2.new(-0.125, -4, 0, 6), UDim2.new()),
            })
            local wrong = {}
            local function near(name, actual, expected)
                if math.abs(actual - expected) > 1e-6 then
                    table.insert(wrong, string.format("%s=%.9g", name, actual))
                end
            end
            local function position(name, value, x, y)
                near(name .. "XS", value.X.Scale, x); near(name .. "XO", value.X.Offset, 0)
                near(name .. "YS", value.Y.Scale, y); near(name .. "YO", value.Y.Offset, 0)
            end
            local function tangent(name, value, x, y) near(name .. "X", value.X, x); near(name .. "Y", value.Y, y) end
            near("length", path:GetLength(), 119.61338806152344)
            position("p1", path:GetPositionOnCurve(0.857142866), 0.2526211142539978, 0.01074677798897028)
            position("p2", path:GetPositionOnCurve(0.600000024), 0.47846919298171997, 0.06947184354066849)
            position("p3", path:GetPositionOnCurve(0.3125), 0.44014424085617065, 0.12231127917766571)
            tangent("t1", path:GetTangentOnCurve(0.888888896), -21.083309173583984, -24.98147964477539)
            tangent("t2", path:GetTangentOnCurve(0.800000012), -56.790000915527344, -27.420000076293945)
            tangent("t3", path:GetTangentOnCurve(0.13333334), 92.80000305175781, 37.42499923706055)
            tangent("t4", path:GetTangentOnCurve(0.571428597), -27.137767791748047, -20.846940994262695)
            position("ap1", path:GetPositionOnCurveArcLength(0.5), 0.4516785144805908, 0.12175357341766357)
            position("ap2", path:GetPositionOnCurveArcLength(0.200000003), 0.1884470134973526, 0.0800270289182663)
            -- Measured in Studio: the curve's true extremes, widened by 0.5 + Thickness / 2 when there is one.
            for _, case in { { 0, 3, -4, 65.447853088378906, 28.26890754699707 },
                    { 1, 2, -5, 66.447853088378906, 29.26890754699707 },
                    { 10, -2.5, -9.5, 70.947853088378906, 33.768905639648438 } } do
                path.Thickness = case[1]
                local rect = path:GetBoundingRect()
                tangent("rect" .. case[1] .. "min", rect.Min, case[2], case[3])
                tangent("rect" .. case[1] .. "max", rect.Max, case[4], case[5])
            end
            -- Two zero tangents: a straight line at an even speed, so the tangent is the chord.
            frame.Size = UDim2.fromOffset(114, 214)
            path:SetControlPoints({
                Path2DControlPoint.new(UDim2.fromOffset(-6, 0)),
                Path2DControlPoint.new(UDim2.new(0, 7, 0.0625, 6), UDim2.new(), UDim2.fromOffset(3, 4)),
                Path2DControlPoint.new(UDim2.new(0.4375, -5, 0.5, -9)),
            })
            near("straight length", path:GetLength(), 110.62016296386719)
            tangent("straight t", path:GetTangentOnCurve(0.25), 13, 19.375)
            position("straight p", path:GetPositionOnCurve(0.1428571492433548), -0.020050123333930969, 0.025867825374007225)
            print(table.concat(wrong, " "))
            """));

    /// <summary>
    /// Measured in Studio. With no GuiBase2d for a parent a Path2D raises, unless it has been asked
    /// once while it had one: then it answers from that size for good, a later resize included, and
    /// gives positions in offset, which truncates them. A clone starts with no size.
    /// </summary>
    [Fact]
    public void APath2DWithoutAParentAnswersFromItsLastSize() =>
        Assert.Equal("Attempting to use Path2D with invalid parent|Attempting to use Path2D with invalid parent|3|"
            + "119.613388 {0, 32}, {0, 2} -21.0833092 2|Attempting to use Path2D with invalid parent#"
            + "false/true false/true true/false true/false true/false Attempting to use Path2D with invalid parent", fixture.Single("""
            local points = {
                Path2DControlPoint.new(UDim2.new(0, 3, 0, 8), UDim2.new(), UDim2.new()),
                Path2DControlPoint.new(UDim2.new(0.5, 0, 0.125, -9), UDim2.new(0, 2, 0.0625, 7), UDim2.new(0, 6, 0, -5)),
                Path2DControlPoint.new(UDim2.new(0.3125, -6, 0, -4), UDim2.new(-0.125, -4, 0, 6), UDim2.new()),
            }
            local function failure(f) return select(2, pcall(f)):gsub("^.-:%d+: ", "") end
            local lone = Instance.new("Path2D")
            lone:SetControlPoints(points)
            local inFolder = Instance.new("Path2D")
            inFolder.Parent = Instance.new("Folder")
            inFolder:SetControlPoints(points)
            local gui = Instance.new("ScreenGui")
            local frame = Instance.new("Frame")
            frame.Size = UDim2.fromOffset(130, 231)
            frame.Parent = gui
            local path = Instance.new("Path2D")
            path.Parent = frame
            path:SetControlPoints(points)
            path:GetLength()
            frame.Size = UDim2.fromOffset(260, 462)
            gui:Destroy()
            local copy = path:Clone()
            local first = (failure(function() return lone:GetLength() end) .. "|" .. failure(function() return inFolder:GetBoundingRect() end)
                .. "|" .. #lone:GetControlPoints() .. "|"
                .. string.format("%.9g %s %.9g %g", path:GetLength(), tostring(path:GetPositionOnCurve(0.857142866)),
                    path:GetTangentOnCurve(0.888888896).X, path:GetBoundingRect().Min.X)
                .. "|" .. failure(function() return copy:GetLength() end))
            -- Without a parent, inserting or replacing a point raises and changes nothing; removing one,
            -- setting all of them or writing a property succeeds and throws the kept curve away.
            local results = {}
            for _, change in { function(p) p:InsertControlPoint(2, Path2DControlPoint.new()) end,
                    function(p) p:UpdateControlPoint(1, Path2DControlPoint.new()) end,
                    function(p) p:RemoveControlPoint(2) end, function(p) p:SetControlPoints(points) end,
                    function(p) p.Thickness = 3 end } do
                local g = Instance.new("ScreenGui")
                local f = Instance.new("Frame")
                f.Size = UDim2.fromOffset(130, 231)
                f.Parent = g
                local p = Instance.new("Path2D")
                p.Parent = f
                p:SetControlPoints(points)
                p:GetLength()
                g:Destroy()
                local changed = pcall(change, p)
                table.insert(results, tostring(changed) .. "/" .. tostring((pcall(p.GetLength, p))))
            end
            local bare = select(2, pcall(lone.GetLength, lone))
            print(first .. "#" .. table.concat(results, " ") .. " " .. bare)
            """));

    /// <summary>
    /// Measured in Studio: a new signal object per read, equal but not rawequal; tostring names the
    /// event alone, a property or attribute signal for what it watches; a method is a new function per
    /// read; any other key raises, read or written, with no position; the metatable is locked.
    /// </summary>
    [Fact]
    public void ASignalIsANewObjectAtEveryReadAsInAClient() =>
        Assert.Equal("true false Signal AncestryChanged Signal SizeChanged Signal FooAttributeChanged false false "
            + "Name is not a valid member of RBXScriptSignal|1 is not a valid member of RBXScriptSignal|"
            + "Foo is not a valid member of RBXScriptSignal The metatable is locked true", fixture.Single("""
            local part = Instance.new("Part")
            local a, b = game.AncestryChanged, game.AncestryChanged
            local fired = false
            local connection = b:Connect(function() fired = true end)
            part.Parent = workspace
            part:Destroy()
            local function failure(f) return (select(2, pcall(f))) end
            print(a == b, rawequal(a, b), tostring(a), tostring(part:GetPropertyChangedSignal("Size")),
                tostring(part:GetAttributeChangedSignal("Foo")), a.Connect == a.Connect, a == game.ChildAdded,
                failure(function() return a.Name end) .. "|" .. failure(function() return a[1] end) .. "|"
                    .. failure(function() a.Foo = 1 end),
                getmetatable(a), typeof(connection) == "RBXScriptConnection")
            """));

    /// <summary>
    /// A Wait in a coroutine the script resumed suspends it, as task.wait does (landmine 42), and the
    /// event resumes it with the event's arguments. It used to sleep, so the coroutine ran on to the
    /// end of the run before resume returned. The resume comes one frame after the event, because the
    /// event is dispatched after that frame's scheduler drain: hence two waits.
    /// </summary>
    [Fact]
    public void ASignalWaitInACoroutineSuspendsIt() =>
        Assert.Equal("suspended true dead Part", fixture.Single("""
            local got
            local co = coroutine.create(function() got = workspace.ChildAdded:Wait() end)
            local ok = coroutine.resume(co)
            local before = coroutine.status(co)
            local part = Instance.new("Part")
            part.Parent = workspace
            task.wait()
            task.wait()
            print(before, ok, coroutine.status(co), got and got.Name)
            part:Destroy()
            """));

    /// <summary>One curve between neighbours, and one more back to the start of a closed path.</summary>
    [Fact]
    public void APath2DCountsTheCurvesItIsMadeOf() =>
        Assert.Equal("0/0 0/0 1/1 2/3 3/4 2/3 number false", fixture.Single("""
            local path = Instance.new("Path2D")
            path.Parent = Instance.new("ScreenGui")
            local counts = {}
            local function count()
                path.Closed = false
                local open = path:GetSegmentCount()
                path.Closed = true
                table.insert(counts, open .. "/" .. path:GetSegmentCount())
            end
            count()
            for i = 1, 4 do
                path:InsertControlPoint(i, Path2DControlPoint.new(UDim2.fromOffset(i * 10, i * i)))
                count()
            end
            path:RemoveControlPoint(1)
            count()
            print(table.concat(counts, " "), type(path:GetSegmentCount()), (pcall(path.GetSegmentCount, Instance.new("Folder"))))
            """));

    // ----------------------------------------------------------- the world

    private const string World = """
        local world = Instance.new("WorldModel")
        local function part(class, size, cframe, properties)
            local made = Instance.new(class)
            made.Size, made.CFrame = size, cframe
            for name, value in properties or {} do made[name] = value end
            made.Parent = world
            return made
        end
        local function show(v) return string.format("%g,%g,%g", math.round(v.X * 1e3) / 1e3 + 0, math.round(v.Y * 1e3) / 1e3 + 0, math.round(v.Z * 1e3) / 1e3 + 0) end
        local down = Vector3.new(0, -50, 0)
        """;

    /// <summary>One cast at each shape, with the answer worked out by hand.</summary>
    [Fact]
    public void ACastHitsEachShapeWhereItsSurfaceIs() =>
        Assert.Equal(
            [
                "Block 18 0,2,0 0,1,0", "Ball 16 0,4,0 0,1,0", "Cylinder 17 0,3,0 0,1,0", "Wedge 20 0,0,0 0,0.707,-0.707",
                "Spherecast 14.5 0,1,0", "Blockcast 15 0,1,0", "turned 20 0,0,0", "nothing",
            ],
            fixture.Output(World + """

            local function cast(label, made, method, ...)
                local hit = world[method](world, ...)
                assert(hit.Instance == made and hit.Material == made.Material, label)
                print(label, string.format("%g", math.round(hit.Distance * 1e3) / 1e3),
                    if label:find("cast") then show(hit.Normal) else show(hit.Position) .. (if label == "turned" then "" else " " .. show(hit.Normal)))
                made:Destroy()
            end
            local above = Vector3.new(0, 20, 0)
            cast("Block", part("Part", Vector3.new(4, 4, 4), CFrame.identity), "Raycast", above, down)
            cast("Ball", part("Part", Vector3.one * 8, CFrame.identity, { Shape = Enum.PartType.Ball }), "Raycast", above, down)
            cast("Cylinder", part("Part", Vector3.new(10, 6, 6), CFrame.identity, { Shape = Enum.PartType.Cylinder }), "Raycast", above, down)
            cast("Wedge", part("WedgePart", Vector3.one * 10, CFrame.identity), "Raycast", above, down)
            cast("Spherecast", part("Part", Vector3.one * 8, CFrame.identity, { Shape = Enum.PartType.Ball }), "Spherecast", above, 1.5, down)
            cast("Blockcast", part("Part", Vector3.new(6, 4, 6), CFrame.new(0, 2, 0)), "Blockcast", CFrame.new(above), Vector3.one * 2, down)

            -- A ray that ends where the shapes only just touch: the position must be the point of
            -- contact, not one of the wedge's corners.
            local turn = CFrame.new(12, -7, 19) * CFrame.Angles(0.4, 0.7, 0.2)
            local wedge = part("WedgePart", Vector3.one * 10, turn)
            local normal = turn:VectorToWorldSpace(Vector3.new(0, 1, -1).Unit)
            local hit = world:Raycast(turn.Position + normal * 20, normal * -50)
            print("turned", string.format("%g", math.round(hit.Distance * 1e3) / 1e3), show(hit.Position - turn.Position))
            wedge:Destroy()
            print(world:Raycast(above, down) or "nothing")
            """));

    [Fact]
    public void AQueryKeepsToItsParams() =>
        Assert.Equal("b a a,b a 1 false b", fixture.Single(World + """

            local a = part("Part", Vector3.one * 2, CFrame.new(0, 0, 0), { Name = "a" })
            local b = part("Part", Vector3.one * 2, CFrame.new(0, 5, 0), { Name = "b" })
            part("Part", Vector3.one * 2, CFrame.new(0, 9, 0), { Name = "hidden", CanCollide = false, CanQuery = false })
            local above = Vector3.new(0, 20, 0)
            local function names(parts)
                local list = {}
                for _, found in parts do table.insert(list, found.Name) end
                table.sort(list)
                return table.concat(list, ",")
            end
            local params = RaycastParams.new()
            params.FilterDescendantsInstances = { b }
            local first, excluded = world:Raycast(above, down).Instance, world:Raycast(above, down, params).Instance
            local one = OverlapParams.new()
            one.MaxParts = 1
            print(first, excluded, names(world:GetPartBoundsInBox(CFrame.new(0, 2.5, 0), Vector3.one * 8)),
                names(world:GetPartBoundsInRadius(Vector3.zero, 2)), #world:GetPartBoundsInBox(CFrame.identity, Vector3.one * 50, one),
                workspace:Raycast(above, down).Instance:IsDescendantOf(world), (world:FindPartOnRay(Ray.new(above, down))))
            """));

    /// <summary>Volume times density, from the creator documentation's table of materials.</summary>
    [Fact]
    public void APartsMassFollowsItsMaterial() =>
        Assert.Equal("5.6 0.7 2 16 true", fixture.Single("""
            local part = Instance.new("Part")
            part.Size = Vector3.one * 2
            local plastic = part.Mass
            part.CustomPhysicalProperties = PhysicalProperties.new(2, 0.3, 0.5)
            print(math.round(plastic * 1e4) / 1e4, math.round(PhysicalProperties.new(Enum.Material.Plastic).Density * 1e4) / 1e4,
                part.CurrentPhysicalProperties.Density, part:GetMass(), not pcall(PhysicalProperties.new, Enum.Material.Air))
            """));

    [Fact]
    public void JsonDecodeRefusesWhatIsNotJson() =>
        Assert.Equal("false false true", fixture.Single("""
            local http = game:GetService("HttpService")
            print((pcall(http.JSONDecode, http, "[1,2,]")), (pcall(http.JSONDecode, http, '{"a":1,}')), http:JSONDecode("[1,2]")[2] == 2)
            """));
}
