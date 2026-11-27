# Vice Viewer VI 0.1

Vice Viewer VI opens and explores PS5 RPF9 archives. It reads the archives straight from
the game folder, in place, and never writes to them.

![Vice Viewer VI showing a texture dictionary](docs/screenshot.png)

## What you need

- Windows 10 or 11, 64-bit.
- The [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (x64).
- A PS5 game folder with a **decrypted `eboot.bin`** and its `.rpf` archives.

The app ships no keys. It reads them from the game's own `eboot.bin` when it starts.

## Getting started

1. Put `ViceViewerVI.exe` in a folder of its own and start it.
2. Click **Choose folder →** and pick the game folder: the one that holds `eboot.bin`.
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

- About 1.74 million names are built in. 90 % of the entries in nested archives and 7,874 of the 7,890 root entries
  have a name.
- Each name is confirmed: its 64-bit hash matches the entry. The **Name source** column says where it came from
  (`eboot.bin`, decoded game files, or the Xbox file lists).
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

### Extracting

- Extract a file, a selection, a folder or a whole archive, **decoded** (decompressed and decrypted) or **raw** (as
  stored on disk).
- Textures export as PNG, in bulk too.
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
ViceViewerVI.exe <game folder>                open that folder, skipping the start screen
ViceViewerVI.exe --selftest                   check that the archives, names and decoders work (prints PASS)
ViceViewerVI.exe --find <text> [--scope <address>] [--case] [--word] [--regex]
ViceViewerVI.exe --extract --address <address> --out <folder> [--raw]
ViceViewerVI.exe --export-records --archive data.rpf --out <folder> [--json]
```

The command line uses the last folder opened in the app. Add `--dump <folder>` to use another one; it is needed
when no folder was opened yet.

## Not in this version

- The world's textures live in `.ttpf` texture packs, which are not decoded yet. The `#td` dictionaries are decoded.
- Models, terrain, audio and video have no viewer yet; they can be extracted.
- About 160,000 nested entries have no name yet.
- Dark theme only.
