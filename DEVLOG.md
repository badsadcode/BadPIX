# BadPIX devlog

The pretty version, with pictures, lives on the website: https://badsadcode.github.io/BadPIX/#devlog
This is the short version for the repo.

## #1 · 2026-12-04 · "A plan, a logo, and this website"

**Did:** product brief, architecture proposal after studying BadCUT (C#/.NET 10, WPF shell, Direct3D 11 canvas, sparse
tiles, LittleCMS later), friendly README, GitHub Pages site.
**Blooper:** Sage answered the first message from the pictures alone and asked questions the brief already answered.

## #2 · 2026-12-04 · "The first brush stroke"

**Built:** native D3D11 canvas inside WPF, Windows Ink pen input with full sample history, experimental WinTab,
pen diagnostics, sparse 256 px tiles with tile-reference undo, GPU brush tested pixel-for-pixel against a CPU reference,
zoom/pan/rotate/mirror, colour picker, open via WIC, export PNG/JPEG/TIFF/BMP. 25 tests, Windows CI.
**First art:** Tom's cartoon face, drawn with a found-in-a-drawer Waltop tablet (pressure and tilt work).
**Bloopers:** two tests had wrong hand-calculated expectations (the code was right); Shift+wheel arrives as a
horizontal wheel on Windows.

## #3 · 2026-12-04 · "The studio signs its name"

**Did:** own dark title bar like BadCUT (with its measured maximise fix). Pen → screen timing now counts only frames
that changed the picture: ~12–16 ms average with Tom's pen.
**Blooper:** the first latency number (60 ms) was a measuring bug, not a slow canvas.

## #4 · 2026-12-04 · "The case of the vanishing mouse clicks"

**Fixed:** after using the pen on the colour picker, WPF's pointer stack kept thinking the pen was in range (it had
left over the canvas child window) and dropped every real mouse click. WPF now gets no pen handling at all; the pen
acts as a mouse over panels and the canvas reads raw `WM_POINTER`. Found with a new opt-in input trace
(`BADPIX_TRACE_INPUT=1`). Also fixed a real but innocent mouse-capture bug on the canvas along the way.
**Blooper:** a synthetic-pen test tool used different screen coordinates than assumed, landed on Tom's other monitor
and started an Explorer copy of a folder into `docs/`. The partial copy was deleted, the original was untouched,
and test tools no longer run on the live desktop.

## #5 · 2026-12-04 · "Layers, and never losing your work"

**Built:** layers (opacity, 13 blend modes, hide, rename, lock transparency/pixels, add/duplicate/delete/reorder/merge
down, all undoable), a Layers panel with thumbnails, the `.badpix` project file (atomic saves, backups, refuses files from
a newer BadPIX), background saving, autosave every two minutes and crash recovery. GPU compositing of all layers in a
compute shader, every blend mode checked against the CPU reference. 52 tests.
**Checked by hand:** layers, Difference blending, opacity undo as one step, save → reopen, and a deliberate crash →
"Recover unsaved work?" → the stroke came back.
**Blooper:** the test save dialog ignored the typed path and saved `Untitled.badpix` onto Tom's Desktop. Moved away
again; the typing went through the clipboard, so Tom's clipboard may have been replaced.

## #6 · 2026-12-04 · "Folders and stencils"

**Built:** layer groups (nested, opacity, blend modes, pass-through), masks on layers and groups painted with the
brush, group/ungroup, moving in and out of groups, apply/delete/disable mask, flatten, `.badpix` format 2 (still reads
format 1). GPU compositor rewritten to run the layer tree as an op list; checked against the CPU reference. 62 tests.
**Checked by hand:** creating a group with Ctrl+G (pass-through, indented in the panel). The mask test by hand got
interrupted (Tom was using the computer), so masks are covered by the automated tests only for now.
**Blooper:** two new panel buttons silently didn't appear: the icon characters in the source were stored as raw glyphs,
so a text replacement looking for `` found nothing.

## #7 · 2026-12-04 · "Marching ants"

**Built:** selections: rectangle, ellipse, lasso, polygon lasso, magic wand; add/subtract/intersect; select all, invert,
feather, grow, shrink; painting clipped to the selection on the GPU (checked against the CPU reference); delete, fill,
cut/copy/paste (PNG with transparency, other apps' images too), mask from selection; animated marching ants.
72 tests.
**Checked by hand:** rectangle, ellipse, add mode, marching ants, a brush stroke staying inside an ellipse, magic wand on
a stroke, Delete.
**Bloopers:** the new tool icons came out as empty boxes (the icon font has no ⬚ ◌ ➰ ⬠ ✦), and "the stroke was
painted at 90 % opacity" fooled a test expectation for the second time this week.

## #8 · 2026-12-04 · "Everything can be bent"

**Built:** move tool (layers and selected pixels, arrow nudges), free transform (scale, rotate, stretch, perspective,
live GPU preview through the inverse transform), crop tool and crop to selection, canvas size with anchor, image size,
rotate and flip the canvas. Canvas size is now undoable state. 82 tests, including GPU preview vs applied result.
**Not checked by hand yet:** Tom was busy in Explorer, so this round rests on the automated tests.
**Bloopers:** a test called `(0, 0, 255)` "red" (it's blue: R, G, B), and another compared the invisible colour of fully
transparent pixels, which isn't kept.

## #9 · 2026-12-04 · "Moving the furniture"

**Why:** Tom worried that all the feature work might lock the interface in place. It wouldn't have (the engine never
knew about the UI), but the shell did repeat every action in three places: menu XAML, a key `switch`, and handlers.
**Built:** one command registry (every action defined once: title, shortcut, icon, enabled/checked state); menus,
toolbar, the shortcuts sheet and a **command palette** (Ctrl+Shift+P) are all generated from it. Shortcuts can be
changed in `%APPDATA%\BadPIX\keybindings.json`, and clashes are reported. One tool list drives the tool column, tool
shortcuts and the options bar. **Docking panels**: tabs, splitters, left/right/bottom zones, floating windows, hide/show
from the Window menu, Reset layout; the layout is saved. 100 tests.
**Checked by hand:** generated menus and toolbar, tab menu, docking Colour at the bottom, floating it, Window menu
check marks, Reset layout, the palette (filter, Enter runs the top match).
**Bloopers:** the Move tool icon came out as a plain rectangle (now ✥); the default Colour panel was too short to show
its hex field; and the brand-new palette opened with the exact white title bar Tom banned in #3.
