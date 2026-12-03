# BadPIX
## Product vision and engineering brief for Sage

**Studio:** Bad Ideas Works  
**Product:** BadPIX, a professional still-image editor and digital painting studio  
**Companion:** BadPIX Touch (working name), Android graphics tablet and creative control surface  
**Related product:** [BadCUT](https://github.com/badsadcode/BadCUT)  
**Status:** New independent project; this document defines ambitions and requirements, not an existing implementation.

## 1. The assignment

Sage, build BadPIX as a serious creative application for photographers, digital painters, illustrators, concept artists, designers and game asset creators. Think of the breadth of Photoshop or Affinity Photo combined with the expressive painting workflow of Krita. These are references for capabilities and workflows, not instructions to clone their interfaces or proprietary formats.

We want a real, usable application, not a collection of demonstrations, a mock interface, or a small paint program with a roadmap promising the interesting features someday. The application should be as efficient as practical in CPU, GPU, memory and storage consumption, but **lightweight must describe resource use, not the feature set**.

Use your engineering judgment. Investigate the available technologies, choose an appropriate architecture, and explain the important trade-offs. Suggestions in this document are candidates, not mandated implementation decisions. Do not select a technology simply because Noor suggested it or BadCUT uses it. Equally, do not reinvent proven infrastructure without a good reason.

Develop a coherent product in usable increments. Foundational work matters, but every substantial increment should contribute to actual editing workflows. Avoid an endless chain of pre-alpha scaffolding, artificial milestone gates, and benchmarks that do not help an artist. Test critical behavior and performance meaningfully, and do not claim features that are placeholders.

## 2. Product identity and boundaries

BadPIX belongs to the Bad Ideas Works creative software family, alongside BadCUT. The two applications should feel related but remain independently useful, installable, maintainable and releasable. Neither should require the other.

The primary platform is Windows desktop. BadPIX Touch is a separate Android application. Future desktop portability is desirable if it is compatible with the best technical choices, but not a requirement to sacrifice Windows usability or performance today.

BadPIX focuses on still images. Animation, motion graphics and video editing are deliberately outside the core scope; a separate animation application may exist later. Sprite sheets, individual frames and static texture atlases are useful still-image workflows, but do not build a full animation timeline here. Basic still-image sequences may be imported or exported as separate images where useful.

Core workflows should operate offline, with no required account, subscription, cloud service or telemetry. The companion should work on a local network without internet access. Optional online integrations, if ever introduced, must be explicit and separable.

## 3. Investigate BadCUT, without creating a permanent dependency

Repository: https://github.com/badsadcode/BadCUT

Review the README, source tree, architecture documentation, development history and relevant implementation files. The reviewed BadCUT README describes C#/.NET 10, WPF, a Direct3D 11 compositor, independent core modules, versioned project data, autosave and recovery, customizable shortcuts, command palette, detachable panels, colour controls, LUTs and a hardware-accelerated preview. Verify the current repository before treating any of these as reusable implementation details.

Look for proven patterns, design language, reusable controls, GPU infrastructure, colour processing, file handling, settings, diagnostics and hardware encoding knowledge. Determine what is actually suitable for BadPIX rather than copying the whole editor.

**Do not modify BadCUT merely to make BadPIX work.** Treat the existing repository as a reference and potential source of reusable code, subject to licence and attribution requirements. If an integration requires changes to BadCUT, propose them separately and explain the benefit. Avoid tightly coupled project references, mandatory shared installations, synchronized release schedules, shared mutable project databases, or a requirement to run both applications.

Possible optional interoperability:

- Open an exported BadPIX image in BadCUT or send a still frame from BadCUT to BadPIX for editing.
- Standard PNG/TIFF/EXR assets, including transparency and appropriate colour metadata.
- Import/export `.cube` LUTs, compatible colour presets where their semantics match, and reusable graphics or title textures.
- Optional linked external assets with explicit refresh/relink behavior, never silent overwriting of original media.
- Optional application discovery and launch through documented command-line arguments, file associations or a small versioned interchange protocol.
- A future shared companion protocol or shared utility libraries if independently useful and stable.

Prefer open formats and loose contracts. Shared libraries should be extracted only when a clear benefit outweighs compatibility and maintenance costs. Each app must be able to evolve without breaking the other. If BadCUT is absent, disabled or an incompatible version, BadPIX must still function normally. There is no requirement to build a suite launcher, common installer or central service.

## 4. Architecture selection: investigate, decide, document

Evaluate desktop UI frameworks and graphics APIs separately. The UI framework must not dictate the internal image representation, colour pipeline or brush engine. Consider WPF, Avalonia, native or hybrid approaches, and other credible alternatives. WebView2 is an option to evaluate rather than a default. Consider Direct3D, Vulkan, Skia or other rendering technologies where appropriate. C#/.NET is familiar to the studio, but the choice is yours to justify.

Evaluate the candidates against actual workflows:

- Low-latency pen input, high-frequency samples, pressure and tilt, mouse/touch interaction and Windows stylus compatibility.
- GPU canvas presentation, texture sharing, synchronization, avoiding unnecessary GPU-to-CPU readbacks, and predictable frame pacing.
- Docking, floating panels, multiple monitors, mixed DPI, accessibility, keyboard focus, international text and native file dialogs.
- Large documents, high bit depths, extensibility, crash recovery, deployment size and dependency maintenance.
- GPU vendor compatibility, integrated graphics, device loss, resource limits and a sensible fallback strategy.
- Android communication and canvas preview without coupling the desktop renderer to the mobile UI.
- Open-source licensing, redistribution terms and long-term maintenance of dependencies.

A small focused implementation comparison is reasonable if a consequential uncertainty cannot otherwise be resolved. Do not spend the project building disposable UI experiments. Record the selected stack, rejected alternatives and reasons in architecture documentation. Prefer mature libraries where useful, but retain ownership of the document model, editing semantics and performance-critical design.

Potential techniques worth investigating include sparse tiled image storage, dirty-region rendering, GPU compute, tile caches across VRAM/RAM/disk, incremental undo, non-destructive compositing graphs and asynchronous background processing. These are not mandated algorithms. Choose a design that actually satisfies the workflows below.

## 5. Document and image engine

The document engine is the foundation of the application. It must support editable multilayer images, large canvases, mixed content and non-destructive operations without requiring the full image to be copied or recomposited for every brush dab.

Required design considerations:

- Multiple open documents, tabs, independent views and document duplication.
- Large and unusual canvas dimensions, canvas resizing, image resampling and arbitrary rotation; sensible safeguards against accidental resource exhaustion.
- 8-bit and 16-bit integer workflows and a credible high-precision floating-point/HDR workflow. Determine internal representations and conversions deliberately.
- Transparent backgrounds and correct alpha handling through blending, filters, resampling, import and export.
- Efficient zoom, pan, rotation, mirroring and high-quality display at arbitrary scales.
- Editing regions independently where possible; bounded memory caches, cancellable background tasks, clear progress and no UI freezes during long jobs.
- Undo/redo for strokes and editing commands, meaningful transaction boundaries, adjustable history budgets and optional persisted history where safe.
- A versioned native editable project format with migrations, robust parsing, atomic saves, autosave, rotating backups and crash recovery. Do not overwrite the original with an incomplete save.
- Embedded or linked assets with clear semantics, portable projects and graceful missing-resource handling.

Choose how CPU and GPU processing cooperate, how dirty work is propagated, and how the export path shares the same semantics as interactive rendering. Preview and export should agree subject to explicit differences such as zoom filtering, display colour management and chosen output encoding.

## 6. Layers, masks and non-destructive editing

Build a genuinely capable layer system: raster layers, groups, adjustment layers, masks, clipping masks, text and vector content, fill layers, embedded/linked objects where practical, and non-destructive filters and transformations. Layer types should be clearly distinguished without making everyday editing cumbersome.

Provide common blending modes with well-defined alpha and colour-space behavior, opacity and fill controls where meaningful, lock position/pixels/alpha, visibility, solo, rename, reorder, duplicate, merge and flatten with explicit destructive actions. Support nested groups, group masks, clipping chains and layer effects such as shadows, outlines, glows and overlays.

Artists must be able to paint directly into masks, invert and refine masks, create masks from selections and channels, and inspect them in isolation or as overlays. Adjustment layers should be editable after creation and optionally constrained to a layer/group or masked region.

Quality-of-life: layer search, type filters, colour labels, multi-select, drag reorder, thumbnails, collapse groups, layer isolation, select layer under cursor, batch rename, export selected layers, copy effects, visibility snapshots, and easy navigation between related layers. Avoid automatic destructive rasterization; explain when it is necessary and preserve editable originals where feasible.

## 7. Serious digital painting

The painting experience must feel immediate and controllable. A basic round brush is only the starting point. Develop a brush system that can support expressive media, predictable strokes and customizable presets.

### Brush behavior

Support size, opacity, flow, hardness, spacing, shape, angle, texture, scatter, jitter, taper, pressure curves, tilt and rotation where hardware supports them. Explore stroke interpolation, high-frequency input sampling, smoothing and adjustable stabilization without imposing unwanted delay. Handle rapid movement, zoomed/rotated canvases and stroke endpoints correctly. Mouse users must have usable alternatives to pressure-only controls.

Include hard/soft round, pencil, ink, charcoal, textured, stamp and airbrush families; eraser modes preserving brush shape; smudge and blending; and more expressive wet paint, oil and watercolor behavior as the engine matures. Distinguish genuine media simulation from decorative brush textures. Provide controllable pickup, mixing, wetness and pigment behavior if implemented.

### Brush studio

A dedicated brush editor with live stroke preview, editable dynamics and response curves, custom tips and textures from images or selections, import/export of documented presets, categories, favourites, search and reset. Presets should be shareable without requiring an account. Investigate compatibility with common brush formats realistically; do not promise fidelity where proprietary semantics cannot be reproduced.

### Drawing aids

Line, ellipse and shape tools; optional freehand shape correction; straight-line gestures; symmetry (mirror, radial, multiple axes); perspective rulers and snapping; grids, guides, vanishing points; canvas wrapping for seamless textures; alpha lock and fill reference tools; flood fill with tolerance, gap closing and grow/shrink where useful; gradients and patterns.

### Artist ergonomics

Temporary eraser, quick colour sampling, hold-to-switch tools, brush size/hardness/opacity gestures, radial palette, colour history, brush history, last-used brush settings, on-canvas brush outline, cursor contrast, stroke cancel, instant canvas flip, configurable right-click/pen-button behavior, handedness settings and sensible shortcut defaults.

## 8. Professional photography and retouching

Provide a complete non-destructive photo workflow rather than a set of fixed Instagram-style filters.

### RAW and image development

Investigate RAW decoding, camera metadata, demosaicing, white balance, exposure recovery, noise reduction, lens correction, chromatic aberration and camera profiles. Retain the source and editable development parameters where possible. Clearly report unsupported cameras or features; never silently treat an embedded JPEG as full RAW development.

### Tonal and colour adjustments

Exposure, brightness, contrast, levels, RGB and luminance curves, black/white points, highlights/shadows, saturation, vibrance, temperature/tint, HSL, selective colour, colour balance, lift/gamma/gain or equivalent colour wheels, monochrome mixing, gradient maps, split toning, LUT application and LUT intensity. Include live histograms, clipping indicators and useful scopes for colour work.

### Retouching and correction

Clone stamp, healing brush, spot healing, patch, dodge/burn, red-eye correction, blemish removal, frequency separation workflows, sharpen, blur, noise reduction, local contrast and dehaze-like adjustments where technically appropriate. Provide perspective, straighten, crop, lens distortion, mesh warp and liquify tools. Retouching on separate layers with sampling from current/all relevant layers is important.

### Multi-image workflows

Alignment, exposure bracketing/HDR merge, panorama stitching and focus stacking are valuable advanced goals; assess suitable implementations and document limitations. Support contact sheets, batch resizing/conversion, metadata-aware export, reusable adjustment recipes and copying edits between photographs. Keep source files untouched by default.

### Comparison and review

Before/after split, side-by-side, temporary toggle, adjustment snapshots, reference comparison, focus/clipping overlays, soft proofing, export size/quality comparison and quick access to image metadata. These should be working tools, not static labels.

## 9. Colour science and LUT studio

Treat colour management as a core requirement. Investigate ICC profile handling, working/document/display/export spaces, profile assignment versus conversion, rendering intents, soft proofing, wide gamut and HDR behavior, grayscale and high precision. Determine where operations should occur in linear light or perceptual/encoded space, and document exceptions. Do not treat all RGB values as interchangeable. CMYK proofing and print-oriented workflows are valuable; do not claim full CMYK editing until its semantics are implemented.

Provide colour pickers with numeric entry, RGB/HSV/HSL and appropriate perceptual alternatives, swatches, palette extraction, palette import/export, colour harmony aids, recent colours, eyedropper sampling radius, foreground/background controls and a virtual colour mixing palette. Support gradients with multiple stops and explicit interpolation options.

LUT studio: import/export common `.cube` 3D LUTs, validate domains and sample order, preview LUT intensity, generate LUTs from compatible colour adjustments, and produce reusable presets. Make input/output colour-space assumptions explicit. Spatial effects such as grain, blur, bloom, masks or local retouching cannot be baked into an ordinary colour LUT; warn or exclude those operations. Allow artists to create looks usable in BadCUT and other compatible software without requiring BadCUT to be installed.

## 10. Selections, transformations and compositing

Selections should be first-class editable data: rectangle, ellipse, freehand/polygon lasso, contiguous and global colour selection, gradient selection, add/subtract/intersect, invert, feather, expand/contract, border, smooth, anti-alias and save/load selections. Support quick-mask painting and selection-to-mask/channel conversion. Advanced edge refinement, hair/fur isolation and subject selection are desirable; evaluate classical and optional local ML approaches without requiring cloud services.

Transformation tools: translate, scale, rotate, flip, skew, perspective, warp and numeric transforms; selectable pivots, snapping, guides, constrained proportions, non-destructive repeated transforms where possible, appropriate interpolation and transparent edge behavior. Support moving selected pixels and moving a layer as distinct operations. Compositing should include robust cutout, matte cleanup, edge decontamination where practical, and clean alpha export.

## 11. Filters, effects and reusable recipes

Provide live previews, adjustable parameters, masks, ordering and non-destructive filter stacks where feasible. Include Gaussian/motion/radial blur, sharpen/unsharp mask, noise/grain, bloom/glow, vignette, edge effects, halftone, pixelation, distortion, channel operations, morphology and useful artistic effects. Define sampling behavior at image boundaries and for seamless textures. Long operations must be cancellable.

Let users save and organize presets and chains of operations, compare variations, reset individual parameters, duplicate or move effects, and apply them to multiple images. Investigate scripting and plugin extensibility with documented, versioned interfaces and sensible security boundaries; do not let an untrusted preset silently execute arbitrary code.

## 12. Graphic design and typography

BadPIX is raster-first but needs editable design elements. Provide vector shapes, Bézier paths, fill/stroke, gradients, boolean path operations where appropriate, alignment and distribution, snapping, guides and artboards or multiple export regions. Text layers should remain editable, support installed fonts, font selection/search, size, spacing, line height, alignment, paragraph handling, styling, outlines, shadows and transformed text. Investigate text on paths, advanced shaping and international scripts. Handle missing fonts explicitly.

Support importing/exporting SVG where fidelity permits. Preserve editable information in the native format. Do not promise perfect round-trip with every external format. Design templates, reusable elements and reference assets should help users create posters, logos, thumbnails, game UI and promotional graphics without turning BadPIX into a dedicated publishing or vector-only application.

## 13. Game art and texture creation

This matters especially for Bad Ideas Works. Make the same editor useful for concept art, UI, decals, icons, environmental textures, sprites and material authoring.

- Pixel-art workspace: pixel-perfect pencil, nearest-neighbor display/export, grid, palette restrictions, indexed workflow where useful, clean integer scaling and selection transforms.
- Seamless texture authoring: wraparound strokes, offset tool, repeated preview, seam inspection and tileable filters where applicable.
- Texture channels: edit and inspect R/G/B/A, channel packing/unpacking with configurable mappings, grayscale masks and data-texture export without accidental display colour transforms.
- Material maps: height, normal, roughness, metallic, AO and other maps; useful conversions with adjustable parameters and clear limitations (a colour image cannot uniquely recover physical material properties).
- Normal-map conventions, strength, channel flipping and validation; preview on plane, sphere and other basic geometry with configurable light/environment.
- Atlas and sprite-sheet assembly, padding/extrusion, export regions and naming conventions. No animation editor.
- Game-oriented export presets with explicit resolution, alpha, colour space, channel layout and format settings. Optional interoperability with existing studio tools via ordinary files; no mandatory engine dependency.

## 14. Interface and creative workspaces

A cohesive, professional interface inspired by BadCUT's visual identity, not a generic web dashboard. Prioritize canvas space, legibility, consistent controls, fast interactions and discoverability. Design an adaptable layout rather than a wall of permanent panels.

Suggested workspaces: Photo, Paint, Retouch, Colour/LUT, Pixel Art, Texture/Materials and Design. These are layouts over a shared document model, not separate editors. Let users customize and save layouts, dock/undock panels, resize them, move them to other monitors, restore defaults and recover layouts when a monitor disappears.

Support high DPI, mixed monitor scaling, fullscreen/distraction-free mode, configurable UI scale, light/dark or customizable themes, accessible keyboard navigation and readable contrast. Offer contextual tool options, clear tooltips, shortcut hints, a searchable command palette, menus and sensible context menus. Never hide an essential operation exclusively behind a gesture.

Suggested panels: tools, tool options, layers, channels, history, brushes, palettes, colour mixer, adjustments, filters, navigator, histogram/scopes, references, asset browser, properties and export. Panels should update efficiently and avoid interrupting drawing.

## 15. Artist quality-of-life is a product pillar

Build conveniences throughout development, not as a final polish pass. These are examples; study real artist and photographer workflows and add useful ideas of your own.

| Area | Desired behavior |
|---|---|
| Navigation | Zoom around cursor, smooth pan, rotate/flip view, fit selection, canvas bookmarks, multiple views of one document |
| Tools | Temporary tool switching, configurable shortcuts, radial menus, quick brush search, context-sensitive options, repeat last action |
| Colour | Instant eyedropper, recent colours, palette pinning, mixing area, numeric fields with drag/scroll and modifier precision |
| References | Floating reference images, reference board outside canvas, pin/lock/opacity, sample colours, independent reference zoom |
| Composition | Grayscale/value preview, silhouette check, thumbnail view, rule-of-thirds and custom composition guides, instant mirror |
| Layers | Search, filter, labels, favourites, solo, select under cursor, batch operations, copy masks/effects, visibility snapshots |
| Editing | Before/after, non-destructive variants, clipboard history, paste in place, quick duplicate, selection history where useful |
| Repetition | Macro recorder or reusable operation recipes, batch processing, export presets and filename templates |
| Projects | Recent files, thumbnails, recovery, portable project collection, session restoration, asset relinking |
| Accessibility | Keyboard alternatives, custom pen buttons, left-handed layout, adjustable UI and cursor, no colour-only status cues |

Additional useful ideas: automatic brush preset memory, quick mask overlay colour, reference comparison modes, configurable snapping tolerance, on-canvas numeric feedback, undo history thumbnails, multi-document colour sampling, temporary preview of hidden layers, brush test scratchpad, import via clipboard/drag-and-drop, and optional painting timelapse without recording unrelated desktop activity. If timelapse is implemented, it is documentation of still-image creation, not an animation authoring feature.

Restore the user's session where possible: documents, panel positions, active tools, brush, selected layer, viewport position and reference state. Make autosave and recovery transparent and configurable. Avoid silently retaining sensitive clipboard or reference content when persistence is not desired.

## 16. BadPIX Touch: Android companion

Develop a separate Android companion that can turn a compatible phone or tablet into a graphics tablet for BadPIX. Native Android stylus handling should be investigated, but the implementation language and transport are open decisions. A regular capacitive touchscreen cannot magically supply real pressure or tilt; expose capabilities accurately.

### Operating modes

**Graphics tablet:** indirect drawing surface mapped to the desktop canvas or selected monitor, with configurable active area, aspect ratio, absolute positioning and optional relative navigation. The artist looks at the desktop monitor.

**Pen display:** live canvas preview on Android with direct drawing on the displayed image. Coordinate mapping must remain correct with zoom, rotation, pan, DPI, orientation and letterboxing. Provide a responsive local cursor or stroke preview only if it can reconcile correctly with authoritative desktop results.

**Control deck:** customizable shortcut buttons, sliders, toggles, undo/redo, navigation and tool commands. Useful on a phone even without a stylus.

**Creative panels:** colour wheel and swatches, brush browser, layer controls, navigator, reference display, photo adjustment controls and contextual tools. These may evolve independently of full pen-display streaming.

### Input quality

Capture available coordinates, pressure, tilt, orientation, hover, pen buttons, eraser, timestamps and historical/coalesced samples. Distinguish pen, finger and palm events where supported; allow configurable palm rejection and two-finger gestures. Preserve ordered stroke lifecycle (down/move/up/cancel), recover cleanly from lost connection, and never leave a brush permanently pressed. Provide calibration, pressure curves, smoothing settings and handedness.

### Communication and preview

Use local network pairing with explicit user approval, device identity, appropriate authentication/encryption, reconnect and revocation. No account or internet required. Do not expose an unauthenticated remote control endpoint. Evaluate discovery plus manual address fallback, and optionally USB-based connectivity if practical. Do not assume every network allows peer discovery.

Keep input/control responsiveness independent from preview congestion. Evaluate low-latency transport, sequence handling, timestamps, batching, backpressure, adaptive preview resolution/frame rate and hardware-assisted encoding where useful. Prefer a desktop-authoritative document; the phone is not a second editable copy. Preview may be compressed, but desktop artwork remains unchanged in quality. Provide connection status, useful latency diagnostics and battery-conscious behavior. Do not claim a latency number without measurement.

### Optional future reach

A companion that can act as a generic graphics tablet for other desktop apps or a controller for BadCUT is attractive but not required. Generic Windows pen injection/driver support has different complexity and security implications; investigate separately, do not delay BadPIX-specific input for it. Any broader protocol must remain optional, versioned and independently usable. BadPIX desktop must work perfectly without a companion; the companion must handle a missing desktop gracefully.

## 17. File formats, import and export

Prioritize reliable PNG, JPEG, TIFF, WebP, BMP and other common still formats; investigate EXR, HDR, AVIF, HEIF and camera RAW as appropriate. Support alpha, embedded profiles, orientation metadata, high-bit-depth samples and format-specific options correctly. Evaluate OpenRaster for interoperable layers and PSD import/export for common workflows, with explicit supported subsets and clear warnings about unsupported constructs. Never imply lossless editable round-trip unless verified.

Native projects should preserve layers, masks, text, adjustments, effects, references and relevant settings. Export must allow flattening into a separate file without destroying the project. Provide selection/layer/artboard exports, batch export, presets, transparent backgrounds, matte colour, output profile, scaling, quality/compression and metadata/privacy choices. Use temporary outputs and explicit overwrite confirmation. Handle malformed files and excessive dimensions safely; avoid trusting external metadata or embedded scripts.

## 18. Performance and reliability

Responsiveness is a visible feature, not just an internal metric. Measure representative tasks on actual hardware where available: large brushes, 4K/8K and larger images, multilayer documents, high-bit-depth adjustments, zoom/pan, undo, export, and companion input under network load. Include integrated GPUs and memory-constrained systems where possible; report what was actually tested.

Avoid full-document copies for tiny edits, blocking UI operations, unbounded caches and redundant GPU readbacks. Use sensible scheduling, cancellation, progress indicators, memory budgets and diagnostics. Preserve the document after GPU device loss or failed export when feasible. Make fallback behavior explicit rather than silently degrading quality. Do not set arbitrary performance promises before profiling; define meaningful targets after understanding the chosen architecture.

Test brush stroke correctness, alpha compositing, blend modes, colour conversion, LUT interpolation, masks, undo/redo, project round-trip, recovery, export fidelity, coordinate transforms and companion reconnect. Use small known-reference images and real workflow fixtures rather than tests that pass regardless of visual correctness. Add regression tests for actual bugs. Verify the shipped package on Windows and the companion on supported Android devices when available; distinguish automated checks from real-device testing.

## 19. Distribution, licensing and documentation

Proposed direction: free/open-source desktop application, consistent with BadCUT's local-first philosophy. BadCUT currently documents GPL v3 or later and separate branding rights. BadPIX's exact licence and the companion's licence are decisions for the project owner; investigate compatibility before importing GPL code or selecting dependencies. If GPLv3-or-later is chosen, comply with source distribution and notices. Maintain a dependency inventory, licences, attribution and redistribution instructions, including native binaries, codecs, fonts, sample assets and optional models. Do not assume every package or asset can be redistributed commercially.

Aim for straightforward Windows distribution (portable build and/or installer), clear system requirements, offline core use, Android installation instructions and reproducible build steps. Use versioned releases and a practical issue/reporting workflow. Keep documentation for artists as well as engineers: getting started, shortcuts, painting, photo editing, colour management, project recovery, companion pairing, supported formats and limitations.

Maintain a public-facing development log if requested, with real screenshots and honest status. Do not confuse planned features with completed features. Studio branding and fictional characters should be treated as separate assets with explicitly established rights.

## 20. Implementation approach and useful first delivery

Choose the implementation order yourself after assessing dependencies and risk. The first meaningful delivery should be a usable editor with a real canvas, document lifecycle, drawing, layers, selections, transformations, basic adjustments, undo, save/load and export, with a coherent interface. This is a starting workflow, not a ceiling or excuse to postpone professional architecture. Expand painting and photo capabilities in parallel where sensible. Establish the companion protocol and input behavior early enough that the desktop architecture does not preclude it, but do not make a mobile connection necessary for desktop editing.

Build features to completion in useful groups. Prefer vertical workflows over dozens of disconnected menu entries. Document architectural decisions and feature status. Keep future capabilities possible without excessive abstractions or premature suite-wide frameworks. When a trade-off is required, prioritize artist control, correctness, responsiveness, recovery and maintainability.

## 21. Definition of success

BadPIX succeeds when a photographer can develop and retouch a photograph, a painter can create expressive layered artwork, a designer can compose a promotional image, and a game artist can author usable textures and assets, all within the same responsive, reliable application. An artist with an Android stylus device can optionally use it as an effective drawing surface and creative companion. Users without that device or BadCUT lose no essential functionality.

The application should feel like a sibling of BadCUT, not its plugin. Shared ideas and compatible outputs are encouraged; permanent technical marriage is not.

Sage, use this document as a product brief and a source of ideas. Analyze the options, choose the implementation that makes the most sense, and feel free to improve the workflows beyond what we have named here. We want a serious creative tool, not a checklist-driven imitation of one.

**BadPIX: edit light, paint worlds.**
