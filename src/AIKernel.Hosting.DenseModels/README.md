# AIKernel.Hosting.DenseModels

Use this opt-in .NET 11 local candidate to validate an operator-configured dense model at startup and register it as a local text provider. The .NET Generic Host and direct session APIs use the same admission checks.

```shell
dotnet add package AIKernel.Hosting.DenseModels --version 0.4.0 --source ./local-feed
```

Build a `DenseModelConfiguration` from the application's settings. The configuration contains the absolute `ModelRoot` and `SwapDirectory`, a `ModelTierBudget`, and exactly one `DenseModelSource`. Set the model's `DownloadDirectory` relative to `ModelRoot`, its `ModelFile` relative to the download directory, and its `RegistrationFile` to the absolute path of the Kernel registration profile for that checkpoint. Set the cache, runtime reserve, and resource budgets in bytes.

- In a Generic Host, call `services.AddAIKernelCore(configuration).WithConfiguredDenseModels(_ => modelConfiguration)` with `using AIKernel.Hosting;`. The host opens the model during startup and registers `configured-dense:<model-id>` for `chat.local` with text input and output.
- For direct use, open a disposable catalog with `DenseModelCatalog.Open(modelConfiguration)` and call `GetSession(modelId)` on it. The catalog owns the session and exposes `ModelRoot`, `Budget`, and `RegisteredStorageBytes` for diagnostics.

`RamBytes` is checked by Kernel against process-wide resident memory. Catalogs in the same process share that RAM budget, so use one catalog per process. Each catalog accepts one model. Use zero for both VRAM fields and for `NpuBytes` in this CPU paging configuration. For a registered Q1_0/F32 GGUF, set per-ordinal byte limits in `DenseModelSource.CudaPageBudgets` to enable multi-GPU weight paging. Give each authorized CUDA device at least one 4 MiB page. Placement defaults to auto. It selects the fastest fitting single device by a warmed projection measurement and uses the pool only when no single budget fits the row-aligned pages. Set Placement to cpu, cuda:N, or pool to force a supported placement. A forced pool requires two devices. Their combined allowances must fit both VRAM ceilings. Allow separate headroom for contexts and scratch. Other model formats retain their existing CPU paging path. `SsdBytes` limits the logical size of the registered download directory. Apply an operating-system quota if temporary files also need a hard storage limit.

This release was tested on Windows x64. Use a writable, operator-controlled `SwapDirectory` outside `ModelRoot`, with neither path an ancestor of the other. Startup rejects symbolic links and junctions in either directory path, including its ancestors. Use the physical paths on systems where a home or temporary directory passes through a link.

Each catalog creates its own `aikernel-dense-{Guid}` work directory under `SwapDirectory`. The catalog removes it on disposal or startup failure if it is empty and can be deleted. An abnormal process exit can leave work directories behind, and their files count toward filesystem usage outside `SsdBytes`. Operators should remove leftover work directories after confirming that no active process is using them.

The published 0.3.1 release uses `AIKernel.Hosting` 0.3.1.1 and `AIKernel.Kernel` 0.3.0.1. Use a DenseModels release built for the matching dependency patch versions when upgrading either dependency.

The dev build uses the sibling Kernel source for paged snapshot graphs. Configure the upstream `SnapshotRevision` and obtain the session with `GetModelSession(modelId)`.

[Register original SafeTensors and build a searchable knowledge database](https://github.com/AIKernel-NET/AIKernel.NET/blob/dev/docs/tutorials/local-knowledge-db.md) | [Japanese walkthrough](https://github.com/AIKernel-NET/AIKernel.NET/blob/dev/docs/tutorials/local-knowledge-db-jp.md)

## Generate a profile from a downloaded directory

Download the original SafeTensors model from Hugging Face. Open the directory containing `config.json` or point the tool at its Hugging Face cache directory. Point `AIKERNEL_LLAMA_CPP` at the installed clean converter checkout pinned in the registration tool. Python 3.11 or later and that converter's dependencies are required.

```console
python tools/local-llm/register_snapshot.py /models/downloaded-model
```

The generated sibling directory contains `profile.json` and the converted checkpoint. Rules cover the verified layouts of GPT-OSS 20B, Gemma 4 E2B-it, and Llama 3 ELYZA-JP 8B. A draft (`--draft`) reports missing and unsupported tensors without registration. Compare its `matrices` and `weightLocations` with the corresponding sections of the existing registration. Unknown layouts and format mismatches block registration. Intended use and validation conditions remain unset.

The profile records the source directory, source hashes, rule version, and the RAM and VRAM calculation. The default CPU cache estimate is sized for the encoded weights. Positive VRAM is unavailable for the CPU graph. Explicit RAM or zero VRAM overrides use `--ram-bytes` or `--vram-bytes 0`. A configuration that cannot fit is rejected with byte counts. Hosts can open the result with `SafeTensorProfile.OpenAutomatic(profilePath, swapDirectory)` and call `GenerateAsync`.

If source hashes differ, reopen the original snapshot or generate a new profile from the replacement directory. Compare the old and new file digests, matrices, and storage locations before switching the registration. Keep the earlier profile for comparison.

## ダウンロードしたモデルからプロファイルを生成する

Hugging Faceから正本のSafeTensorsをダウンロードし、そのディレクトリを指定します。Hugging Faceキャッシュからもモデルまたはリビジョンのディレクトリを選べます。Python 3.11以降と既存の固定版llama.cpp変換器を用意し、そのパスを `AIKERNEL_LLAMA_CPP` に設定します。

```console
python tools/local-llm/register_snapshot.py /models/downloaded-model
```

検証済みのGPT-OSS 20B、Gemma 4 E2B-it、Llama 3 ELYZA-JP 8Bの配置規則を使います。隣接する出力ディレクトリに `profile.json` と変換済み重みを作ります。`--draft` では登録を行わず、欠落や未対応テンソルを一覧にします。既存登録の `matrices` と `weightLocations` を比較してください。想定用途と検証条件は未設定のまま残ります。

RAMとVRAMの割り当て、重み容量、利用可能量をプロファイルに記録します。CPUページングのVRAMは0です。`--ram-bytes` と `--vram-bytes 0` で上書きできます。収まらない場合は必要量と利用可能量を表示します。SDKでは `SafeTensorProfile.OpenAutomatic(profilePath, swapDirectory)` から生成できます。

ドリフトが報告されたら原本を復元するか、変更後のディレクトリから新規に生成します。原本のハッシュ、行列と配置の差分を確認してから登録先を変更してください。
