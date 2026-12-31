using System.Reflection;
using Emulator.Core.Api;
using Emulator.Luau;

namespace Emulator.Core.Roblox;

/// <summary>
/// Installs the Roblox object model: the prelude value types, the <c>Instance</c>
/// metatable, <c>game</c> and its services, and <c>Enum</c>.
/// </summary>
/// <remarks>
/// Member lookup on an instance follows Roblox's own order, because scripts depend on
/// it: a class method wins over a property, which wins over a signal, which wins over a
/// child of that name. A name that matches nothing raises
/// "X is not a valid member of Y", exactly as Roblox does, rather than returning nil -
/// returning nil would turn a typo into a confusing error much later.
/// </remarks>
public sealed partial class RobloxApi : IApiModule
{
    private readonly GameIdentity _identity;
    private RobloxBridge _bridge = null!;
    private ExecutorContext _context = null!;

    /// <summary>Per-instance methods that only exist on certain classes, keyed by reference.</summary>
    private readonly Dictionary<RobloxInstance, Dictionary<string, HostFunction>> _customMethods =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>Per-instance computed properties, keyed by reference.</summary>
    private readonly Dictionary<RobloxInstance, Dictionary<string, Func<Lua, int>>> _dynamicProperties =
        new(ReferenceEqualityComparer.Instance);

    public RobloxApi(GameIdentity identity)
    {
        _identity = identity;
    }

    public string Name => "roblox";

    /// <summary>
    /// False: the DataModel, the instance and signal methods, <c>typeof</c> and the Enum
    /// tables are all things a plain Roblox client has.
    /// </summary>
    /// <remarks>
    /// The executor-only globals installed by this module - cloneref, firesignal,
    /// getconnections and the rest - say so where they are installed.
    /// </remarks>
    public bool IsExecutorApi => false;

    public RobloxBridge Bridge => _bridge;

    public RobloxInstance DataModel { get; private set; } = null!;

    /// <summary>Signals that fire on the emulated RunService heartbeat.</summary>
    public RobloxSignal Heartbeat { get; private set; } = null!;

    public RobloxSignal RenderStepped { get; private set; } = null!;

    public RobloxSignal Stepped { get; private set; } = null!;

    public void Install(Lua L, ExecutorContext context)
    {
        _context = context;
        _bridge = new RobloxBridge(context);

        InstallPrelude(L, context);
        BuildDataModel();

        // Let modules outside this one resolve Instances (saveinstance needs it).
        context.ResolveInstance = (lua, idx) => _bridge.ToInstance(lua, idx);
        context.ReadRobloxValue = (lua, reference) => _bridge.ReadValue(lua, reference);
        context.AddCustomAsset = AddCustomAsset;

        // Tweens are the only thing here that advances with the clock, and nothing in
        // this emulator ticks on its own: the pump and task.wait call this. Events queued
        // by the step are delivered in the same pass, so a handler on a tween that
        // finishes mid-wait has run by the time the wait returns.
        context.StepFrame = lua =>
        {
            // Before the frame, as in Roblox. Counted as work, so that what a handler did is
            // laid out and shown before the pump ends.
            bool running = DeliverPointer(lua);
            running |= StepTweens(lua);
            running |= StepWheelScrolls(lua);
            running |= StepPages(lua);
            running |= StepSounds();

            // After the tweens, because RunService's frame signals are what a script uses
            // to observe a frame's results and the tween step is part of the frame's work.
            // Paced by the clock rather than by this call - see RobloxApi.Frame.cs.
            StepFrameSignals(lua);

            // Reported as work, so that the pump comes round again: a handler told about a
            // new size usually sets another one, and that has to be laid out in turn.
            running |= UpdateLayout(lua);
            StepScene(lua);

            _bridge.DispatchPendingEvents(lua);
            return running;
        };

        context.ResetFrameClock = () =>
        {
            ResetFrameClock();
            _runStartedAt = Lua.Clock();
        };

        _bridge.EnumItemPusher = PushEnumItem;
        context.DataModel = DataModel;
        InstallInstanceMetatable(L);
        InstallSignalMetatable(L);
        InstallBindableMethods(L);
        InstallPivotMethods(L);
        InstallPlayerMethods(L);
        InstallTextBoxMethods(L);
        InstallPageMethods(L);
        InstallCurveMethods(L);
        InstallPathMethods(L);
        InstallSoundMethods(L);
        InstallSpatialMethods(L);
        InstallEnums(L);
        InstallGlobals(L);
    }

    // ------------------------------------------------------------- prelude

    /// <summary>
    /// Compiles and runs Prelude.luau, which defines the value types, then copies its
    /// exports into the executor environment.
    /// </summary>
    private void InstallPrelude(Lua L, ExecutorContext context)
    {
        string source = ReadEmbeddedPrelude();

        int baseTop = L.Top;

        // registerChunk: false - landmine 12. The prelude defines Roblox's value types:
        // UDim2.new and CFrame.new are the engine's functions, not the executor's, and a
        // real executor never compiled them at all. Registered, every datatype
        // constructor answered isexecutorclosure with true, which is the emulator
        // flattering itself about which half of it wrote the function. Found by a
        // Path2DControlPoint test asserting the honest answer.
        if (!context.Vm.TryLoad(L, source, "RobloxPrelude", out string error, registerChunk: false))
            throw new InvalidOperationException($"the Roblox prelude failed to compile: {error}");

        PushPreludeHost(L);

        LuaStatus status = L.PCall(1, 1);
        if (status != LuaStatus.Ok)
        {
            string message = L.ToStringValue(-1) ?? "unknown error";
            L.Top = baseTop;
            throw new InvalidOperationException($"the Roblox prelude failed to run: {message}");
        }

        // The module returns a table with install(env); call it against the globals so
        // the value types are visible to every script and to the rest of this installer.
        L.GetField(-1, "install");
        L.PushValue(Lua.GlobalsIndex);

        status = L.PCall(1, 0);
        if (status != LuaStatus.Ok)
        {
            string message = L.ToStringValue(-1) ?? "unknown error";
            L.Top = baseTop;
            throw new InvalidOperationException($"the Roblox prelude failed to install: {message}");
        }

        L.RawGetField(baseTop + 1, "managed");
        _preludeFunctionsRef = L.Ref(-1);

        L.Top = baseTop;
    }

    private int _preludeFunctionsRef = -1;

    /// <summary>
    /// Calls one of the prelude's functions for managed code with the arguments on top of the
    /// stack. False leaves the error there instead of the results, for the caller to return -1.
    /// </summary>
    private bool CallPrelude(Lua L, string function, int arguments, int results)
    {
        L.GetRef(_preludeFunctionsRef);
        L.RawGetField(-1, function);
        L.Remove(-2);
        L.Insert(-(arguments + 1));
        return L.PCall(arguments, results) == LuaStatus.Ok;
    }

