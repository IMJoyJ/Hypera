**简体中文** | [日本語](README.ja.md)

# Hypera —— 面向 .NET 10 的现代化跨平台 Emuera 编译与运行时引擎

**Hypera** 是从零设计的 `.NET 10` 跨平台、100% 实例隔离的 Emuera（eramaker / EM+EE / Emuera.NET 派生脚本）静态编译器、寄存器虚拟机、Skia 渲染合成器与资源打包工具链。

它既可作为桌面端（`Hypera.Standalone` / WinForms / WPF / MAUI）、RetroArch 核心（`Hypera.Libretro` NativeAOT）与终端（`hypera` CLI）的独立执行内核，也可作为高并发多租户 Web 宿主（`Hypera.Server` / CloudEmuera）及自动化测试 MCP 服务（`Hypera.Mcp`）的无阻塞嵌入式引擎。

> [!NOTE]
> **中立引擎声明**：本仓库及 GitHub Releases 仅提供中立的编译器、打包工具、桌面/移动/命令行/Libretro 执行器与 Web 托管框架，**不包含、不打包、也不分发任何第三方游戏脚本或游戏资产**。请使用您合法持有的游戏脚本目录、`.hep` 资源包、`.heb` 字节码或 `.zip` 压缩包配合本引擎运行。

---

## 核心特性与架构亮点

- **零全局可变状态（Zero `GlobalStatic`）**：所有变量表、角色表、控制台缓冲、随机数生成器（SFMT-19937）、图形句柄、自定义字体与音频状态严格隶属于单个 `EmueraEngine` 实例；同一进程可并发运行多个互不干扰的引擎实例，并零拷贝共享不可变的编译产物 `BytecodeModule`。
- **严格多遍静态编译（4-Pass Compiler）**：完整覆盖 Emuera / EM+EE / Emuera.NET 的 **304 条指令**、**270 个内置方法**与 **171 个内置变量**；支持混合 Shift-JIS / UTF-8 / GB18030 自动编码识别、`*#*` 优先目录、`#DIM`/`#DIMS`（`CONST`/`SAVEDATA`/`CHARADATA`/`GLOBAL`/`DYNAMIC`/`REF`）、`_Rename.csv` / `_Replace.csv` / `*.erd` / `*.als` / `VarExt*.csv`，以及 `;!;`、`CompatiCALLNAME`、`CompatiRAND`、`SIF` 空行等 eramaker 兼容开关。
- **高性能平坦 16 字节寄存器虚拟机**：
  - 所有字节码采用固定 16 字节 blittable `Instruction` 布局，配合 `long[]` / `string[]` 双类型分离寄存器组实现零装箱执行。
  - 内置 `ForInit`/`ForStep`、`RepeatInit`/`RepeatStep` 循环超指令与 `Span<T>` / `Vector<long>` SIMD 数组运算：**1,000,000 次紧密循环在 Release 下约 ~25 ms**。
  - **无栈协程挂起**：执行 `INPUT` / `ONEINPUT` / `TINPUT` / `BINPUT` / `INPUTMOUSEKEY` / `WAIT` / `AWAIT` 时零阻塞 OS 线程，立即返回 `EngineStepStatus.WaitingInput` 或 `Yielded`，并通过代数校验（`GenerationId`）安全过滤过期输入。
  - **惰性内存分配与写时复制撤销（CoW Undo）**：变量表、角色数组、符号表与精灵解码均按需惰性物化，配合有界 LRU 缓存降低大型工程内存占用与冷启动耗时；支持回合级写时复制快照回退（`TryUndo()`）。
- **权威逻辑视口与 Skia + HarfBuzz 合成渲染**：
  - 实例级 VFS `font/*.ttf` 加载，针对像素瓦片字体启用 `SKFontEdging.Alias`、整数像素对齐与 `LineHeight == FontSize` 零像素接缝渲染。
  - 原生 `SKCodec` 静态与多帧动画 **WebP** / PNG / BMP / GIF 解码；完整实现 `GCREATE` / `GDRAWG`（5×5 ColorMatrix）/ `GDRAWGWITHMASK` / `GROTATE` / `HTML_PRINT`（含任意 `<div depth>`、圆角/斜接边框与默认边框色回退、`HTML_PRINT_ISLAND`）/ `CBGSETBMAPG` 与 `<img srcm>` 拾色命中测试（`RESULT:3/4/6`）。
  - **无状态空间焦点导航（`ConsoleButtonNavigator`）**：基于 `ConsoleScene` 的无平台依赖纯逻辑焦点遍历器，支持嵌套 `<div>` 裁剪、遮挡过滤、`HTML_PRINT_ISLAND`、同行回绕与 `CBGSETBMAPG` 按钮区域探测，供手柄与方向键导航复用。
