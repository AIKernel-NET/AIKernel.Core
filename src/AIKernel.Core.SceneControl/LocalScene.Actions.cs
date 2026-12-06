using System.Collections.Immutable;
using AIKernel.Contracts.SceneControl;

namespace AIKernel.Core.SceneControl;

public partial class LocalScene
{
    private readonly Dictionary<string, SceneAction> actions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ScenePlayback> playbacks = new(StringComparer.Ordinal);
    private ScenePlayback? running;
    private ImmutableHashSet<string> playbackModels = ImmutableHashSet<string>.Empty;
    private CancellationTokenSource? timer;

    /// <inheritdoc/>
    public ValueTask<SceneResult<SceneAction>> SaveAsync(string sceneId, string actionId, string? expectedRevision,
        string displayName, SceneActionDefinition definition, CancellationToken cancellationToken = default) => Access(cancellationToken, _ =>
    {
        if (scene.Version.SceneId != sceneId) return Fail<SceneAction>(SceneFailure.NotFound);
        if (string.IsNullOrWhiteSpace(actionId) || string.IsNullOrWhiteSpace(displayName)) return Fail<SceneAction>(SceneFailure.InvalidInput);
        if (actions.GetValueOrDefault(actionId)?.Revision != expectedRevision) return Fail<SceneAction>(SceneFailure.StaleRevision);
        var validated = Capture(definition);
        if (validated is SceneResult<SceneActionDefinition>.Refused failure) return Fail<SceneAction>(failure.Reason);
        cancellationToken.ThrowIfCancellationRequested();
        var action = new SceneAction(actionId, Id(), displayName, ((SceneResult<SceneActionDefinition>.Succeeded)validated).Value);
        persist?.Invoke(scene, actions.Values.Where(a => a.ActionId != actionId).Append(action).ToImmutableArray());
        actions[actionId] = action;
        return Ok(action);
    });

    private SceneResult<SceneActionDefinition> Capture(SceneActionDefinition definition, bool restoring = false)
    {
        if (definition is SceneActionDefinition.Preset { Snapshot: { } snapshot })
        {
            if (snapshot.Version?.SceneId != scene.Version.SceneId || snapshot.Models is null || snapshot.Controls is null
                || !ValidControls(snapshot.Controls) || snapshot.Models.Any(m => m is null || string.IsNullOrWhiteSpace(m.ModelId)
                    || string.IsNullOrWhiteSpace(m.DisplayName) || m.Asset is null || string.IsNullOrWhiteSpace(m.Asset.SourceId)
                    || string.IsNullOrWhiteSpace(m.Asset.AssetId) || string.IsNullOrWhiteSpace(m.Asset.Version)
                    || (!restoring && !isInstalled(m.Asset)) || !ValidControls(m.Controls))
                || snapshot.Models.Select(m => m.ModelId).Distinct(StringComparer.Ordinal).Count() != snapshot.Models.Count)
                return Fail<SceneActionDefinition>(SceneFailure.InvalidInput);
            return Ok<SceneActionDefinition>(new SceneActionDefinition.Preset(snapshot with
            {
                Models = snapshot.Models.Select(m => m with { Controls = m.Controls.Select(Copy).ToImmutableArray() }).ToImmutableArray(),
                Controls = snapshot.Controls.Select(Copy).ToImmutableArray()
            }));
        }
        if (definition is not SceneActionDefinition.Script { Steps: { Count: > 0 } steps })
            return Fail<SceneActionDefinition>(SceneFailure.InvalidInput);
        try
        {
            int budget = 1024;
            return Ok<SceneActionDefinition>(new SceneActionDefinition.Script(CaptureSteps(steps, 0, ref budget, restoring)));
        }
        catch (InvalidDataException) { return Fail<SceneActionDefinition>(SceneFailure.InvalidInput); }
        catch (NotSupportedException) { return Fail<SceneActionDefinition>(SceneFailure.Unsupported); }
    }

    private bool ValidControls(IReadOnlyList<SceneControlValue> values) => values is not null && values.All(Valid)
        && values.Select(v => v.Name).Distinct(StringComparer.Ordinal).Count() == values.Count;

