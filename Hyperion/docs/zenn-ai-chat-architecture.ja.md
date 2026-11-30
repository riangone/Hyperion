---
title: "VPS 常駐の自律 AI 開発基盤「Hyperion」の設計と実装"
emoji: "🛰️"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "vps"]
published: false
---

:::message
中文版：`zenn-ai-chat-architecture.zh.md` ／ 4 言語版：https://ai.0101.click/architecture.html
リポジトリ：https://github.com/riangone/Hyperion
:::

:::message
🚧 Hyperion は今も改善を続けているプロジェクトです。バグや設計の誤り、足りないところもまだあります。気づいた点や改善案は [GitHub の Issue](https://github.com/riangone/Hyperion/issues) で教えてください。
:::


## コアコンセプト

> **One Hub. Every AI CLI. Always On.**
> 複数の AI CLI を束ねる、VPS 常駐の自律開発ハブ。

**VPS を、自分専用の AI 開発・運用アシスタントにする**。ブラウザやスマホから、VPS に入れた複数の AI CLI を切り替えて使えます。サブスクの利用枠や無料モデルで動くので、API 料金を抑えられます（目指すのは個人版の OpenAI dots / Meta Muse）。

- **1. SSH なしで、どこからでも**：ブラウザかスマホのアプリだけで使えます。画面を閉じても AI は作業を続け、終わると通知が届きます。
- **2. 払っている枠を使い切る**：すでに払っているサブスク枠を中心に、無料モデルやローカル LLM も同じチャットで切り替えられます。API の従量課金を上乗せせずに済み、枠を使い切ったら自動で次の AI に替わります。
- **3. 開発から公開まで任せる**：AI が VPS 上のコードを直接書き換え、テストと公開まで行います。
- **4. 軽くて、データは手元に**：プログラム 1 つと SQLite（ファイル 1 つのデータベース）だけで動きます。データは自分の VPS の外に出ません。

### Hyperion はパーソナル AI エージェントでもある

Hyperion は複数の AI CLI を束ねるハブであり、同時に自分専用のパーソナル AI エージェントでもあります。

- **あなたを覚えている**：長期記憶・ToDo・メモを持ち、会話や AI が変わっても好みや経緯を引き継ぎます。
- **自分で手を動かす**：答えるだけでなく、VPS 上でコードの修正・テスト・公開まで実行します。
- **あなたの VPS で常に動く**：画面を閉じても作業を続け、終わったら Web Push で知らせます。

質問に答えるだけのチャットではなく、覚えて、実行して、報告する AI です。

## 1. 全体構成

仕組みはシンプルです。スマホや PC のブラウザから VPS 上の Hyperion に接続すると、Hyperion が AI CLI を起動し、その出力をリアルタイムで画面に流します。

- **通信の流れ**：ブラウザ → Caddy（HTTPS を担当する Web サーバー）→ Hyperion → AI CLI
- **本体**：ASP.NET Core 10。1 つのプロセスで動き、サービスの分割やメッセージキューは使いません
- **保存先**：会話・ユーザー・ToDo は SQLite、長期記憶は Markdown ファイル
- **他の言語への移植**：やっていることは「CLI を起動して、出力を画面に流す」だけなので、Go や Python でも作れます

```mermaid
flowchart LR
  subgraph Client["クライアント"]
    P["スマホ (PWA)<br/>Passkey / Web Push"]
    W["PC ブラウザ<br/>マルチセッション"]
    M["メール<br/>監視・バックアップ"]
  end
  subgraph VPS["VPS"]
    C["Caddy (HTTPS)"]
    A["Hyperion<br/>ASP.NET Core 10"]
    D[("SQLite<br/>会話・記憶・ToDo")]
    subgraph CLI["CLI（サブプロセス）"]
      AG["antigravity / agy"]
      CL["claude"]
      CX["codex"]
      OC["opencode"]
      DS["dsh"]
      CP["copilot"]
    end
  end
  subgraph HTTP["HTTP API"]
    DK["DeepSeek API"]
    LM["LM Studio / llama.cpp"]
  end
  P & W -->|HTTPS / SSE| C --> A
  A --> D
  A --> CLI
  A --> HTTP
  A -.->|Web Push| P
  VPS -.->|監視・バックアップ| M
```

## 2. 使える AI

**CLI（サブスク枠・無料枠）**

- `antigravity`（agy） — 既定の AI。上限に達したら、同じ CLI の別モデルで自動的にやり直す
- `claude` — Claude Code。サブスクの利用枠で使う
- `codex` — OpenAI Codex CLI。サブスクの利用枠で使う
- `opencode` — **無料モデルあり**（既定は `deepseek-v4.1-flash-free`）
- `dsh` — DeepSeek の CLI（DeepSeek Harness）
- `copilot` — GitHub Copilot CLI

**HTTP API / ローカル LLM**

- `deepseek` — DeepSeek の API に直接つなぐ（使った分だけ課金）
- `lmstudio` / `llamacpp` — 自分のマシンで動かすローカル LLM（無料）

DeepSeek は dsh・API・OpenCode の無料モデルの 3 通りで使えます。新しい CLI を追加するときは、その CLI 用のアダプター（引数を組み立て、出力を読み取る部品）を 1 つ書くだけです。

## 3. 主な仕組み

### 3.1 途中で AI を替えても、話が続く

会話の履歴は各 CLI ではなく、Hyperion のデータベースに保存しています。AI を呼ぶたびに、それまでの会話・記憶・プロジェクト設定をまとめて渡すので、途中で別の AI に替えても話がつながります。会話が長くなったら、古い部分を自動で要約します。

```mermaid
sequenceDiagram
  participant U as ユーザー
  participant A as Hyperion
  participant DB as SQLite
  U->>A: 依頼（antigravity）
  A->>DB: 履歴を取得
  A->>A: antigravity 実行 → 応答
  A->>DB: 応答を保存
  U->>A: 続きを依頼（codex に切替）
  A->>DB: 同じ履歴を取得
  A->>A: codex 実行 → 文脈を引き継ぎ応答
```

### 3.2 上限に達したら、自動で次の AI へ

```mermaid
flowchart LR
  AG[antigravity] -->|失敗・枠切れ| CL[claude] --> CX[codex] --> OC[opencode] --> DS[dsh]
```

- 3 回続けて失敗した AI や、利用上限に達した AI はしばらく休ませ（通常 5 分、上限時 15 分）、次の AI に回します。どの AI に替わったかは返答の冒頭に表示されます。
- Antigravity は上限に達すると、まず同じ CLI の別モデルで試します。
- 何も出力しないまま止まった CLI は、一定時間（opencode は 3 分）で打ち切って次の AI に回します。

### 3.3 同時実行と権限

- 依頼のたびに CLI を 1 つ起動し、終わったら終了します。同時に動かせるのは 6 個（バックグラウンドは 4 個）までです。待ち時間を減らすために前もって起動しておけるのは Codex だけです。
- 管理者が使うときだけ、AI はファイルを書き換えられます。それ以外のユーザーは読むことしかできません。

### 3.4 記憶と ToDo

- 会話から大事なことを自動で覚え、次からは関係する記憶だけを AI に渡します。記憶はユーザーごとの Markdown ファイルに保存されます。
- 「ToDo に入れて」「メモして」と頼めば AI が登録し、期限が来たら通知します。

### 3.5 返答を途中で終わらせない

AI が自分でアプリを再起動して返答が消えたり、「実行中です」とだけ返して止まったりしないよう、次の 4 つで防いでいます。

- **再起動は返答のあとで**：`restart.sh` はすぐには再起動しません。進行中の返答がすべて終わってから再起動します。
- **中断しても残して知らせる**：途中で止まった返答は、そこまでの内容に「中断」と付けて保存し、通知します。
- **途中報告で終わらせない**：「途中経過だけで返答を終えない」ように AI に指示しています。
- **止まったら自動で続ける**：短い途中報告だけで終わったときは、1 回だけ自動で続きを頼みます。

## 4. VPS でできること

管理者なら、スマホから頼むだけで AI が VPS 上でコードを書き、テストして、公開までやってくれます。私のサイト [0101.click](https://0101.click/) もこの方法で作り、運用しています。記憶・ToDo・リマインダーもあるので、普段の個人アシスタントとしても使えます。

```mermaid
flowchart LR
  M["スマホから指示"] --> A["Hyperion"] --> C["実装・テスト"] --> S["systemd + Caddy 公開"] --> O["監視"]
  O -->|異常| E["メール通知"] -->|修正指示| M
```

## 5. 通知とセキュリティ

- **通知**：返答の完了と ToDo の期限はブラウザの通知（Web Push）で、VPS の監視とバックアップの結果はメールで届きます。SNS には今のところ対応していません。
- **ログイン**：パスワード（メールの確認コードによる 2 段階認証も選べます）、または Passkey（指紋・顔認証）。ほかのサイトから送られた偽のリクエストは拒否します。
- **権限**：AI が触れるのは許可したフォルダだけです。管理者以外は読み取り専用です。
- **秘密情報**：本番のデータベースや鍵はリポジトリの外に置いているので、コードを公開しても漏れません。

## 6. 良い点と注意点

**✅ 良い点**

- サブスク枠・無料モデル・ローカル LLM を使うので、API 料金がほとんどかからない
- SSH なしで、スマホだけで使える
- 特定の AI 会社に縛られない
- AI が VPS 上のコードを直接扱えるので、開発から運用まで任せられる
- プログラム 1 つ + SQLite なので安い VPS でも動き、他の言語にも移しやすい

**⚠️ 注意点**

- 毎回 CLI を起動するので、API を直接呼ぶより返答が始まるまで数秒遅い
- CLI の仕様が変わると、こちらの連携コードも直す必要がある
- 個人向けの利用枠を使う前提なので、大人数での商用利用には向かない
- VPS 1 台で動かす前提なので、サーバーを増やして負荷を分けることはできない

## 7. まとめ

Hyperion は、VPS に入れた複数の AI CLI を、SSH なしでスマホや PC から使い分けるためのアプリです。会話はアプリ側に残るので、作業の途中でも AI を自由に乗り換えられます。API 料金を抑えながら、開発から運用まで AI に任せられます。

---

作者サイト：[0101.click](https://0101.click/)
