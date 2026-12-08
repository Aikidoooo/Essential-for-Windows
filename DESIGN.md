# Essential for Windows — Design System Contract (DESIGN.md)

## Visual World & Aesthetic Direction
- **方向性**: Windows 11 / **WinUI 3 Fluent Design System 2** を最大限に活用した、端正・機能美・左右対称なネイティブデスクトップワークスペース。
- **シェル構成**:
  - `MicaBackdrop` (`MicaKind.BaseAlt`) + 統合カスタム `TitleBar` + 左 `NavigationView`（自動折りたたみ・検索統合・戻るナビ・フッター設定）。
  - 下部フローティングドックやホーム上部アート画像・パーティクル背景を廃し、視認性と操作密度を最優先する。
- **左右対称性（Symmetry）**:
  - すべてのページを可変幅対応の中央配置コンテナ（左右均等ガター）内に構築する。
  - KPI カード（4等分 `1*:1*:1*:1*`）、ホームライブウィジェット（2等分 `1*:1*`）、ワークスペースタイル（4列×4行 / 2列×8行）、各機能の左右スプリット（`1*:1*` 基準）で左右の視覚的重心を揃える。
- **不変原則**:
  - 不要なセカンダリラベルや説明文を書かない。レイアウト・数値・アイコン・余白で意味を伝える。
  - UIクロームに絵文字を使わない（`Segoe Fluent Icons` 単一セットで統一）。
  - 挨拶見出しや無意味な宣伝バッジ（「PRO」「NEW」）を置かない。

## Color, Material & Surface Hierarchy
- **サーフェス階層（WinUI 3 トークン準拠）**:
  - ウィンドウ背景: `MicaAlt` (`SolidBackgroundFillColorBaseAltBrush` フォールバック)
  - カード面: `CardBackgroundFillColorDefaultBrush` + 境界 `CardStrokeColorDefaultBrush` (`1px`)
  - 二次層 / フォームグループ: `LayerFillColorDefaultBrush` / `CardBackgroundFillColorSecondaryBrush`
  - プライマリアクション: WinUI 3 `AccentButtonStyle`（テーマ連動アクセント）
  - セカンダリ / サブトルアクション: `DefaultButtonStyle` / `SubtleButtonStyle`
- **テーマ適応**:
  - ダーク / ライトモード切替に加え、アンロック済み報酬テーマ（全10種）のアクセントカラーを WinUI 3 アクセント・バッジ・進捗バーへ控えめに反映する。

## Typography, Spacing & Corner Radius (4px Grid)
- **フォント**: `Segoe UI Variable Display` / `Segoe UI Variable Text` + 全数値・時刻・座標・金額へ `Typography.NumeralAlignment="Tabular"`。
- **余白スケール**: `4, 8, 12, 16, 20, 24, 32`
- **角丸スケール（WinUI 3 標準）**:
  - 小コントロール・タグ・バッジ: `4px`
  - カード・入力ボックス・パネル: `8px`
  - フライアウト・オーバーレイ: `12px`

## Progressive Motion System (120Hz Physics)
- **Spring Physics (`Microsoft.UI.Composition`)**:
  - 押下フィードバック: スケール `0.982x`（減衰比 `0.86`、ポインター離脱・中断時も現在位置と速度を引き継いで自然収束）。
  - 画面遷移・ウィジェット入場: 過度なバウンスを抑えた短時間（`180ms`）の連続補間＋時間差スタガー（`18ms` 刻み最大6段階）。
  - モーション軽減 (`UISettings.AnimationsEnabled == false` またはユーザー設定): 全アニメーションを即時完了へ切替。