    private ImmutableArray<SceneActionStep> CaptureSteps(IReadOnlyList<SceneActionStep> steps, int depth, ref int budget, bool restoring)
    {
        if (steps is null || steps.Count == 0 || depth > 12) throw new InvalidDataException();
        var copy = ImmutableArray.CreateBuilder<SceneActionStep>();
        foreach (var step in steps)
        {
            if (--budget < 0) throw new InvalidDataException();
            switch (step)
            {
                case SceneActionStep.Apply apply:
                    if (apply.Duration < TimeSpan.Zero) throw new InvalidDataException();
                    if (apply.Duration != TimeSpan.Zero) throw new NotSupportedException();
                    if (apply.Changes is not { Count: > 0 } || apply.Changes.Any(c => c is null || !Valid(c.Value)
                        || (!restoring && c.ModelId is not null && Model(c.ModelId) is null))
                        || apply.Changes.DistinctBy(c => (c.ModelId, c.Value.Name)).Count() != apply.Changes.Count)
                        throw new InvalidDataException();
                    copy.Add(apply with { Changes = apply.Changes.Select(c => c with { Value = Copy(c.Value) }).ToImmutableArray() });
                    break;
                case SceneActionStep.Wait wait when wait.Duration >= TimeSpan.Zero && wait.Duration <= TimeSpan.FromHours(1):
                    copy.Add(wait);
                    break;
                case SceneActionStep.Repeat repeat when repeat.Count is > 0 and <= 1024:
                    var before = budget;
                    var body = CaptureSteps(repeat.Steps, depth + 1, ref budget, restoring);
                    budget -= (repeat.Count - 1) * (before - budget);
                    if (budget < 0) throw new InvalidDataException();
                    copy.Add(repeat with { Steps = body });
                    break;
                case SceneActionStep.Parallel parallel:
                    var group = CaptureSteps(parallel.Steps, depth + 1, ref budget, restoring);
                    if (group.Any(s => s is not SceneActionStep.Apply)) throw new NotSupportedException();
                    var writes = group.Cast<SceneActionStep.Apply>().SelectMany(a => a.Changes).ToArray();
                    if (writes.DistinctBy(c => (c.ModelId, c.Value.Name)).Count() != writes.Length) throw new InvalidDataException();
                    copy.Add(parallel with { Steps = group });
                    break;
                default: throw new InvalidDataException();
            }
        }
        return copy.ToImmutable();
    }

    /// <inheritdoc/>
    public ValueTask<SceneResult<IReadOnlyList<SceneAction>>> ListAsync(string sceneId, CancellationToken cancellationToken = default) =>
        Access<IReadOnlyList<SceneAction>>(cancellationToken, _ => scene.Version.SceneId != sceneId
            ? Fail<IReadOnlyList<SceneAction>>(SceneFailure.NotFound) : Ok<IReadOnlyList<SceneAction>>(actions.Values.OrderBy(a => a.ActionId, StringComparer.Ordinal).ToArray()));

    /// <inheritdoc/>
    public ValueTask<SceneResult<SceneAction>> DeleteAsync(string sceneId, string actionId, string expectedRevision,
        CancellationToken cancellationToken = default) => Access(cancellationToken, _ =>
    {
        if (scene.Version.SceneId != sceneId || !actions.TryGetValue(actionId, out var action)) return Fail<SceneAction>(SceneFailure.NotFound);
        if (action.Revision != expectedRevision) return Fail<SceneAction>(SceneFailure.StaleRevision);
        persist?.Invoke(scene, actions.Values.Where(a => a.ActionId != actionId).ToImmutableArray());
        actions.Remove(actionId);
        return Ok(action);
    });

    /// <inheritdoc/>
    public ValueTask<SceneResult<ScenePlayback>> PlayAsync(SceneRevision expected, string actionId, string actionRevision, bool replace,
        CancellationToken cancellationToken = default) => Access(cancellationToken, owner =>
    {
        if (scene.Version != expected) return Fail<ScenePlayback>(SceneFailure.StaleRevision);
        if (!actions.TryGetValue(actionId, out var action)) return Fail<ScenePlayback>(SceneFailure.NotFound);
        if (action.Revision != actionRevision) return Fail<ScenePlayback>(SceneFailure.StaleRevision);
        bool replacing = running?.Status == ScenePlaybackStatus.Running;
        if (replacing && !replace) return Fail<ScenePlayback>(SceneFailure.Conflict);
        var playback = new ScenePlayback(Id(), expected.SceneId, actionId, actionRevision, ScenePlaybackStatus.Running,
            ImmutableArray<int>.Empty, null, null);
        if (action.Definition is SceneActionDefinition.Preset preset)
        {
            Commit(preset.Snapshot);
            if (replacing) StopCurrent();
            leases.Clear();
            return Ok(Publish(playback with { Status = ScenePlaybackStatus.Completed }));
        }
        if (replacing) StopCurrent();
        Publish(playback);
        var steps = ((SceneActionDefinition.Script)action.Definition).Steps;
        playbackModels = Flatten(steps, ImmutableArray<int>.Empty)
            .SelectMany(item => item.Step switch
            {
                SceneActionStep.Apply apply => apply.Changes,
                SceneActionStep.Parallel parallel => parallel.Steps.Cast<SceneActionStep.Apply>().SelectMany(a => a.Changes),
                _ => Enumerable.Empty<SceneControlChange>()
            })
            .Select(change => change.ModelId).OfType<string>().ToImmutableHashSet(StringComparer.Ordinal);
        var source = new CancellationTokenSource();
        timer = source;
        _ = RunAsync(playback, steps, source);
        return Ok(playbacks[playback.PlaybackId]);
    });

