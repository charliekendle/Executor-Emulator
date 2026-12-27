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
- [Fidelity](#fidelity) — including [obfuscated scripts](#obfuscated-scripts),
  [undefined globals](#undefined-globals-are-reported-by-name) and
  [what is not implemented](#not-implemented)
- [Roadmap](#roadmap) — what is planned but **not** built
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
left, and run status, emulation notes, the emulated clipboard and recent requests on the
right.

These were taken before the window was restyled, so the current one looks different.

<img width="1917" height="1009" alt="image" src="https://github.com/user-attachments/assets/ecaa9b88-a338-4eea-a414-9cc5c4ce27ba" />

<img width="1917" height="1003" alt="image" src="https://github.com/user-attachments/assets/a2c70234-7daf-4c21-99ad-d57f9f45480b" />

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
| `F5` | Run |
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

Entering a place id looks it up through Roblox's public API on its own, filling in the
universe id, place name and creator, and showing the place's icon beside the toolbar. It
needs HTTP enabled; with HTTP off nothing is fetched, and the last place's universe id, name
and creator are cleared rather than left describing the new id. **Resolve**
runs the same lookup again, for retrying after a failure.

Those four requests are the emulator's own rather than a script's, and they are treated
differently in two narrow ways:

- **They are not prompted for**, when the host is one of Roblox's own. Typing the id is
  already the decision the per-host prompt would be asking for, and it used to ask four
  times for one id. Only `Emulator`-sourced requests qualify and only on Roblox's domains,
  matched on a dot boundary — a script calling `httpget` on the same host still prompts,
  and `roblox.com.example.net` is not Roblox. `Allow outbound HTTP` still governs all of it.
- **They do not write a line to the console**, so a script's own output is not buried in
  someone else's HTTP. Failures still do.

They are still recorded in full and still appear in the HTTP Inspector. Hiding these
lookups from the inspector would make the inspector a lie, which is the
opposite of the point.

The executor name in Settings works the same way. `identifyexecutor()` returns
`ExecutorEmulator` until another name is picked from the dropdown, which loads its names from
ScriptBlox's public executor list the first time it is opened. That request is also the
emulator's own: not prompted for, on `scriptblox.com` exactly. It is also the one request
left out of the HTTP Inspector and the console, because it fills in a setting and says nothing
about a script; a script fetching the same address is shown as usual. A failure is reported
under the dropdown. With HTTP off the dropdown offers only the emulator's name and the current
one. The version returned beside the name is the one ScriptBlox lists for that executor, or
the emulator's own where it lists none.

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
`delfile` `delfolder` `loadfile`

All confined to the workspace folder. `listfiles` returns workspace-relative paths that
feed straight back into `readfile`. Binary content round-trips unchanged.

`loadfile` is behind the same switch as `loadstring`, and for the same reason: a script
can write what it just downloaded and load the file instead of the string, so gating one
and not the other gates nothing. A missing file or a syntax error comes back as
`nil, message`; only the refusal raises.

### Environment

| API | Status |
|---|---|
| `getgenv` | Full — shared across runs, and the same table bare globals write to |
| `getrenv`, `getreg` | Full |
| `getfenv`, `setfenv` | Luau's own implementations (not overridden) |
| `getrawmetatable`, `setrawmetatable` | Full |
| `setreadonly`, `isreadonly`, `make_writeable`, `make_readonly` | Full |
| `identifyexecutor`, `getexecutorname` | Full — the name is chosen in Settings, and the version follows it |
| `getgc` | Approximate — see below |
| `filtergc` | Full over the same candidates `getgc` reaches — every documented filter, both overloads |
| `setclipboard`, `toclipboard` | Full, but deliberately **not** the system clipboard — see below |
| `queue_on_teleport`, `getqueuedscripts` | Full |

`setclipboard` succeeds, but the text goes to the **Emulated clipboard** pane in the sidebar
rather than to the system clipboard, and a button there puts it on the real one if you want
it. Replacing what someone was about to paste is one of the few things a script can do here
that reaches outside the emulator, and it is worth seeing rather than suffering. The call is
reported in the console with its length either way.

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

### `require`

`require(moduleScript)` compiles the module's `Source`, runs it once, and caches the value
it returned, so a second require hands back the same value rather than an equal one. The
chunk is named after the module, so an error inside it reads `Workspace.Thing.Module:3:`
the way Roblox's does.

What it gets right beyond returning a value:

| | |
|---|---|
| `script` inside the module | Is the module, not the editor's own `script`, so `script.Parent` finds its siblings |
| Everything else | Falls through to the shared executor environment, writes included, exactly as `loadstring`'s chunk does |
| A module that returns zero or several values | Raises "Module code did not return exactly one value", saying how many it returned |
| A cyclic require | Raises "Requested module was required recursively" rather than recursing until the C stack runs out |
| A module that errored | Raises "Requested module experienced an error while loading" on every later require, rather than re-running a module that may already have changed the tree |
| `isexecutorclosure` on a function a module returned | `false`. A module is the emulated client's code; a real executor hands that compilation to Roblox's own loader |

`require` is **behind the `loadstring` gate**, for the reason `loadfile` is: a script can
assign what it downloaded to a module's `Source` and require that instead, so gating one
and not the other gates nothing. The asset-id and path-string forms refuse — see
[Not implemented](#not-implemented).

`getloadedmodules` answers from this: the modules that have finished loading, in the order
they were required, excluding any that errored or were never required.

Roblox's own documentation gives `require`'s signature and nothing else — no error text,
nothing about caching, cycles, or a module that failed. The behaviour above is therefore
decided rather than quoted, and the reasoning sits on the code that makes each decision.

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
| `getscripts` | Full — every `LuaSourceContainer` the emulator holds |
| `getloadedmodules` | Full — the modules `require` finished loading, in order; see [`require`](#require) |
| `getrunningscripts`, `getsenv`, `getscripthash`, `getscriptbytecode`, `getscriptclosure`, `getscriptfromthread` | Refuse, naming the reason: nothing here runs a Roblox script or holds its bytecode |
| `firesignal` | Full — invokes the handlers immediately |
| `getconnections` | Full — with `Enabled`, `ForeignState`, `LuaConnection`, `Function`, `Thread` and `Fire`, `Defer`, `Disconnect`, `Disable`, `Enable` |
| `fireclickdetector` | Full — `MouseClick`, `RightMouseClick`, `MouseHoverEnter`, `MouseHoverLeave`, each passing the player |
| `fireproximityprompt` | Full — fires `Triggered`; the hold events are not raised, because the call is specified to skip the hold |
| `firetouchinterest` | Full — `Touched` / `TouchEnded` on part2 with part1 as the argument, by boolean or by `0`/`1` |
| `getcallbackvalue` | Refuses, naming the reason: an emulated instance has no write-only property to bypass, and the reflection database records no callbacks |
| `replicatesignal` | Refuses, naming the reason: there is no server for a replicated signal to reach |
| `saveinstance` | Full — Roblox XML that opens in Studio |

The three `fire*` functions run their handlers immediately, as `firesignal` does. What they
do not reproduce is the gate each one bypasses in Roblox: there is no character position
for `MaxActivationDistance` to measure against, no `HoldDuration` to wait out and no
physics to decide whether two parts could touch. The emulator is already in the state those
functions exist to produce, and each says so once rather than implying the bypass happened.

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
`GetDescendants` · `IsA` over Roblox's own class tree · `GetFullName` · `Destroy` (which
locks `Parent`) · `Clone` (which honours `Archivable`) · `ClearAllChildren` · attributes ·
`BindableEvent:Fire` · `BindableFunction:Invoke`.

These signals fire, with working `Connect`, `Once`, `Wait` and `Disconnect`: `Changed` ·
`GetPropertyChangedSignal` · `AttributeChanged` · `GetAttributeChangedSignal` ·
`ChildAdded` · `ChildRemoved` · `DescendantAdded` · `DescendantRemoving` ·
`AncestryChanged` · `Destroying`. Queued events keep their order within one signal, but not
between two different ones.

The class tree, the service list, the enums and property defaults all come from the
reflection database described under [Reflection](#reflection), not from hand-written
tables. `IsA` walks all 983 classes; `Enum` carries all 682 enums with Roblox's own item
values — `Enum.KeyCode.Space.Value` is 32, as it is in Roblox; and reading a property you
have not assigned gives Roblox's recorded default, so `Instance.new("Part").Transparency`
is 0 and its `Size` is `4, 1.2, 2`. Every value encoding a script can reach by indexing is
converted — including `Rect`, `Font`, `Axes`, `Faces`, `Ray`, `ContentId` and the
sequences. What is left are the four the engine reaches by its own methods rather than as
a value (`Attributes`, `Tags`, `SecurityCapabilities`, `SharedString`), none of which is
scriptable, and reading one through `gethiddenproperty` raises an error naming it rather
than reporting the property as absent.

Two encodings read as `nil` and mean it: an `OptionalCFrame` holding nothing, and
`CustomPhysicalProperties` on a part that has none. In both the property really is unset,
which is a different thing from a default that could not be converted.

**Services exist as objects; most do not have working members.** `GetService` resolves
against the database's 363 `Service`-tagged classes — 25 are built at startup and the rest
are created on demand — so the emulator cannot be missing a service Roblox has, and
`game:GetService("MemoryStoreService")` returns an instance with the right `ClassName`,
ancestry and parent. That is where it stops for most of them. Only **`HttpService`,
`RunService`, `Players`, `TestService`, `Workspace`, `CollectionService`, `Debris`,
`TweenService`, `UserInputService`, `ContextActionService`, `VirtualInputManager`,
`MarketplaceService` and `TeleportService`** have methods and properties wired up; the rest are containers. For
several that is faithful — `ReplicatedStorage`, `StarterGui`, `CoreGui` and `Teams` are
containers in Roblox too — but the rest are **not implemented**, and say so when called:

```
'GetTopicsAsync' is not implemented: MessagingService is emulated as a bare service, so
that GetService and the instance tree are faithful, but none of its members are emulated.
```

So a script that *fetches* a service and inspects the tree behaves correctly; one that
drives a service's API will stop at the first call, with an error naming the reason rather
than a nil that fails somewhere else later.

Value types: `Vector3`, `Vector2`, `CFrame`, `Color3`, `UDim`, `UDim2`,
`Path2DControlPoint`, `Ray`, `Region3`, `NumberRange`, `NumberSequence`, `ColorSequence`,
`BrickColor`, `Random`, `TweenInfo`, `Rect`, `Vector3int16`, `Axes`, `Faces`, `Font`,
`PhysicalProperties`, `RaycastParams`, `OverlapParams`, `CatalogSearchParams`,
`FloatCurveKey`, `RotationCurveKey`, `ValueCurveKey`, `SharedTable`, `InstanceHandle`,
`SecurityCapabilities`, `Content`, `PathWaypoint`, `DockWidgetPluginGuiInfo`,
`Vector2int16`, `Region3int16`, `DateTime`, `Enum`, plus `typeof`.

Every global datatype constructor in Roblox's reference is now installed. Some limits:

- **`RaycastParams` and `OverlapParams` are real; the queries that take them are not.**
  `workspace:Raycast` and the other spatial queries refuse, because there is no geometry to
  search and an empty result would claim nothing was hit.
- **`DateTime`** covers years 1400 to 9999 and every documented format token. Month names,
  day names and AM/PM work for English and `zh-cn`; the composite tokens (`LT`, `LL` and the
  rest) for `en`, `en-us` and `zh-cn`, the locales whose forms Roblox documents. Other
  locales format numbers and refuse the tokens that need locale data.
- **`SharedTable`** is complete, but nothing here runs in parallel, so its atomicity is
  never tested by anything.
- **`User`** exists and both constructors refuse: Roblox publishes neither the range of a
  valid domain user id nor the string format. `SecurityCapabilities.fromCurrent` refuses
  because there is no capability sandbox to report on.

None of these reports as the executor's own: `isexecutorclosure(UDim2.new)` is false,
because Roblox defines the type and a real executor never compiled its constructor. That
was wrong until recently — the prelude defining them was registered as executor code, so
every constructor in it answered true.

Every one of those carries `__type` on its metatable, which is what `typeof` reports, so
it names the type rather than inferring one from the fields. Inference is left for a bare
table only — and that is the difference between `typeof(UDim2.new(...))` answering
`UDim2` and answering `Vector2`, which it used to, both types having an `X` and a `Y`.

`CFrame` implements real 3×4 matrix maths: composition, inversion, `lookAt`, `Angles`,
`fromAxisAngle`, `fromMatrix`, point and vector space transforms, Euler angles in any
documented rotation order, and a spherical `Lerp`.

`BrickColor` carries Roblox's published table of 208 colours and its 128-colour palette, and
`Font.fromEnum` its published font table. The behaviour of these types comes from Roblox's
documentation and has not been compared with a running client.

### Monetization services

`MarketplaceService` and `TeleportService` are the two services where almost nothing can
work and the reasons differ from each other, so each member names its own.

Three things are real:

| Member | What it does here |
|---|---|
| `GetProductInfo`, `GetProductInfoAsync` | Fetches from the same public endpoints Roblox's own implementation proxies, so an asset or a pass gets the real answer, decoded key for key. |
| `SetTeleportSetting`, `GetTeleportSetting` | A real store. These are a local store in Roblox too, so a store that lives for the session is the whole of what they do. |
| `GetLocalPlayerTeleportData`, `GetArrivingTeleportGui` | Answer `nil` — which is what Roblox answers a player who did not arrive by teleport, and nobody arrived here. An answer, not a stub. |

`GetProductInfo` covers `Enum.InfoType.Asset`, `GamePass` and `Bundle`. `Product` and
`Subscription` refuse *before* making a request, because developer products and
subscriptions are served only to the experience that owns them — and an asset lookup would
answer for some developer-product ids, which would be worse than refusing. `Bundle` is
mapped by hand from Roblox's public bundle endpoint, whose shape differs from the
documented dictionary; the keys that endpoint does not carry are absent rather than
guessed, and the call records an approximation saying so.

A disallowed `SetTeleportSetting` value — an instance, a function, a thread, or a table
containing one — is dropped and an error written to the console, which is what Roblox
documents. The check walks tables, because the restriction is on what the table holds.

Everything else refuses, and the refusal is on the *call* rather than the read, because in
Roblox the member genuinely is a function and the call is what cannot happen:

```
MarketplaceService:PromptPurchase is not supported by this emulator: it opens Roblox's
purchase flow against a signed-in account, and this emulator has no purchase UI, no
session and no Robux. Nothing could be shown, agreed to or charged
```

```
TeleportService:TeleportAsync is not supported by this emulator: a teleport moves the
player to another Roblox server, and this emulator never connects to one. There is nowhere
to go, nothing to arrive at, and no player to move
```

The ownership queries — `PlayerOwnsAsset`, `UserOwnsGamePassAsync` and the rest — refuse
for a measured reason rather than an assumed one: Roblox's inventory API answers HTTP 403
to an anonymous request, so the answer would have to be invented.

### Task scheduling

`task.wait` `task.spawn` `task.defer` `task.delay` `task.cancel` and the legacy
`wait` / `spawn` / `delay`.

`task.wait` really sleeps and returns elapsed time; `task.spawn` runs immediately on a new
Luau thread. `defer` and `delay` are drained after the main chunk returns **and inside each
slice of a `task.wait`**, along with queued events, the tween stepper and RunService's
frame signals: a wait is this emulator's frame boundary, so work queued before one has run
by the time it returns, as it would in Roblox. See [Frames](#frames).

`spawn`, `defer` and `delay` take a function or a thread and return the thread, which
`task.cancel` accepts. Everything a script schedules runs under the script's own timeout,
waits included. One difference: a thread inside `task.wait` is blocked rather than
suspended, so it counts as running, and `task.cancel` refuses it and says so.

### Tweens

`TweenService:Create` and `GetValue`, `TweenInfo`, and Tween objects with `Play`, `Pause`,
`Cancel`, `PlaybackState` and `Completed`.

The curves are the real ones — Linear, Sine, Back, Quad, Quart, Quint, Bounce, Elastic,
Exponential, Circular and Cubic, in all three directions. `Bezier` and `Spring` raise, as
they do in Roblox, because neither is defined by alpha alone.

Numbers, `Vector2`, `Vector3`, `Color3`, `UDim`, `UDim2` and `CFrame` interpolate; a
`CFrame` goes through the prelude's own `Lerp` so a tweened one and a hand-written
`a:Lerp(b, t)` cannot disagree. A property type that cannot be interpolated raises at
`Create` rather than handing back a tween that drives nothing. Delay, reversing and repeats
(including `-1` for forever) all work, a second tween on the same property cancels the
first as Roblox documents, and a tween fires the instance's `Changed` signals just as a
script's own write does.

A tween advances wherever the emulator lets time pass: inside `task.wait` and in the pump
after the chunk. A script that plays one and then busy-loops without waiting will not see
it move, because nothing hands control back.

### Frames

`RunService.RenderStepped`, `Stepped` and `Heartbeat` fire, along with
`BindToRenderStep` / `UnbindFromRenderStep`.

```lua
local run = game:GetService("RunService")

local elapsed = 0
run.Heartbeat:Connect(function(deltaTime)
    elapsed = elapsed + deltaTime
end)

task.wait(0.5)
print(elapsed)  --> about 0.5
```

They fire in Roblox's order within a frame — `RenderStepped` and the render-step bindings
before the frame would be drawn, `Stepped` as the physics step begins, `Heartbeat` after
it. `Stepped` is the one that passes **two** arguments, the running time and the step;
the other two pass only the step. Render-step bindings run in ascending priority order,
which is the direction `Enum.RenderPriority` is numbered for — `First` is 0, `Last` is 2000.

**A frame happens where the emulator lets time pass**, which is the same place a tween
advances: inside `task.wait`, and in the pump after the chunk while there is still work. A
script that connects `Heartbeat` and then busy-loops without waiting sees no frames,
because nothing hands control back. A script that waits sees a frame per wait slice, so
about 40 a second; the 60 Hz gate in the stepper is a **ceiling**, not a target, and exists
to stop the pump's loop firing a frame per iteration. `deltaTime` is the real elapsed time
either way, so a handler that integrates with it is correct at either rate.

What this deliberately does not do is keep the emulator running because a frame signal has
a listener. Roblox runs until the player leaves; this runs a script to completion, and a
connected `Heartbeat` that kept every such script pumping until its budget expired would be
a timeout dressed up as fidelity.

### Input

`UserInputService` answers and raises, `ContextActionService` binds, and
**`VirtualInputManager` is what drives both** — `SendKeyEvent`, `SendMouseButtonEvent`,
`SendMouseMoveEvent` and `SendMouseWheelEvent`, with Roblox's own signatures.

A script sends input and then observes it:

```lua
local vim = game:GetService("VirtualInputManager")
local uis = game:GetService("UserInputService")

uis.InputBegan:Connect(function(input, gameProcessed)
    print(input.UserInputType.Name, input.KeyCode.Name, gameProcessed)
end)

vim:SendKeyEvent(true, Enum.KeyCode.E, false, nil)  --> Keyboard E false
print(uis:IsKeyDown(Enum.KeyCode.E))                --> true
```

**The input does not come from this app's own window, deliberately.** The person typing
into the editor is operating a tool for reading untrusted scripts; the player whose input a
script wants is a fiction inside the emulated client. Wiring the first to the second would
mean a script that connects `InputBegan` starts receiving the keystrokes of whoever is
reading it, which is not emulation. `VirtualInputManager` is the door instead because
Roblox already defines it for exactly this purpose, so a script or a test drives input with
the same calls it would use in Studio and the emulator invents no API of its own.

`UserInputService` has `IsKeyDown`, `IsMouseButtonPressed`, `GetKeysPressed`,
`GetMouseButtonsPressed`, `GetMouseLocation`, `GetMouseDelta`, `GetLastInputType`,
`GetFocusedTextBox`, the gamepad queries, the device properties and `InputBegan` /
`InputChanged` / `InputEnded`. A key sent down is down until it is sent up; a repeated key
raises `InputBegan` once, as Roblox does; mouse movement reaches `InputChanged` rather than
`InputBegan`; and the wheel reports its direction in `Position.Z`.

`ContextActionService` has `BindAction`, `BindActionAtPriority`, `UnbindAction`,
`UnbindAllActions`, `GetBoundActionInfo`, `GetAllBoundActionInfo` and `CallFunction`.
Handlers receive `(actionName, inputState, inputObject)` and run highest priority first.
**Anything a handler returns other than `Enum.ContextActionResult.Pass` sinks the input**,
`nil` included — that is Roblox's rule and it is the opposite of what the name suggests.
Sinking hides the input from lower-priority *actions* only, never from the
`UserInputService` signals, which have already run.

An `InputObject` is a real instance, and one is **pooled per distinct input** rather than
built per event. That is what Roblox does — one object carries a single input from `Begin`
through to `End` — and it is also the only version that does not leak: the bridge
registers every instance Luau is handed and never forgets one, so a fresh InputObject per
keystroke would fill `getinstances()` with spent ones.

What is not emulated, and says so once when reached: `MouseBehavior` is recorded rather
than enforced, because there is no pointer to lock; `GetMouseDelta` reports the last
movement rather than zero, for the same reason; `gameProcessedEvent` is always false,
because no emulated UI consumes input ahead of a script; `TouchEnabled`, `GamepadEnabled`
and `VREnabled` are false because nothing drives them, and `GetSupportedGamepadKeyCodes` is
empty to match; and `createTouchButton` is accepted and ignored, because there is nothing
to draw one on.

One difference worth knowing about: Roblox calls item 0 of `Enum.KeyCode` `Unknown`, and
the reflection database calls it `None`. A mouse event's `KeyCode` is therefore
`Enum.KeyCode.None` here, and `Enum.KeyCode.Unknown` raises "not a valid member" because
the item genuinely is absent. The fix belongs in the database rather than in the emulator.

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
- **`checkcaller`** answers from a real thread tag applied to executor-created threads. A
  coroutine or scheduled function inherits it, and an event handler has the tag of the
  thread that connected it.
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

### Undefined globals are reported by name

Reading a global that does not exist is legal Lua: the read answers `nil` and says
nothing, and the script dies a line later on `attempt to index nil with 'new'`. That
message names the *member* and never the global, and in a minified chunk — which is most
of what gets downloaded — it reports line 1 for the whole file. On the scripts this tool
exists to read, it said nothing at all.

So the emulator writes a note the first time a run reads a global it does not define:

```
[emulator] script read the global 'syn', which this emulator does not define
```

It is a **note, not an error**, because an undefined global is not one — feature detection
(`if syn then`) reads globals that are absent on purpose and is reported the same way. The
read still answers `nil`; nothing about the script's behaviour changes. Each name is
reported once per run, and again on the next run, because the point is to diagnose the run
in front of you.

The mechanism is the shared environment table's `__index`, which is a host function rather
than the globals table itself. That is the one place this deviates from a real executor's
environment, and `getrawmetatable(getgenv()).__index` is a function here for that reason.

### Documented constraints

These are properties of Luau or of the emulator's scope, not shortcuts:

| Behaviour | Why |
|---|---|
| A hook's replacement cannot have more upvalues than the target | A Luau closure's upvalue array is sized when it is allocated. This is the same constraint sUNC documents; wrap the replacement to reduce its captures. The error names both counts. |
| `getgc` is reachability-based | Luau exposes no API to walk the collector. It finds objects reachable from the registry, globals and executor environment, not unreferenced ones. |
| `Instance:WaitForChild` returns immediately | Nothing adds children asynchronously, so waiting cannot help. Without a timeout argument it raises "Infinite yield possible" rather than appearing to hang. |
| `RBXScriptSignal:Wait()` errors when nothing could fire the signal | It would yield forever. With scheduled work, a running tween, a queued event or a frame handler pending it waits, and returns the event's arguments. |
| Tables sent through a `BindableEvent` or `BindableFunction` are shared | Roblox passes a copy. The run says so when it happens. |
| Physics events never fire | There is no physics step. Connections are accepted so initialisation code reaches the logic worth inspecting. Input events *do* fire — see [Input](#input) — and so do RunService's frame signals, but only where the emulator lets time pass; see [Frames](#frames). |
| `Random` is not Roblox's generator | A seed always gives the same sequence here, but not the sequence Roblox gives for it. |

### Not implemented

Measured against [sUNC](https://docs.sunc.io/), which is the closest thing to a standard
for these APIs. After the current round, **every entry in its index is answered** — most
implemented, the rest a *deliberate refusal* rather than something unbuilt. Each refusal
raises an error naming its reason, because for each of them there is no answer a script
could have been handed.

- **`dofile` is absent** by deliberate choice: loading and calling in one step is the thing
  the `loadstring` gate exists to make deliberate, and sUNC does not document it.
  `loadfile` is present behind that same gate.
- **`getcallbackvalue` refuses.** An emulated instance has no write-only property for it
  to bypass — assigning `OnInvoke` stores it where indexing reads it from — and the
  reflection database cannot tell a callback from any other property, because it catalogues
  properties that serialise and callbacks do not. Implementing it would be a function that
  does nothing indexing does not, answering for every property rather than only callbacks.
- **`replicatesignal` refuses**, because there is no server for a replicated signal to
  reach and nothing to answer it. Firing the connections locally is `firesignal`.
- **`getcustomasset` refuses**, because it needs a Roblox content directory to copy the
  file into and a renderer to consume the id. A well-formed content id would be the worst
  answer available: assigning it to `SoundId` would succeed and `Play()` would silently do
  nothing.
- **The script APIs other than `getscripts` and `getloadedmodules` refuse rather than
  answer**, because nothing here runs a Roblox script or holds its bytecode. Each names
  that reason at the call.
- **`require` with an asset id or a path string refuses.** An asset id asks Roblox to
  download and insert a model, and nothing here delivers assets; the path string form
  resolves through Luau's require-by-string rules, and this emulator has neither a script
  hierarchy on disk nor an alias map to resolve one against. Requiring the ModuleScript
  itself is [fully supported](#require).
- **Thread identity is recorded, not enforced** — see [Reflection](#reflection). The rest
  of the reflection group is implemented against Roblox's real database.
- **Most services are objects without members.** Every service Roblox defines resolves,
  with the right class, ancestry and parent, but only `HttpService`, `RunService`,
  `Players`, `TestService`, `Workspace`, `CollectionService`, `Debris`, `TweenService`,
  `UserInputService`, `ContextActionService`, `VirtualInputManager`, `MarketplaceService`
  and `TeleportService` have members wired on. The rest raise an error saying they are not
  implemented. See [Roblox object model](#roblox-object-model).
- **Most of `MarketplaceService` and `TeleportService` refuse, each for its own reason.**
  A purchase prompt has no UI, no session and no Robux to charge; an ownership query needs
  the user's own credentials, which Roblox's inventory API requires (it answers HTTP 403 to
  an anonymous request); a teleport has no server to go to; `ReserveServer` and the
  subscription and developer-product lookups are served only to the experience that owns
  them. `BindReceiptHandler` refuses rather than hand back a connection for a callback that
  cannot fire. The eight `Prompt*Finished` events and the two teleport events connect and
  never fire, like the other accepted-but-never-raised signals. See
  [Monetization services](#monetization-services).
- **`FireServer`, `FireClient`, `FireAllClients`, `InvokeServer` and `InvokeClient`
  refuse**, for the same reason `replicatesignal` does — there is no server, no other
  clients and no replication, so nothing would answer and nothing would receive it. Each
  resolves as a function, because in Roblox it is one; the call is what cannot happen.
  `OnServerEvent` and `OnClientEvent` are still accepted connections, like every other
  signal nothing raises.
- **`Drawing.new` refuses**, because the library needs a renderer over a Roblox viewport
  and this never attaches to Roblox, so there is nothing to draw over. WPF is a renderer,
  so it is buildable; the objection is the viewport, not the drawing. A bad type string is
  still reported as a bad type string, before the refusal, because that is the script's bug
  either way. `getrenderproperty` and `setrenderproperty` refuse with it, since no Drawing
  object can exist to pass them. `isrenderobj` and `cleardrawcache` *answer* instead: with
  no Drawing object in existence, false of every value and a clear of nothing are true
  answers rather than stand-ins. The group was previously absent altogether, which made a
  script reaching for it die on `attempt to index nil with 'new'` — naming neither the
  library nor the reason, and in a minified chunk naming nothing at all.

Each of these raises an error naming the reason rather than returning a stub, so a
script that reaches for one fails at that line instead of somewhere later.

---

## Roadmap

> **Nothing in this section is implemented.** Every box below is unchecked, and will stay
> unchecked until the thing works and has tests. It is a plan, not a feature list — read
> [What it does](#what-it-does) and [Not implemented](#not-implemented) for what is
> actually true today.

### The GUI viewport

A script that builds a `ScreenGui` currently runs to completion and displays nothing. The
instances all exist and their properties round-trip; there is simply no renderer. This is
the largest item here and the one that would change the app most.

- [ ] **Layout pass** — resolve `UDim2` scale+offset against the parent rect, apply
      `AnchorPoint`, sort by `ZIndex`, produce absolute rects as a tree walk.
- [ ] **Real `AbsolutePosition` / `AbsoluteSize`** — today these fall through to the
      reflection database's default, so a script reading them gets a plausible-looking
      zero. That is the one stub currently in the object model, and the layout pass is
      what removes it.
- [ ] **WPF canvas renderer** — frames, borders, `UICorner`, background and border
      transparency, clipping, draw order. Snapshot the instance graph on the VM thread
      rather than binding WPF to it.
- [ ] **Text** — `TextLabel`, `TextButton`, `TextBox`, with `TextXAlignment`,
      `TextWrapped`, `TextScaled`, `RichText`. Roblox's own fonts are not present, so
      metrics will be an approximation against a substitute face and should say so.
- [ ] **`TextService:GetTextSize`** and `TextBounds`, measured by the same code that
      draws, so the two cannot disagree.
- [ ] **`UI*` layout and constraint objects** — `UIListLayout`, `UIGridLayout`,
      `UIPadding`, `UIAspectRatioConstraint`, `UISizeConstraint`, `UITextSizeConstraint`,
      and `AutomaticSize`.
- [ ] **Hit-testing** — hover and click in the viewport feeding the *existing* pooled
      `InputObject` path, so `MouseButton1Click`, `MouseEnter` and `InputBegan` fire for
      real rather than through a second input system.
- [ ] **`ScreenGui` properties** that change layout — `IgnoreGuiInset`, `DisplayOrder`,
      `ScreenInsets`, `SafeAreaCompatibility`.

### Asset and image resolution

Endpoint behaviour below was measured against live Roblox, not assumed; see HANDOFF.md for
the raw results. The summary: `rbxasset://` can be served exactly from a local install,
`rbxassetid://` only approximately without credentials.

- [ ] **`rbxasset://` from a local Roblox install** — `Versions\<version>\content\` ships
      the full texture tree, including the stock UI art GUIs lean on. A path join, no
      network, no credential, and the actual bitmap rather than a re-render. An optional
      Settings field for the install path.
- [ ] **`rbxassetid://` via the thumbnail batch API** — `POST thumbnails.roblox.com/v1/batch`
      works unauthenticated and resolves many ids at once. Caveats to carry: the returned
      CDN URLs are time-limited so the *bytes* get cached, the size requested is not always
      the size returned, and the render is letterboxed inside its canvas.
- [ ] **Disk cache** under `%LOCALAPPDATA%\ExecutorEmulator\assets\`, keyed by id and size.
- [ ] **Asset fetches routed through the HTTP Inspector**, so resolving an image is as
      visible as any other request the emulator makes on a script's behalf.
- [ ] **Labelled placeholders** for assets that are private, blocked, moderated or
      unresolvable — naming the reason, never silently drawing nothing.
- [ ] **Optional Open Cloud API key** for original, unprocessed bitmaps. Blank and off by
      default. A scoped API key is not a session cookie and cannot log in as the user, but
      it is still the user's credential and stays opt-in.

### Services and the object model

- [x] **`MarketplaceService`** and **`TeleportService`** — done. `GetProductInfo`,
      `GetProductInfoAsync` and the teleport-setting store are real; everything else refuses
      with its own reason. See [Monetization services](#monetization-services).
- [x] **The remaining absent datatype constructors** — done. All sixteen that were missing
      are installed; `User` is a named refusal and the rest are real.
- [ ] **`Instance.new` should refuse a class Roblox does not define**, one it tags
      `NotCreatable`, an abstract class, and a service. All four currently succeed. The
      database already carries what is needed; this is held back deliberately because it
      turns silent success into a hard error.
- [x] **The older value types** — done. An audit against Roblox's reference found 92 missing
      members and a number of wrong answers; those are fixed, `BrickColor` property defaults
      included.
- [ ] **Value types are more lenient than Roblox documents.** Reading a member that does not
      exist gives nil on `Vector3`, `Vector2`, `CFrame`, `Color3` and `UDim2`, fields
      documented as read-only can be written, and `EnumItem.EnumType` is the enum's name
      rather than the enum.
- [ ] **`Part.BrickColor` and `Part.Color` are not linked** when a script sets one of them.

### Smaller known gaps

- [ ] **`LuauVm._loadedChunks` grows without bound** — every loadstring chunk name is
      retained because `isexecutorclosure` answers from that set. Bounded in practice by
      the script timeout. Capping it would make `isexecutorclosure` answer wrongly, which
      is worse, so it needs a better idea rather than a cap.
- [ ] **`restorefunction` cannot restore a C closure** allocated with more than one upvalue
      slot. It refuses with a reason; host functions have exactly one, so the common case
      works.
- [ ] **Drawing library** — depends on the viewport above. Even with a renderer the
      objection that there is nothing to draw over still stands, so this stays a question
      rather than a commitment. The group now *refuses by name* rather than being absent,
      which is a different thing from being implemented: see
      [Not implemented](#not-implemented).

### Decisions still open

These are behaviour questions, not missing code. Each is cheap once decided and wrong if
guessed.

- [ ] Should `CollectionService.GetInstanceAddedSignal` also fire when an already-tagged
      instance is parented into the DataModel? It currently fires on the tag changing, and
      says so.
- [ ] Should a tween accept boolean and `EnumItem` goals? Roblox lists them as tweenable
      and snaps rather than interpolating; this currently raises at `Create`.
- [ ] Should `getscriptfromthread` return `nil` for every thread — which is what sUNC
      specifies for executor threads, and every thread here is one — rather than refusing?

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
- `loadfile` reads only from the workspace and is behind the `loadstring` gate; `dofile`
  is not exposed at all.
- Outbound HTTP is **off by default**, and when on, each host is approved once per
  session. Approvals are never persisted.
- **`setclipboard` does not touch the system clipboard.** The text is shown in the sidebar
  and stays there until you press Copy.
- Filesystem access is confined to the workspace folder. Paths are checked after full
  resolution, so `..`, absolute paths, UNC paths and reserved device names are all
  rejected; directory links are not followed.
- Request timeouts and response size caps, both configurable.
- **Follow redirects** is off by default. When on, every hop passes the same block list and
  approval as a first request, and credentials are not forwarded to another host.
- Scripts can always be stopped, including mid-loop, inside a wait, and when they catch the
  error that stopping raises.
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
├─ tests/Emulator.Tests/  932 tests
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

932 tests covering the VM (compilation, Luau-specific syntax, error line numbers, timeout
and stop), the Roblox object model, value-type maths, the sandbox (including escape
attempts), the executor APIs, the `debug` library, reflection, the file-backed store, and
HTTP interception against a real loopback `HttpListener` — real sockets, real status lines,
real headers.

They assert behaviour rather than existence, which is the only kind of test worth having
here. A hook must change a reference captured *before* the hook. `newcclosure` must yield
across a real `coroutine.yield` — `task.wait` sleeps the thread rather than yielding, so a
test built on it would pass without proving anything. `lz4decompress(lz4compress(x))` must
equal `x` at every length where the format changes shape, and the documented 43-byte
example must compress to exactly 34 bytes. `base64` must round-trip all 256 byte values.
Reassigning a property fifty times must leave the Luau registry the size it was, counted
through `getreg` — that one reads 50 rather than 0 the moment the reference release is
removed, which is what makes it worth having.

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
