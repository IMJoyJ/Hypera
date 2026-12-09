# ConfigLoader 与上游 Emuera 配置项对齐 TODO

> **基线版本**：Hypera / `Hypera.Core` `v3.2.0`（`ConfigCode` 当前 117 项）  
> **对照基线**：
> - 上游原版 `Emuera 1824+v11`（`ConfigCode.cs` / `ConfigData.cs`，93 项）
> - 现代官方 `Emuera.NET 1824+v22+EMv18+EEv52fix`（`Emuera.dll`，123 项 `ConfigCode` + `JSONConfigData` 3 项）
> - 74 个真实社区游戏仓库三层配置扫描（`csv/_default.config` → `emuera.config` → `csv/_fixed.config` + `setting.json`）
>
> **目标原则**：Hypera 定位为官方 Emuera（含 EM+EE）的超集；除单仓私有魔改 fork 外，凡官方支持的配置键、官方英文/日文输出标签及影响运行/编译行为的配置项均应完整支持，并保持 `GETCONFIG` / `GETCONFIGS` 语义一致。

---

## P0｜缺失且直接影响官方运行时行为的配置项

- [ ] **`ConfigCode.ValidExtension`（官方 EM+EE）**
  - **日文规范键**：`LOADTEXTとSAVETEXTで使える拡張子`
  - **英文输出键**：`Valid extensions for LOADTEXT and SAVETEXT`
  - **建议中文别名**：`LOADTEXT与SAVETEXT可用扩展名`
  - **类型 / 默认值**：`string[]`（逗号分隔，去空白与前导 `.`），默认 `["txt"]`
  - **现状问题**：官方 EM+EE 的 `JSONConfigData`（`setting.json`）仅包含 `UseButtonFocusBackgroundColor`、`UseNewRandom`、`UseScopedVariableInstruction` 三项，`ValidExtension` 实际存在于 `.config` 文件中。`ConfigLoader.cs` 当前仅从 `setting.json` 读取 `ValidExtension` / `ValidExtensions`，导致 12+ 仓库在 `_default.config` / `emuera.config` / `_fixed.config` 中声明的 `txt,xml`、`txt,csv,xml` 等扩展名被静默忽略，运行时 `LOADTEXT` / `SAVETEXT` 被误拒。
  - **改造点**：
    1. `ConfigModels.cs` 新增 `ConfigCode.ValidExtension`。
    2. `ConfigLoader.cs` 在 `CreateDefaultValues`、`TryParseValue`、`BuildKeyMap` 注册并支持逗号分隔列表解析，遵守 `_default.config` → `emuera.config` → `_fixed.config` 三层级联与锁定（`setting.json` 保留兼容回退）。
    3. `BuildRuntimeOptions` 将解析结果写入 `RuntimeOptions.ValidExtensions`。
    4. 核对 `GETCONFIGS("LOADTEXTとSAVETEXTで使える拡張子")` 返回逗号拼接字符串。
  - **验收测试**：单元测试覆盖三层覆盖、`_fixed.config` 锁定、日/英键名、`setting.json` 回退、大小写与前导点归一化。

---

## P1｜官方 EM+EE `ConfigCode` 枚举与英文键名对齐

### 1.1 官方 EM+EE 存在但 `Hypera.Core` `ConfigCode` 缺失的枚举项（6 项）

- [ ] **`ConfigCode.RikaiColorBack`**
  - 日文键：`ポップアップの背景色` ｜ 英文键：`Rikai- Back Color` ｜ 类型：Color（`uint` RGBA） ｜ 默认：`0,0,139`（`0x00008BFF`）
  - 实测命中：6 仓日文配置 + 1 仓英文配置。
- [ ] **`ConfigCode.RikaiColorText`**
  - 日文键：`ポップアップの文字色` ｜ 英文键：`Rikai- Text Color` ｜ 类型：Color（`uint` RGBA） ｜ 默认：`255,255,255`（`0xFFFFFFFF`）
  - 实测命中：6 仓日文配置 + 1 仓英文配置。
- [ ] **`ConfigCode.UseImageBuffer`**
  - 日文键：`イメージバッファを使用する`（兼容历史漏字写法 `イメージバッファを使用`） ｜ 英文键：`Use image buffer`（核对官方英文输出后补齐） ｜ 类型：`bool` ｜ 默认：`true`（以原版 `1824+v11` / EM+EE 为准）
  - 实测命中：12 仓（+1 仓漏字写法）。Skia 后端可作为保留兼容项存储于 `RawValues` 以供 `GETCONFIG` 查询。
- [ ] **`ConfigCode.StainDefault`**（`_Replace.csv` 同源）
  - 日文键：`汚れの初期値` ｜ 英文键：`Default Stain` ｜ 类型：`long[]` ｜ 默认：`[0, 0, 2, 1, 8]`
