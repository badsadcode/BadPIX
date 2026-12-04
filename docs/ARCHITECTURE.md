# BadPIX architecture

*Studio motto #001: "Code shall remain understandable to whichever AI inherits this mess."*

**Status:** 2026-12-04. Increment 1 (the canvas) is implemented; see "Implementation status" at the end for what
differs from this plan so far. Sections marked **[decide]** need Tom's call;
sections marked **[verify]** are decisions that the first canvas increment must confirm with measurements before we
build on them. When a decision changes, edit this file and say why — don't let it rot.

Inputs: the product brief ([BadPIX.md](BadPIX.md)), a review of BadCUT at commit `0f7e5bb` (2026-12-03), and the
development machine (Windows 10 Pro 22H2, RTX 3080, 32 GB RAM, .NET SDK 9 and 10 installed).

---

## 1. Summary of the decision

| Layer | Choice | Main alternative rejected |
|---|---|---|
| Language / runtime | **C# on .NET 10**, self-contained Windows x64 build | C++/Qt (Krita's stack) |
| UI shell | **WPF** for panels, menus, dialogs, docking | WinUI 3, Avalonia, WebView2 |
| Canvas | **Our own child HWND** inside WPF (`HwndHost`) with a **DXGI flip-model swap chain**; all on-canvas overlays drawn by us | WPF `D3DImage`; drawing the canvas with WPF |
| Pen / touch input | **Win32 `WM_POINTER`** on the canvas HWND, reading the full sample history (`GetPointerPenInfoHistory`), plus a **WinTab** backend for tablets whose drivers need it | WPF stylus events |
| GPU API | **Direct3D 11** (Vortice bindings), compute + pixel shaders, WARP fallback | Direct3D 12, Vulkan, Skia-only |
| Text & vectors | **Direct2D + DirectWrite** on the same D3D11 device | SkiaSharp, HarfBuzz+FreeType |
| Colour management | **LittleCMS 2** (MIT) through P/Invoke; display transform baked to a 3D LUT on the GPU | Windows WCS only |
| Image I/O | **WIC** (built into Windows) for the baseline formats; dedicated libraries for EXR, WebP, AVIF/HEIF, camera RAW (LibRaw), PSD/ORA (our own readers/writers) | Magick.NET for everything |
| Document storage | **Sparse tiles**, immutable versions, structural sharing; GPU-resident working set with CPU-side durable copies | Full-layer bitmaps; CPU-only painting |
| Native file | **`.badpix`**: ZIP container with a versioned JSON document, compressed tile blobs and a merged preview PNG | SQLite, custom binary |
| Android companion | **Kotlin** native app, separate repo folder; TCP+TLS channels, pairing by QR code, works over USB via `adb reverse` | Flutter, QUIC |

The rest of this file explains why, and what that means in code.

---

## 2. What BadCUT gives us (and what it doesn't)

BadCUT is C#/.NET 10, WPF, Direct3D 11 through Vortice 3.8.3, GPL-3.0-or-later, 67 commits, with a clean split between
UI-free libraries (`net10.0`, tested on Linux CI) and the WPF app. Its own architecture doc is good and honest.

### Worth taking (copied in, with attribution, not referenced as a project)

| BadCUT piece | Use in BadPIX |
|---|---|
| `ProjectStore` — temp file + flush + parse-back check + `File.Replace` + 3 rotating backups, step-by-step JSON migrations, refuses files from the future | Same save discipline for `.badpix` |
| `Recovery` — per-session lock file (released by Windows even on a crash) so a second instance never mistakes a running one's autosave for crash leftovers | Same, unchanged in spirit |
| `CommandRegistry` + `Shortcut` (plain-letter shortcuts, JSON-customisable), command palette | Same; painting needs hold-to-switch tools on top |
| Panels torn off into their own windows, remembered per monitor, restored when a monitor disappears | Starting point for BadPIX docking |
| `Themes/Dark.xaml` (graphite theme), `ColorWheelControl`, `ColorSwatches`, `FontPicker` | Shared visual language: BadPIX should look like a sibling |
| `GpuDevice` — hardware device with WARP fallback, `BADCUT_GPU=warp` to force it in tests | Same pattern (`BADPIX_GPU=warp`) |
| `CubeLut` parser | Starting point; needs domain validation, 1D LUTs, `LUT_3D_INPUT_RANGE` handling and an exporter |
| Testing culture: GPU output checked against a reference path, real fixtures, "not yet (and not faked)" lists | Adopted as a rule (§12) |

### Not suitable for BadPIX, and why

* **The compositor.** It works on 8-bit BGRA frames, composites a whole frame per request, then **reads the result
  back to the CPU** into a WPF `WriteableBitmap`. That is fine for video preview at 1080p; it is far too slow for a
  painting canvas, where a brush dab must reach the screen in one frame without copying an 8K image through system
  memory. BadPIX keeps pixels on the GPU from dab to screen.
* **Undo by whole-project JSON snapshots.** Very good for a timeline (kilobytes), impossible for pixels (gigabytes).
  We keep the *idea* for the document tree (§5.4) and handle pixels separately.
* **FFmpeg.** Not needed for still images. We don't take it, so we don't inherit its licence or patent questions.

### Things noticed in BadCUT (not changed; suggested separately)

* `CubeLut.Parse` skips `LUT_3D_INPUT_RANGE` without applying it and doesn't check that `DOMAIN_MIN < DOMAIN_MAX`.
  A LUT with a non-default range would be applied silently wrong. Worth a small BadCUT fix; not touched from here.

### Independence

No project references, no shared NuGet package, no shared install. Code is copied with a header naming its BadCUT
origin and commit. If a piece later proves stable and useful to both, extracting a shared library is a separate
proposal. Interop with BadCUT goes through ordinary files (PNG/TIFF/EXR, `.cube`) and, later, documented
command-line arguments.

---

## 3. UI framework: WPF shell, native canvas

