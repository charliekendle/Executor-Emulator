# AI handbook

Everything an AI coding agent needs to take this project over with no earlier conversation:
what it is, what state it is in, how the code works, how to build, test and measure, which
documentation to use, what is broken and what to do next.

Written 2026-12-30 against the working tree of that day. "Checked" in this file means it was
run or fetched that day. Where a claim was not checked, it says so.

## Contents

1. [Read this first](#1-read-this-first)
2. [State of the project](#2-state-of-the-project)
3. [What the project is, and what it must never become](#3-what-the-project-is-and-what-it-must-never-become)
4. [Set up and build](#4-set-up-and-build)
5. [Architecture](#5-architecture)
6. [Source map](#6-source-map)
7. [Recipes: how to add things](#7-recipes-how-to-add-things)
8. [The landmines, indexed](#8-the-landmines-indexed)
9. [What is emulated](#9-what-is-emulated)
10. [Security model in brief](#10-security-model-in-brief)
11. [External documentation and repositories](#11-external-documentation-and-repositories)
12. [Web endpoints the code calls](#12-web-endpoints-the-code-calls)
13. [Measuring against real Roblox](#13-measuring-against-real-roblox)
14. [The headless runner](#14-the-headless-runner)
15. [Debugging playbook](#15-debugging-playbook)
16. [Testing rules](#16-testing-rules)
17. [Decisions not to reverse](#17-decisions-not-to-reverse)
18. [Known bugs](#18-known-bugs)
19. [Backlog, in order](#19-backlog-in-order)
20. [Releasing](#20-releasing)
21. [Finishing a piece of work](#21-finishing-a-piece-of-work)
22. [A starter prompt](#22-a-starter-prompt)

---

## 1. Read this first

Read in this order. The first two are enough to start; the rest are for when you need them.

| Order | File | Why |
|---|---|---|
| 1 | This file | The map |
| 2 | [`AGENTS.md`](../AGENTS.md) | The working rules and 45 landmines, each a bug that really happened. **Read it in full before editing `native/` or `src/Emulator.Luau/`** |
| 3 | [`docs/api.md`](api.md) | Every emulated function and how complete it is |
| 4 | [`docs/fidelity.md`](fidelity.md) | What was measured against real Roblox, and what is not implemented |
| 5 | [`docs/security.md`](security.md) | What a script can and cannot reach |
| 6 | [`docs/roadmap.md`](roadmap.md) | Planned work |
| 7 | [`CONTRIBUTING.md`](../CONTRIBUTING.md) | The short version for people |
| 8 | `HANDOFF.md`, `NEW_PROMPT.md` | The engineering log of 62 rounds, and the last session's prompt. **Gitignored**, so they exist only in the owner's folder and not in a clone |

If you have five minutes, take these seven rules:

1. It is an emulator. It never touches a Roblox process. Do not add anything that would.
2. A Luau error must never unwind through a C# frame. Return `lua.RaiseError(...)`.
3. Something unsupported raises an error that names the real reason. Never return a stub.
4. Measure before you claim. Real Roblox (Studio) beats documentation, which beats memory.
5. Every change has a test, and the test fails on the old code.
6. Check that the app is closed before building the solution.
7. Do not commit, push or stop the user's programs unless they ask.

---

## 2. State of the project

| | |
|---|---|
| Repository | <https://github.com/charliekendle/Executor-Emulator> (public, branch `main`) |
| Version | 0.4.0 since 2026-12-31 (`Directory.Build.props`), the first release under GPL-3.0-only. Its zips are built; tagging, pushing and the GitHub release are the user's step. Earlier releases: v0.1.0, v0.2.0, v0.3.0 (`4ca8192`), v0.3.5 (`e88448d`, tagged and pushed) |
| Commits | The work of 2026-12-30 and 2026-12-31 (the LeakD-style log, the script key, the Luraph v15.2 fixes, Path2D, signals, the release notices) was committed on 2026-12-31 in one commit after `7a90ee1` (the relicence). Check `git status` and whether it is pushed |
| Licence | `GPL-3.0-only` since 2026-12-30. v0.1.0 to v0.3.5 were released under MIT and stay so. Third-party code keeps its own licence, listed in `THIRD-PARTY-NOTICES.txt`, which `build.ps1` puts in every publish folder and zip beside `LICENSE` |
| Luau | 0.751, built from source and linked statically. It was still Luau's latest release on 2026-12-30 |
| Roblox build described by the data | 0.751.0.7511587 |
| Tests | 1,073 passed, 0 failed, in 11 to 13 s (Release, 2026-12-31). One stress test can time out on the first run after a cold build (18.2) |
| Build | 0 errors, 2 expected warnings printed as 3 lines: `CS0067` on `RelayCommand.CanExecuteChanged` (twice) and `xUnit1031` on `GetGcWarnsThatItIsReachabilityBased` |
| Open issues and pull requests | None |

### Check which code you have

```powershell
git status --short
git describe --tags
```

0.4.0 was set on 2026-12-31. New since v0.3.5: the environment log's Lines view (one action a line,
JSON Lines, thread numbers, HTTP outcomes, START/END, decoded strings, folding), the script key box,
the `shared` global, Luraph v15.2 fidelity fixes (`task.wait` and `Signal:Wait` yielding in
coroutines, positioned engine errors, prelude functions as C closures, PCG32 `Random`, Path2D in
float32 with its measured parent rules, RBXScriptSignal as a client's), landmines 41 to 45, GPL-3.0-only
and the licence files in the zips. If `src/Emulator.Core/ScriptKey.cs` is missing, you have older code.

v0.3.5 was tagged and pushed on 2026-12-30. If `src/Emulator.Core/Roblox/ThreadIdentity.cs` is missing, you
have the v0.3.0 code and not the code this handbook describes. New since v0.3.0:

- `Sound` playback, including downloads by asset id and OGG decoding
- the `Drawing` library
- `EncodingService`, animation curves, `Path2D` and its spline methods
- spatial queries: raycasts, shape casts, overlap queries, mass from material
- `setthreadidentity` that enforces what each identity can reach
- `getcallbackvalue`, with callbacks kept apart from properties
- `Vector3` as Luau's native `vector` type
- `newcclosure` as a hook, and `restorefunction` whatever the hook's upvalue count
- landmines 33 to 40 in `AGENTS.md`

---

## 3. What the project is, and what it must never become

A standalone Windows desktop program (WPF, .NET 10) that runs Luau scripts on the **real Luau
VM** inside an **emulated Roblox executor environment**. A user pastes a script from the
internet, runs it here instead of in a game, and sees what it does: what it downloads, what it
decodes, what it asks of the environment and what GUI it draws.

The main parts the user sees:

| Part | What it is for |
|---|---|
| Editor and console | Write, run and stop scripts. Output, warnings and errors |
| HTTP Inspector | Every request a script makes, with headers and body. Downloaded code can be read before anyone runs it |
| Environment Log | Every call that crosses from the script into the environment, as one action a line or written back as a Luau script, and saved as JSON Lines |
| Viewport | The script's GUI, laid out, drawn and interactive |
| Environment Explorer | The emulated instance tree |
| Library and history | Saved scripts, and the last 500 runs with source and error |

**Hard limits.** These are the project's identity and are not up for negotiation in a task:

- It never injects into, attaches to or communicates with a Roblox client or game.
- It never runs a downloaded script by itself.
- It does not help anyone cheat in a live game. It is an analysis tool.
- Closed-source executors' code does not come into this repository. The published standard
  (sUNC), Roblox's documentation and measurements in Studio are the sources.
- Scripts a user supplies for testing stay out of the repository. Commit only the fixes.

---

## 4. Set up and build

### Tools

| Tool | Needed for | Version that worked here |
|---|---|---|
| Windows 10 or 11, x64 | Everything; WPF is Windows only | Windows 11 |
| .NET SDK 10 or later | Build and test | 11.0.101 |
| .NET 10 Desktop Runtime, x64 | Running the framework-dependent app | 10.0.16 |
| Visual Studio 2022 or later, "Desktop development with C++" | The native bridge | MSVC |
| CMake 3.20+ on `PATH` | The native bridge | 4.3.2 |
| Ninja on `PATH` | The native bridge | 1.13.2 |
| Git | Clones the pinned Luau source on the first build | 2.52.0 |
| Roblox Studio | Optional. Measuring real behaviour (section 13) | |
| Python 3 | Optional. Refreshing the data files | |

### First build

```powershell
git clone https://github.com/charliekendle/Executor-Emulator.git
```

```powershell
.\build.ps1 -Test
```

The first run clones Luau (about 70 MB) into `native/luau/`, builds `LuauHost.dll`, builds the
solution and runs the suite. `build.ps1` is PowerShell and does not run in a POSIX shell.

### Everyday commands

| Command | Does |
|---|---|
| `dotnet build ExecutorEmulator.sln -c Release --no-incremental` | Full build. Use it, unfiltered, when you claim a warning count |
| `dotnet test .\tests\Emulator.Tests\Emulator.Tests.csproj -c Release --no-build` | The suite, on what you just built |
| `dotnet test .\tests\Emulator.Tests\Emulator.Tests.csproj --filter "FullyQualifiedName~SoundTests"` | One test class |
| `.\native\build-native.ps1` | Only the native DLL. Needed after any change under `native/` |
| `.\native\build-native.ps1 -Clean` | The same from scratch |
| `.\build.ps1 -SkipNative -Test` | Reuse the existing DLL |
| `.\build.ps1 -Publish` | A runnable folder in `artifacts\ExecutorEmulator\` |
| `.\build.ps1 -Release` | Both release zips, with SHA-256, each holding `LICENSE` and `THIRD-PARTY-NOTICES.txt` |

### Three build traps

1. **The app locks the DLLs.** Building the solution while it is open fails with MSB3027, and the
   failed build has already deleted `ExecutorEmulator.runtimeconfig.json`. The next launch then
   asks for a .NET runtime that is installed. Check first, and ask the user to close it:

   ```powershell
   Get-Process ExecutorEmulator -ErrorAction SilentlyContinue
   ```

   If it is open, you can still build and test `tests\Emulator.Tests` alone.
2. **A new native export needs `build-native.ps1` before the tests.** Without it, calls fail with
   `EntryPointNotFoundException`, which looks like many unrelated failures.
3. **An up-to-date build prints "0 Warning(s)"** because nothing compiled. Only
   `--no-incremental` counts warnings.

### Packages

| Package | Version | Used for |
|---|---|---|
| AvalonEdit | 6.3.1.120 | The editor |
| NVorbis | 0.10.5 | OGG decoding |
| System.Security.Cryptography.ProtectedData | 10.0.0 | Encrypting the saved Open Cloud key |
| ZstdSharp.Port | 0.9.1 | zstd buffers in JSON, EncodingService |
| xunit / runner / Test SDK | 2.9.2 / 2.8.2 / 17.12.0 | Tests |

The version number lives in `Directory.Build.props` and nowhere else.

### Where the app keeps its state

`%LOCALAPPDATA%\ExecutorEmulator`: `settings.json`, `runs.json`, `library\`, `workspace\` (the
sandbox scripts read and write), `crash.log`, and `open-cloud-key.bin` (the user's credential,
encrypted; do not read, copy or delete it).

---

## 5. Architecture

```
 script text
    |
    v
 Emulator.App        WPF window: editor, console, Inspector, Viewport, sound player
    |   ScriptHost.ExecuteAsync / QueryAsync / SendPointer / Stop
    v
 Emulator.Core       ScriptHost (one thread) -> ExecutorEnvironment
    |                  Api/*       executor and engine functions
    |                  Roblox/*    instances, services, GUI, input, sound, value types
    |                  Http/*      the only way out to the network
    |                  Logging/*   the environment log
    v
 Emulator.Luau       LuauVm, the Lua stack struct, HostFunctionRegistry, P/Invoke
    |
    v
 LuauHost.dll        C ABI (lh_*) over a statically linked Luau 0.751
```

### Threading

- One Luau state, owned by one thread, inside `ScriptHost`. Everything that touches the VM goes
  through `ScriptHost.InvokeAsync` or `QueryAsync`.
- **Stopping is the one exception.** `ScriptHost.Stop()` sets plain flags that the VM polls.
- **The window never waits for the VM.** The VM thread publishes an immutable `GuiScene` and a
  queue of console and log entries; the window polls them on a timer. `QueryAsync` waits behind a
  running script, so using it for the picture would freeze the picture.
- The window sends input with `SendPointer`, which queues and returns.

### The life of a run

1. `ExecuteAsync(source, chunkName)` queues the run on the VM thread.
2. Control flags are reset, the timeout is armed, and the source is compiled through
   `LuauVm.TryLoad`, which records the chunk as the executor's own.
3. The script runs. Host calls go through the dispatcher.
4. `task.wait` does not yield the main thread, or an event handler, to a scheduler. It blocks in
   25 ms slices, and each slice is a **frame boundary**: scheduled threads resume, tweens step, `Heartbeat` fires, queued
   events and input are delivered, and the scene is published.
   Inside a coroutine the script resumed itself, or a `task.spawn`, `task.defer` or `task.delay`
   body, it **yields** instead, as a client's does, and the scheduler wakes the thread with the
   elapsed time (`TaskApi.CanYield`). The trampoline yields when a host function returns
   `Lua.YieldReturn` (-2).
5. When the main chunk returns, the pump keeps stepping until nothing can still happen.
6. The result is a `ScriptRunCompleted`: outcome (completed, runtime error, timed out, stopped),
   error, traceback, duration and wait count.
7. Connections stay alive afterwards, so using the GUI in the Viewport still runs the script's
   handlers, under the same timeout and Stop button.

### Calls from Luau into C#

Every host function is the **same** native C function, `lh_trampoline`. The managed function's id
is its first Luau upvalue. The trampoline calls `HostFunctionRegistry.Dispatch`, which finds the
C# delegate and runs it.

- A delegate returns the number of results it pushed.
- To raise an error it pushes the error and returns -1. **The trampoline raises it**, after the C#
  frame has gone. That is what `return lua.RaiseError("...")` does.
- C++ exceptions implement Luau errors, and one crossing a C# frame ends the process. This is the
  reason for most of the native layer's rules.
- Calls back into Luau from a host function use `PCall`, never `Call`.
- Operations that can run a metamethod are protected natively (`lh_protect`) and throw
  `LuauRaisedException`, which the dispatcher turns back into the same Luau error. Do not swallow
  it with `catch (Exception)`.

### The Roblox model

- **Instances are C# objects** (`RobloxInstance`), so the window can show the tree without running
  Luau. A script holds a tagged userdata with an integer handle, cached per instance, which is what
  makes `==` and table keys work.
- **Value types are Luau**, in `Prelude.luau`: `CFrame`, `Color3`, `UDim2`, `TweenInfo` and the
  rest are frozen tables with sealed metatables. `Vector3` is the exception: it is Luau's `vector`.
- A property that holds a value type holds a **registry reference with exactly one owner**.
- Where a member comes from is decided in `RobloxApi.ResolveMember`, roughly in this order: wired
  properties and methods, custom methods, children, database defaults, and last Roblox's API dump,
  which turns "is not a valid member" into "is not implemented" for a real member.
- **Events are queued, not fired inline.** A property write queues onto a `RobloxSignal`, and
  `RobloxBridge.DispatchPendingEvents` runs handlers between steps. Bindables and `firesignal` are
  the exceptions and fire inline.
- State that is neither a property nor a callback goes in `RobloxInstance.State`. Callbacks such as
  `OnInvoke` go in `RobloxInstance.Callbacks`.

### Who a function belongs to

Real scripts ask `isexecutorclosure(f)`. The answer must separate what an executor adds from what
the game client has. Each `IApiModule` states it with `IsExecutorApi`; a module that installs both
kinds switches `Vm.HostFunctionsAreExecutorApi` around the engine's part. Luau code compiled on the
client's behalf passes `registerChunk: false`.

---

## 6. Source map

About 58,500 lines in total. Sizes are approximate and are there to tell you what you are opening.

### `native/LuauHost`

| File | Lines | Holds |
|---|---|---|
| `include/luauhost.h` | | Every export. Start here |
| `src/luauhost.cpp` | 1,068 | State, stack, tables, protected calls, the trampoline, thread data |
| `src/luauhook.cpp` | 933 | `hookfunction`, `newcclosure`, closure cloning, constants, prototypes, frame registers |
| `CMakeLists.txt` | | Pins Luau with `LUAUHOST_LUAU_VERSION`, which must match the tag in `build-native.ps1` |

### `src/Emulator.Luau`

| File | Holds |
|---|---|
| `LuauNative.cs` | The P/Invoke declarations, one per export |
| `Lua.cs` | The stack API used everywhere: `Push*`, `To*`, `Check*`, `Opt*`, `RawGetField`, `PCall`, `Ref` |
| `LuauVm.cs` | The VM: loading, limits, environments, chunk names |
| `HostFunctionRegistry.cs` | The dispatcher, balance check, tracer hook and error translation |
| `EnvironmentTracer.cs` | The interface the environment log implements |

### `src/Emulator.Core`

| Path | Holds |
|---|---|
| `ScriptHost.cs` | The VM thread and the public surface the app and the tests use |
| `ExecutorEnvironment.cs` | Creates the VM and installs the modules, asserting stack balance after each |
| `ExecutorContext.cs`, `EmulatorSettings.cs` | What modules are given; every setting and its default |
| `EmulatorWorkspace.cs` | The file sandbox |
| `Api/BaseApi*.cs` | `print`, `identifyexecutor`, `rconsole*`, engine globals, `printidentity` |
| `Api/TaskApi.cs` | `task.*`, `wait`, `spawn`, `delay`, the scheduler |
| `Api/HttpApi.cs` | `request` and its aliases |
| `Api/FilesystemApi.cs` | `readfile` and the rest |
| `Api/EncodingApi.cs` | Base64 and LZ4 |
| `Api/LoadStringApi.cs` | `loadstring` and its gate |
| `Api/EnvironmentApi*.cs` | `getgenv`, `getgc`, `filtergc`, `getrawmetatable`, clipboard, `gethwid` |
| `Api/HookApi.cs` | `hookfunction`, `newcclosure`, `checkcaller`, thread identity tags |
| `Api/DebugApi*.cs` | The `debug` library |
| `Http/HttpInterceptor.cs` | **The only way out to the network**: permission, block list, prompts, redirects, recording |
| `Http/ImageAssets.cs`, `ImageHeader.cs` | Images for the Viewport and `PreloadAsync` |
| `Http/OpenCloudAssets.cs`, `SoundDownloads.cs`, `AudioHeader.cs` | Asset downloads with the user's key |
| `Http/ExecutorList.cs` | The executor names offered in Settings |
| `Logging/` | The environment log, how values are described, the line view and JSON Lines (`EnvironmentLines`), and the Luau it writes |
| `Data/` | Settings, library, run history, the encrypted key |

### `src/Emulator.Core/Roblox`

`RobloxApi` is one partial class split by feature.

| File | Holds |
|---|---|
| `RobloxApi.cs` (3,126 lines) | Metatable, member resolution, property writes, services, enums, globals, `Instance.new` |
| `RobloxBridge.cs` (937) | Pushing and reading instances and values, event dispatch, access checks |
| `RobloxInstance.cs`, `RobloxSignal.cs` | The model |
| `Prelude.luau` (3,717) | Every value type. One function with a limit of 200 locals; use a `do` block for new helpers |
| `RobloxReflection.cs` | Reads both data files. `Member(class, name)` answers what a member is |
| `RobloxApi.Reflection.cs` | `gethiddenproperty`, `isscriptable`, the identity checks |
| `ThreadIdentity.cs` | What identities 1 to 13 can reach |
| `RobloxApi.Layout.cs`, `GuiLayout.cs` | GUI layout |
| `RobloxApi.Scene.cs`, `GuiScene.cs` | The published picture |
| `RobloxApi.Pointer.cs`, `.Input.cs`, `.TextBox.cs`, `.Scroll.cs`, `.Drag.cs`, `.GuiState.cs`, `.Pages.cs` | Input and GUI behaviour |
| `RobloxApi.Text.cs` | Text size, `TextService` |
| `RobloxApi.Drawing.cs`, `.Path2D.cs`, `.Curves.cs` | Drawing library, paths, animation curves |
| `RobloxApi.Sound.cs` | Sound state, events and voices |
| `RobloxApi.Spatial.cs`, `Solid.cs`, `MaterialPhysics.cs` | Raycasts, overlaps, mass |
| `RobloxApi.Pivot.cs`, `CFrameMath.cs` | Part and model geometry |
| `RobloxApi.Tween.cs`, `TweenEasing.cs` | Tweens |
| `RobloxApi.Frame.cs` | `StepFrame`, frame signals |
| `RobloxApi.Monetization.cs`, `.Content.cs`, `.Material.cs`, `.Encoding.cs`, `.Player.cs`, `.Bindable.cs`, `.Require.cs`, `.Instances.cs` | One service or topic each |
| `JsonBridge.cs` | JSON, matched byte for byte to Roblox |
| `GameIdentity.cs`, `PlaceLookup.cs` | The place and user the environment claims |
| `RobloxInstall.cs`, `RobloxContent.cs` | Files of a locally installed Roblox |

### `src/Emulator.App`

`MainWindow.xaml(.cs)` is the window, `GuiCanvas.cs` draws the scene and takes input,
`GuiTextLayout.cs` measures text, `GuiImages.cs` decodes images, `SoundPlayer.cs` and
`OggDecoder.cs` play sound, `Theme.xaml` is the dark theme.

### Places you will search for often

| To change | Look for |
|---|---|
| How `instance.X` resolves | `InstanceIndex`, `ResolveMember` in `RobloxApi.cs` |
| How `instance:Method()` resolves | `InstanceNamecall` |
| What a property write does | `InstanceNewIndex`, `WriteProperty` |
| The reason a real member refuses | `UnreachableMemberReason` |
| Globals such as `gethui` | `InstallExecutorInstanceGlobals`, `InstallGlobals` |
| Signal functions | `InstallSignalGlobals` |
| Which User-Agent a request has | `HttpInterceptor.UserAgentFor` |
| Whether a request needs approval | `HttpInterceptor.IsPermitted` |

---

## 7. Recipes: how to add things

Search for the nearest existing example first and copy its shape. Read the function's page in
the standard before writing code.

### An executor global

In the matching file in `src/Emulator.Core/Api/`, inside `Install`:

```csharp
L.SetGlobalHostFunction("exampledouble", lua =>
{
    double value = lua.CheckNumber(1);

    if (double.IsNaN(value))
        return lua.RaiseError("exampledouble: NaN has no double");

    lua.PushNumber(value * 2);
    return 1;
});
```

- Arguments start at 1. The return value is the number of results.
- `CheckNumber`, `CheckString`, `CheckTable` and the rest throw an argument error that the
  dispatcher turns into a Luau error. A release build of Luau does **not** check types for you, so
  check before any raw table or metatable call.
- Do not call `RaiseError` in a helper that returns something else; its -1 would be lost. Let the
  helper return null and the host function return `RaiseError`.
- Add the name to the right table in `docs/api.md`, and a test.

### A member of a table such as `debug`

Set `Vm.HostFunctionScope` around the block, as `DebugApi` does, so the environment log writes
`debug.name(...)`. Clear it afterwards.

### A function the game client has

Wrap it as `BaseApi` does for `tick`: set `Vm.HostFunctionsAreExecutorApi = false` first.

### A service method

Use `CustomMethod(service, "Name", lua => ...)` in `RobloxApi`. For a method, argument 1 is the
instance and the script's first argument is 2. `CustomMethod` adds the thread identity check.

`CustomMethod` makes a new closure per read. If scripts are likely to hook the method, put it in a
table built once, as `RobloxApi.Player.cs` does for `Kick`.

### A class's own methods and state

Copy `RobloxApi.Path2D.cs`: a methods table built once and kept with `Ref`, an `Is...Method` test
used by `ResolveMember`, and state in a class implementing `IInstanceState`, so that `Clone` copies
it. The table's functions need `CallRefusal` if the member is restricted.

### A property with an effect

Hook `WriteProperty`. Everything must go through it: `Changed`, the layout cache and the picture all
depend on it. If the layout reads the property, add it to `LayoutInputs`.

### A real member you decide not to build

Usually do nothing: the API dump already answers "is not implemented". If there is a more specific
reason, add it to `UnreachableMemberReason` or that service's refusal table. The method must still
**read** as a function and refuse when **called**, or scripts cannot feature-detect it.

### A value type

In `Prelude.luau`: constructor, metatable with `__index` that raises for unknown members, sealing
through the existing helpers, `__tostring` as a function, the metatable in the opaque list at the
end so that `type()` says "userdata", and the export at the bottom. Use `aliasOf` for a second name.

### A native export

1. Declare it in `luauhost.h` and implement it in `luauhost.cpp` or `luauhook.cpp`. If it can raise,
   go through `lh_protect`.
2. Declare it in `LuauNative.cs` and wrap it in `Lua.cs`.
3. Run `.\native\build-native.ps1`.
4. Add a case to `NativeBoundaryTests` if it takes a script's value.

### A test

```csharp
[Fact]
public void NewCClosureProducesAGenuineCClosure()
{
    Assert.Equal("true true false", fixture.Single("""
        local function target() end
        local wrapped = newcclosure(target)

        print(iscclosure(wrapped), islclosure(target), wrapped == target)
        """));
}
```

`EmulatorFixture` gives `Output` (all printed lines), `Single` (exactly one line), `Error` (the
message of a script that must fail), `Run` (the raw result), `Diagnostics` (the emulator's own
messages), and `Host`, `Http`, `Settings` and `Workspace`.

---

## 8. The landmines, indexed

`AGENTS.md` explains each. This is the lookup table for "I am about to touch X".

| If you touch | Read | The danger in one line |
|---|---|---|
| Any host function | 1, 8, 23 | Errors leave by returning -1; never through a C# frame |
| `catch (Exception)` near Luau calls | 1 | It swallows the script's own error |
| Stop, timeouts, anything that sleeps | 2 | Limits hold until `ResetControl`; sleeping code checks `LuauVm.Limit` |
| Userdata metatables | 3 | `lua_setuserdatametatable` registers, it does not apply |
| Closures, hooks, `newcclosure`, aliases | 4, 5, 20, 25, 40 | C closures cannot be cloned by Luau; there are no proper tail calls; never lower `nupvalues` |
| The app's project settings | 6 | `InvariantGlobalization` breaks WPF |
| `task.wait`, dispatch, `StepFrame` | 7, 11, 19 | Handlers can re-enter; a step is not a frame |
| Enums from C# | 9 | `PushEnumItem` raises for a name the data lacks |
| Creating instances in C# | 10 | They are never freed; pool anything per event |
| Compiling Luau | 12 | Client-side chunks need `registerChunk: false` |
| Global lookups | 13 | The global `__index` runs on every miss and must never raise |
| Raw table calls | 14 | Wrong types crash the process |
| Registry references | 15 | Slots are reused at once |
| GUI layout | 16, 31 | Cached; cleared only by `WriteProperty` |
| The Viewport | 17, 32 | It never asks the VM and never runs script code |
| Images, sound downloads | 18, 37 | The script picks the address; the user's key is at stake |
| HTTP headers | 21 | Three sources, three User-Agents |
| The environment log | 22, 23, 41 | Describing a value must not run code or change it |
| Function names and upvalues | 24, 27 | Your upvalues start at 2; a function has two names |
| Value types | 26, 33, 34 | `__newindex` does not seal; `Vector3` is not a table |
| Part and model geometry | 28, 29 | Read stored values; do the maths in C# |
| Keyboard | 30 | The engine decides what a script hears |
| Non-property state | 35, 38 | `State` is cloned, `Callbacks` are not |
| Sound | 36 | The player starts late |
| The prelude's C closures | 44 | Two forwarders can share an address; compare the continuation |
| The scheduler and errors | 42, 43 | `task.wait` yields only in some threads; `RaiseError` positions, a re-raise must not |
| Passing instances to threads | 39 | `PushInstance` can push nil for a real instance |

---

## 9. What is emulated

[`docs/api.md`](api.md) has the detail. This is the shape of it.

### Executor functions

| Group | Names |
|---|---|
| Closures | `hookfunction`, `replaceclosure`, `hookmetamethod`, `restorefunction`, `newcclosure`, `clonefunction`, `iscclosure`, `islclosure`, `isexecutorclosure`, `checkcaller`, `getfunctionhash`, `getnamecallmethod`, `loadstring` |
| Environment | `getgenv`, `getrenv`, `getreg`, `getgc`, `filtergc`, `getrawmetatable`, `setrawmetatable`, `setreadonly`, `isreadonly`, `make_writeable`, `make_readonly`, `identifyexecutor`, `getexecutorname`, `gethwid`, `setclipboard`, `toclipboard`, `queue_on_teleport`, `getqueuedscripts` |
| `debug` | 27 members: constants, prototypes, upvalues, stack, `getinfo`, metatables, registry |
| Reflection | `gethiddenproperty`, `sethiddenproperty`, `isscriptable`, `setscriptable`, `getthreadidentity`, `setthreadidentity` |
| Instances and signals | `getinstances`, `getnilinstances`, `gethui`, `cloneref`, `compareinstances`, `fireclickdetector`, `firetouchinterest`, `fireproximityprompt`, `getcallbackvalue`, `getconnections`, `firesignal` |
| Files | `readfile`, `writefile`, `appendfile`, `isfile`, `isfolder`, `makefolder`, `listfiles`, `delfile`, `delfolder`, `loadfile`, `getcustomasset` |
| HTTP | `request`, `http_request`, `syn.request`, `http.request`, `game:HttpGet`, `game:HttpGetAsync`, `game:HttpPost` |
| Encoding | `base64encode`, `base64decode`, `lz4compress`, `lz4decompress`. There is no `crypt` table |
| Console | `rconsoleprint`, `rconsoleinfo`, `rconsolewarn`, `rconsoleerr`, `rconsoleclear` and the window ones, which do nothing |
| Other | `Drawing.new`, `Drawing.Fonts`, `saveinstance` |

**They refuse on purpose, each with its reason:** `getrunningscripts`, `getsenv`, `getscripthash`,
`getscriptbytecode`, `getscriptclosure`, `replicatesignal`, `debug.dumpheap`, `debug.dumpcodesize`,
`debug.dumprefs`, `require` with an asset id, and everything that needs a server or an account.

**`WebSocket.connect` is neither built nor refused.** See section 19.

### Engine side

- All 363 services resolve. Many have no working members beyond their properties.
- 983 classes with their real properties and defaults, 682 enums, and every class's real events.
- `task`, tweens, frame signals, bindables, `CollectionService`, `Debris`, `ContentProvider`
  (images only), `TextService`, `GuiService`, `SoundService`, `EncodingService`, `MaterialService`.
- GUI layout, including lists, grids, flex, tables, pages, constraints, scrolling, dragging, rich
  text, gradients, strokes and typed text boxes.
- Input by mouse and keyboard from the Viewport, and by script through `VirtualInputManager`.

**Not there at all:** a physics step, 3D or video drawing, terrain, a server, other players,
replication, a logged-in account.

### Fidelity facts that surprise people

- The screen is 1920x1080 and the top bar is 58 high, so a full-size frame is 1920x1022.
- `Random` gives a repeatable sequence that is not Roblox's.
- `getgc` finds what is reachable, not what the collector holds.
- `debug.info(Vector2.new, "s")` names the prelude, where Roblox says `[C]`. This is known and stays.
- `WaitForChild` cannot wait, as nothing adds children asynchronously.
- The JSON encoder is matched to Roblox to the byte, because scripts use it as a fingerprint.

---

## 10. Security model in brief

Full text in [`docs/security.md`](security.md). Keep every one of these true.

| Setting | Default |
|---|---|
| Outbound HTTP | Off. When on, each host is approved once per session and never remembered |
| `loadstring`, `loadfile`, `debug.loadmodule` | Off, behind one switch |
| Follow redirects | Off. When on, each hop is checked again and credentials stay behind |
| HTTP timeout, response cap | 15 s, 16 MB |
| Script timeout | 30 s |
| File size cap | 64 MB |

- Files stay in the workspace folder. Paths are checked after full resolution; links are not followed.
- `gethwid` is a random id and never this computer's.
- `setclipboard` fills a pane in the window and not the real clipboard. Ctrl+C in a script's text box
  does reach the real one, because it is the user's keystroke. That is an open question for the user.
- **The Open Cloud key** goes only to `apis.roblox.com`, never across a redirect, and is not on the
  settings object or in the Inspector. A script can spend it only by playing a sound by asset id.
- Nothing of the emulator's own requests to Roblox appears in the Inspector, and neither do
  `PreloadAsync` requests to Roblox hosts. Both were the user's choice. **Do not hide anything more
  without asking**: the Inspector is the audit trail of what a script did.

---

## 11. External documentation and repositories

Every address below answered with HTTP 200 on 2026-12-30 unless it says otherwise.

### Roblox documentation

Roblox publishes its docs for agents. **Add `.md` to a documentation URL to get Markdown.** One HTML
page gave 502 twice while its `.md` version worked.

| Address | Use |
|---|---|
| <https://create.roblox.com/docs/llms.txt> | The index. Start here |
| <https://create.roblox.com/docs/reference/engine/llms.txt> | Index of classes, datatypes, enums, globals, libraries |
| <https://create.roblox.com/docs/cloud/llms.txt> | Open Cloud |
| <https://create.roblox.com/docs/release-notes/llms.txt> | Release notes, for "when did this change" |
| <https://create.roblox.com/docs/reference/engine/deprecated.md> | Deprecated members |
| <https://create.roblox.com/docs/best-practices.json> | Current recommendations |
| `https://create.roblox.com/docs/api/search?q=...` | Search, returns JSON |
| <https://create.roblox.com/docs/reference/engine/classes/TweenService.md> | The shape of a class page |
| <https://create.roblox.com/docs/reference/engine/datatypes/CFrame.md> | The shape of a datatype page |

Do not guess URLs; take them from the index. Do not fetch `llms-full.txt`: it is tens of megabytes.

The source is <https://github.com/Roblox/creator-docs> (CC-BY-4.0), with one YAML file per class
under `content/en-us/reference/engine/{classes,datatypes,enums,globals,libraries}`. Raw file URLs
work and are easy to search.

Community mirror: <https://robloxapi.github.io/ref/>. Announcements: <https://devforum.roblox.com/>.

### The executor standard

| Address | Use |
|---|---|
| <https://docs.sunc.io/> | **sUNC, the standard this project targets.** Read a function's page before implementing it. `sitemap.xml` lists the pages; there is no `llms.txt` |
| <https://github.com/sUNC-Utilities/docs> | Its source. Raw pages are `docs/<Group>/<name>.md` |
| <https://github.com/unified-naming-convention/NamingStandard> | The older UNC, archived in 2024. Still the only definition of `debug.getinfo`'s keys |

sUNC's own test runner works only inside its Roblox place, so the published text is what to measure
against.

### Luau

| Address | Use |
|---|---|
| <https://github.com/luau-lang/luau> | The VM (MIT). Pinned to tag `0.751`; your build has the source in `native/luau/` |
| <https://luau.org/library> and <https://luau.org/syntax> | Language and library reference |
| <https://github.com/luau-lang/rfcs> | Why things are the way they are |

For anything about the VM, read the local source instead of the docs. Useful files: `VM/src/lapi.cpp`,
`lvmutils.cpp`, `ldo.cpp`, `lobject.h`, `lvmexecute.cpp`.

### Data the project embeds

| Address | Use |
|---|---|
| <https://github.com/rojo-rbx/rbx-dom> | Source of `ReflectionDatabase.json.gz` (MIT) |
| <https://github.com/MaximumADHD/Roblox-Client-Tracker> | Source of `RobloxApiDump.json.gz`, branch `roblox`. No licence stated |
| <https://github.com/Pseudoreality/Roblox-Identities> | The community table behind `ThreadIdentity.cs` |

Both files describe one Roblox build and must be updated **together**, from commits of the same
version. The commands are in [`ReflectionDatabase.md`](../src/Emulator.Core/Roblox/ReflectionDatabase.md)
and [`RobloxApiDump.md`](../src/Emulator.Core/Roblox/RobloxApiDump.md). On 2026-12-30 the vendored
versions were still the newest published.

**Never hand-write a table of classes, enums, services or defaults.** It is in these files.

### Libraries

[AvalonEdit](https://github.com/icsharpcode/AvalonEdit), [NVorbis](https://github.com/NVorbis/NVorbis)
and [ZstdSharp](https://github.com/oleg-st/ZstdSharp) are MIT.
.NET 10: <https://dotnet.microsoft.com/download/dotnet/10.0>.

---

## 12. Web endpoints the code calls

| Endpoint | For | Checked |
|---|---|---|
| `apis.roblox.com/universes/v1/places/{id}/universe` | Place to universe | 200 |
| `games.roblox.com/v1/games?universeIds=` | Game name and creator | 200 |
| `thumbnails.roblox.com/v1/games/icons`, `POST /v1/batch` | Icons and image assets, without login | 200 |
| `economy.roblox.com/v2/assets/{id}/details` | `GetProductInfo` | 200 |
| `apis.roblox.com/game-passes/v1/game-passes/{id}/product-info` | Pass information | Not checked |
| `catalog.roblox.com/v1/bundles/{id}/details` | Bundles | 200 |
| `groups.roblox.com/v1/users/{id}/groups/roles` | `IsInGroup`, `GetRankInGroup` | 200 |
| `apis.roblox.com/asset-delivery-api/v1/assetId/{id}` | Original asset files | 403 without an Open Cloud key, as expected |
| `scriptblox.com/api/executor/list` | Executor names in Settings | 200 |

`assetdelivery.roblox.com` refuses requests without a login, and the inventory API answers 403
anonymously. Both were measured, and both are why some functions refuse.

**Three User-Agents, never merged.** The engine's own calls send `Roblox/WinInet`, `request` sends
the executor's name and version, and the emulator's lookups send `ExecutorEmulator/1.0`. Script
hosts check this header.

---

## 13. Measuring against real Roblox

The project's strongest habit is measuring real behaviour before writing code. Documentation has
been wrong or silent many times, and so has memory.

### Studio's MCP server

Roblox Studio has a built-in MCP server that any MCP client can use. The guide is
<https://create.roblox.com/docs/en-us/studio/mcp.md>, and the setup for each client is there. The
tools that matter here:

| Tool | Use |
|---|---|
| `execute_luau` | Run a probe and read the result |
| `start_stop_play` | Start a playtest, so that a LocalScript runs at a player's identity |
| `user_mouse_input`, `user_keyboard_input` | Drive a GUI |
| `screen_capture` | See it |
| `get_console_output` | Read the log |
| `inspect_instance`, `search_game_tree` | Look at instances |
| `http_get` | Read Roblox documentation |

### Rules for a good measurement

1. Write one probe that prints everything the question needs, and run the **same** text in the
   emulator with the headless runner. Compare the two outputs as text.
2. Say which identity it ran at. The command bar and plugins have more access than a LocalScript.
3. Wrap each risky line in `pcall` and print the error, because the wording matters to scripts.
4. Put the numbers in `docs/fidelity.md`, with what was **not** measured.
5. **Never call `GetService` on every service in one sweep.** It crashed the user's Studio. Ask for
   a few at a time.
6. Work in an empty baseplate and leave nothing behind.

Without Studio, prefer in this order: Roblox's YAML, sUNC's page, the API dump, then an announcement
on the developer forum. Write "not measured" next to anything you decided yourself.

---

## 14. The headless runner

The app is not needed to run a script. This small console program uses the same `ScriptHost` and is
the best tool for probing. Keep it **outside** the repository. It is not part of the solution.

`runner.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <Bin>$(Repo)\tests\Emulator.Tests\bin\Release\net10.0</Bin>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Emulator.Core"><HintPath>$(Bin)\Emulator.Core.dll</HintPath></Reference>
    <Reference Include="Emulator.Luau"><HintPath>$(Bin)\Emulator.Luau.dll</HintPath></Reference>
    <Reference Include="ZstdSharp"><HintPath>$(Bin)\ZstdSharp.dll</HintPath></Reference>
    <None Include="$(Bin)\LuauHost.dll" CopyToOutputDirectory="PreserveNewest" Link="LuauHost.dll" />
  </ItemGroup>
</Project>
```

`Program.cs`:

```csharp
using Emulator.Core;
using Emulator.Core.Http;
using Emulator.Core.Logging;
using Emulator.Core.Roblox;

// runner <script.luau> [--http] [--loadstring] [--log] [--timeout <seconds>]
string source = File.ReadAllText(args[0]);
bool log = args.Contains("--log");
int t = Array.IndexOf(args, "--timeout");

var settings = new EmulatorSettings
{
    AllowHttp = args.Contains("--http"),
    PromptPerHost = false,
    AllowLoadstring = args.Contains("--loadstring"),
    ScriptTimeout = TimeSpan.FromSeconds(t < 0 ? 30 : double.Parse(args[t + 1])),
};

string workspace = Path.Combine(Path.GetTempPath(), "emulator-runner-workspace");
var console = new ConsoleSink();
using var http = new HttpInterceptor(settings, console);
using var host = new ScriptHost(settings, new EmulatorWorkspace(workspace), console, http, new GameIdentity());

if (log)
    await host.SetEnvironmentLogging(true);

ScriptRunCompleted run = await host.ExecuteAsync(source, Path.GetFileNameWithoutExtension(args[0]));

for (List<ConsoleEntry> batch = console.Drain(); batch.Count > 0; batch = console.Drain())
{
    foreach (ConsoleEntry entry in batch)
        Console.WriteLine($"[{entry.Severity}] {entry.Text}");
}

if (log && host.Log is { } events)
{
    var all = new List<EnvEvent>();
    for (List<EnvEvent> batch = events.Drain(); batch.Count > 0; batch = events.Drain())
        all.AddRange(batch);

    Console.WriteLine("---- environment log as Luau\n" + EnvironmentScript.Write(all) + "----");
}

Console.WriteLine($"== {run.Result.Outcome} in {run.Duration.TotalMilliseconds:F0} ms, {run.Waits} waits");
if (run.Result.Error is { } error)
    Console.WriteLine(error + "\n" + run.Result.Traceback);

return run.Result.IsSuccess ? 0 : 1;
```

Build the tests in Release first, then the runner, giving it the repository's path:

```powershell
dotnet build runner.csproj -c Release -p:Repo=C:\path\to\Executor-Emulator
```

```powershell
.\bin\Release\net10.0\runner.exe probe.luau --log
```

- **Keep no other copy of `Emulator.Core.dll` anywhere under the runner's folder.** MSBuild takes it before
  the path in the project file, silently, and you test old code.
- **The runner holds a copy of the DLLs.** After changing the library, rebuild the tests and then the
  runner, or you are testing the old code.
- `--http` turns prompts off, so every request a script makes is sent. Use it only with a script you
  have read. An unread script runs with HTTP off.
- Text is not measured here, as the window supplies that, so `TextBounds` is nil.

### Scripts that were run with it

Hooks. The replacement can be a plain function or a `newcclosure`:

```lua
local captured = print
local old
old = hookfunction(print, function(...) return old("[hooked]", ...) end)
captured("reference taken before the hook")   --> [hooked] reference taken before the hook
restorefunction(print)
captured("restored")                          --> restored

local before
before = hookmetamethod(game, "__namecall", newcclosure(function(self, ...)
    if getnamecallmethod() == "Kick" and checkcaller() then return nil end
    return before(self, ...)
end))
game:GetService("Players").LocalPlayer:Kick("never shown")
print("still here")                           --> still here
```

GUI, input and frames:

```lua
local gui = Instance.new("ScreenGui")
gui.Parent = gethui()
local frame = Instance.new("Frame")
frame.Size = UDim2.fromScale(0.5, 0.5)
frame.Position = UDim2.fromOffset(10, 20)
frame.Parent = gui
print(frame.AbsolutePosition, frame.AbsoluteSize)   --> 10, 20 960, 511

game:GetService("UserInputService").InputBegan:Connect(function(input, processed)
    print(input.KeyCode.Name, processed)            --> E false
end)
game:GetService("VirtualInputManager"):SendKeyEvent(true, Enum.KeyCode.E, false, nil)
task.wait(0.1)
```

The gates, each of which must refuse with default settings:

```lua
print(pcall(loadstring, "return 1"))
print(pcall(function() return game:HttpGet("https://example.com/") end))
print(pcall(readfile, "../outside.txt"))
setthreadidentity(2)
print(game:GetService("CoreGui"))                   --> nil
```

---

## 15. Debugging playbook

| Symptom | Do this first |
|---|---|
| The user reports an error from the console | Read `%LOCALAPPDATA%\ExecutorEmulator\runs.json`. It has the last 500 runs with `Source` and the full `Error`. What users copy is often only the traceback's last line |
| The window crashed or closed | Read `crash.log` in the same folder |
| The process dies with 0xC0000005 | A raw Luau call was given the wrong type (landmine 14, 24, 34), or an error crossed a C# frame (1) |
| Stack overflow in member resolution | A derived property is reading itself (28) |
| "Stack balance" assertion | A path in that module or function pushed or popped one value too many |
| `EntryPointNotFoundException` | Run `.\native\build-native.ps1` |
| The app asks for a .NET runtime | The solution was built while the app was open. Close it and rebuild |
| Your fix has no effect | A scratch harness with old DLLs, or a test run with `--no-build` on an old build |
| A GUI change does not show | The property bypassed `WriteProperty`, or is missing from `LayoutInputs` (16, 31) |
| An obfuscated script fails in its own VM | Do not reason about it. Record the environment log and compare the calls with Studio |
| A script hangs on purpose when it detects something | In a **scratch copy**, replace its hang with `error(reason, 0)`. It then names the check that failed |
| A script says "executor not supported" | Check the User-Agent and headers before looking for a missing API |

### Obfuscated and anti-tamper scripts

They measure the environment and derive keys from the answers, so one wrong answer appears later as
"buffer access out of bounds". The method that has worked every time:

1. Run it in the runner with `--log`.
2. Read the log for the last successful probes before the failure.
3. Run the same calls in Studio and compare.
4. Fix what the **engine** should have answered. Never special-case a script.

Read a failing third-party script's error before counting it. Of sixteen failures in one set of
forty modules, ten were broken before they arrived.

### Looking at the window without a screen

A scratch WPF project can reference the built `ExecutorEmulator.dll`, show `MainWindow` off-screen
and save it with `RenderTargetBitmap`. Use a plain `Application` with `Theme.xaml` merged, and
replace `_store` first, or it writes to the user's real settings.

A green test suite says **nothing** about the window. Every test is headless. For a window change, say
whether you rendered it, the user tried it, or nobody looked.

---

## 16. Testing rules

- **Test behaviour, not existence.** A hook must affect a reference taken before the hook.
- **Run the new test on the unfixed code.** If it passes there, it proves nothing.
- **Extend before adding.** The user had the suite cut down once. A table of values that takes one
  path through the code is one test with a loop.
- HTTP tests use a real loopback `HttpListener`, not mocks.
- `task.wait` sleeps the main chunk and handlers and does not yield them, so a "yield" test built on
  it there proves nothing. In a coroutine or a spawned body it does yield.
- Known to fail now and then: `HttpTests.RequestExposesResponseHeaders` and
  `HeartbeatFiresRepeatedlyAcrossAWait`. Rerun before investigating. Nobody has found the cause.
- Do not bring a supplied script into the suite.

Editing files: the tree mixes LF and CRLF between files, never within one. In Python pass
`newline=''` to both the read and the write. Do not edit UTF-8 files with PowerShell 5.1's
`Get-Content` and `Set-Content`: it corrupts every non-ASCII character.

---

## 17. Decisions not to reverse

These were argued out once. Change one only with new evidence, or because the user asks.

### Licence

- GPL-3.0-only, the user's choice on 2026-12-30: selling is allowed, closing the source is not. New
  dependencies must be compatible with it (MIT, BSD and Apache-2.0 are).
- A new dependency, or a new version of one, gets a row and its copyright line in
  `THIRD-PARTY-NOTICES.txt`. `build.ps1` copies that file and `LICENSE` into every publish folder and
  stops if either is missing, because every licence involved requires its text to travel with the
  binaries. The 0.3.5 zips predate this and carry neither.

### Core

- Errors name their reason. No stubs, and no silent absence: an API nobody builds still gets a named
  refusal.
- Host errors return -1. One trampoline for everything.
- Value types in Luau, instances in C#.
- A swallowed timeout is still reported as a timeout.
- A kicked script carries on, as nothing in the documentation says it stops.
- The environment log is off by default and **detached** when off, so it costs nothing.
- The log describes values without running metamethods, to depth 3 and 24 entries.
- `Signal:Wait()` raises only when nothing could still fire the signal.

### Fidelity

- Two names for one function are two function objects, made by **cloning** and not by forwarding.
- Value types are sealed by freezing. The two different error wordings that result are accepted.
- `Instance.new` refuses by the `NotCreatable` tag, not the `Service` tag: eight services are
  creatable in Roblox.
- The API dump is consulted last in member resolution, and only makes an error truer.
- A method reads as a function even if calling it refuses.
- `version()` reads the installed client and refuses when there is none. It never invents a build.
- `collectgarbage`'s refusal is worded exactly as Roblox's, because scripts match on it.
- `debug.info` honestly names the prelude for value types.
- zstd compression level 1 without a checksum matches Studio's output byte for byte.
- Callbacks are write-only and live apart from properties.
- The `DataModel`'s `Http*` methods are the executor's and are not limited by thread identity.

### GUI, input and sound

- The window polls a published scene and never asks the VM.
- The virtual screen is 1920x1080 whatever the window's size; the picture is scaled.
- Text is measured by the window's own layout, through a function called on the VM thread.
- A handler that waits lets the next input in, to a depth of eight.
- Keys reach a script only while one of its text boxes has the focus.
- Starting a run stops a handler that is still going.
- Images are cached in memory only, so a script's choices leave no files behind.
- Moves are merged in the input queue; a release is never dropped.

### Security and network

- Three User-Agents (section 12).
- `request` adds the executor's identity headers in `HttpApi`, so the Inspector shows them.
- The Open Cloud key is a separate argument, never on settings or on a recorded exchange.
- `setclipboard` stays off the real clipboard.
- Host approvals are for the exact host and are never saved.

---

## 18. Known bugs

### 18.1 Closing the window can log a crash

`crash.log` holds twelve `ObjectDisposedException: Emulator.Core.ScriptHost` entries, the latest from
2026-12-31 17:16. `MainWindow.OnExecute` (line 276) awaits `RefreshNotesAsync` (line 380), which calls
`QueryAsync` on a host that has been disposed. The trigger is closing the window during a run: the
latest entry was written when the user closed the app mid-run. Not reproduced by an agent, not fixed.
The fix is likely a disposed/closing check (or a caught `ObjectDisposedException`) after each await in
`OnExecute`.

### 18.2 Smaller ones

- `identifyexecutor_version` is a global no executor has (`BaseApi.cs`). It is undocumented and
  untested, and a script that lists globals can see it.
- `Part.BrickColor` and `Part.Color` do not follow each other when a script sets one.
- The environment log's Luau view shows the prelude's internal calls (`typeOf`, `entropy`), writes
  an `EnumItem` as a whole table, and does not collapse repeated lines. The Lines view folds them.
- `GetPropertyChangedSignal("OnInvoke")` returns a signal, where Studio raises.
- `LuauVm._loadedChunks` grows with every `loadstring`. A cap would make `isexecutorclosure` lie.
- `StressTests.AThousandDeepChainWalksAndDestroysCleanly` timed out (the fixture's 10 s limit) once,
  on the first full run straight after a `--no-incremental` build, and passed alone (4 s for the file)
  and in two full reruns. A flake under load; rerun before treating it as a regression.
- `UDim2.new({})` succeeds and leaves a table in a component, so the first `tostring` fails in the
  prelude. Other prelude constructors likely take wrong types the same way. Found on 2026-12-31,
  not fixed.

### 18.3 Luraph v15.2 still detects the emulator

Measured on 2026-12-31 with a v15.2 script from a loader. Nine of its checks are fixed (see
`HANDOFF.md`, rounds 57 to 61), signals last. Its maths is float32 in a client's order, and its parent
rules and the straight-segment rule were measured in Studio (`docs/fidelity.md`, "Path2D in
float32"). RBXScriptSignal was measured and rebuilt the same way, and `Signal:Wait` yields in a
script's coroutine. v15.2 gets through Path2D, signals and its EnumItem checks, then stops after a
`Random` and six `iscclosure` calls with no host call after (`docs/fidelity.md` has the leads). The
14.7 module still fails on `next(debug)`'s order and on the two
tangents at an arc length.

---

## 19. Backlog, in order

Ask the user what they want first. If they have no preference, use this order.

0. **Luraph v15.2** (18.3). Next: the check after its EnumItem block (`docs/fidelity.md`, "Where it
   stops now"). Measure `EnumItem.IsA()` with no self and what a script sees of a `Random` in Studio,
   then use the scratch-copy trick in `AGENTS.md` if the log stays silent. After that, the arc-length tangent inversion and `Vector2 // Vector2`, which was only
   inferred. Then the LeakD plan.
1. **The LeakD plan**, [leakd-plan.md](leakd-plan.md). The user's order changed on 2026-12-31: the
   environment log comes first. All six steps of the log rebuild are done (the line view, JSON Lines,
   thread numbers, HTTP outcomes, START/END, decoded strings, folding). What the log still lacks against
   LeakD's: connection numbers at `Connect` and the outcome summary. After that: the suppose rounds, the
   fetcher and the comparison harness, then "More ideas" (a fixed seed ranked first). Ask the user which.
   LeakD has no licence, so none of its code may be copied or translated. Nobody has reported on the
   Lines/Luau view switch, the checkboxes or Save JSONL in the window.
2. **`WebSocket.connect`.** The one sUNC entry with no answer at all: a script gets "attempt to index
   nil with 'connect'". Read <https://docs.sunc.io/WebSocket/>: a client only, `connect(url)`, events
   `OnMessage` and `OnClose`, methods `Send` and `Close`, and `wss` is required. It has to pass the
   same HTTP switch, block list and host prompt as every request, appear in the Inspector, deliver
   messages at frame boundaries on the VM thread, and close on Stop and on restart. If it is not built
   now, install a refusal that names the reason.
3. **Measure what earlier rounds guessed**, when Studio is open. `docs/fidelity.md` marks each. The
   main ones: whether touching parts overlap, a CornerWedgePart's corner, some error wordings,
   comments in JSON, and whether a group-owned game's `Creator.Id` is 0.
4. **Things only the user can check:** the Drawing library in the Viewport, `Image` above all; hearing a
   sound; an `rbxassetid://` sound with their own key; Stop silencing it.
5. **Ask the user:** may Ctrl+C and Ctrl+X in a script's text box reach the real clipboard, as now?
6. **GUI gaps:** `UIDragDetector`'s Scriptable style, `UIPageLayout` by wheel, touch and gamepad,
   `UIListLayout.HorizontalPadding` and `VerticalPadding`, `CanvasGroup.GroupColor3`, the caret in a
   RichText `TextBox`, `Path2D` in the Viewport, double-click to select a word. The last needs a person
   to double-click in Studio first.
7. **The environment log's three display faults** (18.2).
8. **Smaller engine gaps:** `TweenService:SmoothDamp`, tweens of `Rect` and `Vector2int16`, 32-bit
   storage in `Color3`, `UDim` and keypoints, `ArePartsTouchingOthers`, `Region3` queries.
9. **Members of bare services as functions.** A real method on a service nobody wired should read as a
    function and refuse at the call. The roadmap called this impossible for lack of data, but the API
    dump now lists every method.
10. **Leave alone unless asked:** `next(debug)`'s key order, and one Luraph payload that still ends in a
    buffer error.

### Notes elsewhere that are out of date

- `HANDOFF.md`'s "Next work" still describes Drawing, the GUI viewport, images and typing as work to
  do. They are done.
- Its plan to show asset fetches in the Inspector was reversed by the user.
- Any text saying no data records Roblox's methods predates `RobloxApiDump.json.gz`.

---

## 20. Releasing

1. The user has tried the window by hand.
2. Set `<Version>` in `Directory.Build.props`. The zip names, the About box and `identifyexecutor()`
   follow it.
3. Update the documents and have the user commit.
4. Build with a clean result and a full pass:

   ```powershell
   .\build.ps1 -Release -Test
   ```

   Two zips appear in `artifacts\`: a small one that needs the .NET 10 Desktop Runtime and a
   self-contained one. Their SHA-256 sums are printed.
5. Tag, push and create the release, with the user's agreement:

   ```powershell
   git tag -a v<version> -m "Executor Emulator <version>"
   ```

   ```powershell
   git push origin main v<version>
   ```

6. Attach both zips at <https://github.com/charliekendle/Executor-Emulator/releases/new>.

---

## 21. Finishing a piece of work

Do these before you say it is done:

- [ ] The new test fails on the old code and passes on the new.
- [ ] `dotnet build ... --no-incremental`, unfiltered: 0 errors and only the two known warnings.
- [ ] The whole suite passes, and you state the count you saw.
- [ ] `docs/api.md` has the function. `docs/fidelity.md` has the limits and the measurements.
- [ ] `docs/roadmap.md` is ticked or extended.
- [ ] `AGENTS.md` has a landmine, if you found one.
- [ ] `README.md` changed only if something on it became false. It stays short on purpose.
- [ ] `HANDOFF.md` has a new round at the top, and `NEW_PROMPT.md` is rewritten for the next session.
- [ ] This file is still true: sections 2, 18 and 19 above all.
- [ ] You said what was not checked. Window changes need someone to look.
- [ ] Nothing was committed or pushed without being asked.

---

## 22. A starter prompt

Paste this into a new AI session opened in the project folder:

```text
You are taking over the Executor Emulator, a WPF/.NET 10 app that runs Luau scripts on the
real Luau VM inside an emulated Roblox executor environment. It never touches a Roblox process.

Before changing anything:
1. Read docs/ai-handbook.md in full, then AGENTS.md in full.
2. If HANDOFF.md and NEW_PROMPT.md exist, read NEW_PROMPT.md and the top three rounds of HANDOFF.md.
3. Run `git status --short` and `git log --oneline -5` and compare with section 2 of the handbook.
4. Check that ExecutorEmulator is not running, then build with --no-incremental and run the tests.
   Tell me the counts you actually saw.

Rules: measure before you claim, add a test that fails on the old code, never return a stub, and do
not commit, push or close my app unless I ask. Update the docs before you say something is done.

Then tell me in a few lines what state it is in, and ask me what to do first. If I have no
preference, start with section 19 of the handbook.
```
