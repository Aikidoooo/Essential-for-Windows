# Essential for Windows — Product Specification

## Product Overview
Essential for Windows は、日常の生産性・エネルギーフロー管理とメディア制作・ユーティリティを一つのネイティブ Windows アプリ (C# / WinUI 3) に統合したオールインワン・デスクトップスイートです。

## Audience & Primary Jobs
- **クリエイター / 編集者**: Videodesk（タイムライン動画編集）、Photodesk（マルチレイヤー画像編集）、Lightdesk（現像・ライブラリ整理）、ファイル参照（AI 6ステム音声分離・RealESRGAN高画質化・フォーマット変換）を高速・オフライン中心で実行する。
- **計画・ドキュメント作業者**: LovePDF & PDF Scan Pro（PDF結合・圧縮・回転・HTML変換・書類スキャン再構築・Word/PowerPoint/Excel相互変換）、行程表ジェネレーター、日課、サブスク管理でタスクと支出を統合管理する。
- **日常のフロー・ユーティリティ**: ダウンローダー、QR/OCR統合スキャナー、QR作成、まんなか！（集合駅・施設検索）、Run（歩数・日本一周踏破記録）、通知ログ、チューナー、6種のミニゲーム。

## Energy Productivity & Flow Hub
ホーム画面最上部の Liquid Glass ヒーローエリアでは、ユーザーの日々の活動データ（日課の完了率、獲得 XP とレベル進捗、Run 歩行距離・継続、直近編集/完了アクティビティ）から算出した **Energy（活動エネルギー） / Productivity（生産性） / Flow（フロー状態）** を静謐かつ直感的に可視化します。

## Navigation Architecture
- **3大トップビュー**: `Home` / `Features` / `Profile`（下部フローティング Liquid Glass ナビゲーションバー＆キーボード/スワイプ切替）
- **クイックランチャー**: 円描画ジェスチャーおよび `Ctrl+K` / `Alt+Space` で呼び出す `RadialMenu`（12スロット＋高速コマンド起動）
- **16機能ワークスペース**: ウィンドウ拡張トランジションで各専用画面へ遷移
