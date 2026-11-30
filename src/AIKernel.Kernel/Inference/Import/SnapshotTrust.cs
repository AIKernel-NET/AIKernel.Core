using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

/// <summary>Admission evidence is keyed by content. Shape, roles, offsets and shard ownership come from the opened assets.</summary>
internal static class SnapshotTrust
{
    private static JsonDocument Manifest()
    {
        using var stream = SnapshotFiles.Resource("accepted-dense.json");
        return JsonDocument.Parse(stream);
    }

    internal static string Verify(ModelMount mount, CancellationToken token)
    {
        using var manifest = Manifest();
        var snapshot = manifest.RootElement.GetProperty("snapshots");
        if (!snapshot.TryGetProperty(BehaviorFingerprint(mount), out var accepted))
            throw new NotSupportedException("No verified tokenizer, template and configuration match this snapshot.");
        if (accepted.GetProperty("reader").GetString() != mount.Format)
            throw new InvalidDataException("Checkpoint format conflicts with its configuration.");
        var revision = accepted.GetProperty("revision").GetString()!;
        if (mount.HuggingFaceRevision is { } observed && observed != revision)
            throw ModelRejections.Reject("unverified_model_revision", "The requested snapshot revision has no matching admission evidence.");
        VerifyPrimary(mount, accepted);
        if (mount.Format == "onnx") VerifyExternal(mount, accepted, token);
        return revision;
    }

    private static string BehaviorFingerprint(ModelMount mount)
        => Convert.ToHexStringLower(mount.ContentDigest(SnapshotDiscovery.MetadataFiles));

    private static void VerifyPrimary(ModelMount mount, JsonElement accepted)
    {
        if (mount.Primary.EndsWith(".index.json", StringComparison.Ordinal)) return;
        if (mount.PrimaryFile.Digest != accepted.GetProperty("primary").GetString())
            throw new InvalidDataException("Unverified graph or weight file.");
    }

    private static void VerifyExternal(ModelMount mount, JsonElement accepted, CancellationToken token)
    {
        string location = MountedOnnx.ExternalLocation(mount);
        if (mount.Add(location, token).Digest != accepted.GetProperty("external").GetString())
            throw new InvalidDataException("Unverified ONNX external data.");
    }

    internal static void VerifyTensors(Dictionary<string, TensorSlice> tensors)
    {
        using var manifest = Manifest();
        if (Convert.ToHexStringLower(TensorSetDigest(tensors)) != manifest.RootElement.GetProperty("tensorSetFp32").GetString())
            throw new InvalidDataException("Unverified shard tensor content.");
    }

    private static byte[] TensorSetDigest(Dictionary<string, TensorSlice> tensors)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        foreach (var name in tensors.Keys.Order(StringComparer.Ordinal))
            Append(hash, name, FloatDigest(tensors[name], buffer));
        return hash.GetHashAndReset();
    }

    private static byte[] FloatDigest(TensorSlice tensor, byte[] buffer)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int size = tensor.Bfloat ? buffer.Length / 2 : buffer.Length;
        for (long offset = 0; offset < tensor.Bytes; offset += size)
        {
            int count = (int)Math.Min(size, tensor.Bytes-offset);
            tensor.ReadExactly(buffer.AsSpan(0,count), tensor.Offset + offset);
            if (tensor.Bfloat) count = Widen(buffer, count);
            hash.AppendData(buffer, 0, count);
        }
        return hash.GetHashAndReset();
    }

    private static int Widen(byte[] buffer, int bytes)
    {
        for (int i = bytes / 2 - 1; i >= 0; --i)
        {
            int word = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(i * 2));
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(i * 4), word << 16);
        }
        return checked(bytes*2);
    }

    internal static void Append(IncrementalHash hash, string name, byte[] digest)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
        hash.AppendData(digest);
    }
}
