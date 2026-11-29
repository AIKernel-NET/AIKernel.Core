using CtgEvidence;
using System.Security.Cryptography;
using System.Text.Json;
using AIKernel.Dtos.Governance;
using AIKernel.Enums.Governance;
using AIKernel.Kernel.Inference;

if (args.Length != 4)
    throw new ArgumentException("Expected model.gguf, rom/governance, case.json and a private output directory.");
using var input = JsonDocument.Parse(File.ReadAllBytes(args[2]));
var item = input.RootElement;
var rules = new Dictionary<CouncilKind, BonsaiCouncilRule>();
foreach (var role in new[]{CouncilKind.Logos,CouncilKind.Ethos,CouncilKind.Pathos})
{
    var name = $"council.{role.ToString().ToLowerInvariant()}.monolith.md";
    var bytes = File.ReadAllBytes(Path.Combine(args[1], name));
    rules.Add(role, BonsaiCouncilRule.FromUtf8(bytes, new CanonReference
    {
        CanonId="Canon.CTG.Monolith.Council."+role, Path="rom/governance/"+name,
        ContentHash=Convert.ToHexStringLower(SHA256.HashData(bytes))
    }));
}
using var evaluator = BonsaiCtgCouncilEvaluator.CreateForGovernedOperations(args[0],rules);
var id=item.GetProperty("id").GetString()!;
var request=new CouncilEvaluationRequest
{
    OperationId=id,StepId="council",TraceId=id,
    InputFacts=item.GetProperty("facts").Deserialize<Dictionary<string,string>>()!
};
var requirements=item.GetProperty("hostRequirements").EnumerateObject().ToDictionary(p=>p.Name,
    p=>Enum.Parse<BonsaiCtgEvidenceAvailability>(p.Value.GetString()!));
var expectedGate = item.GetProperty("expectedGate").GetBoolean();
using var archive = new EvidenceArchive(args[3]);
var result=await evaluator.EvaluateProposalTraceAsync(request,item.GetProperty("proposal").GetString()!,
    new(requirements),archive.StagingRoot);
if (!result.IsSuccess) throw new InvalidOperationException(result.Error!.Message);
var trace=result.Value!;
var dir = archive.Commit(trace, expectedGate);
Console.WriteLine($"{dir} {trace.DecisionKind} {trace.ReplayLogHash}");
