# Hypera.Libretro (`hypera_libretro`)

Experimental `.NET 10` NativeAOT `libretro` core for running Emuera / eramaker games inside RetroArch using `.hep` packages, precompiled `.heb` v4 bytecode, or `.zip` archives as ROM images.

> [!IMPORTANT]
> **v4.0.0 Breaking Upgrade Notice (`.heb` v4)**: `.heb` bytecode has been upgraded from v3 to **v4**. Standalone v3 `.heb` files and `.hep` packages containing a prebuilt v3 `game.heb` are cleanly rejected and must be recompiled/repacked with Hypera v4.0.0 (`hypera` CLI or `Hypera.Packager`). Source `.erb`/`.csv` files and traditional `.sav` saves remain compatible; `.hss` save-state SHA-256 module fingerprints are scoped to both format version and optimization profile.

## Installing from GitHub Releases or Building (Windows x64 NativeAOT)

Prebuilt archives are published on GitHub Releases as `hypera-libretro-<ver>-win-x64.zip` — extract directly into your `<RetroArch>/` root directory (already includes `cores/`, `info/`, `config/Hypera/Hypera.cfg`, `LICENSE`, and [`THIRD-PARTY-NOTICES.txt`](../../THIRD-PARTY-NOTICES.txt)).

To build from source (requires .NET 10 SDK and MSVC C++ linker):

```powershell
dotnet publish src/Hypera.Libretro/Hypera.Libretro.csproj -c Release -r win-x64 -o publish/libretro-raw
```

