using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Text.Json;
using AIKernel.Kernel.Memory;

// A dry run checks a saved CSV without touching the driver. A live run requires exclusive use of the selected GPUs.
if (args.Length < 4 || args[0] is not ("--plan" or "--run"))
{
    Console.Error.WriteLine("MultiGpuAcceptance --plan snapshot.csv pci,budgetMiB pci,budgetMiB [...] | --run nvidia-smi pci,budgetMiB pci,budgetMiB [...]");
    return 2;
}
const int pageMiB = 16;
const int pageBytes = pageMiB << 20;
const long headroomMiB = 512;
string Key(string pci)
{
    string[] parts = pci.Trim().ToLowerInvariant().Split(':');
    if (parts.Length != 3) throw new InvalidDataException("Invalid PCI address.");
    return $"{Convert.ToUInt32(parts[0], 16):x4}:{parts[1]}:{parts[2]}";
}
var selected = args.Skip(2).Select(value =>
{
    var pair = value.Split(',');
    if (pair.Length != 2 || !System.Text.RegularExpressions.Regex.IsMatch(pair[0], @"^[0-9a-fA-F]{4,8}:[0-9a-fA-F]{2}:[0-9a-fA-F]{2}\.[0-7]$"))
        throw new ArgumentException("Expected PCI domain:bus:device.function and budget in MiB.");
    return (Id: Key(pair[0]), Budget: long.Parse(pair[1], CultureInfo.InvariantCulture));
}).ToArray();
if (selected.Select(s => s.Id).Distinct().Count() != selected.Length)
    throw new ArgumentException("Duplicate PCI address.");

Dictionary<string, (long Total, long Free)> Snapshot()
{
    string csv;
    if (args[0] == "--plan") csv = File.ReadAllText(args[1]);
    else
    {
        var start = new ProcessStartInfo(args[1]) { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("--query-gpu=pci.bus_id,memory.total,memory.free");
        start.ArgumentList.Add("--format=csv,noheader,nounits");
        using var proc = Process.Start(start) ?? throw new IOException("GPU monitor unavailable.");
        csv = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0) throw new IOException("GPU monitor failed.");
    }
    return csv.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Split(',', StringSplitOptions.TrimEntries)).ToDictionary(f => Key(f[0]), f =>
        (long.Parse(f[1], CultureInfo.InvariantCulture), long.Parse(f[2], CultureInfo.InvariantCulture)));
}

var before = Snapshot();
foreach (var item in selected)
{
    var card = before[item.Id];
    if (item.Budget < pageMiB || card.Free > card.Total || item.Budget > card.Free - headroomMiB)
        throw new InvalidOperationException("Invalid budget or insufficient dedicated memory on " + item.Id);
}
// MiB values from the driver are rounded. Use a margin over the largest board's total memory.
long largest = selected.Max(s => before[s.Id].Total);
long pageCount = checked((largest + 256) / pageMiB + 1);
long targetMiB = checked(pageCount * pageMiB);
if (selected.Sum(s => s.Budget / pageMiB) < pageCount)
    throw new InvalidOperationException("The rounded page budgets do not exceed the largest board plus the margin.");
void Log(object evidence) => Console.WriteLine(JsonSerializer.Serialize(evidence));
Log(new { mode = args[0], largestMiB = largest, targetMiB, pageMiB, devices = selected.Select(s => new {
    pci = s.Id, budgetMiB = s.Budget, totalMiB = before[s.Id].Total, freeMiB = before[s.Id].Free }) });
if (args[0] == "--plan") return 0;

