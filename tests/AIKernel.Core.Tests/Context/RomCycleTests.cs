using System.Collections.Immutable;
using AIKernel.Abstractions.Rom;
using AIKernel.Core.Context;
using AIKernel.Core.Time;
using AIKernel.Core.Vfs.Web;
using AIKernel.Dtos.Context;
using AIKernel.Dtos.Rom;
using AIKernel.Vfs;

namespace AIKernel.Core.Tests.Context;

public sealed class RomCycleTests
{
    [Theory]
    [InlineData("self")]
    [InlineData("indirect")]
    [InlineData("diamond")]
    public async Task OnlyBackEdgesRejectAssembly(string shape)
    {
        var edges = new Dictionary<string, string[]> {
            ["a"] = shape == "self" ? ["a"] : ["b", "c"],
            ["b"] = [shape == "indirect" ? "a" : "d"], ["c"] = ["d"], ["d"] = []
        };
        var resolver = new DictionaryRomPathResolver(edges.Keys.ToDictionary(id => new RomId(id), id => id));
        var assembler = new ContextAssembler(new Loader(edges), resolver, new SecurityTagContextAssemblyPolicy(["public"]),
            new DefaultContextCollectionFactory(), new DefaultContextHashCalculator());
        using var client = new HttpClient();
        await using var session = new WebGetFileSession("test", new Uri("https://example.invalid/"), client, KernelClock.System());
        var request = new ContextAssemblyRequest(new RomId("a"), null,
            new() { Purpose = "test", Capabilities = [], Metadata = ImmutableDictionary<string, string>.Empty });
        var token = TestContext.Current.CancellationToken;
        if (shape == "diamond")
            Assert.NotNull(await assembler.AssembleAsync(session, request, token));
        else
            Assert.Contains("cycle", (await Assert.ThrowsAsync<ContextAssemblyException>(
                () => assembler.AssembleAsync(session, request, token))).Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Loader(Dictionary<string, string[]> edges) : IRomLoader
    {
        public Task<RomSnapshot> LoadAsync(IVfsSessionHandle session, string path, CancellationToken cancellationToken = default)
            => Task.FromResult(new RomSnapshot { RomId = new(path), SourcePath = path, Body = path, SecurityTags = ["public"],
                Relations = [.. edges[path].Select(id => new RomRelationSnapshot(id, "dependency"))],
                Signature = new("SHA256", "expected", "actual", true), LoadedAtUtc = DateTimeOffset.UnixEpoch,
                AdditionalMetadata = ImmutableDictionary<string, string>.Empty });
    }
}
