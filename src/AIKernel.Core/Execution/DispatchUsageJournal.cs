using System.Diagnostics;
using System.Text.Json;

namespace AIKernel.Core.Execution;

// Private storage format. Null token counts and identities mean that the host could not observe them.
internal sealed record DispatchUsageEntry(DateTimeOffset StartedUtc, double ElapsedMilliseconds,
    string ProviderId, string? ModelId, string DispatchNode, string? Application, string? Tenant,
    int? InputTokens, int? OutputTokens, int? CachedTokens, int? ReasoningTokens, string CountSource, string Outcome);

internal static class DispatchUsageJournal
{
    private static long failures;
    internal static long Failures => Interlocked.Read(ref failures);

    internal static void Record(DateTimeOffset started, long timestamp, string provider, string? model,
        int? input, int? output, string source, string outcome, string? directory = null)
    {
        try
        {
            var activity = Activity.Current;
            var entry = new DispatchUsageEntry(started, Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds,
                provider, model, Environment.MachineName, activity?.GetTagItem("aikernel.application.id") as string,
                activity?.GetTagItem("aikernel.tenant.id") as string, input, output, null, null, source, outcome);
            var root = directory ?? Environment.GetEnvironmentVariable("AIKERNEL_USAGE_DIRECTORY")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIKernel", "usage");
            Append(root, entry);
        }
        catch (Exception)
        {
            // Even a failing custom TraceListener must not replace a provider result or cancellation.
            Interlocked.Increment(ref failures);
            try { Trace.TraceWarning("AIKernel could not append a dispatch usage record."); }
            catch (Exception) { }
        }
    }

    private static void Append(string root, DispatchUsageEntry entry)
    {
        if (!Path.IsPathFullyQualified(root)) throw new IOException("A private absolute directory is required.");
        var day = Path.Combine(root, entry.StartedUtc.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(day);
        else Directory.CreateDirectory(day, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var name = Path.Combine(day, Guid.NewGuid().ToString("N"));
        var temporary = name + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(temporary, options);
        try
        {
            using (stream)
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("startedUtc", entry.StartedUtc);
                writer.WriteNumber("elapsedMs", entry.ElapsedMilliseconds);
                writer.WriteString("provider", entry.ProviderId);
                writer.WriteString("model", entry.ModelId);
                writer.WriteString("dispatchNode", entry.DispatchNode);
                writer.WriteString("application", entry.Application);
                writer.WriteString("tenant", entry.Tenant);
                WriteCount(writer, "inputTokens", entry.InputTokens);
                WriteCount(writer, "outputTokens", entry.OutputTokens);
                WriteCount(writer, "cachedTokens", entry.CachedTokens);
                WriteCount(writer, "reasoningTokens", entry.ReasoningTokens);
                writer.WriteString("countSource", entry.CountSource);
                writer.WriteString("outcome", entry.Outcome);
                writer.WriteEndObject();
            }
            File.Move(temporary, name + ".json");
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private static void WriteCount(Utf8JsonWriter writer, string key, int? count)
    {
        if (count is int known) writer.WriteNumber(key, known);
        else writer.WriteNull(key);
    }
}
