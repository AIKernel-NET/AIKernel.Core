using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using AIKernel.Abstractions.Context;
using AIKernel.Abstractions.Rom;
using AIKernel.Core.Context;
using AIKernel.Core.Rom;
using AIKernel.Core.Time;
using AIKernel.Dtos.Rom;
using AIKernel.Dtos.Vfs;
using AIKernel.Providers.Standard.FileSystem;
using AIKernel.Vfs;
using Microsoft.Extensions.DependencyInjection;

namespace ConfiguredInference;

// The operator's system prompt becomes a ROM in a separate, in-memory context VFS.
internal sealed class ConsoleRom
{
    internal const string ProviderId = "providers.fs.memory";
    internal static readonly RomId Id = new("configured-inference");
    private const string Path = "/configured-inference.md";
    private string? _fileHash;
    private readonly MemoryFileSystemProvider _files;
    internal VfsCredentials Credentials { get; }

    public ConsoleRom()
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Credentials = new VfsCredentials { Token = token };
        _files = new MemoryFileSystemProvider
        {
            CredentialValidator = supplied => string.Equals(supplied.Token, token, StringComparison.Ordinal)
        };
    }

    internal static void AddServices(IServiceCollection services)
    {
        services.AddSingleton<ConsoleRom>();
        services.AddSingleton<IVfsProvider>(sp => sp.GetRequiredService<ConsoleRom>()._files);
        services.AddSingleton<IRomPathResolver>(new DictionaryRomPathResolver(new Dictionary<RomId, string> { [Id] = Path }));
        services.AddSingleton<IRomLoader>(sp => sp.GetRequiredService<ConsoleRom>().CreateLoader(sp));
    }

    private RomLoader CreateLoader(IServiceProvider services)
    {
        var hash = _fileHash ?? throw new InvalidOperationException("Prepare the operator ROM before resolving Kernel.");
        return new RomLoader(services.GetRequiredService<IMarkdownFrontMatterParser>(),
            services.GetRequiredService<IRomSignatureVerifier>(), new Dictionary<string, string> { [Path] = hash },
            services.GetRequiredService<IKernelClock>());
    }

    internal async Task PrepareAsync(IServiceProvider services, string systemPrompt, CancellationToken cancellationToken)
    {
        var body = systemPrompt.ReplaceLineEndings("\n");
        var verifier = services.GetRequiredService<IRomSignatureVerifier>();
        var digest = await verifier.VerifyAsync(new RomSnapshotCandidate
        {
            RomId = Id,
            SourcePath = Path,
            Body = body,
            ExpectedHash = "",
            SecurityTags = ["internal"],
            Relations = [],
            AdditionalMetadata = ImmutableDictionary<string, string>.Empty
        }, cancellationToken);

        var markdown = $"---\nrom_id: {Id.Value}\nsecurity:\n  tags: [internal]\nsignature:\n  hash: '{digest.ActualHash}'\n---\n{body}";
        // Pin the bytes from the trusted operator configuration before writing to VFS.
        _fileHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(markdown)));
        await _files.InitializeAsync();
        _files.WriteText(Path, markdown);
    }
}
