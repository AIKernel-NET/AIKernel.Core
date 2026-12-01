using System.Text;

namespace AIKernel.Hosting.DenseModels.Tests;

internal static class TinyDenseCheckpoint
{
    // One structurally valid Qwen3 layer with zero F32 weights. Admission tests never require model downloads.
    internal static void Write(string path)
    {
        const int width = 128, head = 32, heads = 4, kvHeads = 2;
        string[] tokens = ["<|im_end|>", "<|im_start|>", "<think>", "</think>", .. ByteAlphabet()];
        (string Name, int Rows, int Columns)[] tensors =
        [
            ("token_embd.weight", tokens.Length, width), ("output_norm.weight", 1, width),
            ("blk.0.attn_q.weight", width, width), ("blk.0.attn_k.weight", head * kvHeads, width),
            ("blk.0.attn_v.weight", head * kvHeads, width), ("blk.0.attn_output.weight", width, width),
            ("blk.0.attn_norm.weight", 1, width), ("blk.0.attn_q_norm.weight", 1, head),
            ("blk.0.attn_k_norm.weight", 1, head), ("blk.0.ffn_norm.weight", 1, width),
            ("blk.0.ffn_gate.weight", width, width), ("blk.0.ffn_up.weight", width, width),
            ("blk.0.ffn_down.weight", width, width)
        ];
        (string Key, uint Value)[] integers =
        [
            ("qwen3.embedding_length", width), ("qwen3.feed_forward_length", width), ("qwen3.block_count", 1),
            ("qwen3.attention.head_count", heads), ("qwen3.attention.head_count_kv", kvHeads),
            ("qwen3.attention.key_length", head), ("qwen3.context_length", 64), ("tokenizer.ggml.eos_token_id", 0)
        ];

        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("GGUF"u8);
        writer.Write(3u);
        writer.Write((ulong)tensors.Length);
        writer.Write((ulong)integers.Length + 5);
        MetadataText(writer, "general.architecture", "qwen3");
        MetadataText(writer, "tokenizer.ggml.model", "gpt2");
        MetadataText(writer, "tokenizer.ggml.pre", "qwen2");
        MetadataStrings(writer, "tokenizer.ggml.tokens", tokens);
        MetadataStrings(writer, "tokenizer.ggml.merges", []);
        foreach (var (key, value) in integers)
        {
            WriteString(writer, key);
            writer.Write(4u); // UINT32
            writer.Write(value);
        }

        ulong offset = 0;
        foreach (var (name, rows, columns) in tensors)
        {
            WriteString(writer, name);
            writer.Write(rows == 1 ? 1u : 2u);
            writer.Write((ulong)columns);
            if (rows != 1) writer.Write((ulong)rows);
            writer.Write(0u); // F32
            writer.Write(offset);
            offset += (ulong)(rows * columns * sizeof(float));
        }

        const int alignment = 32;
        long padding = (alignment - stream.Position % alignment) % alignment;
        stream.SetLength(stream.Position + padding + (long)offset);
    }

    private static void MetadataText(BinaryWriter writer, string key, string value)
    {
        WriteString(writer, key);
        writer.Write(8u); // STRING
        WriteString(writer, value);
    }

    private static IEnumerable<string> ByteAlphabet()
    {
        int next = 256;
        for (int value = 0; value < 256; value++)
            yield return ((char)(value is >= 33 and <= 126 or >= 161 and <= 172 or >= 174 and <= 255 ? value : next++)).ToString();
    }

    private static void MetadataStrings(BinaryWriter writer, string key, string[] values)
    {
        WriteString(writer, key);
        writer.Write(9u); // ARRAY
        writer.Write(8u); // STRING
        writer.Write((ulong)values.Length);
        foreach (var value in values) WriteString(writer, value);
    }

    private static void WriteString(BinaryWriter writer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        writer.Write((ulong)bytes.Length);
        writer.Write(bytes);
    }
}
