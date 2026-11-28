# 詳細設計書③：Loop 4 — コードレベル自己改変

- 版本：1.0（2026-07-04）
- 対応する未対応項目：自己進化ループの **Loop 4（設計のみ・入口条件未達）**
- 現状：未実装。設計書が明記する入口条件「テストスイートの構築」が未達（`*.Tests.csproj` は存在しない）。CLI 実行基盤（worktree・ExecutionProfile・Reviewer・Eval）は既に揃っている。
- 関連コード：`Services/PulseActionService.cs`（目標駆動ループの流用元）, `Services/WorktreeManagerService.cs`, `Services/Infrastructure/CliExecutorService.cs`（ExecutionProfile）, `Services/ProactiveBrainService.cs`（SignalR 通知）

---

## 1. 目標と非目標

**目標**：AiChatApp 自身のソースコードを、AI エージェントが**隔離ブランチ上で**改変し、**機械的検証（build + test）を通過**し、**人間の承認**を経て初めて main に反映される、多重ゲート付き自己改変ループを構築する。

**非目標（絶対の禁止事項）**：
- 無人自動マージ。Loop 4 は**いかなる段階でも人間承認なしに main を変えない**。
- 実行中プロセスのツリーへの直接変更。改変は必ず worktree 上。
- テスト・ビルドの検証を省略した適用。検証失敗パッチは自動破棄。

Loop 4 は本プロジェクトで最も危険なループであり、「速く動く」ことより「決して壊さない・必ず戻せる」ことを最優先に設計する。

---

## 2. 入口条件（これが揃うまで着手禁止）

| 条件 | 現状 | 充足手段 |
|------|------|----------|
| ① テストスイート | ❌ 無い | 改進設計書 §7（`AiChatApp.Tests`）を先に構築。**Loop 4 の絶対前提**。 |
| ② CI（build+test 緑） | ❌ 無い | 改進設計書 §7 の GitHub Actions |
| ③ ExecutionProfile | ✅ 実装済 | 隔離実行の土台（本会話で実装） |
| ④ worktree 隔離 | ✅ 実装済 | `WorktreeManagerService` |
| ⑤ 承認 UI（ProactiveSuggestion+diff） | △ 部分 | 本設計 §5 で diff プレビュー付きに拡張 |
| ⑥ 予算ガバナンス | ❌ 無い | 設計書④ |

①が最重要。**検証の足場なしにコードを自己改変させることは、いかなる隔離をもってしても正当化できない。**

---

## 3. ループ構造

`CodeEvolutionService`（BackgroundService、`AiSettings:Evolution:CodeEnabled` で個別ゲート、既定 false）。目標駆動の骨格は `PulseActionService` の goal ループ（`PulseActionService.cs:171-260`）を流用する。

```
トリガー（下記 4 種のいずれか）
  → 改変目標（EvolutionTask）を1件選ぶ
  → worktree 作成（pulse/code-evo ブランチ）
  → Executor(ExecutionProfile.Workspace, workingDir=worktree) がパッチ実装
  → 【機械検証ゲート】dotnet build && dotnet test（worktree 内）
      ├ 失敗 → 最大 N 回まで Executor に検証ログを渡して再試行
      └ N 回失敗 → ledger=failed、worktree 破棄（KeepFailedBranches 設定に従う）、終了
  → build+test 緑 → Reviewer + Eval が diff を評価
  → 【人間承認ゲート】ProactiveSuggestion（diff プレビュー + build/test 結果 + Eval スコア）を admin に SignalR push
      ├ 承認 → ブランチを PR 化（main へは自動マージしない）
      └ 却下/放置 → ブランチ保持、ledger=rejected
  → デプロイ後：Eval スコア回帰を検知したら自動 revert 提案
```

### 3.1 改変目標（EvolutionTask）の供給源

| 供給源 | 例 | 優先度 |
|--------|-----|--------|
| 低リスク保守 | `dotnet format` 差分、コンパイラ警告の解消、null 注釈補完 | 高（最初はこれだけ） |
| テスト補完 | カバレッジの低い public メソッドに単体テスト追加 | 高 |
| 明示 issue | `pulse-code` ラベル付き issue（設計書①の IssueTrackerPulseSource 経由） | 中 |
| 自己観測 | 頻発する例外ログ・遅い経路のリファクタ提案 | 低（将来） |

