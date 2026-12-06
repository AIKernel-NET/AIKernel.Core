using System.IO.Compression;
using System.Xml.Linq;
using AIKernel.Contracts.PackageManagement;

namespace AIKernel.Core.Packages;

internal static class PackageArchive
{
    internal static Dictionary<string,ReadOnlyMemory<byte>> Read(byte[] archive,PackageProvenance provenance)
    {
        using var zip=new ZipArchive(new MemoryStream(archive,false),ZipArchiveMode.Read);
        var files=new Dictionary<string,ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total=0;
        if(zip.Entries.Count>8192)throw new InvalidDataException("Too many archive entries.");
        foreach(var e in zip.Entries)
        {
            var path=e.FullName.TrimEnd('/');
            if(path.Length is 0 or >1024 || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl) ||
                path.Split('/').Any(x=>x is "" or "." or "..") || !paths.Add(path) ||
                ((e.ExternalAttributes>>16)&0xF000)==0xA000 || (e.ExternalAttributes&0x400)!=0)
                throw new InvalidDataException("Invalid archive entry.");
            if(e.FullName.EndsWith('/'))continue;
            if(e.Length>PackageStore.MaxBytes-total)throw new InvalidDataException("Archive exceeds expanded limit.");
            total+=e.Length;
            using var stream=e.Open();var bytes=new byte[checked((int)e.Length)];stream.ReadExactly(bytes);
            if(stream.ReadByte()!=-1)throw new InvalidDataException("Archive size mismatch.");
            files.Add(path,bytes);
        }
        if(files.Count==0)throw new InvalidDataException("Empty package.");
        var identity=provenance.Package;
        if(identity.Source.Kind==PackageSourceKind.NuGet)
        {
            var specs=files.Where(k=>!k.Key.Contains('/') && k.Key.EndsWith(".nuspec",StringComparison.OrdinalIgnoreCase)).ToArray();
            if(specs.Length!=1)throw new InvalidDataException("Expected one NuGet manifest.");
            using var xml=new MemoryStream(specs[0].Value.ToArray(),false);
            var root=XDocument.Load(xml).Root;
            var ns=root?.Name.Namespace ?? XNamespace.None;var metadata=root?.Element(ns+"metadata");
            if(!string.Equals((string?)metadata?.Element(ns+"id"),identity.Id,StringComparison.OrdinalIgnoreCase) ||
                (string?)metadata?.Element(ns+"version")!=identity.Version)throw new InvalidDataException("NuGet identity mismatch.");
        }
        if(identity.Source.Kind==PackageSourceKind.PyPi)
        {
            var metas=files.Where(k=>k.Key.Split('/').Length==2 && k.Key.EndsWith(".dist-info/METADATA",StringComparison.Ordinal)).ToArray();
            if(metas.Length!=1)throw new InvalidDataException("Expected one wheel manifest.");
            var meta=System.Text.Encoding.UTF8.GetString(metas[0].Value.Span).Replace("\r\n","\n").Split("\n\n")[0].Split('\n');
            static string Normalize(string s)=>System.Text.RegularExpressions.Regex.Replace(s,"[-_.]+","-").ToLowerInvariant();
            if(!meta.Any(l=>l.StartsWith("Name: ") && Normalize(l[6..])==Normalize(identity.Id)) || !meta.Contains("Version: "+identity.Version))
                throw new InvalidDataException("Wheel identity mismatch.");
        }
        return files;
    }
}
