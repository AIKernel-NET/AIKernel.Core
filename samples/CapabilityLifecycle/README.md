# Capability reference implementation for .NET 10

The frozen public contract **source** is AIKernel.NET commit
[69e5d0d](https://github.com/AIKernel-NET/AIKernel.NET/commit/69e5d0d20fb309cbc717d75fbf882dede309c318).
This solution consumes its 0.4.0 packages. While publication is pending, build the contract packages
from that commit in a separate checkout. In PowerShell, starting at the AIKernel.Core repository root:

```powershell
$contracts = '../AIKernel.NET/src'
$feed = Join-Path (Get-Location) 'artifacts/capability-contract-feed'
foreach ($domain in 'PackageManagement','CapabilityLifecycle','SceneControl') {
  dotnet pack "$contracts/AIKernel.Contracts.$domain" -c Release -o $feed
  if ($LASTEXITCODE -ne 0) { throw "Could not pack $domain" }
}
dotnet restore samples/CapabilityLifecycle/CapabilityLifecycle.slnx "-p:RestoreAdditionalProjectSources=$feed"
dotnet test samples/CapabilityLifecycle/CapabilityLifecycle.slnx -c Release --no-restore
```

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
