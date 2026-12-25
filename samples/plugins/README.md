# Hypera Native Plugin Showcases (`samples/plugins/`)

This directory contains neutral, 100% pure-ERB reference `.hpx` plugin packages exercising the full Hypera `v6.0` / `v6.1` native plugin platform (declarative instructions, `HPR_*` primitives, `requires` / shared `state` / `wraps` + `HPR_CALL_BASE`, `HPR_CFG_*` typed settings & secrets, `HPR_STORE_*` private storage, `HPR_PRINT_STREAM`, `HPR_AUDIO_PLAY`, SSE streaming, and WebSocket messaging).

## Included Showcase Plugins

| Plugin ID | Interface | Demonstrates |
| :--- | :---: | :--- |
| [`hypera.compat-pack`](hypera.compat-pack/) | `6.0` | Cross-platform community compatibility instructions (`FADE_SCREEN`, `FLASH_SCREEN`, `SET_TEXT_OUTLINE`, `SET_TEXT_BG`, `LAYER_TRANSFORM`, `FADE_BGM`, `IS_BGM_PLAYING`) built purely on orthogonal `HPR_*` primitives |
| [`hypera.compat-cinema`](hypera.compat-cinema/) | `6.1` | Companion patch declaring `requires`, shared `state: "hypera.compat-pack"`, and `wraps` + `HPR_CALL_BASE` onion advice chaining |
| [`hypera.ai-narrator`](hypera.ai-narrator/) | `6.1` | OpenAI-compatible SSE streaming companion (`AI_SAY`, `AI_RESET`, `AI_LAST`) using `capabilities.network: ["config:endpoint"]`, `secret` Bearer injection (`HPR_HTTP_SECRET`), `HPR_JSON_*`, `HPR_PRINT_STREAM`, and rolling `HPR_STORE_*` memory |
| [`hypera.tts-voice`](hypera.tts-voice/) | `6.1` | Non-blocking real-time TTS synthesis (`TTS_SPEAK`, `TTS_START`, `TTS_PLAY_IF_READY`) using binary Base64 HTTP mode (`HPR_HTTP_SEND(..., 3)`), skippable waits, and in-memory `HPR_AUDIO_PLAY` |
| [`hypera.coop-sync`](hypera.coop-sync/) | `6.1` | Lightweight WebSocket co-op / spectator relay (`COOP_CONNECT`, `COOP_BROADCAST`, `COOP_POLL`, `COOP_DISCONNECT`, `COOP_LAST_EVENT`) using `ws://`/`wss://`, `HPR_WS_SEND`, `HPR_TASK_NEXT`, and `HPR_STORE_SAVE` |

## Packaging & Verification via `hypera plugin` CLI

```powershell
# Validate any showcase plugin folder
hypera plugin check samples/plugins/hypera.ai-narrator

# Pack into a deterministic cross-platform .hpx archive
hypera plugin pack samples/plugins/hypera.ai-narrator -o hypera.ai-narrator.hpx

# Verify against the official DSSE trust center (https://era.duels.link/plugin-trust)
hypera plugin trust-sync
hypera plugin verify hypera.ai-narrator.hpx
```
