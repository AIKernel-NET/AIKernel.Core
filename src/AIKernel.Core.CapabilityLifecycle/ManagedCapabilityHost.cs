using System.Collections.Immutable;
using AIKernel.Abstractions.Capabilities;
using AIKernel.Contracts.CapabilityLifecycle;
using AIKernel.Dtos.Capabilities;

namespace AIKernel.Core.Capabilities;

/// <summary>Process-local lifecycle and invocation boundary for explicitly approved managed capabilities.</summary>
/// <remarks>Mount and lifecycle administration must only be exposed to authorized operators. Supply invocation
/// authorization against the host's authenticated caller context; the request metadata is untrusted.</remarks>
public sealed class ManagedCapabilityHost : ICapabilityLifecycle, ICapabilityModuleInvoker
{
    private sealed class Entry(RegisteredCapability registered, MountedCapabilityPackage package)
    {
        internal readonly RegisteredCapability Registered = registered;
        internal readonly MountedCapabilityPackage Package = package;
        internal VerifiedCapability? Verified;
        internal ActiveCapability? Active;
        internal ManagedCapabilityBinding? Binding;
        internal CapabilityLifecycleState Snapshot() => new(Registered, Verified, Active);
    }

    private readonly object gate = new();
    private readonly Dictionary<string, MountedCapabilityPackage> mounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Func<CapabilityModuleDescriptor, CapabilityInvocationRequest, bool> authorize;
    private readonly TimeProvider clock;
    private readonly string policyRevision;
    private readonly ImmutableHashSet<string> permitted;

    /// <summary>Creates a host with an immutable grant set and policy revision, and a per-call authorization check.</summary>
    public ManagedCapabilityHost(string policyRevision, IEnumerable<string> permittedPermissions,
        Func<CapabilityModuleDescriptor, CapabilityInvocationRequest, bool> authorize, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyRevision);
        this.policyRevision = policyRevision;
        permitted = permittedPermissions.ToImmutableHashSet(StringComparer.Ordinal);
        this.authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Attaches a trusted snapshot. A mount ID can only identify one live snapshot.</summary>
    public bool TryAttach(MountedCapabilityPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        lock (gate) return mounts.TryAdd(package.Receipt.MountId, package);
    }

    /// <summary>Refuses detach while an active binding pins the package. Invalidates registrations for a detached mount.</summary>
    public bool TryDetach(string mountId)
    {
        lock (gate)
        {
            if (!mounts.TryGetValue(mountId, out var package)) return false;
            var affected = entries.Values.Where(e => ReferenceEquals(e.Package, package)).ToArray();
            if (affected.Any(e => e.Binding is not null)) return false;
            foreach (var entry in affected) entries.Remove(entry.Registered.RegistrationId);
            return mounts.Remove(mountId);
        }
    }

