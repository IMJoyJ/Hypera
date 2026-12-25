**简体中文** | [日本語](README.ja.md)

# Hypera —— 面向 .NET 10 的现代化跨平台 Emuera 编译与运行时引擎

**Hypera** 是从零设计的 `.NET 10` 跨平台、100% 实例隔离的 Emuera（eramaker / EM+EE / Emuera.NET 派生脚本）静态编译器、寄存器虚拟机、Skia 渲染合成器与资源打包工具链。

它既可作为桌面端（`Hypera.Standalone` / WinForms / WPF / MAUI）、RetroArch 核心（`Hypera.Libretro` NativeAOT）与终端（`hypera` CLI）的独立执行内核，也可作为高并发多租户 Web 宿主（`Hypera.Server` / CloudEmuera）及自动化测试 MCP 服务（`Hypera.Mcp`）的无阻塞嵌入式引擎。

> [!NOTE]
> **中立引擎声明**：本仓库及 GitHub Releases 仅提供中立的编译器、打包工具、桌面/移动/命令行/Libretro 执行器与 Web 托管框架，**不包含、不打包、也不分发任何第三方游戏脚本或游戏资产**。请使用您合法持有的游戏脚本目录、`.hep` 资源包、`.heb` 字节码或 `.zip` 压缩包配合本引擎运行。

---

## 核心特性与架构亮点

- **零全局可变状态（Zero `GlobalStatic`）**：所有变量表、角色表、控制台缓冲、随机数生成器（SFMT-19937）、图形句柄、自定义字体与音频状态严格隶属于单个 `EmueraEngine` 实例；同一进程可并发运行多个互不干扰的引擎实例，并零拷贝共享不可变的 `.heb` v5 编译产物 `BytecodeModule`（内部 `SharedFunctionBindingPlan` 与惰性 `StringComparison.Ordinal` `StringJumpTable` 哈希表均无锁共享）。
- **严格多遍静态编译（4-Pass Compiler）与三档优化**：完整覆盖 Emuera / EM+EE / Emuera.NET 的 **304 条指令**、**270 个内置方法**与 **171 个内置变量**；内置三档 `BytecodeOptimizationProfile`（`debug-unoptimized` / 默认 `debug` / `release`）与显式高级开关；支持混合 Shift-JIS / UTF-8 / GB18030 自动编码识别、`*#*` 优先目录、`#DIM`/`#DIMS`（`CONST`/`SAVEDATA`/`CHARADATA`/`GLOBAL`/`DYNAMIC`/`REF`）、`_Rename.csv` / `_Replace.csv` / `*.erd` / `*.als` / `VarExt*.csv`，以及 `;!;`、`CompatiCALLNAME`、`CompatiRAND`、`SIF` 空行等 eramaker 兼容开关；支持可选内容寻址编译缓存（`ICompileCache` / `DirectoryCompileCache`）显著加速散装目录二次启动。
- **高性能平坦 16 字节寄存器虚拟机（`.heb` v5）**：
  - 运行期采用固定 16 字节 blittable `Instruction` 布局与 `long[]` / `string[]` 双类型分离寄存器组实现零装箱执行；磁盘线格式采用 `.heb` v5 最终可扩展格式（`FEAT`/`EXTI`/`FNAT` 扩展区段、`AoS-Compact PC-rel` 紧凑编码、独立位置无关 `JumpTables`、`MetaV4NoDup` 去重元数据、保序 `StringConstants` SoA Blob 与 SoA delta+ZigZag `SourceMap`）。
  - 内置 `ForInit`/`ForStep`、`RepeatInit`/`RepeatStep` 循环超指令与 `Span<T>` / `Vector<long>` SIMD 数组运算，并经 JIT 内联优化与 `PCLMULQDQ` 硬件 CRC-32 加速，热循环与 `.hss` 快照序列化大幅提速。
  - **跨平台原生 `.hpx` 插件与 `HPR_*` 画面/音频/异步原语**：支持声明式纯 ERB 插件（`#HPR_INSTR`/`#HPR_FUNC`/`#HPR_FUNCS`/`#HPR_EXPORT`、`requires`/`after`/`replaces`/共享 `state` 域/洋葱覆写链 `HPR_CALL_BASE` 及宿主 `DeclarePluginInstructions` 免声明兼容）、完全隔离的插件变量/画布/精灵/容器空间、ML-DSA-87 + DSSE 签名溯源（默认对接 `https://era.duels.link/plugin-trust`）、`IGlyphRasterizer` 宿主缺字光栅化接口、`HPR_OVERLAY`/`HPR_TEXT_OUTLINE`/`HPR_TEXT_BGCOLOR`/`HPR_LAYER_TRANSFORM`/`HPR_AUDIO_FADE`/`HPR_AUDIO_PLAY`/`HPR_AUDIO_STATE`/`HPR_PRINT_STREAM`/`HPR_ENV_*` 全端原语，以及基于 `WaitingAsync` 与 Capability 沙盒的 `HPR_TASK_*` / `HPR_HTTP_*`（全量/分片/SSE/Base64）/ `HPR_WS_SEND` / `HPR_JSON_*` / `HPR_STORE_*` / `HPR_CFG_*` 异步扩展体系（详见 [`samples/plugins/`](samples/plugins/README.md)）。
  - **无栈协程挂起**：执行 `INPUT` / `ONEINPUT` / `TINPUT` / `BINPUT` / `INPUTMOUSEKEY` / `WAIT` / `AWAIT` 时零阻塞 OS 线程，立即返回 `EngineStepStatus.WaitingInput` 或 `Yielded`，并通过代数校验（`GenerationId`）安全过滤过期输入。
  - **惰性内存分配与写时复制撤销（CoW Undo）**：变量表、角色数组、符号表与精灵解码均按需惰性物化，配合有界 LRU 缓存降低大型工程内存占用与冷启动耗时；支持回合级写时复制快照回退（`TryUndo()`）。
- **权威逻辑视口与 Skia + HarfBuzz 合成渲染**：
  - 实例级 VFS `font/*.ttf` 加载，针对像素瓦片字体启用 `SKFontEdging.Alias`、整数像素对齐与 `LineHeight == FontSize` 零像素接缝渲染。
  - 原生 `SKCodec` 静态与多帧动画 **WebP** / PNG / BMP / GIF 解码；完整实现 `GCREATE` / `GDRAWG`（5×5 ColorMatrix）/ `GDRAWGWITHMASK` / `GROTATE` / `HTML_PRINT`（含任意 `<div depth>`、圆角/斜接边框与默认边框色回退、`HTML_PRINT_ISLAND`）/ `CBGSETBMAPG` 与 `<img srcm>` 拾色命中测试（`RESULT:3/4/6`）。
  - **无状态空间焦点导航（`ConsoleButtonNavigator`）**：基于 `ConsoleScene` 的无平台依赖纯逻辑焦点遍历器，支持嵌套 `<div>` 裁剪、遮挡过滤、`HTML_PRINT_ISLAND`、同行回绕与 `CBGSETBMAPG` 5×5 按钮区域探测，供全端手柄与方向键导航复用。
