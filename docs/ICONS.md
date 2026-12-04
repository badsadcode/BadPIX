# BadPIX icons: brief for the artist

Today BadPIX borrows glyphs from Windows fonts (Segoe MDL2 Assets, Segoe UI Symbol). It works, but it's a mixed bag
(the lasso is literally a "curly loop" character) and it only exists on Windows. This brief is for drawing our own set.

## Format

**One SVG file per icon.** SVG is the source for everything: the Windows app (Sage converts each icon into WPF vector
geometry at build time), the website, and later BadPIX Touch on Android (SVG → VectorDrawable).

- `viewBox="0 0 24 24"`, drawn on a 24 × 24 grid, artwork inside the middle **20 × 20** (2 px padding).
- **Line icons**: stroke width **1.75**, `stroke-linecap="round"`, `stroke-linejoin="round"`. Small solid parts (a
  brush tip, a dot) may be filled.
- **One colour only: `currentColor`** for every stroke and fill. The app tints icons (normal, dimmed, accent when
  active, red for danger), so no colours in the file.
  - Exception, if really needed: a second tone as `currentColor` with `opacity="0.4"`.
- **Plain shapes only**: `path`, `circle`, `rect`, `line`, `polyline`, `polygon`. No text, no embedded images, no
  gradients, no filters, no masks, no clip paths, no CSS, no `transform` attributes (bake them in).
- Snap straight lines to the pixel grid (on .5 coordinates for odd widths, or whole for even), so they're crisp at 24 px
  and at 16 px.
- Must read well at **16 px** (menus) and **24 px** (tool column). Test both.
- File name = the id in the list below, e.g. `tool.brush.svg`, `layer.new.svg`.

## Style

Friendly but serious: rounded line icons in the family of Lucide, Phosphor or Fluent. One consistent stroke weight, same
corner rounding everywhere, same visual size (a square icon looks bigger than a round one: shrink squares a little).
BadPIX is a dark app with a red accent; icons are drawn light on dark by the app, so draw them as plain lines.

## The list

### Tools (left column)
| id | what it is |
|---|---|
| `tool.brush` | paint brush |
| `tool.eraser` | eraser |
| `tool.pick` | eyedropper / colour picker |
| `tool.hand` | hand (pan the view) |
| `tool.rotate` | rotate the view (paper turning) |
| `tool.move` | move (four-way arrow, maybe with a pointer) |
| `tool.crop` | crop |
| `tool.rect` | rectangle selection (dashed square) |
| `tool.ellipse` | ellipse selection (dashed circle) |
| `tool.lasso` | lasso (freehand loop) |
| `tool.polygon` | polygon lasso (straight-edged loop) |
| `tool.wand` | magic wand |

Planned soon, same style please: `tool.fill` (paint bucket), `tool.gradient`, `tool.text`, `tool.shape`,
`tool.smudge`, `tool.clone` (clone stamp), `tool.heal` (healing plaster), `tool.zoom` (magnifier), `tool.pen` (vector
pen, for paths).

### Top toolbar and menus
| id | | id | |
|---|---|---|---|
| `file.new` | new document | `view.fit` | fit on screen |
| `file.open` | open | `view.actual` | 100 % / actual pixels |
| `file.save` | save | `view.zoomIn` | zoom in |
| `file.saveAs` | save as | `view.zoomOut` | zoom out |
| `file.export` | export image | `view.rotateLeft` | rotate view left |
| `edit.undo` | undo | `view.rotateRight` | rotate view right |
| `edit.redo` | redo | `view.mirror` | mirror view |
| `edit.cut` | cut | `image.rotateRight` | rotate canvas 90° right |
| `edit.copy` | copy | `image.rotateLeft` | rotate canvas 90° left |
| `edit.paste` | paste | `image.flipH` | flip horizontally |
| `edit.fill` | fill with colour | `image.flipV` | flip vertically |
| `edit.transform` | free transform (box with corner handles) | `image.canvasSize` | canvas size |
| `select.all` | select all | `image.imageSize` | image size (resize) |
| `select.none` | deselect | `window.palette` | command search |
| `select.invert` | invert selection | `help.shortcuts` | keyboard |

### Layers panel
| id | | id | |
|---|---|---|---|
| `layer.new` | new layer | `layer.visible` | eye (shown) |
| `layer.newGroup` | new group (folder) | `layer.hidden` | eye crossed out |
| `layer.duplicate` | duplicate | `layer.lockPixels` | padlock |
| `layer.delete` | delete (bin) | `layer.lockAlpha` | lock transparency (checkerboard + lock) |
| `layer.addMask` | add mask | `layer.folded` | chevron right |
| `layer.mergeDown` | merge down | `layer.unfolded` | chevron down |
| `layer.moveUp` | move up | `layer.group` | folder (row icon) |
| `layer.moveDown` | move down | `layer.newAdjustment` | adjustment (half-filled circle) |

### Adjustments
`adjust.brightnessContrast`, `adjust.levels`, `adjust.curves`, `adjust.exposure`, `adjust.hueSaturation`,
`adjust.colorBalance`, `adjust.invert`.

### Small things
`ui.close`, `ui.minimise`, `ui.maximise`, `ui.restore` (window buttons), `ui.search`, `ui.settings`, `ui.reset`,
`ui.more` (three dots), `ui.pin`, `ui.float` (pop a panel out), `ui.dock`.

## Cursors (optional, nice to have)

32 × 32, hotspot marked: `cursor.rotate` (curved arrow), `cursor.pick` (eyedropper tip at the hotspot), `cursor.move`.
Same rules, but drawn **white with a 1 px black outline** (cursors are shown over any colour).