    /// <summary>
    /// Pushes the table the prelude receives as its argument: what its types need and Luau
    /// cannot answer. It is never installed as a global, so no script can reach it.
    /// </summary>
    /// <remarks>
    /// DateTime does its own calendar arithmetic and asks here only for the zone. The
    /// prelude has already checked the range, so every value converts to a DateTime.
    /// </remarks>
    private void PushPreludeHost(Lua L)
    {
        L.CreateTable(0, 10);

        L.SetHostFunction(-1, "typeOf", TypeOf);

        // Every Vector3 is Luau's own vector, and a vector has no metatable of its own: the
        // whole type has one, which setmetatable refuses to touch from Luau.
        L.SetHostFunction(-1, "setVectorMetatable", lua =>
        {
            lua.CheckTable(1);
            lua.PushVector(0, 0, 0);
            lua.PushValue(1);
            lua.SetMetatable(-2);
            return 0;
        });

        L.PushSealFunction();
        L.SetField(-2, "seal");

        L.SetHostFunction(-1, "markOpaque", lua =>
        {
            lua.MarkOpaque(1);
            return 0;
        });

        // engineFunction(fn, name): fn as a C closure named name (Lua.PushEngineFunction).
        L.SetHostFunction(-1, "engineFunction", lua =>
        {
            if (!lua.IsFunction(1))
                throw new LuauArgumentException(1, "function", lua.TypeName(1));
            string name = lua.CheckString(2);
            lua.Top = 1;
            if (!lua.PushEngineFunction(name))
                return lua.RaiseError("engineFunction: could not wrap the function");
            return 1;
        });

        L.SetHostFunction(-1, "materialPhysics", lua =>
        {
            if (MaterialPhysics.For(lua.CheckString(1)) is not { } material)
                return 0;

            lua.PushNumber(material.Density);
            lua.PushNumber(material.Elasticity);
            lua.PushNumber(material.ElasticityWeight);
            lua.PushNumber(material.Friction);
            lua.PushNumber(material.FrictionWeight);
            return 5;
        });

        // The seed of a Random made without one. math.random would do, except that drawing
        // from it would move a sequence the script had seeded with math.randomseed.
        L.SetHostFunction(-1, "entropy", lua =>
        {
            lua.PushNumber(Random.Shared.NextInt64(1L << 53));
            return 1;
        });

        L.SetHostFunction(-1, "unixMillis", lua =>
        {
            lua.PushNumber(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return 1;
        });

        L.SetHostFunction(-1, "localOffsetMillis", lua =>
        {
            DateTime utc = DateTime.UnixEpoch.AddMilliseconds(lua.CheckNumber(1));
            lua.PushNumber(TimeZoneInfo.Local.GetUtcOffset(utc).TotalMilliseconds);
            return 1;
        });

        L.SetHostFunction(-1, "localToUniversalMillis", lua =>
        {
            double millis = lua.CheckNumber(1);
            DateTime local = DateTime.SpecifyKind(
                DateTime.UnixEpoch.AddMilliseconds(millis), DateTimeKind.Unspecified);
            lua.PushNumber(millis - TimeZoneInfo.Local.GetUtcOffset(local).TotalMilliseconds);
            return 1;
        });

        // A second object running the same code, for the prelude's method aliases. Roblox
        // registers every alias separately, so no two names there answer with one function,
        // and anti-tamper code compares the pair.
        //
        // A Luau forwarder was written first and was wrong: it shifts the error level of
        // everything it forwards to, so Vector3.fromNormalId("x") blamed the prelude where
        // Vector3.FromNormalId("x") blamed the caller. Luau has no proper tail calls - the
        // first version of this comment claimed it did, and the measurement above
        // disproved it. A clone shares the prototype, so it is the same code at the same
        // depth and only the identity differs.
        L.SetHostFunction(-1, "cloneFunction", lua =>
        {
            if (!lua.IsFunction(1))
                return lua.RaiseError("cloneFunction expects a function");

            lua.PushValue(1);

            if (!lua.CloneAnyFunction(-1))
                return lua.RaiseError("cloneFunction could not clone that function");

            // CloneAnyFunction pushes the copy beside the original it read.
            lua.Remove(-2);
            return 1;
        });
    }

    private static string ReadEmbeddedPrelude()
    {
        Assembly assembly = typeof(RobloxApi).Assembly;
        const string resourceName = "Emulator.Core.Roblox.Prelude.luau";

        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new InvalidOperationException(
                $"the embedded resource '{resourceName}' is missing; check the EmbeddedResource item in Emulator.Core.csproj");
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // ----------------------------------------------------------- DataModel

    private void BuildDataModel()
    {
        DataModel = new RobloxInstance("DataModel", _identity.PlaceName) { IsService = true };
        DataModel.SubtreeChanged = (moved, entered) =>
        {
            FireTagSignalsForSubtree(moved, entered);
            SoundsMoved(moved, entered);
        };
        _bridge.DataModel = DataModel;

        RobloxInstance workspace = AddService("Workspace");
        AddService("Players");
        AddService("ReplicatedStorage");
        AddService("ReplicatedFirst");
        AddService("Lighting");
        AddService("StarterGui");
        AddService("StarterPack");
        AddService("StarterPlayer");
        ConfigureSoundService(AddService("SoundService"));
        AddService("Teams");
        AddService("Chat");
        AddService("TextChatService");
        RobloxInstance contextActionService = AddService("ContextActionService");
        RobloxInstance userInputService = AddService("UserInputService");
        RobloxInstance tweenService = AddService("TweenService");
        RobloxInstance marketplaceService = AddService("MarketplaceService");
        RobloxInstance teleportService = AddService("TeleportService");
        AddService("CoreGui");
        RobloxInstance guiService = AddService("GuiService");

        RobloxInstance collectionService = AddService("CollectionService");
        RobloxInstance debris = AddService("Debris");

        RobloxInstance runService = AddService("RunService");
        RobloxInstance httpService = AddService("HttpService");

        // Server-side services exist in the tree but are empty, matching what a client
        // sees: the names resolve, the contents do not replicate.
        AddService("ServerStorage");
        AddService("ServerScriptService");

        RobloxInstance testService = AddService("TestService");

        BuildWorkspace(workspace);
        BuildPlayers();
        ConfigureRunService(runService);
        ConfigureTestService(testService);
        ConfigureHttpService(httpService);
        ConfigureCollectionService(collectionService);
        ConfigureTweenService(tweenService);
        ConfigureDebris(debris);
        ConfigureInputServices(userInputService, contextActionService);
        ConfigureMonetizationServices(marketplaceService, teleportService);
        ConfigureGuiService(guiService);
        ConfigureTextService(AddService("TextService"));
        ConfigureMaterialService(AddService("MaterialService"));
        ConfigureContentProvider(AddService("ContentProvider"));
        ConfigureEncodingService(AddService("EncodingService"));
        ConfigureDataModelMembers();
    }

    private RobloxInstance AddService(string className)
    {
        var service = new RobloxInstance(className) { IsService = true };

        // Bypass the Parent setter, which refuses to reparent a service.
        typeof(RobloxInstance)
            .GetField("_parent", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, DataModel);

        ((List<RobloxInstance>)typeof(RobloxInstance)
            .GetField("_children", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(DataModel)!).Add(service);

        return service;
    }

    private void BuildWorkspace(RobloxInstance workspace)
    {
        workspace.Properties["Gravity"] = 196.2;
        workspace.Properties["FallenPartsDestroyHeight"] = -500.0;
        workspace.Properties["StreamingEnabled"] = false;

        var camera = new RobloxInstance("Camera", "Camera");
        camera.Properties["FieldOfView"] = 70.0;
        camera.Parent = workspace;

        DynamicProperty(workspace, "CurrentCamera", lua =>
        {
            _bridge.PushInstance(lua, camera);
            return 1;
        });

        // Roblox's Workspace has one, and since the thirtieth round it is the only way to
        // reach a Terrain: Instance.new refuses it as NotCreatable, which it is, and
        // closing that route without opening this one would have made the class
        // unreachable rather than honest about itself.
        var terrain = new RobloxInstance("Terrain", "Terrain");
        terrain.Parent = workspace;

        DynamicProperty(workspace, "Terrain", lua =>
        {
            _bridge.PushInstance(lua, terrain);
            return 1;
        });

        // A minimal character rig, because a large share of scripts reach straight for
        // LocalPlayer.Character and its Humanoid/HumanoidRootPart.
        var character = new RobloxInstance("Model", _identity.LocalUserName);

        var humanoid = new RobloxInstance("Humanoid", "Humanoid");
        humanoid.Properties["Health"] = 100.0;
        humanoid.Properties["MaxHealth"] = 100.0;
        humanoid.Properties["WalkSpeed"] = 16.0;
        humanoid.Properties["JumpPower"] = 50.0;
        humanoid.Properties["HipHeight"] = 0.0;
        humanoid.Parent = character;

        var rootPart = new RobloxInstance("Part", "HumanoidRootPart");
        rootPart.Properties["Anchored"] = false;
        rootPart.Properties["CanCollide"] = false;
        rootPart.Parent = character;

        var head = new RobloxInstance("Part", "Head");
        head.Parent = character;

        var animator = new RobloxInstance("Animator", "Animator");
        animator.Parent = humanoid;

        character.Parent = workspace;
        _character = character;
    }

    private RobloxInstance _character = null!;
    private RobloxInstance _localPlayer = null!;

    private void BuildPlayers()
    {
        RobloxInstance players = DataModel.FindFirstChild("Players")!;

        var player = new RobloxInstance("Player", _identity.LocalUserName);
        player.Properties["UserId"] = _identity.LocalUserId;
        player.Properties["DisplayName"] = _identity.LocalDisplayName;
        player.Properties["AccountAge"] = 365;
        player.Properties["MembershipType"] = "None";
        player.Properties["Team"] = null;
        player.Properties["CharacterAppearanceId"] = _identity.LocalUserId;

        var backpack = new RobloxInstance("Backpack", "Backpack");
        backpack.Parent = player;

        var playerGui = new RobloxInstance("PlayerGui", "PlayerGui");
        playerGui.Parent = player;

        var playerScripts = new RobloxInstance("Instance", "PlayerScripts");
        playerScripts.Parent = player;

        player.Parent = players;
        _localPlayer = player;

        DynamicProperty(player, "Character", lua =>
        {
            _bridge.PushInstance(lua, _character);
            return 1;
        });

        DynamicProperty(players, "LocalPlayer", lua =>
        {
            _bridge.PushInstance(lua, _localPlayer);
            return 1;
        });

        CustomMethod(players, "GetPlayers", lua =>
        {
            lua.CreateTable(1, 0);
            _bridge.PushInstance(lua, _localPlayer);
            lua.RawSetI(-2, 1);
            return 1;
        });

        // Measured: an rbxthumb address and true at once, whatever the id - a negative one
        // included - with the type renamed and the size taken from the enum's name. A name
        // as a string is accepted as the item.
        CustomMethod(players, "GetUserThumbnailAsync", lua =>
        {
            for (int argument = 2; argument <= 4; argument++)
            {
                if (lua.IsNoneOrNil(argument))
                    return lua.RaiseError($"Argument {argument - 1} missing or nil");
            }

            double userId = lua.CheckNumber(2);

            string? Item(int index, string enumType) => lua.TypeOf(index) == LuaType.String
                ? lua.ToStringValue(index)
                : ResolveEnumArgument(lua, index, enumType);

            if (Item(3, "ThumbnailType") is not { } type || Item(4, "ThumbnailSize") is not { } size)
                return -1;

            string? kind = type switch
            {
                "HeadShot" => "AvatarHeadShot",
                "AvatarBust" => "AvatarBust",
                "AvatarThumbnail" => "Avatar",
                _ => null,
            };

            System.Text.RegularExpressions.Match pixels =
                System.Text.RegularExpressions.Regex.Match(size, @"^Size(\d{1,4})x(\d{1,4})$");

            if (kind is null || !pixels.Success)
                return lua.RaiseError($"'{(kind is null ? type : size)}' is not a valid Enum.{(kind is null ? "ThumbnailType" : "ThumbnailSize")} item");

            lua.PushString(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"rbxthumb://type={kind}&id={userId}&w={pixels.Groups[1].Value}&h={pixels.Groups[2].Value}"));
            lua.PushBoolean(true);
            return 2;
        });

        CustomMethod(players, "GetPlayerByUserId", lua =>
        {
            if (lua.IsNoneOrNil(2))
                return lua.RaiseError("Argument 1 missing or nil");

            double userId = lua.CheckNumber(2);
            bool isLocal = _localPlayer.Properties["UserId"] is { } own && Convert.ToDouble(own) == userId;

            _bridge.PushInstance(lua, isLocal ? _localPlayer : null);
            return 1;
        });

        CustomMethod(players, "GetPlayerFromCharacter", lua =>
        {
            RobloxInstance? character = _bridge.ToInstance(lua, 2);
            _bridge.PushInstance(lua, ReferenceEquals(character, _character) ? _localPlayer : null);
            return 1;
        });

        // One for the life of the player, as in Roblox: a script that connects to
        // GetMouse().Move in one place and compares GetMouse() in another has the same one.
        _mouse.Properties["X"] = 0;
        _mouse.Properties["Y"] = 0;
        _mouse.Properties["Hit"] = null;
        _mouse.Properties["Target"] = null;

        CustomMethod(player, "GetMouse", lua =>
        {
            _context.NoteApproximated(
                "Player:GetMouse",
                "X, Y, Move, the button events and the wheel follow the mouse; Hit and Target are nil, " +
                "because there is no 3D world to point at");

            _bridge.PushInstance(lua, _mouse);
            return 1;
        });

        // Group membership comes from Roblox's public groups endpoint, which needs no
        // authentication. It goes through the interceptor like any other request, so the
        // lookup is visible in the HTTP Inspector and obeys the permission settings.
        CustomMethod(player, "IsInGroup", lua => QueryGroup(lua, membership => membership is not null));
        CustomMethod(player, "GetRankInGroup", lua => QueryGroup(lua, membership => membership?.Rank ?? 0));
        CustomMethod(player, "GetRoleInGroup", lua => QueryGroup(lua, membership => membership?.Role ?? "Guest"));
    }

    /// <summary>
    /// <c>TestService</c>: Roblox's own test-reporting service.
    /// </summary>
    /// <remarks>
    /// Present because executor test suites use it to report their results — sUNC asks
    /// for it before it runs anything, and a missing service stops the suite at the
    /// first line.
    ///
    /// The reporting methods are real rather than no-ops: in Roblox they write to the
    /// output window and keep the counts the test harness reads back, so here they write
    /// to the emulator console at the matching severity and keep the same counts. The
    /// signatures are Roblox's, including the awkward part — <c>Check</c>,
    /// <c>Require</c> and <c>Warn</c> take a condition first and report when it is
    /// false, while <c>Message</c>, <c>Checkpoint</c>, <c>Error</c> and <c>Fail</c> take
    /// the text directly.
    /// </remarks>
    private void ConfigureTestService(RobloxInstance testService)
    {
        testService.Properties["AutoRuns"] = true;
        testService.Properties["Description"] = "";
        testService.Properties["ExecuteWithStudioRun"] = false;
        testService.Properties["Is30FpsThrottleEnabled"] = false;
        testService.Properties["IsPhysicsEnvironmentalThrottled"] = false;
        testService.Properties["IsSleepAllowed"] = true;
        testService.Properties["NumberOfPlayers"] = 0.0;
        testService.Properties["SimulateSecondsLag"] = 0.0;
        testService.Properties["Timeout"] = 10.0;
        testService.Properties["ErrorCount"] = 0.0;
        testService.Properties["TestCount"] = 0.0;
        testService.Properties["WarnCount"] = 0.0;

        // ScopeTime is time within the running test. The emulator has no test scope, so
        // the run is the scope and the clock starts when the service is built.
        var scopeStart = System.Diagnostics.Stopwatch.StartNew();

        void Bump(string counter)
        {
            double current = testService.Properties[counter] is double d ? d : 0;
            testService.Properties[counter] = current + 1;
        }

        CustomMethod(testService, "Message", lua =>
        {
            _context.Console.Output(lua.CheckString(2));
            return 0;
        });

        CustomMethod(testService, "Checkpoint", lua =>
        {
            _context.Console.Info($"Checkpoint: {lua.CheckString(2)}");
            return 0;
        });

        CustomMethod(testService, "Error", lua =>
        {
            Bump("ErrorCount");
            _context.Console.Error($"TestService: {lua.CheckString(2)}");
            return 0;
        });

        CustomMethod(testService, "Fail", lua =>
        {
            Bump("ErrorCount");
            Bump("TestCount");
            _context.Console.Error($"Test failed: {lua.CheckString(2)}");
            return 0;
        });

        CustomMethod(testService, "Check", lua =>
        {
            bool condition = lua.ToBoolean(2);
            string description = lua.OptString(3, "");

            Bump("TestCount");

            if (condition)
            {
                _context.Console.Output($"Check passed: {description}");
            }
            else
            {
                Bump("ErrorCount");
                _context.Console.Error($"Check failed: {description}");
            }

            return 0;
        });

        CustomMethod(testService, "Require", lua =>
        {
            bool condition = lua.ToBoolean(2);
            string description = lua.OptString(3, "");

            Bump("TestCount");

            if (condition)
            {
                _context.Console.Output($"Require passed: {description}");
                return 0;
            }

            Bump("ErrorCount");

            // Require is the one that stops the test rather than recording and carrying
            // on, so a failed requirement raises instead of printing.
            return lua.RaiseError($"TestService:Require failed: {description}");
        });

        CustomMethod(testService, "Warn", lua =>
        {
            bool condition = lua.ToBoolean(2);
            string description = lua.OptString(3, "");

            if (!condition)
            {
                Bump("WarnCount");
                _context.Console.Warning($"TestService: {description}");
            }

            return 0;
        });

        CustomMethod(testService, "Done", lua =>
        {
            _context.Console.Info(
                $"TestService:Done - {testService.Properties["TestCount"]} test(s), " +
                $"{testService.Properties["ErrorCount"]} error(s), " +
                $"{testService.Properties["WarnCount"]} warning(s)");
            return 0;
        });

        CustomMethod(testService, "ScopeTime", lua =>
        {
            lua.PushNumber(scopeStart.Elapsed.TotalSeconds);
            return 1;
        });
    }

    private void ConfigureRunService(RobloxInstance runService)
    {
        Heartbeat = runService.GetOrCreateSignal("Heartbeat");
        RenderStepped = runService.GetOrCreateSignal("RenderStepped");
        Stepped = runService.GetOrCreateSignal("Stepped");

        ConfigureRenderStep(runService);

        CustomMethod(runService, "IsClient", lua =>
        {
            lua.PushBoolean(true);
            return 1;
        });

        CustomMethod(runService, "IsServer", lua =>
        {
            lua.PushBoolean(false);
            return 1;
        });

        CustomMethod(runService, "IsStudio", lua =>
        {
            lua.PushBoolean(false);
            return 1;
        });

        CustomMethod(runService, "IsRunning", lua =>
        {
            lua.PushBoolean(true);
            return 1;
        });

        CustomMethod(runService, "IsEdit", lua =>
        {
            lua.PushBoolean(false);
            return 1;
        });
    }

    private void ConfigureHttpService(RobloxInstance httpService)
    {
        CustomMethod(httpService, "GenerateGUID", lua =>
        {
            bool wrapInBraces = lua.OptBoolean(2, true);
            string guid = Guid.NewGuid().ToString().ToUpperInvariant();
            lua.PushString(wrapInBraces ? "{" + guid + "}" : guid);
            return 1;
        });

        CustomMethod(httpService, "JSONEncode", lua => JsonBridge.Encode(lua, 2, _bridge));
        CustomMethod(httpService, "JSONDecode", lua => JsonBridge.Decode(lua, 2));

        CustomMethod(httpService, "UrlEncode", lua =>
        {
            lua.PushString(Uri.EscapeDataString(lua.CheckString(2)));
            return 1;
        });

        // HttpService:GetAsync and PostAsync are server-only in Roblox and are disabled
        // for client scripts; the emulator provides them anyway because they are useful
        // here, and routes them through the same interceptor as everything else.
        CustomMethod(httpService, "GetAsync", lua =>
        {
            _context.NoteApproximated(
                "HttpService:GetAsync",
                "is server-only in Roblox and unavailable to client scripts; the emulator allows it");

            return HttpApi.HttpGet(lua, _context, 2);
        });

        CustomMethod(httpService, "PostAsync", lua =>
        {
            _context.NoteApproximated(
                "HttpService:PostAsync",
                "is server-only in Roblox and unavailable to client scripts; the emulator allows it");

            return HttpApi.HttpPost(lua, _context, 2);
        });
    }

    private readonly Dictionary<string, RobloxSignal> _tagAddedSignals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RobloxSignal> _tagRemovedSignals = new(StringComparer.Ordinal);

    /// <summary>
    /// CollectionService, over tags held on the instances themselves.
    /// </summary>
    /// <remarks>
    /// <c>GetTagged</c> walks the DataModel rather than the bridge's list of every
    /// instance Luau has seen, because Roblox answers with what is in the data model: a
    /// tagged instance that has been unparented is not returned there either.
    /// </remarks>
    private void ConfigureCollectionService(RobloxInstance collectionService)
    {
        CustomMethod(collectionService, "AddTag", lua =>
        {
            RobloxInstance instance = _bridge.CheckInstance(lua, 2);
            string tag = lua.CheckString(3);

            if (instance.Tags.Add(tag) && _tagAddedSignals.TryGetValue(tag, out RobloxSignal? added))
                added.Queue(instance);

            return 0;
        });

        CustomMethod(collectionService, "RemoveTag", lua =>
        {
            RobloxInstance instance = _bridge.CheckInstance(lua, 2);
            string tag = lua.CheckString(3);

            if (instance.Tags.Remove(tag) && _tagRemovedSignals.TryGetValue(tag, out RobloxSignal? removed))
                removed.Queue(instance);

            return 0;
        });

        CustomMethod(collectionService, "HasTag", lua =>
        {
            RobloxInstance instance = _bridge.CheckInstance(lua, 2);
            lua.PushBoolean(instance.Tags.Contains(lua.CheckString(3)));
            return 1;
        });

        CustomMethod(collectionService, "GetTags", lua =>
        {
            RobloxInstance instance = _bridge.CheckInstance(lua, 2);
            PushStringList(lua, [.. instance.Tags.Order(StringComparer.Ordinal)]);
            return 1;
        });

        CustomMethod(collectionService, "GetTagged", lua =>
        {
            string tag = lua.CheckString(2);

            List<RobloxInstance> tagged = DataModel is null
                ? []
                : [.. DataModel.GetDescendants().Where(instance => instance.Tags.Contains(tag))];

            _bridge.PushInstanceList(lua, tagged);
            return 1;
        });

        CustomMethod(collectionService, "GetAllTags", lua =>
        {
            var tags = new SortedSet<string>(StringComparer.Ordinal);

            if (DataModel is not null)
            {
                foreach (RobloxInstance instance in DataModel.GetDescendants())
                    tags.UnionWith(instance.Tags);
            }

            PushStringList(lua, [.. tags]);
            return 1;
        });

        CustomMethod(collectionService, "GetInstanceAddedSignal", lua =>
            PushTagSignal(lua, _tagAddedSignals, "InstanceAdded"));

        CustomMethod(collectionService, "GetInstanceRemovedSignal", lua =>
            PushTagSignal(lua, _tagRemovedSignals, "InstanceRemoved"));
    }

    /// <summary>
    /// Fires the tag signals for a subtree that has just entered or left the DataModel.
    /// </summary>
    /// <remarks>
    /// The other half of these signals: the tag changing is handled where AddTag and
    /// RemoveTag are. Roblox fires on both, and until the thirtieth round this fired only
    /// on the tag, so the common pattern of tagging a prefab in ReplicatedStorage and
    /// cloning it into Workspace was heard by nobody.
    /// </remarks>
    private void FireTagSignalsForSubtree(RobloxInstance moved, bool entered)
    {
        Dictionary<string, RobloxSignal> signals = entered ? _tagAddedSignals : _tagRemovedSignals;

        if (signals.Count == 0)
            return;

        foreach (RobloxInstance member in moved.GetDescendants().Prepend(moved))
        {
            foreach (string tag in member.Tags)
            {
                if (signals.TryGetValue(tag, out RobloxSignal? signal))
                    signal.Queue(member);
            }
        }
    }

    private int PushTagSignal(Lua L, Dictionary<string, RobloxSignal> signals, string kind)
    {
        string tag = L.CheckString(2);

        if (!signals.TryGetValue(tag, out RobloxSignal? signal))
        {
            signal = new RobloxSignal($"{kind}({tag})");
            signals[tag] = signal;
        }

        _bridge.PushSignal(L, signal);
        return 1;
    }

    private static void PushStringList(Lua L, IReadOnlyList<string> values)
    {
        L.CreateTable(values.Count, 0);

        for (int i = 0; i < values.Count; i++)
        {
            L.PushString(values[i]);
            L.RawSetI(-2, i + 1);
        }
    }

    private int _debrisDestroyRef = Lua.NoRef;

    /// <summary>
    /// <c>Debris:AddItem</c>, which is a delayed Destroy.
    /// </summary>
    /// <remarks>
    /// It goes through the <c>task.delay</c> the scheduler already installs rather than a
    /// queue of its own, so a debris item is drained with everything else and a halted
    /// script stops it. The destroying function is pushed once and held in the registry:
    /// a fresh host closure per call would register an entry that lives as long as the
    /// VM, which a script calling AddItem in a loop would accumulate. The instance rides
    /// along as <c>task.delay</c>'s extra argument instead of being captured.
    /// </remarks>
    private void ConfigureDebris(RobloxInstance debris)
    {
        CustomMethod(debris, "AddItem", lua =>
        {
            RobloxInstance item = _bridge.CheckInstance(lua, 2);
            double lifetime = lua.OptNumber(3, 10);

            if (_debrisDestroyRef == Lua.NoRef)
            {
                lua.PushHostFunction("Debris.AddItem.destroy", inner =>
                {
                    _bridge.CheckInstance(inner, 1).Destroy();
                    return 0;
                });

                _debrisDestroyRef = lua.Ref(-1);
                lua.Pop();
            }

            if (lua.GetGlobal("task") != LuaType.Table)
            {
                lua.Pop();
                return lua.RaiseError("Debris:AddItem: the task scheduler is not installed");
            }

            if (lua.GetField(-1, "delay") != LuaType.Function)
            {
                lua.Pop(2);
                return lua.RaiseError("Debris:AddItem: task.delay is missing");
            }

            lua.Remove(-2); // drop the task table, leave the function

            lua.PushNumber(lifetime);
            lua.GetRef(_debrisDestroyRef);
            _bridge.PushInstance(lua, item);

            // PCall, not Call: a Luau error must not unwind through this frame.
            if (lua.PCall(3, 0) == LuaStatus.Ok)
                return 0;

            string error = lua.ToStringValue(-1) ?? "unknown error";
            lua.Pop();
            return lua.RaiseError($"Debris:AddItem: {error}");
        });
    }

    /// <summary>Wires the members that make <c>game</c> behave like the DataModel.</summary>
    private void ConfigureDataModelMembers()
    {
        // The identity a script reads. Resolved live rather than captured, so changing
        // the place id between runs takes effect without rebuilding the tree.
        DynamicProperty(DataModel, "PlaceId", lua =>
        {
            lua.PushNumber(_identity.PlaceId);
            return 1;
        });

        DynamicProperty(DataModel, "GameId", lua =>
        {
            lua.PushNumber(_identity.GameId);
            return 1;
        });

        DynamicProperty(DataModel, "JobId", lua =>
        {
            lua.PushString(_identity.JobId);
            return 1;
        });

        DynamicProperty(DataModel, "PlaceVersion", lua =>
        {
            lua.PushInteger(_identity.PlaceVersion);
            return 1;
        });

        DynamicProperty(DataModel, "CreatorId", lua =>
        {
            lua.PushNumber(_identity.CreatorId);
            return 1;
        });

        DynamicProperty(DataModel, "CreatorType", lua =>
        {
            PushEnumItem(lua, "CreatorType", _identity.CreatorType);
            return 1;
        });

        DynamicProperty(DataModel, "Name", lua =>
        {
            lua.PushString(_identity.PlaceName);
            return 1;
        });

        CustomMethod(DataModel, "GetService", lua => GetService(lua));
        CustomMethod(DataModel, "FindService", lua => GetService(lua, throwOnMissing: false));

        CustomMethod(DataModel, "HttpGet", lua => HttpApi.HttpGet(lua, _context, 2));
        CustomMethod(DataModel, "HttpGetAsync", lua => HttpApi.HttpGet(lua, _context, 2));
        CustomMethod(DataModel, "HttpPost", lua => HttpApi.HttpPost(lua, _context, 2));
        CustomMethod(DataModel, "HttpPostAsync", lua => HttpApi.HttpPost(lua, _context, 2));

        CustomMethod(DataModel, "IsLoaded", lua =>
        {
            lua.PushBoolean(true);
            return 1;
        });

        CustomMethod(DataModel, "SetPlaceId", lua =>
            lua.RaiseError("game:SetPlaceId is a Studio-only API and is not available here"));
    }

    private int GetService(Lua L, bool throwOnMissing = true)
    {
        string serviceName = L.CheckString(2);

        RobloxInstance? service = DataModel.FindFirstChild(serviceName)
            ?? DataModel.FindFirstChildOfClass(serviceName);

        // Not pre-created, but Roblox may still define it as a service. Create it on
        // demand so the emulator cannot be missing one: it is parented to the DataModel
        // and found by the lookup above from here on, which keeps identity stable.
        if (service is null && RobloxReflection.Class(serviceName) is { IsService: true })
            service = AddService(serviceName);

        if (service is null)
        {
            if (!throwOnMissing)
            {
                L.PushNil();
                return 1;
            }

            // Distinguish "no such class" from "a real class that is not a service",
            // because they call for different fixes from whoever is reading.
            string reason = RobloxReflection.Class(serviceName) is null
                ? "Roblox defines no class by that name"
                : "that class exists but is not a service";

            return L.RaiseError($"'{serviceName}' is not a service: {reason}");
        }

        _bridge.PushInstance(L, service);
        return 1;
    }

    /// <summary>
    /// <paramref name="function"/>, refusing first as a real client does when the method is
    /// called with a dot and so has no instance for self.
    /// </summary>
    private HostFunction MemberFunction(string name, HostFunction function) => lua =>
        _bridge.ToInstance(lua, 1) is null
            ? lua.RaiseError($"Expected ':' not '.' calling member function {name}")
            : function(lua);

    private void CustomMethod(RobloxInstance instance, string name, HostFunction function)
    {
        function = MemberFunction(name, function);

        if (!_customMethods.TryGetValue(instance, out Dictionary<string, HostFunction>? methods))
        {
            methods = new Dictionary<string, HostFunction>(StringComparer.Ordinal);
            _customMethods[instance] = methods;
        }

        // Asked when it is called and not when it is read, as in Roblox: a thread may hold a
        // method it cannot use. Wrapped here so that both a:b() and a.b(a) are covered. The
        // DataModel's HTTP methods are the executor's own, which its identity does not touch.
        bool restricted = instance != DataModel || !name.StartsWith("Http", StringComparison.Ordinal);

        if (restricted
            && RobloxReflection.Member(instance.ClassName, name) is { Kind: ApiMemberKind.Function } member
            && member.Security != "None")
        {
            methods[name] = lua => CallRefusal(lua, instance.ClassName, name) is { } refusal
                ? lua.RaiseError(refusal)
                : function(lua);
            return;
        }

        methods[name] = function;
    }

    private void DynamicProperty(RobloxInstance instance, string name, Func<Lua, int> getter)
    {
        if (!_dynamicProperties.TryGetValue(instance, out Dictionary<string, Func<Lua, int>>? properties))
        {
            properties = new Dictionary<string, Func<Lua, int>>(StringComparer.Ordinal);
            _dynamicProperties[instance] = properties;
        }

        properties[name] = getter;
    }


    private sealed record GroupMembership(long GroupId, int Rank, string Role);

    /// <summary>
    /// Looks up the local player's membership of a group and pushes a projection of it.
    /// </summary>
    /// <remarks>
    /// Uses the public groups API, so it answers truthfully for a real user id. With a
    /// placeholder user id it simply reports no membership, which is also truthful.
    /// </remarks>
    private int QueryGroup(Lua L, Func<GroupMembership?, object> project)
    {
        long groupId = (long)L.CheckNumber(2);

        if (_identity.LocalUserId <= 0)
            return L.RaiseError("the LocalPlayer has no user id set; configure one in Settings");

        GroupMembership? membership;
        try
        {
            membership = FetchGroupMembership(groupId);
        }
        catch (InvalidOperationException ex)
        {
            return L.RaiseError(ex.Message);
        }

        switch (project(membership))
        {
            case bool b:
                L.PushBoolean(b);
                break;
            case int i:
                L.PushInteger(i);
                break;
            case string s:
                L.PushString(s);
                break;
            default:
                L.PushNil();
                break;
        }

        return 1;
    }

    private readonly Dictionary<long, GroupMembership?> _groupCache = [];
    private bool _groupsFetched;

    private GroupMembership? FetchGroupMembership(long groupId)
    {
        if (_groupsFetched)
            return _groupCache.GetValueOrDefault(groupId);

        Http.HttpExchange exchange = _context.Http.Send(
            Http.HttpApiSource.HttpGet,
            "GET",
            $"https://groups.roblox.com/v1/users/{_identity.LocalUserId}/groups/roles",
            null,
            null);

        if (exchange.State == Http.HttpExchangeState.Denied)
            throw new InvalidOperationException($"the group lookup was blocked: {exchange.Error}");

        if (exchange.State == Http.HttpExchangeState.Failed)
            throw new InvalidOperationException($"the group lookup failed: {exchange.Error}");

        if (!exchange.IsSuccessStatus)
        {
            throw new InvalidOperationException(
                $"Roblox returned HTTP {exchange.StatusCode} for the group lookup of user {_identity.LocalUserId}");
        }

        try
        {
            using System.Text.Json.JsonDocument document =
                System.Text.Json.JsonDocument.Parse(exchange.ResponseBody);

            if (document.RootElement.TryGetProperty("data", out System.Text.Json.JsonElement data))
            {
                foreach (System.Text.Json.JsonElement entry in data.EnumerateArray())
                {
                    if (!entry.TryGetProperty("group", out System.Text.Json.JsonElement group) ||
                        !group.TryGetProperty("id", out System.Text.Json.JsonElement id))
                    {
                        continue;
                    }

                    int rank = 0;
                    string roleName = "Guest";

                    if (entry.TryGetProperty("role", out System.Text.Json.JsonElement role))
                    {
                        if (role.TryGetProperty("rank", out System.Text.Json.JsonElement rankElement))
                            rank = rankElement.GetInt32();

                        if (role.TryGetProperty("name", out System.Text.Json.JsonElement nameElement))
                            roleName = nameElement.GetString() ?? "Guest";
                    }

                    long value = id.GetInt64();
                    _groupCache[value] = new GroupMembership(value, rank, roleName);
                }
            }
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidOperationException($"could not parse the group response: {ex.Message}");
        }

        _groupsFetched = true;
        return _groupCache.GetValueOrDefault(groupId);
    }

    // -------------------------------------------------- instance metatable

    private int _methodsTableRef = -1;

    private void InstallInstanceMetatable(Lua L)
    {
        BuildSharedMethodsTable(L);

        L.CreateTable(0, 6);

        L.SetHostFunction(-1, "__index", InstanceIndex);
        L.SetHostFunction(-1, "__newindex", InstanceNewIndex);

        // Luau dispatches obj:Method(...) through __namecall when it exists, passing the
        // method name out of band. Defining it is what lets getnamecallmethod report a
        // real name, and it is the faster path besides.
        L.SetHostFunction(-1, "__namecall", InstanceNamecall);

        L.SetHostFunction(-1, "__tostring", lua =>
        {
            RobloxInstance? instance = _bridge.ToInstance(lua, 1);
            _bridge.CheckAccess(lua, instance);
            lua.PushString(instance?.Name ?? "Instance");
            return 1;
        });

        L.SetHostFunction(-1, "__eq", lua =>
        {
            // Object identity, not instance identity. Luau only reaches __eq when the two
            // userdata are already different objects, and the one way that happens for
            // the same instance is cloneref, whose whole point is to compare unequal.
            // Ordinary references stay equal because PushInstance caches one userdata
            // per handle, so Luau never gets here for them.
            lua.PushBoolean(lua.ToPointer(1) == lua.ToPointer(2));
            return 1;
        });

        // Roblox instances report "Instance" for typeof(), not "userdata".
        L.PushString("Instance");
        L.SetField(-2, "__type");

        // Hide the metatable from scripts, as Roblox does. getrawmetatable still reaches
        // it, which matches executor behaviour.
        L.PushString("The metatable is locked");
        L.SetField(-2, "__metatable");

        L.SetUserdataMetatable(RobloxBridge.InstanceTag);
    }

    /// <summary>
    /// Builds the table of methods every instance has, once.
    /// </summary>
    /// <remarks>
    /// Shared rather than per-instance so that <c>part.Destroy == otherPart.Destroy</c>
    /// and so that a tree of thousands of instances does not allocate a closure each.
    /// </remarks>
    private void BuildSharedMethodsTable(Lua L)
    {
        L.CreateTable(0, 24);
        // Each is wrapped so that a call without an instance for self fails as a real client's
        // does, which is not an argument error: Luraph's anti-tamper calls WaitForChild and
        // GetChildren with a dot and compares the text.
        void Method(string name, HostFunction function) => L.SetHostFunction(-1, name, MemberFunction(name, function));


        Method("FindFirstChild", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            _bridge.PushInstance(lua, self.FindFirstChild(lua.CheckString(2), lua.OptBoolean(3, false)));
            return 1;
        });

        Method("FindFirstChildOfClass", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            _bridge.PushInstance(lua, self.FindFirstChildOfClass(lua.CheckString(2)));
            return 1;
        });

        Method("FindFirstChildWhichIsA", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            string className = lua.CheckString(2);
            bool recursive = lua.OptBoolean(3, false);

            RobloxInstance? match = (recursive ? self.GetDescendants() : self.Children)
                .FirstOrDefault(c => c.IsA(className));

            _bridge.PushInstance(lua, match);
            return 1;
        });

