# Executor Emulator

A Windows app for running and analysing Roblox executor scripts without Roblox. It runs them
on the **real Luau VM** ([luau-lang/luau](https://github.com/luau-lang/luau) 0.751) inside an
emulated executor environment, and shows every HTTP request a script makes so downloaded code
can be read before anyone runs it.

**It is not an exploit.** It does not inject into Roblox, attach to the Roblox process, or
communicate with the Roblox client in any way.

**[Download the latest release](https://github.com/charliekendle/Executor-Emulator/releases)**
— the self-contained zip needs nothing installed; the framework-dependent one needs the
[.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). Extract it and
run `ExecutorEmulator.exe`.

<img width="1917" height="1009" alt="The editor with a sample script, the output console and recent requests" src="https://github.com/user-attachments/assets/ecaa9b88-a338-4eea-a414-9cc5c4ce27ba" />
<img width="1917" height="1003" alt="Settings: network, execution, game identity and executor name" src="https://github.com/user-attachments/assets/a2c70234-7daf-4c21-99ad-d57f9f45480b" />

## What it does

- **Runs real Luau** — the genuine compiler and VM, so syntax, error messages and line
  numbers match.
- **Emulates the executor API**, measured against [sUNC](https://docs.sunc.io/): hooks,
  closures, `debug`, reflection, a sandboxed filesystem and the HTTP functions.
- **Emulates the Roblox object model** — `game`, services, `Instance`, events, tweens, input
  and the value types.
- **Records every HTTP request a script makes** — headers, status and the full body, which
  can be saved as a `.lua` file.
- **Writes a script's whole environment use back out as Luau** — the globals it installed,
  with bodies, the instances it built, the requests it signed. Off by default; turn it on
  in the Environment Log tab.

- **Stops runaway scripts** with a timeout and a Stop button that a script cannot escape.
- **Refuses honestly** — anything unsupported raises an error saying why, rather than
  returning a fake value.

A script's GUI is drawn in the Viewport tab, images included, and responds to the mouse.
There is no 3D world, and most Roblox services exist without working members.

| More detail | |
|---|---|
| [API reference](docs/api.md) | Every emulated function and how complete it is |
| [Fidelity and known limits](docs/fidelity.md) | How the hard parts work, and what is not implemented |
| [Security model](docs/security.md) | What a script can and cannot reach |
| [Roadmap](docs/roadmap.md) | Planned, but not built |
| [AI handbook](docs/ai-handbook.md) | Everything a coding agent needs to take the project over |

## Using it

| Shortcut | Action |
|---|---|
| `F5` | Run |
| `Shift+F5` | Stop |
| `Ctrl+O` | Open a script |
| `Ctrl+S` | Save the script |

Safe by default. The first two can be turned on in Settings:

- **Outbound HTTP is off.** Once on, each host is approved once per session.
- **`loadstring` is off.** Fetching a script only returns its text until you turn it on.
- **Files stay in the workspace folder**, and `setclipboard` never touches your real
  clipboard.

Settings, run history, saved scripts and the workspace live in
`%LOCALAPPDATA%\ExecutorEmulator`.

## Building

### Prerequisites

| Requirement | Notes |
|---|---|
| Windows 10/11 x64 | WPF application |
| .NET SDK 10 or later | The projects target `net10.0` / `net10.0-windows`. SDK 11 builds them fine. |
| .NET 10 Desktop Runtime | Needed to *run* a framework-dependent build |
| Visual Studio 2022+ with **Desktop development with C++** | Supplies the MSVC toolchain for the native bridge |
| CMake 3.20+ | On `PATH` |
| Ninja | On `PATH` |
| Git | Used to fetch the pinned Luau source |

### Build

```powershell
git clone https://github.com/charliekendle/Executor-Emulator.git
cd Executor-Emulator
.\build.ps1 -Test
```

The first build clones Luau 0.751 into `native/luau/` (about 70 MB) and compiles
`LuauHost.dll`. That source is deliberately not committed — it is pinned by tag and
fetched on demand.

Useful flags:

```powershell
.\build.ps1 -Test              # build, then run the test suite
.\build.ps1 -Publish           # produce artifacts/ExecutorEmulator/
.\build.ps1 -SkipNative        # reuse the existing LuauHost.dll
.\native\build-native.ps1 -Clean   # reconfigure the native build from scratch
```

### Why Luau is built from source

There is no maintained NuGet package exposing the Luau VM to .NET. The native layer in
`native/LuauHost/` statically links Luau's VM, compiler and AST and re-publishes the
subset the emulator needs behind a stable C ABI (`lh_*`), which the managed
`Emulator.Luau` project binds with `LibraryImport`.

Two parts of that bridge are not simple pass-throughs, and both matter:

- **Host functions.** A managed delegate cannot be a `lua_CFunction` directly: Luau
  raises errors by unwinding, and tearing through a managed frame that way is undefined.
  Every host function therefore goes through one native trampoline, and managed code
  signals an error by returning `-1` with the error object on the stack.
- **Interrupts.** The interrupt callback fires at every loop back edge, so it never calls
  into managed code — it polls a plain struct. That is what makes the Stop button and the
  timeout work without costing anything per iteration.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md).

## Licence

Copyright (C) 2026 charliekendle.

[GNU General Public License, version 3](LICENSE) only (`GPL-3.0-only`). You may use, change,
share and sell it, but anyone you give a copy to must be able to get the full source under the
same licence. It comes with no warranty. Versions up to and including 0.3.5 were released under
MIT, and those copies stay under MIT.

Not affiliated with, endorsed by, or connected to Roblox Corporation.

### Third-party code

The code below keeps its own licence. The notices are collected in
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt), which every release package carries beside
`LICENSE`.

Two dependencies come from outside NuGet, and they arrive by different routes. The
distinction matters if you are building this on a machine without network access, or
auditing what the repository actually contains.

**[Luau](https://github.com/luau-lang/luau)** — the VM, compiler and AST.
MIT, © Roblox Corporation. Derives from Lua 5.x, © Lua.org, PUC-Rio.

*Downloaded at build time.* The source is deliberately **not** committed. The first build
runs:

```
git clone --depth 1 --branch 0.751 https://github.com/luau-lang/luau.git native/luau
```

about 70 MB, pinned to tag `0.751` (kept in sync with `LUAUHOST_LUAU_VERSION` in
`native/LuauHost/CMakeLists.txt`), then links it statically into `LuauHost.dll`. So
**building this clones a third-party repository over the network.** `build.ps1 -SkipNative`
reuses an existing `LuauHost.dll` and skips the fetch.

**[rbx-dom](https://github.com/rojo-rbx/rbx-dom)** — Roblox's reflection database.
MIT, © 2018–2025 The Rojo Developers.

*Vendored, not downloaded.* `src/Emulator.Core/Roblox/ReflectionDatabase.json.gz` is
committed (126 KB) and compiled into `Emulator.Core.dll` as an embedded resource, read at
runtime straight from the assembly. Nothing fetches it, at build time or after. The
pinned upstream commit, the SHA-256 of the original, the full MIT notice and the refresh
procedure are in
[`ReflectionDatabase.md`](src/Emulator.Core/Roblox/ReflectionDatabase.md).

The other runtime dependencies are AvalonEdit (MIT), the script editor, and Microsoft's
System.Security.Cryptography.ProtectedData (MIT), which encrypts a saved Open Cloud key,
NVorbis (MIT), which decodes OGG sounds, and
ZstdSharp.Port (MIT), which `HttpService:JSONDecode` uses to read a compressed buffer. The
test project additionally uses xUnit and Microsoft.NET.Test.Sdk.

**[ScriptBlox](https://scriptblox.com)** — the executor names and versions in Settings.

*A service, not code.* Nothing from it is included here. The list is fetched from its public
API the first time the dropdown is opened, and only when outbound HTTP is allowed. This
project is not affiliated with ScriptBlox.
