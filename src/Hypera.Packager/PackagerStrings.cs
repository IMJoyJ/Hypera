using System.Globalization;

namespace Hypera.Packager;

/// <summary>
/// Built-in UI localization dictionary for <see cref="Hypera.Packager"/>.
/// Default language is Japanese (<c>ja</c>), with live switching to Simplified Chinese (<c>zh-CN</c>) and English (<c>en</c>).
/// </summary>
public static class PackagerStrings
{
    public const string DefaultLanguage = "ja";

    public static readonly IReadOnlyList<(string Code, string DisplayName)> SupportedLanguages =
    [
        ("ja", "日本語"),
        ("zh-CN", "简体中文"),
        ("en", "English"),
    ];

    private static readonly Dictionary<string, Dictionary<string, string>> Packs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ja"] = new(StringComparer.Ordinal)
        {
            ["WindowTitle"] = "Hypera HEP パッケージャ",
            ["AppTitle"] = "Hypera HEP パッケージャ",
            ["AppSubtitle"] = "Emuera / ERB プロジェクトを厳格コンパイルし、単一 .hep アーカイブへパッケージングします",
            ["LanguageLabel"] = "表示言語:",

            ["DropZoneTitle"] = "ゲームフォルダをここにドラッグ＆ドロップ",
            ["DropZoneSubtitle"] = "フォルダをウィンドウ内へドロップするか、Hypera.Packager.exe アイコンへ直接ドロップすると自動パックを実行します",
            ["DropZoneActive"] = "ドロップしてゲームフォルダを設定します...",

            ["SourceDirLabel"] = "ゲームフォルダ",
            ["SourceDirTooltip"] = "CSV / ERB / ERH / リソースを含む Emuera ゲームのルートディレクトリ",
            ["OutputPathLabel"] = "出力 .hep ファイル",
            ["OutputPathTooltip"] = "生成される .hep パッケージの保存先パス",
            ["BrowseButton"] = "参照...",
            ["BrowseButtonTooltip"] = "ゲームフォルダを選択します",
            ["SaveAsButton"] = "保存先...",
            ["SaveAsButtonTooltip"] = "出力 .hep ファイルの保存先を指定します",

            ["OptionsTitle"] = "パッケージ設定",
            ["CompiledOnlyLabel"] = "コンパイル済み配布モード（ERB/ERH/sav/実行ファイルを除外）",
            ["CompiledOnlyTooltip"] = "有効にすると ERB/ERH ソースコード、sav フォルダ、*.exe/*.dll/*.pdb 等を除外し、コンパイル済み game.heb と必要リソースのみを同梱します",
            ["CompressLabel"] = "Zstd 圧縮を有効化",
            ["CompressTooltip"] = "パッケージ内の各エントリを Zstd 圧縮し、アーカイブサイズを削減します",
            ["IncludeDotDirsLabel"] = "ドット始まりフォルダを含める (.git/.vscode 等)",
            ["IncludeDotDirsTooltip"] = "既定では .git / .hg / .svn / .github / .vs / .vscode などの隠し・VCS フォルダを除外します。ゲーム資産がドット始まりフォルダ内にある場合のみ有効にしてください",
            ["IncludePluginsLabel"] = "同梱プラグインを .hpx としてパック (plugins/)",
            ["IncludePluginsTooltip"] = "plugins/ 配下のネイティブプラグインフォルダを検証・コンパイルして .hpx として同梱し、既存の .hpx も検証します",
            ["RandomModeLabel"] = "乱数モード (UseNewRandom)",
            ["RandomModeTooltip"] = "setting.json の既定値に従うか、ロールバック再現性のある旧 SFMT または .NET Random を強制指定します",
            ["RandomModeFollow"] = "setting.json に従う（既定）",
            ["RandomModeOldSfmt"] = "旧 SFMT（ロールバック決定論的）",
            ["RandomModeNewRandom"] = "新 .NET Random（ロールバック時に再生成）",
            ["CompilerFollowGame"] = "ゲーム設定に従う（既定）",
            ["CompilerAuto"] = "自動（プロファイルに従う）",
            ["CompilerEnabled"] = "有効 (ON)",
            ["CompilerDisabled"] = "無効 (OFF)",
            ["OptimizationProfileLabel"] = "最適化プロファイル (OptimizationProfile)",
            ["OptimizationProfileTooltip"] = "HEB v5 バイトコードの最適化レベルを選択します（Debug - Unoptimized: 無最適化 O0、Debug - Optimized: 最適化＋行番号ソースマップ付き、Release: 最適化＋行番号ソースマップ省略）",
            ["OptimizationProfileDebugUnoptimized"] = "Debug - Unoptimized (O0)",
            ["OptimizationProfileDebugOptimized"] = "Debug - Optimized（既定）",
            ["OptimizationProfileRelease"] = "Release（行番号ソースマップなし）",
            ["ReduceArgOnLoadLabel"] = "ロード時引数解析 (ReduceArgumentOnLoad)",
            ["ReduceArgOnLoadTooltip"] = "emuera.config の「ロード時に引数を解析する」を上書きします（既定: NO = 非強制命令の引数エラーを実行時に遅延）",
            ["ReduceArgOnLoadNo"] = "NO（非強制命令の引数エラーを実行時に遅延）",
            ["ReduceArgOnLoadOnce"] = "ONCE（ビルド時に引数を解析）",
            ["ReduceArgOnLoadYes"] = "YES（ロード時に全引数を解析）",
            ["FunctionNotFoundLabel"] = "未定義関数警告 (FunctionNotFoundWarning)",
            ["FunctionNotFoundTooltip"] = "存在しない関数呼び出しのコンパイル時警告レベルを上書きします（既定: IGNORE）",
            ["FunctionNotFoundIgnore"] = "IGNORE（警告なし・実行時に遅延解決）",
            ["FunctionNotFoundLater"] = "LATER（ロード後にまとめて警告）",
            ["FunctionNotFoundOnce"] = "ONCE（1回のみ警告）",
            ["FunctionNotFoundDisplay"] = "DISPLAY（呼び出し箇所ごとに警告）",
            ["SkiaRealProfileLabel"] = "Skia 実数プロファイル (SkiaRealNumericProfile)",
            ["SkiaRealProfileTooltip"] = "Skia 派生ブランチ向けの実数リテラル・Real スロット・拡張数学/EXISTVAR オーバーロードを有効にします（標準 Int64 ゲームでは OFF）",
            ["AdvancedCompilerHeader"] = "追加のコンパイル定数上書き（互換スイッチ）",
            ["AdvancedCompilerHeaderCount"] = "追加のコンパイル定数上書き（{0} 件上書き中）",
            ["ResetCompilerOverridesButton"] = "コンパイル定数をリセット",
            ["ResetCompilerOverridesTooltip"] = "すべてのコンパイル定数上書きを既定（ゲーム設定に従う）に戻します",
            ["OptCompatiErrorLineLabel"] = "解釈不能行でも続行 (CompatiErrorLine)",
            ["OptIgnoreUncalledFunctionLabel"] = "未呼出関数を無視 (IgnoreUncalledFunction)",
            ["OptAllowFunctionOverloadingLabel"] = "関数オーバーロード許可 (AllowFunctionOverloading)",
            ["OptCompatiFuncArgOptionalLabel"] = "引数の省略を許可 (CompatiFuncArgOptional)",
            ["OptCompatiFuncArgAutoConvertLabel"] = "引数の型自動変換 (CompatiFuncArgAutoConvert)",
            ["OptCompatiCallEventLabel"] = "EVENT関数のCALL許可 (CompatiCallEvent)",
            ["OptUseErdLabel"] = "ERD定義を使用 (UseERD)",
            ["OptUseScopedVarLabel"] = "VARI/VARS命令を許可 (UseScopedVariableInstruction)",
            ["OptUseButtonFocusBgLabel"] = "ボタンフォーカス背景色 (UseButtonFocusBackgroundColor)",
            ["OptIgnoreCaseLabel"] = "大文字小文字を無視 (IgnoreCase)",
            ["OptSifBlankLineLabel"] = "SIF直後の空行挙動 (SifBlankLineBehavior)",
            ["OptSifBlankLineStandard"] = "Emuera 標準",
            ["OptSifBlankLineEramaker"] = "eramaker 互換（空行で条件消費）",
            ["OptCompactInstructionsLabel"] = "コンパクト命令エンコード (CompactInstructions)",
            ["OptCompactInstructionsTooltip"] = "AoS-Compact PC 相対命令エンコードを上書きします（自動: O0 では OFF、Debug-Optimized / Release では ON）",
            ["OptStripDebugStatementsLabel"] = "デバッグ命令を除去 (StripDebugStatements)",
            ["OptStripDebugStatementsTooltip"] = "DEBUGPRINT / DEBUGCLEAR などのデバッグ出力命令をバイトコードから除去します",
            ["OptAdceElideBoundsChecksLabel"] = "ADCE 境界チェック省略 (AdceElideBoundsChecks)",
            ["OptAdceElideBoundsChecksTooltip"] = "未使用の配列読み取りおよび範囲チェックを積極的デッドコード削除で省略可能にします",
            ["OptForceDiscardDeadArgParamsLabel"] = "未使用 ARG 既定値を破棄 (ForceDiscardDeadArgParams)",
            ["OptForceDiscardDeadArgParamsTooltip"] = "参照されない省略可能 ARG パラメータの既定値初期化を破棄可能にします",
            ["ExcludesLabel"] = "追加の除外パス（セミコロン ; または改行区切り）",
            ["ExcludesTooltip"] = "追加で除外する相対パスまたはフォルダプレフィックス（例: temp/; debug/notes.txt）",
            ["ExcludesPlaceholder"] = "例: temp/; extra/debug.txt",

            ["PackButton"] = ".hep へパック開始",
            ["PackingButton"] = "パック処理中...",
            ["PackButtonTooltip"] = "スクリプトを検証・コンパイルし、.hep パッケージを生成します",
            ["OpenOutputButton"] = "出力フォルダを開く",
            ["OpenOutputButtonTooltip"] = "エクスプローラーで出力先フォルダを開きます",
            ["CopyDetailsButton"] = "詳細をコピー",
            ["CopiedButton"] = "コピーしました",
            ["CopyDetailsButtonTooltip"] = "ログとコンパイル診断の詳細をクリップボードにコピーします",
            ["SaveLogButton"] = "ログを保存...",
            ["SaveLogButtonTooltip"] = "ログと診断詳細をテキストファイルに保存します",

            ["LogHeader"] = "処理ログ / コンパイル診断詳細",
            ["StatusReady"] = "待機中：ゲームフォルダを選択またはドロップしてください。",
            ["StatusAutoStart"] = "起動引数を検出しました。自動パックを開始します...",
            ["StageLoadingConfig"] = "設定ファイル (config / setting.json) を読み込み中...",
            ["StageLoadingCsv"] = "CSV / ERD / RENAME ゲームデータを読み込み中...",
            ["StageCompiling"] = "ERH / ERB スクリプトをコンパイル検証中...",
            ["StagePackingPlugins"] = "同梱ネイティブプラグイン (.hpx) を検証・コンパイル中...",
            ["StagePacking"] = ".hep アーカイブを生成中...",
            ["StatusSuccess"] = "完了：{0} 件のエントリを '{1}' にパックしました（{2}）。",
            ["StatusCompileFailed"] = "コンパイル失敗：エラー {0} 件、警告 {1} 件。下の詳細を確認してください。",
            ["StatusError"] = "エラー：{0}",
            ["StatusCancelled"] = "処理がキャンセルされました。",
            ["LogSavedStatus"] = "ログを '{0}' に保存しました。",

            ["BrowseFolderTitle"] = "パッケージ対象のゲームフォルダを選択",
            ["SaveHepTitle"] = "出力 .hep ファイルを指定",
            ["SaveHepFilter"] = "Hypera Engine Package (*.hep)|*.hep|すべてのファイル (*.*)|*.*",
            ["SaveLogTitle"] = "ログ・診断詳細を保存",
            ["SaveLogFilter"] = "ログファイル (*.log;*.txt)|*.log;*.txt|すべてのファイル (*.*)|*.*",

            ["SummarySuccessHeader"] = "=== パック成功 ===",
            ["SummaryCompileFailedHeader"] = "=== コンパイルエラーによりパックを中止しました ===",
            ["SummaryErrorHeader"] = "=== パック処理エラー ===",
            ["SummarySource"] = "ソースフォルダ: {0}",
            ["SummaryOutput"] = "出力ファイル  : {0}",
            ["SummaryEntries"] = "収録エントリ数: {0}",
            ["SummarySize"] = "出力サイズ    : {0}",
            ["SummaryBytecode"] = "バイトコード  : game.heb ({0} 関数 / {1} 命令)",
            ["SummaryBytecodeNone"] = "バイトコード  : なし（関数 0 件）",
            ["SummaryPlugins"] = "同梱プラグイン: {0} 件 (.hpx)",
            ["SummaryWarnings"] = "警告数        : {0}",
            ["SummaryInfo"] = "情報数        : {0}",
            ["SummaryErrors"] = "エラー数      : {0}",
            ["SummaryFileCount"] = "対象ファイル数: {0}",
            ["SummaryCompilerOverrides"] = "定数上書き    : {0}",
            ["SummarySoftLimitWarningsHeader"] = "--- リソースソフト上限警告 ---",
            ["SoftLimitWarningEntrySize"] = "警告: '{0}' の非圧縮サイズ {1} が既定ソフト上限 {2} を超えています（{3}）。パックは成功しましたが、既定上限での起動時は確認ダイアログまたは --allow-large-package が必要です。",
            ["SoftLimitWarningInstructionCount"] = "警告: '{0}' の命令数 {1} が既定ソフト上限 {2} を超えています（{3}）。パックは成功しましたが、既定上限での起動時は確認ダイアログまたは --allow-large-package が必要です。",
            ["SoftLimitWarningStaticVarCount"] = "警告: '{0}' の静的変数数 {1} が既定ソフト上限 {2} を超えています（{3}）。パックは成功しましたが、既定上限での起動時は確認ダイアログまたは --allow-large-package が必要です。",
            ["SoftLimitSizeWithRatio"] = "圧縮後: {0} / 非圧縮: {1} / 展開比: {2}",
            ["SoftLimitSizeUncompressedOnly"] = "非圧縮: {0}",
            ["SummaryDiagnosticsHeader"] = "--- 診断メッセージ一覧 ---",
            ["SummaryExceptionHeader"] = "--- 例外詳細 ---",

            ["ValidationMissingSource"] = "ソースとなるゲームフォルダを指定してください。",
            ["ValidationSourceNotFound"] = "指定されたゲームフォルダが見つかりません: '{0}'",
            ["ValidationMissingOutput"] = "出力先の .hep ファイルパスを指定してください。",
            ["ValidationOutputIsDirectory"] = "出力先パスはファイルである必要がありますが、既存フォルダが指定されています: '{0}'",
        },

