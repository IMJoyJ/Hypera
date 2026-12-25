# Hypera 演进路线图（Roadmap）

> 本文档记录 Hypera 自 `v4.0` 稳定基线之后的演进规划、关键架构冻结条款与远期愿景。
> Hypera 保持中立引擎定位：核心代码与官方发布包不包含任何第三方游戏脚本或资产；官方 Emuera / EM+EE 语义由内核原生提供超集支持，第三方社区扩展指令与现代扩展能力则通过标准库原语与原生插件体系承载。

---

## 1. 远期愿景（Long-Term Vision）

Hypera 的目标不仅是“更快的 Emuera 兼容实现”，而是面向文字冒险与 ERA 生态的**现代跨平台虚拟运行时与无侵入 Mod 平台（The Modern ERA Runtime & Modding Platform）**：

1. **无损历史容器**：作为官方 Emuera / EM+EE 的原生超集，配合 `.hep` 单文件资源包、`.hss` 跨端即时存档与确定性 Replay，让经典脚本作品跨 Windows / Linux / macOS / Android / iOS / Web / RetroArch 长期可归档、可复现、可游玩。
2. **统一 Web / WASM 渲染与零负担分发**：以统一的前端组件库（`Hypera.Web.UI`）和 Headless `.NET` WASM 运行时收敛 Web 端与混合客户端的维护成本，让浏览器端与离线 PWA 直接承担执行算力，同时提供易于嵌入第三方站点的标准 WASM SDK。
3. **全端一致的热插拔 Mod 与插件生态**：终结“打 Mod 必须手改源码、换功能必须换定制可执行文件、C# DLL 插件无法在 Android / Web / NativeAOT 安全运行”的历史困境。主游戏 `.hep` 保持只读干净，汉化、平衡调整、口上扩展、第三方兼容层与现代扩展均以声明式原生插件叠加上去，一次编写全端运行。
4. **AI-Native 与现代交互载体**：依托无栈异步 VM、`Hypera.Mcp`、流式 HTTP/SSE、WebSocket、JSON、音频流原语与确定性重演，天然支持 LLM 动态润色/口上、实时 TTS 语音演绎、联机观战/同步以及自动化 QA 代理。
5. **现代创作者工程闭环**：从 Packager 静态诊断到 Live Inspector 实时变量检视、Side Console 多行代码块即时实验、再到 Replay 最小崩溃复现包，把 ERA 开发与调试拉入现代工程体验。

---

## 2. 分阶段迭代总览

```mermaid
flowchart LR
    A["Phase A (v4.1)<br/>修改器 / Side Console / SkSL 滤镜"] --> B["Phase B (v4.2–v4.3)<br/>Replay 事件流 / ConfigLoader 全对齐"]
    B --> C["Phase C (v5.0)<br/>统一 WASM 运行时与 Web.UI 多端收敛"]
    C --> D["Phase D (v6.0)<br/>HEB v5 最终格式 / HPR_* 原语 / .hpx 声明式插件与提速"]
    D --> E["Phase E (v6.1)<br/>VM 异步 / Capability 沙盒 / 运行期 Hook / 宿主插件 UI"]
    E --> F["Phase F (v6.2+)<br/>兼容插件与 LLM / TTS / 联机示范生态"]
```

> **ABI 节奏原则**：Phase A、Phase B（含 `v4.3` `ConfigLoader` 收口）以及 **Phase C（`v5.0` WASM 统一方向）** 均保持 `.heb` v4 字节码格式 100% 兼容；**Phase D（`v6.0`）** 落地最终稳定版 **`.heb` v5** 可扩展格式（`BytecodeModuleHeader.LowestReadableVersion = 5`，未来引擎永久向前兼容所有 v5 文件，仅通过可选/必选扩展区段 `FEAT` / `EXTI` / `FNAT`、枚举追加与特性名演进，不再破坏旧包），同时 `.hep` 若仍附带 ERB 源码则在遇到旧版字节码时自动重编回退。

---

## 3. 各阶段详细规划

### Phase A (`v4.1` — 已交付) — 开发者工具与视觉体验升级（零 HEB 破坏性变更）

在保持 `.heb` v4 100% 兼容的前提下，优先补齐玩家与未来插件作者最迫切的调试与视觉基础设施：

