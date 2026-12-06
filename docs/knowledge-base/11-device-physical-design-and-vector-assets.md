# 11 — Device Physical Design & Vector Asset Reference

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [04 - Compatibility Detection & Dual-Mode Flow](./04-compatibility-detection-and-dual-mode.md), [09 - Desktop UI Architecture (Avalonia MVVM) & CLI Reference](./09-desktop-ui-design-system-and-cli.md), [10 - Contributor, Agent, Build & Testing Guide](./10-contributor-agent-build-and-testing-guide.md)

---

## 1. Purpose & Compliance (Microsoft Store Policy 11.2)

The 15 device assets in `src/ScrcpyDex.App/Assets/Devices/*.png` rendered by `DeviceImageService` in the left column of `MainWindow` (`MaxWidth="260"`) must be **original vector illustrations**, exported as transparent PNGs in the **Precision Instrument Charcoal & Orange** theme (`#121217` / `#2B2B33` / `#FF7A00`), adhering to these rules:
- Use reference hardware photos solely for physical proportions, corner curvature, bezel thickness, camera island layout, S Pen placement, and foldable geometry.
- Never reuse original photographic pixels, vendor logos (`SAMSUNG`), promotional screen text, or official stock wallpapers.

---

## 2. Physical Evolution by Generation & Family

```mermaid
flowchart LR
    S23["S23 / S23+\nCurved sides, asymmetric chin,\nisolated medium-ring lenses"] --> S24["S24 / S24+\nFlat sides, thin symmetric bezels,\ncleaner camera rings"]
    S24 --> S25["S25 / S25+\nThinner body (7.2-7.3 mm), minimal bezels,\nwide dark grooved/concentric rings"]
    S25 --> S26["S26 / S26 FE\nVertical pill camera island,\nthicker bezels on FE"]

    S23U["S23 Ultra\n90 deg corners, waterfall curved display,\nrounded S Pen cap"] --> S24U["S24 Ultra\n90 deg corners, flat display,\ntitanium frame + flat S Pen cap"]
    S24U --> S25U["S25 Ultra\nSlightly rounded corners,\nreduced bezel (6.9 in), thick rings"]
    S25U --> S26U["S26 Ultra\nWell-rounded corners,\npill island around 3 main lenses"]
```

---

## 3. Galaxy S Bar Models (`Base`, `Plus`, and `FE`)

### 3.1 Comparative Dimensions & Proportions

| Model | Display | Dimensions (`H x W x D mm`) | Weight | Sides & Corners | Screen Bezels | Rear Camera Module |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **Galaxy S23** (`s23.png`) | `6.1"` | `146.3 x 70.9 x 7.6` | `168 g` | Slightly rounded polished aluminum sides; well-rounded corners | Visible bezels with a slightly thicker **bottom chin** | 3 isolated vertical lenses, relatively large on the compact body; flash to the right of the 1st lens |
| **Galaxy S23+** (`s23+.png`) | `6.6"` | `157.8 x 76.2 x 7.6` | `196 g` | Same curved language as S23; taller and wider chassis | Same subtle bottom asymmetry, appearing thinner relative to chassis scale | 3 isolated lenses proportionally **smaller** relative to the larger frame |
| **Galaxy S24** (`s24.png`) | `6.2"` | `147.0 x 70.6 x 7.6` | `167 g` | **Flat, straight sides** in matte aluminum; crisper edge transitions | **Symmetric bezels on all 4 sides**, noticeably thinner than S23 | 3 isolated vertical lenses with clean, thin integrated rings |
| **Galaxy S24+** (`s24+.png`) | `6.7"` | `158.5 x 75.9 x 7.7` | `196 g` | Flat, straight sides; tall `6.7"` frame | Symmetric bezels proportionally even thinner on the `6.7"` panel | 3 isolated vertical lenses proportionally smaller on the `6.7"` body |
| **Galaxy S25** (`s25.png`) | `6.2"` | `146.9 x 70.5 x 7.2` | `162 g` | Flat sides with comfortable micro-chamfer; **thinner (`7.2 mm`)** | **Even narrower front bezels** than S24 | 3 **larger, vertically closer** isolated lenses with **wide matte-black grooved/concentric rings** (no thick light-gray trim) |
| **Galaxy S25+** (`s25+.png`, `s25+_trio.png`) | `6.7"` | `158.4 x 75.8 x 7.3` | `190 g` | Thinned flat sides (`7.3 mm`) | Minimal symmetric bezels around the `6.7"` display | 3 closely spaced vertical lenses with **wide matte-black grooved/concentric rings** scaled to `6.7"` |
| **Galaxy S26** (`s26.png`) | `6.3"` | `149.6 x 71.7 x 7.2` | `167 g` | Refined compact body with smooth rounded corners | Minimal symmetric bezels; subtle centered punch-hole camera | **Vertical pill-shaped island** unifying the 3 vertical lenses; isolated flash to the right of the pill |
| **Galaxy S26 FE** (`s26fe.png`) | `6.7"` | `161.6 x 76.9 x 7.4` | `193 g` | Wide `6.7"` body with rounder corners | **Noticeably thicker bezels** than standard S26 with subtle FE bottom asymmetry | Vertical pill island with 3 vertical lenses + flash to the right |

> **Note on `s25+_trio.png`:** Should render only the **rear + front** pair (omitting the 3rd angled rear view from early mockups), preserving the filename expected by `DeviceImageService.cs`.

---

## 4. Galaxy S Ultra Line (`S23 Ultra` -> `S26 Ultra`)

### 4.1 Key Structural Differences

