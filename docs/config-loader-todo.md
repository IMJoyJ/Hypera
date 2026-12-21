# ConfigLoader 与上游 Emuera 配置项对齐 TODO（v4.x 已收口）

> **收口状态**：已完成（`v4.x` / `Hypera.Core` `30e8c81`，`ConfigCode` 共 **125** 项）
> **对照基线**：
> - 上游原版 `Emuera 1824+v11`（`ConfigCode.cs` / `ConfigData.cs`，93 项）
> - 现代官方 `Emuera.NET 1824+v22+EMv18+EEv52fix`（内嵌 `Emuera.dll` 123 项 `ConfigCode` 逐项二进制元数据分析 + `JSONConfigData` 3 项）
> - 74 个真实社区游戏仓库三层配置扫描（`csv/_default.config` → `emuera.config` → `csv/_fixed.config` + `setting.json`）
>
> **目标原则**：Hypera 定位为官方 Emuera（含 EM+EE）的超集；除单仓私有魔改 fork 外，凡官方支持的配置键、官方英文/日文输出标签及影响运行/编译行为的配置项均完整支持，并保持 `GETCONFIG` / `GETCONFIGS` 语义一致，同时在 `v4.x` 保持 `.heb` v4 二进制格式 100% 兼容。

---

## P0｜缺失且直接影响官方运行时行为的配置项（已完成）

- [x] **`ConfigCode.ValidExtension`（官方 EM+EE）**
  - 已在 `ConfigModels.cs`、`ConfigLoader.cs`、`CompileTimeConstantFolder`、`EmueraEngine.Builtins.cs` 完整落地：
    - 日文规范键：`LOADTEXTとSAVETEXTで使える拡張子`
    - 英文输出键：`Valid extensions for LOADTEXT and SAVETEXT`
    - 简体中文别名：`LOADTEXT与SAVETEXT可用扩展名`
  - 支持逗号分隔解析、大小写与前导 `.` 归一化去重、`_default.config` → `emuera.config` → `_fixed.config` 三层级联与锁定，并在 `.config` 未显式设置时保留 `setting.json` 回退。
  - `GETCONFIGS` 在编译期常量折叠与运行期均输出与官方 `ConfigItem<T>.ValueToString` 一致的逗号拼接字符串（如 `"txt,xml"`），并已通过端到端 `SAVETEXT`/`LOADTEXT` 回归测试。

---

## P1｜官方 EM+EE `ConfigCode` 枚举与英文键名对齐（已完成）

### 1.1 官方 EM+EE 缺失枚举项（6 项全部补齐）

- [x] **`ConfigCode.RikaiColorBack`**：`ポップアップの背景色` / `Rikai弹窗背景色` / `Rikai- Back Color`（默认 `0,0,139` / `0x00008BFF`）
- [x] **`ConfigCode.RikaiColorText`**：`ポップアップの文字色` / `Rikai弹窗文字色` / `Rikai- Text Color`（默认 `255,255,255` / `0xFFFFFFFF`）
- [x] **`ConfigCode.UseImageBuffer`**：`イメージバッファを使用する`（兼容历史漏字 `イメージバッファを使用`） / `使用图像缓冲区` / `Use image buffer`（默认 `true`）
- [x] **`ConfigCode.StainDefault`**：`汚れの初期値` / `污垢初始值` / `Default Stain`（默认 `[0, 0, 2, 1, 8]`）
- [x] **`ConfigCode.ExpLvDef`**：`EXPLVの初期値` / `EXPLV初始值` / `Default EXPLV`（默认 `[0, 1, 4, 20, 50, 200]`）
- [x] **`ConfigCode.PalamLvDef`**：`PALAMLVの初期値` / `PALAMLV初始值` / `Default PALAMLV`（默认 `[0, 100, 500, 3000, 10000, 30000, 60000, 100000, 150000, 250000]`）
  - 以上三项 `_Replace.csv` 同源数组同时支持 `/`（上游规范）与 `,` 分隔解析；`_Replace.csv` 与 `ConfigLoader` 键名对齐，编译期与运行期 `GETCONFIGS` 统一返回权威 `ReplaceConfiguration` 值的 `/` 拼接格式。

### 1.2 官方英文输出键名全量核对与修正（已完成）

- [x] 对 `Emuera.dll` 全部 123 项 `ConfigData.setDefault` 条目完成逐项自动化比对，确认全部日文键与英文输出键 100% 吻合。
- [x] **`ConfigCode.LogColor`**：补充 `"History log color"`（保留 `"History text color"` 兼容别名）。
- [x] **`ConfigCode.PluginAvailableWarn`**：补充 `"Plugin available warning"`（保留 `"If available pllugins, Show warning"` 与 `"If available plugins, Show warning"` 兼容别名）。
- [x] 历史拼写差异（`ChangeMasterNameIfDebug`、`CheckDuplicateIdentifier`）保持双拼写兼容。

---

## P2｜原版历史项（`1824+v11`）与社区中文别名补全（已完成）

### 2.1 原版 `Emuera 1824+v11` 历史配置项

- [x] **`ConfigCode.SystemSaveInUTF8`**：已纳入 `ConfigCode` 枚举（默认 `true`，对齐现代 UTF-8 文本存档语义并忠实保留 `RawValues` / `GETCONFIG` 查询），登记 `セーブデータをUTF-8で保存する`、`以UTF-8格式保存存档`、`Use UTF-8 for save data`、`Save data in UTF-8`。
- [x] **`ReduceFormattedStringOnLoad` / `ForbidOneCodeVariable`**：经核查属于 `1824+v11` 已注释废弃的历史残留（语料命中仅 1 仓 / 0 仓），明确作为历史废弃忽略项不污染枚举。