- **内核实时变量检视与修改器（Live Variable Inspector & Editor）**
  - 下沉至 `Hypera.Core` 的 `EngineVariableInspector` 服务：支持全局标量/多维数组、角色表与 `CHARADATA`、当前帧局部与函数静态变量的结构化浏览、按名称与 CSV/ERD 标签检索、“仅显示非零/非空”过滤、以及经典修改器式**数值快照扫描（首次扫描 / 再次按值或变化方向过滤）**。
  - 写入护栏：拒绝只读/常量/计算伪变量、严格维度越界校验、写入前自动打入 Undo 检查点（尽力保底；同时明确告知修改者需对游戏逻辑异常或存档损坏自负全责）。
  - 跨宿主接入：`Hypera.Standalone` 提供非模态「变量修改器」窗口；`Hypera.Web.UI`（`Hypera.Maui` 本地单人模式及受权管理员模式）提供侧边工具抽屉；`Hypera.Server` 普通多租户玩家默认严格禁用。
- **Side Console（多行 ERB 代码块即时执行 / REPL）**
  - 在 `RuntimeDynamicCompiler` 上扩展多行 ERB 代码块瞬态编译管线，复用完整 `ErbProjectCompiler` 语句编译器与 `CallFrame.CodeOverlay` 瞬态指令层，**零污染只读共享 `BytecodeModule`**。
  - 支持在当前运行状态直接执行多行控制流（`IF`/`ELSE`/`ENDIF`、`FOR`/`NEXT`、`WHILE`/`WEND`、`REPEAT`/`REND`、`SELECTCASE`、`#DIM`/`#DIMS` 临时局部变量、`CALL`/`CALLFORM`、`PRINT*` 与任意赋值）；同时保留单行纯表达式即时求值回显。
  - 安全隔离：独立指令预算防死循环、自动捕获执行异常与意外挂起并恢复主流程现场（不把主游戏打成 `Faulted`）、执行前自动创建 Undo 检查点。
  - 为 Phase E 的插件 Overlay 字节码链接机制提前验证底层执行模型。
- **SkSL 画面滤镜与后处理管线（Post-Processing Shaders）**
  - 在 `SkiaFrameCompositor` 尾部引入可插拔 `SKRuntimeEffect`（SkSL）后处理管线：关闭时走零拷贝直通路径；开启时复用离屏 `SKSurface` 合成回逻辑视口区域，且不引入破坏按钮点击命中的几何畸变，输入/OSK 叠加层绘制在滤镜之后保证清晰可读。
  - 内置经典预设：**无**、**大颗粒 LCD 点阵**、**CRT 扫描线**、**护眼暖纸**、**复古绿屏**、**复古琥珀**，并支持桌面端加载自定义 `.sksl` 文件（暴露统一 Uniform：`iImage`、`iResolution`、`iLogicalSize`、`iTime`、`iIntensity`、`iPixelScale`），语法错误安全降级并反馈诊断。
  - 跨宿主同步：WinForms / WPF / Standalone 支持完整 SkSL 与 `config.json` 持久化；`Hypera.Web.UI`（Server / MAUI）在 DOM 舞台提供视觉对齐的等效滤镜预设与本地持久化。

---

### Phase B (`v4.2` – `v4.3` — 已交付 / 收口完成) — 非确定性边界、确定性 Replay 与上游配置全面对齐

在进入 WASM 与外部异步扩展之前，确立确定性边界与官方 EM+EE 配置 100% 对齐基线：

- **非确定性边界抽象（`v4.2` 已交付）**：已落地 `ITimeProvider`（含 `SystemTimeProvider` / `FixedTimeProvider`）与 `INondeterministicBoundary`，统一收口 `GETTIME`、`GETTIMES`、`GETMILLISECOND`、`GETSECOND`、`OUTPUTLOG`、`DataTable` `DT_ROW_ADD` 行 ID、初始与无参 `RANDOMIZE` 种子以及 `MOUSESKIP`/`MESSKIP`/`skipWithDefault`/`GETKEY*`/`MOUSEX`/`MOUSEY`/`ISACTIVE`/`GETMEMORYUSAGE`/`SPRITEGETCOLOR` 等全部脚本可见外部读取。
- **确定性事件流（`.hrp` Deterministic Tape，`v4.2` 已交付）**：
  - `ReplayCodec`（NativeAOT STJ 源生成 + Zstd + CRC-32 + 解压炸弹防护）记录模块/包指纹、编译参数、引擎协议版本、初始随机种子、状态摘要与顺序事件流（预留 Phase D 异步/网络 `0x80..0x82` 事件桩）。
  - **RNG 确定性支持**：默认 `SFMT-19937`（`UseNewRandom = false`）零逐次开销且天然支持任意 Keyframe Seek；`UseNewRandom = true`（`System.Random`）默认自动捕获采样值以同时保证跨运行时与 Keyframe Seek 确定性（亦可显式关闭仅靠种子从头重演）。
  - **关键帧 Seek、实时接管与最小复现包**：周期性内嵌轻量 `.hss` 关键帧，支持前进/后退时间线拖动（`SeekToInputIndex`）、随时中断接管继续游玩（`DetachAndResumeLive`）与 `MinimalReproExporter` 一键脱敏导出最小复现 `.hrp`，已接入 CLI、Standalone 与 Web Server / MAUI。
