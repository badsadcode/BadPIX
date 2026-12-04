<p align="center"><img src="docs/badpix-logo.webp" alt="BadPIX" width="560"></p>

<h3 align="center">Edit light. Paint worlds.</h3>

<p align="center">
A photo editor and a painting studio in one Windows app.<br>
Free of accounts, subscriptions, and anyone watching over your shoulder.<br>
<sub>A Bad Ideas Works production · <i>where bad ideas receive suspiciously serious engineering</i></sub>
</p>

---

## 🎬 How this started

> **Tom:** Sage. I have an idea.
>
> **Sage:** That's what worries me.
>
> **Tom:** An image editor. Photos, painting, design, game textures. All of it. One app.
>
> **Sage:** So… several large programs, wearing one trench coat.
>
> **Tom:** And my phone becomes a drawing tablet.
>
> **Sage:** Of course it does.
>
> **Noor:** 💜 Ooh, and brushes that feel like real paint! And—
>
> **Sage:** Noor. Please. I'm still processing the trench coat.
>
> **Tom:** It should be fast, free, and work without the internet.
>
> **Sage:** …Fine. But we're doing it properly.

*(Dramatised. Only slightly.)*

---

## 🖼️ What is BadPIX?

One place where you can:

| | |
|---|---|
| 📷 **Fix your photos** | Rescue that sunset that came out grey. Brighten faces, remove the bin from the background, make the colours sing. |
| 🖌️ **Paint** | Pencils, inks, charcoal, airbrush, and paint that smudges like it means it. Use a mouse, a tablet, or your phone. |
| ✨ **Design** | Posters, thumbnails, logos, banners. Text that stays editable, shapes that stay sharp. |
| 🎮 **Make game art** | Pixel art, seamless textures, sprites, the strange coloured maps game engines love. |

Everything stays changeable. Didn't like that colour tweak from an hour ago? Turn it off. It never touched your
original pixels.

---

## 📱 Your phone, but it draws

**BadPIX Touch** is a small companion app for Android. Pair your phone with your PC and it becomes:

* **a drawing tablet**: scribble on the phone, watch it appear on the big screen,
* **a pen display**: see your painting on the phone and draw right on it,
* **a button box**: undo, brushes, colours and zoom, right under your thumb.

No phone? No problem. BadPIX works perfectly fine without it.

---

## 🤝 Our promises

* **No account.** Download, open, paint.
* **No subscription.** We're not renting you your own pictures.
* **No internet required.** Works in a cabin in the woods.
* **No spying.** We don't collect what you do.
* **Your files stay yours.** Your originals are never overwritten behind your back.
* **We don't fake it.** If a feature isn't finished, we say so.

---

## 🚧 Where are we right now?

**At the very beginning, but the first brush stroke has landed.** There's no download yet; you can build it yourself
(see the nerd section).

| Stage | What it means | Status |
|---|---|---|
| 1. The canvas | Open a picture, paint on it with pressure, zoom, undo | 🎨 First version works |
| 2. Layers | Stack things, hide things, save your work | 🎨 First version works |
| 3. Selections & tweaks | Cut out, move, rotate, adjust colours | 🎨 First version works |
| 4. Colour that's correct | Same colours on every screen and every export | 🎨 First version works |
| 5. Everything else | Photo magic, fancy brushes, text, game art, the phone app | 🌱 Growing |

### What works today (and nothing more)

