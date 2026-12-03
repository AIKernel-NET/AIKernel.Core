using System.Text.Json;
using AIKernel.Hosting;
using AIKernel.Kernel.Inference;

public sealed class SafeTensorProfileTests
{
    [Fact]
    public void AdmissionRejectsWrongRevisionAndUnresolvedPlacementBeforeOpeningWeights()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Path.Combine(root, "profile.json");
            string digest = new('0', 64);
            var definition = new {
                format = "aikernel-paged-snapshot-v1", modelId = "example", revision = "r1", architecture = "test",
                converterRevision = "f727eab9afb29fbf6a8a0f1aed30c369a1949bbc", outputType = "q8_0",
                assets = new Dictionary<string,string> { ["config.json"] = digest, ["tokenizer.json"] = digest, ["model.safetensors"] = digest },
                matrices = new Dictionary<string,object> { ["layer.weight"] = new { role = "proj.weight", shape = new[] { 2, 3 }, dtype = "F16" } },
                weightLocations = new Dictionary<string,object> { ["layer.weight"] = new { shard = "absent.safetensors", byteOffset = 100, byteLength = 12 } },
                checkpointSha256 = digest
            };
            File.WriteAllText(path, JsonSerializer.Serialize(definition));
            var memory = new GgufMemoryOptions { SwapDirectory = root };
            Assert.Contains("identity", Assert.Throws<InvalidDataException>(() => SafeTensorProfile.Open(path, "example", "r2", memory)).Message);
            Assert.Contains("locations", Assert.Throws<InvalidDataException>(() => SafeTensorProfile.Open(path, "example", "r1", memory)).Message);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void VerifiesImportedBytesAndKeepsTheSelectedGraphReadable()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            byte[] bytes = [1, 2, 3, 4];
            string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            string path = Path.Combine(root, "profile.json");
            string weights = Path.Combine(root, "weights.gguf");
            File.WriteAllBytes(weights, bytes);
            var receipt = new {
                format = "aikernel-paged-snapshot-v1", modelId = "example", revision = "r1", architecture = "tiny",
                converterRevision = "f727eab9afb29fbf6a8a0f1aed30c369a1949bbc", outputType = "q8_0",
                assets = new Dictionary<string,string> { ["config.json"] = digest, ["tokenizer.json"] = digest, ["data.safetensors"] = digest },
                matrices = new Dictionary<string,object> { ["source"] = new { role = "projection", shape = new[] { 2 }, dtype = "F16" } },
                weightLocations = new Dictionary<string,object> { ["source"] = new { shard = "data.safetensors", byteOffset = 80, byteLength = 4 } },
                checkpointSha256 = digest
            };
            File.WriteAllText(path, JsonSerializer.Serialize(receipt));
            var memory = new GgufMemoryOptions { SwapDirectory = root };
            var graph = new ProbeGraph();
            var graphs = new Dictionary<string, IModelRegistration<IModelSession>> { ["tiny"] = graph };
            using (var session = SafeTensorProfile.Open(path, "example", "r1", memory, architectures: graphs))
            {
                Assert.Equal("probe", session.ExecutionBackend);
                Assert.Equal(bytes, File.ReadAllBytes(graph.Path!));
                if (OperatingSystem.IsWindows())
                    Assert.Throws<IOException>(() => File.Open(weights, FileMode.Open, FileAccess.Write, FileShare.Read).Dispose());
            }
            File.WriteAllBytes(weights, [4, 3, 2, 1]);
            Assert.Contains("checksum", Assert.Throws<InvalidDataException>(() =>
                SafeTensorProfile.Open(path, "example", "r1", memory, architectures: graphs)).Message);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() => SafeTensorProfile.Open(path, "example", "r1", memory,
                architectures: graphs, cancellationToken: cancelled.Token));
            File.WriteAllText(path, "{");
            Assert.Contains("JSON", Assert.Throws<InvalidDataException>(() => SafeTensorProfile.Open(path, "example", "r1", memory)).Message);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AutomaticProfilesRejectSourceDriftAndUnderallocatedCache()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            byte[] bytes = [1, 2, 3, 4];
            string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            string path = Path.Combine(root, "profile.json");
            var assets = new[] { "config.json", "tokenizer.json", "data.safetensors" };
            foreach (var name in assets.Append("weights.gguf"))
                File.WriteAllBytes(Path.Combine(root, name), bytes);
            var profile = new
            {
                format = "aikernel-paged-snapshot-v1", modelId = "example", revision = "r1", architecture = "tiny",
                converterRevision = "f727eab9afb29fbf6a8a0f1aed30c369a1949bbc", outputType = "q8_0",
                assets = assets.ToDictionary(name => name, _ => digest),
                matrices = new Dictionary<string, object> { ["source"] = new { role = "projection", shape = new[] { 2 }, dtype = "F16" } },
                weightLocations = new Dictionary<string, object> { ["source"] = new { shard = "data.safetensors", byteOffset = 80, byteLength = 4 } },
                checkpointSha256 = digest, sourceDirectory = root, ruleVersion = "dense-safetensors-2026-12-04.1",
                allocation = new { contextTokens = 256, weightCacheBytes = 64L << 20, runtimeReserveBytes = 64L << 20 },
            };
            File.WriteAllText(path, JsonSerializer.Serialize(profile));
            var memory = new GgufMemoryOptions { SwapDirectory = root, MaximumResidentBytes = 256L << 20,
                WeightCacheBytes = 64L << 20, RuntimeReserveBytes = 64L << 20 };
            var graph = new ProbeGraph();
            var graphs = new Dictionary<string, IModelRegistration<IModelSession>> { ["tiny"] = graph };
            var cancellation = TestContext.Current.CancellationToken;

            using (var session = SafeTensorProfile.Open(path, "example", "r1", memory, architectures: graphs, cancellationToken: cancellation))
                Assert.Equal("probe", session.ExecutionBackend);

            var undersized = new GgufMemoryOptions { SwapDirectory = root, MaximumResidentBytes = 256L << 20,
                WeightCacheBytes = 1L << 20, RuntimeReserveBytes = 64L << 20 };
            Assert.Contains("available", Assert.Throws<InvalidDataException>(() =>
                SafeTensorProfile.Open(path, "example", "r1", undersized, architectures: graphs, cancellationToken: cancellation)).Message);
            File.WriteAllBytes(Path.Combine(root, "data.safetensors"), [4, 3, 2, 1]);
            Assert.Contains("Source drift for 'data.safetensors'", Assert.Throws<InvalidDataException>(() =>
                SafeTensorProfile.Open(path, "example", "r1", memory, architectures: graphs, cancellationToken: cancellation)).Message);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class ProbeGraph : IModelRegistration<IModelSession>, IModelSession
    {
        internal string? Path { get; private set; }
        public string ExecutionBackend => "probe";
        public IModelSession OpenSession(string path, int threads, int context, GgufMemoryOptions? memory, long? deviceBudgetBytes)
        {
            Path = path;
            return this;
        }
        public Task<CpuGeneration> GenerateAsync(string system, string user, int maxNewTokens, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public void Dispose() { }
    }
}