Install into a RetroArch directory (keeping companion DLLs isolated under `cores/hypera/` so RetroArch's core scanner stays clean; flat placement inside `cores/` also works):

```text
<RetroArch>/
├── THIRD-PARTY-NOTICES.txt   # Bundled Apache-2.0 / BSD-3-Clause OSK dictionary notices
├── config/
│   └── Hypera/
│       └── Hypera.cfg        # Recommended override: rewind_enable = "false"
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
        ├── fonts/            # Optional fallback .ttf/.otf/.ttc CJK fonts
        ├── ime/              # Optional external .hime dictionary overrides:
        │   ├── zh_pinyin.hime
        │   └── ja_kana.hime
        └── presets.txt       # Optional UTF-8 preset names/phrases for OSK (1 per line, # comments)
```

## Controls (RetroPad + Pointer/Touch + Keyboard)

Input handling is built on Hypera's shared NativeAOT-compatible [`Hypera.Input`](../Hypera.Input) foundation (`DirectionalRepeater`, `AnalogStickMath`, `PointerGestureTracker`, `InputOverlayRenderer`, `OskSession`, `SkiaOnScreenKeyboardRenderer`, and `EmbeddedOskCandidateEngine`), respecting `InputRequest.IsButtonOnly` (`BINPUT*` prompts disable the OSK) as well as RetroArch's native `.rmp` controller remaps and the core options below.

| Input | Action |
| --- | --- |
| **D-Pad** | Spatial button focus navigation (`ConsoleButtonNavigator`) / OSK key & candidate selection |
| **Left Analog Stick** | Seamless virtual mouse cursor (radial deadzone + quadratic curve; supports `CBGSETBMAPG` & `<img srcm>` color-pick maps) |
| **Right Analog Stick Y / L1 / L2** | Scroll console history (`ScrollOffsetLines`); **`L1` moves to previous OSK candidate page** while OSK is open |
| **A** | Confirm focused button / advance `WAIT` / left-click at virtual cursor / press OSK key or commit selected candidate |
| **B** | While OSK is open: **composition-first cancel** (clears uncommitted Pinyin/Kana/Romaji composition before closing OSK); otherwise delete char / exit cursor mode / hold to skip consecutive `WAIT`s & right-click (`right_click`, `cancel`, `undo`, `none`) |
| **X** | Undo last turn (`TryUndo()`) (Backspace while OSK is open) |
| **Y** | Toggle Focus ↔ Virtual Cursor mode (Backspace while OSK is open) |
| **R1 / R2 (hold)** | Fast-forward message skip (`IsMouseSkip`); **`R1` moves to next OSK candidate page** while OSK is open |
| **Select** | Toggle 8-tab trilingual On-Screen Keyboard (`123`, `abc`, `ABC`, `#+=`, `拼`, `あ` + `Ro` Romaji→Kanji, `ア`, `NAME` presets, plus retained Windows `IME` dialog button) |
| **Start** | Flush active OSK composition and submit pending input buffer (`Enter`) |
| **Mouse / Touch (`POINTER`)** | Tap = click, vertical drag = scroll history, long-press = skip/tooltip/right-click, 2-finger tap = right-click; mouse wheel scrolls & right button skips |
| **Physical Keyboard** | Full UTF-32 `retro_keyboard_event_t` ingestion (Unicode / CJK / Steam OSK); enable RetroArch **Game Focus** (`Scroll Lock`) to bypass hotkeys |

## Embedded Trilingual CJK OSK & Dictionary Overrides

- **8 shared tabs**: `123` (Numpad), `abc`, `ABC`, `#+=`, **`拼`** (Chinese Pinyin with paginated candidate strip), **`あ`** (Japanese Hiragana with voicing/small-kana toggles, **`Ro` Romaji mode toggle**, and Kanji candidate strip), **`ア`** (Katakana), and **`NAME`** (loaded from `system/hypera/presets.txt`), alongside the retained Windows native **`IME`** modal dialog button (`hypera_win32_ime_dialog`).
- **Lazy-loaded Zstd `.hime` dictionaries**: `zh_pinyin.hime` (AOSP `PinyinIME`, Apache-2.0) and `ja_kana.hime` (`SudachiDict` `small_lex.csv`, Apache-2.0 incl. BSD-3-Clause UniDic portion + `Mozc` `single_kanji.tsv`, BSD-3-Clause) are embedded directly in the NativeAOT binary and decompressed lazily on first query (zero dictionary RAM when unused), with an in-memory MRU selection booster. Built offline via [`tools/build-ime-dicts.py`](../../tools/build-ime-dicts.py).
- **External override path**: place custom dictionary files at `<system_dir>/hypera/ime/zh_pinyin.hime` and/or `<system_dir>/hypera/ime/ja_kana.hime` to override the embedded dictionaries without rebuilding (missing or corrupt files fall back safely).
- **Third-party notices**: full attribution and license texts (no GPL or IPAdic dictionaries) are documented in [`THIRD-PARTY-NOTICES.txt`](../../THIRD-PARTY-NOTICES.txt) and bundled inside the `hypera-libretro-<ver>-win-x64.zip` release archive.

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
- `hypera_allow_large_package` (`disabled|enabled`, default `disabled`) — controls soft resource-limit overrides for oversized `.hep` entries or `.heb` v4 modules; defaults to **fail-safe deny** (non-blocking — never opens a modal dialog inside `retro_load_game`). When a soft cap is hit while `disabled`, the core logs entry path, compressed size, uncompressed size, compression ratio, and limit vs. actual values (with an OSD/log hint to enable `hypera_allow_large_package`) and cleanly returns load failure. Hard structural/CRC/overflow limits (`ResourceLimitPolicy`) are always enforced and cannot be bypassed.
- `hypera_decode_parallelism` (`auto|1|2|4`, default `auto`) — bounds pure-CPU `.heb` v4 section decoding and static verification parallelism (`auto` maps to `0`, bounded by host CPU cores; `1` forces strictly single-threaded decode). Archive decompression I/O always runs sequentially via streaming `BoundedCrcDecompressionStream`.

## Known NativeAOT Notes

- `hypera_libretro.dll` pins itself on Windows via `GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN)` so RetroArch's `FreeLibrary` never tears down the NativeAOT runtime during content switching.
- Legacy `CALLSHARP` (`Plugins/*.dll`) dynamic loading is unavailable under NativeAOT.
- Pre-existing `System.Data.DataTable` XML serialization calls (`DT_TOXML`/`DT_FROMXML`) in `Hypera.Core` emit IL2026/IL3050 trim/AOT warnings during publish.
- External EE `SQL_*` SQLite files are not embedded inside `.hss` save state snapshots.
