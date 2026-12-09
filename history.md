# Essential for Windows (C# / WinUI 3) 作業履歴 (Work History)

このファイルは `D:\#AI開発\大型アプリ\Essential\Windows` における設計・実装・ビルド・検証の全工程を時系列で記録するものです。
作業の開始前には必ず本ファイルの末尾を確認し、文字化け防止のため UTF-8 で記録を追記します。

---

## 2026-12-06 プロジェクト立ち上げ・移植仕様調査
- **対象**: Android版 Essential (`D:\#AI開発\大型アプリ\Essential\Android`, v0.8.1 / versionCode=36) の全機能を C# / WinUI 3 (`D:\#AI開発\大型アプリ\Essential\Windows`) へ完全移植。
- **Android版コードベース監査結果（確定）**:
  - 現行登録 16 機能ルート (`FeatureRoute`):
    1. `Downloader` (`downloader`): yt-dlp + FFmpeg、SNS別抽出ポリシー (YouTube/TikTok/Instagram/X)、HTML画像一括抽出、SSRF対策 (`PublicUrlPolicy`)
    2. `Scanner` (`scanner`): 統合スキャナー (QRスキャン + RSA-3072 XP/デザイン配布バウチャー検証 + 日本語OCR文字スキャン + Google翻訳WebView)
    3. `QrCreate` (`qr_create`): QRコード生成・PNG保存
    4. `Schedule` (`schedule`): 行程表ジェネレーター + 専用カレンダー (UTF-8 TXT / 表形式 PDF / 縦長 PNG)
    5. `Files` (`files`): ファイル参照・変換 (MP4/MOV/MKV/WebM/MP3/M4A/WAV)・フレーム切り出し・AI 6ステム音声分離 (`htdemucs-6s` ONNX)・AI画像高画質化 (`RealESRGAN x2/x4/x4v3` ONNX)
    6. `MiniGame` (`mini_game`): どすこいオンライン (`dosukoi.html` + Firebase RTDB)、マインスイーパー、Block Blast、Pocket Tetris、Snake、Word Distance、各ゲームXP加算
    7. `Routine` (`routine`): 日課・タスク管理、繰り返し計算、期限判定、XP獲得、通知スケジューリング
    8. `Mannaka` (`mannaka`): まんなか！集合地点検索 (`stations.tsv` 全駅インデックス、幾何重心、Overpass API施設検索、Leaflet地図)
    9. `NotificationLog` (`notification_log`): 通知履歴 SQLite DB (3日保持・Keep・対象アプリフィルタ)
    10. `Subscriptions` (`subscriptions`): サブスク管理 (月額/決済日/月末補正/月別カレンダー)
    11. `Tuning` (`tuning`): 楽器チューナー (7プリセット、YINピッチ検出、A4基準400-480Hz)
    12. `Run` (`run`): 歩数・距離・カロリー・日本一周47都道府県踏破マップ (`japan.json`)
    13. `LovePdf` (`love_pdf`): L❤VE PDF 7ツール (結合、画像→PDF、圧縮最適化、回転、HTML→PDF、PDF Scan Pro 書類輪郭認識/射影補正/照明均一化/OCR再構築、Word/PowerPoint/Excel/JPEG相互変換)
    14. `FastEdit` (`fast_edit`): Videodesk (マルチトラック動画タイムライン編集・21トランジション・速度カーブ・キーフレーム・タイトル・自動字幕・カラーグレーディング・背景切り抜き・書き出し)
    15. `PhotoEdit` (`photo_edit`): Photodesk (マルチレイヤー・グループ・27ブレンド・マスク・選択範囲・ブラシ/コピースタンプ/修復/ゆがみ/遠近法・HDR合成・PNG/JPG/AVIF/TIFF/PSD書き出し)
    16. `LightEdit` (`light_edit`): Lightdesk (シーン自動補正・プリセット・アルバム・検索・ヒストグラム・RAW/HDR現像)
  - 共通シェル基盤:
    - Home（エネルギー・生産性・フロー指標統合Liquid Glassヒーロー＋並び替え可能2列機能カードグリッド）
    - Features（16機能カテゴリ一覧）
    - Profile（表示名/アバター/バナー/ホーム背景編集、XP/LV1-60進捗、9段階テーマ報酬・アイコン切替、期間限定デザインQR、通知一覧、ショートカット設定、更新確認）
    - RadialMenu（円描画ジェスチャー＋キーボードショートカット対応12スロットランチャー）
    - `core-rust` 14関数（Win64 DLL `essential_core.dll` へ C-ABI 移植・P/Invoke連携）
  - 削除済みで移植対象外の旧機能: Classi、Pro Film、Stocks。
- **開発環境・方針確定（ユーザー回答）**:
  - `.NET 8 SDK` を `winget` で導入し、ビルド・単体テストまで検証する。
  - 現時点の配布・開発形態は非パッケージ `.exe` (`WindowsPackageType=None`) として直接実行可能にし、将来的な MSIX パッケージ配布にも対応可能なマニフェスト構成を同梱する。
  - デザインは 4つのデザインスキル（`anti-ui-slop`, `impeccable`, `stageshow`, `unslop`）＋ iOS/macOS 27 Liquid Glass ＋ Progressive Motion UI に準拠し、エネルギー・生産性・フロー指標をホームへ統合する。

## 2026-12-06 ビルド環境・Rust DLL・Essential.Core基盤構築
- **.NET 8 SDK 導入**: `winget install Microsoft.DotNet.SDK.8` は UAC 環境により終了コード 50 で拒否されたため、Microsoft 公式 `dotnet-install.ps1` を用いてユーザー領域 (`C:\Users\waki1\.dotnet`) へ `.NET SDK 8.0.428` を導入。
- **設計契約文書**: `PRODUCT.md` と `DESIGN.md`（Liquid Glass トークン、ニュートラルランプ、異方性キャッチライト、4pxグリッド、Progressive Motion 物理パラメータ）を作成。
- **Rust ネイティブ DLL (`native/essential-core-win`)**: Android `core-rust` の `audio_dsp.rs`, `media_inspect.rs`, `photo_dsp.rs` を移植し、`lib.rs` に C-ABI 14関数＋メモリ解放関数 (`essential_free_bytes`) を実装。`cargo test` (8/8 合格)、`cargo build --release` (`essential_core.dll` 268,800 bytes, 0 warning) 完了。
- **ソリューション・基盤実装**:
  - `Essential.Windows.sln` (`Essential.Core`, `Essential.App`, `Essential.Core.Tests`) を構築し、WinUI 3 (`WindowsAppSDK 1.6`, `Win2D 1.3.1`, `WindowsPackageType=None`) ビルドと xUnit Rust P/Invoke テスト (2/2 合格) を確認。
  - `EssentialPreferenceStore`, `EssentialNativeCore`, `XpVoucher`, `DesignVoucher`, `AppThemeCatalog`, `AppDesignAccessStore`, `AppLevelCalculator`, `AppProgressStore`, `ProfileStore`, `RadialShortcutStore`, `UpdatePolicy`, `GitHubUpdateRepository`, `ProductivityFlowEngine` を実装し、`Essential.Core` を 0 warning / 0 error でビルド成功。

## 2026-12-06 全16機能の Essential.Core エンジン実装完了
- 以下の全16機能用 C# コアエンジンを `src/Essential.Core/Features/` 配下に実装し、`dotnet build src\Essential.Core\Essential.Core.csproj` で **0 警告 / 0 エラー** のビルド成功を確認:
  1. **Downloader (`DownloaderEngine.cs`)**: `PublicUrlPolicy` SSRF防御、YouTube/TikTok/Instagram/X 抽出ポリシー、HTML画像発見 (`ImageDiscovery`)、`yt-dlp.exe` + `ffmpeg.exe` 実行・進捗監視・更新。
  2. **Scanner & QrCreate (`QrCodeService.cs`)**: `ZXing.Net` + `SkiaSharp` による QR 生成/画像デコード、Google翻訳チャンク分割＆URLビルダー。
  3. **Schedule (`ScheduleEngine.cs`)**: 行程表モデル、UTF-8 `.txt`・`PdfSharpCore` 表形式 `.pdf`・`SkiaSharp` 縦長 `.png` 生成。
  4. **Routine (`RoutineEngine.cs`)**: 繰り返し発生（毎日/平日/毎週/毎月/毎年/カスタム、月末閏日補正）、期限判定、完了記録と XP 付与連携。
  5. **Subscriptions (`SubscriptionEngine.cs`)**: 月額/決済日管理、月末補正、月別集計。
  6. **Tuning (`TuningEngine.cs`)**: 7種楽器プリセット、YINピッチ検出、`NAudio` (`WaveInEvent`) によるリアルタイム 22.05kHz マイク録音。
  7. **Run (`RunEngine.cs`)**: 日別歩数/距離/カロリー/時間記録、`japan.json` 全国47都道府県踏破進捗計算。
  8. **Mannaka (`MannakaEngine.cs`)**: `stations.tsv` 全駅インデックス、球面重心・最適駅ランキング、Overpass API 周辺施設検索。
  9. **NotificationLog (`NotificationLogStore.cs`)**: `Microsoft.Data.Sqlite` WAL モード DB（3日保持、Keep、アプリ選択）。
  10. **MiniGame (`MiniGameEngines.cs`)**: マインスイーパー、Block Blast、Pocket Tetris、Snake、プレイ時間 XP トラッカー。
  11. **Files (`FilesEngine.cs`)**: コンテナ検査 (`EssentialNativeCore`)、`ffmpeg.exe` コンテナ変換/フレーム切り出し、HuggingFace SHA-256 検証付きモデル取得、`Microsoft.ML.OnnxRuntime` による RealESRGAN 超解像 & HTDemucs-6s 6ステム分離＋Rustミックス。
  12. **LovePDF / OOXML / PDF Scan Pro (`LovePdfEngine.cs`, `OoxmlDocumentEngine.cs`, `PdfScanProEngine.cs`)**: PDF 結合・画像→PDF・圧縮・回転、`.docx`/`.pptx`/`.xlsx` 双方向OOXML生成解析、書類四角形検出・射影ワープ・24x24照明正規化・PDF書き出し。
  13. **FastEdit (`PhotoDocumentEngine.cs`, `FilmProjectEngine.cs`)**: Photodesk/Lightdesk マルチレイヤー・16種ブレンド・パラメトリックカーブ・Rust DSP・ヒストグラム・PSD PackBits書き出し；Videodesk マルチクリップタイムライン・SRT出力・Rust波形抽出・FFmpeg動画書き出し。

## 2026-12-06 WinUI 3 Liquid Glass & Progressive Motion 基盤構築
- `Themes/EssentialStyles.xaml` & `App.xaml`: ライト／ダーク対応のニュートラルランプ、3テキストロール、異方性コーナーキャッチライト境界ブラシ、等幅数値 (`Tabular`) タイポグラフィを定義。
- `UI/Motion/ProgressiveMotion.cs`: `Microsoft.UI.Composition` の物理スプリングアニメーション (`SpringVector3NaturalMotionAnimation`) による押下スケール復元 (`0.976x`)、時間差スタガー入場 (`24ms` 刻み)、連続画面遷移、OS アニメーション軽減設定自動追従を実装。
- `UI/LiquidGlass/ThemeBackdropCanvas.cs`: Win2D (`CanvasAnimatedControl`) で全10テーマの3段グラデーション・光彩・パーティクル（紫電・泡・雪結晶・炎/赤塵）・WebP線画ティント合成・ホームヒーロー背景を 60/120fps 描画。
- `UI/Navigation/RadialMenuOverlay.cs`: 円描画ジェスチャー認識および12スロット放射状ランチャーを実装。
- `Navigation/FeatureCatalog.cs`: 16機能のメタデータとホーム並び替え永続化を実装し、`Essential.App` を 0 警告 / 0 エラーでビルド確認。

## 2026-12-06 全16機能UI実装・単体テスト・実アプリ起動スモーク検証完了
- **WinUI 3 全画面・全16機能ビュー実装**:
  - `MainWindow.xaml` / `MainWindow.xaml.cs`: `DesktopAcrylicBackdrop`、下部フローティング Liquid Glass 水レンズナビゲーションバー、3タブ（Home / Features / Profile）、`RadialMenuOverlay` 円描画ジェスチャー + `Ctrl+K`、16機能ルート遷移、トースト通知を統合。
  - `Views/Shell/HomeView.cs`: Liquid Glass エネルギー・生産性・フロー指標ヒーロー（Flow Index / Energy / Productivity / 月額管理 / LV進捗）＋並び替え可能なレスポンシブ機能グリッド。
  - `Views/Shell/FeaturesView.cs` & `Views/Profile/ProfileView.cs`: 検索付き機能一覧、プロフィール（表示名・アバター・ホーム背景・LV1-60ゲージ・全10テーマ選択・yt-dlp/GitHub更新確認・お知らせ既読）。
  - `Views/Features/`: `DownloaderView.cs`, `ScannerAndQrViews.cs`, `ScheduleView.cs`, `RoutineView.cs`, `SubscriptionsView.cs`, `TuningView.cs`, `RunView.cs`, `MannakaView.cs`, `NotificationLogView.cs`, `MiniGameView.cs`, `FilesView.cs`, `LovePdfView.cs`, `FastEditViews.cs` を実装。
  - 将来 MSIX パッケージ化用の `packaging/Package.appxmanifest`、自動化スクリプト `scripts/Build-Windows.ps1`、`README.md` を追加。
- **検証時の不具合発見と修正**:
  - `RunJourney` (`RunEngine.cs`) と `ScheduledTask` (`RoutineEngine.cs`) で C# positional record の `with` 式実行時に計算プロパティ初期化子が再評価されない問題を検出し、式形式プロパティ (`=>`) へ修正。
  - `NotificationLogStore.cs` の SQLite 接続文字列へ `Pooling = false` を明示し、テスト後の即時ファイル解放・クリーンアップを実現。
- **最終検証結果 (`scripts/Build-Windows.ps1`)**:
  - Rust 単体テスト (`cargo test`): **8 passed, 0 failed**
  - Rust Release DLL (`cargo build --release`): `essential_core.dll` 生成成功（0 warning）
  - C# xUnit 単体テスト (`dotnet test`): **16 passed, 0 failed, 0 skipped**
  - WinUI 3 Debug ビルド (`dotnet build -c Debug -p:Platform=x64`): **0 警告 / 0 エラー** (`Essential.App.exe` 生成)
  - WinUI 3 Release ビルド (`dotnet build -c Release -p:Platform=x64`): **0 警告 / 0 エラー** (`Essential.App.exe` 生成)
  - 実アプリ起動スモークテスト: `Essential.App.exe` を起動し 4秒時点で `ProcessRunning=True, ExitCode=Alive` を確認後終了。

## 5. Self-Contained 配布用 exe ビルド・アイコン埋め込み・同梱検証
- アプリアイコン生成・埋め込み:
  - `src\Essential.App\Assets\themes\essential_icon.png` からマルチサイズアイコン `src\Essential.App\Assets\icons\essential.ico` (16/32/48/256px、105,249 bytes) を生成。
  - `src\Essential.App\Essential.App.csproj` に `<AssemblyName>Essential</AssemblyName>` と `<ApplicationIcon>Assets\icons\essential.ico</ApplicationIcon>` を設定。
