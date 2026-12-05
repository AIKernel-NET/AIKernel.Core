using System.Diagnostics;
using AIKernel.Dtos.Execution;

namespace AIKernel.Core.Execution;

internal sealed class ProviderDispatchUsage : IDisposable
{
    private ModelPromptCapability? capability;
    private long timestamp;
    private DateTimeOffset started;
    private int input;
    internal string Outcome { get; set; } = "failed";
    internal int? OutputTokens { get; set; }

    internal void Begin(ModelPromptCapability model, int estimatedInput)
    {
        capability = model;
        input = estimatedInput;
        started = DateTimeOffset.UtcNow;
        timestamp = Stopwatch.GetTimestamp();
    }

    public void Dispose()
    {
        if (capability is { } model)
            DispatchUsageJournal.Record(started, timestamp, model.ProviderId, model.ModelId, input, OutputTokens,
                "prompt-estimate/output-tokenizer", Outcome);
    }
}
