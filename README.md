# Essential for Windows (`v0.1.1`)

**C# (.NET 8) + WinUI 3 (Windows App SDK 1.6) + Rust ネイティブコア (`essential_core.dll`)** で構築された Windows 向けオールインワン・ユーティリティ＆生産性アプリです。

## インストールと実行（単一実行ファイル）
[GitHub Releases](https://github.com/Aikidoooo/Essential-for-Windows/releases/latest) から `Essential-0.1.1-win-x64.exe` をダウンロードしてダブルクリックするだけで起動します。

- `.NET 8` や `Windows App SDK` を同梱した自己完結実行ファイルのため、追加ランタイムの手動インストールは不要です（Windows 10 / 11 x64 対応）。
- 初回起動時に `%LocalAppData%\Essential\app\` へアプリ本体を展開し、スタートメニューショートカットと Windows「設定」＞「アプリ」＞「インストールされているアプリ」へのアンインストール情報を自動登録します。
- 初回起動時は作業領域の中央へ配置され、2回目以降は前回のウィンドウ位置・サイズ・最大化状態を復元します。

## GitHub 自動更新機能
- 起動時に公式リポジトリ (`Aikidoooo/Essential-for-Windows`) の GitHub Releases を自動確認し、新しいバージョンが公開されている場合は右下に 5 秒間の更新通知を表示します。
- **プロフィールと設定** 画面から更新チェック・パッケージの SHA-256 検証付きダウンロード・自動差し替え再起動を実行でき、アップデート完了時にアプリ内報酬（+1,200 XP）が付与されます。

## 主な搭載機能（全 12 機能）
1. **ダウンローダー**: 2 入力欄・全消去ボタン・最大 6 並列実行対応のメディア保存 (`yt-dlp` / `ffmpeg` / 画像検索)
2. **スキャナー**: QR コード読取・デザインバウチャー検証・Windows OCR・翻訳
3. **ファイル参照**: 動画／音声／画像の検査・変換・高画質プレビュー・長押し全画面表示
4. **ミニゲーム**: どすこいオンライン / マインスイーパー等のミニゲームと XP 連携
5. **L❤VE PDF**: PDF 結合・圧縮・回転・変換・Scan Pro
6. **QR Create**: QR コード生成と PNG 書き出し
7. **チューニング**: マイク入力による YIN ピッチ解析
8. **まんなか！**: 集合駅候補探索・周辺スポット計画
9. **日課**: 繰り返しタスク管理・XP 付与・ホーム残りタスク優先表示
10. **サブスク管理**: 月末補正付き決済スケジュール管理と固定費集計
11. **行程表**: 日程作成およびテキスト / PDF / PNG 出力
12. **オリジナル Gzip**: Rust + `wgpu` コンピュートによる GPU 協調・超高速圧縮／展開（Windows Defender AMSI 並列マルウェアスキャン・WinZip AES-256 暗号化/復号・Mark of the Web 継承・非管理者設計対応）および Windows 11 エクスプローラー右クリックメニュー連携

## ソースからのビルド・パッケージング
```powershell
# 開発ビルド・テスト実行
.\scripts\Build-Windows.ps1 -Configuration Release

# リリース用単一 EXE・配布 ZIP・SHA256SUMS.txt の一括生成
.\scripts\Build-ReleasePackage.ps1
```
生成先: `dist\Essential-0.1.1-win-x64.exe` / `dist\Essential-0.1.1-win-x64.zip` / `dist\SHA256SUMS.txt`
