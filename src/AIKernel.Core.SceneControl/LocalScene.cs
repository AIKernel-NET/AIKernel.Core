using System.Collections.Immutable;
using AIKernel.Contracts.SceneControl;

namespace AIKernel.Core.SceneControl;

/// <summary>One in-process scene. The host supplies its authorized caller context, installed assets and control schema.</summary>
public partial class LocalScene : ISceneControlCapability, IScenePerformanceCapability, ISceneActionCapability, IScenePerformanceFrameReader
{
    private readonly object gate = new();
    private readonly Func<string?> caller;
    private readonly Func<SceneControlValue, bool> schema;
    private readonly Func<SceneAssetReference, bool> isInstalled;
    private readonly Action<SceneSnapshot, IReadOnlyList<SceneAction>>? persist;
    private readonly TimeProvider clock;
    private SceneSnapshot scene;

    /// <summary>Creates a scene using the host's asset, caller, schema and atomic persistence policies.</summary>
    public LocalScene(string sceneId, Func<SceneAssetReference, bool> isInstalled, Func<string?> authorizedCaller,
        Func<SceneControlValue, bool> validateControl, TimeProvider? clock = null,
        SceneSnapshot? restored = null, IEnumerable<SceneAction>? definitions = null,
        Action<SceneSnapshot, IReadOnlyList<SceneAction>>? persist = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneId);
        this.isInstalled = isInstalled ?? throw new ArgumentNullException(nameof(isInstalled));
        this.persist = persist;
        caller = authorizedCaller ?? throw new ArgumentNullException(nameof(authorizedCaller));
        schema = validateControl ?? throw new ArgumentNullException(nameof(validateControl));
        this.clock = clock ?? TimeProvider.System;
        scene = new(new(sceneId, Id()), ImmutableArray<SceneControlValue>.Empty, ImmutableArray<SceneModel>.Empty);
        if (restored is not null)
        {
            if (restored.Version?.SceneId != sceneId || string.IsNullOrWhiteSpace(restored.Version.Revision)
                || Capture(new SceneActionDefinition.Preset(restored), restoring: true) is not SceneResult<SceneActionDefinition>.Succeeded result)
                throw new InvalidDataException("Invalid restored scene.");
            scene = ((SceneActionDefinition.Preset)result.Value).Snapshot;
        }
        foreach (var action in definitions ?? [])
        {
            if (action is null || string.IsNullOrWhiteSpace(action.ActionId) || string.IsNullOrWhiteSpace(action.Revision)
                || string.IsNullOrWhiteSpace(action.DisplayName) || Capture(action.Definition, restoring: true)
                    is not SceneResult<SceneActionDefinition>.Succeeded definition
                || !actions.TryAdd(action.ActionId, action with { Definition = definition.Value }))
                throw new InvalidDataException("Invalid restored action.");
        }
    }

    private static string Id() => Guid.NewGuid().ToString("N");
    private static SceneResult<T> Ok<T>(T value) => new SceneResult<T>.Succeeded(value);
    private static SceneResult<T> Fail<T>(SceneFailure error) => new SceneResult<T>.Refused(error);
    private ValueTask<SceneResult<T>> Access<T>(CancellationToken token, Func<string, SceneResult<T>> operation)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            string? owner = caller();
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(owner)) return ValueTask.FromResult(Fail<T>(SceneFailure.PolicyDenied));
            try { return ValueTask.FromResult(operation(owner)); }
            catch (IOException) { return ValueTask.FromResult(Fail<T>(SceneFailure.StorageFailure)); }
            catch (UnauthorizedAccessException) { return ValueTask.FromResult(Fail<T>(SceneFailure.StorageFailure)); }
        }
    }

    private SceneSnapshot Commit(SceneSnapshot next)
    {
        next = next with { Version = new(scene.Version.SceneId, Id()) };
        persist?.Invoke(next, actions.Values.ToImmutableArray());
        return scene = next;
    }
    private SceneModel? Model(string? id) => scene.Models.FirstOrDefault(m => m.ModelId == id);
    private bool Valid(SceneControlValue value)
    {
        if (value is not { SchemaVersion: > 0 } || string.IsNullOrWhiteSpace(value.SchemaId)
            || string.IsNullOrWhiteSpace(value.Name)) return false;
        try
        {
            return value.Value.ValueKind != System.Text.Json.JsonValueKind.Undefined && schema(value);
        }
        catch (InvalidOperationException)
        {
            // JsonElement accessors reject incompatible kinds and documents that have been disposed.
            return false;
        }
    }
    private static SceneControlValue Copy(SceneControlValue value) => value with { Value = value.Value.Clone() };
    private SceneResult<SceneSnapshot> Edit(SceneRevision expected, Func<SceneResult<SceneSnapshot>> update) =>
        scene.Version != expected ? Fail<SceneSnapshot>(SceneFailure.StaleRevision) : update();

    /// <inheritdoc/>
    public ValueTask<SceneResult<SceneSnapshot>> GetAsync(string sceneId, CancellationToken cancellationToken = default) =>
        Access(cancellationToken, _ => scene.Version.SceneId == sceneId ? Ok(scene) : Fail<SceneSnapshot>(SceneFailure.NotFound));

    /// <inheritdoc/>
    public ValueTask<SceneResult<SceneSnapshot>> ApplyAsync(SceneRevision expected, IReadOnlyList<SceneControlChange> changes,
        CancellationToken cancellationToken = default) => Access(cancellationToken, _ => Edit(expected, () => Apply(changes, cancellationToken)));

    private SceneResult<SceneSnapshot> Apply(IReadOnlyList<SceneControlChange> changes, CancellationToken token)
    {
        if (changes is null || changes.Count == 0) return Fail<SceneSnapshot>(SceneFailure.InvalidInput);
        var changed = new Dictionary<(string?, string), SceneControlValue>();
        foreach (var change in changes)
        {
            if (change is null || !Valid(change.Value)) return Fail<SceneSnapshot>(SceneFailure.InvalidInput);
            if (change.ModelId is not null && Model(change.ModelId) is null) return Fail<SceneSnapshot>(SceneFailure.NotFound);
            if (!changed.TryAdd((change.ModelId, change.Value.Name), Copy(change.Value))) return Fail<SceneSnapshot>(SceneFailure.Conflict);
        }
        IReadOnlyList<SceneControlValue> Merge(string? id, IReadOnlyList<SceneControlValue> original) =>
            original.Where(v => !changed.ContainsKey((id, v.Name))).Concat(changed.Where(p => p.Key.Item1 == id).Select(p => p.Value)).ToImmutableArray();
        var next = scene with
        {
            Controls = Merge(null, scene.Controls),
            Models = scene.Models.Select(m => m with { Controls = Merge(m.ModelId, m.Controls) }).ToImmutableArray()
        };
        token.ThrowIfCancellationRequested();
        var committed = Commit(next);
        foreach (var key in changed.Keys) ReleaseChannel(key.Item1, key.Item2);
        return Ok(committed);
    }

    /// <inheritdoc/>
    public ValueTask<SceneResult<SceneSnapshot>> ImportAsync(SceneRevision expected, SceneAssetReference asset, string displayName,
        CancellationToken cancellationToken = default) => Access(cancellationToken, _ => Edit(expected, () =>
        {
            if (!isInstalled(asset)) return Fail<SceneSnapshot>(SceneFailure.InvalidAsset);
            if (string.IsNullOrWhiteSpace(displayName)) return Fail<SceneSnapshot>(SceneFailure.InvalidInput);
            return Ok(Commit(scene with
            {
                Models = scene.Models.Append(new SceneModel(Id(), asset, displayName,
                ImmutableArray<SceneControlValue>.Empty)).ToImmutableArray()
            }));
        }));

    /// <inheritdoc/>
    public ValueTask<SceneResult<SceneSnapshot>> RenameAsync(SceneRevision expected, string modelId, string displayName,
        CancellationToken cancellationToken = default) => Access(cancellationToken, _ => Edit(expected, () =>
            string.IsNullOrWhiteSpace(displayName) ? Fail<SceneSnapshot>(SceneFailure.InvalidInput)
                : UpdateModel(modelId, m => m with { DisplayName = displayName })));

    /// <inheritdoc/>
    public ValueTask<SceneResult<SceneSnapshot>> RemoveAsync(SceneRevision expected, string modelId,
        CancellationToken cancellationToken = default) => Access(cancellationToken, _ => Edit(expected, () =>
        {
            PruneExpired();
            if (Model(modelId) is null) return Fail<SceneSnapshot>(SceneFailure.NotFound);
            if (leases.Values.Any(l => l.Receipt.Target.ModelId == modelId)
                || (running?.Status == ScenePlaybackStatus.Running && playbackModels.Contains(modelId)))
                return Fail<SceneSnapshot>(SceneFailure.Conflict);
            return UpdateModel(modelId, _ => null);
        }));

    /// <inheritdoc/>
    public ValueTask<SceneResult<SceneSnapshot>> ReloadAsync(SceneRevision expected, string modelId, SceneAssetReference asset,
        CancellationToken cancellationToken = default) => Access(cancellationToken, _ => Edit(expected, () =>
        {
            if (!isInstalled(asset)) return Fail<SceneSnapshot>(SceneFailure.InvalidAsset);
            if (Model(modelId) is not { } model) return Fail<SceneSnapshot>(SceneFailure.NotFound);
            if (model.Asset.SourceId != asset.SourceId || model.Asset.AssetId != asset.AssetId) return Fail<SceneSnapshot>(SceneFailure.InvalidAsset);
            var result = UpdateModel(modelId, m => m with { Asset = asset });
            foreach (var id in leases.Values.Where(l => l.Receipt.Target.ModelId == modelId).Select(l => l.Receipt.LeaseId).ToArray())
                leases.Remove(id);
            return result;
        }));

    private SceneResult<SceneSnapshot> UpdateModel(string id, Func<SceneModel, SceneModel?> change)
    {
        if (Model(id) is not { } model) return Fail<SceneSnapshot>(SceneFailure.NotFound);
        var replacement = change(model);
        return Ok(Commit(scene with
        {
            Models = scene.Models.Select(m => m.ModelId == id ? replacement : m)
            .OfType<SceneModel>().ToImmutableArray()
        }));
    }
}
