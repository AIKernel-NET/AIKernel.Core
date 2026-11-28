using System.Security.Cryptography;
using System.Text.Json;
using AIKernel.Common.Results;
using AIKernel.Kernel.Inference;

namespace AIKernel.Core.Tests.Inference;

public sealed partial class BonsaiCtgTests
{
    [Fact]
    public async Task ArchivedCouncilInputsReproduceTheTraceIncludingADenial()
    {
        using var evaluator = new BonsaiCtgCouncilEvaluator((_, _, _) => Task.FromResult(Vote("Reject")), Rules(),
            responseMode: BonsaiCtgResponseMode.DirectVotes);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var facts = new Dictionary<string,string> { ["measurement"] = "37 cm" };
            var evidence = new BonsaiCtgEvidenceRequirements(new Dictionary<string,BonsaiCtgEvidenceAvailability>
                { ["measurement"] = BonsaiCtgEvidenceAvailability.Available });
            var result = await evaluator.EvaluateProposalTraceAsync(Request() with { InputFacts = facts },
                "Report 37 cm.", evidence, root.FullName, TestContext.Current.CancellationToken);
            Assert.True(result.IsSuccess, result.Error?.Message);
            var trace = result.Value!;
            Assert.False(trace.Accepted);
            byte[] Read(string name) => File.ReadAllBytes(Path.Combine(root.FullName, trace.Metadata["evidence." + name]));
            string Digest(string name) => Convert.ToHexStringLower(SHA256.HashData(Read(name)));
            Assert.Equal("f71a702e067a2c261a8e2a8fdc87f8825efa112f33a728b37ee24bfc43b8f089", trace.RomHash);
            Assert.Equal("5563dbbf8d6acee9c23453c3b9ff8f7ad3c89af88abfbd49a3a7711cebe27b24", trace.StateHash);
            Assert.Equal("ba4d44d72df76bba3f102206527d4d3e90365282701154218a78eeb84f20a20e", trace.ActionHash);
            Assert.Equal(Environment.NewLine == "\r\n"
                ? "9d251cfa5caabbfe54d0704124a8bfbdc01316cfdd899c217ec207fac7c430f9"
                : "a9664a45d480e627ee66201f4d1d0d0dd41c138b1f5c0394195107ea6ea4c47a", trace.ReplayLogHash);
            Assert.Equal(trace.RomHash, Digest("rom"));
            Assert.Equal(trace.StateHash, Digest("state"));
            Assert.Equal(trace.ActionHash, Digest("action"));
            var entry = Assert.Single(JsonSerializer.Deserialize<ResultStepReplayLogEntry[]>(Read("replay"))!);
            var restored = ResultStep<int,int>.Success(0,0).WithSemanticDelta(entry.SemanticDelta, entry.ParentStepId);
            Assert.Equal(entry.StepId, restored.StepId);
            Assert.Equal("replay:sha256:" + trace.ReplayLogHash, restored.ReplayLogHash);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task IncompleteCouncilProducesNoEvidenceDirectory()
    {
        using var evaluator = new BonsaiCtgCouncilEvaluator((_, _, _) => throw new InvalidOperationException(), Rules());
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var result = await evaluator.EvaluateProposalTraceAsync(Request(), "Report 37 cm.",
                new(new Dictionary<string,BonsaiCtgEvidenceAvailability> { ["absent"] = BonsaiCtgEvidenceAvailability.Available }),
                root.FullName, TestContext.Current.CancellationToken);
            Assert.True(result.IsFailure);
            Assert.Empty(root.EnumerateFileSystemInfos());
        }
        finally { root.Delete(true); }
    }
}
