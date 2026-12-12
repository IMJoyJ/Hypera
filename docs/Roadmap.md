# Hypera 演进路线图（Roadmap）

> 本文档记录 Hypera 自 `v4.0` 稳定基线之后的演进规划、关键架构冻结条款与远期愿景。
> Hypera 保持中立引擎定位：核心代码与官方发布包不包含任何第三方游戏脚本或资产；官方 Emuera / EM+EE 语义由内核原生提供超集支持，第三方社区扩展指令与现代扩展能力则通过标准库原语与原生插件体系承载。

---

## 1. 远期愿景（Long-Term Vision）

Hypera 的目标不仅是“更快的 Emuera 兼容实现”，而是面向文字冒险与 ERA 生态的**现代跨平台虚拟运行时与无侵入 Mod 平台（The Modern ERA Runtime & Modding Platform）**：

1. **无损历史容器**：作为官方 Emuera / EM+EE 的原生超集，配合 `.hep` 单文件资源包、`.hss` 跨端即时存档与确定性 Replay，让经典脚本作品跨 Windows / Linux / macOS / Android / Web / RetroArch 长期可归档、可复现、可游玩。
2. **全端一致的热插拔 Mod 与插件生态**：终结“打 Mod 必须手改源码、换功能必须换定制可执行文件、C# DLL 插件无法在 Android / Web / NativeAOT 安全运行”的历史困境。主游戏 `.hep` 保持只读干净，汉化、平衡调整、口上扩展、第三方兼容层与现代扩展均以声明式原生插件叠加上去，一次编写全端运行。
3. **AI-Native 与现代交互载体**：依托无栈异步 VM、`Hypera.Mcp`、流式 HTTP/SSE、WebSocket、JSON、音频流原语与确定性重演，天然支持 LLM 动态润色/口上、实时 TTS 语音演绎、联机观战/同步以及自动化 QA 代理。
4. **现代创作者工程闭环**：从 Packager 静态诊断到 Live Inspector 实时变量检视、Side Console 多行代码块即时实验、再到 Replay 最小崩溃复现包，把 ERA 开发与调试拉入现代工程体验。

---

## 2. 分阶段迭代总览

```mermaid
flowchart LR
    A["Phase A (v4.1)<br/>修改器 / Side Console / SkSL 滤镜"] --> B["Phase B (v4.2)<br/>非确定性边界 / Replay 事件流"]
    B --> C["Phase C (v5.0)<br/>VM 异步 / Capability 沙盒 / HPR_* 标准库"]
    C --> D["Phase D (v5.1)<br/>原生插件平台 (Hook + 语法扩展 + Config)"]
    D --> E["Phase E (v5.2+)<br/>兼容插件与 LLM / TTS / 联机示范生态"]
```

> **ABI 节奏原则**：Phase A 与 Phase B 完全兼容 `.heb` v4 字节码格式，在 `v4.x` 快速交付玩家高频需求并先行沉淀插件调试与确定性底座；破坏性 VM 状态与字节码演进集中收束到 `v5.0`，避免连续多个大版本碎片化。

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
  - 为 Phase D 的插件 Overlay 字节码链接机制提前验证底层执行模型。
- **SkSL 画面滤镜与后处理管线（Post-Processing Shaders）**
  - 在 `SkiaFrameCompositor` 尾部引入可插拔 `SKRuntimeEffect`（SkSL）后处理管线：关闭时走零拷贝直通路径；开启时复用离屏 `SKSurface` 合成回逻辑视口区域，且不引入破坏按钮点击命中的几何畸变，输入/OSK 叠加层绘制在滤镜之后保证清晰可读。
  - 内置经典预设：**无**、**大颗粒 LCD 点阵**、**CRT 扫描线**、**护眼暖纸**、**复古绿屏**、**复古琥珀**，并支持桌面端加载自定义 `.sksl` 文件（暴露统一 Uniform：`iImage`、`iResolution`、`iLogicalSize`、`iTime`、`iIntensity`、`iPixelScale`），语法错误安全降级并反馈诊断。
  - 跨宿主同步：WinForms / WPF / Standalone 支持完整 SkSL 与 `config.json` 持久化；`Hypera.Web.UI`（Server / MAUI）在 DOM 舞台提供视觉对齐的等效滤镜预设与本地持久化。

---

### Phase B (`v4.2` — 已交付) — 非确定性边界抽象与确定性 Replay 系统

在引入网络与外部 IO 之前，先确立“所有非确定性外部输入必须经由统一接口进入引擎”的架构纪律：

- **非确定性边界抽象**：已落地 `ITimeProvider`（含 `SystemTimeProvider` / `FixedTimeProvider`）与 `INondeterministicBoundary`，统一收口 `GETTIME`、`GETTIMES`、`GETMILLISECOND`、`GETSECOND`、`OUTPUTLOG`、`DataTable` `DT_ROW_ADD` 行 ID、初始与无参 `RANDOMIZE` 种子以及 `MOUSESKIP`/`MESSKIP`/`skipWithDefault`/`GETKEY*`/`MOUSEX`/`MOUSEY`/`ISACTIVE`/`GETMEMORYUSAGE`/`SPRITEGETCOLOR` 等全部脚本可见外部读取。
- **确定性事件流（`.hrep` Deterministic Tape）**：
  - `ReplayCodec`（NativeAOT STJ 源生成 + Zstd + CRC-32 + 解压炸弹防护）记录模块/包指纹、编译参数、引擎协议版本、初始随机种子、状态摘要与顺序事件流（预留 Phase C 异步/网络 `0x80..0x82` 事件桩）。
  - **RNG 确定性支持**：默认 `SFMT-19937`（`UseNewRandom = false`）零逐次开销且天然支持任意 Keyframe Seek；`UseNewRandom = true`（`System.Random`）默认自动捕获采样值以同时保证跨运行时与 Keyframe Seek 确定性（亦可显式关闭仅靠种子从头重演）。