### 2.2 简体中文别名补全

- [x] 已为 `ConfigLoader.cs` 中其余全部缺失简体中文别名的 `ConfigCode` 补齐规范简体中文别名，并同步至 `docs/upstream-catalog.md` §4.1。
- [x] **汉化版歧义/私有扩展评估结论**：
  - `展开FORM中的三连记号`：在缺乏对应汉化版源码极性实证前不盲目绑定别名，避免反转 `SystemIgnoreTripleSymbol` 语义。
  - 社区多语/翻译器私有扩展（`ファイルエンコーディング`、`アーカイブを中国語形式で保存する`、`読み込まれたトランスレータ`）保持排除在标准配置之外，后续留给插件配置体系。

---

## P3｜已解析进 `RawValues` 的引擎与宿主行为接线核查（已收口）

### 3.1 已接线并验证的高相关项

- [x] **`ForbidUpdateCheck`**：`VmBuiltinExecutor` 中 `UPDATECHECK` 已接线（返回 `4` vs `3`），由 `RuntimeBuiltinCompletenessTests` 覆盖。
- [x] **`FunctionNotCalledWarning`**：已接入 `CompilerOptions` 与 `ErbProjectCompiler` 可达性分析（支持 `IGNORE` / `DISPLAY` / `ONCE` / `LATER`，发出带三语本地化模板的 `ERA1707` 警告）。
- [x] **`WarnBackCompatibility`**：已接入 `CompilerOptions` 与赋值编译器（控制 `==` 赋值等 eramaker 兼容告警 `ERA1555`）。
- [x] **`DisplayWarningLevel`**：已接入 `CompilerOptions` 与 `ErbProjectCompiler`（等级 `0` – `2` 保留警告，`>= 3` 过滤 `DiagnosticSeverity.Warning` 仅留错误）。
- [x] **`CompatiDRAWLINE`**：经反查 `Emuera.dll` 实证，现代官方 Emuera 已固定独立行换行输出且不再在 `Config.SetConfig` 中分支读取该键；Hypera 保持现代独立行行为并在 `RawValues` 中保留供 `GETCONFIG` 查询。
- [x] **Standalone 宿主已接线项**：`UseMenu`、`SetWindowPos`、`WindowPosX`、`WindowPosY`、`EmueraIcon` 与 `EmueraLang`（当用户 `config.json` 未显式设置 `uiLanguage` 时自动回退到受支持的 `ja`/`en`/`zh-CN`）。

### 3.2 明确归档为平台不适用 / `RawValues` 保留项（不再挂起 TODO）

- [x] `SizableWindow` / `WindowMaximixed` / `Ctrl_Z_Enabled`：Hypera 桌面端采用等比 Letterbox 逻辑视口与 `config.json` 持久化窗口/Undo 偏好（默认首次最大化且开启回合撤销），不让旧版游戏配置降级现代窗口缩放与 Undo 体验；值保留在 `RawValues` 供 `GETCONFIG` 查询。
- [x] `FPS` / `SkipFrame` / `AllowMultipleInstances` / `UseKeyMacro` / `EnglishConfigOutput` / `DisplayReport` / `ChangeMasterNameIfDebug` / `PluginAvailableWarn`：与 Hypera 无栈事件驱动渲染、多实例隔离与现代诊断管道架构模型不同，保留于 `RawValues` 兼容读取。
- [x] 桌面旧式辅助特性：`TextEditor` / `EditorType` / `EditorArgument`、`CB*` 剪贴板自动推送（14 项）、`Rikai*` 外挂词典弹窗（5 项）、`Debug*` 旧式 WinForms 调试窗坐标（7 项）均保留在 `RawValues` 供 `GETCONFIG`/`GETCONFIGS` 精确返回，不硬编码进跨平台内核（按需由未来 `v6.1` 原生插件体系承载）。

---

## 附：非官方 / 单仓私有魔改 Fork 配置项（明确排除在标准默认行为之外）

| 来源分支 | 观察到的配置键 / 文件 | 备注 |
| --- | --- | --- |
| `emuera.skia.snake` | `SKIASHARP IMAGE QUALITY`、`SKIASHARP FONT HINTING`、`SKIASHARP FONT EDGING`、`RENDERING BACKEND`、`USELAZYLOADING`、`DISABLE BEFORE_ERROR/THROW EVENTS`；`setting.json` 的 `RenderingBackend`；`reraconfig.toml` | Hypera 通过显式隔离开关 `--skia-real` 支持实数档案，不静默放宽标准 ERA 词法/类型规则。 |
| 单仓自定义渲染分支（例：SumireTeru） | `画面エフェクト機能の画面更新間隔`、`画像固定表示のグループ数`、`SHOPのアイテム時専用のPRINTCの文字数`、`フォント縁取り色`、`Anchor- Path to a custom window icon (PNG)` | 非官方私有扩展，后续归入 `v6.1` 原生插件配置体系。 |
| 源配置字符损坏 | `関数?属性については大文字小文字を無視しない` | 原文件 `・` 损坏为 `?`，属游戏文件编码瑕疵，引擎不做模糊匹配。 |

---

## 同步更新清单（全部完成）

- [x] `docs/upstream-catalog.md` §4.1 已同步补齐全部 **125** 项 `ConfigCode` 与日/中/英别名。
- [x] `Hypera.Core` 修改已在独立仓库 `D:\Git\Hypera.Core` 完成测试并推送，主仓 `extern/Hypera.Core` 指针已同步更新。
