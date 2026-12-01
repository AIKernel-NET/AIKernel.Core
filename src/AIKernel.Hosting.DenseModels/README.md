# AIKernel.Hosting.DenseModels

Use this opt-in .NET 10 package to validate an operator-configured dense model at startup and register it as a local text provider. The .NET Generic Host and direct session APIs use the same admission checks.

```shell
dotnet add package AIKernel.Hosting.DenseModels --version 0.3.1
```

Build a `DenseModelConfiguration` from the application's settings. The configuration contains the absolute `ModelRoot` and `SwapDirectory`, a `ModelTierBudget`, and exactly one `DenseModelSource`. Set the model's `DownloadDirectory` relative to `ModelRoot`, its `ModelFile` relative to the download directory, and its `RegistrationFile` to the absolute path of the Kernel registration profile for that checkpoint. Set the cache, runtime reserve, and resource budgets in bytes.

- In a Generic Host, call `services.AddAIKernelCore(configuration).WithConfiguredDenseModels(_ => modelConfiguration)` with `using AIKernel.Hosting;`. The host opens the model during startup and registers `configured-dense:<model-id>` for `chat.local` with text input and output.
- For direct use, open a disposable catalog with `DenseModelCatalog.Open(modelConfiguration)` and call `GetSession(modelId)` on it. The catalog owns the session and exposes `ModelRoot`, `Budget`, and `RegisteredStorageBytes` for diagnostics.

`RamBytes` is checked by Kernel against process-wide resident memory. Each catalog accepts one model. Use zero for both VRAM fields and for `NpuBytes` in this CPU paging configuration. Positive values fail startup. `SsdBytes` limits the logical size of the registered download directory. Apply an operating-system quota if temporary files also need a hard storage limit.

Use a writable, operator-controlled `SwapDirectory` outside `ModelRoot`, with neither path an ancestor of the other. The package rejects symbolic links and junctions in the directory path and gives each catalog a separate work directory. It removes an empty work directory on disposal or startup failure when possible. The configured parent directory and any remaining nonempty work directories stay available for operator inspection.

This release uses `AIKernel.Hosting` 0.3.1.1 and `AIKernel.Kernel` 0.3.0.1. Use a DenseModels release built for the matching dependency patch versions when upgrading either dependency.