- **关键帧 Seek、实时接管与最小复现包**：
  - 周期性内嵌轻量 `.hss` 关键帧，支持前进/后退时间线拖动（`SeekToInputIndex`）与随时中断接管继续游玩（`DetachAndResumeLive`）。
  - `MinimalReproExporter` 支持从录制中或崩溃自动回退点一键导出脱敏最小复现 `.hrep` 包，已接入 CLI（`hypera run --record-replay` / `hypera replay info|verify|play|trim`）、Standalone（录制/回放自适应控制条与崩溃弹窗一键导出）与 Web Server / MAUI（`ReplayDrawer`、故障告警一键导出与多租户隔离）。

---

### Phase C (`v5.0`) — VM 异步原语、Capability 安全沙盒与 `HPR_*` 标准库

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
- 新增 `EngineStepStatus.WaitingAsync`，挂起时释放宿主机线程，绝不阻塞 UI 线程或服务端线程池。
- 双层原语：协作式协程 `AWAIT`（插件脚本保持直观顺序写法）+ 非阻塞整数句柄 `HPR_TASK_*`（支持并发拉取音频/网络与流式分块读取）。
- 明确定义异步挂起期间及存在外部句柄时的 SaveState / Undo 契约。

#### 3. Capability 权限沙盒与多租户安全边界
- `Hypera.Core` 保持**零直接网络/零直接磁盘访问**，全部经由宿主注入的能力接口（`IHyperaNetworkCapability`、`IHyperaStorageCapability`、`IHyperaPluginConfigStore`）执行。
- **桌面端 / 本地单人端**：插件在 Manifest 中声明所需权限（域名模式、私有存储空间、配置访问），首次加载时由用户确认授权并按包记忆。
- **`Hypera.Server` 多租户 Web 端安全模型（已冻结）**：
  - **默认禁止服务端任意出网**，防止 SSRF 与代理滥用；
  - 对于 LLM / TTS 等由玩家自备 API Key 的扩展场景，优先通过**浏览器侧代理转发（Client-Side Fetch Relay）**由当前玩家浏览器直接发起请求（零服务端出口流量、零服务端内网 SSRF 风险、密钥无需托管在服务器）；
  - 对于联机等确需服务端出网的场景，仅开放管理员显式配置的域名白名单，并在 DNS 解析后对目标 IP 执行严格 SSRF 校验（硬拒绝回环、私网、Link-Local、云元数据地址、重定向二次校验及速率/字节数上限）。

#### 4. 正交渲染与音频原语（打通脚本插件与屏幕/音频的最后一公里）
- 不将特定第三方社区分支的私有指令硬编码进核心，而是提炼极简正交原语：
  - 文本扩展：字体描边（`HPR_TEXT_OUTLINE`）、文字背景色（`HPR_TEXT_BGCOLOR`）；
  - 画面与图层扩展：屏幕遮罩淡入淡出（`HPR_OVERLAY_FADE`）、分组图层 2D 变换（位移/震动/透明度/翻转/层级，`HPR_LAYER_*`）、与 SkSL 后处理着色器联动；
  - 音频扩展：通道状态查询、平滑淡入淡出、内存解码音频流直接送播（`HPR_AUDIO_*`，原生适配 TTS 语音片段）。

---

### Phase D (`v5.1`) — 原生插件平台（双层扩展 + 打包与覆盖机制）

让社区创作者无需学习 C#、无需重新编译引擎，仅使用 ERB + `HPR_*` 标准库 + 声明式 `plugin.json` 即可构建全平台通用的 Mod 与扩展：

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
  - 运行期支持在外部 `plugins/` 目录（用户存档目录或引擎覆盖目录）放置**同名插件走覆盖机制（Override）**，优先级高于 `.hep` 内嵌版本，方便玩家与开发者随时热升级兼容插件实现、修复缺陷或替换扩展行为，而无需重新打包主游戏 `.hep`。

---

### Phase E (`v5.2+`) — 示范插件与生态验真

用最复杂的真实需求验证整套标准库与插件平台是否真正闭环：

1. **第三方社区分支兼容插件包**：以 100% 纯原生插件形式实现典型社区扩展指令集（如屏幕淡入淡出、字体描边、图层分组震动与扩展图像属性、音频状态控制等），验证零内核污染接入历史生态。
2. **AI / LLM 扩展示范插件**：基于运行期文本输出 Hook + `HPR_HTTP_*` SSE 流式 + `HPR_JSON_*` + `secret` Config，演示动态文本润色、实时翻译或口上辅助生成。
3. **实时 TTS 语音示范插件**：基于 `HPR_TASK_*` 非阻塞并发 + `HPR_AUDIO_*` 内存音频流，在不阻塞文本阅读的前提下实现逐句语音朗读。
4. **联机 / 观战原型插件**：基于 `HPR_WS_*` 与 Replay 事件流，验证轻量化联机同步与观战能力。

---

## 4. 配套文档

- 引擎内部架构、二进制格式（`.heb` / `.hep` / `.hss`）与渲染管线：[`docs/architecture.md`](architecture.md)
- 官方 Emuera 配置项对齐跟踪清单：[`docs/config-loader-todo.md`](config-loader-todo.md)
- 上游指令与特性覆盖目录：[`docs/upstream-catalog.md`](upstream-catalog.md)
