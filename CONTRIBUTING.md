# Contributing

Thanks for looking. This is a small project with strong opinions about a few things, and
most of them are here so you don't have to discover them from a failing test.

## Scope

This emulates an executor environment. **It does not touch Roblox**, and a change that
would inject into, attach to, or communicate with the Roblox client is out of scope — not
a feature waiting to be added. The whole value of the tool is that you can run someone
else's script and read what it does without a live game anywhere near it.

The API target is [sUNC](https://docs.sunc.io/). **Read the page for an API before
implementing it.** The docs have corrected wrong assumptions here more than once —
`lz4decompress` takes no size argument, and `getfunctionhash` has to hash constants as
well as instructions.

Measure against the published documentation rather than against any particular vendor's
implementation, and **don't bring in code from someone else's closed product.** Where
observed behaviour and the docs disagree, prefer the docs and write down the reasoning.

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
├─ docs/                  API reference, fidelity, security, roadmap
├─ tests/Emulator.Tests/  the test suite
└─ build.ps1
```

The Roblox value types are implemented in `Roblox/Prelude.luau` rather than C#. They are
pure value types with no host state, so expressing them in Luau is a fraction of the code
of the equivalent C API calls, and they are compiled by the real Luau compiler at startup.
`Instance` and the services are backed by a managed object graph instead, so the
Environment Explorer can render the tree without executing any Luau.

## Building

Needs MSVC with the C++ workload, CMake 3.20+, Ninja, Git, and the .NET 10 SDK or newer.

```powershell
.\build.ps1 -Test              # native + solution + tests
.\build.ps1 -Publish           # artifacts\ExecutorEmulator\
.\build.ps1 -SkipNative        # reuse the existing LuauHost.dll
.\native\build-native.ps1 -Clean
```

The first build clones Luau (~70 MB) into `native/luau/`, pinned by tag. It is not
committed.

Run the tests with the project path — `dotnet test .\tests\Emulator.Tests\Emulator.Tests.csproj`
— or just `.\build.ps1 -Test`.

Two warnings are expected: `CS0067` on `RelayCommand.CanExecuteChanged`, and `xUnit1031`
on `GetGcWarnsThatItIsReachabilityBased`, which blocks on `QueryAsync` deliberately.

If the native layer behaves strangely after a Luau version bump, run
`.\native\build-native.ps1 -Clean` first — the CMake cache holds the old Luau path.

## Tests

**Everything gets a test, and tests assert real behaviour rather than existence.** sUNC is
strict about implementations that merely exist, and so is this repository. Concretely:

- A hook must affect a reference captured *before* the hook was installed.
- HTTP tests run against a real loopback `HttpListener`, not a mock.
- Watch for tests that pass without proving anything. A `newcclosure` yield test built on
  `task.wait` is one, because `task.wait` sleeps the thread rather than yielding.
- Assertions on Roblox values use Roblox's real numbers, read from the reflection
  database, so a refreshed database reports a change instead of passing silently.
- Prefer an exact expectation: `lz4decompress(lz4compress(x))` must equal `x` at every length
  where the format changes shape, and `base64` must round-trip all 256 byte values.
- Count what can leak. Reassigning a property fifty times must leave the Luau registry the
  size it was, read through `getreg`.

## Things that will bite you

These were all live bugs. There is a comment at each site, but the short version:

1. **Never let a Luau error unwind through a managed frame.** Luau raises errors by
   unwinding, which is a C++ throw under MSVC, and crossing a managed frame is undefined.
   Host functions go through one native trampoline and signal an error by returning `-1`.
   Inside a host function that calls back into Luau, use `PCall`, not `Call`.
2. **A stop or a timeout stays in force until `LuauVm.ResetControl()`.** It raises at every
   safepoint, so a script cannot escape it by catching the error with `pcall`. That means
   `ResetControl` has to run after a run as well as before it, or work between runs is
   stopped by the last one's limit. Host code that sleeps reaches no safepoint and must
   check `LuauVm.Limit` itself.
3. **`lua_setuserdatametatable` registers a metatable for a tag; it does not attach one to
   a value.** Use `Lua.NewUserdataWithMetatable`.
4. **Luau cannot clone a C closure** — `lua_clonefunction` asserts `isLfunction`. For
   hooking, the "original" handed back must be a distinct closure object or it aliases the
   one about to be mutated. `Lua.CloneAnyFunction` picks the right path.
5. **A yieldable C closure is one with a continuation**, and it must use
   `lua_pcallyieldable`. A plain `lua_call` returns normally after a yield and gives you no
   way to tell, which is a confusing afternoon.
6. **Do not reintroduce `InvariantGlobalization`.** It makes WPF throw inside text layout
   on the first `TextBlock` measure.

Also: **keep the stack-balance assertion in `ExecutorEnvironment`.** It has caught a real
29-value leak.

## Don't hand-write Roblox data

`src/Emulator.Core/Roblox/ReflectionDatabase.json.gz` is Roblox's own reflection database,
vendored from [rbx-dom](https://github.com/rojo-rbx/rbx-dom) under MIT at a pinned commit.
983 classes, 4,368 property descriptors, 9,145 defaults, 682 enums. The class tree, the
service list, the enums and property defaults all read from it.

If you are about to write a table of Roblox classes, services, enums or defaults: **it is
already in the database.** Hand-written tables holding 105 classes, 25 services and 34
enums have all been deleted in favour of it, and one of them is why
`Enum.KeyCode.Space.Value` used to be `7` instead of `32` — wrong silently, for every
script comparing against a literal.

See [`ReflectionDatabase.md`](src/Emulator.Core/Roblox/ReflectionDatabase.md) for
provenance and how to refresh it.

## Style

- **Match the file's existing style** over any general convention.
- **No comments that restate the code.** Comment the non-obvious *why*.
- **No defensive try/catch, null guards or fallbacks that weren't asked for.** Let it fail
  loudly.
- **No TODOs or stubs in place of working code.** If something can't be finished, say so in
  the pull request rather than hiding it in the file.
- **Unsupported things raise an error naming the reason.** Never return a
  plausible-looking stub — it lets a script continue and fail somewhere unrelated, which is
  harder to debug than an honest refusal. This is the rule most often broken by accident:
  resolving every service Roblox defines meant most of them became objects with no members,
  reporting their own methods as invalid, until the error was changed to say "is not
  implemented".
- `--!strict` and type annotations on new Luau modules.

## Pull requests

- Say what you changed and why, and **say plainly what is untested** rather than implying
  it works.
- If something fails, include the actual output. Don't paraphrase an error.
- One concern per pull request where you can manage it.

## Versioning

`<Version>` in `Directory.Build.props` is the single source. The About box and
`identifyexecutor()`, under the emulator's own name, both read it through `BuildInfo.Version`, so don't reintroduce a
literal — the script-visible copy is the one nobody remembers to update.

## Licence

By contributing you agree your work is licensed under the [GNU General Public License,
version 3](LICENSE) only (`GPL-3.0-only`), the same as the rest of the project.

## AI-Assisted Contributions

AI tools may be used during development, including for code generation, debugging, research and documentation.

However, contributors remain fully responsible for everything they submit, regardless of whether it was written with AI assistance.

- **Disclose AI usage.** State whether AI tools were used in your pull request and briefly describe what they were used for.
- **Review generated code.** AI-generated code must be understood, reviewed and tested by the contributor before submission.
- **No blindly generated implementations.** Do not submit code you cannot explain or verify.
- **Follow project standards.** AI-generated contributions must meet the same requirements for correctness, testing, performance and maintainability as manually written code.
- **Verify documentation.** AI-generated research and API implementations must be checked against authoritative documentation, particularly the sUNC documentation.
- **No fabricated results.** Never claim tests passed, features work or behaviour was verified unless you actually checked.

AI assistance is welcome, but it does not transfer responsibility from the contributor to the tool.