        ["zh-CN"] = new(StringComparer.Ordinal)
        {
            ["WindowTitle"] = "Hypera HEP 打包器",
            ["AppTitle"] = "Hypera HEP 打包器",
            ["AppSubtitle"] = "严格编译 Emuera / ERB 工程并打包为单个 .hep 归档文件",
            ["LanguageLabel"] = "界面语言:",

            ["DropZoneTitle"] = "将游戏目录拖拽到此处",
            ["DropZoneSubtitle"] = "拖入游戏文件夹到窗口任意位置，或直接拖到 Hypera.Packager.exe 图标上即可自动开始打包",
            ["DropZoneActive"] = "松开鼠标以设置游戏目录...",

            ["SourceDirLabel"] = "游戏目录",
            ["SourceDirTooltip"] = "包含 CSV / ERB / ERH / 资源文件的 Emuera 游戏根目录",
            ["OutputPathLabel"] = "输出 .hep 路径",
            ["OutputPathTooltip"] = "生成的 .hep 归档文件输出路径",
            ["BrowseButton"] = "浏览...",
            ["BrowseButtonTooltip"] = "选择游戏目录",
            ["SaveAsButton"] = "另存为...",
            ["SaveAsButtonTooltip"] = "选择输出 .hep 文件的保存位置",

            ["OptionsTitle"] = "打包选项",
            ["CompiledOnlyLabel"] = "仅分发编译产物（剥离 ERB/ERH/sav/可执行文件）",
            ["CompiledOnlyTooltip"] = "开启后将剔除 ERB/ERH 源码、sav 存档目录及 *.exe/*.dll/*.pdb 等二进制文件，仅保留编译后的 game.heb 与运行资源",
            ["CompressLabel"] = "启用 Zstd 压缩",
            ["CompressTooltip"] = "对包内条目启用 Zstd 压缩以减小 .hep 文件体积",
            ["IncludeDotDirsLabel"] = "包含点号开头目录 (.git/.vscode 等)",
            ["IncludeDotDirsTooltip"] = "默认排除 .git / .hg / .svn / .github / .vs / .vscode 等点号开头的隐藏与版本控制目录；仅当游戏资产确实位于此类目录时开启",
            ["IncludePluginsLabel"] = "打包随附插件为 .hpx (plugins/)",
            ["IncludePluginsTooltip"] = "自动校验并编译 plugins/ 下的原生插件源码目录为确定性 .hpx 文件并校验已有的 .hpx 插件",
            ["RandomModeLabel"] = "随机数模式 (UseNewRandom)",
            ["RandomModeTooltip"] = "选择遵循 setting.json 默认值，或强制使用旧版确定性 SFMT / 新版 .NET Random",
            ["RandomModeFollow"] = "遵循 setting.json（默认）",
            ["RandomModeOldSfmt"] = "旧版 SFMT（回滚确定性）",
            ["RandomModeNewRandom"] = "新版 .NET Random（回滚重新生成）",
            ["CompilerFollowGame"] = "遵循游戏配置（默认）",
            ["CompilerAuto"] = "自动（遵循优化档位）",
            ["CompilerEnabled"] = "启用 (ON)",
            ["CompilerDisabled"] = "禁用 (OFF)",
            ["OptimizationProfileLabel"] = "优化档位 (OptimizationProfile)",
            ["OptimizationProfileTooltip"] = "选择 HEB v5 字节码优化等级（Debug - Unoptimized：无优化 O0；Debug - Optimized：优化并保留行号源码映射；Release：优化并移除行号源码映射）",
            ["OptimizationProfileDebugUnoptimized"] = "Debug - Unoptimized (O0)",
            ["OptimizationProfileDebugOptimized"] = "Debug - Optimized（默认）",
            ["OptimizationProfileRelease"] = "Release（省略行号源码映射）",
            ["ReduceArgOnLoadLabel"] = "加载时解析参数 (ReduceArgumentOnLoad)",
            ["ReduceArgOnLoadTooltip"] = "覆写 emuera.config 中的「加载时解析参数」（默认 NO：非强制指令的参数错误延迟到运行期）",
            ["ReduceArgOnLoadNo"] = "NO（非强制指令参数错误延迟至运行期）",
            ["ReduceArgOnLoadOnce"] = "ONCE（构建时解析全部参数）",
            ["ReduceArgOnLoadYes"] = "YES（加载时解析全部参数）",
            ["FunctionNotFoundLabel"] = "未定义函数警告 (FunctionNotFoundWarning)",
            ["FunctionNotFoundTooltip"] = "覆写未找到函数调用时的编译期警告级别（默认 IGNORE）",
            ["FunctionNotFoundIgnore"] = "IGNORE（不产生警告，延迟到运行期）",
            ["FunctionNotFoundLater"] = "LATER（加载完成后汇总警告）",
            ["FunctionNotFoundOnce"] = "ONCE（仅警告一次）",
            ["FunctionNotFoundDisplay"] = "DISPLAY（逐处显示警告）",
            ["SkiaRealProfileLabel"] = "Skia 实数档案 (SkiaRealNumericProfile)",
            ["SkiaRealProfileTooltip"] = "启用面向 Skia 分支的浮点字面量、实数槽位及扩展数学/EXISTVAR 重载（标准 Int64 游戏保持关闭）",
            ["AdvancedCompilerHeader"] = "更多编译期常量覆写（兼容开关）",
            ["AdvancedCompilerHeaderCount"] = "更多编译期常量覆写（已覆写 {0} 项）",
            ["ResetCompilerOverridesButton"] = "重置编译期常量",
            ["ResetCompilerOverridesTooltip"] = "将全部编译期常量覆写恢复为默认（遵循游戏配置）",
            ["OptCompatiErrorLineLabel"] = "遇到无法解析行继续执行 (CompatiErrorLine)",
            ["OptIgnoreUncalledFunctionLabel"] = "忽略未调用函数 (IgnoreUncalledFunction)",
            ["OptAllowFunctionOverloadingLabel"] = "允许函数重载 (AllowFunctionOverloading)",
            ["OptCompatiFuncArgOptionalLabel"] = "允许省略函数参数 (CompatiFuncArgOptional)",
            ["OptCompatiFuncArgAutoConvertLabel"] = "函数参数自动类型转换 (CompatiFuncArgAutoConvert)",
            ["OptCompatiCallEventLabel"] = "允许 CALL 调用 EVENT 函数 (CompatiCallEvent)",
            ["OptUseErdLabel"] = "启用 ERD 变量索引 (UseERD)",
            ["OptUseScopedVarLabel"] = "启用 VARI/VARS 指令 (UseScopedVariableInstruction)",
            ["OptUseButtonFocusBgLabel"] = "按钮焦点背景色 (UseButtonFocusBackgroundColor)",
            ["OptIgnoreCaseLabel"] = "忽略标识符大小写 (IgnoreCase)",
            ["OptSifBlankLineLabel"] = "SIF 后空行行为 (SifBlankLineBehavior)",
            ["OptSifBlankLineStandard"] = "Emuera 标准",
            ["OptSifBlankLineEramaker"] = "eramaker 兼容（空行消费条件）",
            ["OptCompactInstructionsLabel"] = "紧凑指令编码 (CompactInstructions)",
            ["OptCompactInstructionsTooltip"] = "覆写 AoS-Compact PC 相对指令编码（自动：O0 关闭，Debug-Optimized / Release 开启）",
            ["OptStripDebugStatementsLabel"] = "剥离调试语句 (StripDebugStatements)",
            ["OptStripDebugStatementsTooltip"] = "从字节码中移除 DEBUGPRINT / DEBUGCLEAR 等调试输出语句",
            ["OptAdceElideBoundsChecksLabel"] = "ADCE 省略越界检查 (AdceElideBoundsChecks)",
            ["OptAdceElideBoundsChecksTooltip"] = "允许激进死代码消除省略未使用的数组读取与边界检查",
            ["OptForceDiscardDeadArgParamsLabel"] = "丢弃死 ARG 默认值 (ForceDiscardDeadArgParams)",
            ["OptForceDiscardDeadArgParamsTooltip"] = "允许丢弃未被使用的可选 ARG 参数默认值初始化",
            ["ExcludesLabel"] = "自定义排除路径（分号 ; 或换行分隔）",
            ["ExcludesTooltip"] = "额外排除的相对路径或目录前缀（例如: temp/; debug/notes.txt）",
            ["ExcludesPlaceholder"] = "例如: temp/; extra/debug.txt",

            ["PackButton"] = "开始打包为 .hep",
            ["PackingButton"] = "正在编译并打包...",
            ["PackButtonTooltip"] = "执行静态编译校验并生成 .hep 归档文件",
            ["OpenOutputButton"] = "打开输出目录",
            ["OpenOutputButtonTooltip"] = "在文件资源管理器中打开输出目录并定位文件",
            ["CopyDetailsButton"] = "复制详细信息",
            ["CopiedButton"] = "已复制",
            ["CopyDetailsButtonTooltip"] = "将完整日志与编译诊断详情复制到剪贴板",
            ["SaveLogButton"] = "保存日志...",
            ["SaveLogButtonTooltip"] = "将完整日志与诊断详情导出为文本文件",

            ["LogHeader"] = "打包日志 / 编译诊断详情",
            ["StatusReady"] = "就绪：请选择或拖入游戏目录。",
            ["StatusAutoStart"] = "检测到启动参数，正在自动开始打包...",
            ["StageLoadingConfig"] = "正在加载配置 (config / setting.json)...",
            ["StageLoadingCsv"] = "正在加载 CSV / ERD / RENAME 游戏数据...",
            ["StageCompiling"] = "正在编译并校验 ERH / ERB 脚本...",
            ["StagePackingPlugins"] = "正在校验并编译随附原生插件 (.hpx)...",
            ["StagePacking"] = "正在写入 .hep 归档文件...",
            ["StatusSuccess"] = "打包成功：共写入 {0} 个条目至 '{1}'（{2}）。",
            ["StatusCompileFailed"] = "编译失败：共 {0} 个错误，{1} 个警告。请查看下方详细信息。",
            ["StatusError"] = "错误：{0}",
            ["StatusCancelled"] = "操作已取消。",
            ["LogSavedStatus"] = "日志已保存至 '{0}'。",

            ["BrowseFolderTitle"] = "选择要打包的游戏目录",
            ["SaveHepTitle"] = "指定输出 .hep 文件",
            ["SaveHepFilter"] = "Hypera Engine Package (*.hep)|*.hep|所有文件 (*.*)|*.*",
            ["SaveLogTitle"] = "保存日志与诊断详情",
            ["SaveLogFilter"] = "日志文件 (*.log;*.txt)|*.log;*.txt|所有文件 (*.*)|*.*",

            ["SummarySuccessHeader"] = "=== 打包成功 ===",
            ["SummaryCompileFailedHeader"] = "=== 编译失败，已中止打包 ===",
            ["SummaryErrorHeader"] = "=== 打包过程中发生错误 ===",
            ["SummarySource"] = "源目录   : {0}",
            ["SummaryOutput"] = "输出文件 : {0}",
            ["SummaryEntries"] = "条目数量 : {0}",
            ["SummarySize"] = "文件大小 : {0}",
            ["SummaryBytecode"] = "字节码   : game.heb（{0} 个函数 / {1} 条指令）",
            ["SummaryBytecodeNone"] = "字节码   : 无（0 个函数）",
            ["SummaryPlugins"] = "随附插件 : {0} 个 (.hpx)",
            ["SummaryWarnings"] = "警告数量 : {0}",
            ["SummaryInfo"] = "提示数量 : {0}",
            ["SummaryErrors"] = "错误数量 : {0}",
            ["SummaryFileCount"] = "涉及文件 : {0}",
            ["SummaryCompilerOverrides"] = "编译覆写 : {0}",
            ["SummarySoftLimitWarningsHeader"] = "--- 资源软上限警告 ---",
            ["SoftLimitWarningEntrySize"] = "警告: '{0}' 未压缩大小 {1} 超过默认软上限 {2}（{3}）。打包已成功，但使用默认上限加载时需用户确认或传入 --allow-large-package。",
            ["SoftLimitWarningInstructionCount"] = "警告: '{0}' 指令数 {1} 超过默认软上限 {2}（{3}）。打包已成功，但使用默认上限加载时需用户确认或传入 --allow-large-package。",
            ["SoftLimitWarningStaticVarCount"] = "警告: '{0}' 静态变量数 {1} 超过默认软上限 {2}（{3}）。打包已成功，但使用默认上限加载时需用户确认或传入 --allow-large-package。",
            ["SoftLimitSizeWithRatio"] = "压缩后: {0}，未压缩: {1}，展开比: {2}",
            ["SoftLimitSizeUncompressedOnly"] = "未压缩: {0}",
            ["SummaryDiagnosticsHeader"] = "--- 诊断详情列表 ---",
            ["SummaryExceptionHeader"] = "--- 异常详情 ---",

            ["ValidationMissingSource"] = "请指定源游戏目录。",
            ["ValidationSourceNotFound"] = "找不到指定的游戏目录：'{0}'",
            ["ValidationMissingOutput"] = "请指定输出 .hep 文件路径。",
            ["ValidationOutputIsDirectory"] = "输出路径必须为文件路径，不能是已存在的目录：'{0}'",
        },

