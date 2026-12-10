# unity_ugs_online

Unity Gaming Services（Authentication / Lobby / Relay / Leaderboards）と Netcode for GameObjects で作った、**1対1のオンライン対戦**の通信部分です。
iOS ゲーム「決闘 QuickDraw」（[App Store](https://apps.apple.com/jp/app/id6822785654)）で実際に使っているコードから、通信に関係する部分だけを取り出しました。

> 専用サーバーは使いません。部屋を作った端末が「ホスト」になり、Relay 経由で相手とつながります。


## できること

- **ルームマッチ** … 部屋を作る／一覧から入る／4桁の合言葉つきの部屋／ルームID検索
- **レートマッチ** … 自分のレート付近の待ち人を探して自動で対戦（見つからなければ失敗を返す。呼び出し側でCPU戦にできる）
- **決闘中の同期** … 構え完了・合図・発砲報告・判定・スタンプの送受信
- **ランキング** … UGS Leaderboards にレートを送信し、上位100位と自分の順位を取得

## 構成

```
[画面]  RoomMatchController / RoomLobbyController など   ← このリポジトリには含みません
   │  使うのは IRoomService / IRateMatchService / IDuelChannel だけ
   ▼
[通信]  UgsRoomService (partial)
   │      ├ UgsRoomService.cs … ルームマッチ(Lobby + Relay + Netcode の名前付きメッセージ)
   │      └ UgsRateMatch.cs   … レートマッチの相手探し
   │    UgsAuth … 匿名ログイン / RankingService … Leaderboards
   ▼
[外部]  Unity Authentication / Lobby / Relay / Leaderboards / Netcode for GameObjects
```

画面側は `IRoomService` だけを知っているので、通信しない仮実装に差し替えてテストできる設計です（仮実装はアバター等に依存するため、このリポジトリには含めていません）。

## ファイル

| ファイル | 役割 |
|---|---|
| `Online/Auth/UgsAuth.cs` | UGS の初期化と匿名ログイン（環境名は `BuildConfig` で切り替え） |
| `Online/Room/IRoomService.cs` | 画面から見た、ルーム操作の窓口 |
| `Online/Room/RoomModels.cs` | 部屋・プレイヤー・エラーの型、入力の検証（合言葉は4桁の数字） |
| `Online/Room/RoomSession.cs` | シーンをまたいで、部屋と通信を持ち回る入れ物 |
| `Online/Room/UgsRoomService.cs` | ルームマッチ本体（約1170行） |
| `Online/Room/UgsRateMatch.cs` | レートマッチ（`UgsRoomService` の続き） |
| `Online/Room/RateMatch.cs` | レートマッチの結果の型 |
| `Online/Room/IDuelChannel.cs` | 決闘中の通信の窓口、報告・判定の型、**判定ロジック `DuelArbiter`** |
| `Online/Ranking/RankingService.cs` | ランキングの送信と取得 |
| `Core/BuildConfig.cs` | 開発／本番の切り替え（`PRODUCTION` 定義）と、UGS 環境名 |
| `Core/MatchContext.cs` / `RatingManager.cs` | 対戦相手の情報の受け渡し、Elo レート |
| `Core/NameFilter.cs` / `Loc.cs` | 名前の検証、日本語⇄英語の翻訳の窓口 |
| `Stubs/PlayerProfile.cs` / `LocTableEn.cs` | **簡易版**。自分のゲームのクラスに置き換えてください |

## 仕組み（読みどころ）

- **ホストが勝敗を決める**。ゲストは「撃った／お手つき／時間切れ」を報告するだけで、判定は `DuelArbiter` が行います。`DuelArbiter` は通信にも Unity にも依存しない純粋な計算なので、単体でテストできます。同着の許容幅や、通信の遅れを待つ時間もここで調整します。
- **レートマッチの相手探し**: 自分のレート ±100 から始めて、5秒ごとに +50、最大 ±350 まで広げます。待ち人がいなければ自分が部屋を作って待ちつつ、2秒ごとに他の待ち人を探します。**同時に待っていた2人がすれ違わないよう、部屋ID が小さい方が待ち続け、大きい方が移動**します。
- **Lobby の定期通知**（ハートビート）を15秒ごとに送り、部屋が消えないようにしています。
- **Relay は `dtls`**（暗号化あり）で接続します。
- 合言葉つきの部屋は、Lobby のパスワード長の制限（8文字以上）に合わせて、内部で固定の接頭辞を付けています。

## 必要なもの

Package Manager で次を入れます（元のゲームは Unity 6 系で開発しています。バージョンは自分の環境に合わせてください）。

- Netcode for GameObjects
- Unity Transport
- Authentication / Lobby / Relay / Leaderboards（Unity Gaming Services）

Unity ダッシュボードの設定:

1. プロジェクトを UGS にリンクし、**Environments** に `development` と `production` を作る（`BuildConfig.UgsEnvironment` の名前と一致させる）
2. Lobby と Relay を有効にする
3. **Leaderboards** に ID `rating` を作る。並び順は **Descending**、更新は **Latest**（「Keep best」だとレートが下がっても反映されません）
4. 本番ビルドは、Scripting Define Symbols に `PRODUCTION` を追加

## 既知の制限

- **ホスト権威**です。ホスト端末が判定するので、改造された端末からの不正は防げません。ランキングのスコアも各端末から送る方式なので、嘘のレートを送れます。本格的に防ぐなら、Cloud Code から送る方式やサーバー判定に替えてください。
- ホストが切断すると、その試合は終了します（再接続は未実装）。
- 画面（UI）、`DuelController`、アバター・スタンプ、素材は含みません。そのまま組み込めるライブラリではなく、**実装の参考・読み物**として公開しています。
- このキットだけで Unity プロジェクトをビルドして動作確認したものではありません（元のゲームの一部を取り出し、足りない依存を簡易版で補っています）。

## 秘密情報について

API キー、Firebase 設定、署名鍵などは含まれていません。UGS のプロジェクトIDは Unity のプロジェクト設定側に保存されるため、コードには入っていません。


## ライセンス

MIT License
