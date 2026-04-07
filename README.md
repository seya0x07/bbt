<div align="center">

# 🫧 BBT — Big Trades Bubble

**A Quantower indicator that surfaces large trades directly on your chart.**  
Sized bubbles, live tape streaming, historical back-fill, hover tooltips, and a volume-delta power zones mode — all paint-thread safe.

[![Platform](https://img.shields.io/badge/platform-Quantower-blue?style=flat-square)](https://www.quantower.com/)
[![Framework](https://img.shields.io/badge/.NET-8.0-purple?style=flat-square)](https://dotnet.microsoft.com/)
[![Language](https://img.shields.io/badge/language-C%23-239120?style=flat-square)](https://learn.microsoft.com/en-us/dotnet/csharp/)
[![License](https://img.shields.io/badge/license-MIT-green?style=flat-square)](LICENSE)

</div>

---

## What it does

BBT subscribes to the live trade feed and back-fills tick history as you scroll. Every trade that crosses your size threshold gets a marker on the chart. Hover over any marker to instantly see the exact price, size, side, and time.

---

## Screenshots


| Bubbles mode
|:---:|:---:|
| ![Bubbles](screenshots/img1.png) 

![Ex2](screenshots/img2.png)


---

## Features

| | |
|---|---|
| 🟢 **Live tape** | Subscribes to `Symbol.NewLast` — new large trades appear instantly |
| 📜 **Historical back-fill** | Fetches tick history on a background thread as you pan — chart never freezes |
| 🫧 **Sized bubbles** | Diameter scales with trade size relative to your threshold |
| 🖱️ **Hover tooltip** | Mouse over any marker → price, size, side, timestamp |
| 🎨 **5 display modes** | Bubbles · Dots · Price Lines · Text Only · Power Zones |
| ⚡ **Power Zones** | Per-bar volume-delta rectangles using Quantower's Volume Analysis engine |
| 🔧 **Separate buy/sell thresholds** | Filter each side independently |
| 🎯 **Price offset** | Shift markers N ticks above/below the trade price |
| 🚀 **Performance-optimized** | GDI resources cached · reflection cached · no LINQ on paint thread |

---

## Requirements

- [Quantower](https://www.quantower.com/) — any version with tick history support
- .NET 8 SDK (build from source only)
- `TradingPlatform.BusinessLayer.dll` — ships with Quantower

---

## Parameters

### Thresholds & Memory

| Parameter | Default | Description |
|---|:---:|---|
| Buy threshold | `100` | Minimum trade size to show a buy marker |
| Sell threshold | `100` | Minimum trade size to show a sell marker |
| Keep bubbles | `300` | Max markers held in memory (live + historical) |
| Max historical bubbles | `250` | Max markers loaded from tick history per visible range |

### Appearance

| Parameter | Default | Description |
|---|:---:|---|
| Display mode | `Bubbles` | Bubbles / Dots / Price Lines / Text Only / Power Zones |
| Min bubble size (px) | `40` | Smallest bubble diameter |
| Max bubble size (px) | `80` | Largest bubble diameter |
| Bubble opacity | `165` | Fill opacity (0–255) |
| Dot size (px) | `8` | Diameter in Dots mode |
| Line length (px) | `22` | Line width in Price Lines mode |
| Line width (px) | `2` | Stroke thickness in Price Lines mode |
| Max visible draw items | `150` | Cap on markers drawn per frame — largest by size are kept |
| Show label | `true` | Draw the formatted size text on the marker |
| Label font size | `9` | Font size in pixels |
| Price offset (ticks) | `1` | Shift marker N ticks above (buy) or below (sell) the trade price |
| Show hover info | `true` | Enable tooltip on hover and Power Zones info panel |
| Show sample bubble | `false` | Render a debug bubble at the latest bar |

### Colors

| Parameter | Default |
|---|:---:|
| Buy color | `LimeGreen` |
| Sell color | `IndianRed` |
| Unknown color | `DimGray` |

### Power Zones mode

| Parameter | Default | Description |
|---|:---:|---|
| Zone volume threshold | `1000` | Minimum bar volume to draw a zone |
| Zone trades threshold | `0` | Minimum trade count to draw a zone |
| Zone abs delta % | `0` | Minimum absolute delta % to draw a zone |

> Power Zones requires **Volume Analysis** to be enabled on the chart in Quantower.

---

## Display Modes

**Bubbles** — circle sized proportionally to trade size. The bigger the trade relative to your threshold, the bigger the bubble.

**Dots** — fixed-size dot at the trade price. Lower visual noise for dense markets.

**Price Lines** — horizontal line centered on the trade price. Good for seeing exact levels at a glance.

**Text Only** — just the formatted size label, no shape. Minimal footprint.

**Power Zones** — ignores the tape entirely. Colors each bar as a rectangle based on buy/sell delta from Quantower's Volume Analysis. Green = net buy delta, red = net sell delta. Hover a bar to see volume, trade count, and delta %.

---

## How it works

```
OnPaintChart()
    │
    ├─ TryScheduleHistoryLoad()   ← fires a background Task if visible range changed
    │       └─ Task.Run()         ← fetches tick history, updates bubble list, redraws
    │
    ├─ BuildSnapshot()            ← filters to visible range, caps at MaxVisibleDrawItems
    │                               no LINQ, no heap pressure
    ├─ EnsureGdiResources()       ← rebuilds Font/Brush/Pen only when settings change
    │
    ├─ DrawMarker() × N           ← draws each bubble/dot/line
    │
    └─ DrawBubbleTooltip()        ← hit-tests mouse, renders tooltip for closest marker

OnSymbolNewLast()                 ← live trades arrive here, added immediately
```

---

## License

MIT — see [LICENSE](LICENSE)
