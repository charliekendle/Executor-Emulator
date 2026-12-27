# Fidelity and known limits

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

## Obfuscated scripts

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

## Undefined globals are reported by name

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

## Documented constraints

These are properties of Luau or of the emulator's scope, not shortcuts:

| Behaviour | Why |
|---|---|
| A hook's replacement cannot have more upvalues than the target | A Luau closure's upvalue array is sized when it is allocated. This is the same constraint sUNC documents; wrap the replacement to reduce its captures. The error names both counts. |
| `getgc` is reachability-based | Luau exposes no API to walk the collector. It finds objects reachable from the registry, globals and executor environment, not unreferenced ones. |
| `Instance:WaitForChild` returns immediately | Nothing adds children asynchronously, so waiting cannot help. Without a timeout argument it raises "Infinite yield possible" rather than appearing to hang. |
| `RBXScriptSignal:Wait()` errors when nothing could fire the signal | It would yield forever. With scheduled work, a running tween, a queued event or a frame handler pending it waits, and returns the event's arguments. |
| Tables sent through a `BindableEvent` or `BindableFunction` are shared | Roblox passes a copy. The run says so when it happens. |
| Physics events never fire | There is no physics step. Connections are accepted so initialisation code reaches the logic worth inspecting. Input events *do* fire — see [Input](api.md#input) — and so do RunService's frame signals, but only where the emulator lets time pass; see [Frames](api.md#frames). |
| `Random` is not Roblox's generator | A seed always gives the same sequence here, but not the sequence Roblox gives for it. |

## Not implemented

Measured against [sUNC](https://docs.sunc.io/), which is the closest thing to a standard
for these APIs. **Every entry in its index is answered** — most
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
  itself is [fully supported](api.md#require).
- **Thread identity is recorded, not enforced** — see [Reflection](api.md#reflection). The rest
  of the reflection group is implemented against Roblox's real database.
- **Most services are objects without members.** Every service Roblox defines resolves,
  with the right class, ancestry and parent, but only some have
  members wired on. The rest raise an error saying they are not
  implemented. [Roblox object model](api.md#roblox-object-model)
  lists the ones that work.
- **Most of `MarketplaceService` and `TeleportService` refuse, each for its own reason.**
  A purchase prompt has no UI, no session and no Robux to charge; an ownership query needs
  the user's own credentials, which Roblox's inventory API requires (it answers HTTP 403 to
  an anonymous request); a teleport has no server to go to; `ReserveServer` and the
  subscription and developer-product lookups are served only to the experience that owns
  them. `BindReceiptHandler` refuses rather than hand back a connection for a callback that
  cannot fire. The eight `Prompt*Finished` events and the two teleport events connect and
  never fire, like the other accepted-but-never-raised signals. See
  [Monetization services](api.md#monetization-services).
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
