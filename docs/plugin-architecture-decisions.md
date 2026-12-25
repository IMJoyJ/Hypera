# Hypera 原生插件平台架构决策记录（ADR）

> 本文档记录 Hypera `v6.0` 至 `v6.1` 原生插件（`.hpx`）与编译缓存体系的核心架构决策、备选方案取舍及背后原因。
> 配套总体演进节奏请参阅 [`docs/Roadmap.md`](Roadmap.md)。

---

## 背景与核心目标

ERA / Emuera 生态长期受困于三个历史痛点：
1. **源码侵入**：打 Mod、做汉化或补齐魔改指令往往要直接改游戏 ERB 源码，主游戏一更新便大面积冲突；
2. **可执行文件碎片化**：社区派生功能被硬编码进各自魔改的 Windows `Emuera.exe`，无法跨 Linux / macOS / Android / iOS / 浏览器 WASM / RetroArch 运行；
3. **安全与可维护性失控**：旧版 C# DLL 插件（`CALLSHARP`）在移动端与浏览器沙盒完全不可行，且一旦出现恶意/投毒插件，缺乏低成本替换与可信溯源手段。

Hypera `v6.0` 引入了纯 ERB + 声明式 `plugin.json` 的跨平台原生插件包（`.hpx`，底层为确定性 `.hep` v2 容器，内含 `plugin.json` + 预编译 `plugin.heb`）。以下 5 项架构决策（ADR）确立了插件从 `v6.0` 落地到 `v6.1` 演进的统一模型。

---

## ADR-1：加载顺序模型 —— 统一为 Last-Wins 正序 Load Order + 客户端双冲突策略

### 决策
- 插件加载列表统一采用**正序 Load Order（Last-Wins，后加载覆盖先加载）**：
  `[游戏内置 shipped（基底） → 低 priority 基础插件 A → 高 priority / 用户置后的覆写插件 B]`。
- 在 `plugin.json`（`schema: 1`）中规划向后兼容的可选字段 `after`（软排序约束）与 `requires`（硬依赖及最低版本），由 `PluginSelection` 在拓扑排序后稳定落盘。
- 内核 `PluginBinder` 始终产出结构化 `BindingReport`（含每条指令归属、被覆写来源与冲突组诊断），**冲突处理策略下沉至客户端层**：
  - **覆写模式（默认）**：允许后加载插件接管同名指令，UI 清晰标示哪条指令被谁覆盖；
  - **严格冲突模式**：客户端检查 `BindingReport` 中的覆写/冲突条目，按配置弹窗警告或拒绝启用后加载的冲突插件。
- `PluginPolicy` 增加 `AutoEnableNewPlugins`（配合签名信任等级），避免陌生目录/游戏包里的新插件未经用户确认即静默自动启用。

### 为什么这样设计（对比被淘汰的 First-Wins）
- `v6.0` 初版实现的 `PluginBinder` / `PluginSelection` 采用 **First-Wins（靠前者抢占）**：高 `priority` 排在列表头部、`shipped` 插件被迫排在列表尾部。
- **First-Wins 的结构性缺陷**：假设插件 A 提供了一整套基础指令，而补丁插件 B 只想覆写其中 1 条（或者未来 B 显式依赖 A），First-Wins 迫使用户必须把 B 排在 A **前面**（`[B, A]`），与软件工程中「先加载基础层 A，再叠加覆写层 B」的依赖树拓扑序天然相反，也与主流 Mod 管理器（MO2 / RimWorld / CSS / 容器层）的直觉背道而驰。
- **实现保底**：采用正序 Load Order 对外呈现，内核绑定时从高优先级向低优先级（`N-1 → 0`）认领归属，同时保留三项不变量：
  1. 外部列表和依赖树顺序 100% 统一；
  2. 对独立指令（未绑同一 `group`），B 可精准覆写单条而 A 继续服务其余指令；
  3. 对跨状态域的共享状态指令组（同一 `group`），防止只替换半组导致状态分裂，也避免先链接只服务于被覆盖插件的无效传递依赖。

---

## ADR-2：纵向行为组合 —— 洋葱覆写链与 `HPR_CALL_BASE` / `HPR_CALLF_BASE`

### 决策
所有允许覆写的目标统一采用**洋葱式环绕覆写链（Advice Chain）**：后加载层包裹先加载层，每一层都可通过 `HPR_CALL_BASE` / `HPR_CALLF_BASE` 调用上一层实现；不调 `BASE` 即完全取代，调用 `BASE` 即环绕增强。

典型双层嵌套场景（A 在所有 `TRYCALLFORM` 前加红字警告，B 再次覆写把红字改成黄字并拦截 A 内部着色）：

