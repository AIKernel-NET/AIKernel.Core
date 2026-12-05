namespace AIKernel.Core.Tests.Vfs;

using AIKernel.Core.Providers.VfsProvider;
using AIKernel.Dtos.Capabilities;
using AIKernel.Core.Vfs.DependencyInjection;
using AIKernel.Core.Vfs.Local;
using AIKernel.Core.Vfs.Memory;
using AIKernel.Core.Vfs.Web;
using AIKernel.Vfs;
using Microsoft.Extensions.DependencyInjection;

public sealed class VfsDependencyInjectionTests
{
    private sealed class Credentials : IVfsCredentials
    {
        public string? Username => null;
        public string? ApiKey => null;
        public string? Token => null;
        public IReadOnlyDictionary<string, object> Parameters { get; } = new Dictionary<string, object>();
    }

    [Fact]
    public async Task WebProviderOpensAReadableSessionWithoutMutationOrEnumeration()
    {
        using var handler = new RecordingHandler();
        using var client = new HttpClient(handler);
        var provider = new WebGetFileProvider(new WebGetFileProviderOptions
        {
            BaseUri = new Uri("https://example.invalid/content/"),
            CredentialValidator = _ => true
        }, client);
        await using var handle = await provider.OpenSessionAsync(new Credentials());
        var reader = Assert.IsAssignableFrom<IReadableVfsSession>(handle);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => handle.WriteFileAsync("record.txt", [1]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => handle.DeleteAsync("record.txt"));
        Assert.Empty(handler.Methods);
        var invoker = new VfsInvoker([provider]);
        var list = await invoker.InvokeAsync(new CapabilityInvocationRequest(
            "list-web", "aikernel.vfs", "vfs.list", new Dictionary<string, string> { ["path"] = "folder" },
            null, null, new Dictionary<string, string>()), TestContext.Current.CancellationToken);
        Assert.False(list.Succeeded);
        Assert.Equal("VFS_UNSUPPORTED_OPERATION", list.ErrorCode);
        Assert.Empty(handler.Methods);
        var file = await reader.ReadReadableFileAsync("record.txt");
        Assert.Equal("record", await file.ReadAsTextAsync());
        Assert.Equal(new[] { HttpMethod.Get }, handler.Methods);
    }

    [Fact]
    public async Task ReadOnlyLocalSessionRejectsMutationWithoutChangingFiles()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "record.txt");
            var token = TestContext.Current.CancellationToken;
            await File.WriteAllTextAsync(path, "original", token);
            var options = new LocalFileProviderOptions { RootPath = root.FullName, CredentialValidator = _ => true };
            await using var session = await new LocalFileProvider(options).OpenSessionAsync(new Credentials());
            Assert.Equal("original", await (await session.ReadFileAsync("record.txt")).ReadAsTextAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.WriteFileAsync("new.txt", [1]));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.WriteFileAsync("record.txt", [2]));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.DeleteAsync("record.txt"));
            Assert.Equal("original", await File.ReadAllTextAsync(path, token));
            Assert.Equal(new[] { path }, Directory.GetFiles(root.FullName));
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        internal List<HttpMethod> Methods { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Methods.Add(request.Method);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("record")
            });
        }
    }

    [Fact]
    public async Task LocalSessionRejectsRootMutationAndListsFileContentsOnDemand()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var options = new LocalFileProviderOptions(root.FullName, allowWrite: true);
            var provider = new LocalFileProvider(options);
            await Assert.ThrowsAsync<AIKernel.Core.Vfs.Abstractions.VfsAuthenticationFailedException>(() => provider.OpenSessionAsync(new Credentials()));
            options.CredentialValidator = _ => true;
            await using var session = await new LocalFileProvider(options).OpenSessionAsync(new Credentials());
            await Assert.IsAssignableFrom<IWritableVfsSession>(session).WriteFileAsync("sample.bin", [13, 0, 255]);
            var folder = await Assert.IsAssignableFrom<INavigableVfsSession>(session).GetNavigableDirectoryAsync("/");
            var file = Assert.Single(await folder.GetReadableFilesAsync());
            Assert.Equal(3, file.Size);
            Assert.Equal(new byte[] { 13, 0, 255 }, await file.ReadAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Assert.IsAssignableFrom<IDeletableVfsSession>(session).DeleteAsync("."));
            Assert.True(await Assert.IsAssignableFrom<IReadableVfsSession>(session).ExistsAsync("sample.bin"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void AddAIKernelBrowserVfsProviders_RegistersMemoryOnlyByDefault()
    {
        var services = new ServiceCollection();

        services.AddAIKernelBrowserVfsProviders();

        Assert.DoesNotContain(
            services,
            descriptor => descriptor.ServiceType == typeof(LocalFileProvider));

        using var provider = services.BuildServiceProvider();
        var vfsProviders = provider.GetServices<IVfsProvider>().ToArray();

        var vfsProvider = Assert.Single(vfsProviders);
        Assert.IsType<MemoryFileProvider>(vfsProvider);
    }

    [Fact]
    public void AddAIKernelBrowserVfsProviders_RegistersMemoryAndWebGetWithoutLocalFile()
    {
        var services = new ServiceCollection();

        services.AddAIKernelBrowserVfsProviders(
            webGet: options =>
            {
                options.BaseUri = new Uri("https://example.test/");
            });

        Assert.DoesNotContain(
            services,
            descriptor => descriptor.ServiceType == typeof(LocalFileProvider));

        using var provider = services.BuildServiceProvider();
        var vfsProviders = provider.GetServices<IVfsProvider>().ToArray();

        Assert.Contains(vfsProviders, item => item is MemoryFileProvider);
        Assert.Contains(vfsProviders, item => item is WebGetFileProvider);
    }

    [Fact]
    public void AddLocalFileProvider_RegistersConcreteProviderAndContractProvider()
    {
        var services = new ServiceCollection();

        services.AddLocalFileProvider(options =>
        {
            options.RootPath = Path.GetTempPath();
        });

        using var provider = services.BuildServiceProvider();

        var localProvider = provider.GetRequiredService<LocalFileProvider>();
        var vfsProvider = Assert.Single(provider.GetServices<IVfsProvider>());

        Assert.Same(localProvider, vfsProvider);
    }
}
