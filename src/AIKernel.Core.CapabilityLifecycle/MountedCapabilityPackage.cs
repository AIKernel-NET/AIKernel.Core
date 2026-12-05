using System.Collections.Immutable;
using System.Reflection;
using AIKernel.Abstractions.Capabilities;
using System.Security.Cryptography;
using System.Text.Json;
using AIKernel.Contracts.CapabilityLifecycle;
using AIKernel.Contracts.PackageManagement;
using AIKernel.Dtos.Capabilities;
using AIKernel.Enums;

namespace AIKernel.Core.Capabilities;

/// <summary>Immutable inputs supplied by a trusted host from an already verified read-only package installation.</summary>
public sealed class MountedCapabilityPackage
{
    private readonly ImmutableDictionary<string, byte[]> files;
    private readonly ImmutableDictionary<string, CapabilityRegistration> declarations;

    /// <summary>Host-authoritative mount receipt. Caller-provided copies are never used as authority.</summary>
    public PackageMountReceipt Receipt { get; }

    /// <summary>Captures the host's installed-package manifest and file contents. Path keys are logical, relative and case sensitive.</summary>
    public MountedCapabilityPackage(PackageMountReceipt receipt, IEnumerable<CapabilityRegistration> approvedDeclarations,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> contents)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentException.ThrowIfNullOrWhiteSpace(receipt.MountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(receipt.Installation.InstallationId);
        Receipt = receipt with
        {
            Installation = receipt.Installation with
            {
                DependencyInstallationIds = receipt.Installation.DependencyInstallationIds.ToImmutableArray()
            }
        };
        files = contents.ToImmutableDictionary(p => RelativePath(p.Key), p => p.Value.ToArray(), StringComparer.Ordinal);
        declarations = approvedDeclarations.Select(Freeze).ToImmutableDictionary(d => d.Descriptor.CapabilityId, StringComparer.Ordinal);
    }

    private CapabilityRegistration Freeze(CapabilityRegistration declaration)
    {
        var descriptor = declaration.Descriptor;
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.CapabilityId);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Version);
        RelativePath(declaration.RomPath);
        RelativePath(declaration.ImplementationPath);
        if (!Same(declaration.Mount, Receipt) || declaration.RomPath == declaration.ImplementationPath
            || !IsDigest(declaration.RomSha256) || !IsDigest(declaration.ImplementationSha256)
            || descriptor.ProvidedOperations.Count == 0 || descriptor.ProvidedOperations.Any(string.IsNullOrWhiteSpace)
            || descriptor.ProvidedOperations.Distinct(StringComparer.Ordinal).Count() != descriptor.ProvidedOperations.Count
            || descriptor.RequiredPermissions.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Invalid mounted capability declaration.", nameof(declaration));
        return declaration with
        {
            Mount = Receipt,
            Descriptor = descriptor with
            {
                ProvidedOperations = descriptor.ProvidedOperations.ToImmutableArray(),
                RequiredPermissions = descriptor.RequiredPermissions.ToImmutableArray(),
                Metadata = descriptor.Metadata.ToImmutableDictionary(StringComparer.Ordinal)
            }
        };
    }

    private static string RelativePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Any(char.IsControl) || path.Contains('\\') || path.Contains(':')
            || path.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException("Expected a normalized relative VFS path.", nameof(path));
        return path;
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static bool Same<T>(T left, T right) => JsonElement.DeepEquals(
        JsonSerializer.SerializeToElement(left), JsonSerializer.SerializeToElement(right));

    internal CapabilityRegistration? Match(CapabilityRegistration request) =>
        request.Descriptor?.CapabilityId is { } id && declarations.TryGetValue(id, out var approved) && Same(request, approved)
            ? approved : null;

    internal CapabilityLifecycleError? Verify(CapabilityRegistration d)
    {
        if (!files.TryGetValue(d.RomPath, out var rom) || !files.TryGetValue(d.ImplementationPath, out var image))
            return CapabilityLifecycleError.MountUnavailable;
        if (Convert.ToHexStringLower(SHA256.HashData(rom)) != d.RomSha256
            || Convert.ToHexStringLower(SHA256.HashData(image)) != d.ImplementationSha256)
            return CapabilityLifecycleError.IntegrityMismatch;
        var descriptor = d.Descriptor;
        if (descriptor.Kind != CapabilityModuleKind.ManagedAssembly || descriptor.InvocationMode != CapabilityInvocationMode.AssemblyReference)
            return CapabilityLifecycleError.Unsupported;
        if (string.IsNullOrWhiteSpace(descriptor.EntryPoint)
            || (descriptor.ArtifactHash is not null && descriptor.ArtifactHash != d.ImplementationSha256)
            || (descriptor.ArtifactUri is not null && descriptor.ArtifactUri != d.ImplementationPath))
            return CapabilityLifecycleError.InvalidDeclaration;
        try
        {
            using var json = JsonDocument.Parse(rom, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (!JsonElement.DeepEquals(json.RootElement, JsonSerializer.SerializeToElement(descriptor)))
                return CapabilityLifecycleError.InvalidDeclaration;
            return IsCompatible(image, descriptor.EntryPoint) ? null : CapabilityLifecycleError.Unsupported;
        }
        catch (JsonException) { return CapabilityLifecycleError.InvalidDeclaration; }
        catch (Exception e) when (e is BadImageFormatException or TypeLoadException or FileNotFoundException
            or FileLoadException or AmbiguousMatchException or ArgumentException) { return CapabilityLifecycleError.Unsupported; }
    }

    private static bool IsCompatible(byte[] image, string entryPoint)
    {
        // Only the host dependency graph is eligible. MetadataLoadContext reads metadata without running module code.
        var platform = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(
            Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var loaded = System.Runtime.Loader.AssemblyLoadContext.Default.Assemblies
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location)).Select(a => a.Location);
        var paths = platform.Concat(loaded).Distinct(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        using var metadata = new MetadataLoadContext(new PathAssemblyResolver(paths), typeof(object).Assembly.GetName().Name);
        var module = metadata.LoadFromByteArray(image);
        foreach (var reference in module.GetReferencedAssemblies())
        {
            var resolved = metadata.LoadFromAssemblyName(reference).GetName();
            if (resolved.Version < reference.Version) return false;
        }
        var abi = metadata.LoadFromAssemblyName(typeof(ICapabilityModuleInvoker).Assembly.GetName())
            .GetType(typeof(ICapabilityModuleInvoker).FullName!, throwOnError: true)!;
        var type = module.GetType(entryPoint, throwOnError: false, ignoreCase: false);
        return type is { IsPublic: true, IsAbstract: false, ContainsGenericParameters: false }
            && type.Assembly == module && string.Equals(type.FullName, entryPoint, StringComparison.Ordinal)
            && abi.IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) is not null;
    }

    internal Stream OpenImage(CapabilityRegistration d) => new MemoryStream(files[d.ImplementationPath], writable: false);
}
