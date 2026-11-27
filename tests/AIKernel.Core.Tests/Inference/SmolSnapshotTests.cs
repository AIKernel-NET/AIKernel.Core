using System.Runtime.InteropServices;
using System.Text.Json;
using AIKernel.Kernel.Inference;

namespace AIKernel.Core.Tests.Inference;

public sealed class SmolSnapshotTests
{
    public static bool HasReference => File.Exists(Path.Combine(
        Environment.GetEnvironmentVariable("AIKERNEL_TEST_SMOL_REFERENCE") ?? "", "reference.json"))
        && Directory.Exists(Environment.GetEnvironmentVariable("AIKERNEL_TEST_SMOL_SNAPSHOT"));

    [Fact(SkipUnless = nameof(HasReference), Skip = "Requires the pinned SmolLM2 snapshot and Transformers reference files.")]
    public async Task RegisteredSnapshotMatchesTokenizerGreedySequenceAndFullVocabulary()
    {
        var stop = TestContext.Current.CancellationToken;
        var directory = Environment.GetEnvironmentVariable("AIKERNEL_TEST_SMOL_REFERENCE")!;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "reference.json")));
        var samples = doc.RootElement.GetProperty("samples");
        using var lease = MountedDense.Register(Environment.GetEnvironmentVariable("AIKERNEL_TEST_SMOL_SNAPSHOT")!, stop);
        using var session = MountedDense.Open(lease, 4, 256, null, deviceBudget: 0);
        var tokenizer = session.file.Tokenizer;
        foreach (var test in samples.GetProperty("tokenizer").EnumerateArray())
            Assert.Equal(Ids(test, "ids"), tokenizer.Encode(test.GetProperty("text").GetString()!));

        foreach (string language in new[] { "en", "ja" })
        {
            var test = samples.GetProperty(language);
            var system = test.GetProperty("system").GetString()!;
            var user = test.GetProperty("user").GetString()!;
            Assert.Equal(Ids(test, "prompt"), tokenizer.Chat(system, user));
            var normal = await session.GenerateAsync(system, user, 16, stop);
            Assert.Equal(test.GetProperty("text").GetString(), normal.Text);
            var ids = Ids(test, "generated");
            int position = 0;
            session.LogitsObserver = scores =>
            {
                Assert.Equal(ids[position], Array.IndexOf(scores, scores.Max()));
                CheckScores(Path.Combine(directory, $"{language}-{position:D2}.f32"), scores);
                position++;
            };
            try { await session.GenerateBenchmarkAsync(system, user, ids.Length, stop); }
            finally { session.LogitsObserver = null; }
            Assert.Equal(ids.Length, position);
        }
    }

    private static int[] Ids(JsonElement item, string name) => item.GetProperty(name)
        .EnumerateArray().Select(x => x.GetInt32()).ToArray();

    private static void CheckScores(string path, float[] actual)
    {
        var expected = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(path).AsSpan());
        Assert.Equal(expected.Length, actual.Length);
        double peak = 0, squares = 0;
        for (int i = 0; i < actual.Length; i++)
        {
            double delta = (double)actual[i] - expected[i];
            peak = Math.Max(peak, Math.Abs(delta));
            squares += delta * delta;
        }
        Assert.InRange(peak, 0, 1e-3);
        Assert.InRange(Math.Sqrt(squares / actual.Length), 0, 1e-4);
    }
}
