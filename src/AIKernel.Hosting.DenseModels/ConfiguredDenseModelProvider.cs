using System.Collections.Immutable;
using System.Reflection;
using AIKernel.Abstractions.Models;
using AIKernel.Abstractions.Providers;
using AIKernel.Dtos.Core;
using AIKernel.Dtos.Routing;
using AIKernel.Kernel.Inference;

namespace AIKernel.Hosting;

internal sealed class ConfiguredDenseModelProvider(DenseModelSource source, Func<DenseModelSession> getSession) : IModelProvider
{
    private static readonly IProviderCapabilities Capabilities = new TextCapabilities();

    public string ProviderId => DenseModelHostingExtensions.GetProviderId(source.ModelId);
    public string Name => source.ModelId;
    public string Version => typeof(ConfiguredDenseModelProvider).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version;
    public IProviderCapabilities GetCapabilities() => Capabilities;
    public Task InitializeAsync() => Task.CompletedTask;
    public Task ShutdownAsync() => Task.CompletedTask;

    public Task<bool> IsAvailableAsync()
    {
        _ = getSession();
        return Task.FromResult(true);
    }

    public async Task<ProviderHealthStatus> GetHealthAsync() =>
        new(await IsAvailableAsync().ConfigureAwait(false), "Verified local model session", DateTime.UtcNow, 0);

    public Task<string> GenerateAsync(IReadOnlyList<IModelMessage> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Any(message => message.Role is not ("system" or "user")) ||
            messages.Count(message => message.Role == "user") != 1)
            throw new NotSupportedException("Configured dense inference supports system instructions and one user message.");

        var system = string.Join('\n', messages.Where(message => message.Role == "system").Select(message => message.Content));
        var user = messages.Single(message => message.Role == "user").Content;
        return AnswerAsync(user, system, cancellationToken);
    }

    public Task StreamGenerateAsync(IReadOnlyList<IModelMessage> messages, Func<string, Task> onChunk,
        CancellationToken cancellationToken = default) => throw new NotSupportedException("Configured dense inference returns a single completed reply.");

    public async Task<string> AnswerAsync(string question, string? context = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return (await getSession().GenerateAsync(context ?? string.Empty, question, source.MaxOutputTokens,
            cancellationToken).ConfigureAwait(false)).Text;
    }

    private sealed class TextCapabilities : IProviderCapabilities
    {
        public IReadOnlyList<string> SupportedOperations { get; } = ImmutableArray.Create("chat.local");
        public IReadOnlyList<string> SupportedDataTypes { get; } = ImmutableArray.Create("text");
        public int MaxConcurrentConnections => 1;
        public RateLimitInfo? RateLimit => null;
        public ModelCapacityVector Vector => new();
        public IDictionary<string, float>? GetDynamicCapacities(IExecutionConstraints constraints) => null;
        public ICapabilityProfile? GetCapabilityProfile() => null;
        public bool SupportsOperation(string operation) => SupportedOperations.Contains(operation, StringComparer.OrdinalIgnoreCase);
        public bool SupportsDataType(string dataType) => SupportedDataTypes.Contains(dataType, StringComparer.OrdinalIgnoreCase);
        public bool SupportsQuantization(string quantizationLevel) => false;
        public bool SupportsQueryAugmentation => false;
        public bool SupportsQueryDecomposition => false;
        public bool SupportsQueryRouting => false;
        public int MaxQueryParts => 0;
        public IReadOnlyList<string> SupportedQueryProcessingOperations => [];
        public bool SupportsQueryProcessingOperation(string operation) => false;
        public bool SupportsEmbedding => false;
        public int? EmbeddingDimensions => null;
        public IReadOnlyList<string> SupportedEmbeddingModels => [];
    }
}
