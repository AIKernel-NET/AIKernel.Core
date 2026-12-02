# 設定ファイルからローカルモデルを実行する

推奨の入口は [`Hosted`](Hosted/Program.cs) です。アプリの型付き設定を `WithConfiguredDenseModels` に渡すと、SDK が起動時に登録・検証・マウントを行い、Kernel のテキスト Provider に接続します。DI から取得した `IKernel` の `ExecuteAsync` で応答を生成します。[`Direct`](Direct/Program.cs) は同じ設定を `DenseModelCatalog.Open` に渡し、同じ仮想VRAM（階層型モデル配置機構）のセッションを直接呼びます。

## 実行する

.NET 10 SDK、`AIKernel.Hosting.DenseModels` 0.3.1 の候補パッケージと Bonsai 1.7B の `Bonsai-1.7B-Q1_0.gguf` を用意します。モデルの SHA-256 は、公開済みの `AIKernel.Providers.LocalLlm` 0.3.0.1 に収録された [`profiles/bonsai-1.7b.json`](profiles/bonsai-1.7b.json) と一致します。[Prism ML の固定リビジョン](https://huggingface.co/prism-ml/Bonsai-1.7B-gguf/blob/e0634d48ba71a548d25d62a03db20fd73aaccd5d/Bonsai-1.7B-Q1_0.gguf)

このディレクトリで `appsettings.json` を `appsettings.local.json` にコピーし、`Inference.ModelRoot` を運用者が決めたモデル保管先、`ModelFile` をその配下の相対パスにします。`RegistrationFile` と `SwapDirectory` の相対パスは、設定ファイルのディレクトリを基準に解決します。`SwapDirectory` は書き込み可能な専用ディレクトリを指定してください。

候補パッケージのディレクトリを含む `NuGet.Config` を作ります。両例とも同梱の入力に `東京` を返します。

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="candidate" value="C:/path/to/candidates" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
```

```powershell
dotnet restore Hosted --configfile NuGet.Config
dotnet restore Direct --configfile NuGet.Config
dotnet run -c Release --no-restore --project Hosted -- appsettings.local.json
dotnet run -c Release --no-restore --project Direct -- appsettings.local.json
```

| 設定 | 役割 | 同梱値 |
| --- | --- | ---: |
| `ModelId`／`RegistrationFile` | モデル ID と登録プロファイル | Bonsai 1.7B |
| `SsdBudgetMiB` | 登録したダウンロードディレクトリの合計サイズの上限 | 512 MiB（省略時） |
| `HostResidentMiB` | Kernel がプロセス全体の RSS と照合する RAM 予算 | 1536 MiB |
| `RamWeightCacheMiB` | RAM に保持する重みページのキャッシュ予算 | 128 MiB |
| `RuntimeReserveMiB` | 実行時の作業領域向けに見込む予算 | 256 MiB |
| `VramBudgetMiB` | カタログとモデルの VRAM 予算。CPU で動作するこの構成では両方に 0 を指定 | 0 MiB |
| `NpuBudgetMiB` | NPU 予算。現行の Dense 経路では 0 を指定 | 0 MiB（省略時） |
| `SwapDirectory` | SSD 上の退避領域を置く場所 | `./swap` |

RAM キャッシュを増やす場合は `RamWeightCacheMiB` を変更します。SDK はキャッシュ、作業領域、転送用の余裕を RAM 予算と照合します。現行 Kernel の RSS 判定はプロセス単位のため、各カタログはモデルをちょうど1件登録します。VRAM または NPU に正の予算を指定すると、起動時にエラーになります。標準エラーの `backend` が実行先、`registered_storage_bytes` が登録データの論理容量です。`weight_backing_bytes_read` はページ取得の論理量で、OS のページキャッシュが応答した分も含みます。

## 公開版の API との接続

- [`InferenceSettings`](Shared/InferenceSettings.cs) が JSON のキー、MiB 単位、既定値を保ち、SDK の `DenseModelConfiguration` に写します。SDK がディレクトリとファイルの境界、読み取り、登録の重複、各予算を検証します。
- `AIKernel.Hosting.DenseModels` を追加参照すると、公開済みの Hosting 0.3.1.1 と Kernel 0.3.0.1 を組み合わせて利用できます。
- SDK は `AIKernel.Kernel` 0.3.0.1 の `DenseModelRegistration.Parse` と `OpenSession` を呼びます。プロファイル・重み・トークナイザーの照合と VFS マウントは既存の Kernel 経路です。
- Hosted は運用者の `SystemPrompt` をハッシュ照合付きでメモリ内の ROM に置きます。`IGuard` と `IPdp` は、この CLI のプロセス内 ID に設定済みの ROM とモデルへの操作だけを許可します。ネットワークから使うアプリでは、運用環境の認証・認可サービスを登録します。
- RAM 予算は Kernel の配分に使われます。SSD 予算はダウンロードデータの受け入れ上限です。`SwapDirectory` は `ModelRoot` と親子関係のない物理ディレクトリを指定します。SDK はカタログごとに作業用サブディレクトリを作成し、終了時に空なら削除します。実行時の一時ファイルやプロセス全体に容量上限を適用する場合は OS 側で設定します。

## 確認した動作

CPU で `ModelRoot` と `ModelFile` の組み合わせを変え、`RamWeightCacheMiB` を `128` から `192` にすると、起動時に変更後の設定が検証されます。GPU 経路は今回の実機確認の対象外です。
