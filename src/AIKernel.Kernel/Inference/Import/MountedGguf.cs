using System.Text.Json;
using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

internal static class MountedGguf
{
    internal static DenseRegistrationDocument Inspect(ModelMount mount)
    {
        var asset = mount.PrimaryFile;
        using var stream = asset.Open();
        var admitted = GgufAdmission.Read(stream, mount);
        var supplement = RotarySupplement.Verify(asset.Digest, admitted.Directory);
        using var file = new GgufWeights(stream, false, admitted.ApplyRotarySupplement(supplement));
        return Describe(mount, file, supplement, admitted.Templates);
    }

    private static MountedDocument Describe(ModelMount mount, GgufWeights file, RotarySupplement supplement, ModelTemplateAdmission templates)
    {
        var shape = ReadShape(file, supplement.Epsilon);
        CheckConfig(mount, shape, supplement.ConfigSha256, supplement.Theta);
        return CreateDocument(mount, file, supplement.Weights, shape, supplement, templates);
    }

    private static DenseRegistrationShape ReadShape(GgufWeights file, float epsilon)
    {
        int head = file.Tensors["blk.0.attn_q_norm.weight"].Columns;
        var s = new DenseRegistrationShape(file.Int("qwen3.embedding_length"), file.Int("qwen3.feed_forward_length"),
            file.Int("qwen3.attention.head_count"), file.Int("qwen3.attention.head_count_kv"), head, file.Int("qwen3.block_count"), epsilon);
        s.Bind(GgufDenseShape.Read(file,64,false,false));
        ValidateHeader(file, s);
        DenseTensorChecks.Gguf(file, s);
        return s;
    }

    private static void CheckConfig(ModelMount mount, DenseRegistrationShape s, string configDigest, float theta)
    {
        if (!mount.Files.TryGetValue("config.json", out var asset)) return;
        using var config = mount.Json("config.json");
        s.Bind(MountedSnapshot.ConfigShape(config.RootElement));
        if (!MatchesConfig(config.RootElement, theta) || asset.Digest != configDigest)
            throw new InvalidDataException("GGUF and companion configuration disagree.");
    }

    private static bool MatchesConfig(JsonElement config, float theta)
        => config.GetProperty("model_type").GetString() == "qwen3" && config.GetProperty("rope_theta").GetSingle() == theta;

    private static MountedDocument CreateDocument(ModelMount mount, GgufWeights file, string digest, DenseRegistrationShape s,
        RotarySupplement supplement, ModelTemplateAdmission templates)
    {
        return new MountedDocument(new("bonsai-1.7b",digest,"gguf","qwen2-bpe-1",digest,
            Convert.ToHexStringLower(EmbeddedTokenizerDigest.Compute(file)),s), mount, supplement, templates);
    }

    internal static GgufWeights OpenFile(string path, bool map, DenseModelRegistration? registration,
        Action<FileStream, GgufDirectory>? verifyBacking)
    {
        if (registration is null) return new GgufWeights(path, map, verifyBacking);
        if (registration._document is MountedDocument mounted) return mounted.OpenGguf(map);
        throw new InvalidDataException("Registered GGUF models must pass VFS admission before opening weights.");
    }

    private static void ValidateHeader(GgufWeights f,DenseRegistrationShape s)
    {
        if (f.Int("qwen3.attention.key_length",s.HeadSize) != s.HeadSize ||
            f.Int("qwen3.attention.value_length",s.HeadSize) != s.HeadSize)
            throw new InvalidDataException("Declared key/value width differs from norm and projection tensors.");
        _ = new QwenTokenizer(f);
    }
}
