[简体中文](README.md) | **日本語**

# Hypera —— .NET 10 向けモダン・クロスプラットフォーム Emuera コンパイラ＆ランタイムエンジン

**Hypera** は、`.NET 10` 上でゼロから設計された、クロスプラットフォームかつ完全インスタンス分離の Emuera（eramaker / EM+EE / Emuera.NET 派生スクリプト）静的コンパイラ、レジスタ仮想マシン（Register VM）、Skia 描画コンポジタおよびリソースパッケージングツールチェーンです。

デスクトップ実行クライアント（`Hypera.Standalone` / WinForms / WPF / MAUI）、RetroArch コア（`Hypera.Libretro` NativeAOT）、ターミナル（`hypera` CLI）のスタンドアロン実行エンジンとしてはもちろん、高並列マルチテナント Web ホスト（`Hypera.Server` / CloudEmuera）や自動 QA 用 MCP サーバー（`Hypera.Mcp`）向けのノンブロッキング組込みランタイムとしても動作します。

> [!NOTE]
> **中立エンジンに関する注意**：本リポジトリおよび GitHub Releases で配布されるバイナリは、中立なコンパイラ・パッケージャ・各種実行クライアント（Libretro コアを含む）および Web ホスト基盤のみを含みます。**特定のサードパーティ製ゲームスクリプトやゲームアセットは一切同梱・配布していません。** ご自身で適法に入手・管理されているゲームディレクトリ、`.hep` パッケージ、`.heb` バイトコード、または `.zip` アーカイブを読み込んでご利用ください。

---

## 主な特徴とアーキテクチャ

- **グローバル可変状態の完全排除（Zero `GlobalStatic`）**：変数テーブル、キャラクター配列、コンソールバッファ、乱数生成器（SFMT-19937）、グラフィックハンドル、カスタムフォントおよびオーディオ状態はすべて個別の `EmueraEngine` インスタンスに厳密に閉じ込められています。同一プロセス内で複数インスタンスを干渉なく同時実行でき、イミュータブルな `.heb` v5 コンパイル成果物 `BytecodeModule`（内部 `SharedFunctionBindingPlan` および遅延構築の `StringComparison.Ordinal` `StringJumpTable` ハッシュテーブルを含む）をゼロコピー・ロックフリーで共有可能です。
- **厳格なマルチパス静的コンパイラ（4-Pass Compiler）と 3 段階最適化**：Emuera / EM+EE / Emuera.NET の **304 命令**、**270 式中関数**、**171 組み込み変数**を網羅。3 段階の `BytecodeOptimizationProfile`（`debug-unoptimized` / 既定 `debug` / `release`）およびオプトインの高度な最適化フラグを内蔵。Shift-JIS / UTF-8 / GB18030 の混在自動文字コード判定、`*#*` 優先ディレクトリ、`#DIM`/`#DIMS`（`CONST`/`SAVEDATA`/`CHARADATA`/`GLOBAL`/`DYNAMIC`/`REF`）、`_Rename.csv` / `_Replace.csv` / `*.erd` / `*.als` / `VarExt*.csv`、さらに `;!;`、`CompatiCALLNAME`、`CompatiRAND`、`SIF` 空行などの eramaker 互換スイッチをサポートします。オプトインの内容アドレス型コンパイルキャッシュ（`ICompileCache` / `DirectoryCompileCache`）により、展開済みフォルダの 2 回目以降の起動を大幅に高速化できます。
- **高速フラット 16 バイト・レジスタ仮想マシン（`.heb` v5）**：
  - 実行時は固定 16 バイトの blittable な `Instruction` 構造体と `long[]` / `string[]` の型分離レジスタファイルによりボクシングゼロで実行します。バイナリ格納形式は最終拡張ベースライン `.heb` v5（`FEAT` / `EXTI` / `FNAT` 拡張セクション、`AoS-Compact PC-rel` 圧縮エンコーディング、位置非依存 `JumpTables`、`MetaV4NoDup` 重複排除メタデータ、順序保持 `StringConstants` SoA Blob、SoA delta+ZigZag `SourceMap`）を採用しています。
  - `ForInit`/`ForStep`、`RepeatInit`/`RepeatStep` などのループスーパー命令、`Span<T>` / `Vector<long>` SIMD 配列演算、JIT インライン最適化および `PCLMULQDQ` ハードウェア CRC-32 により、タイトループと `.hss` シリアライズを高速処理します。
  - **クロスプラットフォーム `.hpx` ネイティブプラグインと `HPR_*` 画面・音声プリミティブ**：宣言型純 ERB プラグイン（`#HPR_INSTR`/`#HPR_FUNC`/`#HPR_FUNCS`/`#HPR_EXPORT` およびホスト側 `DeclarePluginInstructions`）、完全分離されたプラグイン変数・キャンバス・スプライト・コンテナ空間、ホスト側欠字ラスタライザ `IGlyphRasterizer`、さらに `HPR_OVERLAY` / `HPR_TEXT_OUTLINE` / `HPR_TEXT_BGCOLOR` / `HPR_LAYER_TRANSFORM` / `HPR_AUDIO_FADE` / `HPR_AUDIO_STATE` / `HPR_ENV_*` を全ホストで統一サポートします。
  - **スタックレス・コルーチン中断**：`INPUT` / `ONEINPUT` / `TINPUT` / `BINPUT` / `INPUTMOUSEKEY` / `WAIT` / `AWAIT` 実行時に OS スレッドを一切ブロックせず、即座に `EngineStepStatus.WaitingInput` または `Yielded` を返却。世代 ID（`GenerationId`）による検証で遅延・期限切れ入力を安全に破棄します。
  - **遅延メモリ確保（Lazy Materialization）と CoW アンドゥ**：変数ストア、キャラクター配列、シンボルテーブル、スプライトデコードを必要時まで遅延確保し、有界 LRU キャッシュと組み合わせて大規模スクリプトのメモリ使用量と起動時間を大幅に削減。ターン単位のコピーオンライト（CoW）巻き戻し（`TryUndo()`）にも対応します。
- **論理ビューポート基準の Skia + HarfBuzz 合成レンダリング**：
  - インスタンス単位の VFS から `font/*.ttf` を読み込み、ドット絵タイルフォント向けに `SKFontEdging.Alias`、整数ピクセル整列、`LineHeight == FontSize` の隙間ゼロ描画を行います。
  - `SKCodec` による静止画・アニメーション **WebP** / PNG / BMP / GIF デコードに対応。`GCREATE` / `GDRAWG`（5×5 ColorMatrix）/ `GDRAWGWITHMASK` / `GROTATE` / `HTML_PRINT`（任意の `<div depth>`・角丸／マイター枠線と既定枠線色フォールバック・`HTML_PRINT_ISLAND` 対応）/ `CBGSETBMAPG` および `<img srcm>` の色ピック当たり判定（`RESULT:3/4/6`）を完全実装しています。
  - **ステートレス空間フォーカス移動（`ConsoleButtonNavigator`）**：`ConsoleScene` に基づくプラットフォーム非依存のフォーカス探索器。ネスト `<div>` クリッピング、遮蔽判定、`HTML_PRINT_ISLAND`、同行ラップ、および `CBGSETBMAPG` 5×5 ボタン領域プローブに対応し、全ホストのゲームパッド／方向キー操作で共通利用できます。