        ["en"] = new(StringComparer.Ordinal)
        {
            ["WindowTitle"] = "Hypera HEP Packager",
            ["AppTitle"] = "Hypera HEP Packager",
            ["AppSubtitle"] = "Strictly compile Emuera / ERB projects and package them into a single .hep archive",
            ["LanguageLabel"] = "Language:",

            ["DropZoneTitle"] = "Drag & Drop a Game Folder Here",
            ["DropZoneSubtitle"] = "Drop a folder onto this window, or drop it directly onto Hypera.Packager.exe to auto-pack",
            ["DropZoneActive"] = "Release to select game directory...",

            ["SourceDirLabel"] = "Source Directory",
            ["SourceDirTooltip"] = "Root Emuera game directory containing CSV / ERB / ERH / asset files",
            ["OutputPathLabel"] = "Output .hep Path",
            ["OutputPathTooltip"] = "Destination path for the generated .hep package",
            ["BrowseButton"] = "Browse...",
            ["BrowseButtonTooltip"] = "Select source game directory",
            ["SaveAsButton"] = "Save As...",
            ["SaveAsButtonTooltip"] = "Choose output .hep file location",

            ["OptionsTitle"] = "Package Options",
            ["CompiledOnlyLabel"] = "Compiled-only distribution (strip ERB/ERH/sav/binaries)",
            ["CompiledOnlyTooltip"] = "Strips raw ERB/ERH scripts, sav/ files, and host binaries (*.exe/*.dll/*.pdb), keeping compiled game.heb and runtime assets",
            ["CompressLabel"] = "Compress entries (Zstd)",
            ["CompressTooltip"] = "Compresses archive entries using Zstd compression",
            ["IncludeDotDirsLabel"] = "Include dot-prefixed folders (.git/.vscode, etc.)",
            ["IncludeDotDirsTooltip"] = "By default, dot-prefixed directories (.git, .hg, .svn, .github, .vs, .vscode, etc.) are excluded. Enable only if a project stores game assets inside dot-prefixed folders",
            ["IncludePluginsLabel"] = "Pack shipped native plugins (.hpx from plugins/)",
            ["IncludePluginsTooltip"] = "Validates and compiles native plugin folders under plugins/ into deterministic .hpx packages and validates existing .hpx files",
            ["RandomModeLabel"] = "Random Mode (UseNewRandom)",
            ["RandomModeTooltip"] = "Follow setting.json default or override UseNewRandom with Old SFMT or New .NET Random",
            ["RandomModeFollow"] = "Follow setting.json (Default)",
            ["RandomModeOldSfmt"] = "Old SFMT (Deterministic rollback)",
            ["RandomModeNewRandom"] = "New .NET Random (Fresh on rollback)",
            ["CompilerFollowGame"] = "Follow game config (Default)",
            ["CompilerAuto"] = "Auto (Follow profile)",
            ["CompilerEnabled"] = "Enabled (ON)",
            ["CompilerDisabled"] = "Disabled (OFF)",
            ["OptimizationProfileLabel"] = "Optimization Profile (OptimizationProfile)",
            ["OptimizationProfileTooltip"] = "Select HEB v5 bytecode optimization tier (Debug - Unoptimized: O0; Debug - Optimized: optimized with line source map; Release: optimized without line source map)",
            ["OptimizationProfileDebugUnoptimized"] = "Debug - Unoptimized (O0)",
            ["OptimizationProfileDebugOptimized"] = "Debug - Optimized (Default)",
            ["OptimizationProfileRelease"] = "Release (No line source map)",
            ["ReduceArgOnLoadLabel"] = "Parse Args on Load (ReduceArgumentOnLoad)",
            ["ReduceArgOnLoadTooltip"] = "Override ReduceArgumentOnLoad (default NO: defer non-forced instruction argument errors to runtime)",
            ["ReduceArgOnLoadNo"] = "NO (Defer non-forced argument errors to runtime)",
            ["ReduceArgOnLoadOnce"] = "ONCE (Eager argument checking on build)",
            ["ReduceArgOnLoadYes"] = "YES (Eager argument checking on load)",
            ["FunctionNotFoundLabel"] = "Missing Function Warning (FunctionNotFoundWarning)",
            ["FunctionNotFoundTooltip"] = "Override compile-time warning handling for unresolved CALL targets (default IGNORE)",
            ["FunctionNotFoundIgnore"] = "IGNORE (No warning, defer to runtime)",
            ["FunctionNotFoundLater"] = "LATER (Summary warning after load)",
            ["FunctionNotFoundOnce"] = "ONCE (Warn once)",
            ["FunctionNotFoundDisplay"] = "DISPLAY (Warn at each call site)",
            ["SkiaRealProfileLabel"] = "Skia Real Profile (SkiaRealNumericProfile)",
            ["SkiaRealProfileTooltip"] = "Enable Skia-fork real-number literals, Real variable slots, and extended math/EXISTVAR overloads (OFF for standard Int64 games)",
            ["AdvancedCompilerHeader"] = "More Compile-Time Constant Overrides (Compatibility)",
            ["AdvancedCompilerHeaderCount"] = "More Compile-Time Constant Overrides ({0} active)",
            ["ResetCompilerOverridesButton"] = "Reset Compiler Overrides",
            ["ResetCompilerOverridesTooltip"] = "Reset all compile-time constant overrides back to game defaults",
            ["OptCompatiErrorLineLabel"] = "Continue on Unparseable Line (CompatiErrorLine)",
            ["OptIgnoreUncalledFunctionLabel"] = "Ignore Uncalled Functions (IgnoreUncalledFunction)",
            ["OptAllowFunctionOverloadingLabel"] = "Allow Function Overloading (AllowFunctionOverloading)",
            ["OptCompatiFuncArgOptionalLabel"] = "Allow Omitted Arguments (CompatiFuncArgOptional)",
            ["OptCompatiFuncArgAutoConvertLabel"] = "Auto-Convert Arguments (CompatiFuncArgAutoConvert)",
            ["OptCompatiCallEventLabel"] = "Allow CALL on EVENT Functions (CompatiCallEvent)",
            ["OptUseErdLabel"] = "Enable ERD Definitions (UseERD)",
            ["OptUseScopedVarLabel"] = "Enable VARI/VARS Instructions (UseScopedVariableInstruction)",
            ["OptUseButtonFocusBgLabel"] = "Button Focus Background Color (UseButtonFocusBackgroundColor)",
            ["OptIgnoreCaseLabel"] = "Ignore Identifier Case (IgnoreCase)",
            ["OptSifBlankLineLabel"] = "SIF Blank Line Behavior (SifBlankLineBehavior)",
            ["OptSifBlankLineStandard"] = "Emuera Standard",
            ["OptSifBlankLineEramaker"] = "eramaker Legacy (Blank line consumes condition)",
            ["OptCompactInstructionsLabel"] = "Compact Instructions (CompactInstructions)",
            ["OptCompactInstructionsTooltip"] = "Override AoS-Compact PC-rel instruction encoding (Auto: OFF for O0, ON for Debug-Optimized and Release)",
            ["OptStripDebugStatementsLabel"] = "Strip Debug Statements (StripDebugStatements)",
            ["OptStripDebugStatementsTooltip"] = "Remove DEBUGPRINT / DEBUGCLEAR diagnostic statements from compiled bytecode",
            ["OptAdceElideBoundsChecksLabel"] = "ADCE Elide Bounds Checks (AdceElideBoundsChecks)",
            ["OptAdceElideBoundsChecksTooltip"] = "Allow aggressive dead-code elimination to drop unused array reads and bounds checks",
            ["OptForceDiscardDeadArgParamsLabel"] = "Discard Dead ARG Defaults (ForceDiscardDeadArgParams)",
            ["OptForceDiscardDeadArgParamsTooltip"] = "Allow discarding unused optional ARG parameter default assignments",
            ["ExcludesLabel"] = "Extra Exclude Paths (semicolon ; or newline separated)",
            ["ExcludesTooltip"] = "Additional relative file paths or directory prefixes to exclude (e.g. temp/; debug/notes.txt)",
            ["ExcludesPlaceholder"] = "e.g. temp/; extra/debug.txt",

            ["PackButton"] = "Pack to .hep",
            ["PackingButton"] = "Packing...",
            ["PackButtonTooltip"] = "Compile scripts and build the .hep package",
            ["OpenOutputButton"] = "Open Output Folder",
            ["OpenOutputButtonTooltip"] = "Open the output directory in File Explorer",
            ["CopyDetailsButton"] = "Copy Details",
            ["CopiedButton"] = "Copied!",
            ["CopyDetailsButtonTooltip"] = "Copy full log and diagnostic details to the clipboard",
            ["SaveLogButton"] = "Save Log...",
            ["SaveLogButtonTooltip"] = "Save log and diagnostic details to a text file",

            ["LogHeader"] = "Output Log & Compiler Diagnostics",
            ["StatusReady"] = "Ready: select or drop a game folder to begin.",
            ["StatusAutoStart"] = "Launch folder detected. Starting automatic pack...",
            ["StageLoadingConfig"] = "Loading configuration (config / setting.json)...",
            ["StageLoadingCsv"] = "Loading CSV / ERD / RENAME game data...",
            ["StageCompiling"] = "Compiling ERH / ERB scripts...",
            ["StagePackingPlugins"] = "Validating and compiling shipped native plugins (.hpx)...",
            ["StagePacking"] = "Writing .hep archive...",
            ["StatusSuccess"] = "Success: packed {0} entries into '{1}' ({2}).",
            ["StatusCompileFailed"] = "Compilation failed: {0} error(s), {1} warning(s). See details below.",
            ["StatusError"] = "Error: {0}",
            ["StatusCancelled"] = "Operation cancelled.",
            ["LogSavedStatus"] = "Saved log to '{0}'.",

            ["BrowseFolderTitle"] = "Select Game Directory to Package",
            ["SaveHepTitle"] = "Save Output .hep Package",
            ["SaveHepFilter"] = "Hypera Engine Package (*.hep)|*.hep|All Files (*.*)|*.*",
            ["SaveLogTitle"] = "Save Log & Diagnostics",
            ["SaveLogFilter"] = "Log Files (*.log;*.txt)|*.log;*.txt|All Files (*.*)|*.*",

            ["SummarySuccessHeader"] = "=== Pack Succeeded ===",
            ["SummaryCompileFailedHeader"] = "=== Compilation Failed - Pack Aborted ===",
            ["SummaryErrorHeader"] = "=== Pack Failed ===",
            ["SummarySource"] = "Source Dir : {0}",
            ["SummaryOutput"] = "Output File: {0}",
            ["SummaryEntries"] = "Entries    : {0}",
            ["SummarySize"] = "Size       : {0}",
            ["SummaryBytecode"] = "Bytecode   : game.heb ({0} functions / {1} instructions)",
            ["SummaryBytecodeNone"] = "Bytecode   : none (0 functions)",
            ["SummaryPlugins"] = "Plugins    : {0} shipped (.hpx)",
            ["SummaryWarnings"] = "Warnings   : {0}",
            ["SummaryInfo"] = "Info       : {0}",
            ["SummaryErrors"] = "Errors     : {0}",
            ["SummaryFileCount"] = "Files      : {0}",
            ["SummaryCompilerOverrides"] = "Overrides  : {0}",
            ["SummarySoftLimitWarningsHeader"] = "--- Soft Resource Limit Warnings ---",
            ["SoftLimitWarningEntrySize"] = "Warning: '{0}' uncompressed size {1} exceeds default soft limit {2} ({3}). Packing succeeded, but players on default limits will be prompted or need --allow-large-package.",
            ["SoftLimitWarningInstructionCount"] = "Warning: '{0}' instruction count {1} exceeds default soft limit {2} ({3}). Packing succeeded, but players on default limits will be prompted or need --allow-large-package.",
            ["SoftLimitWarningStaticVarCount"] = "Warning: '{0}' static variable count {1} exceeds default soft limit {2} ({3}). Packing succeeded, but players on default limits will be prompted or need --allow-large-package.",
            ["SoftLimitSizeWithRatio"] = "compressed: {0}, uncompressed: {1}, ratio: {2}",
            ["SoftLimitSizeUncompressedOnly"] = "uncompressed: {0}",
            ["SummaryDiagnosticsHeader"] = "--- Diagnostics ---",
            ["SummaryExceptionHeader"] = "--- Exception Details ---",

            ["ValidationMissingSource"] = "Please specify a source game directory.",
            ["ValidationSourceNotFound"] = "Source directory not found: '{0}'",
            ["ValidationMissingOutput"] = "Please specify an output .hep file path.",
            ["ValidationOutputIsDirectory"] = "Output path must be a file, not an existing directory: '{0}'",
        },
    };

    public static IReadOnlyCollection<string> AllKeys => Packs[DefaultLanguage].Keys;

    public static string NormalizeLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return DefaultLanguage;
        }

        string trimmed = code.Trim();
        if (trimmed.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-CN";
        }

        if (trimmed.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return "en";
        }

        if (trimmed.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
        {
            return "ja";
        }

        return Packs.ContainsKey(trimmed) ? trimmed : DefaultLanguage;
    }

    public static string Get(string? languageCode, string key)
    {
        string lang = NormalizeLanguage(languageCode);
        if (Packs.TryGetValue(lang, out Dictionary<string, string>? dict) && dict.TryGetValue(key, out string? value))
        {
            return value;
        }

        if (Packs[DefaultLanguage].TryGetValue(key, out string? fallback))
        {
            return fallback;
        }

        return key;
    }

    public static string Format(string? languageCode, string key, params object?[] args)
    {
        string template = Get(languageCode, key);
        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }
}