- **全端统一手柄、双模式键盘与内嵌三语软键盘（`Hypera.Input`）**：
  - 覆盖全部宿主：Windows 桌面（`Hypera.Standalone` / WinForms / WPF，零第三方依赖 Win32 **XInput**）、Web / MAUI（W3C Gamepad API + 零空闲 `rAF` 的 `hyperaInput.js`）、终端（`hypera` CLI 轻量方向键导航）与 RetroArch（`Hypera.Libretro` RetroPad）。
  - **双键盘模式与 `InputBox` 一等焦点**：默认 `Legacy` 模式 100% 保持传统行为；`Modern` 模式提供 `↑↓←→` 导航 + `Z`/`Space`/`Enter` 确认 + `X`/`Esc` 取消/跳过，并将 `InputBox` 作为独立焦点节点（`INPUTS`/`ONEINPUTS`/`TINPUTS`/`TONEINPUTS` 直接打字，`↑` 跳至底部按钮；`BINPUT*` 严格仅按钮）。手柄在两种模式下均可用，并支持与键鼠（系统 IME）无损双向互切。
  - **19 项可配置键位与平台默认值**：支持键盘 + 手柄（含 `Select+R1` 等组合键）录制、同作用域冲突检测与基于差分的持久化；即时存档默认快捷键按宿主区分（桌面 / MAUI 为 `F2`/`F4`/`F6`/`F7`，浏览器 Web 为 `Alt+Shift+S`/`L`/`[`/`]`）。
  - **内嵌三语 CJK 软键盘（`.hime` 惰性词库）**：提供 `123` / `abc` / `ABC` / `#+=` / `拼` / `あ`（含 `Ro` 罗马音→汉字） / `ア` / `NAME` 标签（Libretro Windows 端保留原生 `IME` 弹窗按钮），内嵌 Zstd 压缩 `.hime` 词库（首次查询才惰性解压，总计约 1.68 MiB，仅采用 Apache-2.0 / BSD-3-Clause 许可来源，详见 [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)）并支持外部目录覆盖。
- **统一即时存档（`.hss`）、只读 VFS 与兼容存档持久化**：
  - 统一通过 `IVirtualFileSystem` 挂载散装目录（`PhysicalDirectoryVfs`）、单文件索引资源包 `.hep` v2（`HepArchiveVfs` / 原子临时文件写入的 `HepPackageWriter`，80 字节头、默认 Zstd + 自动字典、Manifest JSON、CNSA 2.0 SHA-512 与可选 ML-DSA-87 签名，向下兼容读取 `.hep` v1）以及 `.zip`（`ZipArchiveVfs`），支持流式 `BoundedCrcDecompressionStream`（顺序 I/O、EOF `+1B` 炸弹探测与 CRC-32 校验）、无头解耦的软/硬资源上限与运行期外部目录 Overlay 覆盖。
  - **两级 `.hss` 即时存档（`EngineSaveState` / `SaveStateCodec`）**：统一 `"HSS1"` 二进制格式（明文 JSON 元数据头 + CRC-32 + Zstd 压缩区段），在 `Hypera.Standalone`（10 槽位 `F2`/`F4`/`F6`/`F7`）、`Hypera.Web.UI` / `Hypera.Maui`（10 槽位 IndexedDB / 本地磁盘）、`Hypera.Server` 二进制 HTTP 端点、`Hypera.Libretro`（RetroArch `.state`）与 `Hypera.Mcp` 间完全互通。
  - 支持传统文本 `.sav`、二进制 `.sav`（Ebdb RLE 压缩）与 GZip 压缩二进制 `.sav`（完整持久化角色表、`#DIM SAVEDATA`/`CHARADATA` 以及 `DataTable` / `XML` / `MAP` VarExt 容器），写入隔离的可写用户存储目录。
- **NativeAOT 就绪与多形态生态**：Manifest 与配置存储全面采用 `System.Text.Json` 源生成（Source Generation）；提供 Windows x64 NativeAOT **Libretro 核心**（`Hypera.Libretro`）、独立 WPF **HEP 打包工具**（`Hypera.Packager`）与面向 AI 代理/自动化 QA 的 stdio **MCP 服务器**（`Hypera.Mcp`）。
- **旧版 `CALLSHARP` 插件二进制兼容**：`Hypera.LegacyPluginShim`（输出 `Emuera.dll`）通过可回收 `AssemblyLoadContext` 与 `AsyncLocal` 引擎作用域，确保旧版 C# 插件在多实例并发下零串扰运行并支持卸载。

---

## v6.0.0 升级提示与 HEB v5 最终稳定格式

> [!IMPORTANT]
> **字节码格式升级（`.heb` v5 最终扩展基线）**：Hypera `v6.0.0` 将 `.heb` 字节码格式升级至最终可扩展基线 **v5**（`BytecodeModuleHeader.LowestReadableVersion = 5`，未来引擎永久向前兼容所有 v5 文件，仅通过 `FEAT` / `EXTI` / `FNAT` 等扩展区段演进）。旧版无源码的预编译 `.heb`（v3/v4）或纯编译 `.hep` 需重新编译/打包；**若 `.hep` 内仍包含原始 `.erb` 源码，引擎会自动回退从源码重编并正常运行**。传统 `.sav` 存档保持兼容；`.hss` v1 即时存档及以之起点的 `.hrp` 回放需重新生成。

### 三档优化配置（`BytecodeOptimizationProfile`）

| 档位（CLI `--profile`） | 别称 / 快捷参数 | 源码映射（`SourceMap`） | 默认指令线编码 | 核心优化行为 |
| --- | --- | --- | --- | --- |
| `debug-unoptimized` | `o0` / `--debug-unoptimized` | 全量逐行 | 平坦 `AoS16` | 关闭全部优化，用于调试与差分校验 |
| `debug` **（默认）** | `debug-optimized` / `o1` | 全量逐行（SoA delta+ZigZag varint） | `AoS-Compact PC-rel` | 全部无损优化 + Tier 1 无异常 ADCE |
| `release` | `--release` | 仅函数头 `(HeaderFileId, HeaderLineNo)` | `AoS-Compact PC-rel` | Strict ICF、Tier 2 保边界 ADCE（4-bit `validCharaMask` + 规范单指令守卫）、全程序动态反射门控的死内置形参裁剪（`ParamBindKind.Discard`；保守跳过/固定时发出 `ERA1902` `Info` 诊断） |

> `release` 档位下静态 `__LINE__` / `__FILE__` 已在编译期折叠；动态 `GETVAR("__LINE__")` 会回退至所在函数头行号。

### 显式高级优化开关与流式资源上限

- **可选高级编译开关**（均支持 `--no-*` 显式关闭）：
  - `--strip-debug-statements`：剥离 `DEBUGPRINT*` 等调试语句。
  - `--adce-elide-bounds-checks`：启用 Tier 3 ADCE，消除已丢弃纯分支上的无副作用越界检查（发出 `ERA1901` `Info` 汇总诊断）。
  - `--force-discard-dead-arg-params`：即使存在无约束动态变量反射，也强制丢弃未使用的内置 `ARG`/`ARGS` 形参。
  - `--compact-instructions`：手动覆盖 `AoS-Compact PC-rel`（开启）或平坦 `AoS16`（关闭）。
