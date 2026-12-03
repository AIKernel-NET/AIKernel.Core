# AIKernel.Hosting.DenseModels

Use this opt-in .NET 10 package to validate an operator-configured dense model at startup and register it as a local text provider. The .NET Generic Host and direct session APIs use the same admission checks.

```shell
dotnet add package AIKernel.Hosting.DenseModels --version 0.3.1
```

Build a `DenseModelConfiguration` from the application's settings. The configuration contains the absolute `ModelRoot` and `SwapDirectory`, a `ModelTierBudget`, and exactly one `DenseModelSource`. Set the model's `DownloadDirectory` relative to `ModelRoot`, its `ModelFile` relative to the download directory, and its `RegistrationFile` to the absolute path of the Kernel registration profile for that checkpoint. Set the cache, runtime reserve, and resource budgets in bytes.

- In a Generic Host, call `services.AddAIKernelCore(configuration).WithConfiguredDenseModels(_ => modelConfiguration)` with `using AIKernel.Hosting;`. The host opens the model during startup and registers `configured-dense:<model-id>` for `chat.local` with text input and output.
- For direct use, open a disposable catalog with `DenseModelCatalog.Open(modelConfiguration)` and call `GetSession(modelId)` on it. The catalog owns the session and exposes `ModelRoot`, `Budget`, and `RegisteredStorageBytes` for diagnostics.

`RamBytes` is checked by Kernel against process-wide resident memory. Catalogs in the same process share that RAM budget, so use one catalog per process. Each catalog accepts one model. Use zero for both VRAM fields and for `NpuBytes` in this CPU paging configuration. Positive values fail startup. `SsdBytes` limits the logical size of the registered download directory. Apply an operating-system quota if temporary files also need a hard storage limit.

This release was tested on Windows x64. Use a writable, operator-controlled `SwapDirectory` outside `ModelRoot`, with neither path an ancestor of the other. Startup rejects symbolic links and junctions in either directory path, including its ancestors. Use the physical paths on systems where a home or temporary directory passes through a link.

Each catalog creates its own `aikernel-dense-{Guid}` work directory under `SwapDirectory`. The catalog removes it on disposal or startup failure if it is empty and can be deleted. An abnormal process exit can leave work directories behind, and their files count toward filesystem usage outside `SsdBytes`. Operators should remove leftover work directories after confirming that no active process is using them.

The published 0.3.1 release uses `AIKernel.Hosting` 0.3.1.1 and `AIKernel.Kernel` 0.3.0.1. Use a DenseModels release built for the matching dependency patch versions when upgrading either dependency.

The dev build uses the sibling Kernel source for paged snapshot graphs. Configure the upstream `SnapshotRevision` and obtain the session with `GetModelSession(modelId)`.

[Register original SafeTensors and build a searchable knowledge database](https://github.com/AIKernel-NET/AIKernel.NET/blob/dev/docs/tutorials/local-knowledge-db.md) | [Japanese walkthrough](https://github.com/AIKernel-NET/AIKernel.NET/blob/dev/docs/tutorials/local-knowledge-db-jp.md)