| | |
|---|---|
| 🖌️ Painting | Eleven brushes in a Brushes panel (hard and soft round, airbrush, pencil, ink, marker, charcoal, chalk, bristle, splatter, textured): shaped tips, paper and canvas grain, tips that follow the stroke, a little randomness; size, opacity, flow, hardness, smoothing; pen pressure for size and/or flow; the pen's eraser end erases |
| ✋ Moving around | Zoom at the cursor, pan, rotate and mirror the view, fit and 100 %; a bar under the canvas with zoom presets and the picture's size and colour profile; a Navigator (the whole picture, click to go there) and a Histogram |
| 🥞 Layers | Add, duplicate, delete, hide, rename; drag to reorder or into and out of groups; opacity; 13 blend modes (multiply, screen, overlay…); lock transparency or pixels; merge down; flatten |
| ⬚ Selections | Rectangle, ellipse, lasso, polygon lasso, magic wand; add / subtract / intersect; select all, invert, feather, grow, shrink. Painting stays inside the selection. Delete, fill, cut, copy and paste (also images from other apps), mask from selection |
| ✋ Move & transform | Click a layer on the canvas to grab it, move it (Ctrl: straight line, Alt: precise, arrow keys nudge); free transform: scale, rotate, skew, distort, perspective, with a live preview; nothing is lost past the canvas edge; crop tool, crop to selection, canvas size, image size, rotate and flip the canvas |
| 🎚️ Adjustment layers | Levels, curves, hue/saturation, exposure, colour balance, brightness/contrast, invert, as layers you can change, hide or mask any time: your pixels are never touched |
| 🌈 True colours | 16 bits per channel throughout (65,536 steps: no banding when you push colours hard); photos keep their colour profile (sRGB, Display P3, Adobe RGB…), the screen is corrected for each monitor's own profile, exports embed the profile (PNG and TIFF also in 16-bit); convert or assign profiles in the Image menu |
| 📁 Groups & masks | Folders of layers (nested, with their own opacity and blend mode, or "pass through"); masks on layers and groups that you paint with the brush: black hides, white shows |
| 💾 Saving | Several pictures open at once, in tabs; save your work as a `.badpix` project with all its layers; autosave (every two minutes, or as you choose); if BadPIX crashes, it offers your work back next time |
| ↩️ Undo | Undo and redo every stroke and every layer change |
| 🎨 Colour | Colour square, hue strip, hex code, recent colours, pick a colour from the picture (Alt or right-click) |
| 📂 Files | Open PNG, JPEG, TIFF, BMP, GIF, WebP and anything else Windows can read; export PNG, JPEG, TIFF, BMP |
| 🖊️ Pen check | A diagnostics panel that shows what your pen really reports (pressure, tilt, samples per second) |
| 🪟 Your workspace | Panels you drag by their tabs: put them together as tabs, stack them, dock them left, right or bottom, pull them out into their own window and drop them back in. Every command is in a searchable list (Ctrl+Shift+P). A Settings window (Ctrl+,) with search: accent colour (BadPIX red, BadCUT purple or your own), pen pressure feel, undo memory, colour options, and every shortcut |

**Not yet (and not faked):** text, the phone app. WinTab support exists but hasn't met a real WinTab
driver yet.

![Concept art of BadPIX](docs/concept-mockup.webp)
<sub>☝️ <b>Concept art</b>: what we're dreaming of. Not a screenshot. Yet.</sub>

---

## 👪 The family

BadPIX has a big sibling: **[BadCUT](https://github.com/badsadcode/BadCUT)**, our video editor.
They get along, share a sense of style, and can pass pictures and colour looks to each other. But neither one needs
the other to work. Healthy family boundaries.

---

## 🧑‍🎨 Who's making this?

**[Bad Ideas Works](https://github.com/badsadcode)**, a tiny studio with a big appetite for questionable ideas.

* **Tom**: founder, creative director, source of the ideas.
* **Sage**: AI engineer, writer of the code, raiser of eyebrows.
* **Noor**: AI colleague, brainstormer, suggester of features that make Sage's job harder. 💜

---

<details>
<summary>🤓 <b>I'm a nerd, show me the technical stuff</b></summary>

<br>

You asked for it:

* [The product brief](docs/BadPIX.md): everything BadPIX should eventually do.
* [The architecture](docs/ARCHITECTURE.md): how it's built and why (C#, WPF, Direct3D 11, tiles, colour management, the works).
* [Performance notes](docs/PERFORMANCE.md): what we measured, on what.

**Build & run** (Windows 10/11, [.NET 10 SDK](https://dotnet.microsoft.com/download)):

```powershell
git clone https://github.com/badsadcode/BadPIX
cd BadPIX
dotnet run --project src/BadPix.App
dotnet test tests/BadPix.Tests
```

</details>

---

<p align="center"><sub>Licence: not chosen yet. Until then, all rights reserved by Bad Ideas Works.<br>
The BadPIX name and logo belong to Bad Ideas Works.</sub></p>
