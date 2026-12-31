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

**A server can still decide not to send the payload, and the User-Agent is what it decides
on.** Luarmor's CDN serves the same URL two ways: ask for `v4_init_novendgood.lua` as
`Roblox/WinInet` and it returns the bootstrapper, ask as anything else and it returns a
327-byte stub that kicks the player with "Your executor is not supported by Luarmor". The
executor name in Settings has nothing to do with it — picking a supported-looking name there
changed nothing, because the name was never on the wire.

That is now emulated: a request the engine makes on a script's behalf — `game:HttpGet`,
`HttpGetAsync`, `HttpPost`, `HttpService` — carries `Roblox/WinInet`, which is what a real
client's HTTP stack sends. `request` carries `<name>/<version>` from Settings, which is what
sUNC documents, together with the `<name>-Fingerprint` and `<name>-User-Identifier` headers
it says an executor attaches. The emulator's **own** requests — the place lookup, the icon
fetch, the executor name list — still carry `ExecutorEmulator/1.0`, because those are this
tool talking rather than a script, and that distinction is the whole reason the three are
separate (`EmulatorSettings.ClientUserAgent`).

An earlier version of this page said Luarmor "writes the name of the build to fetch into the
loader", which is half right and reads as though the choice were made before any request: the
`novend` in the URL is baked into the loader the script vendor ships, and the vendor-less
build is the general case, not a refusal. The refusal happens at the CDN, on the header.

Two practical limits. Payloads shipped as **compiled Luau bytecode** rather than source
are not loadable — `loadstring` compiles source, and no bytecode-loading primitive is
exposed. And a Lua-level interpreter is one to two orders of magnitude slower than native,
so a heavy payload can exceed the default 30-second script timeout; raise it in Settings.

## What anti-tamper code measures

Forty anti-tamper modules — the ones shipped by Luraph, Mercury, Soteria, Wynfuscate,
Goofyscator, LuaWarden, HoneyLUA, 25ms, Centurion, Snowveil, Terminus, Voltfuscator,
Polsec, Luaq, Antilua, Flowvm, Lhex and others, in deobfuscated form — were run against
this emulator in the twenty-ninth round. They are not in this repository. What they look
for, and how this emulator stood up to it, is worth recording because it is the sharpest
measurement available: an anti-tamper module's whole job is to tell a real client from an
imitation of one, so its checks are a specification of what a faithful environment looks
like, written by someone with no interest in being kind about it.

What they mostly do is cheap and this emulator passes it: the standard library's functions
are present and really are C functions, `pcall` and `error` preserve a non-string error
object's identity, `table.freeze` freezes, `rawget` ignores `__index`, `tonumber(" -23 ")`
is -23, `math.floor(-1.25)` is -2, and `select("#", nil, false, nil)` is 3. Several run a
control-flow state machine over themselves, or an interpreter over a constant pool, and
those run because this is the real Luau VM.

Three things they look for were genuinely missing, and all three are now right:

- **The deprecated engine globals were absent.** `elapsedTime`, `ElapsedTime`, `version`,
  `Version` and `collectgarbage` were simply not there, so `elapsedTime == ElapsedTime`
  compared `nil` with `nil` and came out true. Four modules treat that as proof of a faked
  environment and nothing else about them had to fail.
- **Alias pairs answered with one function.** `BrickColor.Random` and `BrickColor.random`
  were the same object, where Roblox registers each separately. Three modules compare
  exactly that pair. Fourteen pairs across the value types were affected, and are now
  clones of one another — the same prototype, so the same behaviour and the same error
  levels, but distinct identities.
- **`utf8.nfcnormalize`, `utf8.nfdnormalize` and `utf8.graphemes` were absent.** Luraph's
  module normalizes two Hangul strings and compares the result byte for byte. Unicode's own
  algorithm produces exactly what it expects, which was checked rather than assumed.
  Incidentally, with those three in place `next(utf8)` happens to visit the nine members in
  the same order a real client does, which is the other thing that module checks. That is a
  fact about Luau's table layout rather than something arranged, so there is no test on it.

### Where they still catch this emulator

- **The value types' functions are C closures now, and this bullet used to say they could
  not be.** It said `debug.info(Vector2.new, "s")` answered with the prelude's chunk name, that
  only rewriting the prelude through the C API would change that, and that answering `[C]`
  would be a deception. Since 2026-12-31 every function the prelude exports, and every function
  in a value type's metatable, is a real C closure (`lh_pushenginefunction`) whose body is the
  prelude's Luau, so `debug.info` answers `[C]`, -1, its name, 0 and true because the closure
  a script holds is C. It is the same mechanism `newcclosure` uses, except that it is not an
  executor closure, and its continuation positions errors at the caller as `luaL_error` does.
  The user asked for it. It is the closest the emulator can get to a client's engine without
  writing the types in C, and a stack inspected from *inside* one of them still shows the Luau
  frames beneath the C one.
- **The value types are frozen Luau tables, so a refused write is worded as Luau words it.**
  They raise on a member they do not have and refuse a write to their fields, which a client
  does; what differs is the text. A write to a stored field reports "attempt to modify a
  readonly table", because freezing the value is the only thing that can refuse a key the
  table holds — Luau consults `__newindex` only for an absent one. Roblox's own wording for
  that write has not been measured here, so it is not claimed. `type()` answers "userdata"
  for one and `getmetatable` "The metatable is locked", as a client does; `table.isfrozen`
  still takes one, where a client refuses a userdata. `Vector3` is not one of these: it is
  Luau's own `vector`, so `type` says "vector" and two equal ones are the same table key.
- **An enum's metatable carries one key no client has.** `__enumName` holds the enum's own
  name, because `EnumItem.EnumType` is now the Enum itself and managed code still needs the
  string in places where it must not run a script's code. It is on the metatable rather than
  the enum table so that `pairs(Enum.KeyCode)` does not meet it; that walk does still meet
  `GetEnumItems`, `FromName` and `FromValue`, which are raw fields on the enum, and in a
  client `pairs` on an enum would not work at all.
