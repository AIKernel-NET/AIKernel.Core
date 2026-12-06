using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using AIKernel.Abstractions.Providers;
using AIKernel.Kernel.Inference;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AIKernel.Hosting.DenseModels.Tests;

public sealed class ConfiguredDenseModelsTests
{
    private const long MiB = 1L << 20;

    [Theory]
    [InlineData("ssd", "SSD budget")]
    [InlineData("ram", "RAM budget")]
    [InlineData("single-device", "at least two GPU budgets")]
    [InlineData("sub-page", "at least one 4 MiB page")]
    [InlineData("combined-over", "exceed the VRAM budget")]
    [InlineData("catalog-over", "sufficient catalog VRAM")]
    [InlineData("vram-catalog", "zero catalog VRAM budget")]
    [InlineData("vram-model", "zero model VRAM allowance")]
    [InlineData("npu", "NPU allocation is unavailable")]
    [InlineData("negative", "nonnegative VRAM and NPU")]
    [InlineData("negative-model", "nonnegative VRAM allowance")]
    [InlineData("duplicate-id", "Duplicate model ID")]
    [InlineData("two-models", "Exactly one dense model")]
    [InlineData("no-models", "Exactly one dense model")]
    [InlineData("null-model", "declaration at index 0 is null")]
    [InlineData("directory-escape", "DownloadDirectory resolves outside")]
    [InlineData("file-escape", "ModelFile resolves outside")]
    [InlineData("absent-checkpoint", "unreadable checkpoint")]
    [InlineData("absent-profile", "unreadable checkpoint or registration profile")]
    [InlineData("malformed-profile", "failed Kernel registration")]
    [InlineData("swap-below", "SwapDirectory must not overlap ModelRoot")]
    [InlineData("swap-equal", "SwapDirectory must not overlap ModelRoot")]
    [InlineData("swap-above", "SwapDirectory must not overlap ModelRoot")]
    [InlineData("swap-file", "SwapDirectory is not accessible")]
    public async Task InvalidRegistrationIsRejectedInDirectAndHostedStartup(string scenario, string reason)
    {
        using var files = new CatalogFiles();
        var configuration = files.Invalid(scenario);
        await AssertRejectedAsync(configuration, reason);

        if (scenario == "malformed-profile")
            Assert.Empty(Directory.GetFileSystemEntries(configuration.SwapDirectory));
        else if (scenario is not ("swap-equal" or "swap-above"))
            Assert.False(Directory.Exists(configuration.SwapDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwapRejectsDirectoryLinksIncludingAncestors(bool linkIsAncestor)
    {
        using var files = new CatalogFiles();
        var link = files.CreateSwapLink();
        var swap = linkIsAncestor ? Path.Combine(link, "nested", "swap") : link;
        try
        {
            await AssertRejectedAsync(files.Configuration with { SwapDirectory = swap }, "symbolic link or junction");
            Assert.Empty(Directory.GetFileSystemEntries(files.Configuration.SwapDirectory));
        }
        finally
        {
            Directory.Delete(link, recursive: false);
        }
    }

    [Fact]
    public async Task WindowsLongPathPrefixDoesNotHideSwapOverlap()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("This case uses the Windows long-path prefix.");
            return;
        }

        using var files = new CatalogFiles();
        await AssertRejectedAsync(files.Configuration with { SwapDirectory = @"\\?\" + files.Configuration.ModelRoot },
            "SwapDirectory must not overlap ModelRoot");
    }

    [Fact]
    public async Task AnExclusiveCheckpointLockPreventsAdmissionInEitherEntryPoint()
    {
        using var files = new CatalogFiles();
        using var locked = File.Open(files.Checkpoint, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await AssertRejectedAsync(files.Configuration, "unreadable checkpoint or registration profile");
        Assert.False(Directory.Exists(files.Configuration.SwapDirectory));
    }

    [Fact]
    public async Task StartupRejectsSwapWithoutDirectoryCreationPermission()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("This case exercises the Windows filesystem ACL.");
            return;
        }

        using var files = new CatalogFiles();
        var swap = Directory.CreateDirectory(files.Configuration.SwapDirectory);
        using var identity = WindowsIdentity.GetCurrent();
        var original = swap.GetAccessControl(AccessControlSections.Access);
        var restricted = swap.GetAccessControl(AccessControlSections.Access);
        restricted.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.CreateDirectories, AccessControlType.Deny));
        swap.SetAccessControl(restricted);
        try
        {
            await AssertRejectedAsync(files.Configuration, "SwapDirectory is not writable");
            Assert.Empty(Directory.GetFileSystemEntries(swap.FullName));
        }
        finally
        {
            swap.SetAccessControl(original);
        }
    }

    [Fact]
    public async Task DirectAndGenericHostOpenEquivalentCatalogsAndIsolateSwapDirectories()
    {
        using var files = new CatalogFiles();
        TinyDenseCheckpoint.Write(files.Checkpoint);
        var input = files.Configuration;
        var token = TestContext.Current.CancellationToken;
        var expectedProviderId = "configured-dense:text";

        using (var direct = DenseModelCatalog.Open(input, OpenSyntheticSession, token))
        {
            var directSwap = Assert.Single(Directory.GetDirectories(input.SwapDirectory));
            using (var host = BuildHost(input, (configuration, cancellation) =>
                DenseModelCatalog.Open(configuration, OpenSyntheticSession, cancellation)))
            {
                await host.StartAsync(token);
                Assert.True(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested);

                var hosted = host.Services.GetRequiredService<DenseModelCatalog>();
                Assert.Equal(input.ModelRoot, direct.ModelRoot);
                Assert.Equal(direct.ModelRoot, hosted.ModelRoot);
                Assert.Equal(input.Budget, direct.Budget);
                Assert.Equal(direct.Budget, hosted.Budget);
                Assert.Equal(new FileInfo(files.Checkpoint).Length, direct.RegisteredStorageBytes);
                Assert.Equal(direct.RegisteredStorageBytes, hosted.RegisteredStorageBytes);
                var capacity = Assert.IsType<long>(direct.GetSession("text").WeightCacheCapacityBytes);
                Assert.InRange(capacity, 1, input.Models[0].WeightCacheBytes);
                Assert.Equal(capacity, hosted.GetSession("text").WeightCacheCapacityBytes);
                Assert.Equal(direct.GetSession("text").ExecutionBackend, hosted.GetSession("text").ExecutionBackend);
                Assert.NotSame(direct.GetSession("text"), hosted.GetSession("text"));
                Assert.Throws<KeyNotFoundException>(() => hosted.GetSession("unknown"));

                var provider = Assert.Single(host.Services.GetServices<IModelProvider>(), provider => provider.ProviderId == expectedProviderId);
                Assert.Equal(expectedProviderId, DenseModelHostingExtensions.GetProviderId("text"));
                Assert.True(await provider.IsAvailableAsync());
                var capabilities = provider.GetCapabilities();
                Assert.Equal(["chat.local"], capabilities.SupportedOperations);
                Assert.Equal(["text"], capabilities.SupportedDataTypes);
                Assert.False(capabilities.SupportsEmbedding);

                var hostedSwap = Assert.Single(Directory.GetDirectories(input.SwapDirectory), path => path != directSwap);
                Assert.True(Directory.Exists(directSwap));
                Assert.True(Directory.Exists(hostedSwap));
                await host.StopAsync(token);
            }
            Assert.Equal(directSwap, Assert.Single(Directory.GetDirectories(input.SwapDirectory)));
        }

        Assert.Empty(Directory.GetFileSystemEntries(input.SwapDirectory));
    }

    private static DenseModelSession OpenSyntheticSession(AdmittedDenseModel model, GgufMemoryOptions memory)
    {
        // Synthetic weights use the standalone constructor. Public callers always use the Kernel's verification catalog.
#pragma warning disable CS0618
        return new Qwen3CpuModel(model.Checkpoint, model.Source.CpuThreads, model.Source.ContextTokens, "auto", memory);
#pragma warning restore CS0618
    }

    private static async Task AssertRejectedAsync(DenseModelConfiguration configuration, string reason)
    {
        var token = TestContext.Current.CancellationToken;
        var directError = Assert.Throws<InvalidDataException>(() => DenseModelCatalog.Open(configuration, token));
        Assert.Contains(reason, directError.Message);

        IHost? host = null;
        try
        {
            var hostedError = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            {
                host = BuildHost(configuration);
                await host.StartAsync(token);
            });
            Assert.Contains(reason, hostedError.Message);
            if (host is not null)
                Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested);
        }
        finally
        {
            host?.Dispose();
        }
    }

    private static IHost BuildHost(DenseModelConfiguration configuration,
        Func<DenseModelConfiguration, CancellationToken, DenseModelCatalog>? open = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var core = builder.Services.AddAIKernelCore(builder.Configuration);
        if (open is null)
            core.WithConfiguredDenseModels(_ => configuration);
        else
            core.WithConfiguredDenseModels(_ => configuration, open);
        return builder.Build();
    }

    private sealed class CatalogFiles : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("aikernel-binding-");
        public DenseModelConfiguration Configuration { get; }
        public string Checkpoint { get; }

        public CatalogFiles()
        {
            var models = _root.CreateSubdirectory("models");
            var download = models.CreateSubdirectory("download");
            Checkpoint = Path.Combine(download.FullName, "model.gguf");
            File.WriteAllBytes(Checkpoint, new byte[128]);
            var profile = Path.Combine(_root.FullName, "invalid-profile.json");
            File.WriteAllText(profile, "{");
            Configuration = new DenseModelConfiguration
            {
                ModelRoot = models.FullName,
                SwapDirectory = Path.Combine(_root.FullName, "swap"),
                Budget = new ModelTierBudget { SsdBytes = MiB, RamBytes = 1024 * MiB, VramBytes = 0, NpuBytes = 0 },
                Models = [new DenseModelSource
                {
                    ModelId = "text", DownloadDirectory = "download", ModelFile = "model.gguf", RegistrationFile = profile,
                    WeightCacheBytes = 128 * MiB, RuntimeReserveBytes = 128 * MiB, VramBytes = 0,
                    CpuThreads = 1, ContextTokens = 64, MaxOutputTokens = 16
                }]
            };
        }

        public DenseModelConfiguration Invalid(string scenario)
        {
            var source = Configuration.Models[0];
            var budget = Configuration.Budget;
            return scenario switch
            {
                "ssd" => Configuration with { Budget = budget with { SsdBytes = 127 } },
                "ram" => Configuration with { Budget = budget with { RamBytes = 256 * MiB } },
                "single-device" => WithDevices(8, 8, new() { [0] = 8 * MiB }, "pool"),
                "sub-page" => WithDevices(8, 8, new() { [0] = MiB, [1] = 4 * MiB }),
                "combined-over" => WithDevices(8, 8, new() { [0] = 8 * MiB, [1] = 4 * MiB }),
                "catalog-over" => WithDevices(4, 8, new() { [0] = 4 * MiB, [1] = 4 * MiB }),
                "vram-catalog" => Configuration with { Budget = budget with { VramBytes = MiB } },
                "vram-model" => Configuration with { Models = [source with { VramBytes = MiB }] },
                "npu" => Configuration with { Budget = budget with { NpuBytes = MiB } },
                "negative" => Configuration with { Budget = budget with { VramBytes = -1 } },
                "negative-model" => Configuration with { Models = [source with { VramBytes = -1 }] },
                "duplicate-id" => Configuration with { Models = [source, source with { ModelId = "TEXT" }] },
                "two-models" => WithSecondModel(source),
                "no-models" => Configuration with { Models = [] },
                "null-model" => Configuration with { Models = [null!] },
                "directory-escape" => Configuration with { Models = [source with { DownloadDirectory = "../download" }] },
                "file-escape" => Configuration with { Models = [source with { ModelFile = "../model.gguf" }] },
                "absent-checkpoint" => Configuration with { Models = [source with { ModelFile = "missing.gguf" }] },
                "absent-profile" => Configuration with { Models = [source with { RegistrationFile = source.RegistrationFile + ".missing" }] },
                "malformed-profile" => Configuration,
                "swap-below" => Configuration with { SwapDirectory = Path.Combine(Configuration.ModelRoot, "download", "swap") },
                "swap-equal" => Configuration with { SwapDirectory = Configuration.ModelRoot },
                "swap-above" => Configuration with { SwapDirectory = _root.FullName },
                "swap-file" => Configuration with { SwapDirectory = source.RegistrationFile },
                _ => throw new ArgumentException("Unknown test scenario.", nameof(scenario))
            };
        }

        private DenseModelConfiguration WithDevices(int catalog, int model, Dictionary<int, long> limits, string placement = "auto") =>
            Configuration with
            {
                Budget = Configuration.Budget with { VramBytes = catalog * MiB },
                Models = [Configuration.Models[0] with { VramBytes = model * MiB, CudaPageBudgets = limits, Placement = placement }]
            };

        public string CreateSwapLink()
        {
            Directory.CreateDirectory(Configuration.SwapDirectory);
            var link = Path.Combine(_root.FullName, "swap-link");
            if (OperatingSystem.IsWindows())
            {
                // Junctions exercise the Windows reparse-point check without requiring symlink privilege.
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/d /v:off /c mklink /J \"%AIKERNEL_TEST_LINK%\" \"%AIKERNEL_TEST_LINK_TARGET%\"") { CreateNoWindow = true };
                start.Environment["AIKERNEL_TEST_LINK"] = link;
                start.Environment["AIKERNEL_TEST_LINK_TARGET"] = Configuration.SwapDirectory;
                using var command = Process.Start(start)!;
                command.WaitForExit();
                Assert.Equal(0, command.ExitCode);
            }
            else
                Directory.CreateSymbolicLink(link, Configuration.SwapDirectory);
            return link;
        }

        private DenseModelConfiguration WithSecondModel(DenseModelSource source)
        {
            var directory = Directory.CreateDirectory(Path.Combine(Configuration.ModelRoot, "second"));
            File.Copy(Checkpoint, Path.Combine(directory.FullName, source.ModelFile));
            return Configuration with { Models = [source, source with { ModelId = "other", DownloadDirectory = "second" }] };
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