- **统一即时存档（`.hss`）、只读 VFS 与兼容存档持久化**：
  - 统一通过 `IVirtualFileSystem` 挂载散装目录（`PhysicalDirectoryVfs`）、单文件索引资源包 `.hep` v2（`HepArchiveVfs` / `HepPackageWriter`，80 字节头、默认 Zstd + 自动字典、Manifest JSON、CNSA 2.0 SHA-512 与可选 ML-DSA-87 签名，向下兼容读取 `.hep` v1）以及 `.zip`（`ZipArchiveVfs`），并支持运行期外部目录 Overlay 覆盖。
  - **两级 `.hss` 即时存档（`EngineSaveState` / `SaveStateCodec`）**：统一 `"HSS1"` 二进制格式（明文 JSON 元数据头 + CRC-32 + Zstd 压缩区段），在 `Hypera.Standalone`（10 槽位 `F2`/`F4`/`F6`/`F7`）、`Hypera.Web.UI` / `Hypera.Maui`（10 槽位 IndexedDB / 本地磁盘）、`Hypera.Server` 二进制 HTTP 端点、`Hypera.Libretro`（RetroArch `.state`）与 `Hypera.Mcp` 间完全互通。
  - 支持传统文本 `.sav`、二进制 `.sav`（Ebdb RLE 压缩）与 GZip 压缩二进制 `.sav`（完整持久化角色表、`#DIM SAVEDATA`/`CHARADATA` 以及 `DataTable` / `XML` / `MAP` VarExt 容器），写入隔离的可写用户存储目录。
- **NativeAOT 就绪与多形态生态**：Manifest 与配置存储全面采用 `System.Text.Json` 源生成（Source Generation）；提供 Windows x64 NativeAOT **Libretro 核心**（`Hypera.Libretro`）、独立 WPF **HEP 打包工具**（`Hypera.Packager`）与面向 AI 代理/自动化 QA 的 stdio **MCP 服务器**（`Hypera.Mcp`）。
- **旧版 `CALLSHARP` 插件二进制兼容**：`Hypera.LegacyPluginShim`（输出 `Emuera.dll`）通过可回收 `AssemblyLoadContext` 与 `AsyncLocal` 引擎作用域，确保旧版 C# 插件在多实例并发下零串扰运行并支持卸载。

---

## 预编译发布包（GitHub Releases）

在 [Releases](../../releases) 页面提供以下自包含（无需预装 .NET 10 运行时）的中立二进制产物与 `SHA256SUMS.txt` 校验清单：

| 发布包 | 适用平台 | 包含内容与用途 |
| --- | --- | --- |
| `hypera-standalone-<ver>-win-x64.zip` | Windows x64 | 独立桌面执行器 `Hypera.Standalone.exe`，解压即用，支持直接运行 `.hep` / `.heb` / `.zip` 或散装游戏目录、10 槽位 `.hss` 即时存档，也可作为 `hypera bundle --host` 模板 |
| `hypera-packager-<ver>-win-x64.zip` | Windows x64 | 独立 WPF 桌面 `.hep` 打包工具 `Hypera.Packager.exe`（单文件自包含），支持拖拽目录 / `%1` 自动编译打包与无头 `--cli-pack` |
| `hypera-libretro-<ver>-win-x64.zip` | Windows x64 | RetroArch NativeAOT `libretro` 核心（解压至 RetroArch 根目录即可使用，含 `cores/hypera_libretro.dll`、`cores/hypera/` 伴生库、`info/hypera_libretro.info` 与 `config/Hypera/Hypera.cfg`） |
| `hypera-cli-<ver>-<rid>.zip` / `.tar.gz` | Windows (`x64`/`arm64`)、Linux (`x64`/`arm64`)、macOS (`arm64`/`x64`) | `hypera` 命令行编译器、`.hep` 资源打包器、单文件 `HYPRBNDL` 封装器与 24-bit TrueColor ANSI 终端运行器 |
| `hypera-server-<ver>-<rid>.zip` / `.tar.gz` | Windows (`x64`)、Linux (`x64`/`arm64`)、macOS (`arm64`) | `Hypera.Server` 多用户 Web 托管服务端（默认监听 `0.0.0.0:5080`，SQLite 持久化） |
| `hypera-maui-<ver>-win-x64.zip` | Windows x64 | `Hypera.Maui` 本地跨平台桌面客户端（Unpackaged，免登录本地库管理与游玩） |
| `hypera-maui-<ver>-android.apk` | Android 7.0+ (API 24+) | `Hypera.Maui` Android 本地客户端安装包 |