- **ConfigLoader 与上游 EM+EE 全面收口（`v4.3` 收口完成）**：
  - 完整对齐官方 `Emuera.NET 1824+v22+EMv18+EEv52fix` 全部 123 项 `ConfigCode` + `PluginAvailableWarn` + 经典 `SystemSaveInUTF8`（共 **125** 项），补齐 `ValidExtension` 三层级联/锁定/`GETCONFIGS` 逗号输出、6 项缺失枚举（`UseImageBuffer` / `RikaiColorBack` / `RikaiColorText` / `StainDefault` / `ExpLvDef` / `PalamLvDef`）、官方英文键名修正与全量简体中文别名，并接线 `FunctionNotCalledWarning`（`ERA1707`）、`WarnBackCompatibility`、`DisplayWarningLevel` 与 `EmueraLang` 默认回退。详见 [`docs/config-loader-todo.md`](config-loader-todo.md)。

---

### Phase C (`v5.0` — 已完成) — 统一 WASM 运行时与多端 Web 渲染收敛（零 HEB 破坏性变更）

解决当前 Web 端（重服务端算力的 `Hypera.Server` Blazor Server）与实质 Web 端（重平台打包维护的 `Hypera.Maui` Blazor Hybrid）割裂与高维护成本问题，在**复用 `Hypera.Web.UI` 统一多端渲染**的前提下，构建一套独立、易调用、高性能的 `.NET 10` WASM 运行时体系：

#### 1. 统一渲染层收敛（复用 `Hypera.Web.UI`）
- **单一 UI 组件库原则（已冻结）**：继续以 `Hypera.Web.UI`（MudBlazor RCL、`PlayStage`、统一输入、DOM 三语 OSK、即时存档、修改器与回放抽屉）作为 Web、离线 PWA 与混合客户端的唯一共享界面层，确保多端视觉、交互与本地化 100% 统一，避免平行维护多套前端。
- **运行期会话抽象解耦**：将 `Hypera.Web.UI` 所依赖的 `IRuntimeSessionManager`、目录存储、存档管理与资产流式读取与服务端 EF Core 彻底解耦，提供面向浏览器的客户端本地实现（对接 WASM Worker），使同一套组件无缝切换「纯本地 WASM 运行」与「远端云服务协同」。
- **双渲染路径预留**：首期无缝复用现有 `ConsoleScene` → DOM `PlayStage` 渲染管线（零重写、高清晰文本、移动端缩放友好）；同时预留 `OffscreenCanvas` + Skia WebGL 像素直出模式，按需实现与桌面端 100% 像素对齐的 SkSL 滤镜与瓦片渲染。

#### 2. 分层产物形态（`Hypera.Wasm` + `@hypera/wasm` SDK）
- **Headless Worker 运行时（`Hypera.Wasm`，`.NET 10` `browser-wasm` `[JSExport]`）**：
  - 独立运行在 **Dedicated Web Worker** 中，绝不阻塞浏览器主线程 UI；
  - 仅引用 `Hypera.Core` + `Hypera.Input`（剥离 EF Core、`Hypera.Platform` 多租户后端与桌面 `Hypera.LegacyPluginShim`），强制 `MaxDecodeParallelism = 1`，主路径直接加载预编译 `.hep` v2 / `.heb` v4，并支持按需开启 `.NET` WASM AOT（或热点部分 AOT）优化紧密循环性能。
