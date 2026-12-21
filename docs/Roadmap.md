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
    C --> D["Phase D (v6.0)<br/>VM 异步 / Capability 沙盒 / HPR_* 标准库"]
    D --> E["Phase E (v6.1)<br/>原生插件平台 (Hook + 语法扩展 + Config)"]
    E --> F["Phase F (v6.2+)<br/>兼容插件与 LLM / TTS / 联机示范生态"]
```

> **ABI 节奏原则**：Phase A、Phase B（含 `v4.3` `ConfigLoader` 收口）以及 **Phase C（`v5.0` WASM 统一方向）** 均保持 `.heb` v4 字节码格式 100% 兼容，现有 `.hep` v2 / `.heb` v4 / `.hss` / `.hrp` 可零重编译直接跨桌面与浏览器 WASM 端运行；破坏性 VM 状态与字节码演进（`.heb` v5）整体收束到 **`v6.0`（Phase D）**，避免连续多个大版本碎片化。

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

### Phase C (`v5.0` — 核心交付完成) — 统一 WASM 运行时与多端 Web 渲染收敛（零 HEB 破坏性变更）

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

### Phase D (`v6.0`) — VM 异步原语、Capability 安全沙盒与 `HPR_*` 标准库（`.heb` v5）

将 Hypera VM 从封闭单机脚本机升级为**可异步挂起、具备最小权限沙盒与现代标准库原语的可编程运行时**（集中承载 `.heb` v5 升级）：

#### 1. 命名空间约定
- 所有 Hypera 独有内置指令、表达式方法与系统符号统一以 **`HPR_`** 开头，彻底避免与官方 Emuera / EM+EE 或社区魔改指令冲突。
- 二级功能前缀规划：
  - `HPR_TASK_*`：异步任务句柄、等待、轮询、取消与超时
  - `HPR_HTTP_*` / `HPR_WS_*`：HTTP 请求、SSE 流式读取与 WebSocket 双工通信
  - `HPR_JSON_*` / `HPR_B64_*` / `HPR_HASH_*` / `HPR_URL_*`：现代数据编码与序列化
  - `HPR_FS_*` / `HPR_KV_*`：插件隔离沙盒存储与键值持久化
  - `HPR_CFG_*`：插件自定义配置读取与状态查询
  - `HPR_PRINT_STREAM_*`：流式增量文本输出与局部刷新
  - `HPR_TEXT_*` / `HPR_LAYER_*` / `HPR_OVERLAY_*` / `HPR_AUDIO_*`：正交渲染、图层特效与音频控制原语
  - `HPR_CALL_BASE` / `HPR_CALLF_BASE`：运行期 Hook 链式基类调用

#### 2. 无栈异步状态机
- 新增 `EngineStepStatus.WaitingAsync`，挂起时释放宿主机线程（天然兼容浏览器 WASM Worker 与服务端异步循环），绝不阻塞 UI 线程或服务端线程池。
- 双层原语：协作式协程 `AWAIT`（插件脚本保持直观顺序写法）+ 非阻塞整数句柄 `HPR_TASK_*`（支持并发拉取音频/网络与流式分块读取）。
- 明确定义异步挂起期间及存在外部句柄时的 SaveState / Undo / Replay（`0x80..0x82` 事件桩）契约。

#### 3. Capability 权限沙盒与多租户安全边界
- `Hypera.Core` 保持**零直接网络/零直接磁盘访问**，全部经由宿主注入的能力接口（`IHyperaNetworkCapability`、`IHyperaStorageCapability`、`IHyperaPluginConfigStore`）执行。
- **桌面端 / 本地单人端 / WASM 离线端**：插件在 Manifest 中声明所需权限（域名模式、私有存储空间、配置访问），首次加载时由用户确认授权并按包记忆。
- **`Hypera.Server` 多租户 Web 端安全模型（已冻结）**：
  - **默认禁止服务端任意出网**，防止 SSRF 与代理滥用；
  - 对于 LLM / TTS 等由玩家自备 API Key 的扩展场景，优先通过**浏览器侧直连 / 代理转发（Client-Side Fetch Relay，WASM 端原生天然具备）**由当前玩家浏览器直接发起请求（零服务端出口流量、零服务端内网 SSRF 风险、密钥无需托管在服务器）；
  - 对于联机等确需服务端出网的场景，仅开放管理员显式配置的域名白名单，并在 DNS 解析后对目标 IP 执行严格 SSRF 校验（硬拒绝回环、私网、Link-Local、云元数据地址、重定向二次校验及速率/字节数上限）。

#### 4. 正交渲染与音频原语（打通脚本插件与屏幕/音频的最后一公里）
- 不将特定第三方社区分支的私有指令硬编码进核心，而是提炼极简正交原语：
  - 文本扩展：字体描边（`HPR_TEXT_OUTLINE`）、文字背景色（`HPR_TEXT_BGCOLOR`）；
  - 画面与图层扩展：屏幕遮罩淡入淡出（`HPR_OVERLAY_FADE`）、分组图层 2D 变换（位移/震动/透明度/翻转/层级，`HPR_LAYER_*`）、与 SkSL 后处理着色器联动；
  - 音频扩展：通道状态查询、平滑淡入淡出、内存解码音频流直接送播（`HPR_AUDIO_*`，原生适配 TTS 语音片段）。

---

### Phase E (`v6.1`) — 原生插件平台（双层扩展 + 打包与覆盖机制）

让社区创作者无需学习 C#、无需重新编译引擎，仅使用 ERB + `HPR_*` 标准库 + 声明式 `plugin.json` 即可构建全平台（含桌面、WASM/PWA、移动与 RetroArch）通用的 Mod 与扩展：

#### 1. 统一插件包与声明式配置
- 标准化插件包格式（目录或 `.hpx` 归档），包含 `plugin.json` Manifest：
  - 标识与版本、作用域（全局引擎插件 / 针对特定游戏指纹的 Mod）、依赖与加载优先级；
  - Capability 权限声明；
  - **自定义 Config Schema**：字段键名、类型（`int` / `bool` / `string` / `color` / `enum` / `secret`）、默认值、范围与多语言说明。编译期自动识别游戏配置中的自定义键；所有宿主 UI 根据 Schema 自动渲染配置面板；`secret` 类型（如 API Key）隔离存储，绝不写入普通日志或随存档泄露。

#### 2. 运行期函数 Hook 机制（Monkey Patch / Advice Chain）
- 在装载/链接期通过 Overlay 字节码模块重写函数分发表，支持对目标函数 `@TARGET` 注册 `before` / `after` / `around` / `override` 钩子。
- 支持多插件按优先级嵌套串联，在钩子函数内通过 `HPR_CALL_BASE(...)` / `HPR_CALLF_BASE(...)` 链式调用上一层插件或原始实现（完整支持普通指令函数、`#FUNCTION`/`#FUNCTIONS` 与 `#DIM REF` 参数透传）。
- 明确语义边界：函数级入口与回调完整可 Hook，函数体内部局部 `IF`/循环控制流不提供指令级插桩（保持字节码校验安全性与高性能）。
- Release 兼容保证：面向外部可见函数的签名元数据保留与适配桥，确保 Release 档位编译的 `.hep` 同样可稳定加载运行期 Mod。

