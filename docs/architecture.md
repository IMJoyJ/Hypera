# Hypera 引擎架构指南

`Hypera` 是面向 `.NET 10` 从零构建的现代化、跨平台、100% 实例隔离的 Emuera（eramaker 派生脚本）编译与运行时引擎。它既可作为桌面端（`Hypera.Standalone` / WinForms / WPF / MAUI）、RetroArch 核心（`Hypera.Libretro` NativeAOT）与命令行（`hypera` CLI）的独立执行内核，也可作为高并发多租户 Web 宿主（`Hypera.Server` / CloudEmuera）及自动化 QA MCP 服务（`Hypera.Mcp`）的嵌入式无阻塞虚拟机。

---

## 1. 核心架构原则与模块边界

### 1.1 设计铁律
1. **零全局可变状态（Zero `GlobalStatic`）**：严禁使用任何 `static` 可变字段保存配置、变量表、角色列表、控制台缓冲、随机数状态或图像/音频句柄。所有运行期状态100%隶属于具体的 `EmueraEngine` 实例；编译产物 `BytecodeModule` 完全不可变，可在成百上千个并发 `EmueraEngine` 实例间零拷贝共享。
2. **严格编译期校验（Strict AOT/JIT-Ready Compilation）**：所有词法、语法、符号解析与静态类型错误必须在编译阶段通过 `DiagnosticBag` 收集并抛出 `EmueraCompileException`，绝不允许像传统解释器那样把损坏的语句推迟到玩家运行对应分支时才崩溃。仅 `PRINTFORMS`、`STRFORM`、`RETURNFORM`、`GETVAR`/`SETVAR` 等显式动态语义走受控的 `DynamicEval*` 操作码。
3. **无栈协程挂起（Stackless VM Suspension）**：遇到 `INPUT`、`ONEINPUT`、`WAIT`、`TINPUT`、`AWAIT` 等指令时，虚拟机**绝不阻塞操作系统线程**，而是将当前程序计数器（PC）与寄存器现场保留在显式堆分配的 `CallFrame` 栈中，立即向宿主返回 `EngineStepStatus.WaitingInput` 或 `Yielded`。
4. **权威逻辑视口（Authoritative Logical Viewport）**：脚本排版、精灵绘制与鼠标点击命中测试全部在游戏配置定义的逻辑像素坐标系（`WindowX × WindowY`）内完成，与宿主显示器物理分辨率及系统 DPI 缩放完全解耦。

### 1.2 解决方案拓扑（`Hypera.slnx`）

```mermaid
flowchart TD
    Server["Hypera.Server (ASP.NET Core, 0.0.0.0:5080)"] --> WebUI["Hypera.Web.UI (MudBlazor RCL)"]
    Server --> Platform["Hypera.Platform (EF Core SQLite)"]
    Maui["Hypera.Maui (Windows / Android Blazor Hybrid)"] --> WebUI
    Maui --> Platform
    WebUI --> Platform
    WebUI --> Input["Hypera.Input (net10.0, IsAotCompatible, Zstd .hime OSK)"]
    Platform --> Core["Hypera.Core (Submodule, RootNamespace: Hypera, net10.0)"]
    Platform --> DbSqlite["Hypera.Database.Sqlite (Submodule, net10.0)"]
    Platform --> Shim["Hypera.LegacyPluginShim (Submodule, Emuera.dll)"]
    Platform --> Input
    CLI["Hypera.Cli (hypera, net10.0)"] --> Core
    CLI --> Shim
    CLI --> Input
    Packager["Hypera.Packager (WPF + --cli-pack)"] --> Core
    Mcp["Hypera.Mcp (hypera-mcp, stdio MCP)"] --> Core
    Mcp --> DbSqlite
    Libretro["Hypera.Libretro (hypera_libretro, NativeAOT)"] --> Core
    Libretro --> Audio["Hypera.Audio (Submodule, net10.0)"]
    Libretro --> DbSqlite
    Libretro --> Input
    Standalone["Hypera.Standalone (WinForms Desktop Runner)"] --> Core
    Standalone --> Audio
    Standalone --> Shim
    Standalone --> WinForms["Hypera.Views.WinForms"]
    Standalone --> Input
    Input --> Core
    Audio --> Core
    DbSqlite --> Core
    Shim --> Core
    WinForms --> Core
    WinForms --> Input
    Wpf["Hypera.Views.Wpf"] --> Core
    Wpf --> Input
    InputTests["Hypera.Input.Tests (xUnit)"] --> Input
    Tests["Hypera.Tests (xUnit)"] --> Core
    PlatformTests["Hypera.Platform.Tests (xUnit)"] --> Server
    PackagerTests["Hypera.Packager.Tests (xUnit)"] --> Packager
    McpTests["Hypera.Mcp.Tests (xUnit)"] --> Mcp
    LibretroTests["Hypera.Libretro.Tests (xUnit)"] --> Libretro
```