- アセット欠落検知と補完:
  - 配布フォルダの自動検証で `Assets\dosukoi.html` の欠落を検出。併せて `ScannerAndQrViews.cs` が参照する `xp-issuer-public.txt` / `design-issuer-public.txt` も未配置だったため、`Android\app\src\main\assets\` から 3 ファイルを `src\Essential.App\Assets\` へコピー。
- ビルド・テスト・配布物生成 (`.\scripts\Build-Windows.ps1 -Configuration Release -Publish`):
  - Rust `cargo test`: **8 passed / 0 failed** (`essential_core.dll` 268,800 bytes)
  - xUnit `Essential.Core.Tests` (Release): **16 passed / 0 failed / 0 skipped**
  - WinUI 3 Release ビルド: **0 警告 / 0 エラー** (`src\Essential.App\bin\x64\Release\net8.0-windows10.0.22621.0\Essential.exe`)
  - Self-Contained 配布フォルダ発行: `dist\Essential-win-x64\Essential.exe` (377,344 bytes、配布フォルダ合計 788 ファイル / 349,570,732 bytes)
    - 主要同梱検証 OK: `essential_core.dll`, `Assets\dosukoi.html` (170,246 bytes), `Assets\xp-issuer-public.txt` (512 bytes), `Assets\design-issuer-public.txt` (512 bytes), `Assets\mannaka\stations.tsv` (711,505 bytes), `Assets\mannaka\map.html` (2,808 bytes), `Assets\run\japan.json` (165,198 bytes), `Assets\themes\essential_icon.png` (218,313 bytes), `Assets\icons\essential.ico` (105,249 bytes)
  - 配布用 ZIP 作成: `dist\Essential-0.8.1-win-x64.zip` (145,602,923 bytes)
  - 配布 `dist\Essential-win-x64\Essential.exe` 起動スモークテスト: `Start-Process` 起動後 4秒時点で `SMOKE_PID=27836`, `SMOKE_RUNNING=True` を確認後 `Stop-Process` で終了（`SMOKE_TITLE` は空白）。

## 6. WinUI 3 ネイティブ UI 全面再構築（Mica / NavigationView / ライブウィジェット / 左右対称）
- **方針転換（ユーザー指示反映）**:
  - Apple / Liquid Glass 表現、下部フローティングピルナビゲーション、およびホーム上部の背景画像・Win2D パーティクル演出を完全に撤去 (`UI\LiquidGlass` 削除)。
  - Windows 11 ネイティブの `MicaBackdrop` (`MicaKind.BaseAlt`) + 統合タイトルバー + 左 `NavigationView`（自動折りたたみ・検索統合・戻るナビ・全16機能グループ・フッター設定）へ再設計。
  - `DESIGN.md`、`Themes\EssentialStyles.xaml`、`UI\Fluent\FluentKit.cs` を WinUI 3 Fluent Design System 2 トークン（`CardBackgroundFillColorDefaultBrush`, `CardStrokeColorDefaultBrush`, `AccentButtonStyle`, `DefaultButtonStyle`, `SubtleButtonStyle`, 角丸 `4px/8px`, 等幅数値 `Tabular`）に刷新。
  - 動的幅追従中央配置 (`FluentKit.WrapCenteredPage`) と均等比率グリッドにより全画面の左右対称性を確保。
- **ホーム画面・インタラクティブウィジェット刷新 (`Views\Shell\HomeView.cs`)**:
  - 上部画像を撤去した対称ヘッダー + 4等分 (`1*:1*:1*:1*`) KPI カード（フロー指数 / エネルギー / 生産性 / 今月の固定費）。
  - 内部機能まで直接操作できる **2列×3行 (6種) ライブウィジェット** を実装:
    1. 日課トラッカー（即追加・完了チェック・XP 付与）
    2. Run & 日本一周（現在地・踏破バー・+500/+1,000/+3,000歩クイック記録）
    3. サブスク・決済予定（サービス名/金額/決済日の即時登録＋今月予定リスト）
    4. クイック QR メーカー（入力連動リアルタイム `SkiaSharp` プレビュー＋PNG保存）
    5. クイックダウンローダー（URL入力＋形式選択＋進捗表示＋直接ダウンロード）
    6. 通知ログ & クイックツール（直近履歴 Keep 切替＋主要機能 2×2 ダイレクト起動）
  - 下部に端数ゼロの 4×4 / 2×8 対称ワークスペース（並べ替えモード対応）。
- **シェル・機能一覧・プロフィール・全16機能ビューの内部 UI 刷新**:
  - `FeaturesView.cs`: カテゴリ絞り込みバー + 検索 + 対称 2列カード。
  - `ProfileView.cs`: 対称設定パネル + 5×2 テーマ報酬ギャラリー + RadialMenu 12スロット表示。
  - `Views\Features\*.cs` 全13ファイル: `FluentKit` + `InfoBar` + 均等グリッド（`SubscriptionsView` に 7列月間決済カレンダー追加、`TuningView` に Win2D 精密針セントメーター追加、`MiniGameView` を 3×2 対称メニュー＋対称盤面へ刷新、`FastEditViews` / `FilesView` / `LovePdfView` / `MannakaView` / `RunView` / `ScheduleView` / `RoutineView` / `ScannerAndQrViews` / `DownloaderView` / `NotificationLogView` すべて左右対称2列/均等配置へ再構築）。
- **再ビルド・テスト・exe 検証結果 (`.\scripts\Build-Windows.ps1 -Configuration Release -Publish`)**:
  - Rust `cargo test`: **8 passed / 0 failed**
  - xUnit `Essential.Core.Tests` (Release): **16 passed / 0 failed / 0 skipped**
  - WinUI 3 Release ビルド (`Essential.App`): **0 警告 / 0 エラー** (`src\Essential.App\bin\x64\Release\net8.0-windows10.0.22621.0\Essential.exe`)
  - Self-Contained 配布 exe: `dist\Essential-win-x64\Essential.exe` (377,344 bytes)
  - 配布用 ZIP: `dist\Essential-0.8.1-win-x64.zip` (145,624,892 bytes)
  - 起動スモークテスト: `dist\Essential-win-x64\Essential.exe` を起動し 4秒時点で `SMOKE_PID=24784`, `SMOKE_RUNNING=True` を確認後終了。

## 7. タイトルバーアイコン修正・Downloader 仕様改修・FastEdit 系削除
- **タイトルバー左上修正 (`MainWindow.xaml`, `MainWindow.xaml.cs`)**:
  - 左上アイコンを `FontIcon` から実 Essential アプリアイコン画像 (`Assets\themes\essential_icon.png` / ダーク時 `essential_icon_dark.png`) へ変更。
  - タイトルバー横のテーマ名表示 (`TitleBarThemeText` / `"Essential Default"`) を削除。
- **`Videodesk / Photodesk / Lightdesk` 完全削除**:
  - `Views\Features\FastEditViews.cs` および `Core\Features\FastEdit\` を削除し、`FeatureCatalog.cs` / `MainWindow.xaml.cs` / `FeaturesView.cs` / `HomeView.cs` / `AppShellContext.cs` / `FeatureEnginesTests.cs` を全13機能構成へ整理（ホームのワークスペース 13 枚目カードも全幅スパンで左右対称を維持）。
- **ダウンローダー詳細仕様改修 (`DownloaderEngine.cs`, `DownloaderView.cs`, `HomeView.cs`)**:
  - URL 入力欄にアイコンのみのクリップボード貼り付けボタン (`\uE77F`) を追加（`DownloaderView` と `HomeView` クイックダウンローダーの両方）。
  - **Video**: 品質 `480p / 720p / 1080p / 4K / 8K`、形式 `mp4 / avi / mov / mkv / webm`、コーデック H.264 固定（`vcodec:h264` 優先 + `-c:v libx264`）。
  - **Audio**: 形式 `mp3 / aac / flac / wav / ogg`（`ogg` は `yt-dlp` 互換の `vorbis` 指定へマッピング）。
  - **Image**: 品質 `FHD / WQHD / 4K / 8K`、形式 `jpeg / png / webm`（`webm` は FFmpeg `libvpx-vp9` 変換対応）。かつ **「公開画像を探索」実行後に画像が1件以上選択されている場合のみ「ダウンロード開始」をクリック可能** に制御（URL変更・空状態で再ロック）。
  - **GIF**: 種類へ `GIF` を追加し、品質「最高 (固定)」・形式「GIF (固定)」で選択不可ロック、実行時は `yt-dlp` 最高画質ソース取得後に FFmpeg `palettegen/paletteuse` で GIF 変換。
- **検証結果 (`.\scripts\Build-Windows.ps1 -Configuration Release -Publish`)**:
  - Rust `cargo test`: **8 passed / 0 failed**
  - xUnit `Essential.Core.Tests`: **17 passed / 0 failed / 0 skipped**（`Downloader仕様のVideo_Audio_GIF引数が正しく構築される` を追加）
  - WinUI 3 Release ビルド (`Essential.App`): **0 警告 / 0 エラー**
  - Self-Contained 配布 exe: `dist\Essential-win-x64\Essential.exe` (377,344 bytes)
  - 配布用 ZIP: `dist\Essential-0.8.1-win-x64.zip` (145,599,146 bytes)
  - 起動スモークテスト: `dist\Essential-win-x64\Essential.exe` を起動し 4秒時点で `SMOKE_PID=33968`, `SMOKE_RUNNING=True` を確認後終了。

## 8. 起動高速化（ReadyToRun AOT 事前コンパイル・並列プリロード・重複 I/O 解消）
- **ネイティブ事前コンパイル & PGO (`Essential.App.csproj`, `Essential.Core.csproj`, `Build-Windows.ps1`)**:
  - `PublishReadyToRun=true` (`PublishReadyToRunEmitSymbols=false`)、`TieredCompilation=true`、`TieredPGO=true` を有効化し、Self-Contained 公開時に IL のコールド JIT 遅延を削減。
- **バックグラウンド並列ウォームアップ & 遅延活性化解消 (`App.xaml.cs`, `MainWindow.xaml.cs`)**:
  - `App()` コンストラクタで `Task.Run` により `EssentialPreferenceStore("appearance")`、`RunStore.LoadJapanPrefectures()`、`TaskStore`、`SubscriptionStore`、`NotificationLogStore` を XAML リソース展開と並列で先行初期化。
  - `MainWindow` で不要な初期画面の二重 `Refresh()` を解消し、ウィンドウを即時表示してから高優先ディスパッチャでホーム構築・低優先バックグラウンドで `AwardAppUpdate` を実行。
- **コアデータ読込・SQLite・都道府県マスタのキャッシュ化 (`EssentialPreferenceStore.cs`, `RunEngine.cs`, `NotificationLogStore.cs`, `HomeView.cs`)**:
  - `EssentialPreferenceStore.Open`: 初回以降 `Directory.CreateDirectory` の重複システムコールを回避。
  - `RunStore.LoadJapanPrefectures` / `LoadJapanMap`: `ConcurrentDictionary` キャッシュとポリゴン座標をパースしない軽量47都道府県メタデータ読込を追加し、`HomeView` で不要な 165KB JSON ポリゴン展開を排除。
  - `NotificationLogStore`: プロセス内で初期化済み DB パスを記録し、リフレッシュ毎の SQLite `PRAGMA` / `CREATE TABLE IF NOT EXISTS` DDL 実行を排除。
  - `HomeView.ReloadSnapshotOnce`: KPI・ウィジェット・ワークスペース間の重複ストア読込を1パスへ統合。
- **ビルド・テスト・起動計測結果**:
  - Rust `cargo test`: **8 passed / 0 failed**
  - xUnit `Essential.Core.Tests` (Release): **17 passed / 0 failed / 0 skipped**
  - WinUI 3 Release ビルド (`Essential.App`): **0 警告 / 0 エラー**
  - Self-Contained 配布 exe: `dist\Essential-win-x64\Essential.exe` (377,344 bytes) / ZIP: `dist\Essential-0.8.1-win-x64.zip` (164,347,104 bytes、ReadyToRun ネイティブイメージ同梱)
  - `MainWindowHandle` 到達時間実測 (`Start-Process`):
    - 最適化前: **432 ms**
    - 最適化後: **325 ms**（公開直後1回目）／ **217 ms**（2回目）／ **219 ms**（3回目）、起動350ms後も全試行生存を確認後終了。

## 9. 機能整理（Run・通知ログ・クイックランチャー削除）、60fps 固定、まんなか！忠実移植、プロフィール整理、Progressive Motion 深化
- **削除した機能・UI**:
  - **Run**: `Views\Features\RunView.cs`, `Core\Features\Run\`, `Assets\run\` を削除し、シェル・ホーム・機能一覧・ウォームアップから完全除外。
  - **通知ログ**: `Views\Features\NotificationLogView.cs`, `Core\Features\NotificationLog\` を削除し、全画面・プリロードから除外。
  - **クイックランチャー (RadialMenu / Ctrl+K)**: `UI\Navigation\RadialMenuOverlay.cs`, `Core\Shortcuts\` を削除し、`MainWindow` オーバーレイ・検索プレースホルダーから除外。
  - **レベル報酬 UI のバックアップとアプリ上からの削除**:
    - バックアップ先: `D:\#AI開発\大型アプリ\Essential\Windows\backups\level-rewards-backup\`（`AppThemeCatalog.cs`, `AppDesignAccessStore.cs`, `AppProgressStore.cs`, `AppLevelCalculator.cs`, `DesignVoucher.cs`, `XpVoucher.cs`, `ProfileView.cs.bak`, `Assets\themes\*` 全26ファイル保存）。
    - アプリ上から 10 種レベル報酬テーマギャラリーおよび `.webp` テーマアート (`Assets\themes\*.webp`) を削除し、`ProfileView` のテーマは **ライトモード／ダークモード** のみに整理。
- **ダウンローダー動画 60fps 固定 (`DownloaderEngine.cs`, `DownloaderView.cs`, `HomeView.cs`)**:
  - Video 時の `yt-dlp` フォーマット選択へ `[fps<=60]`・ソート `fps:60`・FFmpeg `-c:v libx264 -r 60` を適用し、UI 注記を「コーデック: H.264 固定 · フレームレート: 60fps 固定」へ更新。
- **まんなか！ Android 版忠実移植 (`MannakaEngine.cs`, `MannakaView.cs`)**:
  - `MeetingPlanLogic` / `MeetingPlanStore`（集合日時：今日/明日/明後日、-30/-5/+5/+30＋6時刻プリセット、遊び：カラオケ/公園/ごはん＋自由入力、参加者別名前/駅まで徒歩分/最寄り駅、最長距離最小化 Top3、参加者別距離＋最長バッジ、Leaflet `map.html` `render(points, selected, palette)` + `essential://candidate/{i}` マーカー切替、周辺2.5km Overpass API・条件変更・再検索、Googleマップ検索リンク、予定コピー・お気に入り(20件)・履歴(10件)・出典/ライセンス表示）を移植。
- **プロフィール改修 (`ProfileView.cs`) & Progressive Motion 深化 (`ProgressiveMotion.cs`, `FluentKit.cs`, `TuningView.cs`, `HomeView.cs`, `MiniGameView.cs`)**:
  - `ProfileView`: レベルバー（`LV` バッジ＋滑らか補間 `ProgressBar`＋次レベル XP）・表示名保存（ボタン/Enter対応）・ライト/ダーク2択・モーション速度プリセット (`0.75x / 1.0x / 1.3x`)・モーション軽減を実装。
  - `ProgressiveMotion`: 速度倍率対応、カード向けポインター位置追従 `PointLight` キャッチライト＋方向性微動＋中断可能スプリング (`AttachInteractiveCard`)、2D 座標距離ベースの波紋スタガー (`AnimateSpatialStagger`)、スクロール連動ヘッダー (`AttachScrollLinkedHeader`)、`ProgressBar` 指数減衰アニメーション (`AnimateProgressValue`)、`TuningView` 120Hz 物理減衰針を追加。
  - 全 11 機能へ整理（`HomeView` 4等分 KPI＋2×2 ライブウィジェット＋`4+4+3` 対称ワークスペース）。
- **最終検証結果 (`.\scripts\Build-Windows.ps1 -Configuration Release -Publish`)**:
  - Rust `cargo test`: **8 passed / 0 failed**
  - xUnit `Essential.Core.Tests` (Release): **15 passed / 0 failed / 0 skipped**（`まんなか` 忠実移植テスト・Video 60fps/H.264 テスト含む）
  - WinUI 3 Release ビルド (`Essential.App`): **0 警告 / 0 エラー**
  - Self-Contained 配布 exe: `dist\Essential-win-x64\Essential.exe` (377,344 bytes)
  - 配布用 ZIP: `dist\Essential-0.8.1-win-x64.zip` (145,978,701 bytes)
  - 起動スモーク計測 (`Start-Process`): 1回目 `283 ms` / 2回目 `186 ms` (`HANDLE=True`, `ALIVE_AFTER_500MS=True`) を確認後終了。
- **未確認事項（環境・実操作境界）**:
  - 物理マイク実音声でのチューナー物理針挙動、物理カメラ/外部URL (`yt-dlp` / `ffmpeg` 実ダウンロード / Overpass API / HuggingFace / Firebase どすこい)、および画面目視での手動UI・モーション操作は実機操作での確認対象。

## 10. ホバー時透過過剰の解消・光沢スポット＆虹色プリズム枠実装
- **変更理由・原因**:
  - `ProgressiveMotion.AttachInteractiveCard` で `Composition` `PointLight` を `AmbientLight` 併用なしで `Visual` に直接ターゲットしていたため、ホバー時にカード全体が暗く沈み背景が透けて見えていた。また `CardBackgroundFillColorDefaultBrush`（ダーク時 `#0DFFFFFF` 等）も透け感を強めていた。
- **変更ファイルと実装内容**:
  - `src\Essential.App\Themes\EssentialStyles.xaml`:
    - `EssentialCardFillBrush` / `EssentialCardSecondaryFillBrush` / `EssentialCardStrokeBrush` を高コントラストかつ不透明感のある値に調整（Light: `#F2FFFFFF` / `#E6F5F7FA` / `#18000000`、Dark: `#E6252830` / `#D91D2027` / `#24FFFFFF`）。
    - `EssentialFluentCardStyle` / `EssentialFluentSecondaryCardStyle` を上記ブラシ参照・`BorderThickness="1.5"` へ統一。
  - `src\Essential.App\UI\Motion\ProgressiveMotion.cs`:
    - `PointLight` のカード直接ターゲットを廃止。
    - `AttachHoverGlowRim(Border border, bool secondarySurface = false)` および内部 `HoverGlowController` を新設し、既存の `AttachInteractiveCard` からも自動利用するよう統合。
    - ホバー時に不透明なベース色を保ったままカーソル中心へ向けて輝度を上げる `RadialGradientBrush` スポットライトと、カーソル方向・時間経過に応じて滑らかに回転する7ストップ虹色 `LinearGradientBrush` 枠線（`BorderBrush`）を付与。テーマ切替（Light/Dark）と通常時のスタイル自動復元に `ClearValue`＋`ActualThemeChanged` で追従。
    - 調整可能パラメータとして `RainbowGlowIntensity`（既定 `1.0`）、`RainbowOrbitSpeed`（既定 `0.045`）を追加。
  - `src\Essential.App\UI\Fluent\FluentKit.cs`:
    - `CreateCard` を `EssentialFluentCardStyle` / `EssentialFluentSecondaryCardStyle` と `BorderThickness(1.5)` ベースに統一。
    - `CreateWidgetCard` および非タップ版 `CreateSymmetricMetricCard` にも `ProgressiveMotion.AttachHoverGlowRim` を付与し、全ウィジェット・指標カード・タイルで統一した光沢スポット＆虹色枠が機能するよう統一。
- **検証結果（全編集後再実行）**:
  - Rust (`cargo test`): **8 passed / 0 failed**
  - C# Core (`dotnet test` - `Essential.Core.Tests`): **15 passed / 0 failed / 0 skipped**
  - WinUI 3 Release ビルド (`Essential.App`): **0 警告 / 0 エラー**
  - Self-Contained 配布 exe: `dist\Essential-win-x64\Essential.exe` (377,344 bytes)
  - 配布用 ZIP: `dist\Essential-0.8.1-win-x64.zip` (145,985,376 bytes)
  - 起動スモーク計測 (`Start-Process`): 1回目 `275 ms` / 2回目 `187 ms` (`HANDLE=True`, `ALIVE_AFTER_500MS=True`) を確認後終了。
- **未確認事項（環境・実操作境界）**:
  - 実際のマウスカーソル操作によるウィジェット／カードの光沢スポット追従および虹色枠アニメーションの視覚確認は実機デスクトップ上での確認対象。

## 11. ダウンローダー保存先のDownloads変更・PARTファイル生成抑止
- **変更理由・原因**:
  - 既定保存先が `Downloads\Essential` になっていた点、および `BuildYtDlpArguments` に `--no-part` が未設定かつ保存先へ直接出力していたため、ダウンロード中・再試行時（Android クライアントフォールバック等）に `.part` や中間ファイルが保存先に生成・残留しうる状態だった点を修正。
- **変更ファイルと実装内容**:
  - `src\Essential.Core\Features\Downloader\DownloaderEngine.cs`:
    - `YtDlpDownloadEngine.DefaultOutputDirectory` を `Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")` へ変更。
    - `SiteDownloadPolicy.BuildYtDlpArguments` に `--no-part` と `--no-keep-video` を追加。
    - `YtDlpDownloadEngine.DownloadAsync` を一時ステージングディレクトリ（`Path.GetTempPath()/essential_dl_*`）方式へ変更。フォールバック再試行前に一時ディレクトリを掃除し、完了後は `SelectFinalOutputFiles` によって `.part` / `.part-Frag*` / `.ytdl` / `.tmp` / `.temp` / `.json` 等の中間・付属ファイルを厳密に除外し、指定形式の完成ファイルだけを重複回避付きで `Downloads` へ移動、`finally` で一時ディレクトリを削除する設計に統一。
  - `tests\Essential.Core.Tests\FeatureEnginesTests.cs`:
    - `--no-part` / `--no-keep-video` 引数検証を追加、および `Downloader保存先はDownloads直下でPARTや中間ファイルを除外し指定形式のみ抽出する` テストを追加。