- **`TextService:GetTextSize` does not return Roblox's pixel counts.** Text is measured by
  the window's own font stack against whatever font is nearest to Roblox's, so modules that
  assert an exact width for `Enum.Font.TitilliumWeb` fail on the number. They get that far —
  the service answers; it is the value that differs, and matching it would need Roblox's own
  font files and shaper. The assertion is literally
  `GetTextSize("hi", 67, font, Vector2.new(1, 10000)).X == 24`, read out of two of the
  modules rather than inferred. **Two, not the three this said before**: `goofy.lua.txt` was
  counted here and does not reach the check at all - it dies inside its own payload
  deserializer, raised by the module's own error formatter, which is almost certainly its
  deobfuscator having re-emitted an embedded string's escapes wrongly rather than anything
  this emulator did.

- **`next(debug)` yields the right keys in the wrong order.** This one was measured rather
  than reasoned about, and the measurement replaced two earlier claims in this file.

  Luraph's module hard-codes the 27 keys it expects a real executor's `debug` table to
  yield, in order, and checks the position of thirteen of them. Running it signals
  detection by spinning in `while true do end`, so the run only times out and says nothing;
  a scratch copy with that loop replaced by `error(reason)` names the check on the first
  run. It stops at `library-key:resetmemorycategory`, which is position 14.

  **The key set is now exactly right: all 27 names, none missing and none extra.** 16 of
  the 27 positions already agree. The other 11 are a permutation among a handful of slots -
  `getconstant` and `getconstants` are swapped, and so are `getregistry` and `setupvalue`.
  That is Luau's hash layout, which depends on the order the keys were inserted: inserting
  the same 27 keys into a fresh table in two different orders gives two different `next`
  orders, and a short search over insertion orders finds one that reproduces the client's
  sequence exactly, in a tenth of a second. So the order is not beyond anyone's control,
  which an earlier note here assumed. Using it is a separate question: Luau inserts `info`
  and `traceback` into the `debug` table itself before this emulator adds anything, and
  rehashing re-inserts in node order, so a found order for a *fresh* table does not
  transfer to one that extends Luau's. Matching it would mean building the table from
  scratch instead - a reversal of a deliberate decision - and would break on any Luau bump
  that changes the hash. See [the roadmap](roadmap.md).

  **Two corrections to what this file used to say.** It listed ten members as "Roblox's
  own". They are not all Roblox's: `getinfo`, `getregistry`, `setmetatable` and
  `isvalidlevel` are documented by executors rather than by Roblox, which is why they are
  registered as the executor's and answer true to `isexecutorclosure`, while `loadmodule`
  and the three dumps are the client's and answer false. And it said a separate
  `getmetatable` had "no source behind it at all" and was installed on reasoning. That is
  no longer true: Luraph's expected key list contains `getmetatable`, alongside both
  `validlevel` and `isvalidlevel`, and that list was written against real executors. The
  27 names are now evidence for the member set rather than an inference from it.

- **Most services are still bare**, so a real member of one reads as "is not implemented".
  One module checks `type(VoiceChatService.joinVoice) == "function"`, which a refusal that
  *raises on the read* cannot satisfy, however well it names its reason.

A caution about reading results like these: of the sixteen modules that did not run to
completion, ten failed for reasons of their own rather than the emulator's — a
deobfuscator that lost a variable's scope, renamed every local to the same name, left an
undefined global behind, or emitted Lua 5.4 bitwise operators that Luau does not have. A
module that errors is not evidence until the error has been read.

### Luraph v15.2, measured on 2026-12-31

A v15.2 script from a loader, run through a scratch harness with the environment log on. Each step
below is a detection loop that stopped spinning once the emulator answered as a client does:

1. **`Vector2 // Vector2`.** It raised "attempt to perform arithmetic (idiv) on table", because the
   prelude's Vector2 is a table and Luau names a table operand "table". A client names its userdata.
   Making the error say "Vector2" did not get past it; making the division succeed did, so the clients
   Luraph targets have it, although Roblox's Vector2 page lists `//` for Vector3 alone. Not measured
   in Studio. Every value type now names itself in a missing operator's error.
2. **`task.wait` in a coroutine.** It slept, so `coroutine.status` said "dead" where a client says
   "suspended". It now yields there (landmine 42).
3. **`task.wait` in a `task.spawn` body.** The same, one level up: the spawned thread waited, then spun
   until the main thread had moved past `task.spawn`, which it could not while the wait slept.
4. **Bad calls.** Luraph calls a list of functions wrongly and reads the line number out of each error
   with `%:([%d]+)…`. No host function's error had a position, and several texts differed. All
   now match the texts in the 14.7 module's table (`api.md`, "Error messages").

5. **The engine functions after `Instance.new(nil)`.** The check there was that the prelude's
   constructors are C functions, which they now are (above).
6. **`Random`.** Roblox's Random is PCG32, exactly as Luau's `math.random` is: same multiplier,
   increment 105, seeding by step, add, step, `NextNumber` from two draws scaled by 2^-64 and
   `NextInteger` as `min + (span * draw) >> 32`. The 14.7 module records seventeen values a client
   gives for `Random.new(177465824)` and its clones, and the emulator reproduces all of them. It had
   been xoshiro128**, with a comment saying Roblox names no algorithm.

7. **Path2D**, built in float32 on 2026-12-31 (below), with a path's parent rules and the
   straight-segment rule measured in Studio the same day. v15.2 gets through all of its Path2D blocks.

8. **RBXScriptSignal**, measured in Studio and built on 2026-12-31. A new object per read, which is
   `==` to the last one and not `rawequal`. `tostring` gives `Signal AncestryChanged`, and a property
   or attribute signal is named for what it watches (`Signal SizeChanged`, `Signal FooAttributeChanged`).
   A method is a new function per read (`s.Connect == s.Connect` is false). Any other key, read or
   written, raises `Name is not a valid member of RBXScriptSignal` with no position, and the
   metatable is locked. It had been one cached userdata, `Signal Place.AncestryChanged`, nil for an
   unknown key, and an open metatable.
9. **`Signal:Wait` in a coroutine.** v15.2 calls `game.AncestryChanged:Wait()` in a coroutine it
   resumed itself, and reads its status. It now yields where `task.wait` yields (landmine 42) and is
   resumed with the event's arguments, one frame after the event. A client resumes it in the same
   frame's deferred step, so the frame lag is a known difference.

