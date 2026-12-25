# alert-taskber（地震速報タスクバー）

登録した現在地の震度と緊急地震速報を、Windows のタスクバー上に表示する常駐アプリです。

## できること

- **タスクバーに常時表示** … 最新の地震と、登録した現在地の震度を、小さな地図と一緒に表示します。緊急地震速報のときは、到達までの秒数と波の広がりもその中に出ます。左右にドラッグして好きな位置に動かせます。横幅は右クリックで3段階から選べ、地図はマウスホイールで拡大・縮小できます。
- **緊急地震速報（警報）** … 現在地が対象になると、予想震度と到達までの秒数を音とポップアップで知らせます。
- **地図** … 震源、現在地、各地の震度と、揺れの波が広がる様子を表示します。
- **地震情報の通知** … 現在地の震度が設定した値（初期値は震度3）以上のときに知らせます。
- **ポップアップの選択** … 緊急地震速報と地震情報のそれぞれで、ポップアップを出すかどうかを選べます。
- **現在地の登録** … Windows の位置情報から自動で取得するか、市区町村を選ぶか、緯度・経度で指定します。
- **最近の地震の一覧** … タスクバーの表示をクリックすると開きます。行をクリックすると地図が出ます。

位置情報や座標は、PC の中で市区町村の判定と地図・距離の表示に使うだけで、外部には送信しません。

## 使い方

対応環境は Windows 10（バージョン 1809 以降）/ Windows 11 の 64 ビット版です。

1. `AlertTaskbar.exe` を起動します（インストール不要）。
2. 設定画面で現在地を登録して「保存」を押します。
3. タスクバーの表示を右クリックして「訓練表示（動作確認）」を選ぶと、警報の見た目と音を確認できます。

タスクバーを縦に置いている場合や、全画面のアプリを使っている間は、タスクバーの表示を隠します（警報のポップアップは出ます）。

設定は `%APPDATA%\AlertTaskbar\settings.json`、エラーの記録は同じ場所の `error.log` に保存されます。

## 注意

**このアプリだけに頼らないでください。** スマートフォンの緊急速報メールやテレビ・ラジオなどと併用してください。

- 情報はインターネット経由で [P2P地震情報](https://www.p2pquake.net/) から受信しています。遅延や欠落、誤報の可能性があり、配信は保証されていません。
- 緊急地震速報は「警報」（最大震度5弱以上の予想など）だけが対象です。それより小さい揺れの「予報」は含まれません。
- 到達までの秒数は、気象庁が区域ごとに発表した到達予想時刻に基づきます。地図の波の円は、その時刻に合わせて描いた目安です。現在地が警報の対象外のときは、秒数は表示しません。
- 震源が近い場合は、速報より先に揺れが届くことがあります。
- 受信できていない間は、タスクバーに「地震情報を受信できていません」と表示します。

## ビルド

[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) が必要です。

```bash
dotnet test tests/AlertTaskbar.Tests
```

```bash
dotnet publish src/AlertTaskbar -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o publish
```

`publish/AlertTaskbar.exe` ができます。接続先は `--ws` と `--api` で変更できます（動作確認用）。

| 場所 | 内容 |
| --- | --- |
| `src/AlertTaskbar.Core` | 受信、解析、現在地の震度の計算、通知の判断 |
| `src/AlertTaskbar` | タスクバー表示、ポップアップ、設定画面 |
| `tests/AlertTaskbar.Tests` | Core のテスト |
| `tools/build_area_data.py` | 市区町村と気象庁の区域の対応データを作り直すスクリプト |

## データの出典

- 地震情報・緊急地震速報: 気象庁（[P2P地震情報 JSON API v2](https://www.p2pquake.net/develop/json_api_v2/) 経由）
- 市区町村の境界: 国土交通省 [国土数値情報 行政区域データ 2025年版](https://nlftp.mlit.go.jp/ksj/gml/datalist/KsjTmplt-N03-2025.html)（[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)）を、[japan-choropleth](https://www.npmjs.com/package/japan-choropleth) 経由で取得して加工
- 地震情報の区域: 気象庁「地震情報／細分区域」GIS データを、[open_quake_sim](https://www.npmjs.com/package/open_quake_sim) 経由で取得して加工
