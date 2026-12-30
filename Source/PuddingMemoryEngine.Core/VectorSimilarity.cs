using System.Runtime.InteropServices;

namespace PuddingMemoryEngine.Data;

/// <summary>
/// Utility helpers for simple in-process vector similarity calculations.
/// </summary>
public static class VectorSimilarity
{
    public static float[] BytesToFloats(byte[] bytes)
    {
        if (bytes.Length == 0)
            return [];

        var count = bytes.Length / sizeof(float);
        var values = new float[count];
        Buffer.BlockCopy(bytes, 0, values, 0, count * sizeof(float));
        return values;
    }

    public static byte[] FloatsToBytes(float[] floats)
    {
        if (floats.Length == 0)
            return [];

        var bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    public static double CosineSimilarity(IReadOnlyList<float> left, IReadOnlyList<float> right)
        => Cosine(left as float[] ?? left.ToArray(), right as float[] ?? right.ToArray());

    // SQLite 的 BLOB 与 FloatsToBytes 同为本机 float32 布局，逐条比较无需复制为新数组。
    internal static double CosineSimilarityFromBytes(float[] query, ReadOnlySpan<byte> bytes)
        => Cosine(query, MemoryMarshal.Cast<byte, float>(bytes));

    private static double Cosine(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        var count = Math.Min(left.Length, right.Length);
        if (count == 0)
            return 0d;

        double dot = 0d;
        double leftNorm = 0d;
        double rightNorm = 0d;

        for (var i = 0; i < count; i++)
        {
            var l = left[i];
            var r = right[i];
            dot += l * r;
            leftNorm += l * l;
            rightNorm += r * r;
        }

        if (leftNorm <= 0d || rightNorm <= 0d)
            return 0d;

        return dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }
}
