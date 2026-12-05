using System.Security.Cryptography;
using System.Text.Json;
using AIKernel.Contracts.CapabilityLifecycle;
using AIKernel.Contracts.PackageManagement;
using AIKernel.Core.Capabilities;
using AIKernel.Dtos.Capabilities;
using AIKernel.Enums;
using Samples.Capabilities;

namespace AIKernel.Core.CapabilityLifecycle.Tests;

public sealed class LifecycleTests
{
    private readonly byte[] image;
    private readonly CapabilityRegistration registration;
    private readonly byte[] rom;
    private readonly Dictionary<string, string> metadata = new();
    private readonly CapabilityInvocationRequest request = new("call", "digest", "text.sha256",
        new Dictionary<string, string> { ["text"] = "abc" }, null, "replay", new Dictionary<string, string>());

    public LifecycleTests() : this(typeof(TextDigestInvoker)) { }

    private LifecycleTests(Type entry, string? entryPoint = null)
    {
        image = File.ReadAllBytes(entry.Assembly.Location);
        string hash = Convert.ToHexStringLower(SHA256.HashData(image));
        var descriptor = new CapabilityModuleDescriptor("digest", "Text digest", CapabilityModuleKind.ManagedAssembly,
            CapabilityInvocationMode.AssemblyReference, "1", entryPoint ?? entry.FullName, "digest.dll", hash,
            ["text.sha256"], ["run"], metadata);
        rom = JsonSerializer.SerializeToUtf8Bytes(descriptor);
        var uri = new Uri("https://example.org/catalog");
        var package = new PackageProvenance
        {
            Package = new(new(PackageSourceKind.ProductCatalog, "demo"), "demo.tools", "1"),
            SourceUri = uri,
            Artifact = new() { Uri = uri, Sha256 = new string('a', 64), Format = "zip" },
            CatalogVersion = "1",
            CatalogSha256 = new string('b', 64),
            DigestSource = PackageDigestSource.ProductCatalog,
            DigestReference = "catalog@1"
        };
        var mount = new PackageMountReceipt("mount", "/tools", new InstalledPackage("install", package, [], DateTimeOffset.UnixEpoch),
            DateTimeOffset.UnixEpoch);
        registration = new()
        {
            Descriptor = descriptor,
            Mount = mount,
            RomPath = "digest.rom",
            ImplementationPath = "digest.dll",
            RomSha256 = Convert.ToHexStringLower(SHA256.HashData(rom)),
            ImplementationSha256 = hash
        };
    }

    private ManagedCapabilityHost Host(byte[]? mountedImage = null, byte[]? mountedRom = null, string[]? grants = null,
        Func<CapabilityModuleDescriptor, CapabilityInvocationRequest, bool>? allow = null)
    {
        var host = new ManagedCapabilityHost("policy1", grants ?? ["run"], allow ?? ((_, _) => true));
        Assert.True(host.TryAttach(new MountedCapabilityPackage(registration.Mount, [registration],
            new Dictionary<string, ReadOnlyMemory<byte>> { ["digest.dll"] = mountedImage ?? image, ["digest.rom"] = mountedRom ?? rom })));
        return host;
    }

    private static T Success<T>(CapabilityLifecycleResult<T> result) =>
        Assert.IsType<CapabilityLifecycleResult<T>.Succeeded>(result).Value;
    private static CapabilityLifecycleError Error<T>(CapabilityLifecycleResult<T> result) =>
        Assert.IsType<CapabilityLifecycleResult<T>.Refused>(result).Error;

