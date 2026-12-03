using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIKernel.Kernel.Inference;

namespace AIKernel.Hosting;

/// <summary>Opens a local SafeTensors import with an explicit model identity and a paged Kernel graph.</summary>
public static class SafeTensorProfile
{
    private sealed record Matrix(string Role, int[] Shape, string Dtype);
    private sealed record Location(string Shard, long ByteOffset, long ByteLength);
    private sealed record Receipt(string Format, string ModelId, string Revision, string Architecture,
        string ConverterRevision, string OutputType, Dictionary<string, string> Assets, string CheckpointSha256,
        Dictionary<string, Matrix> Matrices, Dictionary<string, Location> WeightLocations);

    /// <summary>Verifies the imported bytes before dispatching to a built-in or host-supplied architecture.</summary>
    public static IModelSession Open(string profilePath, string modelId, string revision, GgufMemoryOptions memory,
        int threads = 4, int context = 256, IReadOnlyDictionary<string, IModelRegistration<IModelSession>>? architectures = null)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        string path = Path.GetFullPath(profilePath);
        using var profile = File.OpenRead(path);
        if (profile.Length > 16 << 20) throw new InvalidDataException("Import profile exceeds 16 MiB. Check the tensor inventory and recreate the profile.");
        var receipt = JsonSerializer.Deserialize<Receipt>(profile, new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        });
        if (receipt is null || receipt.Format != "aikernel-paged-snapshot-v1" || receipt.ModelId != modelId ||
            receipt.Revision != revision || receipt.OutputType != "q8_0" ||
            receipt.ConverterRevision != "f727eab9afb29fbf6a8a0f1aed30c369a1949bbc" ||
            !receipt.Assets.ContainsKey("config.json") || !receipt.Assets.ContainsKey("tokenizer.json") ||
            !receipt.Assets.Keys.Any(k => k.EndsWith(".safetensors", StringComparison.Ordinal)) ||
            !receipt.Assets.Values.All(IsDigest) || !IsDigest(receipt.CheckpointSha256))
            throw new InvalidDataException("Import identity or asset receipt is invalid. Check the requested ID and revision, or repeat the import.");
        var roles = new HashSet<string>(StringComparer.Ordinal);
        if (receipt.Matrices.Count == 0 || receipt.Matrices.Any(entry => string.IsNullOrWhiteSpace(entry.Key) ||
            entry.Value is not { } matrix || string.IsNullOrWhiteSpace(matrix.Role) || !roles.Add(matrix.Role) ||
            string.IsNullOrWhiteSpace(matrix.Dtype) || matrix.Shape is null || matrix.Shape.Any(d => d < 0)))
            throw new InvalidDataException("Invalid tensor role, shape or dtype. Recreate the matrix definition with --describe and register again.");
        if (receipt.WeightLocations.Count != receipt.Matrices.Count || receipt.WeightLocations.Any(entry =>
            !receipt.Matrices.ContainsKey(entry.Key) || entry.Value is not { } loc || loc.ByteOffset < 8 ||
            loc.ByteLength < 0 || loc.ByteOffset > long.MaxValue - loc.ByteLength || !receipt.Assets.ContainsKey(loc.Shard)))
            throw new InvalidDataException("Weight locations differ from the registered matrix slots. Restore all shards and import again.");
        IModelRegistration<IModelSession>? graph = architectures?.GetValueOrDefault(receipt.Architecture) ?? (receipt.Architecture switch {
            "gpt_oss" => ModelRegistration.GptOss20B,
            "gemma4" => ModelRegistration.Gemma4E2B,
            "llama" => new Llama3PagedGraph(),
            _ => null
        });
        if (graph is null) throw new NotSupportedException($"No paged graph for architecture '{receipt.Architecture}'. Supply a compatible IModelRegistration for this architecture.");
        string weights = Path.Combine(Path.GetDirectoryName(path)!, "weights.gguf");
        using var verified = File.OpenRead(weights);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(verified), Convert.FromHexString(receipt.CheckpointSha256)))
            throw new InvalidDataException("Converted checkpoint checksum differs. Restore weights.gguf from the original import or repeat the conversion.");
        // Open the same inode that was hashed even when another process replaces the directory entry.
        string backing = OperatingSystem.IsLinux() ? $"/proc/self/fd/{verified.SafeFileHandle.DangerousGetHandle()}" :
            OperatingSystem.IsMacOS() ? $"/dev/fd/{verified.SafeFileHandle.DangerousGetHandle()}" : weights;
        try { return graph.OpenSession(backing, threads, context, memory, deviceBudgetBytes: 0); }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException)
        {
            throw new InvalidDataException($"Architecture '{receipt.Architecture}' rejected this checkpoint: {e.Message} Verify the model variant, tensor encoding and graph support.", e);
        }
    }

    private static bool IsDigest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}
