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

## #10 · 2026-12-04 · "Colours with an undo button"

**Built:** adjustment layers: levels, curves (all colours or one channel at a time), hue/saturation, exposure,
colour balance, brightness/contrast, invert. They recolour everything below them in their group without touching
pixels, with their own mask, opacity and blend mode. Per-channel ones run on the GPU as 1024-step lookup tables,
hue/saturation as maths; all seven matched the CPU reference on the first try. An Adjustments panel (sliders, a curve
editor), merge down burns an adjustment into the layer below, `.badpix` format 3. Also: the canvas now sets its cursor
for the pen too (Tom saw a ↔ splitter cursor stuck over the canvas after picking a colour). 120 tests.
**Bloopers:** two test expectations swapped blue and red (BGRA vs RGB) or forgot that 200 × 0.25 is 50; the app was
right both times. A "paste lands under the background" report from Tom couldn't be reproduced; it's a test now.

## #11 · 2026-12-04 · "Nothing falls off the edge"

**Built:** layers keep pixels that are moved or pasted past the canvas edge (up to one canvas size on each side), the
move preview shows them coming back, projects save them, growing the canvas reveals them. A two-monitor Print Screen
pastes whole. Move tool: click picks the layer under the pointer (with a red hover outline, like Affinity), Ctrl keeps
to one axis, Alt moves at quarter speed, a Transform button. Free transform: Alt from the centre, Ctrl+edge skew,
Ctrl+Alt symmetric distort, Ctrl+Shift+Alt perspective, and resize/rotate cursors per handle. 128 tests.
**Blooper (found by Tom):** crop, then Ctrl+Z → "BadPIX hit a bug". Undoing a crop put the old size back first and its
tiles after, and the tiles went to the GPU copy of the small canvas. Fixed, with a test of exactly that.

## #12 · 2026-12-04 · "Our own icons"

**Built:** 85 icons and 4 cursors drawn by Codex from a brief (docs/ICONS.md): SVG, one colour, read by a small SVG
reader in the app and drawn in the current text colour. Commands find their icon by name. Tools that share a shortcut
share one button (rectangle/ellipse, lasso/polygon): press and hold for the others, like Affinity. 133 tests.
**Bloopers:** the tool icons first didn't show at all (their button drew its content as text), then came out nearly
black (Windows' default radio button colour; Tom spotted it), and undo/redo were invisible because they still asked
for their old font glyph by name. Menus had never shown icons at all: the menu template had no place for one.

## #13 · 2026-12-04 · "True colours (part one)"

**Built:** colour profiles. An opened picture keeps the profile it was saved with (sRGB, Display P3, Adobe RGB…), so no
colours are lost on opening; projects store it (`.badpix` format 4), exports embed it (PNG, JPEG, TIFF; BMP gets sRGB
pixels). The screen is corrected for the monitor the window is on: BadPIX reads the monitor's profile from Windows and
the GPU converts picture → monitor (tone curves, matrix, inverse curves; matches the CPU within one level). Image ›
Convert to profile / Assign profile (undoable), View › Colour-correct the screen (to compare), clipboard images
converted to and from sRGB for other programs. Our own ICC reader/writer for matrix-and-curves profiles (sRGB, P3,
Adobe RGB, almost all monitors); others fall back to Windows' converter. Meet **Nerah**, the Bad Ideas Works character,
whose pictures are now our test photos. 151 tests.
**Checked by hand:** Nerah's WebP photos open as sRGB, and on the DELL the status bar says "screen: DELL P2714H Color
Profile, D65" (its profile is read and used). Switching the correction off to compare by eye got interrupted (Tom was
dictating), so that comparison rests on the GPU-vs-CPU test for now.
**Bloopers:** WPF quietly converts colours while decoding unless told not to (so the first round trip changed the
pixels); the WebP codec reads the profile only after the file was closed (crash); WPF keeps the temporary profile file
open after saving; and one test expected an 8-bit sRGB → Adobe RGB → sRGB round trip to be lossless, which the exact
maths says it isn't (up to 12 levels in near-black channels: 16-bit, part two, is the cure).

## #14 · 2026-12-04 · "True colours (part two): 65,536 shades"