    private async Task<ActiveCapability> Activate(ManagedCapabilityHost host)
    {
        var registered = Success(await host.RegisterAsync(registration, TestContext.Current.CancellationToken));
        var verified = Success(await host.VerifyAsync(registered.RegistrationId, TestContext.Current.CancellationToken));
        return Success(await host.ActivateAsync(verified.VerificationId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RealManagedAssemblyRequiresVerificationAndStopsAfterDeactivation()
    {
        var host = Host();
        var registered = Success(await host.RegisterAsync(registration, TestContext.Current.CancellationToken));
        Assert.False((await host.InvokeAsync(request, TestContext.Current.CancellationToken)).Succeeded);
        var verified = Success(await host.VerifyAsync(registered.RegistrationId, TestContext.Current.CancellationToken));
        Assert.Equal(registration.ImplementationSha256, verified.ImplementationSha256);
        Assert.False((await host.InvokeAsync(request, TestContext.Current.CancellationToken)).Succeeded);
        var active = Success(await host.ActivateAsync(verified.VerificationId, TestContext.Current.CancellationToken));
        var result = await host.InvokeAsync(request, TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", result.OutputHash);
        Assert.Equal("replay", result.ReplayLogHash);
        Assert.False(host.TryDetach("mount"));
        Assert.Equal(CapabilityLifecycleError.InUse, Error(await host.UnregisterAsync(registered.RegistrationId, TestContext.Current.CancellationToken)));
        Success(await host.DeactivateAsync(active.ActivationId, TestContext.Current.CancellationToken));
        Assert.False((await host.InvokeAsync(request, TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(CapabilityLifecycleError.VerificationExpired, Error(await host.ActivateAsync(verified.VerificationId, TestContext.Current.CancellationToken)));
        Success(await host.UnregisterAsync(registered.RegistrationId, TestContext.Current.CancellationToken));
        Assert.True(host.TryDetach("mount"));
        Assert.Empty(Success(await host.ListAsync(TestContext.Current.CancellationToken)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsDigestMismatch(bool corruptRom)
    {
        var host = corruptRom ? Host(mountedRom: [1]) : Host(mountedImage: [1]);
        var registered = Success(await host.RegisterAsync(registration, TestContext.Current.CancellationToken));
        Assert.Equal(CapabilityLifecycleError.IntegrityMismatch, Error(await host.VerifyAsync(registered.RegistrationId, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task CallerCannotReplaceDescriptorOrMountOrGrantPermissions()
    {
        var host = Host(grants: []);
        Assert.Equal(CapabilityLifecycleError.PolicyDenied, Error(await host.RegisterAsync(registration with
        {
            Descriptor = registration.Descriptor with { RequiredPermissions = [] }
        }, TestContext.Current.CancellationToken)));
        Assert.Equal(CapabilityLifecycleError.PolicyDenied, Error(await host.RegisterAsync(registration with
        {
            Mount = registration.Mount with { LogicalPath = "/other" }
        }, TestContext.Current.CancellationToken)));
        var registered = Success(await host.RegisterAsync(registration, TestContext.Current.CancellationToken));
        metadata["changed"] = "after registration";
        Assert.Empty(registered.Declaration.Descriptor.Metadata);
        Assert.Equal(CapabilityLifecycleError.PolicyDenied, Error(await host.VerifyAsync(registered.RegistrationId, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task SupersededVerificationAndDetachedMountCannotBeActivated()
    {
        var host = Host();
        var reg = Success(await host.RegisterAsync(registration, TestContext.Current.CancellationToken));
        var old = Success(await host.VerifyAsync(reg.RegistrationId, TestContext.Current.CancellationToken));
        var current = Success(await host.VerifyAsync(reg.RegistrationId, TestContext.Current.CancellationToken));
        Assert.Equal(CapabilityLifecycleError.VerificationExpired, Error(await host.ActivateAsync(old.VerificationId, TestContext.Current.CancellationToken)));
        Assert.True(host.TryDetach("mount"));
        Assert.Equal(CapabilityLifecycleError.VerificationExpired, Error(await host.ActivateAsync(current.VerificationId, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task DeniesUnknownOperationAndUnauthorizedCaller()
    {
        var host = Host(allow: (_, _) => false);
        await Activate(host);
        Assert.Equal("OPERATION_UNAVAILABLE", (await host.InvokeAsync(request with { Operation = "other" }, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("POLICY_DENIED", (await host.InvokeAsync(request, TestContext.Current.CancellationToken)).ErrorCode);
    }

    [Fact]
    public async Task ConcurrentDeactivationDrainsAndKeepsMountPinned()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var host = Host(allow: (_, _) => { entered.TrySetResult(); return resume.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); });
        var active = await Activate(host);
        var running = Task.Run(async () => await host.InvokeAsync(request, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(CapabilityLifecycleError.InUse, Error(await host.DeactivateAsync(active.ActivationId, TestContext.Current.CancellationToken)));
            Assert.False((await host.InvokeAsync(request, TestContext.Current.CancellationToken)).Succeeded);
            Assert.False(host.TryDetach("mount"));
        }
        finally { resume.Set(); }
        Assert.True((await running).Succeeded);
        Success(await host.DeactivateAsync(active.ActivationId, TestContext.Current.CancellationToken));
        Assert.True(host.TryDetach("mount"));
    }

    [Fact]
    public async Task VerifierRefusesExistingTypeWithWrongAbiBeforeActivation()
    {
        var fixture = new LifecycleTests(typeof(LifecycleTests));
        var host = fixture.Host();
        var token = TestContext.Current.CancellationToken;
        var registered = Success(await host.RegisterAsync(fixture.registration, token));
        Assert.Equal(CapabilityLifecycleError.Unsupported, Error(await host.VerifyAsync(registered.RegistrationId, token)));
    }

    [Fact]
    public async Task VerifierRejectsAssemblyQualifiedEntryPoint()
    {
        var fixture = new LifecycleTests(typeof(TextDigestInvoker), typeof(TextDigestInvoker).AssemblyQualifiedName);
        var host = fixture.Host();
        var token = TestContext.Current.CancellationToken;
        var registered = Success(await host.RegisterAsync(fixture.registration, token));
        Assert.Equal(CapabilityLifecycleError.Unsupported, Error(await host.VerifyAsync(registered.RegistrationId, token)));
    }

    [Theory]
    [InlineData(typeof(CleanupFailureModule))]
    [InlineData(typeof(AsyncCleanupFailureModule))]
    public async Task CleanupFailurePreservesCompletedResult(Type type)
    {
        var fixture = new LifecycleTests(type);
        var host = fixture.Host();
        await fixture.Activate(host);
        var result = await host.InvokeAsync(fixture.request, TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded);
        Assert.Equal("complete", result.OutputHash);
        Assert.Equal("captured", result.Metadata["module"]);
        Assert.Equal("true", result.Metadata["host.cleanup_failed"]);
    }

    [Fact]
    public async Task CancelledRegistrationDoesNotChangeState()
    {
        var host = Host();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await host.RegisterAsync(registration, new CancellationToken(true)));
        Assert.Empty(Success(await host.ListAsync(TestContext.Current.CancellationToken)));
    }
}
