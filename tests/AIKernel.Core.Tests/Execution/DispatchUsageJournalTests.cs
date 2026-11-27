using System.Diagnostics;
using System.Text.Json;
using AIKernel.Core.Execution;

namespace AIKernel.Core.Tests.Execution;

public sealed class DispatchUsageJournalTests
{
    [Fact]
    public void ConcurrentRecordsPreserveCountsAndAttributionWithoutPayload()
    {
        using var directory = new ScratchDirectory();
        var now = DateTimeOffset.UtcNow;
        using var activity = new Activity("test").Start();
        activity.SetTag("aikernel.application.id", "app");
        activity.SetTag("aikernel.tenant.id", "tenant");
        activity.SetTag("unrelated", "DO-NOT-RECORD");
        Parallel.For(0, 8, i => DispatchUsageJournal.Record(now, Stopwatch.GetTimestamp(), "p", "m",
            i, null, "estimated", "canceled", directory.Path));
        var files = Directory.GetFiles(directory.Path, "*.json", SearchOption.AllDirectories);
        Assert.Equal(8, files.Length);
        var inputs = new SortedSet<int>();
        foreach (var file in files)
        {
            var json = File.ReadAllText(file);
            Assert.DoesNotContain("DO-NOT-RECORD", json);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal("app", root.GetProperty("application").GetString());
            Assert.Equal("tenant", root.GetProperty("tenant").GetString());
            Assert.Equal("p", root.GetProperty("provider").GetString());
            Assert.Equal("m", root.GetProperty("model").GetString());
            Assert.Equal("canceled", root.GetProperty("outcome").GetString());
            Assert.True(root.GetProperty("elapsedMs").GetDouble() >= 0);
            foreach (var key in new[] { "outputTokens", "cachedTokens", "reasoningTokens" })
                Assert.Equal(JsonValueKind.Null, root.GetProperty(key).ValueKind);
            inputs.Add(root.GetProperty("inputTokens").GetInt32());
        }
        Assert.Equal(Enumerable.Range(0, 8), inputs);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp", SearchOption.AllDirectories));
    }

    private sealed class ScratchDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    [Fact]
    public void StorageFailureIsCountedAndDoesNotEscape()
    {
        var before = DispatchUsageJournal.Failures;
        DispatchUsageJournal.Record(DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), "p", null,
            null, null, "unreported", "failed", "relative-path");
        Assert.True(DispatchUsageJournal.Failures > before);
    }
}
