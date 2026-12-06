using AIKernel.Common.Results;
using AIKernel.Core.Memory;
using AIKernel.Kernel.Memory;

namespace AIKernel.Core.Tests.Memory;

public sealed class VirtualMemoryDevicePoolTests
{
    private class Device : IZeroableVirtualMemoryDevice
    {
        public bool Full;
        public int Wipes;
        public bool FailRelease;
        public IVirtualMemoryDeviceBlock Upload(ReadOnlySpan<byte> data) =>
            Full ? throw new OutOfMemoryException() : new Page(this, data.ToArray());
        public void ZeroScratch() => Wipes++;
        private sealed class Page(Device owner, byte[] bytes) : IZeroableDeviceBlock
        {
            public void Download(Span<byte> destination) => bytes.CopyTo(destination);
            public void Zero() => Array.Clear(bytes);
            public void Dispose()
            {
                if (owner.FailRelease) throw new IOException("retry release");
            }
        }
    }

    [Fact]
    public void PagesSpanDevicesAndSurviveSwapAndFork()
    {
        using var work = new ScratchDirectory();
        var a = new Device();
        var b = new Device();
        var pool = new VirtualMemoryDevicePool([new("a", a, 9), new("b", b, 13)]);
        using (var space = pool.OpenSpace(8, 4, 1, work.Path, swapPolicy: new(false, true)))
        {
            for (int i = 0; i < 5; i++)
            {
                space.WriteBlock(i, BitConverter.GetBytes(i + 100));
                space.MoveBlock(i, VirtualMemoryTier.Vram);
            }
            Assert.Equal(new long[] {8, 12}, pool.GetUsage().Select(s => s.ResidentBytes));
            byte[] result = new byte[4];
            using var fork = space.ForkSpace().Value!;
            fork.WriteBlock(0, BitConverter.GetBytes(-1));
            for (int i = 5; i < 8; i++) space.WriteBlock(i, BitConverter.GetBytes(i + 100));
            for (int i = 0; i < 8; i++)
            {
                space.ReadBlock(i, result);
                Assert.Equal(i + 100, BitConverter.ToInt32(result));
            }
            fork.ReadBlock(0, result);
            Assert.Equal(-1, BitConverter.ToInt32(result));
            Assert.True(space.GetStatistics().SwapReads > 0);
        }
        Assert.All(pool.GetUsage(), s => Assert.Equal(0, s.ResidentBytes));
        Assert.True(a.Wipes > 0 && b.Wipes > 0);
    }

    [Fact]
    public void ExhaustedDeviceFallsThroughAndReleaseFailureRemainsCharged()
    {
        var a = new Device { Full = true };
        var b = new Device();
        var pool = new VirtualMemoryDevicePool([new("first", a, 8), new("second", b, 4)]);
        var block = pool.Upload(new byte[4]);
        Assert.Equal("second", pool.GetResidentDeviceId(block));
        Assert.Throws<OutOfMemoryException>(() => pool.Upload(new byte[4]));
        b.FailRelease = true;
        Assert.Throws<IOException>(block.Dispose);
        Assert.Equal(4, pool.GetUsage()[1].ResidentBytes);
        b.FailRelease = false;
        block.Dispose();
        block.Dispose();
        Assert.All(pool.GetUsage(), s => Assert.Equal(0, s.ResidentBytes));
        Assert.Throws<ObjectDisposedException>(() => block.Download(new byte[4]));
        Assert.Throws<ObjectDisposedException>(() => pool.GetResidentDeviceId(block));
    }

    [Fact]
    public void DuplicateDevicesAndUnusableBudgetsAreRejected()
    {
        var a = new Device();
        Assert.Throws<ArgumentException>(() => new VirtualMemoryDevicePool([new("a", a, 4), new("b", a, 4)]));
        Assert.Throws<ArgumentException>(() => new VirtualMemoryDevicePool([new("a", a, 4), new("A", new Device(), 4)]));
        var pool = new VirtualMemoryDevicePool([new("a", a, 2), new("b", new Device(), 2)]);
        using var work = new ScratchDirectory();
        Assert.Throws<ArgumentException>(() => pool.OpenSpace(2, 4, 1, work.Path));
    }

    [Fact]
    public async Task IndependentClientsCannotOversubscribeTheSameDeviceBudgets()
    {
        var pool = new VirtualMemoryDevicePool([new("a", new Device(), 16), new("b", new Device(), 12)]);
        var live = new System.Collections.Concurrent.ConcurrentBag<IVirtualMemoryDeviceBlock>();
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() =>
            {
                try { live.Add(pool.Upload(BitConverter.GetBytes(i))); }
                catch (OutOfMemoryException) { }
            })));
            Assert.Equal(7, live.Count);
            Assert.Equal(new long[] { 16, 12 }, pool.GetUsage().Select(s => s.ResidentBytes));
        }
        finally
        {
            foreach (var page in live) page.Dispose();
        }
        Assert.All(pool.GetUsage(), s => Assert.Equal(0, s.ResidentBytes));
        using var reused = pool.Upload(new byte[4]);
        Assert.Equal(4, pool.GetUsage().Sum(s => s.ResidentBytes));
    }

    private sealed class SharedDevice(string? error = null) : Device, ISharedVirtualMemoryDevice
    {
        public int Imports;
        public Result<IVirtualMemoryDeviceBlock> UploadShared(IMemoryRegion region, long offset, int length)
        {
            Imports++;
            if (error is not null)
                return Result<IVirtualMemoryDeviceBlock>.Fail(new ErrorContext("Transfer failed.", error, false));
            byte[] copy = new byte[length];
            System.Runtime.InteropServices.Marshal.Copy(region.Pointer + checked((int)offset), copy, 0, length);
            return Result<IVirtualMemoryDeviceBlock>.Success(Upload(copy));
        }
    }

    [Fact]
    public void SharedTransferRetriesCapacityOnlyAndPreservesTheSourceRange()
    {
        var name = "pool-test-" + Guid.NewGuid().ToString("N");
        string path = Path.Combine(Path.GetTempPath(), name);
        try
        {
            File.WriteAllBytes(path, [1, 3, 5, 7]);
            var mapper = OperatingSystem.IsWindows() ? (IMemoryMapper)new Win32MemoryMapper() : new PosixMemoryMapper();
            using var region = mapper.Open(path, AIKernel.Core.Memory.MemoryAccessMode.Read);
            var full = new SharedDevice("shared_upload_capacity");
            var target = new SharedDevice();
            var pool = new VirtualMemoryDevicePool([new("full", full, 4), new("target", target, 4)]);
            var transfer = pool.UploadShared(region, 1, 2);
            Assert.True(transfer.IsSuccess);
            using var page = transfer.Value!;
            byte[] read = new byte[2];
            page.Download(read);
            Assert.Equal(new byte[] {3, 5}, read);
            Assert.Equal("target", pool.GetResidentDeviceId(page));
            Assert.False(pool.UploadShared(region, 3, 2).IsSuccess);
            var failed = new SharedDevice("transfer_fault");
            var other = new SharedDevice();
            var refusing = new VirtualMemoryDevicePool([new("broken", failed, 4), new("other", other, 4)]);
            Assert.Equal("transfer_fault", refusing.UploadShared(region, 0, 2).Error?.Code);
            Assert.Equal(0, other.Imports);
            Assert.All(refusing.GetUsage(), s => Assert.Equal(0, s.ResidentBytes));
        }
        finally { File.Delete(path); }
    }

    private sealed class ScratchDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("aikernel-multi-device-");
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(true);
    }
}