- **検証結果（全編集後再実行）**:
  - Rust (`cargo test`): **8 passed / 0 failed**
  - C# Core (`dotnet test` - `Essential.Core.Tests`): **16 passed / 0 failed / 0 skipped**
  - WinUI 3 Release ビルド (`Essential.App`): **0 警告 / 0 エラー**
  - Self-Contained 配布 exe: `dist\Essential-win-x64\Essential.exe` (377,344 bytes)
  - 配布用 ZIP: `dist\Essential-0.8.1-win-x64.zip` (145,989,134 bytes)
  - 起動スモーク計測 (`Start-Process`): 1回目 `270 ms` / 2回目 `186 ms` (`HANDLE=True`, `ALIVE_AFTER_500MS=True`) を確認後終了。
- **未確認事項（環境・実操作境界）**:
  - 外部動画 URL とローカル配置 `yt-dlp.exe` / `ffmpeg.exe` を用いた実ダウンロードによる `Downloads` フォルダの保存挙動は実機環境での確認対象。

## 12. オリジナル Gzip（GPU 協調 CGA1・ZIP・wgpu + WGSL 圧縮・展開エンジン）開発＆プロフィール設定追加
- **変更内容・実装構成**:
  - **Rust ネイティブエンジン (`native\essential-core-win\src\gzip_engine\`)**:
    - `cga1.rs`: 仕様書準拠の CGA1 バイナリ形式（16B ヘッダ、20B フレームヘッダ、24B 終端、CRC-32/ISO-HDLC `0xEDB88320`、Codec 0 生データ、Codec 1 16B固定長共有辞書＋最大128独立セクション＋4B境界制御、空/切断/重複終端/余分バイト/上限超過検証）を実装。
    - `gpu.rs` + `shader_encode.wgsl` + `shader_decode.wgsl`: `wgpu 24.0` + WGSL コンピュートシェーダーによるセクション並列エンコード＆デコード（`u32` ワードパッキング出力、オープンアドレス辞書ハッシュ索引、ステージング読み戻し、時間計測、`COZIP_DISABLE_GPU=1` 対応）。
    - `scheduler.rs`: CPU (`rayon`) + GPU (`wgpu`) 協調スケジューリング（先読み8チャンク/バッチ4件/256 MiB予算/1 MiB GPU閾値/世代管理付き Auto CPU フォールバック）。
    - `zip_archive.rs`: 標準 ZIP (Deflate / Store / ZIP64) 作成・展開・検査・検証＋ Zip Slip 厳格防御（`..`、ドライブ名、UNC、NUL、Windows予約名、シンボリックリンク、重複衝突拒否）。
    - `mod.rs` & `src\bin\essential_gzip.rs`: `encode`/`decode`/`inspect`/`verify` ストリーム API、既存上書き禁止のアトミック一時公開、CLI (`pack`/`unpack`/`inspect`/`verify`/`gpu-info`/`bench`) を実装。
  - **C-ABI & .NET 連携 (`src\lib.rs`, `EssentialNativeCore.cs`, `src\Essential.Core\Features\Gzip\GzipEngine.cs`)**:
    - `CORE_VERSION = 4`、6つの `essential_gzip_*` C-ABI 関数を追加し、C# から非同期でプローブ・圧縮・展開・構造検査・完全性検証・ベンチマーク比較を実行可能に統合。
  - **プロフィール設定 & オリジナル Gzip スタジオ UI**:
    - `AppShellContext.cs`: `OriginalGzipEnabled`（既定 `true`）、`OriginalGzipBackend`（既定 `Auto`）、`OpenProfile()` を追加。
    - `ProfileView.cs`: **「オリジナル Gzip (GPU 超高速圧縮・展開)」ON/OFF トグルスイッチ**、実行バックエンド選択、GPU デバイス情報カード（`ProbeGpuAsync`）、および「オリジナル Gzip スタジオを開く」導線を左右対称2列カードで追加。
    - `FeatureCatalog.cs`, `FeaturesView.cs`, `MainWindow.xaml.cs`, `Views\Features\GzipView.cs`: 12番目の機能 `FeatureRoute.Gzip` として統合（ホームワークスペースが 4×3=12 の完全対称配置に整理）。圧縮/展開/検査/検証ワークフロー、プロフィール OFF 時の安全制限＆ワンクリック ON 案内、CPU vs GPU 実測ベンチマーク比較ラボを実装。
  - **テスト追加 (`tests\Essential.Core.Tests\`)**:
    - `NativeCoreTests.cs`: コアバージョン期待値を 4 へ更新。
    - `FeatureEnginesTests.cs`: プロフィール ON/OFF バックエンド制御＋CGA1 圧縮・検査・検証・展開往復テストを追加。
- **検証結果（全編集後再実行）**:
  - Rust (`cargo test`): **14 passed / 0 failed**（CRC-32 ゴールデン、CGA1 境界/破損/乱数、実機 `AMD Radeon RX 9070 XT` での CPU⇄GPU 4経路 SHA-256 一致、ZIP Unicode・空ディレクトリ・Zip Slip 拒否を含む）
  - C# Core (`dotnet test` - `Essential.Core.Tests`): **17 passed / 0 failed / 0 skipped**
  - WinUI 3 Release ビルド (`Essential.App`): **0 警告 / 0 エラー**
  - Self-Contained 配布 exe: `dist\Essential-win-x64\Essential.exe` (377,344 bytes) / `essential_core.dll` (5,512,704 bytes) / `tools\essential-gzip.exe` (5,492,736 bytes)
  - 配布用 ZIP: `dist\Essential-0.8.1-win-x64.zip` (150,253,991 bytes)
  - CLI (`tools\essential-gzip.exe`) 実機 GPU 確認: `AMD Radeon RX 9070 XT (Vulkan / DiscreteGpu / Driver 26.10.1)`、8 MiB ベンチマーク `sha256_matched=true`（CPU 圧縮 `672.3 MiB/s` / 展開 `1633.7 MiB/s`、GPU 圧縮 `88.3 MiB/s` / 展開 `216.8 MiB/s`、圧縮率 `32.1%`）
  - 起動スモーク計測 (`Start-Process`): 1回目 `282 ms` / 2回目 `217 ms` (`HANDLE=True`, `ALIVE_AFTER_500MS=True`) を確認後終了。
- **未確認事項（環境・実操作境界）**:
  - WinUI 3 画面上でのプロフィール Gzip トグル操作および大容量（複数 GiB 級）実ファイルのドラッグ／UI ピッカー経由実行は実機 GUI 操作での確認対象。なお、仕様書第7章のベンチマーク設計指針の通り、小〜中サイズ（8 MiB）の単発メモリベンチではデータ転送・バッファ確保コストにより CPU 並列の方が高速となるため、`Auto` では 1 MiB 以上の協調・大容量処理およびプロフィール ON/OFF 制御で適切に切り替える運用としている。

## 13. Windows 11 エクスプローラー 右クリックメニュー第1階層（モダンコンテキストメニュー）対応
- **変更内容・技術構成（添付画像の PowerToys / Adobe 同一枠対応）**:
  - **軽量 Rust COM Shell Extension DLL (`native\essential-gzip-shell\src\lib.rs`)**:
    - `windows 0.58.0` を用いて `IClassFactory`, `IExplorerCommand`, `IEnumExplorerCommand` (`CLSID_ESSENTIAL_GZIP = {E55E1701-6F8A-4D2B-9A3C-8D4F12A0C701}`) を実装。
    - Windows 11 エクスプローラーの第1階層に **「Essential Gzip」**（アイコン付き・サブメニュー形式）を表示し、選択ファイル/フォルダに応じて4つのサブコマンド（`超高速圧縮 (.cga · GPU協調 / CPUモード)`、`ZIP 圧縮 (.zip)`、`展開 / 復元` [アーカイブ選択時のみ表示]、`Essential Gzip で開く`）を提供。
    - プロフィール設定 (`%LocalAppData%\Essential\prefs\appearance.json`) の `original_gzip_enabled` を読み取り、ON 時は `--backend auto`、OFF 時は `--backend cpu` を自動で渡して `tools\essential-gzip.exe` を非同期実行。
  - **Windows 11 Sparse Package & 署名 (`packaging\GzipContextMenu\AppxManifest.xml`, `scripts\Build-ContextMenuMsix.ps1`, `scripts\Register-ContextMenu.ps1`)**:
    - `uap10:AllowExternalContent=true` + `desktop4:FileExplorerContextMenus` (`desktop5:ItemType="*" / "Directory"`) + `com:SurrogateServer` で `Essential.Gzip.ContextMenu.msix` を `makeappx.exe` 生成・`signtool.exe` SHA-256 署名（公開証明書 `.cer` 同梱）。
    - `Register-ContextMenu.ps1` は非管理者ユーザーへ登録するため、証明書インポートのみ必要な場合 `-CertOnly` で UAC 昇格し、`Add-AppxPackage -ExternalLocation` は呼び出し元ユーザーセッションで実行する設計とした。
  - **アプリ連携 (`AppShellContext.cs`, `MainWindow.xaml.cs`, `GzipView.cs`, `ProfileView.cs`, `GzipContextMenuManager.cs`)**:
    - `--gzip <path>` コマンドライン引数で直接 `GzipView` を開いて入力欄にパスを自動設定可能に対応。
    - `ProfileView` 内の「オリジナル Gzip 設定」へ `PackageManager` による登録状態表示と「Windows 11 右クリックメニューに登録 / 解除」ボタンを追加。
    - `Essential.App.csproj` と `Build-Windows.ps1` を更新し、ビルド時・Publish 時に全必要ファイルを自動生成・同梱。
- **検証結果（全編集後再実行）**:
  - Rust (`essential-core-win` `cargo test`): **14 passed / 0 failed**
  - Rust COM Extension (`essential-gzip-shell` `cargo test`): **1 passed / 0 failed** (`com_factory_creates_root_explorer_command_with_four_subcommands`)
  - C# Core (`dotnet test` - `Essential.Core.Tests`): **17 passed / 0 failed / 0 skipped**
  - WinUI 3 Release ビルド (`Essential.App`): **0 警告 / 0 エラー**
  - 配布物同梱検証 (`dist\Essential-win-x64\`):
    - `Essential.exe` (377,344 bytes)
    - `essential_core.dll` (5,512,704 bytes)
    - `essential_gzip_shell.dll` (173,568 bytes)
    - `Essential.Gzip.ContextMenu.msix` (222,314 bytes)
    - `Essential.Gzip.ContextMenu.cer` (778 bytes)
    - `Register-ContextMenu.ps1` (2,290 bytes)
    - `tools\essential-gzip.exe` (5,492,736 bytes)
    - 配布 ZIP: `dist\Essential-0.8.1-win-x64.zip` (150,573,017 bytes)
  - 起動スモーク計測 (`Start-Process`): 1回目 `293 ms` / 2回目 `184 ms` (`HANDLE=True`, `ALIVE_AFTER_500MS=True`) を確認後終了。
- **未確認事項（環境・実操作境界）**:
  - 本検証環境は自己署名証明書の管理者信頼ストア登録（`Cert:\LocalMachine\TrustedPeople` / `Root`、非昇格 `Add-AppxPackage` は `0x800B0109` 確認済み）が必要な設定のため、実際の UAC 承認を伴う `Register-ContextMenu.ps1` 実行（または設定画面の「Windows 11 右クリックメニューに登録」ボタン押下）および Windows 11 エクスプローラー上での視覚表示・実クリック動作はユーザー環境での実行確認対象。

## 14. 右クリックメニュー登録失敗 (`0x80073CF6` / `0x80070002`) の原因特定と修正・実登録確認
- **原因特定 (`Microsoft-Windows-AppXDeploymentServer/Operational` イベントログ調査)**:
  - ユーザーによる UAC 証明書承認は成功していたものの、`AppxManifest.xml` の `<uap:SplashScreen Image="Assets\StoreLogo.png" />` において、`ExternalLocation` (`dist\Essential-win-x64`) 側に `Assets\StoreLogo.png` が無かったため、Windows 11 デプロイ時にエラー `0x80073CF6 / 0x80070002`（スプラッシュ画面画像 `[StoreLogo.png]` 不在）で登録がロールバックされていた。
- **修正内容**:
  - `packaging\GzipContextMenu\AppxManifest.xml`: 全ロゴ属性を実在する共通パス `Assets\themes\essential_icon.png` へ統一し、不要な `<uap:SplashScreen>` 要素を撤去。
  - `scripts\Build-ContextMenuMsix.ps1`: MSIX 内および `$TargetDir` 双方に `Assets\themes\essential_icon.png` を同一相対パスで配置するよう修正。
  - `src\Essential.App\UI\Platform\GzipContextMenuManager.cs`: 証明書信頼不足 (`0x800B0109` / `0x80073CF0`) 以外のデプロイエラーを正確にエラー詳細付きで例外返却するよう改善。
  - `scripts\Build-Windows.ps1`: 配布フォルダ実行中ロック時にフォルダ削除途中で破損しないよう、`Remove-Item` 前のプロセス実行チェックを追加。
- **検証結果**:
  - Rust (`essential-core-win`: **14 passed**, `essential-gzip-shell`: **1 passed**)、C# Core (`Essential.Core.Tests`: **17 passed / 0 failed**)、WinUI 3 Release ビルド (**0 警告 / 0 エラー**)。
  - 修正済み `Essential.Gzip.ContextMenu.msix` を再生成して `Add-AppxPackage -ExternalLocation` を実行し、`Get-AppxPackage -Name "Essential.Gzip.ContextMenu"` にて `Essential.Gzip.ContextMenu_0.8.1.0_x64__sfdtdxecz83hr` (`Status : Ok`) として **登録成功** を確認。
  - 実行中ロックを避けつつステージング発行から `dist\Essential-win-x64` の `Assets` (19ファイル) を完全復元。
  - `bin\x64\Release\...\Essential.exe` 起動スモーク確認 (`ALIVE_AFTER_500MS=True`)。

## 15. 複数ファイル1ZIP化・二重ネスト防止まとめ展開・専用進捗ウィンドウ（自動クローズ）実装
- **変更内容**:
  - **Rust コア (`zip_archive.rs`, `scheduler.rs`, `mod.rs`, `lib.rs`)**:
    - `zip_archive::pack_zip_paths` と `pack_paths` を追加し、複数選択されたファイル・フォルダを 1 つの `.zip` へ格納（ZIP 圧縮前の総バイト数事前計算による正確な進捗報告対応）。
    - `unpack_paths` と `unwrap_redundant_single_root` を追加し、複数アーカイブを 1 つの指定フォルダへまとめて展開。さらにアーカイブ直下に単一の非空フォルダや展開先と同名フォルダの重複ラッパー（ファイル→ファイル→中身）がある場合は自動フラット化して二重フォルダを解消。
    - `essential_gzip_pack_paths_progress` / `essential_gzip_unpack_paths_progress`（リアルタイム進捗コールバック + `AtomicBool` キャンセルフラグ対応）を C-ABI 公開。
  - **COM Shell Extension (`native\essential-gzip-shell\src\lib.rs`)**:
    - 複数選択時も 1 つのまとめ `.zip` または 1 つのまとめ展開フォルダを自動決定し、一時ジョブファイル (`%TEMP%\essential_gzip_job_*.txt`) 経由で `Essential.exe --gzip-job` を起動して専用進捗ウィンドウを表示するよう変更。
  - **WinUI 3 専用進捗ウィンドウ & UI (`EssentialNativeCore.cs`, `GzipEngine.cs`, `GzipProgressWindow.cs`, `App.xaml.cs`, `MainWindow.xaml.cs`, `GzipView.cs`)**:
    - `GzipProgressWindow` を新設。`ProgressBar` (0〜100%)、等幅パーセント、指数移動平均を用いた推定残り時間 (ETA)、経過時間、転送速度 (MiB/s)、中止ボタンを備え、完了時は 200ms 後に自動 `Close()`（エラー時は理由表示のため維持）。
    - `App.xaml.cs` で `--gzip-job` 起動時はメインウィンドウを開かず `GzipProgressWindow` のみを即起動し、完了後自動終了する仕組みを統合。
    - `GzipView.cs` に複数ファイル選択対応および `Pack`/`Unpack` 時の専用進捗ウィンドウ起動を統合。
- **検証結果（全編集後再実行）**:
  - Rust (`essential-core-win` `cargo test`): **15 passed / 0 failed**（`multi_files_pack_single_zip_and_smart_flatten_unpack_avoids_double_nesting` 追加含む）
  - Rust COM Extension (`essential-gzip-shell` `cargo test`): **1 passed / 0 failed**
  - C# Core (`Essential.Core.Tests` `dotnet test`): **17 passed / 0 failed / 0 skipped**（複数ファイル 1ZIP + 進捗コールバック + 1まとめ展開テスト含む）
  - WinUI 3 Release ビルド (`Essential.App`) + Self-Contained Publish (`dist\Essential-win-x64`): **0 警告 / 0 エラー**
  - E2E 専用進捗ウィンドウ実機検証 (`dist\Essential-win-x64\Essential.exe --gzip-job`):
    - 複数ファイル→1ZIP圧縮 (`E2E_PACK`): `EXITED=True, CODE=0, MS=1285, ZIP_EXISTS=True`
    - 展開＆自動クローズ (`E2E_UNPACK`): `EXITED=True, CODE=0, MS=504, A_EXISTS=True, B_EXISTS=True`
  - Sparse MSIX 更新登録 (`Add-AppxPackage`): `Essential.Gzip.ContextMenu_0.8.1.0_x64__sfdtdxecz83hr` (`Status : Ok`)
  - 配布物: `Essential.exe` (377,344 bytes) / `essential_gzip_shell.dll` (183,808 bytes) / `dist\Essential-0.8.1-win-x64.zip` (150,681,316 bytes)
  - 起動スモーク (`Start-Process`): 1回目 `226 ms` / 2回目 `201 ms` (`HANDLE=True`, `ALIVE_AFTER_500MS=True`) を確認後終了。
- **未確認事項（環境・実操作境界）**:
  - 実際のエクスプローラー上の右クリックメニューから複数ファイルを選択してクリックした際の UI 反映（もしキャッシュが古い場合はエクスプローラー再起動後に反映）は実機デスクトップ操作での確認対象。

## 16. 作業履歴の Markdown 移行 (Work history.txt → history.md)
- 旧ファイル `Work history.txt` (340行 / 49,265 bytes) の全内容を文字欠損・文字化けゼロ（UTF-8 BOMなし）で `history.md` へ移行し、旧 `Work history.txt` を廃止・削除しました。
- 今後の作業記録は `history.md` を参照・追記します。

## 17. Gzip エンジン超高速並列化（7-Zip 以上への圧縮・展開速度改善）
- **課題と原因**:
  - 638.08 MiB（14 ファイル: `.msi`, `.exe`, 既圧縮 `.zip`, `.txt` 混在）の `Sunflower-beta2` を対象に実測したところ、`7-Zip` (`-tzip -mx=5 -mmt=on`: Pack 約 `7,905 ms` / Unpack 約 `1,669 ms`) に対し、従来の `zip_archive.rs` はシングルスレッドかつ `miniz_oxide`＋`64 KiB` 逐次ストリームコピーであったため、圧縮に約 `17,919 ms` を要していた。
  - また `cga1.rs` の辞書構築 (`build_dictionary_16`) で標準 `HashMap` (SipHash) を 4 バイトごとに使用し、`encode_chunk_cpu` もセクション処理が直列であった。
- **実装した高速化**:
  - **`Cargo.toml`**: `flate2` (`zlib-rs` SIMD Pure Rust バックエンド) を導入し、`zip` クレートも `deflate-flate2` で `zlib-rs` へ統一（`miniz_oxide`・`zopfli` を排除）。
  - **`src\gzip_engine\zip_archive.rs`**:
    - `rayon` による **ファイル内チャンク並列（2 MiB チャンク単位で `FlushCompress::Sync` バイト整列分割し最終チャンクで `FlushCompress::Finish`）Deflate + 並列 CRC-32 (`CrcHasher::combine`)** および **小ファイル群のバッチ並列圧縮** を実装。
    - 既圧縮拡張子（`.zip`, `.png`, `.mp4`, `.7z` 等）および圧縮率 98.5% 以上の非圧縮性データに対する自動 `Stored` 高速バイパスを実装。
    - LFH メタデータ確定出力対応の `RawZipWriter`（UTF-8 EFS・ZIP64 自動拡張対応、8 MiB 書込バッファ、256 MiB 超ファイルは 64 MiB 窓単位ストリーミング＋末尾パッチ）を実装。
    - `unpack_zip_to_dir` および `verify_zip_path` をサイズ降順 LPT スケジューリング＋事前ディレクトリ一括作成＋`rayon` 並列 `zlib-rs` Inflate＋独立 `1 MiB` バッファ＆スレッドセーフ 35ms 周期進捗通知へ刷新（Store/Deflate 以外の圧縮方式混在時は既存互換パスへ自動フォールバック）。
  - **`src\gzip_engine\cga1.rs` / `gpu.rs` / `scheduler.rs`**:
    - `cga1.rs` に 16 バイト固定長キー向けの高速非暗号化ハッシャ (`FastDictHasher` / `u128` 比較) を導入し、`encode_chunk_cpu` のセクション符号化も `par_iter()` で並列化。
    - `gpu.rs` の `encode_batch` 辞書前処理を `chunks.par_iter()` 並列化し、`scheduler.rs` の `Auto` 経路 GPU しきい値を引き上げて小〜中サイズで 16 スレッド CPU 並列を優先。
- **検証結果（最終編集後再実行）**:
  - Rust (`essential-core-win` `cargo test`): **16 passed / 0 failed**（`chunked_sync_deflate_decodes_identically` 含む / コンパイル警告 0）
  - Rust COM Extension (`essential-gzip-shell` `cargo test`): **1 passed / 0 failed**
  - C# Core (`Essential.Core.Tests` `dotnet test`): **17 passed / 0 failed / 0 skipped**
  - Release フルビルド (`Build-Windows.ps1 -Configuration Release -Publish`): **0 警告 / 0 エラー**
  - `Sunflower-beta2` (669,079,667 bytes / 14 ファイル) 3 回計測中央値ベンチマーク:
    - `7-Zip` (`-tzip -mx=5 -mmt=on`): **圧縮 `7,905 ms`** (`454,916,418` bytes) / **展開 `1,669 ms`**
    - `Essential Gzip` (`essential-gzip.exe`): **圧縮 `1,143 ms`** (`468,267,610` bytes、**7-Zip 比 約 6.9 倍高速**) / **展開 `405 ms`** (**7-Zip 比 約 4.1 倍高速**)
    - 全 14 ファイル SHA-256 ハッシュ比較・`7z t`・`essential-gzip verify`: **全件完全一致・エラー 0 (`OK_14_FILES`)**
  - CGA1 64 MiB ベンチ (`essential-gzip bench 64`): CPU圧縮 `1,279.9 MiB/s`・CPU展開 `1,786.7 MiB/s` / GPU (`AMD Radeon RX 9070 XT`) 圧縮 `237.0 MiB/s`・展開 `247.5 MiB/s` (`sha256_matched: true`)
  - Sparse MSIX 更新登録: `Essential.Gzip.ContextMenu` (`0.8.1.0`, `Status : Ok`) / 配布 ZIP `dist\Essential-0.8.1-win-x64.zip` (`160,478,431` bytes)
  - WinUI 3 UI 実機 E2E (`Essential.exe --gzip-job` 専用進捗ウィンドウ＆自動クローズ):
    - 複数ファイル→1ZIP (`E2E_PACK_UI`): `EXITED=True, CODE=0, MS=539`
    - 展開 (`E2E_UNPACK_UI`): `EXITED=True, CODE=0, MS=538`
    - `Sunflower-beta2` UI 圧縮 (`E2E_SUNFLOWER_PACK_UI`): `EXITED=True, CODE=0, MS=1634`（ウィンドウ表示＋自動クローズ込みで 1.6 秒）
    - 本体起動スモーク (`Essential.exe`): `APP_SMOKE_ALIVE=True`


## 18. UI・機能全面改修（ダウンローダー／スキャン／ファイル参照／ミニゲーム／L❤VE PDF）
- **変更内容・実装詳細**:
  - **ダウンローダー (`Views/Features/DownloaderView.cs`, `Views/Shell/HomeView.cs`)**:
    - 「抽出と保存設定」カードを上段全幅へ変更し、左側に「対象 URL + クリップボード貼付 + 保存先設定」、右側に「種類・品質・形式・ダウンロード開始・公開画像を検索・中止」を配置。
    - `Image` 以外の種類（Video / Audio / GIF）選択時は「公開画像を検索」をクリック不可 (`IsEnabled = false`) へ制御。
    - 下段全幅に「検出した公開画像」横スクロールギャラリーを実装。各サムネイルを非同期読み込み・表示し、左上四角チェックボタンで選択、写真長押し（マウス450msホールド／タッチ `Holding` 両対応）で `ContentDialog` による大画面プレビューを表示。
  - **スキャナー (`Views/Features/ScannerAndQrViews.cs`)**:
    - ヘッダー右上の2ボタンを廃止し、画面上部へアイコン＋説明付きの大型 2セグメントモード切替バー（「QRコード スキャン」/「文字スキャン (OCR)」）を新設。アクティブ状態に応じて操作ボタン文言と解説を動的切替。
  - **ファイル参照 (`Core/Features/Files/FilesEngine.cs`, `Views/Features/FilesView.cs`)**:
    - **初期状態・プレビュー**: 未選択時は「ファイルを選択（D&D対応）」と「ファイル情報（ファイル名・サイズ・形式・ファイルプレビュー）」の2ウィジェットのみ表示。選択後は左ペインにファイル情報＋実メディアプレビュー（画像はサムネイル、動画は `MediaPlayerElement`＋切出フレーム確認切替、音声は `MediaPlayerElement`＋波形画像）、右ペインにアコーディオン式チェックリストと実行ボタンを配置しマウス移動を最小化。
    - **画像処理**: 「圧縮（20MB以下 / 50MB以下 / 100MB以下 / 500MB以下 / 自由）」＋「画像高画質化（`高速`: x4v3・256pxタイル・1280px上限 / `高画質化`: x2・160pxタイル / `超高画質化`: x4・128px高重複タイル + DirectML対応）」＋「背景透過（`U²-Netp` ONNX `edgetools/u2netp` SHA-256検証付き）」を実装し、複数選択時は **`画像高画質化 > 圧縮 > 背景透過`** の順でパイプライン実行。
    - **動画処理**: 「圧縮（20/50/100/500MB/自由）」「拡張子変換（`H.264`/`H.265` 選択 + 動画 `mp4`/`mkv`/`mov`/`WebM`/`avi` + 音声切り取り `mp3`/`aac`/`ogg`/`flac`/`opus`）」「Dolby Vision 変換（`ffprobe` 補完検出＋`zscale/tonemap/bt709` 除去）」「フレーム切り取り（再生位置取得・スライダー・秒入力・±1/±10フレーム微調整、他変換との併用時は画像も追加出力）」「GIF化（軽量/標準/滑らか・単独動作）」「ボーカル・楽器ミキサー（`HTDemucs-6s` 6ステム分離＋個別/ミックス保存・単独動作）」を実装し、排他制御を徹底。
    - **音声処理**: 「圧縮」「拡張子変換（`H.264`/`H.265`＋`mp3`/`aac`/`ogg`/`flac`/`opus`）」「キー変換（`-10〜+10` 半音・テンポ維持）」「音声切り取り（開始/終了地点設定＋波形範囲ハイライト）」「ボーカル・楽器ミキサー（単独動作）」を実装。
  - **ミニゲーム (`Core/Features/MiniGame/MiniGameEngines.cs`, `Views/Features/MiniGameView.cs`, `Core/Profile/AppProgress.cs`, `Navigation/FeatureCatalog.cs`)**:
    - `Block Blast`、`Pocket Tetris`、`Snake`、`Word Distance` を完全削除し、`どすこいオンライン` と `マインスイーパー` の2ゲーム構成へ整理。
    - マインスイーパーを PC 版 **24列×12行（地雷40個）固定** で作り直し、初回クリック周囲 3×3 安全展開・タイマー・残り地雷数・コード開示（開いた数字クリックで周囲一括開示）・セルボタン再利用による即時描画を実装。
  - **L❤VE PDF (`Views/Features/LovePdfView.cs`)**:
    - 7タブから5タブへ整理し、「画像→PDF」「HTML→PDF」「Office/JPG変換」を1つの統合変換タブ内へ集約。
- **検証結果（最終編集後再実行）**:
  - C# Core 単体テスト (`Essential.Core.Tests` Release): **18 passed / 0 failed / 0 skipped**（`マインスイーパー24x12の安全初回展開とコード開示が動作する`、`画像目標サイズ圧縮とFilesEngineの変換引数が正しく動作する` 追加含む）
  - WinUI 3 Release ビルド (`Essential.App` x64): **0 警告 / 0 エラー**
  - Self-Contained 配布同期 (`dist\Essential-win-x64`、ロック中の `essential_gzip_shell.dll` は既存維持)＋起動スモークテスト: `SMOKE_HANDLE=True, MS=991, ALIVE=True` を確認後終了。
- **未確認事項（環境・実操作境界）**:
  - AIモデル初回自動ダウンロード（`u2netp.onnx` / `RealESRGAN` / `HTDemucs-6s`）、実動画・実音声ファイルでの FFmpeg / ONNX 実行、ダウンローダーの外部URL画像検索・長押し大画面プレビュー等の GUI 視覚確認は実機操作での確認対象。

## 19. コード整理・軽量化・高速化および脆弱性診断・修正
- **修正した脆弱性（セキュリティ強化）**:
  1. **XXE (XML External Entity) / DTD DoS / ZIP爆弾防御 (`Core/Features/LovePdf/OoxmlDocumentEngine.cs`)**:
     - `.docx` / `.pptx` / `.xlsx` 読み込みで `XDocument.Load(stream)` を直接呼んでいた箇所を `LoadXmlSafe` に統合。`XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 1024, MaxCharactersInDocument = 16_000_000 }` を強制し、エントリ単体 16 MiB・アーカイブ累計 64 MiB 上限を設定。
  2. **SSRF リダイレクトバイパス・抽出画像URL未検証・コマンド引数境界・パストラバーサル防御 (`Core/Features/Downloader/DownloaderEngine.cs`, `Views/Features/DownloaderView.cs`)**:
     - `AllowAutoRedirect = true` によるローカル/プライベート IP（`127.0.0.1` や `169.254.169.254` 等）への 302 リダイレクト素通り、およびHTML内抽出画像URLのプレビュー/保存時未検証を修正。
     - `PublicUrlPolicy.FetchPublicBytesAsync` / `FetchPublicStringAsync`（手動リダイレクト最大5ホップ・毎回 `ValidatePublicHttpUriAsync` 実行・サイズ上限保護）と `IsSafeLiteralPublicUri` を実装し、`ImageDiscovery`・`DownloadImagesAsync`・`DownloaderView` のサムネイル/大画面取得をすべて同経路へ統一。
     - `SiteDownloadPolicy.BuildYtDlpArguments` の URL 直前へ `"--"` 引数終端セパレーターを追加。
     - `YtDlpDownloadEngine.GetUniqueDestinationPath` に `Path.GetFullPath` によるディレクトリ境界検証と Windows 予約デバイス名 (`CON`, `NUL`, `COM1..9`, `LPT1..9`) サニタイズを追加。
  3. **任意ファイル読取・削除防止 (`App.xaml.cs`)**:
     - `--gzip-job <path>` 引数が `%TEMP%\essential_gzip_job_*.txt` 配下の正規ジョブファイルである場合のみ受理・削除するよう制限。
  4. **WebView2 JS インジェクション / 危険スキーム抑制 (`Views/Features/MiniGameView.cs`, `Views/Features/LovePdfView.cs`)**:
     - `ShowDosukoi` のニックネーム受け渡しを `.Replace("'", "\\'")` から `JsonSerializer.Serialize(...)` へ変更し、バックスラッシュや改行による JS インジェクションを防止。HTTPS 以外のナビゲーションを遮断。
     - `LovePdfView` の HTML→PDF で `http` / `https` 以外の URI スキーム（`file:///` 等）読み込みおよび遷移をブロック。
  5. **Overpass クエリインジェクション対策強化 (`Core/Features/Mannaka/MannakaEngine.cs`)**:
     - `SearchPlacesAsync` の自由検索キーワードに対し長さ上限（40文字）・制御文字および構文記号（`;`, `[`, `]`）除去を実施し、JSON `id` 解析を `TryGetInt64` へ安全化。
  6. **昇格実行時のコマンド引数安全化 (`UI/Platform/GzipContextMenuManager.cs`)**:
     - `powershell.exe` 起動を文字列連結 `Arguments` から `ArgumentList` へ切り替え、`scriptPath` が `AppContext.BaseDirectory` 配下の実在ファイルであることを事前検証。