- [ ] **`ConfigCode.ExpLvDef`**（`_Replace.csv` 同源）
  - 日文键：`EXPLVの初期値` ｜ 英文键：`Default EXPLV` ｜ 类型：`long[]` ｜ 默认：`[0, 1, 4, 20, 50, 200]`
- [ ] **`ConfigCode.PalamLvDef`**（`_Replace.csv` 同源）
  - 日文键：`PALAMLVの初期値` ｜ 英文键：`Default PALAMLV` ｜ 类型：`long[]` ｜ 默认：`[0, 100, 500, 3000, 10000, 30000, 60000, 100000, 150000, 250000]`
  - **说明**：`StainDefault` / `ExpLvDef` / `PalamLvDef` 当前已在 `_Replace.csv` 路径写入 `ReplaceConfiguration`，但缺失 `ConfigCode` 枚举与 `ConfigLoader` 键映射，无法通过 `ConfigLoader.TryResolveKey` / `GETCONFIGS` 统一查询；需同时核对 `_Replace.csv` 与 `.config` 的优先级及 `GETCONFIGS` 输出格式。

### 1.2 官方英文输出键名修正（保留旧别名防回归）

- [ ] **`ConfigCode.LogColor`**：补充 `"History log color"`（`Emuera.NET 1824+v22+EMv18+EEv52fix` 官方实证英文键）；当前 `ConfigLoader.cs` 仅登记了 `"History text color"`。
- [ ] **`ConfigCode.PluginAvailableWarn`**：补充 `"Plugin available warning"`（当前仅登记了 `"If available pllugins, Show warning"` 与 `"If available plugins, Show warning"`；注：该枚举为 EE/插件分支扩展，不在 `v22+EMv18+EEv52fix` 主枚举中）。
- [ ] **上游历史拼写差异核查**：
  - `ChangeMasterNameIfDebug`：官方 `Emuera.dll` 仍为 `"Change MASTER mame in debug"`，Hypera 已同时登记 `mame` 与 `name`（保持）。
  - `CheckDuplicateIdentifier`：官方 `Emuera.dll` 仍为 `"Check duplicate ERD identifier and private variablea"`，Hypera 已同时登记 `variablea` 与 `variables`（保持）。
  - 其余 117 项建议一次性对照 `Emuera.dll` 英文输出表做自动化回归核对，避免再出现类似 `LogColor` 的单词偏差。

---

## P2｜原版历史项（`1824+v11`）与社区中文别名补全

### 2.1 原版 `Emuera 1824+v11` 历史配置项

- [ ] **`ConfigCode.SystemSaveInUTF8`**
  - 日文键：`セーブデータをUTF-8で保存する` ｜ 中文常见别名：`以UTF-8格式保存存档` ｜ 类型：`bool`
  - 实测命中：**62 仓日文 + 4 仓中文 = 66 仓**（全语料最高频未识别键）。现代 EM+EE 已移除/默认 UTF-8，但为兼容旧版配置解析、`GETCONFIG` 查询与文本存档编码语义，建议补入枚举或兼容映射并明确记录行为。
- [ ] **`ReduceFormattedStringOnLoad`**（`1824+v11` `ConfigData.cs` 残留、`ConfigCode.cs` 已注释）
  - 日文键：`ロード時にFORM文字列を解析する` ｜ 实测命中：1 仓。评估是否作为只读兼容/忽略项登记。
- [ ] **`ForbidOneCodeVariable`**（`1824+v11` `ConfigData.cs` 残留、`ConfigCode.cs` 已注释）
  - 日文键：`一文字変数の使用を禁止する` ｜ 实测命中：0 仓。仅记录为历史废弃项。

### 2.2 简体中文别名补全

- [ ] `ConfigLoader.cs` 中当前有 **29** 项 `ConfigCode` 缺少简体中文别名（仅注册了日文+英文，含 `AllowLongInputByMouse`、`ForbidUpdateCheck`、`UseERD`、`VarsizeDimConfig`、`ReplaceContinuationBR`、`EnglishConfigOutput`、`EmueraLang`、`EmueraIcon`、`CB*` ×14、`Rikai*` ×3、`Ctrl_Z_Enabled`、`DrawLineString`、`BarChar1`、`BarChar2`），对照主流汉化版 Emuera `emuera.config` 逐项核实补充。
- [ ] **汉化版 `emuera.config` 歧义/扩展键评估**：
  - `展开FORM中的三连记号`（3 仓命中，值均为 `NO`）：系旧汉化版对 `FORM中の三連記号を展開しない`（`SystemIgnoreTripleSymbol`）漏译“不”字的历史键名。**注意语义极性核查**：需核对对应汉化版 Emuera 源码，确认 `YES`/`NO` 是直接绑定 `SystemIgnoreTripleSymbol` 还是取反后再决定是否添加别名。
  - `全部以UTF-8编码读入文件` / `全部以UTF-8编码输出文件`（3 仓命中，汉化版 Emuera 文件编码扩展）：评估是否映射至 VFS 编码探测提示。
  - `ファイルエンコーディング`（8 仓，`AUTO_SHIFTJIS`）、`アーカイブを中国語形式で保存する`（9 仓）、`読み込まれたトランスレータ`（8 仓）：社区多语/翻译器分支扩展，按需评估是否记录为无副作用兼容键。

