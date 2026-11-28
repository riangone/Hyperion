# 詳細設計書②：Loop 3 — パイプライン・トポロジー進化

- 版本：1.0（2026-07-04）
- 対応する未対応項目：自己進化ループの **Loop 3（設計のみ・未実装）**
- 現状：`PipelineVariant` テーブル/モデルはコードに存在しない（grep 確認済）。Loop 2 のプロンプト進化機構は完成しているが、その一段上の「パイプライン構造そのものの進化」は未着手。
- 関連コード：`Services/Harness/PromptEvolutionService.cs`（流用元）, `Services/Harness/PipelineLoaderService.cs`, `pipelines/*.json`, `Models/Harness/PromptVariant.cs`（雛形）, `Models/AgentStep.cs`

---

## 1. 目標と非目標

**目標**：進化対象を「プロンプト文字列（Loop 2）」から「パイプライン構造 `stages[]`（Loop 3）」へ一段引き上げる。champion/challenger・適応度・昇格/回帰ロールバックという Loop 2 の実証済み機構を**そのまま再利用**し、対象を JSON トポロジーに差し替える。**適応度にコスト（レイテンシ・リトライ数）を組み込む**のが Loop 2 との本質的違い。

**非目標**：
- 任意のグラフ構造への進化（本期は「線形 stages への挿入/削除/属性変更」に限定。分岐・並列トポロジーは将来）。
- Loop 2 と同時起動（前提条件：Loop 2 が 2 週間安定稼働してからでないと帰属配線が信用できない）。

---

## 2. 前提条件（ゲート）

以下が満たされるまで Loop 3 は**起動禁止**：

1. Loop 2（`PromptEvolutionService`）が `Enabled=true` で 2 週間以上安定稼働し、昇格/回帰が正しく動いた実績がある。
2. 評委が信頼できる（詳細設計書④の Golden Set 一致率が閾値超え）。トポロジー変更は品質とコストのトレードオフなので、評価がブレると誤った構造に固定化する危険が大きい。
3. 予算ガバナンス（設計書④）が有効。トポロジー challenger は 1 タスクあたりのステージ数を増やしうる＝コスト増。

---

## 3. データモデル

### 3.1 新モデル `Models/Harness/PipelineVariant.cs`

Loop 2 の `PromptVariant` と対称形にする（機構を最大限流用するため）：

```csharp
public class PipelineVariant
{
    public int Id { get; set; }
    public string PipelineName { get; set; } = string.Empty;   // 論理 id（元パイプラインの name）
    public string FileName { get; set; } = string.Empty;        // 実ファイル pipelines/variants/{name}.v{Id}.json
    public string Status { get; set; } = "challenger";          // challenger | champion | retired | rolled_back
    public int? ParentVariantId { get; set; }                   // null = ベースライン JSON から変異
    public string Hypothesis { get; set; } = string.Empty;      // LLM の変異理由
    public string MutationType { get; set; } = string.Empty;    // insert_stage | adjust_max_attempts | set_provider | toggle_retry | remove_stage
    public int TrialCount { get; set; }
    public double? Fitness { get; set; }                        // 品質 - コストペナルティ（後述）
    public double? AvgQuality { get; set; }                     // 参考：最終ステージ平均スコア
    public double? AvgCostMs { get; set; }                      // 参考：総レイテンシ
    public double? AvgRetries { get; set; }                     // 参考：平均リトライ数
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? PromotedAt { get; set; }
}
```

### 3.2 帰属

`AgentStep` に `PipelineVariantId INT NULL` 列を追加（`PromptVariantId` と同パターン、`ApplicationExtensions` ではなく EF migration で）。1 タスク実行が丸ごとどのトポロジー variant で走ったかを、そのタスクの全 `AgentStep` に刻む。

---

## 4. 変異（Mutation）

`PipelineTopologyEvolutionService`（Loop 2 と別 BackgroundService、`AiSettings:Evolution:TopologyEnabled` で個別ゲート）。

LLM が提案できる変異を**閉じた集合**に限定（安全性のため。任意 JSON 生成はさせない）：