Where it stops now: after its EnumItem checks, a `Random` and six `iscclosure` calls, at 2.6 s. No
host call follows. The run ends at the 60 s limit with `invalid argument #1 to 'create' (size out of
range)`, which reads like a buffer sized from a key that came out wrong. Two leads, neither measured
yet: `EnumItem.IsA()` with no self answers `missing argument #1 to 'IsA' (EnumItem expected)`, and the
log shows a Random as a table `{_lo, _hi}` (the log's view, not yet checked against what a script sees).

`scratch`, the undefined global it reads twice, is not the problem: nil there is right. In the 14.7
module, `next(debug)`'s order and the two tangents at an arc length still fail.

### Path2D in float32

Worked out from the 14.7 module's twelve client values, which it compares to `1e-6`. That is below a
float32 step for a length (about 7.6e-6 at 119) or a tangent, so the maths has to be float32 in the
client's operation order, and `RobloxApi.Path2D.cs` is written that way:

- Control points in pixels: `scale * size + offset`, two float operations. A segment with one zero
  tangent is a quadratic on the other control point raised to a cubic (`P1 = P0 + (Q - P0) * (2/3)`,
  `P2 = P3 + (Q - P3) * (2/3)`, with `2/3` a float). With two zero tangents it is a straight line at an
  even speed, inner points at the thirds: a client's tangent there is `P3 - P0` (measured in Studio,
  and its length then matches bit for bit).
- Position: Bernstein weights `m*m*m`, `3*m*m*t`, `3*m*t*t`, `t*t*t` built from `mm = m*m` and
  `tt = t*t`, summed left to right. Returned in scale alone: pixels divided by the parent's size.
- Tangent: power-basis coefficients `A = -P0 + 3P1 - 3P2 + P3`, `B = 3P0 - 6P1 + 3P2`,
  `C = 3(P1 - P0)`, evaluated as `(A * (3t) + 2B) * t + C`. All eight components match bit for bit;
  `(3A * t + 2B) * t + C`, the order tried first, misses one by 2.7e-5.
- Length: 400 chords to a segment, `sqrt(dx*dx + dy*dy)`, summed in float32 along the whole path,
  not segment by segment. 399 and 401 chords miss the client's value; 400 matches it bit for bit.
- Position at a length: the same table, then a straight line between its two samples. Both of the
  module's positions pass.
- Bounding rect: the curve's true extremes, from the roots of the derivative, rounded to float32.
  No number of samples gives a client's values. Widened by `0.5 + Thickness / 2` when Thickness is
  above 0 and by nothing at 0 (measured at nine thicknesses). It used to be `Thickness / 2`.

**Not reproduced: the two tangents at a length.** Fitted to a client's answers, the parameter is
0.6597020 where this table gives 0.6597033 in the first segment, and 0.4888408 where it gives
0.4888544 in the second. The first segment's client parameter is the exact arc length at
`share * GetLength()`, as if a client inverted the exact length, not the chords. The second segment
is off by the same 1.35e-5 under every inversion tried: chord or lerp, Newton steps, Gauss-Legendre
and Simpson partial lengths, resampled length-to-t tables. A client's arc-length inversion is
something else, not yet worked out. Positions at a length still pass, because a scale tolerance of
1e-6 is 1.3e-4 pixels.

**A path without a GuiBase2d for a parent** (measured in Studio): with no parent, a Folder for one,
or the path itself destroyed, every curve method raises `Attempting to use Path2D with invalid
parent`. The text is bare, with no position in front, unlike landmine 43's errors. The exception is a
path that was asked something while it had a valid parent. It keeps that curve, a later resize of the
parent notwithstanding, and goes on answering from it after `Destroy` or `Parent = nil`. Positions
then come back as pixels in the offset, which a UDim2 truncates toward zero, with scale 0. The kept
curve is thrown away by `SetControlPoints`, `RemoveControlPoint` and any property write (Thickness was
measured). `InsertControlPoint` and `UpdateControlPoint` raise without a valid parent and change
nothing. `GetControlPoints` never raises, and a clone keeps no curve.

## The JSON encoder is a fingerprint

`HttpService:JSONEncode` is not only a way to send a table to a server. A protected script
handed it `{{}, nil, nil, 0/0, 1, 2, 3}` — a table with holes and a NaN, which nobody sends
anywhere — turned the result into a buffer and read bytes out of it. The encoder's output
*is* the measurement, so every rule below was read off a real client rather than reasoned
about, and the emulator now answers the same 55 bytes for that table:
`[[],null,null,{"m":null,"t":"numeric","v":"nan"},1,2,3]`.

| What | A real client, measured |
|---|---|
| A table with `#t > 0` | An array of exactly `1..#t`. A hole is `null`, and any other key is dropped: `{1, 2, x = "y"}` is `[1,2]`, `{[1]=1,[3]=3}` is `[1]` |
| A table with `#t == 0` | An object, with numeric keys cast to 64-bit integers (`[1.5]` becomes `"1"`, an infinite key becomes `"-9223372036854775808"`) |
| An empty table | `[]` |
| `inf`, `-inf`, `NaN` | `{"m":null,"t":"numeric","v":"inf"}`, and `"-inf"` / `"nan"` — lower case, whatever the announcement of the change wrote |
| An Instance, a function, a thread | `null`, not a refusal |
| Numbers | ECMAScript's own formatting: `1e21` rather than `1E+21`, `1e-7` rather than `1E-07`, everything between written out in full, `-0` kept |
| Strings | UTF-8 straight through, with only `\" \\ \b \t \n \f \r` and `\u00XX` in upper case. `/`, `<`, `&` and `'` are not escaped |
| Invalid UTF-8 | "Can't convert to JSON" |
| A cycle | "tables cannot be cyclic". A table reached twice is fine: `{t, t}` is `[[],[]]` |
| 301 nested tables | "Max lua stack size reached". 300 encode |
| A boolean key | "Invalid table key type used" |

The tagged object for non-finite numbers replaced plain `null` in March 2026, which is why
an emulator written against older behaviour gets this wrong in the direction that matters:
it refuses a value a real client encodes.

`JSONDecode` reads the tag back. A `"m"` that is present and null commits the object to
being one: `{"m":null}` is "Unknown engine type", `{"m":null,"t":"numeric","v":"NaN"}` is
"Unknown numeric value" because the casing is wrong, and extra keys alongside a valid tag
are ignored. An `"m"` that is present and *not* null is an ordinary object again. That
means some innocent-looking JSON from a web API is refused — which is a real client's
behaviour, not this emulator's invention.