- **轻薄 TypeScript 调用 SDK（`@hypera/wasm`）**：
  - 封装 Worker 生命周期、异步 Promise RPC、`Transferable ArrayBuffer` 零拷贝图片/字体/音频传输、WebAudio 1+10 通道与 OPFS 存储桥接；
  - 不仅服务官方 `Hypera.Web.UI` 宿主，也让任意第三方网页、前端框架或文档站能够以数行 ES Module 代码直接嵌入与驱动 Hypera 引擎（`mountHep` / `step` / `submitInput` / `undo` / `captureScene` / `readAsset` / `saveState` / `replay` / `inspectVars` / `queryOsk`）。

#### 3. 浏览器大包流式 I/O、持久化与依赖治理
- **防 OOM 的 OPFS 分页流式 VFS**：针对 wasm32 线性内存限制（尤其移动端浏览器约 512 MiB – 1 GiB 实际安全上限），严禁将大型 `.hep` 整体读入 `MemoryStream`；在 Worker 中基于 **OPFS `FileSystemSyncAccessHandle`**（或分页 `File.slice` 缓存）实现随机可寻址 `Stream` 喂给 `HepArchiveVfs`，保持单线程顺序流式解压与按需资产驻留。
- **本地存储替代 EF Core**：浏览器侧采用 IndexedDB 存储轻量目录/配置元数据，OPFS 存储 `.hep` / `.sav` / `.hss` / `.hrp` 大文件；支持用户直接导入本地 `.hep`/`.zip` 或导出完整存档。
- **首包与可选能力拆分**：
  - `SkiaSharp` + `HarfBuzzSharp` 通过 `NativeAssets.WebAssembly` 静态链接并配合 PWA Cache Storage 持久化缓存（仅首次下载）；
  - `Hypera.Input` 内嵌约 1.7 MiB `.hime` 中日词库在 WASM 端支持按需懒加载 fetch；
  - 脚本使用 EE `SQL_*` 时，经由 `IDatabaseBackendFactory` 按需桥接 `sqlite-wasm`（OPFS VFS）；
  - 旧版 Windows `CALLSHARP` 二进制插件明确保持桌面原生独占，不进入浏览器沙盒。

#### 4. 多端宿主矩阵收敛
- **纯前端离线 PWA（跨平台统一本地端）**：一次构建覆盖 Windows / macOS / Linux / Android / iOS，支持“添加到桌面”与完全离线游玩，直接承担原本 `Hypera.Maui` 的绝大多数本地游玩需求，大幅降低原生平台构建与签名维护成本。
- **轻量化 `Hypera.Server`（云端社区与同步层）**：游玩算力从服务器下沉至客户端 WASM 后，服务端专注于账号鉴权、应用目录/审核、`.hep` 静态/Range 分发以及 `.sav`/`.hss`/`.hrp` 云端存档同步，服务器并发内存与 CPU 成本下降 1–2 个数量级，且弱网/断网零延迟。
- **原生客户端边界清晰**：`Hypera.Standalone` 继续作为桌面端高性能原生旗舰（散装目录热开发、1 GiB+ 超大包、`CALLSHARP`、自定义 `.sksl`）；`Hypera.Maui`（或极薄 WebView 原生壳）仅按需服务商店分发与深度系统集成场景。

---

### Phase D (`v6.0` — 已交付) — `.heb` v5 最终稳定格式、`HPR_*` 画面/音频原语、`.hpx` 声明式原生插件平台与核心性能优化

将 `Hypera.Core` 演进为长期稳定的最终字节码 ABI 与全平台零本地代码插件底座，同时完成核心渲染、持久化与 VM 性能代际提升：

#### 1. `.heb` v5 最终可扩展字节码格式与 ABI 冻结
- 冻结 `.heb` 核心枚举并引入可扩展区段区（`FEAT` 所需特性名、`EXTI` 扩展指令导入签名、`FNAT` 导出/体省略函数属性），新增 `CallExtension` / `LoadByRefTarget` 指令码。
- `BytecodeModuleHeader.LowestReadableVersion = 5` 作为永久基线；无法读取时抛出包装 `BytecodeCompatibilityException` 的 `InvalidDataException`，明确区分过旧版本（需重打）、过新版本、缺失特性或未知必选区段。
- 内置样本语料库（`HebCorpus` / `MasterSaves`）固化回归基线；线性时间完整字节码校验器与 `.sav`/`.hss` 损坏预检确保失败前零污染运行态。

