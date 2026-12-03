using System.Text.RegularExpressions;

namespace AIKernel.Kernel.Inference;

/// <summary>CPU-paged Llama 3 8B Instruct graph with the original unscaled rotary embedding.</summary>
public sealed class Llama3PagedGraph : IModelRegistration<DenseModelSession>
{
    /// <inheritdoc/>
    public DenseModelSession OpenSession(string path, int threads = 4, int context = 256,
        GgufMemoryOptions? memory = null, long? deviceBudgetBytes = null)
    {
        if (memory is null || deviceBudgetBytes is > 0 or < 0)
            throw new NotSupportedException("Llama 3 8B requires a paged host memory budget and zero device budget.");
        return new DenseModelSession(new DenseCheckpoint(path, Llama3: true), threads, context, null, 0,
            instructionSet: "auto", memory: memory);
    }

    internal static Qwen3ModelDefinition Shape(GgufWeights file, int context)
    {
        if (file.Metadata.GetValueOrDefault("general.architecture") is not "llama" ||
            file.Metadata.GetValueOrDefault("tokenizer.ggml.pre") is not "llama-bpe" ||
            file.Tokens.Length != 128256 || file.Int("llama.embedding_length") != 4096 ||
            file.Int("llama.feed_forward_length") != 14336 || file.Int("llama.block_count") != 32 ||
            file.Int("llama.attention.head_count") != 32 || file.Int("llama.attention.head_count_kv") != 8 ||
            file.Float("llama.rope.freq_base", 0) != 500000 || file.Int("llama.context_length") != 8192 ||
            context is < 1 or > 8192 || file.Metadata.GetValueOrDefault("llama.rope.scaling.type") is not (null or "none") ||
            file.Float("llama.attention.layer_norm_rms_epsilon", 0) != 1e-5f || file.Tensors.Count != 291 ||
            file.Tensors.Values.Any(t => t.Rank > 2 || (t.Rank == 2 ? t.Type != 8 : t.Type != 0)))
            throw new NotSupportedException("Expected unscaled Llama 3 8B Instruct, Q8_0 matrices, F32 norms and Llama 3 BPE. Check the variant and import again.");
        return new(4096, 14336, 32, 8, 128, 32, 1e-5f);
    }
}

internal sealed class Llama3ChatTokenizer : IDenseChatTokenizer
{
    private static readonly Regex Pieces = new(
        @"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly GgufByteBpe bpe;
    private readonly int bos, header, endHeader, eot, eos;

    internal Llama3ChatTokenizer(GgufWeights file)
    {
        bpe = new(file);
        bos = bpe.SpecialToken("<|begin_of_text|>");
        header = bpe.SpecialToken("<|start_header_id|>");
        endHeader = bpe.SpecialToken("<|end_header_id|>");
        eot = bpe.SpecialToken("<|eot_id|>");
        eos = bpe.SpecialToken("<|end_of_text|>");
    }

    public List<int> Encode(string text) => bpe.Encode(text, Pieces, unicodeScalars: true);
    private void Header(List<int> ids, string role)
    {
        ids.Add(header);
        ids.AddRange(Encode(role));
        ids.Add(endHeader);
        ids.AddRange(Encode("\n\n"));
    }
    public List<int> Prefix(string system)
    {
        var ids = new List<int> { bos };
        Header(ids, "system");
        ids.AddRange(Encode(system.Trim()));
        ids.Add(eot);
        return ids;
    }
    public List<int> Chat(string system, string user)
    {
        var ids = Prefix(system);
        Header(ids, "user");
        ids.AddRange(Encode(user.Trim()));
        ids.Add(eot);
        Header(ids, "assistant");
        return ids;
    }
    public bool IsStopToken(int id) => id == eot || id == eos;
    public string DecodeReply(List<int> tokens) => bpe.Decode(tokens.Where(id => id < 128000)).Trim();
}