- **全ホスト統一ゲームパッド・2 モードキーボード・内蔵 3 言語 OSK（`Hypera.Input`）**：
  - 全ホストに対応：Windows デスクトップ（`Hypera.Standalone` / WinForms / WPF、外部依存ゼロの Win32 **XInput**）、Web / MAUI（W3C Gamepad API + アイドル時ゼロ `rAF` の `hyperaInput.js`）、ターミナル（`hypera` CLI の軽量キーボード移動）、RetroArch（`Hypera.Libretro` RetroPad）。
  - **キーボード 2 モードと `InputBox` 第一級フォーカス**：既定の `Legacy` は従来挙動を 100% 維持。`Modern` では `↑↓←→` 移動＋`Z`/`Space`/`Enter` 決定＋`X`/`Esc` キャンセル／スキップを提供し、`InputBox` を独立したフォーカスノードとして扱います（`INPUTS`/`ONEINPUTS`/`TINPUTS`/`TONEINPUTS` は直接入力しつつ `↑` で最下部ボタンへ移動、`BINPUT*` はボタン専用）。ゲームパッドは両モードで動作し、キーボード／マウス（システム IME）とシームレスに双方向切替できます。
  - **19 アクションのキーコンフィグとプラットフォーム既定値**：キーボードおよびゲームパッド（`Select+R1` 等の同時押し含む）の録音、同一スコープ競合チェック、差分ベース永続化に対応。ステートセーブ既定キーはホストごとに異なります（デスクトップ / MAUI：`F2`/`F4`/`F6`/`F7`、ブラウザ Web：`Alt+Shift+S`/`L`/`[`/`]`）。
  - **内蔵 3 言語 CJK ソフトウェアキーボード（`.hime` 遅延展開辞書）**：`123` / `abc` / `ABC` / `#+=` / `拼` / `あ`（`Ro` ローマ字→漢字変換対応） / `ア` / `NAME` タブを備え（Libretro Windows 版はネイティブ `IME` ダイアログボタンも維持）、Zstd 圧縮 `.hime` 辞書を初回検索時に遅延展開します（埋め込み合計約 1.68 MiB、Apache-2.0 / BSD-3-Clause のみ使用、詳細は [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)）。外部ディレクトリでの辞書上書きにも対応します。
- **統一ステートセーブ（`.hss`）・読み取り専用 VFS・互換セーブ永続化**：
  - `IVirtualFileSystem` により、展開済みディレクトリ（`PhysicalDirectoryVfs`）、単一ファイル索引アーカイブ `.hep` v2（`HepArchiveVfs` / 一時ファイル経由のアトミック書き込みに対応した `HepPackageWriter`、80 バイトヘッダ、Zstd＋自動学習辞書、Manifest JSON、CNSA 2.0 SHA-512／任意 ML-DSA-87 署名対応、v1 読み取り後方互換）、`.zip`（`ZipArchiveVfs`）を統一的にマウント可能。ストリーミング `BoundedCrcDecompressionStream`（逐次 I/O・EOF `+1B` 展開ボム検出・CRC-32 検証）、ヘッドレス分離されたソフト／ハードリソース上限、外部ディレクトリによる実行時 Overlay 上書きに対応します。
  - **2 層 `.hss` ステートセーブ（`EngineSaveState` / `SaveStateCodec`）**：統一 `"HSS1"` バイナリ形式（平文 JSON メタデータ＋CRC-32＋Zstd 圧縮セクション）を採用し、`Hypera.Standalone`（10 スロット `F2`/`F4`/`F6`/`F7`）、`Hypera.Web.UI` / `Hypera.Maui`（10 スロット IndexedDB / ローカル保存）、`Hypera.Server` バイナリ HTTP エンドポイント、`Hypera.Libretro`（RetroArch `.state`）、`Hypera.Mcp` 間で相互互換です。
  - 従来のテキスト `.sav`、バイナリ `.sav`（Ebdb RLE 圧縮）、GZip 圧縮バイナリ `.sav` に対応し、キャラクターデータ、`#DIM SAVEDATA`/`CHARADATA`、`DataTable` / `XML` / `MAP` の VarExt コンテナを分離された書き込み用ストレージに保存します。
- **NativeAOT 対応とエコシステム**：Manifest および設定ストアに `System.Text.Json` ソース生成（Source Generation）を採用。Windows x64 NativeAOT 版 **Libretro コア**（`Hypera.Libretro`）、独立 WPF **HEP パッケージャ**（`Hypera.Packager`）、AI エージェント／自動 QA 向け stdio **MCP サーバー**（`Hypera.Mcp`）を備えます。
- **旧 `CALLSHARP` プラグインのバイナリ互換**：`Hypera.LegacyPluginShim`（出力 `Emuera.dll`）はアンロード可能な `AssemblyLoadContext` と `AsyncLocal` エンジンスコープを用い、既存 C# プラグインをマルチインスタンス環境下でも混線ゼロで動作させます。

---

## v6.0.0 アップグレード注意と HEB v5 最終拡張フォーマット

> [!IMPORTANT]
> **バイトコード形式の刷新（`.heb` v5 最終安定ベースライン）**：Hypera `v6.0.0` では `.heb` バイトコード形式を最終拡張ベースライン **v5**（`BytecodeModuleHeader.LowestReadableVersion = 5`、以後のエンジンは拡張セクション `FEAT` / `EXTI` / `FNAT` により永続的に v5 を読み取り可能）へ更新しました。ソースを含まない旧 `.heb`（v3/v4）やビルド済み専用 `.hep` は再コンパイル／再パックが必要ですが、**`.hep` に `.erb` ソースが含まれている場合は自動的にソースから再コンパイルしてそのまま起動します**。従来の `.sav` セーブデータは引き続き互換です。

### 3 段階最適化プロファイル（`BytecodeOptimizationProfile`）

| プロファイル（CLI `--profile`） | 別名 / ショートカット | ソースマップ（`SourceMap`） | 既定の命令エンコーディング | 主な最適化内容 |
| --- | --- | --- | --- | --- |
| `debug-unoptimized` | `o0` / `--debug-unoptimized` | 行単位フル保持 | フラット `AoS16` | 全最適化オフ（デバッグ・差分検証向け） |
| `debug` **（既定）** | `debug-optimized` / `o1` | 行単位フル保持（SoA delta+ZigZag varint） | `AoS-Compact PC-rel` | 全ロスレス最適化 ＋ Tier 1 例外なし ADCE |
| `release` | `--release` | 関数ヘッダのみ `(HeaderFileId, HeaderLineNo)` | `AoS-Compact PC-rel` | Strict ICF、Tier 2 境界保持 ADCE（4-bit `validCharaMask` ＋ 正規 1 命令ガード）、プログラム全体のリフレクション判定付き未使用組み込み引数削除（`ParamBindKind.Discard`。保守的にスキップ／固定時は `ERA1902` `Info` 診断を出力） |

> `release` では静的な `__LINE__` / `__FILE__` はコンパイル時に畳み込まれ、動的な `GETVAR("__LINE__")` は関数ヘッダ行番号へフォールバックします。

### オプトイン詳細フラグとストリーミング／リソース上限

- **オプトイン最適化フラグ**（いずれも `--no-*` で明示的に無効化可能）：
  - `--strip-debug-statements`：`DEBUGPRINT*` 等のデバッグ専用文を除去。
  - `--adce-elide-bounds-checks`：Tier 3 ADCE を有効化し、破棄された純粋分岐の副作用なし境界チェックを省略（`ERA1901` `Info` サマリを出力）。
  - `--force-discard-dead-arg-params`：制約のない動的変数リフレクションが存在する場合でも未使用の組み込み `ARG`/`ARGS` 引数削除を強制。
  - `--compact-instructions`：`AoS-Compact PC-rel`（有効）とフラット `AoS16`（無効）を手動上書き。
