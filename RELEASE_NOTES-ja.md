# AIKernel.Core リリースノート

[English](RELEASE_NOTES.md)

## 0.4.0 公開候補

0.4.0は.NET 11を対象とします。先行する0.3.xの移行版で旧VFS契約にObsolete属性を付け、移行案内期間を設けます。0.3.xの対象フレームワークは従来どおりで、公開時期は未定です。

ROM依存に循環がある場合は組み立てを拒否します。チャット正規化では正式0.3.xと同様、actorとbodyのnullをJSONのnullとして保存します。旧devで空文字に変換されたターンと、それに続くハッシュ鎖は値が変わり得ます。

VFS の Provider と Kernel のセッション生成は `Task<IVfsSession>` を返します。0.3.x の `Task<IVfsSessionHandle>` からの破壊的変更です。移行時は Provider と利用側を併せて更新し、再ビルドしてください。旧契約を使う利用者は公開済みの 0.3.x に留まれます。[移行メモ](https://github.com/AIKernel-NET/AIKernel.NET/blob/dev/src/FoundationPackages-0.4.0.md)

## AIKernel.Kernel 0.3.0.1

- GGUFローダーと GgufModelInspector は、不正なアライメント、テンソル範囲の重なり、先頭やテンソル間の余分な隙間、テンソル間や末尾の非ゼロパディングを拒否します。末尾の余分なデータと、語彙だけのGGUFを含むテンソル0件のファイルも拒否します。
- パスを指定して開く場合、隣接するトークナイザー設定やテンプレートの不正な内容・サイズ超過、許可されたスナップショットやblob領域の外を指すシンボリックリンクにより、読み込みが失敗することがあります。
- Windowsでは重みのマッピングを破棄するまで検査済みの読み取りハンドルを保持し、共有モードによる書き込み拒否を維持します。
- Qwen、Gemma、GPT-OSSの生成にはKernel内蔵の書式を使います。テンプレートのダイジェストと取得できたリビジョン情報は受付処理の内部で保持します。

## 0.3.1

AIKernel.Hosting 0.3.1 は 0.3.0 の統合作業に先立って確定したパッケージです。AIKernel 0.3.0 のランタイムと共有契約を使うホスト向けに、依存性注入と登録機能を提供します。

## 0.3.0

.NET 10 向けのランタイムと Kernel は、0.3.0 の共有契約と Common を使います。AIKernel.Kernel.ProviderPlacement は共有の配置契約に基づきProviderを配置します。

## 0.3.0 開発版

LocalLlm は登録からセッションを開き、Kernel が配置を決定します。旧 5 型と `DenseModelRegistration.Open` は 0.3 系で警告付きで利用でき、.NET 11 を使う 0.4 系で削除予定です。`chat.local` の呼び出し、応答、取消の契約は継続します。[5 型の移行先・差分プロファイル・メモリ配置](docs/local-model-registration-0.3.md)

## 0.1.4（公開準備中）

`WithDistributedApplication()` で、登録済みの HTTP／MCP 待受を Generic Host と一緒に開始・停止できます。ルートとツールの業務処理はアプリケーションが登録します。

[推論・操作評価APIと最小コード例](https://github.com/AIKernel-NET/AIKernel.NET/blob/dev/docs/overview/inference-api-0-1-4-jp.md)。

0.1.3から更新する方は、[モデルの選び方と最初の回答の確認手順](https://github.com/AIKernel-NET/AIKernel.NET/blob/dev/docs/overview/upgrade-0-1-4-jp.md)から始めてください。

- Cosmos 3 Edge／Nano の取り込み済み重みで、文章・RGB画像・時刻付き動画フレームから応答を生成できます。CPU推論は CUDA と LibTorch が不要です。対話APIは各ターンの発言者と画像を保って次の質問を処理します。
- Monolith のモデル登録で、使用するモデルと import-manifest.json の SHA-256 を固定できます。WebSite の日英チャットでは、接続状態を確認し、同じ写真について続けて質問できます。利用者のAPIキーは不要です。
- Cosmos 3 Edge／Nano を4ワーカー、モデルホストの7 GB枠で実行し、文章・画像・動画の全6条件で参照回答と生成トークン列が一致しました。標準KV設定（128 MB）での最大RSSは3.564 GBです。6件合計のSSD書き込み量は標準設定で84 KiB、KVを8 MiBに制限した試験で18.09 GBでした。 [開発機との比較と測定条件](docs/development/evidence/cosmos3-server-7gb-20261120/README.md)
- GPT-OSS-20B は Server の実メモリ7GB枠でSSDへのページングを使用し、検証用2入力で llama.cpp と生成トークン列を照合しました。
- Gemma 4 E2Bでテキストを生成できます。CPU実行と、対応するNVIDIA GPUに重み・KV・forward処理を置く実行に対応します。[対応GGUFと数値検証](docs/gemma4-e2b-inference.md)
- Bonsai 1.7B のCTGは、操作の提案とホストが取得した観測を分け、governance ROMの規則で判断します。Serverでの再生成16例と保存応答の再生60例を合わせた76例で、期待した許可30件・拒否46件と一致しました。[運用手順と評価の内訳](docs/development/bonsai-ctg-operations-jp.md)
- Cosmosの重みがキャッシュに収まらない場合、Prefillは最大32トークンずつ重みページを共有します。ホストの非公開監査で初回読み込み、入力処理、生成にかかった時間を確認できます。[メモリ設定と監査](docs/cosmos3-inference.md)
- CPU版を標準とし、対応GPUには CUDA Driver 経路を用意します。旧 LibTorch 追加パッケージの配布版は 0.1.3 です。

## 0.1.3

- Common・Core・Kernel・Hosting・TestKit を AIKernel.NET の 0.1.3 契約に揃えます。Core はマネージドランタイムであり、CUDA・LibTorch などのアクセラレーターランタイムは含めません。
- Python の配布名は `aikernel-net`、インポート名は `aikernel_net` です。wheel の同梱 DLL と CTG-ROM サンプルは NuGet と別に検証します。
- 安定版の生成・公開前は [Core リリースチェックリスト](docs/operations/release-checklist-jp.md) を参照してください。

## 0.1.2

**2026年6月16日 - 正典 Runtime line。**

AIKernel.Core 0.1.2 は、決定論的 runtime package を AIKernel.NET 0.1.2 に揃えます。

- `AIKernel.Common`、`AIKernel.Core`、`AIKernel.Hosting`、`AIKernel.Kernel` を同期された Core package family として公開します。
- CTG runtime documentation と Python wrapper guidance を 0.1.2 public release flow に揃えます。
- Provider 実装は Core の外に置き、provider-owned capability は AIKernel.Providers に委譲します。
- deterministic CTG evaluator behavior を維持しつつ、Control と Tools が必要とする runtime surface を公開します。
