namespace Kdock.App;

/// <summary>
/// Shrinks a screen picture by area averaging: every source pixel counts by the exact part of it that falls inside
/// each new pixel. Keeping or dropping whole columns (or merging them in uneven groups of 1 and 2) makes letters on a
/// high-resolution screen uneven in width and badly proportioned; this keeps text even at any ratio.
/// Bands of rows are shrunk in parallel, so a 2880-wide screen still takes only a few milliseconds.
/// </summary>
internal static class ScreenScaler
{
    private const int Bits = 12;
    private const int One = 1 << Bits;

    private sealed class Taps
    {
        public required int[] Start;
        public required int[] Count;
        public required int[] Weight;
        public required int Width;
    }

    /// <summary>Shrinks a BGR(A) picture at <paramref name="source"/> into a 24-bit BGR picture at <paramref name="dest"/>.</summary>
    public static void Shrink(IntPtr source, int pitch, int bytesPerPixel, int srcW, int srcH,
        IntPtr dest, int destStride, int destW, int destH)
    {
        Taps cols = Build(srcW, destW);
        Taps rows = Build(srcH, destH);
        int bands = Math.Clamp(Environment.ProcessorCount, 1, 8);
        int perBand = (destH + bands - 1) / bands;
        Parallel.For(0, bands, band =>
        {
            int from = band * perBand;
            int to = Math.Min(destH, from + perBand);
            if (from < to)
                ShrinkRows(source, pitch, bytesPerPixel, dest, destStride, destW, cols, rows, from, to);
        });
    }

    private static unsafe void ShrinkRows(IntPtr source, int pitch, int bpp, IntPtr dest, int destStride, int destW,
        Taps cols, Taps rows, int fromY, int toY)
    {
        int n = destW * 3;
        // The last two source rows shrunk across, kept because neighbouring new rows share a source row.
        int[] cacheA = new int[n], cacheB = new int[n];
        int cachedA = -1, cachedB = -1;
        int[] sums = new int[n];
        byte* src = (byte*)source;
        byte* dst = (byte*)dest;
        fixed (int* colStart = cols.Start, colCount = cols.Count, colWeight = cols.Weight)
        {
            for (int y = fromY; y < toY; y++)
            {
                Array.Clear(sums);
                int rowBase = y * rows.Width;
                for (int t = 0; t < rows.Count[y]; t++)
                {
                    int srcY = rows.Start[y] + t;
                    int rowWeight = rows.Weight[rowBase + t];
                    int[] across;
                    if (srcY == cachedA)
                        across = cacheA;
                    else if (srcY == cachedB)
                        across = cacheB;
                    else
                    {
                        // Replace the older of the two cached rows.
                        (cacheA, cacheB, cachedA, cachedB) = (cacheB, cacheA, cachedB, srcY);
                        across = cacheB;
                        Across(src + (long)srcY * pitch, bpp, colStart, colCount, colWeight, cols.Width, destW, across);
                    }
                    fixed (int* a = across, s = sums)
                        for (int i = 0; i < n; i++)
                            s[i] += (int)(((long)a[i] * rowWeight + (One >> 1)) >> Bits);
                }
                byte* line = dst + (long)y * destStride;
                fixed (int* s = sums)
                    for (int i = 0; i < n; i++)
                    {
                        int value = (s[i] + (One >> 1)) >> Bits;
                        line[i] = (byte)(value < 0 ? 0 : value > 255 ? 255 : value);
                    }
            }
        }
    }

    // One source row shrunk across: each result is a colour value times One.
    private static unsafe void Across(byte* line, int bpp, int* start, int* count, int* weight, int width, int destW, int[] result)
    {
        fixed (int* r = result)
        {
            int* write = r;
            for (int x = 0; x < destW; x++, write += 3)
            {
                int b = 0, g = 0, red = 0;
                int* w = weight + x * width;
                byte* p = line + start[x] * bpp;
                for (int t = count[x]; t > 0; t--, p += bpp, w++)
                {
                    b += p[0] * *w;
                    g += p[1] * *w;
                    red += p[2] * *w;
                }
                write[0] = b;
                write[1] = g;
                write[2] = red;
            }
        }
    }

    // For each new pixel: the source pixels it covers and how much of each, as weights that add up to One.
    private static Taps Build(int src, int dest)
    {
        double ratio = (double)src / dest;
        int width = (int)Math.Ceiling(ratio) + 2;
        int[] start = new int[dest];
        int[] count = new int[dest];
        int[] weight = new int[dest * width];
        for (int i = 0; i < dest; i++)
        {
            double from = i * ratio;
            double to = Math.Min(src, (i + 1) * ratio);
            int first = Math.Min(src - 1, (int)Math.Floor(from));
            int last = Math.Max(first, Math.Min(src - 1, (int)Math.Ceiling(to) - 1));
            int n = Math.Min(width, last - first + 1);
            start[i] = first;
            count[i] = n;
            int total = 0;
            int biggest = 0;
            for (int t = 0; t < n; t++)
            {
                double left = Math.Max(from, first + t);
                double right = Math.Min(to, first + t + 1);
                int w = (int)Math.Round(Math.Max(0, right - left) / (to - from) * One);
                weight[i * width + t] = w;
                total += w;
                if (w > weight[i * width + biggest])
                    biggest = t;
            }
            weight[i * width + biggest] += One - total;
        }
        return new Taps { Start = start, Count = count, Weight = weight, Width = width };
    }
}
