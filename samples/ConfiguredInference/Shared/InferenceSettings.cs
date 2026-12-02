using AIKernel.Hosting;
using AIKernel.Kernel.Inference;
using Microsoft.Extensions.Configuration;

namespace ConfiguredInference;

// The application owns its JSON keys and defaults.
internal sealed class InferenceSettings
{
    public string ModelRoot { get; set; } = "";
    public string ModelFile { get; set; } = "";
    public string RegistrationFile { get; set; } = "";
    public string ModelId { get; set; } = "";
    public string SwapDirectory { get; set; } = "";
    public int HostResidentMiB { get; set; }
    public int RamWeightCacheMiB { get; set; }
    public int RuntimeReserveMiB { get; set; }
    public int VramBudgetMiB { get; set; }
    public int SsdBudgetMiB { get; set; } = 512;
    public int NpuBudgetMiB { get; set; }
    public int CpuThreads { get; set; } = 4;
    public int ContextTokens { get; set; } = 512;
    public int MaxNewTokens { get; set; } = 32;
    public string SystemPrompt { get; set; } = "Answer briefly in the user's language.";
    public string Prompt { get; set; } = "";

    public static InferenceSettings Read(IConfiguration configuration)
    {
        var settings = configuration.GetRequiredSection("Inference")
            .Get<InferenceSettings>(binder => binder.ErrorOnUnknownConfiguration = true)
            ?? throw new InvalidOperationException("The Inference section is empty.");
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.SystemPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.Prompt);
        return settings;
    }

    public DenseModelConfiguration ToModelConfiguration(string configurationDirectory)
    {
        const long MiB = 1L << 20;
        var download = Path.GetDirectoryName(ModelFile);
        var checkpoint = Path.GetFileName(ModelFile);
        return new DenseModelConfiguration
        {
            ModelRoot = Absolute(ModelRoot, configurationDirectory),
            SwapDirectory = Absolute(SwapDirectory, configurationDirectory),
            Budget = new ModelTierBudget
            {
                SsdBytes = SsdBudgetMiB * MiB,
                RamBytes = HostResidentMiB * MiB,
                VramBytes = VramBudgetMiB * MiB,
                NpuBytes = NpuBudgetMiB * MiB
            },
            Models = [new DenseModelSource
            {
                ModelId = ModelId,
                DownloadDirectory = string.IsNullOrEmpty(download) ? "." : download,
                ModelFile = checkpoint,
                RegistrationFile = Absolute(RegistrationFile, configurationDirectory),
                WeightCacheBytes = RamWeightCacheMiB * MiB,
                RuntimeReserveBytes = RuntimeReserveMiB * MiB,
                VramBytes = VramBudgetMiB * MiB,
                CpuThreads = CpuThreads,
                ContextTokens = ContextTokens,
                MaxOutputTokens = MaxNewTokens
            }]
        };
    }

    private static string Absolute(string path, string directory) =>
        string.IsNullOrWhiteSpace(path) ? path : Path.GetFullPath(path, directory);

    public static async Task<int> RunAsync(string[] args, Func<string, Task> run)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Usage: dotnet run --project <Direct|Hosted> -- <appsettings.json>");
            return 2;
        }

        try
        {
            await run(Path.GetFullPath(args[0]));
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or FormatException or InvalidOperationException or NotSupportedException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
    public void PrintDiagnostics(DenseModelCatalog catalog, DenseModelSession session)
    {
        Console.Error.WriteLine($"model={ModelId} backend={session.ExecutionBackend} device_budget_bytes={catalog.Budget.VramBytes}");
        Console.Error.WriteLine($"model_root={catalog.ModelRoot} registered_storage_bytes={catalog.RegisteredStorageBytes}");
        if (session.WeightCacheCapacityBytes is long capacity && session.WeightBackingBytesRead is long reads)
        {
            Console.Error.WriteLine($"ram_weight_cache_bytes={capacity} weight_backing_bytes_read={reads}");
        }
    }
}
