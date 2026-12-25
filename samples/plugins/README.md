# Hypera Native Plugin Samples (`.hpx`)

Neutral, zero-native-code reference plugins demonstrating Hypera's cross-platform `.hpx` plugin architecture (interface `6.1`).

## Included Samples

| Folder | Plugin ID | Demonstrates |
| --- | --- | --- |
| [`hypera.compat-pack`](hypera.compat-pack) | `hypera.compat-pack` | Community-compatible visual/audio extension pack built 100% in pure ERB over `HPR_OVERLAY`, `HPR_TEXT_OUTLINE`, `HPR_TEXT_BGCOLOR`, `HPR_LAYER_TRANSFORM`, `HPR_AUDIO_FADE`, and `HPR_AUDIO_STATE`. |
| [`hypera.compat-cinema`](hypera.compat-cinema) | `hypera.compat-cinema` | Interface `6.1` companion patch using `requires`, shared `state: "hypera.compat-pack"`, and onion `wraps` (`HPR_CALL_BASE`) to apply a warm cinema tint on top of `COMPAT_FADE_OUT` / `COMPAT_FADE_IN`. |

## Quick Commands

```powershell
# Validate plugin folders (0 errors, 0 warnings)
hypera plugin check samples/plugins/hypera.compat-pack
hypera plugin check samples/plugins/hypera.compat-cinema

# Compile into portable deterministic .hpx archives
hypera plugin pack samples/plugins/hypera.compat-pack -o hypera.compat-pack.hpx
hypera plugin pack samples/plugins/hypera.compat-cinema -o hypera.compat-cinema.hpx

# Optional ML-DSA-87 author signing & offline verification
hypera plugin keygen -o author.key --public-key author.pub
hypera plugin pack samples/plugins/hypera.compat-pack -o hypera.compat-pack.hpx --sign-key author.key
hypera plugin verify hypera.compat-pack.hpx --public-key author.pub

# Run any game with these plugins attached
hypera run <game-dir-or-hep> --plugins-dir samples/plugins --print-plugin-report
```
