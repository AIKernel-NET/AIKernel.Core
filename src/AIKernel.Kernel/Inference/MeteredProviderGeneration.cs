using System.Diagnostics;
using AIKernel.Core.Execution;

namespace AIKernel.Kernel.Inference;

internal static class MeteredProviderGeneration
{
    internal static async Task<CpuGeneration> GenerateForProviderAsync(this DenseModelSession model,
        string provider, string system, string prompt, int limit, CancellationToken token)
    {
        var started = DateTimeOffset.UtcNow;
        long timestamp = Stopwatch.GetTimestamp();
        CpuGeneration? result = null;
        string outcome = "failed";
        try
        {
            result = await model.GenerateAsync(system, prompt, limit, token).ConfigureAwait(false);
            outcome = "returned";
            return result;
        }
        catch (OperationCanceledException)
        {
            outcome = "canceled";
            throw;
        }
        finally
        {
            DispatchUsageJournal.Record(started, timestamp, provider, model.RegisteredModelId,
                result?.InputTokens, result?.OutputTokens, "model-tokenizer", outcome);
        }
    }
}
