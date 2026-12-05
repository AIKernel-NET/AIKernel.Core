using AIKernel.Abstractions.Capabilities;
using AIKernel.Dtos.Capabilities;

namespace AIKernel.Core.CapabilityLifecycle.Tests;

public sealed class CleanupFailureModule : ICapabilityModuleInvoker, IDisposable
{
    public ValueTask<CapabilityInvocationResult> InvokeAsync(CapabilityInvocationRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new CapabilityInvocationResult(request.InvocationId, request.CapabilityId,
            true, "complete", null, null, request.ReplayLogHash, new Dictionary<string, string>()));

    public void Dispose() => throw new IOException("Controlled cleanup failure.");
}
