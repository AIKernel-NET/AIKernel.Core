using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace AIKernel.Vfs.Models;

internal static class SnapshotDiscovery
{
    internal static readonly string[] MetadataFiles = ["config.json", "tokenizer.json", "tokenizer_config.json",
        "generation_config.json", "chat_template.jinja", "merges.txt", "vocab.json", "special_tokens_map.json", "added_tokens.json"];

    internal static void Identify(ModelMount mount, string? selected, CancellationToken token)
    {
        AddMetadataFiles(mount, MetadataFiles, token);
        if (selected is null) Discover(mount, token);
        else Select(mount, selected, token);
    }

    internal static void AddTemplateFiles(ModelMount mount, CancellationToken token) =>
        AddMetadataFiles(mount, ["tokenizer_config.json", "chat_template.jinja"], token);

    private static void AddMetadataFiles(ModelMount mount, IEnumerable<string> names, CancellationToken token)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(mount.Root, name);
            try { _ = File.GetAttributes(path); }
            catch (FileNotFoundException) { continue; }
            mount.Add(name, token);
        }
    }

    private const string Index = "model.safetensors.index.json";
    internal static bool HasModelAssets(string root) =>
        File.Exists(Path.Combine(root, Index)) || MetadataFiles.Any(name => File.Exists(Path.Combine(root, name))) ||
        Directory.EnumerateFiles(root).Any(IsCheckpoint) || NestedOnnxFiles(root).Any();

    private static bool IsCheckpoint(string path) => Path.GetExtension(path) is ".onnx" or ".gguf" or ".safetensors";

    private static void Select(ModelMount mount, string name, CancellationToken token)
    {
        mount.Primary = name;
        if (name == Index)
        {
            ReadIndex(mount, token);
            mount.Format = "safetensors";
        }
        else mount.Format = IdentifyFile(mount.Add(name, token));
    }

    private static void Discover(ModelMount mount, CancellationToken token)
    {
        if (File.Exists(Path.Combine(mount.Root, Index))) Select(mount, Index, token);
        foreach (string name in FileCandidates(mount.Root))
        {
            if (mount.Files.ContainsKey(name)) continue;
            AddCandidate(mount, name, token);
        }
        if (mount.Primary.Length == 0) throw new InvalidDataException("No supported checkpoint found.");
    }

    private static IEnumerable<string> FileCandidates(string root)
    {
        foreach (var path in BoundedFiles(root))
            if (IsCheckpoint(path)) yield return Path.GetFileName(path);
        foreach (var name in NestedOnnxFiles(root)) yield return name;
    }

    private static IEnumerable<string> NestedOnnxFiles(string root)
    {
        string nested = Path.Combine(root, "onnx");
        if (!Directory.Exists(nested)) yield break;
        foreach (var path in BoundedFiles(nested))
            if (Path.GetExtension(path) == ".onnx") yield return "onnx/" + Path.GetFileName(path);
    }

    private static string[] BoundedFiles(string root)
    {
        var paths = Directory.EnumerateFiles(root).Take(1025).ToArray();
        if (paths.Length > 1024) throw new InvalidDataException("Too many directory entries.");
        Array.Sort(paths, StringComparer.Ordinal);
        return paths;
    }

    private static void AddCandidate(ModelMount mount, string name, CancellationToken token)
    {
        if (mount.Primary.Length == 0) { Select(mount, name, token); return; }
        var asset = mount.Add(name, token);
        if (asset.Digest != mount.Files[mount.Primary].Digest)
            throw new InvalidDataException("Conflicting model representations. Select a checkpoint explicitly.");
        mount.Discard(name);
    }

    private static void ReadIndex(ModelMount mount, CancellationToken token)
    {
        mount.Add(Index, token);
        using var doc = mount.Json(Index);
        foreach (var name in ShardNames(doc.RootElement, token))
            CheckShard(mount, name, token);
    }

    private static void CheckShard(ModelMount mount, string name, CancellationToken token)
    {
        if (Path.GetExtension(name) != ".safetensors" || IdentifyFile(mount.Add(name, token)) != "safetensors")
            throw new InvalidDataException("Expected a SafeTensors shard.");
    }

    private static HashSet<string> ShardNames(JsonElement index, CancellationToken token)
    {
        if (index.ValueKind != JsonValueKind.Object || !index.TryGetProperty("weight_map", out var map) ||
            map.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The SafeTensors index requires a weight_map object.");
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in map.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (value.Value.ValueKind != JsonValueKind.String) throw new InvalidDataException("Expected a shard file name.");
            result.Add(value.Value.GetString()!);
            if (result.Count > 128) throw new InvalidDataException("Too many shards.");
        }
        if (result.Count == 0) throw new InvalidDataException("The shard index is empty.");
        return result;
    }

    private static string IdentifyFile(MountFile asset)
    {
        using var file = asset.Open();
        Span<byte> bytes = stackalloc byte[9];
        file.ReadExactly(bytes);
        if (bytes[..4].SequenceEqual("GGUF"u8)) return "gguf";
        long length = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        if (length is >= 2 and <= 16777216 && length <= file.Length-8 && bytes[8] == '{') return "safetensors";
        if (bytes[0] == 8) return "onnx"; // Full ModelProto/graph verification follows before publication.
        throw new InvalidDataException("Unrecognized model file header.");
    }
}
