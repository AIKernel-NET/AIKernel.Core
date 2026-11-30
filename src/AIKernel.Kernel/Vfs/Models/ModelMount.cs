using System.Security.Cryptography;
using System.Text.Json;

namespace AIKernel.Vfs.Models;

/// <summary>Storage for one candidate. Only verified mounts are visible in the table.</summary>
internal sealed class ModelMount : IDisposable
{
    private readonly Dictionary<string, MountFile> files = new(StringComparer.Ordinal);
    private readonly string? blobs;
    internal string Root { get; }
    internal string? HuggingFaceRevision => blobs is null ? null : Path.GetFileName(Root).ToLowerInvariant();
    internal string Primary { get; set; } = string.Empty;
    internal MountFile PrimaryFile => files[Primary];
    internal IReadOnlyDictionary<string, MountFile> Files => files;
    internal string Format { get; set; } = string.Empty;

    internal ModelMount(string root) => (Root, blobs) = (root, MountPaths.BlobRoot(root));

    internal MountFile Add(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (files.TryGetValue(name, out var opened)) return opened;
        ValidateName(name);
        if (files.Count >= 256) throw new InvalidDataException("Too many model assets.");
        var asset = MountFile.Acquire(Path.Combine(Root, name), Root, blobs, token);
        files.Add(name, asset);
        return asset;
    }

    internal byte[] ContentDigest(IEnumerable<string> names)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string name in names.Order(StringComparer.Ordinal))
            if (files.TryGetValue(name, out var file)) file.AppendDigest(hash, name);
        return hash.GetHashAndReset();
    }

    internal static void ValidateName(string name)
    {
        if (name.Split('/').Any(InvalidComponent)) throw new InvalidDataException("Invalid relative model asset name.");
    }

    private static bool InvalidComponent(string part) => part is "" or "." or ".." ||
        part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'));

    internal JsonDocument Json(string name)
    {
        using var file = files[name].Open();
        if (file.Length > 32 * 1024 * 1024) throw new InvalidDataException("Model metadata exceeds its size limit.");
        try { return JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false }); }
        catch (JsonException error) { throw new InvalidDataException($"Invalid JSON in model asset '{name}'.", error); }
    }

    internal void Discard(string name)
    {
        if (files.Remove(name, out var unused)) unused.Dispose();
    }

    public void Dispose()
    {
        foreach (var file in files.Values) file.Dispose();
        files.Clear();
    }
}
