using System.Text.Json;

namespace AIKernel.Kernel.Inference;

internal sealed record SnapshotShape(Qwen3ModelDefinition Shape,int Vocabulary,float Theta,int Positions)
{
    internal (float[],float) Rotary() => DenseRotary.Create(Shape.HeadSize,Theta,1,Positions);

    internal static SnapshotShape Read(SnapshotFiles files,DenseRegistrationShape requested,int context)
        => SnapshotFamily.Read(files, requested, context);
    internal static Qwen3ModelDefinition Dimensions(JsonElement settings)
    {
        int Get(string key) => settings.GetProperty(key).GetInt32();
        return new(Get("hidden_size"),Get("intermediate_size"),Get("num_attention_heads"),Get("num_key_value_heads"),
            Get("head_dim"),Get("num_hidden_layers"),settings.GetProperty("rms_norm_eps").GetSingle());
    }
}
