using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AIKernel.Contracts.PackageManagement;

namespace AIKernel.Core.Packages;

/// <summary>Stores authoritative installation and mount receipts atomically in an operator-owned local VFS directory.</summary>
public sealed partial class PackageStore : IPackageRepositoryRegistry, IPackageInstaller, IPackageMountTable, ISharedPackageCache
{
    internal const int MaxBytes = 128 * 1024 * 1024;
    private readonly string area;
    private readonly Func<PackageRepository, IPackageSource> sourceFactory;
    private sealed record State(List<PackageRepository> Repositories, List<InstalledPackage> Installed, List<PackageMountReceipt> Mounts);
    private sealed class Refusal(PackageFailure reason) : Exception { internal PackageFailure Reason => reason; }

    /// <summary>Opens the private package area. The caller controls filesystem access and the allowed source transport.</summary>
    public PackageStore(string directory, Func<PackageRepository, IPackageSource> sourceFactory)
    {
        area = Path.GetFullPath(directory);
        this.sourceFactory = sourceFactory;
        CheckPath(area);
        Directory.CreateDirectory(area);
    }

    private static void CheckPath(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
        {
            var item = new FileInfo(p);
            if (item.LinkTarget != null || (File.Exists(p) || Directory.Exists(p)) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                throw new Refusal(PackageFailure.PolicyDenied);
        }
    }

    private string Local(string name) { var p = Path.Combine(area, name); CheckPath(p); return p; }
    private static T Require<T>(PackageResult<T> result) => result is PackageResult<T>.Succeeded ok ? ok.Value :
        throw new Refusal(((PackageResult<T>.Refused)result).Reason);
    private static void Demand(bool pass, PackageFailure reason) { if (!pass) throw new Refusal(reason); }
    private static bool Identifier(string? id) => id is { Length: >0 and <=128 } && id.Split('.').All(s =>
        s.Length != 0 && char.IsAsciiLetterOrDigit(s[0]) && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    private static bool Https(Uri? u) => u is { IsAbsoluteUri:true, Scheme:"https", UserInfo:"", Fragment:"", Query:"" };
    private static bool Hash(string? s) => s is { Length:64 } && s.All(char.IsAsciiHexDigitLower);
    private static string Id() => Guid.NewGuid().ToString("N");

    private async ValueTask<PackageResult<T>> Run<T>(bool save, Func<State,CancellationToken,ValueTask<T>> action, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var gate = new FileStream(Local("store.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var path=Local("state.json");
            var state=File.Exists(path) ? JsonSerializer.Deserialize<State>(await File.ReadAllBytesAsync(path,token))
                ?? throw new InvalidDataException("Empty package state.") : new State([],[],[]);
            if (state.Repositories is null || state.Installed is null || state.Mounts is null)
                throw new InvalidDataException("Invalid package state.");
            var result=await action(state,token);
            if(save)
            {
                var tmp=Local(Id()+".tmp");
                try
                {
                    using (var output=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {
                        await JsonSerializer.SerializeAsync(output,state,cancellationToken:token);
                        output.Flush(true);
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(tmp,path,true);
                }
                finally { File.Delete(tmp); }
            }
            return new PackageResult<T>.Succeeded(result);
        }
        catch(Refusal e) { return new PackageResult<T>.Refused(e.Reason); }
        catch(HttpRequestException) { return new PackageResult<T>.Refused(PackageFailure.SourceUnavailable); }
        catch(Exception e) when(e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { return new PackageResult<T>.Refused(PackageFailure.StorageFailure); }
    }

    /// <inheritdoc/>
    public ValueTask<PackageResult<PackageRepository>> AddAsync(PackageRepository repository,CancellationToken cancellationToken=default)
        => Run(true,(s,_)=>{
            Demand(Identifier(repository.Id) && Https(repository.CatalogUri),PackageFailure.InvalidInput);
            Demand(!s.Repositories.Any(r=>r.Id.Equals(repository.Id,StringComparison.OrdinalIgnoreCase)),PackageFailure.StateConflict);
            s.Repositories.Add(repository);return ValueTask.FromResult(repository);
        },cancellationToken);
    /// <inheritdoc/>
    public ValueTask<PackageResult<IReadOnlyList<PackageRepository>>> ListAsync(CancellationToken cancellationToken=default)
        => Run<IReadOnlyList<PackageRepository>>(false,(s,_)=>ValueTask.FromResult<IReadOnlyList<PackageRepository>>(s.Repositories),cancellationToken);
    /// <inheritdoc/>
    public ValueTask<PackageResult<PackageRepository>> RemoveAsync(string repositoryId,CancellationToken cancellationToken=default)
        => Run(true,(s,_)=>{
            var r=s.Repositories.Find(x=>x.Id==repositoryId) ?? throw new Refusal(PackageFailure.NotFound);
            s.Repositories.Remove(r);return ValueTask.FromResult(r);
        },cancellationToken);

    private string Blob(string digest)
    {
        Demand(Hash(digest),PackageFailure.IntegrityFailure);return Local(digest+".blob");
    }
    private static void ValidateBytes(PackageArtifact artifact,byte[] bytes)
    {
        Demand(bytes.Length>0 && (artifact.SizeBytes==null || artifact.SizeBytes==bytes.Length) &&
            Convert.ToHexStringLower(SHA256.HashData(bytes))==artifact.Sha256,PackageFailure.IntegrityFailure);
    }
    private async ValueTask<byte[]> Bytes(PackageArtifact a,CancellationToken ct)
    {
        var path=Blob(a.Sha256);
        Demand(File.Exists(path),PackageFailure.NotFound);
        var data=await BoundedRead(File.OpenRead(path),ct);ValidateBytes(a,data);return data;
    }
    private static async ValueTask<byte[]> BoundedRead(Stream source,CancellationToken ct)
    {
        using(source)
        using(var output=new MemoryStream())
        {
            var chunk=new byte[81920];int count;
            while ((count=await source.ReadAsync(chunk,ct))!=0)
            {
                Demand(output.Length+count<=MaxBytes,PackageFailure.InvalidInput);
                await output.WriteAsync(chunk.AsMemory(0,count),ct);
            }
            return output.ToArray();
        }
    }
    private async ValueTask<CachedPackageArtifact> Store(PackageProvenance p,Stream stream,CancellationToken ct)
    {
        var artifact=p.Artifact;var path=Blob(artifact.Sha256);var temp=Local(Id()+".part");
        try
        {
            long size=0;
            using(var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                var chunk=new byte[81920];int n;
                while((n=await stream.ReadAsync(chunk,ct))!=0)
                {
                    size+=n;Demand(size<=MaxBytes,PackageFailure.InvalidInput);hash.AppendData(chunk,0,n);
                    await output.WriteAsync(chunk.AsMemory(0,n),ct);
                }
                Demand(size>0 && (artifact.SizeBytes==null || size==artifact.SizeBytes) &&
                    Convert.ToHexStringLower(hash.GetHashAndReset())==artifact.Sha256,PackageFailure.IntegrityFailure);
                output.Flush(true);
            }
            ct.ThrowIfCancellationRequested();File.Move(temp,path,true);
            return new(artifact.Sha256,size,"cache/"+artifact.Sha256);
        }
        finally { File.Delete(temp); }
    }
    /// <inheritdoc/>
    public ValueTask<PackageResult<CachedPackageArtifact>> StoreAsync(PackageProvenance provenance,Stream encodedArtifact,CancellationToken cancellationToken=default)
        =>Run(false,(_,ct)=>Store(provenance,encodedArtifact,ct),cancellationToken);
    /// <inheritdoc/>
    public ValueTask<PackageResult<Stream>> OpenReadAsync(PackageArtifact expectedArtifact,CancellationToken cancellationToken=default)
        =>Run<Stream>(false,async (_,ct)=>new MemoryStream(await Bytes(expectedArtifact,ct),false),cancellationToken);
}
