using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

/// <summary>Digest-bound verification evidence. Only absent declarations appear in Additions.</summary>
internal sealed record RotarySupplement(string Weights, string Source, string ConfigSha256,
    float Epsilon, float Theta, string ValuesSha256)
{
    private const string EpsilonKey = "qwen3.attention.layer_norm_rms_epsilon";
    private const string ThetaKey = "qwen3.rope.freq_base";

    public ImmutableDictionary<string, object> Additions { get; private init; } = ImmutableDictionary<string, object>.Empty;
    public bool Applied => !Additions.IsEmpty;

    internal static RotarySupplement Verify(string digest, GgufDirectory directory)
    {
        if (directory.Metadata.GetValueOrDefault("general.architecture") is not "qwen3")
            throw new NotSupportedException("Expected a declared Qwen3 dense architecture.");
        return FindAccepted(digest).Compare(directory);
    }

    private static RotarySupplement FindAccepted(string digest)
    {
        using var stream = SnapshotFiles.Resource("gguf-supplements.json");
        using var catalog = JsonDocument.Parse(stream);
        if (!catalog.RootElement.GetProperty("acceptedWeights").TryGetProperty(digest, out var entry))
            throw ModelRejections.UnknownGguf(digest);
        return Read(digest, entry);
    }

    private static RotarySupplement Read(string digest, JsonElement entry)
    {
        var record = new RotarySupplement(digest, entry.GetProperty("source").GetString()!,
            entry.GetProperty("configSha256").GetString()!, entry.GetProperty("epsilon").GetSingle(),
            entry.GetProperty("ropeTheta").GetSingle(), entry.GetProperty("valuesSha256").GetString()!);
        if (record.ValuesSha256 != record.HashValues())
            throw new InvalidDataException("The GGUF supplement values disagree with their digest.");
        return record;
    }

    private string HashValues()
    {
        Span<byte> bytes = stackalloc byte[2 * sizeof(float)];
        BinaryPrimitives.WriteSingleLittleEndian(bytes, Epsilon);
        BinaryPrimitives.WriteSingleLittleEndian(bytes[sizeof(float)..], Theta);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    internal GgufDirectory Normalize(GgufDirectory directory)
        => Applied ? directory with { Metadata = directory.Metadata.AddRange(Additions) } : directory;

    internal GgufWeights Open(MountFile asset, bool map)
    {
        var stream = asset.Open();
        try
        {
            var directory = Normalize(GgufDirectory.Read(stream));
            return new GgufWeights(stream, map, directory);
        }
        catch { stream.Dispose(); throw; }
    }

    private RotarySupplement Compare(GgufDirectory file)
    {
        var missing = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.Ordinal);
        Check(file, EpsilonKey, Epsilon, missing);
        Check(file, ThetaKey, Theta, missing);
        return this with { Additions = missing.ToImmutable() };
    }

    private static void Check(GgufDirectory file, string key, float verified, ImmutableDictionary<string, object>.Builder missing)
    {
        if (!file.Metadata.TryGetValue(key, out var declared))
            missing.Add(key, verified);
        else if (Convert.ToSingle(declared, CultureInfo.InvariantCulture) != verified)
            throw new InvalidDataException("Conflicting verified GGUF constant: " + key);
    }
}
