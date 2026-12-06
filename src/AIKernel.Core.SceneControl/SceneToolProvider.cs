using System.Collections.Frozen;
using System.Text.Json;
using AIKernel.Abstractions.Hosting;
using AIKernel.Dtos.Hosting;

namespace AIKernel.Core.SceneControl;

/// <summary>One declared tool and its scene owner's implementation. Caller identity originates at the transport.</summary>
public sealed record SceneToolBinding(McpOperation Operation,
    Func<JsonElement, RequestIdentity, CancellationToken, ValueTask<JsonElement>> Invoke);

/// <summary>Publishes bound scene operations to HTTP/MCP hosts without taking ownership of product state or credentials.</summary>
public sealed class SceneToolProvider : IMcpToolProvider
{
    private readonly FrozenDictionary<string, SceneToolBinding> bindings;

    /// <summary>Constructs a closed table of operations; operation and discovery IDs must be unique.</summary>
    public SceneToolProvider(IEnumerable<SceneToolBinding> operations)
    {
        var items = operations.ToArray();
        if (items.Any(x => x?.Invoke is null || x.Operation is null || string.IsNullOrWhiteSpace(x.Operation.OperationId)
            || string.IsNullOrWhiteSpace(x.Operation.Name) || string.IsNullOrWhiteSpace(x.Operation.Scope)
            || x.Operation.InputSchema.ValueKind != JsonValueKind.Object)
            || items.DistinctBy(x => x.Operation.Name, StringComparer.Ordinal).Count() != items.Length)
            throw new ArgumentException("Invalid scene operation binding.", nameof(operations));
        bindings = items.ToFrozenDictionary(x => x.Operation.OperationId,
            x => x with { Operation = x.Operation with { InputSchema = x.Operation.InputSchema.Clone() } }, StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    public IEnumerable<McpOperation> Tools => bindings.Values.Select(x => x.Operation).OrderBy(x => x.Name, StringComparer.Ordinal);

    /// <inheritdoc/>
    public ValueTask<JsonElement> CallAsync(string operationId, JsonElement input, RequestIdentity caller, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!bindings.TryGetValue(operationId, out var binding)) throw new KeyNotFoundException("Unknown scene operation.");
        if (string.IsNullOrWhiteSpace(caller?.CredentialId) || caller.Scopes is null || !caller.Scopes.Contains(binding.Operation.Scope))
            throw new UnauthorizedAccessException("The authenticated caller lacks the required scene scope.");
        if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected JSON object arguments.", nameof(input));
        return binding.Invoke(input, caller, cancellationToken);
    }
}