| 项目路径 | 目标框架 / 程序集名 | 职责边界 |
| --- | --- | --- |
| `extern/Hypera.Core/src/Hypera.Core` | `net10.0` (`Hypera.Core.dll`) | 独立 Git Submodule（`IMJoyJ/Hypera.Core`）：编译器、多语言诊断、16B 寄存器 VM（含 `InputRequest.IsButtonOnly`）、`.hss` 即时存档编解码与 CoW Undo、STJ 源生成、`.heb`/`.hep` v1-v2 VFS、`IDatabaseBackend`、Skia 渲染与 `ConsoleButtonNavigator` |
| `extern/Hypera.Core/src/Hypera.Database.Sqlite` | `net10.0` (`Hypera.Database.Sqlite.dll`) | 安全加固的实例隔离 SQLite 后端（为 EE `SQL_*` 提供 `SqliteDatabaseBackendFactory`、PRAGMA 白名单与路径沙箱） |
| `extern/Hypera.Core/src/Hypera.Audio` | `net10.0` (`Hypera.Audio.dll`) | 跨平台 10 路音效（SE `0..9`）+ 1 路循环背景音乐（BGM）软件混音器 `CrossPlatformAudioMixer` |
| `extern/Hypera.Core/src/Hypera.LegacyPluginShim` | `net10.0` (**`Emuera.dll`**) | 兼容旧版 `CALLSHARP` 插件的 `MinorShift.Emuera.Runtime.Utils.PluginSystem` 二进制垫片，基于可回收 `AssemblyLoadContext` 与 `AsyncLocal` 引擎作用域绑定 |
| `src/Hypera.Input` | `net10.0` (`Hypera.Input.dll`, `IsAotCompatible`) | 跨宿主纯托管统一输入与三语软键盘库（STJ 源生成）：`Models/`、`State/`、`Osk/`、`Rendering/` 与内嵌 `Resources/ime/*.hime` Zstd 词库 |
| `src/Hypera.Views.WinForms` | `net10.0-windows10.0.19041.0` | `SKControl` 宿主控件 `HyperaSkiaControl`：转发逻辑视口鼠标/键盘（`WinFormsKeyMapper`）、`WM_IME_*` 组合守卫、Win32 XInput 轮询与 Skia 焦点/OSK 叠加渲染 |
| `src/Hypera.Views.Wpf` | `net10.0-windows10.0.19041.0` | `SKElement` 宿主控件 `HyperaSkiaElement`：DPI 换算、鼠标悬停命中与高亮、`WpfKeyMapper`、`TextCompositionManager` IME 守卫、Win32 XInput 轮询与 Skia 叠加渲染 |
| `src/Hypera.Cli` | `net10.0` (**`hypera`**) | 命令行入口，承载 `run`（含 `--input-mode <legacy|modern>` 轻量键盘导航与只读 `config.json` `"input"` 读取）、`compile`、`pack`、`bundle` 四大子命令 |
| `src/Hypera.Standalone` | `net10.0-windows10.0.19041.0` | Windows 独立桌面执行器，支持双击自动识别 `.hep`/`.heb`/目录、外部 Overlay 与 `ime/*.hime` 覆盖、10 槽位 `.hss` 即时存档（默认 `F2`/`F4`/`F6`/`F7`）、`Edit → Settings...`（`InputSettingsForm`）、`config.json`（`"window"`/`"undo"`/`"input"`）持久化与 F12 实时调试台 |
| `src/Hypera.Packager` | `net10.0-windows10.0.19041.0` (**`Hypera.Packager.exe`**) | Windows WPF 图形化 `.hep` 打包工具，支持拖拽 / `%1` 自动打包与无头 `--cli-pack` 模式 |
| `src/Hypera.Libretro` | `net10.0` (**`hypera_libretro`**, NativeAOT) | 实验性 `libretro` 共享库核心（25 个 C ABI 导出），基于共享 `Hypera.Input` 实现 RetroPad 空间焦点与虚拟鼠标、指针/触控、UTF-32 键盘、8 标签三语 Skia OSK、可选 Win32 IME 弹窗、`NLayer`/`NVorbis` 音频解码与 `.hss` 即时存档 |
| `src/Hypera.Mcp` | `net10.0` (**`hypera-mcp`**) | 面向无头交互游玩与自动化 QA 的 stdio MCP 服务器（14 个工具，支持 CoW/直写存储与 `.hss` 快照） |
| `src/Hypera.Platform` | `net10.0` (`Hypera.Platform.dll`) | 多租户/本地共用平台服务层：SQLite WAL 持久化（含 `AppUser.InputPreferencesJson`）、鉴权与首位自动管理员、并行 `.zip`→`.hep` 编译审核流水线、二进制 `(SHA-256, Size)` 信誉库、智能选版、沙箱存档、`.hss` 导入导出 API、懒加载 `IOskCandidateEngine` 单例、`IPlaySessionActiveTracker` 与共享字节码会话托管（含缓存 `FocusableTargetDto` 与 `SetSessionMessageSkipAsync`） |
| `src/Hypera.Web.UI` | `net10.0` (`Hypera.Web.UI.dll`) | 共享 MudBlazor RCL：Slate & Teal 主题、多语言即时切换、目录/详情/管理后台、存档管理、10 槽位即时存档栏、富媒体 `PlayStage`、`hyperaInput.js` 零空闲 `rAF` 统一输入、DOM `OskOverlay.razor` 与共享 `InputSettingsEditor.razor` / `InputSettingsDialog.razor` |
| `src/Hypera.Server` | `net10.0` (`Hypera.Server.dll`) | ASP.NET Core Blazor Interactive Server 宿主（默认 `http://0.0.0.0:5080`），承载 Cookie 认证、源码/存档流式端点、`.hss` 二进制端点与空闲会话回收 |
| `src/Hypera.Maui` | `net10.0-windows10.0.19041.0`; `net10.0-android` | `.NET MAUI Blazor Hybrid` 跨平台本地客户端，自动初始化本地 SQLite 与 `SingleUserLocalAdmin` 身份，零代码复用 `Hypera.Web.UI`（Android 端拦截游玩态 `Keycode.ButtonB` 与系统返回键） |
| `tests/Hypera.Input.Tests` | `net10.0` | `Hypera.Input` 键位解析/冲突校验、时间驱动重复器、径向死区、`SceneFocusState`、三语 `OskSession`、`.hime` 编解码与 C#/JS 焦点选择 golden 一致性测试 |
| `tests/Hypera.Tests` | `net10.0` | 核心编译器、多语言诊断、VM 运行时、Skia/WebP/瓦片字体渲染、VFS/存档、音频与插件并发隔离测试套件 |
| `tests/Hypera.Platform.Tests` | `net10.0` | 平台核心服务（含 `InputPreferencesJson` 自动迁移、`FocusableTargets` 含 CBG 5×5 探针、`SetSessionMessageSkipAsync`）与基于 `WebApplicationFactory<Program>` 的多用户 HTTP 全栈集成测试 |
| `tests/Hypera.Packager.Tests` | `net10.0-windows10.0.19041.0` | `Hypera.Packager` CLI 参数、编译覆盖选项、诊断本地化与 `--cli-pack` 回归测试 |
| `tests/Hypera.Mcp.Tests` | `net10.0` | `Hypera.Mcp` 会话生命周期、CoW 隔离存储、14 个工具与 `.hss` 快照测试 |
| `tests/Hypera.Libretro.Tests` | `net10.0` | `Hypera.Libretro` 渲染、手柄导航/虚拟鼠标、B 键跳过、三语 OSK/IME 弹窗、音频与 `.hss` 序列化回归测试 |

> 内核独立单元测试位于子模块 `extern/Hypera.Core/tests/`（`Hypera.Core.Tests` 与 `Hypera.Database.Sqlite.Tests`），通过 `dotnet test extern/Hypera.Core/Hypera.Core.slnx -c Release` 运行。

---

## 2. 二进制文件格式规范（`.heb`、`.hep`、`.hss`、`.hime` 与 `.hrep`）

所有多字节整数统一采用 **小端序（Little-Endian）** 编码，字符串统一采用 UTF-8（前缀 `uint32` 或变长字节长度）。

### 2.1 `.heb` v4 —— Hypera 可执行字节码（Hypera Executable Bytecode）
> **v4.0.0 破坏性升级**：`.heb` 字节码格式由 v3 升级至 **v4**；旧版 v3 `.heb` 文件及内含预编译 v3 `game.heb` 的 `.hep` 资源包在加载时会被友好拒绝并提示重新编译/打包（原始 `.erb`/`.csv` 与传统 `.sav` 存档保持兼容；`.hss` 即时存档的 SHA-256 模块指纹按格式版本与优化档位隔离）。

- **魔数（Magic）**：`"HEBC"`（ASCII `0x48 0x45 0x42 0x43`，小端 `uint32 = 0x43424548`）。
- **固定头部 `BytecodeModuleHeader`（28 字节）**：
  - `[0..3]` `uint32 Magic` (`0x43424548`)
  - `[4..5]` `uint16 Version` (`4`)
  - `[6..7]` `uint16 Flags`（`BytecodeModuleFlags`，已知掩码 `KnownMask = 0x00FF`；**保留位 `8..15` 在反序列化与验证期一律硬拒绝**）：
    - `bit 0` (`0x0001`) `IsReleaseBuild`：是否为 `Release` 档位产物
    - `bit 1` (`0x0002`) `HasLineSourceMap`：是否包含逐行 `SourceMap` 游程（`Release` 下为 `0`，仅保留函数头）
    - `bit 2` (`0x0004`) `CompactAosInstructions`：指令区是否采用 `AoS-Compact PC-rel` 变长编码（`0` 为平坦 `AoS16`）
    - `bit 3` (`0x0008`) `HasMergedFunctions`：是否启用 Strict ICF 相同函数体合并
    - `bit 4` (`0x0010`) `PrunedDefaultFunctionStatics`：是否裁剪未使用的默认函数静态槽
    - `bit 5` (`0x0020`) `DebugStatementsStripped`：是否剥离 `DEBUGPRINT*` 等调试语句
    - `bit 6` (`0x0040`) `HasJumpTablesSection`：是否附带独立 `JumpTables` 区段
    - `bit 7` (`0x0080`) `IsOptimized`：是否经过编译期优化管线
  - `[8..11]` `uint32 InstructionCount`
  - `[12..15]` `uint32 FunctionCount`
  - `[16..19]` `uint32 IntConstantCount`
  - `[20..23]` `uint32 StringConstantCount`
  - `[24..27]` `uint32 StaticVariableCount`