The brief asks to evaluate the UI framework separately from the image engine. The canvas is where nearly all the
hard requirements are (pen latency, frame pacing, 8K tiles, HDR later); everything else is panels and dialogs.
So the real question is: **which framework gives good panels while letting us own a native canvas?**

### Candidates

**WPF (chosen).**
+ Mature, studio-familiar, BadCUT's theme and controls carry over, good accessibility tree, mixed-DPI support
  (per-monitor v2 via manifest), native file dialogs, international text.
+ `HwndHost` lets us embed a real child window. Inside it we own a DXGI flip-model swap chain and the window
  procedure, so we get raw `WM_POINTER` messages and present at vsync with no WPF in the path.
− **Airspace:** WPF cannot draw *over* a child HWND. We accept this deliberately: brush outlines, selection edges,
  transform handles, guides and rulers are drawn by our renderer anyway (they must follow zoom and rotation
  exactly). Things that must float above the canvas (radial menu, on-canvas numeric HUD) are separate top-level
  popup windows, which WPF `Popup` already is.
− WPF's own stylus stack (WISP) can grab pen input for the whole window. **[verify]** In the first increment we test
  both: (a) leaving it on and handling pointer messages in our HWND, (b) the AppContext switch that moves WPF to
  the pointer stack. Pick whichever gives the canvas every pen sample with no WPF interference.
− No built-in docking. BadCUT's tear-off panels are a start; full dock/undock/tab-group layouts are our own work
  (a third-party docking library is possible, but their themes and licences need checking first).

**WinUI 3 (closest runner-up, rejected).** `SwapChainPanel` composes Direct3D inside XAML without the airspace
problem, and pointer events carry pressure and intermediate points. Rejected because multi-window/tear-off support
is still immature, unpackaged deployment of the Windows App SDK adds friction, the studio would lose BadCUT's WPF
work, and the airspace advantage matters little once we draw our own overlays.

**Avalonia (rejected).** Its real benefit is portability, which the brief explicitly ranks below Windows quality.
Embedding a D3D swap chain and getting full-rate pen history is less proven there, and nothing from BadCUT carries over.
Our engine libraries stay UI-free, so a future port is still possible.

**C++ with Qt (rejected).** The proven route (Krita). Rejected for development speed: the studio's knowledge, tooling
and the BadCUT code are C#. The performance-critical work happens in shaders, so C# isn't the bottleneck; where hot CPU
loops matter we use `Span<T>`, SIMD (`System.Runtime.Intrinsics`) and unsafe code, as BadCUT already does.

**WebView2 / web UI (rejected for the canvas, not needed for panels).** An extra browser process, memory cost, a
second rendering pipeline, and input latency we can't control. No advantage over WPF here.

---

## 4. Graphics: Direct3D 11