#### 2. `HPR_*` 正交屏幕、音频与环境标准原语
- 所有 Hypera 独有内置指令、表达式函数与系统变量统一以 **`HPR_`** 开头，彻底避免与官方 Emuera / EM+EE 或社区魔改指令冲突：
  - **屏幕与文字特效**：`HPR_OVERLAY color, opacity, ms`（基于 `ConsoleScene.ElapsedAnimationMs` 时钟的平滑全屏遮罩淡变）、`HPR_TEXT_OUTLINE color, width`（0–16 px 字体描边，不改变字宽）、`HPR_TEXT_BGCOLOR color, opacity`（文字背景底色）、`HPR_LAYER_TRANSFORM depth, x, y, scale, degrees, opacity`（背景图层平移/缩放/旋转/透明度变换）；
  - **音频控制**：`HPR_AUDIO_FADE channel, volume, ms`（BGM/SE 通道平滑淡变）、`HPR_AUDIO_STATE(channel)`（回放状态查询，接入确定性边界）；
  - **插件与宿主探测**：`HPR_HASINSTR("NAME")`、`HPR_ARGCOUNT()`、`HPR_ENV_HOST`（`desktop`/`server`/`browser`/`libretro`/`mobile`/`cli`/`tool`）、`HPR_ENV_PLUGINS`、`HPR_ENV_NETWORK`。
- 外层多端渲染同步落地：Skia 桌面宿主（WinForms / WPF）、`Hypera.Web.UI` DOM 舞台（含 CSS 变换/描边/底色、本地无 RPC 遮罩渐变与 WebAudio 淡变）以及 `Hypera.Wasm.Core` / `@hypera/wasm` SDK 全链路打通。

#### 3. `.hpx` 声明式原生插件平台（编译期声明 + 链接期解析 + 对象隔离）
- **纯 ERB 跨平台插件**：插件无需 C# 或本地二进制，仅包含 `plugin.json` Manifest 与 ERB 处理函数，同一插件包可在桌面、WASM、移动端与 Libretro 全端一致运行。
- **编译期声明与导出**：游戏通过 ERH 中的 `#HPR_INSTR` / `#HPR_FUNC` / `#HPR_FUNCS` 声明扩展指令与函数（支持 `INT`/`STR`/`REF`/`REFS`/`FORM`/可选参 `?`/变长 `...` 与指令分组 `"group"`），通过 `#HPR_EXPORT` 保留仅由插件 `TRYCALL` 调用的导出函数。
- **链接器、策略与完全对象隔离**：内核提供 `PluginCatalog` / `PluginSelection` / `PluginPolicy`（支持 `AllowShipped` 服务端开关）/ `PluginPackageWriter`；插件与主游戏拥有完全隔离的变量、函数、画布（Graphics）、精灵（Sprite）、Map、XML 与 DataTable 空间，并具备资源上限与失败降级隔离（坏插件单独跳过不影响游戏启动）。
- **免声明兼容（`DeclarePluginInstructions`）与增量编译缓存（`CompileCache`）**：宿主可通过 `DeclarePluginInstructions = true` 让魔改 Emuera 老游戏在不修改 ERH 的前提下使用 `.hpx` 插件指令（按完整标识符边界过滤，无关插件零污染 `.heb` 指纹）；引入可选双层内容寻址 `ICompileCache` / `DirectoryCompileCache`（已接入 `Hypera.Standalone` 散装目录加载，大型工程二次启动实测提速 **8.3×** 且 `.hss`/`.hrp`/诊断 100% 一致）。

#### 4. `IGlyphRasterizer` 宿主缺字光栅化与全栈性能优化
- 引入 `IGlyphRasterizer` 接口（16 MiB LRU `Alpha8` 掩码缓存、与 `STRLENS` 严格一致的半/全角宽度表、失败自动回退与非轴对齐矩阵安全绘制），允许任意宿主（含浏览器 WASM Canvas）按需渲染系统字体缺失的字符/Emoji。
- 核心性能与内存硬化：拆分 VM 主分发循环重新吃满 .NET JIT 内联（热循环最高提速 **3.4x**、较旧版快 **2.1x**）、编译期词法分析复用 token 列表（大型游戏加载提速约 **1.4x**）、按字体缓存换行 run width、`.hss` 池化 Span 缓冲与 x86 `PCLMULQDQ` 硬件 CRC-32（序列化提速约 **3.1x**、反序列化约 **2.3x**）、生命周期显式内存回收与 WASM 端低峰值内存序列化。

