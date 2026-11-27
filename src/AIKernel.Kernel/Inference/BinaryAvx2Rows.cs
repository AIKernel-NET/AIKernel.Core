using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace AIKernel.Kernel.Inference;

/// <summary>Q1_0 × FP32, four independent lane sums in the original order. The dispatch binds the tables once per worker.</summary>
internal static unsafe class BinaryAvx2Rows
{
    internal static void Multiply(byte* weights, int columns, int rowBytes, float* x, float* y,
        int first, int end, int pageFirst, Vector256<float>* signs, float* scales, CancellationToken token)
    {
        for (int row = first; row < end; row++)
        {
            if ((row & 63) == 0) token.ThrowIfCancellationRequested();
            y[row] = Dot(weights + (long)(row - pageFirst) * rowBytes, x, columns, signs, scales);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static float Dot(byte* weights, float* x, int count, Vector256<float>* signs, float* scales)
    {
        var total = Vector256<float>.Zero;
        for (int block = 0; block < count; block += 128, weights += 18)
        {
            var sum = BlockSum(x + block, weights + 2, signs);
            total = Fma.MultiplyAdd(sum, Vector256.Create(scales[Unsafe.ReadUnaligned<ushort>(weights)]), total);
        }
        return Vector256.Sum(total);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> BlockSum(float* v, byte* bits, Vector256<float>* signs)
    {
        var a = Lane(v, bits, signs);
        var b = Lane(v + 8, bits + 1, signs);
        var c = Lane(v + 16, bits + 2, signs);
        var d = Lane(v + 24, bits + 3, signs);
        return Avx.Add(Avx.Add(a, b), Avx.Add(c, d));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Lane(float* v, byte* bits, Vector256<float>* signs)
    {
        var sum = Avx.Add(Vector256<float>.Zero, Signed(v, signs[bits[0]]));
        sum = Avx.Add(sum, Signed(v + 32, signs[bits[4]]));
        sum = Avx.Add(sum, Signed(v + 64, signs[bits[8]]));
        return Avx.Add(sum, Signed(v + 96, signs[bits[12]]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Signed(float* x, Vector256<float> sign) => Avx.Xor(Avx.LoadVector256(x), sign);
}
