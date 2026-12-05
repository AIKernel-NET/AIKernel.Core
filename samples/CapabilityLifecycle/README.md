# Capability reference implementation for .NET 10

Use the matching AIKernel.NET and AIKernel.Core development revisions for the 0.4.0 candidate.
The original lifecycle methods remain as fixed in
[69e5d0d](https://github.com/AIKernel-NET/AIKernel.NET/commit/69e5d0d20fb309cbc717d75fbf882dede309c318).
The 0.4.0 foundation and the optional read-only frame contract are needed to build this revision.
From the Core checkout in PowerShell, with .NET 10 and a sibling AIKernel.NET checkout:

```powershell
$contracts = '../AIKernel.NET/src'
$feed = Join-Path (Get-Location) 'artifacts/capability-contract-feed'
foreach ($id in 'AIKernel.Enums','AIKernel.Dtos','AIKernel.Abstractions','AIKernel.Contracts.PackageManagement','AIKernel.Contracts.SceneControl','AIKernel.Contracts.CapabilityLifecycle') {
    dotnet pack "$contracts/$id/$id.csproj" -c Release -p:GeneratePackageOnBuild=false -o $feed
    if ($LASTEXITCODE) { throw "Could not pack $id" }
}
dotnet restore samples/CapabilityLifecycle/CapabilityLifecycle.slnx "-p:RestoreAdditionalProjectSources=$feed"
dotnet test samples/CapabilityLifecycle/CapabilityLifecycle.slnx -c Release --no-restore
dotnet pack src/AIKernel.Core.CapabilityLifecycle -c Release --no-build --no-restore -o $feed
```

For a clean consumer test, run [test-packages.ps1](test-packages.ps1) with the candidate feed,
a local directory of third-party dependency packages and an unused work directory. The test
uses an empty cache and restores AIKernel packages exclusively from the candidate feed.

- **Lifecycle.** Use the host in [AIKernel.Core.CapabilityLifecycle](../../src/AIKernel.Core.CapabilityLifecycle/README.md)
  with an operator-approved mount. It implements the six operations of `ICapabilityLifecycle` and the
  existing `ICapabilityModuleInvoker`. TextDigest is a managed capability that returns the SHA-256 of UTF-8 input.
  The [consumer test](../../tests/AIKernel.Core.CapabilityLifecycle.Tests/LifecycleTests.cs) demonstrates each transition.
- **Scene control.** `ReferenceScene` implements `ISceneControlCapability`, `ISceneActionCapability` and
  `IScenePerformanceCapability` from the optional SceneControl contracts. A host supplies approved versioned assets,
  its authenticated caller and a control schema validator. Each instance owns a single scene in memory.
  The sample supports immediate updates, presets, bounded waits and repeats, and parallel disjoint immediate updates.
  Timed interpolation and parallel delayed sequences return `Unsupported`. Leases affect only the transient frame.
  [Scene acceptance tests](../../tests/AIKernel.Core.CapabilityLifecycle.Tests/SceneAcceptanceTests.cs) exercise the
  interfaces directly. Product persistence, rendering, media discovery and transport adapters belong to consuming hosts.

The two reference entry points have separate lifetimes. The scene object is owned by its host across calls.
The managed text module demonstrates package activation and invocation. No catalog selection or release policy
is needed to run either example.
