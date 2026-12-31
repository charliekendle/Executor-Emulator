# Ideas from LeakD Env Logger

> **A plan, not a feature list.** Nothing here is built yet. Written on 2026-12-30 from what the user
> asked for after reading [LeakD Env Logger](https://github.com/prostone4/LeakD-EnvLogger), a separate
> C++ emulator by Prostone that logs what a Roblox script does.

## Ground rules

- **LeakD has no licence.** Checked on 2026-12-30: the repository has no LICENSE file, so it is all
  rights reserved. Read it for ideas; copy, translate or adapt none of its code. That includes
  "changing a few bits" of it: a modified copy is still a copy.
- **If a licence is added, porting opens up.** MIT, BSD, ISC, zlib, Apache-2.0, GPL-3.0 and LGPL-3.0
  can all go into this GPL-3.0-only project, with their copyright notice kept in the ported files.
  GPL-2.0-only, non-commercial licences and custom "personal use" terms cannot. Ask for a LICENSE file
  in the repository; permission in a direct message is weaker. The author's Discord is in their README.
- **Their code is a different engine.** It is about 140,000 lines with its own Luau runtime, datatypes,
  instance model and scheduler. Even with a licence, a port is a translation into C# on top of our
  engine, and every one of our landmines still applies to the translated code (22 above all).
- **Do not run their release zip.** The repository went up on 2026-12-30 by an author we do not know.
  Build it from source if it is to be run at all.
- **Scripts used to compare the two stay out of this repository**, like every supplied test script.

## What the user wants

### 1. Replace the environment log, keep the tracer

The user does not rate the current log's output and wants LeakD's in its place.

- **Keep `IEnvironmentTracer`** (`src/Emulator.Luau/EnvironmentTracer.cs`). It is the hook any logger
  needs, it costs nothing when detached, and `HostFunctionRegistry.CheckBalance` guards it. It has one
  implementation, `EnvironmentLog`, attached in `ExecutorEnvironment.cs`.
- **Replace `src/Emulator.Core/Logging/`**: `EnvironmentLog`, `EnvironmentScript`, `EnvValue`,
  `EnvironmentSnapshot` and `LuaValueText`, about 1,470 lines. Its users to rewire are
  `MainWindow.xaml.cs`, `ScriptHost`, `RobloxBridge`, `EmulatorSettings` and `EnvironmentLogTests`.
- **LeakD's log has event kinds ours lacks**: `SET` (a property write), `CONNECT`, `HOOK`, `HTTP`,
  `LOAD`, `PRINT`, each with a timestamp and a thread number. Whether a property write already reaches
  the tracer as a host call has not been checked; that is the first thing to find out. Growing the
  tracer is our own work and needs no licence.
- **Porting their log code waits on the licence.** Until then, the format can be rebuilt in our own
  code.

#### Their tracer against ours (read on 2026-12-31, source at commit `f5de2cc`)

LeakD has no single tracer. `logEvent` is called from all over its engine: the API binding builds the
`CALL` and `RETURN` events from its API table, the instance code the `GET` and `SET`, the signal code
`CONNECT`, the scheduler `ENTER` and `LEAVE` around every callback and resumed thread, and
`decoded.cpp` walks the whole GC heap at the end (`luaM_visitgco`) for strings that were built while the
script ran. That is how its log knows so much, and it is also why its logger cannot be lifted out.

Ours is one interface, `IEnvironmentTracer`, at the host-function boundary. It already sees more than it
looks: instance reads, writes and methods arrive as `__index`, `__newindex` and `__namecall` host calls,
and `EnvironmentLog` already gives them the `Read`, `Write` and `Method` shapes. So **a property write
already reaches the tracer**, which was the open question above. Keep the one hook: it costs nothing when
detached, `CheckBalance` guards it, and every landmine-22 rule is enforced in one place.

What theirs has that ours lacks, and where each would come from:

| Theirs | Ours today | To match it |
|---|---|---|
| `SET`, `GET`, `HOOK`, `CONNECT`, `LOAD`, `PRINT` | all reach us as `Call` with a name | **Classify in the formatter**, from `Name`, `Member` and `Shape`. No new hook. |
| `#N` scope on every line, `ENTER`/`LEAVE` around a handler | nothing; a handler's calls look like the main script's | **Two tracer methods** called from `RobloxBridge.StartCallback` and the scheduler's resume, and a scope id per thread. |
| `HTTP` with method, URL, status, "via game:HttpGet" | the call only; the status is in the Inspector | **One tracer method** from `HttpInterceptor` when a script's request finishes. |
| `STRING decoded` | nothing | **A native export** that visits the heap's strings once at the end of a run. Landmine 1 and 14 do not apply (no Luau code runs), but it must not run while the VM thread is inside a script. |
| `[0.100]` time since start | a wall-clock `Timestamp` | Formatter only. |
| `REPEAT`, folding, a token bucket of 4,000 events | a bounded queue that drops the oldest | Formatter for folding; the drop policy can stay. |
| `START` and `END` with the outcome | nothing | Two events from `ScriptHost.Execute`. |

#### The build order

1. **Done on 2026-12-31.** `Logging/EnvironmentLines.cs`, the Lines view and Save JSONL in the tab.
   Instances carry a script path (`RobloxBridge.ScriptPath`), and a signal its owner (`RobloxSignal.Owner`).
   Two things the real run showed that this list did not: `game:GetService` reached the tracer twice (the
   namecall and the method behind it), so the inner one is folded into the outer; and a signal's
   `Connect` arrives as a plain `Connect(signal, fn)` call, so a bare PascalCase name with an instance
   first is read as a method. The original text of this step:
   **The line format**, in a new formatter over the events we already have: kinds classified, time since
   start, instance paths, the `[t] KIND subject = value` shape. Plus JSON Lines from the same events. This
   alone makes the log read like theirs for everything but threads, HTTP and decoded strings.
2. **Scopes**: `ENTER`/`LEAVE` and `#N`. **Done on 2026-12-31.** Not from `StartCallback` alone, as the
   table above guessed: every resume the emulator makes goes through `Lua.Resume(from, n, reason)`,
   which reports to two new tracer methods, `ThreadResuming` and `ThreadSuspended`. That covers handlers,
   render steps, bound actions, `task.spawn`, `task.defer`, `task.delay` and the main chunk (scope 0).
   Calls are paired by thread and depth. Unlike LeakD, the number is given when a handler first runs,
   not at `Connect`, so a `CONNECT` line cannot name it yet. `task.wait` here sleeps rather than yields,
   so `RESUME` is rare.
3. **`HTTP`** from the interceptor. **Done on 2026-12-31.** `HttpInterceptor.ExchangeFinished` fires once
   per settled exchange; `ExecutorEnvironment` hands it to `EnvironmentLog.HttpFinished` while recording,
   leaving out the emulator's own requests. It is not a tracer method: the request settles on a pool
   thread while the VM thread waits, and there is no Lua state to pass. The line view attaches it to the
   HTTP call still open in that thread. Timing is left out of the JSON so two runs still diff cleanly.
4. **`START`/`END`** with an outcome. **Done on 2026-12-31.** Recorded by `ExecutorEnvironment.Execute`
   around `Vm.Execute`, pump included, with the logging switch read once so a run cannot get one without
   the other. `END` gives the `ScriptOutcome` and error. Each run's times start at its `START`, and calls
   still open from an earlier run are dropped there. Runs of input handlers between scripts
   (`HandleInput`) have no `START`; they show as `ENTER` lines.
5. **Decoded strings**, the one native piece. **Done on 2026-12-31.** `lh_visitstrings` walks the heap
   with `luaM_visitgco` and reports each live string to a managed callback (`Lua.LiveStrings`). Unlike
   LeakD, which scans once at the end, ours snapshots the heap just before the main chunk runs, after it
   compiles, so the chunk's literals and everything the emulator already held are left out by
   difference. `DecodedStrings.Pick` then drops non-text, prefixes and numbered copies. A string freed
   before the end is not seen.
6. Folding of repeats. **Done on 2026-12-31.** In `EnvironmentLines.Write` only: a line, or a block of
   up to eight, repeated in a row folds to one with a count, matching by digit shape (three copies
   needed when the numbers differ). JSON Lines keeps every event. Simpler than LeakD's, which also
   folds across interleaved work; that has not been needed yet.

**All six steps are done.** What LeakD's log has that ours still does not: connection numbers at
`Connect`, the outcome summary (kicked, endless loop, waiting on a key box), and the rest of
"Noted, not chosen yet" below.

`EnvironmentScript` (the log written back as Luau) is ours and has no counterpart we are copying; keep it
until the user says otherwise.

### 2. Keep every loader and obfuscator LeakD runs

LeakD claims Luraph, Centurion, Wynfuscate, MoonSec, IronBrew, PSU, Prometheus, WeAreDevs, Hercules and
luast, and the Luarmor and FlowAuth loaders. That coverage comes from its **engine** answering every check
the way a client would, not from its logger, so porting the logger alone brings none of it.

The way to get it without a licence is **measurement**: run the same script through both emulators,
compare the two logs, and fix our engine where they first disagree. That is the method
`AGENTS.md` already gives for Studio, with LeakD as a second reference. It needs
JSON Lines output from our log so the comparison is a diff, and a scratch harness that runs a folder of
scripts through both.

### 3. A fetcher of our own

LeakD's `fetch` runs a loader and keeps every file it downloads or loads. Most of it sits on what we
already have: the HTTP Inspector keeps every body as bytes and sends `Roblox/WinInet`.

**Decided:**

- **Keep our per-host prompts.** LeakD uses an allow-list of code hosts with GET only and POST off.
  The user chose our prompts instead. A fetch through several hosts therefore asks several times, as
  any run does.
- **Run, do not parse.** A bare URL becomes `loadstring(game:HttpGet("URL"))()`; a file or a paste runs
  as it is. No attempt to read the next address out of a stage statically.
- **Keep every `loadstring` chunk.** `LoadStringApi.cs` writes only a summary to the console now, and its
  comment assumes the text is in the Inspector, which is false for text a loader decrypts itself. That
  is the gap that matters most.
- **One record per file, by SHA-256**: its address or "loaded by file N at line L", size, status, how often
  it was loaded and run. Code that ran apart from data that never did. An `index.json`, a log, and the
  "main script", the last stage that ran and was not a kick, a failed gate or a refusal.
- **Saved to** `%LOCALAPPDATA%\ExecutorEmulator\fetches\<time>\`, numbered in the order things ran.
- **A key field** for the user's own key. **Built on 2026-12-31, ahead of the fetcher**: Settings → Script
  key, set before every run under thirteen names (editable) in the shared globals, `_G` and `shared`, and
  written as `<script_key>` by the environment log (see `docs/api.md`, "Script key"). Not built: passing
  it as the chunk's argument, hiding it in the console and the Inspector, and the warning when a server
  writes the key back into code it sends.

**Open:** how a fetch knows it is finished. LeakD walks every live thread and RunService connection and
looks at the bytecode constants for anything that can still load code; that needs new native exports.
The simple version stops when no script thread waits and nothing new has loaded for a few seconds. The
virtual clock (below) makes either far cleaner.

### 4. Suppose rounds, chosen next

When a script stops for want of something its game would hold, run it again with that thing made up,
and keep the run that got furthest.

- **What to record during a run**: a `WaitForChild` that never ends, a `FindFirstChild` that returns nil
  before the script errors, "X is not a valid member of Y", a `require` of a module that is not there, an
  `IsA` or a class check, an attribute or a tag read, a `.Value` on a value object. LeakD's lookup kinds
  are a useful list: member, child, class, IsA, wait, attribute, tag, value, kind, and a table or function
  shape.
- **Guessing the class from the use**: `:FireServer` makes a RemoteEvent, `:InvokeServer` a
  RemoteFunction, `require` a ModuleScript, `.Value` a value object of the type assigned or compared,
  and a folder when nothing says more.
- **Each round is a fresh VM** with the supposed objects created before the script starts. LeakD stops at
  12 runs, the first, faithful one included, with a real-time budget for the others.
- **The log of the furthest run is the result, and it says what was supposed.** A made-up object must
  never be mistaken for one the game had.

**Open:** how "furthest" is measured (events, distinct source lines, or new host calls); what a supposed
ModuleScript returns; how the rounds show in the window; whether it is on by default (it is in LeakD).

The virtual clock and the timeout by work done make every round cheaper and the rounds comparable, so
they are worth considering first.

## Noted, not chosen yet

Ranked when the rest of LeakD was read. The user picked number 3 from this list, which is item 4 above.

1. **A virtual clock.** `task.wait` sleeps real time here. LeakD's scheduler jumps to the next wake-up
   when every thread waits, with a cap on virtual time.
2. **A timeout by work done**, counted in safepoints, so the same script stops at the same place on any PC.
3. Suppose rounds (item 4 above).
4. **Explore at idle**: once a script is quiet, fire each connection and hook it registered once, so code
   behind a button or event runs and is logged.
5. **Fold repeated lines** into one with a count. JSON Lines keeps every event.
6. **JSON Lines output** for the log.
7. **An outcome summary**: kicked and why, an endless loop, waiting on a key box, or the last actions
   before going quiet.
8. **Redaction** of the key, `gethwid` and the client id in everything written.
9. **Long texts saved whole**, once each, beside the log.
10. **Typing into a key box** before its buttons are used, by box name or placeholder.
11. **HTTP record, replay and mock**, for offline reruns and for our own tests.
12. **Code-host links**: GitHub blob and Pastebin pages to their raw form, fetching ahead, an ETag cache
    that never keeps anything with a key.
13. **Run as a game LocalScript**: identity 2, no executor functions.
14. **A place described in JSON**, other players, and a game that keeps calling the engine.
15. **A script rebuilt from the log.** About 700 KB of code in LeakD; long term at most.

## More ideas, from a second read on 2026-12-31

Read after the log rebuild: LeakD's options (`config.example.json`, the README's command lines) and the
purpose of each engine file. These are not in the list above. Ideas only, as before: none of the code.

1. **A fixed seed.** LeakD takes a `seed` and makes every random source answer the same way on every run.
   We have no such setting: `math.random`, `Random.new()`, `HttpService:GenerateGUID` and the rest differ
   per run. With JSON Lines meant for diffing two runs, and the comparison harness meant to diff us against
   LeakD, a run that differs only by its random numbers makes every diff noisy. Small, and it makes the
   harness work. **Ranked first.**
2. **A UI library's calls, named** (LeakD's `LIBRARY` kind, `engine/library.cpp`). A hub script loads a UI
   library by `loadstring(game:HttpGet(url))` and then calls `CreateWindow`, `CreateTab`, `CreateButton`.
   LeakD tells the library's chunk apart from the script's, names it from the URL's last path part, writes
   each call as a verb-less kind and a title (`Button "Kill all"`, from the first string or a `Text`,
   `Title` or `Name` field), and keeps the library's own internal work out of the log. For a hub, that turns
   thousands of lines of GUI building into the list of features the script offers. Our chunk names and
   `isexecutorclosure` already tell chunks apart, so the hard part exists.
3. **The outcome summary, in LeakD's detail** (item 7 above, `core/outcome.cpp`). What it says, worth
   matching: "kicked the player: <reason>"; "refused to go on", with the text of a `Kick` or a
   `SetCore("SendNotification")`; "asks for a key and did not go past it", with which box or control it
   waits on and whether the decision came from a server (and which) or from the script itself; "did
   nothing that can be logged for the last N s: a loop that never waits", with the last few things it did.
   Each is worked out from the events we already record, except the next one.
4. **Telling an endless loop from a slow one** (`engine/stuck.cpp`). It hashes the VM's state at safepoints
   and calls a run stuck when the state repeats without any event, instead of waiting for the timeout. Then
   item 3 can say "a loop that never waits" rather than "timed out". Needs native work at the interrupt.
5. **A memory limit.** LeakD has `memoryMB`. We have none: a script that allocates without end grows the
   process until Windows stops it. A cap through Luau's allocator, raising "not enough memory" as a client
   does, belongs here as much as the timeout does. Not a logging feature, but found in this read.
6. **Globals set before the run** (`globals`, `--global NAME=KEY`). The fetcher's key field (item 3 at the
   top) is one case; a general list in Settings covers `script_key` and the rest of the variables loaders
   read. Small.
7. **What a waiting loop waits for** (`engine/until.cpp`). It reads the bytecode around a
   `repeat task.wait() until x` to name the condition, so an outcome can say "waits until
   `LocalPlayer.Character`". Clever and long; ranked last.
8. **Redaction in encoded forms** (`core/secrets.cpp`), a detail for item 8 above: the key is also hidden
   when it appears hex-encoded, URL-encoded or as base64, which is how a loader sends it.

Seen and not new: stand-in instances (`standin.cpp`) are our suppose rounds; a simulated person clicking
and typing (`person.cpp`) is explore-at-idle and typing into a key box; `key_order.cpp` matches `pairs`
order over engine tables, which `docs/fidelity.md` already covers by insertion order; documented web-API
failures are our named-refusal rule; the web page and command line are LeakD's front end, where ours is
the window.

## Left out on purpose

- **Logging what a script compares, to read its key check** (LeakD's `--hookop`). It shows the value a
  paid script's key is checked against, which defeats someone's licensing rather than inspecting a
  script.