- **ストリーミング読込・並列デコード・ソフト／ハード上限**：
  - `.hep` の展開 I/O は `BoundedCrcDecompressionStream` により単一スレッド逐次ストリーミングで実行されます（フル `byte[]` 展開なし）。純 CPU のセクションデコードと静的検証は `--decode-parallelism <N>`（`0`＝自動、`1`＝単一スレッド）で並列度を制御できます。
  - ハード上限（構造破損・オーバーフロー・CRC 不一致・CLR ~2 GiB `byte[]` 上限）はバイパス不可です。ソフト上限は既定で **フェイルセーフ拒否**（`Hypera.Server` は既定 `MaxDecodeParallelism = 1`・`AllowSoftLimitOverride = false`）。単一ユーザー向けホスト（CLI / `Hypera.Standalone` / `Hypera.Maui`）では対話時に**圧縮サイズ・展開後サイズ・圧縮倍率・上限／実測値**を表示して確認でき、パッケージ指紋単位での記憶にも対応します。非対話実行時は `--allow-large-package` で明示許可できます。

---

## ビルド済みバイナリ（GitHub Releases）

[Releases](../../releases) ページにて、.NET 10 ランタイムの事前インストール不要な自己完結型（Self-Contained）の中立バイナリと `SHA256SUMS.txt` を配布しています（各アーカイブに `LICENSE` と [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt) を同梱）：

| 配布アーカイブ | 対応プラットフォーム | 内容・用途 |
| --- | --- | --- |
| `hypera-standalone-<ver>-win-x64.zip` | Windows x64 | スタンドアロンデスクトップ実行クライアント `Hypera.Standalone.exe`。展開後すぐに `.hep` / `.heb` / `.zip` やゲームフォルダを起動可能（10 スロット `.hss` ステートセーブ対応）。`hypera bundle --host` のホストテンプレートとしても利用可能 |
| `hypera-packager-<ver>-win-x64.zip` | Windows x64 | 独立 WPF デスクトップ `.hep` パッケージャ `Hypera.Packager.exe`（単一ファイル自己完結型）。フォルダのドラッグ＆ドロップ / `%1` 自動パックおよびヘッドレス `--cli-pack` に対応 |
| `hypera-libretro-<ver>-win-x64.zip` | Windows x64 | RetroArch 用 NativeAOT `libretro` コア（RetroArch ルートフォルダへそのまま展開して使用可能。`cores/hypera_libretro.dll`、`cores/hypera/` 依存 DLL、`info/hypera_libretro.info`、`config/Hypera/Hypera.cfg`、`THIRD-PARTY-NOTICES.txt` を同梱） |
| `hypera-cli-<ver>-<rid>.zip` / `.tar.gz` | Windows (`x64`/`arm64`)、Linux (`x64`/`arm64`)、macOS (`arm64`/`x64`) | `hypera` CLI コンパイラ、`.hep` パッケージャ、単一実行ファイル `HYPRBNDL` バンドラ、24-bit TrueColor ANSI コンソール実行器 |
| `hypera-server-<ver>-<rid>.zip` / `.tar.gz` | Windows (`x64`)、Linux (`x64`/`arm64`)、macOS (`arm64`) | `Hypera.Server` マルチユーザー Web ホストサーバー（既定待受 `0.0.0.0:5080`、SQLite 永続化） |
| `hypera-maui-<ver>-win-x64.zip` | Windows x64 | `Hypera.Maui` ローカルデスクトップクライアント（Unpackaged 形式、ログイン不要のローカルライブラリ管理＆プレイ） |
| `hypera-maui-<ver>-android.apk` | Android 7.0+ (API 24+) | `Hypera.Maui` Android ローカルクライアント APK |
| `hypera-wasm-sdk-<ver>.zip` | モダンブラウザ（ES Module + Web Worker） | `Hypera.Wasm` ヘッドレス Worker ランタイム＆ `@hypera/wasm` JS/TS SDK（`.d.ts`、OPFS/File ページング `.hep` マウント、Skia PNG/RGBA 出力、WebAudio/IndexedDB ヘルパー同梱） |
| `hypera-web-pwa-<ver>.zip` | モダンブラウザ（デスクトップ／モバイル PWA） | `Hypera.Web.Wasm` 静的配信オフライン PWA クライアント（共通 `Hypera.Web.UI` を 100% 再利用し、ブラウザ内 `.zip` コンパイル／`.hep` 即時起動と IndexedDB セーブ永続化に対応） |

---

## ソリューションとプロジェクト構成（`Hypera.slnx`）

