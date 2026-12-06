# AIKernel.Core.SceneControl

Local scene edits, declarative actions and time-limited channel leases. Supply the authenticated caller, control schema, and trusted asset resolver. A host can supply a profile store to load and atomically commit the persistent scene and saved definitions. Transient leases and playback are process-local. Timed interpolation and nested parallel timelines require a product-specific executor.

## .NET 11 quick start

The example reads the initial scene and prints `stage`. The sample supplies a local caller and rejects asset imports and control changes. In a host, bind the caller and validation callbacks to the authorization and schema policies.

```sh
dotnet new console --framework net11.0 --name SceneSample
cd SceneSample
dotnet add package AIKernel.Core.SceneControl --version 0.4.0
```

Replace `Program.cs` with the following example and run `dotnet run`.

```csharp
using AIKernel.Contracts.SceneControl;
using AIKernel.Core.SceneControl;

var scene = new LocalScene("stage", _ => false, () => "sample-operator", _ => false);
var result = await scene.GetAsync("stage");
if (result is not SceneResult<SceneSnapshot>.Succeeded success)
    throw new InvalidOperationException("Could not read the scene.");
Console.WriteLine(success.Value.Version.SceneId);
```
