using System.Reflection;
using System.Runtime.Loader;
using AIKernel.Abstractions.Capabilities;

namespace AIKernel.Core.Capabilities;

internal sealed class ManagedCapabilityBinding
{
    private readonly AssemblyLoadContext context;
    private readonly ConstructorInfo constructor;
    internal int Calls;
    internal bool Draining;

    private ManagedCapabilityBinding(AssemblyLoadContext context, ConstructorInfo constructor)
    {
        this.context = context;
        this.constructor = constructor;
    }

    internal static ManagedCapabilityBinding? Open(Stream image, string entryPoint)
    {
        var context = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            var type = context.LoadFromStream(image).GetType(entryPoint, throwOnError: false, ignoreCase: false);
            if (type is { IsPublic: true, IsAbstract: false, ContainsGenericParameters: false }
                && typeof(ICapabilityModuleInvoker).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) is { } ctor)
                return new ManagedCapabilityBinding(context, ctor);
        }
        catch (Exception e) when (e is BadImageFormatException or FileLoadException or TypeLoadException or FileNotFoundException) { }
        context.Unload();
        return null;
    }

    internal ICapabilityModuleInvoker CreateInvoker() => (ICapabilityModuleInvoker)constructor.Invoke(null);

    internal void Unload() => context.Unload();
}
