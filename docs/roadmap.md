# Roadmap

> **Nothing in this section is implemented.** Every box below is unchecked, and will stay
> unchecked until the thing works and has tests. It is a plan, not a feature list — read
> [the API reference](api.md) and [Not implemented](fidelity.md#not-implemented) for what is
> actually true today.

## The GUI viewport

A script that builds a `ScreenGui` currently runs to completion and displays nothing. The
instances all exist and their properties round-trip; there is simply no renderer. This is
the largest item here and the one that would change the app most.

- [ ] **Layout pass** — resolve `UDim2` scale+offset against the parent rect, apply
      `AnchorPoint`, sort by `ZIndex`, produce absolute rects as a tree walk.
- [ ] **Real `AbsolutePosition` / `AbsoluteSize`** — today these fall through to the
      reflection database's default, so a script reading them gets a plausible-looking
      zero. That is the one stub currently in the object model, and the layout pass is
      what removes it.
- [ ] **WPF canvas renderer** — frames, borders, `UICorner`, background and border
      transparency, clipping, draw order. Snapshot the instance graph on the VM thread
      rather than binding WPF to it.
- [ ] **Text** — `TextLabel`, `TextButton`, `TextBox`, with `TextXAlignment`,
      `TextWrapped`, `TextScaled`, `RichText`. Roblox's own fonts are not present, so
      metrics will be an approximation against a substitute face and should say so.
- [ ] **`TextService:GetTextSize`** and `TextBounds`, measured by the same code that
      draws, so the two cannot disagree.
- [ ] **`UI*` layout and constraint objects** — `UIListLayout`, `UIGridLayout`,
      `UIPadding`, `UIAspectRatioConstraint`, `UISizeConstraint`, `UITextSizeConstraint`,
      and `AutomaticSize`.
- [ ] **Hit-testing** — hover and click in the viewport feeding the *existing* pooled
      `InputObject` path, so `MouseButton1Click`, `MouseEnter` and `InputBegan` fire for
      real rather than through a second input system.
- [ ] **`ScreenGui` properties** that change layout — `IgnoreGuiInset`, `DisplayOrder`,
      `ScreenInsets`, `SafeAreaCompatibility`.

## Asset and image resolution

Endpoint behaviour below was measured against live Roblox, not assumed. The summary: `rbxasset://` can be served exactly from a local install,
`rbxassetid://` only approximately without credentials.

- [ ] **`rbxasset://` from a local Roblox install** — `Versions\<version>\content\` ships
      the full texture tree, including the stock UI art GUIs lean on. A path join, no
      network, no credential, and the actual bitmap rather than a re-render. An optional
      Settings field for the install path.
- [ ] **`rbxassetid://` via the thumbnail batch API** — `POST thumbnails.roblox.com/v1/batch`
      works unauthenticated and resolves many ids at once. Caveats to carry: the returned
      CDN URLs are time-limited so the *bytes* get cached, the size requested is not always
      the size returned, and the render is letterboxed inside its canvas.
- [ ] **Disk cache** under `%LOCALAPPDATA%\ExecutorEmulator\assets\`, keyed by id and size.
- [ ] **Asset fetches routed through the HTTP Inspector**, so resolving an image is as
      visible as any other request the emulator makes on a script's behalf.
- [ ] **Labelled placeholders** for assets that are private, blocked, moderated or
      unresolvable — naming the reason, never silently drawing nothing.
- [ ] **Optional Open Cloud API key** for original, unprocessed bitmaps. Blank and off by
      default. A scoped API key is not a session cookie and cannot log in as the user, but
      it is still the user's credential and stays opt-in.

## Services and the object model

- [ ] **`Instance.new` should refuse a class Roblox does not define**, one it tags
      `NotCreatable`, an abstract class, and a service. All four currently succeed. The
      database already carries what is needed; this is held back deliberately because it
      turns silent success into a hard error.
- [ ] **Value types are more lenient than Roblox documents.** Reading a member that does not
      exist gives nil on `Vector3`, `Vector2`, `CFrame`, `Color3` and `UDim2`, fields
      documented as read-only can be written, and `EnumItem.EnumType` is the enum's name
      rather than the enum.
- [ ] **`Part.BrickColor` and `Part.Color` are not linked** when a script sets one of them.

## Smaller known gaps

- [ ] **`LuauVm._loadedChunks` grows without bound** — every loadstring chunk name is
      retained because `isexecutorclosure` answers from that set. Bounded in practice by
      the script timeout. Capping it would make `isexecutorclosure` answer wrongly, which
      is worse, so it needs a better idea rather than a cap.
- [ ] **`restorefunction` cannot restore a C closure** allocated with more than one upvalue
      slot. It refuses with a reason; host functions have exactly one, so the common case
      works.
- [ ] **Drawing library** — depends on the viewport above. Even with a renderer the
      objection that there is nothing to draw over still stands, so this stays a question
      rather than a commitment. The group now *refuses by name* rather than being absent,
      which is a different thing from being implemented: see
      [Not implemented](fidelity.md#not-implemented).

## Decisions still open

These are behaviour questions, not missing code. Each is cheap once decided and wrong if
guessed.

- [ ] Should `CollectionService.GetInstanceAddedSignal` also fire when an already-tagged
      instance is parented into the DataModel? It currently fires on the tag changing, and
      says so.
- [ ] Should a tween accept boolean and `EnumItem` goals? Roblox lists them as tweenable
      and snaps rather than interpolating; this currently raises at `Create`.
- [ ] Should `getscriptfromthread` return `nil` for every thread — which is what sUNC
      specifies for executor threads, and every thread here is one — rather than refusing?
