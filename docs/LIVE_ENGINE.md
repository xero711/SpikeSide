# SpikeSide Live Engine — Architecture & Specification

## 1. アーキテクチャ概要

`SpikeSide Live Engine`（[SpikeSideLiveEngine.cs](file:///d:/project/valo_autopick_App/src/ValoAutoPick/SpikeSideLiveEngine.cs)）は、Overwolf などの外部プラットフォームや大型ランタイムに依存せず、ローカル PC 内で完結する超軽量リアルタイム情報取得・統計処理基盤です。

責務は以下のコンポーネントに分離されています。

- **Providers (`ILiveEventProvider`)**
  - `ClientApiProvider`（`RiotApi` / `LiveTrackerReader` / `RiotLocalEvents` WebSocket 連携）
  - `ShooterLogProvider`（`%LOCALAPPDATA%\VALORANT\Saved\Logs\ShooterGame.log` 差分解析）
  - `LightweightScreenRecognitionProvider`（キルフィード等の限定 ROI 差分画像認識）
  - `MockLiveEventProvider`（オフライン検証・単体テスト用）
- **Event Pipeline**
  - `BoundedChannel<LiveEngineEvent>`（容量 256・有界キューによりメモリ増加を防止）
  - `LiveEventDeduplicator`（複数ソース間の同一イベント重複排除、遅延・順序逆転吸収、`Estimated` → `Confirmed` 昇格）
- **Statistics & Session**
  - `LiveStatisticsEngine`（リアルタイム・試合後の基本統計、対戦相手別交戦行列、キルタイムライン、武器別・ラウンド別集計）
  - `LiveSessionStore`（`%LOCALAPPDATA%\ValoAutoPick\LiveEngine` へのバッチ NDJSON ジャーナル＋アトミックチェックポイント保存、異常終了・途中起動時の自動復元）
- **Governance**
  - `LivePerformanceMonitor`（CPU 使用率、WorkingSet / Managed ヒープ、Engine 追加メモリ、認識 FPS、イベント遅延の実測および自動スロットリング）

---

## 2. データ取得方式と優先順位

| 優先度 | データソース | 取得項目 | データ状態 (`LiveDataStatus`) |
|---:|---|---|---|
| 1 | Riot Client API / Lockfile WebSocket (`OnJsonApiEvent`) | 自身の PUUID、試合 ID、マップ、ゲームモード、味方/敵ロスター、エージェント、パーティ編成、リアルタイムラウンドスコア (`partyOwnerMatchScoreAllyTeam` / `EnemyTeam`) | `Confirmed` |
| 2 | `ShooterGame.log` 差分ストリーム解析 (`FileSystemWatcher` + オフセットシーク) | ゲーム起動/終了、`LoopState` (`MENUS`/`PREGAME`/`INGAME`)、チームボイスルーム (`<MatchID>-tm1/tm2`)、マップ遷移、自キャラ Pawn (`ClientRestart_Implementation`)、ラウンド開始（購入フェーズ/戦闘フェーズ）、ラウンド終了 (`OnRoundEnded for round 'N'`)、スパイク操作 (`BombInteractionBuff_C`)、アビリティ所有者死亡ヒント (`Debuff_Disabled_OwnerDead_C`) | ラウンド/状態: `Confirmed`<br>死亡ヒント: `Estimated` |
| 3 | 限定 ROI 画像認識 (`LightweightScreenRecognitionProvider`) | 画面右上キルフィード領域の SIMD フレーム差分検出（毎秒 5〜8 回、変化 1.8% 未満は即時スキップ）、自身のキル/デスバナーとヘッドショットアイコン特徴検出 | `Estimated` |
| 4 | 試合終了後 `match-details` (`MatchAnalyticsEngine`) | 全プレイヤー・全ラウンドの確定 K/D/A、ACS、ADR、KAST、部位別命中数（頭・胴・脚）、与/被ダメージ、ファーストキル/デス、ラウンド別・対戦相手別・武器別完全統計 | `Confirmed` |

---

## 3. 統計計算とデータ正確性ルール

- **通常 HS 率 (`HeadshotPercent`) と HS キル率 (`HeadshotKillPercent`) の厳格な分離**
  - **通常 HS 率**: $\text{頭部命中数} \div (\text{頭部命中数} + \text{胴体命中数} + \text{脚部命中数}) \times 100$
    - 部位別命中データ（戦闘レポートまたは試合終了後 `match-details`）が存在する場合のみ算出し、キルフィードからは算出しない。
  - **HS キル率**: $\text{ヘッドショットキル数} \div \text{総キル数} \times 100$
    - キルフィード等のキルイベントから算出する。
- **欠損値の扱い**
  - 未取得データを `0` として補完しない。すべての指標は `LiveMetric<T>`（`Confirmed` / `Partial` / `Estimated` / `Unavailable`）で管理し、`Unavailable` の場合は UI 上で `—` として表示する。
  - 試合途中から SpikeSide を起動した場合や異常終了からの復元時は `StartedMidMatch = true` となり、試合終了後の全体確定データが到着するまで `Partial`（部分取得）として明示する。

---

## 4. 技術的な制限

- 現行 VALORANT（shipping ビルド）の `ShooterGame.log` には全プレイヤーの平文キルログやダメージ数値は出力されないため、試合中の個別キル・ダメージは限定 ROI 認識（`Estimated`）またはスコア・ラウンド進行（`Confirmed`）として表示し、試合終了直後に Riot クライアントの `match-details` から完全な `Confirmed` 統計へ自動昇格します。
- 画像認識は VALORANT がフォアグラウンドで試合中（`INGAME`）のときのみ動作し、ロビー待機中・最小化時・`Ultra Light` モード時は完全に休止（0 FPS）します。
