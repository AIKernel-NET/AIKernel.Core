namespace AIKernel.Kernel.Inference;

internal static class DenseTensorChecks
{
    internal static void Gguf(GgufWeights file, DenseRegistrationShape shape)
    {
        int vocabulary = file.Tokens.Length;
        file.Require("token_embd.weight",vocabulary,shape.Width);
        file.Require("output_norm.weight",1,shape.Width);
        if (file.ContainsOutput()) file.Require("output.weight",vocabulary,shape.Width);
        int count = 2 + (file.ContainsOutput() ? 1 : 0);
        for (int i=0; i<shape.Layers; ++i)
            foreach (var role in Roles(shape))
            {
                file.Require($"blk.{i}." + role.Gguf, role.Rows, role.Columns);
                ++count;
            }
        if (file.Tensors.Count != count) throw new InvalidDataException("Unexpected tensors in the dense GGUF graph.");
    }

    internal static void Snapshot(Dictionary<string,TensorSlice> tensors,DenseRegistrationShape shape,int vocab,bool headNorms = true)
    {
        var pending = new Dictionary<string,TensorSlice>(tensors,StringComparer.Ordinal);
        Take(pending,"model.embed_tokens.weight",vocab,shape.Width);
        if (pending.ContainsKey("lm_head.weight")) Take(pending,"lm_head.weight",vocab,shape.Width);
        Take(pending,"model.norm.weight",1,shape.Width);
        for (int i=0;i<shape.Layers;i++)
            CheckLayer(pending, shape, i, headNorms);
        if (pending.Count != 0) throw new InvalidDataException("Unexpected tensors in the dense snapshot.");
    }

    private static void CheckLayer(Dictionary<string,TensorSlice> pending, DenseRegistrationShape shape, int layer, bool headNorms)
    {
        foreach (var role in Roles(shape))
            if (headNorms || !IsHeadNorm(role.Hf)) Take(pending, $"model.layers.{layer}." + role.Hf, role.Rows, role.Columns);
    }

    private static bool IsHeadNorm(string hfName) =>
        hfName is "self_attn.q_norm.weight" or "self_attn.k_norm.weight";

    private static void Take(Dictionary<string,TensorSlice> tensors,string name,int rows,int columns)
    {
        if (!tensors.Remove(name,out var s) || s.Rows != rows || s.Columns != columns)
            throw new InvalidDataException("Snapshot shape mismatch: " + name);
    }

    private static (string Gguf,string Hf,int Rows,int Columns)[] Roles(DenseRegistrationShape s)
    {
        int q=checked(s.Heads*s.HeadSize),kv=checked(s.KvHeads*s.HeadSize);
        return [
            ("attn_q.weight","self_attn.q_proj.weight",q,s.Width), ("attn_k.weight","self_attn.k_proj.weight",kv,s.Width),
            ("attn_v.weight","self_attn.v_proj.weight",kv,s.Width), ("attn_output.weight","self_attn.o_proj.weight",s.Width,q),
            ("ffn_gate.weight","mlp.gate_proj.weight",s.Hidden,s.Width), ("ffn_up.weight","mlp.up_proj.weight",s.Hidden,s.Width),
            ("ffn_down.weight","mlp.down_proj.weight",s.Width,s.Hidden), ("attn_norm.weight","input_layernorm.weight",1,s.Width),
            ("ffn_norm.weight","post_attention_layernorm.weight",1,s.Width), ("attn_q_norm.weight","self_attn.q_norm.weight",1,s.HeadSize),
            ("attn_k_norm.weight","self_attn.k_norm.weight",1,s.HeadSize)];
    }
}
