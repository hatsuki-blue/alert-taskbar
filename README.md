# alert-taskber（地震速報タスクバー）

登録した現在地の震度と緊急地震速報を、Windows のタスクバー上に表示する常駐アプリです。

## できること

- **タスクバーに常時表示** … 最新の地震と現在地の震度を、小さな地図と一緒に表示します。左右にドラッグして動かせます。横幅は右クリックで3段階から選べ、地図はマウスホイールで拡大・縮小できます。
- **緊急地震速報** … 予報の第1報から、予想震度・到達までの秒数・波の広がりをタスクバーに表示します。現在地に震度4以上の予想が出たときや、警報の対象になったときは、音とポップアップで知らせます。
- **2つの配信元** … P2P地震情報と Wolfx Project の両方から受信し、早く届いた方を表示します。片方が止まっても、もう片方で受け取れます。
- **地震情報の通知** … 現在地の震度が設定した値（初期値は震度3）以上のときに知らせます。
- **最近の地震の一覧** … タスクバーの表示をクリックすると開きます。行をクリックすると、各地の震度の地図が出ます。
- **現在地の登録** … Windows の位置情報から自動で取得するか、市区町村を選ぶか、緯度・経度で指定します。

位置情報や座標は、PC の中で市区町村の判定と地図・距離の表示に使うだけで、外部には送信しません。

## 使い方

対応環境は Windows 10（バージョン 1809 以降）/ Windows 11 の 64 ビット版です。

1. `AlertTaskbar.exe` を起動します（インストール不要）。
2. 設定画面で現在地を登録して「保存」を押します。
3. タスクバーの表示を右クリックして「訓練表示（動作確認）」を選ぶと、警報の見た目と音を確認できます。

新しい版に入れ替えるときは、右クリックの「終了」で止めてから起動してください。設定は引き継がれます。

タスクバーを縦に置いている場合や、全画面のアプリを使っている間は、タスクバーの表示を隠します（警報のポップアップは出ます）。

表示はタスクバーに組み込みます。お使いの Windows で組み込みがうまくいかないときは、自動で「上に重ねる」方式に切り替わります。この方式では、スタートメニューやクイック設定を開いている間に隠れることがあります。方式は設定画面の「タスクバーへの付け方」で選べます。

設定は `%APPDATA%\AlertTaskbar\settings.json`、エラーの記録は同じ場所の `error.log` に保存されます。

## 注意

**このアプリだけに頼らないでください。** スマートフォンの緊急速報メールやテレビ・ラジオなどと併用してください。

- 情報は [P2P地震情報](https://www.p2pquake.net/) と [Wolfx Project](https://wolfx.jp/) からインターネット経由で受信しています。どちらも気象庁の公式サービスではなく、遅延・欠落・誤報の可能性があり、配信は保証されていません。
- 震源が近い場合は、速報より先に揺れが届くことがあります。パソコンの電源オフやスリープ中は受信できません。
- 「揺れの到達」の秒数は、気象庁が区域ごとに発表した到達予想時刻に基づきます。
- 「到達の目安」の秒数は、現在地の区域に予想が出ていないときに、震源からの距離だけでアプリが計算したものです。数秒以上ずれることがあり、震度の予想は含みません。地図の波の円も目安です。
- 受信できていない間は、タスクバーに「地震情報を受信できていません」と表示します。

## ビルド

[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) が必要です。

```bash
dotnet test tests/AlertTaskbar.Tests
```

```bash
dotnet publish src/AlertTaskbar -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o publish
```

`publish/AlertTaskbar.exe` ができます。接続先は `--ws`、`--api`、`--wolfx-ws`、`--wolfx-api` で変更できます（動作確認用）。

| 場所 | 内容 |
| --- | --- |
| `src/AlertTaskbar.Core` | 受信、解析、2つの配信元の統合、現在地の震度の計算、通知の判断 |
| `src/AlertTaskbar` | タスクバー表示、地図、ポップアップ、設定画面 |
| `tests/AlertTaskbar.Tests` | Core のテスト |
| `tools/build_area_data.py` | 市区町村と気象庁の区域の対応データを作り直すスクリプト |

## データの出典

- 地震情報・緊急地震速報: 気象庁（[P2P地震情報 JSON API v2](https://www.p2pquake.net/develop/json_api_v2/) と [Wolfx Open API](https://wolfx.jp/docs/open-api) 経由）
- 市区町村の境界: 国土交通省 [国土数値情報 行政区域データ 2025年版](https://nlftp.mlit.go.jp/ksj/gml/datalist/KsjTmplt-N03-2025.html)（[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)）を、[japan-choropleth](https://www.npmjs.com/package/japan-choropleth) 経由で取得して加工
- 地震情報の区域: 気象庁「地震情報／細分区域」GIS データを、[open_quake_sim](https://www.npmjs.com/package/open_quake_sim) 経由で取得して加工
- テスト用の過去の電文: Wolfx Project が開発・テスト用に公開しているもの