- **コード整理・動作軽量化・高速化**:
  1. **Scan Pro 直接ピクセルメモリアクセス化 (`Core/Features/LovePdf/PdfScanProEngine.cs`)**:
     - `DetectDocumentQuad` / `WarpPerspective` / `NormalizeDocumentLighting` 内の数百万回の `SKBitmap.GetPixel` / `SetPixel` を `unsafe Span<byte>` / `uint*` ポインタ直接走査へ置換。
  2. **QR生成の直接書き込み高速化 (`Core/Features/Scanner/QrCodeService.cs`)**:
     - `GenerateQrBitmap` の `SetPixel`（512×512 = 約26万回）を `uint*` 直接書込へ変更し、入力連動生成を軽量化。
  3. **UI スレッド・タイマー・キャッシュ最適化 (`UI/Motion/ProgressiveMotion.cs`, `MainWindow.xaml.cs`, `Navigation/FeatureCatalog.cs`, `Views/Features/DownloaderView.cs`)**:
     - `HoverGlowController` の全カード常時 `DispatcherTimer` 事前生成を廃止し、ホバー開始時の遅延生成＆30fps化・`PointerMoved` 16ms スロットリングへ変更。
     - `FeatureCatalog.BuildOrdered` に順序キャッシュを導入し、`MainWindow` のタイトルバーアイコン `BitmapImage` とトースト用 `DispatcherTimer` を再利用化。
     - `DownloaderView` で同時画像取得数を `SemaphoreSlim(4, 4)` に制限し、2MB 超画像のメモリ保持を回避。
  4. **共有 HTTP コネクションプール・GC削減 (`Core/Features/Files/FilesEngine.cs`, `Core/Features/Tuning/TuningEngine.cs`, `Core/Features/Mannaka/MannakaEngine.cs`)**:
     - 都度生成していた `HttpClient` を `SocketsHttpHandler` 共有インスタンスへ整理し、`PitchDetector.DetectPitch` に `ArrayPool<double>.Shared` を導入して 46ms ごとのヒープ確保を排除。
- **最終検証結果（全編集後再実行）**:
  - C# Core 単体テスト (`Essential.Core.Tests` Release): **19 passed / 0 failed / 0 skipped**（`セキュリティ対策_XXE拒否_リダイレクトSSRF遮断_安全URI判定が機能する` 追加含む）
  - WinUI 3 Release ビルド (`Essential.App` x64): **0 警告 / 0 エラー**
  - Self-Contained 配布同期 (`dist\Essential-win-x64`)＋起動スモークテスト: `SMOKE_HANDLE=True, MS=293, ALIVE=True` を確認後終了。

## 20. ダウンローダーの Instagram 等 SNS・一般 HTML 画像検出改善（アプリアイコン誤検出の修正）
- **原因**:
  - 旧 `ImageDiscovery.DiscoverImagesAsync` が `https://www.instagram.com/p/...` の生 HTML を直接取得し、`<script>` / `<meta>` を含むページ全体へ `DirectImageUrlRegex` を適用していたため、未認証ページに埋まっている `static.cdninstagram.com/rsrc.php/...` 等のアプリアイコン・UI スプライトばかりが抽出されていた。
  - Instagram / TikTok の CDN 向け `Referer` ヘッダー付与、カルーセル・高解像度 `AlternateUrls` フォールバック、X / TikTok / `yt-dlp --dump-single-json` 抽出経路も未実装だった。
