using System.Text.Json;
using AIKernel.Dtos.Governance;
using CtgEvidence;
using Xunit;

namespace CtgEvidence.Tests;

public sealed class EvidenceArchiveTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("ctg-cli-");
    private readonly string id = Guid.NewGuid().ToString("N");
    private static readonly string[] Originals = ["action.json", "replay.json", "rom.bin", "state.json"];

    private string StageOriginals(EvidenceArchive archive)
    {
        var staged = Directory.CreateDirectory(Path.Combine(archive.StagingRoot, id)).FullName;
        foreach (var name in Originals)
            File.WriteAllText(Path.Combine(staged, name), name);
        return staged;
    }

    private GovernanceTrace Trace(bool accepted) => new()
    {
        Accepted = accepted,
        Metadata = new Dictionary<string, string> { ["evidence.id"] = id }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PublishesAllFiveFilesTogether(bool accepted)
    {
        var final = Path.Combine(root.FullName, id);
        using (var archive = new EvidenceArchive(root.FullName))
        {
            StageOriginals(archive);
            Assert.False(Directory.Exists(final));
            Assert.Equal(final, archive.Commit(Trace(accepted), accepted));
        }
        Assert.Single(root.EnumerateFileSystemInfos());
        Assert.Equal(Originals.Append("trace.json"), Directory.GetFiles(final).Select(Path.GetFileName).Order());
        foreach (var name in Originals)
            Assert.Equal(name, File.ReadAllText(Path.Combine(final, name)));
        using var trace = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(final, "trace.json")));
        Assert.Equal(accepted, trace.RootElement.GetProperty("Accepted").GetBoolean());
    }

    [Fact]
    public void ExpectedDecisionMismatchLeavesNoArchive()
    {
        using (var archive = new EvidenceArchive(root.FullName))
        {
            StageOriginals(archive);
            Assert.Throws<InvalidDataException>(() => archive.Commit(Trace(false), expectedGate: true));
            Assert.False(Directory.Exists(Path.Combine(root.FullName, id)));
        }
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Fact]
    public void FinalFileWriteFailureLeavesNoArchive()
    {
        using (var archive = new EvidenceArchive(root.FullName))
        {
            var staged = StageOriginals(archive);
            // Occupy the final file so CreateNew fails on both Windows and Unix.
            File.WriteAllText(Path.Combine(staged, "trace.json"), "occupied");
            Assert.Throws<IOException>(() => archive.Commit(Trace(false), expectedGate: false));
            Assert.False(Directory.Exists(Path.Combine(root.FullName, id)));
        }
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Fact]
    public void ExistingArchiveIsPreservedOnRenameFailure()
    {
        var existing = Directory.CreateDirectory(Path.Combine(root.FullName, id));
        File.WriteAllText(Path.Combine(existing.FullName, "existing"), "original");
        using (var archive = new EvidenceArchive(root.FullName))
        {
            StageOriginals(archive);
            Assert.Throws<IOException>(() => archive.Commit(Trace(true), expectedGate: true));
        }
        Assert.Single(root.EnumerateFileSystemInfos());
        Assert.Equal("original", File.ReadAllText(Assert.Single(existing.GetFiles()).FullName));
    }

    public void Dispose() => root.Delete(recursive: true);
}
