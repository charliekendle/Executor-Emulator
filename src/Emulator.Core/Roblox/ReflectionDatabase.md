# ReflectionDatabase.json.gz

Roblox's reflection database: every class, its superclass, its properties with their
types, scriptability, tags and canonical names, the default value of each property, and
every enum.

This is what makes `gethiddenproperty`, `sethiddenproperty`, `isscriptable` and
`setscriptable` answer correctly rather than approximately. A hidden property is not a
guess here — `Fire.size_xml` is in the file as an alias for `Size`, tagged
`Hidden, NotScriptable`, with `Size` defaulting to 5.0, which is exactly what the
documented example expects to read back.

## Provenance

| | |
|---|---|
| Source | [rojo-rbx/rbx-dom](https://github.com/rojo-rbx/rbx-dom), `rbx_dom_lua/src/database.json` |
| Commit | `f592d10c9612b383d04cdb33320646ae585f2230` (2026-12-16) |
| SHA-256 of the original | `085b842e157484104612dbd0a7e28ac89b1614275df66662576f6c53752b429c` |
| Roblox version it describes | 0.751.0.7511587 |
| Contents | 983 classes, 4,368 property descriptors, 9,145 defaults, 682 enums |
| Licence | MIT — see below |

Stored minified, with keys sorted, and gzipped: 2.6 MB of JSON becomes 126 KB. Sorting
makes a regenerated file byte-comparable with this one, so an update is a reviewable diff
rather than a 2.6 MB blob.

## Updating it

rbx-dom generates this by taking Roblox Studio's own `-FullAPI` dump, applying its
hand-written patches, then opening a place holding one of every instance and reading the
properties Studio writes back. It therefore needs Studio, which is why the file is
vendored rather than generated here.

To refresh, pick a commit from the upstream repository and run:

```powershell
$commit = "<new commit sha>"
$raw = "https://raw.githubusercontent.com/rojo-rbx/rbx-dom/$commit/rbx_dom_lua/src/database.json"
py -c @"
import json, gzip, urllib.request, sys
raw = urllib.request.urlopen(sys.argv[1]).read()
out = json.dumps(json.loads(raw), separators=(',', ':'), sort_keys=True).encode()
open('ReflectionDatabase.json.gz', 'wb').write(gzip.compress(out, 9))
"@ $raw
```

Then update the table above, and re-run the tests: they assert on real values out of this
file, so a change that moves one will say so.

## What it does not carry

rbx-dom collapses Roblox's security levels into its `Scriptability` field: it treats
`None` and `PluginSecurity` as scriptable and everything above as `None`. So a
`Scriptability` of `None` means *either* "not bound to Luau at all" *or* "needs an
elevated thread identity", and this file cannot tell them apart.

That is fine for the reflection getters, because both kinds need reflection to reach.
It is not enough to make thread identity actually gate anything, which is why
`setthreadidentity` records an identity rather than enforcing one. Doing that properly
would mean also carrying the `Security` field from Roblox's own API dump.

## Licence

The database is MIT, from the rbx-dom project. Its notice, reproduced as the licence
requires:

```
MIT License

Copyright (c) 2018-2025 The Rojo Developers

Permission is hereby granted, free of charge, to any person obtaining a copy of this
software and associated documentation files (the "Software"), to deal in the Software
without restriction, including without limitation the rights to use, copy, modify, merge,
publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons
to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or
substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR
PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE
FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
DEALINGS IN THE SOFTWARE.
```

The data itself is derived from Roblox Studio's output; the MIT notice above covers the
rbx-dom project's work on it.
