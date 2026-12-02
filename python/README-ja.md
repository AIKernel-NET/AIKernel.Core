# AIKernel.Python

[English](README.md)

AIKernel.Core の functional primitives、標準 Provider 契約、managed assembly
discovery のための Python binding です。

既定 package は CPU-only で、Windows / Linux 向け universal `py3-none-any` wheel
として公開します。

```bash
pip install aikernel-net
```

PyPI の `aikernel` は別プロジェクトです。AIKernel.NET は衝突を避けるため、
distribution name として `aikernel-net` を使います。import name は
`aikernel_net` です。

現在の release note は [RELEASE_NOTES-ja.md](RELEASE_NOTES-ja.md) を参照してください。

## Release Channels

Stable user release は PyPI に公開します。

- distribution: `aikernel-net`
- versions: `0.3.0.1` 以降の stable release
- policy: stable release のみ

Development release は CI/CD と developer validation のために分離します。

- distribution: `aikernel-net`
- versions: `0.3.0.1.dev{buildNumber}` 形式
- policy: local validation and CI/CD only

ユーザー向け documentation は PyPI stable package を基準にします。development
package は CI/CD または integration testing のみに使います。

Pythonラッパーは参照用のマネージドAPIカタログも提供します。
`managed_api_catalog()`、`managed_api_summary()`、`managed_type_names()`、
`find_managed_type(full_name)` で確認できます。

## Scope

公開wheelはNuGetのAIKernel.Kernel 0.3.0.1と固定のマネージド依存を復元し、DLLと依存マニフェストを aikernel_net/managed に収録します。

`AIKernel.Python` は既定で CUDA-free です。native ABI bridge、CUDA Capability DLL、
LibTorch binary、GPU runtime は含みません。GPU integration は
`AIKernel.Cuda13.0.Libtorch2.12.win-x64` のような外部 Capability repository に属します。

想定 install path:

- Windows/Linux C# application: `AIKernel.*` NuGet packages
- Windows/Linux Python application: `aikernel-net` pip package
- GPU host: matching external Capability package を明示追加

提供するもの:

- `Result`, `Option`, `Either`, `Try`
- sync / async monad composition helpers
- `do(...)` と `async_do(...)` notation
- managed AIKernel assembly discovery helpers
- standard provider contract discovery helpers
- package / runtime layout discovery

提供しないもの:

- `load_model`
- `forward`
- `unload_model`
- `libtorch_bridge`
- Win32 / POSIX memory mapping implementation
- Kernel internal
- CUDA / LibTorch runtime code

## 同梱 CTG-ROM Sample

`aikernel-net` は、Python user が各 repository を clone しなくても C# package
と同じ Canon / Council / Gate / RejectPolicy / locale 構造を確認できるよう、
最小 Monolith CTG-ROM を sample asset として同梱します。

```python
import aikernel_net

root = aikernel_net.ctg_rom_sample_path()
files = aikernel_net.ctg_rom_sample_files()
```

sample は正典 AIKernel.NET ROM tree からコピーした data のみです。Python package
は CTG Gate logic を実行しません。

## API

```python
import aikernel_net

assemblies = aikernel_net.managed_assemblies()
layout = aikernel_net.runtime_layout()
```

Wrapper surface は意図的に小さく保ちます。

- `managed_assemblies() -> ManagedAssemblySet`
- `require_managed_assemblies() -> ManagedAssemblySet`
- `runtime_layout() -> RuntimeLayout`

- `standard_provider_contracts() -> tuple[StandardProviderContract, ...]`
- `standard_provider(provider_id) -> StandardProviderContract`
- `standard_capability(capability_id) -> CapabilityContract`
- `standard_provider_managed_types() -> tuple[str, ...]`
- `CapabilityContract`
- `StandardProviderContract`
- `ProviderCliManifest`
- `ProviderManifest`
- `CoreCapabilityModuleContract`
- `provider_manifest_from_dict(...) -> ProviderManifest`
- `load_provider_manifest(path) -> ProviderManifest`
- `rom_storage_contract(...) -> CoreCapabilityModuleContract`
- `vfs_git_contract(...) -> CoreCapabilityModuleContract`

## Standard Providers

Python package は Core 標準 Provider の contract surface を公開します。ただし、
provider execution logic は Python 側で再実装しません。

- `MINIMAL_RUNTIME_PROVIDER`
- `LOCAL_EXECUTION_PROVIDER`
- `VFS_PROVIDER`
- `SKILL_PROVIDER`
- `SYSTEM_INFO_PROVIDER`

```python
from aikernel_net import standard_provider, standard_capability

runtime = standard_provider("aikernel.runtime.minimal")
vfs = standard_capability("aikernel.vfs")
```

`SkillProvider` は `SKILL.md` を読み込んで Capability を動的生成するため、Python
descriptor は固定の偽 Capability ID ではなく、provider identity と managed type
information を公開します。C# の `SkillProvider` 自身が dynamic skill invocation を
実装するため、managed invoker type も公開します。

Provider manifest JSON file と Core-owned ROM / VFS Git contract の descriptor
helper も含みます。これらは Core で使う contract shape を保つためのものであり、
manifest-declared capability order と Core contract operation order も保持します。
Python 側で assembly loading や provider execution は行いません。

## Monad Syntax

Python user-land pipeline は、C# `AIKernel.Common` の monad style に近い形で
`Result`, `Option`, `Either`, `Try` を利用できます。

```python
from aikernel_net import Try

result = (
    Try.run(lambda: load_history())
    .bind(lambda history: Try.run(lambda: parse_json(history)))
    .bind(lambda document: Try.run(lambda: validate(document)))
)
```

LINQ-style alias も利用できます。

- `select(...)` mirrors `Select`
- `select_many(...)` mirrors `SelectMany`
- `tap(...)` observes success / Some / Right values
- `where(...)` filters in the matching monad style
- `match(...)` folds into a plain value

Decorator-based do notation:

```python
from aikernel_net import Result, Try, do

@do(Result)
def pipeline():
    context = yield Try.run(lambda: load_context())
    route = yield Try.run(lambda: route_context(context))
    return route
```

`Result` は例外を failure として捕捉します。`Option` と `Either` は pure
short-circuit container であり、例外は通常どおり伝播します。

## GPU Capability Packages

CUDA、ROCm、DirectML、Vulkan、native model runtime は外部 Capability package として
install してください。それらの package は model loading / inference 用の Python API を
提供できますが、shared monad と managed assembly discovery behavior はこの package と
整合させます。
