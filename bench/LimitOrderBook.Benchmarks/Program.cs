using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using LimitOrderBook;

BenchmarkSwitcher.FromTypes([typeof(MatchingBenchmarks)]).Run(args);

/// <summary>
/// Per-operation cost of the matching engine. Results are reported per order
/// (OperationsPerInvoke), so orders/sec = 1e9 / Mean(ns).
/// </summary>
[MemoryDiagnoser]
public class MatchingBenchmarks
{
    private const int N = 100_000;
    private Op[] _mixed = [];
    private Op[] _fullMix = [];
    private OrderRequest[] _resting = [];
    private OrderRequest[] _crossing = [];

    [GlobalSetup]
    public void Setup()
    {
        // Realistic mix: 70% limits around the mid, 5% market, 25% cancels.
        _mixed = Workload.Generate(N, seed: 42);

        // Every order type: amends, stops, icebergs, fill-or-kill, post-only.
        _fullMix = Workload.Generate(N, seed: 42, Workload.Options.FullMix);

        // Orders that never cross: measures inserting into the book.
        var rng = new Random(1);
        _resting = Enumerable.Range(0, N)
            .Select(i => OrderRequest.Limit(i + 1, 1, Side.Buy, 9_000 + rng.Next(500), 1 + rng.Next(100)))
            .ToArray();

        // Alternating sell then buy at one price: every second order trades.
        _crossing = Enumerable.Range(0, N)
            .Select(i => OrderRequest.Limit(i + 1, 1 + (i % 2), i % 2 == 0 ? Side.Sell : Side.Buy, 10_000, 10))
            .ToArray();
    }

    [Benchmark(OperationsPerInvoke = N, Description = "mixed stream (place/match/cancel)")]
    public int MixedStream()
    {
        var book = new OrderBook();
        foreach (ref readonly var op in _mixed.AsSpan())
        {
            Workload.Apply(book, op);
        }
        return book.OrderCount;
    }

    [Benchmark(OperationsPerInvoke = N, Description = "full mix (all order types)")]
    public int FullMixStream()
    {
        var book = new OrderBook();
        foreach (ref readonly var op in _fullMix.AsSpan())
        {
            Workload.Apply(book, op);
        }
        return book.OrderCount;
    }

    [Benchmark(OperationsPerInvoke = N, Description = "place, no match (rests)")]
    public int PlaceResting()
    {
        var book = new OrderBook();
        foreach (ref readonly var o in _resting.AsSpan())
        {
            book.Place(o);
        }
        return book.OrderCount;
    }

    [Benchmark(OperationsPerInvoke = N, Description = "place + full match")]
    public long PlaceAndMatch()
    {
        var book = new OrderBook();
        foreach (ref readonly var o in _crossing.AsSpan())
        {
            book.Place(o);
        }
        return book.TradeCount;
    }
}
