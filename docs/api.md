# Emulated API reference

What the emulator provides, and how closely each part follows Roblox and
[sUNC](https://docs.sunc.io/). See also [fidelity and known limits](fidelity.md) and
[the security model](security.md).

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

## HTTP

| API | Status |
|---|---|
| `game:HttpGet(url)` / `HttpGetAsync` | Full |
| `game:HttpPost(url, body, contentType)` | Full |
| `request{...}`, `http_request{...}`, `syn.request{...}`, `http.request{...}` | Full — GET/POST/etc., custom headers, cookies, response headers |
| `HttpService:GetAsync` / `PostAsync` | Works, though these are server-only in Roblox |
| `HttpService:JSONEncode` / `JSONDecode` | Full |
| `HttpService:GenerateGUID` / `UrlEncode` | Full |

Option tables accept both `Url` and `url` spellings, as published scripts use both.

## Filesystem

`readfile` `writefile` `appendfile` `isfile` `isfolder` `makefolder` `listfiles`
`delfile` `delfolder` `loadfile`

All confined to the workspace folder. `listfiles` returns workspace-relative paths that
feed straight back into `readfile`. Binary content round-trips unchanged.

`loadfile` is behind the same switch as `loadstring`, and for the same reason: a script
can write what it just downloaded and load the file instead of the string, so gating one
and not the other gates nothing. A missing file or a syntax error comes back as
`nil, message`; only the refusal raises.

## Environment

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

## Closures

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
| `loadstring` | Full, but **off by default** — see [Security model](security.md) |

## `require`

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
[Not implemented](fidelity.md#not-implemented).

`getloadedmodules` answers from this: the modules that have finished loading, in the order
they were required, excluding any that errored or were never required.

Roblox's own documentation gives `require`'s signature and nothing else — no error text,
nothing about caching, cycles, or a module that failed. The behaviour above is therefore
decided rather than quoted, and the reasoning sits on the code that makes each decision.

## The `debug` library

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

## Reflection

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
[`ReflectionDatabase.md`](../src/Emulator.Core/Roblox/ReflectionDatabase.md) for provenance,
licence and how to refresh it.

`setthreadidentity` is the exception and says so out loud: it records a per-thread
identity and reports it back, but nothing is gated on it, and every run that calls it logs
an emulation note explaining why. rbx-dom folds Roblox's security levels into one
scriptability field, so the database cannot tell "not bound to Luau" from "needs a higher
identity". Enforcing would need Roblox's own API dump as well.

## Instances and signals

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

## Encoding

| API | Status |
|---|---|
| `base64encode`, `base64decode` | Full — binary-safe, including NULs |
| `lz4compress`, `lz4decompress` | Full — the real LZ4 block format |

`lz4compress` emits a genuine LZ4 block with real matches in it, not a literal run with a
wrapper. It is written out in `Lz4.cs` because .NET ships no LZ4 and because the output
may be handed to something that expects the real format. `lz4decompress` takes no size
argument, as the standard here specifies — the block is self-describing.

## Roblox object model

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
because Roblox defines the type and a real executor never compiled its constructor.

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

## Monetization services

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

## Task scheduling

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

## Tweens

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

## Frames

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

## Input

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