- **修正・実装詳細**:
  - `src/Essential.Core/Features/Downloader/DownloaderEngine.cs`:
    - `PublicUrlPolicy`: `SafePublicHttpClient.DefaultRequestHeaders` の固定 Chrome UA を撤去し、`ApplySiteHeaders` にてホスト別に単一 `User-Agent` を設定（`instagram.com` / `cdninstagram.com` / `fbcdn.net` / `cdn.syndication.twimg.com` / `tiktok.com` / `tiktokcdn.com` へ Android 版と同一の `Mozilla/5.0 (Android) Essential/1.0`、その他はデスクトップ Chrome UA を送信。Chrome UA 時は Instagram がログイン必須シェル 617KB のみを返し `contextJSON` が欠落する問題を解消）。あわせて `FetchPublicContentAsync`・`Referer` 付与・`FetchCandidateBytesAsync`（`Url` 失敗時に `AlternateUrls` を順次試行）を追加。
    - `ImageDiscovery`:
      - Instagram 向け `DiscoverInstagramImagesAsync` / `ParseInstagramEmbedHtml` を実装。`https://www.instagram.com/p/{shortcode}/embed/captioned/` から `<script type="application/json">` や `contextJSON` 内の投稿データ（`edge_sidecar_to_children` カルーセル・`display_resources`・`display_url`）および安全フィルタ通過 `<img>` を抽出。
      - X / Twitter 向け `DiscoverTwitterImagesAsync` / `ParseTwitterJson`（`cdn.syndication.twimg.com` + `pbs.twimg.com` `name=orig` 変換・代替 URL 保持）、TikTok 向け `DiscoverTikTokImagesAsync` / `ParseTikTokHtml`（`__UNIVERSAL_DATA_FOR_REHYDRATION__` 解析）を追加。
      - `ParseHtmlImages` を改善し、`IsSafeCandidateImageUri` により `static.cdninstagram.com`・`abs.twimg.com`・`/rsrc.php`・`favicon`・`apple-touch-icon`・`sprite`・`t51.2885-19`（プロフィールアイコン）・`.svg`・48px 未満のアイコン・`aria-hidden="true"` / `role="presentation"` を除外。`srcset` / `data-srcset` の最大解像度選択、`<picture>/source`、HTML エンティティ復号 (`HtmlEntity.DeEntitize`)、`<script>`/`<style>`/`<noscript>`/`<svg>` を除外したフォールバック走査、直接画像 URL / `image/*` 応答判定、および `TryDiscoverWithYtDlpAsync`（`yt-dlp.exe --dump-single-json --skip-download --no-playlist --`）フォールバックを実装。
    - `YtDlpDownloadEngine.DownloadImagesAsync` を `PublicUrlPolicy.FetchCandidateBytesAsync` 経由に更新。
  - `src/Essential.App/Views/Features/DownloaderView.cs`:
    - `LoadTileThumbnailAsync` と `ShowLargeImagePreviewAsync` を `PublicUrlPolicy.FetchCandidateBytesAsync` 使用へ更新。
  - `tests/Essential.Core.Tests/FeatureEnginesTests.cs`:
    - `画像探索_Instagram投稿からアプリアイコンを除外し投稿写真と代替URLを抽出する` を追加（`Essential/1.0` UA 送出・Chrome UA 非混入検証含む）。
- **検証結果（最終編集後再実行）**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **20 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - 実 URL 疎通確認（`https://www.instagram.com/p/DftBA0GkhAz/?img_index=2&jplx=a3JxZTVybm1xdXVy` に対し `Essential.Core` の `DiscoverImagesAsync` / `FetchCandidateBytesAsync` を実行）: **7 枚の写真抽出成功** (`DISCOVERED_COUNT=7`、解像度 `3024x3780` 等、1枚目実取得 `1,935,843 bytes`)
  - `dotnet build src\Essential.App\Essential.App.csproj -c Release -p:Platform=x64`: **0 警告 / 0 エラー**
  - ステージング経由 `dotnet publish` ＋ `robocopy` (`dist\Essential-win-x64`、`essential_gzip_shell.dll` は既存維持 `ROBOCOPY_EXIT=1`) ＋ 起動スモークテスト: `SMOKE_HANDLE=True, MS=723, ALIVE=True`
- **残る制約 / 未検証項目**:
  - WinUI 3 の「公開画像を検索」ボタン〜サムネイル横スクロール表示の画面描画そのものはユーザー操作による実機画面での確認対象。

## 21. ダウンローダーの 2 URL 入力欄・常時×クリアボタン・最大 6 件同時ダウンロード対応
- **変更内容・実装詳細**:
  - `src/Essential.Core/Features/Downloader/DownloaderEngine.cs`:
    - `YtDlpDownloadEngine.MaxConcurrentDownloads = 6` および `ConcurrentDownloadLimiter` を追加し、同時実行数が最大 6 件を超えないよう排他制御（`TryAcquire` / `Release` / `RemainingSlots`）を実装。
    - `YtDlpDownloadEngine.ReserveUniqueDestinationPath`・`MoveToUniqueDestinationPath` を `DestinationLock` 下で原子的に実行するよう改善し、6 並列で同一ファイル名・同時刻に保存する場合のレースコンディションを排除。
  - `src/Essential.App/Views/Features/DownloaderView.cs`:
    - **対象 URL 入力欄を 2 つ化**: `_urlBox1` / `_urlBox2` を縦 2 段で配置し、それぞれ貼り付けボタンを併設。`公開画像を検索`（`Image` 時）および `ダウンロード開始` の双方で 1〜2 件の入力 URL に対応。
    - **URL 入力欄内右端の常時×クリアボタン**: `CreateUrlInputRow` にて `TextBox` 右端内側へ常時表示 (`Visibility.Visible`) の `✕` クリアボタン (`EssentialSubtleActionButtonStyle` + `CollapseBuiltInDeleteButton` による重複 `DeleteButton` 抑止) を組み込み、入力有無・フォーカスに関わらず 1 クリックでその欄の URL をクリア可能に改善。さらに URL ヘッダ右側に 2 欄同時クリア用の「すべてクリア」ボタンも配置。
    - **最大 6 件の同時ダウンロードキュー UI**: `同時ダウンロード状況` ウィジェットカード（`実行中 {active} / 6` バッジ・`完了を整理` ボタン）を新設。各ジョブごとに個別プログレスバー（80ms スロットル更新）・状態テキスト・個別 `中止` / `削除` ボタンを持ち、実行中に URL 欄をクリアして追加 URL を最大 6 件まで並列投入可能。上限超過時は残り枠数を案内してブロック。
  - `tests/Essential.Core.Tests/FeatureEnginesTests.cs`:
    - `ダウンローダー並列制限制御は最大6件まで許可し保存先予約が競合しない` を追加。
- **検証結果（最終編集後再実行）**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **21 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - `dotnet build src\Essential.App\Essential.App.csproj -c Release -p:Platform=x64`: **0 警告 / 0 エラー**
  - ステージング経由 `dotnet publish` ＋ `robocopy` (`dist\Essential-win-x64`、`essential_gzip_shell.dll` は既存維持 `ROBOCOPY_EXIT=1`) ＋ 起動スモークテスト: `SMOKE_HANDLE=True, MS=726, ALIVE=True`
- **残る制約 / 未検証項目**:
  - 最大 6 件の同時動画/音声ダウンロード実行中の UI 表示および各欄の `✕` クリア操作の目視確認は実機 GUI 操作での確認対象。

## 22. ダウンローダー題名横の最大 2 件進捗・速度表示（完了が速い順）
- **変更内容・実装詳細**:
  - `src/Essential.Core/Features/Downloader/DownloaderEngine.cs`:
    - `DownloadProgressInfo` に任意パラメータ `SpeedBytesPerSec` / `SpeedText` / `EtaSeconds` を追加（後方互換維持）。
    - `YtDlpDownloadEngine.ParseYtDlpProgressLine` / `FormatSpeed` を実装し、`yt-dlp` 出力行から割合・ダウンロード速度（`KiB/s`, `MiB/s`, `GiB/s`, `KB/s`, `MB/s` 等）・`ETA`（`MM:SS` / `H:MM:SS`）を解析可能化。`DownloadImagesAsync` でもバッチ経過時間・取得バイト数から実測ダウンロード速度と残り時間推定を算出・通知。
    - `DownloadHeaderSnapshot` および `YtDlpDownloadEngine.SelectTopFastestHeaderJobs` を実装。実行中ジョブがある場合は残り完了推定時間 (`EtaSeconds` または経過時間×残割合) が短い順、全件完了後は所要時間が短い順（失敗・中止除く）で **最大 2 件** を選出。
  - `src/Essential.App/Views/Features/DownloaderView.cs`:
    - `CreateDownloaderHeader` / `CreateHeaderStatusSlot` を実装し、「ダウンローダー」題名の右横へ最大 2 枠のコンパクトステータススロット（ホスト等ラベル・等幅数値 `Typography.SetNumeralAlignment(..., Tabular)` による完了 `%` ・ダウンロード速度・4px ゲージ）を配置。待機中 (`_jobRows` 0 件) は非表示、実行開始・進捗に応じて 120ms スロットリングで「完了が速い順」に最大 2 件を更新。
    - 下段の 6 並列ジョブ一覧 (`DownloadJobRowState`) にも `MetricsText`（`XX% · 速度`）を追加。
  - `tests/Essential.Core.Tests/FeatureEnginesTests.cs`:
    - `ダウンローダー進捗解析は速度とETAを抽出し完了が速い順で最大2件を返す` を追加。
- **検証結果（最終編集後再実行）**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **22 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - `dotnet build src\Essential.App\Essential.App.csproj -c Release -p:Platform=x64`: **0 警告 / 0 エラー**
  - 一時ステージングでの `dotnet publish` ＋ 起動スモークテスト: `SMOKE_HANDLE=True, MS=917, ALIVE=True`
- **残る制約 / 保留事項**:
  - `dist\Essential-win-x64\Essential.exe`（PID `28208`）が現在起動中でファイルをロックしているため、`dist\Essential-win-x64` への `robocopy` 上書き同期のみ未完了（終了後に同期可能、`bin\x64\Release\net8.0-windows10.0.22621.0\Essential.exe` は最新ビルド済み）。
  - 複数ダウンロード実動作中の題名横ゲージ・速度表示・並び替えアニメーションは実機 GUI 操作での確認対象。

## 23. ファイル参照の動画プレビュー再生バー非重複化（映像下部への独立配置）
- **原因**:
  - `Views/Features/FilesView.cs` で動画プレビュー用 `MediaPlayerElement` に `AreTransportControlsEnabled = true` を設定していたため、WinUI 3 標準の `MediaTransportControls` が映像領域の下半分へオーバーレイ重畳され、動画および切り出し対象フレームの視認性を妨げていた。
- **修正・実装詳細**:
  - `src/Essential.App/Views/Features/FilesView.cs`:
    - `ReferencedMediaType.Video` 時の `MediaPlayerElement` を `AreTransportControlsEnabled = false`・`Stretch = Stretch.Uniform`・`MinHeight = 220` / `MaxHeight = 300` に変更し、映像領域へのコントロール重なりを完全に解消（映像クリックでの再生/一時停止にも対応）。
    - 映像枠 (`previewBox`) の直下へ独立カード (`transportCard`) を新設し、シークスライダー＋現在時間／総再生時間（`FormatShortMediaTime`・等幅数値 `Tabular`）・再生/一時停止・`-5秒`/`+5秒`・ミュート切替・`切出フレーム確認切替` を配置。`ReleaseMediaPreview` で `_videoTransportTimer` を確実に停止・解放。
- **検証結果（最終編集後再実行）**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **22 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - `dotnet build src\Essential.App\Essential.App.csproj -c Release -p:Platform=x64`: **0 警告 / 0 エラー**
  - ステージング経由 `dotnet publish` ＋ `robocopy` (`dist\Essential-win-x64`、`essential_gzip_shell.dll` は既存維持 `ROBOCOPY_EXIT=1` — セクション 22 の変更も含め完全反映) ＋ 起動スモークテスト: `SMOKE_HANDLE=True, MS=728, ALIVE=True`
- **残る制約 / 未検証項目**:
  - 動画ファイル読み込み時の再生・シーク・フレーム切出位置確認の視覚確認は実機 GUI 操作での確認対象。

## 24. ファイル参照のピッカー二重起動解消・プレビュー最高画質化・長押し全画面表示
- **原因**:
  - `Views/Features/FilesView.cs` で「ファイルを選択」ボタン押下時、イベント発生元 (`e.OriginalSource`) がボタン内部の `TextBlock` であったため親 `dropZone.Tapped` の `fe is Button` 判定をすり抜け、`FileOpenPicker` が 2 回連続で開いていた（ダブルクリックで 1 つ目を確定しても 2 つ目が開いたままになる原因）。
  - 動画フレーム抽出プレビューが幅 960px 制限の JPEG (`-q:v 3`)、音声波形が 560×104 固定、画像が `WriteableBitmap` 直接変換であり、拡大・全画面時の解像感に余裕がなかった。
- **修正・実装詳細**:
  - `src/Essential.App/Views/Features/FilesView.cs`:
    - `pickBtn.Tapped` で `e.Handled = true`、親 `dropZone.Tapped` へ `IsDescendantOfButton` 先祖走査を追加し、さらに `PickFileAsync` に `_isPickingFile` 排他ガードを設けてエクスプローラーダイアログの多重起動を根絶。
    - `CreateFullQualityImageSource`（ネイティブ形式は原寸 `BitmapImage` + Direct2D 補間、その他形式および失敗時は `SKBitmap` フォールバック）、`ExtractPreviewFrameBytesAsync(..., maxWidth: 0)` 呼び出し、音声波形 `1120×208` HiDPI 描画へ改善しプレビュー画質を最高水準化。
    - `AttachLongPressFullscreen`（`AddHandler(..., true)` による子要素イベント透過検知で 450ms マウス長押し／タッチ `Holding` 両対応）および `ShowFullscreenPreview`（ウィンドウ全体に追従する `Popup` 全画面ビュー、`Esc`／閉じるボタン終了、動画時は再生位置・状態をそのまま引き継ぎ、下部独立操作バーで非重複操作、切出フレーム静止画表示中も原寸全画面対応）を実装。
  - `src/Essential.Core/Features/Files/FilesEngine.cs`:
    - `MediaFileEngine.ExtractPreviewFrameBytesAsync` の既定を `maxWidth = 0`（元解像度維持）＋ロスレス PNG 出力（`compression_level 1`）へ改善。
- **検証結果（最終編集後再実行）**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **22 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - `dotnet build src\Essential.App\Essential.App.csproj -c Release -p:Platform=x64`: **0 警告 / 0 エラー**
  - 一時ステージング `dotnet publish` ＋ 起動スモークテスト: `SMOKE_HANDLE=True, MS=887, ALIVE=True`
- **残る制約 / 保留事項**:
  - `dist\Essential-win-x64\Essential.exe`（PID `10920`）が現在起動中でファイルをロックしているため、`dist\Essential-win-x64` への上書き同期のみ未完了（終了後に `Build-Windows.ps1 -Configuration Release -Publish` 等で反映可能、`bin\x64\Release\net8.0-windows10.0.22621.0\Essential.exe` は最新ビルド済み）。
  - エクスプローラー二重起動解消・高画質描画・長押し全画面表示の実機操作確認は配布反映後の GUI 操作で確認対象。

## 25. GitHub Releases 経由の自動アップデート機能実装（GitHub 公開前の事前組み込み）
- **変更内容・実装詳細**:
  - **バージョン定義統一 (`src/Essential.App/Essential.App.csproj`, `src/Essential.Core/Essential.Core.csproj`)**:
    - 安定版バージョン `0.8.2` (`<Version>0.8.2</Version>` / `<AssemblyVersion>0.8.2.0</AssemblyVersion>`) を設定し、`UpdatePolicy.CurrentAppVersion` が実行中アセンブリから自動取得できるように統一。
  - **安全な GitHub 更新チェック・検証・自己適用 (`src/Essential.Core/Update/UpdatePolicy.cs`)**:
    - `UpdatePolicy`: `IsValidRepositorySlug`、`CurrentProcessArchitectureTag`（`x64`/`arm64`）、アーキテクチャ優先アセット選択 (`ChooseWindowsAsset`)、`IsAllowedGitHubHost`（`api.github.com` / `github.com` / `release-assets.githubusercontent.com` / `objects.githubusercontent.com` / `github-releases.githubusercontent.com` 限定）、`ParseGitHubSha256Digest` および `SHA256SUMS.txt` フォールバック解析 (`ExtractSha256FromChecksumsText`)、`VerifyDigest` を実装。
    - `GitHubUpdateRepository`: `AllowAutoRedirect = false`＋ホップ毎の許可ホスト検証付き `SendSafeGitHubRequestAsync`、`CheckForUpdateAsync`（未公開/初回リリース前の HTTP 404 はエラー扱いせず `NotPublishedYet` 返却、draft/prerelease 除外、ノート上限保護）、進捗通知付きダウンロード＆SHA-256・サイズ・構造整合性検証 (`DownloadPackageAsync`) を実装。
    - `WindowsSelfUpdateInstaller`: `.zip` / `.exe` / `.msix` パッケージ整合性検査 (`ValidateDownloadedPackage`、ZipSlip パストラバーサル拒否、PE `MZ` 検査、`AppxManifest.xml` 検査)、`StageZipUpdate`、PID 終了待機→`essential_gzip_shell.dll` ロック回避リネーム (`.old`)→`robocopy` 上書き→自動再起動用 `apply_update.ps1` 生成 (`LaunchUpdatePackageAndPrepareRestart`)、起動時の一時・`.old` 掃除 (`CleanupUpdateArtifacts`) を実装。
  - **設定・起動時バックグラウンド確認 (`Navigation/AppShellContext.cs`, `Views/Profile/ProfileView.cs`, `MainWindow.xaml.cs`)**:
    - `AppShellContext` に `CheckUpdatesOnStartup` / `GitHubUpdateRepository`（既定 `Aikidoooo/Essential-for-Windows`）設定と `PendingAvailableRelease` を追加。
    - `ProfileView` に現在バージョンバッジ (`v0.8.2`)、起動時自動確認スイッチ、リポジトリ (`owner/repo`) 設定欄、「アップデートを確認」、リリースノート＋ダウンロード進捗バー、「ダウンロードして更新・再起動」UI を実装。
    - `MainWindow` 起動時にバックグラウンドで `CleanupUpdateArtifacts` と自動更新確認を実行（未公開 404 やオフライン時は無音、新版公開時のみ更新通知ダイアログを表示）。
  - `tests/Essential.Core.Tests/FeatureEnginesTests.cs`:
    - `GitHub自動更新は署名SHA256と配布元とZipSlipを検証して安全に更新取得できる` を追加。
