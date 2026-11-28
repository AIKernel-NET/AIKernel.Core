using AIKernel.Kernel.Inference;
using AIKernel.Vfs.Models;

namespace AIKernel.Core.Tests.Inference;

public sealed class ModelMountTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();

    [Fact]
    public void MountSharesValidatedBytesAndReleasesLastReader()
    {
        var path = Path.Combine(root.FullName, "copy.gguf");
        File.WriteAllBytes(path, "GGUFsample"u8.ToArray());
        var table = new ModelMountTable();
        using var first = table.Register(root.FullName, null, m => m.Primary, default);
        using var second = first.Retain();
        first.Dispose();
        Span<byte> read = stackalloc byte[4];
        Assert.Equal(4, second.Mount.Files["copy.gguf"].Read(4, read));
        Assert.True(read.SequenceEqual("samp"u8));
        second.Dispose();
        Assert.Throws<ObjectDisposedException>(() => second.Retain());
    }

    [Fact]
    public void IdenticalAliasesCoalesceAndAmbiguityDoesNotPoisonTable()
    {
        byte[] data = "GGUFsample"u8.ToArray();
        string first = Path.Combine(root.FullName, "a.gguf");
        string alias = Path.Combine(root.FullName, "b.gguf");
        File.WriteAllBytes(first, data);
        File.WriteAllBytes(alias, "GGUFother!"u8.ToArray());
        var table = new ModelMountTable();
        Assert.Throws<InvalidDataException>(() => table.Register(root.FullName, null, m => m.Primary, default));
        File.WriteAllBytes(alias, data);
        using var accepted = table.Register(root.FullName, null, m => m.Primary, default);
        Assert.Single(accepted.Mount.Files);
        using var duplicate = table.Register(root.FullName, null, m => m.Primary, default);
        Assert.Same(accepted.Mount, duplicate.Mount);
    }

    [Fact]
    public void LibrarySkipsInvalidSiblingAndCancelsCleanly()
    {
        var org = root.CreateSubdirectory("org");
        var valid = org.CreateSubdirectory("valid");
        var invalid = org.CreateSubdirectory("invalid");
        File.WriteAllBytes(Path.Combine(valid.FullName,"model.gguf"), "GGUFsample"u8.ToArray());
        File.WriteAllText(Path.Combine(invalid.FullName,"model.gguf"), "invalid data");
        var table = new ModelMountTable();
        ModelMountTable.Lease Register(string p) => table.Register(p, null, m => m.Primary, default);
        var rejected = new List<string>();
        using var lease = ModelLibrary.Select(root.FullName, Register, default, (p, _) => rejected.Add(p));
        Assert.Equal(valid.FullName, lease.Mount.Root);
        Assert.Equal(invalid.FullName, Assert.Single(rejected));
        Assert.Throws<OperationCanceledException>(() => ModelLibrary.Select(root.FullName, Register, new CancellationToken(true)));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"weight_map\":null}")]
    [InlineData("{\"weight_map\":{\"tensor\":42}}")]
    public void InvalidShardIndexRejectsOnlyItsOwnModel(string index)
    {
        var org = root.CreateSubdirectory("org");
        var broken = org.CreateSubdirectory("a-broken");
        File.WriteAllText(Path.Combine(broken.FullName, "model.safetensors.index.json"), index);
        var valid = org.CreateSubdirectory("z-valid");
        File.WriteAllBytes(Path.Combine(valid.FullName, "model.gguf"), "GGUFsample"u8.ToArray());
        var table = new ModelMountTable();
        var token = TestContext.Current.CancellationToken;
        ModelMountTable.Lease Register(string path) => table.Register(path, null, m => m.Primary, token);

        Assert.Throws<InvalidDataException>(() => MountedDense.Register(broken.FullName, token));
        var rejected = new List<string>();
        using var selected = ModelLibrary.Select(root.FullName, Register, token, (path, _) => rejected.Add(path));
        Assert.Equal(valid.FullName, selected.Mount.Root);
        Assert.Equal(broken.FullName, Assert.Single(rejected));
    }

    [Fact]
    public void AmbiguityReleasesBothMountsAndAnEmptyLibraryPreservesCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        var table = new ModelMountTable();
        var leases = new List<ModelMountTable.Lease>();
        ModelMountTable.Lease Register(string path)
        {
            var lease = table.Register(path, null, m => m.Primary, token);
            leases.Add(lease);
            return lease;
        }
        Assert.Throws<OperationCanceledException>(() => ModelLibrary.Select(root.FullName, Register, new CancellationToken(true)));
        var org = root.CreateSubdirectory("org");
        foreach (string name in new[] { "first", "second" })
            File.WriteAllBytes(Path.Combine(org.CreateSubdirectory(name).FullName, "model.gguf"), "GGUFsample"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => ModelLibrary.Select(root.FullName, Register, token));
        Assert.Equal(2, leases.Count);
        Assert.All(leases, lease => Assert.Throws<ObjectDisposedException>(() => lease.Retain()));
    }

    [Fact]
    public void NotesAtLibraryRootDoNotHideModelsAndMetadataIdentifiesSnapshots()
    {
        var model = root.CreateSubdirectory("org").CreateSubdirectory("model");
        File.WriteAllText(Path.Combine(root.FullName, "README.md"), "Local collection");
        File.WriteAllBytes(Path.Combine(model.FullName, "model.gguf"), "GGUFsample"u8.ToArray());
        Assert.True(ModelLibrary.IsRoot(root.FullName));
        model.CreateSubdirectory("docs");
        Assert.False(ModelLibrary.IsRoot(model.FullName));
        File.WriteAllText(Path.Combine(root.FullName, "config.json"), "{}");
        Assert.False(ModelLibrary.IsRoot(root.FullName));
    }

    [Fact(SkipType = typeof(ModelRegistrationTests), SkipUnless = nameof(ModelRegistrationTests.HasBonsai),
        Skip = "Requires the canonical Bonsai GGUF.")]
    public void CanonicalBonsaiRegistrationRecordsVerificationWithoutSupplementingDeclaredValues()
    {
        var path = Environment.GetEnvironmentVariable("AIKERNEL_TEST_BONSAI_GGUF")!;
        using var lease = MountedDense.Register(path, TestContext.Current.CancellationToken);
        var registered = Assert.IsType<MountedDocument>(lease.Descriptor);
        var record = Assert.IsType<RotarySupplement>(registered.Rotary);
        Assert.False(record.Applied);
        Assert.Empty(record.Additions);
        Assert.Equal("3d7c6c90dd98717a203adb22d5eacd2581850e40aa5327e144b97766cae5f7e3", record.Weights);
        Assert.Equal(registered.WeightsSha256, record.Weights);
        Assert.Equal("ed16a0026fab27592a42c433ed80f5b5b0acd7ea58682a63a1b9f57c715ccaa1", record.ValuesSha256);
        using var raw = new GgufWeights(path, false);
        Assert.Equal(record.Epsilon, Assert.IsType<float>(raw.Metadata["qwen3.attention.layer_norm_rms_epsilon"]));
        Assert.Equal(record.Theta, Assert.IsType<float>(raw.Metadata["qwen3.rope.freq_base"]));
    }

    [Fact]
    public void LibraryRetainsMachineReadableDigestRejectionAlongsideOtherInvalidCandidates()
    {
        var org = root.CreateSubdirectory("org");
        org.CreateSubdirectory("bad-index");
        org.CreateSubdirectory("unknown-gguf");
        string digest = new('a', 64);
        var token = TestContext.Current.CancellationToken;
        ModelMountTable.Lease Register(string candidate)
        {
            if (Path.GetFileName(candidate) == "bad-index") throw new InvalidDataException("Bad index");
            throw ModelRejections.UnknownGguf(digest);
        }

        var error = Assert.Throws<InvalidDataException>(() => ModelLibrary.Select(root.FullName, Register, token));
        Assert.Equal("unregistered_gguf_digest", error.Data[ModelRejections.Reason]);
        Assert.Equal(digest, error.Data[ModelRejections.Digest]);
        Assert.IsType<NotSupportedException>(error.InnerException);
    }

    [Theory]
    [InlineData("../file")]
    [InlineData("dir/../file")]
    [InlineData("/file")]
    [InlineData("a:b")]
    public void AssetNamesCannotEscapeMount(string name) =>
        Assert.Throws<InvalidDataException>(() => ModelMount.ValidateName(name));

    public void Dispose() => root.Delete(true);
}