```erb
; Plugin A（基础层）
@ON_TRYCALLFORM(TARGET_NAME)
SETCOLOR 0xFF0000
PRINTFORML [WARN] %TARGET_NAME%
HPR_CALL_BASE
RESETCOLOR

; Plugin B（覆写层，晚于 A 加载）
@ON_TRYCALLFORM(TARGET_NAME)
SETCOLOR 0xFFFF00
DISABLE_SETCOLOR = 1
DISABLE_RESETCOLOR = 1
HPR_CALL_BASE              ; 进入 A；A 调 SETCOLOR/RESETCOLOR 命中链顶（B），被压制
DISABLE_SETCOLOR = 0
DISABLE_RESETCOLOR = 0
RESETCOLOR

@ON_SETCOLOR(COLOR)
SIF DISABLE_SETCOLOR != 1
    HPR_CALL_BASE(COLOR)   ; 走向下一层/原生 OpCode.SetColor，不重入 B 自己

@ON_RESETCOLOR
SIF DISABLE_RESETCOLOR != 1
    HPR_CALL_BASE
```

覆写目标按三层渐进开放：
1. **Layer 1 — 插件扩展指令**：最底层为首个提供该扩展指令的插件，链接期直接建立每层 `baseFunctionId`，零运行期开销；
2. **Layer 2 — 游戏用户函数（`@FOO`、`#FUNCTION`/`#FUNCTIONS`）**：最底层为原游戏函数，链接期统一重写静态与动态调用分发表；
3. **Layer 3 — 白名单引擎内建指令**：覆盖值参动作原语（如 `SETCOLOR`、`RESETCOLOR`、`SETBGCOLOR`、`SETFONT`、`PRINT*`、`HTML_PRINT`、`PLAYBGM`/`PLAYSOUND`、`GCREATE`/`GDRAW*` 等）以及动态调用拦截点（如 `TRYCALLFORM`/`CALLFORM`）。

### 为什么这样设计（关键性能与语义红线）
1. **链接期按需字节码改写（保护 VM 热循环 JIT 性能）**：
   - 严禁在 VM 主分发循环的原生 opcode 分支里添加通用 `if (hasHook)` 判断——否则会直接破坏 JIT 内联并拖垮热点循环性能（`v6.0` 拆分主循环刚换来 2.1×–3.4× 提速）。
   - 正确路径是在 `PluginLinker` 链接期按需克隆受影响的 `CodeSegment` 字节码数组：没有任何插件 Hook `SETCOLOR` 时，原游戏字节码**零拷贝、零改写、零判断**；仅当某内建被 Hook 时，才将该指令改写为跳入 Hook 链顶层，并将每层内部的 `HPR_CALL_BASE` 静态绑定至下一层（直至原生实现），天然防止自身重入死循环。
2. **`TRYCALLFORM` 等动态调用采用「透明实参帧透传」**：
   - `TRYCALLFORM FUNC_{X}, arg1, arg2, REF_VAR` 可携带任意数量、任意混搭 `INT`/`STR`/`REF` 实参，并可能附带 `TRYCCALLFORM ... CATCH` 控制流；强行塞进 `@TRYCALLFORM(ARGS)` 无法承载 `INT` 与 `REF` 参数。
   - 因此调用拦截器只接收已求值的目标函数名 `TARGET_NAME`，通过无参 `HPR_CALL_BASE`（或重定向版 `HPR_CALL_BASE_AS(NEW_NAME)`）由 VM 直接把调用方原始实参帧与 `CATCH` 上下文原样透传给下层/目标函数，并隔离保护 `RESULT`/`RESULTS`。
3. **不可逾越的红线**：
   - 基础控制流（`IF`/`FOR`/`WHILE`/`GOTO`/`RETURN`）与算术/变量读写**永久禁止 Hook**，以守住字节码校验安全性、确定性与性能底线；
   - 跨目标间接递归由 VM 调用栈与每 Hook 重入深度上限兜底，超限直接抛出明确运行时错误。

---

## ADR-3：横向状态与存档命名空间 —— 将「代码身份 `id`」与「状态域 `state`」解耦

### 决策
把原本强绑定于单一 `pluginId` 的身份和持久化命名空间拆为两个正交属性：
- **`id`（代码身份，唯一且绑定作者签名）**：负责签名归属、依赖与加载顺序、函数命名隔离（`id!FUNC`）及函数内私有静态变量（`LOCAL@id!FUNC`）。**任何替代或补丁插件都不应冒用原插件的 `id`**。
- **`state`（状态与存档域，可选，缺省等于 `id`）**：负责 ERH/文件级全局 `#DIM`/`#DIMS`（含 `SAVEDATA`）以及插件隔离对象（画布 `GCREATE`、精灵、Map、XML、DataTable）的归属前缀 `state!VAR`。