- **区段组成与线序（`BytecodeSerializer` / `BytecodeModule`）**：
  1. **`DefaultFunctionStaticSizes`**：`6 × ULEB128` 编码的默认函数静态数组维度基准。
  2. **编译配置快照**：`CompilerOptions`（支持零拷贝前缀 peek）与 `_Replace.csv`（`ReplaceConfiguration`）。
  3. **指令流（`ImmutableArray<Instruction>`）**：当 `bit 2 == 1` 时采用 **`AoS-Compact PC-rel`** 变长紧凑编码（按活跃字段位掩码与 PC 相对跳转偏移编码）；当 `bit 2 == 0` 时采用平坦 16 字节 **`AoS16`** 对齐流。
  4. **可选 `JumpTables` 区段（`bit 6 == 1`）**：位置无关的集中跳转表区段，全部目标偏移均为相对指令 PC 的有符号偏移，支持三类表：
     - `DenseIntJumpTable`（稠密连续整数 O(1) 索引）
     - `SparseIntJumpTable`（严格递增有序稀疏整数二分查找）
     - `StringJumpTable`（`StringComparison.Ordinal` 精确匹配；**哈希值永不序列化**以保证确定性 SHA-256 模块指纹，运行期首次查询时通过 `Volatile.Read` / `Interlocked.CompareExchange` 惰性构建并无锁共享开放寻址哈希表）
  5. **`IntConstants`**：批量小端序 8 字节 `long` 常量池。
  6. **`StringConstants`**：**保序（order-preserving）SoA UTF-8 Blob**（外层由 `sectionByteLength` 帧定界）。
  7. **`Metadata`（`MetaV4NoDup`）**：去重后的紧凑元数据区段（`sectionByteLength` 帧定界），包含 `FunctionDescriptor`（含 `HeaderFileId`/`HeaderLineNo` 函数头定位、Strict ICF 规范函数体引用、整数/字符串寄存器计数、形参 `ParamBindKind`/默认值/`REF` 与内联局部变量槽）、静态变量槽描述符、预排序 `EventFunctionGroup`（`#ONLY` → `#PRI` → 普通 → `#LATER` + `#SINGLE`）与 `DefinedMacros`。
  8. **`SourceMap`（SoA delta+ZigZag varint）**：外层由 `sectionByteLength` 帧定界，包含 `SourceFileEntry[]` 与按 `(StartPc, FileId, LineNo)` 差分 + ZigZag 变长编码的 SoA 游程数组（`bit 1 == 1` 时保留全量逐行映射；`Release` 下仅保留 `FunctionDescriptor` 函数头定位，静态 `__LINE__`/`__FILE__` 在编译期折叠，动态 `GETVAR("__LINE__")` 回退至函数头）。
- **三档编译优化（`BytecodeOptimizationProfile`）与显式高级开关**：
  - `DebugUnoptimized`（`O0`）：关闭全部优化、保留全量逐行 `SourceMap`、默认 `AoS16` 平坦编码（用于调试与差分对照）。
  - `DebugOptimized`（`O1`，**默认**）：保留全量逐行 `SourceMap`，启用全部无损优化（立即数融合、比较+跳转融合、带环路检测的跳转链压缩、跳转表降级、函数静态槽裁剪/懒初始化等）+ Tier 1 无异常 ADCE + `AoS-Compact PC-rel`。
  - `Release`：剥离逐行 `SourceMap` 仅留函数头 `(HeaderFileId, HeaderLineNo)`，启用 Strict ICF、Tier 2 保边界 ADCE（4-bit `validCharaMask` + 规范单指令守卫）及全程序动态反射门控的死内置形参裁剪（`ParamBindKind.Discard`；存在无约束反射或跨函数动态引用时保守跳过/固定并发出 `ERA1902` `Info` 诊断）。
  - 可选显式开关（`CompilerOptions`）：`StripDebugStatements`、`AdceElideBoundsChecks`（Tier 3 ADCE，发出 `ERA1901` `Info` 汇总诊断）、`ForceDiscardDeadArgParams`、`CompactInstructions`（`bool?`，`null` 按档位自动决定）。
- **顺序流式 I/O 与可选并行纯 CPU 解码/验证**：从 `.hep` 读取时底层解压 I/O 严格保持单线程顺序流式执行；各已定界区段的纯 CPU 解码与 `BytecodeVerifier` 静态校验可通过 `BytecodeReadOptions.MaxDecodeParallelism` 并行化（`0` = 自动受 CPU 核数限制，`1` = 严格单线程，推荐高并发多租户 Web 服务端与 WASM 使用）。
- **共享不可变模块与无锁缓存**：同一份 `BytecodeModule` 可跨并发 `EmueraEngine` 实例安全共享，其惰性派生缓存（内部 `SharedFunctionBindingPlan` 与公开 `StringJumpTable` 哈希表）均通过 `Volatile.Read` / `Interlocked.CompareExchange` 无锁发布，避免多会话重复构建与内存膨胀。

### 2.2 `.hep` —— Hypera 引擎资源包（Hypera Engine Package）
- **魔数（Magic）**：`"HEPK"`（ASCII `0x48 0x45 0x50 0x4B`，小端 `uint32 = 0x4B504548`）。
- **v2 固定头部 `HepHeaderV2`（默认写入格式，80 字节，8 字节对齐）**：
  - `[0..3]` `uint32 Magic` (`0x4B504548`)
  - `[4..5]` `uint16 Version` (`2`)
  - `[6..7]` `uint16 HeaderSize` (`80`)
  - `[8..11]` `HepV2Flags Flags`（`IncludesPrebuiltBytecode`、`CompiledOnly`、`HasZstdDictionary`、`HasManifest`、`IndexCompressed`、`HasPlugins`、`HasSignature`）
  - `[12..15]` `uint32 EntryCount`
  - `[16..23]` `uint64 DictOffset` / `[24..31]` `uint64 DictByteLength`（可选 Zstd 共享字典）
  - `[32..39]` `uint64 ManifestOffset` / `[40..47]` `uint64 ManifestByteLength`（UTF-8 Manifest JSON，STJ 源生成）
  - `[48..55]` `uint64 IndexOffset` / `[56..63]` `uint64 IndexByteLength`（条目索引表）
  - `[64..71]` `uint64 TotalUncompressedBytes`
  - `[72..79]` `uint64 TrailerOffset`（指向 `HepTrailerV2`）
  - **逐条目压缩编解码器（`HepCompressionMethod`）**：`Stored (0)`、`Zstd (2)`、`ZstdWithDict (3)`（`Deflate (1)` 仅保留用于 v1 只读兼容）。
  - **完整性与后量子签名尾块（`HepTrailerV2`）**：包含 CNSA 2.0 摘要（`Sha512` / `Sha384`）与可选数字签名（`MlDsa87` / `MlDsa65` / `SlhDsaSha2_256s`，优先使用 `.NET` 原生 `MLDsa` 并以 `BouncyCastle.Cryptography` 回退）。
- **v1 固定头部 `ArchivePackageHeader`（只读向后兼容，32 字节）**：
  - `[0..3]` `uint32 Magic` (`0x4B504548`)、`[4..5]` `uint16 Version` (`1`)、`[6..7]` `ArchivePackageFlags Flags`（`DeflateCompressed`、`IncludesPrebuiltBytecode`）、`[8..11]` `uint32 EntryCount`、`[12..15]` `uint32 Reserved` (`0`)、`[16..23]` `uint64 IndexOffset`、`[24..31]` `uint64 IndexByteLength`。
- **流式校验解压、原子写入与路径/存档边界**：
  - **流式解压（`BoundedCrcDecompressionStream`）**：`HepArchiveVfs.OpenRead` 返回只进、不可 `Seek` 的流式解压流（覆盖 `Stored` / `Deflate` / `Zstd` / `ZstdWithDict`），不物化完整 `byte[]`；单线程顺序读取期间精确强制声明的解压字节上限，对压缩编解码器在 EOF 后追加 `+1` 字节探测以阻断解压炸弹，并在返回 EOF 前完成增量 CRC-32 校验。
  - **原子临时文件打包**：`HepPackageWriter` 先写入临时文件并刷盘，成功后再原子替换目标 `.hep` 路径，防止中断或异常留下半成品损坏包体。
  - **严格路径安全**：所有条目路径均经 `VfsPathNormalizer` 归一化为不带前导 `/` 的正斜杠路径，并在严格校验模式下硬拒绝 C0/C1 控制字符（`U+0000..U+001F`、`U+007F`、`U+0080..U+009F`）且在报错中输出转义路径；挂载时建立大小写不敏感哈希索引。`.hep` 为纯只读虚拟文件系统（`IVirtualFileSystem`）；运行期存档（`.sav`、`dat/` 等可变用户数据）始终写入外部独立可写存储目录，永不原地修改 `.hep` 包体。
