# Loop Engineering 未対応項目 — 詳細設計書インデックス

- 版本：1.0（2026-07-04）
- 目的：AiChatApp の loop engineering における**未対応の 4 項目**それぞれの詳細設計書を束ねる。前提として `docs/improvement-design-2026-07.md`（安全・資源の止血）と `docs/evolution-design-2026-07.md`（進化の全体方針）がある。

---

## 1. 何が「未対応」だったか

コード確認で判明した、2 系統の loop 分類における未対応：

**Addy Osmani 六要素**：Skills / Sub-agents / Automations / State Ledger / Worktrees は実装済。**Connectors/MCP のみ未対応**（`IPulseSource` は git 実装 1 本）。

**自己進化ループ 1〜4**：Loop 1（Skill 抽出）実装済、Loop 2（プロンプト進化）実装済だが OFF、**Loop 3（パイプライン進化）未実装**、**Loop 4（コード自己改変）未実装・入口条件未達**。

**横断ループ**（どちらの分類にも明示されず、しかし必須）：**検証・人間フィードバック・予算ガバナンスが未対応**。

> 補足：かつて未対応だった「goal 駆動ループ」は `Project.PulseGoal` + `PulseActionService` で**単一 pulse 内の反復は実装済**。ただしその後のレビューで、**goal に生命周期がない**（達成しても閉じない・未達成でも commit 待ちでしか続行できない・pulse 間で進捗が分断される・目標単位の予算上限がない）ことが判明し、⑤として追補（2026-07-04）。

---

## 2. 設計書一覧

| # | 設計書 | 対応する穴 | リスク | 単独着手可否 |
|---|--------|-----------|--------|--------------|
| ① | [01-connectors-mcp-design.md](01-connectors-mcp-design.md) | 六要素の Connectors/MCP | 中 | 可（独立） |
| ② | [02-loop3-pipeline-topology-design.md](02-loop3-pipeline-topology-design.md) | Loop 3 パイプライン進化 | 中 | ④に依存 |
| ③ | [03-loop4-code-self-modification-design.md](03-loop4-code-self-modification-design.md) | Loop 4 コード自己改変 | **高** | ④+テスト基盤に依存 |
| ④ | [04-verification-feedback-budget-design.md](04-verification-feedback-budget-design.md) | 検証・人間FB・予算の横断ループ | 低 | **可（最優先・基盤）** |
| ⑤ | [05-goal-lifecycle-budget-design.md](05-goal-lifecycle-budget-design.md) | goal の生命周期（状態機・専用ブランチ・終身予算・無 commit 続行） | 低 | **可（独立・`ProactiveSettings:Enabled` を ON にする前に必須）** |

---

## 3. 依存関係と推奨順序

```
        ┌────────────────────────────────────────────────┐
        │  ④ 横断ループ（検証・人間FB・予算）              │  ← 最初に作る。他3冊を全てアンロック
        │    A 人間FB → B 評委信頼性 → C 予算熔断          │
        └───────────┬───────────────┬───────────────┬────┘
                    │               │               │
        評委が信頼できる      テスト基盤+検証ゲート    予算熔断が効く
                    ▼               ▼               ▼
        ┌───────────────┐  ┌───────────────┐  ┌───────────────┐
        │ ② Loop 3      │  │ ③ Loop 4      │  │ ① Connectors  │
        │ パイプライン進化│  │ コード自己改変 │  │ （独立着手可） │
        │ （要:Loop2安定）│  │ （要:テスト+承認UI）│  │               │
        └───────────────┘  └───────────────┘  └───────────────┘
```

**推奨着手順**：

1. **④ を最初に**（低リスク・既存データで着手可・他全てをアンロック）。特に「④→D 実装順序」の 1〜5。これで **Loop 2 の自動昇格を安全に ON** にできる状態になる。
2. **① Connectors** は ④ と並行して独立着手可（ただし本格有効化は ④C の予算熔断とセット）。
3. **② Loop 3** は Loop 2 が 2 週間安定稼働し、④B の評委校正が済んでから。
4. **③ Loop 4** は最後。前提の `AiChatApp.Tests`（改進設計書 §7）→ ④の検証ゲート → 承認UI が揃って初めて着手。**いかなる段階でも main への自動マージはしない。**
5. **⑤ goal 生命周期**は ①〜④ と独立に、**Pulse ループ（`ProactiveSettings:Enabled`）を本番で ON にする前に**実施する（⑤§10 の 3 段階）。⑤の終身予算は ④C のグローバル熔断の目標単位の先行実装であり、④C 完成後も併存する。

---

## 4. 全体を貫く不変条件

`SELF_EVOLUTION_DESIGN.md` の安全不変条件を全ループで維持：

> **すべての進化産物は、バージョン管理され・帰属可能で・適応度が回帰したら自動的に差し戻される。**

加えて本 4 冊で新たに課す横断ルール：

- **説明不能な進化を自動適用しない**：自動昇格/自動 PR には必ず「どの variant・評委は誰・勝率いくつ・比較サンプルは何」の証跡を残す（④）。
- **自律ループは予算熔断の対象、人間起点のチャットは対象外**（④C）。
- **ループは自分の安全装置を弱める変更を構造的に拒否する**（③§7）。
- **外部入力（Connectors）は信頼できない前提でプロンプト隔離し、worktree+Reviewer+Eval の多層防御を通す**（①§5）。

---

## 5. 既存資産との対応（車輪の再発明をしない）

| 新設計が流用する既存資産 | 使途 |
|--------------------------|------|
| `PromptVariant` + `PromptEvolutionService` の champion/challenger 機構 | ②が対称形で流用 |
| `PulseActionService` の goal 反復ループ | ③のループ骨格 |
| `WorktreeManagerService` + `ExecutionProfile` | ③の隔離実行 |
| `Evaluation` テーブル + `EvalService` | ④A/B が拡張、④が信頼性を付与 |
| `ProactiveSuggestion` + `SuggestionAction` + SignalR | ③の承認UI、④C の予算アラート |
| `AgentStep` のトークン/所要時間 | ④C の予算計測（既に採取済） |
| `MultiAiCouncilService` の多モデル議会 | ④B の争議エスカレーション |
| `IPulseSource` 抽象 | ①が多態化 |

いずれも**基盤は既にあり、配線・ゲート・校正を足す**のが主作業。ゼロからの新規構築ではない。
