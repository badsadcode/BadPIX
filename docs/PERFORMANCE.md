# BadPIX performance notes

Measured, not promised (brief §18). Each entry names the hardware and how it was measured. Software timings come from
`Stopwatch` inside the app (shown live in the Pen diagnostics panel); they don't include the display's own delay.

## 2026-12-04 · increment 1 (first canvas)

Machine: Windows 10 Pro 22H2, NVIDIA GeForce RTX 3080, 32 GB RAM. Canvas 2560×1440 (white) and a 1699×926 image.
Input: mouse driven by an automation tool (the pen was not measured yet).

| What | Result |
|---|---|
| Input sample → `Present()` | 1.4–1.7 ms (mouse) |
| Render a frame (display pass) | ~0.1 ms |
| Stroke commit: merge + mipmaps + read back touched tiles | 2.7–3.8 ms for strokes across ~10–20 tiles |
| GPU brush vs CPU reference | identical within 1 level (8-bit) on RTX 3080 and WARP (automated tests) |

**Not measured yet:** pen sample rate and pen → screen time with a real pen; large brushes (500+ px) on 8K canvases;
integrated GPUs; WARP-only machines.