- **无头解耦的软/硬资源上限（`ResourceLimitPolicy`）**：
  - **硬上限（不可绕过）**：结构损坏、截断、整数溢出/回绕、CRC-32 不匹配与 CLR `Array.MaxLength`（~2 GiB `byte[]`）天花板由 `ResourceLimitPolicy` 强制执行，一律抛出 `InvalidDataException`，永不触发审批回调。
  - **软上限（策略可配）**：`HepReadOptions`（条目数、单条目/总解压字节等）与 `BytecodeReadOptions`（指令数、函数数、常量数、静态变量槽、跳转表数量/条目数、字符串长度等）在超限时调用无头 `SoftLimitApprovalCallback`（`Func<ResourceLimitPromptContext, bool>?`，默认 `null` 即 **fail-safe 拒绝**）。未获批准时抛出 `ResourceLimitExceededException : IOException`，携带不可变 `ResourceLimitPromptContext`（`Kind`、`PackagePath`、`EntryPath`、`PackageFingerprint`、`CompressedBytes`、`UncompressedBytes`、`CompressionRatio`、`LimitBytesOrCount`、`ActualBytesOrCount`、`UnitLabel`），供 CLI / Standalone / MAUI 展示交互式确认与按包指纹记忆阈值，或供服务端 / Libretro / MCP 非阻塞拒绝。

### 2.3 `.hss` —— Hypera 统一即时存档（Hypera Save State）
由 `SaveStateCodec` 与两级 `EngineSaveState`（轻量元数据 + 完整载荷）实现，在桌面、Web、MAUI、Libretro 与 MCP 间互通：
- **固定前缀（12 字节）**：
  - `[0..3]` ASCII 魔数 `"HSS1"`
  - `[4..5]` `uint16 FormatVersion`
  - `[6..7]` `uint16 Flags`（`FlagZstdCompressed = 1 << 0`）
  - `[8..11]` `int32 MetadataJsonLength`
- **未压缩元数据区**：`MetadataJsonLength` 字节 UTF-8 JSON（`SaveStateMetadata`），支持 `PeekMetadata()` 在微秒级读取槽位标题、时间戳、模块指纹与未压缩字节数，无需解压正文。
- **载荷信封（20 字节）**：`int64 UncompressedPayloadBytes` + `uint32 Crc32` + `int64 CompressedPayloadBytes`。
- **Zstd 压缩二进制区段流（`ZstdSharp.Port`，等级 `1..22`，默认 `3`）**：依次包含 8 个区段 —— `Variables`、`Characters`、`CallStack`/`EventStack`、`SystemFlow`、`Console`、`Graphics`、`Sprites`、`EngineRuntime`。外部 EE `SQL_*` SQLite 数据库文件不内嵌在 `.hss` 快照中。

### 2.4 `.hime` —— 软键盘只读词库（Hypera IME Dictionary）
由 `Hypera.Input.Osk.HimeDictionaryCodec` 与 `EmbeddedOskCandidateEngine` 实现，用于驱动内嵌三语软键盘（中文拼音与日文假名/罗马音→汉字转换）：
- **固定头部（16 字节，小端序）**：
  - `[0..3]` ASCII 魔数 `"HIME"`
  - `[4..5]` `uint16 Version`（`1`）
  - `[6..7]` `uint16 LanguageId`（`OskLanguage`：`1 = ChinesePinyin`，`2 = JapaneseKana`）
  - `[8..11]` `uint32 EntryCount`（上限 `2,000,000`）
  - `[12..15]` `uint32 UncompressedBytes`（上限 `64 MiB`，有界解压防炸弹）
- **Zstd 压缩载荷（`ZstdSharp.Port`）**：解压后为按**无符号 UTF-8 字节序严格递增**排列的记录流，加载时校验 UTF-8 合法性、去重与排序性：
  - `uint16 keyLen` + `keyUtf8`（小写无声调拼音或 NFC 平假名）
  - `uint16 candCount`（`1..255`，离线构建产物每键上限 24 条）
  - 重复 `candCount` 次：`uint16 textLen` + `textUtf8`（按词频/成本预排序）
- **零逐条分配内存布局与惰性加载**：`HimeDictionary` 仅保留单个连续 `byte[]` 载荷与平行偏移数组（`_keyOffsets`、`_keyLengths`、`_candOffsets`），支持亚微秒级精确二分查找与连续前缀扫描。`EmbeddedOskCandidateEngine` 通过 `Lazy<HimeDictionary?>`（`ExecutionAndPublication`）在**首次查询时**才解压，平时零词库内存占用；叠加内存 MRU 置顶表（默认容量 `256` 个读音、每读音最多 `12` 个候选）。
- **内嵌资源与外部覆盖**：由 [`tools/build-ime-dicts.py`](../tools/build-ime-dicts.py) 离线生成并作为 `EmbeddedResource` 嵌入 `Hypera.Input.dll`：`zh_pinyin.hime`（~337 KiB，AOSP `PinyinIME` Apache-2.0）与 `ja_kana.hime`（~1.36 MiB，`SudachiDict` `small_lex.csv` Apache-2.0 [含 BSD-3-Clause UniDic 部分] + `Mozc` `single_kanji.tsv` BSD-3-Clause），归属声明见 [`THIRD-PARTY-NOTICES.txt`](../THIRD-PARTY-NOTICES.txt)。加载时优先检查宿主外部覆盖目录（Libretro `<system_dir>/hypera/ime/`、Standalone `<saveDir>/ime/` → `<appBaseDir>/ime/`、Server/MAUI `<dataRoot>/ime/`），缺失或损坏时安全回退。

### 2.5 `.hrep` —— 确定性录制与回放事件流（Hypera Replay Tape）与非确定性边界
由 `Hypera.Runtime.Determinism`（`ITimeProvider` / `INondeterministicBoundary`）、`Hypera.Persistence.Replay.ReplayCodec` 与 `Hypera.Runtime.Replay`（`ReplayRecorder` / `ReplayPlayer` / `MinimalReproExporter`）实现，在 CLI、Standalone、Web Server 与 MAUI 间 100% 互通：
- **非确定性边界收口（`INondeterministicBoundary`）**：
  - 将全部脚本可见的外部非确定性输入统一收口为可插拔实例边界：本地与 UTC 时间（`GETTIME`、`GETTIMES`、`GETMILLISECOND`、`GETSECOND`、`OUTPUTLOG`）、`DataTable` 唯一行 ID（`DT_ROW_ADD`）、初始与无参 `RANDOMIZE` 种子、宿主状态查询（`MOUSESKIP`、`MESSKIP`、`skipWithDefault`、`GETKEY`、`GETKEYTRIGGERED`、`MOUSEX`/`MOUSEY`、`ISACTIVE`、`GETMEMORYUSAGE`、`SPRITEGETCOLOR` 动画时间戳），以及 `UseNewRandom = true`（`System.Random`）下的按需采样拦截（默认 `SFMT-19937` 与未录制模式零分配直通）。
  - 内部调试日志时间戳与 `.hss` 元数据时间戳不经过边界，避免污染确定性事件流。
- **固定前缀（12 字节，小端序）**：
  - `[0..3]` ASCII 魔数 `"HREP"`
  - `[4..5]` `uint16 FormatVersion`（`1`）
  - `[6..7]` `uint16 Flags`（`ReplayFormatFlags`：`ZstdCompressedEvents`、`HasKeyframes`、`HasInitialSnapshot`、`IsMinimalRepro`、`IncludesNewRandomDraws`；未知保留位硬拒绝）
  - `[8..11]` `int32 HeaderJsonLength`
