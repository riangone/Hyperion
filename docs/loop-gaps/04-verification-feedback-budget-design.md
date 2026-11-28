# 詳細設計書④：横断ループ — 検証・人間フィードバック・予算ガバナンス

- 版本：1.0（2026-07-04）
- 対応する未対応項目：六要素にも Loop 1〜4 にも明示されていないが loop engineering に本来必須の**横断ループ**（見落とされていた最大の穴）
- 現状：適応度シグナルが `EvalService`（AI 自己採点）に一元依存。人間フィードバック取り込み口なし・客観検証（test/build）がループ外・コスト熔断なし。
- 関連コード：`Services/Harness/EvalService.cs`, `Models/Harness/Evaluation.cs`, `Models/Message.cs`, `Services/AiCollaborationService.cs`, `MultiAiCouncilService.cs`

---

## 0. なぜこれが最優先か

Loop 2/3/4 も Connectors も、すべて「**適応度＝何が良いかの判断**」に依存する。その判断が AI の自己採点 1 本足で、しかも校正されていない。この横断ループを先に作ることで：

- 評委が信頼でき（→ Loop 2/3 の自動昇格が安全になる）、
- 客観検証が入り（→ Loop 4 の入口条件を満たす）、
- 予算熔断が効く（→ 全自律ループの暴走を止める）。

**この 1 冊が他の 3 冊すべてをアンロックする。** 依存順で最初に着手すべき。3 つのサブシステムから成る。

---

## A. 人間フィードバック・ループ

### A.1 問題
`Evaluation` は AI 由来のみ。ユーザーの実感（この回答は役立ったか）がどの適応度にも入っていない。

### A.2 設計

**収集**：
- `Message`（AI 側）に `Rating INT NULL`（+1/−1/null）と `RatingNote TEXT NULL` を追加。
- UI：各 AI バブルに 👍/👎。押下で `POST /api/messages/{id}/rating`。
- フィードバックは該当 `Message.AgentSteps` 全てに波及帰属（どの variant/トポロジーが 👍/👎 を得たか判る）。

**適応度への統合**：
- 新 `Evaluation` 行として記録（`Criteria="HumanFeedback"`, `Score=1.0|0.0`, `Reasoning=RatingNote`）。既存集計に自然に乗る。
- 重み付け：人間シグナルは AI 採点より**強い**。`PromptEvolutionService`/Loop 3 の適応度計算で `HumanFeedback` は重み `wHuman`（既定 3.0）を掛ける。ただしサンプルは疎なので、疎なときは AI 採点で補完する混合モデル：
  ```
  Fitness = (Σ wHuman·human + Σ wAI·ai) / (Σ weights)
  ```

**Golden Set への昇華**：
- 👎 が付いた `{task, output}` は「悪い例」候補、👍 は「良い例」候補として `pipelines/eval/golden/` に半自動蓄積（管理者が確認して確定）。B の評委校正に直結。

### A.3 受入基準
- 👍/👎 が `Evaluation(HumanFeedback)` として記録され、当該 variant の適応度に反映される。
- 人間シグナルがある variant は、AI 採点のみの variant より昇格判断で優先される。

---

## B. 評委の信頼性ループ（LLM-as-Judge 硬化）

進化設計書 §3 を実装粒度に落とす。

### B.1 絶対採点 → 成対比較
- 現 `EvalService.EvaluateStepAsync` の 4 次元絶対採点は UI 表示・異常検知（Safety<0.5 で即失格）用に残す。
- **昇格の駆動は成対比較**に変更：同一 `task`/`MessageId` の champion step と challenger step の出力を評委に二択させ、累積勝率で昇格判定（絶対平均スコアより低ノイズ）。
- 新 `PairwiseVerdict` テーブル：`{ TaskKey, ChampionStepId, ChallengerStepId, Winner, JudgeProvider, Swapped, CreatedAt }`。

### B.2 去偏
- **位置偏差**：A/B を順逆 2 回評価、一致時のみ勝敗確定、不一致は引き分け。
- **自己偏好**：`JudgeProvider ≠ 被評価 Provider` を強制。`MultiAiCouncilService` の交差検証（Gemini→DeepSeek→Claude）を流用可能。
- **長さ偏差**：評委プロンプトに「長い方を理由なく優遇するな」を明示。

