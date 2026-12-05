using System.Text.Json;
using AIKernel.Contracts.SceneControl;
using Samples.Capabilities.Scenes;

namespace AIKernel.Core.CapabilityLifecycle.Tests;

public sealed class SceneAcceptanceTests
{
    private static readonly SceneAssetReference Asset = new("assets", "figure", "1");
    private readonly TestClock clock = new();
    private string owner = "operator-A";
    private readonly ReferenceScene host;
    private CancellationToken Token => TestContext.Current.CancellationToken;
    private static SceneControlValue Value(string name, int number) =>
        new("control", 1, name, JsonSerializer.SerializeToElement(number));
    private static T Yes<T>(SceneResult<T> r) => Assert.IsType<SceneResult<T>.Succeeded>(r).Value;
    private static SceneFailure No<T>(SceneResult<T> r) => Assert.IsType<SceneResult<T>.Refused>(r).Reason;
    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public SceneAcceptanceTests()
    {
        host = new("scene", [Asset, Asset with { Version = "2" }], () => owner,
            v => v.SchemaId == "control" && v.SchemaVersion == 1 && v.Value.TryGetInt32(out _), clock);
    }

    private async Task<SceneSnapshot> Current() => Yes(await host.GetAsync("scene", Token));

    [Fact]
    public async Task SceneEditsAreAtomicAndPresetRestoresModelIdentities()
    {
        var empty = await Current();
        var first = Yes(await host.ImportAsync(empty.Version, Asset, "first", Token));
        var compared = Yes(await host.ImportAsync(first.Version, Asset, "comparison", Token));
        var id = first.Models.Single().ModelId;
        Assert.NotEqual(id, compared.Models.Last().ModelId);
        var changed = Yes(await host.ApplyAsync(compared.Version, [new(null, Value("angle", 48))], Token));
        Assert.Equal(SceneFailure.NotFound, No(await host.ApplyAsync(changed.Version,
            [new(null, Value("angle", 75)), new("missing", Value("x", 1))], Token)));
        Assert.Equal(changed.Version, (await Current()).Version);
        var preset = Yes(await host.SaveAsync("scene", "preset", null, "Preset", new SceneActionDefinition.Preset(changed), Token));
        var renamed = Yes(await host.RenameAsync(changed.Version, id, "renamed", Token));
        var reloaded = Yes(await host.ReloadAsync(renamed.Version, id, Asset with { Version = "2" }, Token));
        Assert.Equal(id, reloaded.Models[0].ModelId);
        var removed = Yes(await host.RemoveAsync(reloaded.Version, id, Token));
        Assert.Equal(ScenePlaybackStatus.Completed, Yes(await host.PlayAsync(removed.Version, "preset", preset.Revision, false, Token)).Status);
        var restored = await Current();
        Assert.Equal(id, restored.Models[0].ModelId);
        Assert.Equal(Asset, restored.Models[0].Asset);
        Assert.Equal("first", restored.Models[0].DisplayName);
        Assert.Equal(48, restored.Controls.Single().Value.GetInt32());
        Assert.Equal(SceneFailure.StaleRevision, No(await host.RenameAsync(removed.Version, id, "outdated", Token)));
    }

    [Fact]
    public async Task CancellationDuringValidationLeavesTheSceneUntouched()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var reference = new ReferenceScene("scene", [Asset], () => owner, _ =>
        {
            stop.Cancel();
            return true;
        });
        var original = Yes(await reference.GetAsync("scene", Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reference.ApplyAsync(original.Version, [new(null, Value("x", 1))], stop.Token));
        Assert.Equal(original, Yes(await reference.GetAsync("scene", Token)));
    }

    [Fact]
    public async Task WrongJsonTypeRefusesTheWholeEdit()
    {
        var original = await Current();
        var wrongType = Value("angle", 1) with { Value = JsonSerializer.SerializeToElement("unknown") };
        var error = No(await host.ApplyAsync(original.Version,
            [new(null, Value("x", 1)), new(null, wrongType)], Token));
        Assert.Equal(SceneFailure.InvalidInput, error);
        Assert.Equal(original, await Current());
    }

    [Fact]
    public async Task LeasesEnforceOwnerExpiryVersionAndManualOverride()
    {
        var snapshot = Yes(await host.ImportAsync((await Current()).Version, Asset, "model", Token));
        var id = snapshot.Models.Single().ModelId;
        var target = new ScenePerformanceTarget("scene", id, Asset);
        var duration = TimeSpan.FromSeconds(1);
        var lease = Yes(await host.BeginAsync(target, ["face", "mouth"], [Value("face", 1)], duration, Token));
        owner = "operator-B";
        Assert.Equal(SceneFailure.PolicyDenied, No(await host.ReleaseAsync(lease.LeaseId, Token)));
        Assert.Equal(SceneFailure.Conflict, No(await host.BeginAsync(target, ["face"], [], duration, Token)));
        owner = "operator-A";
        Yes(await host.ApplyAsync(lease.LeaseId, [Value("mouth", 2)], Token));
        Yes(await host.ApplyAsync(snapshot.Version, [new(id, Value("face", 3))], Token));
        IScenePerformanceFrameReader renderer = host;
        Assert.Equal(SceneFailure.Conflict, No(await host.ApplyAsync(lease.LeaseId,
            [Value("face", 9), Value("mouth", 9)], Token)));
        var remaining = Assert.Single(Yes(await renderer.ReadFrameAsync(id, Token)));
        Assert.Equal("mouth", remaining.Name);
        Assert.Equal(2, remaining.Value.GetInt32());
        Assert.Single(Yes(await host.RenewAsync(lease.LeaseId, duration, Token)).Channels);
        clock.Now += duration;
        Assert.Empty(Yes(await host.ReadFrameAsync(id, Token)));
        Assert.Equal(SceneFailure.LeaseExpired, No(await host.RenewAsync(lease.LeaseId, duration, Token)));
        Assert.Equal(3, (await Current()).Models[0].Controls.Single().Value.GetInt32());
        Assert.Equal(SceneFailure.StaleRevision, No(await host.BeginAsync(target with { Asset = Asset with { Version = "2" } },
            ["face"], [], duration, Token)));
    }