- **未压缩元数据头（`ReplayHeader`，STJ 源生成零反射）**：支持 `ReplayCodec.PeekHeader()` 微秒级读取包/模块 SHA-256 指纹、初始随机种子、`UseNewRandom` 开关、语义编译参数快照、起止摘要哈希与可选脱敏崩溃诊断（`ReplayFaultSummary`，不含任何本机绝对路径）。
- **事件流载荷（20 字节信封 + Zstd 压缩流）**：依次包含 `UncompressedEventsBytes`、`Crc32`、`CompressedEventsBytes` 与有界解压的顺序事件流（`InputResponse`、12 类边界读取事件、`StateCheckpointDigest` 逐回合状态探针，以及为 Phase C 预留的 `0x80..0x82` 异步/网络回放桩）。
- **内嵌快照区（免二次压缩、逐块 CRC-32 校验）**：包含可选初始 `.hss`（支持中途开始录制与最小复现包裁切）及周期性嵌入的 `(InputIndex, EventCursor, InputGeneration, StateDigest, HssBytes)` 关键帧表，支持进度条毫秒级前进/后退 Seek、分歧精确定位与随时停止接管游玩（`DetachAndResumeLive`）。

---

## 3. 寄存器虚拟机（Register VM）调用与挂起约定

### 3.1 平坦 16 字节指令布局（`Instruction`）
每条指令严格占 **16 字节**（`[StructLayout(LayoutKind.Sequential, Pack = 2, Size = 16)]`），兼具高缓存局部性与零装箱开销：

| 字节偏移 | 字段 | 类型 | 用途说明 |
| --- | --- | --- | --- |
| `0..1` | `Op` | `OpCode` (`ushort`) | 操作码（当前共 **177** 个活跃操作码：v4 新增 18 个、回收 7 个死操作码；涵盖算术/位运算、立即数与比较+跳转融合、字符串构建、变量槽读写、循环超指令、Dense/Sparse/Ordinal 跳转表、控制流、输入挂起、渲染/图形/容器操作） |
| `2..3` | `Aux` | `ushort` | 辅助修饰位（如 `InputRequestKind`、打印标志位、内置函数子操作码） |
| `4..5` | `A` | `ushort` | 目标寄存器或主操作数寄存器索引 |
| `6..7` | `B` | `ushort` | 第一源寄存器索引 |
| `8..9` | `C` | `ushort` | 第二源寄存器索引（或 64 位宽立即数低 16 位 `[15:0]`） |
| `10..11` | `D` | `ushort` | 第三源寄存器 / 参数个数（或 64 位宽立即数中 16 位 `[31:16]`） |
| `12..15` | `Immediate` | `int` | 32 位有符号立即数 / 跳转目标 PC / 常量池下标 / 变量槽 ID（或 64 位宽立即数高 32 位 `[63:32]`） |

> **64 位内联立即数**：通过 `Instruction.FromWideImmediate(OpCode.LoadIntImm, regA, value)` 与 `insn.WideImmediate`，任意 64 位 `long` 常量可直接编码在单条 16 字节指令的 `(Immediate, D, C)` 槽位中，无需额外查表。

### 3.2 调用栈帧（`CallFrame`）与挂起恢复协议
- **双类型寄存器组**：每个 `CallFrame` 持有独立的 `long[] IntRegisters` 与 `string[] StrRegisters`，彻底消除 `object` 装箱及运行期类型判断。
- **调用与返回**：
  - `Call` / `CallDynamic` / `TryCall` 压入被调函数的 `CallFrame`，并在新帧中记录 `CallerReturnRegister` 与 `ExpectsStringReturn`。
  - `ReturnInt` / `ReturnStr` 将结果写入调用方指定寄存器（同时按 Emuera 规范同步更新内置 `RESULT` / `RESULTS` 槽位），弹出栈帧后继续执行调用方下一条指令。
  - `JumpFunc`（对应 ERB `JUMP` 指令）复用或替换栈帧，支持 `CATCH` / `ENDCATCH`（由 `CallFrame.ActiveCatchTargetPc` 追踪）。
- **无栈挂起与代数校验（Generation-Guarded Input）**：
  1. 执行到 `OpCode.WaitInput` 时，引擎自增 `_inputGeneration`，构造携带活动按钮列表 `ActiveButtons` 与 `IsButtonOnly`（`BINPUT` / `BINPUTS` / `ONEBINPUT` / `ONEBINPUTS` 等仅按钮请求为 `true`，默认 `false`）的 `InputRequest` 并置状态为 `EngineStepStatus.WaitingInput`，随后立即从 `Step()` 返回；所有宿主直接读取 `InputRequest.IsButtonOnly` 禁用 `InputBox` 与软键盘，零反射依赖。
  2. 宿主在收到玩家键盘/鼠标/超时事件后构造 `InputResponse(generationId, ...)` 调用 `SubmitInput()`；若 `GenerationId` 不匹配（例如网络延迟导致的过期点击），引擎自动静默丢弃。
  3. 鼠标点击命中 `CBG` 按钮映射图或 HTML `<img srcm='...'>` 拾色层时，宿主或命中器通过 `InputHitTestSlots` 回填拾取颜色值，由 VM 写入 `RESULT:3`、`RESULT:4`、`RESULT:6`。

---

## 4. 权威逻辑视口与 Skia 渲染模型

1. **坐标变换（`ViewportTransform`）**：
   - 给定逻辑尺寸 `(LogicalWidth, LogicalHeight)` 与宿主画布物理像素 `(ScreenWidth, ScreenHeight)`，`ComputeLetterbox` 计算保持宽高比的最大统一缩放因子 `Scale = min(ScreenWidth / LogicalWidth, ScreenHeight / LogicalHeight)` 及居中黑边偏移 `(OffsetX, OffsetY)`。
   - 桌面控件（`HyperaSkiaControl` / `HyperaSkiaElement`）与 Web 前端统一调用 `ScreenToLogical(screenX, screenY, out bool isInsideViewport)` 将物理鼠标位置映射回逻辑坐标，黑边区域点击自动标记 `isInsideViewport = false`。
2. **双采样字体与图像合成（`SkiaFrameCompositor`）**：
   - **像素网格锐利模式（`PixelSamplingMode.CrispNearestNeighbor`）**：针对游戏 `font/*.ttf` 目录下的 FC/NES 瓦片像素字体及像素立绘，启用 `SKFontEdging.Alias`、`Subpixel = false`、整数坐标取整以及 `SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)`，杜绝模糊羽化。
   - **平滑矢量抗锯齿模式（`PixelSamplingMode.SmoothAntialiased`）**：针对常规中日韩矢量字体启用 `SKFontEdging.SubpixelAntialias` 与线性多级纹理采样（HarfBuzz 复杂字形塑形就绪）。
   - **静态与动态图像解码**：统一经由 `SKCodec` 解码 PNG、BMP、GIF 及静态/多帧动画 **WebP**（保留每帧毫秒时长 `DurationMs`）。
3. **HTML `<div>` 边框与裁剪一致性**：
   - `SkiaFrameCompositor`（及 Web 端 `PlayStage`）完整支持圆角/斜接边框、默认边框色回退、`<div depth>` 排序与 `HTML_PRINT_ISLAND` 覆盖层，并在 `SkiaSharp` 4.x 下通过 `ClipRoundRect(..., Difference)` 与 `SKPathBuilder` 保持零过时 API 警告。
4. **无状态空间焦点导航（`ConsoleButtonNavigator`）**：
   - 位于 `Hypera.Rendering`，直接基于不可变 `ConsoleScene` 提取 `HTML_PRINT_ISLAND`、流式行按钮（保留 `HtmlButtonContext` 引用相等性）、递归嵌套 `Div` 裁剪区域以及 `CbgLayer.IsButton` + 5×5 `CBGSETBMAPG` 探测点，执行遮挡过滤、同行水平回绕与 45° 锥角方向选择，供 `Hypera.Libretro`、WinForms / WPF / Standalone、CLI 以及 `Hypera.Platform`（`FocusableTargetDto`）全端复用。
