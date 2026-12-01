using AIKernel.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AIKernel.Hosting.DenseModels.Tests;

public sealed class ConfiguredDenseModelsTests
{
    private const long MiB = 1L << 20;

    [Theory]
    [InlineData("ssd", "SSD budget")]
    [InlineData("ram", "RAM budget")]
    [InlineData("vram", "VRAM budget")]
    [InlineData("npu", "NPU allocation is unavailable")]
    [InlineData("negative", "nonnegative VRAM and NPU")]
    [InlineData("duplicate-id", "Duplicate model ID")]
    [InlineData("duplicate-directory", "duplicate or overlapping")]
    [InlineData("directory-escape", "DownloadDirectory resolves outside")]
    [InlineData("file-escape", "ModelFile resolves outside")]
    [InlineData("absent-checkpoint", "unreadable checkpoint")]
    [InlineData("absent-profile", "unreadable checkpoint or registration profile")]
    [InlineData("malformed-profile", "failed Kernel registration")]
    public void InvalidRegistrationFailsClosed(string scenario, string reason)
    {
        using var files = new CatalogFiles();
        var registration = files.Invalid(scenario);
        var error = Assert.Throws<InvalidDataException>(() => DenseModelCatalog.Open(registration, TestContext.Current.CancellationToken));
        Assert.Contains(reason, error.Message);
        if (scenario != "malformed-profile") Assert.False(Directory.Exists(registration.SwapDirectory));
    }

    [Fact]
    public async Task StartupUsesTheSameValidationBeforeStarting()
    {
        using var files = new CatalogFiles();
        var input = files.Invalid("ssd");
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var services = new ServiceCollection();
        services.AddAIKernelCore(settings).WithConfiguredDenseModels(_ => input);
        using var provider = services.BuildServiceProvider();
        var startup = Assert.Single(provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>());
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await startup.StartingAsync(TestContext.Current.CancellationToken));
        Assert.Contains("SSD budget", error.Message);
        Assert.False(Directory.Exists(input.SwapDirectory));
    }

    [Fact]
    public void AnExclusiveCheckpointLockPreventsAdmission()
    {
        using var files = new CatalogFiles();
        var input = files.Invalid("malformed-profile");
        using var locked = File.Open(Path.Combine(input.ModelRoot, "download", "model.gguf"), FileMode.Open,
            FileAccess.ReadWrite, FileShare.None);
        var error = Assert.Throws<InvalidDataException>(() => DenseModelCatalog.Open(input, TestContext.Current.CancellationToken));
        Assert.Contains("unreadable checkpoint or registration profile", error.Message);
        Assert.False(Directory.Exists(input.SwapDirectory));
    }

    private sealed class CatalogFiles : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("aikernel-binding-");
        private readonly DenseModelConfiguration _configuration;

        public CatalogFiles()
        {
            var models = _root.CreateSubdirectory("models");
            var download = models.CreateSubdirectory("download");
            File.WriteAllBytes(Path.Combine(download.FullName, "model.gguf"), new byte[128]);
            var profile = Path.Combine(_root.FullName, "invalid-profile.json");
            File.WriteAllText(profile, "{");
            _configuration = new(models.FullName, Path.Combine(_root.FullName, "swap"),
                new ModelTierBudget(1024, 512 * MiB, 0, 0),
                [new DenseModelSource("text", "download", "model.gguf", profile, 128 * MiB, 256 * MiB, 0, 4, 512, 16)]);
        }

        public DenseModelConfiguration Invalid(string scenario)
        {
            var source = _configuration.Models[0];
            var budget = _configuration.Budget;
            return scenario switch
            {
                "ssd" => _configuration with { Budget = budget with { SsdBytes = 127 } },
                "ram" => _configuration with { Budget = budget with { RamBytes = 384 * MiB } },
                "vram" => _configuration with { Models = [source with { VramBytes = MiB }] },
                "npu" => _configuration with { Budget = budget with { NpuBytes = MiB } },
                "negative" => _configuration with { Budget = budget with { VramBytes = -1 } },
                "duplicate-id" => _configuration with { Models = [source, source with { ModelId = "TEXT" }] },
                "duplicate-directory" => _configuration with
                {
                    Budget = budget with { RamBytes = 1024 * MiB }, Models = [source, source with { ModelId = "other" }]
                },
                "directory-escape" => _configuration with { Models = [source with { DownloadDirectory = "../download" }] },
                "file-escape" => _configuration with { Models = [source with { ModelFile = "../model.gguf" }] },
                "absent-checkpoint" => _configuration with { Models = [source with { ModelFile = "missing.gguf" }] },
                "absent-profile" => _configuration with { Models = [source with { RegistrationFile = source.RegistrationFile + ".missing" }] },
                "malformed-profile" => _configuration,
                _ => throw new ArgumentException("Unknown test scenario.", nameof(scenario))
            };
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
