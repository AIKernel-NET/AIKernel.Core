namespace AIKernel.Vfs.Models;

internal sealed class ModelMountTable
{
    internal static ModelMountTable Shared { get; } = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly object gate = new();

    internal Lease Register(string directory, string? primary, Func<ModelMount, object> validate, CancellationToken token)
    {
        var mount = new ModelMount(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
        try
        {
            SnapshotDiscovery.Identify(mount, primary, token);
            var descriptor = validate(mount);
            token.ThrowIfCancellationRequested();
            var key = Fingerprint(mount);
            return Publish(key, mount, descriptor);
        }
        catch { mount.Dispose(); throw; }
    }

    private Lease Publish(string key, ModelMount mount, object descriptor)
    {
        lock (gate)
        {
            if (entries.TryGetValue(key, out var previous))
            {
                mount.Dispose();
                return Retain(previous);
            }
            var entry = new Entry(key, mount, descriptor);
            entries.Add(key, entry);
            return Retain(entry);
        }
    }

    private static string Fingerprint(ModelMount mount)
    {
        var digest = mount.ContentDigest(mount.Files.Keys);
        return mount.Root + "\0" + mount.Primary + "\0" + Convert.ToHexString(digest);
    }

    private Lease Retain(Entry entry)
    {
        entry.References++;
        return new(this, entry);
    }

    private void Release(Entry entry)
    {
        lock (gate)
        {
            if (--entry.References != 0) return;
            entries.Remove(entry.Key);
        }
        entry.Mount.Dispose();
    }

    internal sealed record Entry(string Key, ModelMount Mount, object Descriptor)
    {
        internal int References { get; set; }
    }

    internal sealed class Lease(ModelMountTable owner, Entry entry) : IDisposable
    {
        private int closed;
        internal ModelMount Mount => entry.Mount;
        internal object Descriptor => entry.Descriptor;
        internal Lease Retain()
        {
            lock (owner.gate)
            {
                ObjectDisposedException.ThrowIf(closed != 0, this);
                return owner.Retain(entry);
            }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) == 0) owner.Release(entry);
        }
    }
}
