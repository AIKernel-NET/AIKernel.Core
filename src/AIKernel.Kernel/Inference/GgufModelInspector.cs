using System.Collections.Immutable;
using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

/// <summary>One stored tensor; decoder availability does not imply model generation support.</summary>
public sealed record GgufTensorInfo(string Name, ImmutableArray<long> Dimensions, int Type,
    string Encoding, long Offset, long StoredBytes, bool HasCpuReferenceDecoder);

/// <summary>Validated file inventory without loading weights, tokenizer, KV state, or a GPU runtime.</summary>
public sealed record GgufModelInfo(string Architecture, string? TokenizerModel, string? TokenizerPre,
    long FileBytes, long StoredTensorBytes, long StoredParameters, ImmutableArray<GgufTensorInfo> Tensors);

/// <summary>Inspects GGUF storage independently of the supported execution architectures.</summary>
public static class GgufModelInspector
{
    /// <summary>Checks tensor layout and nearby template metadata without loading tensor payloads.</summary>
    public static GgufModelInfo Inspect(string path, GgufReadLimits? limits = null)
    {
        string fullPath = Path.GetFullPath(path);
        using var stream = File.OpenRead(fullPath);
        using var sidecars = new ModelMount(Path.GetDirectoryName(fullPath)!);
        SnapshotDiscovery.AddTemplateFiles(sidecars, CancellationToken.None);
        return Inspect(stream, sidecars, limits);
    }
    /// <summary>Inspects a seekable stream whose Length is the full file size. Leaves the stream open.
    /// Checks tensor layout and embedded templates. The caller must keep the stream stable during inspection.</summary>
    public static GgufModelInfo Inspect(Stream stream, GgufReadLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Inspect(stream, null, limits);
    }

    private static GgufModelInfo Inspect(Stream stream, ModelMount? mount, GgufReadLimits? limits)
    {
        var directory = GgufAdmission.Read(stream, mount, limits: limits).Directory;
        var tensors=directory.Tensors.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>new GgufTensorInfo(
            x.Key,x.Value.Dimensions,x.Value.Type,x.Value.Encoding.Name,x.Value.Offset,x.Value.ByteLength,x.Value.Encoding.CpuReference)).ToImmutableArray();
        return new(directory.Metadata.GetValueOrDefault("general.architecture") as string??"unknown",
            directory.Metadata.GetValueOrDefault("tokenizer.ggml.model") as string,
            directory.Metadata.GetValueOrDefault("tokenizer.ggml.pre") as string,
            directory.Length,tensors.Sum(x=>x.StoredBytes),directory.Parameters,tensors);
    }
}
