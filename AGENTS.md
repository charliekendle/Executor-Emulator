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
- **Never claim something works without running it.** If you cannot verify, say so.
- **Report the actual output when something fails.** Do not paraphrase an error.
- **Do not commit or push unless asked.**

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
