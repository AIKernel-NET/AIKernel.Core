using System.Text.Json;
using AIKernel.Dtos.Governance;

namespace CtgEvidence;

internal sealed class EvidenceArchive : IDisposable
{
    private readonly string root;
    public string StagingRoot { get; }

    public EvidenceArchive(string outputRoot)
    {
        root = Path.GetFullPath(outputRoot);
        StagingRoot = Path.Combine(root, $".ctg-{Guid.NewGuid():N}.partial");
        Directory.CreateDirectory(StagingRoot);
    }

    public string Commit(GovernanceTrace trace, bool expectedGate)
    {
        if (trace.Accepted != expectedGate)
            throw new InvalidDataException("Unexpected decision.");

        var id = trace.Metadata["evidence.id"];
        if (!Guid.TryParseExact(id, "N", out _))
            throw new InvalidDataException("Invalid evidence ID.");

        var staged = Path.Combine(StagingRoot, id);
        foreach (var name in new[] { "rom.bin", "state.json", "action.json", "replay.json" })
            if (!File.Exists(Path.Combine(staged, name)))
                throw new InvalidDataException($"Missing evidence original: {name}");

        using (var stream = new FileStream(Path.Combine(staged, "trace.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(stream, trace);

        var destination = Path.Combine(root, id);
        Directory.Move(staged, destination);
        return destination;
    }

    public void Dispose() => Directory.Delete(StagingRoot, recursive: true);
}