    private ValueTask<CapabilityLifecycleResult<T>> Change<T>(
        CancellationToken token, Func<CapabilityLifecycleResult<T>> transition)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(transition());
        }
    }

    private static CapabilityLifecycleResult<T> Ok<T>(T value) => new CapabilityLifecycleResult<T>.Succeeded(value);
    private static CapabilityLifecycleResult<T> Denied<T>(CapabilityLifecycleError error) => new CapabilityLifecycleResult<T>.Refused(error);
    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <inheritdoc/>
    public ValueTask<CapabilityLifecycleResult<RegisteredCapability>> RegisterAsync(
        CapabilityRegistration declaration, CancellationToken cancellationToken = default) => Change<RegisteredCapability>(cancellationToken, () =>
    {
        if (declaration?.Mount?.MountId is not { } mountId || declaration.Descriptor?.CapabilityId is null)
            return Denied<RegisteredCapability>(CapabilityLifecycleError.InvalidDeclaration);
        if (!mounts.TryGetValue(mountId, out var package))
            return Denied<RegisteredCapability>(CapabilityLifecycleError.MountUnavailable);
        var approved = package.Match(declaration);
        if (approved is null) return Denied<RegisteredCapability>(CapabilityLifecycleError.PolicyDenied);
        if (entries.Values.Any(e => e.Registered.Declaration.Descriptor.CapabilityId == approved.Descriptor.CapabilityId))
            return Denied<RegisteredCapability>(CapabilityLifecycleError.Conflict);
        cancellationToken.ThrowIfCancellationRequested();
        var receipt = new RegisteredCapability(NewId(), approved);
        entries.Add(receipt.RegistrationId, new Entry(receipt, package));
        return Ok(receipt);
    });

    private CapabilityLifecycleError? Check(Entry entry)
    {
        var declaration = entry.Registered.Declaration;
        if (!permitted.IsSupersetOf(declaration.Descriptor.RequiredPermissions)) return CapabilityLifecycleError.PolicyDenied;
        return entry.Package.Verify(declaration);
    }

    /// <inheritdoc/>
    public ValueTask<CapabilityLifecycleResult<VerifiedCapability>> VerifyAsync(
        string registrationId, CancellationToken cancellationToken = default) => Change<VerifiedCapability>(cancellationToken, () =>
    {
        if (registrationId is null || !entries.TryGetValue(registrationId, out var entry))
            return Denied<VerifiedCapability>(CapabilityLifecycleError.NotFound);
        if (entry.Active is not null) return Denied<VerifiedCapability>(CapabilityLifecycleError.InUse);
        if (Check(entry) is { } error) return Denied<VerifiedCapability>(error);
        var d = entry.Registered.Declaration;
        cancellationToken.ThrowIfCancellationRequested();
        entry.Verified = new VerifiedCapability
        {
            VerificationId = NewId(),
            Registration = entry.Registered,
            RomSha256 = d.RomSha256,
            ImplementationSha256 = d.ImplementationSha256,
            PolicyRevision = policyRevision,
            VerifiedAt = clock.GetUtcNow()
        };
        return Ok(entry.Verified);
    });

    /// <inheritdoc/>
    public ValueTask<CapabilityLifecycleResult<ActiveCapability>> ActivateAsync(
        string verificationId, CancellationToken cancellationToken = default) => Change<ActiveCapability>(cancellationToken, () =>
    {
        var entry = entries.Values.SingleOrDefault(e => e.Verified is { } v && v.VerificationId == verificationId);
        if (entry?.Verified is not { } verification) return Denied<ActiveCapability>(CapabilityLifecycleError.VerificationExpired);
        if (entry.Active is not null) return Denied<ActiveCapability>(CapabilityLifecycleError.Conflict);
        if (Check(entry) is { } error) return Denied<ActiveCapability>(error);
        var declaration = entry.Registered.Declaration;
        using var image = entry.Package.OpenImage(declaration);
        var receipt = new ActiveCapability(NewId(), verification, clock.GetUtcNow());
        var binding = ManagedCapabilityBinding.Open(image, declaration.Descriptor.EntryPoint!);
        if (binding is null) return Denied<ActiveCapability>(CapabilityLifecycleError.Unsupported);
        if (cancellationToken.IsCancellationRequested)
        {
            binding.Unload();
            cancellationToken.ThrowIfCancellationRequested();
        }
        entry.Binding = binding;
        entry.Active = receipt;
        return Ok(receipt);
    });

    /// <inheritdoc/>
    public ValueTask<CapabilityLifecycleResult<CapabilityLifecycleState>> DeactivateAsync(
        string activationId, CancellationToken cancellationToken = default) => Change<CapabilityLifecycleState>(cancellationToken, () =>
    {
        var entry = entries.Values.SingleOrDefault(e => e.Active is { } a && a.ActivationId == activationId);
        if (entry?.Binding is not { } binding) return Denied<CapabilityLifecycleState>(CapabilityLifecycleError.NotFound);
        binding.Draining = true;
        if (binding.Calls != 0) return Denied<CapabilityLifecycleState>(CapabilityLifecycleError.InUse);
        binding.Unload();
        entry.Active = null;
        entry.Binding = null;
        entry.Verified = null;
        return Ok(entry.Snapshot());
    });

    /// <inheritdoc/>
    public ValueTask<CapabilityLifecycleResult<RegisteredCapability>> UnregisterAsync(
        string registrationId, CancellationToken cancellationToken = default) => Change<RegisteredCapability>(cancellationToken, () =>
    {
        if (registrationId is null || !entries.TryGetValue(registrationId, out var entry))
            return Denied<RegisteredCapability>(CapabilityLifecycleError.NotFound);
        if (entry.Binding is not null) return Denied<RegisteredCapability>(CapabilityLifecycleError.InUse);
        entries.Remove(registrationId);
        return Ok(entry.Registered);
    });

    /// <inheritdoc/>
    public ValueTask<CapabilityLifecycleResult<IReadOnlyList<CapabilityLifecycleState>>> ListAsync(
        CancellationToken cancellationToken = default) => Change<IReadOnlyList<CapabilityLifecycleState>>(cancellationToken, () =>
            Ok<IReadOnlyList<CapabilityLifecycleState>>(entries.Values.OrderBy(e => e.Registered.Declaration.Descriptor.CapabilityId,
                StringComparer.Ordinal).Select(e => e.Snapshot()).ToArray()));

    /// <inheritdoc/>
    public async ValueTask<CapabilityInvocationResult> InvokeAsync(CapabilityInvocationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.InvocationId) || request.Arguments is null || request.Metadata is null)
            return Failure(request, "INVALID_REQUEST");
        request = request with
        {
            Arguments = request.Arguments.ToImmutableDictionary(StringComparer.Ordinal),
            Metadata = request.Metadata.ToImmutableDictionary(StringComparer.Ordinal)
        };
        ManagedCapabilityBinding binding;
        CapabilityModuleDescriptor descriptor;
        lock (gate)
        {
            var entry = entries.Values.SingleOrDefault(e => e.Registered.Declaration.Descriptor.CapabilityId == request.CapabilityId);
            if (entry?.Binding is not { Draining: false } active) return Failure(request, "CAPABILITY_INACTIVE");
            descriptor = entry.Registered.Declaration.Descriptor;
            if (!descriptor.ProvidedOperations.Contains(request.Operation, StringComparer.Ordinal))
                return Failure(request, "OPERATION_UNAVAILABLE");
            binding = active;
            binding.Calls++;
        }
        try
        {
            if (!authorize(descriptor, request)) return Failure(request, "POLICY_DENIED");
            cancellationToken.ThrowIfCancellationRequested();
            var invoker = binding.CreateInvoker();
            CapabilityInvocationResult result;
            bool cleanupFailed = false;
            try
            {
                var output = await invoker.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
                result = output?.InvocationId == request.InvocationId && output.CapabilityId == request.CapabilityId
                    ? output with { Metadata = output.Metadata?.ToImmutableDictionary(StringComparer.Ordinal)
                        ?? ImmutableDictionary<string, string>.Empty }
                    : Failure(request, "INVALID_MODULE_RESULT");
            }
            finally
            {
                try
                {
                    if (invoker is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    else if (invoker is IDisposable disposable) disposable.Dispose();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { cleanupFailed = true; }
            }
            if (cleanupFailed)
            {
                // A completed operation may have side effects; never turn cleanup into a retryable invocation failure.
                result = result with { Metadata = result.Metadata.ToImmutableDictionary(StringComparer.Ordinal)
                    .SetItem("host.cleanup_failed", "true") };
            }
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Failure(request, "CAPABILITY_EXECUTION_FAILED"); }
        finally { lock (gate) binding.Calls--; }
    }

    private static CapabilityInvocationResult Failure(CapabilityInvocationRequest request, string code) =>
        new(request.InvocationId, request.CapabilityId, false, null, code, code, request.ReplayLogHash,
            ImmutableDictionary<string, string>.Empty.Add("fail_closed", "true"));
}
