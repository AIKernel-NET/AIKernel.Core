using AIKernel.Contracts.PackageManagement;
using AIKernel.Contracts.CapabilityLifecycle;
using AIKernel.Core.Capabilities;
using AIKernel.Dtos.Capabilities;
using System.Text.Json;

namespace AIKernel.Core.Packages;

public sealed partial class PackageStore
{
    /// <inheritdoc/>
    public ValueTask<PackageResult<PackageMountReceipt>> MountAsync(string installationId,string logicalPath,CancellationToken cancellationToken=default)
        =>Run(true,async(s,ct)=>{
            Demand(logicalPath.StartsWith('/') && logicalPath.Length<=512 && logicalPath[1..].Split('/').All(Identifier),PackageFailure.InvalidInput);
            var i=s.Installed.Find(x=>x.InstallationId==installationId) ?? throw new Refusal(PackageFailure.NotFound);
            Demand(i.DependencyInstallationIds.All(id=>s.Mounts.Any(m=>m.Installation.InstallationId==id)),PackageFailure.InUse);
            _=PackageArchive.Read(await Bytes(i.Provenance.Artifact,ct),i.Provenance);
            var prior=s.Mounts.Find(x=>x.LogicalPath==logicalPath);
            if(prior!=null){Demand(prior.Installation.InstallationId==installationId,PackageFailure.StateConflict);return prior;}
            Demand(!s.Mounts.Any(m=>m.LogicalPath.StartsWith(logicalPath+"/",StringComparison.Ordinal) || logicalPath.StartsWith(m.LogicalPath+"/",StringComparison.Ordinal)),PackageFailure.StateConflict);
            var r=new PackageMountReceipt(Id(),logicalPath,i,DateTimeOffset.UtcNow);s.Mounts.Add(r);return r;
        },cancellationToken);
    ValueTask<PackageResult<IReadOnlyList<PackageMountReceipt>>> IPackageMountTable.ListAsync(CancellationToken ct)
        =>Run<IReadOnlyList<PackageMountReceipt>>(false,(s,_)=>ValueTask.FromResult<IReadOnlyList<PackageMountReceipt>>(s.Mounts),ct);
    /// <inheritdoc/>
    public ValueTask<PackageResult<PackageMountReceipt>> UnmountAsync(string mountId,CancellationToken cancellationToken=default)
        =>Run(true,(s,_)=>{
            var m=s.Mounts.Find(x=>x.MountId==mountId) ?? throw new Refusal(PackageFailure.NotFound);
            Demand(!s.Mounts.Any(x=>x.Installation.DependencyInstallationIds.Contains(m.Installation.InstallationId)),PackageFailure.InUse);
            try { using var exclusive=Lease(m,FileShare.None); }
            catch(IOException){throw new Refusal(PackageFailure.InUse);}
            s.Mounts.Remove(m);return ValueTask.FromResult(m);
        },cancellationToken);

    private FileStream Lease(PackageMountReceipt m,FileShare share)
    {
        Demand(Guid.TryParseExact(m.MountId,"N",out _),PackageFailure.InvalidInput);
        var path=Local(m.MountId+".lease");
        if(!File.Exists(path)) File.WriteAllBytes(path,[]);
        return new FileStream(path,FileMode.Open,FileAccess.Read,share);
    }

    /// <summary>Acquires a read-only verified archive snapshot and pins its mapping until disposed.</summary>
    public ValueTask<PackageResult<PackageView>> OpenMountAsync(string logicalPath,CancellationToken cancellationToken=default)
        =>Run(false,async(s,ct)=>{
            var m=s.Mounts.Find(x=>x.LogicalPath==logicalPath) ?? throw new Refusal(PackageFailure.NotFound);
            var visited=new HashSet<string>(StringComparer.Ordinal);
            async Task VerifyDependencies(InstalledPackage installed)
            {
                foreach(var dependency in installed.DependencyInstallationIds)
                {
                    if(!visited.Add(dependency))continue;
                    var found=s.Mounts.Find(x=>x.Installation.InstallationId==dependency) ?? throw new Refusal(PackageFailure.InUse);
                    _=await Bytes(found.Installation.Provenance.Artifact,ct);
                    await VerifyDependencies(found.Installation);
                }
            }
            await VerifyDependencies(m.Installation);
            var bytes=await Bytes(m.Installation.Provenance.Artifact,ct);
            var files=PackageArchive.Read(bytes,m.Installation.Provenance);
            ct.ThrowIfCancellationRequested();
            return new PackageView(m,files,Lease(m,FileShare.Read));
        },cancellationToken);
}

/// <summary>A process-owned pin over verified, read-only package files.</summary>
public sealed class PackageView : IDisposable
{
    private readonly IReadOnlyDictionary<string,ReadOnlyMemory<byte>> files;
    private readonly FileStream lease;
    internal PackageView(PackageMountReceipt receipt,IReadOnlyDictionary<string,ReadOnlyMemory<byte>> files,FileStream lease)
        => (Receipt,this.files,this.lease)=(receipt,files,lease);
    /// <summary>The authoritative receipt for this mapping.</summary>
    public PackageMountReceipt Receipt { get; }
    /// <summary>Reads an exact relative archive entry while the view is open.</summary>
    public Stream OpenRead(string name)
    {
        ObjectDisposedException.ThrowIf(lease.SafeFileHandle.IsClosed,this);
        return new MemoryStream(files[name].ToArray(),false);
    }
    /// <summary>Builds an inert declaration from an operator-pinned ROM and the descriptor's pinned assembly.</summary>
    public (MountedCapabilityPackage Package,CapabilityRegistration Registration) Bind(string romPath,string romSha256)
    {
        ObjectDisposedException.ThrowIf(lease.SafeFileHandle.IsClosed,this);
        var rom=files[romPath];
        if(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(rom.Span))!=romSha256)
            throw new InvalidDataException("The approved ROM digest does not match.");
        var descriptor=JsonSerializer.Deserialize<CapabilityModuleDescriptor>(rom.Span) ?? throw new InvalidDataException("Missing ROM descriptor.");
        var declaration=new CapabilityRegistration{Mount=Receipt,Descriptor=descriptor,RomPath=romPath,RomSha256=romSha256,
            ImplementationPath=descriptor.ArtifactUri ?? throw new InvalidDataException("Missing implementation path."),
            ImplementationSha256=descriptor.ArtifactHash ?? throw new InvalidDataException("Missing implementation digest.")};
        return(new MountedCapabilityPackage(Receipt,[declaration],files),declaration);
    }
    /// <summary>Releases the shared filesystem pin so another process may unmount the installation.</summary>
    public void Dispose()=>lease.Dispose();
}
