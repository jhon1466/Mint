<div align="center">

<img src="assets/logo.png" alt="Mint" width="160" />

# Mint

**NTE: Neverness To Everness のローカル用プライベートサーバー（Windows 用 GM Tools 付き）**

[![Release](https://img.shields.io/github/v/release/jhon1466/Mint?style=for-the-badge&color=14b8a6&label=release)](https://github.com/jhon1466/Mint/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/jhon1466/Mint/total?style=for-the-badge&color=52525b)](https://github.com/jhon1466/Mint/releases)
[![Last commit](https://img.shields.io/github/last-commit/jhon1466/Mint?style=for-the-badge&color=a3a3a3)](https://github.com/jhon1466/Mint/commits)

![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-server-239120?style=for-the-badge)
![SQLite](https://img.shields.io/badge/SQLite-local-003B57?style=for-the-badge&logo=sqlite&logoColor=white)
![Rust](https://img.shields.io/badge/Rust-Tauri-B7410E?style=for-the-badge&logo=rust&logoColor=white)
![NTE](https://img.shields.io/badge/NTE-1.6.4-14b8a6?style=for-the-badge)
![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=for-the-badge)

<a href="https://github.com/jhon1466/Mint/releases/latest"><img src="https://img.shields.io/badge/Mint%20GM%20Tools%20%E3%82%92%E3%83%80%E3%82%A6%E3%83%B3%E3%83%AD%E3%83%BC%E3%83%89-14b8a6?style=for-the-badge&logo=github&logoColor=white" alt="Mint GM Tools をダウンロード" /></a>
<a href="https://discord.gg/sfPVdxpv98"><img src="https://img.shields.io/badge/Discord%20%E3%81%AB%E5%8F%82%E5%8A%A0-5865F2?style=for-the-badge&logo=discord&logoColor=white" alt="Discord" /></a>
<a href="https://ko-fi.com/jhon1466"><img src="https://img.shields.io/badge/Ko--fi%20%E3%81%A7%E6%94%AF%E6%8F%B4-FF5E5B?style=for-the-badge&logo=ko-fi&logoColor=white" alt="Ko-fi で支援" /></a>

[Español](README.md) · [English](README.en.md) · [中文](README.zh.md) · **日本語**

</div>

> **Mint は無料・非営利です。** 誰かから購入した場合は詐欺です。返金を求め、販売者を通報してください。公式の配布元はこのリポジトリだけです。

> **対応しているのはゲームの HD 版のみです。UHD 版には対応していません。** Mint を使う前に、公式ランチャーで **HD** 版を選んでインストールしてください。両者は別々のダウンロードで、Mint は HD 版だけで開発・テストしています。

---

## 💬 コミュニティ

<div align="center">

<a href="https://discord.gg/sfPVdxpv98"><img src="https://img.shields.io/badge/Discord-Discord%20%E3%81%AB%E5%8F%82%E5%8A%A0-5865F2?style=for-the-badge&logo=discord&logoColor=white&labelColor=404EED" alt="Discord" height="40" /></a>

質問、不具合、アイデアがあれば **Discord サーバー**へどうぞ。更新情報のお知らせ、不具合の報告、導入のサポートを行っています。

</div>

---

**NTE: Neverness To Everness** を自分の PC で一人で遊ぶためのプライベートサーバーです（Windows グローバル版クライアント **1.6.4**）。C# (.NET 8) と SQLite で書かれています。セーブデータは自分の PC に保存されます。

> 教育と保存を目的とした非営利プロジェクトです。Hotta Studio、Perfect World、その他のパブリッシャーとは関係ありません。**ゲーム本体は含まれません**。自分でインストールしたクライアントが必要です。クライアントから抽出したデータテーブルとアイコンは含まれており、権利は各所有者に帰属し、Mint のライセンスの対象外です。自己責任で使用してください。

> **開発中です。** 未実装の機能や不具合があります。導入前に[状況](#状況)をお読みください。

---

## おすすめの導入方法：Mint GM Tools

.NET、Rust、Node のインストールもコンパイルも不要です。アプリの表示はスペイン語です。

1. [最新リリース](https://github.com/jhon1466/Mint/releases/latest)から `Mint-GM-Tools.exe` をダウンロードして開きます。`hosts` ファイルとポート 443 を使うため、管理者権限が必要です。
2. **Servidor** で **Buscar actualizaciones** を押し、サーバーをインストールします。
3. **ゲームのフォルダー**を確認し、**セーブ**（Partida）を選んで **Iniciar Mint** を押します。
4. **Abrir el juego** を押すと、公式ランチャーが開きます。**HD** 版を選び、いつものアカウント（Google など）でログインして入ります。

| セーブ | 開始位置 |
|---|---|
| Historia | プロローグから |
| Cuenta nueva sin prólogo | レベル 1、プロローグなし |
| La de siempre | すべて解放済み |

Mint は**ゲームのファイルを変更しません**。起動中は Windows の `hosts` ファイルに `# Mint` と付いた数行を追加し、停止時に削除します。公式サーバーに戻るには、Mint を停止して普通にゲームを開いてください。

---

## ランチャーとログイン

**なぜ公式ランチャーから開くのですか？** ログインとゲームの起動を行うのが公式ランチャーだからです。Mint はその代わりではなく、ゲームを自分の PC のサーバーに接続させるだけです。**先に** Mint を起動してからゲームを開いてください。Mint が止まっていると、公式サーバーに入ります。

**どのアカウントを使いますか？** 自分の NTE アカウントを、Google などいつもの方法で使います。Mint 独自の登録はありません。

- **パスワードは Mint を通りません**：入力するのは公式ページです。ゲームに入るとき、UID と一時的なセッションキーが Mint に送られます。Mint は UID でセーブを見分け、キーは保存しません。
- **セーブは別です**：Mint での進行は自分の PC にだけ残り、公式の進行は変わりません。別のアカウントでログインすると、別のセーブが始まります。
- **リスクがあります**：公式サービスはそのログインを確認でき、ゲームのアンチチートも動作します。処分を受けない保証はありません。心配な場合はサブアカウントを使ってください。

---

## GM Tools の機能

- **サーバー**：Mint のインストール、更新、起動、停止、ゲームの起動、ログの表示。更新前にアカウントをバックアップします。
- **付与と強化**：キャラクター、武器、アイテム、衣装、乗り物。検索とアイコン付き。プレイ中でもすぐに届きます。
- **進行**：アカウントレベル、キャラクターのレベル・突破・覚醒、テレポート。
- **アカウント**：所持品、進まなくなったクエスト、バックアップ付きのアカウント削除。

---

## 必要なもの

| 項目 | 詳細 |
|---|---|
| システム | 64 ビット版 Windows 10 / 11、管理者権限 |
| ゲーム | PC 用 NTE グローバル版 **1.6.4** の **HD** 版（`hd` フォルダー）。**UHD 版は非対応**で、他のバージョンでは入れない場合があります |
| アカウント | 実際の NTE アカウント。ログインは公式サービスを使うため、インターネット接続が必要です |
| 空きポート | TCP 443、18080、30031、30040；UDP 30130 |

---

## 状況

### ゲーム内で確認済み
- [x] ワールドへの入場と移動
- [x] 4 人編成と 1-4 キーでのキャラクター切り替え
- [x] プロローグと序盤のストーリークエスト
- [x] 基本的な戦闘とスキルのクールダウン

### 実装済み、ゲーム内では未確認
- [ ] キャラクター、武器、モジュールの強化
- [ ] ガチャ、ショップ、メール、実績、デイリー、ガイド、無料パス
- [ ] 乗り物、タクシー、配達、レース
- [ ] 家、水槽、釣り、自分の店
- [ ] ダンジョン、週ボス、深淵
- [ ] キャラクターのレッスンと期間限定イベント

### まだ動かないもの
- [ ] 最終の塔、異常領域、占い、銀行強盗、バレーボール、オークション
- [ ] 多くの街のミニゲームと季節イベント
- [ ] 一部の敵が見えない、一部のクエストが進まなくなる場合がある
- [ ] マルチプレイ：Mint は一人用です
- [ ] 現金での購入と有料パス：追加しません

---

## 自分でビルドする

[Git](https://git-scm.com/) と [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) が必要です。

```powershell
git clone https://github.com/jhon1466/Mint.git
cd Mint
powershell -ExecutionPolicy Bypass -File scripts\start-mint.ps1
```

スクリプトは管理者権限を求め、ビルドしてサーバーを起動し、ゲームのランチャーを開きます。`Ctrl+C` で停止します。

| オプション | 用途 |
|---|---|
| `-GameRoot "D:\Games\Neverness To Everness"` | 別のゲームフォルダーを指定 |
| `-SkipPrologue` | プロローグなしの新規アカウントを使用 |
| `-OldAccount` | すべて解放済みのアカウントを使用 |
| `-NoLaunch` | ゲームを開かずに Mint を起動 |

GM Tools のビルドには [Node.js](https://nodejs.org/) と [Rust](https://rustup.rs) も必要です。[`gm-tools/README.md`](gm-tools/README.md)（スペイン語）を参照してください。GM Tools とスクリプトを同時に使わないでください。

---

## 構成

| フォルダー | 内容 |
|---|---|
| `src/Mint.GameServer/` | ログイン、ワールド、ゲームシステム、GM API |
| `src/Mint.SdkServer/` | サーバーリスト |
| `src/Mint.Protocol/` | 通信メッセージの形式 |
| `src/Mint.Database/` | SQLite のアカウント |
| `gm-tools/` | Mint GM Tools（Tauri、Astro、SolidJS） |
| `tools/Mint.Launcher/` | ゲームと Mint の接続 |
| `scripts/` | 起動、インストール、パッケージ作成 |

---

## よくある問題

- **UHD 版を持っています**：非対応です。公式ランチャーで HD 版をインストールし、そこから起動してください。
- **100% まで進んで最初に戻る**：ゲームが 1.6.4 で、Mint が最新版か確認してください。続く場合はログを添えて報告してください。
- **「Puertos en uso」（ポート使用中）**：`start-mint.ps1` や 443 を使う他のプログラムを閉じてください。
- **「Ahí no está NTEGlobalLauncher.exe」**：そのファイルがあるフォルダーを選んでください。
- **異常終了後に公式のゲームが接続できない**：GM Tools をもう一度開くと、`hosts` ファイルの `# Mint` の行が削除されます。
- **セーブの場所**：`%LOCALAPPDATA%\MintServer\data`。バックアップは `%LOCALAPPDATA%\MintServer\backups` です。

[Discord](https://discord.gg/sfPVdxpv98) で不具合を報告するときは、何をしていたかを書き、該当するログを添付してください。**先に内容を確認し**、アカウントやセッションの情報は公開しないでください。

---

## ライセンス

[PolyForm Noncommercial 1.0.0](LICENSE)：非営利目的での使用、複製、変更は自由です。本体やアクセス権の**販売は禁止**です。ゲームの素材は対象外です。