- **検証結果（最終編集後再実行）**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **23 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - `dotnet build src\Essential.App\Essential.App.csproj -c Release -p:Platform=x64`: **0 警告 / 0 エラー**
  - 一時ステージング `dotnet publish` ＋ 起動スモークテスト: `SMOKE_HANDLE=True, MS=877, ALIVE=True`
- **残る制約 / 保留事項**:
  - ユーザー指示に基づき GitHub への公開・Release 作成は未実施（実リリース公開後のダウンロード〜再起動 E2E は公開時に実機確認対象）。
  - `dist\Essential-win-x64\Essential.exe`（PID `10920`）が現在起動中でロックされているため、アプリ終了後に `dist\Essential-win-x64` への上書き同期を行うと配布フォルダへ反映される。

## 26. v0.1.0 設定・既定リポジトリ Essential-Windows 変更および dist 上書き完了
- **変更内容・実装詳細**:
  - **バージョン `v0.1.0` 設定 (`src/Essential.App/Essential.App.csproj`, `src/Essential.Core/Essential.Core.csproj`, `src/Essential.App/app.manifest`)**:
    - `<Version>0.1.0</Version>` / `<AssemblyVersion>0.1.0.0</AssemblyVersion>` / `<FileVersion>0.1.0.0</FileVersion>` / `app.manifest` の `version="0.1.0.0"` へ設定。
  - **既定 GitHub リポジトリ変更 (`src/Essential.Core/Update/UpdatePolicy.cs`, `tests/Essential.Core.Tests/FeatureEnginesTests.cs`)**:
    - `UpdatePolicy.DefaultRepository` を `Aikidoooo/Essential-Windows`、`CurrentAppVersion` フォールバックを `"0.1.0"` へ変更し、単体テストも `0.1.0 -> v0.2.0` / `Aikidoooo/Essential-Windows` 検証へ更新。
  - **配布フォルダ上書き (`dist\Essential-win-x64`)**:
    - ロック解除後の状態からセクション 22〜26 までの全機能変更を含めて `dist\Essential-win-x64` へ完全上書き反映。
- **検証結果（最終編集後再実行）**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **23 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - `dotnet build src\Essential.App\Essential.App.csproj -c Release -p:Platform=x64`: **0 警告 / 0 エラー**
  - ステージング経由 `dotnet publish` ＋ `robocopy` (`ROBOCOPY_EXIT=1`) ＋ バージョン検証 (`DIST_VERSION=0.1.0.0 | PRODUCT_VERSION=0.1.0`) ＋ 起動スモークテスト: `SMOKE_HANDLE=True, MS=723, ALIVE=True`
- **残る制約 / 保留事項**:
  - GitHub 公開時は新しいリポジトリ `Aikidoooo/Essential-Windows`（別オーナー・リポジトリ名の場合は設定画面から変更可）に `v0.1.1` 以降のリリース＋`win-x64.zip` 等のアセットをアップロードする運用。まだ GitHub への公開・プッシュは未実施。

## 27. ホーム上部指標（アプリレベル・固定費・残りタスク）刷新とウィジェット順変更
- **変更内容・実装詳細**:
  - **デイリー優先残タスク抽出 (`src/Essential.Core/Features/Routine/RoutineEngine.cs`)**:
    - `TaskSchedule.SelectRemainingTasks` と `RemainingTasksSummary` を追加。本日未完了タスク件数を算出し、`TaskRepeat.Daily`（デイリー）→ 当日予定 → その他リピート → 単発（開始時刻順）の優先度で最大 2 件までを抽出。
  - **ホーム画面レイアウト変更 (`src/Essential.App/Views/Shell/HomeView.cs`)**:
    - **ウィジェット配置順変更**: `RebuildWidgetsGrid` の並びを「1. クイックダウンローダー → 2. クイック QR メーカー → 3. 日課トラッカー → 4. サブスク・決済予定」へ変更。
    - **上部 KPI 行を 3 カード構成へ刷新 (`RebuildKpiGrid`)**:
      - 「フロー指数」「生産性」を廃止し、「アプリレベル」「今月の固定費」「残りのタスク」の 3 等分対称カード（広幅 3 列 / 狭幅 1 列）へ再構成。
      - `BuildAppLevelKpiCard` に Liquid Glass 調カスタム丸角ピル進捗バー (`BuildGlassPillBar`, 12px 高・上端スペキュラハイライト・階調グラデーション) と達成 `%` バッジ・残り XP 表示を実装。
      - `BuildRemainingTasksKpiCard` で「あと N 個」とデイリー優先の最大 2 タスク（`デイリー` 等の種別バッジ付き）を表示し、カードタップで日課画面へ遷移。
  - `tests/Essential.Core.Tests/FeatureEnginesTests.cs`:
    - `ホーム残タスク抽出は未完了数とデイリー優先最大2件を返す` を追加。
- **検証結果（最終編集後再実行）**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **24 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - `dotnet build src\Essential.App\Essential.App.csproj -c Release -p:Platform=x64`: **0 警告 / 0 エラー**
  - ステージング経由 `dotnet publish` ＋ `robocopy` (`dist\Essential-win-x64`, `ROBOCOPY_EXIT=1`) ＋ 起動スモークテスト: `SMOKE_HANDLE=True, MS=729, ALIVE=True`
- **残る制約 / 未検証項目**:
  - 実タスクデータ・レベルゲージ・ウィジェット 2×2 並び順の見た目確認は実機 GUI 操作での確認対象。

## 28. サイドバー青バー滑らか化・GitHub公式リポ固定・更新1200XP・Gzip横揃え・虹色輝度緩和
- **変更内容・実装詳細**:
  - **NavigationView 左端青選択バーの 120Hz GPU スプリング化 (`MainWindow.xaml`, `MainWindow.xaml.cs`, `UI/Motion/ProgressiveMotion.cs`)**:
    - グループ展開や階層跨ぎ時に標準 `SelectionIndicator` が瞬時に飛び跳ね・かくついていた問題を解消するため、標準 `SelectionIndicator` を非表示 (`HideBuiltInSelectionIndicator`) とし、専用オーバーレイ `NavSmoothIndicator`（テーマ連動 `#4CC2FF`/`#0067C0`）を `ProgressiveMotion.AnimateTranslation`（GPU Composition `SpringVector3Animation`）で滑らかに移動させるよう改善。重複選択再代入も防止。
  - **GitHub 配信リポジトリ公式固定 (`src/Essential.Core/Update/UpdatePolicy.cs`, `Navigation/AppShellContext.cs`, `Views/Profile/ProfileView.cs`)**:
    - `ProfileView` から編集可能なリポジトリ入力欄・保存ボタンを撤去し、`AppShellContext.GitHubUpdateRepository` を読み取り専用化、`GitHubUpdateRepository` コンストラクタでも公式リポジトリ (`Aikidoooo/Essential-Windows`) 以外の指定を拒否。
  - **アップデート時 +1,200 XP 配布 (`src/Essential.Core/Profile/AppProgress.cs`, `src/Essential.Core/Update/UpdatePolicy.cs`, `MainWindow.xaml.cs`)**:
    - `AppProgressStore.AwardSemanticAppUpdate`（`UpdateRewardXp = 1200`）と `WindowsSelfUpdateInstaller.LaunchUpdatePackageAndPrepareRestart` / `ConsumePendingUpdateRewardFlag` を実装し、旧固定値 `36` 呼び出しを置換。更新適用後の初回起動や新版上書き時に `+1,200 XP` を重複なく付与＋トースト通知。
  - **Gzip ベンチマーク横位置揃え修正 (`src/Essential.App/Views/Features/GzipView.cs`)**:
    - 「CPU vs GPU ベンチマーク実行」ボタンに `VerticalAlignment = VerticalAlignment.Bottom`・`Height = 32`・`MinHeight = 32` を指定し、「計測データサイズ（`8 MiB (推奨)`）」コンボボックス本体と水平位置を一致させた。
  - **ホバー虹色・スポットライト輝度の緩和 (`UI/Motion/ProgressiveMotion.cs`)**:
    - `RainbowGlowIntensity` 既定値を `1.0 -> 0.42`、最大アルファ上限 `150`、パステルプリズム階調へ調整し、`BuildSpotlightBrush` の輝度増分も抑制（ダーク時 `delta 38 -> 18`）して長時間の視認性・眼精疲労を軽減。
  - `tests/Essential.Core.Tests/FeatureEnginesTests.cs`:
    - 公式リポジトリ外拒否と `AwardSemanticAppUpdate` の `+1,200 XP`（重複配布防止）テストを追加。
- **検証結果（最終編集後再実行）**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **24 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - `dotnet build src\Essential.App\Essential.App.csproj -c Release -p:Platform=x64`: **0 警告 / 0 エラー**
  - ステージング経由 `dotnet publish` ＋ `robocopy` (`dist\Essential-win-x64`, `ROBOCOPY_EXIT=3`) ＋ 起動スモークテスト: `SMOKE_HANDLE=True, MS=745, ALIVE=True`
- **残る制約 / 未検証項目**:
  - サイドバー青バーの追従アニメーション、ホバー虹色の柔らかい発光感、Gzip ベンチマークボタン揃え、および実アップデート後の `+1,200 XP` 表示は実機 GUI 操作での目視確認対象。

## 29. NavigationView 青選択バーの二重表示解消（1本化）
- **原因**:
  - WinUI 3 の `NavigationViewItemPresenter` 内 `VisualStateManager` が選択時に標準の `SelectionIndicator` の `Opacity` を `1` に戻してしまうため、カスタム `NavSmoothIndicator` と二重に表示されていた。
- **修正・実装詳細**:
  - `src/Essential.App/MainWindow.xaml`, `src/Essential.App/Themes/EssentialStyles.xaml`:
    - `NavigationViewSelectionIndicatorForeground` リソースを `Transparent` へ上書きし（`MainNav.Resources` および Light/Dark 両テーマ）、標準インジケーターの描画を完全に抑止。
  - `src/Essential.App/MainWindow.xaml.cs`:
    - `HideBuiltInSelectionIndicator` で全対象に `Visibility.Collapsed`・`Width = 0`・`Height = 0` を設定し、`UpdateNavSmoothIndicator` で水平位置を左端 `x = 4.0` に固定して `NavSmoothIndicator` の 1 本のみ滑らかに移動するよう修正。
- **検証結果（最終編集後再実行）**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **24 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - `dotnet build src\Essential.App\Essential.App.csproj -c Release -p:Platform=x64`: **0 警告 / 0 エラー**
  - ステージング経由 `dotnet publish` ＋ `robocopy` (`dist\Essential-win-x64`, `ROBOCOPY_EXIT=3`) ＋ 起動スモークテスト: `SMOKE_HANDLE=True, MS=750, ALIVE=True`
- **残る制約 / 未検証項目**:
  - サイドバー上で青いバーが 1 本だけ滑らかに移動することの目視確認は [Essential.exe](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-win-x64\Essential.exe) 起動時の実機 GUI で確認対象。

---

## 30. 単一アプリケーション（スタンドアロン EXE / 配布パッケージ）としての統合

- **背景と設計検証**:
  - `Essential.App`（WinUI 3 + `WindowsAppSDKSelfContained=true`）に対して直接 `-p:PublishSingleFile=true` を適用した場合、MRT Core（`resources.pri`）および WinUI 3 ネイティブ依存 DLL が `AppContext.BaseDirectory` 上の実体ファイルを要求するため起動時にクラッシュする（`ExitCode=-532462766`）ことを実機検証で確認。
  - これを受け、WinUI 3 本体の自己完結 `win-x64` ランタイム一式と Sparse MSIX・補助ツールを内包した単一実行ファイルランチャー `Essential.SingleExe` を新設し、1 つの `.exe` で完結する配布形態を構築。
