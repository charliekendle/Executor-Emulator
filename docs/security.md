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
- **`setclipboard` does not touch the system clipboard.** The text is shown in the sidebar
  and stays there until you press Copy.
- Filesystem access is confined to the workspace folder. Paths are checked after full
  resolution, so `..`, absolute paths, UNC paths and reserved device names are all
  rejected; directory links are not followed.
- Request timeouts and response size caps, both configurable.
- **Follow redirects** is off by default. When on, every hop passes the same block list and
  approval as a first request, and credentials are not forwarded to another host.
- Scripts can always be stopped, including mid-loop, inside a wait, and when they catch the
  error that stopping raises.
- Filesystem writes and other sensitive calls are reported in the console.

## Files on disk

State lives in `%LOCALAPPDATA%\ExecutorEmulator`:

- `settings.json` — the settings that survive a restart
- `runs.json` — run history, capped at 500 entries
- `library\` — saved scripts, one `.luau` file each, editable outside the app
- `workspace\` — everything `writefile` and friends can touch
- `crash.log` — unhandled exceptions, if any
