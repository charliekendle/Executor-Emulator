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
- **Three clients, three User-Agents.** `game:HttpGet` and the rest of the engine's HTTP
  send `Roblox/WinInet`, because in a real executor that request comes from the engine and
  delivery services gate on it. `request{...}` sends `<executor name>/<version>` from
  Settings, plus the `<name>-Fingerprint` and `<name>-User-Identifier` headers sUNC says an
  executor attaches; a header the script sets itself wins. The emulator's own requests keep
  `ExecutorEmulator/1.0`. See [fidelity](fidelity.md) for why.
- **Bodies are stored as bytes**, so binary responses are preserved and saving a response
  writes exactly what arrived.
- **Oversized responses are truncated and flagged**, never silently shortened.
- **The emulator's own requests to Roblox are not shown.** Place lookups, icons and image
  assets go through the same interceptor, under the same HTTP switch and block list, but the
  inspector is for what a script did. A script's request to a Roblox host is always shown.

## The Environment Log

The HTTP Inspector records what a script sent over the network. The Environment Log
records what it asked of the emulator itself - every call into an emulated API, what that
call answered or raised, and the globals it read and wrote - and **writes it back out as
Luau**.

It is **off by default** and turned on with **Record** in the tab's toolbar, because it is
not free - see the cost note below. A switch flipped while a script is running takes
effect at the next run, since attaching the tracer has to happen on the VM thread.

### Two views and a file

The tab's view box picks how a run is shown. **Lines**, the default, is one action a line,
in the style of LeakD Env Logger (written here from scratch; see `docs/leakd-plan.md`):

```text
[0.000] START Script 1,520 bytes, 51 lines
[0.000] CALL Instance.new("Folder") -> Folder
[0.000] SET Report.Parent = game.ReplicatedStorage
[0.002] GET game.ReplicatedStorage.Report.Parent -> game.ReplicatedStorage
[0.002] CONNECT game.Players.PlayerAdded:Connect(fn) -> RBXScriptConnection
[0.004] HOOK hookfunction(fn, fn) -> fn
[0.005] PRINT hello 1
[0.007] HTTP GET "https://x.test/a.lua" via game:HttpGet -> 200 OK, 30 bytes
[0.007] ERROR 'NotAService' is not a service: Roblox defines no class by that name in game:GetService
[0.008] END completed
```

The kinds are `GET`, `SET`, `CALL`, `HOOK`, `CONNECT`, `DISCONNECT`, `HTTP`, `LOAD`,
`PRINT`, `WARN`, `ERROR`, `NOTE`, `ENTER`, `RESUME` and `LEAVE` for threads, and `START`
and `END` around each run. `END` says `completed`, `error: …`, `compile error: …`,
`timed out` or `stopped`, and comes after the pump, so a handler the run left connected
is inside it. Each run's times count from its own `START`.

Every handler, render step, bound action, `task.spawn`, `task.defer` and `task.delay` the
emulator runs gets a number the first time it starts, and its lines carry it:

```text
[0.002] ENTER #1 task.spawn(7)
[0.002] #1 PRINT spawned 7
[0.002] LEAVE #1
[0.035] ENTER #2 task.delay()
[0.035] LEAVE #2 error: boom
[0.036] ENTER #3 Folder.ChildAdded(Folder.Value)
[0.036] #3 PRINT added Value
[0.036] LEAVE #3
```

An `HTTP` line ends with what the HTTP Inspector recorded for the request: `-> 200 OK, 30
bytes`, `-> 403 Forbidden, 22 bytes`, `(redirected to "…")` when a redirect was followed,
`-> blocked: …` when the request was refused, `-> failed: …` when it did not complete. A
request no call was waiting for, such as a `PreloadAsync` fetch, is a line of its own. The
emulator's own requests are left out, as they are of the Inspector.

A thread that yields ends with `LEAVE #N yielded` and comes back as `RESUME #N`. The
script's own chunk is thread 0 and carries no mark. A coroutine the script resumes itself
counts as the thread that resumed it, since Luau runs it without the emulator seeing. A call and what it returned are one line. A call made
from inside another host function is indented under it, and a call still waiting
(`task.wait`) is shown without results. An instance is written as the path a script would
use (`workspace["My Part"]`), and a signal as `game.Players.PlayerAdded`. Time is seconds
since the first event held. **Luau** is the run written back as a script, described below.

**Save JSONL** writes the same lines as JSON Lines: one object a line with `time`, `kind`,
`depth`, `scope`, `subject`, `api` (`executor` or `engine`), `receiver`, `member`, `args`, `value`,
`results`, `error`, `where`, `http` (the Inspector's `id`, `source`, `method`, `url`,
`finalUrl`, `state`, and `status`, `statusText` and `bytes` when it completed), `run` on
`START` and `END` (`chunk`, `bytes`, `lines`, and `outcome` on `END`) and the text `line`. Values keep the structure the text
shortens: `{"type":"Instance","class":"Folder","path":"game.ReplicatedStorage.Report"}`, a
table's `entries` as key and value pairs. A NaN or an infinity is the string `"nan"`,
`"inf"` or `"-inf"`, since JSON has no literal for one. It exists so two runs can be
compared with a diff.

### Decoded strings

At the end of each run, before its `END`, the log lists the strings the run built that its
source does not hold, which is where an obfuscated script's decoded text shows up:

```text
[0.004] STRING "https://example.test/key"
[0.004] STRING "Widget10"
[0.004] STRING "Widget12" -- 22 left out as pieces of longer ones, 15 like these with other numbers
[0.004] END completed
```

They come from a walk of Luau's heap (`lh_visitstrings`), once just before the main chunk
starts, after it has compiled, and once at the end. A string is listed when it is alive at
the end, was not alive at the start, is 3 to 4,096 characters, and is text: valid UTF-8 with
no control characters but whitespace. A string another one starts with is dropped as a piece
of it (a decoder building a string a character at a time leaves every prefix), strings that
differ only in their digits are kept three to a shape, and at most 200 are listed, addresses
first and then longest first. The last line says what was left out.

A string the run's own lines already show as a name or a message is left out too, compared
without case: an error message the emulator built (it is in an `ERROR` line), a class name it
handed back (`RBXScriptConnection`), a method alias it interned on first use (`disconnect`),
any string a call returned (`identifyexecutor`'s name) and any response body up to 16 KB (whole
in the HTTP Inspector, and matched from the Inspector's record because the log keeps a long
result cut short), and the text of a number or a boolean a call was given (`print(true)` makes
`"true"`). The script's own string values are not compared, so a decoded address it then stores
in a global still appears.

What it cannot see: a string the garbage collector freed before the run ended, a string the
script's source already held, even if the script decoded it again, and a decoded string the
script handed to a call that returned it back unchanged. **Decoded strings** in the tab's toolbar turns it off; it costs two
heap walks per run.

### Folded repeats

**Fold repeats** in the toolbar (on by default) folds what a loop says in the Lines view:

```text
[0.000] CALL identifyexecutor() -> "…", "…"  ×50
[0.001] CALL Instance.new("IntValue") -> Value
[0.001] SET Value.Value = 1
[0.001] REPEAT ×4: the 2 lines above with other numbers
```

A line said again and again gets a count, and a block of up to eight lines said again and
again is shown once with a `REPEAT` line after it. Copies match when they are the same once
every run of digits counts as one, and the fold then says `with other numbers`, showing the
first copy. That kind of fold needs three copies; two lines that differ in a number, such as
`SET x = 1` and `SET x = 2`, stay two lines. A fold never crosses a `START`. JSON Lines never
folds.
`END` says how the run ended, not why it went quiet; the plan's outcome summary (kicked,
an endless loop, waiting on a key box) is a later idea. A `CONNECT`
line does not yet say which number its handler will run as.

### Why a script rather than a list of calls

A list answers "what did it do" one line at a time. A loader that wraps half the executor
API in its own globals, builds a signed request and then waits is not readable that way:
the shape of what it installed is the thing worth seeing, and the shape is a script. So
the pane shows one, highlighted the same way the editor is, and **Copy** takes it.

```lua
getgenv().makefolder = function(arg1, arg2)
    makefolder("second")
end
getgenv().toclipboard = function(arg3, arg4) end
getgenv().Answer = 42
-- HTTPREQ {"Headers":{"X-Hwid":"AF21C3E5B6D7…"},"Method":"GET","Url":"https://…/key"}
request({
    Url = "https://…/key",
    Method = "GET",
    Headers = {
        ["X-Hwid"] = "AF21C3E5B6D7…"
    }
})
local IntValue = Instance.new("IntValue")
IntValue.Value = -148.3
IntValue:Destroy()
local TweenService = game:GetService("TweenService")
local Part = Instance.new("Part")
Part.Name = "Hatch"
Part.Parent = game.Workspace
```

An instance gets a local named after its class the first time it is seen, and every later
reference uses it. A request carries a one-line JSON of what was sent, keys sorted, above
the call - a signed request's headers are the part worth diffing between runs, and reading
them out of a multi-line constructor is not that.

### What it is not

**A reconstruction of the environment boundary, not a decompilation.** It holds everything
the script asked of the emulator and nothing it did on its own: a loop that computes a
signature appears only as the signature that came out of it, and control flow of any kind
is absent. Running the output again would repeat the calls, not re-derive them.

**It is not a source file and cannot become one.** The view holds only what crossed the
boundary, so there is no control flow in it: a loop that calls `iscclosure` forty-five times
is forty-five lines, not a `for`. Run an obfuscated payload through it - one that carries its
own VM, where the file itself has no readable source - and the output is the payload's
behaviour rather than anything resembling the file. That is the view working, not failing.

Four specific limits:


- **A body is what the function actually did, with the arguments it was actually given.**
  `makefolder("second")` above is a real call the wrapper made, not `makefolder(arg1)`:
  the log records values, and mapping one back to the parameter it arrived in is not done.
  A wrapper that was installed but never called has an empty body, because nothing is
  known about a body that never ran.
- **Parameter names are numbers.** Luau keeps real parameter names only in debug
  information this emulator does not retain, so they are `arg1`, `arg2`, numbered across
  the whole script rather than per function.
- **Only the first write of a global.** `__newindex` runs when the key is absent, which is
  Lua's rule, so a second assignment to the same name never reaches the hook.
- **A value that no expression can reproduce says so in a comment.** An instance nobody
  saw created is referred to by its path where it has one and otherwise as
  `nil --[[ … ]]`, rather than by something that parses and is wrong.

Two options sit beside **Record**:

- **Returns** - record what each call answered. On by default, and the script view needs
  it: a `local` is only named when the call's result was seen.
- **Defined global reads** - also record reads of globals the emulator *does* define. Off
  by default: a loop touching `table` or `pairs` produces one per iteration.

**Values are captured, never converted.** A table comes out as a constructor because it is
read with `lua_rawiter`, which runs no metamethod; nothing here calls `tostring`, because
running a script's metamethod from inside the host frame the log is watching would unwind
a Luau error through managed code. A table whose `__tostring` raises is still written out
with its contents.

A call is written under the name of the table it lives in - `Instance.new("Part")`, not
`new("Part")` - while the name the function is *pushed* under stays bare, as a real
client's is. The log's name and the Luau debug name are deliberately different things.

### Three known defects in the script view

Measured against a real Luraph v15.2 payload, not guessed, and not yet fixed. All three are
presentation: the events behind them are right, and the capture is not at fault.

- **The prelude's own plumbing is written as if the script called it.** `typeOf(...)` and
  `entropy()` are functions on the `host` table [`Prelude.luau`](../src/Emulator.Core/Roblox/Prelude.luau)
  is handed, and `__tostring(...)` is a value type's metamethod. A script that called
  `typeof(x)` sees the emulator's internal call rather than its own.
- **An `EnumItem` is dumped as a table** rather than written as `Enum.NormalId.Top`, and
  because every item holds a reference back to its `EnumType`, one item can run to pages.
- **Runs of identical statements are not collapsed.** A fingerprint that probes closure
  types in a loop produces one line per call.

Together they were about a third of that payload's output by volume. See the roadmap.



**The cost.** With recording off, the dispatcher spends one check per call and nothing is
allocated; the switch detaches the tracer rather than filtering afterwards. With it on,
every call allocates an event with its arguments captured, and a script looping over
instance properties can produce tens of thousands a second. The queue is bounded at
100,000 events and drops its oldest, saying so in the log when it does. The pane holds the
last 50,000 and rewrites the script from all of them each time it drains - a script cannot
be appended to the way a list of lines can, because a call belongs inside the function that
made it and the write that installs that function can arrive after the calls it contains.

### The snapshot

The **Snapshot** tab beside the script dumps what there is to ask for, as text:

every global in the shared `getgenv()` table and in the emulator's own, each with its type
and - for a function - whether it is the executor's own, a stand-in for the engine, or
Luau. It ends with the emulated client's own state: the place, how many instances the VM
knows, the DataModel's children, and everything approximated so far.

The log says what a script reached for; the snapshot says what was there. A script that
died on a missing global is read with both.

## Script key

A script that asks for a key reads it from wherever its instructions told the user to put it:
Luarmor's `script_key = "..."` above the loader, others `getgenv().Key = "..."` or `_G.key`.
The **Script key** box beside the editor, above the emulated clipboard, keeps the key: type it,
then **Save** or Enter. **Settings → Script key** holds the names it is set under.

Before every run the key is set under each name in **Set it as**, in every table a loader reads
one from: the executor's shared globals (which a bare `script_key` and `getgenv().script_key`
both read), Luau's `_G` and Roblox's `shared`. The names start as `script_key`, `scriptkey`,
`ScriptKey`, `scriptKey`, `SCRIPT_KEY`, `key`, `Key`, `KEY`, `_key`, `UserKey`, `userKey`,
`LicenseKey` and `license_key`; add whatever name a script's instructions give. A script that
sets the name itself keeps its own value, because its line runs after. Removing the key, or a
name, takes it out of those tables again at the next run. The console says which names were set.

