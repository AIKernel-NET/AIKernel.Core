using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIKernel.Common.Results;
using AIKernel.Core.Governance;
using AIKernel.Dtos.Governance;
using AIKernel.Enums.Governance;

namespace AIKernel.Kernel.Inference;

public sealed partial class BonsaiCtgCouncilEvaluator
{
    /// <summary>Evaluates one proposal and archives the exact inputs, council ROM and replay in an operator-owned private directory.</summary>
    /// <remarks>The returned trace locates artifacts relative to evidenceRoot. A completed denial is also recorded.
    /// An incomplete evaluation returns a failure. Cancellation and storage errors propagate to the caller.</remarks>
    public async Task<Result<GovernanceTrace>> EvaluateProposalTraceAsync(CouncilEvaluationRequest request,
        string proposal, BonsaiCtgEvidenceRequirements evidence, string evidenceRoot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceRoot);
        var root = Path.GetFullPath(evidenceRoot);
        var run = Guid.NewGuid().ToString("N");
        request = request with { TraceId = request.TraceId ?? run };
        string? stateJson = null, actionJson = null;
        var evaluation = await EvaluateCoreAsync(request, proposal, true, cancellationToken, evidence,
            (facts, action) => (stateJson, actionJson) = (facts, action)).ConfigureAwait(false);
        if (!evaluation.Succeeded || stateJson is null || actionJson is null)
            return Result<GovernanceTrace>.Fail(new ErrorContext(evaluation.ErrorCode ?? "Missing evaluated inputs.", "ctg.evidence.incomplete", IsRetryable: false));
        var decision = await DecideAsync(request, evaluation, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var rom = CouncilRomBytes(evaluation);
        var romHash = Convert.ToHexStringLower(SHA256.HashData(rom));
        var stateHash = evaluation.Metadata["facts.sha256"];
        var actionHash = evaluation.Metadata["proposal.sha256"];
        var replayData = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rom.sha256"] = romHash, ["state.sha256"] = stateHash, ["action.sha256"] = actionHash,
            ["model.sha256"] = modelHash, ["decision"] = decision.Gate.DecisionKind.ToString(),
            ["prompt.contract"] = evaluation.Metadata["prompt.contract"],
            ["requirements.sha256"] = evaluation.Metadata["evidence.requirements.sha256"]
        };
        foreach (var vote in evaluation.Decision.Votes)
            replayData.Add(vote.CouncilKind.ToString(), vote.VoteValue.ToString());
        var replay = ResultStep<CouncilEvaluationResult, DecisionGateResult>.Success(evaluation, decision.Gate)
            .WithSemanticDelta(new SemanticDelta("ctg.bonsai.decision", Metadata: replayData, Kind: "decision"));
        var step = new CtgGovernanceTraceBuilder(clock).BuildStepTrace(evaluation, decision.Gate,
            request.StepId, request.TraceId, request.CorrelationId);
        var trace = new CtgTrajectoryGateEvaluator(clock).Evaluate(new TrajectoryGateRequest
        {
            OperationId = request.OperationId, TraceId = request.TraceId, CorrelationId = request.CorrelationId,
            CanonReferences = evaluation.CanonReferences, Steps = [step],
            EvidenceHashes = new(romHash, stateHash, actionHash, replay.ReplayLogHash),
            Metadata = new Dictionary<string,string>
            {
                ["evidence.format"] = "bonsai-ctg-evidence-v1", ["evidence.id"] = run,
                ["evidence.rom"] = run + "/rom.bin", ["evidence.state"] = run + "/state.json",
                ["evidence.action"] = run + "/action.json", ["evidence.replay"] = run + "/replay.json",
                ["evidence.replay.identity"] = replay.ReplayLogHash
            }
        }).Trace!;
        Directory.CreateDirectory(root);
        var staging = Path.Combine(root, "." + run + ".partial");
        Directory.CreateDirectory(staging);
        try
        {
            File.WriteAllBytes(Path.Combine(staging, "rom.bin"), rom);
            File.WriteAllText(Path.Combine(staging, "state.json"), stateJson);
            File.WriteAllText(Path.Combine(staging, "action.json"), actionJson);
            File.WriteAllBytes(Path.Combine(staging, "replay.json"), JsonSerializer.SerializeToUtf8Bytes(
                replay.ReplayLog.ToArray(), BonsaiReplayJson.Default.ResultStepReplayLogEntryArray));
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, Path.Combine(root, run));
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
        return Result<GovernanceTrace>.Success(trace);
    }

    // Version 1 encodes the actual Logos, Ethos and Pathos sources in that order.
    // Each UTF-8 original is framed with its unsigned 32-bit little-endian byte length.
    private byte[] CouncilRomBytes(CouncilEvaluationResult evaluation)
    {
        using var rom = new MemoryStream();
        rom.Write("AIKernel.CTG.CouncilROM.v1\n"u8);
        Span<byte> length = stackalloc byte[4];
        foreach (var council in Councils)
        {
            var rule = rules[council];
            var original = Encoding.UTF8.GetBytes(rule.Text);
            var digest = Convert.ToHexStringLower(SHA256.HashData(original));
            var vote = evaluation.Decision.Votes.Single(v => v.CouncilKind == council);
            if (!vote.CanonReferences.Any(r => r.CanonId == rule.Reference.CanonId &&
                string.Equals(r.ContentHash, digest, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Missing evaluated {council} ROM reference.");
            BinaryPrimitives.WriteUInt32LittleEndian(length, checked((uint)original.Length));
            rom.Write(length);
            rom.Write(original);
        }
        return rom.ToArray();
    }
}

[JsonSerializable(typeof(ResultStepReplayLogEntry[]))]
internal partial class BonsaiReplayJson : JsonSerializerContext;