| Model | Display & Curvature | Chassis Corners | Dimensions (`H x W x D mm`) | 5-Element Camera Array + Flash | Side S Pen |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Galaxy S23 Ultra** (`s23ultra.png`) | `6.8"` **waterfall curve** on side edges: near-zero side bezel with vertical edge reflection; flat top/bottom | Sharp `90°` corners (`radius ~3px`), slightly curved aluminum rails | `163.4 x 78.1 x 8.9` (`234 g`) | Main column: 3 large lenses (**3rd lens is a periscope telephoto with square inner aperture**). 2nd column: **smooth dark laser sensor** at top, **flash** in middle, **3x telephoto** at bottom | Tilted left; **slightly rounded top cap** matching S23 profile |
| **Galaxy S24 Ultra** (`s24ultra.png`) | `6.8"` **completely flat** display with thin symmetric bezels on all 4 sides | Sharp `90°` corners, flat **matte titanium** rails with more flush buttons | `162.3 x 79.0 x 8.6` (`232 g`) | Same 5-element layout (3rd lens large with square periscope opening; 2nd column with smooth laser sensor + flash + 3x telephoto) in clean rings | Tilted left; **flat/flush top cap** |
| **Galaxy S25 Ultra** (`s25ultra.png`) | `6.9"` flat display with even narrower bezels | **Slightly rounded corners** (ergonomic profile), visibly thinner and narrower body | `162.8 x 77.6 x 8.2` (`218 g`) | **Larger, closer** isolated lenses with **wide matte-black grooved/concentric rings**; 3rd lens square periscope; 2nd column: smooth laser sensor + flash + 3x telephoto (matching wide black rings) | Tilted left; slim profile with flat top cap |
| **Galaxy S26 Ultra** (`s26ultra.png`) | `~6.9"` flat display with minimal bezels | **Well-rounded corners**, aligned with the S26 family | Slimmer (~`0.3 mm` thinner than S25 Ultra) | **Raised vertical pill island** enclosing the **3 left main lenses**; the **2 smaller sensors (smooth laser on top, telephoto below) + flash** remain isolated to the right of the pill | Tilted left, matching the rounder body profile |

### 4.2 Correct Button & S Pen Placement in Illustrations
- **Physical Buttons (Volume + Power)**: On real Galaxy phones, buttons sit on the **right edge** when viewed from the front (so in a side-by-side rear+front composition with rear on the left and front on the right, buttons appear on the **left edge of the rear view** and the **right edge of the front view** — thin, flush, and without protruding blocks). On Ultra models, rear left-edge buttons sit nearly flush with the frame.
- **S Pen**: In Ultra rear+front compositions, the S Pen is tilted to the left (`~12°–14°`), with the top cap near the 3rd camera's vertical level and the tip aligned near the bottom edge of the phone.

---

## 5. Foldable Line (`Z Fold8` & `Z Fold8 Ultra`)

| Asset | Open Aspect & Format | Exposed Rear Strip (Left) | Inner Display, Hinge & Front Camera | Rear Camera Module |
| :--- | :--- | :--- | :--- | :--- |
| **`zfold8.png`** | **Wider than tall** (~`1.56:1`, e.g. `700x450`), compact/cinematic aspect; ~`4.5 mm` open | **Narrow** rear strip (`~15%–17%` of total width), showing mainly the side camera module | Wide flat display with softly squared corners, **slightly more visible inner bezels**, subtle center crease with **flush chassis notches** (no protruding hinge pins), and front camera in upper-right third | **Compact vertical pill island** with **2 stacked lenses** and **flash inside the bottom of the pill** |
| **`zfold8-ultra.png`** | Nearly square (~`1:1`, e.g. `600x600`), `8.0"` main display, ~`4.1 mm` open | Wider rear strip (`~22%` of total width) | **Subtle half-open book perspective (slight V-angle along center crease)** with top/bottom center indents; thin bezels and front camera centered on the right half | **Substantial vertical pill island** with **3 large lenses** (representing the `200 MP + 50 MP UW + telephoto` array) and a **small isolated flash to the right** between the 1st and 2nd lenses |

---

## 6. Vector Finishing Guidelines

1. **Contrast Against `#0E0E12` / `#16161C` UI**:
   - Use a visible metallic/graphite gradient on the chassis (`#2A2A36` -> `#1B1B24` -> `#13131A`) and a crisp outer stroke (`#5A5A6D` to `#68687E`) so the silhouette does not blend into the dark window background.
2. **Cameras & Flash**:
   - Main lenses feature generation-appropriate dark/metallic outer rings, a dark inner barrel (`#08080C`), a subtle `#FF7A00` signature accent ring, a small white specular highlight, and a **square/rectangular inner aperture on the 3rd periscope lens** on Ultra models.
   - The laser autofocus sensor (top of the 2nd column on Ultra models) is drawn as a **smooth dark sensor** visually distinct from optical glass lenses.
   - **LED Flash Alignment**: on bar models (`s23`–`s26fe`), the flash center aligns between the bottom edge of the 1st lens and the gap toward the 2nd lens (never aligned with the top/center of the 1st lens); on Ultra models (`s23ultra`–`s26ultra`), it sits in the 2nd column strictly between the laser sensor and the 3x telephoto; on `zfold8`, it sits inside the bottom of the pill below the 2nd lens; on `zfold8-ultra`, it sits isolated to the right of the pill between the 1st and 2nd lenses.
3. **Screen & Original Wallpaper**:
   - Fill the display area **edge-to-edge** (avoiding an empty black upper half) using vector curves/waves and radial highlights in **orange (`#FF7A00` / `#FF9A3D`) + graphite (`#181822` / `#2B2B38`)**, clipped cleanly to the screen path with a thin inner bezel stroke and a subtle punch-hole camera without thick gray rings.
