# Executor Emulator

A standalone Windows desktop application for running and analysing Luau scripts in an
emulated Roblox executor environment: a real Luau VM, an emulated Roblox instance tree,
`loadstring`, and the executor API surface scripts expect.

It runs scripts on the **real Luau VM** (built from
[luau-lang/luau](https://github.com/luau-lang/luau) 0.751), emulates the executor APIs
scripts expect, and shows every HTTP request a script makes so downloaded code can be
read before anyone decides to run it.

**It is not an exploit.** It does not inject into Roblox, attach to the Roblox process,
or communicate with the Roblox client in any way. It is a sandboxed local interpreter
with a Roblox-shaped standard library.

Not affiliated with, endorsed by, or connected to Roblox Corporation. "Roblox" and "Luau"
are used here only to describe what this emulates.

---

## Contents

- [What it does](#what-it-does)
- [Screenshot](#screenshot)
- [Building](#building)
- [Running](#running)
- [The HTTP Inspector](#the-http-inspector)
- [Game identity](#game-identity)
- [Emulated API reference](#emulated-api-reference)
- [Fidelity](#fidelity) — including [obfuscated scripts](#obfuscated-scripts) and
  [what is not implemented](#not-implemented)
- [Security model](#security-model)
- [Project structure](#project-structure)
- [Testing](#testing)
- [Contributing](CONTRIBUTING.md)
- [Licence](#licence)

---

## What it does

- **Executes Luau** — the genuine compiler and VM, so Luau-only syntax (`continue`,
  compound assignment, string interpolation, type annotations) works and error messages
  and line numbers match what Roblox reports.
- **Emulates executor APIs** — the HTTP family, a sandboxed filesystem, environment and
  introspection globals.
- **Emulates the Roblox object model** — `game`, services, `Instance`, events, and the
  value types (`Vector3`, `CFrame`, `Color3`, `UDim2`, `Enum`, …).
- **Intercepts every HTTP request** — URL, method, headers, status code and the full
  response body, saveable as a `.lua` file.
- **Never auto-runs downloaded code** — fetching a script returns its text. Running it is
  a separate, explicit action, and `loadstring` is off until you turn it on.
- **Stops runaway scripts** — a wall-clock timeout and a working Stop button, both of
  which interrupt a `while true do end` loop.

## Screenshot

The editor with the output console below, the script library and run history on the
left, and run status, emulation notes and recent requests on the right.
<img width="1919" height="999" alt="image" src="https://github.com/user-attachments/assets/f6219913-17bc-4a33-a55a-7af7f9e33bf3" />
<img width="1918" height="1009" alt="image" src="https://github.com/user-attachments/assets/3e8a7b40-e7ff-4ae0-bff0-85a905fe996c" />

---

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

---

## Running

```powershell
.\artifacts\ExecutorEmulator\ExecutorEmulator.exe
```

| Shortcut | Action |
|---|---|
| `F5` | Execute |
| `Shift+F5` | Stop |
| `Ctrl+O` | Open a script |
| `Ctrl+S` | Save the script |

State lives in `%LOCALAPPDATA%\ExecutorEmulator`:

- `settings.json` — the settings that survive a restart
- `runs.json` — run history, capped at 500 entries
- `library\` — saved scripts, one `.luau` file each, editable outside the app
- `workspace\` — everything `writefile` and friends can touch
- `crash.log` — unhandled exceptions, if any

---

## The HTTP Inspector

When a script calls `game:HttpGet("https://example.com/script.lua")` the emulator:

1. Intercepts the call before anything leaves the machine.
2. Checks it against the permission settings, asking about the host if needed.
3. Performs the request with its own HTTP client.
4. Records the URL, method, request headers and body.
5. Records the status code, response headers and the complete body as **bytes**.
6. Shows all of it in the HTTP Inspector, with **Save as .lua** and **Load in editor**.

Deliberate choices:

- **Error statuses are not hidden.** A 403 or 404 is recorded in full, and `HttpGet`
  raises a Luau error naming the status instead of returning the error page as if it were
  script source. `request{...}` reports `Success = false` with the status, because it is
  routinely called without `pcall`.
- **Redirects are not followed by default**, so a 301/302 is visible rather than silently
  resolved.
- **Bodies are stored as bytes**, so binary responses are preserved and saving a response
  writes exactly what arrived.
- **Oversized responses are truncated and flagged**, never silently shortened.
- The emulator's own place lookups go through the same interceptor, so the inspector
  shows all traffic rather than only the script's.

---

## Game identity

Scripts frequently gate on `game.PlaceId` — a hub script picks a game-specific module, or
refuses to run outside the place it was written for. Set the place id in the toolbar
before running so those scripts take their real branch.

**Resolve** looks the place up through Roblox's public API to fill in the universe id,
place name and creator. It needs HTTP enabled and shows up in the inspector like any
other request.

This is **identity only**. It does not connect to the place, create a session, or grant
any authentication. Anything genuinely requiring a logged-in Roblox client still fails,
which is the honest outcome.

---

## Emulated API reference

### HTTP

| API | Status |
|---|---|
| `game:HttpGet(url)` / `HttpGetAsync` | Full |
| `game:HttpPost(url, body, contentType)` | Full |
| `request{...}`, `http_request{...}`, `syn.request{...}`, `http.request{...}` | Full — GET/POST/etc., custom headers, cookies, response headers |
| `HttpService:GetAsync` / `PostAsync` | Works, though these are server-only in Roblox |
| `HttpService:JSONEncode` / `JSONDecode` | Full |
| `HttpService:GenerateGUID` / `UrlEncode` | Full |

Option tables accept both `Url` and `url` spellings, as published scripts use both.

### Filesystem

`readfile` `writefile` `appendfile` `isfile` `isfolder` `makefolder` `listfiles`
`delfile` `delfolder`

All confined to the workspace folder. `listfiles` returns workspace-relative paths that
feed straight back into `readfile`. Binary content round-trips unchanged.

### Environment

| API | Status |
|---|---|
| `getgenv` | Full — shared across runs, and the same table bare globals write to |
| `getrenv`, `getreg` | Full |
| `getfenv`, `setfenv` | Luau's own implementations (not overridden) |
| `getrawmetatable`, `setrawmetatable` | Full |
| `setreadonly`, `isreadonly`, `make_writeable`, `make_readonly` | Full |
| `identifyexecutor`, `getexecutorname` | Full |
| `getgc` | Approximate — see below |
| `setclipboard`, `toclipboard` | Full |
| `queue_on_teleport`, `getqueuedscripts` | Full |

### Closures

| API | Status |
|---|---|
| `hookfunction` / `replaceclosure` | Full — replaces the body in place, returns a working original |
| `hookmetamethod` | Full |
| `restorefunction` | Full — returns to the *first* original however many times it was hooked |
| `newcclosure` | Full — a real C closure: no upvalues, yieldable, not coroutine-based |
| `clonefunction` | Full — a C closure stays a C closure |
| `iscclosure`, `islclosure` | Full |
| `isexecutorclosure` | Full — and it distinguishes the emulated client from the executor |
| `getfunctionhash` | Full — SHA-384 of the constants and instructions, as hex |
| `checkcaller` | Full — from a real thread tag |
| `getnamecallmethod` | Full — the instance metatable implements `__namecall` |
| `loadstring` | Full, but **off by default** — see [Security model](#security-model) |

### The `debug` library

Added to Luau's own `debug` table, so `debug.info` and `debug.traceback` are still there.
Each one takes a function or a stack level, where level 1 is the function that called in.
All of them raise on a C closure, as sUNC specifies.

| API | Status |
|---|---|
| `debug.getconstant` / `getconstants` | Full — nil, or a hole, where a slot holds a table template or a nested prototype |
| `debug.setconstant` | Full, with one restriction: the replacement must have the constant's own type |
| `debug.getproto` / `getprotos` | Full — a retrieved prototype has nil upvalues until it is activated |
| `debug.getproto(f, i, true)` | Full — a real heap walk for the closures alive over that prototype |
| `debug.getstack` / `setstack` | Full — a frame's registers; level 0 is the C function itself, so it errors |
| `debug.getupvalue` / `getupvalues` / `setupvalue` | Full — an invalid index errors rather than returning nil |

`setconstant` refusing a type change is not a shortcut: the instruction reading a constant
slot assumes the type it found there, so a string constant reached by NAMECALL that became
a number would be read as a `TString` regardless. The error keeps that a script-level
refusal instead of memory corruption.

### Reflection

Roblox marks some properties as not bound to Luau at all: `Fire.Size` reads fine, the same
value under its serialised name `size_xml` does not. These reach them anyway.

| API | Status |
|---|---|
| `gethiddenproperty` | Full — returns the value and whether reflection was needed |
| `sethiddenproperty` | Full — writes through the canonical property, so aliases agree |
| `isscriptable` | Full — nil when there is no such property |
| `setscriptable` | Full — exposes or hides a property for ordinary indexing |
| `getthreadidentity` | Full |
| `setthreadidentity` | **Recorded, not enforced** — see below |

The answers come from Roblox's own reflection database, vendored from
[rbx-dom](https://github.com/rojo-rbx/rbx-dom) at a pinned commit and embedded compressed
(126 KB): 983 classes, 4,368 property descriptors, 9,145 defaults and 682 enums. So
`gethiddenproperty(Instance.new("Fire"), "size_xml")` answers `5, true` because the
database says `size_xml` is a `NotScriptable` alias of `Size` and that `Size` defaults
to 5 — not because a number was typed into a table. See
[`ReflectionDatabase.md`](src/Emulator.Core/Roblox/ReflectionDatabase.md) for provenance,
licence and how to refresh it.

`setthreadidentity` is the exception and says so out loud: it records a per-thread
identity and reports it back, but nothing is gated on it, and every run that calls it logs
an emulation note explaining why. rbx-dom folds Roblox's security levels into one
scriptability field, so the database cannot tell "not bound to Luau" from "needs a higher
identity". Enforcing would need Roblox's own API dump as well.

### Instances and signals

| API | Status |
|---|---|
| `cloneref` | Full — a distinct object for the same instance, so `cloneref(x) ~= x` |
| `compareinstances` | Full |
| `getinstances`, `getnilinstances` | Full |
| `gethui` | Full — a stable container outside the place's own tree |
| `firesignal` | Full — invokes the handlers immediately |
| `getconnections` | Full — with `Enabled`, `ForeignState`, `LuaConnection`, `Function`, `Thread` and `Fire`, `Defer`, `Disconnect`, `Disable`, `Enable` |
| `saveinstance` | Full — Roblox XML that opens in Studio |

### Encoding

| API | Status |
|---|---|
| `base64encode`, `base64decode` | Full — binary-safe, including NULs |
| `lz4compress`, `lz4decompress` | Full — the real LZ4 block format |

`lz4compress` emits a genuine LZ4 block with real matches in it, not a literal run with a
wrapper. It is written out in `Lz4.cs` because .NET ships no LZ4 and because the output
may be handed to something that expects the real format. `lz4decompress` takes no size
argument, as the standard here specifies — the block is self-describing.

### Roblox object model

`game` and every service Roblox defines (as objects — see below) · `Instance.new` ·
parenting with cycle detection ·
`FindFirstChild(OfClass/WhichIsA)` · `FindFirstAncestor(OfClass)` · `GetChildren` ·
`GetDescendants` · `IsA` over Roblox's own class tree · `GetFullName` · `Destroy` ·
`Clone` · `ClearAllChildren` · attributes · `GetPropertyChangedSignal` ·
`Changed` / `ChildAdded` / `ChildRemoved` with working `Connect`, `Once` and `Disconnect`.

The class tree, the service list, the enums and property defaults all come from the
reflection database described under [Reflection](#reflection), not from hand-written
tables. `IsA` walks all 983 classes; `Enum` carries all 682 enums with Roblox's own item
values — `Enum.KeyCode.Space.Value` is 32, as it is in Roblox; and reading a property you
have not assigned gives Roblox's recorded default, so `Instance.new("Part").Transparency`
is 0 and its `Size` is `4, 1.2, 2`. A property whose default this emulator cannot yet
convert to a Luau value raises an error naming it rather than reporting the property as
absent.

**Services exist as objects; most do not have working members.** `GetService` resolves
against the database's 363 `Service`-tagged classes — 25 are built at startup and the rest
are created on demand — so the emulator cannot be missing a service Roblox has, and
`game:GetService("MemoryStoreService")` returns an instance with the right `ClassName`,
ancestry and parent. That is where it stops for most of them. Only **`HttpService`,
`RunService`, `Players`, `TestService` and `Workspace`** have methods and properties wired
up; the rest are containers. For several that is faithful — `ReplicatedStorage`,
`StarterGui`, `CoreGui` and `Teams` are containers in Roblox too — but
`TweenService:Create`, `Debris:AddItem`, `CollectionService:AddTag` and the like are **not
implemented**, and say so when called:

```
'AddItem' is not implemented: Debris is emulated as a bare service, so that GetService
and the instance tree are faithful, but none of its members are emulated.
```

So a script that *fetches* a service and inspects the tree behaves correctly; one that
drives a service's API will stop at the first call, with an error naming the reason rather
than a nil that fails somewhere else later.

Value types: `Vector3`, `Vector2`, `CFrame`, `Color3`, `UDim`, `UDim2`, `Ray`, `Region3`,
`NumberRange`, `NumberSequence`, `ColorSequence`, `BrickColor`, `Random`, `Enum`,
plus `typeof`.

`CFrame` implements real 3×4 matrix maths: composition, inversion, `lookAt`, `Angles`,
`fromAxisAngle`, `fromMatrix`, point and vector space transforms, and Euler extraction.

### Task scheduling

`task.wait` `task.spawn` `task.defer` `task.delay` `task.cancel` and the legacy
`wait` / `spawn` / `delay`.

`task.wait` really sleeps and returns elapsed time; `task.spawn` runs immediately on a new
Luau thread; `defer` and `delay` are drained after the main chunk returns.

---

## Fidelity

Hooking, caller identity, namecall interception, instance serialisation and the teleport
queue are **real implementations**, not stubs. They work by manipulating Luau's own
closure and metatable machinery, which is available because the VM is linked statically —
that is a Luau internal, not a Roblox engine internal, and the distinction matters.

- **`hookfunction`** replaces a `Closure`'s body in place, so every reference captured
  before the hook also calls the replacement. It returns a genuine callable original
  (cloned before the swap — for C closures via a rebuilt equivalent, since Luau's
  `lua_clonefunction` covers Lua closures only).
- **`hookmetamethod`** lifts the metatable's read-only flag and hooks the named
  metamethod, so it works on emulated instances.
- **`newcclosure`** returns a real C closure with **no upvalues** — the wrapped function
  lives in a weak-keyed registry table and the forwarder identifies itself from its own
  stack frame — and it is **yieldable**, because it carries a continuation and calls
  through `lua_pcallyieldable`. It is not coroutine-based: the target runs on the caller's
  own thread, and errors are re-raised unchanged whether or not it yielded first.
- **`isexecutorclosure`** distinguishes the emulated *client* from the *executor*.
  `print`, `task.wait` and `typeof` exist in a plain Roblox client, so it reports false for
  them even though this emulator supplies them; `cloneref` and `getgc` report true. Host
  functions all share one trampoline, so the answer comes from the function's id and the
  registry rather than from its body.
- **`getfunctionhash`** hashes the proto's constants followed by its instructions, which
  is what makes `return "a"` and `return "b"` hash differently — they compile to identical
  bytecode.
- **`cloneref`** hands back a distinct Luau object for the same instance. The instance
  `__eq` compares objects rather than handles, which is what makes `cloneref(x) ~= x` true
  while ordinary references stay equal.
- **`checkcaller`** answers from a real thread tag applied to executor-created threads.
- **`getnamecallmethod`** works because the instance metatable implements `__namecall`.
- **`getconnections`** returns connection objects carrying the real handler and the thread
  that connected it, recorded at `Connect` time because it cannot be recovered afterwards.
- **`saveinstance`** serialises the tree to Roblox XML that opens in Studio.
- **`Player:IsInGroup` / `GetRankInGroup`** query Roblox's public groups endpoint.

### Obfuscated scripts

Payloads from obfuscators that embed their own interpreter — Luraph and the like — are
ordinary Luau source: an encoded instruction stream, a decoder, a constant pool and a
dispatch loop. They run here, because this is the real Luau VM and because Luau itself
supplies the primitives they lean on (`bit32`, `getfenv`, `setfenv`, `newproxy`,
`string.byte`/`char`, `coroutine`). There is a test
(`LoadStringTests.APayloadCarryingItsOwnInterpreterRuns`) that runs exactly that shape.

More usefully: **obfuscation does not hide what a script touches.** HTTP interception and
every other emulated API sit at the host-function boundary, so a request is recorded
whether the script that made it is readable or not. Reading the source is optional;
watching the behaviour is not.

Two practical limits. Payloads shipped as **compiled Luau bytecode** rather than source
are not loadable — `loadstring` compiles source, and no bytecode-loading primitive is
exposed. And a Lua-level interpreter is one to two orders of magnitude slower than native,
so a heavy payload can exceed the default 30-second script timeout; raise it in Settings.

### Documented constraints

These are properties of Luau or of the emulator's scope, not shortcuts:

| Behaviour | Why |
|---|---|
| A hook's replacement cannot have more upvalues than the target | A Luau closure's upvalue array is sized when it is allocated. This is the same constraint sUNC documents; wrap the replacement to reduce its captures. The error names both counts. |
| `getgc` is reachability-based | Luau exposes no API to walk the collector. It finds objects reachable from the registry, globals and executor environment, not unreferenced ones. |
| `Instance:WaitForChild` returns immediately | Nothing adds children asynchronously, so waiting cannot help. Without a timeout argument it raises "Infinite yield possible" rather than appearing to hang. |
| `RBXScriptSignal:Wait()` errors | It would yield forever. `Connect` works normally. |
| Input, physics and rendering events never fire | There is no renderer or physics step. Connections are accepted so initialisation code reaches the logic worth inspecting. |
| `Enum` item `.Value` ordinals are positional | They do not match Roblox's numbers. Identity and `.Name` comparison are faithful. |
| `CFrame:Lerp` blends linearly, not by slerp | Position interpolation is exact; large angular differences differ. |
| `Random` uses Luau's generator | A given seed yields a different sequence than in Roblox. |

### Not implemented

Measured against [sUNC](https://docs.sunc.io/), which is the closest thing to a standard
for these APIs. Most of these are tractable in this architecture — the object graph and
signals are owned by the emulator — they simply are not built yet.

- **`loadfile` and `dofile` are absent** by deliberate choice: they load code by path from
  the real filesystem. `loadstring` is present but gated, see below.
- **Missing instance APIs:** `fireclickdetector`, `fireproximityprompt`,
  `firetouchinterest`, `getcallbackvalue`.
- **Missing signal APIs:** `replicatesignal`.
- **Missing script APIs:** `getsenv`, `getscripts`, `getrunningscripts`,
  `getloadedmodules`, `getscriptbytecode`, `getscriptclosure`, `getscripthash`.
- **Thread identity is recorded, not enforced** — see [Reflection](#reflection). The rest
  of the reflection group is implemented against Roblox's real database.
- **Most services are objects without members.** Every service Roblox defines resolves,
  with the right class, ancestry and parent, but only `HttpService`, `RunService`,
  `Players`, `TestService` and `Workspace` have members wired on. `TweenService:Create`,
  `Debris:AddItem` and the like raise an error saying they are not implemented. See
  [Roblox object model](#roblox-object-model).
- **Drawing library** is absent and would need a renderer.
- **`filtergc`**, `getcustomasset`.

Each of these raises an error naming the reason rather than returning a stub, so a
script that reaches for one fails at that line instead of somewhere later.

## Security model

- Never injects into, attaches to, or communicates with Roblox.
- Never executes a downloaded script automatically. Fetching returns text; running is a
  separate action, and loading a response into the editor says so explicitly.
- **`loadstring` is off by default.** It exists and works, but the setting that enables it
  starts off, and every call is logged to the console whether it is permitted or refused.
  The reasoning: nothing else here is weakened by `loadstring` — a fetch still goes
  through the Inspector and is still recorded — but it collapses "fetch a script" into
  "run a script" in one call, so a pasted loader could be running before anyone read what
  it pulled down. Requiring you to turn it on keeps that a deliberate act. With it off the
  function still exists and raises an error explaining itself, rather than being absent
  and producing "attempt to call a nil value".
- `loadfile` and `dofile` are not exposed at all — they read code by path from the real
  filesystem, which the workspace confinement exists to prevent.
- Outbound HTTP is **off by default**, and when on, each host is approved once per
  session. Approvals are never persisted.
- Filesystem access is confined to the workspace folder. Paths are checked after full
  resolution, so `..`, absolute paths, UNC paths and reserved device names are all
  rejected; directory links are not followed.
- Request timeouts and response size caps, both configurable.
- Scripts can always be stopped, including mid-loop.
- Filesystem writes and other sensitive calls are reported in the console.

---

## Project structure

```
ExecutorEmulator/
├─ native/
│  ├─ LuauHost/           C ABI bridge over the Luau VM (lh_* exports)
│  ├─ luau/               Fetched on first build; not committed
│  └─ build-native.ps1
├─ src/
│  ├─ Emulator.Luau/      P/Invoke bindings, Lua stack wrapper, VM lifetime
│  ├─ Emulator.Core/      Executor APIs, sandbox, HTTP interception, Roblox model
│  │  ├─ Api/             base, task, http, filesystem, environment, hooks,
│  │                   encoding, loadstring
│  │  ├─ Http/            interceptor and exchange records
│  │  ├─ Roblox/          object model, bridge, enums, Prelude.luau
│  │  └─ Data/            settings, run history and script library on disk
│  └─ Emulator.App/       WPF front end
├─ tests/Emulator.Tests/  276 tests
└─ build.ps1
```

The Roblox value types are implemented in `Roblox/Prelude.luau` rather than C#. They are
pure value types with no host state, so expressing them in Luau is a fraction of the code
of the equivalent C API calls, and they are compiled by the real Luau compiler at startup.
`Instance` and the services are backed by a managed object graph instead, so the
Environment Explorer can render the tree without executing any Luau.

---

## Testing

```powershell
dotnet test .\tests\Emulator.Tests\Emulator.Tests.csproj
```

236 tests covering the VM (compilation, Luau-specific syntax, error line numbers, timeout
and stop), the Roblox object model, value-type maths, the sandbox (including escape
attempts), the executor APIs, the `debug` library, reflection, and HTTP interception against a real loopback
`HttpListener` — real sockets, real status lines, real headers.

They assert behaviour rather than existence, which is the only kind of test worth having
here. A hook must change a reference captured *before* the hook. `newcclosure` must yield
across a real `coroutine.yield` — `task.wait` sleeps the thread rather than yielding, so a
test built on it would pass without proving anything. `lz4decompress(lz4compress(x))` must
equal `x` at every length where the format changes shape, and the documented 43-byte
example must compress to exactly 34 bytes. `base64` must round-trip all 256 byte values.

---

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). It covers the build, what the tests are expected to
prove, the six places in the native layer that will bite you, and why you should never
hand-write a table of Roblox classes or enums.

---

## Licence

MIT. See [LICENSE](LICENSE).

### Third-party code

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

The only other runtime dependency is AvalonEdit (MIT), the script editor; the test project
additionally uses xUnit and Microsoft.NET.Test.Sdk.

Not affiliated with, endorsed by, or connected to Roblox Corporation.
