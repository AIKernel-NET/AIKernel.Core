using AIKernel.Common.Results;

namespace AIKernel.Vfs.Models;

/// <summary>Enumerates local organization/model directories. The mount table owns all accepted entries.</summary>
internal static class ModelLibrary
{
    private static IEnumerable<string> Directories(string root) =>
        Directory.EnumerateDirectories(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
        }).Order(StringComparer.Ordinal);

    internal static bool IsRoot(string root) =>
        Directories(root).Any(p => Path.GetFileName(p) != "onnx") && !SnapshotDiscovery.HasModelAssets(root);

    internal static ModelMountTable.Lease Select(string root, Func<string, ModelMountTable.Lease> register,
        CancellationToken token, Action<string, string>? rejected = null)
    {
        token.ThrowIfCancellationRequested();
        var failures = new ModelRejections(rejected);
        using var candidates = AcceptedCandidates(root, register, token, failures).GetEnumerator();
        if (!candidates.MoveNext()) throw failures.NoSupportedModel();
        var selected = candidates.Current;
        try
        {
            if (!candidates.MoveNext()) return selected;
            candidates.Current.Dispose();
            throw new InvalidDataException("Several models or revisions are available. Select an individual model directory.");
        }
        catch { selected.Dispose(); throw; }
    }

    private static IEnumerable<ModelMountTable.Lease> AcceptedCandidates(string root,
        Func<string, ModelMountTable.Lease> register, CancellationToken token, ModelRejections rejected)
    {
        foreach (var candidate in Candidates(root))
        {
            token.ThrowIfCancellationRequested();
            var outcome = TryRegister(candidate, register);
            if (outcome.IsLeft)
                rejected.Record(candidate, outcome.Left!);
            else if (outcome.Right is { } lease)
                yield return lease;
        }
        token.ThrowIfCancellationRequested();
    }

    private static IEnumerable<string> Candidates(string root)
    {
        foreach (var child in Directories(root))
        {
            if (Path.GetFileName(child) == "snapshots")
            {
                foreach (var revision in Directories(child)) yield return revision;
                continue;
            }
            foreach (var model in Directories(child))
            {
                if (Path.GetFileName(model) == "snapshots")
                    foreach (var revision in Directories(model)) yield return revision;
                else yield return model;
            }
        }
    }

    private static Either<Exception, ModelMountTable.Lease> TryRegister(string path, Func<string, ModelMountTable.Lease> register)
    {
        try
        {
            var lease = register(path);
            return Either<Exception, ModelMountTable.Lease>.FromRight(lease);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return Either<Exception, ModelMountTable.Lease>.FromLeft(error);
        }
    }
}
