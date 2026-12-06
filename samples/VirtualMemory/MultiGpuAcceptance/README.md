# Multi-GPU VRAM acceptance

The program consumes the operator's PCI address and budget in MiB for every selected card. Build against the local 0.4.0 Kernel candidate. Run from this project directory.

## Validate the plan without a GPU

Save a three-column CSV with no header (PCI bus address, total dedicated MiB, free dedicated MiB). For the following **synthetic** input:

    00000000:01:00.0, 20000, 18500
    00000000:65:00.0, 8000, 7400

    dotnet run -c Release -- --plan snapshot.csv 0000:01:00.0,17000 0000:65:00.0,6000

## Run on dedicated GPUs

Confirm exclusive availability and use the actual PCI addresses and operator budgets. Replace --plan snapshot.csv with --run nvidia-smi. Run on Windows to include the shared file mapping test. Use the CUDA driver library included in the local AIKernel.Kernel package. Log the process exit status as well as stdout.

The test retains at least 512 MiB of dedicated headroom per selected GPU. It writes distinct 16 MiB pages into one VirtualMemorySpace, performs a GEMV on each page's owner and compares the full page on readback. It requires the sum of charged bytes **and** the increase in driver-reported dedicated usage to exceed the largest selected board's total memory. The latter is device-wide and requires exclusive use. A process exit code of zero and the final verifiedPages record are required for acceptance. A dry run is validation of the configuration only.

The Windows check also imports mapped pages by shared DMA on every selected board. The existing Monolith regression SharedDmaWritesTheVramTierWithNoManagedAllocationOnReuse separately checks transfer reuse and managed allocation counts.