- **変更・新規作成ファイル**:
  - [Essential.SingleExe.csproj](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.SingleExe\Essential.SingleExe.csproj)（新規）:
    - アセンブリ名 `Essential`、バージョン `0.1.0`、アプリアイコン `..\Essential.App\Assets\icons\essential.ico`、自己完結・単一ファイル圧縮 EXE として構成。
    - `obj\payload\payload.zip`（`Essential.Payload.zip`）および `obj\payload\payload.sha256`（`Essential.Payload.sha256`）を埋め込みリソースとして同梱。
  - [Program.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.SingleExe\Program.cs)（新規）:
    - グローバル Mutex (`Global\Essential_SingleExe_Bootstrap_v1`) で排他制御し、ZipSlip パス検証付きで `%LocalAppData%\Essential\app` へランタイムを展開後、引数を引き継いで `Essential.exe` を起動。
    - 展開済み `Essential.exe` のバージョンを比較し、GitHub 自動更新等で既に新しい版（`> 0.1.0`）が導入されている場合は上書き（ダウングレード）を行わない設計。同一版かつ SHA-256 ハッシュ一致時は展開をスキップして高速起動。
    - Explorer により `essential_gzip_shell.dll` がロック中の場合は `.old` 退避フォールバックを実施。
  - [Build-ReleasePackage.ps1](D:\#AI開発\大型アプリ\Essential\Windows\scripts\Build-ReleasePackage.ps1)（新規）:
    - 単体テスト実行 → `Essential.App` 自己完結 `win-x64` 発行 → `tools\` 同梱 → `Build-ContextMenuMsix.ps1` による Sparse MSIX 生成＆署名 → 古い配布物（`Essential-0.8.1-win-x64.zip` や `.tmp`）整理 → `dist\Essential-win-x64` 同期 → `dist\Essential-0.1.0-win-x64.zip` 生成 → `payload.zip` / `payload.sha256` 埋め込み `Essential.SingleExe` 発行 → `dist\Essential-0.1.0-win-x64.exe` および `dist\SHA256SUMS.txt` 生成までを一括自動化。
- **生成された配布成果物 (`dist/`)**:
  - 単一実行アプリ: [Essential-0.1.0-win-x64.exe](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.exe) (`206,816,754 bytes`, SHA-256: `2a1a63fbbab8a4a16557caea172abef09be4100d3a5b81353dffa1d975466055`, FileVersion `0.1.0.0` / ProductVersion `0.1.0`)
  - 配布・GitHub 自動更新用 ZIP: [Essential-0.1.0-win-x64.zip](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.zip) (`151,109,019 bytes`, SHA-256: `929310a7bf386f878b84d29c4db83e7087bb86816315bf77b100c9ae9b2eb7c6`)
  - チェックサム一覧: [SHA256SUMS.txt](D:\#AI開発\大型アプリ\Essential\Windows\dist\SHA256SUMS.txt)
  - 従来の展開済みフォルダ同期: [Essential-win-x64](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-win-x64)
- **検証結果（実機・自動テスト）**:
  - `scripts\Build-ReleasePackage.ps1`: 終了コード `0` で全工程完了（古い `Essential-0.8.1-win-x64.zip` および `.tmp` ファイルの削除確認済み、`Get-FileHash` が `SHA256SUMS.txt` と完全一致）。
  - 単一 EXE 実機起動スモークテスト（1 回目・初回展開あり）: `WRAPPER_EXIT=0`, `CHILD_PID=11440` (`%LocalAppData%\Essential\app\Essential.exe`), `HANDLE=True`, `ALIVE=True`, `MS=3032`。
  - 単一 EXE 実機起動スモークテスト（2 回目・キャッシュ再利用）: `WRAPPER_EXIT=0`, `CHILD_PID=25664`, `HANDLE=True`, `ALIVE=True`, `MS=458`。
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **24 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）。


## 30. Gzip エンジン第2弾超高速化・安定性強化（失敗率0の3段階パイプライン＋単一ファイル並列展開）
- **背景・目標**:
  - 前回記録（`Sunflower-beta2` 638.08 MiB 圧縮 `1,143 ms` / 展開 `405 ms`）をさらに更新しつつ、破損データや非対応境界でも異常終了・ハングしない「失敗率 0」の安全性と完全標準互換性を維持する。
- **ファイル別プロファイル結果と改善内容 (`native\essential-core-win\src\gzip_engine\zip_archive.rs`)**:
  - **1. 4 地点高速非圧縮サンプリング (`probe_file_incompressible`)**:
    - 従来は `.msi` (`160 MB`)・`-setup.exe` (`128 MB`)・`yt-dlp.exe` (`17.8 MB`) 計 `307 MB` を全体レベル 3 Deflate した後に「縮まないため `Stored` へ破棄」していた。512 KiB 以上のファイルについて `20%・40%・60%・80%` の 4 地点各 32 KiB を `Compression::fast()` で 1 ms 未満で試圧縮し、圧縮率 97.5% 以上を即 `Stored` バイパスすることで無駄な圧縮計算を完全に削減。
  - **2. Read / Compress / Write 3 段階パイプライン並列化 (`pack_zip_paths`, `mpsc::sync_channel`)**:
    - 読み込み・並列圧縮ユニット (`prepare_work_unit`) と順序保持書き出し (`RawZipWriter`, 16 MiB バッファ) をパイプライン化し、I/O 待機と CPU Deflate / CRC-32 をオーバーラップ実行。
    - 大ファイル内のチャンク処理も `rayon::join` によるキャッシュ散逸を廃止し、同一コア上で L2/L3 キャッシュホットな状態で `CrcHasher` と Deflate を連続実行。
  - **3. プライベート Extra Field (`0xE547` / `"EGP1"`) による安全検証付き単一ファイル並列展開**:
    - 独立 `FlushCompress::Sync` 分割された大ファイル（例: `ffmpeg.exe` 145 MB、`ffprobe.exe` 145 MB）のチャンク境界長表を Central Directory Extra Field (`0xE547`) へ格納（ZIP 規格 APPNOTE 準拠のため `7-Zip` や Explorer は影響なく無視）。
    - 展開時は合計圧縮長・合計展開長を事前検証した上で、`extract_chunked_jobs_parallel` が全コアでチャンク並列 `zlib-rs` `Decompress::new(false)` + 並列 CRC-32 を実行し、`out_file.set_len` 済みファイルへ即書き込み。
    - 非チャンクエントリも `ReusableUnpackCtx` (`par_iter().for_each_init`) によりスレッドあたり 1 回のみ `File::open(zip_path)` と 4 MiB I/O バッファを再利用し、ファイルオープンおよび Defender 走査オーバーヘッドを極小化。
  - **4. 失敗率 0 の安全フォールバックと無限ループ防止**:
    - `decompress_deflate_chunk` において、出力容量余白があるのに `Status::BufError` で入出力とも無進捗が続く途中切断・壊れデータに対して 2 ステップで即座に `Err` 停止するガードを追加（並列チェック不一致時は標準シングルスレッド `DeflateDecoder` へ安全自動フォールバック）。
    - `extract_chunked_jobs_parallel` 内の `.unwrap()` を排除し、フォールバック時の進捗カウンタ重複による誤上限検知や未処理チャンク滞留 (`pending.clear()`) も解消。
  - **単体テスト追加**:
    - `chunked_sync_deflate_decodes_both_serially_and_independently_in_parallel`
    - `chunked_zip_roundtrip_beats_single_stream_and_passes_zip_archive`
    - `chunk_index_mismatch_gracefully_falls_back_to_standard_inflate`
    - `edge_sizes_and_repeated_stress_roundtrip_zero_errors`（0B / 1B / 2MiB境界 / 600KiB乱数 / 空ディレクトリ 5 回連続往復）
- **最終検証結果（全編集・Release 発行後の実測）**:
  - Rust (`essential-core-win` `cargo test`): **19 passed / 0 failed**（警告 0）
  - Rust COM Shell Extension (`essential-gzip-shell` `cargo test`): **1 passed / 0 failed**
  - C# Core (`Essential.Core.Tests` `dotnet test`): **24 passed / 0 failed / 0 skipped**
  - WinUI 3 Release ビルド (`Essential.App` x64): **0 警告 / 0 エラー**（`stageDir` 同期により `dist\Essential-win-x64\essential_core.dll` と `tools\essential-gzip.exe` の SHA-256 完全一致確認、ロック中 `essential_gzip_shell.dll` は同一バイナリ維持）
  - `Sunflower-beta2` (669,079,667 bytes / 14 ファイル) 公開版バイナリ 3 回試行中央値:
    - **Essential Gzip CLI (`essential-gzip.exe`)**:
      - **圧縮 (Pack)**: **`650 ms`**（試行: 693, 650, 634 ms / 内部計測 **`571.8 ms`** / 出力サイズ: `468,268,970` bytes）→ 前回記録 `1,143 ms` 比 **約 1.76 倍高速** / `7-Zip` (`7,905 ms`) 比 **約 12.2 倍高速**
      - **展開 (Unpack)**: **`264 ms`**（試行: 265, 264, 252 ms / 内部計測 **`180.5 ms`**）→ 前回記録 `405 ms` 比 **約 1.53 倍高速** / `7-Zip` (`1,669 ms`) 比 **約 6.3 倍高速**
    - **整合性検証**: 展開後全 14 ファイル SHA-256 ハッシュ比較 100% 一致、`7z t`・`essential-gzip verify` 全件合格。
  - Sparse MSIX `Essential.Gzip.ContextMenu` (`0.8.1.0`, `Status : Ok`) / 配布 ZIP `dist\Essential-0.8.1-win-x64.zip` (`160,853,868` bytes, `7z t` 合格)
  - WinUI 3 専用進捗ウィンドウ E2E (`Essential.exe --gzip-job %TEMP%\essential_gzip_job_*.txt`):
    - 複数ファイル→1ZIP (`E2E_PACK_UI`): `EXITED=True, CODE=0, MS=539`
    - 展開 (`E2E_UNPACK_UI`): `EXITED=True, CODE=0, MS=552`
    - `Sunflower-beta2` UI 圧縮 (`E2E_SUNFLOWER_UI`): `EXITED=True, CODE=0, MS=1145`（ウィンドウ描画＋自動クローズ込みで約 1.1 秒）
    - 本体起動スモーク (`Essential.exe`): `APP_SMOKE_ALIVE=True`

---

## 31. 単一EXEのスタートメニューショートカット＆Windows「インストールされているアプリ」登録・アンインストーラー対応

- **目的**:
  - `Essential-0.1.0-win-x64.exe` のままダブルクリックで即アプリ起動する体験を保ちつつ、Windows 標準のスタートメニュー登録と「設定」＞「アプリ」＞「インストールされているアプリ」への表示・アンインストール機能を追加する。
- **新規作成・変更ファイル**:
  - [WindowsInstallMetadata.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Shared\WindowsInstallMetadata.cs)（新規・共有）:
    - `%LocalAppData%\Essential\app`、スタートメニューショートカット `%AppData%\Microsoft\Windows\Start Menu\Programs\Essential.lnk`、レジストリ `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\EssentialWindows`、`uninstall.ps1` 生成ロジックとエスケープ処理を一元化。
    - `Essential.Core` と `Essential.SingleExe` の双方から `<Compile Include>` で共有し、余分な NuGet バイナリ肥大化なしにロジック共有＆単体テスト可能にした。
  - [WindowsShellIntegration.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Shared\WindowsShellIntegration.cs)（新規・共有）:
    - COM `IShellLinkW` / `IPersistFile` によりスタートメニューショートカット (`Essential.lnk`) を数ミリ秒で生成。
    - `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\EssentialWindows` へ `DisplayName` / `DisplayVersion` / `Publisher` / `DisplayIcon` / `InstallLocation` / `EstimatedSize` / `UninstallString` / `QuietUninstallString` / `NoModify` / `NoRepair` / `InstallDate` を登録。
    - `uninstall.ps1`（UTF-8 BOM 付き）を生成し、対話確認ダイアログ、ユーザーデータ (`prefs`) の削除／引き継ぎ選択、実行中プロセスの停止、関連付けられた `Essential.Gzip.ContextMenu` Sparse MSIX の解除、ショートカット・レジストリ・アプリ本体の削除に対応。
  - [Essential.Core.csproj](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.Core\Essential.Core.csproj) / [Essential.SingleExe.csproj](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.SingleExe\Essential.SingleExe.csproj) / [Essential.App.csproj](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\Essential.App.csproj):
    - 共有ファイル (`WindowsInstallMetadata.cs` / `WindowsShellIntegration.cs`) をリンク登録。
  - [Program.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.SingleExe\Program.cs):
    - `Essential-0.1.0-win-x64.exe` 起動時にランタイム展開後、`WindowsShellIntegration.EnsureInstalledIntegration(...)` を呼び出して即座に `Essential.exe` を起動。バージョン解決を `AssemblyInformationalVersion` + 配置済み exe バージョン基準へ共通化。
  - [App.xaml.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\App.xaml.cs):
    - `%LocalAppData%\Essential\app` 配下で動作中かつ既にアンインストール登録がある場合は、`OnLaunched` の非同期タスクで `DisplayVersion` や `EstimatedSize` を最新化（GitHub 自動更新後も表記を同期）。
  - [WindowsInstallMetadataTests.cs](D:\#AI開発\大型アプリ\Essential\Windows\tests\Essential.Core.Tests\WindowsInstallMetadataTests.cs)（新規）:
    - `BuildUninstallCommand` / `BuildUninstallScript` / `IsManagedAppDirectory` / バージョン比較 / 容量計算の 5 件のテストを追加。
- **生成成果物 (`dist/`)**:
  - [Essential-0.1.0-win-x64.exe](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.exe) (`206,860,026 bytes`, SHA-256: `d37aa36a187a89793fb13c41533b4c3326a105a736ce4968f9bdeb989604d152`)
  - [Essential-0.1.0-win-x64.zip](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.zip) (`151,123,923 bytes`, SHA-256: `4e8b9eeb7336fcd1456700a714f7e429cb738595c011e3df8b801c7adcbb44b5`)
  - [SHA256SUMS.txt](D:\#AI開発\大型アプリ\Essential\Windows\dist\SHA256SUMS.txt)
- **検証結果（実機・自動テスト）**:
  - 単体別フォルダへ `Essential-0.1.0-win-x64.exe` のみコピーした独立起動テスト:
    - 1 回目 (`ISOLATED_1ST_LAUNCH`): `WRAPPER_EXIT=0`, `HANDLE=True`, `ALIVE=True`, `MS=3267`
    - スタートメニューショートカット確認: `%AppData%\Microsoft\Windows\Start Menu\Programs\Essential.lnk` (`LNK_EXISTS=True`, Target=`%LocalAppData%\Essential\app\Essential.exe`) → ショートカット経由起動 `MS=210` (`ALIVE=True`)
    - レジストリ登録確認 (`HKCU\...\Uninstall\EssentialWindows`): `DisplayName=Essential`, `DisplayVersion=0.1.0`, `EstimatedSize=397678 KB`, `uninstall.ps1` UTF-8 BOM (`EF BB BF`) 確認
    - 2 回目 (`ISOLATED_2ND_LAUNCH`): `WRAPPER_EXIT=0`, `HANDLE=True`, `ALIVE=True`, `MS=456`
  - レジストリ `QuietUninstallString` 実機検証: `QUIET_UNINSTALL_EXIT=0`、`app`・`uninstall.ps1`・`Essential.lnk`・レジストリキー全削除を確認。
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **29 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）。

---

## 32. プロフィール設定の再フェードイン抑制・右下 5 秒更新通知・起動高速化

- **要望と対応内容**:
  1. **プロフィールと設定の再フェードイン抑制**:
     - [ProfileView.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\Views\Profile\ProfileView.cs) の `Refresh(bool animateEntrance = false)` へフラグを追加し、コンストラクタ初回生成時および [MainWindow.xaml.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\MainWindow.xaml.cs) の `NavigateToShellTag("profile")` で他画面・他機能から遷移した時（`enteringFromElsewhere`）のみ 1 回だけ `AnimateEntrance` とレベルバーアニメーションを再生するように変更。
     - 表示名保存、GPU 検出完了 (`LoadGpuInfoAsync`)、テーマ／モーション切替 (`OnShellStateChanged`)、Gzip ON/OFF、yt-dlp や GitHub 更新確認時の画面内再描画では `animateEntrance: false` として、下からの再フェードインやバーの 0 リセットを完全に抑止。
  2. **新バージョン検出時の右下 5 秒更新通知**:
     - [MainWindow.xaml](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\MainWindow.xaml) 右下にフロートカード `UpdateToastCard`（Segoe Fluent `\uE895` アイコン、タイトル、1行案内、`更新画面を開く` ボタン、閉じる `✕` ボタン、GPU スケール縮小カウントダウンバー `UpdateToastCountdownFill`）を追加。
     - [MainWindow.xaml.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\MainWindow.xaml.cs) の起動時更新検出を中央モーダル `ContentDialog` から `ShowUpdateToast(rel)` へ置き換え、`5 秒` の `DispatcherTimer` と [ProgressiveMotion.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\UI\Motion\ProgressiveMotion.cs) の `AnimateDismissSlideOut` / `AnimateLinearScaleXCountdown` により滑らかに出入り・自動消滅するように実装。
     - 併せて [EssentialStyles.xaml](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\Themes\EssentialStyles.xaml) 内で存在しないリソース `SubtleButtonStyle` を参照していた `EssentialSubtleActionButtonStyle` を `DefaultButtonStyle` ベース + 透明背景/枠へ修正し、XAML ロード時の `XamlParseException` 潜在不具合を解消。
  3. **アプリ起動の高速化**:
     - [Program.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.SingleExe\Program.cs): 2 回目以降の起動時は 151 MB ZIP リソースやグローバル Mutex・PE バージョンパースを待たず、64 バイトの SHA-256 マーカー一致確認後すぐに `Essential.exe` を先行起動する高速パスを実装。
     - [Essential.SingleExe.csproj](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.SingleExe\Essential.SingleExe.csproj): `EnableCompressionInSingleFile` を `false` に設定し（内部 `payload.zip` は引き続き圧縮）、.NET ランタイムの起動時解凍負荷を排除。
     - [App.xaml.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\App.xaml.cs): 起動直後のバックグラウンドスレッドで `appearance` / `app_progress` / `routine` / `subscriptions` / `profile` / `design_access` 全ストアと `FeatureCatalog` を並列先読み。
     - [FluentKit.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\UI\Fluent\FluentKit.cs) / [ProgressiveMotion.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\UI\Motion\ProgressiveMotion.cs) / [HomeView.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\Views\Shell\HomeView.cs) / [MainWindow.xaml.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\MainWindow.xaml.cs): `Style` ルックアップキャッシュ (`StyleCache`)、Compositor イージング関数キャッシュ (`EntranceEasingCache`)、`HomeView` の `AppLevel`/`XP` 重複読込削減、`HideBuiltInSelectionIndicator` の選択項目限定、タイトルバーアイコンの `DecodePixelWidth = 40` 指定を適用。
- **更新された成果物 (`dist/`)**:
  - [Essential-0.1.0-win-x64.exe](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.exe) (`296,648,187 bytes`, SHA-256: `7294b9465127a90a522851766e7bab4fb2645d9dca7d7c3c9b11f03a59813230`)
  - [Essential-0.1.0-win-x64.zip](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.zip) (`151,127,655 bytes`, SHA-256: `b684eed9165b86b2be5cea79db5d674bea30b6b138b5ff9772c087f77f0ad921`)
  - [SHA256SUMS.txt](D:\#AI開発\大型アプリ\Essential\Windows\dist\SHA256SUMS.txt)
- **検証・起動計測結果（15 ms ポーリング実測）**:
  - 単一 EXE 初回起動 (`SINGLE_1ST`): `2887 ms` (`ALIVE=True`, 変更前 `3267 ms` から約 380 ms 短縮)
  - 単一 EXE 再起動 (`SINGLE_2ND` / `SINGLE_3RD`): **`253 ms`** (`ALIVE=True`, 変更前 `456 ms` から約 203 ms 短縮・約 1.8 倍高速)
  - スタートメニューショートカット起動 (`START_MENU_LNK`): **`207 ms`** (`ALIVE=True`)
  - 本体 EXE 直接起動 (`DIRECT_EXE_1ST` / `DIRECT_EXE_2ND`): `222 ms` / **`191 ms`** (`ALIVE=True`)
  - レジストリ `QuietUninstallString` 実機検証: `QUIET_UNINSTALL_EXIT=0`, `CLEANED=True`
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **29 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
- **残る制約 / 実機 GUI 目視項目**:
  - 右下 5 秒更新通知 (`ShowUpdateToast`) および「プロフィールと設定」画面内のトグル／テーマ変更時に下から再フェードインしない挙動はコンパイル・アプリ起動までは検証済みで、視覚的な動きは実機 GUI 操作（および GitHub 新版公開後の起動時）に目視確認対象。



---

## 33. Windows 準拠のウィンドウ位置・サイズ復元と初回起動時の中央配置

- **背景と改善内容**:
  - 従来 `MainWindow` は毎回 `TrySetWindowSize(hwnd, 1340, 880)` のみを呼び出していたため、初回起動時も中央配置にならず、さらに前回ユーザーが移動・リサイズ・スナップ・最大化した位置が引き継がれず固定位置に戻っていた。
  - **新規作成・変更ファイル**:
    - [WindowPlacementPolicy.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.Core\Platform\WindowPlacementPolicy.cs)（新規）:
      - 作業領域 (`WorkArea`) 基準の初回中央座標算出 `ComputeCenteredRect`、画面外・切断済みマルチモニター座標を安全に収める `ClampToWorkArea`、同時複数起動時のカスケードオフセット計算 (`28 px` 刻み) を実装。
    - [WindowPlacementPolicyTests.cs](D:\#AI開発\大型アプリ\Essential\Windows\tests\Essential.Core.Tests\WindowPlacementPolicyTests.cs)（新規・4 件）:
      - 中央配置、小解像度画面でのサイズクランプ、画面外座標復元クランプ、複数起動カスケードの単体テストを追加。
    - [MainWindow.xaml.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\MainWindow.xaml.cs):
      - Win32 `GetStartupInfoW`（Windows ショートカットの「最大化して実行」「通常」や明示座標指定 `STARTF_USESHOWWINDOW` / `STARTF_USEPOSITION` / `STARTF_USESIZE`）を尊重。
      - 保存済み配置がない **初回起動時** は `DisplayArea.WorkArea` の中央に既定サイズ (`1340 × 880`、小画面時は作業領域内へクランプ) で配置。
      - ウィンドウの移動・リサイズ・最大化／復元 (`AppWindow.Changed` の 350ms デバウンス保存 + `Closed` 時確定保存) を `appearance.json` (`window_placement_saved` / `window_x` / `window_y` / `window_w` / `window_h` / `window_maximized`) へ保存し、**2 回目以降の起動**で前回配置・最大化状態を復元（他インスタンス実行時は Windows 風に `+28 px` カスケード）。
- **更新された配布成果物 (`dist/`)**:
  - [Essential-0.1.0-win-x64.exe](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.exe) (`296,656,379 bytes`, SHA-256: `fdeaae1aefc29aa6c379b39b28b1d289c1f9ce855503aec76a95b0202d257f74`)
  - [Essential-0.1.0-win-x64.zip](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.zip) (`151,136,707 bytes`, SHA-256: `3b9d67c51ceffe919ec4a2d9fa8b0a317eb7cb31cbd2e2d233339af56d654b33`)
  - [SHA256SUMS.txt](D:\#AI開発\大型アプリ\Essential\Windows\dist\SHA256SUMS.txt)
- **実機ウィンドウ座標・自動テスト検証結果**:
  - 作業領域 `1920 × 1032` 環境での単一 EXE 実機計測:
    - **初回起動 (`SINGLE_1ST`)**: **`X=290, Y=76, W=1340, H=880`**（厳密な中央配置 `(1920-1340)/2=290`, `(1032-880)/2=76` を確認）
    - ユーザー移動・リサイズ (`X=180, Y=120, W=1100, H=740`) → `WM_CLOSE` 終了 → **2 回目起動 (`SINGLE_2ND`)**: **`X=180, Y=120, W=1100, H=740`** へ完全復元を確認。
    - `QuietUninstallString` 後片付け確認: `QUIET_UNINSTALL_EXIT=0`
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **33 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）。

---

## 34. 全フェードインアニメーションの下方向統一

- **対象と原因**:
  - タブ・シェル戻り遷移 (`AnimatePageEnter(..., forward: false)`) が `Y=-10f`（上から降下）、上部トースト (`ShowToast`) が `Y=-10f`（上から降下）、空間スタガー (`AnimateSpatialStagger`) と右下更新通知 (`ShowUpdateToast`) が水平オフセット (`X`) 付きで出現していたため、入場方向が統一されていなかった。
- **変更ファイル**:
  - [ProgressiveMotion.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\UI\Motion\ProgressiveMotion.cs):
    - `AnimateEntrance`: 負の `offsetY` が渡されても正値へ正規化し、常に下から (`Y >= 0 → 0`) 立ち上がるよう保証。
    - `AnimateSpatialStagger`: `offsetX` を `0f`、初期位置を `offsetY: 16f` に統一（横ずれなしの下から波状入場）。
    - `AnimatePageEnter`: `forward` の有無を問わず `Scale=0.978f → 1.0` かつ `Translation Y = +16f / +12f → 0` とし、全画面・全戻り遷移で下からフェードインするように統一。
  - [MainWindow.xaml.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\MainWindow.xaml.cs):
    - `ShowToast`: `offsetY: -10f` → `12f`（下からフェードイン）に変更。
    - `ShowUpdateToast` / `HideUpdateToast`: `offsetX: 0f` / `offsetY: 16f`（出現時は真下から）、退避時は `offsetX: 0f` / `offsetY: 14f`（真下へ）に変更。
- **更新された成果物 (`dist/`)**:
  - [Essential-0.1.0-win-x64.exe](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.exe) (`296,656,379 bytes`, SHA-256: `986b950a0d2c5712d458f473bf12ab92bc0ea1345f5e1912178e89c340d234d6`)
  - [Essential-0.1.0-win-x64.zip](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.zip) (`151,136,741 bytes`, SHA-256: `e0be4b015cfcf8bef681f0f95175f32fd48ea626b59c377f40463b3e30b6fb3f`)
  - [SHA256SUMS.txt](D:\#AI開発\大型アプリ\Essential\Windows\dist\SHA256SUMS.txt)
- **検証結果**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **33 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - `Build-ReleasePackage.ps1`: 終了コード `0`
  - `Essential-0.1.0-win-x64.exe` 実機起動スモーク: `WRAPPER_EXIT=0, ALIVE=True, MS=2842`、`CLEANUP_EXIT=0`

---

## 35. GitHub 新規リポジトリ `Essential-for-Windows` 公開および `v0.1.0` リリース疎通確認

- **公開先リポジトリ / リリース URL**:
  - リポジトリ: https://github.com/Aikidoooo/Essential-for-Windows (`public`, ブランチ `main`)
  - 初回リリース (`v0.1.0`): https://github.com/Aikidoooo/Essential-for-Windows/releases/tag/v0.1.0
- **リポジトリ参照更新と新規整備ファイル**:
  - [UpdatePolicy.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.Core\Update\UpdatePolicy.cs): `DefaultRepository` と UserAgent を `Aikidoooo/Essential-for-Windows` へ更新。
  - [WindowsInstallMetadata.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Shared\WindowsInstallMetadata.cs): `AppAboutUrl` を `https://github.com/Aikidoooo/Essential-for-Windows` へ更新。
  - [FeatureEnginesTests.cs](D:\#AI開発\大型アプリ\Essential\Windows\tests\Essential.Core.Tests\FeatureEnginesTests.cs): 自動更新モックテストのリポジトリ参照を `Aikidoooo/Essential-for-Windows` へ更新。
  - [.gitignore](D:\#AI開発\大型アプリ\Essential\Windows\.gitignore)（新規） / [README.md](D:\#AI開発\大型アプリ\Essential\Windows\README.md)（`v0.1.0` 構成に合わせて刷新）。
- **公開アセット (`v0.1.0`)**:
  - [Essential-0.1.0-win-x64.exe](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.exe) (`296,656,379 bytes`, SHA-256: `7d2b44629c7437cec09ca0f64ab62f2ecd3a8de07e4c35ed25745638dc953b78`)
  - [Essential-0.1.0-win-x64.zip](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.zip) (`151,136,659 bytes`, SHA-256: `f522fb5e661c8317fdcfac85e59befb06d85b8d47c8ca33050c7ae55ab384f38`)
  - [SHA256SUMS.txt](D:\#AI開発\大型アプリ\Essential\Windows\dist\SHA256SUMS.txt) (`188 bytes`)
- **本番リリース疎通・自動テスト検証結果**:
  - `dotnet test tests\Essential.Core.Tests\Essential.Core.Tests.csproj -c Release`: **33 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - 本番 `https://api.github.com/repos/Aikidoooo/Essential-for-Windows/releases/latest` に対する `GitHubUpdateRepository` 実機疎通確認:
    - 現在版 (`0.1.0`): `CHECK_0_1_0=UpToDate | 最新版 (v0.1.0) を使用中です`
    - 旧版想定 (`0.0.9`): `CHECK_0_0_9=UpdateAvailable | TAG=v0.1.0 | ASSET=Essential-0.1.0-win-x64.zip | SIZE=151136659 | SHA=f522fb5e661c8317fdcfac85e59befb06d85b8d47c8ca33050c7ae55ab384f38`
    - 実 CDN からのダウンロード・SHA-256 整合性検証・ZipSlip チェック・展開ステージング: `DOWNLOAD_AND_STAGE_OK=True`


---

## 36. Gzip 展開時 Windows Defender (AMSI) 並列スキャン・WinZip AES-256 暗号化・非管理者設計 (`asInvoker`)・Mark of the Web 継承

- **目的**:
  - 悪意ある圧縮アーカイブからの被害防御を実運用レベルへ引き上げるため、展開時の Windows Defender 連携マルウェアスキャン、WinZip AE-2 準拠 AES-256 暗号化/復号、管理者権限を使わない標準ユーザー (`asInvoker`) 設計、および NTFS Mark of the Web (`:Zone.Identifier`) 継承を統合しつつ、最速クラスの展開速度を維持する。
- **新規作成・変更ファイル**:
  - [security.rs](D:\#AI開発\大型アプリ\Essential\Windows\native\essential-core-win\src\gzip_engine\security.rs)（新規）:
    - Windows 標準 `amsi.dll` を動的ロードし、`OnceLock` キャッシュ済み `HAMSICONTEXT` とスレッド毎の RAII `AmsiSession` (`ThreadAmsiScanner`) により標準ユーザー権限で並列マルウェアスキャンを実行（`AMSI_RESULT >= 32768` および `16384..=20479` を脅威判定）。
    - 速度と検知率を両立するため、2 MiB 以下のファイルは 100% 全量スキャン、2 MiB 超の大容量ファイルは展開パイプライン上で先頭 256 KiB + 末尾 64 KiB を再読み込みなしで並列スキャンし、OS の Windows Defender リアルタイム保護および MoTW 継承と多層防御を構成。
    - NTFS 代替データストリーム `<archive>:Zone.Identifier` を 1 回だけ安全に読み込み（64 KiB 上限、`ZoneId=0` はゼロオーバーヘッドで無視、不正内容は `ZoneId=3` へサニタイズ）、全展開ファイルへ `:Zone.Identifier` を並列継承する `read_mark_of_the_web` / `apply_mark_of_the_web` を実装。
  - [zip_crypto.rs](D:\#AI開発\大型アプリ\Essential\Windows\native\essential-core-win\src\gzip_engine\zip_crypto.rs)（新規）:
    - WinZip AES-256（AE-2 / Compression Method `99` / Extra Field `0x9901`）の暗号化・復号を実装（AE-1/AE-2 の AES-128/192/256 復号にも対応）。
    - PBKDF2-HMAC-SHA1 (1000 反復) + `Zeroizing` 鍵バッファ消去 + 定数時間認証タグ検証 (HMAC-SHA1-80) + AES-NI 4 ブロック並列 CTR 暗号化/復号 + 256 MiB 超ファイル向けストリーミング暗号化器 (`WinZipAes256StreamEncryptor`) を実装。
  - [Cargo.toml](D:\#AI開発\大型アプリ\Essential\Windows\native\essential-core-win\Cargo.toml): `aes`, `hmac`, `pbkdf2`, `sha1`, `getrandom`, `zeroize` を追加。
  - [mod.rs](D:\#AI開発\大型アプリ\Essential\Windows\native\essential-core-win\src\gzip_engine\mod.rs) / [zip_archive.rs](D:\#AI開発\大型アプリ\Essential\Windows\native\essential-core-win\src\gzip_engine\zip_archive.rs):
    - `GzipError::{MalwareDetected, PasswordRequired, InvalidPassword}` を追加。
    - ZIP 並列展開（単発エントリ / チャンク並列 `EGP1` / AES-256 復号）および CGA1 展開へインライン Defender AMSI スキャンと MoTW 継承を統合。マルウェア検知時はフォールバックせず即座に中断し、ステージングディレクトリごと破棄して未公開のまま終了。
    - `zip` クレート 2.6.1 がパース時に `0x9901` を剥がす仕様に対応し、暗号化エントリ時のみ Central Directory 生レコードから `0x9901` を直接読み取る `read_winzip_aes_from_central_header` を実装。
  - [essential_gzip.rs](D:\#AI開発\大型アプリ\Essential\Windows\native\essential-core-win\src\bin\essential_gzip.rs) / [lib.rs](D:\#AI開発\大型アプリ\Essential\Windows\native\essential-core-win\src\lib.rs):
    - CLI に `-p` / `--password`、`--no-scan`、`--no-motw` オプションを追加。
    - 既存 C-ABI の互換性を維持しつつ `essential_gzip_pack_paths_secure` / `essential_gzip_unpack_paths_secure` / `essential_gzip_verify_path_secure` をエクスポート。
  - [app.manifest](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\app.manifest): `<requestedExecutionLevel level="asInvoker" uiAccess="false" />` を明示宣言し、通常の圧縮・展開・AMSI・MoTW・AES-256 すべてを非管理者権限で完結する構成を固定。
  - [EssentialNativeCore.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.Core\Native\EssentialNativeCore.cs) / [GzipEngine.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.Core\Features\Gzip\GzipEngine.cs):
    - 新 C-ABI 関数を P/Invoke 連携し、パスワードバイト配列を `Array.Clear` で即座に消去。`GzipInspectInfo.Encrypted` と `PackManyAsync` / `UnpackManyAsync` / `VerifyAsync` の暗号化・スキャン・MoTW オプションを追加。
  - [GzipView.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\Views\Features\GzipView.cs) / [GzipProgressWindow.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\UI\Platform\GzipProgressWindow.cs):
    - Gzip 画面に `PasswordBox`（任意 AES-256）と検査結果の暗号化・Defender AMSI / MoTW 表示を追加。
    - 専用進捗ウィンドウ（右クリックメニュー展開含む）に暗号化 ZIP 用のインラインパスワード再入力 UI（`復号して展開`）と Windows Defender 検知ブロック時の明確な警告表示を追加。
  - [NativeCoreTests.cs](D:\#AI開発\大型アプリ\Essential\Windows\tests\Essential.Core.Tests\NativeCoreTests.cs): AES-256 暗号化・検証・誤パスワード拒否・MoTW 継承の C# ネイティブ統合テストを追加。
- **検証・ベンチマーク結果（全編集および Release パッケージ化後の実測、標準ユーザー `IS_ADMIN=False`）**:
  - **自動テスト**:
    - Rust (`essential-core-win` `cargo test`): **24 passed / 0 failed**（実機 Windows Defender AMSI による AES-256 ZIP 内 68B EICAR 公開前ブロックテスト `defender_amsi_blocks_eicar_inside_encrypted_zip_before_publish` 含む、警告 0）
    - Rust COM Shell Extension (`essential-gzip-shell` `cargo test`): **1 passed / 0 failed**
    - .NET (`Essential.Core.Tests` `dotnet test -c Release`): **34 passed / 0 failed / 0 skipped**（0 警告 / 0 エラー）
  - **7-Zip 双方向 AES-256 互換 & MoTW 検証**:
    - Essential Gzip AES-256 ZIP → `7z t` / `7z x` SHA-256 完全一致 (`INTEROP_EG_TO_7Z=OK`)
    - 7-Zip `-mem=AES256` ZIP（`:Zone.Identifier` `ZoneId=3` 付与）→ Essential Gzip 展開 SHA-256 完全一致＋全展開ファイルへの `ZoneId=3` 継承確認 (`INTEROP_7Z_TO_EG_AND_MOTW=OK`)
  - **`Sunflower-beta2`（14 ファイル / 669,079,667 bytes / 638.08 MiB）実測速度（3 回試行中央値・全 14 ファイル SHA-256 完全一致）**:
    - **平文 ZIP 圧縮**: **`636 ms`**（試行: 626, 636, 693 ms / `468,268,970` bytes）→ 7-Zip 平文 (`7,905 ms`) 比 **約 12.4 倍高速**
    - **平文 ZIP 展開（Defender AMSI 並列スキャン有効・デフォルト）**: **`341 ms`**（試行: 341, 330, 374 ms）→ 7-Zip 平文 (`1,669 ms`) 比 **約 4.9 倍高速**（`--no-scan` 中央値 `263 ms` 比の純増わずか `+78 ms`）
    - **AES-256 暗号化 ZIP 圧縮**: **`827 ms`**（試行: 827, 820, 860 ms / `468,269,670` bytes）→ 7-Zip `-mem=AES256` (`9,131 ms`) 比 **約 11.0 倍高速**（`7z t` 検証通過）
    - **AES-256 暗号化 ZIP 展開（復号＋HMAC 検証＋Defender AMSI 有効）**: **`373 ms`**（試行: 390, 363, 373 ms）→ 7-Zip `-mem=AES256` 展開 (`1,745 ms`, 試行: 1745, 1805, 1737 ms) 比 **約 4.7 倍高速**
  - **非管理者権限・配布成果物・WinUI 3 E2E**:
    - `Essential.exe` の `level="asInvoker"` マニフェスト埋め込み確認 (`EXE_HAS_AS_INVOKER=True`)
    - WinUI 3 専用進捗ウィンドウ E2E (`pack-zip` → MoTW 付き `unpack` + 自動クローズ): `WINUI_E2E_PACK_EXIT=0`, `WINUI_E2E_UNPACK_EXIT=0`, `WINUI_E2E_UNPACK_SHA256_AND_MOTW=OK`
    - メインアプリ起動スモーク: `APP_SMOKE_ALIVE=True` / `Sunflower-beta2` 無傷確認 (`FILES:14, BYTES:669079667`)
    - `Build-ReleasePackage.ps1` 完了成果物:
      - [Essential-0.1.0-win-x64.exe](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.exe) (`296,828,411` bytes, SHA-256: `8e38934a58b4fdcccd0a530f98f3a533f520148c50dd9a6b942b51cc52aabfc9`)
      - [Essential-0.1.0-win-x64.zip](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.0-win-x64.zip) (`151,307,180` bytes, SHA-256: `f3142664bcdfc1039d1aaa01b54c80a0574c352b2317adf34985986420e466ea`, `7z t` 合格)
      - [SHA256SUMS.txt](D:\#AI開発\大型アプリ\Essential\Windows\dist\SHA256SUMS.txt)


---

## 37. Essential for Windows `v0.1.1` バージョン更新・GitHub Releases 公開・自動更新疎通確認

- **公開先リポジトリ / リリース URL**:
  - リポジトリ: https://github.com/Aikidoooo/Essential-for-Windows (`main` コミット `cdb25b3`)
  - 公開リリース (`v0.1.1` / `Latest`): https://github.com/Aikidoooo/Essential-for-Windows/releases/tag/v0.1.1
- **バージョン更新・リポジトリ整備ファイル**:
  - [.gitignore](D:\#AI開発\大型アプリ\Essential\Windows\.gitignore): `bin/` の一括除外を `/bin/`, `src/*/bin/`, `tests/*/bin/` に限定し、[essential_gzip.rs](D:\#AI開発\大型アプリ\Essential\Windows\native\essential-core-win\src\bin\essential_gzip.rs) をリポジトリ追跡対象に追加。
  - [Essential.App.csproj](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\Essential.App.csproj) / [Essential.Core.csproj](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.Core\Essential.Core.csproj) / [Essential.SingleExe.csproj](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.SingleExe\Essential.SingleExe.csproj): `Version` を `0.1.1`、`AssemblyVersion` / `FileVersion` を `0.1.1.0` へ更新。
  - [app.manifest](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.App\app.manifest): `assemblyIdentity version` を `0.1.1.0` へ更新（`asInvoker` 維持）。
  - [UpdatePolicy.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.Core\Update\UpdatePolicy.cs) / [Program.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Essential.SingleExe\Program.cs) / [WindowsInstallMetadata.cs](D:\#AI開発\大型アプリ\Essential\Windows\src\Shared\WindowsInstallMetadata.cs) / [Build-ReleasePackage.ps1](D:\#AI開発\大型アプリ\Essential\Windows\scripts\Build-ReleasePackage.ps1): フォールバックバージョンを `0.1.1` へ統一。
  - [README.md](D:\#AI開発\大型アプリ\Essential\Windows\README.md): タイトル・ダウンロードファイル名 (`Essential-0.1.1-win-x64.exe` / `.zip`)・Gzip セキュリティ機能説明を更新。
- **公開アセット (`v0.1.1`)**:
  - [Essential-0.1.1-win-x64.exe](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.1-win-x64.exe) (`296,828,411 bytes`, SHA-256: `19b4c9c1a2fc40561dbc581d5872b310c113404643b58035fb50511aa7d0aa4c`, FileVersion `0.1.1.0`)
  - [Essential-0.1.1-win-x64.zip](D:\#AI開発\大型アプリ\Essential\Windows\dist\Essential-0.1.1-win-x64.zip) (`151,307,270 bytes`, SHA-256: `4cf906e004c3af1af71b81deb7fc2da8be801e206e90777ddac6906829eae75c`, `7z t` 合格)
  - [SHA256SUMS.txt](D:\#AI開発\大型アプリ\Essential\Windows\dist\SHA256SUMS.txt) (`188 bytes`)
- **検証結果（テスト・実機スモーク・本番自動更新疎通）**:
  - Rust (`essential-core-win` `cargo test`): **24 passed / 0 failed** / (`essential-gzip-shell`): **1 passed / 0 failed**
  - .NET (`Essential.Core.Tests` `dotnet test -c Release`): **34 passed / 0 failed / 0 skipped**
  - `Essential-0.1.1-win-x64.exe` 実機起動スモーク: `WRAPPER_EXIT=0, ELAPSED_MS=2428, CHILD_PID=30200, ALIVE=True, DEPLOYED_VER=0.1.1+..., UNINSTALL_REG_DISPLAY_VER=0.1.1, QUIET_UNINSTALL_EXIT=0`
  - 本番 `https://api.github.com/repos/Aikidoooo/Essential-for-Windows/releases/latest` に対する `GitHubUpdateRepository` 実機疎通確認:
    - 現在版 (`0.1.1`): `CHECK_0_1_1=UpToDate | 最新版 (v0.1.1) を使用中です`
    - 旧版 (`0.1.0`): `CHECK_0_1_0=UpdateAvailable | TAG=v0.1.1 | ASSET=Essential-0.1.1-win-x64.zip | SIZE=151307270 | SHA=4cf906e004c3af1af71b81deb7fc2da8be801e206e90777ddac6906829eae75c`
    - 実 CDN ダウンロード・SHA-256 整合性検証・ZipSlip チェック・展開ステージング (`Essential.exe` / `essential_core.dll` 同梱確認): `DOWNLOAD_AND_STAGE_OK=True | NATIVE=True`
