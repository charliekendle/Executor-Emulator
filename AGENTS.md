# Working in this repository with a coding agent

Guidance for a coding agent working in this repository. If you are an agent, read this
before changing anything in `native/` or `src/Emulator.Luau/`: the landmines below each cost
real debugging time and none of them is obvious from the code.

[`docs/ai-handbook.md`](docs/ai-handbook.md) is the map for a session with no earlier context:
state, architecture, recipes, external documentation, known bugs and the backlog. Read it first if
you are new here, then this file.

## What this is

A standalone WPF app that runs Luau scripts on the real Luau VM (0.751, built from source
and linked statically) inside an emulated Roblox executor environment, with an HTTP
inspector so downloaded code can be read before anyone runs it.

**It is not an exploit.** It never injects into or attaches to Roblox. Keep it that way:
anything that would attach to a live Roblox process is out of scope, not a feature to add.

## Commands

```powershell
dotnet build ExecutorEmulator.sln -c Release
dotnet test .\tests\Emulator.Tests\Emulator.Tests.csproj
.\build.ps1 -Test              # native + solution + tests
.\build.ps1 -Publish           # artifacts\ExecutorEmulator\
.\build.ps1 -SkipNative        # reuse the existing LuauHost.dll
.\native\build-native.ps1 -Clean
```

`build.ps1` is PowerShell. Running it from a POSIX shell fails on the first line.

Two warnings are expected and predate current work: `CS0067` on
`RelayCommand.CanExecuteChanged`, and `xUnit1031` on
`GetGcWarnsThatItIsReachabilityBased`, which blocks on `QueryAsync` deliberately.

The first build clones Luau (~70 MB) into `native/luau/`. It is pinned by tag and not
committed.

`build-native.ps1` puts the Visual Studio *installer* directory on PATH before calling
`vcvars64.bat`, because vcvars shells out to `vswhere.exe` by bare name. Without that, a
Visual Studio installed anywhere but its default root fails with
`'vswhere.exe' is not recognized` from inside vcvars — after this script has already found
vswhere perfectly well, which is what makes the message misleading.

## The landmines, in one line each

Each of these was a live bug. They will bite again. The code has a comment at every one
of these sites explaining it; this is the index.

1. **Never let a Luau error unwind through a managed frame.** Host functions go through one
   native trampoline; managed code signals an error by returning -1. Inside a host function
   that calls back into Luau, use `PCall`, not `Call`. The operations that can run a
   metamethod or raise (`GetField`, `SetTable`, `ToDisplayString`, `Equal` and the rest) are
   protected natively and throw `LuauRaisedException`, which `Dispatch` raises again
   unchanged. A new native export that can raise needs the same treatment (`lh_protect`),
   and a `catch (Exception)` around one of these swallows a script's error.
2. **A stop or a timeout stays in force until `LuauVm.ResetControl()`.** The interrupt used to
   disarm itself on firing, so a script that caught the error with `pcall` could not be
   stopped at all. It now raises at every safepoint, so `ResetControl` has to run after a run
   as well as before it, or `QueryAsync` work between runs is stopped by the last one's
   limit. Host code that sleeps reaches no safepoint and must check `LuauVm.Limit` itself.
3. **`lua_setuserdatametatable` registers, it does not apply.** Use
   `Lua.NewUserdataWithMetatable`.
4. **Luau cannot clone a C closure.** `lh_clonecclosure` rebuilds an equivalent one;
   `Lua.CloneAnyFunction` picks the right path.
5. **A yieldable C closure is one with a continuation**, and must use
   `lua_pcallyieldable` — a plain `lua_call` returns normally after a yield and tells you
   nothing.
6. **Do not reintroduce `InvariantGlobalization`.** It makes WPF throw on the first
   `TextBlock` measure.

7. **A `task.wait` is a frame boundary.** It drains the scheduler, steps the tweens and
   dispatches queued events, so both the dispatch loop and the drain loop are reachable
   from inside a handler that waits. Each guards against re-entering itself; removing
   either guard lets a handler that writes a property recurse without bound.
8. **`Lua.RaiseError` does not raise.** It pushes the error object and returns -1 for the
   trampoline to raise from — landmine 1's other half. A helper that calls it and returns a
   value cannot propagate that -1, so the host function returns normally and the error is
   silently dropped. Any helper that can fail returns null and the caller returns -1.
9. **`PushEnumItem` with a name the database lacks is landmine 1.** It resolves an item by
   indexing the enum's table, and that table carries an `__index` that *raises* for an
   unknown member — so pushing a name that is not there unwinds a Luau error through the
   managed frame. Only ever push names the database has. Note `Enum.KeyCode.Unknown` is not
   one of them: rbx-dom calls item 0 `None`.
10. **An instance built per event is a leak.** The bridge caches one userdata per instance
    in the registry and keeps every instance in `KnownInstances`, both permanently. Anything
    created per event — an InputObject, say — must be pooled, or it costs a registry slot
    per occurrence for the life of the VM and fills up `getinstances()`. A signal pushed as a new
    userdata per read is not this: it holds only the signal's handle and takes no slot. A client's
    signals are new per read, and Luraph checks `rawequal`.
11. **`StepFrame` is not a frame rate.** It is called per 25 ms wait slice *and* repeatedly
    inside the pump, which loops until its work settles — so anything fired once per call
    fires as fast as that loop spins, and a handler that queues work keeps the loop alive to
    fire again. Per-frame work is gated on elapsed clock time in `RobloxApi.Frame.cs`. That
    gate is a ceiling, not a pacer: a waiting script's real rate is the wait slice's.