---

### Phase E (`v6.1` — 已交付) — 无栈异步 VM、Capability 权限沙盒、运行期 Hook 与宿主插件 UI

在 `.heb` v5 稳定扩展格式与 `.hpx` 声明式插件底座之上，以非破坏性扩展区段/特性名的方式补齐异步网络、运行期 Monkey Patch 与全宿主插件交互闭环：

#### 1. 无栈异步状态机与外部扩展原语（**已交付**）
- 已落地 `EngineStepStatus.WaitingAsync`、`WhenAsyncReady`、`SkipAsyncWait` 与非阻塞整数句柄任务表（`HPR_TASK_*`），挂起时释放宿主机线程（已接入 CLI、WinForms、WPF/Standalone、Platform/Server/MAUI YieldPump、WASM/PWA、Libretro 与 MCP 全部外层宿主）。
- 完整落地 `HPR_HTTP_*`（全量/分片/SSE/Base64 四模式）、`HPR_WS_SEND`、`HPR_JSON_*`、`HPR_BASE64`/`HPR_UNBASE64`/`HPR_URLENCODE`/`HPR_URLDECODE`/`HPR_HASH`/`HPR_HMAC`、`HPR_STORE_*`、`HPR_CFG_GET`/`HPR_CFG_GETS`、`HPR_PRINT_STREAM`/`HPR_PRINT_STREAM_END` 与 `HPR_AUDIO_PLAY`（含 WebAudio `PlaySoundEffectData` 内存流播放）。
- 完整落地 SaveState `PTSK` 持久化、Undo 任务取消/复原与 Replay `0x80..0x82` 确定性重演事件流。

#### 2. Capability 权限沙盒与多租户安全边界（**已交付**）
- `Hypera.Core` 保持**零直接网络/零直接磁盘访问**，网络执行物理拆分至独立库 `Hypera.Network`（内置 `NetworkGuard` 阻断回环/私网/Link-Local/CGNAT/云元数据与 IPv4-mapped/NAT64/6to4/ISATAP 隧道、`Connector` DNS 绑定防重绑定、逐跳重定向二次校验与跨源脱敏、流式 `SecretFilter` 防回显泄露，强制校验 TLS 证书有效期）。
- **桌面端 / 本地单人端 / WASM 离线端**：插件在 Manifest 中声明 `capabilities.network` / `storage` 与 `config` Schema（`int`/`bool`/`string`/`color`/`enum`/`secret`），由隔离的 `PluginSecretStore` 单独保存密钥与逐插件联网授权，`PluginManagerDrawer` 动态渲染配置面板并即时热更新；浏览器离线 PWA 提供基于原生 `fetch()`（禁自动重定向）与 `ClientWebSocket` 的 `BrowserFetchPluginNetwork`。
- **`Hypera.Server` 多租户 Web 端安全模型**：默认 `AllowPluginNetworkOnServer = false` 禁止服务端出网，按需开放时强制启用 `NetworkGuard.PublicOnly` + 可选管理员域名白名单 `AllowedServerPluginNetworkHosts` + 更严格的并发与响应字节上限。