- **流式加载、并行解码与软/硬资源上限**：
  - `.hep` 解压 I/O 通过 `BoundedCrcDecompressionStream` 单线程顺序流式完成（不物化整块 `byte[]`）；纯 CPU 区段解码与静态校验可通过 `--decode-parallelism <N>`（`0` 自动，`1` 单线程）控制。
  - 硬上限（结构损坏、溢出、CRC 校验失败、CLR ~2 GiB `byte[]` 天花板）不可绕过；软上限默认 **fail-safe 拒绝**（`Hypera.Server` 默认 `MaxDecodeParallelism = 1` 且 `AllowSoftLimitOverride = false`）。单人宿主（CLI / `Hypera.Standalone` / `Hypera.Maui`）在交互模式下弹出/提示确认，展示**压缩体积、解压体积、压缩倍率与限额/实测值**，并支持按包指纹记忆已批准阈值；非交互环境或批处理可通过 `--allow-large-package` 显式放行。

---

## 预编译发布包（GitHub Releases）

在 [Releases](../../releases) 页面提供以下自包含（无需预装 .NET 10 运行时）的中立二进制产物与 `SHA256SUMS.txt` 校验清单（各归档包均随附 `LICENSE` 与 [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)）：

| 发布包 | 适用平台 | 包含内容与用途 |
| --- | --- | --- |
| `hypera-standalone-<ver>-win-x64.zip` | Windows x64 | 独立桌面执行器 `Hypera.Standalone.exe`，解压即用，支持直接运行 `.hep` / `.heb` / `.zip` 或散装游戏目录、10 槽位 `.hss` 即时存档，也可作为 `hypera bundle --host` 模板 |
| `hypera-packager-<ver>-win-x64.zip` | Windows x64 | 独立 WPF 桌面 `.hep` 打包工具 `Hypera.Packager.exe`（单文件自包含），支持拖拽目录 / `%1` 自动编译打包与无头 `--cli-pack` |
| `hypera-libretro-<ver>-win-x64.zip` | Windows x64 | RetroArch NativeAOT `libretro` 核心（解压至 RetroArch 根目录即可使用，含 `cores/hypera_libretro.dll`、`cores/hypera/` 伴生库、`info/hypera_libretro.info`、`config/Hypera/Hypera.cfg` 与 `THIRD-PARTY-NOTICES.txt`） |
| `hypera-cli-<ver>-<rid>.zip` / `.tar.gz` | Windows (`x64`/`arm64`)、Linux (`x64`/`arm64`)、macOS (`arm64`/`x64`) | `hypera` 命令行编译器、`.hep` 资源打包器、单文件 `HYPRBNDL` 封装器与 24-bit TrueColor ANSI 终端运行器 |
| `hypera-server-<ver>-<rid>.zip` / `.tar.gz` | Windows (`x64`)、Linux (`x64`/`arm64`)、macOS (`arm64`) | `Hypera.Server` 多用户 Web 托管服务端（默认监听 `0.0.0.0:5080`，SQLite 持久化） |
| `hypera-maui-<ver>-win-x64.zip` | Windows x64 | `Hypera.Maui` 本地跨平台桌面客户端（Unpackaged，免登录本地库管理与游玩） |
| `hypera-maui-<ver>-android.apk` | Android 7.0+ (API 24+) | `Hypera.Maui` Android 本地客户端安装包 |
| `hypera-wasm-sdk-<ver>.zip` | 任意现代浏览器（ES Module + Web Worker） | `Hypera.Wasm` Headless Worker 运行时与 `@hypera/wasm` JS/TS SDK（含 `.d.ts`、OPFS/File 分页流式 `.hep` 挂载、Skia PNG/RGBA 直出与 WebAudio/IndexedDB 助手） |
| `hypera-web-pwa-<ver>.zip` | 任意现代浏览器（桌面 / 移动离线 PWA） | `Hypera.Web.Wasm` 纯前端静态离线客户端（复用统一 `Hypera.Web.UI`，浏览器内编译 `.zip` 或秒开 `.hep`，离线 IndexedDB 存档与 10 槽位 `.hss` 即时存档） |

---

## 解决方案与包结构（`Hypera.slnx`）