### B.3 Golden Set 校正（評委を評価する）
- `pipelines/eval/golden/*.json`（20〜50 件、A の 👍/👎 由来）。
- `JudgeCalibrationService`：評委設定（モデル/プロンプト）変更時に golden を流し、**評委 vs 人間ラベル一致率**を算出。閾値（既定 0.8）未満の評委設定は**採用拒否**。
- 一致率は「評委信頼度ダッシュボード」に出す。**評委が信用できないなら自動昇格は禁止**という硬いゲート。

### B.4 議会エスカレーション
- 単評委の勝率が灰区（0.45〜0.55）に落ちた昇格判断は、`MultiAiCouncilService.DeliberateAsync` の多モデル投票へ格上げして誤昇格を減らす。

### B.5 受入基準
- 昇格判断が成対勝率で駆動され、位置/自己偏好の去偏が効く。
- golden 一致率 < 0.8 の評委設定で自動昇格が構造的にブロックされる。

---

## C. 予算・熔断ガバナンス・ループ

### C.1 問題
評価・進化・Pulse・Council の自律 CLI 呼び出しにトークン/時間の累積予算監視がなく、暴走を止める術がない。

### C.2 設計

**計測**：`AgentStep` に既にトークン（`PromptTokens/CompletionTokens/TotalTokens`）と `DurationMs` がある。これを日次・カテゴリ別に集計する `BudgetLedgerService`（カテゴリ = chat | eval | evolution | pulse | council | code_evo）。

**予算設定**（`appsettings.json`）：
```json
"Budget": {
  "DailyTokens":   { "eval": 500000, "evolution": 300000, "pulse": 1000000, "code_evo": 500000 },
  "DailyWallClockMinutes": { "pulse": 120, "code_evo": 60 },
  "HardStopOnExceed": true
}
```

**熔断**：
- 各自律ループは実行前に `BudgetLedgerService.TryReserve(category, estTokens)` を呼ぶ。予算超過なら当日そのカテゴリを停止し `ProactiveSuggestion`（予算超過アラート）を push。
- チャット（人間起点）は熔断対象外（ユーザー体験を止めない）。熔断は**自律ループのみ**。
- 連続失敗ブレーカー：あるカテゴリが N 回連続失敗したら自動一時停止（無限リトライでの予算焼却を防ぐ）。

**可観測（改進設計書 §11 と統合）**：
- `System.Diagnostics.Metrics` で `budget.tokens{category}`, `budget.exceeded{category}`, `loop.circuit_open{category}` を打点。
- ダッシュボード：カテゴリ別日次消費、熔断発火履歴、「1 昇格あたりの限界コスト（スコア改善 / 消費トークン）」。

### C.3 評価のキュー化（進化設計書 §2.3 の実装）
- 予算ガバナンスの実効性のため、`EvaluateStepAsync` を内联 await から `IEvalQueue`（`Channel` + 消費 BackgroundService）へ。消費は独立並行制限 + 安価な評委（ローカル lmstudio 可）。
- これにより eval コストが応答レイテンシから完全分離され、予算枠内でのみ消費される。

### C.4 受入基準
- eval/evolution/pulse の日次トークンが予算を超えるとそのカテゴリのみ自動停止し、chat は無影響。
- 連続失敗カテゴリが自動サーキットオープンする。
- カテゴリ別消費と熔断がダッシュボード/メトリクスで観測できる。

---

## D. 実装順序（この 1 冊の中で）

1. **C.3 eval キュー化 + C の予算計測**（他を安全に回す土台。既存データで即着手可）。
2. **A 人間フィードバック収集**（👍/👎。UI 小・価値大。golden の種を貯め始める）。
3. **B.3 Golden Set + 校正**（A の蓄積が乗る。評委信頼度ゲートを立てる）。
4. **B.1/B.2 成対比較 + 去偏**（校正済み評委の上で昇格ロジックを差し替え）。
5. **C.2 熔断**（自律ループ本格稼働の前に安全弁を締める）。

この順で **1→5 を終えた時点で、Loop 2 の自動昇格を安全に ON にできる**状態になり、続いて設計書②（Loop 3）・③（Loop 4）・①（Connectors）が安全に積み上がる。