配套硬规则：
- **默认零冲突**：不填 `state` 时自动按 `id!` 严格隔离，与 `v6.0` 现状完全一致；
- **同 `state` 链接期强校验**：多个启用的插件声明同一 `state` 时，同名全局变量须类型、维度与 `SAVEDATA` 标志一致，链接期直接映射到同一个内存槽位（零拷贝共享）；任何不一致都在链接期显式报错拒绝；
- **同 `state` 豁免 `group` 互斥**：同 `state` 的补丁插件 B 局部覆写基座 A 的某个 `group` 成员时不会造成状态分裂，予以放行；跨 `state` 的陌生插件仍受 `group` 原子性保护；
- **跨状态域显式审计**：只要 `state != id`，`BindingReport` 显式产出 `CrossStateAccess(pluginId -> stateId)`。同作者公钥签发的套件可平滑放行；跨作者同时启用共享状态时宿主需显式提示授权；替换已卸载/已吊销插件时提示“将承接原状态域存档”；
- **不兼容存档的 *let it crash* 原则**：替换不同实现插件后，兼容变量自动衔接，字段/语义不兼容则允许按运行时错误自然暴露，绝不强行做脆弱猜想或污染主游戏 `.heb` 与游戏本体变量。

### 为什么这样设计（备选方案对比）

| 方案 | 优点 | 致命缺陷 |
| :--- | :--- | :--- |
| 纯 `pluginId` 隔离（`v6.0` 现状） | 无关插件永不撞名 | ① A 投毒换干净替代品 C 后，原插件存档项全部丢失；② B 只想覆写 A 的 1 个指令时完全读不到 A 的状态 |
| 所有插件共用单一全局域 | 插件间随意互通 | 常见变量名（`COUNT`/`MODE`/`DATA`）和画布 ID 大面积冲突，退回魔改地狱 |
| `private` / `public` 修饰符 | 看似教科书级封装 | 无法应对现实社区：A 作者未提前把内部变量标 `public`、或 A 弃坑/投毒后，B/C 依然无法读取与接管 |
| **`id` + 可选 `state` 域（采纳）** | 兼顾默认严格隔离、生态契约协作（如 `"lighting.v1"`）、补丁局部覆写与去毒无缝接盘，且内核改动极小 | 需配合 `CrossStateAccess` 权限提示防止恶意插件静默蹭读他人状态（已纳入安全护栏） |

> 补充：`.heb` 的 `GameFingerprint` 仅对游戏自身字节码计算；`.hss` 即时存档仅当调用栈恰好暂停在某个插件函数内部时才严格要求对应插件指纹匹配，普通游戏 `INPUT` 处保存的 `.hss` 已天然支持直接热换兼容插件。

---

## ADR-4：插件真实性溯源与防篡改 —— 公开离线验签原语 + 独立私有签发仓库

### 决策
- **安全定位明确为「真实作者溯源 + 整包防篡改 + 投毒应急吊销」**，而不是徒劳的本地反逆向 DRM（本地字节码可被读取在技术上不可避免；`.hpx` 仅携带 `plugin.json` + 预编译 `plugin.heb`，本身已不含 ERB 源码）。
- **密码学直接复用内核现成的 `.hep` v2 / `HepPqcSigner`（FIPS 204 `ML-DSA-87` + 整包 `SHA-512`）**：
  - 零新增第三方加密依赖，原生支持 Windows / Linux / macOS / Android / iOS / 浏览器 WASM 离线验签；
  - 签名覆盖整个 `.hpx` 归档（含 `plugin.json` 原文与 `plugin.heb` 全部字节），`id`/`author`/`version`/`instructions`/代码任意 1 bit 被改动均会验签失败。
- **仓库物理硬隔离（公开仓 vs 独立私有仓）**：

| 仓库边界 | 职责范围 | 严禁包含的内容 |
| :--- | :--- | :--- |
| **公开仓 `Hypera.Core`** | `.hpx` 写入透传可选 `ML-DSA-87` 签名参数；读取暴露只读 `SignatureInfo`（算法、`KeyId`、整包 `SHA-512`）与离线 `VerifySignature(publicKey)` 纯方法 | 任何私钥、平台根公钥、服务端 URL、作者库格式或签发/鉴权业务逻辑 |
| **公开仓 `Hypera`** | 中立抽象接口（`IPluginTrustProvider`）、5 态信任分级展示、以及全宿主可覆写的默认信任客户端（`PluginTrustClient`，默认对接 `https://era.duels.link/plugin-trust`，仅内嵌公开根公钥与签发基线文档，支持 `HYPERA_TRUST_URL` 切换自建或 `off` 离线模式） | 任何私钥、内部风控策略、私有签发 API 实现 |
| **独立私有仓库（`Hypera.PluginCenter`）** | 注册作者账号体系、命名空间绑定与防抢注（`author -> namespacePrefix`）、分区 AES-256-GCM 加密私钥托管与轮换（`root/` 与 `authors/` 物理隔离）、提交审校签发、SHA-512 哈希链审计日志、DSSE 信任文档发布与静态缓存兜底（线上服务部署于 `https://era.duels.link/plugin-trust`） | — |