A buffer is a tagged object too. `JSONDecode` reads `{"m":null,"t":"buffer","base64":"..."}`
and `{"m":null,"t":"buffer","zbase64":"..."}`, the second holding a zstd frame behind the
base64 (decompressed with ZstdSharp, and refused past `buffer.create`'s 1 GiB ceiling rather
than trusting the frame's declared size). An anti-tamper payload hands it exactly that node,
twice, and both now decode. Every malformed node - neither field, bad base64, a frame that
does not decode - answers "invalid buffer node", the real client's message for one it cannot
read; whether it words those cases differently is **unmeasured**.

`JSONEncode` compresses a buffer with **zstd level 1, no checksum**, and writes `"zbase64"`
only when that base64 is **strictly shorter** than the plain one. Both halves were measured in
Studio. Level 1 reproduced all 43 samples byte for byte, from 19 bytes to 140 KB. Levels 2, 3,
4 and 9 diverge past 300 bytes, and -1 diverges from the start. Eighteen zero bytes come out
the same length both ways and stay `"base64"`, and nineteen switch. Random bytes never switch,
even at 8 KB. The output can stay byte-identical only while ZstdSharp's level 1 matches
Roblox's zstd, so a bump of either can break it.

## ContentProvider loads images and nothing else

`PreloadAsync`'s shape is measured: which properties an instance contributes, one callback per
occurrence, the cast errors, and that an error in the callback stops nothing. What differs:

- **Only images and local audio files load.** An animation, a mesh, a video or a sound with an
  asset id reports `Failure` (unless a Sound in the game has fetched it), where a
  real client loads it and reports `Success`. That is the true answer about this client, and
  it is said in the console and in Emulation Notes, but a script that checks for `Success` on
  one of those will take its failure path here.
- **An asset id succeeds on Roblox's public thumbnail**, because a script's preload never
  sends the Open Cloud key (see [security](security.md)). The thumbnail proves the asset
  exists and is an image, which is all a script can observe, but an id that has no thumbnail
  fails here.
- **A failed id reads `Failure` afterwards.** In Studio, an id that failed in `PreloadAsync`
  read `Loading` from `GetAssetFetchStatus` from then on, apparently because the engine keeps
  retrying it. That was not copied: `Loading` forever would leave a script polling the status
  waiting for ever.
- **`AssetFetchFailed` never fires.** It connects, but in Studio it did not fire for a failed
  id either, so when it does fire is unmeasured.
- **Sky's default faces fail**, because they are `.tex` files that the image loader cannot read.
  A real client loads them.

### LuaLynx 13.5, and group-owned games

LuaLynx reads the place and the player at start and raises "LuaLynx: environment tamper" on any
mismatch. It needs `PlaceId`, `GameId` and `CreatorId` to be non-zero, so it does not run with no
place set. Two of its checks found real faults here, both fixed: the place's creator was not
saved with the settings, so `game.CreatorId` was 0 after a restart, and
`Players:GetPlayerByUserId` was not built.

It also requires `GetProductInfo(game.PlaceId).Creator.Id == game.CreatorId`. That holds for a
place owned by a user. For a group, Roblox
[announced](https://devforum.roblox.com/t/4666671) that the engine returns 0 from 6 July 2026, so
the check cannot pass in a real client either, and this emulator does not make it pass. That is
from the announcement; it has not been measured in a client. The check is skipped when the
request fails, so with HTTP off the script runs under a group's place too.

### Spaoy fuscator 1.5.0, and the engine as a key

Its decryption key is built from what about forty engine calls answer: BLAKE3 and Zstandard
from EncodingService, curve interpolation, Path2D arc lengths, a raycast against a turned wedge,
`type` of a Vector3, a part's mass by material, whether a read-only property can be written. One
wrong answer and every string after it decodes to noise, which it reports as somebody reading
its source. It runs to the end here now, with nothing in the emulator written for it.
It uses `loadstring`, which is off until it is turned on in Settings.

No Studio was open for that round, so these come from the creator documentation, published test
vectors and what the script expects, and **not** from a measurement:

- A shape that only touches a query's volume counts as overlapping it.
- The CornerWedgePart's high corner is taken to be at +X, +Y, -Z.
- The wording of the errors: "is a read-only property", "is not a supported attribute type", an
  out-of-range Path2D index (a warning, not an error), `Vector3.X is read-only`.
- `JSONDecode` refuses a trailing comma and a comment. Only the comma was asked for.
- An EnumItem is accepted as an attribute, though the documentation's list leaves it out.
- `Color3`, `UDim` and the keypoints still hold doubles where Roblox holds 32-bit floats;
  `Vector3` and `NumberRange` are single precision.

### Path2D:GetSegmentCount

Roblox's API dump gives it no parameters and an `int`, and restricts it to
`RobloxScriptSecurity`; the creator documentation does not mention it. Here it counts the cubic
curves: one fewer than the control points, one each when `Closed` is set with three points or
more, and 0 below two points. That is a reading of the name and **not** a measurement: the
engine could instead count the straight pieces it draws a curve with. Studio's command bar
probably cannot settle it, because it lacks that security level. An ordinary script is refused
it, here as in a real client; an executor's identity 8 may call it.

## Sound, measured

In a Studio 0.751 playtest, client side, muted, with the sounds Roblox ships.

- A sound is loaded only while it is in the game. Local files load at once: `IsLoaded` is true on
  the line after `Parent` is set. Leaving the game unloads it and keeps `Playing` and the position.
- One that is not loaded still plays: `Playing` is true, `Played` fires, `TimePosition` stays 0.
- `Play` starts from the last `TimePosition` a script set. `Stop` resets that to 0; reaching the
  end does not. `Play` on a playing sound jumps back and fires only `Changed`.
- `Stop` on a sound that is paused or stopped does nothing, not even to its position.
- Writing `Playing` raises `Changed` and none of the playback events. Those events fire only in the
  game, with the `SoundId`; `Changed` fires anywhere.
- Reaching the end raises `Ended` and **no** `Changed`, though `Playing` and `TimePosition` changed.
- `DidLoop` counts from 1 again after `Stop`.
- `PlaybackSpeed` is held to 0..20 and `Volume` to 0..10. NaN is ignored.
- `Play` and `play` are different functions. A call with a dot says
  `Expected ':' not '.' calling member function Play`.

`TimeLength` is read from the file and matches Studio to the microsecond for ten of the eleven
sounds in `content/sounds`. For `ouch.ogg` Studio gives `oof.ogg`'s length, 0.332290, though the
file is 0.448979 long; the emulator gives the file's. The order in which one call's events reach
their handlers can differ here when they are different events, because the dispatcher takes one
signal at a time. What `PlayOnRemove` and `PlayLocalSound` sound like was not checked; only that the
latter leaves `Playing` false.

## Thread identity, measured

Read in Studio 0.751 on 2026-12-30 from a LocalScript, which runs at identity 2, and from Studio's
assistant, which runs at 10. [How it behaves here](api.md#thread-identity) follows these.

| What | At identity 2 |
|---|---|
| A restricted property | `The current thread cannot read 'DataCost' (lacking capability LocalUser)`; `write` for a write, before the value's type is looked at |
| A restricted method | Reads as a function. Calling it is what fails, before its arguments are looked at: `cannot call 'GetDebugId' (lacking capability Plugin)` |
| A restricted event | Indexes as a signal. `cannot connect 'PlayerChatted' (lacking capability LocalUser)`, for `Once` too |
| A restricted callback | `cannot assign 'SendCoreUiNotification' (lacking capability RobloxScript)` |
| `Player.Name`, `Player.UserId` | `cannot set 'Player's name'` and `'Player's ID'`, `(lacking capability WritePlayer)` |
| `RobloxSecurity` | Reported as `RobloxEngine` |
| `Script.Source` | Security `None` in the dump, and still refused: `lacking capability PluginOrOpenCloud`, which is in the dump's separate capability list |
| `game:GetService("CoreGui")` | nil, as sUNC's page shows, and so by every other route |
| A held reference to something since moved into CoreGui | `typeof` and `==` work; all else, `tostring` included, raises `cannot access 'Instance' (lacking capability Plugin)` |

None of these errors carries a script position. At 10, `Plugin`, `LocalUser` and
`PluginOrOpenCloud` members worked and `RobloxScript`, `RobloxEngine`, `WritePlayer` and
`NotAccessible` ones did not. A new thread, coroutine or handler had its creator's capabilities.

**Not measured:**

- **Which capabilities the other eleven identities have.** That is
  [Pseudoreality/Roblox-Identities](https://github.com/Pseudoreality/Roblox-Identities)' table. The
  two columns that were measured agree with it.
- **`Wait` on a restricted event** is refused as `Connect` is.
- **Four hidden services** (CoreScriptSyncService, LinkingService, RobloxPluginGuiService,
  ScriptRegistrationService) are nil at 2, but nobody asked at 10. They are taken to need
  RobloxScript. A sweep of every service to complete the list crashed Studio, so a service that is
  not on it may be hidden in a real client and visible here.
- **What an executor adds to this.** A real one may hand out `gethui()` or an instance from
  `getinstances()` whatever the identity. Here they follow the same rule as everything else.
- **`InternalTest`, `RemoteCommand` and `Assistant`** are not enforced. The table marks them as
  conditional, so a member needing only one of those is never refused.
- A real client also prints a console warning when `game.CoreGui` answers nil. This does not.

## Three things a real client answers differently, measured

An anti-tamper payload reads all three in one pass and mixes the answers into a key, so
each was a fingerprint rather than a detail. All three are now right.

- **The name a new instance starts with is not always its class name.** A real client gives
  `Instance.new("WedgePart")` the name "Wedge", an `IntValue` or an `ObjectValue` "Value", a
  `Hint` "Message", a `TrussPart` "Truss", a `BindableFunction` "Function", a `BodyColors`
  "Body Colors", and a long tail of classes with no registered name at all answer
  "Instance". The reflection database cannot say: rbx-dom records no default for `Name`,
  because Roblox does not expose one as a property default. So every creatable class the
  database lists was passed to `Instance.new` in a real client and its name compared with
  its class name; the 84 that differ are in `DefaultInstanceNames.cs`.
- **A string property ends at its first NUL.** `part.Name = "Kc\0it"` reads back as "Kc",
  two bytes, and the same holds for `Text`, a value object's `Value` and `Decal.Texture` -
  a real client puts them through a C string. **Attributes do not**:
  `SetAttribute("k", "a\0b")` keeps all three bytes, which is why the cut is on the
  property path and not in the bridge's value capture, which attributes share.
- **GUI that is not on screen is still sized.** This emulator used to answer `0, 0` for an
  unparented `GuiObject`, on the reasoning that an unparented GUI is not shown. Measured, a
  real client sizes it anyway: a 300x150 Frame with a `UISizeConstraint` of 200x120 and a
  2:1 `UIAspectRatioConstraint` answers 200x100 off screen exactly as it would on it, and
  the same holds under a Folder, with `AutomaticSize`, and for a `UIListLayout`'s children.
  Two details are measured rather than assumed: a detached root's own `AbsolutePosition` is
  `0, 0` whatever its `Position` and `AnchorPoint` say, while its children position
  normally from there; and a `ScreenGui` reports the viewport's size wherever it is -
  unparented, under StarterGui, under Workspace - so a child of scale 1 fills it. A
  detached `BillboardGui` really is `0, 0`, because its size comes from the world.

A fourth, found by running the line after those three, is fixed as well: **`PivotTo` and
`GetPivot` were missing**, so a payload reaching for a real `PVInstance` method got "not a
valid member" - a typo's error for something that exists. They are implemented, and with
them the properties that are views on a part's CFrame. `Position` had been answering nil,
and a comment called that "the honest answer rather than a made-up zero"; it was not, because
the answer was in the CFrame all along, which is why the reflection database records no
default for it. Measured: `GetPivot` is `CFrame * PivotOffset`; `PivotTo(target)` therefore
leaves a part with a PivotOffset of (0, 10, 0) and a CFrame at (4, 5, 6) sitting at
(20, -10, 0) for a target of (20, 0, 0); the move carries every descendant part; a model with
no `PrimaryPart` pivots about the centre of its bounding box, which is (2.5, 0, 0) and not
(2, 0, 0) once one part is wider than the other; and a part that moves raises `Changed` five
times, for CFrame, Position, AssemblyCenterOfMass, Orientation and Rotation. `Orientation` is
the Y-X-Z Euler and `Rotation` the legacy X-Y-Z, which differ for the same matrix:
(17.19, 40.11, -22.92) against (22.02, 37.98, -36.90).

One part of that is **not** matched and reports itself: a model with no `PrimaryPart` and a
*rotated* part in it. A real client answers (3.555, 0, 1.591) for a 10-stud part turned 45
degrees beside a 1-stud part at (10, 0, 0); the centre of an axis-aligned box of the rotated
extents is (3.306, 0, 0), so the box a real client uses there is itself oriented. Working out
by what was not attempted, and guessing would be worse than saying so.

One divergence found in the same pass is partly closed: a real client refuses `Instance.new` for
25 classes the database calls creatable. Measured at **plugin
identity** (Studio's command bar), they are:

- **Lacking the `RobloxScript` capability:** AnimationBinding, AvatarAbilityRules,
  Breakpoint, CustomFaceControls, ExplorerFilter, Noise, RTAnimationTracker, RelativeGui,
  StateMachineDefinition, StudioAttachment, StudioCallout, TrackerStreamAnimation and
  VideoDeviceInput.
- **Lacking the `InternalTest` capability:** CustomLog, FollowRotationBoneBehavior,
  FollowTwistBoneBehavior, NavigationGenerator, NavigationLink, NavigationMeshConfiguration,
  NavigationModifier and RealtimeMedia.
- **Lacking the `WritePlayer` capability:** Player.
- **Their own messages:** AuroraScript ("This type can not be instantiated"),
  InternalSyncItem ("Internal Permission is required for this feature.") and
  ParabolaAdornment ("may only be instantiated by CoreScripts at this time").

The `RobloxScript` and `WritePlayer` ones are now refused to a thread without the capability,
which an executor's identity 8 has. The other eleven are still created at any identity:
`InternalTest` is not enforced, and the last three do not say what they depend on.


## A GUI checklist to compare with Studio

The GUI rounds were measured with a checklist script, not kept in the repository, that built one
screen of panels, one per GUI behaviour, each with Roblox's behaviour written on it and live values
underneath. It ran unchanged as a LocalScript in a Studio playtest, so the two could be put side by
side. Its first Studio run found that `Color3:ToHex()` is lowercase in Roblox; the emulator had
returned uppercase, and now matches.

## The GUI round, measured

Everything here was read off a Studio playtest on `Place1` (the GUI built in the Client only),
with the MCP's mouse and keyboard and its screen capture, before the emulator was changed to
match. The MCP's pointer lands about a pixel from where it is sent, which shows in two places
below. Every row is in a test, from `PointerTests`, `GuiLayoutTests`, `GuiSceneTests` or
`ImageAssetsTests`. The window side was then tried by hand against that checklist
(clicking and dragging in the boxes, Shift and the arrows, Ctrl+C, the buttons, the scroll bar,
the drag squares and the pages) and every panel behaved; that check is by eye, so it confirms
behaviour, not the pixel values in the rows.

| What | A real client | The emulator |
|---|---|---|
| A click in a TextBox | The caret goes to the letter boundary nearest the click. A press sets `SelectionStart` to the caret; a release that did not move sets it back to -1 | The same, from the window's own layout of the letters (`TextCaretLocator`) |
| A drag in a TextBox | `CursorPosition` follows the mouse, `SelectionStart` stays at the press | The same |
| Shift with Left, Right, Home, End | `CursorPosition` moves first, then `SelectionStart` is set to where the caret was. Left or Right without Shift collapses a selection to its start or its end; typing replaces it | The same |
| Home and End in a MultiLine box | The ends of the caret's line, not of the text | The same |
| Up and Down | The boundary on the next line nearest the caret's x, no remembered column; nothing on the first or last line | The same, by the drawn lines, so wrapped lines count |
| The selection's look | rgb(110, 160, 245) behind the letters, which turn white | The same |
| A double click | Two clicks 0.30 s apart, the MCP's fastest, selected nothing; `VirtualInputManager` needs RobloxScript, so a faster pair cannot be sent from here | **Not built**: no word selection. A person double-clicking in Studio would settle it |
| `GuiState` | Every GuiObject, a plain Frame too: Idle, Hover, Press while a button pressed on it is held over it (either button), Idle when dragged off and Press on return, Hover after the release, NonInteractable with `Interactable` false | The same, with `Changed` |
| `AutoButtonColor` | The background is drawn at the colour times 0.7 when hovered, (60, 110, 200) as (42, 78, 140), and 30% of the way to white when pressed, (118, 153, 217); the property does not change. An opaque image covers the tinted background | The same; the off-screen render drew (42, 77, 140) and (118, 154, 216) |
| `HoverImage`, `PressedImage` | Replace `Image` in those states | The same |
| A scroll bar's thumb dragged | 50 pixels down a 300-pixel frame on a 1,400-pixel canvas moved it 233.3, the drag times the canvas's room over the thumb's, eased in | The same, with the wheel's ease |
| A press on the track | Nothing, clicked or held 1.5 s | Nothing |
| UIDragDetector, defaults | `DragStart(GetMouseLocation())`, then per move `DragContinue` and *after it* `DragUDim2` and `Position` move by the delta rounded to whole pixels; `DragEnd` | The same |
| Its other modes | Scale: the delta over the parent's size (50/1053, 30/543). TranslateLine: along `DragAxis`. `BoundingUI`: stops at its edge (60 of a 200 drag). Rotate: about the Position point, not the centre (31.1 degrees where the centre would give 90) | The same; Rotate read 31.3 here, the pointer's pixel |
| `Draggable` (deprecated) | `DragBegin(startPosition)`, Position follows the mouse, `DragStopped(x, y)` under the top bar | The same |
| `UIStroke.BorderOffset` | An offset of 6 put a 2-pixel outer line's middle at 7 pixels out | The same |
| Rich text | `<stroke>` outlines its letters; `<mark>` fills behind them at 1 - transparency; `<sc>` draws lower case as capitals at about 0.8 of the size (cap height 14 against 17); `<uc>` capitals | The same |
| A rotated frame with ClipsDescendants | **Does not clip its child** (the checklist's text had said it did, and was wrong) | Does not clip, as before |
| `MaxVisibleGraphemes` | Hides letters without moving the rest | The letters are laid out and drawn transparent |
| A CanvasGroup | Not measurable here: this Studio drew one at GroupTransparency 1 fully opaque, which is its fallback for a GPU that cannot. Documented as one picture, faded | Faded as one layer; `GroupColor3` other than white is listed as not drawn |
| UIListLayout flex, 400 pixels, padding 6 | Growing shares the free space by GrowRatio alone: (50, 100, 200) under Fill are 62.7, 112.7, 212.7. Shrinking takes the overflow in proportion to size times ShrinkRatio, down to 0. SpaceBetween, Around and Evenly replace the padding with the space left, unless an item grew into it. Each wrapped line flexes alone. Cross Fill and Stretch take the line's thickness | The same, eleven cases in one test |
| UIPageLayout | Pages side by side; the first showing; Circular puts the last before the first. `CurrentPage` changes at the call; one offset eases (Back, Out) over TweenTime. PageEnter new, PageLeave old, PageEnter for pages the overshoot brings in, Stopped, PageLeave for those | The same. The wheel, touch and gamepad do not turn pages here, and the layout says so |
| UITableLayout | Each child a row (a column with ColumnMajor), its children cells, each taking its column's widest and its row's tallest; rows as wide as the table; FillEmptySpace grows them in proportion to size | The same |
| `GetUserThumbnailAsync` | `rbxthumb://type=AvatarHeadShot&id=<id>&w=150&h=150`, true, at once; AvatarBust stays, AvatarThumbnail is `Avatar`; strings accepted; any id, a negative one too; "Argument 3 missing or nil" | The same |
| `tostring(UDim2)` | `{0, 150}, {0, 130}` | Now the same; it had been `0, 150, 0, 130`, held in place by four tests |

### Fonts, by how much

Text is measured in the nearest installed font. `TextBounds` of "The quick brown fox jumps
0123", Studio against the window:

| Font | 14 | 24 | 40 |
|---|---|---|---|
| SourceSans (Segoe UI here) | 160 / 151 | 266 / 259 | 437 / 432 |
| Gotham (Segoe UI here) | 196 / 151 | 328 / 259 | 537 / 432 |
| GothamBold | 207 / 162 | 344 / 278 | 565 / 463 |
| Arial | 188 / 176 | 313 / 301 | 513 / 501 |
| Code | 215 / 198 | 358 / 339 | 586 / 564 |
| Roboto (Segoe UI here) | 185 / 151 | 309 / 259 | 506 / 432 |
| Merriweather | 189 / 178 | 316 / 305 | 517 / 508 |

So Arial, Code and Merriweather are within 2 to 8%, SourceSans within 6%, and Gotham, its bold
and Roboto 15 to 23% narrow, which moves wrapping. Heights agree. Wrapped text had a real
difference besides: its width was the width it wrapped to, where Studio reports the widest
line without the space it broke at (134 in a 150-pixel label); that is fixed. Studio measures a
font as a fallback until it loads, so a probe there must wait (the first 14-pixel rows all read
160).

## The wheel on a ScrollingFrame, measured

Measured in a Studio playtest (0.751), with the wheel and the pointer driven by the Studio
MCP, on a 300-pixel `ScrollingFrame` holding a 200 by 150 one at its corner:

| What | A real client |
|---|---|
| One notch | 100 pixels, in a 150- and a 300-pixel frame alike |
| Its animation | About 0.23 s, about 35 `CanvasPosition` changes; the emulator fits a cubic ease-out, which is close, not exact |
| Which frame | The nearest with `ScrollingEnabled` that can still move. At its end, or disabled, the next one out takes it |
| A plain `Frame` over a scroller | Blocks nothing |
| The ends | Clamped. No elastic overshoot for the wheel, with `ElasticBehavior` at its default |
| Axis | Y; X for an X-only frame, and for an XY frame whose canvas is only wider. A horizontal bar left 13 pixels of Y room under a 300-pixel canvas, and the wheel still went sideways |
| `gameProcessedEvent` | True over an enabled ScrollingFrame, even one that cannot move, with `Active` false. False over a plain frame and over disabled scrollers |
| `CanvasPosition` | Not yet changed when `UserInputService.InputChanged` runs |

The emulator does all of that. **What did not settle is which GUI objects get their own
`InputChanged` for the wheel.** Over nine notches the frame that scrolled heard it in four and
not in two, and those two were the session's first notches; disabled scrollers heard nothing,
and neither did a plain frame lying on top of a scroller. Hover state is the likely variable,
which would explain the first two, and the MCP's pointer is not a reliable way to control it. The emulator keeps its
existing rule, every object the input reaches. Nested frames, `ScrollingEnabled` and the axis
are covered by `PointerTests.TheWheelScrollsTheNearestScrollingFrameThatCanMove`.

Not measured: a notch during an animation (the emulator adds it to where the first was going),
`ElasticBehavior.Always`, and whether a script setting `CanvasPosition` mid-scroll stops the
animation (the emulator stops it).

## Undefined globals are reported by name

Reading a global that does not exist is legal Lua: the read answers `nil` and says
nothing, and the script dies a line later on `attempt to index nil with 'new'`. That
message names the *member* and never the global, and in a minified chunk — which is most
of what gets downloaded — it reports line 1 for the whole file. On the scripts this tool
exists to read, it said nothing at all.

So the emulator writes a note the first time a run reads a global it does not define:

```
[emulator] script read the global 'syn' at Script:12, which this emulator does not define
```

It is a **note, not an error**, because an undefined global is not one — feature detection
(`if syn then`) reads globals that are absent on purpose and is reported the same way. The
read still answers `nil`; nothing about the script's behaviour changes. Each name is
reported once per run, and again on the next run, because the point is to diagnose the run
in front of you.

**The place is part of the note.** The name alone was not enough the first time a script
reached for a global nobody recognised: `scratch`, read once from a 731 KB obfuscated
bootstrapper, named nothing a reader could act on and sent the investigation off twice over -
first guessing what the global was for, then defining it to find out, which made it truthy,
changed which branch the script took and broke a run that had been fine. The source and line
come from `lh_getinfo`, which reads the call info natively and runs none of the script's code,
so it cannot raise - the requirement for anything reached from that `__index` (landmine 13).
Where no Luau frame is on the stack, because the read came from inside another host function,
the note says the name alone rather than naming the wrong place.

The mechanism is the shared environment table's `__index`, which is a host function rather
than the globals table itself, and `getrawmetatable(getgenv()).__index` is a function here
for that reason.

The table also carries a `__newindex`, which rawsets and reports the write to the
[Environment Log](api.md#the-environment-log). It leaves the write itself exactly as it
was — Lua only consults `__newindex` when the key is absent, so an existing global is
assigned without it — but it is a second place where this metatable differs from a real
executor's, where both metafields are absent. A script that inspects
`getrawmetatable(getgenv())` sees both.

## A run that ends quietly says how much it waited

A script can run for minutes, print nothing, request nothing, build nothing and raise
nothing, and then end only because Stop was pressed. Two very different things look like
that: a poll loop turning over on a condition that never comes true, and a run parked
somewhere that never reaches a wait at all. Nothing in the console separated them.

So a stopped or timed-out run reports a count beside its duration:

```
[warn] script stopped after 53,785 ms and 2,100 waits
[warn] script stopped after 53,785 ms and no waits
```

It counts every time the run let time pass - `task.wait`, and a block on a signal. A
completed run does not report it, because a run that finished on its own is not the case
anyone is trying to read.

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
for these APIs. **Every entry in its index but one is answered** — most
implemented, the rest a *deliberate refusal* rather than something unbuilt. Each refusal
raises an error naming its reason, because for each of them there is no answer a script
could have been handed.

- **`WebSocket.connect` is missing, with no refusal.** It is the one entry nobody answered: a script
  gets "attempt to index nil with 'connect'", and the console names the undefined global.
- **`dofile` is absent** by deliberate choice: loading and calling in one step is the thing
  the `loadstring` gate exists to make deliberate, and sUNC does not document it.
  `loadfile` is present behind that same gate.
- **`getcallbackvalue` raises for a name that is not a callback of the class.** sUNC's page does
  not say what happens there, and `nil` would read as a callback nobody set. What a callback
  member does was measured in Studio: reading one always raises, even when it is set or a child
  has its name; `Changed` does not fire; `Clone` leaves it behind; and any value can be assigned, so
  a callable table works and a number fails only when `Invoke` calls it. Of the 21 callbacks in
  the API dump, only `BindableFunction.OnInvoke` is ever called here.
- **`replicatesignal` refuses**, because there is no server for a replicated signal to
  reach and nothing to answer it. Firing the connections locally is `firesignal`.
- **`getcustomasset` returns a content id that only images and sounds use.** A real executor copies the
  file into Roblox's content folder; this one keeps a copy of the bytes in memory and the image
  loader answers `rbxasset://customassets/...` from it, so an ImageLabel shows it and a Sound plays it. Nothing
  here draws meshes, so a `MeshId` set to one is inert.
- **Sound by asset id needs the user's Open Cloud key**, and what a key may fetch is Roblox's
  decision. A run waits for a download only if the sound should be heard or its `Loaded` is
  listened to. The window decodes OGG before it plays it, about 1.5 s for each 100 s of audio, so a
  long track starts late and may lose its end; `TimePosition` does not wait. FLAC and OGG Opus are
  timed but not heard, distance and
  `RollOffMode` do not change the volume, `SoundEffect`s do nothing, volume above 1 is heard as 1,
  and `PlaybackLoudness` is always 0. Between runs nothing raises `Ended` or `DidLoop`.
- **The script APIs other than `getscripts`, `getloadedmodules` and `getscriptfromthread`
  refuse rather than answer**, because nothing here runs a Roblox script or holds its
  bytecode. Each names that reason at the call. `getscriptfromthread` is not among them: nil
  is not a stub there but the right answer, since sUNC specifies nil for a thread belonging
  to the executor and every thread here is one.
- **`require` with an asset id or a path string refuses.** An asset id asks Roblox to
  download and insert a model, and nothing here delivers assets; the path string form
  resolves through Luau's require-by-string rules, and this emulator has neither a script
  hierarchy on disk nor an alias map to resolve one against. Requiring the ModuleScript
  itself is [fully supported](api.md#require).
- **Three of the thread capabilities are not enforced**, and the list of hidden services may be
  incomplete — see [Thread identity, measured](#thread-identity-measured).
- **GUIs take the keyboard only into a focused text box**, and a double click does not select a
  word (see the table above for why it is not settled). UIDragDetector's Scriptable style moves
  nothing, because the functions `SetDragStyleFunction` takes are not run, and UIPageLayout does
  not turn for the wheel, touch or a gamepad. `UIListLayout.HorizontalPadding` and
  `VerticalPadding` are not used. ViewportFrame and VideoFrame are labelled boxes: nothing here
  draws 3D or video. Without an Open Cloud key images are Roblox's thumbnails. Text is measured in the nearest installed font, so its width is not quite
  Roblox's. [GUI layout](api.md#gui-layout) and [Viewport](api.md#viewport) list what
  is worked out, what is drawn and what is not.
- **Most services are objects without members.** Every service Roblox defines resolves,
  with the right class, ancestry and parent, but only some have
  members wired on. On the rest, a member Roblox's API dump lists raises an error saying
  it is not implemented, and a name it does not list is the typo error.
  [Roblox object model](api.md#roblox-object-model) lists the ones that work.
- **A real member that is not built says so**, on every class, from the API dump. Two
  things about that are worth knowing: reading a `NotScriptable` member is assumed to be the typo error, as
  `setscriptable`'s comment records; and where the thread's identity is too low for the member, the
  capability error comes first, as in a real client.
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
- **The spatial queries know parts, and nothing moves.** `Raycast`, `Spherecast`, `Blockcast`,
  `Shapecast`, the `GetPartBounds...` pair, `GetPartsInPart` and `FindPartOnRay` work against
  blocks, balls, cylinders and both wedges. A MeshPart, a union or a truss is its bounding box,
  which the console says, and its `Mass` is refused. There is no terrain and no physics step.
  `RaycastParams.CollisionGroup` is ignored and said to be; `SizeGradient` is refused.
  `ArePartsTouchingOthers` and the `Region3` queries are not implemented.
- **`Drawing` starts from this emulator's defaults.** sUNC lists the properties and gives a
  starting value for `Visible` only. The four `Drawing.Fonts` are the nearest installed ones.

Each of these raises an error naming the reason rather than returning a stub, so a
script that reaches for one fails at that line instead of somewhere later.
