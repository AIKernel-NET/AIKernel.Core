using System.Text.Json;
using AIKernel.Contracts.SceneControl;
using AIKernel.Core.SceneControl;
using AIKernel.Dtos.Hosting;

namespace AIKernel.Core.CapabilityLifecycle.Tests;

public sealed class LocalScenePersistenceTests
{
    private readonly CancellationToken token = TestContext.Current.CancellationToken;
    private static T Value<T>(SceneResult<T> r) => Assert.IsType<SceneResult<T>.Succeeded>(r).Value;
    private static void StorageError<T>(SceneResult<T> r) =>
        Assert.Equal(SceneFailure.StorageFailure, Assert.IsType<SceneResult<T>.Refused>(r).Reason);

    [Fact]
    public async Task FailedWritesPreserveSnapshotDefinitionsPlaybackAndLeases()
    {
        bool fail = false;
        SceneSnapshot? durable = null;
        IReadOnlyList<SceneAction>? actions = null;
        var host = new LocalScene("stage", _ => true, () => "a", _ => true, persist: (s, a) =>
        {
            if (fail) throw new IOException();
            durable = s; actions = a;
        });
        var first = Value(await host.GetAsync("stage", token));
        var asset = new SceneAssetReference("root", "model", "1");
        var imported = Value(await host.ImportAsync(first.Version, asset, "model", token));
        var model = Assert.Single(imported.Models);
        var preset = Value(await host.SaveAsync("stage", "preset", null, "restorable", new SceneActionDefinition.Preset(imported), token));
        var script = Value(await host.SaveAsync("stage", "script", null, "delay", new SceneActionDefinition.Script(
            [new SceneActionStep.Wait(TimeSpan.FromMinutes(1))]), token));
        var playback = Value(await host.PlayAsync(imported.Version, script.ActionId, script.Revision, false, token));
        var lease = Value(await host.BeginAsync(new("stage",model.ModelId,asset),["face"],[],TimeSpan.FromMinutes(1),token));
        fail = true;
        var edit = new SceneControlValue("face",1,"face",JsonSerializer.SerializeToElement(1));
        StorageError(await host.ApplyAsync(imported.Version,[new(model.ModelId,edit)],token));
        StorageError(await host.ReloadAsync(imported.Version, model.ModelId, asset with {Version = "2"}, token));
        StorageError(await host.DeleteAsync("stage","preset",preset.Revision,token));
        StorageError(await host.PlayAsync(imported.Version, "preset", preset.Revision, true, token));
        Assert.Equal(imported, Value(await host.GetAsync("stage",token)));
        Assert.Equal(ScenePlaybackStatus.Running,Value(await ((ISceneActionCapability)host).GetAsync(playback.PlaybackId,token)).Status);
        Value(await host.RenewAsync(lease.LeaseId,TimeSpan.FromMinutes(1),token));
        Value(await host.StopAsync(playback.PlaybackId,token));
        var reopened = new LocalScene("stage",_ => false,() => "a",_ => true,restored:durable,definitions:actions);
        Assert.Equal(model.ModelId, Assert.Single(Value(await reopened.GetAsync("stage",token)).Models).ModelId);
        Assert.Equal(2,Value(await reopened.ListAsync("stage",token)).Count);
        Assert.Empty(Value(await reopened.ReadFrameAsync(model.ModelId,token)));
    }

    [Fact]
    public async Task DenialAndCancellationDoNotInvokeRegisteredHandler()
    {
        var calls = 0;
        var input = JsonSerializer.SerializeToElement(new { });
        var tool = new SceneToolProvider([new(new("write","edit",input,"op","edit"), (arguments, _, _) =>
        { calls++; return ValueTask.FromResult(arguments); })]);
        var denied = new RequestIdentity("test",new HashSet<string>());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await tool.CallAsync("op",input,denied,token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await tool.CallAsync("op",input,denied,new(true)));
        Assert.Equal(0,calls);
        var allowed = denied with {Scopes = new HashSet<string>{"edit"}};
        await tool.CallAsync("op",input,allowed,token);
        Assert.Equal(1,calls);
    }
}