| MutationType | 内容 | 期待効果 |
|--------------|------|----------|
| `insert_stage` | Reviewer の前に検証ステージを 1 つ挿入 | 品質↑・コスト↑ |
| `remove_stage` | 低寄与ステージを 1 つ削除 | コスト↓・品質維持を賭ける |
| `adjust_max_attempts` | Executor の `maxAttempts` を ±1 | リトライ品質 vs コスト |
| `set_provider` | 特定ステージの provider を変更 | 品質/コスト最適化 |
| `toggle_retry` | `retryOnQualityFail` の反転 | コスト vs 品質 |

- 変異は「現行 champion（または baseline）の JSON をパースし、閉集合内の 1 操作を適用し、`pipelines/variants/{name}.v{Id}.json` に書き出す」。
- 書き出した variant は `PipelineLoaderService` がホットロードで拾える（既存機能）。ただし variant は**通常のパイプライン一覧に出さない**（challenger 専用フラグ）。
- 変異は LLM に「1 操作 + 仮説」を JSON で出させ、`SchemaValidationService`（既存）で操作の妥当性を検証してから適用。壊れた JSON は破棄。

---

## 5. 分流と適応度

### 5.1 分流

Loop 2 の `ResolveTemplateAsync`（`PipelineLoaderService.cs`）と対称に、パイプライン選択時に `ChallengerTraffic` の確率で challenger トポロジーを選ぶ `ResolvePipelineAsync(name)` を追加。選んだ variant id を実行全体に伝播し `AgentStep.PipelineVariantId` に刻む。

### 5.2 適応度（コスト内包が肝）

```
Fitness = AvgQuality − wLatency × norm(AvgCostMs) − wRetry × norm(AvgRetries)
```

- `AvgQuality` = 最終ステージ（Reviewer）の Eval 平均スコア。
- コスト項は 0..1 正規化（baseline を基準にした相対値）。重み `wLatency`, `wRetry` は設定可能（既定 0.15, 0.10）。
- 「品質は同等だがステージを 1 つ削ってコスト減」の challenger が正しく昇格するよう、**純品質でなく Fitness で比較**する点が Loop 2 との決定的違い。

### 5.3 選択・回帰

Loop 2 と同一ロジックを Fitness に対して適用：
- `TrialCount ≥ MinSamples` かつ `challengerFitness ≥ championFitness + MinImprovement` → 昇格、旧 champion → retired。
- 昇格後に historical baseline Fitness を `RegressionTolerance` 下回ったら即 rollback、トラフィックは baseline トポロジーに 100% 復帰。

---

## 6. 安全

- **変異の閉集合化**：任意トポロジー生成を禁止し、上記 5 種の操作のみ。無限ステージ増殖・自己参照ループを構造的に防ぐ。
- **ステージ数上限**：`maxStages`（既定 6）。挿入変異はこれを超えない。
- **コスト回帰の即時ロールバック**：品質同等でもコストが baseline の X 倍を超えたら自動 retire。
- **Loop 2 との相互作用**：同一 Reviewer ステージがプロンプト variant とトポロジー variant を同時に持つと帰属が交絡する。本期は「トポロジー challenger 実行中はプロンプトは champion 固定」で交絡を避ける（`AgentStep` は両 id を持つが、Fitness 集計時にプロンプト variant を champion のものに限定）。

---

## 7. 段階導入・受入基準

- Phase 1：`PipelineVariant` モデル + schema + 帰属配線 + Fitness 集計（**変異は手動投入**で機構検証）。
- Phase 2：`insert_stage`/`adjust_max_attempts` の 2 変異のみ自動化。
- Phase 3：残り 3 変異 + 自動昇格（設計書④の受控昇格＝提案式を経由）。

受入基準：
- 手動投入した「Reviewer 前に検証ステージ挿入」variant が、品質↑・レイテンシ↑を正しく Fitness に反映し、重み次第で昇格/非昇格が切り替わることを確認。
- コスト増だけで品質同等の variant が**昇格しない**（Fitness ガードが効く）。
- 回帰時に baseline トポロジーへ 100% 復帰する。