---

## P3｜已解析进 `RawValues` 但尚未接线到引擎/宿主行为的 `ConfigCode`

当前 `ConfigLoader` 有 **48 项**非 `_Replace.csv` 的官方 `ConfigCode` 已解析存入 `ConfigLoadResult.RawValues`（`GETCONFIG` / `GETCONFIGS` 已通过 `RawValues` 兜底返回），但未接线到 `CompilerOptions` / `RuntimeOptions` 或宿主行为。按实际影响分级：

- [ ] **高相关（脚本/编译/运行行为）**
  - `CompatiDRAWLINE`（`DRAWLINE` 是否始终在新行绘制）
  - `DisplayWarningLevel`（最低警告显示等级）
  - `FunctionNotCalledWarning`（未调用函数警告处理）
  - `WarnBackCompatibility`（eramaker 兼容性警告开关）
  - `ForbidUpdateCheck`（禁用 `UPDATECHECK`）
  - `Ctrl_Z_Enabled`（与现有 Undo 步数/开关偏好联动）
- [ ] **中相关（宿主窗口/渲染/输入/本地化）**
  - `FPS`、`SkipFrame`
  - `SizableWindow`、`SetWindowPos`、`WindowPosX`、`WindowPosY`、`WindowMaximixed`
  - `AllowMultipleInstances`、`UseKeyMacro`
  - `EmueraLang`、`EmueraIcon`、`EnglishConfigOutput`
  - `DisplayReport`、`ChangeMasterNameIfDebug`、`PluginAvailableWarn`
- [ ] **低相关 / 桌面辅助特性（按平台能力决定）**
  - `TextEditor`、`EditorType`、`EditorArgument`
  - `CB*` 剪贴板自动复制系列（14 项：`CBUseClipboard` ~ `CBMinTimer`）
  - `Rikai*` 弹窗词典系列（3 项 + P1 新增 2 项颜色）
  - `Debug*` 调试窗口系列（7 项：`DebugShowWindow` ~ `DebugWindowPosY`）

---

## 附：非官方 / 单仓私有魔改 Fork 配置项（明确排除在标准默认行为之外）

以下配置项不属于官方 Emuera / EM+EE 规范，仅作档案记录，**不**在标准 `ConfigLoader` 中默认开启对应魔改语义：

| 来源分支 | 观察到的配置键 / 文件 | 备注 |
| --- | --- | --- |
| `emuera.skia.snake` | `SKIASHARP IMAGE QUALITY`、`SKIASHARP FONT HINTING`、`SKIASHARP FONT EDGING`、`RENDERING BACKEND`、`USELAZYLOADING`、`DISABLE BEFORE_ERROR/THROW EVENTS`；`setting.json` 的 `RenderingBackend`；`reraconfig.toml`（`profile = "emuera.skia.snake"`） | 当前 Hypera 已通过隔离档案 `--skia-real`（`CompilerOptions.SkiaRealNumericProfile`）显式支持实数与二参 `EXISTVAR`；后续可考虑在 CLI/Packager 检测到 Skia 特征键时**提示**用户（而非静默放宽标准 ERA 词法/类型规则）。 |
| 单仓自定义渲染分支（例：SumireTeru） | `画面エフェクト機能の画面更新間隔`、`画像固定表示のグループ数`、`SHOPのアイテム時専用のPRINTCの文字数`、`フォント縁取り色`、`Anchor- Path to a custom window icon (PNG)` | 非官方私有扩展，后续若需支持应归入插件/扩展配置体系。 |
| 源配置字符损坏 | `関数?属性については大文字小文字を無視しない` | 原文件 `・` 损坏为 `?`，属游戏文件编码瑕疵，引擎不做模糊匹配。 |

---

## 同步更新清单（实施 P0/P1 时一并完成）

- [ ] `docs/upstream-catalog.md` §4.1 同步补充缺失项与修正后的 `ConfigCode` 总数（当前注释写 113 项，实际 `ConfigModels.cs` 为 117 项，补齐 EM+EE 后应为 124 项，含 `PluginAvailableWarn`）。
- [ ] `Hypera.Core` 修改须在独立仓库完成后按 submodule 流程更新 `extern/Hypera.Core` 指针。