| プロジェクト | ターゲットフレームワーク / 出力 | 役割 |
| --- | --- | --- |
| [`extern/Hypera.Core/src/Hypera.Core`](extern/Hypera.Core/src/Hypera.Core) | `net10.0` (`Hypera.Core.dll`) | 独立コアサブモジュール（[`IMJoyJ/Hypera.Core`](https://github.com/IMJoyJ/Hypera.Core)）：コンパイラ、多言語診断、16B レジスタ VM、`.heb` 検証器、VFS（ディレクトリ / `.hep` v2 / `.zip` / Overlay）、`IDatabaseBackend` 抽象、Skia 描画 |
| [`extern/Hypera.Core/src/Hypera.Database.Sqlite`](extern/Hypera.Core/src/Hypera.Database.Sqlite) | `net10.0` (`Hypera.Database.Sqlite.dll`) | ハードニング済みインスタンス分離 SQLite プロバイダ（EE `SQL_*` 向け `SqliteDatabaseBackendFactory`・PRAGMA ホワイトリスト・パス隔離） |
| [`extern/Hypera.Core/src/Hypera.Audio`](extern/Hypera.Core/src/Hypera.Audio) | `net10.0` (`Hypera.Audio.dll`) | クロスプラットフォーム 10ch 効果音（SE `0..9`）＋ 1ch ループ BGM ソフトウェアミキサー `CrossPlatformAudioMixer` |
| [`extern/Hypera.Core/src/Hypera.Network`](extern/Hypera.Core/src/Hypera.Network) | `net10.0` (`Hypera.Network.dll`) | 独立プラグイン通信コネクタ：デスクトップ／サーバー向けに HTTP/SSE/WebSocket、`NetworkGuard` SSRF・DNS リバインディング防御、リダイレクト再検証・シークレットマスクを提供（`Hypera.Core` 本体はネットワーク I/O ゼロを維持） |
| [`extern/Hypera.Core/src/Hypera.LegacyPluginShim`](extern/Hypera.Core/src/Hypera.LegacyPluginShim) | `net10.0` (`Emuera.dll`) | `MinorShift.Emuera.Runtime.Utils.PluginSystem` 互換の `CALLSHARP` プラグインシム（`ISharpPluginHost` 実装） |
| [`src/Hypera.Input`](src/Hypera.Input) | `net10.0` (`Hypera.Input.dll`, `IsAotCompatible`) | 全ホスト共通の入力＆ OSK ライブラリ：W3C キー／ゲームパッド定義、STJ ソース生成による差分設定、時間駆動リピータと `SceneFocus` 状態機械、Win32 XInput プロバイダ、Skia オーバーレイ／OSK 描画、Zstd `.hime` 日中辞書 |
| [`src/Hypera.Cli`](src/Hypera.Cli) | `net10.0` (`hypera`) | CLI ツール：24-bit TrueColor ANSI 対話実行（`--input-mode` / `--seed` / `--record-replay` 対応）、`replay`（`info`/`verify`/`play`/`trim`）決定論リプレイ検証、ヘッドレス PNG 出力、`.heb` コンパイル、`.hep` パック、単一実行ファイル `HYPRBNDL` 生成 |
| [`src/Hypera.Standalone`](src/Hypera.Standalone) | `net10.0-windows10.0.19041.0` (`Hypera.Standalone.exe`) | Windows 独立デスクトップ実行クライアント：ダブルクリック自動検出、外部 Overlay 上書き、10 スロット `.hss` ステートセーブ、SkSL 画面フィルタ、変数エディタ／Side Console、`.hrp` 決定論録画・再生と最小再現パック出力、XInput ゲームパッドと `config.json` 永続化 |
| [`src/Hypera.Packager`](src/Hypera.Packager) | `net10.0-windows10.0.19041.0` (`Hypera.Packager.exe`) | Windows WPF `.hep` GUI パッケージャ：ドラッグ＆ドロップ / `%1` 自動ビルド、コンパイルオプション上書き、多言語診断出力、ヘッドレス `--cli-pack` モード |
| [`src/Hypera.Libretro`](src/Hypera.Libretro) | `net10.0` (`hypera_libretro`, NativeAOT) | 実験的 `libretro` コア（標準 C ABI 25 エクスポート）：`Hypera.Input` ベースの RetroPad 空間フォーカス＋仮想マウス、ポインタ／タッチ、UTF-32 キーボード、8 タブ 3 言語 Skia OSK＋任意 Win32 IME ダイアログ、MP3/OGG 音声デコード、`.hss` ステートセーブ |
| [`src/Hypera.Mcp`](src/Hypera.Mcp) | `net10.0` (`hypera-mcp`) | ヘッドレス対話プレイおよび自動 QA 向け stdio MCP サーバー（セッション・スクリーンショット・変数検査・`.hss` スナップショット・ログ出力の 14 ツールを提供） |
| [`src/Hypera.Views.WinForms`](src/Hypera.Views.WinForms) | `net10.0-windows10.0.19041.0` | 高 DPI 対応 WinForms ホストコントロール `HyperaSkiaControl`（`Hypera.Input`・Win32 XInput・IME 変換ガード・Skia フォーカス／OSK オーバーレイ統合） |
| [`src/Hypera.Views.Wpf`](src/Hypera.Views.Wpf) | `net10.0-windows10.0.19041.0` | 高 DPI 対応 WPF ホストコントロール `HyperaSkiaElement`（`Hypera.Input`・Win32 XInput・マウスホバー判定・Skia フォーカス／OSK オーバーレイ統合） |
| [`src/Hypera.Platform.Abstractions`](src/Hypera.Platform.Abstractions) | `net10.0` (`Hypera.Platform.Abstractions.dll`) | EF Core / SQLite 非依存のドメインモデル＆サービス契約層（`IAuthService`・`IAppCatalogService`・`IPackagePipelineService`・`IRuntimeSessionManager`・`WebAudioTracker` 等）。`Hypera.Web.UI`・サーバー・MAUI・WASM 共通基盤 |
| [`src/Hypera.Platform`](src/Hypera.Platform) | `net10.0` (`Hypera.Platform.dll`) | アプリカタログ、バージョン系列とアルゴリズム β 自動バージョン選択、並列 `.zip`→`.hep` コンパイル審査パイプライン、バイナリハッシュ評価、隔離セーブ管理、ユーザー入力設定永続化、正規 `FocusableTargetDto` / `IOskCandidateEngine`、共有バイトコードセッション管理（EF Core SQLite） |
| [`src/Hypera.Wasm.Core`](src/Hypera.Wasm.Core) | `net10.0` (`Hypera.Wasm.Core.dll`, `IsAotCompatible`) | ブラウザ非依存の WASM ランタイムコア＆プロトコル層：`PagedReadOnlyStream`（有界 LRU ページング `.hep` 読込）・`WasmRuntimeSession`・`WasmSessionRegistry`・STJ ソース生成 `WasmJsonContext`・バイナリエンベロープ |
| [`src/Hypera.Wasm`](src/Hypera.Wasm) | `net10.0` / `browser-wasm` (WebAssembly SDK) | Dedicated Web Worker ヘッドレスランタイム（`[JSExport]`/`[JSImport]` ＋ SkiaSharp/HarfBuzzSharp SIMD リンク）および依存ゼロの `@hypera/wasm` ES Module SDK（`hypera-wasm.js` / `.d.ts` / `hypera-worker.js`） |
| [`src/Hypera.Web.UI`](src/Hypera.Web.UI) | `net10.0` (Razor Class Library) | 共通 MudBlazor UI ライブラリ（Slate & Teal テーマ、即時言語切替、論理ビューポート固定 `PlayStage`、`hyperaInput.js` 統一入力、DOM 3 言語 OSK、入力設定画面／ダイアログ、WebAudio 1+10ch 同期、セーブデータ管理） |
| [`src/Hypera.Web.Wasm`](src/Hypera.Web.Wasm) | `net10.0` / `browser-wasm` (Blazor WASM PWA) | 純クライアントサイドオフライン PWA：`Hypera.Web.UI` を 100% 再利用し、IndexedDB によるカタログ・セーブ・10 スロット `.hss` ステートセーブおよびブラウザ内 `.zip` ビルド／`.hep` 起動を提供 |
| [`src/Hypera.Server`](src/Hypera.Server) | `net10.0` (ASP.NET Core Blazor Server + Cloud WASM) | マルチユーザー＆コミュニティ向けホストサーバー（既定 `http://0.0.0.0:5080`）。Cookie 認証、審査キュー、`.hep` HTTP `Range` ストリーミング配信＆クラウドセーブ同期 API（`/api/wasm/*`）を備え、`Hybrid` / `ClientWasm` / `Server` 実行モード（`/play-wasm/{appId}` サーバー CPU 負荷ゼロ実行）に対応 |
| [`src/Hypera.Maui`](src/Hypera.Maui) | `net10.0-windows10.0.19041.0` / `net10.0-android` | `.NET MAUI Blazor Hybrid` クロスプラットフォーム単体クライアント（`Hypera.Web.UI` と `Hypera.Platform` を共有、ログイン不要のローカル管理者モード、Android プレイ中の `BUTTON_B` / 戻るキー保護） |
| [`tests/Hypera.Input.Tests`](tests/Hypera.Input.Tests) | `net10.0` (xUnit) | `Hypera.Input` キー解析／競合検証、時間駆動リピータ、円形デッドゾーン、`SceneFocus` 状態機械、3 言語 OSK、`.hime` コーデックおよび C#/JS フォーカス選択一致テスト |
| [`tests/Hypera.Tests`](tests/Hypera.Tests) | `net10.0` (xUnit) | コンパイラ、多言語診断、VM ランタイム、Skia/WebP/ドットフォント描画、VFS/セーブ、オーディオ、プラグイン分離および E2E 統合テスト |
| [`tests/Hypera.Platform.Tests`](tests/Hypera.Platform.Tests) | `net10.0` (xUnit) | プラットフォーム DB、認証・認可、入力設定マイグレーション、`FocusableTargets` / メッセージスキップ、並列ビルド審査、ハッシュ評価、バージョン解決、セッションおよび HTTP 統合テスト |
| [`tests/Hypera.Packager.Tests`](tests/Hypera.Packager.Tests) | `net10.0-windows10.0.19041.0` (xUnit) | `Hypera.Packager` 引数解析、コンパイルオプション上書き、多言語診断フォーマットおよびヘッドレス `--cli-pack` 回帰テスト |
| [`tests/Hypera.Mcp.Tests`](tests/Hypera.Mcp.Tests) | `net10.0` (xUnit) | `Hypera.Mcp` セッション管理、CoW 隔離ストレージ、14 MCP ツールおよび `.hss` スナップショット往復テスト |
| [`tests/Hypera.Libretro.Tests`](tests/Hypera.Libretro.Tests) | `net10.0` (xUnit) | `Hypera.Libretro` 描画、ゲームパッド操作／仮想マウス、B 長押しスキップ、3 言語 OSK／IME ダイアログ、音声および `.hss` シリアライズ回帰テスト |
| [`tests/Hypera.Wasm.Tests`](tests/Hypera.Wasm.Tests) | `net10.0` (xUnit) | `PagedReadOnlyStream` LRU／境界、`WasmRuntimeSession`／`WasmSessionRegistry`、Skia PNG/RGBA、差分セーブ同期、`.hss`/`.hrp`、インスペクタ／Side Console／OSK およびプロトコル検証テスト |

内部バイナリ形式（`.heb` / `.hep` v1-v2 / `.hss` / `.hrp` レイアウト、命令エンコーディング、Z-order 描画パイプライン）の詳細は [`docs/architecture.md`](docs/architecture.md) を、今後のロードマップおよびネイティブプラグイン／標準ライブラリ設計は [`docs/Roadmap.md`](docs/Roadmap.md) を参照してください。

---

## ビルドとテスト

本リポジトリは独立コア [`Hypera.Core`](https://github.com/IMJoyJ/Hypera.Core) を Git Submodule（`extern/Hypera.Core`）として参照しています。クローン時は `--recursive` を付けてください：

```powershell
git clone --recursive https://github.com/IMJoyJ/Hypera.git
# すでにクローン済みの環境でサブモジュールを初期化する場合：
git submodule update --init --recursive
```

**.NET 10 SDK** が必要です（`Hypera.Maui` をビルドする場合は対象プラットフォームの MAUI ワークロードも必要です）：

```powershell
# コアサブモジュールおよびスイート／プラットフォームのテストを実行（MAUI ワークロード不要）
dotnet test extern/Hypera.Core/Hypera.Core.slnx -c Release
dotnet test tests/Hypera.Input.Tests/Hypera.Input.Tests.csproj -c Release
dotnet test tests/Hypera.Libretro.Tests/Hypera.Libretro.Tests.csproj -c Release
dotnet test tests/Hypera.Tests/Hypera.Tests.csproj -c Release
dotnet test tests/Hypera.Platform.Tests/Hypera.Platform.Tests.csproj -c Release
dotnet test tests/Hypera.Packager.Tests/Hypera.Packager.Tests.csproj -c Release
dotnet test tests/Hypera.Mcp.Tests/Hypera.Mcp.Tests.csproj -c Release

# Windows x64 NativeAOT libretro コアを発行（MSVC C++ リンカが必要）
dotnet publish src/Hypera.Libretro/Hypera.Libretro.csproj -c Release -r win-x64 -o publish/libretro-raw

# MAUI ワークロード導入済み環境でソリューション全体をビルド
dotnet build Hypera.slnx -c Release
```

---

## 統一入力・ゲームパッド・3 言語 OSK（`Hypera.Input`）

すべての対話型ホストは、純マネージド・NativeAOT 対応の共通入力基盤 [`Hypera.Input`](src/Hypera.Input) を共有しています：

- **ホスト別入力バックエンド**：
  - `Hypera.Standalone` / `Hypera.Views.WinForms` / `Hypera.Views.Wpf`：サードパーティ依存なしの Win32 **XInput**（`xinput1_4.dll` → `xinput1_3.dll` → `xinput9_1_0.dll` フォールバック、空スロットのバックオフ探索、アクティブウィンドウ厳格ゲート）。
  - `Hypera.Server`（Web）/ `Hypera.Maui`（Windows / Android）：ブラウザ W3C Gamepad API ＋ `hyperaInput.js`（ゲームパッド接続中のみ `requestAnimationFrame` を稼働し、待機時負荷ゼロ）。
  - `Hypera.Cli`：ターミナル向け軽量キーボード操作（`--input-mode <legacy|modern>`、`Ctrl` 早送りなし）。
  - `Hypera.Libretro`：RetroArch RetroPad（`Hypera.Input` 状態機械と 3 言語 Skia OSK を共有し、RetroArch 標準の `.rmp` リマップを尊重）。
- **2 モードキーボードとシームレス切替**：
  - **`Legacy`（既定）**：従来の Emuera キーボード挙動をそのまま維持します。ゲームパッドとグローバルショートカットは有効です。
  - **`Modern`**：`↑↓←→` 空間移動＋`Z` / `Space` / `Enter` 決定＋`X` / `Esc` キャンセル／長押しスキップ。`InputBox` を第一級フォーカスノードとして分離し、`INPUTS` / `ONEINPUTS` / `TINPUTS` / `TONEINPUTS` とボタンなし数値 `INPUT` はそのまま文字入力可能（`↑` で最下部ボタンへ移動、`TINPUTS` タイムアウト更新時もボタンフォーカスを保持）。ボタン付き数値 `INPUT` はボタン移動から開始し、`0-9` / `-` または `X` / `Esc` で `InputBox` へ遷移します。`BINPUT*` はボタン専用です。
  - **ゲームパッド ↔ キーボード／マウス双方向切替**：直近の物理入力デバイスを追跡し、ゲームパッド時は内蔵 OSK、キーボード／マウス時はシステム IME へ振り分けます（設定でマウスクリック時の OSK 自動表示も選択可）。OSK 表示中に物理キーボードの任意のキーを押すと、確定済みテキストを保持したまま即座に OSK を閉じ、`InputBox` へ切り替えて先頭キーを消費します。
- **キーコンフィグとプラットフォーム既定値**：
  - 全 19 アクション（移動、決定、キャンセル／スキップ、早送り、`SaveState`、`LoadState`、`SaveSlotPrev`、`SaveSlotNext`、`Undo`、スクロール、フルスクリーン）のキーボード＆ゲームパッド（同時押し含む）録音、`Xbox` / `Nintendo` プリセット、任意の `Select + R1/L1/←/→` ステートセーブ同時押しプリセット、同一スコープ競合チェックに対応。
  - **ステートセーブ既定キーはプラットフォーム別**：デスクトップ / MAUI は `F2` / `F4` / `F6` / `F7`、ブラウザ Web は `Alt+Shift+S` / `Alt+Shift+L` / `Alt+Shift+[` / `Alt+Shift+]`。差分のみを保存するため、同一 Web アカウントをデスクトップとブラウザで併用しても既定値が汚染されません。
  - 設定画面：Standalone は **`編集 → 設定...`（`Edit → Settings...`）** から `config.json` の `"input"` セクションへ保存（`"window"` と `"undo"` を保持）。Web / MAUI は **`設定 → 入力と操作`（`Settings → Input & Controls`）** またはプレイ画面ツールバーの歯車ボタンから即座に変更でき、ユーザー単位で SQLite に永続化されます。
- **内蔵 3 言語 CJK ソフトウェアキーボードと外部辞書上書き**：
  - 8 つの共通タブ：`123`、`abc`、`ABC`、`#+=`、`拼`（ピンイン変換候補バー）、`あ`（五十音＋`Ro` ローマ字→漢字変換候補バー）、`ア`、`NAME`（プリセット）。Libretro Windows 版ではネイティブ `IME` ダイアログボタンも利用可能。`L1`/`R1` で候補ページ送り、`B` は未確定の変換文字列を先にクリアしてから OSK を閉じます。
  - Zstd 圧縮 `.hime` 辞書を内蔵（初回検索時に遅延展開。Web 版はサーバー側シングルトン `IOskCandidateEngine` を直接参照し初回ダウンロードゼロ）：`zh_pinyin.hime`（約 337 KiB、Apache-2.0 AOSP `PinyinIME` 由来）および `ja_kana.hime`（約 1.36 MiB、Apache-2.0 `SudachiDict` `small_lex.csv` [BSD-3-Clause の UniDic 収録分を含む] ＋ BSD-3-Clause `Mozc` `single_kanji.tsv` 由来）。[`tools/build-ime-dicts.py`](tools/build-ime-dicts.py) でオフライン生成され、権利表記は [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt) に記載しています。
  - カスタム `zh_pinyin.hime` / `ja_kana.hime` を以下の外部上書きディレクトリに配置すると内蔵辞書より優先読み込みされます：
    - Libretro：`<system_dir>/hypera/ime/`
    - Standalone：`<saveDir>/ime/`、次に `<appBaseDir>/ime/`
    - Server / MAUI：`<dataRoot>/ime/`

---

## `hypera` CLI コマンドリファレンス

`hypera` は `Hypera.Core` の正規コンパイラおよびバイナリコーデックをそのまま利用するため、出力される `.heb` / `.hep` はランタイムと 100% バイナリ互換です：

```powershell
# バージョン確認
hypera --version

# 1. ゲームフォルダ、.heb v4 バイトコード、.hep パッケージ、または .zip を直接実行
#    --input-mode <legacy|modern> で config.json のキーボードモードを上書き可能（--input-mode=<val> 形式にも対応）
#    --allow-large-package でソフト上限を明示許可、--decode-parallelism <N> でデコード／検証並列度を指定（0=自動、1=単一スレッド）
hypera run <path> [--headless-frames <png_dir>] [--input <val>] [--input-mode <legacy|modern>] [--allow-large-package] [--decode-parallelism <N>]

# 2. ERH/ERB スクリプトを .heb v4 バイトコード（マジック "HEBC"）へ静的コンパイル
#    --profile <debug-unoptimized|debug|release>（別名 o0/o1/debug-optimized、短縮 --debug-unoptimized / --release）
#    既定で .git/.hg/.svn/.github/.vs/.vscode 等のドット始まりフォルダを除外。必要時は --include-dot-dirs（別名 --include-vcs）を指定
hypera compile <game_dir> -o game.heb [--profile <debug-unoptimized|debug|release>] [--strip-debug-statements|--no-strip-debug-statements] [--adce-elide-bounds-checks|--no-adce-elide-bounds-checks] [--force-discard-dead-arg-params|--no-force-discard-dead-arg-params] [--compact-instructions|--no-compact-instructions] [--new-random|--old-random] [--include-dot-dirs]

# 3. アセット・設定・フォントとビルド済み .heb v4 を単一 .hep v2（マジック "HEPK"、Zstd ＋ アトミック一時ファイル書込）にパック
#    compile と同一の --profile / 詳細最適化フラグに対応。--compiled-only で元ソースを除外、--exclude で任意パスを除外
#    既定でドット始まりフォルダ（VCS/IDE メタデータ）を除外。明示的に含める場合は --include-dot-dirs（別名 --include-vcs）を使用
hypera pack <game_dir> -o game.hep [--profile <debug-unoptimized|debug|release>] [--no-compress] [--compiled-only] [--strip-debug-statements|--no-strip-debug-statements] [--adce-elide-bounds-checks|--no-adce-elide-bounds-checks] [--force-discard-dead-arg-params|--no-force-discard-dead-arg-params] [--compact-instructions|--no-compact-instructions] [--include-dot-dirs] [--exclude <path>]

# 4. 24 バイトの HYPRBNDL トレイラを付与し、起動時に自動マウントされる単一実行ファイルを生成
hypera bundle game.hep --host path/to/Hypera.Standalone.exe -o Game.exe
```

> 対話実行の既定は `legacy` モードです（対象／セーブディレクトリ配下の `config.json` から `"input"` および `"undo"` を読み取り専用でロードし、既存セクションは変更しません）。`modern` では方向キー＋`Z`/`Space`/`Enter` 決定＋`X`/`Esc` 入力欄切替が利用可能です（**`Ctrl` 早送りは非対応**）。対話端末でソフト上限を超過した場合は圧縮サイズ・展開後サイズ・圧縮倍率を表示し、1 回のみ許可またはパッケージ指紋単位での記憶を選択できます（リダイレクト等の非対話時は `--allow-large-package` 未指定ならフェイルセーフ拒否）。ソースコードから直接実行する場合は、`hypera` を `dotnet run --project src/Hypera.Cli -c Release --` に置き換えてください。

---

## `Hypera.Standalone` デスクトップ実行クライアント（Windows）

`Hypera.Standalone` は、従来の Emuera と同じゼロ設定ダブルクリック起動の操作性を維持しつつ、コンパイル済みバイナリ形式を優先実行する Windows デスクトップクライアントです：

1. **ターゲット自動検出の優先順位**：
   - 実行ファイル末尾に `HYPRBNDL` トレイラが埋め込まれている場合、内蔵 `.hep` / `.heb` を最優先でマウント。
   - コマンドライン引数、またはエクスプローラーからのドラッグ＆ドロップで `.hep` / `.heb` / `.zip` / フォルダを指定して起動。
   - 引数なしで起動した場合、同フォルダ内を `<実行ファイル名>.hep` → `game.hep` → 単一の `*.hep` → 同順の `.heb` → 従来構成（`ERB/` または `CSV/`）の順に自動探索。
2. **外部 Overlay・辞書上書き**：`.hep` や `.zip` を展開することなく、同フォルダにカスタム `emuera.config` や `resources/` 配下の差分ファイルを置くだけで自動的に上書き適用されます（`--no-overlay` で無効化可能）。また `<saveDir>/ime/` または `<appBaseDir>/ime/` に `zh_pinyin.hime` / `ja_kana.hime` を配置すると内蔵 OSK 辞書を上書きできます。
3. **設定・セーブデータ**：`config.json` にウィンドウ状態（`"window"`）・アンドゥ履歴数（`"undo"`）・入力設定（`"input"`）を相互に保持したまま自動保存します。セーブデータは既定で同フォルダの `sav/` に書き出されます（`--save-dir <dir>` で変更可能）。
4. **ショートカットキーとゲームパッド設定**：メニューの **`編集 → 設定...`（`Edit → Settings...`）** から `Legacy` / `Modern` 切替や全 19 アクションのキーボード／Win32 XInput ゲームパッド割り当てを変更可能です（入力バー右端にコンパクトな `↵` / `⌨` ボタンと `NAV`/`INPUT`/`PAD` バッジを搭載）。既定キー：`F2` ステートセーブ（`.hss`）、`F4` ステートロード、`F6` / `F7` 10 スロット切替、`Ctrl+Z` / `Alt+←` アンドゥ、`F11` フルスクリーン切替、`F12` リアルタイム Debug コンソール、`Ctrl+O` パッケージを開く、`Ctrl+R` 再起動、`Ctrl+S` ログ出力、`Ctrl+M` ミュート、右クリック長押しで早送りスキップ。
5. **大容量パッケージ確認とヘッドレス検証（CI・回帰テスト用）**：
   - 対話 GUI モードでソフトリソース上限を超過した場合、圧縮サイズ・展開後サイズ・圧縮倍率・上限／実測値を示す多言語確認ダイアログを表示し、1 回のみ許可またはパッケージ指紋単位での記憶を選択できます。`--headless-smoke` 非対話モードでは既定でフェイルセーフ拒否され、`--allow-large-package` や `--decode-parallelism <N>`（`0`＝自動、`1`＝単一スレッド）を指定可能です。
   ```powershell
   Hypera.Standalone.exe <target> --headless-smoke output.png [--input 0] [--debug] [--allow-large-package] [--decode-parallelism <N>]
   ```

---

## `Hypera.Packager`・`Hypera.Libretro`・`Hypera.Mcp`

### 1. `Hypera.Packager` 独立パッケージャ（Windows）

Emuera/ERB ゲームフォルダを `.hep` v2（`.heb` v4 内包、Deflate ではなく **Zstd** 圧縮＋一時ファイル経由のアトミック書込）へコンパイル・パックする単一ファイル WPF アプリ（フォルダのドラッグ＆ドロップおよび `%1` 起動に対応）。GUI は 3 言語（`en` / `ja` / `zh-CN`）で 3 段階の `BytecodeOptimizationProfile` ドロップダウンと詳細オプトイン設定を備え、CI 向けのヘッドレス CLI モードも提供します：

```powershell
Hypera.Packager.exe --cli-pack <game_dir> -o game.hep [--profile <debug-unoptimized|debug|release>] [--debug-unoptimized|--release] [--strip-debug-statements|--no-strip-debug-statements] [--adce-elide-bounds-checks|--no-adce-elide-bounds-checks] [--force-discard-dead-arg-params|--no-force-discard-dead-arg-params] [--compact-instructions|--no-compact-instructions] [--compiled-only|--no-compiled-only] [--no-compress] [--skia-real] [--reduce-arg-on-load no|once|yes] [--function-not-found ignore|later|once|display] [--lang ja|zh-CN|en]
```

### 2. `Hypera.Libretro` RetroArch コア（NativeAOT）

`.hep` / `.heb` v4 / `.zip` を ROM イメージとして直接起動できる実験的 `.NET 10` NativeAOT `libretro` コアです（依存 DLL は `cores/hypera/` に分離配置。大規模作品での Rewind 用 `.hss` 生成による短押し取りこぼしを防ぐため、`config/Hypera/Hypera.cfg` でコア別 `rewind_enable = "false"` を同梱。巻き戻しには **`X` キー（Undo）** を推奨します）。

- **入力**：共通 `Hypera.Input` ベースの RetroPad 十字キー空間フォーカス移動（`ConsoleButtonNavigator`）＋左スティック仮想マウス、ポインタ／タッチジェスチャ、UTF-32 物理キーボード、8 タブ 3 言語内蔵 Skia OSK（`123`/`abc`/`ABC`/`#+=`/`拼`/`あ`＋ローマ字/`ア`/`NAME`、`<system_dir>/hypera/ime/*.hime` 外部辞書上書き対応）、および任意の Win32 `IME` ダイアログ（システム IME・`Ctrl+V` 対応）。
- **音声・セーブ**：純マネージド `NLayer`（MP3）＋`NVorbis`（OGG Vorbis）デコーダ内蔵。RetroArch ステートセーブは `.hss` コーデックおよび Epoch キャッシュを共有。
- **ノンブロッキング上限制御**：コアオプション `hypera_allow_large_package`（既定 `disabled` フェイルセーフ拒否 | `enabled`）および `hypera_decode_parallelism`（`auto` | `1` | `2` | `4`）を備え、ロード時にダイアログでブロックしません。
- 配置構成・操作一覧・**15 個**のコアオプション詳細は [`src/Hypera.Libretro/README.md`](src/Hypera.Libretro/README.md) を参照してください。

### 3. `Hypera.Mcp` ヘッドレス自動 QA サーバー（stdio MCP）

```powershell
dotnet run --project src/Hypera.Mcp -c Release -- [--max-sessions 4] [--allow-large-package] [--decode-parallelism <N>]
```

- 標準 stdio JSON-RPC で動作（`stdout` はプロトコルフレーム専用、全ログは `stderr` 出力）。環境変数 `HYPERA_MCP_MAX_SESSIONS` に対応。マルチセッション競合を避けるため `--decode-parallelism` の既定値は `1`、`--allow-large-package` の既定値は `false`（フェイルセーフ拒否）です。
- **14 個の MCP ツール**を提供：セッション・操作（`load_hep` [任意の `allowLargePackage` 対応、既定 `false`]、`input`、`get_screen`、`screenshot`、`list_sessions`、`end_session`）、状態検査・スナップショット出力（`inspect_vars`、`snapshot`、`restore`、`export_snapshot`、`import_snapshot`、`export_transcript`、`list_session_files`、`export_session_file`）。

---

## ホスト統合ガイド

### 1. 1 行で起動（`HyperaGameHost` —— ディレクトリ / `.hep` / `.zip` / `.heb` を自動判別）

```csharp
using Hypera.Audio;
using Hypera.Runtime;
using MinorShift.Emuera.Runtime.Utils.PluginSystem;

using var host = HyperaGameHost.Load(
    @"C:\Games\MyEraGame.hep", // フォルダ / .zip / .heb も指定可能
    new HyperaGameLoadOptions
    {
        SaveDirectory = @"C:\Games\MyEraSaves",
        AudioBackend = new CrossPlatformAudioMixer(),
        AutoStartSystemFlow = true, // 自動で BEGIN TITLE を開始
    });

// 任意：旧 CALLSHARP プラグインブリッジを接続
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

### 2. コンソール / ヘッドレス描画ホスト

`Hypera.Cli` の `AnsiConsoleHost` または `hypera run <path> --headless-frames <dir>` を利用すると、各フレームを高精細 Skia PNG として出力しつつ、24-bit TrueColor ANSI ターミナル UI で実行できます。

### 3. WinForms デスクトップホスト（`Hypera.Views.WinForms`）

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

### 4. WPF デスクトップホスト（`Hypera.Views.Wpf`）

```csharp
var host = HyperaGameHost.Load(@"C:\Games\MyEraGame", new HyperaGameLoadOptions { AutoStartSystemFlow = true });
hyperaSkiaElement.Engine = host.Engine;
hyperaSkiaElement.StartLoop();
```

### 5. .NET MAUI クロスプラットフォームホスト

MAUI ページ上に `SkiaSharp.Views.Maui.Controls.SKCanvasView` を配置し、`ViewportTransform` でタッチ・ポインタの物理座標を `engine.Viewport` 論理座標へ変換します。`PaintSurface` で `SkiaFrameCompositor.RenderScene(e.Surface.Canvas, e.Info.Width, e.Info.Height, engine.ConsoleBuffer.CaptureScene(), engine.Graphics, engine.Sprites)` を呼び出し、`IDispatcherTimer` からノンブロッキングに `engine.Step()` を進めてください。

### 6. Web / CloudEmuera マルチテナントサーバーホスト（`IDisplaySnapshotSink`）

`IDisplaySnapshotSink` を実装し、`HyperaGameLoadOptions.DisplaySink` に渡します：

```csharp
public sealed class WebSessionSnapshotSink(Action<DisplaySnapshot> pushToClient) : IDisplaySnapshotSink
{
    public void OnDisplaySnapshot(DisplaySnapshot snapshot) => pushToClient(snapshot);
}
```

入力待ちやフレーム譲歩のたびに `OnDisplaySnapshot` が呼び出されるため、サーバー側でスレッドを占有することなく、構造化された `DisplaySnapshot`（またはオフスクリーン描画フレーム）を WebSocket / SignalR 経由でブラウザへ送信し、入力受信時に `engine.SubmitInput(...)` で実行を再開できます。

---

## プラットフォームホスト・Web UI・コミュニティ言語パック

### 1. `Hypera.Server`（マルチユーザー Web ホストサーバー、既定 `0.0.0.0:5080`）

```powershell
# マルチユーザー Web サーバーを起動（既定 http://0.0.0.0:5080、データ格納先 ./data）
dotnet run --project src/Hypera.Server -c Release
```

- **ホストモード**：`PlatformHostMode.MultiUserServer`。SQLite WAL（`data/hypera.db`）および HTTP-only Cookie 認証（`/api/auth/register`、`/api/auth/login`、`/api/auth/logout`）を使用します。
- **初回ユーザー自動管理者化**：空データベースで最初に登録されたユーザーは自動的に `Admin` 権限が付与されます。一般ユーザーがアップロードした `.zip` は並列コンパイル後 `PendingReview` 審査キューへ入り、管理者が承認すると公開プールに反映されます。内包バイナリ（`.dll`/`.exe` 等）の `(SHA-256, ByteSize)` 信頼ステータス管理も備えています。
- **ストリーミングダウンロード・並列安全性・ステートセーブ API**：既定で `MaxDecodeParallelism = 1` および `AllowSoftLimitOverride = false` を適用（非信頼マルチユーザー環境でのフェイルセーフ拒否。`BytecodeModule` の内部 `SharedFunctionBindingPlan` と遅延 `Ordinal` `StringJumpTable` キャッシュは同時セッション間でロックフリー共有）。`/api/downloads/source/{submissionId}` は `AllowSourceDownload` 権限を厳密に検証し、`/api/downloads/saves/{appId}/zip` は当該アプリのユーザーセーブ一式を ZIP でエクスポートします。また `GET` / `POST /api/sessions/{sessionId}/savestate`（上限 64 MiB）で `.hss` バイナリの入出力を提供し、`Hypera.Web.UI` の 10 スロット IndexedDB / MAUI ローカルステートセーブ UI と連携します。

### 2. `Hypera.Maui`（Windows / Android ローカルクライアント）

```powershell
# Windows デスクトップ版 MAUI Blazor Hybrid クライアントを起動
dotnet run --project src/Hypera.Maui -f net10.0-windows10.0.19041.0 -c Release
```

- `Hypera.Server` と 100% 同一の `Hypera.Web.UI` および `Hypera.Platform` を共有し、`PlatformHostMode.SingleUserLocalAdmin`（ログイン不要のローカル管理者モード）で動作します。アップロードした `.zip` は並列コンパイル完了後ただちにプレイ可能になり、ソフトリソース上限超過時は圧縮サイズ・展開後サイズ・圧縮倍率を示す対話確認モーダル（1 回のみ許可／パッケージ指紋記憶）を利用できます。ステートセーブ既定キーは `F2`/`F4`/`F6`/`F7` です。
- **Android の `BUTTON_B` / 戻るキー保護**：`MainActivity` は `IPlaySessionActiveTracker` を参照し、プレイ中のみコントローラーの `Keycode.ButtonB` を WebView へ直接渡して Android の擬似 Back 遷移を消費し、コントローラー由来の `Keycode.Back` のデバウンスおよび `OnBackPressedCallback` による転送を行うことで誤終了を防止します。

### 3. `Hypera.Platform` と `Hypera.Web.UI`

- **`Hypera.Platform`**：`IAuthService`（ユーザー単位で SQLite 永続化される `InputPreferencesJson` を含む）、`IAppCatalogService`（アトミックな `ForkAppWithPackageAsync` およびバージョン順再編成対応）、`IPackagePipelineService`（起動時の並列コンパイルキュー開始と中断タスク復旧）、`IBinaryReputationService`、`IVersionResolutionService`（アルゴリズム β `KnownLanguagePriority`・`VersionPriority`・`AlwaysLastRun` 対応）、`IUserSaveService`（`(UserId, AppId)` 単位でのバージョン間セーブ共有・容量制限）、遅延ロードシングルトン `IOskCandidateEngine`（`<dataRoot>/ime/` 外部 `.hime` 上書き対応）、`IRuntimeSessionManager`（イミュータブル `BytecodeModule` と `SharedFunctionBindingPlan` / 遅延 `Ordinal` `StringJumpTable` キャッシュのロックフリー共有、サーバーキャッシュ済み `FocusableTargetDto`、切断時自動クリア付き `SetSessionMessageSkipAsync`、単一セッション排他、無限ループ防止リミッタ）を提供します。
- **`Hypera.Web.UI`**：MudBlazor ベースの Slate & Teal テーマ UI ライブラリ。`CompilerOptionsEditor` で 3 段階の `BytecodeOptimizationProfile` と 4 つの詳細オプトインフラグ（`StripDebugStatements`、`AdceElideBoundsChecks`、`ForceDiscardDeadArgParams`、`CompactInstructions`）を編集でき、`SubmissionDiagnosticsPanel` は `Info` レベルの最適化診断（`ERA1901` / `ERA1902` 等）を明確に表示します。`PlayStage.razor` は `GetSessionRenderStateAsync` / `ReadSessionAssetAsync` / `HitTestAndClickAsync` に直結し、論理ビューポート固定ステージ上で `font/*.ttf` の `@font-face` 登録、スプライト・アニメーション WebP・`g:<id>` キャンバス描画、`WebAudioTracker`（BGM 1ch＋SE 10ch）の同期、`CBGSETBMAPG` / `<img srcm>` クリック時の `RESULT:3/4/6` 反映を行います。さらに `hyperaInput.js` 統一入力、DOM 3 言語 OSK `OskOverlay.razor`（フロントエンド辞書ダウンロード不要）、`設定 → 入力と操作` タブ、およびプレイ中ツールバーの歯車ダイアログ（`InputSettingsDialog.razor`、ブラウザ既定ステートセーブキー `Alt+Shift+S`/`L`/`[`/`]`）を統合しています。

### 4. 階層型内蔵言語パックとホットリロード対応コミュニティ上書き（`locales/*.json`）

- 言語パックは責務ごとに 3 言語辞書（`en` / `ja` / `zh-CN`）を分離内蔵しています：`Hypera.Core` はコンパイラ構造化診断キー（`diag.ERA*`）と `HyperaLocalizer` エンジン（`MergeBuiltInResources` / `MergeJsonOverlay` / `TryGetExactTemplate`）のみを保持し、`Hypera.Input` が `settings.input.*`（`InputLocales.RegisterInto`）、`Hypera.Web.UI` が Web／プラットフォーム UI キー（`WebUiLocales.RegisterInto`）、`Hypera.Standalone` が独自 `Locales/*.json`（`standalone.*`）を内蔵します。Standalone は `編集 → 設定...` から表示言語を即時ホット切替（`auto` システム追従対応）して `config.json` 最上位の `"uiLanguage"` へ永続化できます（外部パックは `<exeDir>/locales/*.json`、未定義キーは `en` へフォールバック）。
- `Hypera.Server` / `Hypera.Maui` では実行時の `data/locales/<lang>.json`（例：`data/locales/ko.json`）に翻訳 JSON を配置すると、`HyperaLocalizer` が `FileSystemWatcher` で自動検知してホットリロードし、統合済みの全内蔵パックへ優先上書きしてナビゲーションバーや設定画面の言語一覧へ即時反映します（未定義キーは自動的に `ja` へフォールバック）：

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

## ライセンス（License）

`Copyright (c) 2026 JoyJ. All rights reserved.`

本プロジェクトのライセンスは現在 **All Rights Reserved**（全著作権所有）であり、現時点ではオープンソースとしての複製・改変・再配布の許諾は付与されていません。詳細は [`LICENSE`](LICENSE) をご確認ください。内蔵 3 言語 OSK の `.hime` 辞書に含まれるサードパーティ製データ資産（Apache-2.0 / BSD-3-Clause、GPL 辞書は非収録）の帰属表示およびライセンス全文は [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt) を参照してください。
