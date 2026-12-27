# Working in this repository with a coding agent

Guidance for a coding agent working in this repository. If you are an agent, read this
before changing anything in `native/` or `src/Emulator.Luau/`: the landmines below each cost
real debugging time and none of them is obvious from the code.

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
    per occurrence for the life of the VM and fills up `getinstances()`.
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
    deduplicated per run rather than written per read.

14. **A release build of Luau does not check the types it is handed.** `api_check` compiles
    to nothing, so `lua_getreadonly` on a number reads it as a table pointer and takes the
    process down with 0xC0000005. Check the argument in managed code before the call.
    `NativeBoundaryTests` calls every global function with bad arguments to catch the next
    one.
15. **Registry slots are reused at once.** Comparing a released reference with a new one finds
    them equal, which is how `Changed` missed every value type; releasing one twice frees
    whoever has the slot now, which is what a second `Disconnect` did. Compare before
    releasing, and release through `Connection.Release`.

Also: keep the stack-balance assertion in `ExecutorEnvironment`. It has caught a real leak.

## House rules

- **Add tests for everything.** Follow `tests/Emulator.Tests/`: tests assert real behaviour,
  not existence. A hook must affect a reference captured before the hook. HTTP tests run
  against a real loopback `HttpListener`.
- **Watch for tests that pass without proving anything.** A `newcclosure` yield test built
  on `task.wait` is one, because `task.wait` sleeps the thread rather than yielding.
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
  installs found sixteen.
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
- **The console and the HTTP Inspector are different promises.** `PlaceLookup`'s comment
  says hiding the emulator's own traffic would make the inspector misleading, and that is
  right — but it was read as covering the console too, so four lines of the emulator's own
  HTTP sat in the middle of every script's output. The inspector is an audit trail and must
  be complete; the console is a running commentary and should carry what the user asked
  for. One request is exempt from the inspector, at the user's request: the executor name list
  in Settings (`HttpInterceptor.HiddenUrls`), matched on the whole URL and the `Emulator`
  source. Do not add to it without asking.
  Suppressing a console line is not hiding evidence. Keep the two separate when
  deciding what a new request should emit, and say which one a comment is about.
- **Reading a file as text in Python eats its line endings too.** The rule below is about
  PowerShell's encoding; Python has the same shape of trap for newlines.
  `open(p, encoding='utf-8').read()` translates CRLF to LF, and writing the result back
  with `newline=''` saves LF - so a one-line edit rewrites every line in the file. It
  happened here and had to be converted back. Pass `newline=''` to **both** the read and
  the write, or use the editor. `git diff` shows nothing for such a file, because
  `core.autocrlf` normalises it on the way in; `git status` shows it as modified with an
  empty diff, which is the tell.
- **Do not edit a UTF-8 file with PowerShell 5.1's `Get-Content` / `Set-Content`.**
  `Get-Content` reads a BOM-less UTF-8 file as the ANSI codepage, so writing it back
  double-encodes every non-ASCII byte. It mangled `README.md`'s box-drawing characters once
  and had to be reversed byte for byte. Use an editor, or Python.
- **A green suite says nothing about the window.** Every test here is headless, so a XAML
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
| `docs/` | **yes** | The detail. New APIs get a row or a section in `api.md`; "Not implemented" and the limits are in `fidelity.md`; `security.md` and `roadmap.md` cover the rest. Any claim this round made false gets fixed. |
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

The one thing the database cannot answer is thread identity: rbx-dom folds Roblox's security
levels into one scriptability field, so it cannot tell "not bound to Luau" from "needs a
higher identity". `setthreadidentity` therefore records an identity rather than enforcing
one, and says so at runtime.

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
