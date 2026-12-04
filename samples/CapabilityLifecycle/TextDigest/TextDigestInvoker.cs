using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using AIKernel.Abstractions.Capabilities;
using AIKernel.Dtos.Capabilities;

namespace Samples.Capabilities;

/// <summary>Computes the SHA-256 of UTF-8 text through the existing invoker boundary.</summary>
public sealed class TextDigestInvoker : ICapabilityModuleInvoker
{
    /// <inheritdoc/>
    public ValueTask<CapabilityInvocationResult> InvokeAsync(CapabilityInvocationRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hash = request.Operation == "text.sha256" && request.Arguments.TryGetValue("text", out var value)
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value))) : null;
        return ValueTask.FromResult(new CapabilityInvocationResult(request.InvocationId, request.CapabilityId, hash is not null,
            hash, hash is null ? "INVALID_REQUEST" : null, null, request.ReplayLogHash, ImmutableDictionary<string, string>.Empty));
    }
}