12. **`LuauVm.TryLoad` makes the chunk the executor's own.** It records the chunk name, and
    `isexecutorclosure` answers from that set — so anything compiled through it silently
    reports as executor code. Code compiled on the *emulated client's* behalf must pass
    `registerChunk: false`, or the emulator ends up flattering itself about which half of
    it wrote the function. That means a required ModuleScript **and `Prelude.luau`** — the
    prelude defines Roblox's value types, so `UDim2.new` and `CFrame.new` are the engine's
    functions and a real executor never compiled them. The prelude was registered for
    eight rounds after this landmine was written, because the landmine named the
    ModuleScript case and the prelude did not look like a chunk. If you add a third site
    that compiles on the client's behalf, assume it belongs here too.
13. **The global environment's `__index` is a host function, and it must never raise.** It
    runs on *every* read of a global the shared table does not hold, which is every
    feature-detection miss in every script — landmine 1 at its most reachable. It also
    must keep returning nil for a genuine miss: an undefined global is legal Lua, and
    raising there would break `if syn then`. It reports the name instead
    (`LuauVm.UndefinedGlobalRead`). Reads of a global that *exists* never reach it, so it
    is not on a hot path; a script that misses in a loop is, which is why the report is
    deduplicated per run rather than written per read. The report also names the source and
    line, from `lh_getinfo` — native, reads the call info, runs none of the script's code, so
    it cannot raise. Anything added here must clear that same bar: do not reach for
    `debug.traceback` or anything else that calls back into Luau.

