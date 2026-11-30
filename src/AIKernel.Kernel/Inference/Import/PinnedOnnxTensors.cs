using System.Globalization;

namespace AIKernel.Kernel.Inference;

/// <summary>Reads the compiled layout associated with a pinned ONNX graph.</summary>
internal static class PinnedOnnxTensors
{
    internal static Dictionary<string, TensorSlice> ReadOnnx(SnapshotFiles files)
    {
        // The reviewed graph digest pins every edge, operator, attribute and dynamic axis.
        // A modified graph fails verification before this compiled layout can be used.
        using var stream = SnapshotFiles.Resource("onnx-layout.tsv");
        using var reader = new StreamReader(stream);
        var tensors = new Dictionary<string, TensorSlice>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line) AddOnnx(tensors, files, line.Split('\t'));
        return tensors;
    }

    private static void AddOnnx(Dictionary<string, TensorSlice> tensors, SnapshotFiles files, string[] columns)
    {
        string name = columns[0];
        var slice = OnnxPayload(files, columns);
        if (name is "cos_cache" or "sin_cache") return;
        name = name.Replace(".attn.", ".self_attn.").Replace(".MatMul.", ".").Replace(".layernorm.", ".");
        if (name == "model.layers.28.final_norm_layernorm.weight") name = "model.norm.weight";
        tensors.Add(name, slice);
    }
    private static TensorSlice OnnxPayload(SnapshotFiles files, string[] columns)
    {
        int rows = int.Parse(columns[1], CultureInfo.InvariantCulture);
        int cols = int.Parse(columns[2], CultureInfo.InvariantCulture);
        bool transpose = columns[0].Contains(".MatMul.weight", StringComparison.Ordinal);
        var slice = new TensorSlice(files[columns[3]], long.Parse(columns[4], CultureInfo.InvariantCulture),
            transpose ? cols : rows, transpose ? rows : cols, false, transpose);
        slice.Check();
        return slice;
    }
}
