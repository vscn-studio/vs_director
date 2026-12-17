using System.Diagnostics;

internal readonly record struct Metric(long Items, long Bytes = 0, long Pages = 0, long Checksum = 0, double P95Ms = 0, long CacheHits = 0);

internal static class Bench
{
    private sealed class CandidateResult(string name, int rounds)
    {
        internal readonly string Name = name;
        internal readonly double[] Ms = new double[rounds];
        internal readonly double[] CpuMs = new double[rounds];
        internal readonly long[] Allocated = new long[rounds];
        internal readonly int[] Gc0 = new int[rounds];
        internal readonly int[] Gc1 = new int[rounds];
        internal readonly int[] Gc2 = new int[rounds];
        internal Metric Last;
    }

    internal static void Compare(string workload, int rounds, params (string Name, Func<Metric> Run)[] candidates)
    {
        rounds = Math.Clamp(rounds, 1, 30);
        Console.WriteLine($"\n{workload} ({rounds} measured rounds after one warm-up)");
        CandidateResult[] results = candidates.Select(c => new CandidateResult(c.Name, rounds)).ToArray();
        for (int c = 0; c < candidates.Length; c++)
        {
            Metric expected = candidates[c].Run();
            for (int round = 0; round < rounds; round++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                long allocated = GC.GetTotalAllocatedBytes(true);
                int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                using var process = Process.GetCurrentProcess();
                process.Refresh(); TimeSpan cpuBefore = process.TotalProcessorTime;
                var timer = Stopwatch.StartNew(); Metric actual = candidates[c].Run(); timer.Stop();
                process.Refresh();
                if (actual.Items != expected.Items || actual.Checksum != expected.Checksum)
                    throw new InvalidDataException($"{workload}/{candidates[c].Name} changed the measured result.");
                results[c].Ms[round] = timer.Elapsed.TotalMilliseconds;
                results[c].CpuMs[round] = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
                results[c].Allocated[round] = GC.GetTotalAllocatedBytes(true) - allocated;
                results[c].Gc0[round] = GC.CollectionCount(0) - g0;
                results[c].Gc1[round] = GC.CollectionCount(1) - g1;
                results[c].Gc2[round] = GC.CollectionCount(2) - g2;
                results[c].Last = actual;
            }
        }
        Console.WriteLine("candidate | mean ms | p95 ms | CPU ms | MB alloc/round | GC0/1/2 | pages/work units | cache hits | compressed bytes | checksum");
        foreach (var result in results)
        {
            Metric m = result.Last;
            Console.WriteLine($"{result.Name} | {Mean(result.Ms):F2} | {Percentile(result.Ms, .95):F2} | " +
                $"{Mean(result.CpuMs):F2} | {Mean(result.Allocated) / 1_000_000d:F2} | " +
                $"{Sum(result.Gc0)}/{Sum(result.Gc1)}/{Sum(result.Gc2)} | {m.Pages} | {m.CacheHits} | {m.Bytes} | {m.Checksum}");
        }
    }

    internal static double Percentile(double[] values, double percentile)
    {
        double[] sorted = (double[])values.Clone();
        Array.Sort(sorted);
        return sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * percentile) - 1, 0, sorted.Length - 1)];
    }

    private static double Mean(double[] values) => values.Average();
    private static double Mean(long[] values) => values.Average(static value => (double)value);
    private static long Sum(int[] values) => values.Sum(static value => (long)value);
}
