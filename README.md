# ahnDir

A lightweight dual-panel file manager for Windows 10/11, in the spirit of Q-Dir and
OneCommander but built around one rule: **do nothing in the background**.

Stack: C# / .NET 10 (LTS) / WPF. No NuGet dependencies.

The projects and namespaces are still named `Explorer.*`; only the product, the
executable and the window title are `ahnDir`. Renaming the projects would churn every
file for no user-visible gain.

Status: **phase 0-5 complete** (skeleton, fast listing, sorting and grouping, navigation,
async shell icons and thumbnails, quick filter, file operations through `IFileOperation`,
the native shell context menu, Properties and Open With, tabs, 1-4 panel layouts,
synchronised browsing, commander keys, bookmarks), plus live refresh from phase 6 and the
settings window, in English or Korean, from phase 7. See [Roadmap](#roadmap).

---

## Build and run

```bash
dotnet build
```

```bash
dotnet run --project src/Explorer.App
```

Build something to actually use. One script builds both flavours, after refusing to
start while ahnDir is open -- the running exe locks its own file:

```bash
publish.bat
```

Framework-dependent needs the .NET 10 Desktop Runtime and comes to a few hundred KB;
self-contained is one 140 MB file that runs on any Windows 11 x64 machine with nothing
installed. What the script runs, if you want the commands on their own:

```bash
dotnet publish src/Explorer.App -c Release -p:DebugType=none -o publish/ahnDir-framework
```

```bash
dotnet publish src/Explorer.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o publish/ahnDir-standalone
```

`-r win-x64` together with `PublishSingleFile` bundles the whole runtime even when
`--self-contained false` is passed, which is why the framework-dependent command sets
neither. The self-contained file spends about 3 s on its first launch unpacking itself,
then starts in tens of milliseconds like the other build. Settings go to
`%LOCALAPPDATA%\ahnDir` either way -- settings beside the exe is still phase 7.

Open the panels somewhere specific:

```bash
dotnet run --project src/Explorer.App -- "D:/projects" "D:/backup"
```

Benchmark the listing engine against real folders:

```bash
dotnet run --project tests/Explorer.Bench -c Release -- "C:\Windows\System32"
```

Probe the shell icon and thumbnail interop, which fails silently by design (a null handle
just leaves the placeholder glyph in place):

```bash
dotnet run --project tests/Explorer.Bench -c Release -- --icons "C:\Windows\System32"
```

```bash
dotnet run --project tests/Explorer.Bench -c Release -- --icons-mt
```

```bash
dotnet run --project tests/Explorer.Bench -c Release -- --filter
```

Ask what Windows will tell an ordinary, unelevated program about the hardware -- CPU,
RAM, disk and GPU load, GPU and NVMe temperatures, and what each reading costs. Nothing
is installed and nothing is written; see `SensorProbe` for what is possible and what is
not (CPU temperature is not):

```bash
dotnet run --project tests/Explorer.Bench -c Release -- --sensors
```

Exercise every shell file operation against real files in a throwaway sandbox:

```bash
dotnet run --project tests/Explorer.Bench -c Release -- --fileops "%TEMP%"
```

Run the app-level operation tests, which drive the real view models on the real UI thread.
Debug builds only, and opt-in because it writes to the system clipboard. Results are written
to `%TEMP%\explorer-selftest.log`:

```bash
dotnet run --project src/Explorer.App -- --selftest "%TEMP%"
```

The solution file is `Explorer.slnx`, the XML format the .NET 10 SDK now emits. The CLI
and Visual Studio 2022 17.13+ open it directly; older IDEs need `dotnet sln migrate` in
reverse or a hand-written `.sln`.

Debug builds mirror WPF binding and resource-lookup warnings to
`%TEMP%\explorer-binding-errors.log` (see `App.EnableBindingDiagnostics`). The file always
starts with a header line, so an empty log and a detached listener are distinguishable. A
clean run should leave only that header.

## Projects

| Project | Role |
|---|---|
| `src/Explorer.Core` | No UI. Directory enumeration, models, sorting, path helpers. Where the speed lives. |
| `src/Explorer.Shell` | Win32 / COM interop via `LibraryImport`. Mica backdrop, dark title bar, shell launching. |
| `src/Explorer.App` | WPF views and view models. Hand-rolled MVVM, no DI container. |
| `tests/Explorer.Bench` | Wall-clock scan + sort measurements. |

## Measured, on this machine

.NET 10.0.5, Windows build 26300, Release build.

| | Result |
|---|---|
| Scan + sort, 4,829 entries (`System32`) | **4.4 – 5.4 ms** |
| Scan + sort, 50,000 entries | **86 ms** (scan 18 ms, sort 68 ms) |
| Settled idle CPU | **0%** (0 ms over 15 s) |
| Working set / private bytes, two panels loaded | **~149 MB / ~107 MB** |
| CPU consumed from launch until idle | **0.7 – 1.7 s** (JIT dominated; varies by disk cache) |
| Binding and resource warnings at runtime | **0** |
| Quick filter, 50,000 entries | **0.25 ms** |
| Quick filter, 200,000 entries | **1.4 ms** |
| Generic icon, per extension (cached after) | **1 - 37 ms** |
| Thumbnail, per file | **1 - 68 ms** |
| Image fetch failures, cold start | **0** (was 2 before the per-key gate) |
| Shell file-operation tests (`--fileops`) | **11 / 11 pass** |
| App-level tests (`--selftest`), incl. menu, clipboard, live refresh, tabs, layouts, views, Quick Preview, archives, spreadsheets, grouping, settings, language, zoom, search, backup, rename, profiles | **154 / 154 pass**, plus one live Everything case when it is running |
| Folder view memory, 200 folders | **40 KB**, lookup **1.2 us** per navigation |
| Settled idle CPU, four panels plus a background tab | **0%** (0 ms over 15 s) |
| External change to visible row (live refresh) | **~190 ms** |
| 300 files created at once | **1 rescan** |
| Delete to Recycle Bin, one file | **0.3 s** |

Idle CPU is measured after a **20 s** settle. Anything shorter reports several percent that
is really the startup JIT tail, not steady state. A 14 s settle was enough on a quiet
machine but gave a bogus 4.9% while another build was shutting down alongside it; 20 s then
gave 0.23% and 0.00% on the same binary. Re-measure twice before believing an idle-CPU
regression — this trap has cost two false alarms so far.

Sorting dominates the large-folder case because `NaturalComparer` calls
`StrCmpLogicalW` per comparison (~780k calls at 50k entries). If 100k-entry folders ever
become routine, precompute a sort key per row instead of comparing strings O(n log n)
times. The scan itself has plenty of headroom.

## Design rules

These are the reasons this is not just another WPF file list. Breaking one of them is how
a file manager ends up feeling slow.

1. **No polling, ever.** No clipboard watcher on a timer, no directory re-scan loop, no
   registry polling for the theme. Paste enablement follows `AddClipboardFormatListener` /
   `WM_CLIPBOARDUPDATE` and reads only `IsClipboardFormatAvailable`, never the clipboard
   itself. Live refresh is `ReadDirectoryChangesW` (via `FileSystemWatcher`), coalesced
   in `DirectoryWatcher`. Idle CPU is a tracked number, not an aspiration.
2. **One syscall batch per listing.** `DirectoryScanner` uses `FileSystemEnumerable` with
   a transform over the raw `WIN32_FIND_DATA`, which is `FindFirstFileEx` with
   `FIND_FIRST_EX_LARGE_FETCH` underneath. `FileInfo` per row is banned: a property read
   on a stale `FileInfo` can trigger another stat, which on a network share turns one
   round trip into thousands.
3. **Nothing on `FsEntry` touches the disk.** Every field is populated from the
   enumeration. No lazy size calculation, no EXIF, no git status, no `SHGetFileInfo`.
4. **Scan and sort off the UI thread; the UI only receives finished lists.** Each panel
   owns its own `CancellationTokenSource`, so a dead network path in one panel cannot
   block the other.
5. **Bulk replace, never incremental add.** The listing is an `IReadOnlyList<FsEntry>`
   swapped wholesale. Filling an `ObservableCollection` with 50k rows means 50k
   collection-changed events and relayouts.
6. **Fixed row height, recycling virtualization.** A constant 30px row lets the
   virtualizing panel compute the scroll extent without measuring every item.
7. **Display formatting in converters, not precomputed properties.** With virtualization a
   converter only runs for realized rows, so a 100k folder formats a few dozen strings.
8. **Icons render in three tiers, and tier one is free.** A measured shell icon call costs
   1-37 ms and a thumbnail 1-68 ms, so neither can happen while rendering a row. Rows paint
   a font glyph immediately, then a cached per-extension shell icon, then a per-file
   thumbnail if the file earns one. A row is never blank and never waits on I/O.
9. **Per-extension before per-file.** 10,000 `.dll` files cost exactly one shell call,
   because the association icon is cached by extension. Per-file calls are spent only where
   content genuinely differs: previews for media and documents, embedded icons for
   executables.
10. **File operations go through the shell, not through File.Copy.** `IFileOperation`
    brings the native progress dialog, per-conflict replace/skip prompts, correct Recycle
    Bin behaviour, UAC elevation when a destination needs it, and a place in the shell
    undo stack, so Ctrl+Z in File Explorer reverses our copy. A hand-rolled loop would
    have none of that and would still be slower, because the shell knows about sparse
    files, hard links, reparse points and cross-volume ACL rules.
11. **Image work is LIFO, cancellable, and serialised per key.** Row containers get
    recycled while scrolling, so a request is checked for relevance twice -- once before
    the shell call and once before the callback. Newest-first draining means work goes to
    what is on screen, and a per-key gate stops workers making the same call at once.
12. **Shell extensions load on right-click and unload when the menu closes.** The native
    menu is built with `GetUIObjectOf` / `CreateViewObject` at the moment it is needed,
    on the UI thread, and released straight after. Nothing from a third-party handler is
    resident while the app is idle. Verbs where the app has a better answer -- `open` on
    a folder, `rename`, `delete`, `cut`/`copy`/`paste`, `newfolder` -- are intercepted and
    run through the panel instead (see `FilePanelViewModel.InterceptVerb`).
13. **Live refresh is coalesced, in place, and never interrupts.** Each panel watches only
    its own folder. Events open a window that fires 150 ms after the last one, or 1 s
    after the first, so an unzip of thousands of files is one or two rescans and a long
    copy still ticks once a second. The rescan is the normal full listing (a few ms), so
    event details and buffer overflows do not matter. Scroll position, the whole
    multi-selection and keyboard focus are put back, a change during an inline rename
    waits until the rename ends, and a folder deleted from under the panel falls back to
    its nearest existing parent.

## Keyboard

| Key | Action |
|---|---|
| `Enter` | Open folder / launch file |
| `Ctrl`+`T` / `Ctrl`+`W` | New tab (same folder) / close tab |
| `Ctrl`+`Tab` / `Ctrl`+`Shift`+`Tab` | Next / previous tab |
| `Ctrl`+`1` ... `Ctrl`+`9` | Go to tab *n* |
| middle-click a folder / a tab | Open it in a background tab / close the tab |
| `Ctrl`+`B` | Bookmark the current folder, or remove the bookmark |
| `Backspace` | Up one level |
| `Alt`+`Left` / `Alt`+`Right` | Back / Forward |
| `Alt`+`Enter` | Properties of the selection, or of the folder when nothing is selected |
| `F5` | Refresh (Windows keys) |
| `F6` | Next panel (Windows keys) |
| `Ctrl`+`Right` | Open current folder in the other panel |
| `Ctrl`+`L` / `F4` | Edit path in the address bar |
| type a name | Jump to it (type-ahead) |
| click a column header | Sort; click again to reverse |
| *Group by* (panel toolbar) | Divide the rows into headers by name, type, size or date, or back to one flat list |
| *View* (panel toolbar), `Ctrl`+`Shift`+`1` ... `Ctrl`+`Shift`+`6` | How this tab draws its folder: extra large, large, medium or small icons, List, or Details. Remembered per tab, see [Views](#views) |
| double-click the empty tab strip | New tab, the same as the "+" |
| `Ctrl`+`+` / `Ctrl`+`-` / `Ctrl`+wheel | Scale this panel's rows: 5% steps to 150%, then 10% to 200% |
| `Ctrl`+`0` | Back to 100% |
| `Ctrl`+`Shift`+`T` | Open a terminal in the active panel's folder. Rebindable in Settings > Keyboard shortcuts, or clear it to disable |
| `Alt`+`C` / `Alt`+`M` | Copy / move the selection to the other panel, in either key scheme. Rebindable the same way |
| `Ctrl`+`E` | Search every drive by name (Everything), or the active folder without it. Rebindable like the two above |
| `Ctrl`+`Shift`+`B` | Back a folder up (see [Backup](#backup)). Rebindable the same way |
| `Ctrl`+`F` | Focus the quick filter |
| `Ctrl`+`Shift`+`F` | Focus the toolbar filter, which filters the visible tab of every panel at once (`Enter` back to the list, `Esc` clears) |
| `Esc` | Clear the filter, or abandon an inline rename |
| `Ctrl`+`C` / `Ctrl`+`X` / `Ctrl`+`V` | Copy / cut / paste, interoperable with File Explorer |
| `Ctrl`+`Shift`+`C` | Copy as path, as in Windows 11: the selected paths as text, each in double quotes, one per line; with nothing selected, the current folder. Works on search results too |
| `Delete` / `Shift`+`Delete` | Recycle Bin / permanent delete |
| `F2` | Rename in place, base name preselected (the extension can be edited too) |
| `Ctrl`+`M` | Batch rename the selection (also *Batch rename...* in the right-click menu), see [Batch rename](#batch-rename) |
| `Ctrl`+`D` | Duplicate as: name a copy in place ("name - Copy.ext" proposed), `Enter` copies it into the same folder, `Esc` or clicking away makes nothing |
| `Space` | Quick Preview: preview the selected file without opening it; arrow keys page through files, `Space` or `Esc` closes |
| `Ctrl`+`Shift`+`N` | New folder, opened for renaming |
| drag | Move within a drive, copy across drives; `Ctrl` forces copy, `Shift` forces move |
| right-click / `Shift`+`F10` / Menu key | Native shell context menu, plus *Copy/Move to other panel* and *Open in other panel*; on empty space, the folder background menu (New, Paste, Properties) |
| `Shift`+right-click | Same, with extended verbs (Copy as path, Open PowerShell here ...) |

### Commander keys

Settings (gear) > *Keyboard shortcuts* > *Commander* switches the function keys to the
Total Commander convention. Everything else in the table above stays the same.

| Key | Windows keys (default) | Commander keys |
|---|---|---|
| `F5` | Refresh | Copy to other panel |
| `F6` | Next panel | Move to other panel |
| `Shift`+`F6` | | Rename in place |
| `F7` | | New folder |
| `F8` / `Shift`+`F8` | | Recycle Bin / permanent delete |
| `Ctrl`+`R` | | Refresh |
| `Tab` | (focus) | Next panel, from the file list |

## Views

Each tab draws its folder in one of six ways, chosen from **View** in the panel toolbar or
with `Ctrl`+`Shift`+`1` to `Ctrl`+`Shift`+`6`, in the order File Explorer lists them:

| View | Image | Layout |
|---|---|---|
| Extra large icons | 256 px | tiles with the name under the icon, filling a row and wrapping down |
| Large icons | 96 px | the same, smaller |
| Medium icons | 48 px | the same, smaller again |
| Small icons | 16 px | name beside the icon, filling a row and wrapping down |
| List | 16 px | name beside the icon, filling a **column** and wrapping right, so the panel scrolls sideways |
| Details | 16 px | the columns: name, size, type, date modified |

Tiles and Content are not offered. They say more about each file than its name, and the
extra lines are what a dual-pane manager has least room for; the six above are the ones
that change how much of a folder you can see at once.

- **The view belongs to the tab, and it is remembered.** Unlike the grouping, which belongs
  to the folder, a view is a decision about how you want to read -- pictures as pictures, a
  deep source tree as a dense list -- so it is written into the session with the tab's path
  and sort, and a tab opened from another one starts the way that one reads.
- **The tiles are virtualized.** WPF ships no virtualizing wrap panel, and that single gap
  is why the icon views waited until now: a plain `WrapPanel` realizes every item, so a
  folder of 50,000 files would build 50,000 tiles with an image request each.
  `VirtualizingTilePanel` (`Views/VirtualizingTilePanel.cs`) lays identically sized tiles
  out in lines and realizes only the lines on screen -- 28 tiles of 400 in the self-test's
  panel. Because every tile is the same size, the line an index falls on is arithmetic
  rather than a layout pass, so the scrollbar is right on the first frame instead of
  growing as you scroll, and the same panel does the List view by filling columns instead
  of rows.
- **Icons come at the size the view asks for.** Windows keeps association icons in four
  system image lists -- 16, 32, 48 and 256 -- and `SHGetFileInfo` only ever answers from
  the first two, which is why an extra-large tile first looked like a blurred thumbnail of
  a folder. Above 48 px the icon comes from the jumbo list by index instead, the way File
  Explorer draws it. The image cache is keyed by size as well as by extension, so the
  views share one entry per size and a 16 px row icon is never stretched into a 256 px
  tile.
- **Pictures and video preview themselves from medium icons up**, whatever *Show
  previews* says, because a tile that size exists to be looked at and twenty identical PNG
  icons are not a view of a folder of photographs. It stops there: documents, spreadsheets
  and PDFs still wait for the setting, so an icon view of a document folder costs what the
  Details list costs, and a 16 px row keeps its cheap association icon in every view.
- **The two name-beside-icon views share the panel's width.** 240 px is a minimum, not
  the width: the tiles widen so that a whole number of them fills the panel, instead of
  leaving up to a tile's worth of gap at the right edge while every name in view is cut
  short. In the List view, a folder that needs fewer columns than fit spreads them over
  the whole width, which is what File Explorer's content-sized columns look like from a
  distance. A name still too long for its tile is trimmed with an ellipsis and carries
  the full name as a tooltip. (The ellipsis needs the name to have a width to be trimmed
  against: inside a horizontal `StackPanel`, which measures its children with unlimited
  width, `TextTrimming` does nothing at all and the name is simply clipped by the row.)
- **Grouping works in every view**, and in the icon views the tile panel draws the headers
  itself. WPF's own grouping hands each group's items to a panel with no viewport of its
  own, which forces it to realize all of them: 5,000 files grouped in medium icons took
  14 seconds and 800 MB that way. Instead the panel is given the sections -- where each
  group starts, how many rows, what the header says, worked out in one pass over a listing
  the sort has already gathered -- and lays them out as bands of a header line plus that
  group's tiles. Still arithmetic, so a grouped icon view costs what an ungrouped one
  costs: 2.8 seconds and 183 MB on the same 5,000 files, which is also what Details costs.
  The collection itself stays flat there, so selection, the rubber band and the keyboard
  never know about it; the grid keeps WPF's grouping, which virtualizes a stack of rows
  perfectly well. The List view fills rows rather than columns while it is grouped, since
  a column is filled against the viewport's height and a group has none.
- **Everything else works unchanged.** `F2` renames in place (the tile carries its own
  rename box), the rubber band selects whatever it touches -- it measures realized
  containers, so a wrapped layout needed nothing -- and drag and drop, Quick Preview, the
  native context menu, type-ahead and `Ctrl`+wheel zoom behave as they do in Details. The
  arrows are the one thing the view changes: in a wrapped layout they move by one tile
  across and one whole line down, and only the panel knows how wide a line came out.

## Grouping

*Group by* in a panel's toolbar divides that panel's rows under headers, the way File
Explorer's grouping does: by **name** (one header per letter, digits together, Hangul by
its leading consonant, so 까치 sits under ㄱ with 가계부), by **type**, by **size** (the
Explorer bands, Empty through Gigantic) or by **date modified / created** (Today,
Yesterday, Earlier this week, ... A long time ago). Folders are grouped like anything else,
so with *Name* a folder and a file beginning with D share the D header, with folders first
inside it.

Three things worth knowing about how it is built:

- **Grouping is part of the sort, not a layer over it.** A WPF collection view appends a
  header the first time it meets a group while walking the list, so the rows have to leave
  the sort already gathered. `SortSpec` carries the group key for that reason, and
  `EntrySort` buckets each row once into a scratch array instead of deriving its group
  inside the comparison, which would run the bucket logic O(n log n) times and, for the
  type key, allocate a string every time.
- **The headers turn round with the sort** when the panel is sorted by the same thing it
  is grouped by: the biggest band leads when Size is descending.
- **Type headers use the shell's own words**, the same string the Type column shows, so
  two extensions Windows describes identically (`.txt` and `.log` are both "텍스트 문서" on a
  Korean install) share one header, as they do in File Explorer. Those descriptions come
  from the background warm-up, so a panel grouped by type re-orders itself once when they
  arrive. `Explorer.Core` cannot see the shell, so the app installs the lookup as
  `EntryGrouping.TypeNameResolver`.

Grouping keeps item-level virtualization (`VirtualizingPanel.IsVirtualizingWhenGrouping`),
which a grouped `ListView` otherwise abandons without a word; the self-test asserts that a
grouped 300-row folder still realizes only a screenful of rows.

The **sort** is remembered differently, and deliberately so: it belongs to the tab, not
to the folder. Each tab's key and direction are written with the session, so a window
comes back sorted the way it was left, while walking into another folder keeps the sort
you are using rather than springing a stored one on you. Only grouping is per folder.

### Remembered per folder

A folder you grouped opens grouped again -- in any panel, in a new tab, and after a
restart -- as it does in File Explorer. Three rules keep that from becoming the thing
File Explorer is complained about:

- **Only a choice is recorded.** Browsing a drive leaves nothing behind; the list grows
  with deliberate acts, not with footsteps.
- **Choosing *None* forgets the folder** rather than storing "no grouping", so turning
  grouping off shrinks the file instead of adding to it.
- **The list is capped at 200 folders**, dropping the least recently chosen.

Reading never writes: a lookup does not touch the order, so navigating -- the common case
by far -- never dirties settings.json and never allocates. Measured, with the list full:
**40 KB** for 200 folders including their paths, and **1.2 us** for the lookup a
navigation does, which is a miss and therefore the whole list. A directory scan next to it
is four milliseconds. There is no index to keep in step, no cache to invalidate, nothing
running in the background, and the settings file is written only when the user picks a
grouping.

The sort order is *not* remembered per folder, only the grouping.

## Quick Preview

`Space` on a file opens a preview window that never takes the keyboard -- not when it
opens and not when it is clicked -- so the arrow keys keep moving through the list, the
preview follows, and `Space` or `Esc` still closes it whatever has been clicked inside.
(A click used to make it the active window, and after that the keys belonged to the
preview, or to the document handler's own child window, which passes nothing back to us:
the preview could only be closed with the mouse. The window answers Windows' activation
request with "take the click, leave the keyboard". What that gives up is typing into a
preview -- selecting text, paging a PDF with the arrow keys -- which was never its job.) Pictures are decoded by WPF.
Markdown and spreadsheets are drawn by the app (below).
Anything else goes to the Windows preview handler registered for its type -- the same
component File Explorer's preview pane uses -- so Excel, Word, PowerPoint and PDF preview
when Office or a PDF reader has registered one, and plain text and code always do.
Handlers run out of process in `prevhost.exe` where they allow it, on a background STA
thread of their own, so a slow spreadsheet never freezes the file list. Files with no
handler are shown as text when they look like text, otherwise as a large icon with size
and date.

One handler is declined: **shell32's own "Windows TXT Previewer"**. It paints its page
white whatever the system theme is, and it is another process's window, so nothing at this
end can colour it -- a `.bat` in the dark theme was a sheet of white inside a dark window.
Those files get the built-in text view instead, which shows the same thing, in the right
colours, and scrolls on the wheel. Which extensions reach that handler is a per-machine
affair: with PowerToys installed its Monaco handler claims `.txt`, `.cs`, `.json` and the
rest, and only `.bat`, `.cmd` and `.csv` fall back to the Windows one; without PowerToys
every plain-text type does. Matching on the handler rather than on a list of extensions is
what makes both machines behave the same.

**Markdown** (.md, .markdown) is drawn by the app itself (`MarkdownRenderer`) instead of
a preview handler, with an outline of its headings on the left. A click on a heading
scrolls the document to it, and the heading being read is marked as the document
scrolls; the list button in the header hides or shows the outline for the session.
Anchor links (`[see](#setup)`) jump within the document, other links open with the shell.
A handler could not do this -- its window belongs to another process, which offers no
way to scroll it -- and drawing it ourselves also makes Markdown look the same on a PC
without PowerToys and follow the light/dark palette. Headings, emphasis, code, quotes,
nested and task lists, GitHub tables, rules, links and local images are covered; raw HTML
shows as text.

**A spreadsheet** (.xlsx, .xlsm) is read by the app itself (`XlsxReader`): a workbook of
that generation is a zip of XML parts, so `ZipArchive` and `XmlReader` -- both in the
framework -- are the whole dependency list.
It shows the cells in a grid with the row numbers and column letters beside them, the
sheet tabs along the bottom, and opens on the tab Excel was last on. Numbers, dates and
percentages come out as the cell's number format asks (46095 is a date, `0.00%` is
15.36 %), because Excel's digit patterns are the same ones .NET's own number formatting
understands and can be handed straight over; a formula shows the result Excel last
worked out, which is the only value there is without a calculation engine. What it does
not do is *render* a workbook: no fonts, colours, borders, merged cells, column widths,
charts or images, and no .xls or .xlsb, which are not zipped XML.

This is the default whether or not Excel is installed. Excel's own preview handler shows
more, but it costs more than it looks: it runs inside the user's own EXCEL.EXE, so it
takes a couple of seconds to appear, and the wheel does not scroll it until it has the
keyboard focus. Quick Preview refuses the first click into itself on purpose, so that the
arrow keys keep paging the file list; a second click inside the preview gives the handler
the focus, and the wheel works from then on. Reading the workbook here needs none of that:
it opens in milliseconds, scrolls like any other list and starts nothing.
*Settings > View > Ask Excel to preview spreadsheets, where it is installed* hands them
back to the handler; an .xls or .xlsb, which is not zipped XML, goes there either way. Our
reader is also the fallback when the handler is missing, fails, or
does not answer -- which is exactly when Excel is busy or showing a dialog. Reading stops
at 500 rows, 64 columns and 24 sheets, and the line underneath says so when it bit. The
shared string table, which belongs to the whole workbook, is read only as far as those
rows reach: a 20,000-row workbook previews in about 4 ms rather than 17.

**Video and audio** (.mp4, .mov, .mkv, .wmv, .webm ...; .mp3, .wav, .m4a, .flac, .ogg ...) play
in the preview through WPF's `MediaPlayer` with the codecs Windows has, starting as soon
as they open. *Settings > View > Play videos and music as soon as they are shown* turns
that off, for paging through a folder of songs with the arrow keys: then a video rests on
its first frame under a play sign and a song shows its shell cover and name until asked.
A click, `Enter` or the button plays and pauses; the bar seeks, `Left`
and `Right` step 5 s, and the volume (with mute) is kept for the session. `Space` still
closes. Moving to another file or hiding the preview stops and closes the player, so the
file is free at once. A format Windows cannot decode falls back to the icon and the
basics, with the reason. The position clock runs only while playing (or while a file
opens, to give up on one that never answers after 20 s), so a paused preview costs nothing.

**An archive** shows what is inside it: the top level, with each folder opening and
closing on a click, indented by how deep it sits, with the size each item would unpack to
and a line underneath counting the files and folders and what they come to. One thing is
open from the start -- the chain of single folders at the top, since nearly every archive
wraps its contents in one folder named after itself and nobody wants to click through
that. Nothing is unpacked to draw any of it: the names, sizes and dates come from the
archive's own table of contents, read on a thread of its own and capped at 2,000 items,
so being handed a huge archive costs a moment, not a hang.

The **extract** button (`↦`) offers the two places the contents can go: *Extract into the
`<name>` folder*, a new folder beside the archive named after it (and `pack (2)` if that
name is taken), or *Extract into this folder*, straight in beside the archive. Which one
is wanted depends on the archive, which is why it asks rather than guesses. Either way it
is an ordinary shell copy, so it gets the native progress, the conflict prompts, the
app's toast, an entry in the history and a place in the shell's undo stack.

There is no list of archive extensions anywhere in the app, because Windows already
answers the question: an archive is a file the shell also reports as a folder, which is
zip and cab always, 7z, rar, tar and the gz/bz2/xz families from Windows 11 23H2, and
whatever else a namespace extension on the machine adds. A file the shell cannot walk
into previews exactly as it did before.

A picture is fitted to the window and **zooms with the wheel** about the pointer, up to
3200 % of its own pixels; a drag pans it, a double-click toggles fitted and actual size,
and `+`, `-` and `0` do the same from the keyboard. The zoom is a render transform over
the fitted picture, kept so the picture never drifts out of view, and the percentage in
the corner is of the picture's real pixels. Pictures are first decoded at most 2,560
pixels wide; zooming past that decodes the full picture once (up to 16,384 wide) and
swaps it in without the view jumping.

## Profiles

Like Chrome's: the person icon at the top right lists the profiles, ticks this window's,
and opens any other in a window of its own, so several can be open at once.

- *Save this window as a new profile...* branches off: this window's state is saved first
  (open tabs, layout, window placement), then its settings are copied into the new profile
  -- bookmarks, saved searches, backup profiles, shortcuts and all -- which opens in a new
  window. From then on the two are independent.
- Each profile is a folder: the default is the data folder the app has always used
  (`%LOCALAPPDATA%hnDir`), every other is `Profiles\<id>` under it, with its own
  `settings.json` and operation history; `profiles.json` holds the names. The drive index
  (`index.bin`) belongs to the machine and stays shared in the root.
- A profile is chosen at startup (`ahnDir.exe --profile <id>`), and a named mutex keeps it
  to one window: two processes saving one settings file would overwrite each other's tabs
  on close. Opening a profile that is already open brings its window forward instead.
- A window that is not the default shows the profile's name beside the icon and in its
  title (`ahnDir - name`). *Rename this profile...* renames it; *Delete a profile* removes
  another one (never the default, nor one open in another window) and sends its folder to
  the Recycle Bin through the shell.

## Batch rename

Select files and folders, then *Batch rename...* in the right-click menu (or `Ctrl`+`M`).
A window lists every selected item with its new name, worked out again on every
keystroke:

- **Find** and **Replace with**, as plain text (case-insensitive unless *Match case*) or
  as a .NET **regular expression**, where `$1` and `${name}` in the replacement are its
  groups: `IMG_(\d{4})(\d{2})(\d{2})_\d+` with `$1-$2-$3` turns `IMG_20261103_101522.jpg`
  into `2026-11-03.jpg`.
- `{n}` or `{n:000}` in the replacement is a number, counting only the items the search
  matches, from *Numbers from*. An empty **Find** replaces the whole name, which numbers a
  set outright: `photo_{n:000}`.
- The extension is left alone unless *Include the extension* is on; folders are always
  taken whole.
- Each row says *Will rename*, *No change*, *Invalid name* (`\ / : * ? " < > |`, a
  trailing dot or space, CON, LPT1 ...), *Same name twice* or *Name taken*. **Rename** is
  enabled only when no row has a problem.
- The rename is one `IFileOperation` with every item queued, so it is one undo record
  (`Ctrl`+`Z` in File Explorer reverses the batch), one entry in the history listing each
  old and new name, and one toast. Names traded among the selection (`1` to `2` while
  `2` becomes `3`) go through unique temporary names in a first pass.

The rules are `Core/Rename/BatchRename.cs`, with no UI and no disk access beyond asking
whether a name is taken.

## File operations: progress and history

Every copy, move, delete, rename and new folder goes through the shell's
`IFileOperation` and is written to the operation history (`Ctrl`+`H`, the clock icon at
the top right; `history.jsonl` beside `settings.json`, the last 500).

A copy, move or delete also gets a **toast** at the bottom-right above the status bar while it runs: what
it is and where it goes, a progress bar with the percentage and the item being worked
on, then the result -- done in green, failed in red with the shell's error, cancelled in
amber -- for 4 seconds (10 for a failure), or until its x is clicked. Clicking a toast
opens the history. Several operations at once stack. Rename and new folder get none:
they finish before a toast could be read.

- The progress comes from the shell itself, an `IFileOperationProgressSink` advised on
  the operation (`Shell/Interop/FileOperationProgress.cs`): `UpdateProgress` for the
  fraction and the per-item callbacks for the count and the current name. The shell calls
  back once per item, which for a folder of small files is many thousands of calls, so
  reports go out at most ten a second and an item's name is only read when one is due.
- The shell's own progress dialog still appears for a long operation: it is where the
  user pauses, cancels and answers "replace or skip", which the toast does not try to be.
- Anchoring toasts at the bottom-right keeps panel tabs, toolbars and column headers
  clickable during transfers; each result timer is a one-shot that stops as it fires, so
  nothing stays armed once the toasts are gone.

## Search

The magnifier in the toolbar, or `Ctrl`+`E`, opens a search window over every file and
folder name on every fixed drive. [Everything](https://www.voidtools.com/) answers when it
is running. Without it, the app's own index answers -- nothing needs to be installed --
and it understands the commonly used part of Everything's syntax, so a query means the
same either way (the `?` in the query box lists it):

| Query | Means |
|---|---|
| `word word` / `a \| b` / `!word` / `"two words"` | all of / either / not / a phrase with its space |
| `*.pdf`, `report?` | wildcard over the whole name |
| `D:\Projects\ .dwg` | a term containing `\` is matched against the full path |
| `path:src`, `parent:C:\dir` (`infolder:`) | in the full path / directly in that folder |
| `folder:`, `file:`, `folder:2026` | only folders / only files, alone or with a word |
| `ext:pdf;docx` | by extension |
| `size:>10mb`, `size:1mb..5mb`, `size:huge` | size, with `> >= < <= =`, ranges, and Everything's size words |
| `dm:today`, `dm:thisweek`, `dm:2026-11`, `dm:>2026-01-01` | date modified, the same way |

`regex:`, `content:`, `dupe:` and Everything's other functions are matched as plain text
by the index, so they find nothing rather than something unexpected; they need
Everything. Measured on 1.73 million items: a name or an extension in 9-12 ms, a path
query or the folder column in about 60-95 ms (each folder's path is built once per
search, and only when the query reads paths or the rows are ordered by folder), and a
one-letter query matching 943,000 items in 40 ms -- which was 376 ms until the scan
stopped ordering matches the window was never going to show.

- **No DLL.** The app speaks Everything's IPC (`QUERY2` over `WM_COPYDATA`,
  `Explorer.Shell/EverythingIpc.cs`) itself instead of shipping `Everything64.dll`. The
  replies come back to a message-only window (`Search/EverythingConnection.cs`) that
  exists only while the search window is open; each query carries a fresh reply id, and an
  answer to a query the user has typed past is dropped. The query is sent with
  `SendMessageTimeout` (abort if hung, 1 s), and a reply that has not come in 3 s counts as
  no Everything.
- **The app's own index** (`Core/Search/FileIndex.cs`, run by
  `Search/FileIndexService.cs`) is used whenever Everything does not answer -- not
  installed, or only its service running with no Everything window in the session. Its
  query language is plain words, all of which must appear in the name in any order
  ignoring case, plus the syntax above (`Core/Search/SearchQuery.cs`).
  - **Layout.** A node per file or folder as parallel arrays, all names in one character
    pool, parent and child links so one folder can be rescanned in place. Measured on the
    machine it was written on: 1,730,947 items, 119 MB on disk, 193 MB of heap.
  - **Life cycle.** Nothing happens until search is first opened. Then the saved index
    (`index.bin` beside `settings.json`) loads in 46 ms and answers at once, while the
    drives are walked again on below-normal-priority threads into a fresh index that
    replaces it and is saved. That walk is nobody's business: a loaded cache is a whole
    index, as of when it was saved, so nothing on screen says it is being updated and no
    search is re-run while it reads -- only when it finishes does an open window ask once
    more. The first build on a machine with no cache is the other case, and the only one
    the window calls partial: it fills the live index, says so in the status line, and a
    search sees what has been read so far and re-runs as the build goes on. After a build
    one aggressive collection hands the walk's garbage back to Windows (it held 530 MB
    private for minutes without it; 211 MB with it, against 103 MB for the app with no
    index).
  - **Walking** a root reads folders on as many threads as the machine has cores, capped
    at 8, and reads each folder before it takes the write lock. Reading a folder is almost
    all waiting -- roughly 400 us of open, read and close, plus whatever the virus scanner
    adds -- so threads overlap it rather than adding anything. Measured on C:, 898,000
    rows: 8.6 s on one thread against 2.2 s on eight over the same warm cache. End to end
    over seven drives and 1.73 million rows, one of them a SATA HDD and two of them USB:
    2.9 s to walk the lot warm, 82 s for a cold first build, which is the disks answering
    rather than anything here. The directory buffer is not where the cost is -- 4 KB to
    256 KB all measured within noise of each other -- so it is left as Windows sets it.
  - **Ordering** is a shortlist per scanning thread: a heap of the best rows it has seen,
    as many as the search will show, whose root is the worst of them. A match that will
    not be shown costs one comparison against that root and is then forgotten, and only
    the shortlists are sorted at the end. Every key falls back to the name and then to the
    row number, so the order is total: which rows come first does not depend on how the
    scan divided the index between threads.
  - **Kept current** by one recursive `FileSystemWatcher` per drive, coalesced like every
    other burst (150 ms quiet, 1 s cap) into one rescan per changed folder; a deleted
    folder hides its subtree at once, and compaction drops the dead rows when the index is
    saved. A watcher that overflowed has lost events, so the drives are walked again.
    Something on a system drive changes every few seconds (browser caches, event logs);
    those rescans take 0-8 ms each, about 0.1 s of CPU a minute. An open search window
    re-runs its query on its own only while its rows came from an unfinished build:
    redrawing the list on every change kept a core busy while nobody touched anything.
  - `EXPLORER_INDEX_LOG=<file>` logs each load, build (time, heap, cache size) and
    rescan.
- **Pinning** (`Ctrl`+`P`, or the pin in the query box) turns the query into a chip and
  empties the box: what is typed next searches within the pinned results, and pins stack.
  Each part is parsed on its own and ANDed, so an `|` in one cannot reach into the next;
  Everything gets the same as `<pin> <query>`, its own grouping. `Backspace` in an empty
  box takes the last pin off, the chip's x takes any one off, and `Esc` clears the query,
  then the pins, then closes the window.
- **Saved searches** are the sidebar of the search window. The star (or `Ctrl`+`B`, as for
  a folder bookmark) asks for a name -- proposing the search itself -- and saves the pins
  and the query together; the star is filled while the search on screen is a saved one,
  and pressing it then forgets it. Clicking a saved search runs it with its pins;
  right-click renames or removes it. They live in `settings.json` (`SearchFavorites`); a
  file from before they had names (`SavedSearches`, bare queries) is read once and each
  query becomes a search named after itself.
- Typing is coalesced by a timer that stops as it fires, and each search cancels the one
  before it. The wait is as long as the engine needs and no longer: 30 ms after a search
  that answered in under 60 ms, which both engines normally do (Everything in about a
  millisecond, the index in tens), and the 150 ms the rest of the app coalesces bursts on
  after one that took longer, so typing cannot queue one scan behind another. A second of
  typing searches anyway. Results are capped at 2,000 rows; the status line gives the full
  count.
- `Enter` opens the row (a folder opens in the active panel), `Ctrl`+`Enter` or *Show in
  panel* opens its folder in the active panel with the item selected, so copy to the other
  panel and the rest take over from there. Rows drag out to a panel or anywhere that takes
  files, and right-click gives the native shell menu plus *Show in active panel* and
  *Copy path*. Clicking a column header sorts -- through Everything's own sort, or by
  asking the index again in the new order.
- The list takes a multiple selection (`Ctrl`/`Shift`+click, `Ctrl`+`A`) and acts on it
  the way a panel does, whatever folders the rows are in: `Ctrl`+`C` / `Ctrl`+`X` put them
  on the clipboard as files, for a paste into a panel or File Explorer; `Ctrl`+`Shift`+`C`
  as quoted paths; `Del` sends them to the Recycle Bin and `Shift`+`Del` deletes them
  outright, both as one `IFileOperation` with the shell's own confirmation, a toast and an
  entry in the history. The deleted rows -- and any row under a deleted folder -- then
  leave the list without a new search, because neither Everything nor the index has heard
  of the delete yet when it finishes and a search at once would bring them back; the
  selection moves to the row that took the first one's place. The status line's count is
  the search's and is not lowered.

## Backup

The toolbar's backup button, or `Ctrl`+`Shift`+`B`, opens a window for full-copy
backups of a folder into dated folders.

- **Profiles** are the sidebar: a name, a source folder and the folder its backups go
  in. `+` makes one (its source starts as the active panel's folder); right-click renames
  or deletes. The fields edit the selected profile directly and it is saved when a field
  loses focus or a folder is picked (*Browse...* or *Active panel*). Kept in
  `settings.json` (`BackupProfiles`).
- **What to leave out**, per profile: extensions, file names and folder names, one line
  each, separated by commas. `tmp, bak` skips every `.tmp` and `.bak` (the dot and a
  leading `*` are optional); `Thumbs.db, ~$*` skips those files; `node_modules, .git`
  skips those folders **and everything in them** -- the scan never even reads them, so
  a rule on a folder is the cheap one. File and folder rules take `*` and `?`. A rule is
  matched against the name alone, never the whole path, so moving the source folder
  cannot change what it means; and a space separates, like a comma, so a rule cannot
  contain one (`Program*`, not `Program Files`). The rules apply to the source only,
  never to the previous backup being compared with: the first run after you add one
  therefore lists what it now leaves out as **deleted**, which is exactly what has
  happened. Every backup's `backup.log` records the rules that were in force, because a
  backup that quietly lacks files is worse than no backup.
- **Start backup** works in two steps. First the source and the previous backup are read
  and compared, off the UI thread, and the counts are shown with a box for an optional
  comment -- plain `Enter` backs up without one, *Cancel* (or `Esc`) drops it with nothing
  written. Then everything is copied into `<target>\yyyy-MM-dd` (a second backup that day
  is `yyyy-MM-dd_2`, and so on), with progress and a Cancel that stops between files.
- **Compared with what.** The most recent *completed* backup in the target, by relative
  path, size and modified time (2 s apart counts as the same, for FAT and exFAT). It is
  what is actually in that folder that counts, so a file that failed to copy last time
  shows as added now. A cancelled backup is incomplete and is never the baseline. The
  window lists the changes grouped as added, deleted, changed, and the earlier backups in
  the target with their comments and counts (double-click opens one in the panel).
- **The log**, `backup.log` in each backup folder: a few `# key: value` lines the app
  reads back (status, start, comment, counts), then the same in the app's language, then
  every added, deleted and changed path, every skipped one (junctions and other reparse
  points are not followed) and every error. UTF-8 with a BOM, for Notepad.
- **Refused:** a missing source, no target, and a target that is the source or inside it,
  where every backup would copy the ones before it.
- Copying is `File.Copy` per file (`Core/Backup/BackupEngine.cs`) rather than the shell's
  `IFileOperation`: the destination is always a folder that did not exist a moment
  before, so there is no conflict for the shell to resolve, and the log needs a result
  per file. `CopyFile` keeps the modified time, which the next comparison relies on.

## Panels, tabs and settings

- **Layout** (toolbar): one panel, two side by side, two stacked, three side by side, three with one large panel on the left or right and two stacked beside it, or 2 x 2. Growing
  the layout opens new panels on the active folder; shrinking closes the trailing panels.
  Each one is offered as a small diagram of itself, in the menu and on the settings
  page, both drawn by `LayoutGlyph` from one description of the arrangement:
  "three panels, large left" is a sentence to decode, the picture is not.
- **Tabs**: every panel has its own tabs, each a full independent view with its own
  history, sort and filter. The visible one is marked by a bar along its top -- grey, or
  the accent colour when its panel is the active one -- plus a stronger fill and a bold
  label; the sides keep the ordinary card stroke, since a tab outlined on three sides
  reads as a box. `Ctrl`+`T` and *duplicate tab* put the new tab next to the one you are
  on, because they are about that tab; the **+** at the end of the strip puts it at the
  end, where the button is. A background tab stops watching its folder and catches up
  with one refresh when it is shown. Drag a tab header sideways to reorder the tabs.
  Right-click one for duplicate, pin, close unpinned tabs, a colour mark and copy path.
  A coloured tab shows its colour as a thin, faded bar while it is in the background;
  when it is the visible one the bar is full and the colour washes the tab behind its
  label, so marking a tab never hides which tab is showing.
  A pinned tab shows a pin instead of its close button and is skipped by `Ctrl`+`W`,
  middle-click and "close unpinned tabs"; unpin it to close it. Pins and colours are
  saved with the session.
  **When there are more tabs than the strip is wide**, the wheel scrolls it and a
  chevron appears beside the **+** listing every tab in that panel, the ones out of
  sight included; choosing one switches to it. The chevron is hidden while they all
  fit. Whatever picks a tab -- the list, `Ctrl`+`Tab`, a restored session -- scrolls it
  back into the strip, because the one tab you cannot see should never be the active
  one. The strip is also what gives way when the row runs out of room: **+**, the
  chevron and the other-panel mark keep their places at the right edge. They used to be
  squeezed out of existence by a strip that had taken the whole row.
- **The other panel** -- the target for copy/move-to and `Ctrl`+`Right` -- is the most
  recently used panel other than the active one. With two panels that is simply the other
  side; with three or four it is not obvious, so that panel shows a small mark at the end
  of its tab strip. In the quiet text colour and nowhere near the accent border that says
  which panel is active: the answer should be findable by looking, not demand to be
  looked at. The mark appears only from three panels up.
- **Synchronised browsing** (toolbar): entering a subfolder or going up in the active
  panel does the same in the other panels, where that folder exists. Unrelated jumps are
  not mirrored. Off at every start.
- **Zoom**: `Ctrl` with `+`, `-` or the wheel scales the rows of one panel -- 5% steps to
  150%, then 10% to 200%; `Ctrl`+`0` puts it back. It never goes below 100%. The size
  belongs to the panel, not to the tab, so switching tabs in that panel does not resize
  anything, and it is saved with the session.

  The keys act on the active panel and are handled by the window, so they work with the
  focus on a tab header or a toolbar button as well as in the list. The wheel acts on the
  panel under the pointer instead, as it does in a browser.

  Only the rows and their column headers scale -- not the toolbar above them. Scaling the
  whole card was tried first and took the breadcrumb with it: at 150% in a two-panel window
  the path bar had no width left and vanished, which is a poor trade for bigger text. The
  rows are what the zoom is for.

  It is a `LayoutTransform`, so the list is measured at its new size rather than stretched:
  the scrollbar knows how much there is, virtualization still realizes only what is on
  screen, and the rubber band and drop targets land where they look like they should. Row
  images are still fetched at their normal pixel size, so a zoomed thumbnail is a little
  soft.
- **Drives** (sidebar): the list follows the machine. `WM_DEVICECHANGE` -- a drive
  arriving or leaving, or a device node changing -- reloads it, so plugging a USB stick or
  mounting a VHD shows up without a restart. Probing drives happens on a worker, because
  `DriveInfo.TotalSize` on a disconnected network drive can block for seconds, and a reload
  in flight is cancelled when another arrives.

  The shell's own drive notifications are registered too (`SHChangeNotifyRegister` for
  drive added/removed and media inserted/removed, `Shell/DriveNotifications.cs`), the
  signal File Explorer redraws "This PC" from. A mounted ISO is a virtual CD drive whose
  letter arrives before its disc is ready, and the disc becoming ready raises no device
  message; without the shell's, a reload in between left a drive with no label or size.
  `EXPLORER_DEVICE_LOG=<file>` logs every message of both kinds and every list loaded.

  Those messages come in bursts -- one hub or one dock sends many -- so they are coalesced
  exactly the way folder events are: the window closes 150 ms after the last message but
  never later than a second after the first, so a long enumeration still shows the first
  new drive about a second in. Nothing is armed while no device is changing.

  Right-clicking a drive opens the shell menu for it (Eject, Format, Properties ...) plus
  *Open in new tab* and *Open in other panel*. When the shell cannot bind the drive -- a
  disconnected network drive, an empty card reader -- those two and *Open* are shown on
  their own rather than nothing at all, which is what the file list does in the same
  situation. For a network drive that fallback also carries *Disconnect*, since the
  shell's own *Disconnect* goes with the menu it could not build.
- **Network folders**: type `\\server\share\folder` in the address bar, bookmark it, or
  open it from the command line, and it is listed like any folder. `\\server` on its own
  lists the server's disk shares (`NetShareEnum` at level 1, which needs no rights beyond
  reaching the server; the `$` shares follow the hidden-files setting), and the
  breadcrumbs read `\\server > share > folder`, so *Up* from a share goes to its server.
  Mapped drives are in the sidebar as File Explorer writes them, `share (\\server) (Z:)`,
  the name read from the local connection table so a disconnected one still says where it
  goes. The button beside the *Drives* header opens Windows' *Map Network Drive* dialog.

  When a share refuses the user's own Windows credentials, the panel says so and offers
  *Connect with another account...*: Windows' credentials dialog
  (`WNetAddConnection3`, `CONNECT_INTERACTIVE | CONNECT_PROMPT`), with its own "remember"
  box. The app never sees a user name or a password. A bare server connects to its IPC$,
  as File Explorer does, which then serves every share on it.

  The rule that makes it safe is about time, not paths. `Directory.Exists` on a server
  that is switched off took **21 s** here (1.25 s for a name that does not resolve), so
  nothing on the UI thread may ask a network path a question. `NetworkPaths.ProbeAsync`
  answers a local path at once and a network one on a worker, giving up after 4 s with
  *unreachable* -- which is not *missing*: restored tabs on a share are kept without
  asking, a typed share is navigated to and listed on the worker, a live-refresh
  "folder gone" check counts an unanswered share as still there, and sync browsing checks
  its target the same way. The sidebar asks every network drive side by side under one
  4 s deadline, so a sleeping NAS holds the drive list back by that much at most, not 21 s.
  Whether a path is a network one at all costs nothing: a UNC path says so in its first
  characters, and a mapped letter is `GetDriveType`, which never leaves the machine.
- **Recycle Bin** (end of quick access): the bin with what it holds across every drive,
  `9 items, 1 KB`, from `SHQueryRecycleBin` on a worker (under a millisecond warm here).
  A click opens it in File Explorer, which is where items are restored -- the bin is the
  shell's virtual folder, not a path a panel can list. The right-click menu has *Empty
  Recycle Bin* (`SHEmptyRecycleBin` with no flags: Windows asks, shows its progress and
  plays its sound), greyed while the bin is empty. There is no global "bin on" switch to
  read -- each drive has its own setting and removable drives and shares have none -- so
  the entry only says *Off* when the documented `NoRecycleFiles` policy turns it off
  everywhere; per drive, the shell says so itself at the moment of a delete.

  The count follows the bin through `SHChangeNotifyRegister` on the bin's own folder
  (`Shell/RecycleBin.cs`), posted to the window and coalesced like the drive events, since
  emptying a full bin announces every item. A file sent to the bin was measured to arrive
  that way; a file taken out of `$Recycle.Bin` other than through the shell arrives with
  nothing, so the window also reads the bin again when it is activated -- which is when
  someone back from restoring in File Explorer looks at it. *Settings > General* hides the
  entry, and a hidden entry is neither registered nor read.
- **Settings** (gear): a window with three pages, applied as they are clicked -- no OK and
  no Cancel, because each control writes straight through to the view model, which saves
  the file itself.
  - *General*: the panel layout, whether the sidebar is shown, and whether quick access
    shows the Recycle Bin.
  - *View*: **row previews, off by default**, and hidden and system files. Previews are the
    one feature here that costs I/O per row -- a shell call per file, where an icon is one
    call per file type for the whole folder -- so the app starts without them and the user
    opts in. Turning either on reaches every open tab at once, background tabs included.
    Each panel's toolbar still toggles previews for itself, as a look rather than a
    setting, and that override is not saved.
  - *Keyboard shortcuts*: the function-key scheme, the shortcuts the user chooses, and the whole
    list of shortcuts. The function-key half of that list is generated by asking
    `KeyMap.Resolve` about each key, so it cannot drift from what the keystroke actually
    does.

    Five keys are the user's to choose (`ChosenShortcut`): open a terminal
    (`Ctrl`+`Shift`+`T`), copy to the other panel (`Alt`+`C`), move to the other panel
    (`Alt`+`M`), search (`Ctrl`+`E`) and backup (`Ctrl`+`Shift`+`B`). Press *Change*, then the combination, or *Clear* to turn one off. They are
    checked first in the window's key handler, so a combination that is already bound
    would not share the key but take it -- `KeyMap.FindConflict` therefore refuses it and
    names what already uses it, including another chosen shortcut. The check is built from
    `Resolve` and from the same fixed list the reference page prints, so a key that moves
    is still found.
  - *General* also carries the **language**: match Windows, English or Korean. See
    [Language](#language).
- **Saved between runs**: layout, key scheme, language, the chosen shortcuts, row
  previews, hidden items, sidebar visibility, bookmarks, the grouping of the last 200
  folders you grouped, each panel's zoom, the window placement, and the
  open tabs of every panel with their pins, colours and **sort order**, in `%LOCALAPPDATA%\Explorer\settings.json` (or the folder in
  `EXPLORER_DATA_DIR`). Written when one of those changes and on close, never on a
  timer. A file that fails to parse is copied to `settings.bad.json` before defaults are
  used, so a typo never silently destroys bookmarks. Paths given on the command line win
  over the saved tabs.
- **If it ever crashes**: the exception goes into `crash.log` in the same folder --
  when, which thread, the file that was in Quick Preview, the stack -- and the open tabs
  are saved on the way out, so the next launch comes back where you were. They are
  otherwise written only on a clean close, which a crash never reaches. An exception
  loose on the preview thread is recorded and swallowed: one preview failing is not a
  reason to take the window down. Anywhere else the process is still allowed to die,
  because carrying on from a state nobody understands is worse than starting again.

## Language

The app speaks English or Korean, chosen in Settings > General, and switches **live**: no
restart, no reopened windows, nothing lost.

It works the same way the theme does. `Themes/Strings.en.xaml` and `Themes/Strings.ko.xaml`
are ResourceDictionaries of plain strings that must stay key-for-key identical, and
`Loc.Apply` swaps one merged dictionary for the other. Every label in XAML reads its text
with `DynamicResource`, so the live visual tree just re-renders. The self-test compares the
two key sets, because a key only one file defines is a control that renders its own key
name -- and only in the other language, which is exactly the sort of thing nobody checks
twice.

Text that is composed rather than bound -- the status line, the menus built on click, the
generated shortcut list, the group headers -- cannot use `DynamicResource`, so it calls
`Loc.Text` and rebuilds on the `Loc.Changed` event. A panel that is grouped is re-sorted on
the way through: a group header's label is what gathers its rows, so the groups themselves
change with the language. `Explorer.Core` has no resources of its own and keeps the English
wording as its fallback, with the app handing it a lookup (`EntryGrouping.Localizer`).

**What stays in Windows' language, whatever this is set to**: the native context menu, the
Properties dialog, shell type names in the Type column (and therefore the type group
headers), drive labels, and the text of any error the shell reports. Those come from
Windows already translated, and re-wording them here would make the app disagree with File
Explorer on the same machine.

## Theming

The window uses the real DWM Mica backdrop (`DWMWA_SYSTEMBACKDROP_TYPE`) plus the
immersive dark title bar, with WPF's built-in Fluent theme via `ThemeMode="System"`. On
Windows 10, or Windows 11 before build 22621, the Mica call fails harmlessly and
`MainWindow.ApplyWindowChrome` paints a solid theme background instead.

Light and dark live in `Themes/Palette.Light.xaml` and `Themes/Palette.Dark.xaml`, which
must stay key-for-key identical: `App.ApplyPalette` swaps one merged dictionary for the
other, and every colour is consumed through `DynamicResource` so the live visual tree just
repaints. The light palette's text is darker than the Fluent defaults (primary F2,
secondary C2, tertiary 99 alpha over black, against E4 / 9E / 72): the defaults read washed
out in the type, size and date columns and on background tabs.

## Roadmap

| Phase | Scope | State |
|---|---|---|
| 0 | Solution skeleton, Mica window, split layout | done |
| 1 | Fast listing, virtualized list, columns, sort, grouping, breadcrumb, history, keyboard nav | done |
| 2 | Async shell icons and thumbnails (bounded worker pool, memory LRU), real shell type names, quick filter | done |
| 3 | `IFileOperation` copy/move/delete, drag and drop, clipboard, inline rename, multi-select | done |
| 4 | Native `IContextMenu`, properties dialog, Open With | done |
| 5 | Tabs, N panels, panel sync, commander keys, bookmarks | done |
| 6 | `ReadDirectoryChangesW` live refresh, search (Everything IPC), preview panel | live refresh and search done; preview next |
| 7 | Settings UI, portable/installed split, installer, Velopack updates | settings window done; the rest next |
| 8 | Archive support, folder compare, bulk rename | |

### Deliberate scope decision in phase 2

The roadmap originally said "LRU + disk cache". **Only the memory LRU was built, on
purpose.** `IShellItemImageFactory` already reads and populates the Windows thumbnail cache
(`thumbcache_*.db`), so our own disk cache would be a second copy of the same bytes,
written with extra I/O, needing its own invalidation and its own portable-vs-installed
location. The memory LRU holds 1,024 per-file images; everything below it is the shell's
own cache doing its job.

### Known gaps

- **A live refresh can still interrupt an inline rename**, about one run in five.
  `OnDirectoryChanged` refuses to *start* a rescan while `RenamingEntry` is set, but a
  rescan already in flight when the edit box opened publishes its result anyway, and the
  new row appears under the user mid-edit. The fix is to re-check where the listing is
  applied, not only where the scan is started. `--selftest` names the two failure modes
  apart: "edit never opened" is the test racing, "the new row appeared mid-rename" is this.
- Virtual shell namespaces (This PC, Recycle Bin, Network, zip-as-folder) are not browsable
  yet. `\\server` and its shares are (see Network folders), but discovering the machines on
  the network, File Explorer's *Network* folder, is not: a server has to be named. The planned approach is hybrid: raw Win32 for real filesystem paths, `IShellFolder`
  only for virtual namespaces. Going all-COM is what makes other managers slow; going
  all-Win32 means those locations cannot be opened at all.
- The native context menu parses one PIDL per selected item. That is instant for
  normal selections but takes noticeable time for a Ctrl+A over tens of thousands of
  files. Building the menu from an `IDataObject` (`SHCreateDataObject`) would avoid it.
- Items created from the shell's *New* submenu (other than folders, which we intercept)
  appear after the panel refresh but are not opened for renaming, because that needs a
  shell view site we do not implement.
- If the shell cannot bind a path, right-click falls back to the app's own WPF menu.
- Live refresh rescans the whole folder rather than patching changed rows. That is a
  few milliseconds locally but a full round trip on a slow share; an incremental update
  from the event names would be the next step if that matters.
- A multi-selection larger than 5,000 rows (other than select-all) keeps only the focused
  row across a live refresh.
- Some network file systems do not support change notification; those panels silently
  stay on manual refresh (F5).
- Undo belongs to the shell, not to us: operations join the File Explorer undo stack, but
  there is no Ctrl+Z inside this app.
- Sort order and a panel's own preview override are not saved, and neither are panel
  sizes; grouping is, per folder, and the app-wide answers from the settings window are.
  Shortcuts
  cannot be rebound -- the Keyboard shortcuts page is a reference with one choice on it,
  the function-key scheme.
- Two languages, English and Korean. A third is a third `Strings.*.xaml` plus an entry in
  `AppLanguage`; nothing else knows how many there are. Dates and sizes are formatted by
  the current culture, which follows Windows rather than this setting.
- Columns keep the width they are given, so a panel narrow enough -- or zoomed far
  enough, which is the same thing to the list -- clips the trailing ones. Widen the panel,
  use fewer panels, or zoom back out. Columns that hide themselves when they do not fit
  would be the fix.
- Tabs can be reordered by dragging within their panel, but not dragged to another panel.
- The List and Small icon columns are as wide as the panel allows, not as wide as the
  longest name: File Explorer measures its content, which cannot be done without
  measuring every name in the folder. Tiles and Content views are not offered at all.
- A grouped List view lays its tiles out in rows rather than columns, because a column is
  filled against a viewport height that a group does not have.
- Folders never get thumbnails, only the generic folder icon. Picture folders could show a
  preview, but it costs a per-file shell call on every directory row.
- The quick filter matches names in the current folder only. Recursive search is phase 6.

### Portable and installed, planned for phase 7

```
portable.ini next to the exe, and the folder is writable
  -> portable: settings, caches and thumbnails in Data\ beside the exe
  -> no registry writes, no shell extension registration
otherwise
  -> installed: %LOCALAPPDATA%\Explorer\
```

Portable ships as `PublishSingleFile` + `SelfContained`; the installer is Inno Setup, with
Velopack for updates (disabled in portable mode).

## License

MIT License. See [LICENSE](LICENSE) for details.
