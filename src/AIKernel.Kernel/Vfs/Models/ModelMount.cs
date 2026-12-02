using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace AIKernel.Vfs.Models;

/// <summary>Storage for one candidate. Only verified mounts are visible in the table.</summary>
internal sealed class ModelMount : IDisposable
{
    private readonly Dictionary<string, MountFile> files = new(StringComparer.Ordinal);
    private readonly string? blobs;
    private readonly long maximumCopyBytes;
    private long retainedBytes;
    internal const long MaximumJsonBytes = 32 * 1024 * 1024;
    internal const long MaximumTemplateBytes = 256 * 1024;
    internal long RemainingCopyBytes => maximumCopyBytes - retainedBytes;
    internal string Root { get; }
    internal string? HuggingFaceRevision => blobs is null ? null : Path.GetFileName(Root).ToLowerInvariant();
    internal string Primary { get; set; } = string.Empty;
    internal MountFile PrimaryFile => files[Primary];
    internal IReadOnlyDictionary<string, MountFile> Files => files;
    internal string Format { get; set; } = string.Empty;

    internal ModelMount(string root)
    {
        Root = root;
        blobs = MountPaths.BlobRoot(root);
        maximumCopyBytes = OperatingSystem.IsWindows() ? long.MaxValue : ReadCopyLimit();
    }

    private static long ReadCopyLimit()
    {
        const string name = "AIKERNEL_MODEL_MOUNT_MAX_BYTES";
        var value = Environment.GetEnvironmentVariable(name);
        if (value is null) return 32L << 30;
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit > 0
            ? limit : throw new InvalidDataException($"{name} must be a positive byte count.");
    }

    internal MountFile Add(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (files.TryGetValue(name, out var opened)) return opened;
        ValidateName(name);
        if (files.Count >= 256) throw new InvalidDataException("Too many model assets.");
        long fileLimit = name switch
        {
            "chat_template.jinja" => MaximumTemplateBytes,
            "tokenizer_config.json" => MaximumJsonBytes,
            _ => long.MaxValue
        };
        var asset = MountFile.Acquire(Path.Combine(Root, name), Root, blobs, Math.Min(RemainingCopyBytes, fileLimit), token);
        files.Add(name, asset);
        retainedBytes += asset.Length;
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
        if (file.Length > MaximumJsonBytes) throw new InvalidDataException("Model metadata exceeds its size limit.");
        try { return JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false }); }
        catch (JsonException error) { throw new InvalidDataException($"Invalid JSON in model asset '{name}'.", error); }
    }

    internal void Discard(string name)
    {
        if (!files.Remove(name, out var unused)) return;
        retainedBytes -= unused.Length;
        unused.Dispose();
    }

    public void Dispose()
    {
        foreach (var file in files.Values) file.Dispose();
        files.Clear();
        retainedBytes = 0;
    }
}