5. **结构化显示快照（`DisplaySnapshot` & `IDisplaySnapshotSink`）**：
   - 引擎每当挂起等待输入或帧让出时生成不可变的 `DisplaySnapshot`，既可交给本地 `SkiaFrameCompositor` 直接光栅化，也可序列化推送至 CloudEmuera 浏览器端或由 CLI / MCP 测试断言输出文本与按钮。

---

## 5. 统一输入与三语软键盘子系统（`Hypera.Input`）

`src/Hypera.Input` 为纯托管 `net10.0` 类库（`<IsAotCompatible>true</IsAotCompatible>`、开启 Trim/SingleFile 分析器，仅依赖 `Hypera.Core`），按职责划分为五个目录：
- **`Models/`**：`GameAction`（19 项逻辑动作，分属 `GameplayNav` / `Scroll` / `StateAndHistory` / `HostChrome` 四个 `ActionScope`）、`InputEnums`、`KeyChord`、`GamepadBinding`、`InputPreferences`、`InputPreferencesJsonContext`（`InputPreferencesSerializer` STJ 源生成，NativeAOT 零反射）、`InputBindingValidator`。
- **`State/`**：`DirectionalRepeater`（`deltaMs` 时间驱动 DAS `300 ms` / ARR `83 ms`，帧率无关）、`AnalogStickMath`（圆形径向死区默认 `0.22` + 二次曲线）、`PointerGestureTracker`、`GamepadStateSnapshot` / `IGamepadProvider`、`Win32XInputGamepadProvider`（Windows 守卫、`xinput1_4.dll` → `xinput1_3.dll` → `xinput9_1_0.dll`、`750 ms` 空槽退避探活与活动窗口门控）、`SceneFocusState`、`InputCommand`、`InteractiveInputController`。
- **`Osk/`**：`IOskCandidateEngine`、`HimeDictionaryCodec`、`RomajiToHiragana`、`EmbeddedOskCandidateEngine`、`OskLayoutModel`（8 标签：`123` / `abc` / `ABC` / `#+=` / `拼` / `あ`+`Ro` / `ア` / `NAME`）、`OskSession`、`SkiaOnScreenKeyboardRenderer`。
- **`Rendering/`**：`InputOverlayRenderer`（`#14b8a6` 焦点框、基于 `SKPathBuilder` 的软件光标与滚屏徽标，`SkiaSharp` 4.x 零 `CS0618`）。
- **`Resources/ime/`**：内嵌 `zh_pinyin.hime` 与 `ja_kana.hime`（见 §2.4）。

### 5.1 `SceneFocus` 与独立 `OskState` 状态机
- **焦点分离**：场景焦点由 `SceneFocusState`（`SceneFocusKind`：`None | InputBox | ConsoleButton`）建模，将 `INPUT` 文本框提升为一等焦点节点；软键盘状态（`OskState`，托管于 `OskSession`：`IsOpen`、`ActiveTab`、`Row`/`Col`、`InCandidateBar`、`RomajiMode`、`KanaVoicing`、`CompositionText`、`PendingRomaji` 与分页 `Candidates`）完全独立，避免焦点互相污染。`INPUT` 文本缓冲为唯一事实源。
- **初始焦点与刷新保持**：
  - `InputRequest.IsButtonOnly == true`（`BINPUT*`）：严格锁定 `ConsoleButton`，禁用 `InputBox` 与软键盘。
  - 带按钮的数字 `INPUT` / `ONEINPUT`：初始进入 `ConsoleButton`；按 `0-9` / `-` 或 `X` / `Esc` 切入 `InputBox`。
  - 无按钮数字 `INPUT` 与全部 `INPUTS` / `ONEINPUTS` / `TINPUTS` / `TONEINPUTS`：默认初始进入 `InputBox`（`ModernStringInputPolicy.InputBoxFirst`；`↑` 跳至 `FindBottomButton`，`ConsoleButton` 方向移动永不滑入 `InputBox`）；`TINPUTS` / `TONEINPUTS` 超时刷新通过 `SceneFocusState.TryRestoreButtonFocus` 保留既有按钮焦点。
- **设备分流与无损互切**：追踪 `LastInputDevice`（`KeyboardMouse` / `Gamepad` / `Touch`）。手柄唤起内置 OSK，键鼠走系统 IME（`UseVirtualKeyboardWhenUsingMouse` 默认 `false`）；OSK 开启时敲击任意物理键盘键会立即关闭 OSK、清空未上屏 `CompositionText`、保留已上屏文本、切入 `InputBox` 并吞掉该首键。`B` 键在 OSK 中优先清空组合串再关闭，在 `InputBox` 中退格 1 字，并置位取消抑制标志防止同一次按住误触发 `IsMouseSkip`。

### 5.2 规范键位标识与差分持久化
- **键盘规范 ID**：统一采用 **W3C `KeyboardEvent.code`** 物理键码 + `KeyModifiers`（`KeyChord`），免疫 IME 激活状态与键盘布局差异；Web / MAUI 原生直出，WinForms / WPF / CLI 分别由 `WinFormsKeyMapper`、`WpfKeyMapper`、`CliKeyMapper` 完成无反射映射。
- **手柄规范 ID**：统一采用 **W3C Standard Gamepad** 布局（`GamepadButton` + 可选 `Modifier` 组成 `GamepadBinding`，如 `Select + R1`），内置 `Xbox`（`South` 确认 / `East` 取消）与 `Nintendo`（`East` 确认 / `South` 取消）预设。
- **差分持久化（`InputPreferences`，`SchemaVersion = 1`）**：`KeyboardOverrides` 与 `GamepadOverrides` 仅保存相对宿主 `HostPlatformPreset`（`Desktop` / `Web` / `MauiWindows` / `MauiAndroid` / `Cli`）的覆写项——缺失键或 `null` 表示继承当前宿主默认值，显式空列表 `[]` 表示解绑。这样同一 Web 账号在浏览器（默认 `Alt+Shift+S/L/[/]`）与 MAUI 桌面端（默认 `F2/F4/F6/F7`）间共享偏好时不会互相污染。Standalone 将其写入 `config.json` 的 `"input"` 节点（保留 `"window"` 与 `"undo"`），CLI 以只读方式加载同一节点；Server / MAUI 经 STJ 源生成序列化至 `AppUser.InputPreferencesJson`。

### 5.3 Web / MAUI 统一输入、缓存目标与断连安全
- **零空闲 `rAF` 的 `hyperaInput.js`**：收口 `PlayStage` 的键盘、手柄与快捷键派发，并包含 `ConsoleButtonNavigator` 45° 锥角选择与 `TryRestoreButtonFocus` 的精确 JS 移植（与 C# 共享 golden 用例）。仅在收到 `gamepadconnected` 后启动 60 fps `requestAnimationFrame` 轮询驱动 CSS 虚拟光标与焦点框，无手柄时零 `rAF` 占用；仅在确认、滚屏、撤销、存取档与跳过边沿变化时触发 Blazor RPC。
- **服务端缓存 `FocusableTargetDto`**：`RuntimeSessionManager` 通过 `ConsoleButtonNavigator.CollectTargets(scene, engine.Graphics, engine.Sprites, filterOccluded: true)` 提取权威目标列表，保留精确 `ActivationX`/`ActivationY`（含 HTML 内缩与 CBG 5×5 探测命中点）、边界框与稳定键（`html:{occ}:{displayValue}`、`cbg:{cbgValue}`），在 `ManagedSession` 上按 `(FrameSequence, ActiveButtonGeneration, ScrollOffsetLines)` 缓存（撤销、读档、故障或释放时失效），随 `RuntimeSessionRenderState` 与 `IsButtonOnlyInput` 下发。
- **`SetSessionMessageSkipAsync` 断连安全**：服务端校验会话所有权后设置 `Engine.IsMouseSkip`（`enabled == false` 时零 DB 查询；推进可跳过等待时遵守显式帧确认且永不跳过 `FORCEWAIT`）。为杜绝快进卡死，客户端在 `blur` / `visibilitychange` / `pagehide` / `beforeunload` / `gamepaddisconnected` / 暂停 / 键位录制 / 卸载时强制清零；服务端在最后一个 `ISessionFrameSubscription` 释放（断连）、重连、停止、空闲回收、撤销、导入 `.hss`、故障回滚及 `RuntimeSessionManager.Dispose()` 时同样强制重置为 `false`。
- **Android 游玩态保护**：`Hypera.Maui` 的 `MainActivity` 注入锁自由引用计数的 `IPlaySessionActiveTracker`；仅当 `IsPlaySessionActive == true` 时拦截手柄 `Keycode.ButtonB`（透传 WebView Gamepad API 并消费系统合成 Back）、对控制器 `Keycode.Back` 做 80 ms 去抖，并经 `OnBackPressedCallback` 将返回键转发至 `window.hyperaInput.onHostBackButton()`。