| 项目 | 目标框架 / 输出 | 职责说明 |
| --- | --- | --- |
| [`extern/Hypera.Core/src/Hypera.Core`](extern/Hypera.Core/src/Hypera.Core) | `net10.0` (`Hypera.Core.dll`) | 独立核心子模块（[`IMJoyJ/Hypera.Core`](https://github.com/IMJoyJ/Hypera.Core)）：编译器、多语言诊断、16B 寄存器 VM、`.heb` 验证器、VFS（目录 / `.hep` v2 / `.zip` / Overlay）、`IDatabaseBackend` 抽象与 Skia 渲染 |
| [`extern/Hypera.Core/src/Hypera.Database.Sqlite`](extern/Hypera.Core/src/Hypera.Database.Sqlite) | `net10.0` (`Hypera.Database.Sqlite.dll`) | 安全加固的实例隔离 SQLite 后端（为 EE `SQL_*` 提供 `SqliteDatabaseBackendFactory`、PRAGMA 白名单与路径隔离） |
| [`extern/Hypera.Core/src/Hypera.Audio`](extern/Hypera.Core/src/Hypera.Audio) | `net10.0` (`Hypera.Audio.dll`) | 跨平台 10 路音效（SE `0..9`）+ 1 路循环 BGM 软件混音器 `CrossPlatformAudioMixer` |
| [`extern/Hypera.Core/src/Hypera.Network`](extern/Hypera.Core/src/Hypera.Network) | `net10.0` (`Hypera.Network.dll`) | 独立插件出网沙盒连接器：为桌面与服务端提供 HTTP/SSE/WebSocket、`NetworkGuard` SSRF/DNS 重绑定防护、逐跳重定向二次校验与流式密钥脱敏（保持 `Hypera.Core` 零网络 I/O） |
| [`extern/Hypera.Core/src/Hypera.LegacyPluginShim`](extern/Hypera.Core/src/Hypera.LegacyPluginShim) | `net10.0` (`Emuera.dll`) | 兼容 `MinorShift.Emuera.Runtime.Utils.PluginSystem` 的 `CALLSHARP` 插件垫片（实现 `ISharpPluginHost`） |
| [`src/Hypera.Input`](src/Hypera.Input) | `net10.0` (`Hypera.Input.dll`, `IsAotCompatible`) | 跨宿主共享输入与软键盘库：W3C 键位/手柄模型、STJ 源生成差分配置、时间驱动重复器与 `SceneFocus` 状态机、Win32 XInput 提供程序、Skia 叠加/OSK 渲染器与内嵌 Zstd `.hime` 中日词库 |
| [`src/Hypera.Cli`](src/Hypera.Cli) | `net10.0` (`hypera`) | 命令行工具：交互式 24-bit TrueColor ANSI 终端运行（含 `--input-mode <legacy|modern>`、`--seed`、`--record-replay`）、`replay`（`info`/`verify`/`play`/`trim`）确定性回放校验、无头 PNG 帧导出、`.heb` 编译、`.hep` 打包与单文件 `HYPRBNDL` 封装 |
| [`src/Hypera.Standalone`](src/Hypera.Standalone) | `net10.0-windows10.0.19041.0` (`Hypera.Standalone.exe`) | Windows 独立桌面执行器：双击自动发现 `.hep`/`.heb`/目录、拖放加载、外部 Overlay 覆盖、10 槽位 `.hss` 即时存档、SkSL 画面滤镜、变量修改器与 Side Console、`.hrp` 确定性录制/回放与最小复现导出、XInput 手柄与 `config.json` 持久化 |
| [`src/Hypera.Packager`](src/Hypera.Packager) | `net10.0-windows10.0.19041.0` (`Hypera.Packager.exe`) | Windows WPF `.hep` 图形化打包工具：拖拽目录 / `%1` 自动编译打包、编译选项覆盖、多语言诊断输出与无头 `--cli-pack` 模式 |
| [`src/Hypera.Libretro`](src/Hypera.Libretro) | `net10.0` (`hypera_libretro`, NativeAOT) | 实验性 `libretro` 核心（25 个标准 C ABI 导出）：基于 `Hypera.Input` 的 RetroPad 空间导航 + 虚拟鼠标、指针/触控、UTF-32 键盘、8 标签三语 Skia OSK + 可选 Win32 IME 弹窗、MP3/OGG 音频解码与 `.hss` 即时存档 |
| [`src/Hypera.Mcp`](src/Hypera.Mcp) | `net10.0` (`hypera-mcp`) | 面向无头交互游玩与自动化 QA 的 stdio MCP 服务器（提供 14 个会话、截图、变量检查、`.hss` 快照与日志导出工具） |
| [`src/Hypera.Views.WinForms`](src/Hypera.Views.WinForms) | `net10.0-windows10.0.19041.0` | DPI 感知 WinForms `HyperaSkiaControl` 宿主控件（集成 `Hypera.Input`、Win32 XInput、IME 组合守卫与 Skia 焦点/OSK 叠加层） |
| [`src/Hypera.Views.Wpf`](src/Hypera.Views.Wpf) | `net10.0-windows10.0.19041.0` | DPI 感知 WPF `HyperaSkiaElement` 宿主控件（集成 `Hypera.Input`、Win32 XInput、鼠标悬停命中与 Skia 焦点/OSK 叠加层） |
| [`src/Hypera.Platform.Abstractions`](src/Hypera.Platform.Abstractions) | `net10.0` (`Hypera.Platform.Abstractions.dll`) | 零 EF Core / SQLite 依赖的平台领域模型与服务接口层（`IAuthService`、`IAppCatalogService`、`IPackagePipelineService`、`IRuntimeSessionManager`、`WebAudioTracker` 等），供 `Hypera.Web.UI`、服务端、MAUI 与浏览器 WASM 共同引用 |
| [`src/Hypera.Platform`](src/Hypera.Platform) | `net10.0` (`Hypera.Platform.dll`) | 应用目录、版本链与算法 β 智能选版、并行 `.zip`→`.hep` 编译审核流水线、二进制哈希信誉、隔离存档库、用户键位持久化、权威 `FocusableTargetDto` / `IOskCandidateEngine` 与共享字节码会话管理器（EF Core SQLite） |
| [`src/Hypera.Wasm.Core`](src/Hypera.Wasm.Core) | `net10.0` (`Hypera.Wasm.Core.dll`, `IsAotCompatible`) | 无浏览器依赖的 WASM 运行时内核与协议层：`PagedReadOnlyStream`（有界 LRU 分页流式 `.hep` 读取）、`WasmRuntimeSession`、`WasmSessionRegistry`、STJ 源生成 `WasmJsonContext` 与紧凑二进制封包 |
| [`src/Hypera.Wasm`](src/Hypera.Wasm) | `net10.0` / `browser-wasm` (WebAssembly SDK) | Dedicated Web Worker 无头运行时（`[JSExport]`/`[JSImport]` + SkiaSharp/HarfBuzzSharp SIMD 链接）与零依赖 `@hypera/wasm` ES Module SDK（`hypera-wasm.js` / `hypera-wasm.d.ts` / `hypera-worker.js`） |
| [`src/Hypera.Web.UI`](src/Hypera.Web.UI) | `net10.0` (Razor Class Library) | 共享 MudBlazor 界面库（Slate & Teal 主题、多语言即时切换、锁定逻辑视口 `PlayStage`、`hyperaInput.js` 统一输入、DOM 三语 OSK、键位设置页/弹窗、WebAudio 1+10 通道同步与存档管理器） |
| [`src/Hypera.Web.Wasm`](src/Hypera.Web.Wasm) | `net10.0` / `browser-wasm` (Blazor WASM PWA) | 纯前端离线 PWA 客户端：100% 复用 `Hypera.Web.UI`，通过 IndexedDB 离线承载目录、存档、10 槽位 `.hss` 即时存档及浏览器内 `.zip` 编译 / `.hep` 直载 |
| [`src/Hypera.Server`](src/Hypera.Server) | `net10.0` (ASP.NET Core Blazor Server + Cloud WASM) | 多用户联机与社区托管服务端，默认监听 `http://0.0.0.0:5080`，提供 Cookie 鉴权、后台审核、`.hep` HTTP `Range` 分片流式分发与云存档同步端点（`/api/wasm/*`），支持 `Hybrid` / `ClientWasm` / `Server` 三种执行模式（`/play-wasm/{appId}` 零服务器算力客户端 WASM 游玩） |
| [`src/Hypera.Maui`](src/Hypera.Maui) | `net10.0-windows10.0.19041.0` / `net10.0-android` | 跨平台 `.NET MAUI Blazor Hybrid` 桌面与移动本地单人客户端（复用 `Hypera.Web.UI` 与 `Hypera.Platform`，免登录本地管理员模式，含 Android `BUTTON_B` / 返回键游玩态拦截） |
| [`tests/Hypera.Input.Tests`](tests/Hypera.Input.Tests) | `net10.0` (xUnit) | `Hypera.Input` 键位解析/冲突校验、时间驱动重复器、径向死区、`SceneFocus` 状态机、三语 OSK、`.hime` 编解码与 C#/JS 焦点选择一致性测试 |
| [`tests/Hypera.Tests`](tests/Hypera.Tests) | `net10.0` (xUnit) | 编译器、多语言诊断、VM 运行时、Skia/WebP/瓦片字体渲染、VFS/存档、音频、插件隔离与端到端集成测试 |
| [`tests/Hypera.Platform.Tests`](tests/Hypera.Platform.Tests) | `net10.0` (xUnit) | 平台数据库、认证授权、输入偏好迁移、`FocusableTargets` / 消息跳过、并行编译审核、哈希信誉、版本解析、会话与 HTTP 全栈集成测试 |
| [`tests/Hypera.Packager.Tests`](tests/Hypera.Packager.Tests) | `net10.0-windows10.0.19041.0` (xUnit) | `Hypera.Packager` 参数解析、编译选项覆盖、多语言诊断格式化与无头 `--cli-pack` 回归测试 |
| [`tests/Hypera.Mcp.Tests`](tests/Hypera.Mcp.Tests) | `net10.0` (xUnit) | `Hypera.Mcp` 会话生命周期、CoW 隔离存储、14 个 MCP 工具与 `.hss` 快照往返测试 |
| [`tests/Hypera.Libretro.Tests`](tests/Hypera.Libretro.Tests) | `net10.0` (xUnit) | `Hypera.Libretro` 帧渲染、手柄导航/虚拟鼠标、B 键长按跳过、三语 OSK/IME 弹窗、音频与 `.hss` 序列化回归测试 |
| [`tests/Hypera.Wasm.Tests`](tests/Hypera.Wasm.Tests) | `net10.0` (xUnit) | `PagedReadOnlyStream` LRU/分页边界、`WasmRuntimeSession` / `WasmSessionRegistry` 挂载、Skia PNG/RGBA、增量存档、`.hss`/`.hrp`、修改器/Side Console/OSK 与二进制封包协议测试 |

详细内部格式（`.heb` / `.hep` v1-v2 / `.hss` / `.hrp` 字节布局、指令编码与 Z-order 渲染管线）请参阅 [`docs/architecture.md`](docs/architecture.md)；原生插件与编译缓存架构决策请参阅 [`docs/plugin-architecture-decisions.md`](docs/plugin-architecture-decisions.md)；未来版本规划与路线图请参阅 [`docs/Roadmap.md`](docs/Roadmap.md)。

---

## 快速构建与测试

本仓库通过 Git Submodule 引用独立内核 [`Hypera.Core`](https://github.com/IMJoyJ/Hypera.Core)（挂载于 `extern/Hypera.Core`），克隆时请务必带上 `--recursive`：

```powershell
git clone --recursive https://github.com/IMJoyJ/Hypera.git
# 若已克隆但尚未拉取子模块：
git submodule update --init --recursive
```

需要安装 **.NET 10 SDK**（构建 `Hypera.Maui` 还需安装对应平台的 MAUI workload）：

```powershell
# 运行独立内核子模块测试 + 套件集成与平台全量测试（无需 MAUI workload）
dotnet test extern/Hypera.Core/Hypera.Core.slnx -c Release
dotnet test tests/Hypera.Input.Tests/Hypera.Input.Tests.csproj -c Release
dotnet test tests/Hypera.Libretro.Tests/Hypera.Libretro.Tests.csproj -c Release
dotnet test tests/Hypera.Tests/Hypera.Tests.csproj -c Release
dotnet test tests/Hypera.Platform.Tests/Hypera.Platform.Tests.csproj -c Release
dotnet test tests/Hypera.Packager.Tests/Hypera.Packager.Tests.csproj -c Release
dotnet test tests/Hypera.Mcp.Tests/Hypera.Mcp.Tests.csproj -c Release

# 发布 Windows x64 NativeAOT libretro 核心（需 MSVC C++ 链接器）
dotnet publish src/Hypera.Libretro/Hypera.Libretro.csproj -c Release -r win-x64 -o publish/libretro-raw

# 已安装 MAUI workload 时，编译整个解决方案
dotnet build Hypera.slnx -c Release
```

---

## 统一输入、手柄与三语软键盘（`Hypera.Input`）

所有交互式宿主共享纯托管、NativeAOT 兼容的 [`Hypera.Input`](src/Hypera.Input) 输入子系统：

- **全端宿主后端**：
  - `Hypera.Standalone` / `Hypera.Views.WinForms` / `Hypera.Views.Wpf`：零第三方依赖 Win32 **XInput**（`xinput1_4.dll` → `xinput1_3.dll` → `xinput9_1_0.dll` 回退，空槽退避探活，严格活动窗口门控）。
  - `Hypera.Server`（Web）/ `Hypera.Maui`（Windows / Android）：浏览器 W3C Gamepad API + `hyperaInput.js`（仅连接手柄后启动 `requestAnimationFrame`，空闲零开销）。
  - `Hypera.Cli`：终端轻量键盘导航（`--input-mode <legacy|modern>`，无 `Ctrl` 快进）。
  - `Hypera.Libretro`：RetroArch RetroPad（复用 `Hypera.Input` 状态机与三语 Skia OSK，尊重 RetroArch 原生 `.rmp` 改键）。
- **键盘双模式与无损互切**：
  - **`Legacy`（默认）**：完全保持传统 Emuera 键盘行为；手柄与全局快捷键照常生效。
  - **`Modern`**：`↑↓←→` 空间导航 + `Z` / `Space` / `Enter` 确认 + `X` / `Esc` 取消/长按跳过。将 `InputBox` 作为一等焦点节点：`INPUTS` / `ONEINPUTS` / `TINPUTS` / `TONEINPUTS` 与无按钮数字 `INPUT` 默认直接输入（按 `↑` 跳至底部按钮，`TINPUTS` 超时刷新保留已有按钮焦点）；带按钮数字 `INPUT` 默认进入按钮导航（敲 `0-9` / `-` 或 `X` / `Esc` 切入 `InputBox`）；`BINPUT*` 严格锁定为仅按钮。
  - **手柄 ↔ 键鼠双向互切**：追踪最近使用的物理设备——手柄唤起内置软键盘，键鼠走系统输入法（亦可在设置中开启鼠标点击输入框自动弹软键盘）。软键盘开启时敲击任意物理键盘键会立即关闭软键盘、保留已上屏文本、切入 `InputBox` 并吞掉该首键。
- **可配置键位与平台默认值**：
  - 支持全部 19 项动作（导航、确认、取消/跳过、快进、`SaveState`、`LoadState`、`SaveSlotPrev`、`SaveSlotNext`、`Undo`、滚屏、全屏）的键盘与手柄（含双键组合）录制、`Xbox` / `Nintendo` 预设、可选 `Select + R1/L1/←/→` 存取档手柄组合预设与同作用域冲突检测。
  - **默认即时存档快捷键因平台而异**：桌面端与 MAUI 默认 `F2` / `F4` / `F6` / `F7`；浏览器 Web 默认 `Alt+Shift+S` / `Alt+Shift+L` / `Alt+Shift+[` / `Alt+Shift+]`。配置仅以差分形式保存，避免同一 Web 账号在桌面与浏览器间互相覆盖默认值。
  - 入口：Standalone 通过 **`编辑 → 设置...`（`Edit → Settings...`）** 写入 `config.json` 的 `"input"` 节点（保留 `"window"` 与 `"undo"`）；Web / MAUI 通过 **`设置 → 输入与键位`（`Settings → Input & Controls`）** 或游玩页工具栏齿轮按钮热修改，按用户持久化至 SQLite。
- **内嵌三语 CJK 软键盘与外部词库覆盖**：
  - 提供 8 个共享标签：`123`、`abc`、`ABC`、`#+=`、`拼`（拼音候选条）、`あ`（五十音 + `Ro` 罗马音→汉字候选条）、`ア`、`NAME`（预设），Libretro Windows 端另保留原生 `IME` 弹窗按钮；`L1`/`R1` 支持候选词翻页，`B` 键优先清除未上屏组合串再关闭软键盘。
  - 内嵌 Zstd 压缩 `.hime` 词库（首次查询惰性解压；Web 端直查服务端单例 `IOskCandidateEngine`，首屏零下载）：`zh_pinyin.hime`（~337 KiB，源自 Apache-2.0 AOSP `PinyinIME`）与 `ja_kana.hime`（~1.36 MiB，源自 Apache-2.0 `SudachiDict` `small_lex.csv` [含 BSD-3-Clause UniDic 部分] 与 BSD-3-Clause `Mozc` `single_kanji.tsv`），由 [`tools/build-ime-dicts.py`](tools/build-ime-dicts.py) 离线构建，完整许可声明见 [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)。
  - 如需替换词库，可将自定义 `zh_pinyin.hime` / `ja_kana.hime` 放入对应外部覆盖目录（优先于内嵌资源加载）：
    - Libretro：`<system_dir>/hypera/ime/`
    - Standalone：`<saveDir>/ime/`，其次 `<appBaseDir>/ime/`
    - Server / MAUI：`<dataRoot>/ime/`

---

## `hypera` CLI 命令速查

`hypera` 统一复用 `Hypera.Core` 的权威编译器与二进制编解码器，生成的 `.heb` 与 `.hep` 与内核 100% 二进制一致：

```powershell
# 查看版本号
hypera --version

# 1. 直接运行散装游戏目录、.heb v4 字节码、.hep 资源包或 .zip 压缩包
#    --input-mode <legacy|modern> 可覆盖 config.json 中的键盘模式（亦支持 --input-mode=<val>）
#    --allow-large-package 显式放行软资源上限；--decode-parallelism <N> 控制解码/校验并行度（0=自动，1=单线程）
hypera run <path> [--headless-frames <png_dir>] [--input <val>] [--input-mode <legacy|modern>] [--allow-large-package] [--decode-parallelism <N>]

# 2. 将 ERH/ERB 静态编译为 .heb v4 字节码（魔数 "HEBC"）
#    --profile <debug-unoptimized|debug|release>（别名 o0/o1/debug-optimized；快捷参数 --debug-unoptimized / --release）
#    默认排除 .git/.hg/.svn/.github/.vs/.vscode 等点号开头目录，必要时可加 --include-dot-dirs（别名 --include-vcs）
hypera compile <game_dir> -o game.heb [--profile <debug-unoptimized|debug|release>] [--strip-debug-statements|--no-strip-debug-statements] [--adce-elide-bounds-checks|--no-adce-elide-bounds-checks] [--force-discard-dead-arg-params|--no-force-discard-dead-arg-params] [--compact-instructions|--no-compact-instructions] [--new-random|--old-random] [--include-dot-dirs]

# 3. 将资产、配置、字体与预编译 .heb v4 字节码打包为单文件 .hep v2（魔数 "HEPK"，Zstd + 原子临时文件写入）
#    支持与 compile 相同的 --profile 与高级优化开关；--compiled-only 剥离原始 ERB/ERH 源码；--exclude 排除指定路径
#    默认自动排除所有点号开头目录（VCS/IDE 元数据），传 --include-dot-dirs（别名 --include-vcs）可显式包含
hypera pack <game_dir> -o game.hep [--profile <debug-unoptimized|debug|release>] [--no-compress] [--compiled-only] [--strip-debug-statements|--no-strip-debug-statements] [--adce-elide-bounds-checks|--no-adce-elide-bounds-checks] [--force-discard-dead-arg-params|--no-force-discard-dead-arg-params] [--compact-instructions|--no-compact-instructions] [--include-dot-dirs] [--exclude <path>]

# 4. 追加 24 字节 HYPRBNDL 尾部生成独立可执行单文件包（启动时自动识别并挂载）
hypera bundle game.hep --host path/to/Hypera.Standalone.exe -o Game.exe
```

> 交互式运行默认使用 `legacy` 模式（只读读取同目录/存档目录 `config.json` 中的 `"input"` 与 `"undo"` 节点，不改动文件）；切至 `modern` 后支持方向键 + `Z`/`Space`/`Enter` 确认 + `X`/`Esc` 切回文本输入（**不支持** `Ctrl` 快进）。交互终端遇到软资源上限时会展示压缩体积、解压体积与压缩倍率并询问单次放行或按包指纹记住；重定向/非交互环境下默认 fail-safe 拒绝（除非指定 `--allow-large-package`）。从源码直接运行 CLI 时，可将上方 `hypera` 替换为 `dotnet run --project src/Hypera.Cli -c Release --`。

---

## `Hypera.Standalone` 独立桌面执行器（Windows）

`Hypera.Standalone` 复刻并现代化了经典 Emuera 零配置双击启动体验，并优先使用预编译二进制格式：

1. **自动发现优先级**：
   - 若可执行文件末尾附带 `HYPRBNDL` 尾部载荷，直接挂载内嵌 `.hep`/`.heb`。
   - 若通过命令行传参或从文件资源管理器拖拽 `.hep` / `.heb` / `.zip` / 目录至窗口，直接加载该目标。
   - 无参数启动时，自动扫描同目录：`<ExeName>.hep` → `game.hep` → 唯一 `*.hep` → 同序 `.heb` → 经典 `ERB/` 或 `CSV/` 目录。
2. **外部 Overlay 与词库覆盖**：挂载 `.hep` 或 `.zip` 时无需解包，直接在同目录放置自定义 `emuera.config` 或 `resources/` 差分文件即可自动覆盖合并（可通过 `--no-overlay` 关闭）；在 `<saveDir>/ime/` 或 `<appBaseDir>/ime/` 放置 `zh_pinyin.hime` / `ja_kana.hime` 可覆盖内置 OSK 词库。
3. **宿主配置与存档**：`config.json` 统一持久化窗口状态（`"window"`）、撤销步数（`"undo"`）与输入偏好（`"input"`），互不覆盖；存档默认保存在同目录 `sav/`（支持 `--save-dir <dir>` 自定义）。
4. **可配置快捷键与手柄设置**：通过菜单 **`编辑 → 设置...`（`Edit → Settings...`）** 切换 `Legacy`/`Modern` 键盘模式并自定义全部 19 项键盘与 Win32 XInput 手柄绑定（输入栏右侧附带紧凑 `↵` / `⌨` 按钮与 `NAV`/`INPUT`/`PAD` 徽标）。默认快捷键：`F2` 即时存档（`.hss`）、`F4` 即时读档、`F6` / `F7` 切换 10 个即时存档槽位、`Ctrl+Z` / `Alt+←` 回合撤销、`F11` 全屏、`F12` 实时 Debug 控制台、`Ctrl+O` 打开游戏包、`Ctrl+R` 重启、`Ctrl+S` 导出日志、`Ctrl+M` 静音、按住鼠标右键快进。
5. **大包软上限确认与无头烟雾验帧（CI / 回归测试）**：
   - 交互桌面模式下若触发软资源上限，会弹出本地化确认框展示压缩体积、解压体积、压缩倍率与限额/实测值，支持单次允许或按包指纹长期记住；`--headless-smoke` 非交互模式下默认 fail-safe 拒绝，可按需传入 `--allow-large-package` 与 `--decode-parallelism <N>`（`0` 自动，`1` 单线程）。
   ```powershell
   Hypera.Standalone.exe <target> --headless-smoke output.png [--input 0] [--debug] [--allow-large-package] [--decode-parallelism <N>]
   ```

---

## `Hypera.Packager`、`Hypera.Libretro` 与 `Hypera.Mcp`

### 1. `Hypera.Packager` 独立打包工具（Windows）

单文件 WPF 桌面应用，用于将 Emuera/ERB 游戏目录编译打包为 `.hep` v2（内含 `.heb` v4，采用 **Zstd** 压缩与原子临时文件写入，而非旧版 Deflate；支持拖拽文件夹与 `%1` 右键/快捷方式传入）。GUI 界面内置三语（`en` / `ja` / `zh-CN`）的三档 `BytecodeOptimizationProfile` 下拉选择与高级优化开关，同时提供适用于 CI 的无头 CLI 模式：

```powershell
Hypera.Packager.exe --cli-pack <game_dir> -o game.hep [--profile <debug-unoptimized|debug|release>] [--debug-unoptimized|--release] [--strip-debug-statements|--no-strip-debug-statements] [--adce-elide-bounds-checks|--no-adce-elide-bounds-checks] [--force-discard-dead-arg-params|--no-force-discard-dead-arg-params] [--compact-instructions|--no-compact-instructions] [--compiled-only|--no-compiled-only] [--no-compress] [--skia-real] [--reduce-arg-on-load no|once|yes] [--function-not-found ignore|later|once|display] [--lang ja|zh-CN|en]
```

### 2. `Hypera.Libretro` RetroArch 核心（NativeAOT）

实验性 `.NET 10` NativeAOT `libretro` 核心，直接以 `.hep` / `.heb` v4 / `.zip` 作为 ROM 运行游戏（伴生库隔离在 `cores/hypera/` 中，默认附带 `config/Hypera/Hypera.cfg` 禁用全局 Rewind 以免大型作品 `.hss` 抓取导致手柄短按丢帧，推荐使用 `X` 键回合撤销）。

- **输入**：基于共享 `Hypera.Input` 的 RetroPad 十字键空间焦点导航（`ConsoleButtonNavigator`）+ 左摇杆虚拟鼠标、指针/触控手势、完整 UTF-32 物理键盘、8 标签三语内置 Skia 软键盘（`123`/`abc`/`ABC`/`#+=`/`拼`/`あ`+罗马音/`ア`/`NAME`，支持 `<system_dir>/hypera/ime/*.hime` 外部词库覆盖）与可选原生 Win32 `IME` 弹窗（支持系统输入法与 `Ctrl+V`）。
- **音频与存档**：内置纯托管 `NLayer`（MP3）+ `NVorbis`（OGG Vorbis）解码器；RetroArch 即时存档复用 `.hss` 编解码器与 Epoch 缓存。
- **非阻塞资源上限**：核心选项新增 `hypera_allow_large_package`（默认 `disabled` fail-safe 拒绝 | `enabled`）与 `hypera_decode_parallelism`（`auto` | `1` | `2` | `4`），加载超限时永不阻塞弹窗。
- 完整安装目录结构、按键映射与 **15 项**核心选项请参阅 [`src/Hypera.Libretro/README.md`](src/Hypera.Libretro/README.md)。

### 3. `Hypera.Mcp` 无头自动化 QA 服务器（stdio MCP）

```powershell
dotnet run --project src/Hypera.Mcp -c Release -- [--max-sessions 4] [--allow-large-package] [--decode-parallelism <N>]
```

- 通过标准 stdio JSON-RPC 提供服务（`stdout` 严格保留给协议帧，全部日志输出至 `stderr`），支持环境变量 `HYPERA_MCP_MAX_SESSIONS`；多会话场景下 `--decode-parallelism` 默认为 `1`（单线程解码以避免线程池争抢），`--allow-large-package` 默认为 `false`（fail-safe 拒绝）。
- 提供 **14 个 MCP 工具**：会话与交互（`load_hep` [支持可选 `allowLargePackage`，默认 `false`]、`input`、`get_screen`、`screenshot`、`list_sessions`、`end_session`）、状态检查与快照导出（`inspect_vars`、`snapshot`、`restore`、`export_snapshot`、`import_snapshot`、`export_transcript`、`list_session_files`、`export_session_file`）。

---

## 宿主集成指南

### 1. 一行启动（`HyperaGameHost` —— 自动识别目录 / `.hep` / `.zip` / `.heb`）

```csharp
using Hypera.Audio;
using Hypera.Runtime;
using MinorShift.Emuera.Runtime.Utils.PluginSystem;

using var host = HyperaGameHost.Load(
    @"C:\Games\MyEraGame.hep", // 或散装目录 / .zip / .heb
    new HyperaGameLoadOptions
    {
        SaveDirectory = @"C:\Games\MyEraSaves",
        AudioBackend = new CrossPlatformAudioMixer(),
        AutoStartSystemFlow = true, // 自动进入 BEGIN TITLE
    });

// 可选：挂载旧版 CALLSHARP 插件桥接
using var plugins = new PluginManager(host.Engine);
plugins.LoadPlugins();
host.Engine.SharpPluginHost = plugins;

while (true)
{
    EngineStepStatus status = host.Engine.Step();
    if (status == EngineStepStatus.WaitingInput && host.Engine.PendingInputRequest is { } req)
    {
        host.Engine.SubmitInput(new InputResponse(req.GenerationId, IntValue: 0));
    }
    else if (status is EngineStepStatus.Completed or EngineStepStatus.Faulted)
    {
        break;
    }
}
```

### 2. Console / 无头渲染测试宿主

直接使用 `Hypera.Cli` 的 `AnsiConsoleHost` 或调用 `hypera run <path> --headless-frames <dir>`，可将每一帧自动渲染为高保真 Skia PNG 并输出 24-bit TrueColor ANSI 终端界面。

### 3. WinForms 桌面宿主（`Hypera.Views.WinForms`）

```csharp
var host = HyperaGameHost.Load(@"C:\Games\MyEraGame", new HyperaGameLoadOptions { AutoStartSystemFlow = true });
var view = new Hypera.Views.WinForms.HyperaSkiaControl
{
    Dock = DockStyle.Fill,
    Engine = host.Engine,
};
form.Controls.Add(view);
view.StartLoop();
```

### 4. WPF 桌面宿主（`Hypera.Views.Wpf`）

```csharp
var host = HyperaGameHost.Load(@"C:\Games\MyEraGame", new HyperaGameLoadOptions { AutoStartSystemFlow = true });
hyperaSkiaElement.Engine = host.Engine;
hyperaSkiaElement.StartLoop();
```

### 5. .NET MAUI 跨平台宿主

在 MAUI 页面中挂载 `SkiaSharp.Views.Maui.Controls.SKCanvasView`，通过 `ViewportTransform` 将触控/指针物理坐标映射回 `engine.Viewport` 逻辑坐标，在 `PaintSurface` 回调中调用 `SkiaFrameCompositor.RenderScene(e.Surface.Canvas, e.Info.Width, e.Info.Height, engine.ConsoleBuffer.CaptureScene(), engine.Graphics, engine.Sprites)`，并在 `IDispatcherTimer` 中非阻塞推进 `engine.Step()`。

### 6. Web / CloudEmuera 多租户服务端宿主（`IDisplaySnapshotSink`）

实现 `IDisplaySnapshotSink` 并传入 `HyperaGameLoadOptions.DisplaySink`：

```csharp
public sealed class WebSessionSnapshotSink(Action<DisplaySnapshot> pushToClient) : IDisplaySnapshotSink
{
    public void OnDisplaySnapshot(DisplaySnapshot snapshot) => pushToClient(snapshot);
}
```

每当引擎挂起等待输入或帧让出时，Hypera 自动回调 `OnDisplaySnapshot`，服务端无需常驻阻塞线程，可直接将结构化 `DisplaySnapshot`（或离屏渲染帧）经 WebSocket / SignalR 推送至浏览器客户端，收到玩家点击/按键后再调用 `engine.SubmitInput(...)` 恢复执行。

---

## 平台宿主、Web UI 与社区多语言包

### 1. `Hypera.Server`（多用户 Web 托管服务，默认 `0.0.0.0:5080`）

```powershell
# 启动多用户 Web 服务端（默认监听 http://0.0.0.0:5080，数据目录位于 ./data）
dotnet run --project src/Hypera.Server -c Release
```

- **主机模式**：`PlatformHostMode.MultiUserServer`，采用 SQLite WAL（`data/hypera.db`）与 HTTP-only Cookie 鉴权（`/api/auth/register`、`/api/auth/login`、`/api/auth/logout`）。
- **首位自动管理员**：空库下注册的首位用户自动晋升为 `Admin`；普通用户上传的 `.zip` 经并行编译后进入 `PendingReview` 审核队列，管理员审核通过后进入公共池并可标记内含二进制（`.dll`/`.exe` 等）的 `(SHA-256, ByteSize)` 信誉状态。
- **流式下载、并发安全与即时存档端点**：默认配置 `MaxDecodeParallelism = 1` 与 `AllowSoftLimitOverride = false`（面向不可信多用户严格 fail-safe 拒绝超限资源包，且跨并发会话无锁共享 `BytecodeModule` 缓存 `SharedFunctionBindingPlan` 与惰性 `Ordinal` `StringJumpTable`）；`/api/downloads/source/{submissionId}` 严格校验 `AllowSourceDownload` 权限；`/api/downloads/saves/{appId}/zip` 导出当前用户在该应用下的全部存档；`GET` / `POST /api/sessions/{sessionId}/savestate`（上限 64 MiB）提供 `.hss` 二进制即时存档导入导出（配合 `Hypera.Web.UI` 10 槽位 IndexedDB / MAUI 本地磁盘即时存档栏）。

### 2. `Hypera.Maui`（Windows / Android 本地跨平台客户端）

```powershell
# 运行 Windows 桌面版 MAUI Blazor Hybrid 客户端
dotnet run --project src/Hypera.Maui -f net10.0-windows10.0.19041.0 -c Release
```

- 与 `Hypera.Server` 共享 100% 同一套 `Hypera.Web.UI` 与 `Hypera.Platform` 业务层，运行于 `PlatformHostMode.SingleUserLocalAdmin` 免登录本地管理员模式，上传的 `.zip` 并行编译后即时激活可玩；遇到软资源上限时支持交互式确认弹窗（显示压缩体积、解压体积与压缩倍率，可单次放行或按包指纹记忆）；即时存档默认快捷键采用 `F2`/`F4`/`F6`/`F7`。
- **Android 手柄与返回键保护**：`MainActivity` 通过 `IPlaySessionActiveTracker` 感知活动游玩会话，在游玩态拦截手柄 `Keycode.ButtonB`（透传给 WebView Gamepad API 并阻止系统合成 Back）、对控制器 `Keycode.Back` 去抖并注册 `OnBackPressedCallback`，避免按 `B` 或返回键误退应用。

### 3. `Hypera.Platform` 与 `Hypera.Web.UI`

- **`Hypera.Platform`**：提供 `IAuthService`（含按用户 SQLite 持久化的 `InputPreferencesJson`）、`IAppCatalogService`（含原子化 `ForkAppWithPackageAsync` 与历史版本链重排）、`IPackagePipelineService`（启动自动拉起并行编译队列并恢复中断任务）、`IBinaryReputationService`、`IVersionResolutionService`（支持算法 β `KnownLanguagePriority`、`VersionPriority` 与 `AlwaysLastRun`）、`IUserSaveService`（按 `(UserId, AppId)` 跨版本共享并强制单应用配额）、懒加载单例 `IOskCandidateEngine`（读取 `<dataRoot>/ime/` 外部 `.hime` 覆盖）以及 `IRuntimeSessionManager`（多用户无锁共享不可变 `BytecodeModule` 及其 `SharedFunctionBindingPlan` / 惰性 `Ordinal` `StringJumpTable` 缓存、服务端缓存 `FocusableTargetDto`、`SetSessionMessageSkipAsync` 断连自动清零、单会话互斥、步数/超时防死循环熔断）。
- **`Hypera.Web.UI`**：基于 MudBlazor 的极简 Slate & Teal 界面库。`CompilerOptionsEditor` 暴露三档 `BytecodeOptimizationProfile` 与 4 项高级优化开关（`StripDebugStatements`、`AdceElideBoundsChecks`、`ForceDiscardDeadArgParams`、`CompactInstructions`），`SubmissionDiagnosticsPanel` 独立渲染 `Info` 级优化诊断（如 `ERA1901` / `ERA1902`）。`PlayStage.razor` 直连 `GetSessionRenderStateAsync`、`ReadSessionAssetAsync` 与 `HitTestAndClickAsync`，在锁定 `LogicalViewport` 舞台上原生注册 `font/*.ttf` `@font-face`、渲染精灵/动态 WebP/`g:<id>` 画布、同步 `WebAudioTracker`（1 路 BGM + 10 路 SE），并在点击 `CBGSETBMAPG` / `<img srcm>` 时精确回填 `RESULT:3/4/6`；集成 `hyperaInput.js` 统一输入、DOM 三语软键盘 `OskOverlay.razor`（零前端词库下载）、`设置 → 输入与键位` 页签与游玩页工具栏齿轮热改键弹窗（`InputSettingsDialog.razor`；浏览器默认即时存档键为 `Alt+Shift+S`/`L`/`[`/`]`）。

### 4. 分层内嵌语言包与热插拔社区覆写（`locales/*.json`）

- 语言包按职责分层内嵌三语词典（`en` / `ja` / `zh-CN`）：`Hypera.Core` 仅保留编译器结构化诊断键（`diag.ERA*`）与 `HyperaLocalizer` 引擎（支持 `MergeBuiltInResources` / `MergeJsonOverlay` / `TryGetExactTemplate`）；`Hypera.Input` 内嵌 `settings.input.*`（`InputLocales.RegisterInto`）；`Hypera.Web.UI` 内嵌 Web / 平台界面键（`WebUiLocales.RegisterInto`）；`Hypera.Standalone` 内嵌独立桌面端 `Locales/*.json`（`standalone.*`），支持在 `编辑 → 设置...` 中实时热切换界面语言（含 `auto` 跟随系统）并持久化到 `config.json` 顶层 `"uiLanguage"` 字段（外部社区包放于 `<exeDir>/locales/*.json`，缺失键回退 `en`）。
- 在 `Hypera.Server` / `Hypera.Maui` 中将社区翻译文件放入运行时目录 `data/locales/<lang>.json`（例如 `data/locales/ko.json`），`HyperaLocalizer` 会通过 `FileSystemWatcher` 自动热加载并覆盖所有已合并的内置包，立即出现在导航栏与设置页语言列表中，无需重新编译；缺失键自动回退至 `ja`：

```json
{
  "_meta": {
    "code": "ko",
    "nativeName": "한국어",
    "englishName": "Korean"
  },
  "app.play": "플레이",
  "diag.ERA1426": "정의되지 않은 변수 또는 식별자 '{0}'입니다."
}
```

---

## 许可证（License）

`Copyright (c) 2026 JoyJ. All rights reserved.`

本项目当前采用 **All Rights Reserved**（保留所有权利），暂未授予任何开源复制、修改或再分发许可。详见 [`LICENSE`](LICENSE)。内嵌三语软键盘 `.hime` 词库所使用的第三方宽松许可数据资产（Apache-2.0 / BSD-3-Clause，不含 GPL 词库）归属与许可全文请参阅 [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)。
