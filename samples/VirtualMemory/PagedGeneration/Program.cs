using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AIKernel.Kernel.Inference;

if (args.Length < 5)
    throw new ArgumentException("Usage: PagedGeneration MODEL_ID PROFILE GGUF SWAP MODE [ORDINAL=MiB ...]; modes: cpu, cuda, auto, pool.");
const long MiB = 1L << 20;
var registration = DenseModelRegistration.Parse(File.ReadAllText(args[1]), args[0]);
var memory = new GgufMemoryOptions
{
    MaximumResidentBytes = 3072 * MiB, WeightCacheBytes = 384 * MiB, RuntimeReserveBytes = 512 * MiB,
    SwapDirectory = args[3]
};
var budgets = args.Skip(5).Select(item => item.Split('=')).ToDictionary(
    pair => int.Parse(pair[0], CultureInfo.InvariantCulture),
    pair => checked(long.Parse(pair[1], CultureInfo.InvariantCulture) * MiB));
if (args[4] is not ("pool" or "auto") && budgets.Count != 0) throw new ArgumentException("Automatic and pooled modes accept per-device limits.");
var start = Stopwatch.GetTimestamp();
using var runtime = args[4] switch
{
    "cpu" => registration.OpenSession(args[2], 4, 512, memory, 0),
    "cuda" => registration.OpenSession(args[2], 4, 512, null, 1536 * MiB),
    "auto" => registration.OpenCudaAutoSession(args[2], 4, 512, memory, budgets),
    "pool" => registration.OpenCudaPagedSession(args[2], 4, 512, memory, budgets),
    _ => throw new ArgumentException("Unknown mode.")
};
if (args[4] == "cuda" && runtime.ExecutionBackend != "cuda-matrix-offload" ||
    args[4] == "pool" && runtime.ExecutionBackend != "cuda-paged-multi-gpu")
    throw new InvalidOperationException("Requested accelerator was not selected.");
Console.WriteLine(JsonSerializer.Serialize(new { runtime.ExecutionBackend, openMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds }));
const string system = "Read the sentence and answer with the city name only.";
const string prompt = "The meeting will take place in Kyoto. Which city is hosting the meeting?";
string? digest = null;
for (int pass = 0; pass < 4; pass++)
{
    start = Stopwatch.GetTimestamp();
    var result = await runtime.GenerateBenchmarkAsync(system, prompt, 16);
    var wall = Stopwatch.GetElapsedTime(start);
    digest ??= result.GeneratedTokenSha256;
    var usage = runtime.GetDevicePageUsage();
    if (result.OutputTokens != 16 || string.IsNullOrEmpty(digest) || result.GeneratedTokenSha256 != digest ||
        args[4] == "pool" && (usage.Count != budgets.Count || usage.Any(slot => slot.ResidentBytes <= 0 || slot.PeakBytes > slot.BudgetBytes)))
        throw new InvalidDataException("Token sequence or resident page acceptance failed.");
    Console.WriteLine(JsonSerializer.Serialize(new { pass, warmup = pass == 0, wallMs = wall.TotalMilliseconds,
        result.InputTokens, result.OutputTokens, result.PrefillMilliseconds, result.DecodeMilliseconds,
        result.PrefillForwardTokens, result.DecodeForwardTokens, result.GeneratedTokenSha256, usage, runtime.WeightBackingBytesRead }));
}