---

## 6. 核心开发与扩展守则

所有内核与宿主模块必须遵守以下契约（内核变更必须在独立仓库 `Hypera.Core` 完成，勿直接改动只读子模块 `extern/Hypera.Core/`）：

1. **命名空间与目录映射**：`extern/Hypera.Core/src/Hypera.Core` 的 `<RootNamespace>` 为 `Hypera`，新建子目录直接对应 `Hypera.<SubFolder>`（例如编译器位于 `extern/Hypera.Core/src/Hypera.Core/Compilation/` -> `namespace Hypera.Compilation;`）。
2. **文件与编码读取**：严禁在业务代码中直接调用 `System.IO.File.*` 或 `Directory.*` 读取游戏脚本与资源！一律通过注入的 `IVirtualFileSystem` + `VfsPathNormalizer` 访问，文本解码默认走 `EncodingDetector`（自动识别 UTF-8 BOM / 严格 UTF-8 / Shift-JIS CP932 / GB18030）。
3. **配置分层只读**：影响语法与符号绑定的开关只从 `CompilerOptions` 读取（包括 `;!;`/`;^;`/`;#;` 特殊注释前缀、`SIF` 空行兼容、`Compati*` 系列开关、`UseERD` 与 `setting.json` 的 `UseScopedVariableInstruction`）；运行期视口与存档参数只从 `EmueraEngine.Options`（`RuntimeOptions`）读取。
4. **旧版插件隔离**：执行 `OpCode.CallSharpPlugin` 时，必须先包裹 `using (pluginManager.EnterScope())` 建立当前异步流的 `AsyncLocal` 绑定，确保插件内部调用 `PluginManager.GetInstance()` 与 `PluginAPICharContext.CreateCharContext()` 精确路由到当前 `EmueraEngine` 实例。
5. **NativeAOT 与源生成纪律**：核心 JSON 序列化（如 `.hep` Manifest、`InputPreferencesJsonContext` 配置存储与 `.hss` 元数据）使用 `System.Text.Json` 源生成上下文，避免新增反射序列化路径以维持 `Hypera.Input` 与 `Hypera.Libretro` NativeAOT 兼容。
6. **跨平台构建兼容性**：`Hypera.Core`、`Hypera.Database.Sqlite`、`Hypera.Audio`、`Hypera.LegacyPluginShim`、`Hypera.Input`、`Hypera.Cli`、`Hypera.Mcp`、`Hypera.Libretro`、`Hypera.Platform`、`Hypera.Web.UI`、`Hypera.Server` 与纯托管测试项目保持 `net10.0` 无硬编码 Windows 路径或无守卫的平台 API 调用。

---

## 7. 平台应用层、双宿主与热插拔本地化

### 7.1 `Hypera.Platform` 核心流水线与安全边界
- **启动初始化（`InitializeHyperaPlatformDatabaseAsync`）**：在 `Hypera.Server` 与 `Hypera.Maui` 启动时统一创建数据目录（`packages/`、`sources/`、`saves/`、`locales/`；外部词库目录 `<dataRoot>/ime/` 由 `PlatformHostOptions.GetImeDirectory()` 解析）、初始化 SQLite WAL 数据库（含幂等列迁移 `Users.InputPreferencesJson`，上限 `32,768` 字符），并主动拉起 `PackagePipelineService` 的有界并行编译消费者线程池（同时恢复异常中断的 `Compiling` 队列任务）。
- **版本链与选版策略（`VersionResolutionService`）**：每个 `GameApp` 维护可重排的 `GameVersion`（`OrderIndex`）与多语言变体 `GameLanguageVariant`，支持三种用户选版策略：算法 β `KnownLanguagePriority`（按用户理解语言优先列表向最新可玩版本收敛）、`VersionPriority`（最新版本优先）与 `AlwaysLastRun`（固定上次运行版本与语言）。
- **包审核与二进制信誉（`PackagePipelineService` & `BinaryReputationService`）**：上传 `.zip` 时执行路径穿越与 Zip Bomb 校验，只读扫描 `.dll`/`.exe`/`.so`/`.dylib` 计算 `(SHA-256, ByteSize)`；在 `MultiUserServer` 模式下，管理员通过 `PendingReview` 审核后才原子替换线上 `ActiveSubmissionId` 并允许将二进制标记为 `Trusted`（驳回时高风险复选框默认不勾选）。
- **会话托管、输入服务与存档沙箱（`RuntimeSessionManager` & `UserSaveService`）**：按 `SubmissionId` 在内存中复用不可变 `BytecodeModule`（无锁共享内部 `SharedFunctionBindingPlan` 与惰性 `StringJumpTable` 哈希表）；按 `(UserId, AppId)` 强制单活动会话互斥与跨版本共享存档目录（`saves/{userId}/{appId}`），严格校验单应用配额与步数/壁钟防死循环熔断；服务端默认禁用未授权 `CALLSHARP`；`PlatformHostOptions` 统一暴露 `MaxDecodeParallelism`、`AllowSoftLimitOverride` 及软上限覆盖项——`Hypera.Server`（`MultiUserServer`）默认 `MaxDecodeParallelism = 1` 且 `AllowSoftLimitOverride = false`（面向不可信多用户严格 fail-safe 拒绝），`Hypera.Maui`（`SingleUserLocalAdmin`）默认 `MaxDecodeParallelism = 0`（自动）并支持前端交互式软上限确认（含压缩前后体积、倍率与按 `PackageFingerprint` 记忆阈值）；注册懒加载单例 `IOskCandidateEngine` 与 `IPlaySessionActiveTracker`，并通过 `IAuthService` 提供用户 `InputPreferences` 读写（空值/损坏数据优雅回退至 `Legacy` 默认值）。

### 7.2 `Hypera.Web.UI`、`Hypera.Server` 与 `Hypera.Maui`
- **`Hypera.Web.UI`**：共享 MudBlazor 组件库，采用 Slate & Teal 配色方案。`CompilerOptionsEditor` 暴露三档 `BytecodeOptimizationProfile` 与 4 项高级优化显式开关（`StripDebugStatements`、`AdceElideBoundsChecks`、`ForceDiscardDeadArgParams`、`CompactInstructions`），`SubmissionDiagnosticsPanel` 独立渲染 `Info` 级优化诊断（如 `ERA1901` / `ERA1902`）。`PlayStage.razor`、`PlayStage.UnifiedInput.cs`、`hyperaPlayer.js` 与 `hyperaInput.js` 直接绑定 `GetSessionRenderStateAsync`、`ReadSessionAssetAsync`、`HitTestAndClickAsync` 与 `SetSessionMessageSkipAsync`，并在单人本地模式下提供软上限交互确认弹窗（显示压缩体积、解压体积、压缩倍率与按包指纹记住）；支持自定义 `font/*.ttf` `@font-face` 注册、精灵/动画 WebP/`g:<id>` 画布流式加载、`WebAudioTracker` 1 路 BGM + 10 路 SE 通道同步、`CBGSETBMAPG` / `<img srcm>` 像素命中回填 `RESULT:3/4/6`、10 槽位 `.hss` 即时存档管理（Web 端存 IndexedDB，MAUI 端落本地磁盘）、DOM 三语软键盘 `OskOverlay.razor`（直查服务端单例 `IOskCandidateEngine`，零前端词库下载），以及共享键位编辑器 `InputSettingsEditor.razor`（嵌入 `Settings.razor` 与工具栏齿轮弹窗 `InputSettingsDialog.razor`，经 `IHostInputPlatformProvider` 区分 Web 与 MAUI 默认预设）。
- **`Hypera.Server`**：默认绑定 `http://0.0.0.0:5080`，提供 Cookie 身份验证（`/api/auth/*`）、带权限校验的源码/存档流式下载（`/api/downloads/source/{submissionId}`、`/api/downloads/saves/{appId}/zip`）、`.hss` 即时存档二进制端点（`GET`/`POST /api/sessions/{sessionId:guid}/savestate`，单次上限 64 MiB）、健康检查（`/healthz`）及空闲会话后台清理。
- **`Hypera.Maui`**：通过 `BlazorWebView` 加载同一套 `Hypera.Web.UI.Routes`，`MauiPlatformInitializer` 在首屏渲染前异步完成数据库初始化与本地管理员账号（`SingleUserLocalAdmin`）就绪；Android `MainActivity` 在活动游玩态拦截手柄 `BUTTON_B` 与系统返回键（见 §5.3）。

