using Microsoft.Win32.SafeHandles;

namespace AIKernel.Kernel.Inference;

internal class GgufPagedWeights(SafeFileHandle backingHandle, IEnumerable<GgufWeights.Tensor> tensors, GgufMemoryOptions options,
    int pageSize = TensorPageStore.PageBytes)
    : TensorPageStore(backingHandle, tensors.Select(GgufDenseWeights.Describe), GgufDenseWeights.PageBudget(options), pageSize)
{
    internal void ReadRow(GgufWeights.Tensor tensor, int row, float[] destination)
        => VisitRow(GgufDenseWeights.Describe(tensor), row, bytes => tensor.Encoding.Decode(bytes, destination.AsSpan(0, tensor.Columns)));

    internal void VisitRows(GgufWeights.Tensor tensor, CancellationToken token, Action<nint,int,int> visit)
        => VisitRows(GgufDenseWeights.Describe(tensor), token, visit);
}