var opened = new List<CudaVirtualMemoryDevice>();
var temporary = Directory.CreateTempSubdirectory("aikernel-aggregate-");
try
{
    var count = CudaVirtualMemoryDevice.GetDeviceCount();
    if (!count.IsSuccess) throw new InvalidOperationException(count.Error!.Message);
    var budgets = new List<VirtualMemoryDeviceBudget>();
    for (int ordinal = 0; ordinal < count.Value; ordinal++)
    {
        var reported = CudaVirtualMemoryDevice.GetDevicePciBusId(ordinal);
        if (!reported.IsSuccess) throw new InvalidOperationException(reported.Error!.Message);
        var pci = Key(reported.Value!);
        var index = Array.FindIndex(selected, s => s.Id == pci);
        if (index < 0) continue;
        var device = new CudaVirtualMemoryDevice(ordinal);
        opened.Add(device);
        if (Key(device.GetPciBusId() ?? "") != pci) throw new InvalidOperationException("CUDA context PCI mismatch.");
        budgets.Add(new(pci, device, checked(selected[index].Budget << 20)));
    }
    if (budgets.Count != selected.Length) throw new InvalidOperationException("Requested devices unavailable in CUDA.");
    var pool = new VirtualMemoryDevicePool(selected.Select(s => budgets.Single(b => b.Id == s.Id)).ToArray());
    if (OperatingSystem.IsWindows()) CheckSharedDma(pool, selected.Length, temporary.FullName);

    var baseline = Snapshot(); // Exclude the cost of contexts and the shared DMA test.
    foreach (var card in selected)
        if (card.Budget > baseline[card.Id].Free - headroomMiB)
            throw new InvalidOperationException("Insufficient free memory after context initialization.");
    var pattern = new byte[pageBytes];
    var copy = new byte[pageBytes];
    new Random(37).NextBytes(pattern);
    void Stamp(long page)
    {
        BinaryPrimitives.WriteSingleLittleEndian(pattern, checked((float)(page + 1)));
        BinaryPrimitives.WriteInt64LittleEndian(pattern.AsSpan(pageBytes - sizeof(long)), page);
    }
    using (var space = pool.OpenSpace(pageCount, pageBytes, 1, temporary.FullName))
    {
        for (long page = 0; page < pageCount; page++)
        {
            if (page % 16 == 0 && selected.AnyLow(Snapshot(), headroomMiB))
                throw new InvalidOperationException("Dedicated memory headroom lost.");
            Stamp(page);
            space.WriteBlock(page, pattern);
            space.MoveBlock(page, VirtualMemoryTier.Vram);
        }
        var resident = pool.GetUsage();
        var usage = Snapshot();
        if (selected.AnyLow(usage, headroomMiB)) throw new InvalidOperationException("Dedicated memory headroom lost.");
        var delta = selected.Sum(s => baseline[s.Id].Free - usage[s.Id].Free);
        Log(new { resident, vramPages = space.GetStatistics().VramBlocks, observedDedicatedIncreaseMiB = delta,
            samples = selected.Select(s => new { pci = s.Id, beforeFreeMiB = baseline[s.Id].Free, afterFreeMiB = usage[s.Id].Free }) });
        if (space.GetStatistics().VramBlocks != pageCount || resident.Sum(s => s.ResidentBytes) != pageCount * pageBytes ||
            resident.Any(s => s.ResidentBytes == 0 || s.ResidentBytes > s.BudgetBytes) || delta <= largest)
            throw new InvalidOperationException("Residency exceeding the largest single GPU was not corroborated.");
        for (long page = 0; page < pageCount; page++)
        {
            Stamp(page);
            space.UseDeviceBlock(page, block =>
            {
                float[] product = new float[1];
                pool.MultiplyRows(block, [2f], product);
                if (product[0] != 2 * (page + 1)) throw new InvalidDataException("GEMV mismatch on " + pool.GetResidentDeviceId(block));
                block.Download(copy);
                if (!copy.AsSpan().SequenceEqual(pattern)) throw new InvalidDataException("Page contents differ.");
            });
        }
    }
    if (pool.GetUsage().Any(s => s.ResidentBytes != 0)) throw new InvalidDataException("Pool retained pages.");
    Log(new { verifiedPages = pageCount, releaseVerified = true });
    return 0;
}
finally
{
    foreach (var device in opened.AsEnumerable().Reverse()) device.Dispose();
    temporary.Delete(true);
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static void CheckSharedDma(VirtualMemoryDevicePool pool, int devices, string temp)
{
    const int bytes = 4096;
    string name = "aikernel-multi-dma-" + Guid.NewGuid().ToString("N");
    using var shared = MemoryMappedFile.CreateNew(name, bytes);
    using var writer = shared.CreateViewAccessor();
    var mapped = new Win32MemoryMapper().OpenShared(name, bytes);
    if (!mapped.IsSuccess) throw new IOException(mapped.Error!.Message);
    using var region = mapped.Value!;
    using var space = pool.OpenSpace(devices, bytes, 1, temp);
    var owners = new HashSet<string>();
    byte[] copy = new byte[bytes];
    for (int page = 0; page < devices; page++)
    {
        int marker = page + 37;
        writer.Write(0, marker);
        var transfer = space.ImportSharedBlock(page, region, 0);
        if (!transfer.IsSuccess) throw new IOException(transfer.Error!.Message);
        space.UseDeviceBlock(page, block =>
        {
            owners.Add(pool.GetResidentDeviceId(block));
            block.Download(copy);
            if (BitConverter.ToInt32(copy) != marker) throw new InvalidDataException("Shared DMA mismatch.");
        });
    }
    if (owners.Count != devices) throw new InvalidDataException("Shared DMA did not exercise every device.");
    Console.WriteLine(JsonSerializer.Serialize(new { sharedDmaVerifiedOn = owners }));
}

internal static class Headroom
{
    internal static bool AnyLow(this (string Id, long Budget)[] devices,
        Dictionary<string, (long Total, long Free)> usage, long reserve) =>
        devices.Any(s => usage[s.Id].Free < reserve);
}