### 7.3 分层内嵌语言包与社区多语言覆写（`locales/*.json`）
- **分层归属（`en` / `ja` / `zh-CN`）**：`Hypera.Core` 的 `HyperaLocalizer`（默认回退 `ja`，提供 `MergeBuiltInResources`、`MergeJsonOverlay`、`TryGetExactTemplate`）仅内嵌 296 个编译器结构化诊断键（`diag.ERA*`）；`Hypera.Input` 内嵌 142 个 `settings.input.*` 键（`InputLocales.RegisterInto`，NativeAOT 安全且按实例幂等）；`Hypera.Web.UI` 内嵌 328 个 Web/平台 UI 键（`WebUiLocales.RegisterInto`，同时注册 `InputLocales`）；`Hypera.Standalone` 独立内嵌 `Locales/*.json`（160 个 `standalone.*` 键）。
- **Web / MAUI 热加载**：`Hypera.Server` 与 `Hypera.Maui` 在创建 `HyperaLocalizer` 后先调用 `WebUiLocales.RegisterInto`，再监听 `{DataRoot}/locales/` 目录；外部 `*.json` 始终优先覆盖所有已合并的内置包，并触发 `LocalesChanged` 即时刷新在线界面。
- **Standalone 实时切语**：`StandaloneInputLocalization` 按 `<exeDir>/locales/*.json` → 内嵌 `standalone.*` → 共享 `Core + Input`（`TryGetExactTemplate`，避免隐式回退 `ja`）→ `en` 回退顺序解析；用户可在高 DPI 自适应设置弹窗中实时切换语言，结果持久化至 `config.json` 顶层 `"uiLanguage"`（保留 `"window"`、`"undo"`、`"input"` 及未知节点）。

---

## 8. 扩展宿主与工具链（Libretro / Packager / MCP）

### 8.1 `Hypera.Libretro`（RetroArch NativeAOT 核心）
- 通过 `.NET 10` NativeAOT（`<NativeLib>Shared</NativeLib>`）导出全部 **25 个**标准 `retro_*` C ABI 符号（`LibretroExports`），Windows 下以 `GetModuleHandleExW(PIN)` 钉住模块防止 RetroArch 切盘卸载破坏 AOT 运行时，并通过 `NativeLibrary.SetDllImportResolver` 按 `cores/hypera/` → `cores/` → `system/hypera/` 顺序解析 `libSkiaSharp.dll`、`libHarfBuzzSharp.dll` 与 `e_sqlite3.dll`。
- 声明 `need_fullpath=true`、`block_extract=true`、**15 项**核心选项（含 `hypera_allow_large_package` [`disabled` 默认 fail-safe | `enabled`] 与 `hypera_decode_parallelism` [`auto` | `1` | `2` | `4`]，加载超限时非阻塞记录压缩前后体积/倍率并返回失败）、17 项输入描述符与序列化特性掩码 `0x7`（`INCOMPLETE | MUST_INITIALIZE | CORE_VARIABLE_SIZE`，`savestate_features = "basic"`）；显式拒绝 Run-Ahead、Rollback Netplay 与 `SameInstanceManaged` 上下文，并维护基于 `_vmStateEpoch` 的 `.hss` 序列化缓存（空闲 90 帧过期）与快速 Rewind OSD 提醒。
- 输入全面迁移至共享 `Hypera.Input`（`DirectionalRepeater`、`AnalogStickMath`、`PointerGestureTracker`、`InputOverlayRenderer`、`OskSession`、`SkiaOnScreenKeyboardRenderer`、`EmbeddedOskCandidateEngine`），并尊重 `InputRequest.IsButtonOnly` 与 RetroArch `.rmp` 改键：D-pad 驱动 `ConsoleButtonNavigator` 空间焦点，左摇杆（圆形径向死区 + 二次曲线）无缝切入虚拟鼠标；B 键长按映射为 `engine.IsMouseSkip` 跳过连续 `WAIT`；内置 8 标签三语 Skia 软键盘（`123`/`abc`/`ABC`/`#+=`/`拼`/`あ`+`Ro` 罗马音/`ア`/`NAME`，`L1`/`R1` 候选翻页，`B` 键优先清组合串，支持 `<system_dir>/hypera/ime/*.hime` 外部词库覆盖）与可选纯 Win32 Unicode `IME` 弹窗（延迟 3 帧弹出并附带最近 3 行控制台上下文、`imm32` 组合串提交与弹窗后残余输入排空）。
- 音频通过纯托管 `NLayer`（MP3）与 `NVorbis`（OGG Vorbis）解码并经 `CrossPlatformAudioMixer` 输出 48 kHz 立体声 PCM。发布产物 `hypera-libretro-<ver>-win-x64.zip` 附带 `config/Hypera/Hypera.cfg`（`rewind_enable = "false"`）与 `THIRD-PARTY-NOTICES.txt`。

### 8.2 `Hypera.Packager`（Windows WPF `.hep` 打包器）
- 面向创作者与玩家的独立单文件 WPF 工具，复用 `Hypera.Core` 静态编译器与 `HepPackageWriter`（原子临时文件写入 + **Zstd** 压缩）生成 `.hep` v2（内含 `.heb` v4）；GUI 提供三档 `BytecodeOptimizationProfile` 下拉框与高级显式优化开关（`en`/`ja`/`zh-CN` 三语本地化）；支持资源管理器拖拽、`%1` 快捷方式自动打包以及无头 `--cli-pack`（含 `--profile`、`--debug-unoptimized`、`--release`、`--[no-]strip-debug-statements`、`--[no-]adce-elide-bounds-checks`、`--[no-]force-discard-dead-arg-params`、`--[no-]compact-instructions`、`--skia-real`、`--reduce-arg-on-load`、`--function-not-found`、`--lang`）。

### 8.3 `Hypera.Mcp`（stdio MCP 自动化 QA 服务）
- 基于 `ModelContextProtocol` SDK 的纯 `net10.0` stdio JSON-RPC 服务（日志全量定向至 `stderr`），通过 `--max-sessions` / `HYPERA_MCP_MAX_SESSIONS` 限制并发会话数，支持 `--allow-large-package`（默认 `false`）与 `--decode-parallelism <N>`（多会话默认 `1`），为每个会话提供 CoW 写时复制或直写隔离存储。
- 暴露 14 个工具：`load_hep`（支持可选 `allowLargePackage`，默认 `false` 即 fail-safe 拒绝并返回压缩/解压体积、倍率与指纹详情）、`input`、`get_screen`、`screenshot`、`list_sessions`、`end_session`、`inspect_vars`、`snapshot`、`restore`、`export_snapshot`、`import_snapshot`、`export_transcript`、`list_session_files`、`export_session_file`。
