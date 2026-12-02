using System.Collections.Immutable;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace AIKernel.Kernel.Inference;

/// <summary>Read-only GGUF mapping. Encoded weights remain shared by the OS page cache.</summary>
internal sealed unsafe class GgufWeights : IDisposable
{
    internal sealed record Tensor(long Offset, int Rows, int Columns, int Type)
    {
        internal int Rank { get; init; } = 2;
        internal int Depth { get; init; } = 1;
        internal int Batch { get; init; } = 1;
        internal GgufTensorEncoding Encoding => GgufTensorEncoding.Get(Type);
        internal long RowByteLength => Encoding.RowBytes(Columns);
        public int RowBytes => checked((int)RowByteLength);
        internal long ByteLength => checked(RowByteLength * Rows * Depth * Batch);
        internal long ElementCount => checked((long)Columns * Rows * Depth * Batch);
        internal ImmutableArray<long> Dimensions => new long[]{Columns,Rows,Depth,Batch}.Take(Rank).ToImmutableArray();
        internal Tensor MatrixSlice(int depth, int batch = 0)
        {
            if((uint)depth>=(uint)Depth||(uint)batch>=(uint)Batch)throw new ArgumentOutOfRangeException(nameof(depth));
            return this with {Offset=checked(Offset+((long)batch*Depth+depth)*Rows*RowByteLength),Depth=1,Batch=1,Rank=2};
        }
    }
    private readonly MemoryMappedFile? map;
    private readonly MemoryMappedViewAccessor? view;
    private readonly FileStream backing;
    private byte* address;
    internal readonly ImmutableDictionary<string, object> Metadata;
    internal readonly ImmutableDictionary<string, Tensor> Tensors;
    internal long Length { get; }
    internal long Parameters { get; }
    internal ModelTemplateAdmission TemplateEvidence { get; }
    internal string[] Tokens => (string[])Metadata["tokenizer.ggml.tokens"];
    internal string[] Merges => (string[])Metadata["tokenizer.ggml.merges"];

    internal GgufWeights(string path, bool mapTensorData = true, Action<FileStream, GgufDirectory>? verifyBacking = null)
        : this(GgufAdmission.OpenStandalone(path, verifyBacking), mapTensorData) { }

    private GgufWeights((FileStream Stream, GgufAdmission Evidence) opened, bool mapTensorData)
        : this(opened.Stream, mapTensorData, opened.Evidence) { }

    internal GgufWeights(FileStream stream, bool mapTensorData, GgufAdmission checkedFile)
    {
        backing = stream;
        try
        {
            var directory = checkedFile.Directory;
            TemplateEvidence = checkedFile.Templates;
            Length=directory.Length;Parameters=directory.Parameters;Metadata=directory.Metadata;Tensors=directory.Tensors;
            // Keep the sharing restrictions on the validated file until the mapping is released.
            if (mapTensorData) view = MapReadOnly(backing, out map, ref address);
        }
        catch { backing.Dispose(); throw; }
    }

    private static MemoryMappedViewAccessor MapReadOnly(FileStream stream, out MemoryMappedFile mapping, ref byte* pointer)
    {
        mapping = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
        try
        {
            var accessor = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            try
            {
                accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
                return accessor;
            }
            catch { accessor.Dispose(); throw; }
        }
        catch { mapping.Dispose(); throw; }
    }

    internal Microsoft.Win32.SafeHandles.SafeFileHandle BackingHandle =>
        view is null ? backing.SafeFileHandle
            : throw new InvalidOperationException("Weight paging requires a checked direct backing handle.");
    internal int Int(string name,int fallback=-1)=>Metadata.TryGetValue(name,out var v)?Convert.ToInt32(v,System.Globalization.CultureInfo.InvariantCulture):fallback;
    internal float Float(string name,float fallback)=>Metadata.TryGetValue(name,out var v)?Convert.ToSingle(v,System.Globalization.CultureInfo.InvariantCulture):fallback;
    internal Tensor Require(string name,int rows,int cols)
    {
        if(!Tensors.TryGetValue(name,out var t)||t.Rank>2||t.Rows!=rows||t.Columns!=cols)throw new InvalidDataException("Tensor shape mismatch: "+name);
        return t;
    }
    internal byte* BytesAt(long offset, int length)
    {
        ObjectDisposedException.ThrowIf(address==null,this);
        // Unsigned bounds reject negative inputs before the remaining byte count is used.
        if ((ulong)offset > (ulong)Length || (ulong)(long)length > (ulong)(Length - offset))throw new ArgumentOutOfRangeException(nameof(offset));
        return address + view!.PointerOffset + offset;
    }
    internal byte* Pointer(Tensor t)
    {
        ObjectDisposedException.ThrowIf(address==null,this);
        if((ulong)t.Offset > (ulong)Length || t.ByteLength > Length - t.Offset)throw new InvalidDataException("Tensor view outside file bounds.");
        return address+view!.PointerOffset+t.Offset;
    }
    // Small immutable parameters retained by the graph, including the per-expert biases.
    internal float[] ReadFloat32(Tensor t)
    {
        if (t.Type != 0 || t.Offset < 0 || t.ByteLength > Length - t.Offset)
            throw new InvalidDataException("Expected an in-bounds F32 tensor.");
        int count = checked((int)t.ElementCount);
        if (view is not null) return new ReadOnlySpan<float>(Pointer(t),count).ToArray();
        var values = new float[count];
        backing.Position = t.Offset;
        backing.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }
    internal float[] Vector(Tensor t)
    {
        if(t is not { Rank: <= 2, Rows: 1, Type: 0 or 1 or 30 })throw new InvalidDataException("Floating point normalization weights required.");
        var result = new float[t.Columns];
        if (view is not null)
        {
            t.Encoding.Decode(new ReadOnlySpan<byte>(Pointer(t), t.RowBytes), result);
        }
        else
        {
            var encoded = new byte[t.RowBytes];
            backing.Position = t.Offset;
            backing.ReadExactly(encoded);
            t.Encoding.Decode(encoded, result);
        }
        return result;
    }
    public void Dispose()
    {
        try
        {
            if (address != null)
            {
                view!.SafeMemoryMappedViewHandle.ReleasePointer();
                address = null;
                view.Dispose();
            }
        }
        finally
        {
            try { map?.Dispose(); }
            finally { backing.Dispose(); }
        }
    }
}
