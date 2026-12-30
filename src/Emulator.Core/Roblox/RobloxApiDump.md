# RobloxApiDump.json.gz

Every class's events, functions, properties and callbacks, with the security level each
needs, from Roblox's own API dump. It exists because `ReflectionDatabase.json.gz` cannot
answer this: rbx-dom catalogues properties that serialise and records no events or methods
at all. Until the events arrived (as `RobloxEvents.json.gz`, the thirty-seventh round), they
were a hand-written list that answered for every class alike, so a `Frame` had `Touched` and a
`TextBox` had no `Focused`. The functions, properties and callbacks were added in the
thirty-eighth round, from the same dump, and the file renamed.

`RobloxReflection.Member` reads it, and `EventSecurity` / `HasEvent` are built on it. An
instance resolves exactly the events its class has, its ancestors' included. A function,
property or callback the dump lists and the emulator does not build answers "is not
implemented", because it is real; only a name the dump does not list falls through to "is
not a valid member", as it does in Roblox. `ThreadIdentity.cs` says which thread
identities have each security level, and `setthreadidentity` enforces it.

Members tagged `NotScriptable` are left out: a script cannot index them in Roblox, and
reflection (`gethiddenproperty`) reads them from `ReflectionDatabase.json.gz` instead.

## Provenance

| | |
|---|---|
| Source | [MaximumADHD/Roblox-Client-Tracker](https://github.com/MaximumADHD/Roblox-Client-Tracker), `API-Dump.json` |
| Commit | `c35bde6d52887c25fa3f041d18dcf9dfb70428fe` (2026-12-14) |
| SHA-256 of the original | `a54aff836124321fd6d4d5d8083a2113848e66b15c678eca0b0aa7a0a8b121b3` |
| Roblox version it describes | 0.751.0.7511587, the same build as `ReflectionDatabase.json.gz` |
| Contents | 978 classes: 877 events, 3,646 functions, 3,831 properties and 21 callbacks (116 `NotScriptable` properties left out) |
| Licence | None stated. See below |

The tracker commits the output of Roblox Studio's own `-FullAPI` dump for every client
build. It is the same data rbx-dom generates its database from. The repository carries no
licence file. It adds no creative work to the dump, which is Roblox's machine-generated
description of its own API, and only the event names and their security levels are kept
here.

Stored as `{"Version", "Classes": {name: {"Superclass", "Events", "Functions", "Properties",
"Callbacks"}}}`, each kind a `{member: security}` map. A property whose levels for reading and
writing differ has both, as `None/PluginSecurity`. `PluginOrOpenCloud` is not one of the dump's
security levels: it is in the dump's separate `Capabilities` list, on members whose `Security`
is `None`, and is recorded here in its place because a game script is refused those too. The rest
of that list is not kept. The file is minified with sorted keys and gzipped
(364 KB of JSON becomes 62 KB). The dump's own
superclass chain is kept, because `Changed` is declared on `Object`, a class rbx-dom does not
have. A class rbx-dom has and the dump lacks answers with its nearest ancestor the dump knows.

## Updating it

Pick the tracker commit whose `version.txt` matches the `ReflectionDatabase.json.gz` build,
so the two files describe one client, and run:

```powershell
$commit = "<tracker commit sha>"
$raw = "https://raw.githubusercontent.com/MaximumADHD/Roblox-Client-Tracker/$commit/API-Dump.json"
py -c @"
import json, gzip, urllib.request, sys
d = json.loads(urllib.request.urlopen(sys.argv[1]).read())
def sec(m):
    s, caps = m['Security'], m.get('Capabilities') or []
    if isinstance(s, str): s = {'Read': s, 'Write': s}
    if not isinstance(caps, dict): caps = {'Read': caps, 'Write': caps}
    r, w = ('PluginOrOpenCloud' if s[k] == 'None' and 'PluginOrOpenCloud' in (caps.get(k) or []) else s[k] for k in ('Read', 'Write'))
    return r if r == w or m['MemberType'] != 'Property' else r + '/' + w
kinds = {'Event': 'Events', 'Function': 'Functions', 'Property': 'Properties', 'Callback': 'Callbacks'}
classes = {}
for c in d['Classes']:
    entry = {v: {} for v in kinds.values()}
    for m in c['Members']:
        if 'NotScriptable' in (m.get('Tags') or []): continue
        entry[kinds[m['MemberType']]][m['Name']] = sec(m)
    sup = c['Superclass']
    entry['Superclass'] = None if sup == '<<<ROOT>>>' else sup
    classes[c['Name']] = entry
out = json.dumps({'Version': sys.argv[2], 'Classes': classes}, separators=(',', ':'), sort_keys=True).encode()
open('RobloxApiDump.json.gz', 'wb').write(gzip.compress(out, 9, mtime=0))
"@ $raw "<version>"
```

`mtime=0` keeps the gzip header stable, so a regenerated file with the same contents is
byte-identical. Then update the table above and re-run the tests.
