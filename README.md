# Vice Viewer VI 0.3

Vice Viewer VI opens and explores PS5 RPF9 archives. It reads the archives straight from
the game folder, or from the game packed as one `.zar` file, in place, and never writes to them.

![Vice Viewer VI showing a texture dictionary](docs/screenshot.png)

## What you need

- Windows 10 or 11, 64-bit.
- The [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (x64).
- A PS5 game folder with a **decrypted `eboot.bin`** and its `.rpf` archives, or the same folder packed as one
  ZArchive (`.zar`) file. When `eboot.bin` is the signed one, the app uses a decrypted `eboot*.bin` beside it.

The app ships no keys. It finds them in the game's own `eboot.bin` when it starts, by their shape and by the code that
uses them, so every game version works without an update (checked on 01.002.001, 01.002.002 and 01.003.000).

## Getting started

1. Put `ViceViewerVI.exe` in a folder of its own and start it.
2. Click **Choose folder →** and pick the game folder (the one that holds `eboot.bin`), or **Open .zar file**.
3. If something is missing, the start screen tells you what. Otherwise the explorer opens, and it reopens that folder
   the next time you start the app.

Your settings are saved in `settings.json` next to the exe. Use **File > Open game folder…** to switch folders.

## Features

### Browsing

- Every archive, nested at any depth, opens like a folder.
- `name.rpf` and `name_concat.rpf` show as one archive. **View > Show physical archive files** shows them apart.
- The game folder's loose files (`eboot.bin`, `sce_module`, `sce_sys`) are listed with type, size and date.
- An address bar, Back/Forward, a Home button and **Favorites** for the folders you use most.
- A details pane, a **Properties** window and a hex view of the first 4 KB of any file.

### File names

- About 1.9 million names are built in. 98 % of the entries in nested archives (1,525,464 of 1,552,000) and 7,874
  of the 7,890 root entries have a name.
- Each name is confirmed: its 64-bit hash matches the entry. The **Name source** column says where it came from
  (`eboot.bin`, decoded game files, or the OpenVI-CE strings database).
- Most of the built-in names come from [OpenVI-CE's GTA6-StringsDatabase](https://github.com/OpenVI-CE-Team/GTA6-StringsDatabase),
  built and maintained by OpenVI-CE. See **Help > About**.
- Entries with no known name are listed under `(unnamed)` by their hash, with an extension guessed from their
  contents.

### Search

- **Search archives** (Ctrl+F) finds entries by name, part of a name or 16-digit hash in every archive. Filter by
  category, or search this archive only. Results come in while the index is still being built.
- **Find in files** (Ctrl+Shift+F, or right-click > *Find in this folder / archive…*) searches **inside** files:
  - text files (XML, meta, ini, json, txt and the like), line by line;
  - RBF0 and PSO data records: field names, attributes and values;
  - fxdb shader databases: effect, technique and program names.
- Search scope: a folder, an archive with its nested archives, or the whole game. Options: match case, whole word,
  regular expression.
- Double-click a hit to open the file at that line, with the matches marked. The whole game takes about 15 seconds.

### Viewers

- **Text and XML** files, with highlighting of search hits.
- **RBF0 and PSO data records**, decoded into a tree and as XML.
- **fxdb shader databases** open like a folder: Effects (techniques, passes, programs) and Programs by stage. Each
  program shows its key, size and header.
- **Textures**: a `#td` texture dictionary opens like a folder of images (BC1 to BC7, BC6H and the plain formats).
  You can preview mips, layers and alpha in the pane. The viewer zooms with the mouse wheel and drags to pan; press 0 to fit
  and 1 for actual size. Save as PNG.
- **Texture packs**: the world's streamed textures in `data/ttdb/*.ttpf` (about 352,000 in 56 packs) open the same
  way, one image per texture (its largest level), named where the name list knows the texture. Arrays and cube maps
  show every slice.
- **Audio**: an `.awc` sound bank opens like a folder, one `.wav` per sound. Opus sounds play in the pane (Play, Stop)
  and save as 16-bit WAV at 48 kHz.
- **Models**: drawables (`#dr`) and fragments (`#ft`) open in a 3D view; a drawable dictionary (`#dd`) opens like a
  folder, one model per drawable. Drag to turn the model, use the mouse wheel to zoom, and press 0 to reset the view.
  Pick a level of detail. The view lists the geometries, vertices, triangles and size. Save OBJ writes the shown level
  of detail with its UVs.
  With Textures ticked, each part shows its colour map, taken from the texture packs (`data/ttdb`) by the texture names
  its shader lists. Decals, leaves, grass and glass are drawn see-through where their map's alpha says so (the shader's
  effect name, read from `shaders.rpf`, says which parts these are). The status line says how many of the used maps were
  found.
- **Vehicles** take their paint colour from the vehicle's first colour recipe, and get that recipe's rims and tyres,
  sized and placed on the wheel bones as the vehicle's data says. Paint, glass and rims catch the light. Wiper masks and
  water stencils, which the game never shows, are hidden.

  ![A pickup with its recipe paint and wheels](docs/vehicle.png)

- **Characters**: a character's kit (`character_kits_streamed.rpf`) opens in the outfit view. Pick an outfit, and its
  parts (head, body, clothes, shoes, jewellery) are put together, the skin in the tone the outfit chooses. Feet are bent
  to fit heeled shoes. The line under the list names the parts that are not drawn.

  ![Two story characters in their outfits](docs/characters.png)

### Extracting

- Extract a file, a selection, a folder or a whole archive, **decoded** (decompressed and decrypted) or **raw** (as
  stored on disk).
- Textures export as PNG, in bulk too; the models of a drawable dictionary export as OBJ.
- The extract window shows from where to where, progress, time left and each file's status, and has *Open folder*
  when done.
- Drag files from the list into a Windows folder.
- **Tools > Export data.rpf records** writes every data record as XML or JSON.

### Look

- Dark theme in PS blue, with a dark title bar and dark menus.
- **View > Zoom** from 80 % to 130 % (Ctrl+= / Ctrl+- / Ctrl+0), remembered between starts.

## Keyboard

| Key | Does |
|---|---|
| Ctrl+F | Search archives |
| Ctrl+Shift+F | Find in files |
| Ctrl+E | Extract the selection |
| Backspace / Alt+← / Alt+→ | Up / Back / Forward |
| Alt+D | Address bar |
| Ctrl+Shift+C / Ctrl+L | Copy the address / paste an address and go |
| Ctrl+A | Select all |
| F5 | Refresh |
| Ctrl+= / Ctrl+- / Ctrl+0 | Zoom in / out / 100 % |

## Command line

```
ViceViewerVI.exe <game folder or .zar>        open it, skipping the start screen
ViceViewerVI.exe --selftest                   check that the archives, names and decoders work (prints PASS)
ViceViewerVI.exe --find <text> [--scope <address>] [--case] [--word] [--regex]
ViceViewerVI.exe --extract --address <address> --out <folder> [--raw]
ViceViewerVI.exe --export-records --archive data.rpf --out <folder> [--json]
ViceViewerVI.exe --render <address of a model or kit> --out <file.png> [--outfit <hex id>] [--size 1600x1200]
```

The command line uses the last folder opened in the app. Add `--dump <folder or .zar>` to use another one; it is
needed when no folder was opened yet.

## Not in this version

- Model textures show the colour map, the dirt layer (rust, grime, moss) and the second layer of the 2-layer shaders
  (rust, wear, paint over a base; its patches follow the shader's mask texture), both per triangle rather than per
  vertex, and vehicle tint colours: no normal or specular maps and no lighting from them. The base colour of most
  props and buildings is tinted by a palette the game fills at run time; the view shows the untinted map (a cargo
  container shows white). The four-layer terrain shaders show their colour overview. Vehicle parts take their colour from the
  shader's tint palette, one row per vertex, at a fixed point of the row's ramp; every paint row (body, bumpers, roof)
  takes the recipe's one colour, so two-tone vehicles show in one colour. Highlights come from the view's lights; there
  are no reflections. A map that is not in the texture packs leaves its part grey. A fragment shows its main drawable
  and its recipe wheels only. Save OBJ writes no materials and leaves the wheels out.
- Characters stand in their rest pose. Hair, beards, brows, lashes and body hair are strands in a format the app does not
  read yet, so they are not drawn. Accessories the game puts on a bone at run time (a watch) are left out. Character
  kits open in the app and with `--render`; Save OBJ there writes the joined outfit.
- Terrain and video have no viewer yet; they can be extracted.
- Sounds in MP3 or other non-Opus formats (about 2,000 of 1.6 million) are listed but not decoded.
- About 26,500 nested entries have no name yet.
- Dark theme only.
- One texture in the packs (a 256x32 half-float array in `ttdb_graphics.ttpf`) holds more data than its record
  describes and may show wrong.

## Third-party code

- [ZstdSharp](https://github.com/oleg-st/ZstdSharp) (MIT license) decompresses the blocks of `.zar` files.
- [Concentus](https://github.com/lostromb/concentus) (BSD 3-Clause license) decodes Opus audio.

The license texts are in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

## Credits

File names: [OpenVI-CE (GTA6-StringsDatabase)](https://github.com/OpenVI-CE-Team/GTA6-StringsDatabase). Most of the
built-in file names come from this database, built and maintained by OpenVI-CE. © 2026 OpenVI-CE. All rights
reserved. The name list is not covered by this repository's MIT license.
