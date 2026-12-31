# Roadmap

> **An unchecked box is not implemented.** A box is ticked when the thing works and has
> tests. This is a plan, not a feature list — read
> [the API reference](api.md) and [Not implemented](fidelity.md#not-implemented) for what is
> actually true today.

## Ideas from LeakD Env Logger

The user's plan for a new environment log, a fetcher and suppose rounds is in
[leakd-plan.md](leakd-plan.md), with the licence question that decides what may be ported.

- [ ] **Suppose rounds**: rerun a script with what it looked for and did not find made up. Chosen next.
- [ ] **A fetcher** that keeps every downloaded and loaded file, behind our per-host prompts.
- [x] **A new environment log** on the existing tracer, in LeakD's style: the Lines view, JSON Lines,
  thread numbers, HTTP outcomes, START and END, decoded strings and folding.
- [ ] **A side-by-side harness** comparing our log with LeakD's, to close loader and obfuscator gaps.

## The GUI viewport

A script's `ScreenGui` is laid out and drawn in the Viewport tab, images included.
It takes the mouse, the wheel scrolls and bars drag, objects drag, buttons react, and a focused
text box can be typed in and selected in.

- [x] **Layout pass** — resolve `UDim2` scale+offset against the parent rect, apply
      `AnchorPoint`, produce absolute rects as a tree walk. `ZIndex` decides draw order and
      nothing else, so it belongs to the renderer.
- [x] **Real `AbsolutePosition` / `AbsoluteSize`** — see [GUI layout](api.md#gui-layout).
- [x] **WPF canvas renderer** — see [Viewport](api.md#viewport).
- [x] **Text** — `TextLabel`, `TextButton`, `TextBox`. Roblox's own fonts are not present, so
      the nearest installed face stands in.
- [x] **`TextService:GetTextSize`** and `TextBounds`, measured by the same code that
      draws, so the two cannot disagree.
- [x] **`UI*` layout and constraint objects** — `UIListLayout`, `UIGridLayout`,
      `UIPadding`, `UIScale`, `UIAspectRatioConstraint`, `UISizeConstraint`, and
      `AutomaticSize` around child objects and text, with `UITextSizeConstraint`.
- [x] **The rest of them** — flex (`HorizontalFlex`, `VerticalFlex`, `UIFlexItem`),
      `UIPageLayout` with its turns and `UITableLayout`, by rules measured in Studio.
- [ ] **`UIListLayout.HorizontalPadding` / `VerticalPadding`**, and a `UIPageLayout` turned by
      the wheel, touch or a gamepad. Both are named as gaps today.
- [x] **Hit-testing** — hover and click in the viewport, through the same path as
      `VirtualInputManager`. See [The mouse](api.md#the-mouse).
- [x] **The wheel on a `ScrollingFrame`**, measured in a playtest. See [The mouse](api.md#the-mouse).
- [x] **What else the engine does with the mouse by itself** — dragging a scroll bar,
      `UIDragDetector`, `Draggable`, `GuiState`, `AutoButtonColor`, `HoverImage` and
      `PressedImage`, each measured in Studio.
- [ ] **UIDragDetector's Scriptable style**, which runs the functions `SetDragStyleFunction` and
      `AddConstraintFunction` take.
- [x] **`TextBox` focus and typing**, only while one in the Viewport has the focus. See
      [The keyboard](api.md#the-keyboard).
- [x] **The rest of a text box** — the caret placed where the click lands, a drawn selection
      by drag or Shift, the up and down arrows, Ctrl+C and Ctrl+X.
- [ ] **A double click selecting a word**, once a person has double-clicked in Studio: the MCP
      cannot click fast enough to show it.
- [x] **`ScreenGui` properties** that change layout — `IgnoreGuiInset` and `ScreenInsets`.
- [x] **`DisplayOrder`**, which is draw order.

## Asset and image resolution

Endpoint behaviour below was measured against live Roblox, not assumed. The summary: `rbxasset://` can be served exactly from a local install,
`rbxassetid://` only approximately without credentials.

- [x] **`rbxasset://` from a local Roblox install** — `Versions\<version>\content\` ships
      the full texture tree, including the stock UI art GUIs lean on. A path join, no
      network, no credential, and the actual bitmap rather than a re-render. The newest
      installed version is found by itself; there is no setting for the path.
- [x] **`rbxassetid://` via the thumbnail batch API** — `POST thumbnails.roblox.com/v1/batch`
      works unauthenticated and resolves many ids at once. The returned CDN URLs are
      time-limited, so the *bytes* get cached, and the picture keeps the image's own shape, so
      its size is not the one asked for.
- [x] **Labelled placeholders** for assets that are private, blocked, moderated or
      unresolvable — naming the reason, never silently drawing nothing.
- [x] **A setting for the user's own Open Cloud API key**, encrypted, with a test button. A
      scoped API key is not a session cookie and cannot log in as the user, but it is still
      the user's credential and stays opt-in.
- [x] **Original bitmaps through that key**, falling back to the thumbnail. Roblox does not say
      whether a key can reach an asset its owner did not upload, which is what most GUIs use.
      Three have been drawn in the Viewport that way.
- [x] **`getcustomasset` for images**, from a copy held in memory.

## Services and the object model

- [x] **`Instance.new` refuses a class Roblox does not define and one it tags
      `NotCreatable`**, each naming its own reason. Two cases, not the four this entry
      claimed: the database distinguishes only those, abstract classes carry `NotCreatable`
      already, and refusing on the `Service` tag as well would have been wrong for the eight
      services Roblox leaves creatable — `TestService` and `ProximityPromptService` among
      them. Closing it made `Terrain` unreachable, so `workspace.Terrain` was added, which
      Roblox has.
- [x] **Value types raise on a member they do not have and refuse a write.** Vector3,
      Vector2, CFrame, Color3, UDim, UDim2, Region3 and BrickColor. A stored field is
      refused by the value being frozen, so its message is Luau's own; an alias, a derived
      property or an invented name is named. `EnumItem.EnumType` is the Enum itself.
- [ ] **`Part.BrickColor` and `Part.Color` are not linked** when a script sets one of them.

## What anti-tamper code still catches

Measured in the twenty-ninth round against forty real anti-tamper modules; see
[Fidelity](fidelity.md#where-they-still-catch-this-emulator) for what each costs.

- [x] **The rest of the `debug` library — done, thirty-first round.** `getinfo`,
      `getregistry`, `getmetatable`, `setmetatable`, `isvalidlevel`, `validlevel` and
      `loadmodule` are real; `dumpheap`, `dumpcodesize` and `dumprefs` refuse, each with its
      own reason. Two things this item had wrong, worth not repeating: the ten were not all
      "Roblox's own" — four are documented by executors and none by Roblox, so they belong
      to the executor half — and `getregistry` is not `RobloxScriptSecurity` wanting a
      refusal, it is the registry the global `getreg` already hands out. See
      [Fidelity](fidelity.md#where-they-still-catch-this-emulator).
- [ ] **`next(debug)`'s key order, if it is wanted at all — a decision, not a task.**
      Measured in the thirty-second round: the key *set* now matches a real executor exactly,
      all 27 names, and 16 of the 27 positions agree; Luraph stops at position 14. The order
      follows from the order the keys are inserted, and a search finds an insertion order that
      reproduces the client's sequence exactly for a *fresh* table. It does not transfer as it
      stands, because Luau puts `info` and `traceback` in the `debug` table before this
      emulator adds anything and a rehash re-inserts in node order — so matching it means
      building the table from scratch rather than extending Luau's, which reverses a
      deliberate decision and buys something a Luau bump can take away. **Ask before doing
      it**; the gain is one obfuscator's hard-coded layout.

- [ ] **A bare service's real members should resolve as functions and refuse at the call**,
      the way the remote members already do. `type(VoiceChatService.joinVoice)` is the
      shape that exposes this: a refusal that raises on the *read* cannot be
      feature-detected, however well it names its reason. The obstacle is that the
      reflection database records no methods at all — it is a serialisation database — so
      which members are real cannot be answered from data, and a hand-written list for 350
      services is not the answer either.
- [ ] **`MaterialService` is done**; its two scriptable methods landed in the
      twenty-ninth round. Left bare and named here only because the next service a module
      reaches for is `SoundService`.

## The Environment Log's script view

Three defects, measured against a real Luraph v15.2 payload rather than guessed. All three
are presentation — the events behind them are right — and together they were about a third
of that payload's output by volume. See
[the API reference](api.md#three-known-defects-in-the-script-view).

- [ ] **The prelude's own plumbing is written as if the script called it** — `typeOf(...)`
      and `entropy()` are on the `host` table the prelude is handed, and `__tostring(...)`
      is a value type's metamethod, so a script that called `typeof(x)` sees the emulator's
      internal call rather than its own. Filter them out of the script view.
- [ ] **An `EnumItem` is dumped as a table** instead of written as `Enum.NormalId.Top`. It
      is a prelude table holding `Name`, `Value` and a reference back to its `EnumType`, so
      the capture expands the whole enum and then every sibling's `EnumType` again — one
      item can run to pages. The name is already on the metatable under `__enumName`, and
      reading it is raw, so it breaks no rule in landmine 22. The same hook can write
      `Vector3.new(1, 2, 3)` for a value type, which carries `__type` the same way.
- [ ] **Runs of identical statements are not collapsed** — a fingerprint probing closure
      types in a loop produced about 45 consecutive
      `iscclosure(function(...) end)` / `islclosure(...)` pairs. Collapse a run to one line
      with a count.

Not a defect, and worth not "fixing": the view holds only boundary crossings, so it has no
control flow and will never read like a source file.

## Smaller known gaps

- [x] **A `newcclosure` as a hook's replacement**, and as the function that is hooked.
- [ ] **`WebSocket.connect`**, the one sUNC entry that is neither built nor refused. It needs the same
      HTTP switch, host approval and Inspector record as every other request.
- [x] **`Path2D`'s curve methods**, by parameter and by arc length, and `GetSegmentCount`.
- [ ] **`Path2D` drawn in the Viewport.**
- [x] **The four animation curves**, keys and interpolation.
- [x] **`Sound` playback** of local files and asset ids, OGG included, and `SoundService:PlayLocalSound`.
- [x] **Spatial queries** against parts, and mass from the material.
- [x] **`EncodingService`.**
- [ ] **`TweenService:SmoothDamp`** — a documented formula, Vector3 in and out.
- [ ] **`LuauVm._loadedChunks` grows without bound** — every loadstring chunk name is
      retained because `isexecutorclosure` answers from that set. Bounded in practice by
      the script timeout. Capping it would make `isexecutorclosure` answer wrongly, which
      is worse, so it needs a better idea rather than a cap.
- [x] **`restorefunction` after a hook with fewer upvalues** than the original.
- [x] **Drawing library**, drawn over the GUI in the Viewport.
- [ ] **32-bit storage in `Color3`, `UDim` and the keypoints.**

## Decisions still open

These are behaviour questions, not missing code. Each is cheap once decided and wrong if
guessed.

- [x] `CollectionService.GetInstanceAddedSignal` and `GetInstanceRemovedSignal` now fire on
      a tagged instance entering or leaving the DataModel as well as on the tag changing.
      A move from one parent to another inside the DataModel fires neither, as in Roblox.
- [x] A tween accepts boolean and `EnumItem` goals. Roblox lists both as tweenable and says
      nothing about when they change, so the decision written down is that the property
      holds the goal while the pass is at its goal and the captured start while it is back
      at its start — no guess at a midpoint these types do not have.
- [x] `getscriptfromthread` answers `nil` for any thread, which is what sUNC specifies for
      an executor thread and what every thread here is. It raises only for an argument that
      is not a thread.

Still open:

- [ ] `Rect` and `Vector2int16` are on Roblox's own list of tweenable types and this
      emulator interpolates neither; `Create` refuses them by name. Found while settling
      the boolean and `EnumItem` question, from the `TweenService` YAML.
