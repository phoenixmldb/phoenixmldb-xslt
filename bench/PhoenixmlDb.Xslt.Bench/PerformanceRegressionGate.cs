namespace PhoenixmlDb.Xslt.Bench;

/// <summary>
/// Deterministic CI checks for hot-path growth. Managed allocation is much less noisy than wall
/// time and exposes repeated full-tree scans directly.
/// </summary>
public static class PerformanceRegressionGate
{
    public static async Task RunAsync()
    {
        await CheckGrowthAsync<KeyLookupBenchmark, KeyLookupBenchmark>(
            "key(): 100 to 1,000 nodes/lookups",
            new KeyLookupBenchmark { Nodes = 100, Lookups = 100 }.Setup,
            async bench => await ((KeyLookupBenchmark)bench).Apply(),
            new KeyLookupBenchmark { Nodes = 1_000, Lookups = 1_000 }.Setup,
            async bench => await ((KeyLookupBenchmark)bench).Apply(),
            16);

        await CheckGrowthAsync<IdLookupBenchmark, IdLookupBenchmark>(
            "id(): 100 to 1,000 nodes/lookups",
            new IdLookupBenchmark { Nodes = 100, Lookups = 100 }.Setup,
            async bench => await ((IdLookupBenchmark)bench).Apply(),
            new IdLookupBenchmark { Nodes = 1_000, Lookups = 1_000 }.Setup,
            async bench => await ((IdLookupBenchmark)bench).Apply(),
            16);

        await CheckGrowthAsync<PositionalPatternBenchmark, PositionalPatternBenchmark>(
            "outer positional pattern: 100 to 400 items",
            new PositionalPatternBenchmark
            {
                Pattern = "(data/descendant::item)[1]",
                ItemsPerGroup = 10,
            }.Setup,
            async bench => await ((PositionalPatternBenchmark)bench).Apply(),
            new PositionalPatternBenchmark
            {
                Pattern = "(data/descendant::item)[1]",
                ItemsPerGroup = 40,
            }.Setup,
            async bench => await ((PositionalPatternBenchmark)bench).Apply(),
            6);
    }

    private static async Task CheckGrowthAsync<TSmall, TLarge>(
        string label,
        Action smallSetup,
        Func<TSmall, Task<string>> smallRun,
        Action largeSetup,
        Func<TLarge, Task<string>> largeRun,
        double maximumRatio)
    {
        smallSetup();
        largeSetup();

        var small = GetBenchmark(smallSetup.Target);
        var large = GetBenchmark(largeSetup.Target);
        var smallBytes = await AllocatedAsync(() => smallRun((TSmall)small));
        var largeBytes = await AllocatedAsync(() => largeRun((TLarge)large));
        var ratio = (double)largeBytes / smallBytes;
        Console.WriteLine($"{label}: {smallBytes:N0} -> {largeBytes:N0} B ({ratio:F2}x; limit {maximumRatio:F2}x)");
        if (ratio > maximumRatio)
            throw new InvalidOperationException($"{label} allocation growth {ratio:F2}x exceeded {maximumRatio:F2}x.");

        static object GetBenchmark(object? target) =>
            target ?? throw new InvalidOperationException("Benchmark setup did not capture an instance.");
    }

    private static async Task<long> AllocatedAsync(Func<Task<string>> run)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await run().ConfigureAwait(false);
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }
}