    private ScenePlayback Publish(ScenePlayback observation)
    {
        playbacks[observation.PlaybackId] = observation;
        return running = observation;
    }

    private ScenePlayback StopCurrent()
    {
        var stopped = Publish(running! with { Status = ScenePlaybackStatus.Stopped });
        timer?.Cancel();
        return stopped;
    }

    /// <inheritdoc/>
    public ValueTask<SceneResult<ScenePlayback>> StopAsync(string playbackId, CancellationToken cancellationToken = default) =>
        Access(cancellationToken, _ => !playbacks.TryGetValue(playbackId, out var p) ? Fail<ScenePlayback>(SceneFailure.NotFound)
            : Ok(p.Status == ScenePlaybackStatus.Running ? StopCurrent() : p));

    ValueTask<SceneResult<ScenePlayback>> ISceneActionCapability.GetAsync(string playbackId, CancellationToken cancellationToken) =>
        Access(cancellationToken, _ => playbacks.TryGetValue(playbackId, out var p) ? Ok(p) : Fail<ScenePlayback>(SceneFailure.NotFound));

    private static IEnumerable<(SceneActionStep Step, ImmutableArray<int> Path, int? Iteration)> Flatten(
        IReadOnlyList<SceneActionStep> steps, ImmutableArray<int> path, int? iteration = null)
    {
        for (int i = 0; i < steps.Count; i++)
        {
            var current = path.Add(i);
            if (steps[i] is SceneActionStep.Repeat repeat)
            {
                for (int n = 0; n < repeat.Count; n++)
                    foreach (var sub in Flatten(repeat.Steps, current, n)) yield return sub;
            }
            else yield return (steps[i], current, iteration);
        }
    }

    private async Task RunAsync(ScenePlayback playback, IReadOnlyList<SceneActionStep> steps, CancellationTokenSource source)
    {
        try
        {
            foreach (var (step, path, iteration) in Flatten(steps, ImmutableArray<int>.Empty))
            {
                lock (gate)
                {
                    if (source.IsCancellationRequested || running?.PlaybackId != playback.PlaybackId) return;
                    playback = Publish(playback with { StepPath = path, Iteration = iteration });
                    var changes = step switch
                    {
                        SceneActionStep.Apply a => a.Changes,
                        SceneActionStep.Parallel p => p.Steps.Cast<SceneActionStep.Apply>().SelectMany(a => a.Changes).ToArray(),
                        _ => null
                    };
                    if (changes is not null && Apply(changes, source.Token) is SceneResult<SceneSnapshot>.Refused error)
                    {
                        Publish(playback with { Status = ScenePlaybackStatus.Failed, Failure = error.Reason });
                        return;
                    }
                }
                if (step is SceneActionStep.Wait wait)
                    await Task.Delay(wait.Duration, clock, source.Token).ConfigureAwait(false);
            }
            lock (gate)
                if (!source.IsCancellationRequested && running?.PlaybackId == playback.PlaybackId)
                    Publish(playback with { Status = ScenePlaybackStatus.Completed });
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (gate)
                if (!source.IsCancellationRequested && running?.PlaybackId == playback.PlaybackId)
                    Publish(playback with { Status = ScenePlaybackStatus.Failed, Failure = ex is IOException or UnauthorizedAccessException ? SceneFailure.StorageFailure : SceneFailure.InvalidInput });
        }
        finally
        {
            lock (gate) { if (ReferenceEquals(timer, source)) timer = null; }
            source.Dispose();
        }
    }
}