The key is kept encrypted for your Windows account (`script-key.bin`, beside the Open Cloud
key), never on the settings object the executor APIs can reach, and the environment log writes
it, and its URL-encoded form, as `<script_key>` in the Lines view, the Luau view's source and
Save JSONL. The script itself sees it, by design, so anything it does with it is real: the HTTP
Inspector and the console show a request or a `print` carrying it as sent.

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

They are left out of the HTTP Inspector too.

The executor name in Settings works the same way. `identifyexecutor()` returns
`ExecutorEmulator` until another name is picked from the dropdown, which loads its names from
ScriptBlox's public executor list the first time it is opened. That request is also the
emulator's own: not prompted for, on `scriptblox.com` exactly. It is left out of the HTTP
Inspector, and it is the one request whose failure is not written to the console either; a
script fetching the same address is shown as usual. A failure is reported under the dropdown. With HTTP off the dropdown offers only the emulator's name and the current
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
| `request{...}`, `http_request{...}`, `syn.request{...}`, `http.request{...}` | Full — GET/POST/etc., custom headers, cookies, response headers, and the identity headers an executor adds |
| `HttpService:GetAsync` / `PostAsync` | Works, though these are server-only in Roblox |
| `HttpService:JSONEncode` / `JSONDecode` | Full — matched byte for byte against a real client, non-finite numbers included; buffers encode as `base64`, or as zstd `zbase64` when that is shorter (level 1, byte-identical to Studio), and decode from either. See [fidelity](fidelity.md#the-json-encoder-is-a-fingerprint) |
| `HttpService:GenerateGUID` / `UrlEncode` | Full |

Option tables accept both `Url` and `url` spellings, as published scripts use both.

## Filesystem

`readfile` `writefile` `appendfile` `isfile` `isfolder` `makefolder` `listfiles`
`delfile` `delfolder` `loadfile` `getcustomasset`

All confined to the workspace folder. `listfiles` returns workspace-relative paths that
feed straight back into `readfile`. Binary content round-trips unchanged.

`loadfile` is behind the same switch as `loadstring`, and for the same reason: a script
can write what it just downloaded and load the file instead of the string, so gating one
and not the other gates nothing. A missing file or a syntax error comes back as
`nil, message`; only the refusal raises.

`getcustomasset(path)` takes a copy of the file's bytes now and returns
`rbxasset://customassets/<n>/<name>`, numbered so that a file written again is a new picture. An
`ImageLabel` given it draws the file in the Viewport, by the same size and format checks as any
other image. Nothing is written to the installed Roblox, and the copies are kept in memory only.
A `Sound` given one [plays it](#sound). Meshes are not drawn, so for those the id is inert.

## Environment

| API | Status |
|---|---|
| `getgenv` | Full — shared across runs, and the same table bare globals write to |
| `getrenv`, `getreg` | Full |
| `getfenv`, `setfenv` | Luau's own implementations (not overridden) |
| `getrawmetatable`, `setrawmetatable` | Full |
| `setreadonly`, `isreadonly`, `make_writeable`, `make_readonly` | Full |
| `identifyexecutor`, `getexecutorname` | Full — the name is chosen in Settings, and the version follows it |
| `gethwid` | Returns the id set in Settings: random, kept between launches, and never derived from the real machine. Reading it is reported in the console |
| `getgc` | Approximate — see below |
| `filtergc` | Full over the same candidates `getgc` reaches — every documented filter, both overloads |
| `setclipboard`, `toclipboard` | Full, but deliberately **not** the system clipboard — see below |
| `queue_on_teleport`, `getqueuedscripts` | Full |

`setclipboard` succeeds, but the text goes to the **Emulated clipboard** pane in the sidebar
rather than to the system clipboard, and a button there puts it on the real one if you want
it. Replacing what someone was about to paste is one of the few things a script can do here
that reaches outside the emulator, and it is worth seeing rather than suffering. The call is
reported in the console with its length either way.

## Engine globals

The globals a Roblox client has and Luau does not. None of these is an executor addition,
so `isexecutorclosure` reports false for all of them.

| API | Status |
|---|---|
| `tick`, `time` | Full — the Unix clock and the VM clock |
| `elapsedTime`, `ElapsedTime` | Full — seconds since the emulator's process started, which is the application rather than the game, as Roblox documents it |
| `version`, `Version` | The installed Roblox client's four-part version, read from `RobloxPlayerBeta.exe` under `%LOCALAPPDATA%\Roblox\Versions`. With no Roblox installed it **refuses**, naming the folder — there is no running client to ask and a plausible build number would be a lie a script computes with |
| `collectgarbage` | Full — `"count"` and nothing else, which is Roblox's own restriction, with Roblox's own wording for the refusal |
| `gcinfo` | Full — the heap in KB, rounded, which is a different figure from `collectgarbage("count")` as it is in Roblox |
| `utf8.nfcnormalize`, `utf8.nfdnormalize` | Full — Unicode's own normalization, checked against Roblox's byte-for-byte vectors |
| `printidentity` | Full — see [Thread identity](#thread-identity) |
| `shared` | Full — a plain table, Roblox's one table every script in a client sees |
| `utf8.graphemes` | Full — an iterator over extended grapheme clusters, yielding each cluster's first and last byte position. `i` and `j` default to 1 and -1, which the page does not say and Luau's other `utf8` functions do |

**Each name of a pair is its own function.** Roblox registers every alias separately, so
`elapsedTime ~= ElapsedTime`, `version ~= Version`, `BrickColor.Random ~= BrickColor.random`
and so on down the value types. That is not cosmetic: anti-tamper code compares those pairs
and treats equality as proof of a faked environment. See
[Fidelity](fidelity.md#what-anti-tamper-code-measures).

## Closures

| API | Status |
|---|---|
| `hookfunction` / `replaceclosure` | Full — replaces the body in place, returns a working original; the replacement can be a `newcclosure` |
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
Everything that reads a prototype raises on a C closure, as sUNC specifies; `getinfo` is
the exception, because it reads the call info, which a C closure has.

| API | Status |
|---|---|
| `debug.getconstant` / `getconstants` | Full — nil, or a hole, where a slot holds a table template or a nested prototype |
| `debug.setconstant` | Full, with one restriction: the replacement must have the constant's own type |
| `debug.getproto` / `getprotos` | Full — a retrieved prototype has nil upvalues until it is activated |
| `debug.getproto(f, i, true)` | Full — a real heap walk for the closures alive over that prototype |
| `debug.getstack` / `setstack` | Full — a frame's registers; level 0 is the C function itself, so it errors |
| `debug.getupvalue` / `getupvalues` / `setupvalue` | Full — an invalid index errors rather than returning nil |
| `debug.getinfo` | Full — UNC's nine keys; `is_vararg` is 1 or 0, and a C closure answers `what == "C"` |
| `debug.getregistry` | Full — the same table the global `getreg` answers |
| `debug.setmetatable` / `getmetatable` | Full for a table or a userdata, `__metatable` ignored; any other value is refused |
| `debug.isvalidlevel` / `validlevel` | Full — a predicate, so an absent level is false rather than an error |
| `debug.loadmodule` | Full — the closure `require` would run, uncalled; behind the loadstring gate |
| `debug.dumpheap` / `dumpcodesize` / `dumprefs` | **Not implemented** — each refuses with its own reason |

`setconstant` refusing a type change is not a shortcut: the instruction reading a constant
slot assumes the type it found there, so a string constant reached by NAMECALL that became
a number would be read as a `TString` regardless. The error keeps that a script-level
refusal instead of memory corruption.

`getinfo`'s keys are UNC's, which is the only standard that defines them: sUNC does not
document the function, and Roblox's own `debug.info` returns a tuple rather than a table.
`nups` for one of this emulator's own functions is one higher than a script expects, because
every host function is the same native trampoline and carries the managed function's id as
its first Luau upvalue.

`setmetatable` takes a table or a userdata and nothing else, which is narrower than Lua
5.1's version of the same name. `lua_setmetatable` on any other value writes the metatable
of that whole *type* in the VM, so `debug.setmetatable(5, mt)` would change every number.
`getmetatable` is documented by nobody, but it is not guesswork either: Luraph's module
expects it among the 27 keys a real executor's `debug` table yields, and that list was
written against real executors. See [Fidelity](fidelity.md).


The three dump functions are present and refuse rather than being absent, and each names a
different reason: `dumpcodesize` reports native code sizes and nothing here generates native
code, `dumpheap` writes a heap file Roblox allows only from Studio's command bar, and
`dumprefs` is an undocumented internal that the shipped client has switched off.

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
| `setthreadidentity` | Full — identities 1 to 13, and the identity decides what the thread can reach; see [below](#thread-identity) |

The answers come from Roblox's own reflection database, vendored from
[rbx-dom](https://github.com/rojo-rbx/rbx-dom) at a pinned commit and embedded compressed
(126 KB): 983 classes, 4,368 property descriptors, 9,145 defaults and 682 enums. So
`gethiddenproperty(Instance.new("Fire"), "size_xml")` answers `5, true` because the
database says `size_xml` is a `NotScriptable` alias of `Size` and that `Size` defaults
to 5 — not because a number was typed into a table. See
[`ReflectionDatabase.md`](../src/Emulator.Core/Roblox/ReflectionDatabase.md) for provenance,
licence and how to refresh it.

### Thread identity

A script's threads start at identity 8, which may do everything, so a script that never calls
`setthreadidentity` sees no difference. Below that, what a thread lacks is refused with Roblox's
own error, `The current thread cannot read 'DataCost' (lacking capability LocalUser)`:

| Identity | Has |
|---|---|
| 2, 12 | Nothing: an ordinary game script |
| 5 | Plugin, PluginOrOpenCloud |
| 1, 4, 10 | Those and LocalUser |
| 3, 6 | Those and RobloxScript |
| 7, 8 | Everything |
| 9, 13 | WritePlayer, RobloxScript |
| 11 | PluginOrOpenCloud |

- **What is checked:** reading and writing a property, calling a method, connecting to an event,
  assigning a callback, `GetPropertyChangedSignal`, `Instance.new` for 14 classes, and a
  `Player`'s `Name` and `UserId`. Each member's level is from Roblox's API dump. Reading a restricted
  *method* or *event* is allowed, as in Roblox; the call or the `Connect` is what fails.
- **CoreGui, and 20 other services, are nil** to a thread that cannot see them, by any route:
  `GetService`, `game.CoreGui`, `FindFirstChild`, an `ObjectValue`, an event's argument.
  `GetChildren` and `GetDescendants` leave them out. That includes `gethui()`, whose container is
  in CoreGui. A reference taken *before* lowering the identity stays a value, and using it raises
  `The current thread cannot access 'Instance' (lacking capability Plugin)`.
- **A new thread starts with its creator's identity**, and an event handler with the one its
  connection was made at. After that each thread's is its own.
- An identity outside 1 to 13 raises. `game:HttpGet` and its relatives are the executor's, so
  they work at any identity.
- `printidentity([prefix])` is Roblox's own: `Current identity is 8`.

What was measured and what was not is in
[Fidelity](fidelity.md#thread-identity-measured).

## Instances and signals

| API | Status |
|---|---|
| `cloneref` | Full — a distinct object for the same instance, so `cloneref(x) ~= x` |
| `compareinstances` | Full |
| `getinstances`, `getnilinstances` | Full |
| `gethui` | Full — a stable container outside the place's own tree |
| `getscripts` | Full — every `LuaSourceContainer` the emulator holds |
| `getloadedmodules` | Full — the modules `require` finished loading, in order; see [`require`](#require) |
| `getrunningscripts`, `getsenv`, `getscripthash`, `getscriptbytecode`, `getscriptclosure` | Refuse, naming the reason: nothing here runs a Roblox script or holds its bytecode |
| `getscriptfromthread` | Full — `nil` for any thread, which is what sUNC specifies for an executor thread and what every thread here is. Raises only for an argument that is not a thread |
| `firesignal` | Full — invokes the handlers immediately |
| `getconnections` | Full — with `Enabled`, `ForeignState`, `LuaConnection`, `Function`, `Thread` and `Fire`, `Defer`, `Disconnect`, `Disable`, `Enable` |
| `fireclickdetector` | Full — `MouseClick`, `RightMouseClick`, `MouseHoverEnter`, `MouseHoverLeave`, each passing the player |
| `fireproximityprompt` | Full — fires `Triggered`; the hold events are not raised, because the call is specified to skip the hold |
| `firetouchinterest` | Full — `Touched` / `TouchEnded` on part2 with part1 as the argument, by boolean or by `0`/`1` |
| `getcallbackvalue` | Full — the value assigned to a callback member such as `OnInvoke`, `OnClientInvoke` or `ProcessReceipt`, the same object and not a wrapper; `nil` when it is unset. Raises for a name that is not a callback of the class |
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
`BindableEvent:Fire` · `BindableFunction:Invoke` · `Player:Kick` (on the local player; it writes
the message to the console, and the script carries on) · `PVInstance:GetPivot` ·
`PVInstance:PivotTo` · [GUI layout](#gui-layout).

A part keeps one CFrame and `Position`, `Orientation` and `Rotation` are views on it, as in
Roblox: writing either side changes the other, and a part that moves raises `Changed` for
CFrame, Position, AssemblyCenterOfMass, Orientation and Rotation. `GetPivot` is
`CFrame * PivotOffset`, `PivotTo` carries every descendant part with it, and a model with no
`PrimaryPart` pivots about its bounding box and remembers the target as its `WorldPivot`.
The one piece not matched is a model whose parts are rotated, where a real client's box is
itself oriented; it says so rather than guessing. See
[fidelity](fidelity.md#three-things-a-real-client-answers-differently-measured).

`Instance.new` refuses two class names, each saying which mistake it is: one the reflection
database does not define at all, and one Roblox tags `NotCreatable` — `Workspace`, `Terrain`
and `BasePart` among them, with a service also told where it is reached instead. The eight
services Roblox leaves creatable, `TestService` among them, are still created. `Terrain` is
reached as `workspace.Terrain`, which Roblox also has.

`CollectionService`'s `GetInstanceAddedSignal` and `GetInstanceRemovedSignal` fire on both
of Roblox's triggers: the tag being added or removed, and an already-tagged instance
entering or leaving the DataModel, descendants included. A move from one parent to another
inside the DataModel fires neither, as in Roblox.

`ContentProvider:PreloadAsync(list, callback?)` loads what it names through the Viewport's image
loader and calls the callback with `(contentId, Enum.AssetFetchStatus)` once per occurrence, as a
real client does. From an instance, it and its descendants contribute exactly the properties
Studio was measured to read: `Image`, `Texture`, mesh and sound ids, Sky's six faces,
clothing templates and so on, but not `HoverImage`, cursor icons or PBR maps. The table and
its measurement are in `RobloxApi.Content.cs`. Only images and
local audio files can load, so an animation, a mesh, a video or a sound with an
asset id that no Sound in the game has fetched reports `Failure`, and says so in the console and in
Emulation Notes. Without the window (the tests, a headless harness) everything fails. The
requests go to Roblox's hosts without a prompt and are left out of the Inspector, as the
Viewport's are (see [security](security.md)). They **never carry the Open Cloud key**, so an
asset id succeeds on Roblox's public thumbnail. `GetAssetFetchStatus`,
`GetAssetFetchStatusChangedSignal` (passing new then old, as the engine does, where the docs
say one argument), `RequestQueueSize`, `BaseUrl` and the deprecated `Preload` work as well.
The asset-encryption functions and the three `RobloxScriptSecurity` request-log functions
refuse, each naming its reason. Bad arguments raise the engine's own cast errors
("Unable to cast double to ContentId").

`MaterialService:SetBaseMaterialOverride` and `GetBaseMaterialOverride` store and return a
MaterialVariant name per `Enum.Material`, which is the whole scriptable surface Roblox gives
that service — its forty `*Name` properties are `NotScriptable` and its own class description
sends a script to these two instead. Nothing renders an override here, but nothing a script
can observe of them depends on one. `GetMaterialVariant` answers nil unless a matching
`MaterialVariant` has been parented under the service, which is what Roblox documents for a
name it cannot resolve.

These signals fire, with working `Connect`, `Once`, `Wait` and `Disconnect`: `Changed` ·
`GetPropertyChangedSignal` · `AttributeChanged` · `GetAttributeChangedSignal` ·
`ChildAdded` · `ChildRemoved` · `DescendantAdded` · `DescendantRemoving` ·
`AncestryChanged` · `Destroying`. Queued events keep their order within one signal, but not
between two different ones.

An instance has **exactly its class's events**, inherited ones included, from Roblox's API
dump of the same build (`RobloxApiDump.json.gz`; see its `.md` for provenance). So
`TextBox.Focused` connects, and `Frame.Touched` raises "Touched is not a valid member of
Frame", as in Roblox. Most of those events never fire here, but the connection is real, so
a script's setup code runs. Each event's security level is recorded and not enforced.

The same dump says which **functions, properties and callbacks** are real, so a member
Roblox defines and the emulator does not build is never reported as a typo. Reading such a
function gives a function, as in Roblox, and calling it raises "`TextBox:CaptureFocus` is not
implemented", naming the security level when Roblox restricts it. Reading such a property
raises "is not implemented" at once, and reading a callback, set or not, raises Roblox's "you can only set
the callback value"; `getcallbackvalue` is the way to read one. Only a name the dump does not list on that class, its ancestors
included, raises "is not a valid member". This holds on a bare service too: a real member of
one says that the service is not emulated, and a misspelt one is the typo.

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
against the database's 363 `Service`-tagged classes — some are built at startup and the rest
are created on demand — so the emulator cannot be missing a service Roblox has, and
`game:GetService("MemoryStoreService")` returns an instance with the right `ClassName`,
ancestry and parent. That is where it stops for most of them. Only **`HttpService`,
`RunService`, `Players`, `TestService`, `Workspace`, `CollectionService`, `Debris`,
`TweenService`, `UserInputService`, `ContextActionService`, `VirtualInputManager`,
`MarketplaceService`, `TeleportService` and `GuiService`** (the screen insets only) have methods
and properties wired up; the rest are containers. For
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

- **The value types are sealed.** Reading a member a type does not have raises
  "`Nope` is not a valid member of `Vector3`" rather than answering nil, and the fields are
  read-only, on `Vector3`, `Vector2`, `CFrame`, `Color3`, `UDim`, `UDim2`, `Region3` and
  `BrickColor`. The read is measured behaviour rather than a documented rule — Roblox's
  datatype pages list the members and say nothing about a miss — while "read only" is on
  every one of their field tables. A write to a stored field reports Luau's own
  "attempt to modify a readonly table", because the value is frozen; a write to an alias, a
  derived property such as `Unit`, or a name the type does not have is named instead.
- **`Vector2 // Vector2` and `Vector2 // number` floor each component.** Roblox's page lists `//`
  for `Vector3` alone; Luraph v15.2 relies on it for `Vector2` too, so a client has it. Inferred from
  that, not measured in Studio. A value type's missing operator raises naming the type (see
  [Error messages](#error-messages)).
- **`EnumItem:IsA(enumName)`** answers whether the item belongs to that enum.
- **`Random` is a client's PCG32**, the generator Luau's `math.random` uses, so a seed gives the
  numbers a client gives (checked against seventeen recorded values, clones included). A range
  wider than 2^32 in `NextInteger` is not covered by that reduction and is drawn from a double.
- **Every value-type function is a C closure.** `debug.info(Vector2.new, "slna")` answers
  `[C] -1 new 0 true`, as in a client, and `isexecutorclosure` says false.
- **`EnumItem.EnumType` is the Enum**, as Roblox documents it, not the enum's name:
  `Enum.KeyCode.E.EnumType == Enum.KeyCode`. `tostring` on an enum gives `Enum.KeyCode`.
- **`Vector3` is Luau's own `vector`**, as in Roblox: single precision, `type` answers "vector",
  and two equal ones are the same table key. Every other value type is a "userdata" to `type`.
- **`PhysicalProperties.new(material)`** uses the creator documentation's table. Air and Water
  are refused by name.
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

### Engine members beyond the instance tree

| Members | What they do here |
|---|---|
| `EncodingService` | All seven: Base64, Zstandard, and MD5, SHA-1, SHA-256, BLAKE2b-256 and BLAKE3 |
| `Raycast` `Spherecast` `Blockcast` `Shapecast` `GetPartBoundsInBox` `GetPartBoundsInRadius` `GetPartsInPart` `FindPartOnRay` and its two list forms | On `workspace` and any `WorldModel`, against the exact shape of a part. [Limits](fidelity.md#not-implemented) |
| `Mass` `GetMass` `CurrentPhysicalProperties` | Volume times the material's density |
| `FloatCurve` `RotationCurve` `EulerRotationCurve` `Vector3Curve` | Keys, the three interpolation modes, `Length` |
| `Path2D` | Control points, [segment count](fidelity.md#path2dgetsegmentcount), length, position, tangent and bounds, by parameter or by arc length, in float32 in a client's operation order ([Path2D in float32](fidelity.md#path2d-in-float32)). Positions are in scale, as shares of the parent's size. Not drawn in the Viewport |
| `Sound` | `Play`, `Pause`, `Resume`, `Stop` and every playback event. See [Sound](#sound) |

A property Roblox marks read-only cannot be assigned, on any class. `SetAttribute` takes the
types the documentation lists and EnumItem, and refuses the rest.

### Sound

`Play`, `Pause`, `Resume`, `Stop` and their lower-case names, `Playing`, `TimePosition`,
`TimeLength`, `IsLoaded`, `PlaybackSpeed` / `Pitch`, `Looped`, `PlaybackRegion`, `LoopRegion`,
`PlayOnRemove`, `SoundGroup` volume, `SoundService:PlayLocalSound`, and the events `Loaded`,
`Played`, `Paused`, `Resumed`, `Stopped`, `Ended` and `DidLoop`. The behaviour is
[measured](fidelity.md#sound-measured).

| `SoundId` | Timed | Heard |
|---|---|---|
| `getcustomasset(...)` or `rbxasset://sounds/...`, MP3, OGG or WAV | Yes | Yes |
| The same, FLAC or OGG Opus | Yes | No. The console says so |
| `rbxassetid://` and `http://www.roblox.com/asset/?id=` | Once downloaded | The same formats. Needs HTTP on and an [Open Cloud key](security.md) in Settings that can fetch the asset |
| Any other address | No | No |

A sound that has not loaded says it is playing and does not move, as in Roblox, and the console says
why. At most 100 assets are downloaded in one run, and each is named in the console.

A sound goes on after the run that started it, as a GUI does. Stop silences it, and **Play the
sounds a script starts** in Settings turns them all off; a script reads the same either way. A run
stays open for a sound's end only if something is connected to `Ended` and the end comes before
the script timeout.

## The Drawing library

`Drawing.new` makes a `Line`, `Text`, `Image`, `Circle`, `Square`, `Quad` or `Triangle` with
[sUNC's](https://docs.sunc.io/Drawing/) properties. Visible ones are drawn in the Viewport over
the GUI, by `ZIndex`, until `Destroy`, `Remove` or `cleardrawcache()`. `Transparency` is 0 for
opaque. `getrenderproperty`, `setrenderproperty` and `isrenderobj` take the object. A value of
the wrong type and a property the type does not have are errors that name both.

## GUI layout

A GUI under `PlayerGui`, `CoreGui` or
`gethui()` is laid out on a 1920x1080 screen with Roblox's 58-pixel top bar, and these answer
from it:

| Property | On |
|---|---|
| `AbsolutePosition` · `AbsoluteSize` · `AbsoluteRotation` | every GUI object and `ScreenGui` |
| `AbsoluteContentSize` | `UIListLayout` · `UIGridLayout` · `UIPageLayout` · `UITableLayout` |
| `AbsoluteCellSize` · `AbsoluteCellCount` | `UIGridLayout` |
| `AbsoluteCanvasSize` · `AbsoluteWindowSize` | `ScrollingFrame` |
| `ViewportSize` | `Camera` |

`GuiService` agrees with them, and with itself: `GetGuiInset()` returns the top bar's height,
`TopbarInset` is the rectangle it occupies, and `GetInsetArea()` answers for all four
`Enum.ScreenInsets` values — the whole screen for `None` and `DeviceSafeInsets`, since a
desktop screen has no notch, and the screen below the top bar for the other two. They are
read-only, a read straight after a write
sees the write, and `Changed` and `GetPropertyChangedSignal` fire for them at the next
[frame](#frames).

What moves things: `Position`, `Size`, `AnchorPoint`, `SizeConstraint`, `Visible`,
`AutomaticSize`, `ScreenInsets` and `IgnoreGuiInset`, a ScrollingFrame's canvas and scroll bar
properties, and the `UIListLayout` (with `Wraps`, `HorizontalFlex`, `VerticalFlex` and
`ItemLineAlignment`), `UIFlexItem`, `UIGridLayout`, `UIPageLayout`, `UITableLayout`, `UIPadding`,
`UIScale`, `UISizeConstraint` and `UIAspectRatioConstraint` objects. The flex, page and table rules
were measured in Studio; [fidelity](fidelity.md#the-gui-round-measured) has the numbers.

`UIPageLayout` has `CurrentPage`, `Next`, `Previous`, `JumpTo` and `JumpToIndex`, and turns with
its `TweenTime`, `EasingStyle`, `EasingDirection`, `Animated` and `Circular`, raising `PageEnter`,
`PageLeave` and `Stopped`. Its methods are one table shared by every layout, so a hook on one is a
hook on all.

What does not, each named in the emulation notes when a script reads a size:

- **`UIListLayout.HorizontalPadding` and `VerticalPadding`** are not used; `Padding` is.
- **A `UIPageLayout` does not turn for the wheel, touch or a gamepad**, only for its methods.
- **`BillboardGui` and `SurfaceGui` contents read as zero**, because their size on screen
  comes from the 3D world. So does a GUI that is unparented or in `StarterGui`, which Roblox
  does not show either.
- Objects nested more than 200 deep are not laid out.

### Text size

`TextBounds`, `TextFits`, `ContentText`, `AutomaticSize` on text objects,
`TextService:GetTextSize` and `TextService:GetTextBoundsAsync` work, and `Changed` fires for the
first two. Text is measured by the code that draws the Viewport, so a label sized to its text fits
it there.

- **The numbers are not Roblox's.** The fonts are the nearest installed ones, so widths differ by a
  little. The console says so when a script asks `TextService`.
- Sizes are whole pixels, rounded up.
- With `TextWrapped` and an automatic width, text wraps only at a `UISizeConstraint`'s `MaxSize`.
- With `TextScaled` and `AutomaticSize`, the text grows to the largest size allowed, as Roblox
  documents.
- `TextBounds` is zero for an object that is not on screen, and for one with no text. An empty
  `TextBox` measures its placeholder.
- Only the first 4,000 characters of a text are measured.
- `GetTextBoundsAsync` never yields, and raises if `Size` was not set, because Roblox does not
  document a default. `TextService`'s other methods refuse, each with its reason.

### Viewport

The Viewport tab draws that GUI, scaled to fit the window, and follows it while a script runs.
Drawn: backgrounds, borders, `UICorner`, `UIStroke` with `BorderOffset`, `UIGradient` on
backgrounds, text and images (colour and transparency), transparency, a `CanvasGroup` faded as one
picture, rotation, clipping, scroll bars, `DisplayOrder`, `ZIndex` under either `ZIndexBehavior`,
`AutoButtonColor` and `HoverImage` / `PressedImage` from `GuiState`, and text with alignment,
wrapping, `TextScaled`, `TextTruncate`, `MaxVisibleGraphemes`, `RichText` (`stroke`, `mark`, `sc`
and `uc` included), placeholders, a caret and a selection.

What differs from Roblox:

- **`ViewportFrame` and `VideoFrame` are a labelled box**: nothing here draws 3D or video. The
  tab says so when a GUI has one.
- **It takes the keyboard only for a `TextBox` that has the focus.** See [The keyboard](#the-keyboard)
  and [The mouse](#the-mouse).
- **Fonts are the nearest installed ones**, because Roblox's are not shipped. Text is up to a
  fifth narrower as a result ([fidelity](fidelity.md#fonts-by-how-much) has the table), and can
  wrap or truncate at a different word.
- Every `UIGradient` is drawn as a linear one, and a `CanvasGroup`'s `GroupColor3` is not.
- A rotated object does not clip what is inside it, which is what Studio does too.
- At most 5,000 objects and 200,000 characters are drawn. The tab says when that is reached.

#### Images

`ImageLabel` and `ImageButton` are drawn with every `ScaleType`, `SliceCenter`, `SliceScale`,
`TileSize`, `ImageRectOffset`, `ImageRectSize`, `ImageColor3`, `ImageTransparency` and
`ResampleMode`. Where the picture comes from depends on the address:

| Address | Source |
|---|---|
| `rbxasset://` | The Roblox installed on this PC, newest version first; `customassets/` is `getcustomasset`'s copy. |
| `rbxassetid://`, `http://www.roblox.com/asset/?id=` | The original, if you saved an Open Cloud key in Settings that can fetch it. Otherwise Roblox's public thumbnail. |
| `rbxthumb://` | Roblox's thumbnail service. |
| Anything else | Not requested. |

An image that cannot be had is a dashed box saying why, and the line under the picture counts them.

- **A thumbnail is not the original.** It is scaled to 420 pixels on its longer side. A
  `SliceCenter` with even margins still lines up, one without is stretched, and a part picked out
  with `ImageRectSize` needs the original, because both are in pixels of an image whose size is
  not known.
- **Images need outbound HTTP on**, apart from `rbxasset://`.
- At most 200 images are loaded in a run, and none over 4,096 pixels on a side or 16 MB. They are
  kept in memory until the emulator closes, not on disk.
- `ImageContent` wins if both it and `Image` were set, and `IsLoaded` does not follow the picture.
- `rbxasset://customassets/...` is `getcustomasset`'s, answered from the copy it took; see
  [Filesystem](#filesystem).

The rules are Roblox's documentation and nothing has been compared with a running client. Where
the pages are silent, these were decided: sizes are not rounded, a wrapped list puts its
padding between lines too, a grid's short last line is centred when the grid is, and automatic
size is not capped at the parent's.

## Monetization services

`MarketplaceService` and `TeleportService` are the two services where almost nothing can
work and the reasons differ from each other, so each member names its own.

Three things are real:

| Member | What it does here |
|---|---|
| `GetProductInfo`, `GetProductInfoAsync` | Fetches from the same public endpoints Roblox's own implementation proxies, so an asset or a pass gets the real answer, decoded key for key. A group's `Creator.Id` is 0, as the engine has returned since July 2026; the endpoint still gives a legacy agent id. Use `Creator.CreatorTargetId`. |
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

`task.wait` returns the elapsed time. On the main chunk and in event handlers it really sleeps;
in a coroutine the script resumed itself, and in a `task.spawn`, `task.defer` or `task.delay` body,
it yields as a client's does, so `coroutine.resume` and `task.spawn` return at the first wait,
`coroutine.status` says `suspended`, and the scheduler wakes the thread when it is due.
`task.spawn` runs immediately on a new Luau thread. `defer` and `delay` are drained after the main chunk returns **and inside each
slice of a `task.wait`**, along with queued events, the tween stepper and RunService's
frame signals: a wait is this emulator's frame boundary, so work queued before one has run
by the time it returns, as it would in Roblox. See [Frames](#frames).

`spawn`, `defer` and `delay` take a function or a thread and return the thread, which
`task.cancel` accepts. Everything a script schedules runs under the script's own timeout,
waits included. One difference: a main chunk or handler inside `task.wait` is blocked rather
than suspended, so it counts as running, and `task.cancel` refuses it and says so. A yielded
waiter is suspended and can be cancelled.

`task.delay`'s duration is optional, as in a client: `task.delay()` complains about argument #2.

## Error messages

Errors raised by the emulator's own functions carry the caller's position, as `luaL_error` puts it:
`Script:3: invalid argument #1 to 'wait' (number expected, got table)`. With no Luau caller
(`pcall(task.wait, {})`) there is none, as in Luau. An absent argument is Luau's
`missing argument #1 to 'cancel' (thread expected)`, and `task.spawn`/`defer` say
`invalid argument #1 to 'spawn' (function or thread expected)` without a "got". An Instance method
called with a dot says `Expected ':' not '.' calling member function GetChildren`. A value type's
missing operator names the type (`attempt to perform arithmetic (idiv) on UDim`), not "table".
These are the texts Luraph's anti-tamper compares against.

## Tweens

`TweenService:Create` and `GetValue`, `TweenInfo`, and Tween objects with `Play`, `Pause`,
`Cancel`, `PlaybackState` and `Completed`.

The curves are the real ones — Linear, Sine, Back, Quad, Quart, Quint, Bounce, Elastic,
Exponential, Circular and Cubic, in all three directions. `Bezier` and `Spring` raise, as
they do in Roblox, because neither is defined by alpha alone.

Numbers, `Vector2`, `Vector3`, `Color3`, `UDim`, `UDim2` and `CFrame` interpolate; a
`CFrame` goes through the prelude's own `Lerp` so a tweened one and a hand-written
`a:Lerp(b, t)` cannot disagree. A property type that cannot be interpolated raises at
`Create` rather than handing back a tween that drives nothing — which still leaves `Rect`
and `Vector2int16`, both on Roblox's own tweenable list and neither interpolated here.

Booleans and `EnumItem`s are on that list too and have no midpoint, so they snap: the
property holds the goal while the pass is at its goal, and the value it started from while
the pass is back at its start, so a reversing tween puts it back. Roblox's documentation
does not say when it changes them, so that is a decision rather than a quoted rule. Delay, reversing and repeats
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

### The mouse

Moving, clicking and turning the wheel over the Viewport tab does the same as the three
`SendMouse...` calls, so there is one mouse and not two.

- **On a GUI object**: `MouseEnter`, `MouseLeave`, `MouseMoved`, `MouseWheelForward`,
  `MouseWheelBackward`, and `InputBegan`, `InputChanged` and `InputEnded`, with a
  `MouseMovement` input beginning and ending as the mouse comes and goes.
- **On a button**: `MouseButton1Down`, `Up` and `Click`, the same for `MouseButton2`,
  `Activated` with its click count, and `SecondaryActivated`. A click is a press and a release
  on the same button. `Active = false` stops only `Activated`, and `Interactable = false` stops
  all of them.
- **On `Player:GetMouse()`**: `X`, `Y`, `Move`, `Button1Down` and the rest. `Hit` and `Target` are
  nil, because there is no 3D world.

- **On a `ScrollingFrame`**: the wheel scrolls it, by rules measured in a Studio playtest. A
  notch moves `CanvasPosition` 100 pixels, animated over about a quarter of a second, through
  the property itself, so `Changed` fires on every step. It goes to the nearest frame under the
  mouse with `ScrollingEnabled` that can still move that way, so one at its end, or disabled,
  passes it to the frame outside it. It moves Y, or X when the canvas is no taller than the
  frame, and stops at the ends without the elastic overshoot. A script that sets
  `CanvasPosition` during the animation keeps what it set. Its bar's thumb can be dragged, which
  moves the canvas by the drag times the canvas's room over the thumb's; a press on the track
  does nothing, as in Studio.
- **Every GuiObject has a `GuiState`**: Idle, Hover, Press while a press on it is held over it,
  NonInteractable, with `Changed`. A button with `AutoButtonColor` is drawn darker on hover and
  lighter while pressed, and an `ImageButton` shows its `HoverImage` and `PressedImage`.
- **Dragging**: a `UIDragDetector` moves its parent, with `DragStart`, `DragContinue` and
  `DragEnd`, `DragUDim2` and `DragRotation`, for the TranslatePlane, TranslateLine and Rotate
  styles, the Offset, Scale and Custom responses, `BoundingUI` and the min and max limits. The
  Scriptable style moves nothing and says so. The deprecated `Draggable` moves its object, with
  `DragBegin` and `DragStopped`.

What is under the mouse is what is drawn there: rotation, clipping, `ZIndex` and `DisplayOrder`
all count. An input goes from the nearest object down until one sinks it, by `InputSink` or by
`Active`. `gameProcessedEvent` is true if one did, and then `ContextActionService` and the
`Mouse` buttons do not get it. The wheel is also processed whenever an enabled
`ScrollingFrame` is under the mouse, whatever its `Active` says, as a real client does. `MouseEnter`, `MouseLeave` and `MouseMoved` ignore sinking, as
Roblox documents.

**A finished script's handlers still run when its GUI is used**, with the script timeout starting
again for each burst of input. Stop ends them, and so does running another script. What a handler
schedules, and any tween it starts, runs to its end. `Heartbeat` fires only while that lasts.

A handler that waits lets the next input in, so a second click can end a loop the first one
started. After eight handlers waiting inside one another, input is held until one returns.

Positions are the emulated screen's own 1920x1080. `GetMouseLocation` and the numbers passed to
`MouseEnter` and the others count from the top of the screen. `InputObject.Position` and `Mouse.Y`
count from under the 58-pixel top bar, so they compare with `AbsolutePosition`.

Roblox's pages do not settle the order of these events, how quick a repeated click must be (half
a second here), or whether a sunk press reaches a bound action. None of it was compared with a
live client.

### The keyboard

**Keys from this app's window reach the emulated client only while one of its `TextBox`es in
the Viewport has the focus, and only as that box's typing.** The person at the editor is
reading an untrusted script, and a script that connects `InputBegan` must not hear what they
type into the editor. So a key with no focused box to go to is dropped before any script code
runs, and the editor's keys never reach the Viewport at all, as it takes the keyboard only
once it is clicked. `VirtualInputManager` drives keys from a script or a test, with Roblox's
own calls, as before.

Typing into a focused box is what a real client does, measured in a Studio playtest:
- **A press on a box focuses it**, before the press's own `InputBegan`: `ClearTextOnFocus`
  (true by default) empties it, then `Focused`, then `UserInputService.TextBoxFocused`. The
  caret goes to the letter boundary nearest the click, by the window's own layout of the
  letters; a drag selects. `CaptureFocus` `ReleaseFocus(submitted)` and `IsFocused` work, and
  `GetFocusedTextBox` answers.
- **Every key typed into the box is game-processed**, and reaches `UserInputService` but no
  `ContextActionService` action. Characters, pasting with Ctrl+V, Backspace, Delete, the arrows
  (Up and Down between lines, wrapped ones included), Home and End (the ends of the line), Shift
  with any of those to select, Ctrl+A, Ctrl+X and Ctrl+C work; `TextEditable = false` stops the
  editing. Ctrl+C and Ctrl+X put the selection on the real clipboard, because they are your own
  keystrokes (see [security](security.md)). A double click does not select a word.
- **The focus is let go** by Return (`FocusLost(true, input)`, unless `MultiLine`, where Return
  is a newline), by Escape (`FocusLost(false, input)`, the text kept), by a press anywhere else
  (`FocusLost(false, thatPress)`) and by `ReleaseFocus`. Escape or a click outside always gives
  the keyboard back.
- `CursorPosition` is a byte offset from 1 and `SelectionStart` is -1 without a selection.
  `CursorPosition` reads 1 on a box never focused and -1 once it loses the focus.

The caret and the selection are drawn in the Viewport, the selection in Studio's light blue.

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
through to `End` — with one difference: Roblox makes a new object for the next press, so here
whatever was connected to it is disconnected at `End`. It is also the only version that does not
leak: the bridge
registers every instance Luau is handed and never forgets one, so a fresh InputObject per
keystroke would fill `getinstances()` with spent ones.

What is not emulated, and says so once when reached: `MouseBehavior` is recorded rather
than enforced, because there is no pointer to lock; `GetMouseDelta` reports the last
movement rather than zero, for the same reason; `TouchEnabled`, `GamepadEnabled`
and `VREnabled` are false because nothing drives them, and `GetSupportedGamepadKeyCodes` is
empty to match; and `createTouchButton` is accepted and ignored, because there is nothing
to draw one on.

One difference worth knowing about: Roblox calls item 0 of `Enum.KeyCode` `Unknown`, and
the reflection database calls it `None`. A mouse event's `KeyCode` is therefore
`Enum.KeyCode.None` here, and `Enum.KeyCode.Unknown` raises "not a valid member" because
the item genuinely is absent. The fix belongs in the database rather than in the emulator.
