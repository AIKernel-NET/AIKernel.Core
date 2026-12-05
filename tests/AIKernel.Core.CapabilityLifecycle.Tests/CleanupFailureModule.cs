using AIKernel.Abstractions.Capabilities;
using AIKernel.Dtos.Capabilities;

namespace AIKernel.Core.CapabilityLifecycle.Tests;

public abstract class CleanupResultModule : ICapabilityModuleInvoker
{
    protected Dictionary<string, string> Metadata { get; } = new() { ["module"] = "captured" };

    public ValueTask<CapabilityInvocationResult> InvokeAsync(CapabilityInvocationRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new CapabilityInvocationResult(request.InvocationId, request.CapabilityId,
            true, "complete", null, null, request.ReplayLogHash, Metadata));

    protected void FailCleanup()
    {
        Metadata.Clear();
        throw new IOException("Controlled cleanup failure.");
    }
}

public sealed class CleanupFailureModule : CleanupResultModule, IDisposable
{
    public void Dispose() => FailCleanup();
}

public sealed class AsyncCleanupFailureModule : CleanupResultModule, IAsyncDisposable
{
    public ValueTask DisposeAsync()
    {
        FailCleanup();
        return ValueTask.CompletedTask;
    }
}
