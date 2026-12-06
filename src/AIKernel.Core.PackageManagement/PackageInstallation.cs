using NuGet.Versioning;
using AIKernel.Contracts.PackageManagement;

namespace AIKernel.Core.Packages;

public sealed partial class PackageStore : IPackageDependencyResolver
{
    /// <inheritdoc/>
    public ValueTask<PackageResult<PackageResolution>> ResolveAsync(PackageRequirement root,PackageTarget target,CancellationToken cancellationToken=default)
        => Run(false,(s,ct)=>Resolve(s,root,target,ct),cancellationToken);

    private async ValueTask<PackageResolution> Resolve(State s,PackageRequirement root,PackageTarget target,CancellationToken ct)
    {
        var sources=s.Repositories.Select(sourceFactory).ToArray();
        var plan=new List<PackageCandidate>();
        var visiting=new HashSet<(PackageSourceId,string)>();
        var chosen=new Dictionary<(PackageSourceId,string),PackageCandidate>();
        async ValueTask<PackageCandidate> Visit(PackageRequirement requirement,int depth)
        {
            Demand(depth<=64 && chosen.Count<2048 && Identifier(requirement.Id),PackageFailure.InvalidInput);
            var candidates=new List<PackageCandidate>();
            var kind = requirement.Source?.Kind ?? PackageSourceKind.ProductCatalog;
            foreach (var source in sources.Where(x => x.Source.Kind == kind))
            {
                var result = await source.FindAsync(requirement with { Source = source.Source }, target, ct);
                if (result is PackageResult<IReadOnlyList<PackageCandidate>>.Refused { Reason: PackageFailure.NotFound }) continue;
                var eligible = Require(result);
                Demand(eligible.All(c => c.Provenance.Package.Source == source.Source && c.Provenance.Package.Id == requirement.Id),
                    PackageFailure.InvalidInput);
                candidates.AddRange(eligible);
            }
            var item = SelectCandidate(candidates, requirement);
            var identity = item.Provenance.Package;
            var key=(identity.Source,identity.Id);
            if(chosen.TryGetValue(key,out var previous))
            {
                Demand(previous.Provenance==item.Provenance,PackageFailure.DependencyConflict);return previous;
            }
            Demand(visiting.Add(key),PackageFailure.DependencyConflict);
            foreach(var dep in item.Dependencies)
            {
                Demand(dep.Source!=null,PackageFailure.InvalidInput);await Visit(dep,depth+1);
            }
            visiting.Remove(key);chosen.Add(key,item);plan.Add(item);return item;
        }
        var result=await Visit(root,0);
        return new PackageResolution(result.Provenance.Package,target,plan);
    }

    private static PackageCandidate SelectCandidate(List<PackageCandidate> candidates, PackageRequirement requirement)
    {
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        PackageCandidate? best = null;
        NuGetVersion? bestVersion = null;
        foreach (var candidate in candidates)
        {
            var p = candidate.Provenance;
            string version = p.Package.Version;
            var parsed = p.Package.Source.Kind != PackageSourceKind.PyPi && NuGetVersion.TryParse(version, out var semver) ? semver : null;
            string key = parsed?.ToNormalizedString().Split('+', 2)[0].ToLowerInvariant() ?? version;
            if (digests.TryGetValue(key, out var previous))
                Demand(previous == p.Artifact.Sha256, PackageFailure.RepositoryHashConflict);
            else digests.Add(key, p.Artifact.Sha256);
            if (requirement.Source is not null && requirement.Source != p.Package.Source) continue;
            if (requirement.Version is PackageVersionRequest.Exact exact)
            {
                if (version == exact.Version || parsed is not null && NuGetVersion.TryParse(exact.Version, out var wanted) &&
                    VersionComparer.VersionRelease.Equals(parsed, wanted)) best ??= candidate;
                continue;
            }
            if (parsed is null) throw new Refusal(PackageFailure.Unsupported);
            if (parsed.IsPrerelease) continue;
            if (best is null || VersionComparer.VersionRelease.Compare(parsed, bestVersion) > 0)
            {
                best = candidate;
                bestVersion = parsed;
            }
        }
        return best ?? throw new Refusal(PackageFailure.NotFound);
    }

    /// <inheritdoc/>
    public ValueTask<PackageResult<InstalledPackage>> InstallAsync(PackageResolution resolution,CancellationToken cancellationToken=default)
        =>Run(true,async(s,ct)=>{
            var root=resolution.Root;
            var plan=await Resolve(s,new(root.Id,new PackageVersionRequest.Exact(root.Version),root.Source),resolution.Target,ct);
            // Polymorphic version requests are compared explicitly; the abstract DTO has no JSON discriminator.
            Demand(plan.Packages.Count==resolution.Packages.Count && plan.Packages.Zip(resolution.Packages)
                .All(pair=>pair.First.Provenance==pair.Second.Provenance && pair.First.Dependencies.SequenceEqual(pair.Second.Dependencies)),PackageFailure.StateConflict);
            var current=new Dictionary<(PackageSourceId,string),InstalledPackage>();
            foreach(var item in plan.Packages)
            {
                var p=item.Provenance;var id=p.Package;
                var path=Blob(p.Artifact.Sha256);
                if(!File.Exists(path))
                {
                    var source=sourceFactory(s.Repositories.Single(r=>r.Id==id.Source.Id));
                    using var bytes=Require(await source.OpenArtifactAsync(p,ct));
                    await Store(p,bytes,ct);
                }
                var verified=await Bytes(p.Artifact,ct);
                _=PackageArchive.Read(verified,p);
                var deps=item.Dependencies.Select(d=>current[(d.Source!,d.Id)].InstallationId).Distinct().ToArray();
                var receipt=s.Installed.Find(x=>x.Provenance.Package==id);
                if(receipt!=null) Demand(receipt.Provenance.Artifact==p.Artifact && receipt.DependencyInstallationIds.SequenceEqual(deps),PackageFailure.StateConflict);
                else { receipt=new(Id(),p,deps,DateTimeOffset.UtcNow);s.Installed.Add(receipt); }
                current.Add((id.Source,id.Id),receipt);
            }
            return current[(root.Source,root.Id)];
        },cancellationToken);

    ValueTask<PackageResult<IReadOnlyList<InstalledPackage>>> IPackageInstaller.ListAsync(CancellationToken ct)
        => Run<IReadOnlyList<InstalledPackage>>(false,(s,_)=>ValueTask.FromResult<IReadOnlyList<InstalledPackage>>(s.Installed),ct);
    ValueTask<PackageResult<InstalledPackage>> IPackageInstaller.RemoveAsync(string installationId,CancellationToken ct)
        => Run(true,(s,_)=>{
            var item=s.Installed.Find(x=>x.InstallationId==installationId) ?? throw new Refusal(PackageFailure.NotFound);
            Demand(!s.Mounts.Any(x=>x.Installation.InstallationId==installationId) && !s.Installed.Any(x=>x.DependencyInstallationIds.Contains(installationId)),PackageFailure.InUse);
            s.Installed.Remove(item);return ValueTask.FromResult(item);
        },ct);
}