14. **A release build of Luau does not check the types it is handed.** `api_check` compiles
    to nothing, so `lua_getreadonly` on a number reads it as a table pointer and takes the
    process down with 0xC0000005. Check the argument in managed code before the call.
    `NativeBoundaryTests` calls every global function with bad arguments to catch the next
    one. Not every unchecked argument crashes, and the quiet ones are worse: handed anything
    but a table or a userdata, `lua_setmetatable` writes the metatable of that whole **type**
    in the VM (`lapi.cpp`'s `default` branch sets `L->global->mt[ttype(obj)]`), so
    `debug.setmetatable(5, mt)` would change every number and a call with no argument at all
    would do it to nil. That is why `debug.setmetatable` takes a table or a userdata and
    refuses the rest, which is narrower than the Lua 5.1 function it is named after.
15. **Registry slots are reused at once.** Comparing a released reference with a new one finds
    them equal, which is how `Changed` missed every value type; releasing one twice frees
    whoever has the slot now, which is what a second `Disconnect` did. Compare before
    releasing, and release through `Connection.Release`.
16. **The GUI layout is cached, and only `WriteProperty` clears it.** A layout property put
    straight into `RobloxInstance.Properties` keeps the old answer, and so does a new property
    that `BuildNode` reads but `LayoutInputs` does not list. The layout runs in managed code
    where neither Stop nor the timeout reaches, which is why it has a depth limit and a budget
    for `AutomaticSize`: keep both. Text is measured there too, by a function the window gives to
    `RobloxApi.TextMeasurer`. It is called on the VM thread, so it must not touch the window or
    wait for it, and it is null in the tests, where text then says that it is not measured.
17. **The Viewport never asks the VM for anything.** `QueryAsync` waits behind a running script, so
    the VM thread publishes an immutable `GuiScene` from `StepFrame` and the window polls the
    latest. Waiting on the VM there freezes the picture for as long as a script runs. As with
    16, the picture is rebuilt only after `WriteProperty`, and `BuildScene` runs where Stop does
    not reach: keep its item and character limits and its time gate. **It must not run a script's
    code either**: read a value a script stored with the raw getters, never `GetField`, because a
    script's own userdata can carry an `__index`. `Content` keeps its address in `__uri` for this.
18. **An image address is the script's choice, so it is never requested as written.** `ImageAssets`
    takes only a number, or a path that stays inside Roblox's content folder. The user's key goes to
    the Open Cloud address and never to the one it returns, which must be a Roblox host. The size is
    read by `ImageHeader` before anything decodes the file.

19. **Input reaches a handler from inside another handler.** `DeliverPointer` runs in `StepFrame`, so a
    handler that waits lets the next click in. That is what lets a second click end a loop, so do not
    guard it against re-entry as landmine 7's loops are; it has a depth limit instead, because each
    level holds native stack. It follows that everything about an input is worked out before its
    first handler is called. The window only calls `ScriptHost.SendPointer`, which never waits. Between
    runs `HandleInput` runs the handlers, and must arm the timeout and clear up as `Execute` does.
    A pooled InputObject is disconnected at `End`, or a drag script's `input.Changed` hears every
    later press.
20. **`CustomMethod` builds a new closure for every read**, so `hookfunction(player.X, ...)` hooks a
    function nobody else has. A method scripts are likely to hook goes in a table built once, as
    `Kick` and the bindable methods do.

21. **Three things make HTTP requests here and they must not share a User-Agent.** The engine's
    own fetches (`game:HttpGet`, `HttpGetAsync`, `HttpPost`, `HttpService`) send
    `Roblox/WinInet`, `request` sends the executor's name and version, and the emulator's own
    lookups send `ExecutorEmulator/1.0`. One string for all three is not a tidy-up: script
    delivery services gate on this header, and Luarmor's CDN answers anything but
    `Roblox/WinInet` with a stub that kicks the player. The failure names the executor, not the
    header, so it reads as a missing API for as long as you let it. `UserAgentFor` is the one
    place that decides; the honesty note on `EmulatorSettings.UserAgent` is about the emulator's
    own traffic and is not a reason to collapse them.

22. **Describing a value is landmine 1 and landmine 14 at once.** The environment log's
    tracer runs *inside* host frames, on every call a script makes, so `LuaValueText`
    may use nothing that can run a metamethod — `ToDisplayString` on a table with a
    hostile `__tostring` unwinds a Luau error through the managed frame, and the script
    dies with the log's own error. It also may not use `ToStringValue` on a **number**:
    `lua_tolstring` reaches `luaV_tostring`, which does `setsvalue` on the slot, so
    describing a number rewrites the value being described — measured, not assumed, and
    the global write that follows then stores the string `"42"`. A test built on
    `setthreadidentity` would not catch that, because Lua converts a numeric string back
    on the way in. Numbers are read with `ToNumber` and formatted in managed code.
    The same frame rule covers the stack: anything the tracer pushes shifts the results
    a host function has already counted, which `HostFunctionRegistry.CheckBalance`
    catches and reports rather than passing on.
    **Walking a table is the same rule twice.** The log captures a table's contents now, so
    it traverses one — with `lua_rawiter` (`Lua.RawIter`) and never `next`. They look
    interchangeable and are not: `lua_next` raises on an invalid key, so this project's
    `Lua.Next` goes through `lh_protect` and throws `LuauRaisedException`, out of a tracer
    that has no business raising anything, while `lua_rawiter` cannot raise and runs no
    metamethod. It pushes a key and a value per step, so every step pops them and the
    capture checks the top before returning: that is the balance rule above, inside a loop.
    The depth and entry limits are not tidiness either — a script's table can be cyclic, and
    this runs on every call it makes.

23. **An error signalled by returning -1 never reaches a `catch`.** Landmine 8 is about
    the error being dropped; this is about it being *invisible*. Most of the emulated
    APIs fail by pushing an error and returning -1 for the trampoline to raise, so a
    watcher wrapped only around the dispatcher's catch blocks sees nearly no errors at
    all. `Dispatch` therefore reads the error object on the -1 path as well. Anything
    new that wants to observe failures needs both halves.
24. **A host function's own upvalues start at 2.** Every host function is the one native
    trampoline, and `lh_pushhostfunction` slides the managed function's id in underneath as
    Luau upvalue 1 so the trampoline can read it without knowing how many the caller pushed.
    So `Lua.UpvalueIndex(1)` is the id, not yours: use `Lua.HostUpvalueIndex`. Reading the
    wrong one hands back a light userdata, and landmine 14 means nothing checks the type -
    `lua_rawgetfield` on it reads the pointer as a table and takes the process down with
    0xC0000005. That is what happened the first time `PushHostFunction`'s upvalue parameter
    was used, in the twenty-ninth round; it had had no caller in the whole project until
    then. Check the upvalue's type before indexing it even so.
25. **Luau has no proper tail calls, so a forwarder is not transparent.** `return f(...)`
    leaves a frame on the stack, which shifts the error level of everything it forwards to:
    a one-line alias written that way made `Vector3.fromNormalId("x")` blame the prelude
    where `Vector3.FromNormalId("x")` blamed the caller. The first version of the comment
    beside it asserted that Luau optimised the call away, and running it disproved that.
    Where a second *object* running the same code is wanted, clone the function
    (`host.cloneFunction` in the prelude, `Lua.CloneAnyFunction` behind it): a clone shares
    the prototype, so it is the same code at the same depth.

26. **`__newindex` does not make a table read-only, and `__index` is not asked about a key the
    table holds.** Luau consults either metamethod only for a key that is *absent*
    (`luaV_settable` in `lvmutils.cpp` checks the table's `readonly` flag on the present-key
    path and the metamethod on the other), so a `__newindex` written to refuse a write to a
    value type's own fields never runs: `v.X = 0` is a present key and is assigned straight
    through. That is why the sealed value types are `table.freeze`d, and the freeze is why a
    write to a stored field reports Luau's "attempt to modify a readonly table" while a
    write to an alias or an invented name gets `sealFields`' own message. Anything frozen
    cannot then be mutated by the prelude either - `CFrame:Lerp` had been assigning
    `result.X` after construction and had to build the position in. A related one in the
    same area: **`__tostring` must be a function.** `luaL_tolstring` reaches it through
    `luaL_callmeta`, so a plain string there is *called*, and fails.

27. **A host function has two names and they are not interchangeable.** `Entry.Name` is what
    the function is registered and *pushed* under, so it is its Luau debug name and must stay
    bare: `Instance.new` answers "new" in a real client, and `debug.info(f, "n")` reads it.
    `Entry.LogName` is qualified by the table the function lives in, because the environment
    log writes a script that has to run and `new("Part")` would not. The error messages
    (`invalid argument #1 to '…'`) use `Name`; every tracer call uses `LogName`. The
    qualifier comes from `LuauVm.HostFunctionScope`, set around the block that installs a
    table and cleared after it, the way `HostFunctionsAreExecutorApi` is — a module that
    forgets to clear it mislabels whatever registers next, which is why the install loop in
    `ExecutorEnvironment` clears it between modules.

28. **A derived property must read the stored value, not the property.** `Position`,
    `Orientation` and `Rotation` are views on a part's CFrame and `Model.WorldPivot` is a view
    on its pivot, so `PushPropertyValue` asks `PushDerivedFromCFrame` for them. The first
    version of `PivotOf` read `WorldPivot` back through `PushPropertyValue` - which, for a
    model that has none, derives it from `PivotOf`. That is not an exception: it is a stack
    overflow that takes the process down, with a thousand-frame trace of the same four
    methods. `StoredComponents` reads `Instance.Properties` directly and exists for this
    alone. Anything else derived from a property goes the same way.
29. **CFrame arithmetic belongs in managed code, not in the prelude's CFrame.** `GetPivot` is
    `CFrame * PivotOffset` and it is tempting to multiply them by calling the prelude. A
    script can replace the `CFrame` global, so that runs the script's own code inside a
    managed frame, which is landmine 1 with extra steps. `CFrameMath.cs` does the twelve
    components in managed code and only the result goes back out through `CFrame.new`
    (`PushComponents`, which PCalls it). The two Euler conversions there are also not
    interchangeable: `Orientation` is Y-X-Z and `Rotation` is the legacy X-Y-Z, and for one
    rotation matrix a real client answers (17.19, 40.11, -22.92) and (22.02, 37.98, -36.90).

30. **The engine decides whether a key reaches a script, not the window.** Keys from the Viewport
    go through the pointer queue (`PointerAction.KeyDown`, `KeyUp`, `Text`) so that a click and
    the typing after it stay in order, and `PressKey` / `TypeText` drop them unless a `TextBox`
    has the focus. The window sends every key once the canvas has the keyboard, and only marks
    them handled while `GuiScene.TextFocused` says a box is typing, because that scene can be a
    frame behind a click. Moving the gate into the window would drop the first keys after a
    click, and moving it out of the engine would hand the reader's keystrokes to `InputBegan`.
    And **never mark a typing key's `KeyDown` handled**: WPF raises no `TextInput` for one, so
    the first version, which handled every key while a box had the focus, let a user click a
    box and paste into it but not type a single letter. Only the keys that type nothing are
    handled.

31. **Some layout inputs are the engine's, not properties, so landmine 16 does not cover them.**
    A UIPageLayout's position moves during a turn and is nobody's property, so `BuildNode` reads
    it afresh every pass (`PagePosition`) instead of `ReadNode` caching it, and the turn marks the
    layout stale itself. `GuiState`, `CurrentPage`, a box's caret stops and a dragged scroll bar
    are the same kind of state. Anything like them added to the layout or the scene goes on the
    uncached path, or it freezes at its first value and every test that reads it once passes.
32. **A CanvasGroup's objects must stay together in the scene.** The window fades a group by
    pushing one opacity around the run of items that share its `GuiLayer`, so an object of
    another group painted between them splits the group into two pictures. Under Global
    ZIndexBehavior every object in a group is sorted at the group's own ZIndex for that reason
    (`GroupZ`). The items' own `Opacity` leaves the group's out; multiplying it back in is the
    old per-object fade, which darkens where two children overlap.

33. **`type` is the emulator's own, and the prelude must not use it on itself unawares.** Prelude
    value types are tables, and the global `type` answers "userdata" for any table whose metatable
    was passed to `host.markOpaque`. The prelude's own `type` is a local taken before that. A new
    value type needs its metatable in the loop at the end of `Prelude.luau`, or it says "table".
    Two traps on the way: `luaL_typename` honours `__type`, so it answers "Instance" where
    `lua_typename(lua_type())` answers "userdata"; and `table.freeze` refuses a table whose
    metatable is protected, which is why sealing goes through `host.seal`.
34. **A Vector3 is Luau's `vector`, not a table.** Its constant `.X` never reaches a metatable,
    `RawGetField` on one reads a number as a table pointer (landmine 14), and it is single
    precision, so code that compares or snaps needs a tolerance. `ReadValueAt` handles both kinds.
35. **State that is not a property goes in `RobloxInstance.State`**, which `Clone` copies. Curve
    keys and path points are there. Held in a dictionary on `RobloxApi` they would be lost by Clone.

36. **The window's sound player starts late, so the engine must not wait for it or cut it off.** WPF
    takes 0.1 to 0.6 s to open a file, longer than most effects last, so a sound that ends stays in
    the published voices for a while (`PlayerDelay`) for the window to finish. A voice carries the
    position it *began* at: handing over the current one made the player jump to the end, silently,
    with every test green. A new `VoiceKey` is what restarts playback, so change it only for a jump.
    Any property of a Sound goes through `WriteProperty`; `TimePosition` is worked out from the clock.
37. **A Sound in the game is the only thing a script can do that spends the Open Cloud key without the
    Viewport.** `SoundDownloads` takes a number, sends the key to Open Cloud alone, and names each
    asset in the console, because its requests have the `Emulator` source and so no prompt and no
    Inspector entry. The user agreed to that for audio. `PreloadAsync` must go on never starting one.
38. **A callback member is not a property.** `OnInvoke`, `ProcessReceipt` and the rest live in
    `RobloxInstance.Callbacks`, apart from `Properties` and from landmine 35's `State`, because a
    real client never reads one back, fires no `Changed` for it and drops it on `Clone`. Code that
    calls one reads `Callbacks`; a script reads one only through `getcallbackvalue`.
39. **`PushInstance` can push nil for an instance that exists.** It asks whether the thread it is
    pushing onto may see it, so a list built with it gets holes (use `RobloxBridge.PushInstanceList`)
    and engine work that borrows a waiting script's thread would be judged by that script's identity.
    Arguments on their way to a handler are therefore pushed unchecked and checked against the
    *handler's* thread in `StartCallback`. A new way to take an instance from a script needs
    `CheckInstance`, or `ToInstance` and then `CheckAccess`; a new restricted method needs
    `CallRefusal`, unless it goes through `CustomMethod`, which adds it. All of these are off until a
    script first lowers an identity (`IdentitiesDiffer`), so a test that never calls
    `setthreadidentity` proves nothing about them. The identity is in the thread's native tag, next to
    the `checkcaller` mark: carry `GetThreadData()` with a stored handler, not a bool.

40. **Never lower a closure's `nupvalues`.** The comment in `lh_hookfunction` said "shrinking is safe" for
    forty-six rounds, and it is not: Luau computes a closure's size from that count when it frees it, so a
    shrunk one goes back to the wrong size class, and `DUPCLOSURE` steps over that many `CAPTURE`
    instructions. It also made `restorefunction` refuse whenever the hook had fewer upvalues than the
    original. Unused slots are set to nil. Next to it: a `newcclosure` finds its function by its **own
    identity** in a side table, so any code that copies its body to another closure (a clone, a hook) must
    bind the copy too (`lh_cclosure_bind`), or the first call says it is "no longer registered".

41. **The emulator resumes a script's thread with `Resume(from, n, reason)`, never `Resume(from, n)`.**
    The three-argument form is how the environment log learns that a handler or a spawned function is
    running (`IEnvironmentTracer.ThreadResuming`), and so which `#N` each of its lines belongs to. A new
    place that runs a script's function on a thread of its own and uses the two-argument form still
    works, and its lines are silently filed under whichever thread happened to be running. The reason is
    what the line says ran it (`game.Players.PlayerAdded`, `task.delay`), and `LuauVm.MainChunkReason`
    is reserved for a script's own chunk.

42. **`task.wait` yields in some threads and sleeps in others, and the split is deliberate.** It
    yields where Luau allows it and no caller is waiting on the thread to finish: a coroutine the
    script resumed itself, or a body `TaskApi` itself is running (`task.spawn`, `defer`, `delay`,
    a woken waiter). It still sleeps on the main chunk and in event handlers, because the run's
    outcome is read from the first and landmine 19 is built on the second. `Lua.IsResumedByHost`
    is what tells them apart, so a new place that resumes a script's thread must use
    `Resume(from, n, reason)` (landmine 41) or its waits will yield to a caller that does not expect
    it. `Signal:Wait` follows the same rule through `ExecutorContext.CanYield` and is woken through
    `ResumeParked`, a frame after the event. A third wait that blocks should do the same.
    A host function yields by returning `Lua.YieldReturn` (-2), which the trampoline turns into
    `lua_yield`; only with `IsYieldable` true.
43. **`Lua.RaiseError` positions the message, and a re-raise must not.** It puts luaL_where's
    `source:line: ` in front, because a client's engine errors carry it and Luraph reads the line
    number out of them. An error object passed on from a script goes back unchanged
    (`LuauRaisedException.PushError`, or `return -1` after a failed `PCall`): putting it through
    `RaiseError` would position it twice. A host function that only forwards a script's call to
    another, as `__namecall` does, uses `PCallForwarding`, or the callee's errors are positioned at
    the forwarder, which is C, and so get no position at all.

44. **The prelude's functions are C closures, and the linker can merge two forwarders.** Every function
    the prelude exports, and every function in a value type's metatable, is wrapped by
    `lh_pushenginefunction` so that `debug.info` answers as for a client's C function. The wrapper
    shares newcclosure's side table but not its continuation, and **the continuation is what tells
    them apart**: the two forwarders' bodies are byte-identical, MSVC's identical-code folding gave
    them one address, and every engine function became an executor closure until
    `lh_isnewcclosure` compared the continuation too. A new forwarder needs a body or a
    continuation of its own for the same reason. The engine continuation rewrites a string error:
    a `RobloxPrelude:N:` position is taken off, and a message with no position gets the caller's,
    so `error(msg, 2)` in the prelude still blames the script. One wrapper per function object,
    so slots that shared a function still do. The file's own locals call the Luau bodies directly,
    which is why the prelude is not slowed by its own wrappers.

45. **Path2D's arithmetic is float32 in a fixed order, and the order is the specification.** A protected
    script compares its length and tangents to 1e-6, which is below a float32 step at that size, so
    `RobloxApi.Path2D.cs` reproduces a client only bit for bit. Doing a step in double, folding
    `A * (3t)` into `3A * t`, summing the chord table per segment, or changing the 400 chords each
    breaks a check that still looks right to the eye: `(3A*t + 2B)*t + C` matched seven of eight
    tangent components and missed the eighth by 2.7e-5. `docs/fidelity.md` has the order and how it
    was found. Its "invalid parent" error is raised bare, without landmine 43's position, because a
    client's is (measured); `RaiseInvalidParent` is the one place that does it. And copying a source file back with `Copy-Item` keeps its old time, so an incremental
    build skips it and the test you rerun is testing the other version: touch it first.


Also: keep the stack-balance assertion in `ExecutorEnvironment`. It has caught a real leak.


## House rules

- **Add tests for everything.** Follow `tests/Emulator.Tests/`: tests assert real behaviour,
  not existence. A hook must affect a reference captured before the hook. HTTP tests run
  against a real loopback `HttpListener`.
- **Watch for tests that pass without proving anything.** A `newcclosure` yield test built
  on `task.wait` in the main chunk is one, because `task.wait` sleeps that thread rather than
  yielding (landmine 42 says where it yields).
- **Unsupported things raise an error naming the reason.** Never return a plausible-looking
  stub — a stub lets a script continue and fail somewhere unrelated. This is the rule most
  often broken by accident, and usually not by adding a stub on purpose: resolving all 363
  services Roblox defines meant most of them became objects with no members, which reported
  their own methods as invalid until the error was changed to say "is not implemented".
- **An absent global is an unnamed refusal, and the rule covers it.** The rule above is
  easy to read as being about code you wrote; it is also about code you did not. `Drawing`
  was simply missing for eight rounds, so a script reaching for it died on `attempt to
  index nil with 'new'` — which names neither the library nor the reason, and at line 1 of
  a minified chunk names nothing at all. The documentation had the gap recorded accurately
  the whole time, which is exactly why nobody noticed the failure mode. When deciding not
  to build something, install the refusal in the same breath.
- **A refusal that is only cheaper than the real thing is not the right answer.** The rule
  above says an unsupported thing must name its reason; it does not say that naming a reason
  settles the question. `require` sat on the task list as "either a named refusal (minutes)
  or a real one" for three rounds, and the real one took an afternoon because the loadstring
  machinery was already there. Ask what the refusal would be propping up:
  `getloadedmodules` was refusing *because* require did not exist.
- **A refusal naming *a* reason is not the same as naming *the* reason.** The two rules
  above are about whether to refuse. This one is about the text. `MarketplaceService` and
  `TeleportService` both answered "none of its members are emulated", which is true, and
  which tells a reader nothing: a purchase prompt fails because there is no account to
  charge, a teleport because there is no server to go to, and an ownership query because
  Roblox's inventory API wants credentials. Those send a reader three different places. A
  per-class refusal that collapses several distinct reasons into one is the same mistake as
  a stub, one step further back — it looks like an answer about why.
- **Making one thing real moves the failure to the next one, so look there.** With
  `RaycastParams` installed, a script reaches `workspace:Raycast`, which answered "not a
  valid member of Workspace" - a typo's error on a real member. Run the line that comes
  after the thing you built and read what it says.
- **A list in the handoff is a lead, not a count.** The absent datatypes were listed as six
  for five rounds, by grep. Comparing Roblox's datatype directory with what the prelude
  installs found sixteen. It is a lead about *attribution* too, not only about length: ten
  missing `debug` members were recorded for two rounds as "Roblox's own", and four of them
  turned out to be documented by executors and by no Roblox page, one of them by nobody at
  all. Whose a member is decides which half of the library installs it and what
  `isexecutorclosure` must answer about it, so settle that before writing the row.
- **Do not grow the suite by a row per value.** It passed 1,000 tests that way and the user asked
  for it to be cut. Before adding a test, look for the one that already takes that path and extend
  it; put a table that takes one path through the code in a single test that loops over it. To
  remove tests, compare line coverage before and after (a scratch copy with `coverlet.collector`)
  and move anything lost into a test that stays. Coverage does not see a missing assertion, so
  read what each removed test asserted too.
- **Run a new test against the unfixed code, not just the fixed code.** Of the tests written
  for the datatype audit, one passed on both and so proved nothing. An old test can also hold
  the bug in place: `Font.Bold` was asserted false for SemiBold, which the page contradicts.
- **`Prelude.luau` is one function to Luau, which allows it 200 locals.** It has 176 at the top
  level. Put a new group of helpers in a `do` block or a table.
- **Nothing but enums may be enumerable on `Enum`.** A method added there as a plain field
  becomes a 683rd enum to `pairs(Enum)`; `GetEnums` sits behind the metatable instead.
- **Measure the reason before you write it into the refusal.** The ownership queries refuse
  because the inventory API answers HTTP 403 anonymously. That was checked with a request,
  not assumed, and the refusal quotes the status — which is also how
  `GetProductInfo` turned out to be *implementable* rather than refusable: the asset and
  pass endpoints Roblox proxies are public, and they return the documented dictionary key
  for key. One `curl` separated the two cases.
- **And measure somebody else's refusal before you write that one down either.** The rule
  above was read as being about refusals this project writes. Luarmor's "your executor is not
  supported" was recorded in `docs/fidelity.md` and in the handoff as its server's decision,
  made before any script ran, with "the User-Agent is the likely reason, but that was not
  tested with another one" — and an instruction not to test it. Testing it was one `curl` with
  four User-Agents, and it was the header, every time. A guess about why someone else refused
  reads exactly like a finding once it is in the docs, and it stops the next person looking.
- **"Cannot be measured from here" is a claim, and it needs checking too.** A module that
  signals detection by hanging - Luraph and the Goofyscator family spin in
  `while true do end` - produces a timeout that names nothing, and it is tempting to write
  down that the check cannot be observed. It can: replace the signal function's body with
  `error(reason, 0)` in a **scratch copy** and it names the failing check on the first run.
  The twenty-ninth round worked that out and wrote it down; the thirty-first round still
  recorded "cannot be shown to line up, and cannot be from here" in `docs/fidelity.md`, and
  the thirty-second deleted that sentence after one run of the trick already in the notes. A
  hash layout was called uncontrollable in the same breath, and that was wrong as well -
  `next` order follows insertion order, and a search over insertion orders found an exact
  match in a tenth of a second. Before writing that something is unobservable, say what the
  experiment would be and why it is impossible.
- **A script keyed on the environment tells you which reading was wrong.** Spaoy's strings only
  decode while every answer so far is right. In a scratch copy, log each decoded string and each
  block's result: the last block that decodes is the one with the wrong answer, and it can be
  run on its own. Fix what the engine should have said, never the script's case.
- **When a payload fails inside its own VM, read the environment log, do not reason.** A
  protected script's error names its own decrypt routine and nothing else - `buffer access
  out of bounds` at a line in a 400-state dispatch loop, because a key built from hundreds of
  environment measurements came out wrong. There is no way to pick the wrong measurement out
  of that by reading the script. There is a way to see it: run the payload through a
  throwaway harness with `ScriptHost.SetEnvironmentLogging(true)`, dump every event with its
  arguments and its result, and replay the same calls in a real client over the Studio MCP.
  One run of that turned an opaque failure into four named divergences - a default instance
  name, a NUL in a string property, an off-screen `AbsoluteSize` and a buffer node - three of
  which were fixed the same day. Four rounds built that log; this is the round it paid for.
- **The app already recorded the error, so read it before guessing.** A report from the
  console is usually the traceback's last line — `[C] function JSONEncode`, `Script:359` —
  and the message itself is the console entry above it, which is the part that does not get
  copied. `%LOCALAPPDATA%\ExecutorEmulator\runs.json` holds the last 500 runs with their
  `Error` *and* their `Source`, so the failing script and the real message
  ("JSONEncode: cannot encode the number NaN") are one read away. Do not reason about which
  of a function's failure paths it might have been.
- **An output format is an interface, and a script will measure it.** A protected script
  handed `JSONEncode` a table of `{{}, nil, nil, 0/0, 1, 2, 3}` — holes and a NaN, a payload
  nobody sends anywhere — turned the result into a buffer and read bytes out of it. So every
  rule of the encoder is observable: the array-versus-object choice, what a hole becomes,
  how a number is formatted, which characters are escaped and in which case. None of it can
  be inferred from the JSON spec or from what seems reasonable, and the engine moves:
  non-finite numbers became `{"m":null,"t":"numeric","v":"nan"}` in March 2026, where they
  used to be `null`, so a reading from memory is wrong twice over. One Studio session
  measured all of it (`docs/fidelity.md`), and the announcement of that change disagreed
  with the engine about the casing of `"nan"` — the engine won.
- **A third-party script that errors is not evidence until the error has been read.** Forty
  anti-tamper modules were run in the twenty-ninth round and sixteen did not finish. Ten of
  those sixteen were broken before they arrived: a deobfuscator had lost a `local`'s scope,
  renamed every variable in a function to the same name, left an undefined global behind, or
  emitted Lua 5.4 bitwise operators Luau does not have. Counting them as failures of the
  emulator would have put six imaginary gaps in the docs. Read each one, name whose bug it
  is, and say so when you report the count.
- **Each alias of a function is its own object in Roblox, and storing one closure under two
  names is detectable.** `BrickColor.Random == BrickColor.random` was true here and is false
  in a real client, and three anti-tamper modules compare exactly that. The whole class of
  these is the `X.y = X.Y` line in `Prelude.luau`; they are clones now (landmine 25). Any new
  alias goes through `aliasOf`.
- **The console and the HTTP Inspector are different promises.** `PlaceLookup`'s comment
  about the inspector was once read as covering the console too, so four lines of the emulator's own
  HTTP sat in the middle of every script's output. The inspector is the audit trail of what a
  *script* did and must be complete for that; the console is a running commentary and should
  carry what the user asked for. The emulator's own requests to Roblox's hosts, and the
  executor name list in Settings, are left out of the inspector at the user's request
  (`HttpInterceptor.IsHiddenFromInspector`). Both need the `Emulator` source, so a request made
  because a script asked for something must keep a script source. Do not widen it without asking.
  It has been widened once, at the user's request: `ContentProvider:PreloadAsync` fetches from
  Roblox's hosts (`HttpInterceptor.IsPreloadFromRoblox`) skip the prompt, the Inspector and the
  console. They still carry their own source, `ContentProvider`. That is what keeps the Open
  Cloud key off them and a preload to any other host prompted for and shown, so the
  exception is narrow rather than a script becoming the emulator.
  Suppressing a console line is not hiding evidence. Keep the two separate when
  deciding what a new request should emit, and say which one a comment is about.
- **Reading a file as text in Python eats its line endings too.** The rule below is about
  PowerShell's encoding; Python has the same shape of trap for newlines.
  `open(p, encoding='utf-8').read()` translates CRLF to LF, and writing the result back
  with `newline=''` saves LF - so a one-line edit rewrites every line in the file. It
  happened here and had to be converted back. Pass `newline=''` to **both** the read and
  the write, or use the editor. `git diff` shows nothing for such a file, because
  `core.autocrlf` normalises it on the way in; `git status` shows it as modified with an
  empty diff, which is the tell. **Do not check line endings with `grep -c $'\r$'` in Git
  Bash**, either: it counts every line, LF or not, so it reports a pure-LF file as all CRLF.
  Count `b'\r\n'` in Python on the raw bytes. Files here are a mix of LF and CRLF in the
  working tree and that is fine, since git normalises both; what matters is that a file
  does not become mixed.
- **Do not edit a UTF-8 file with PowerShell 5.1's `Get-Content` / `Set-Content`.**
  `Get-Content` reads a BOM-less UTF-8 file as the ANSI codepage, so writing it back
  double-encodes every non-ASCII byte. It mangled `README.md`'s box-drawing characters once
  and had to be reversed byte for byte. Use an editor, or Python.
- **The environment log shows the emulator's own plumbing unless it is kept out.** The
  tracer sits on *every* host call, and several of those are the emulator talking to itself:
  the `host` table `Prelude.luau` is handed (`typeOf`, `entropy`, `cloneFunction` and the
  clock functions) and the value types' own metamethods. A script that called `typeof(x)`
  therefore appears in the log as `typeOf({...})`, which is what the emulator did to answer
  rather than what the script asked - and an `EnumItem` handed to one of them expands to
  pages, because it is a prelude table holding a reference back to its whole `EnumType`.
  Anything added to the `host` table inherits this. Whoever extends the log filters it, or
  the log reports the emulator as if it were the script.
- **A green suite says nothing about the window.**
 Every test here is headless, so a XAML
  change can move, overlap or clip anything and still report every test passing. "Builds clean and the
  tests pass" is the strongest claim available for a UI change and it is a weak one: it
  means the XAML parsed. Say that, and say plainly that the look is unverified, rather than
  letting the test count stand in for having looked. Launching the app and finding no new
  entry in `crash.log` raises it only to "the window loaded".
- **The window can be looked at without a desktop.** A scratch WPF project that references the
  built `ExecutorEmulator.dll` can show `MainWindow` off-screen, set controls by reflection and
  save it with `RenderTargetBitmap`; a popup is a separate visual and is saved separately. Use a
  plain `Application` with `Theme.xaml` merged in, because `App` opens a second window through
  `StartupUri`, and replace `_store` first or the check writes to the user's real settings.
- **A scratch harness keeps its own copy of the DLLs.** (And MSBuild prefers any
  other copy lying in the project's folder to the `HintPath`, without a word.) The screenshot project above, and any
  probe app that references `Emulator.Core`, link against a *copy* in their own output folder.
  Rebuilding the library and re-running the harness therefore tests the old code, and the fix
  you just made looks like it did nothing. Rebuild the harness, not the library. This is the
  same shape as the filtered-build-output rule and it has now cost time twice in one session.
- **Scripts the user supplies for testing are not ours to commit.** Conformance suites and
  anti-tamper modules handed over to measure the emulator against stay out of the repository -
  run them from the scratchpad, through a throwaway harness, and commit only the fixes derived
  from what they *observed*. Ask before assuming a pasted script may be checked in.
- **Never claim something works without running it.** If you cannot verify, say so.
- **Report the actual output when something fails.** Do not paraphrase an error.
- **Do not commit or push unless asked.**
- **Update the docs before reporting a piece of work done.** See the next section. This is
  a rule, not a courtesy.

## Finishing a piece of work

Every time you finish a piece of work — a feature, a fix, a round, anything you are about
to report as done — bring these documents into step **before** you write the report, not
after and not when asked:

| File | Tracked? | What it needs |
|---|---|---|
| `HANDOFF.md` | no (gitignored) | A new round section at the top: a table of what changed and where, the new test count, the decisions worth not reversing, what you verified against unfixed code, and anything you got wrong and corrected. Also update the "Current state" block and the "Next work" list. |
| `NEW_PROMPT.md` | no (gitignored) | Rewritten for whoever picks the project up next: current state, test count, what the last round did so they do not redo it, the task list re-prioritised, and anything newly ruled out. It is a prompt, so it is addressed to them, not a changelog. |
| `docs/` | **yes** | `ai-handbook.md` holds the project's state, known bugs and backlog: update its sections 2, 18 and 19. The rest is the detail. New APIs get a row or a section in `api.md`; "Not implemented" and the limits are in `fidelity.md`; `security.md` and `roadmap.md` cover the rest. Any claim this round made false gets fixed. |
| `README.md` | **yes** | The short front page. Change it only when something on it becomes false or a headline feature lands. **Do not add API detail or a test count to it**: it had grown to 1,074 lines that way and was cut back on purpose. |
| `AGENTS.md` | **yes** | This file. A new landmine if the work found one, and the house rules if the work changed how to work here. |

Why it is a rule: **every one of these files has been wrong at some point** — the README
has claimed the wrong test count twice, listed `filtergc` as missing a round after it
landed, and said input events never fire when they had started to. A stale doc costs the
next session more than the work itself did, because it is believed. If the work changed
what is true, say so in all of them or the change is not finished.

Two specifics that are easy to get wrong:

- **Correct a claim you made yourself.** If a comment or a doc line you wrote this round
  turns out to be wrong, fix it and say so in the handoff rather than quietly deleting it.
  The frame-rate gate was documented as a pacer when it is a ceiling, and the record of that
  correction is more useful than the corrected line alone.
- **Check the test count with `--no-incremental`.** An up-to-date build reports
  "0 Warning(s)" because nothing recompiles, which is not the same as having no warnings.
  And **do not filter the build's output** when the warning count is what you are about to
  claim. Piping through `Select-String "error|Build succeeded"` hid six new xUnit analyzer
  warnings for two rounds of this; the filter that makes the output readable is the filter
  that makes the claim wrong.
- **Close the app before building the solution.** It holds `Emulator.Core.dll` and
  `Emulator.Luau.dll`, so `Emulator.App` fails with MSB3027 — and the failed build has
  already cleaned `ExecutorEmulator.runtimeconfig.json` and `ExecutorEmulator.deps.json`
  out of `bin\Release\net10.0-windows\` without writing them back. An apphost with no
  runtimeconfig cannot resolve a framework, so the next launch demands a .NET Desktop
  Runtime that is installed and fine. The dialog blames the machine; the cause is the
  half-finished build, and rebuilding with the app closed fixes it.

## The API standard

The target is sUNC, <https://docs.sunc.io/>. It is strict: it tests that functions actually
work, not that they exist. **Read the relevant page before implementing anything from it** —
the docs have corrected wrong assumptions here more than once (`lz4decompress` takes no size
argument; `getfunctionhash` must hash constants as well as instructions).

sUNC's own runner does not run outside its place, so the published documentation is what
to measure against. **Do not bring in code from someone else's closed product.** Where
observed behaviour and the docs disagree, prefer the docs and write down why.

## Data, not hand-written tables

`src/Emulator.Core/Roblox/ReflectionDatabase.json.gz` is Roblox's own reflection database,
vendored from rbx-dom (MIT, pinned commit; see `ReflectionDatabase.md`). 983 classes, 4,368
property descriptors, 9,145 defaults, 682 enums. The class tree, the service list, the enums
and property defaults all read from it.

If you are about to hand-write a table of Roblox classes, enums, services or defaults:
**don't**. It is already in the database, and the hand-written tables that used to hold
105 classes, 25 services and 34 enums have been deleted in favour of it. A hand-written
table is also how `Enum.KeyCode.Space.Value` came to be 7 instead of 32 — wrong, silently,
for every script comparing against a literal.

rbx-dom has **no events**, which is why the events used to be the one hand-written table
here, answering for every class alike - a Frame had `Touched` and no TextBox had `Focused`.
They now come from Roblox's API dump of the same build, `RobloxApiDump.json.gz`, and that
file's `.md` says how to refresh it. It holds every function, property and callback too, with
per-member security, and member resolution reads it last: a real member the emulator does
not build answers "is not implemented", and only a name the dump lacks is "not a valid
member". So a new member does not need a refusal of its own to stop reading as a typo, but
it does if the reason is more than "not built" - that is what `UnreachableMemberReason` is
for. This is also the place to go the next time something is missing from rbx-dom.

rbx-dom cannot answer thread identity: it folds Roblox's security levels into one scriptability
field, so it cannot tell "not bound to Luau" from "needs a higher identity". The API dump can, and
`setthreadidentity` enforces it from there (landmine 39). Which services are hidden and which
classes cannot be created are in neither, so those two lists in `ThreadIdentity.cs` are
measurements, and are the exception to the rule above.

## Layout

| Path | Role |
|---|---|
| `native/LuauHost/` | C ABI (`lh_*`) over a statically linked Luau |
| `src/Emulator.Luau/` | `LibraryImport` P/Invoke, `Lua` stack struct, `LuauVm` |
| `src/Emulator.Core/` | Executor APIs, sandbox, HTTP interception, Roblox model |
| `src/Emulator.App/` | WPF, AvalonEdit, dark theme |
| `tests/Emulator.Tests/` | The suite, including a real loopback HTTP server |

One Luau state, owned by one thread (`ScriptHost`). Everything touching the VM goes through
`ScriptHost.InvokeAsync` / `QueryAsync`. The deliberate exception is stopping, which is a
plain flag the VM polls.

Runtime state lives in `%LOCALAPPDATA%\ExecutorEmulator` — `settings.json`,
`runs.json`, `library\`, `workspace\`, `crash.log`.