**Why D3D11 over D3D12/Vulkan:** our workload is 2D compositing, brush dabs and image filters: textures, compute
shaders and render targets. D3D11 does all of that with much less code; its drivers are the most mature, including
integrated Intel/AMD GPUs; WARP gives us a software device for CI and as a last resort; and **Direct2D/DirectWrite
work directly on D3D11 surfaces** (with D3D12 they'd need the 11-on-12 layer). D3D12's explicit control would help
with multi-GPU or very heavy async-compute scheduling, which we don't need. If we ever do, the GPU code sits behind
our own small interfaces.

**Bindings:** Vortice.Direct3D11 / DXGI / D3DCompiler / Direct2D1 / DirectWrite (MIT), the same family as BadCUT.
Shaders are written in HLSL and **compiled at build time** (shipping precompiled bytecode), not at startup as
BadCUT does; this makes startup faster and turns shader errors into build errors.

**Presentation:** flip-model swap chain (`FLIP_DISCARD`), frame-latency waitable object, maximum frame latency 1,
allow tearing when the display supports it (for a responsive pen in windowed mode). Render only when something
changed, then wait for the swap chain before drawing the next frame, so pen samples arriving meanwhile land in that frame.

**Device loss** (driver update, TDR, GPU unplugged): the CPU tile store is the durable truth (§5.2), so we recreate
the device, re-upload the visible working set and lose at most the stroke in progress. This gets a test that forces
device removal.

**Fallback order:** hardware D3D11 feature level 11_0 → WARP (slow, but correct and labelled in the status bar).
Not silent: the user sees which device is in use and why.

---

## 5. Document engine

### 5.1 Model: plain data + pixel references

```
Document
 ├─ settings: size, colour space + ICC profile, precision (U8 | U16 | F16 | F32), blend space, resolution (dpi)
 ├─ layer tree: Group / Raster / Adjustment / Fill / Text / Vector / Embedded
 │     each: id (Guid), name, visibility, opacity, fill, blend mode, locks, clip-to-below,
 │           mask (→ tile set), filters (non-destructive stack), transform, colour label
 ├─ selections (current + saved, each → tile set at 8-bit coverage), channels, paths, guides, artboards
 └─ references, slices/export regions, metadata
```

The tree is small, plain, serialisable data (like BadCUT's model). Pixels are **never inside it**: a raster layer
holds a reference to a **tile set**, which is a map from tile coordinate to an immutable **tile version**.

### 5.2 Tiles

* **Tile size 256×256 [verify].** Big enough for efficient GPU dispatches and few draw calls, small enough that a
  stroke on an 8K canvas touches only the tiles it covers. Krita uses 64; we'll measure 128 vs 256 on undo memory
  and compositing speed before freezing it.
* **Sparse:** missing tile = fully transparent (or the layer's fill). An empty 20000×20000 layer costs nothing,
  and layers may extend beyond the canvas (moving something out and back doesn't crop it).
* **Immutable versions + structural sharing:** painting creates new versions of the touched tiles; the old ones stay
  referenced by the undo history. Duplicating a layer copies the map, not the pixels.
* **Where pixels live:**
  - **GPU working set:** tiles of visible/active layers live in large D3D11 texture arrays (an atlas of tile
    slots). Brushes and filters write here.
  - **CPU store:** at every *transaction boundary* (stroke end, filter applied) the dirty tiles are copied back
    **asynchronously** (a staging ring buffer, never stalling the frame) into compressed CPU tiles. This is what undo,
    save, autosave and device-loss recovery use.
  - **Disk spill:** when the CPU store exceeds its memory budget, cold tile versions (old undo steps, hidden
    layers) are evicted to a per-session swap file. Budgets are user-adjustable in Preferences.
  - GPU memory is a budgeted cache over the CPU store: tiles of hidden layers or far-away regions can be evicted and
    re-uploaded.

This answers the brief's "no full-document copies for tiny edits" and "avoid redundant GPU readbacks": we read
back only the dirty tiles, once per transaction, without blocking.

### 5.3 Precision, alpha and blend space

| Document precision | Tile storage | Compositing |
|---|---|---|
| 8-bit | `R8G8B8A8_UNORM`, straight alpha | RGBA16F, premultiplied |
| 16-bit | `R16G16B16A16_UNORM`, straight alpha | RGBA32F, premultiplied |
| 16-bit float (HDR) | `R16G16B16A16_FLOAT`, straight alpha | RGBA32F, premultiplied |
| 32-bit float | `R32G32B32A32_FLOAT`, straight alpha | RGBA32F, premultiplied |

* Storage keeps **straight** alpha so that 8- and 16-bit layers don't lose colour precision in faint areas; the
  compositor premultiplies on load, because filtering, resampling and blending are only correct premultiplied.
* **Blend space is an explicit document property**, not an accident: *Encoded* (blend the gamma-encoded values;
  what artists expect from 8/16-bit painting and from other editors' blend modes) or *Linear* (physically correct
  light mixing; default for float/HDR documents). Each operation documents which space it works in: e.g. resampling
  and blur default to linear, and adjustments specify their own space.
* Every blend mode has a **CPU reference implementation** in `BadPix.Core` (plain C#, tested against hand-checked
  values); the GPU shaders are tested against it (§12).

### 5.4 Undo / redo

* **Transaction = one step** (`Begin` → live changes → `Commit`/`Cancel`), as in BadCUT.
* A step stores a **snapshot of the layer tree** (small JSON, BadCUT's approach) **plus the tile-set references**
  before and after. Since tiles are immutable and shared, a 30-dab stroke on an 8K canvas costs only the
  tiles it touched, not the image.
* History budget is set in MB, not in steps; the oldest steps are dropped (or spilled to disk) first. Undo of a
  stroke is instant: swap tile references and mark those tiles dirty.
* Optional persisted history in `.badpix` (off by default: it can make files much larger).

### 5.5 Rendering graph and dirty regions

The layer tree compiles into a **render graph** (groups → offscreen passes only when needed: non-normal group blend,
group masks, filters, effects; pass-through groups don't allocate anything). Every change produces a **dirty
rectangle in document space**; the renderer recomposites only the dirty tiles at the needed level of detail.

* **Mipmaps / level of detail:** each layer keeps lower-resolution versions of its tiles, updated lazily. Zoomed out
  to 25 % on an 8K document we composite a 2K image, not the full one.
* **Display:** the composited image goes through the display transform (colour management, §6) and is drawn to the
  swap chain with the view transform (zoom/pan/rotate/mirror), with high-quality filtering when zoomed out and
  nearest-neighbour as an option (pixel art). Overlays (brush outline, selection, guides, handles) draw on top.
* **Export** runs the **same graph** at full resolution, tile by tile (so exporting a 30000×30000 image doesn't
  need a single 30000×30000 texture), then reads back the result for encoding. Preview and export differ only in
  zoom filtering, display colour transform and output encoding, as the brief requires.

### 5.6 Background work

One **GPU thread** owns the D3D11 immediate context (as in BadCUT). CPU work (decoding files, compression,
autosave, histograms, codec encoding) runs on a task scheduler with priorities and **cancellation tokens**; long
jobs report progress. The UI thread never waits on the GPU or on disk.

---

## 6. Colour management

* **LittleCMS 2** (MIT) through a thin P/Invoke wrapper (`BadPix.Color`). Handles ICC v2/v4, rendering intents,
  black-point compensation and soft proofing (including CMYK proofs).
* Spaces we keep apart: **document space** (embedded profile; sRGB, Display P3, Adobe RGB, Rec.2020, linear variants,
  grey), **display space** (the monitor profile from Windows, per monitor; the canvas follows the window between
  monitors) and **export space** (chosen per export).
* **Display transform:** LittleCMS generates a 3D LUT (document → display) that the final shader samples. Proofing
  adds a second LUT.
* *Assign* profile (reinterpret numbers) and *Convert* (keep appearance) are separate commands with clear names.
* Data textures (normal maps, roughness, masks, packed channels) are marked **non-colour** and skip every colour
  transform, both in display and in export (brief §13).
* HDR display output (scRGB swap chain) is planned, not part of the first increment.

---

## 7. Painting engine

* **Input:** on `WM_POINTER*` we read `GetPointerPenInfoHistory` / `GetPointerInfoHistory`, which returns every
  sample since the last message (on many pens 200+ Hz), with pressure, tilt X/Y, rotation, barrel/eraser buttons,
  hover and **timestamps**. Mouse and touch go through the same path with flags for what the device actually reports.
  **WinTab** is a second backend from increment 1 (see §14: Tom's tablet is an unbranded, discontinued model, and
  drivers of such tablets often support only WinTab, or report pressure badly through Windows Ink). The user picks
  the backend in Preferences; the canvas shows which one is active and what the device reports (pressure, tilt,
  sample rate), so problems are visible instead of mysterious.
* **Stroke pipeline (CPU, deterministic):** samples → optional stabiliser/smoothing (adjustable; zero means zero
  added delay) → spline interpolation → **dab placement** by spacing in document space (correct with
  zoomed/rotated views and fast movement) → per-dab parameters from the brush dynamics (pressure, tilt, speed,
  jitter, random seed per stroke).
* **Rasterisation (GPU):** dabs are drawn in batches into a **stroke buffer** (a temporary tile set at compositing
  precision), using the brush tip (procedural round/soft or a texture), the grain texture and the per-dab parameters.
  The stroke buffer is shown live in the layer's place in the graph and merged into the layer at stroke end
  (this is what makes "stroke opacity" vs "flow" behave as artists expect, and makes Esc-to-cancel trivial).
* **Smudge, blending and wet media** read the layer (and later a wetness/pigment field) under the dab: these are
  compute passes over tiles. Real media simulation is a later stage and will be labelled as such.
* Brush presets are versioned JSON + tip/grain images, in a documented, zip-based `.badbrush` bundle. Import of
  `.abr` (Photoshop) and Krita bundles: tips and simple dynamics only, with a clear report of what couldn't be
  converted.

---

## 8. Text and vectors

* **DirectWrite** shapes text (all installed fonts, international scripts, OpenType features); **Direct2D**
  rasterises text, Bézier paths, strokes and gradients directly into D3D11 textures on our device. Direct2D also
  provides boolean path operations (combine geometry), stroking and hit testing.
* Text and vector layers stay editable in the document; their rasterised tiles are a cache, regenerated when needed
  (and at any resolution, so scaling doesn't blur them).
* Missing fonts: the document keeps the requested family, uses a visible substitute and lists the missing fonts on
  open.
* SVG import/export for the supported subset (paths, fills, strokes, gradients, text as text where possible).

---

## 9. File formats

### 9.1 `.badpix` native project

ZIP container (readable with standard tools; the brief asks for portable, debuggable projects):

```
mimetype                    "application/x-badpix" (stored first, uncompressed, like OpenRaster)
document.json               versioned layer tree, settings, references to everything below
tiles/<tileset-id>.bin      tile blobs: index + zstd-compressed tile data at native precision
assets/…                    embedded images, brush tips, fonts if the user allows embedding, ICC profiles
preview/merged.png          flattened 8-bit preview (Explorer thumbnails, other apps)
preview/thumb.png           256 px thumbnail
history/…                   optional persisted undo
```

Save = BadCUT's discipline: write a temp file, flush, **open it back and validate** the manifest and tile index,
rotate backups, swap it in. Large documents save in the background from an immutable snapshot (structural sharing
makes that cheap), so the user can keep painting. Linked assets keep their path (absolute + relative) and are
relinked on open, never silently overwritten.

Why not SQLite: it would allow incremental saves, but makes files harder to inspect, recover and process with
other tools. If ZIP saves of very large documents prove too slow, incremental saving is a format v2 option.

### 9.2 Import / export

| Format | Library | Notes |
|---|---|---|
| PNG, JPEG, TIFF, BMP, GIF, ICO, JPEG XR | **WIC** (built into Windows) | 8/16-bit, embedded profiles, EXIF orientation. TIFF layers/float via libtiff if WIC falls short |
| WebP | libwebp (BSD) | WIC's WebP depends on an optional Store extension; we don't rely on that |
| AVIF / HEIF | libavif + dav1d (BSD) / libheif (LGPL) | **[verify]** HEVC patents: AVIF first |
| OpenEXR | OpenEXR (BSD) | float/half, multi-layer → layers |
| Radiance HDR | our own reader/writer | small format |
| Camera RAW (incl. CR3) | **LibRaw** (LGPL-2.1 / CDDL) | demosaic, white balance, metadata; we never quietly substitute the embedded JPEG |
| OpenRaster `.ora` | our own (ZIP + PNG + XML) | layer interchange with Krita/MyPaint |
| PSD / PSB | our own reader/writer | documented subset: raster layers, groups, masks, opacity/blend modes, basic text as raster+name. Unsupported constructs reported on open |
| `.cube` LUT | our own (from BadCUT, extended) | 1D + 3D, domain checks, export |

Native libraries are built in CI (vcpkg, pinned versions) and listed in `THIRD-PARTY-NOTICES.md` with their licences.
Every decoder gets malformed-file tests and dimension limits (no 100000×100000 surprise allocations).

---

## 10. BadPIX Touch (Android companion)

Not in the first increment, but the desktop is designed for it from the start:

* **The canvas input layer is source-agnostic:** a stroke is a stream of `InputSample { time, position, pressure,
  tilt, rotation, buttons, tool, device capabilities }`. Windows pointer, WinTab and the companion all produce the
  same samples. This is in `BadPix.Core` from increment 1.
* **Android app:** Kotlin, `MotionEvent` with historical samples (`getHistoricalX/…`), `TOOL_TYPE_STYLUS/ERASER`,
  `AXIS_PRESSURE`, `AXIS_TILT`, `AXIS_ORIENTATION`, hover. Capabilities are reported honestly (a finger has no pressure).
* **Transport:** two independent TCP connections, both TLS 1.3 with the desktop's certificate pinned during pairing:
  1. **input/control** — tiny messages, `TCP_NODELAY`, sequence numbers and timestamps, never queued behind anything;
  2. **preview** — dirty-region updates (JPEG/WebP tiles) or a hardware H.264 stream, adaptive resolution and frame rate,
     dropped when congested.
  QUIC would be nicer, but .NET's QUIC needs Windows 11; Tom's machine and many users' are on Windows 10.
* **Pairing:** the desktop shows a QR code (address, port, one-time key, certificate fingerprint); the user approves
  the device; devices can be revoked. mDNS discovery when the network allows it, manual address otherwise.
  **No developer mode, ever (Tom, 2026-12-04):** nothing may require USB debugging or developer options, so no `adb`.
  **USB:** the phone's ordinary *USB tethering* setting gives PC and phone a private network over the cable; the same
  TCP protocol runs over it. No Wi-Fi network: the phone's hotspot, same again. One protocol, three ways to connect.
* **Safety:** stroke lifecycle is explicit (down/move/up/cancel); a lost connection ends the stroke as *cancel*
  after a short timeout, so a brush is never left pressed.

The protocol is versioned and documented in `docs/protocol/` before the app is written.

---

## 11. Solution layout

```
src/BadPix.Core        document model, tile sets, history, blend/colour maths (CPU reference), input samples,
                       stroke pipeline — net10.0, no UI, no GPU, no native libs
src/BadPix.Color       LittleCMS wrapper, profiles, display/proof LUT generation
src/BadPix.Imaging     codecs (WIC, native libs), import/export, metadata, LUT files
src/BadPix.Gpu         D3D11 device, tile atlas, render graph, compositor, brush rasteriser, filters, D2D/DWrite
src/BadPix.Project     .badpix read/write, migrations, autosave, recovery, backups
src/BadPix.Canvas      HwndHost + swap chain + WM_POINTER input + view transform + overlays (net10.0-windows)
src/BadPix.App         WPF shell: workspaces, panels, docking, commands, dialogs
tests/BadPix.Tests     unit, GPU-vs-reference, round-trip, fixture-based tests
companion/             Android app (Kotlin, Gradle), added when the companion work starts
docs/                  brief, architecture, protocol, user docs
```

Dependency direction: `Core` ← everything; `App` → all; `Gpu` and `Canvas` are the only projects that touch D3D.
`Core`, `Color`, `Imaging` (non-WIC parts) and `Project` build and test on Linux CI, as in BadCUT.

---

## 12. Testing and measurement rules

* **No test that passes regardless of correctness.** Pixel tests compare against small hand-checked fixtures or the
  CPU reference, with an explicit tolerance per precision.
* GPU tests run on the real GPU locally and on WARP in CI.
* Round-trip tests for every format we claim, plus malformed-file tests for every decoder.
* **Performance:** we measure, then set targets (the brief forbids targets invented up front). First measurements:
  pen-sample → present time (software timestamps; real photon latency needs a camera and will be labelled
  as such), dabs/second for 64/512/2000 px brushes, stroke-end readback time, 8K 16-bit composite at 25/100 %,
  undo memory per stroke, save/open time. Measured on the dev machine (RTX 3080) **and** on WARP / an integrated GPU
  when available. The results go into `docs/PERFORMANCE.md` with the hardware named.
* README keeps BadCUT's honest **"What works / Not yet (and not faked)"** table.

---

## 13. Delivery order

Each increment is a usable editor, not scaffolding.

1. **Canvas** — WPF shell + native canvas, Windows Ink + WinTab input with pen diagnostics, tiled RGBA8/RGBA16 document, round brush with pressure/tilt, eraser,
   zoom/pan/rotate/mirror, undo/redo, open/export PNG/JPEG/TIFF via WIC. *Answers every **[verify]** above; its
   measurements decide tile size and the WPF-stylus question.*
2. **Layers** — raster layers and groups, blend modes, opacity/fill, locks, masks, `.badpix` save/load, autosave,
   recovery, export dialog.
3. **Selections & transforms** — rectangle/ellipse/lasso/magic wand, quick mask, move/scale/rotate/perspective,
   crop, canvas resize, basic adjustment layers (levels, curves, HSL, exposure, colour balance). *This completes the
   brief's "first meaningful delivery".*
4. **Colour & precision** — LittleCMS, display transform, 16-bit float/32-bit, profile assign/convert, LUT studio.

Then, in parallel tracks driven by what Tom uses most: brush studio and media brushes; photo (RAW, retouching,
filters); design (text, vectors, SVG, PSD/ORA); game art (pixel art, seamless textures, channels, normal maps);
companion protocol → Android app.

---

## 14. Decisions and test hardware

### Settled

* **Repository:** <https://github.com/badsadcode/BadPIX> (public).
* **Desktop pen:** an unbranded, discontinued graphics tablet. Its driver's Windows Ink and WinTab support are
  unknown, so increment 1 ships **both input backends** and a pen diagnostics view (raw samples, pressure range, tilt,
  rate). Nothing in the brush engine may assume tilt or rotation exists.
* **Companion test device:** Samsung Galaxy S26 Ultra with its built-in stylus. Exactly what Android reports for
  that stylus (pressure range, tilt, hover, buttons, historical sample rate) is to be **measured on the device**,
  not assumed from spec sheets.

### Open **[decide]**

1. **Licence — undecided.** Until Tom chooses, the repository carries no licence (legally "all rights reserved").
   To keep every option open, we only take dependencies under permissive licences (MIT, BSD, Apache-2.0, zlib) or
   LGPL used as separate DLLs (LibRaw, libheif); no GPL-only dependencies. Copying BadCUT code is fine either way,
   because Bad Ideas Works owns its copyright. Options when the time comes: GPL-3.0-or-later (matches BadCUT),
   MPL-2.0 or MIT/Apache-2.0 (more permissive), or source-available.
2. **File extension.** The mockup shows `.px`; that extension is generic and already used by other tools.
   Recommendation: `.badpix`.

---

## Appendix: rejected ideas worth remembering

* *CPU-only brush engine (Krita's model):* simpler determinism, but large soft brushes on 16-bit 8K canvases would
  need heavy SIMD work for performance we get from the GPU almost for free. We keep CPU **reference**
  implementations for testing instead.
* *One big texture per layer:* simple, but 8192×4608 × 16-bit RGBA × 40 layers ≈ 12 GB of VRAM, and every undo would copy a whole
  layer. Tiles solve both.
* *Magick.NET for all I/O:* broad coverage in one package, but large, a long security-advisory history, and an
  image model that fights our tiles. Format-specific libraries behind our own interface instead.

---

## Implementation status (increment 1, 2026-12-04)

Built as planned: WPF shell, canvas child HWND with a flip-model swap chain and frame-latency waitable object,
`WM_POINTER` pen input with full sample history and HIMETRIC sub-pixel positions, D3D11 tile texture array with
per-tile mipmaps, compute-shader dabs into a stroke mask, merge at stroke end, readback of touched tiles only,
immutable CPU tiles with tile-reference undo, WIC import/export, CPU reference brush with GPU-vs-CPU tests.

Differences from the plan, on purpose and temporary:

* **8-bit only** (at the time; superseded by increment 4b: 16 bits per channel throughout).
* **Shaders compile at start-up** (d3dcompiler_47, part of Windows) instead of at build time; a few ms. Moving to
  build-time compilation is still planned.
* **At most 2048 tiles per document** (one D3D11 texture array; roughly 11500×11500 px). Tile streaming / several
  arrays later. The New dialog and Open refuse bigger canvases with a clear message.
* **The whole tile grid is allocated on the GPU** (sparse only on the CPU side). Fine for today's limit; streaming
  will make the GPU side sparse too.
* **Stroke readback is synchronous** at stroke end (one wait, ~3 ms measured). An async staging ring stays planned.
* **Zoomed below 100 %, the live stroke is shown from the full-resolution mask** (no mipmaps until committed).
* **WinTab is implemented but untested**: the development tablet (Waltop-made, VID 172F) uses Windows' built-in HID
  pen driver, which has no WinTab. Windows Ink is the tested path.
* **Touch is ignored** on the canvas (so a resting palm can't paint); touch gestures come later.
* **The §3 [verify] about WPF's stylus stack is answered: WPF gets no pen handling at all**
  (`DisableStylusAndTouchSupport`). With WPF's pointer stack (`EnablePointerSupport`), the first choice, WPF kept
  believing the pen was in range after it left over the canvas child window and silently dropped every real mouse
  click afterwards (seen in an input trace from Tom's tablet). Now the pen acts as a mouse over the panels, the canvas
  reads raw `WM_POINTER` itself. Cost: no touch gestures in WPF panels for now.
* **Input trace for diagnosing input bugs:** run with `BADPIX_TRACE_INPUT=1` and every pointer/mouse message, the
  mouse capture and the foreground window go to `%TEMP%adpix-input.log`.
* Pen tested by automation with a mouse only so far; real pen measurements go into `PERFORMANCE.md`.

## Implementation status (increment 2a: layers and saving, 2026-12-04)

Built: raster layers with opacity, 13 W3C blend modes, visibility, alpha/pixel locks, add/duplicate/delete/reorder/
merge-down, all undoable (`HistoryStep` now carries tile changes of any layer plus layer-stack snapshots; slider drags
merge into one step; `History.Revision` identifies the state, so "unsaved" stays exact across undo/redo).
`.badpix` v1 per §9.1 (ZIP, JSON manifest, zlib tiles, previews), atomic save with two backups and read-back check,
background save from a snapshot, autosave every two minutes, crash recovery with per-session locks.

GPU, as §5.2 planned but simplified: layer tiles live in a shared pool of texture-array pages (512 slots each, up to
8 pages = 4096 layer tiles with pixels), one lookup table per layer (tile → slot) in a structured buffer, and a compute
shader composites all visible layers of the changed tiles into a full-grid RGBA8 composite (with the live stroke merged
in). The display shows only the composite. Every blend mode is tested against the CPU reference on WARP.

Known limits: the composite is 8-bit straight alpha, so its zoomed-out mipmaps can show slight fringes at transparent
edges; the 4096-tile pool has no eviction to system memory yet (painting beyond it is refused with a message);
merge down runs on the CPU (fine up to 4K, slow-ish at 8K); groups and masks are increment 2b.

## Implementation status (increment 2b: groups and masks, 2026-12-04)

Built: nested groups (up to 8 deep) with opacity, blend mode or pass-through; masks on layers and groups, painted with
the normal brush (grey = brightness of the brush colour, the eraser paints black); group / ungroup, moving in and out
of groups, duplicate/delete with contents, apply / delete / disable mask, merge down honouring the upper mask, flatten.
`.badpix` format 2 (nested `children`, `masks/*.bin`); format 1 still opens.

Compositing semantics (documented in `ReferenceCompositor`): isolated groups composite their children onto
transparency and blend the result; pass-through groups composite onto the backdrop and fade back towards it by
(1 − opacity × mask). The GPU runs the visible tree as an op list (layer / begin group / end group) with a per-pixel
stack; tested against the CPU reference with nested isolated and pass-through groups, masks, a disabled mask, a hidden
group and live mask strokes.

Known limits: masks are stored as BGRA tiles (R=G=B) rather than 8-bit, 4× the memory (simple: same pool, brush and
file code); dragging layers between groups is by Ctrl+[ ] and the buttons, not drag-and-drop yet; folding a group is
saved but not undoable (view state).

## Implementation status (increment 3a: selections, 2026-12-04)

Selections are immutable 8-bit coverage maps on the shared tile machinery (BGRA tiles, B = G = R = A = value, so a
missing tile means "not selected"); every change makes a new `Selection`, and it lives in the undoable document state
next to the layer tree. Shapes go through one polygon rasteriser (4 sub-rows per pixel, exact horizontal coverage,
even-odd fill); the magic wand is a scanline flood fill (or a global match) on the active layer or the visible image;
feather is three box blurs (≈ Gaussian), grow/shrink are O(n) sliding max/min. On the GPU the selection is a full-grid
R8 texture: it multiplies the live stroke (composite pass) and the stroke merge, and the display pass draws animated
marching ants where neighbouring screen pixels fall on different sides of the 50 % edge. In-progress shapes are dashed
line lists. Delete / fill / copy / paste work on the brush target (pixels or mask); the clipboard carries PNG (keeps
transparency) plus a plain bitmap, and BadPIX's own copies paste back in place.

Known limits: no quick-mask painting mode yet; feather/grow/shrink work on the whole canvas on the CPU (fine to 4K,
slower at 8K); M (rectangle selection) replaced M for mirror view, which is now Shift+M.

## Implementation status (increment 3b: move, transform, crop, resize, 2026-12-04)

Every geometric change is a projective transform (`Homography`, 3×3): move, scale, rotate, stretch and perspective.
Applying one resamples on the CPU (`Resample.Transform`: bilinear on premultiplied values; integer moves copy exactly);
the live preview is the composite shader sampling the same way through the inverse transform (op flag 16), so what you
see while dragging is what you get (tested: ≤ 2 levels apart). Moving or transforming selected pixels lifts them into
a temporary floating layer (not in the history) and drops them back as one step from before the lift.

Crop, canvas size, image size and canvas rotate/flip change the document size, which is now part of the undoable
state; a size change rebuilds the GPU copy. Image size uses a separable tent filter on premultiplied values (bilinear
when enlarging, area average when shrinking). Canvas-wide operations work on whole-layer buffers: fine to 4K, heavy at
8K+.

Known limits: transforms are bilinear (no supersampling when shrinking a layer a lot); the crop tool has no handles to
adjust the rectangle after dragging (drag again); with a real keyboard, Shift/Ctrl modifiers drive constrain and
perspective (automation couldn't hold them, so they're tested by hand only).

## Implementation status (interface foundation, 2026-12-04)

The shell no longer spells actions out by hand. `Commands/Commands.cs` holds a `CommandRegistry` of `AppCommand`s
(id, title, category, shortcut plus aliases, icon, execute, can-execute, is-checked), all registered in
`MainWindow.Commands.cs`. Menus (`MenuSpec`), the top toolbar, the shortcuts sheet and the command palette
(Ctrl+Shift+P) are generated from it, and the key handler only deals with held keys (Space, R, Alt) before asking
`Match`. Several commands may share a key when their can-execute conditions differ (Enter: close polygon / apply
transform / crop); the first one that can run wins, and only unconditional duplicates count as clashes. Users override
shortcuts in `%APPDATA%\BadPIX\keybindings.json` (an empty string removes one); bad entries are reported in the
status bar.

`Tools.cs` is the single tool list (tool, id, name, icon, key, options bar, hint); tools sharing a key form a family
that the key cycles through.

Panels dock through `Docking/DockLayout.cs` (pure data: left/right/bottom zones of tab groups, floating panels, hidden
panels; JSON in `%APPDATA%\BadPIX\layout.json`) and `Docking/DockHost.cs` (builds zones, tabs and splitters around the
canvas, which is never re-parented). Tabs float by dragging them out or from their context menu; closing a floating
window docks the panel back. `Normalize` repairs a saved layout against the panels this build has, so adding or
retiring a panel never breaks old layouts. A new panel is one entry in `PanelDefs`.

## Implementation status (increment 3c: adjustment layers, 2026-12-04)

An adjustment layer is a `Layer` with `Adjustment` set (immutable settings records in `Core/Adjustments.cs`; every
edit makes a new one, which is what undo keeps). It has no pixels (`HasPixels` is false) and always has a mask, which
brushes paint (`Document.EditMask` is always true on it). Compositing: the backdrop so far in its group is recoloured
and mixed back with the layer's blend mode by opacity × mask; alpha is never changed (`AdjustmentMath.Composite`).
Per-channel adjustments (levels, curves, exposure, colour balance, brightness/contrast, invert) are baked into a
1024-entry lookup table per channel, read with linear interpolation on CPU and GPU alike (shader `LutAt`, tables in one
structured buffer at t13, op kind 3); hue/saturation is maths (op flag 32). Curves use a monotone cubic (Fritsch–Carlson)
so they never overshoot. Merge down burns an adjustment into the layer below (`ReferenceCompositor.AdjustTiles`).
`.badpix` format 3 stores the settings inline (`"type": "adjustment"`, System.Text.Json polymorphism, camelCase).

## Implementation status (off-canvas pixels, move tool, 2026-12-04)

Layers keep pixels beyond the canvas within `Document.Reach`: one canvas size past each edge, in whole tiles (negative
tile keys allowed; `Tile.Of` does floor division). Layer moves and transforms resample from and into the reach;
canvas operations (crop, canvas size, image size, canvas rotate) read from the reach and write the new canvas only,
so growing the canvas reveals kept pixels and cropping drops them. GPU lookup tables cover the reach (3 × 3 canvases
of tiles; the composite still covers the canvas only), so the move/transform preview shows off-canvas pixels coming
back. `DocumentGpu.Upload` ignores tiles while the document's size differs from the copy's (undoing a crop restores
the size before the tiles; the copy is rebuilt right after). Move tool: `Document.LayerAt` picks the topmost visible
pixel; hover outline uses cached opaque bounds per layer and history revision.

## Implementation status (icons, 2026-12-04)

Icons are SVG files in `src/BadPix.App/Icons` (brief: docs/ICONS.md), embedded as resources and read by
`IconLibrary` (a small reader for the plain subset: path, circle, ellipse, rect, line, polyline, polygon, groups;
currentColor). The `Icon` element draws one in the inherited text colour (`TextElement.Foreground`), so buttons must
set their own Foreground (Windows' default styles would make it black). A command's icon is the file named after its
id; tools use `tool.<id>`. Cursors (`Icons/cursors`, white with a black outline, hotspot in `data-hotspot-x/y`) are
rendered to Windows cursors at start-up (`CursorFactory`) and handed to the canvas (`CanvasHost.SetCursor`).

## Implementation status (increment 4a: colour profiles, 2026-12-04)

`Core/ColorProfiles.cs`: `ColorProfile` (RGB matrix-and-curves ICC profiles: per-channel `ToneCurve` — gamma, table,
or parametric types 0–4 — then a 3×3 matrix to XYZ D50), an ICC reader and a v2 writer (built-ins: sRGB, Display P3,
Adobe RGB, derived from primaries with Bradford adaptation and rounded to s15Fixed16 like a file), and
`ColorTransform` (relative colorimetric, clipping). Inverse curves are tables sampled on a cube-root scale of linear
light (4096 entries), so steep dark ends stay accurate; the 8-bit path decodes through an exact 256-entry table.

Documents keep the profile they were opened with (`Document.Profile`, undoable via `LayerStackState`; `ProfileOps`
converts or assigns). WIC decoding uses `IgnoreColorProfile` — without it WPF converts silently — and reads the colour
context while the file is open (WebP reads it lazily); profiles we can't read are converted to sRGB by Windows
(`ColorConvertedBitmap`). Exports embed non-sRGB profiles through WPF colour contexts (PNG, JPEG, TIFF); BMP gets
converted pixels. `.badpix` format 4 stores `profile.icc`. Clipboard images from other programs are taken as sRGB.

Display: `DisplayProfiles.ForWindow` asks Windows for the monitor's profile (MonitorFromWindow → GetICMProfile), checked
when the window moves, resizes or activates. The display shader converts the composite after mixing the checkerboard
(decode table, matrix, cube-root encode table in one structured buffer at t2) — compared with the CPU in
`DisplayColorTests`. Overlays (ants, brush ring, outlines) are not converted. Not yet: 16-bit (4b), soft-proofing,
look-up-table monitor profiles (they fall back to sRGB with a notice), colour management of the WPF panels (the colour
picker shows document values unconverted).

## Implementation status (increment 4b: 16 bits per channel, 2026-12-04)

**Decision (deviates from §5.3's per-document precision table):** every tile is `R16G16B16A16_UNORM`-shaped, RGBA,
16 bits per channel, straight alpha, always. There is no 8-bit document mode: one pixel format means one code path for
every pixel operation (compositor, resampling, brushes, masks, selections' storage, files, colour conversion), at the
cost of twice the memory (a full 2560 × 1440 layer ≈ 30 MB). 8-bit exists only at the edges: opening 8-bit files
(expanded exactly, ×257), the clipboard for other programs, JPEG/BMP and 8-bit PNG/TIFF exports, thumbnails, the colour
picker, and the magic wand's tolerance. Float and HDR storage (§5.3 rows 3–4) remain future work.

* `Tile` / `TileData`: `ushort` values, `Tile.Index(x, y)`, `Bytes` for the GPU and files (little-endian, as the GPU
  format). `Px` converts (From8 ×257, To8 rounded, Q from floats).
* GPU: pages, the brush scratch tile and the composite are R16G16B16A16_UNorm (the composite too, so exports, flatten
  and copy-merged read 16 bits back: `ReadComposite16`). The selection texture stays R8 (selections keep 0..255).
* Files: `.badpix` format 5 stores tile chunks version 2 (RGBA16); chunk version 1 (BGRA8, formats ≤ 4) still reads.
  Images open as Rgba64 when deeper than 8 bits; export offers "PNG/TIFF, 16 bits per channel".
* Colour conversion has a 16-bit path (`ColorTransform.ApplyRgba16`, a 65536-entry decode table made on first use):
  an sRGB → Adobe RGB → sRGB round trip that lost up to 12 levels at 8 bits now stays within one 8-bit level.
* Tests state expectations in 8-bit where that's natural, through `tests/Eight.cs`; `SixteenBitTests` check that the
  extra bits are real (exports value for value, GPU composite with > 256 levels matching the CPU within 64/65535).

## Implementation status (brushes, part one, 2026-12-04)

`BrushSettings` grew a tip (`Tip`: "round" is procedural, others are `BrushTip` images), `Angle`, `Roundness`,
`FollowStroke`, jitter (`SizeJitter`, `AngleJitter`, `Scatter`) and paper grain (`Grain`, `GrainScale`,
`GrainStrength`). `StrokeBuilder` decides every dab on the CPU (seeded `Random` per stroke, three numbers per dab
whatever the settings), so GPU and CPU draw identical dabs. `BrushMath.DabCoverage` turns a pixel into the tip's frame
(angle, roundness) and reads the procedural tip or the tip image; `BrushTip` keeps a box-filtered mip chain and
`LodFor` picks about one texel per pixel. Grain applies per stroke (in the merge and the live composite), so paint
catches on the paper the same way however many dabs overlap. Tip and grain images are generated by code (hash-based
value noise), uploaded once per kind as R32_Float textures, and read with `Load()` and hand-written bilinear/trilinear
filtering in the shader, mirroring the C# exactly (hardware filtering rounds its weights to 8 bits). `BrushLibrary`
holds the eleven presets; `BrushesPanel` paints its previews with `ReferenceStroke`. Not yet: a brush editor ("brush
studio"), custom tips from images or selections, `.badbrush` files, tilt dynamics, smudge/wet media.

## Implementation status (mockup round: tabs, footer, navigator, settings, 2026-12-04)

Several documents: `OpenDocument` (document, saved/autosaved revision, remembered `ViewTransform.State`, recovered-from
path, start blank) in `MainWindow._docs`; `CanvasController.SetDocument(doc, view)` swaps the canvas (cancelling any
transform, crop or selection drag). Autosave and crash recovery work per document. `DocumentTabs` above the canvas,
`CanvasFooter` below it (view commands plus size, depth and profile with a convert/assign menu). `NavigatorPanel` and
`HistogramPanel` read a small copy of the composite (`DocumentGpu.ReadPreview(maxWidth)`, from its mip chain) every
250 ms. The composite's mips are now made by our own compute shader (`CSMip`, alpha-weighted average per 2×2, one
dispatch per level and array slice): `GenerateMips` filled only array slice 0 on WARP, and the alpha weighting also
removes the old "slight fringes at transparent edges" limit noted under increment 2a.

`AppSettings` (`%APPDATA%\BadPIX\settings.json`, broken values fall back to defaults) and `Theme` (accent brushes
replaced at run time; `AccentHover` and `AccentDim` are mixed from the accent; everything uses `DynamicResource`).
`SettingsWindow` builds every setting as a row tagged with its section and search words; a search shows matching rows
from all sections (every word must match). Changes apply at once (`MainWindow.ApplySettings`: autosave interval,
`History.BudgetBytes` for every open document, `CanvasController.PressureGamma`, pen backend once the canvas window
exists) and are saved. New pictures get the chosen profile (assigned: they're empty); "convert opened pictures" runs
`ProfileOps.Convert` as an undoable step after opening. Shortcuts: `AppCommand.DefaultGesture`,
`CommandRegistry.SaveOverrides` writes only what differs from the defaults (empty string = no shortcut), so new
built-in shortcuts still reach users; `ResetShortcuts`. The Pen menu and Settings › Pen share the same setting.