---

## 解决方案与包结构（`Hypera.slnx`）

| 项目 | 目标框架 / 输出 | 职责说明 |
| --- | --- | --- |
| [`extern/Hypera.Core/src/Hypera.Core`](extern/Hypera.Core/src/Hypera.Core) | `net10.0` (`Hypera.Core.dll`) | 独立核心子模块（[`IMJoyJ/Hypera.Core`](https://github.com/IMJoyJ/Hypera.Core)）：编译器、多语言诊断、16B 寄存器 VM、`.heb` 验证器、VFS（目录 / `.hep` v2 / `.zip` / Overlay）、`IDatabaseBackend` 抽象与 Skia 渲染 |
| [`extern/Hypera.Core/src/Hypera.Database.Sqlite`](extern/Hypera.Core/src/Hypera.Database.Sqlite) | `net10.0` (`Hypera.Database.Sqlite.dll`) | 安全加固的实例隔离 SQLite 后端（为 EE `SQL_*` 提供 `SqliteDatabaseBackendFactory`、PRAGMA 白名单与路径隔离） |
| [`extern/Hypera.Core/src/Hypera.Audio`](extern/Hypera.Core/src/Hypera.Audio) | `net10.0` (`Hypera.Audio.dll`) | 跨平台 10 路音效（SE `0..9`）+ 1 路循环 BGM 软件混音器 `CrossPlatformAudioMixer` |
| [`extern/Hypera.Core/src/Hypera.LegacyPluginShim`](extern/Hypera.Core/src/Hypera.LegacyPluginShim) | `net10.0` (`Emuera.dll`) | 兼容 `MinorShift.Emuera.Runtime.Utils.PluginSystem` 的 `CALLSHARP` 插件垫片（实现 `ISharpPluginHost`） |
| [`src/Hypera.Cli`](src/Hypera.Cli) | `net10.0` (`hypera`) | 命令行工具：交互式 24-bit TrueColor ANSI 终端运行、无头 PNG 帧导出、`.heb` 编译、`.hep` 打包与单文件 `HYPRBNDL` 封装 |
| [`src/Hypera.Standalone`](src/Hypera.Standalone) | `net10.0-windows10.0.19041.0` (`Hypera.Standalone.exe`) | Windows 独立桌面执行器：双击自动发现 `.hep`/`.heb`/目录、拖放加载、外部资源与配置 Overlay 覆盖、10 槽位 `.hss` 即时存档、`config.json` 窗口状态持久化、实时 Debug 控制台 |
| [`src/Hypera.Packager`](src/Hypera.Packager) | `net10.0-windows10.0.19041.0` (`Hypera.Packager.exe`) | Windows WPF `.hep` 图形化打包工具：拖拽目录 / `%1` 自动编译打包、编译选项覆盖、多语言诊断输出与无头 `--cli-pack` 模式 |
| [`src/Hypera.Libretro`](src/Hypera.Libretro) | `net10.0` (`hypera_libretro`, NativeAOT) | 实验性 `libretro` 核心（25 个标准 C ABI 导出）：RetroPad 空间导航 + 虚拟鼠标、指针/触控、UTF-32 键盘、7 标签 Skia OSK + 可选 Win32 IME 弹窗、MP3/OGG 音频解码与 `.hss` 即时存档 |
| [`src/Hypera.Mcp`](src/Hypera.Mcp) | `net10.0` (`hypera-mcp`) | 面向无头交互游玩与自动化 QA 的 stdio MCP 服务器（提供 14 个会话、截图、变量检查、`.hss` 快照与日志导出工具） |
| [`src/Hypera.Views.WinForms`](src/Hypera.Views.WinForms) | `net10.0-windows10.0.19041.0` | DPI 感知 WinForms `HyperaSkiaControl` 宿主控件 |
| [`src/Hypera.Views.Wpf`](src/Hypera.Views.Wpf) | `net10.0-windows10.0.19041.0` | DPI 感知 WPF `HyperaSkiaElement` 宿主控件 |
| [`src/Hypera.Platform`](src/Hypera.Platform) | `net10.0` (`Hypera.Platform.dll`) | 应用目录、版本链与算法 β 智能选版、并行 `.zip`→`.hep` 编译审核流水线、二进制哈希信誉、隔离存档库与共享字节码会话管理器（EF Core SQLite） |
| [`src/Hypera.Web.UI`](src/Hypera.Web.UI) | `net10.0` (Razor Class Library) | 共享 MudBlazor 界面库（Slate & Teal 主题、多语言即时切换、锁定逻辑视口 `PlayStage`、WebAudio 1+10 通道同步与存档管理器） |
| [`src/Hypera.Server`](src/Hypera.Server) | `net10.0` (ASP.NET Core Blazor Server) | 多用户联机与社区托管服务端，默认监听 `http://0.0.0.0:5080`，提供 Cookie 鉴权、后台审核与资源/存档流式下载端点 |
| [`src/Hypera.Maui`](src/Hypera.Maui) | `net10.0-windows10.0.19041.0` / `net10.0-android` | 跨平台 `.NET MAUI Blazor Hybrid` 桌面与移动本地单人客户端（复用 `Hypera.Web.UI` 与 `Hypera.Platform`，免登录本地管理员模式） |
| [`tests/Hypera.Tests`](tests/Hypera.Tests) | `net10.0` (xUnit) | 编译器、多语言诊断、VM 运行时、Skia/WebP/瓦片字体渲染、VFS/存档、音频、插件隔离与端到端集成测试 |
| [`tests/Hypera.Platform.Tests`](tests/Hypera.Platform.Tests) | `net10.0` (xUnit) | 平台数据库、认证授权、并行编译审核、哈希信誉、版本解析、会话与 HTTP 全栈集成测试 |
| [`tests/Hypera.Packager.Tests`](tests/Hypera.Packager.Tests) | `net10.0-windows10.0.19041.0` (xUnit) | `Hypera.Packager` 参数解析、编译选项覆盖、多语言诊断格式化与无头 `--cli-pack` 回归测试 |
| [`tests/Hypera.Mcp.Tests`](tests/Hypera.Mcp.Tests) | `net10.0` (xUnit) | `Hypera.Mcp` 会话生命周期、CoW 隔离存储、14 个 MCP 工具与 `.hss` 快照往返测试 |
| [`tests/Hypera.Libretro.Tests`](tests/Hypera.Libretro.Tests) | `net10.0` (xUnit) | `Hypera.Libretro` 帧渲染、手柄导航/虚拟鼠标、B 键长按跳过、OSK/IME 弹窗、音频与 `.hss` 序列化回归测试 |

详细内部格式（`.heb` / `.hep` v1-v2 / `.hss` 字节布局、指令编码与 Z-order 渲染管线）请参阅 [`docs/architecture.md`](docs/architecture.md)。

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
dotnet test tests/Hypera.Tests/Hypera.Tests.csproj -c Release
dotnet test tests/Hypera.Platform.Tests/Hypera.Platform.Tests.csproj -c Release
dotnet test tests/Hypera.Packager.Tests/Hypera.Packager.Tests.csproj -c Release
dotnet test tests/Hypera.Mcp.Tests/Hypera.Mcp.Tests.csproj -c Release
dotnet test tests/Hypera.Libretro.Tests/Hypera.Libretro.Tests.csproj -c Release

# 发布 Windows x64 NativeAOT libretro 核心（需 MSVC C++ 链接器）
dotnet publish src/Hypera.Libretro/Hypera.Libretro.csproj -c Release -r win-x64 -o publish/libretro-raw

# 已安装 MAUI workload 时，编译整个解决方案
dotnet build Hypera.slnx -c Release
```

---

## `hypera` CLI 命令速查

`hypera` 统一复用 `Hypera.Core` 的权威编译器与二进制编解码器，生成的 `.heb` 与 `.hep` 与内核 100% 二进制一致：

```powershell
# 查看版本号
hypera --version

# 1. 直接运行散装游戏目录、.heb 字节码、.hep 资源包或 .zip 压缩包
hypera run <path> [--headless-frames <png_dir>] [--input <val>]

# 2. 将 ERH/ERB 静态编译为 .heb 字节码（魔数 "HEBC"）
#    默认排除 .git/.hg/.svn/.github/.vs/.vscode 等点号开头目录，必要时可加 --include-dot-dirs（别名 --include-vcs）
hypera compile <game_dir> -o game.heb [--new-random|--old-random] [--include-dot-dirs]

# 3. 将资产、配置、字体与预编译 .heb 字节码打包为单文件 .hep（魔数 "HEPK"）
#    --compiled-only 可剥离原始 ERB/ERH 源码仅保留预编译字节码与资源；--exclude 可排除指定目录/文件
#    默认自动排除所有点号开头目录（VCS/IDE 元数据），传 --include-dot-dirs（别名 --include-vcs）可显式包含
hypera pack <game_dir> -o game.hep [--no-compress] [--compiled-only] [--include-dot-dirs] [--exclude <path>]

# 4. 追加 24 字节 HYPRBNDL 尾部生成独立可执行单文件包（启动时自动识别并挂载）
hypera bundle game.hep --host path/to/Hypera.Standalone.exe -o Game.exe
```

> 从源码直接运行 CLI 时，可将上方 `hypera` 替换为 `dotnet run --project src/Hypera.Cli -c Release --`。

---

## `Hypera.Standalone` 独立桌面执行器（Windows）

`Hypera.Standalone` 复刻并现代化了经典 Emuera 零配置双击启动体验，并优先使用预编译二进制格式：

1. **自动发现优先级**：
   - 若可执行文件末尾附带 `HYPRBNDL` 尾部载荷，直接挂载内嵌 `.hep`/`.heb`。
   - 若通过命令行传参或从文件资源管理器拖拽 `.hep` / `.heb` / `.zip` / 目录至窗口，直接加载该目标。
   - 无参数启动时，自动扫描同目录：`<ExeName>.hep` → `game.hep` → 唯一 `*.hep` → 同序 `.heb` → 经典 `ERB/` 或 `CSV/` 目录。
2. **外部 Overlay 覆盖**：挂载 `.hep` 或 `.zip` 时无需解包，直接在同目录放置自定义 `emuera.config` 或 `resources/` 差分文件即可自动覆盖合并（可通过 `--no-overlay` 关闭）。
3. **宿主配置与存档**：窗口最大化状态与尺寸自动持久化到 `config.json`；存档默认保存在同目录 `sav/`（支持 `--save-dir <dir>` 自定义）。
4. **常用快捷键**：`F2` 即时存档（`.hss`）、`F4` 即时读档、`F6` / `F7` 切换 10 个即时存档槽位、`F11` 全屏、`F12` 实时 Debug 控制台、`Ctrl+O` 打开游戏包、`Ctrl+R` 重启、`Ctrl+S` 导出日志、`Ctrl+M` 静音、按住鼠标右键快进。
5. **无头烟雾验帧（CI / 回归测试）**：
   ```powershell
   Hypera.Standalone.exe <target> --headless-smoke output.png [--input 0] [--debug]
   ```

---

## `Hypera.Packager`、`Hypera.Libretro` 与 `Hypera.Mcp`

### 1. `Hypera.Packager` 独立打包工具（Windows）

单文件 WPF 桌面应用，用于将 Emuera/ERB 游戏目录编译打包为 `.hep` v2（支持拖拽文件夹与 `%1` 右键/快捷方式传入），同时提供适用于 CI 的无头 CLI 模式：

```powershell
Hypera.Packager.exe --cli-pack <game_dir> -o game.hep [--compiled-only|--no-compiled-only] [--no-compress] [--skia-real] [--reduce-arg-on-load no|once|yes] [--function-not-found ignore|later|once|display] [--lang ja|zh-CN|en]
```

### 2. `Hypera.Libretro` RetroArch 核心（NativeAOT）

实验性 `.NET 10` NativeAOT `libretro` 核心，直接以 `.hep` / `.heb` / `.zip` 作为 ROM 运行游戏（伴生库隔离在 `cores/hypera/` 中，默认附带 `config/Hypera/Hypera.cfg` 禁用全局 Rewind 以免大型作品 `.hss` 抓取导致手柄短按丢帧，推荐使用 `X` 键回合撤销）。

- **输入**：RetroPad 十字键空间焦点导航（`ConsoleButtonNavigator`）+ 左摇杆虚拟鼠标、指针/触控手势、完整 UTF-32 物理键盘、7 标签内置 Skia 软键盘与可选原生 Win32 IME 弹窗（支持系统输入法与 `Ctrl+V`）。
- **音频与存档**：内置纯托管 `NLayer`（MP3）+ `NVorbis`（OGG Vorbis）解码器；RetroArch 即时存档复用 `.hss` 编解码器与 Epoch 缓存。
- 完整安装目录结构、按键映射与 13 项核心选项请参阅 [`src/Hypera.Libretro/README.md`](src/Hypera.Libretro/README.md)。

### 3. `Hypera.Mcp` 无头自动化 QA 服务器（stdio MCP）

```powershell
dotnet run --project src/Hypera.Mcp -c Release -- [--max-sessions 4]
```

- 通过标准 stdio JSON-RPC 提供服务（`stdout` 严格保留给协议帧，全部日志输出至 `stderr`），也支持环境变量 `HYPERA_MCP_MAX_SESSIONS`。
- 提供 **14 个 MCP 工具**：会话与交互（`load_hep`、`input`、`get_screen`、`screenshot`、`list_sessions`、`end_session`）、状态检查与快照导出（`inspect_vars`、`snapshot`、`restore`、`export_snapshot`、`import_snapshot`、`export_transcript`、`list_session_files`、`export_session_file`）。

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
- **流式下载与即时存档端点**：`/api/downloads/source/{submissionId}` 严格校验 `AllowSourceDownload` 权限；`/api/downloads/saves/{appId}/zip` 导出当前用户在该应用下的全部存档；`GET` / `POST /api/sessions/{sessionId}/savestate`（上限 64 MiB）提供 `.hss` 二进制即时存档导入导出（配合 `Hypera.Web.UI` 10 槽位 IndexedDB / MAUI 本地磁盘即时存档栏）。

### 2. `Hypera.Maui`（Windows / Android 本地跨平台客户端）

```powershell
# 运行 Windows 桌面版 MAUI Blazor Hybrid 客户端
dotnet run --project src/Hypera.Maui -f net10.0-windows10.0.19041.0 -c Release
```

- 与 `Hypera.Server` 共享 100% 同一套 `Hypera.Web.UI` 与 `Hypera.Platform` 业务层，运行于 `PlatformHostMode.SingleUserLocalAdmin` 免登录本地管理员模式，上传的 `.zip` 并行编译后即时激活可玩。

### 3. `Hypera.Platform` 与 `Hypera.Web.UI`

- **`Hypera.Platform`**：提供 `IAuthService`、`IAppCatalogService`（含原子化 `ForkAppWithPackageAsync` 与历史版本链重排）、`IPackagePipelineService`（启动自动拉起并行编译队列并恢复中断任务）、`IBinaryReputationService`、`IVersionResolutionService`（支持算法 β `KnownLanguagePriority`、`VersionPriority` 与 `AlwaysLastRun`）、`IUserSaveService`（按 `(UserId, AppId)` 跨版本共享并强制单应用配额）以及 `IRuntimeSessionManager`（多用户共享不可变 `BytecodeModule`、单会话互斥、步数/超时防死循环熔断）。
- **`Hypera.Web.UI`**：基于 MudBlazor 的极简 Slate & Teal 界面库。`PlayStage.razor` 直连 `GetSessionRenderStateAsync`、`ReadSessionAssetAsync` 与 `HitTestAndClickAsync`，在锁定 `LogicalViewport` 舞台上原生注册 `font/*.ttf` `@font-face`、渲染精灵/动态 WebP/`g:<id>` 画布、同步 `WebAudioTracker`（1 路 BGM + 10 路 SE），并在点击 `CBGSETBMAPG` / `<img srcm>` 时精确回填 `RESULT:3/4/6`。

### 4. 热插拔社区语言包（`locales/*.json`）

- 内置默认语言为日语（`ja`），并随程序集内嵌简体中文（`zh-CN`）与英语（`en`），统一覆盖界面文案与编译器结构化诊断（`diag.ERA*`）。
- 将社区翻译文件放入运行时目录 `data/locales/<lang>.json`（例如 `data/locales/ko.json`），`HyperaLocalizer` 会通过 `FileSystemWatcher` 自动热加载并立即出现在导航栏与设置页语言列表中，无需重新编译；缺失键自动回退至 `ja`：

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

本项目当前采用 **All Rights Reserved**（保留所有权利），暂未授予任何开源复制、修改或再分发许可。详见 [`LICENSE`](LICENSE)。
