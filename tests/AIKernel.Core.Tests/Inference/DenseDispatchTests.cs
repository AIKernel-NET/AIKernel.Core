using AIKernel.Kernel.Inference;

namespace AIKernel.Core.Tests.Inference;

public sealed class DenseDispatchTests
{
    [Theory]
    [InlineData(false,false,false,"scalar")]
    [InlineData(true,false,false,"avx")]
    [InlineData(true,true,false,"avx2")]
    [InlineData(true,true,true,"avx512")]
    public void Fp32UsesTheHighestCompatibleArithmetic(bool avx,bool avx2Fma,bool avx512,string expected)
        => Assert.Equal(expected, QuantizedCpuMatrix.SelectFp32(avx,avx2Fma,avx512));

    [Theory]
    [InlineData(0u, false, "scalar-q8")]
    [InlineData(8u, false, "avx2-int8-q8")]
    [InlineData(9u, false, "avx-vnni-q8")]
    [InlineData(11u, false, "avx512-vnni-q8")]
    [InlineData(15u, true, "amx-int8-q8")]
    [InlineData(15u, false, "avx512-vnni-q8")]
    public void NativeTierDependsOnUsableAbiAndOsFlags(uint native,bool permitAmx,string expected)
        => Assert.Equal(expected,Int8CpuMatrix.Candidates(false,false,false,native,permitAmx)[^1]);

    [Theory]
    [InlineData(100,100,false,"auto","")]
    [InlineData(100,99,false,"auto","weights exceed device budget")]
    [InlineData(100,0,false,"auto","device budget zero")]
    [InlineData(100,100,false,"avx2","requested CPU kernel")]
    [InlineData(100,100,true,"auto","host-paged weights")]
    public void PlacementHonorsTheHostPolicy(long size,long budget,bool paged,string request,string expected)
        => Assert.Equal(expected,DenseDispatch.HostReason(size,budget,paged,request));

    [Fact]
    public void FittingCudaDevicesAreRankedByMeasuredProjection()
    {
        var budgets = new Dictionary<int, long> { [2] = 100, [0] = 100, [1] = 99 };
        var measured = new List<int>();
        var result = DenseDeviceSelection.Select(100, budgets, id => { measured.Add(id); return id == 2 ? 5 : 20; });
        Assert.Equal([0, 2], measured);
        Assert.Equal(2, Assert.Single(result).Key);
    }

    [Fact]
    public void OnlyOverflowUsesAllAllowedCudaDevices()
    {
        var budgets = new Dictionary<int, long> { [0] = 80, [1] = 90 };
        Assert.Same(budgets, DenseDeviceSelection.Select(91, budgets, _ => throw new InvalidOperationException()));
        Assert.Equal(1, Assert.Single(DenseDeviceSelection.Select(90, budgets, _ => throw new InvalidOperationException())).Key);
    }

    [Fact]
    public void ForcedOrdinalRetainsOnlyItsAuthorizedPageBudget()
    {
        var selected = new Dictionary<int, long> { [1] = 50 };
        Assert.Same(selected, DenseDeviceSelection.Select(100, selected, _ => throw new InvalidOperationException()));
    }
}