#### 3. 编译期声明式新指令与打包/覆盖策略（已冻结）
- **编译期文法扩展**：插件可声明新的语句指令名、表达式函数名、扩展 HTML 属性映射及自定义 Config 键，编译器在前端解析与绑定阶段校验参数并保留扩展调用引用。
- **`.hep` 打包内嵌 + 运行期同名覆盖（已冻结）**：
  - 使用 Packager / CLI 编译打包依赖编译期扩展的项目时，字节码中**保留扩展引用**，同时将参与编译的初版扩展自动打包进 `.hep` 内部的 `plugins/` 目录，实现**单文件分发、零外部依赖、开箱即用**；
  - 运行期支持在外部 `plugins/` 目录（用户存档目录、OPFS 插件目录或引擎覆盖目录）放置**同名插件走覆盖机制（Override）**，优先级高于 `.hep` 内嵌版本，方便玩家与开发者随时热升级兼容插件实现、修复缺陷或替换扩展行为，而无需重新打包主游戏 `.hep`。

---

### Phase F (`v6.2+`) — 示范插件与生态验真

用最复杂的真实需求验证整套标准库、WASM 运行时与插件平台是否真正闭环：

1. **第三方社区分支兼容插件包**：以 100% 纯原生插件形式实现典型社区扩展指令集（如屏幕淡入淡出、字体描边、图层分组震动与扩展图像属性、音频状态控制等），验证零内核污染接入历史生态。
2. **AI / LLM 扩展示范插件**：基于运行期文本输出 Hook + `HPR_HTTP_*` SSE 流式 + `HPR_JSON_*` + `secret` Config，演示动态文本润色、实时翻译或口上辅助生成。
3. **实时 TTS 语音示范插件**：基于 `HPR_TASK_*` 非阻塞并发 + `HPR_AUDIO_*` 内存音频流，在不阻塞文本阅读的前提下实现逐句语音朗读。
4. **联机 / 观战原型插件**：基于 `HPR_WS_*` 与 Replay 事件流，验证轻量化联机同步与观战能力。

---

## 4. 配套文档

- 引擎内部架构、二进制格式（`.heb` / `.hep` / `.hss` / `.hime` / `.hrp`）与渲染管线：[`docs/architecture.md`](architecture.md)
- 官方 Emuera 配置项对齐收口清单：[`docs/config-loader-todo.md`](config-loader-todo.md)
- 上游指令与特性覆盖目录：[`docs/upstream-catalog.md`](upstream-catalog.md)
