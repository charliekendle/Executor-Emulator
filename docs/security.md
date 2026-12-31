# Security model

- Never injects into, attaches to, or communicates with Roblox.
- Never executes a downloaded script automatically. Fetching returns text; running is a
  separate action, and loading a response into the editor says so explicitly.
- **`loadstring` is off by default.** It exists and works, but the setting that enables it
  starts off, and every call is logged to the console whether it is permitted or refused.
  The reasoning: nothing else here is weakened by `loadstring` — a fetch still goes
  through the Inspector and is still recorded — but it collapses "fetch a script" into
  "run a script" in one call, so a pasted loader could be running before anyone read what
  it pulled down. Requiring you to turn it on keeps that a deliberate act. With it off the
  function still exists and raises an error explaining itself, rather than being absent
  and producing "attempt to call a nil value".
- `loadfile` reads only from the workspace and is behind the `loadstring` gate; `dofile`
  is not exposed at all.
- Outbound HTTP is **off by default**, and when on, each host is approved once per
  session. Approvals are never persisted.
- **`gethwid` never identifies this computer.** It returns a random id kept in Settings, where it
  can be replaced, and the console says when a script reads it.
- **`request` sends that id as a header**, as a real executor does: `<name>-Fingerprint` carries
  the same made-up HWID and `<name>-User-Identifier` a second random id beside it. Neither is
  derived from anything real, and both are listed on the exchange in the HTTP Inspector rather
  than added silently at the socket, so you can see a key system collecting them.
- **`setclipboard` does not touch the system clipboard.** The text is shown in the sidebar
  and stays there until you press Copy. **Ctrl+C and Ctrl+X in a script's text box do**, because
  they are your keystrokes copying what you selected, as in any program; the window reads the
  selection from the picture it drew and a script cannot press them, since
  `VirtualInputManager`'s keys never pass through the window. The text is the script's, so it
  is worth reading before you paste it anywhere. This was decided without asking the user and
  is one line to change if the emulated clipboard is wanted instead.
- Filesystem access is confined to the workspace folder. Paths are checked after full
  resolution, so `..`, absolute paths, UNC paths and reserved device names are all
  rejected; directory links are not followed.
- **Your Open Cloud key**, if you save one, is encrypted with Windows' DPAPI for your account,
  so the file is useless to another account or on another PC. It does not protect against a
  program running as you. No script API can reach it, it is sent only to `apis.roblox.com`
  and never across a redirect to another host, and it is not on the recorded exchange.
- **Your script key**, if you save one, is encrypted the same way, in `script-key.bin`. Unlike
  the Open Cloud key it is *meant* for scripts: it is set as `script_key`, `getgenv().Key`,
  `_G.key`, `shared.key` and the other names in Settings before every run, so any script you
  run can read it and send it anywhere it likes, as it could in a real executor. Remove it when
  you run something you do not trust. The environment log hides it as `<script_key>`; the HTTP
  Inspector and the console do not, because they are the record of what was actually sent.
- **A script chooses the images its GUI shows, but not what is requested for them.** It can name a
  file inside the installed Roblox's content folders, a copy `getcustomasset` took of a workspace
  file (held in memory, written nowhere), or a number to ask Roblox about, and nothing else. While the Viewport tab is showing, with HTTP on, such a number is looked up without a
  prompt, using your key if one is saved. The number, size and dimensions are limited.
- **A script can make the emulator download audio with your Open Cloud key**, if you saved one and
  HTTP is on. That was the user's call, as Roblox serves audio no other way. The script chooses an
  asset number and nothing else: the key goes to `apis.roblox.com` only, the file comes only from a
  Roblox host and without the key, and a run may ask for 100 at most. There is no prompt and no
  Inspector entry; the console names each asset. Remove the key or turn HTTP off to prevent it.
- **A script can make sound**, from those, a file in the installed Roblox's content folders or a copy
  `getcustomasset` took. OGG is decoded by NVorbis, in this process, to at most 20 minutes. Windows' player opens files and not memory,
  so each sound played is written to `%TEMP%\ExecutorEmulator-sounds` under a name the emulator
  chooses, and deleted when the window closes or the next time one is played. Stop silences
  everything and Settings turns sound off.
- **`ContentProvider:PreloadAsync` fetches from Roblox without a prompt, and never with your
  key.** A script names an asset number, never a URL. The emulator asks Roblox's thumbnail
  service and downloads only from the Roblox address it answers with, so the hosts are always
  `roblox.com` or `rbxcdn.com`. Those go without a prompt and, like the Viewport's own image
  fetches, without an Inspector entry or a console line. That was the user's call: a GUI that
  preloads its images otherwise fills both with them. A failed fetch still reaches the console.
  The Open Cloud key is never sent with a preload, so a script cannot use preloading to spend it.
- **Moving the mouse over the Viewport can run code.** A script that has finished leaves its handlers
  connected, and using its GUI calls them. They are held to the same timeout, prompts, block list
  and Stop button as a run. They see the mouse only while it is over that picture or dragging from
  it. **They see the keyboard only while one of their own text boxes has the focus**, and only as
  that box's typing: a key with no focused box is dropped before any script runs, and the editor's
  keys never reach the Viewport. Clicking outside the box or pressing Escape always lets it go.
  What you type into a script's box, that script can read, as it can in Roblox. **Restart environment** removes them.
- Request timeouts and response size caps, both configurable.
- **A compressed buffer a script hands `JSONDecode` cannot ask for more than `buffer.create` could.**
  The zstd frame is decompressed in a stream and refused past 1 GiB, whatever size it declares, so
  a few bytes of JSON cannot be a decompression bomb past what a script could allocate anyway.
- **Follow redirects** is off by default. When on, every hop passes the same block list and
  approval as a first request, and credentials are not forwarded to another host.
- Scripts can always be stopped, including mid-loop, inside a wait, and when they catch the
  error that stopping raises.
- Filesystem writes and other sensitive calls are reported in the console.

The [Environment Log](api.md#the-environment-log) holds whatever a script passed through
the environment while it was recording — a key it decoded, the body it was about to send.
It is held in memory only: it is never written to disk, and **Clear** or closing the app
is the end of it. Copy puts the reconstructed script on the clipboard, which is the one way
it leaves — and the script holds the same secrets the calls did, a decoded key and a signed
request's headers included.


## Files on disk

State lives in `%LOCALAPPDATA%\ExecutorEmulator`:

- `settings.json` — the settings that survive a restart
- `open-cloud-key.bin` — your Open Cloud key, encrypted, if you saved one
- `runs.json` — run history, capped at 500 entries
- `library\` — saved scripts, one `.luau` file each, editable outside the app
- `workspace\` — everything `writefile` and friends can touch
- `crash.log` — unhandled exceptions, if any