**Built:** 16 bits per channel, everywhere and always: tiles, GPU pages and composite, brushes, masks, transforms,
adjustments, colour conversion, undo, `.badpix` format 5 (older 8-bit projects still open, expanded exactly). One pixel
format instead of an 8-/16-bit switch: half the code paths, twice the memory. 16-bit images open with all their steps;
export offers PNG/TIFF at 16 bits. 157 tests (6 new: a wide-gamut round trip that lost 12 levels at 8 bits now comes
back within one, 16-bit files come back value for value, the GPU composite keeps > 256 levels and matches the CPU).
**Checked by hand:** Nerah's dark portrait (status bar: "16-bit RGBA · sRGB") under a brutal shadow-lifting curve, and
a brush stroke on the curve's mask, undone again.
**Bloopers:** an edit script deleted `PixelRect` along with the old tile code; only three of 151 tests failed after the
switch, all three of them tests reading pixels the 8-bit way; and "click the window to bring it forward" started a
second copy of BadPIX instead.

## #15 · 2026-12-04 · "More than one brush"

**Built:** a brush engine. Image tips with mip levels (chalk, bristles, splatter; generated by code, so they never
change), tip angle and roundness (flat markers), tips that follow the stroke, seeded randomness (size, angle, scatter:
the same stroke always gives the same dabs), paper grain the paint catches on (paper, canvas). Eleven built-in
brushes (`BrushLibrary`): hard and soft round, airbrush, pencil, ink, marker, charcoal, chalk, bristle, splatter,
textured. A Brushes panel (docked left) with a preview stroke per brush, painted by the real engine. Tips and grain are
read by hand-written filtering on both GPU and CPU, so every brush matches the CPU reference within one level, live
and committed (tested). 171 tests.
**Checked by hand:** the panel and its previews. Painting with the new brushes by hand got interrupted (Tom was
dictating), so the strokes themselves rest on the GPU-vs-CPU tests for now.
**Bloopers:** a test called the canvas grain "seamy" because the weave jumps at every thread, the tile edge included
(the fair test: the edge jumps no more than anything inside does). And Windows keeps refusing to let a test window come
to the front while Tom works; the trick is to minimise and restore it.

## #16 · 2026-12-04 · "Closer to the concept art"

**Built:** a round of the concept mockup. Document tabs above the canvas (several pictures open at once, each with its
own view and autosave; Ctrl+Tab, Ctrl+W, middle click closes; the empty start picture is replaced by the first file
you open). A bar under the canvas: zoom with presets, fit, 100 %, rotate, mirror, and the picture's size, depth and
colour profile (click it to convert or assign). Navigator (the whole picture with the visible part outlined, turned
with a rotated view; click or drag to go there, slider to zoom) and Histogram panels. A changeable accent colour
(BadPIX red by default, BadCUT purple one click away, or any hex). And a proper Settings window (Edit › Settings,
Ctrl+,): sections on the left, a search over all of them, every change applied and saved at once. Only settings that
really work: autosave interval, undo memory, accent, reset layout, colour-correct the screen, profile for new
pictures, what to do with pictures in another colour space, Move picks layers, Windows Ink/WinTab, pressure response
(soft/normal/firm), and every shortcut (click, press the new keys; Backspace removes, Esc keeps; reset all). Shortcut
files now hold only what you changed, so new built-in shortcuts still arrive. Our own mip-map shader replaces
Direct3D's, which on some drivers filled only the first layer of the composite (the navigator's small picture came out
blank there). 175 tests.
**Not yet checked by hand:** Tom's screen was locked when the test copy started, so this round rests on tests for now
(the navigator's picture read from the GPU, every Settings section has rows, search finds pressure under Pen and undo
under General, shortcuts save and reset). Clicking through tabs, footer and Settings is the first thing next time.
**Blooper:** Sage's first try at the Settings window got cut off mid-way; "Try again" was the whole bug report.

## #17 · 2026-12-04 · "Drag it where you want it"

**Built:** after Tom's first try of the new build ("Drag and drop the layers"; "drag them out and drop them in"). Panels
now dock by dragging their tab: onto another pane's tabs (it joins them, at that spot; along its own strip it
reorders), onto the top or bottom quarter of a pane (a new pane there, sharing the space), onto the canvas's left,
right or bottom edge (a new pane on that side), or anywhere else to float in its own window. Dragging a floating
window back by its title bar over a target docks it. A see-through highlight shows where it will land (its own little
window, because nothing WPF draws can cover the canvas). Layers drag too: a line shows where the layer goes, indented
to the level it joins; a box around a group means "into this group, on top". One undoable step; groups can't go into
themselves. 181 tests (6 new for the layout and layer moves).
**Not yet checked by hand:** Tom is trying this build.
