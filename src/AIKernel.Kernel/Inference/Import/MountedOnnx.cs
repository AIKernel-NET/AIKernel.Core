using System.Globalization;
using System.Text;

namespace AIKernel.Kernel.Inference;

// The accepted ModelProto digest fixes operators, edges, attributes and axes. Derive every
// tensor extent from that protobuf, including inline data, without a generated layout file.
internal static class MountedOnnx
{
    private readonly record struct Field(int Number,int Wire,long Start,long End);

    internal static Dictionary<string,TensorSlice> Read(SnapshotFiles files)
    {
        var stream = files[files.Primary];
        var result = new Dictionary<string,TensorSlice>(StringComparer.Ordinal);
        foreach (var field in Initializers(stream, true))
        {
            var (name,slice) = Initializer(files,field);
            if (name is not ("cos_cache" or "sin_cache")) result.Add(Role(name),slice);
        }
        return result;
    }

    private static IEnumerable<Field> Initializers(FileStream stream, bool requireMessage)
    {
        var graph = Fields(stream, 0, stream.Length).Single(f => f.Number == 7 && (!requireMessage || f.Wire == 2));
        return Fields(stream, graph.Start, graph.End).Where(f => f.Number == 5);
    }

    private static string Role(string name) => name == "model.layers.28.final_norm_layernorm.weight" ? "model.norm.weight" :
        name.Replace(".attn.",".self_attn.",StringComparison.Ordinal).Replace(".MatMul.",".",StringComparison.Ordinal)
            .Replace(".layernorm.",".",StringComparison.Ordinal);

    private static (string,TensorSlice) Initializer(SnapshotFiles files,Field init)
    {
        var graph = files[files.Primary];
        var fields = Fields(graph,init.Start,init.End).ToArray();
        var dims = Dimensions(graph, fields);
        string name = Text(graph,fields.Single(f=>f.Number==8));
        return (name, Slice(files, fields, name, dims));
    }

    private static int[] Dimensions(FileStream graph, Field[] fields)
    {
        var dims = fields.Where(f => f.Number == 1).Select(f => checked((int)Integer(graph,f))).ToArray();
        if (dims.Length is < 1 or > 2 || dims.Any(x => x < 1) || Integer(graph,fields.Single(f=>f.Number==2)) != 1)
            throw new InvalidDataException("Expected an FP32 vector or matrix.");
        return dims;
    }

    private static TensorSlice Slice(SnapshotFiles files, Field[] fields, string name, int[] dims)
    {
        var (file,at,length) = Payload(files,fields);
        bool transpose = name.Contains(".MatMul.weight",StringComparison.Ordinal);
        int rows = dims.Length == 2 ? dims[0] : 1;
        int cols = dims[^1];
        var slice = new TensorSlice(file,at,transpose ? cols : rows,transpose ? rows : cols,false,transpose);
        if (slice.Bytes != length) throw new InvalidDataException("ONNX tensor length mismatch.");
        slice.Check();
        return slice;
    }

    private static (FileStream,long,long) Payload(SnapshotFiles files, Field[] fields)
    {
        var graph = files[files.Primary];
        var raw = fields.SingleOrDefault(f => f.Number == 9);
        if (raw.Number != 0) return (graph,raw.Start,raw.End-raw.Start);
        var external = External(graph, fields);
        string name = Resolve(files.Primary, external["location"]);
        return (files[name],long.Parse(external["offset"],CultureInfo.InvariantCulture),long.Parse(external["length"],CultureInfo.InvariantCulture));
    }

    internal static string ExternalLocation(AIKernel.Vfs.Models.ModelMount mount)
    {
        using var graph = mount.PrimaryFile.Open();
        return ExternalLocation(graph, mount.Primary);
    }

    private static string ExternalLocation(FileStream graph, string primary)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var init in Initializers(graph, false))
        {
            var external = External(graph, Fields(graph, init.Start, init.End));
            if (external.TryGetValue("location", out var location)) names.Add(Resolve(primary, location));
        }
        return names.Count == 1 ? names.Single() : throw new NotSupportedException("Expected one accepted ONNX external data set.");
    }

    private static string Resolve(string primary, string location)
    {
        AIKernel.Vfs.Models.ModelMount.ValidateName(location);
        return primary[..(primary.LastIndexOf('/') + 1)] + location;
    }

    private static Dictionary<string, string> External(FileStream graph, IEnumerable<Field> fields)
        => fields.Where(f => f.Number == 13).Select(f => Fields(graph,f.Start,f.End).ToArray())
            .ToDictionary(pair=>Text(graph,pair.Single(f=>f.Number==1)),pair=>Text(graph,pair.Single(f=>f.Number==2)),StringComparer.Ordinal);

    private static IEnumerable<Field> Fields(FileStream f,long start,long end)
    {
        while (start < end)
        {
            f.Position = start;
            ulong key = Varint(f,end);
            int wire = (int)(key & 7);
            long a = f.Position;
            long b = Finish(f,end,wire,ref a);
            if (key < 8 || b > end || b < a) throw new InvalidDataException("Field exceeds its protobuf message.");
            yield return new(checked((int)(key>>3)),wire,a,b);
            start=b;
        }
    }

    private static long Finish(FileStream f,long end,int wire,ref long start)
    {
        switch (wire)
        {
            case 0: Varint(f,end); return f.Position;
            case 1: return checked(start+8);
            case 2: var size=checked((long)Varint(f,end)); start=f.Position; return checked(start+size);
            case 5: return checked(start+4);
            default: throw new InvalidDataException("Unsupported protobuf wire type.");
        }
    }

    private static string Text(FileStream f,Field field)
    {
        if (field.Wire != 2 || field.End-field.Start > 16384) throw new InvalidDataException("Invalid tensor metadata string.");
        var bytes = new byte[checked((int)(field.End-field.Start))];
        f.Position=field.Start;
        f.ReadExactly(bytes);
        return new UTF8Encoding(false,true).GetString(bytes);
    }

    private static ulong Integer(FileStream f,Field field)
    {
        if (field.Wire != 0) throw new InvalidDataException("Expected a protobuf integer.");
        f.Position=field.Start;
        return Varint(f,field.End);
    }

    private static ulong Varint(FileStream f,long end)
    {
        ulong result=0;
        for (int shift=0;shift<64 && f.Position<end;shift+=7)
        {
            int b=f.ReadByte();
            if (b<0 || shift==63 && b>1) break;
            result |= (ulong)(b&127)<<shift;
            if (b<128) return result;
        }
        throw new InvalidDataException("Invalid protobuf integer.");
    }
}