### 为什么这样设计
- `Hypera` 与 `Hypera.Core` 为公开仓库，将私钥托管、作者鉴权、审核风控与吊销运维完全隔离至独立私有仓库，可最大限度压缩攻击面与信息泄露风险；
- 符合密码学 **Kerckhoffs 原则**：验签格式与算法公开透明可审计，信任根与签发权严格闭环托管；
- 一旦发现某注册插件被投毒，私有信任中心只需将其 `KeyId` 或包 `SHA-512` 加入吊销列表，玩家客户端即可离线/弱网拦截并一键切换其他兼容插件，**无需重编译游戏**。

---

## ADR-5：免声明兼容（`DeclarePluginInstructions`）与增量编译缓存（`CompileCache`）

### 决策（已随 `v6.0` 落地）
1. **免声明兼容（`HyperaGameLoadOptions.DeclarePluginInstructions`）**：
   - 允许宿主将已启用插件的指令自动提供给从源码编译的老游戏，无需手工修改魔改引擎老游戏的 ERH 文件；
   - 优先级红线：引擎内建指令/函数 > 游戏自有函数/变量/宏 > 插件提供指令；
   - `ErbProjectCompiler.NamedByTheGame` 在预过滤游戏引用的插件指令时，严格按**完整标识符边界**匹配并跳过注释行，确保无关插件绝不因注释或字符串子串碰撞（如 `FLASH` 撞上 `"FLASHLIGHT"`）而被写入 `EXTI` 污染 `.heb` 指纹。
2. **双层内容寻址编译缓存（`ICompileCache` / `DirectoryCompileCache`）**：
   - 通过只读 `Recorder` VFS 录制 `ConfigLoader`、`CsvGameDataLoader` 与 `ErbProjectCompiler` 的全部文件询问（存在性、枚举、文本/字节 SHA-256），把引擎 `ModuleVersionId`、运行时/架构、语言、`CompilerOptions`、`BytecodeReadOptions`、`IsDebugMode` 和 `ProvidedInstructions` 全部纳入缓存键；
   - 缓存条目带 `SHA-256` 完整性信封、有界计数校验与 `.heb` 显式长度界限校验；损坏或读写失败静默回退重编，绝不阻断游戏启动；
   - 在 `Hypera.Standalone` 打开散装目录时自动启用本地用户目录编译缓存（实测 `ERAOCG2` 冷启动 17.0s → 热启动 2.0s，提速 **8.36×**，`.hss`/`.hrp`/诊断 100% 一致）。

---

## 版本归属矩阵

| 能力项 | 归属版本 | 当前状态 |
| :--- | :--- | :--- |
| `.heb` v5 最终扩展格式、`HPR_*` 原语、`.hpx` 隔离插件底座、`IGlyphRasterizer`、性能提速 | `v6.0.0` | **已交付** |
| `CompileCache`（含 `Standalone` 散装目录接入）、`DeclarePluginInstructions`（含标识符边界修正） | `v6.0.0` | **已交付** |
| 插件关系（`requires`/`after`/`replaces`）、客户端双冲突策略（`Override`/`Refuse`）与规范 `Packages` 解析顺序 | `v6.1` | **已交付** |
| `id` 与 `state` 解耦（含共享槽位强校验、`CrossStateAccess` 与 `ForeignIds` 审计） | `v6.1` | **已交付** |
| 公开仓 `.hpx` `ML-DSA-87` 签名读写、离线验签与 DSSE `PluginTrustBundle`（对接独立私有签发仓契约） | `v6.1` | **已交付** |
| 扩展指令 / 游戏用户函数 / `#EVENT` / 白名单内建洋葱覆写链 + `HPR_CALL_BASE` / `HPR_CALL_BASE_AS` 透明透传 | `v6.1` | **已交付** |
| 全宿主（CLI / Packager / Standalone / Platform / Server / Web.UI / MAUI / WASM / Libretro / MCP）插件闭环与浏览器 `OffscreenCanvas` `IGlyphRasterizer` | `v6.1` | **已交付** |
| 独立私有签发信任中心（`Hypera.PluginCenter` 部署于 `https://era.duels.link/plugin-trust`）与全宿主默认 `PluginTrustClient`（`If-None-Match`/304、防回滚标记、单调时钟、按需拉取公钥） | `v6.1` | **已交付** |
| 无栈异步 VM（`WaitingAsync` / `HPR_TASK_*` / `HPR_HTTP_*` / `HPR_WS_SEND` / `HPR_STORE_*` / `HPR_CFG_*` / `HPR_PRINT_STREAM` / `HPR_AUDIO_PLAY`）与 Capability 沙盒 | `v6.1` | **已交付** |