#### 3. 插件平台演进（**已交付**，详见 [`docs/plugin-architecture-decisions.md`](plugin-architecture-decisions.md)）
- **插件依赖关系、替换与客户端双冲突策略**：支持 `requires`（含 `order: "after"|"any"`）、`after`、`replaces` 与 `PluginConflictPolicy`（`Override` 默认覆写 / `Refuse` 严格拒绝），并保持规范的 `PluginResolution.Packages` 单一解析顺序与 `AutoEnableNewPlugins`。
- **`id` 与 `state` 状态域解耦**：默认 `state = id`（或首个 `replaces` 目标）保持严格隔离；可选声明共享/接管 `state` 域以支撑同生态协作、补丁局部覆写与投毒替换无缝继承存档（链接期强校验类型/维度一致，`BindingReport.CrossStateAccess` 与 `PluginTrust.ForeignIds` 显式审计，不兼容存档坚持 *let it crash*）。
- **洋葱覆写链（`HPR_CALL_BASE` / `HPR_CALL_BASE_AS`）**：完整覆盖扩展指令、游戏用户函数（`@TARGET`）、`#EVENT` 与白名单引擎内建/动态调用（链接期按需字节码改写保证零性能退化；`TRYCALLFORM`/`CALLFORM` 采用透明实参帧透传保留任意 `INT`/`STR`/`REF` 与 `CATCH` 语义）。
- **中立签名原语、独立私有签发中心与全宿主信任客户端**：公开仓 `Hypera.Core` 暴露纯离线 `ML-DSA-87` 签名与 DSSE `PluginTrustBundle`；独立私有签发信任中心 `Hypera.PluginCenter` 已部署上线至 `https://era.duels.link/plugin-trust`；全宿主通过 `PluginTrustClient`（内嵌公开根公钥与基线文档，`If-None-Match`/304、防回滚、单调时钟与按需公钥拉取，支持 `HYPERA_TRUST_URL` 自建或 `off` 离线）与 CLI `trust-sync`/`submit`/`submission`/`download` 完成全闭环。
- **自定义 Config Schema（`HPR_CFG_*`）**：支持 `int` / `bool` / `string` / `color` / `enum` / `secret`，宿主 UI 自动渲染配置面板，`secret` 隔离存储不随存档/日志/Replay 泄露。

#### 4. 外层宿主 `.hpx` 插件生态闭环与浏览器 `IGlyphRasterizer`（**已交付**）
- 已在全部 8 个外层宿主完成原生 `.hpx` 插件、信任客户端、异步步进与能力沙盒接入：`Hypera.Cli`、`Hypera.Packager`、`Hypera.Standalone`、`Hypera.Platform` / `Hypera.Server` / `Hypera.Web.UI` / `Hypera.Maui`、`Hypera.Wasm.Core` / `@hypera/wasm` / `Hypera.Web.Wasm`、`Hypera.Libretro` 与 `Hypera.Mcp`。
- 已在 `Hypera.Wasm` Dedicated Worker 与 `Hypera.Web.Wasm` PWA 接入基于浏览器 `OffscreenCanvas` 的同步 `IGlyphRasterizer` 实现，使 WASM Skia 像素渲染模式支持任意系统 CJK / Emoji 字体。

---

### Phase F (`v6.2+` — 示范生态全部落地) — 示范插件与生态验真

用最复杂的真实需求验证整套标准库、WASM 运行时与插件平台真正闭环（详见 [`samples/plugins/README.md`](../samples/plugins/README.md)）：

1. **第三方社区分支兼容插件包（已交付）**：`hypera.compat-pack`（屏幕淡变/闪屏、描边、文字底色、图层变换、音频淡变与状态查询）+ `hypera.compat-cinema`（interface `6.1` `requires` + 共享 `state` + `wraps`/`HPR_CALL_BASE` 伴生补丁）。
2. **AI / LLM 流式伴随示范插件（已交付）**：`hypera.ai-narrator` — 基于 `HPR_HTTP_*` SSE 流式 + `HPR_JSON_*` + `HPR_PRINT_STREAM` + `HPR_STORE_*` 持久化多轮记忆 + `secret` Bearer 令牌注入。
3. **实时 TTS 语音示范插件（已交付）**：`hypera.tts-voice` — 基于非阻塞二进制 Base64 响应（`HPR_HTTP_SEND(..., 3)`）+ 可跳过等待 + `HPR_AUDIO_PLAY` 内存音频直出（桌面混音器与浏览器 WebAudio 全链路打通）。
4. **联机 / 观战原型插件（已交付）**：`hypera.coop-sync` — 基于持久 WebSocket（`ws://`/`wss://`）、`HPR_WS_SEND`、`HPR_TASK_NEXT` 与 `HPR_STORE_SAVE` 验证轻量化联机广播与观战同步。

---

## 4. 配套文档

- 引擎内部架构、二进制格式（`.heb` / `.hep` / `.hss` / `.hime` / `.hrp`）与渲染管线：[`docs/architecture.md`](architecture.md)
- 原生插件（`.hpx`）与编译缓存架构决策记录（ADR）：[`docs/plugin-architecture-decisions.md`](plugin-architecture-decisions.md)
- 官方 Emuera 配置项对齐收口清单：[`docs/config-loader-todo.md`](config-loader-todo.md)
- 上游指令与特性覆盖目录：[`docs/upstream-catalog.md`](upstream-catalog.md)