    [Fact]
    public async Task CapturedPlaybackSurvivesDefinitionDeletionAndCannotWriteAfterStop()
    {
        var apply = new SceneActionStep.Apply([new(null, Value("angle", 75))], TimeSpan.Zero);
        var script = new SceneActionDefinition.Script([new SceneActionStep.Wait(TimeSpan.FromHours(1)), apply]);
        var stored = Yes(await host.SaveAsync("scene", "cue", null, "Cue", script, Token));
        var rev = (await Current()).Version;
        var playing = Yes(await host.PlayAsync(rev, "cue", stored.Revision, false, Token));
        Assert.Equal(ScenePlaybackStatus.Running, playing.Status);
        Assert.Equal(SceneFailure.Conflict, No(await host.PlayAsync(rev, "cue", stored.Revision, false, Token)));
        Yes(await host.DeleteAsync("scene", "cue", stored.Revision, Token));
        Assert.Empty(Yes(await host.ListAsync("scene", Token)));
        Assert.Equal(ScenePlaybackStatus.Stopped, Yes(await host.StopAsync(playing.PlaybackId, Token)).Status);
        Assert.Equal(ScenePlaybackStatus.Stopped, Yes(await ((ISceneActionCapability)host).GetAsync(playing.PlaybackId, Token)).Status);
        Assert.Equal(rev, (await Current()).Version);
    }

    [Fact]
    public async Task OverridingTheOnlyChannelEndsTheLease()
    {
        var snapshot = Yes(await host.ImportAsync((await Current()).Version, Asset, "model", Token));
        var id = snapshot.Models.Single().ModelId;
        var target = new ScenePerformanceTarget("scene", id, Asset);
        var duration = TimeSpan.FromSeconds(1);
        var lease = Yes(await host.BeginAsync(target, ["face"], [], duration, Token));
        Yes(await host.ApplyAsync(snapshot.Version, [new(id, Value("face", 2))], Token));
        Assert.Equal(SceneFailure.LeaseExpired, No(await host.ApplyAsync(lease.LeaseId, [Value("face", 1)], Token)));
        Assert.Empty(Yes(await host.ReadFrameAsync(id, Token)));
        Yes(await host.BeginAsync(target, ["face"], [], duration, Token));
    }

    [Fact]
    public async Task OnlyReferencedModelsArePinnedDuringPlayback()
    {
        var first = Yes(await host.ImportAsync((await Current()).Version, Asset, "actor", Token));
        var added = Yes(await host.ImportAsync(first.Version, Asset, "other", Token));
        var actor = first.Models.Single().ModelId;
        var apply = new SceneActionStep.Apply([new(actor, Value("x", 1))], TimeSpan.Zero);
        Assert.Equal(SceneFailure.InvalidInput, No(await host.SaveAsync("scene", "bad", null, "bad",
            new SceneActionDefinition.Script([new SceneActionStep.Parallel([apply with { Duration = TimeSpan.FromSeconds(-1) }])]), Token)));
        var cue = Yes(await host.SaveAsync("scene", "cue", null, "cue", new SceneActionDefinition.Script(
            [new SceneActionStep.Wait(TimeSpan.FromMinutes(1)), new SceneActionStep.Parallel([apply])]), Token));
        var play = Yes(await host.PlayAsync(added.Version, "cue", cue.Revision, false, Token));
        try
        {
            Assert.Equal(SceneFailure.NotFound, No(await host.RemoveAsync(added.Version, "missing", Token)));
            Assert.Equal(SceneFailure.Conflict, No(await host.RemoveAsync(added.Version, actor, Token)));
            Yes(await host.RemoveAsync(added.Version, added.Models.Last().ModelId, Token));
        }
        finally { Yes(await host.StopAsync(play.PlaybackId, Token)); }
    }

    [Fact]
    public async Task ParallelWritesAreDisjointAndRepeatExecutes()
    {
        var x = new SceneActionStep.Apply([new(null, Value("x", 2))], TimeSpan.Zero);
        var y = new SceneActionStep.Apply([new(null, Value("y", 3))], TimeSpan.Zero);
        Assert.Equal(SceneFailure.InvalidInput, No(await host.SaveAsync("scene", "bad", null, "overlap",
            new SceneActionDefinition.Script([new SceneActionStep.Parallel([x, x])]), Token)));
        var cue = Yes(await host.SaveAsync("scene", "cue", null, "Cue",
            new SceneActionDefinition.Script([new SceneActionStep.Repeat(2, [new SceneActionStep.Parallel([x, y])])]), Token));
        var done = Yes(await host.PlayAsync((await Current()).Version, "cue", cue.Revision, false, Token));
        Assert.Equal(ScenePlaybackStatus.Completed, done.Status);
        Assert.Equal(1, done.Iteration);
        Assert.Equal(2, (await Current()).Controls.Count);
    }
}
