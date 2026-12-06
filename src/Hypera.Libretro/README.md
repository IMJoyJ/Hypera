# Hypera.Libretro (`hypera_libretro`)

Experimental `.NET 10` NativeAOT `libretro` core for running Emuera / eramaker games inside RetroArch using `.hep` packages, precompiled `.heb` bytecode, or `.zip` archives as ROM images.

## Installing from GitHub Releases or Building (Windows x64 NativeAOT)

Prebuilt archives are published on GitHub Releases as `hypera-libretro-<ver>-win-x64.zip` — extract directly into your `<RetroArch>/` root directory (already includes `cores/`, `info/`, and `config/Hypera/Hypera.cfg`).

To build from source (requires .NET 10 SDK and MSVC C++ linker):

```powershell
dotnet publish src/Hypera.Libretro/Hypera.Libretro.csproj -c Release -r win-x64 -o publish/libretro-raw
```

Install into a RetroArch directory (keeping companion DLLs isolated under `cores/hypera/` so RetroArch's core scanner stays clean; flat placement inside `cores/` also works):

```text
<RetroArch>/
├── config/
│   └── Hypera/
│       └── Hypera.cfg    # Recommended override: rewind_enable = "false"
├── cores/
│   ├── hypera_libretro.dll
│   └── hypera/
│       ├── libSkiaSharp.dll
│       ├── libHarfBuzzSharp.dll
│       └── e_sqlite3.dll
├── info/
│   └── hypera_libretro.info
└── system/
    └── hypera/
        ├── fonts/        # Optional fallback .ttf/.otf/.ttc CJK fonts
        └── presets.txt   # Optional UTF-8 preset names/phrases for OSK (1 per line, # comments)
```

## Controls (RetroPad + Pointer/Touch + Keyboard)

| Input | Action |
| --- | --- |
| **D-Pad** | Spatial button focus navigation (`ConsoleButtonNavigator`) / OSK selection |
| **Left Analog Stick** | Seamless virtual mouse cursor (radial deadzone + quadratic curve; supports `CBGSETBMAPG` & `<img srcm>` color-pick maps) |
| **Right Analog Stick Y / L1 / L2** | Scroll console history (`ScrollOffsetLines`) |
| **A** | Confirm focused button / advance `WAIT` / left-click at virtual cursor / press OSK key |
| **B** | Delete char / close OSK / exit cursor mode / hold to skip consecutive `WAIT`s & right-click (`right_click`, `cancel`, `undo`, `none`) |
| **X** | Undo last turn (`TryUndo()`) |
| **Y** | Toggle Focus ↔ Virtual Cursor mode (Backspace while OSK is open) |
| **R1 / R2 (hold)** | Fast-forward message skip (`IsMouseSkip`) |
| **Select** | Toggle On-Screen Keyboard (`Numpad`, `abc`, `ABC`, `#+=`, `あ`, `ア`, `NAME` presets, optional `IME`) |
| **Start** | Submit pending input buffer (`Enter`) |
| **Mouse / Touch (`POINTER`)** | Tap = click, vertical drag = scroll history, long-press = skip/tooltip/right-click, 2-finger tap = right-click; mouse wheel scrolls & right button skips |
| **Physical Keyboard** | Full UTF-32 `retro_keyboard_event_t` ingestion (Unicode / CJK / Steam OSK); enable RetroArch **Game Focus** (`Scroll Lock`) to bypass hotkeys |

## Save Data & Save States

- **In-game saves (`.sav`, `dat/`, EE `SQL_*` SQLite)**: stored under `<save_directory>/hypera/<game_stem>/` (or `<save_directory>/<game_stem>/` when RetroArch already appends `Hypera/`).
- **Save States (`.state` / Auto Save & Auto Load State)**: backed by Hypera's unified `.hss` binary codec (`RETRO_SERIALIZATION_QUIRK_INCOMPLETE | CORE_VARIABLE_SIZE | MUST_INITIALIZE`, `savestate_features = "basic"`). Run-Ahead and Rollback Netplay contexts are rejected, and an epoch-keyed cache reuses serialized bytes while VM state is unchanged.
- **Disable Rewind for Hypera**: if you have global `rewind_enable = "true"` in RetroArch, add a per-core override `config/Hypera/Hypera.cfg` containing `rewind_enable = "false"` (large ERA games with 1,500+ characters take ~400–500 ms per `.hss` capture and will drop short gamepad taps during rewind frames). Use **`X` (Undo)** instead.

## Core Options

- `hypera_b_button` (`right_click|cancel|undo|none`)
- `hypera_pointer_cursor` (`auto|always|virtual_only|never`) — software mouse cursor visibility (rendered for left-stick virtual mouse and host pointer by default)
- `hypera_cursor_speed` (`8|4|6|10|14|18`)
- `hypera_focus_wrap` (`enabled|disabled`)
- `hypera_focus_outline` (`enabled|disabled`)
- `hypera_osk_auto` (`text_and_empty_num|text_only|manual`)
- `hypera_win32_ime_dialog` (`manual|auto|disabled`) — optional pure-Win32 Unicode modal popup supporting native Windows IME & `Ctrl+V` paste
- `hypera_touch_long_press` (`skip|tooltip|right_click`)
- `hypera_scroll_lines` (`3|1|2|5|8`)
- `hypera_audio_volume` (`100|80|60|40|20|0`)
- `hypera_savestate_compression` (`1|3|6`)
- `hypera_sprite_cache_mb` (`128|64|256|512`)
- `hypera_step_budget_ms` (`12|8|16|24`)

## Known NativeAOT Notes

- `hypera_libretro.dll` pins itself on Windows via `GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN)` so RetroArch's `FreeLibrary` never tears down the NativeAOT runtime during content switching.
- Legacy `CALLSHARP` (`Plugins/*.dll`) dynamic loading is unavailable under NativeAOT.
- Pre-existing `System.Data.DataTable` XML serialization calls (`DT_TOXML`/`DT_FROMXML`) in `Hypera.Core` emit IL2026/IL3050 trim/AOT warnings during publish.
- External EE `SQL_*` SQLite files are not embedded inside `.hss` save state snapshots.
