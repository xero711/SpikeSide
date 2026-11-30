# Changelog

## v1.1.4 (2026-11-30) — SpikeSide Live Engine

### Added
- **SpikeSide Live Engine** (`src/ValoAutoPick/SpikeSideLiveEngine.cs`):
  - Overwolf 不要・外部ランタイム不要の軽量リアルタイム情報取得・統計処理基盤を追加。
  - `ShooterGame.log` のファイル変更通知＋バイトオフセット差分解析プロバイダー（`ShooterLogProvider`）を追加。ログローテーション、ファイル切り詰め、ゲーム再起動、試合途中起動に対応。
  - Riot Client WebSocket (`OnJsonApiEvent` / `/chat/v4/presences`) からのリアルタイムスコア・ループ状態即時反映を追加。
  - 画面右上キルフィード ROI のみを監視する SIMD フレーム差分・バッファ再利用型の軽量画像認識プロバイダー（`LightweightScreenRecognitionProvider`）を追加。
  - 複数データソース間のイベント重複排除・遅延/順序逆転吸収・信頼度昇格を行う `LiveEventDeduplicator` を追加。
  - 通常 HS 率（頭部命中数 ÷ 全命中数）と HS キル率（HS キル数 ÷ 総キル数）を厳格に分離し、データ状態（`Confirmed` / `Partial` / `Estimated` / `Unavailable`）を管理する `LiveStatisticsEngine` を追加（未取得データの `0` 補完を廃止）。
  - 対戦相手別交戦統計（Agent / Kills / Deaths / Diff / 与被ダメージ / 主力武器）、キルタイムライン、武器別統計、ラウンド別統計（攻守別戦績・FK/FD・マルチキル・スパイク操作）を追加。
  - 試合中バッチ書き込みと異常終了時のセッション復元を行う `LiveSessionStore` を追加。
  - パフォーマンスモード（`Ultra Light` / `Balanced` / `Precision`）とリアルタイム CPU・メモリ・FPS・遅延モニター（`LivePerformanceMonitor`）を追加。
- **ライブタブ UI 統合** (`src/ValoAutoPick/LiveMatchControl.cs`):
  - 右ペインに `詳細` / `統計・交戦` / `履歴・R` / `Engine` の切り替えタブを統合し、リアルタイム統計・対戦相手別交戦表・キルタイムライン・ラウンド履歴・パフォーマンスモニター・収集オン/オフおよびモード切替を追加。
- **テスト・ドキュメント**:
  - `tests/Program.cs` および `tests/UiMotion/Program.cs` にログ差分・ローテーション、重複排除、HS率/HSキル率分離、欠損値管理、異常終了リカバリ、2,000 イベントメモリ安定性、UI タブ動作の自動テストを追加。
  - `docs/LIVE_ENGINE.md`、`docs/PERFORMANCE.md`、`CHANGELOG.md` を追加。

### Fixed
- **既定ブラウザーを判定できない PC で、ログインボタンを押しても何も起こらない問題を修正**（`IsolatedBrowser.cs` / `PersistentBrowser.cs` / `MainWindow.cs`）:
  - 既定ブラウザーを Windows の関連付け API（`AssocQueryString`）で取得し、Windows 11 の新しい既定アプリ記録 `UserChoiceLatest` にも対応。古い `UserChoice` が削除済みのブラウザーを指していても、現在の既定ブラウザーを使う。
  - 既定ブラウザーが見つからない・非対応（Opera GX など）・ポリシーで制限されている場合は、インストール済みの Microsoft Edge → Chrome → Brave → Vivaldi → Firefox の順に自動で切り替える（v1.1.3 は Edge・Chrome・Firefox のみ）。
  - ログインに使ったブラウザーを設定（`LoginBrowserId`）に記録し、既定ブラウザーを変えてもバックグラウンドのログイン復元が同じプロファイルを使うようにした。記録がない旧バージョンのログインは、最後に使われたログイン用プロファイルから復元する。
  - ブラウザーが開く前にログインが失敗した場合（ブラウザーなし、ポート80使用中など）は、ステータス行だけでなくダイアログで理由を表示する。ポート80を使用中のアプリ名も表示する。
  - 失敗理由と Windows が報告するブラウザー情報（トークン・URL・パスは含まない）を `%LOCALAPPDATA%\ValoAutoPick\login-diagnostics.log` に記録する。

## v1.1.3 (2026-11-30)

### Fixed
- 既定ブラウザーが削除済み・未対応・ポリシーで利用できない場合に、インストール済みの Microsoft Edge・Chrome・Firefox を探してログインできるように修正。
- サイトに、別の PC では改めてログインが必要なことを追記。

## v1.1.2 (2026-11-26)

### Added
- STORE の武器カタログ動画プレビューにウィンドウ全面へ拡大再生・拡大表示するボタン（ダブルクリック・`Esc` キー対応）と拡大・縮小アニメーションを追加。

### Changed
- 拡大動画再生中も角丸表示を維持し、`UniformToFill` とテーマ背景統一により左右の黒い帯を除去。
