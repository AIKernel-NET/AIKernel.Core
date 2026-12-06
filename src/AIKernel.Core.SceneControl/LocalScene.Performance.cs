using System.Collections.Immutable;
using AIKernel.Contracts.SceneControl;

namespace AIKernel.Core.SceneControl;

public partial class LocalScene
{
    private sealed record Lease(string Owner, ScenePerformanceLease Receipt, ImmutableHashSet<string> Granted, ImmutableDictionary<string, SceneControlValue> Frame);
    private readonly Dictionary<string, Lease> leases = new(StringComparer.Ordinal);
    private static bool ValidDuration(TimeSpan duration) => duration > TimeSpan.Zero && duration <= TimeSpan.FromHours(1);

    private void PruneExpired()
    {
        var now = clock.GetUtcNow();
        foreach (var id in leases.Values.Where(l => l.Receipt.ExpiresAt <= now).Select(l => l.Receipt.LeaseId).ToArray())
            leases.Remove(id);
    }

    private void ReleaseChannel(string? modelId, string channel)
    {
        foreach (var lease in leases.Values.Where(l => l.Receipt.Target.ModelId == modelId && l.Receipt.Channels.Contains(channel)).ToArray())
        {
            var remaining = lease.Receipt.Channels.Where(c => c != channel).ToImmutableArray();
            if (remaining.IsEmpty) leases.Remove(lease.Receipt.LeaseId);
            else leases[lease.Receipt.LeaseId] = lease with { Frame = lease.Frame.Remove(channel), Receipt = lease.Receipt with { Channels = remaining } };
        }
    }

    /// <summary>Read transient values as observed by an authorized renderer; never writes the stored scene.</summary>
    /// <inheritdoc/>
    public ValueTask<SceneResult<IReadOnlyList<SceneControlValue>>> ReadFrameAsync(string modelId, CancellationToken token = default) =>
        Access<IReadOnlyList<SceneControlValue>>(token, _ =>
        {
            PruneExpired();
            if (Model(modelId) is null) return Fail<IReadOnlyList<SceneControlValue>>(SceneFailure.NotFound);
            return Ok<IReadOnlyList<SceneControlValue>>(leases.Values.Where(l => l.Receipt.Target.ModelId == modelId)
                .SelectMany(l => l.Frame.Values).OrderBy(v => v.Name, StringComparer.Ordinal).ToImmutableArray());
        });

    /// <inheritdoc/>
    public ValueTask<SceneResult<ScenePerformanceLease>> BeginAsync(ScenePerformanceTarget target, IReadOnlyList<string> channels,
        IReadOnlyList<SceneControlValue> values, TimeSpan duration, CancellationToken cancellationToken = default) =>
        Access(cancellationToken, owner =>
        {
            PruneExpired();
            if (target is null || scene.Version.SceneId != target.SceneId || Model(target.ModelId) is not { } model)
                return Fail<ScenePerformanceLease>(SceneFailure.NotFound);
            if (target.Asset != model.Asset) return Fail<ScenePerformanceLease>(SceneFailure.StaleRevision);
            if (!ValidDuration(duration) || channels is null || channels.Count == 0 || channels.Any(string.IsNullOrWhiteSpace)
                || channels.Distinct(StringComparer.Ordinal).Count() != channels.Count) return Fail<ScenePerformanceLease>(SceneFailure.InvalidInput);
            if (leases.Values.Any(l => l.Receipt.Target == target && l.Receipt.Channels.Intersect(channels).Any()))
                return Fail<ScenePerformanceLease>(SceneFailure.Conflict);
            var receipt = new ScenePerformanceLease(Id(), target, channels.ToImmutableArray(), clock.GetUtcNow() + duration);
            return SetFrame(new(owner, receipt, receipt.Channels.ToImmutableHashSet(StringComparer.Ordinal), ImmutableDictionary<string, SceneControlValue>.Empty), values, cancellationToken);
        });

    private SceneResult<ScenePerformanceLease> SetFrame(Lease lease, IReadOnlyList<SceneControlValue> values, CancellationToken token)
    {
        if (values is null || values.Any(v => !Valid(v) || !lease.Granted.Contains(v.Name))
            || values.Select(v => v.Name).Distinct(StringComparer.Ordinal).Count() != values.Count)
            return Fail<ScenePerformanceLease>(SceneFailure.InvalidInput);
        if (values.Any(v => !lease.Receipt.Channels.Contains(v.Name)))
            return Fail<ScenePerformanceLease>(SceneFailure.Conflict);
        token.ThrowIfCancellationRequested();
        leases[lease.Receipt.LeaseId] = lease with
        {
            Frame = lease.Frame.SetItems(values.Select(v =>
            KeyValuePair.Create(v.Name, Copy(v))))
        };
        return Ok(lease.Receipt);
    }

    private SceneResult<ScenePerformanceLease> WithLease(string owner, string id, Func<Lease, SceneResult<ScenePerformanceLease>> action)
    {
        PruneExpired();
        if (id is null || !leases.TryGetValue(id, out var lease)) return Fail<ScenePerformanceLease>(SceneFailure.LeaseExpired);
        return lease.Owner == owner ? action(lease) : Fail<ScenePerformanceLease>(SceneFailure.PolicyDenied);
    }

    /// <inheritdoc/>
    public ValueTask<SceneResult<ScenePerformanceLease>> ApplyAsync(string leaseId, IReadOnlyList<SceneControlValue> values,
        CancellationToken cancellationToken = default) => Access(cancellationToken, owner => WithLease(owner, leaseId, l => SetFrame(l, values, cancellationToken)));

    /// <inheritdoc/>
    public ValueTask<SceneResult<ScenePerformanceLease>> RenewAsync(string leaseId, TimeSpan duration,
        CancellationToken cancellationToken = default) => Access(cancellationToken, owner => WithLease(owner, leaseId, l =>
        {
            if (!ValidDuration(duration)) return Fail<ScenePerformanceLease>(SceneFailure.InvalidInput);
            var receipt = l.Receipt with { ExpiresAt = clock.GetUtcNow() + duration };
            leases[leaseId] = l with { Receipt = receipt };
            return Ok(receipt);
        }));

    /// <inheritdoc/>
    public ValueTask<SceneResult<ScenePerformanceLease>> ReleaseAsync(string leaseId, CancellationToken cancellationToken = default) =>
        Access(cancellationToken, owner => WithLease(owner, leaseId, l => { leases.Remove(leaseId); return Ok(l.Receipt); }));
}
