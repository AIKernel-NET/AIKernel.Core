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
}
