using System.Text.Json;

namespace AIKernel.Kernel.Inference;

internal static class SnapshotFamily
{
    internal const string SmolId = "smollm2-135m-instruct";
    internal const string SmolRevision = "12fd25f77366fa6b3b4b768ec3050bf629380bac";

    internal static void CheckMetadata(JsonElement config)
    {
        if (!config.GetProperty("tie_word_embeddings").GetBoolean())
            throw new InvalidDataException("Unsupported untied output.");
    }

    internal static string ModelId(JsonElement config) => config.GetProperty("model_type").GetString() switch
    {
        "qwen3" => "qwen3-0.6b",
        "llama" => SmolId,
        _ => throw new NotSupportedException("No verified standard dense family for this architecture.")
    };

    internal static GgufByteBpe Bpe(JsonElement root, bool skipMissingBytes)
    {
        var model = root.GetProperty("model");
        if (model.GetProperty("type").GetString() != "BPE") throw new NotSupportedException("Expected byte BPE.");
        var table = SnapshotTokenizer.Vocabulary(root, model);
        var merges = model.GetProperty("merges").EnumerateArray().Select(SnapshotTokenizer.Merge).ToArray();
        return new GgufByteBpe(table, merges, skipMissingBytes);
    }

    internal static IDenseChatTokenizer Tokenizer(SnapshotFiles files)
    {
        using var config = files.Json("config.json");
        if (ModelId(config.RootElement) != SmolId) return SnapshotTokenizer.Create(files);
        using var json = files.Json("tokenizer.json");
        return SmolTokenizer(json.RootElement);
    }

    private static SmolChatTokenizer SmolTokenizer(JsonElement root) =>
        new(Bpe(root, skipMissingBytes: true), root.GetProperty("added_tokens").EnumerateArray()
            .Where(t => t.GetProperty("special").GetBoolean()).Select(t => t.GetProperty("id").GetInt32()).ToHashSet());

    internal static Qwen3ModelDefinition Shape(JsonElement c)
    {
        if (c.TryGetProperty("head_dim", out _)) return SnapshotShape.Dimensions(c);
        int Get(string name) => c.GetProperty(name).GetInt32();
        int width = Get("hidden_size"), heads = Get("num_attention_heads");
        return new(width, Get("intermediate_size"), heads, Get("num_key_value_heads"), width / heads,
            Get("num_hidden_layers"), c.GetProperty("rms_norm_eps").GetSingle());
    }

    internal static SnapshotShape Read(SnapshotFiles files, DenseRegistrationShape requested, int context)
    {
        using var config=files.Json("config.json");
        var settings=config.RootElement;
        int positions=settings.GetProperty("max_position_embeddings").GetInt32();
        if (context>positions || !settings.GetProperty("tie_word_embeddings").GetBoolean())
            throw new InvalidDataException("Unsupported context or untied output.");
        return new(requested.Bind(Shape(settings)),settings.GetProperty("vocab_size").GetInt32(),
            settings.GetProperty("rope_theta").GetSingle(),positions);
    }

    internal static string Revision(DenseRegistrationDocument d) => (d.ReaderId, d.ModelId) switch
    {
        ("safetensors", SmolId) => SmolRevision,
        ("safetensors", "qwen3-0.6b") => "c1899de289a04d12100db370d81485cdf75e47ca",
        ("onnx", "qwen3-0.6b") => "79346d370dfae34801d26993fda9ae2372900fd0",
        _ => string.Empty
    };
}

internal sealed class SmolRoles(Dictionary<string, TensorSlice> tensors, SnapshotMatrixStore store) : SnapshotRoles(tensors, store)
{
    internal override float[] Vector(string name, int width) =>
        name.EndsWith(".self_attn.q_norm.weight", StringComparison.Ordinal) || name.EndsWith(".self_attn.k_norm.weight", StringComparison.Ordinal)
            ? [] : base.Vector(name, width);
}