**Phase 1 は「低リスク保守」と「テスト補完」に限定**。ロジックを変えない/テストを増やすだけの変更から始め、事故時の影響を最小化する。

---

## 4. 機械検証ゲート（Loop 4 の心臓）

`VerificationService`：

```csharp
public record VerificationResult(bool BuildOk, bool TestOk, int TestsPassed, int TestsFailed, string Log);

// worktree 内で実行。タイムアウト・出力上限あり。
public Task<VerificationResult> VerifyAsync(string worktreePath, CancellationToken ct);
//  1) dotnet build {worktreePath} -warnaserror（警告もゲート対象にするか設定）
//  2) dotnet test  {worktreePath} --logger trx
//  3) trx をパースして pass/fail 集計
```

- **必ず worktree 内で実行**。実行中の本体には一切触れない。
- テストが 1 件でも fail、またはビルド失敗なら不合格 → Executor に**検証ログ全文を返して**再試行（自己修復ループ）。
- ベースライン比較：改変前の worktree でも一度検証し、「元から赤かったテスト」を新規破壊と誤認しない（差分で判定）。
- 検証自体のリソース保護：ExecutionProfile とは別に、build/test プロセスにも `_processGate` 相当の並行制限を適用。

---

## 5. 人間承認ゲート（diff プレビュー UI）

現状の `ProactiveSuggestion` はテキストカード。Loop 4 用に拡張：

- `ProactiveSuggestion.Type = "code_patch"` を追加。`Metadata` に `{ branchName, diffStat, evalScore, buildOk, testSummary }` を格納。
- 承認カードに **unified diff プレビュー**（`git diff` 出力を HTML エスケープして表示）、build/test 結果バッジ、Eval スコアを載せる。
- アクション（既存 `SuggestionAction` 機構を利用）：
  - `approve` → `gh pr create`（main への直接 merge はしない。PR 作成まで）。
  - `reject` → ブランチ保持、ledger=rejected、理由を任意入力。
  - `request_changes` → 却下理由を Executor に戻して再ループ（任意）。
- 承認は **admin かつ明示操作のみ**。放置は承認とみなさない（デフォルト却下側に倒す）。

---

## 6. ロールバック

- 適用された全パッチは git revision に 1:1 対応（PR = 1 EvolutionTask）。
- デプロイ後、対応する role/経路の Eval スコアが `RegressionTolerance` を超えて悪化したら、`revert {sha}` の ProactiveSuggestion を自動生成（人間承認で revert）。
- ledger（`ProjectPulseLedger` を code_evo にも流用、または `CodeEvolutionLedger` 新設）に全試行の diff・検証結果・承認履歴を残し、完全な監査証跡とする。

---

## 7. セキュリティ

- Executor は `ExecutionProfile.Workspace` で **worktree ディレクトリ限定**。本体リポジトリの作業ツリーや他プロジェクトに触れさせない。
- パッチが `.github/workflows`、`appsettings*.json`（機密）、`restart.sh`/CI 設定など**特権ファイル**を変更する場合は自動的に承認必須度を最高に上げ、diff で赤字強調。
- 自己改変が検証・承認・予算の各ゲートを弱める変更（例：テストの削除、`CodeEnabled` の自動 true 化）を提案した場合は**構造的に拒否**（禁止パスのブロックリスト）。ループが自分の安全装置を外せてはならない。
- 予算：設計書④の熔断を必ず併用。build/test は CPU コストも大きいので時間予算も設定。

---

## 8. 段階導入・受入基準

- Phase 0（前提）：`AiChatApp.Tests` + CI を構築（改進設計書 §7）。**ここが済むまで先に進まない。**
- Phase 1：`VerificationService` + 「低リスク保守/テスト補完」限定 + 承認必須（自動マージ絶対なし）。
- Phase 2：diff プレビュー UI 完成、issue ラベル起点を追加。
- Phase 3：デプロイ後回帰の自動 revert 提案。

受入基準：
- 検証で 1 件でもテストが落ちるパッチは human に届かず自動破棄される。
- 承認しない限り main は 1 バイトも変わらない（PR 止まり）。
- 特権ファイル変更・安全装置の弱体化提案がブロックリストで拒否される。
- 全試行に diff + build/test + 承認者の監査証跡が残る。
