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
        Dictionary<string, Matrix> Matrices, Dictionary<string, Location> WeightLocations,
        string? SourceDirectory = null, string? RuleVersion = null, JsonElement? Allocation = null,
        string? IntendedUse = null, string? ValidationConditions = null);

    /// <summary>Verifies the imported bytes before dispatching to a built-in or host-supplied architecture.</summary>
    public static IModelSession Open(string profilePath, string modelId, string revision, GgufMemoryOptions memory,
        int threads = 4, int context = 256, IReadOnlyDictionary<string, IModelRegistration<IModelSession>>? architectures = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threads);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(context);
        cancellationToken.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(profilePath);
        Receipt? receipt = ReadReceipt(path);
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
            !receipt.Matrices.TryGetValue(entry.Key, out var matrix) || entry.Value is not { } loc || loc.ByteOffset < 8 ||
            loc.ByteLength < 0 || loc.ByteOffset > long.MaxValue - loc.ByteLength || !receipt.Assets.ContainsKey(loc.Shard) ||
            !loc.Shard.EndsWith(".safetensors", StringComparison.Ordinal) || !FitsStorage(matrix, loc.ByteLength)))
            throw new InvalidDataException("Weight locations differ from the registered matrix slots. Restore all shards and import again.");
        if (receipt.RuleVersion is not null)
        {
            ValidateAllocation(receipt, memory, context);
            VerifySource(receipt, cancellationToken);
        }
        else if (receipt.SourceDirectory is not null || receipt.Allocation is not null)
            throw new InvalidDataException("Incomplete automatic import provenance. Recreate the profile.");

        IModelRegistration<IModelSession>? graph = architectures?.GetValueOrDefault(receipt.Architecture) ?? (receipt.Architecture switch {
            "gpt_oss" => ModelRegistration.GptOss20B,
            "gemma4" => ModelRegistration.Gemma4E2B,
            "llama" => new Llama3PagedGraph(),
            _ => null
        });
        if (graph is null) throw new NotSupportedException($"No paged graph for architecture '{receipt.Architecture}'. Supply a compatible IModelRegistration for this architecture.");
        string weights = Path.Combine(Path.GetDirectoryName(path)!, "weights.gguf");
        FileStream? verified = File.OpenRead(weights);
        try
        {
            byte[] buffer = new byte[1024 * 1024];
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int count;
            while ((count = verified.Read(buffer)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, count);
            }
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(receipt.CheckpointSha256)))
                throw new InvalidDataException("Converted checkpoint checksum differs. Restore weights.gguf from the original import or repeat the conversion.");
            cancellationToken.ThrowIfCancellationRequested();
            // Keep the hashed file open for the session lifetime, including lazy graph reads.
            string backing = OperatingSystem.IsWindows() ? weights : OperatingSystem.IsMacOS() ?
                $"/dev/fd/{verified.SafeFileHandle.DangerousGetHandle()}" : $"/proc/self/fd/{verified.SafeFileHandle.DangerousGetHandle()}";
            IModelSession inner;
            try { inner = graph.OpenSession(backing, threads, context, memory, deviceBudgetBytes: 0); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException)
            {
                throw new InvalidDataException($"Architecture '{receipt.Architecture}' rejected this checkpoint: {error.Message} Verify the model variant, tensor encoding and graph support.", error);
            }
            var session = new VerifiedSession(inner, verified);
            verified = null;
            return session;
        }
        finally { verified?.Dispose(); }
    }

    /// <summary>Opens a directory-generated profile with its calculated CPU paging budgets.</summary>
    /// <param name="profilePath">Path to profile.json created from the downloaded snapshot.</param>
    /// <param name="swapDirectory">A writable paging directory selected by the operator.</param>
    /// <param name="threads">CPU worker count.</param>
    /// <param name="cancellationToken">Cancellation for profile validation and file verification.</param>
    public static IModelSession OpenAutomatic(string profilePath, string swapDirectory, int threads = 4,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(profilePath);
        Receipt receipt = ReadReceipt(path) ?? throw new InvalidDataException("The profile is empty.");
        if (receipt.RuleVersion is null || receipt.Allocation is not { ValueKind: JsonValueKind.Object } allocation)
            throw new InvalidDataException("This profile has no automatic allocation. Regenerate it from the original download.");

        return Open(path, receipt.ModelId, receipt.Revision, new GgufMemoryOptions
        {
            MaximumResidentBytes = GetAllocationNumber(allocation, "ramBytes"),
            WeightCacheBytes = GetAllocationNumber(allocation, "weightCacheBytes"),
            RuntimeReserveBytes = GetAllocationNumber(allocation, "runtimeReserveBytes"),
            SwapDirectory = Path.GetFullPath(swapDirectory)
        }, threads, checked((int)GetAllocationNumber(allocation, "contextTokens")), cancellationToken: cancellationToken);
    }

    private static Receipt? ReadReceipt(string path)
    {
        using var profile = File.OpenRead(path);
        if (profile.Length > 16 << 20) throw new InvalidDataException("Import profile exceeds 16 MiB. Check the tensor inventory and recreate the profile.");
        try
        {
            return JsonSerializer.Deserialize<Receipt>(profile, new JsonSerializerOptions {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase, RespectNullableAnnotations = true,
                RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid import profile JSON. Recreate profile.json with the registration tool.", error);
        }
    }

    private static void ValidateAllocation(Receipt receipt, GgufMemoryOptions memory, int context)
    {
        if (receipt.RuleVersion != "dense-safetensors-2026-12-04.1" || receipt.Allocation is not { } allocation ||
            allocation.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Unknown automatic import rule or missing allocation. Recreate the profile.");
        long storedContext = GetAllocationNumber(allocation, "contextTokens");
        long requiredCache = GetAllocationNumber(allocation, "weightCacheBytes");
        long requiredReserve = GetAllocationNumber(allocation, "runtimeReserveBytes");
        long available = DenseHostMemory.AvailableBytes();
        if (storedContext != context)
            throw new InvalidDataException($"The profile estimates {storedContext} context tokens, but the host requests {context}. Recreate it with the requested context.");
        if (memory.WeightCacheBytes < requiredCache || memory.RuntimeReserveBytes < requiredReserve ||
            memory.MaximumResidentBytes > available)
            throw new InvalidDataException($"Automatic admission needs {requiredCache} cache and {requiredReserve} runtime bytes. " +
                $"Requested {memory.WeightCacheBytes} cache, {memory.RuntimeReserveBytes} runtime, and {memory.MaximumResidentBytes} RAM bytes; " +
                $"{available} RAM bytes are available. Check the configured quotas before retrying.");
    }

    private static long GetAllocationNumber(JsonElement allocation, string key)
    {
        if (!allocation.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt64(out long number) || number <= 0)
            throw new InvalidDataException($"Missing or invalid allocation field '{key}'. Recreate the profile.");
        return number;
    }

    private static void VerifySource(Receipt receipt, CancellationToken cancellationToken)
    {
        if (receipt.SourceDirectory is not { } source || !Path.IsPathFullyQualified(source))
            throw new InvalidDataException("The source directory is missing from the profile. Regenerate it from the original download.");
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        ModelAssetPaths.RequirePhysicalDirectory(source);
        byte[] buffer = new byte[1 << 20];
        foreach (var (name, expected) in receipt.Assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (name != Path.GetFileName(name) || name is "" or "." or ".." || name.Contains('\\') || name.Contains('/'))
                throw new InvalidDataException("Invalid source file name in profile. Regenerate it from the original download.");
            var file = new FileInfo(Path.Combine(source, name));
            string physical = SourceBacking(file, source);
            try
            {
                using var stream = File.OpenRead(physical);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int read;
                while ((read = stream.Read(buffer)) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                }

                if (CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(expected)))
                    continue;
            }
            catch (IOException error)
            {
                throw new InvalidDataException($"Source drift for '{name}'. Restore the original download or regenerate and compare profiles.", error);
            }
            throw new InvalidDataException($"Source drift for '{name}'. Restore the original download or regenerate and compare profiles.");
        }
    }

    private static string SourceBacking(FileInfo file, string source)
    {
        if (file.LinkTarget is null) return file.FullName;
        var snapshot = new DirectoryInfo(source);
        var cache = snapshot.Parent?.Parent;
        if (cache is not null && snapshot.Parent!.Name == "snapshots" &&
            snapshot.Name.Length == 40 && snapshot.Name.All(char.IsAsciiHexDigitLower) &&
            cache.Name.StartsWith("models--", StringComparison.Ordinal) &&
            file.ResolveLinkTarget(true) is FileInfo blob &&
            IsCacheBlob(blob, cache))
            return blob.FullName;
        throw new InvalidDataException($"Invalid cache link for '{file.Name}'. Restore the original snapshot or regenerate and compare profiles.");
    }

    private static bool IsCacheBlob(FileInfo blob, DirectoryInfo cache)
    {
        var directory = new DirectoryInfo(Path.Combine(cache.FullName, "blobs"));
        return directory.LinkTarget is null && blob.DirectoryName == directory.FullName &&
            blob.Name.Length is 40 or 64 && blob.Name.All(char.IsAsciiHexDigitLower);
    }

    internal static DenseModelSession? DenseSession(IModelSession session) =>
        (session is VerifiedSession imported ? imported.Inner : session) as DenseModelSession;

    private sealed class VerifiedSession(IModelSession session, FileStream backing) : IModelSession
    {
        internal IModelSession Inner => session;
        public string ExecutionBackend => session.ExecutionBackend;
        public Task<CpuGeneration> GenerateAsync(string system, string user, int maxNewTokens = 128,
            CancellationToken cancellationToken = default) => session.GenerateAsync(system, user, maxNewTokens, cancellationToken);
        public void Dispose()
        {
            try { session.Dispose(); }
            finally { backing.Dispose(); }
        }
    }

    private static bool FitsStorage(Matrix matrix, long byteLength)
    {
        int bits = matrix.Dtype switch
        {
            "BOOL" or "U8" or "I8" or "F8_E4M3" or "F8_E5M2" or "F8_E8M0" => 8,
            "U16" or "I16" or "F16" or "BF16" => 16, "U32" or "I32" or "F32" => 32,
            "U64" or "I64" or "F64" => 64, "F4" => 4, "F6_E2M3" or "F6_E3M2" => 6, _ => 0
        };
        if (bits == 0) return false;
        if (matrix.Shape.Contains(0)) return byteLength == 0;
        ulong size = (ulong)bits;
        foreach (int dimension in matrix.Shape)
        {
            if (size > ulong.MaxValue / (uint)dimension) return false;
            size *= (uint)dimension;
        }
        return size % 8 == 0 && size / 8 == (ulong)byteLength;
    }

    private static bool IsDigest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}