        Method("FindFirstAncestor", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            _bridge.PushInstance(lua, self.FindFirstAncestor(lua.CheckString(2)));
            return 1;
        });

        Method("FindFirstAncestorOfClass", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            string className = lua.CheckString(2);

            RobloxInstance? current = self.Parent;
            while (current is not null && !string.Equals(current.ClassName, className, StringComparison.Ordinal))
                current = current.Parent;

            _bridge.PushInstance(lua, current);
            return 1;
        });

        Method("WaitForChild", lua => WaitForChild(lua));

        Method("GetChildren", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            _bridge.PushInstanceList(lua, self.Children);
            return 1;
        });

        Method("GetDescendants", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            _bridge.PushInstanceList(lua, self.GetDescendants());
            return 1;
        });

        Method("IsA", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            lua.PushBoolean(self.IsA(lua.CheckString(2)));
            return 1;
        });

        Method("IsDescendantOf", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            RobloxInstance? target = _bridge.ToInstance(lua, 2);
            _bridge.CheckAccess(lua, target);

            bool found = false;
            for (RobloxInstance? current = self.Parent; current is not null; current = current.Parent)
            {
                if (ReferenceEquals(current, target))
                {
                    found = true;
                    break;
                }
            }

            lua.PushBoolean(found);
            return 1;
        });

        Method("GetFullName", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            lua.PushString(self.GetFullName());
            return 1;
        });

        Method("Destroy", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);

            try
            {
                self.Destroy();
            }
            catch (InvalidOperationException ex)
            {
                return lua.RaiseError(ex.Message);
            }

            return 0;
        });

        Method("Remove", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            self.Parent = null;
            return 0;
        });

        Method("Clone", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);

            // Documented: nil for an instance that is not Archivable.
            _bridge.PushInstance(
                lua, self.Archivable ? self.Clone(value => _bridge.DuplicateValue(lua, value)) : null);
            return 1;
        });

        Method("ClearAllChildren", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);

            foreach (RobloxInstance child in self.Children.ToArray())
                child.Destroy();

            return 0;
        });

        Method("GetAttribute", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            _bridge.PushValue(lua, self.Attributes.GetValueOrDefault(lua.CheckString(2)));
            return 1;
        });

        Method("SetAttribute", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            string attribute = lua.CheckString(2);

            if (!lua.IsNoneOrNil(3) && ValueTypeName(lua, 3) is var type && !AttributeTypes.Contains(type))
                return lua.RaiseError($"{type} is not a supported attribute type");

            if (_bridge.StoreValue(lua, self.Attributes, attribute, 3))
                self.RaiseAttributeChanged(attribute);

            return 0;
        });

        Method("GetAttributes", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);

            lua.CreateTable(0, self.Attributes.Count);
            foreach (KeyValuePair<string, object?> attribute in self.Attributes)
            {
                _bridge.PushValue(lua, attribute.Value);
                lua.SetField(-2, attribute.Key);
            }

            return 1;
        });

        Method("GetPropertyChangedSignal", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            string property = lua.CheckString(2);

            if (ReadRefusal(lua, self, property) is { } refusal)
                return lua.RaiseError(refusal);

            _bridge.PushSignal(lua, self.GetOrCreateSignal($"Changed:{property}"));
            return 1;
        });

        Method("GetAttributeChangedSignal", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            string attribute = lua.CheckString(2);
            _bridge.PushSignal(lua, self.GetOrCreateSignal($"AttributeChanged:{attribute}"));
            return 1;
        });

        L.PushValue(-1);
        _methodsTableRef = L.Ref(-1);
        L.Pop(2);
    }

    /// <summary>
    /// Implements <c>WaitForChild</c>.
    /// </summary>
    /// <remarks>
    /// Nothing in the emulator adds children asynchronously, so a child that is not
    /// already there will never arrive. Rather than block for the timeout and then
    /// return nil - which looks like a hang - this returns immediately if present, and
    /// otherwise reports clearly that waiting cannot help.
    /// </remarks>
    private int WaitForChild(Lua L)
    {
        RobloxInstance self = _bridge.CheckInstance(L, 1);
        string name = L.CheckString(2);

        RobloxInstance? child = self.FindFirstChild(name);
        if (child is not null)
        {
            _bridge.PushInstance(L, child);
            return 1;
        }

        if (!L.IsNoneOrNil(3))
        {
            // An explicit timeout was given: Roblox returns nil after it elapses.
            _context.NoteApproximated(
                "Instance:WaitForChild",
                "returns immediately; the emulator has no replication to wait for, so a missing child never appears");

            L.PushNil();
            return 1;
        }

        return L.RaiseError(
            $"Infinite yield possible on '{self.GetFullName()}:WaitForChild(\"{name}\")'. " +
            "The emulator has no replication, so this child will never appear. " +
            "Create it with Instance.new if the script needs it to exist.");
    }

    private int InstanceIndex(Lua L)
    {
        RobloxInstance? self = _bridge.ToInstance(L, 1);
        if (self is null)
            return L.RaiseError("attempt to index a destroyed or invalid Instance");

        _bridge.CheckAccess(L, self);
        return ResolveMember(L, self, L.CheckString(2));
    }

    /// <summary>
    /// Pushes the member <paramref name="key"/> of <paramref name="self"/>.
    /// </summary>
    /// <remarks>
    /// Resolution order follows Roblox's, because scripts depend on it: intrinsic
    /// properties, then class-specific members, then the shared instance methods, then
    /// stored properties, then signals, then a child of that name. A name matching none
    /// of those raises "X is not a valid member of Y" rather than returning nil, so a
    /// typo surfaces here instead of much later.
    /// </remarks>
    private int ResolveMember(Lua L, RobloxInstance self, string key)
    {
        if (ReadRefusal(L, self, key) is { } refusal)
            return L.RaiseError(refusal);

        // Before anything else, because setscriptable can go both ways: it can expose a
        // property that is normally unreachable, and it can hide one - including Name,
        // which is resolved intrinsically just below.
        if (ScriptableOverride(L, self, key) is { } overridden)
            return overridden;

        switch (key)
        {
            case "Name":
                L.PushString(self.Name);
                return 1;
            case "ClassName":
                L.PushString(self.ClassName);
                return 1;
            case "Parent":
                _bridge.PushInstance(L, self.Parent);
                return 1;
            case "Archivable":
                L.PushBoolean(self.Archivable);
                return 1;
        }

        if (_dynamicProperties.TryGetValue(self, out Dictionary<string, Func<Lua, int>>? dynamicProperties) &&
            dynamicProperties.TryGetValue(key, out Func<Lua, int>? getter))
        {
            return getter(L);
        }

        if (_customMethods.TryGetValue(self, out Dictionary<string, HostFunction>? methods) &&
            methods.TryGetValue(key, out HostFunction? method))
        {
            L.PushHostFunction(key, method);
            return 1;
        }

        if (IsBindableMethod(self, key))
        {
            L.GetRef(_bindableMethodsRef);
            L.RawGetField(-1, key);
            L.Remove(-2);
            return 1;
        }

        if (IsPivotMethod(self, key))
        {
            L.GetRef(_pivotMethodsRef);
            L.RawGetField(-1, key);
            L.Remove(-2);
            return 1;
        }

        if (IsPageMethod(self, key))
        {
            L.GetRef(_pageMethodsRef);
            L.RawGetField(-1, key);
            L.Remove(-2);
            return 1;
        }

        if (IsTextBoxMethod(self, key))
        {
            L.GetRef(_textBoxMethodsRef);
            L.RawGetField(-1, key);
            L.Remove(-2);
            return 1;
        }

        if (IsPlayerMethod(self, key))
        {
            L.GetRef(_playerMethodsRef);
            L.RawGetField(-1, key);
            L.Remove(-2);
            return 1;
        }

        if (IsCurveMethod(self, key))
        {
            L.GetRef(_curveMethodsRef);
            L.RawGetField(-1, key);
            L.Remove(-2);
            return 1;
        }

        if (IsPathMethod(self, key))
        {
            L.GetRef(_pathMethodsRef);
            L.RawGetField(-1, key);
            L.Remove(-2);
            return 1;
        }

        if (IsSoundMethod(self, key))
        {
            L.GetRef(_soundMethodsRef);
            L.RawGetField(-1, key);
            L.Remove(-2);
            return 1;
        }

        if (IsSpatialMethod(self, key))
        {
            L.GetRef(_spatialMethodsRef);
            L.RawGetField(-1, key);
            L.Remove(-2);
            return 1;
        }

        L.GetRef(_methodsTableRef);
        if (L.GetField(-1, key) != LuaType.Nil)
        {
            L.Remove(-2); // drop the methods table, leave the function
            return 1;
        }

        L.Pop(2);

        // Before the stored ones, as the position moves without being stored.
        if (PushLayoutProperty(L, self, key) || PushSoundProperty(L, self, key))
            return 1;

        if (self.Properties.TryGetValue(key, out object? value))
        {
            _bridge.PushValue(L, value);
            return 1;
        }

        if (self.Signals.TryGetValue(key, out RobloxSignal? signal))
        {
            _bridge.PushSignal(L, signal);
            return 1;
        }

        // Every event Roblox defines on the class, from its API dump. Most of them never fire
        // here, but a script connects them during setup, and refusing the connection would
        // stop it before the logic worth reading. It is per class: Touched is a BasePart's
        // event, and reading it on a Frame is the typo Roblox reports it as.
        if (RobloxReflection.HasEvent(self.ClassName, key))
        {
            _bridge.PushSignal(L, self.GetOrCreateSignal(key));
            return 1;
        }

        // Set or not, and before the children: a child named OnInvoke does not hide it.
        if (IsCallback(self, key))
        {
            return L.RaiseError(
                $"{key} is a callback member of {self.ClassName}; you can only set the callback value, get is not available");
        }

        RobloxInstance? child = self.FindFirstChild(key);
        if (child is not null)
        {
            _bridge.PushInstance(L, child);
            return 1;
        }

        if (PushTextBoxProperty(L, self, key) || PushGuiState(L, self, key) || PushPageProperty(L, self, key)
            || PushCurveProperty(L, self, key) || PushMassProperty(L, self, key))
        {
            return 1;
        }

        if (DatabaseDefault(L, self, key) is { } fromDatabase)
            return fromDatabase;

        ApiMember? real = RobloxReflection.Member(self.ClassName, key);

        // A service the emulator has wired nothing onto is a container with a correct name
        // and ancestry and no behaviour. Saying "not a valid member" of one of its real
        // members reads as a typo, when the truth is that nothing on it is implemented. A
        // name Roblox does not define on it is still the typo, as it is on any instance.
        if (real is not null
            && self.IsService
            && !_customMethods.ContainsKey(self)
            && !_dynamicProperties.ContainsKey(self))
        {
            return L.RaiseError(
                $"'{key}' is not implemented: {self.ClassName} is emulated as a bare " +
                "service, so that GetService and the instance tree are faithful, but none " +
                "of its members are emulated. Nothing on it can be read or called.");
        }

        // Last, so it can only ever turn "not a valid member" into something truer. A member
        // that is real in Roblox and unanswerable here is the plausible-looking stub this
        // project forbids in its other direction: reporting it as a typo sends the reader
        // hunting for one.
        if (UnreachableMemberReason(self, key) is { } reason)
        {
            string api = $"{self.ClassName}:{key}";
            string className = self.ClassName;

            // Pushed as a function rather than raised here, because the member genuinely
            // exists: `remote.FireServer` is a function in Roblox, and the thing that cannot
            // happen is the call. Erroring on the read would misreport which step is missing.
            L.PushHostFunction(key, lua =>
            {
                if (CallRefusal(lua, className, key) is { } refusal)
                    return lua.RaiseError(refusal);

                _context.NoteApproximated(api, $"not supported: {reason}");
                return lua.RaiseError($"{api} is not supported by this emulator: {reason}");
            });

            return 1;
        }

        if (real is { } member)
            return UnimplementedMember(L, self, key, member);

        return L.RaiseError($"{key} is not a valid member of {self.ClassName} \"{self.GetFullName()}\"");
    }

    /// <summary>
    /// Answers for a member Roblox's API dump declares on the class and the emulator does not
    /// build: "is not implemented", never the typo error, which would send a reader hunting
    /// for a misspelling on a member that is plainly real.
    /// </summary>
    private int UnimplementedMember(Lua L, RobloxInstance self, string key, ApiMember member)
    {
        string api = $"{self.ClassName}.{key}";
        string restricted = member.Security == "None"
            ? ""
            : $" Roblox restricts it to {member.Security}.";

        switch (member.Kind)
        {
            case ApiMemberKind.Function:
                api = $"{self.ClassName}:{key}";

                // A function, as with UnreachableMemberReason: reading a method is legal and
                // a script often stores or hooks one long before it calls it.
                L.PushHostFunction(key, lua =>
                {
                    if (CallRefusal(lua, self.ClassName, key) is { } refusal)
                        return lua.RaiseError(refusal);

                    _context.NoteApproximated(api, "not implemented");
                    return lua.RaiseError(
                        $"{api} is not implemented: it is a real member of {self.ClassName} in " +
                        $"Roblox's API dump, and this emulator does not build it.{restricted}");
                });
                return 1;

            default:
                _context.NoteApproximated(api, "not implemented");
                return L.RaiseError(
                    $"{api} is not implemented: it is a real property of {self.ClassName} in " +
                    $"Roblox's API dump, and this emulator has no value for it.{restricted}");
        }
    }

    /// <summary>
    /// Members Roblox defines that need something this emulator does not have: the other end
    /// of a network boundary, a 3D world, an account.
    /// </summary>
    /// <remarks>
    /// The same reasoning as <c>replicatesignal</c>: the whole contract of each of these is
    /// the round trip, and there is no server here to make it. Scripts call them constantly,
    /// and until now they read as "FireServer is not a valid member of RemoteEvent", which
    /// reads as a typo on a member that is plainly real.
    ///
    /// The callbacks are deliberately not listed. <c>OnServerInvoke</c> and
    /// <c>OnClientInvoke</c> are assigned rather than called, and assigning one is harmless
    /// bookkeeping - nothing will ever invoke it, but nothing misleads a script either,
    /// which is the same position every accepted-but-never-raised signal is already in.
    /// </remarks>
    private static string? UnreachableMemberReason(RobloxInstance self, string key)
    {
        const string NoServer =
            "it sends the call across Roblox's network boundary, and this emulator has no " +
            "server, no other clients and no replication. Nothing would answer, and nothing " +
            "would receive it";

        if (RobloxClassHierarchy.IsA(self.ClassName, "BaseRemoteEvent")
            && key is "FireServer" or "FireClient" or "FireAllClients")
        {
            return NoServer;
        }

        if (RobloxClassHierarchy.IsA(self.ClassName, "RemoteFunction")
            && key is "InvokeServer" or "InvokeClient")
        {
            return NoServer;
        }

        if (self.ClassName == "GuiService" && GuiServiceMethods.Contains(key))
            return "it reads or drives Roblox's own interface, and this emulator has none";

        if (self.ClassName == "TextService" && TextServiceRefusals.TryGetValue(key, out string? text))
            return text;

        // The monetization services. Their reasons are not the network boundary - there is
        // no UI to prompt with, no account to charge, nowhere to teleport to - and keeping
        // them apart is the whole point of naming a reason at all.
        if (self.ClassName == "MarketplaceService" && MarketplaceRefusals.TryGetValue(key, out string? marketplace))
            return marketplace;

        if (self.ClassName == "TeleportService" && TeleportRefusals.TryGetValue(key, out string? teleport))
            return teleport;

        if (self.ClassName == "ContentProvider" && ContentProviderRefusals.TryGetValue(key, out string? content))
            return content;

        return null;
    }

    /// <summary>
    /// Handles <c>instance:Method(...)</c>.
    /// </summary>
    /// <remarks>
    /// The method name arrives out of band rather than on the stack, so the stack here is
    /// (self, args...) with no key to read. That is why member resolution is factored
    /// into <see cref="ResolveMember"/> instead of reusing __index directly.
    /// </remarks>
    private int InstanceNamecall(Lua L)
    {
        RobloxInstance? self = _bridge.ToInstance(L, 1);
        if (self is null)
            return L.RaiseError("attempt to call a method on a destroyed or invalid Instance");

        _bridge.CheckAccess(L, self);

        string? method = L.NamecallMethod();
        if (method is null)
            return L.RaiseError("__namecall was invoked without a method name");

        int resolved = ResolveMember(L, self, method);
        if (resolved < 0)
            return resolved;

        if (!L.IsFunction(-1))
        {
            string typeName = L.TypeName(-1);
            L.Pop();
            return L.RaiseError($"attempt to call a {typeName} value ('{method}')");
        }

        // Stack is (self, args..., member). Move the member to the front so the call
        // reads member(self, args...), which is what the colon syntax means.
        L.Insert(1);

        // Protected, and not optional. This runs inside a managed frame, and an
        // unprotected call would let a Luau error unwind straight through it - the same
        // hazard the native trampoline exists to avoid. pcall contains the unwind in
        // native code; the error is then re-raised through the -1 protocol.
        LuaStatus status = L.PCallForwarding(L.Top - 1, -1 /* LUA_MULTRET */);

        if (status != LuaStatus.Ok)
            return -1; // the error object is on the stack

        return L.Top;
    }

    /// <summary>
    /// The types the creator documentation lists for attributes, and EnumItem, which it does
    /// not list and which this emulator took before it checked at all.
    /// </summary>
    private static readonly HashSet<string> AttributeTypes = new(StringComparer.Ordinal)
    {
        "string", "boolean", "number", "UDim", "UDim2", "BrickColor", "Color3", "Vector2", "Vector3",
        "CFrame", "NumberSequence", "ColorSequence", "NumberRange", "Rect", "Font", "EnumItem",
    };

    private int InstanceNewIndex(Lua L)
    {
        RobloxInstance? self = _bridge.ToInstance(L, 1);
        if (self is null)
            return L.RaiseError("attempt to assign to a destroyed or invalid Instance");

        _bridge.CheckAccess(L, self);

        string key = L.CheckString(2);

        if (WriteRefusal(L, self, key) is { } refusal)
            return L.RaiseError(refusal);

        _bridge.CheckAccess(L, _bridge.ToInstance(L, 3));

        switch (key)
        {
            case "Name":
                self.Name = PropertyText(L, 3);
                return 0;

            case "Parent":
            {
                RobloxInstance? parent = L.IsNil(3) ? null : _bridge.ToInstance(L, 3);

                if (!L.IsNil(3) && parent is null)
                    return L.RaiseError("Parent must be an Instance or nil");

                try
                {
                    self.Parent = parent;
                }
                catch (InvalidOperationException ex)
                {
                    return L.RaiseError(ex.Message);
                }

                return 0;
            }

            case "ClassName":
                return L.RaiseError("ClassName is a read-only property");

            case "Archivable":
                L.CheckBoolean(3);
                break;
        }

        // Any value is taken, as in a real client: one that cannot be called fails when the
        // callback is, not here. Not through WriteProperty, because Changed does not fire.
        if (IsCallback(self, key))
        {
            _bridge.StoreValue(L, self.Callbacks, key, 3);
            return 0;
        }

        // Position, Orientation, Rotation and WorldPivot are views on the CFrame, so a
        // write to one of them is a write to that.
        if (IsDerivedFromCFrame(self, key))
            return WriteDerivedFromCFrame(L, self, key, 3);

        // And a CFrame written straight moves the part, so the views change with it.
        if (key == "CFrame" && self.IsA("BasePart"))
        {
            if (WriteProperty(L, self, key, 3))
                RaiseMoved(self);

            return 0;
        }

        // Every property Roblox marks read-only, from the reflection database.
        if (RobloxReflection.FindProperty(self.ClassName, key)?.Scriptability == Scriptability.Read)
            return L.RaiseError($"{key} is a read-only property");

        WriteProperty(L, self, key, 3);
        return 0;
    }

    /// <summary>
    /// Stores the value at <paramref name="idx"/> as a property, raising <c>Changed</c> if
    /// that actually changed it.
    /// </summary>
    /// <remarks>
    /// Shared with the tween stepper, which writes properties on the emulator's own
    /// behalf: a script watching a property has no way to tell who wrote it, and in
    /// Roblox a tween fires these too.
    /// </remarks>
    private bool WriteProperty(Lua L, RobloxInstance self, string key, int idx)
    {
        int value = L.AbsIndex(idx);
        int before = L.Top;

        if (TruncateAtNul(L, value))
            value = L.Top;

        try
        {
            if (!PrepareSoundWrite(L, self, ref key, ref value) || !_bridge.StoreValue(L, self.Properties, key, value))
                return false;
        }
        finally
        {
            if (L.Top > before)
                L.Pop(L.Top - before);
        }

        InvalidateLayout(self, key);
        InvalidateScene(self);

        // A client's Path2D throws its kept curve away on a property write (measured: Thickness), but
        // not on losing its parent, by Destroy or by `Parent = nil` (measured too).
        if (self.ClassName == "Path2D" && key != "Parent")
            ForgetSize(self);

        self.RaiseChanged(key);
        SoundWritten(L, self, key);

        if (key == "Interactable")
            RefreshGuiStates([self]);

        return true;
    }

    /// <summary>
    /// A string on its way into a property, cut at its first NUL as a real client cuts it.
    /// </summary>
    /// <remarks>
    /// Measured: <c>part.Name = "Kc\0it"</c> reads back as "Kc", and the same holds for
    /// <c>Text</c>, a value object's <c>Value</c> and <c>Decal.Texture</c> - every string
    /// property goes through a C string in a real client. **Attributes do not**:
    /// <c>SetAttribute("k", "a\0b")</c> keeps all three bytes, so this must not move into
    /// the bridge's capture, which attributes share. An anti-tamper payload sets a Name
    /// holding a NUL and reads it back, so the length is the measurement.
    /// </remarks>
    private static string PropertyText(Lua L, int idx)
    {
        string text = L.CheckString(idx);
        int nul = text.IndexOf('\0');

        return nul < 0 ? text : text[..nul];
    }

    /// <summary>
    /// Pushes the string at <paramref name="idx"/> cut at its first NUL and returns true,
    /// or leaves the stack alone and returns false when there is nothing to cut.
    /// </summary>
    /// <remarks>
    /// Works on the bytes rather than on a managed string, so a property holding
    /// something that is not UTF-8 is stored as it arrived rather than re-encoded.
    /// </remarks>
    private static bool TruncateAtNul(Lua L, int idx)
    {
        if (L.TypeOf(idx) != LuaType.String)
            return false;

        byte[] bytes = L.ToBytes(idx) ?? [];
        int nul = Array.IndexOf(bytes, (byte)0);

        if (nul < 0)
            return false;

        L.PushBytes(bytes.AsSpan(0, nul));
        return true;
    }

    // ---------------------------------------------------- signal metatable

    private void InstallSignalMetatable(Lua L)
    {
        L.CreateTable(0, 5);

        L.CreateTable(0, 5);
        int methodsIdx = L.AbsIndex(-1);

        L.SetHostFunction(methodsIdx, "Connect", lua => Connect(lua, once: false));
        L.SetHostFunction(methodsIdx, "connect", lua => Connect(lua, once: false));
        L.SetHostFunction(methodsIdx, "Once", lua => Connect(lua, once: true));
        L.SetHostFunction(methodsIdx, "ConnectParallel", lua => Connect(lua, once: false));

        L.SetHostFunction(methodsIdx, "Wait", WaitForSignal);

        _signalMethodsRef = L.Ref(-1);
        L.Pop();

        // Measured in Studio: each read of a method is a new function (`s.Connect == s.Connect` is
        // false), and any other key, read or written, raises without a position.
        L.SetHostFunction(-1, "__index", lua =>
        {
            if (lua.TypeOf(2) == LuaType.String && lua.ToStringValue(2) is { } key)
            {
                lua.GetRef(_signalMethodsRef);
                lua.RawGetField(-1, key);

                if (lua.IsFunction(-1) && lua.CloneAnyFunction(-1))
                    return 1;

                lua.Pop(2);
            }

            return RaiseBare(lua, $"{SignalKeyText(lua, 2)} is not a valid member of RBXScriptSignal");
        });

        L.SetHostFunction(-1, "__newindex", lua =>
            RaiseBare(lua, $"{SignalKeyText(lua, 2)} is not a valid member of RBXScriptSignal"));

        // A new object per read, so equality is the signal's, not the object's.
        L.SetHostFunction(-1, "__eq", lua =>
        {
            int a = _bridge.SignalHandleAt(lua, 1);
            lua.PushBoolean(a >= 0 && a == _bridge.SignalHandleAt(lua, 2));
            return 1;
        });

        L.SetHostFunction(-1, "__tostring", lua =>
        {
            RobloxSignal? signal = _bridge.ToSignal(lua, 1);
            lua.PushString($"Signal {(signal is null ? "?" : SignalDisplayName(signal))}");
            return 1;
        });

        L.PushString("RBXScriptSignal");
        L.SetField(-2, "__type");

        L.PushString("The metatable is locked");
        L.SetField(-2, "__metatable");

        L.SetUserdataMetatable(RobloxBridge.SignalTag);
    }

    private int _signalMethodsRef = -1;

    /// <summary>
    /// What a client's <c>tostring</c> calls a signal: the event's own name, with a property or
    /// attribute signal named for what it watches (<c>SizeChanged</c>, <c>FooAttributeChanged</c>).
    /// Measured in Studio.
    /// </summary>
    internal static string SignalDisplayName(RobloxSignal signal)
    {
        string name = signal.EventName;
        int colon = name.IndexOf(':');
        return colon < 0 ? name : name[(colon + 1)..] + name[..colon];
    }

    /// <summary>A key as a client's "not a valid member" error writes it. Runs no metamethod.</summary>
    private static string SignalKeyText(Lua L, int idx) => L.TypeOf(idx) switch
    {
        LuaType.String => L.ToStringValue(idx) ?? "",
        LuaType.Number => FormatNumber(L.ToNumber(idx)),
        LuaType.Boolean => L.ToBoolean(idx) ? "true" : "false",
        LuaType.Nil => "nil",
        _ => L.TypeName(idx),
    };

    private static string FormatNumber(double value) =>
        value == Math.Floor(value) && Math.Abs(value) < 1e15
            ? ((long)value).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Raises with no position in front, as a client's instance and signal errors are.</summary>
    private static int RaiseBare(Lua L, string message)
    {
        L.PushString(message);
        return -1;
    }

    private int Connect(Lua L, bool once)
    {
        RobloxSignal? signal = _bridge.ToSignal(L, 1);
        if (signal is null)
            return L.RaiseError("attempt to connect to something that is not a signal");

        if (ConnectRefusal(L, signal) is { } refusal)
            return L.RaiseError(refusal);

        if (!L.IsFunction(2))
            return L.RaiseError("Connect expects a function");

        L.PushValue(2);
        int handlerRef = L.Ref(-1);
        L.Pop();

        // getconnections reports the thread that made the connection, which is only
        // available here.
        L.PushThread();
        int threadRef = L.Ref(-1);
        L.Pop();

        RobloxSignal.Connection connection = signal.Connect(new RobloxSignal.Connection(handlerRef, once, threadRef)
        {
            ThreadTag = L.GetThreadData(),
        });

        int handle = _bridge.RegisterConnection(connection);

        PushConnection(L, signal, connection, handle);
        return 1;
    }

    /// <summary>
    /// <c>signal:Wait()</c>: blocks until the signal fires and returns its arguments.
    /// </summary>
    /// <remarks>
    /// It refuses when nothing is left that could raise the signal, rather than for a list
    /// of signals the emulator never raises. The list was wrong as soon as one of them
    /// started firing, and could not see that a script which defers a
    /// <c>firetouchinterest</c> will raise <c>Touched</c> itself. What can still happen is
    /// known exactly: scheduled work, running tweens, frame handlers and queued events are
    /// all there is.
    /// </remarks>
    private int WaitForSignal(Lua L)
    {
        RobloxSignal? signal = _bridge.ToSignal(L, 1);
        if (signal is null)
            return L.RaiseError("attempt to wait on something that is not a signal");

        if (ConnectRefusal(L, signal) is { } refusal)
            return L.RaiseError(refusal);

        // Measured in a client: a Wait in a coroutine the script resumed suspends it, as task.wait
        // does (landmine 42), and Luraph v15.2 reads coroutine.status to check. The thread is
        // resumed with the event's arguments at the next drain after the event.
        if (_context.CanYield?.Invoke(L) == true && _context.ResumeParked is { } resume)
        {
            L.PushThread();
            int threadRef = L.Ref(-1);
            L.Pop();
            IntPtr thread = L.State;
            RobloxSignal.Connection? parked = null;

            parked = signal.Connect(new RobloxSignal.Connection(Lua.NoRef, once: true, Lua.NoRef)
            {
                Waiter = (lua, first, count) =>
                {
                    var values = new int[count];
                    for (int i = 0; i < count; i++)
                        values[i] = lua.Ref(first + i);

                    signal.Disconnect(parked!);
                    resume(threadRef, thread, values, $"{signal.Name}:Wait");
                },
            });

            return Lua.YieldReturn;
        }

        int[]? arguments = null;
        bool waiting = true;

        RobloxSignal.Connection connection = signal.Connect(
            new RobloxSignal.Connection(Lua.NoRef, once: true, Lua.NoRef)
            {
                Waiter = (lua, first, count) =>
                {
                    if (!waiting)
                        return;

                    arguments = new int[count];
                    for (int i = 0; i < count; i++)
                        arguments[i] = lua.Ref(first + i);
                },
            });

        string? interrupted = _context.BlockUntil!(L, () => arguments is not null || !CanAnythingFire());

        waiting = false;
        signal.Disconnect(connection);

        if (interrupted is not null)
            return L.RaiseError(interrupted);

        if (arguments is null)
        {
            return L.RaiseError(
                $"{signal.Name}:Wait() would yield forever: nothing is scheduled or running that could " +
                "raise this event, and the emulator does not raise it by itself. " +
                "Use Connect if the script only needs the handler registered.");
        }

        L.RawCheckStack(arguments.Length);

        foreach (int argument in arguments)
        {
            L.GetRef(argument);
            L.Unref(argument);

            // The waiter was given these on the thread that pumps events.
            if (_bridge.MissingToSee(L, _bridge.ToInstance(L, -1)) != ThreadCapabilities.None)
            {
                L.Pop();
                L.PushNil();
            }
        }

        return arguments.Length;
    }

    /// <summary>Whether letting time pass could run anything at all.</summary>
    private bool CanAnythingFire() =>
        _context.HasRunnableTasks!() ||
        _bridge.HasDispatchableEvents ||
        _running.Any(tween => tween.IsRunning) ||
        CanASoundFire() ||
        HasFrameListeners;

    private static Lua CheckEnumSelf(Lua L)
    {
        if (L.TypeOf(1) != LuaType.Table)
            throw new LuauArgumentException(1, "Enum", L.TypeName(1));
        return L;
    }

    private static void CheckConnectionSelf(Lua L)
    {
        if (L.TypeOf(1) != LuaType.Userdata || L.UserdataTag(1) != RobloxBridge.ConnectionTag)
            throw new LuauArgumentException(1, "RBXScriptConnection", L.TypeName(1));
    }

    private unsafe void PushConnection(Lua L, RobloxSignal signal, RobloxSignal.Connection connection, int handle)
    {
        IntPtr block = L.NewUserdata(sizeof(int), RobloxBridge.ConnectionTag);
        *(int*)block = handle;

        // Built per connection rather than shared, because a connection's metatable
        // closes over the signal it belongs to.
        L.CreateTable(0, 3);

        L.CreateTable(0, 3);

        // A real connection's Disconnect checks its self, so `c.Disconnect(nil)` is an
        // argument error there and was a silent disconnect here. Luraph's anti-tamper calls
        // exactly that and compares the text.
        L.SetHostFunction(-1, "Disconnect", lua =>
        {
            CheckConnectionSelf(lua);
            signal.Disconnect(connection);
            connection.Release(lua);
            return 0;
        });

        L.SetHostFunction(-1, "disconnect", lua =>
        {
            CheckConnectionSelf(lua);
            signal.Disconnect(connection);
            connection.Release(lua);
            return 0;
        });

        // Connected is answered live, through a metatable on the method table rather than
        // as a field in it. A plain field is written once, at Connect, so it still read
        // true after Disconnect - and polling it is how a script waits for one.
        L.CreateTable(0, 1);

        L.SetHostFunction(-1, "__index", lua =>
        {
            if (lua.CheckString(2) != "Connected")
            {
                lua.PushNil();
                return 1;
            }

            lua.PushBoolean(connection.Connected);
            return 1;
        });

        L.SetMetatable(-2);

        L.SetField(-2, "__index");

        L.PushString("RBXScriptConnection");
        L.SetField(-2, "__type");
        L.MarkOpaque(-1);

        L.SetMetatable(-2);
    }

    // ----------------------------------------------------------- enums

    private int _enumTableRef = -1;
    private int _enumItemMetatableRef = -1;

    /// <summary>
    /// Where an enum's metatable keeps the enum's own name, for managed code that needs the
    /// string rather than the table <c>EnumItem.EnumType</c> now holds.
    /// </summary>
    private const string EnumNameKey = "__enumName";

    private void InstallEnums(Lua L)
    {
        BuildEnumItemMetatable(L);

        L.CreateTable(0, RobloxEnums.Definitions.Count);
        int enumRootIdx = L.AbsIndex(-1);

        // Behind the metatable rather than beside the enums, so that a script walking Enum
        // with pairs still meets nothing but enums.
        L.CreateTable(0, 1);
        L.CreateTable(0, 1);
        L.SetHostFunction(-1, "GetEnums", lua =>
        {
            lua.CreateTable(RobloxEnums.Definitions.Count, 0);
            lua.GetRef(_enumTableRef);
            int index = 0;

            foreach (string enumName in RobloxEnums.Definitions.Keys)
            {
                lua.RawGetField(-1, enumName);
                lua.RawSetI(-3, ++index);
            }

            lua.Pop();
            return 1;
        });
        L.SetField(-2, "__index");
        SealEnumMetatable(L, "Enums");
        L.SetHostFunction(-1, "__tostring", static lua =>
        {
            lua.PushString("Enums");
            return 1;
        });
        L.SetMetatable(enumRootIdx);

        foreach (KeyValuePair<string, RobloxEnumItem[]> definition in RobloxEnums.Definitions)
        {
            string enumName = definition.Key;
            RobloxEnumItem[] items = definition.Value;

            L.CreateTable(0, items.Length + 3);
            int enumIdx = L.AbsIndex(-1);

            foreach (RobloxEnumItem item in items)
                PushNewEnumItem(L, enumIdx, item.Name, item.Value);

            // GetEnumItems is stored as a raw field so the __index below, which exists
            // only to reject unknown members, never sees it.
            L.SetHostFunction(enumIdx, "GetEnumItems", lua =>
            {
                lua.CreateTable(items.Length, 0);

                for (int i = 0; i < items.Length; i++)
                {
                    PushEnumItem(lua, enumName, items[i].Name);
                    lua.RawSetI(-2, i + 1);
                }

                return 1;
            });

            // Both answer nil for no match, which is what they are for: the way to ask
            // without raising. The item is found in managed code first because pushing a
            // name the enum lacks would raise - landmine 9.
            // Self is checked first, as a client does: `Enum.Axis.FromName()` is "missing
            // argument #1 (Enum expected)" there, not a complaint about the name.
            L.SetHostFunction(enumIdx, "FromName", lua =>
                PushMatchingEnumItem(lua, enumName, items, CheckEnumSelf(lua).CheckString(2), null));

            L.SetHostFunction(enumIdx, "FromValue", lua =>
                PushMatchingEnumItem(lua, enumName, items, null, CheckEnumSelf(lua).CheckNumber(2)));

            // Reading an undefined member of a defined enum is a typo; say so at the
            // point of use rather than yielding nil and failing later.
            L.CreateTable(0, 3);
            L.SetHostFunction(-1, "__index", lua =>
            {
                string missing = lua.CheckString(2);
                return lua.RaiseError($"{missing} is not a valid member of Enum.{enumName}");
            });

            // "Enum.KeyCode", which a client gives and this did not. A function, not the
            // string: luaL_tolstring calls __tostring through luaL_callmeta, so a string
            // there is called and fails.
            string display = $"Enum.{enumName}";
            L.SetHostFunction(-1, "__tostring", lua =>
            {
                lua.PushString(display);
                return 1;
            });

            // The name in a form managed code can read with the raw getters, so nothing
            // that needs the string has to run a __tostring to get it - the layout and the
            // scene must not run a script's code at all (landmines 16 and 17), and a table
            // a script passed in place of an Enum could carry anything. It is a key no
            // client has; the alternative was a field on the enum table itself, which
            // `pairs(Enum.KeyCode)` would then visit as if it were an item.
            L.PushString(enumName);
            L.SetField(-2, EnumNameKey);

            SealEnumMetatable(L, "Enum");
            L.SetMetatable(enumIdx);

            L.SetField(enumRootIdx, enumName);
        }

        L.PushValue(enumRootIdx);
        _enumTableRef = L.Ref(-1);
        L.Pop();

        L.SetGlobal("Enum");
    }

    /// <summary>
    /// What <c>typeof</c>, <c>type</c> and <c>getmetatable</c> say of what the metatable on top
    /// of the stack is for: the name given, "userdata" and nothing.
    /// </summary>
    private static void SealEnumMetatable(Lua L, string typeName)
    {
        L.PushString(typeName);
        L.SetField(-2, "__type");

        L.PushString("The metatable is locked");
        L.SetField(-2, "__metatable");

        L.MarkOpaque(-1);
    }

    /// <summary>
    /// Builds the metatable shared by every EnumItem.
    /// </summary>
    /// <remarks>
    /// Shared rather than per-item: there are over a thousand items across the defined
    /// enums, and <c>__tostring</c> can derive "Enum.Type.Name" from the item's own Name
    /// and the name its Enum's metatable carries, so none of them need a closure of their
    /// own.
    /// </remarks>
    private void BuildEnumItemMetatable(Lua L)
    {
        L.CreateTable(0, 3);

        // EnumItem:IsA(enumName), the one method an item has. It lives behind __index so
        // that pairs over an item still sees Name, Value and EnumType alone, and in this
        // shared table so that every item's IsA is the same function, as in a client.
        L.CreateTable(0, 1);
        L.SetHostFunction(-1, "IsA", lua =>
        {
            if (lua.TypeOf(1) != LuaType.Table)
                throw new LuauArgumentException(1, "EnumItem", lua.TypeName(1));

            string enumName = lua.CheckString(2);
            lua.PushBoolean(ReadEnumName(lua, 1) == enumName);
            return 1;
        });
        L.SetField(-2, "__index");

        L.SetHostFunction(-1, "__tostring", lua =>
        {
            string enumType = ReadEnumName(lua, 1) ?? "?";

            lua.GetField(1, "Name");
            string name = lua.ToStringValue(-1) ?? "?";
            lua.Pop();

            lua.PushString($"Enum.{enumType}.{name}");
            return 1;
        });

        SealEnumMetatable(L, "EnumItem");

        L.PushValue(-1);
        _enumItemMetatableRef = L.Ref(-1);
        L.Pop(2);
    }

    /// <remarks>
    /// <c>EnumType</c> is a reference to the Enum itself, as Roblox documents it, not the
    /// enum's name - which is worth stating because it was a string here for twenty-nine
    /// rounds and reads naturally as one. The reference is the enum's own table, so an item
    /// and its enum point at each other; a cycle the collector handles, and the same one a
    /// client has. The enum's metatable carries the name for whatever needs the string.
    /// </remarks>
    private void PushNewEnumItem(Lua L, int enumIdx, string itemName, int value)
    {
        L.CreateTable(0, 3);

        L.PushString(itemName);
        L.SetField(-2, "Name");

        L.PushInteger(value);
        L.SetField(-2, "Value");

        L.PushValue(enumIdx);
        L.SetField(-2, "EnumType");

        L.GetRef(_enumItemMetatableRef);
        L.SetMetatable(-2);

        L.SetField(enumIdx, itemName);
    }

    /// <summary>
    /// The name of the enum an EnumItem belongs to, or null if the value at
    /// <paramref name="itemIdx"/> is not one of ours.
    /// </summary>
    /// <remarks>
    /// Raw throughout, and deliberately: the value may be a table a script built to look
    /// like an EnumItem, and an <c>__index</c> or <c>__tostring</c> of its own would
    /// otherwise run here - from the layout and the scene as well, where no script code may
    /// run at all.
    /// </remarks>
    internal static string? ReadEnumName(Lua L, int itemIdx)
    {
        int absolute = L.AbsIndex(itemIdx);

        if (L.RawGetField(absolute, "EnumType") != LuaType.Table)
        {
            L.Pop();
            return null;
        }

        if (!L.GetMetatable(-1))
        {
            L.Pop();
            return null;
        }

        string? name = L.RawGetField(-1, EnumNameKey) == LuaType.String ? L.ToStringValue(-1) : null;
        L.Pop(3);
        return name;
    }

    private int PushMatchingEnumItem(
        Lua L, string enumName, RobloxEnumItem[] items, string? name, double? value)
    {
        foreach (RobloxEnumItem item in items)
        {
            if (item.Name == name || item.Value == value)
            {
                PushEnumItem(L, enumName, item.Name);
                return 1;
            }
        }

        L.PushNil();
        return 1;
    }

    /// <summary>Pushes an existing EnumItem by name, or nil if the emulator does not define it.</summary>
    private void PushEnumItem(Lua L, string enumName, string itemName)
    {
        L.GetRef(_enumTableRef);

        if (L.GetField(-1, enumName) != LuaType.Table)
        {
            L.Pop(2);
            L.PushNil();
            return;
        }

        L.GetField(-1, itemName);
        L.Remove(-2);
        L.Remove(-2);
    }

    // --------------------------------------------------------- globals

    private void InstallGlobals(Lua L)
    {
        _bridge.PushInstance(L, DataModel);
        L.SetGlobal("game");

        _bridge.PushInstance(L, DataModel);
        L.SetGlobal("Game");

        _bridge.PushInstance(L, DataModel.FindFirstChild("Workspace")!);
        L.SetGlobal("workspace");

        _bridge.PushInstance(L, DataModel.FindFirstChild("Workspace")!);
        L.SetGlobal("Workspace");

        // `script` is what a LocalScript sees; executors supply a detached one.
        var script = new RobloxInstance("LocalScript", "EmulatedScript");
        _bridge.PushInstance(L, script);
        L.SetGlobal("script");

        InstallInstanceConstructor(L);

        // These are the executor's own rather than the client's, which is what
        // isexecutorclosure has to report about them.
        _context.Vm.HostFunctionsAreExecutorApi = true;
        InstallExecutorInstanceGlobals(L);
        InstallInstanceFireGlobals(L);
        InstallSignalGlobals(L);
        InstallReflectionGlobals(L, _context);
        InstallDrawing(L);
        _context.Vm.HostFunctionsAreExecutorApi = false;

        // A plain Roblox client has require, so it is the client's rather than the
        // executor's and isexecutorclosure must report it as such.
        InstallRequire(L);

        L.PushTypeFunction();
        L.SetGlobal("type");

        L.SetGlobalHostFunction("typeof", lua => TypeOf(lua));
        L.SetGlobalHostFunction("gcinfo", lua =>
        {
            lua.PushInteger((int)(_context.Vm.TotalBytes / 1024));
            return 1;
        });
    }

    // --------------------------------------------- executor instance globals

    private RobloxInstance? _hiddenUi;

    /// <summary>
    /// <c>cloneref</c>, <c>compareinstances</c>, <c>getinstances</c>,
    /// <c>getnilinstances</c> and <c>gethui</c>.
    /// </summary>
    /// <remarks>
    /// These are cheap here only because the instance graph is managed: the bridge
    /// already holds every instance Luau has been handed, and one userdata per instance,
    /// so the whole group is bookkeeping rather than engine access.
    ///
    /// The honest limit on <c>getinstances</c> is that the emulator's registry holds the
    /// instances Luau has seen, not every object a real client would have allocated.
    /// There is no separate engine-side instance list for it to miss, so for this
    /// emulator the two are the same set.
    /// </remarks>
    private void InstallExecutorInstanceGlobals(Lua L)
    {
        L.SetGlobalHostFunction("cloneref", lua =>
        {
            RobloxInstance instance = _bridge.CheckInstance(lua, 1);
            _bridge.PushInstanceReference(lua, instance);
            return 1;
        });

        L.SetGlobalHostFunction("compareinstances", lua =>
        {
            RobloxInstance a = _bridge.CheckInstance(lua, 1);
            RobloxInstance b = _bridge.CheckInstance(lua, 2);

            lua.PushBoolean(ReferenceEquals(a, b));
            return 1;
        });

        L.SetGlobalHostFunction("getinstances", lua =>
        {
            _bridge.PushInstanceList(lua, _bridge.KnownInstances);
            return 1;
        });

        L.SetGlobalHostFunction("getnilinstances", lua =>
        {
            // "Currently unparented, and no longer part of the DataModel hierarchy." The
            // DataModel itself has no parent but is the hierarchy, so it is excluded.
            _bridge.PushInstanceList(
                lua,
                [.. _bridge.KnownInstances.Where(i => i.Parent is null && !ReferenceEquals(i, DataModel))]);

            return 1;
        });

        L.SetGlobalHostFunction("gethui", lua =>
        {
            _bridge.PushInstance(lua, GetHiddenUi());
            return 1;
        });

        // getscripts is the instance list narrowed to LuaSourceContainer, which is the
        // class Script, LocalScript and ModuleScript share. CoreScripts are excluded in
        // Roblox and there are none here to exclude: this emulator loads no CoreGui
        // scripts. What it does *not* claim is that any of them is running - see
        // getrunningscripts, which is not implemented for exactly that reason.
        L.SetGlobalHostFunction("getscripts", lua =>
        {
            _bridge.PushInstanceList(
                lua,
                [.. _bridge.KnownInstances.Where(i =>
                    RobloxClassHierarchy.IsA(i.ClassName, "LuaSourceContainer"))]);

            return 1;
        });

        // The rest of sUNC's Scripts group needs something this emulator does not have: a
        // Roblox script that is actually running. Each is installed as a refusal naming
        // the reason rather than left absent, so a script calling one is told why instead
        // of getting "attempt to call a nil value" - the same choice loadstring makes.
        UnsupportedApi.Install(
            L, _context, "getrunningscripts",
            "no Roblox script runs here. The only code running is the chunk the editor " +
            "submitted, which getscripts does not claim is a script instance either");

        // Answerable now that require is real, and this is the whole of sUNC's contract for
        // it: the modules that have *finished* loading, in order, excluding any that errored
        // or were never required. An empty list is therefore a true statement here - no
        // module has been required yet - rather than the "the game loaded none" it would
        // have been while require did not exist.
        L.SetGlobalHostFunction("getloadedmodules", lua =>
        {
            _bridge.PushInstanceList(lua, _loadedModuleOrder);
            return 1;
        });

        UnsupportedApi.Install(
            L, _context, "getsenv",
            "a script here is an object in the emulated tree, not a running thread, so it " +
            "has no environment to hand back. sUNC specifies this call raises for a script " +
            "that is not running, which is every script in this emulator");

        UnsupportedApi.Install(
            L, _context, "getscriptbytecode",
            "an emulated script holds Source, not the compiled bytecode Roblox ships to a " +
            "client. There is nothing to return that a caller could decompile or compare");

        UnsupportedApi.Install(
            L, _context, "getscriptclosure",
            "it is built from a script's bytecode, which an emulated script does not have");

        UnsupportedApi.Install(
            L, _context, "getscripthash",
            "it hashes a script's bytecode, which an emulated script does not have. " +
            "Hashing the Source instead would answer a different question under the same name");

        // nil, not a refusal, and not a stub either: sUNC specifies nil for a thread that
        // belongs to the executor, and every thread here is one - there is no LocalScript
        // or ModuleScript behind any of them to hand back. The refusal that stood here gave
        // the same reason in a form that failed the check rather than passing it, which is
        // the shape of mistake AGENTS.md calls a refusal propping nothing up.
        L.SetGlobalHostFunction("getscriptfromthread", lua =>
        {
            if (lua.TypeOf(1) != LuaType.Thread)
                return lua.RaiseError("getscriptfromthread expects a thread");

            lua.PushNil();
            return 1;
        });
    }

    /// <summary>
    /// The container <c>gethui</c> hands out, created once and parented to CoreGui.
    /// </summary>
    /// <remarks>
    /// In a real executor this exists to hide UI from a game's own scans. There is
    /// nothing scanning here, so what it actually provides is the documented contract: a
    /// stable container that is not part of the place's own tree.
    /// </remarks>
    private RobloxInstance GetHiddenUi()
    {
        if (_hiddenUi is not null)
            return _hiddenUi;

        _hiddenUi = new RobloxInstance("Folder", "EmulatorHiddenUI")
        {
            Parent = DataModel.FindFirstChildOfClass("CoreGui"),
        };

        return _hiddenUi;
    }

    // ------------------------------------------------------- signal globals

    /// <summary>
    /// <c>firesignal</c> and <c>getconnections</c>.
    /// </summary>
    /// <remarks>
    /// <c>firesignal</c> runs the handlers inline, which sUNC requires ("invokes all
    /// connections immediately"). That is safe even though the emulator otherwise queues
    /// events, because the reason for queueing is that engine events are raised from
    /// inside property setters while the tree is being walked. A script calling
    /// firesignal is not inside such a walk.
    /// </remarks>
    private void InstallSignalGlobals(Lua L)
    {
        L.SetGlobalHostFunction("firesignal", lua =>
        {
            RobloxSignal? signal = _bridge.ToSignal(lua, 1);
            if (signal is null)
                return lua.RaiseError("firesignal expects an RBXScriptSignal");

            FireInline(lua, signal, 2, lua.Top - 1);
            return 0;
        });

        // A signal fired "as the server" has no server to reach. Every other emulated
        // signal is the emulator's own object and firing it is bookkeeping, which is why
        // firesignal above is real; replicatesignal is the one that is not, because its
        // whole contract is the round trip - the documented examples all read an attribute
        // back that a server set in response. Nothing here would set it.
        UnsupportedApi.Install(
            L, _context, "replicatesignal",
            "it asks Roblox to send the signal to the server, and this emulator has no " +
            "server and no replication. Firing the connections locally is what firesignal " +
            "already does and would not be the same thing: nothing would answer");

        L.SetGlobalHostFunction("getconnections", lua =>
        {
            RobloxSignal? signal = _bridge.ToSignal(lua, 1);
            if (signal is null)
                return lua.RaiseError("getconnections expects an RBXScriptSignal");

            // A Wait in progress is not a connection a script made.
            RobloxSignal.Connection[] connections = [.. signal.Snapshot().Where(c => c.Waiter is null)];

            lua.CreateTable(connections.Length, 0);

            for (int i = 0; i < connections.Length; i++)
            {
                PushConnectionObject(lua, signal, connections[i]);
                lua.RawSetI(-2, i + 1);
            }

            return 1;
        });
    }

    /// <summary>
    /// Runs every live connection on <paramref name="signal"/> immediately, with
    /// <paramref name="count"/> arguments taken from the stack at
    /// <paramref name="firstArgument"/>.
    /// </summary>
    /// <remarks>
    /// Immediate rather than queued, for the reason given on <c>firesignal</c>: the queue
    /// exists because engine events are raised from inside property setters mid-walk, and
    /// a script calling one of these is not inside such a walk. The snapshot is taken
    /// before the first handler runs so a handler that disconnects another does not
    /// change who receives this firing, which is what Roblox does.
    /// </remarks>
    private void FireInline(Lua L, RobloxSignal signal, int firstArgument, int count)
    {
        foreach (RobloxSignal.Connection connection in signal.Snapshot())
        {
            if (!connection.Connected || !connection.Enabled)
                continue;

            // Before the call, not after: the handler may raise the same signal again.
            if (connection.Once)
                signal.Disconnect(connection);

            _bridge.CallHandler(L, signal, connection, firstArgument, count);

            if (connection.Once)
                connection.Release(L);
        }
    }

    /// <summary>
    /// Builds the connection object <c>getconnections</c> returns.
    /// </summary>
    /// <remarks>
    /// sUNC specifies this as a custom object with exactly these five fields and five
    /// methods. Every connection the emulator has is made from Luau by the running
    /// script, so <c>LuaConnection</c> is always true and <c>ForeignState</c> always
    /// false; there is no second Luau state here for one to come from. <c>Thread</c> is
    /// the thread that called Connect, recorded at that point because it cannot be
    /// recovered afterwards.
    /// </remarks>
    private void PushConnectionObject(Lua L, RobloxSignal signal, RobloxSignal.Connection connection)
    {
        L.CreateTable(0, 10);
        int objectIdx = L.AbsIndex(-1);

        L.PushBoolean(false);
        L.SetField(objectIdx, "ForeignState");

        L.PushBoolean(true);
        L.SetField(objectIdx, "LuaConnection");

        if (L.GetRef(connection.HandlerRef) != LuaType.Function)
        {
            L.Pop();
            L.PushNil();
        }

        L.SetField(objectIdx, "Function");

        if (connection.ThreadRef == Lua.NoRef || L.GetRef(connection.ThreadRef) != LuaType.Thread)
        {
            if (connection.ThreadRef != Lua.NoRef)
                L.Pop();

            L.PushNil();
        }

        L.SetField(objectIdx, "Thread");

        L.SetHostFunction(objectIdx, "Fire", lua =>
        {
            if (!connection.Connected || !connection.Enabled)
                return 0;

            _bridge.CallHandler(lua, signal, connection, 2, lua.Top - 1);
            return 0;
        });

        L.SetHostFunction(objectIdx, "Defer", lua =>
        {
            if (!connection.Connected || !connection.Enabled)
                return 0;

            Action<Lua, int, int>? defer = _context.DeferCall;
            if (defer is null)
                return lua.RaiseError("Defer: the task scheduler is not installed");

            int argumentCount = lua.Top - 1;
            int restoreTo = lua.Top;

            if (lua.GetRef(connection.HandlerRef) != LuaType.Function)
            {
                lua.Top = restoreTo;
                return 0;
            }

            // The scheduler reads its arguments off the stack, so the handler and the
            // arguments are laid out contiguously above the call's own.
            int handlerIdx = lua.Top;

            for (int i = 0; i < argumentCount; i++)
                lua.PushValue(2 + i);

            defer(lua, handlerIdx, handlerIdx + 1);

            lua.Top = restoreTo;
            return 0;
        });

        L.SetHostFunction(objectIdx, "Disconnect", lua =>
        {
            signal.Disconnect(connection);
            connection.Release(lua);
            return 0;
        });

        L.SetHostFunction(objectIdx, "Disable", _ =>
        {
            connection.Enabled = false;
            return 0;
        });

        L.SetHostFunction(objectIdx, "Enable", _ =>
        {
            connection.Enabled = true;
            return 0;
        });

        // Enabled is answered live rather than written in as a field. sUNC documents it as
        // "whether the connection is currently active", and the object's own Disable,
        // Enable and Disconnect change exactly that, so a boolean written at creation
        // reads wrongly the moment any of them is called. The rest of the fields describe
        // the connection's origin and cannot change, so they stay plain fields.
        L.CreateTable(0, 1);

        L.SetHostFunction(-1, "__index", lua =>
        {
            if (lua.CheckString(2) != "Enabled")
            {
                lua.PushNil();
                return 1;
            }

            lua.PushBoolean(connection.Enabled && connection.Connected);
            return 1;
        });

        L.SetMetatable(objectIdx);
    }

    private void InstallInstanceConstructor(Lua L)
    {
        L.CreateTable(0, 2);

        // So the environment log writes Instance.new("Part") rather than new("Part"),
        // which would not run. The pushed name stays "new", as a real client's is.
        _context.Vm.HostFunctionScope = "Instance";

        L.SetHostFunction(-1, "new", lua =>

        {
            string className = lua.CheckString(1);

            // Refused rather than approximated, which is what this did while the class
            // table was a hand-written subset of Roblox's API: the reflection database is
            // Roblox's own, so a name missing from it is a name the engine does not have,
            // and creating one anyway handed back an object whose every member then
            // reported itself invalid somewhere else entirely.
            //
            // The two refusals are separate because they send a reader to different
            // places. Both lead with the engine's own wording.
            if (RobloxReflection.Class(className) is not { } descriptor)
            {
                return lua.RaiseError(
                    $"Unable to create an Instance of type \"{className}\" - " +
                    "Roblox's reflection database does not define that class");
            }

            ThreadCapabilities missing = _bridge.Missing(lua, ThreadIdentity.RequiredToCreate(className));

            if (missing != ThreadCapabilities.None)
                return lua.RaiseError(ThreadIdentity.Refusal("create", className, missing));

            if (descriptor.Tags.Contains("NotCreatable"))
            {
                return lua.RaiseError(
                    $"Unable to create an Instance of type \"{className}\" - " +
                    $"Roblox tags {className} NotCreatable, so a client cannot create one either" +
                    (descriptor.IsService ? $"; it is reached as game:GetService(\"{className}\")" : ""));
            }

            var instance = new RobloxInstance(className);

            if (!lua.IsNoneOrNil(2))
            {
                RobloxInstance? parent = _bridge.ToInstance(lua, 2);
                if (parent is null)
                    return lua.RaiseError("Instance.new: the second argument must be an Instance or nil");

                _bridge.CheckAccess(lua, parent);
                instance.Parent = parent;
            }

            _bridge.PushInstance(lua, instance);
            return 1;
        });

        L.SetHostFunction(-1, "fromExisting", lua =>
        {
            RobloxInstance self = _bridge.CheckInstance(lua, 1);
            _bridge.PushInstance(lua, self.Clone(value => _bridge.DuplicateValue(lua, value)));
            return 1;
        });

        _context.Vm.HostFunctionScope = null;

        L.SetGlobal("Instance");
    }

    /// <summary>
    /// Implements <c>typeof</c>, which differs from <c>type</c> on Roblox values.
    /// </summary>

    private int TypeOf(Lua L)
    {
        if (L.Top < 1)
            return L.RaiseError("missing argument #1"); // luaL_checkany's own text

        // Userdata carries __type in its metatable; so does every prelude value type, as
        // a plain field on the metatable it is constructed with.
        if (L.GetMetatable(1))
        {
            if (L.GetField(-1, "__type") == LuaType.String)
            {
                string typeName = L.ToStringValue(-1)!;
                L.Pop(2);
                L.PushString(typeName);
                return 1;
            }

            L.Pop(2);

            // A value that carries a metatable and does not name a type is not one of
            // ours, so it answers as what Luau says it is. Guessing from the fields would
            // be guessing about somebody else's table.
            L.PushString(L.TypeName(1));
            return 1;
        }

        // A bare table can still be shaped like a value type - the property tables the
        // managed side builds are, and so is one a script writes by hand - so the shape
        // is all there is to go on.
        if (L.IsTable(1))
        {
            string? inferred = InferPreludeType(L);
            if (inferred is not null)
            {
                L.PushString(inferred);
                return 1;
            }
        }

        L.PushString(L.TypeName(1));
        return 1;
    }

    private static string? InferPreludeType(Lua L)
    {
        if (HasFields(L, 1, "R00", "R11"))
            return "CFrame";

        if (HasFields(L, 1, "X", "Y", "Z"))
            return "Vector3";

        if (HasFields(L, 1, "R", "G", "B"))
            return "Color3";

        if (HasFields(L, 1, "Scale", "Offset"))
            return "UDim";

        // Before Vector2, and the reason this ordering is written down: a UDim2's X and Y
        // are UDims where a Vector2's are numbers, so testing X and Y alone answers
        // "Vector2" for both. The shapes differ one level down, which is where to look.
        if (FieldIsUDimShaped(L, 1, "X") && FieldIsUDimShaped(L, 1, "Y"))
            return "UDim2";

        if (HasFields(L, 1, "X", "Y"))
            return "Vector2";

        return null;
    }

    /// <remarks>
    /// Raw, unlike <see cref="HasFields"/>: the outer table is known to carry no
    /// metatable by the time this runs, but a table reached through one of its fields may
    /// carry anything, and an <c>__index</c> that raised would unwind a Luau error through
    /// this managed frame.
    /// </remarks>
    private static bool FieldIsUDimShaped(Lua L, int idx, string field)
    {
        if (L.RawGetField(L.AbsIndex(idx), field) != LuaType.Table)
        {
            L.Pop();
            return false;
        }

        int inner = L.AbsIndex(-1);
        bool shaped = L.RawGetField(inner, "Scale") != LuaType.Nil;
        L.Pop();

        if (shaped)
        {
            shaped = L.RawGetField(inner, "Offset") != LuaType.Nil;
            L.Pop();
        }

        L.Pop();
        return shaped;
    }

    private static bool HasFields(Lua L, int idx, params string[] fields)
    {
        int absolute = L.AbsIndex(idx);

        foreach (string field in fields)
        {
            bool present = L.GetField(absolute, field) != LuaType.Nil;
            L.Pop();

            if (!present)
                return false;
        }

        return true;
    }
}
