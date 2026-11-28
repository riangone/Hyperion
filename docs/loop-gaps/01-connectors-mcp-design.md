# 詳細設計書①：Connectors / MCP（Pulse 刺激源の多様化）

- 版本：1.0（2026-07-04）
- 対応する未対応項目：Loop Engineering 六要素のうち **Connectors/MCP**
- 現状：`IPulseSource` インターフェースは存在するが実装は `GitCommitPulseSource`（git commit）のみ。ループの外部入力口が git 1 本に閉じている。
- 関連コード：`Services/Pulse/IPulseSource.cs`, `Services/Pulse/GitCommitPulseSource.cs`, `Services/ProjectPulseService.cs`, `Services/PulseActionService.cs`

---

## 1. 目標と非目標

**目標**：ループを起動する「刺激源（Pulse Source）」を git commit 以外に拡張し、外部の出来事（issue、CI 失敗、Webhook、ファイル変更、MCP ツール）でも自律ループが回るようにする。既存の `IPulseSource` 抽象を実際に多態化し、`ProjectPulseService` を「複数ソースを束ねるディスパッチャ」に進化させる。

**非目標**：
- 特定 SaaS への深い統合（本設計はアダプタ契約と 2〜3 個の参照実装まで）。
- 認証情報の UI 管理（本期は設定ファイル/環境変数で持つ。UI は将来）。
- MCP サーバーのホスティング（本期は MCP **クライアント**として既存 MCP サーバーのツールを刺激源にするのみ）。

---

## 2. 現状の制約

`ProjectPulseService.ProcessProjectAsync` は `GitCommitPulseSource` を直接 DI 解決してハードコード呼び出ししている（`ProjectPulseService.cs:162-164`）。`IPulseSource` は宣言だけで多態が効いていない。`ProjectPulseLedger.SourceType` は `"git_commit"` 固定運用。したがって：

- issue や CI 失敗を起点にできない。
- 複数ソースを同一プロジェクトに並列適用できない。
- 去重キー `(ProjectId, SourceType, SourceKey)` は既にソース種別を含む設計なので、**データモデルは拡張可能。詰まっているのは配線だけ**。

---

## 3. 設計

### 3.1 IPulseSource の拡張

```csharp
public interface IPulseSource
{
    string SourceType { get; }                 // "git_commit" | "issue" | "ci_failure" | "webhook" | "mcp_tool"
    bool IsEnabledFor(Project project);        // プロジェクト設定で当該ソースが有効か
    Task<IReadOnlyList<PulseItem>> DiscoverAsync(Project project, CancellationToken ct);
}

// Description は Executor への入力タスク文面に流用される。BaseRef は worktree の分岐元。
// ContextPayload は issue 本文/CI ログ等、Executor プロンプトに追記する構造化コンテキスト。
public record PulseItem(string SourceKey, string Description, string? BaseRef, string? ContextPayload = null);
```

### 3.2 ディスパッチャ化

`ProjectPulseService` は `IEnumerable<IPulseSource>` を注入し、各ソースを順に `DiscoverAsync` → 得た `PulseItem` を ledger 去重 → 新規のみ `PulseActionService.ExecuteAsync` へ渡す。

```csharp
// DI: すべての実装を列挙注入
services.AddScoped<IPulseSource, GitCommitPulseSource>();
services.AddScoped<IPulseSource, IssueTrackerPulseSource>();
services.AddScoped<IPulseSource, CiFailurePulseSource>();
// ...

// ProcessProjectAsync 内
foreach (var source in _pulseSources.Where(s => s.IsEnabledFor(project)))
{
    var items = await source.DiscoverAsync(project, ct);
    foreach (var item in items)
    {
        if (await IsAlreadyProcessedAsync(project.Id, source.SourceType, item.SourceKey, ct)) continue;
        await _pulseAction.ExecuteAsync(project, item, source.SourceType, ct);
    }
}
```

`PulseActionService.ExecuteAsync` のシグネチャを `(Project, PulseItem, string sourceType, ct)` に一般化し、現在の git 専用引数（`sourceKey, oldHash, newHash`）は `GitCommitPulseSource` が `PulseItem` に詰めて渡す形へ寄せる。`BuildAgentTask` は `item.Description` + `item.ContextPayload` を使う。

### 3.3 参照実装（本期スコープ）

