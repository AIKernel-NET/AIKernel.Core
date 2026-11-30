namespace AIKernel.Kernel.Inference;

internal static class SnapshotValidation
{
    internal static void RequireTied(TensorSlice a, TensorSlice b)
    {
        if (a.Bfloat != b.Bfloat) throw new InvalidDataException("Tied tensor type mismatch.");
        var left = new byte[65536]; var right = new byte[left.Length];
        for (long pos=0;pos<a.Bytes;pos+=left.Length)
        {
            int n=(int)Math.Min(left.Length,a.Bytes-pos);
            a.ReadExactly(left.AsSpan(0,n),a.Offset+pos); b.ReadExactly(right.AsSpan(0,n),b.Offset+pos);
            if (!left.AsSpan(0,n).SequenceEqual(right.AsSpan(0,n))) throw new InvalidDataException("Tied weights differ.");
        }
    }
    internal static void CheckDigest(string value)
    {
        if (value is not { Length: 64 } || !value.All(Uri.IsHexDigit)) throw new InvalidDataException("Expected a SHA-256 digest.");
    }
    internal static SnapshotWeights OpenValidated(string path, DenseRegistrationDocument profile, int context, GgufMemoryOptions? memory)
    {
        try { return SnapshotWeights.Open(path,profile,context,memory); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or FormatException or OverflowException or InvalidOperationException)
        { throw new InvalidDataException("Invalid registered snapshot structure.",ex); }
    }
}
