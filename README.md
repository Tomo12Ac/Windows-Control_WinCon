# WinCon V1

> [!WARNING]
> **WinCon には認証がありません。** WinCon に接続できる端末では、どの利用者やプロセスも、WinCon を実行している Windows ユーザーの権限で任意のコマンドを実行できます。
>
> **起動前に必ず Tailscale ACL で接続元を制限してください。** 信頼する操作端末と対象の Windows PC 自身だけに接続を許可し、ほかの端末から接続できないことを確認してください。インターネットには公開しないでください。

## ビルドと初回導入

- `Build-WinCon.ps1` は .NET 10 SDK で Windows x64 の自己完結版を `Bin` に出力する。端末側で .NET をインストールする必要はない。配布時は `Config/WinCon.example.json` と `Licenses` を同梱し、`Bin` と同じ階層に `Work`、`Data`、`Logs` を用意する。
- `Install-WinCon.ps1 -InteractiveUser <Windowsユーザー>` は管理者が初回導入時に実行する。ログオン中のみ、権限昇格なしで起動するタスクと、Tailscale インターフェースに限定した受信規則を登録する。`-WhatIf` で登録対象と設定ポートを確認できる。
- 接続先は MagicDNS 名を優先し、予備に Tailscale IPv4 を使う。利用者が Tailscale ACL で Muse VM と Windows PC 自身だけに接続元を絞る。ポート変更時は各端末・Muse の設定、ACL、Windows の受信規則を合わせて変更する。

## API

利用できる機能は `GET /health` の `data.capabilities` で確認できる。JSON 応答は成功時に `ok: true` と `data`、失敗時に `ok: false` と `error`（`code`、`message`、`retryable`）を返す。失敗時にも追加情報が `data` に入る場合がある。

| 呼び口 | 使用するキー |
| --- | --- |
| `POST /file` | `op`、`path`、操作に応じて `destination`、`text`、`append`、`recursive`、`encoding`、`client_request_id`。相対パスは `Work` が基準。 |
| `GET /file/download` / `POST /file/upload` | クエリに `path`。upload では任意の `client_request_id` とバイナリ本文。 |
| `GET /screen?monitor=0` / `GET /screen/monitors` | モニター番号は0始まり。取得した構成の指紋を座標入力に使う。 |
| `POST /ui` | `pid` または `title` を1つ指定。要素ごとの `monitor` に対応する画像の `bounds` を返す。 |
| `POST /input` | `op`。座標を使う操作には `monitor`、`width`、`height`、`layout_fingerprint`、`x`、`y`。ドラッグは `to_x` と `to_y`、クリックは任意の `button`、`count`、`interval_ms`、スクロールは `delta`、キーは `keys` 配列、文字は `text` と任意の `mode`（`direct` / `clipboard`）。 |
| `POST /system` | `op` に `stop`、`restart`、`restart_force`。受理時は `accepted`、再起動時は `restart_id`。 |
| `GET /requests` | クエリに `client_request_id` を1件指定。記録がなければ `not_found`（実行有無不明）。 |

通常起動時は `POST /command`、`GET /job`、`GET /job/{id}`、`POST /app` も有効になる。両モジュールを登録しない隔離テストでは、これらの呼び口は `not_supported` を返す。

共通応答は `ApiReply` を使う。接続元・Host・Origin・Content-Type の検査とログは `WinConHttp` の共通処理で行う。

実装済みの変更系は、`Program` がプロセス内で一つ生成する `MutationHistory` を共有する。記録は完了から既定10分保持し、既定200件が上限。照会では記録を消費しない。

- `Begin(string id, string endpoint, string? fingerprint = null)` は `(Existing, Ticket, FingerprintMismatch)` を返す。初回は `Ticket`、同じ要求の再送は `Existing`、指紋の不一致は `FingerprintMismatch` が返る。すべて空または偽の場合は、上限が未完了の記録で埋まっている。
- 初回の状態は `received`。`Ticket.Start()` で `running`、`Ticket.Complete(string? error)` で成功時は `done`（`null`）、失敗時は `failed`（エラーコード）になる。`Find(string id)` は `MutationRecord?` を返す。
- `ExecuteAsync(HttpContext context, string endpoint, string? id, Func<Task<IResult>> operation, string? fingerprint = null)` は上の処理と重複防止をまとめた共通メソッド。
- 指紋を使う場合は、同じ要求に対して安定したダイジェスト文字列を `fingerprint` に渡す。指紋は比較に使い、応答やログへ出力しない。

## 検証

- `Tests/Test-Foundation.ps1 -LargeTransfer` は Windows 上の隔離 HTTP で規定の1 GiB 転送を含む自動検証を行う。`-Mode desktop-live` は専用の窓への入力とクリップボード使用を伴う。`-Mode desktop-text` は専用の窓でキー・文字・貼り付けを確認する。
- `Tests/Test-SystemLive.ps1` は `Work` に展開した自己完結版を Windows PC 自身の Tailscale IPv4 で検証する。開始前に同じ WinCon のプロセスが動いている場合は中断する。
- `Tests/Test-MuseApi.ps1` は稼働中の WinCon に対して現行 API（/health、/command、/job、/requests、/file、/screen、/ui、/input、/app、/system）の検査を行う。前提として WinCon が稼働中であること。
- 接続元制限、画面ロック・UAC・セッション切断、スリープ復帰、ログオン時の自動起動、72時間連続稼働は、初回導入後に手動で確認する。