| ソース | SourceKey | Discover の中身 | BaseRef | 難度 |
|--------|-----------|-----------------|---------|------|
| `GitCommitPulseSource`（既存） | `{old}..{new}` | cursor 差分 | old hash | — |
| `WebhookPulseSource` | イベントID | 受信済み Webhook を内部キューから取り出す（`POST /api/pulse/webhook` が enqueue） | 既定ブランチ | 低 |
| `CiFailurePulseSource` | `{runId}` | `gh run list --status failure`（gh CLI 既存依存を再利用） | 失敗コミット | 中 |
| `IssueTrackerPulseSource` | `issue-{number}` | `gh issue list --label pulse` | 既定ブランチ | 中 |

Webhook を最初に実装する理由：外部認証情報が不要で、GitHub/GitLab/監視系など何でも叩ける汎用入口になり、他ソースの受け皿にもなる。

### 3.4 MCP クライアント統合

MCP は「刺激源」と「ツール供給」の二面がある。本期は**刺激源側のみ**を最小実装：

- `McpPulseSource`：設定した MCP サーバーの特定ツール（例：監視系の `list_alerts`）を定期ポーリングし、新規アラートを `PulseItem` 化。
- MCP クライアントは公式 SDK（`ModelContextProtocol` NuGet、C# 実装あり）を用い、`Services/Mcp/McpClientService.cs` として薄くラップ。stdio/SSE トランスポート両対応。
- 設定：`appsettings.json` に `Mcp:Servers[]`（name, transport, command/url, pollToolName, pollIntervalMinutes）。
- **ツール供給側**（Executor が MCP ツールを呼べるようにする）は範囲が大きいので別設計に切り出し（本書 §6 将来課題）。

### 3.5 設定モデル

```json
"ProactiveSettings": {
  "Sources": {
    "git_commit": { "Enabled": true },
    "webhook":    { "Enabled": true },
    "ci_failure": { "Enabled": false, "Provider": "github" },
    "issue":      { "Enabled": false, "Label": "pulse" },
    "mcp_tool":   { "Enabled": false }
  }
}
```

`Project` に `EnabledPulseSources`（カンマ区切り、null=全既定）列を追加し、プロジェクト単位で上書き可能に。`IsEnabledFor` はこの列とグローバル設定を AND 評価。

---

## 4. スキーマ変更

- `Project.EnabledPulseSources TEXT NULL`（EF migration 化。改進設計書 §6 と整合）。
- `ProjectPulseLedger` は変更不要（`SourceType`/`SourceKey` が既に汎用）。ただし `ContextPayload` を Executor に渡すため、監査目的で `SourceContext TEXT NULL` 列を追加（任意）。

---

## 5. セキュリティと安全

- Webhook エンドポイントは HMAC 署名検証必須（`ProactiveSettings:Sources:webhook:Secret`）。無署名/検証失敗は 401、enqueue しない。
- 外部から来た `Description`/`ContextPayload` は Executor プロンプトに入る＝**プロンプトインジェクション経路**。信頼できない本文は「参考情報」ブロックに明示ラベルして囲い、システム指示として解釈させない。加えて Pulse は既に worktree 隔離 + Reviewer + Eval を通すため、単発の悪意入力が main を汚さない多層防御は維持される。
- レート制限：ソースごとに 1 巡回あたりの最大 `PulseItem` 数を上限（暴発防止）。
- コスト：新ソース追加は自律実行回数を増やす＝トークン消費増。設計書④の予算ガバナンスと必ずセットで有効化する。

---

## 6. 段階導入と将来課題

- Phase 1：ディスパッチャ化 + `WebhookPulseSource`。既存 git 挙動は不変（回帰ゼロが受入基準）。
- Phase 2：`CiFailurePulseSource` + `IssueTrackerPulseSource`（gh CLI 再利用）。
- Phase 3：`McpPulseSource`（刺激源としての MCP）。
- 将来：MCP **ツール供給**側（Executor が外部 MCP ツールを実行）、認証情報の UI 管理、双方向コネクタ（ループ結果を issue コメントに書き戻す）。

## 7. 受入基準

- git commit 起点の既存ループが完全に不変（回帰テスト）。
- Webhook を叩くと ledger に `SourceType="webhook"` の行が生成され、worktree→Reviewer→Eval の同一パイプラインが走る。
- 無署名 Webhook が 401 で弾かれ enqueue されない。
- 複数ソースが同一プロジェクトで並列に発火しても去重が効く。
