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
   that calls back into Luau, use `PCall`, not `Call`.
2. **The interrupt disarms itself.** `LuauVm.ResetControl()` re-arms it and must be called
   before every run, or the second runaway script spins forever.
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
    reports as executor code. Code compiled on the *emulated client's* behalf, which so far
    means a required ModuleScript, must pass `registerChunk: false`, or the emulator ends up
    flattering itself about which half of it wrote the function.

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
- **A refusal that is only cheaper than the real thing is not the right answer.** The rule
  above says an unsupported thing must name its reason; it does not say that naming a reason
  settles the question. `require` sat on the task list as "either a named refusal (minutes)
  or a real one" for three rounds, and the real one took an afternoon because the loadstring
  machinery was already there. Ask what the refusal would be propping up:
  `getloadedmodules` was refusing *because* require did not exist.
- **Do not edit a UTF-8 file with PowerShell 5.1's `Get-Content` / `Set-Content`.**
  `Get-Content` reads a BOM-less UTF-8 file as the ANSI codepage, so writing it back
  double-encodes every non-ASCII byte. It mangled `README.md`'s box-drawing characters once
  and had to be reversed byte for byte. Use an editor, or Python.
- **Never claim something works without running it.** If you cannot verify, say so.
- **Report the actual output when something fails.** Do not paraphrase an error.
- **Do not commit or push unless asked.**
- **Update the docs before reporting a piece of work done.** See the next section. This is
  a rule, not a courtesy.

## Finishing a piece of work

Every time you finish a piece of work — a feature, a fix, a round, anything you are about
to report as done — bring all four documents into step **before** you write the report, not
after and not when asked:

| File | Tracked? | What it needs |
|---|---|---|
| `HANDOFF.md` | no (gitignored) | A new round section at the top: a table of what changed and where, the new test count, the decisions worth not reversing, what you verified against unfixed code, and anything you got wrong and corrected. Also update the "Current state" block and the "Next work" list. |
| `NEW_PROMPT.md` | no (gitignored) | Rewritten for whoever picks the project up next: current state, test count, what the last round did so they do not redo it, the task list re-prioritised, and anything newly ruled out. It is a prompt, so it is addressed to them, not a changelog. |
| `README.md` | **yes** | The user-facing description. New APIs get a row or a section; the test count and the "Not implemented" list get corrected; any claim this round made false gets fixed. |
| `AGENTS.md` | **yes** | This file. A new landmine if the work found one, and the house rules if the work changed how to work here. |

Why it is a rule: **every one of these files has been wrong at some point** — the README
has claimed the wrong test count twice, listed `filtergc` as missing a round after it
landed, and said input events never fire when they had started to. A stale doc costs the
next session more than the work itself did, because it is believed. If the work changed
what is true, say so in all four or the change is not finished.

Two specifics that are easy to get wrong:

- **Correct a claim you made yourself.** If a comment or a doc line you wrote this round
  turns out to be wrong, fix it and say so in the handoff rather than quietly deleting it.
  The frame-rate gate was documented as a pacer when it is a ceiling, and the record of that
  correction is more useful than the corrected line alone.
- **Check the test count with `--no-incremental`.** An up-to-date build reports
  "0 Warning(s)" because nothing recompiles, which is not the same as having no warnings.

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
