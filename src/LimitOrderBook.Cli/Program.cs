using System.Diagnostics;
using System.Runtime.InteropServices;
using LimitOrderBook;
using LimitOrderBook.Settlement;

return args.FirstOrDefault() switch
{
    "bench" => Bench.Run(Args.Parse(args[1..])),
    "settle" => await Settle.RunAsync(Args.Parse(args[1..])),
    _ => Usage(),
};

static int Usage()
{
    Console.WriteLine("""
        usage:
          lob bench  [--orders 1000000] [--seed 42]
              Replay a seeded order stream; report throughput and per-order latency.
          lob settle [--ledger http://localhost:8080] [--orders 5000] [--traders 20] [--seed 7] [--concurrency 16]
              Match a stream, settle every trade in the payments ledger, and check
              the ledger's balances against the engine's trades.
        """);
    return 2;
}

sealed class Args(Dictionary<string, string> values)
{
    public static Args Parse(string[] argv)
    {
        var d = new Dictionary<string, string>();
        for (int i = 0; i + 1 < argv.Length; i += 2)
        {
            if (!argv[i].StartsWith("--"))
            {
                throw new ArgumentException($"expected --name value, got '{argv[i]}'");
            }
            d[argv[i][2..]] = argv[i + 1];
        }
        return new Args(d);
    }

    public int Int(string name, int fallback) => values.TryGetValue(name, out var v) ? int.Parse(v) : fallback;

    public string Str(string name, string fallback) => values.GetValueOrDefault(name, fallback);
}

static class Bench
{
    public static int Run(Args a)
    {
        int n = a.Int("orders", 1_000_000);
        int seed = a.Int("seed", 42);
        var ops = Workload.Generate(n, seed);
        int places = ops.Count(o => o.Kind == OpKind.Place);

        // Warm-up: let tiered JIT and PGO settle before measuring.
        for (int i = 0; i < 3; i++)
        {
            Replay(ops);
        }

        // Throughput: whole stream, no per-op timing overhead.
        const int runs = 5;
        var rates = new double[runs];
        OrderBook book = null!;
        long allocated = 0;
        int gen0 = 0;
        for (int r = 0; r < runs; r++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            int gc0 = GC.CollectionCount(0);
            long t0 = Stopwatch.GetTimestamp();
            book = Replay(ops);
            double secs = Stopwatch.GetElapsedTime(t0).TotalSeconds;
            rates[r] = n / secs;
            allocated = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            gen0 = GC.CollectionCount(0) - gc0;
        }
        Array.Sort(rates);

        // Latency: time each operation individually. Stopwatch adds ~20-40 ns
        // per sample, so these are upper bounds.
        var ticks = new long[n];
        var timed = new OrderBook();
        for (int i = 0; i < n; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            Workload.Apply(timed, ops[i]);
            ticks[i] = Stopwatch.GetTimestamp() - t0;
        }
        Array.Sort(ticks);
        double Ns(double p) => ticks[Math.Min(n - 1, (int)(p * n))] * 1e9 / Stopwatch.Frequency;

        Console.WriteLine($"""
            workload:        {n:N0} ops (seed {seed}): {places:N0} places, {n - places:N0} cancels
            trades:          {book.TradeCount:N0}; resting at end: {book.OrderCount:N0} orders, {book.LevelCount(Side.Buy)} bid / {book.LevelCount(Side.Sell)} ask levels
            throughput:      {rates[runs / 2]:N0} ops/sec (median of {runs}; min {rates[0]:N0}, max {rates[^1]:N0})
            latency p50:     {Ns(0.50):N0} ns
            latency p99:     {Ns(0.99):N0} ns
            latency p99.9:   {Ns(0.999):N0} ns
            latency max:     {ticks[^1] * 1e9 / Stopwatch.Frequency:N0} ns
            allocated/op:    {(double)allocated / n:N1} bytes; gen0 GCs per run: {gen0}
            runtime:         {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} CPUs
            """);
        return 0;
    }

    private static OrderBook Replay(Op[] ops)
    {
        var book = new OrderBook();
        foreach (ref readonly var op in ops.AsSpan())
        {
            Workload.Apply(book, op);
        }
        return book;
    }
}

static class Settle
{
    private sealed class TradeLog : ITradeListener
    {
        public readonly List<Trade> Trades = [];

        public void OnTrade(in Trade trade) => Trades.Add(trade);
    }

    public static async Task<int> RunAsync(Args a)
    {
        var baseUrl = a.Str("ledger", "http://localhost:8080");
        int n = a.Int("orders", 5_000);
        int traders = a.Int("traders", 20);
        int seed = a.Int("seed", 7);
        int concurrency = a.Int("concurrency", 16);
        string runId = Guid.NewGuid().ToString("N")[..12];

        using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };
        var ledger = new LedgerClient(http);
        var accounts = new SettlementAccounts();
        var traderIds = Enumerable.Range(1, traders).Select(i => (long)i).ToArray();

        // 1. Accounts: an overdraft-allowed issuer per currency, then one cash
        //    and one asset account per trader, funded from the issuers.
        Console.WriteLine($"run {runId}: setting up {traders} traders in {baseUrl}");
        await ledger.EnsureAccountAsync(accounts.CashIssuer, accounts.CashCurrency, overdraftAllowed: true);
        await ledger.EnsureAccountAsync(accounts.AssetIssuer, accounts.AssetCode, overdraftAllowed: true);
        foreach (var t in traderIds)
        {
            await ledger.EnsureAccountAsync(accounts.Cash(t), accounts.CashCurrency, overdraftAllowed: false);
            await ledger.EnsureAccountAsync(accounts.Asset(t), accounts.AssetCode, overdraftAllowed: false);
            await Require(ledger.TransferAsync($"lob-{runId}-fund-cash-{t}", accounts.CashIssuer, accounts.Cash(t),
                1_000_000_000, accounts.CashCurrency), "fund cash");
            await Require(ledger.TransferAsync($"lob-{runId}-fund-asset-{t}", accounts.AssetIssuer, accounts.Asset(t),
                10_000_000, accounts.AssetCode), "fund asset");
        }
        var before = await Balances(ledger, traderIds, accounts);

        // 2. Match. Prices are cents around $100.00.
        var log = new TradeLog();
        var book = new OrderBook(log);
        var ops = Workload.Generate(n, seed, new Workload.Options { Traders = traders });
        foreach (var op in ops)
        {
            Workload.Apply(book, op);
        }
        Console.WriteLine($"matched {n:N0} ops into {log.Trades.Count:N0} trades");

        // 3. Settle every trade as two idempotent transfers, in parallel.
        var settler = new TradeSettler(ledger, accounts, runId);
        var results = new SettlementResult[log.Trades.Count];
        long t0 = Stopwatch.GetTimestamp();
        await Parallel.ForEachAsync(Enumerable.Range(0, log.Trades.Count),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency },
            async (i, ct) => results[i] = await settler.SettleAsync(log.Trades[i], ct));
        var elapsed = Stopwatch.GetElapsedTime(t0);
        int failed = results.Count(r => !r.Succeeded);
        Console.WriteLine($"settled {results.Length:N0} trades as {2 * results.Length:N0} transfers in {elapsed.TotalSeconds:N1}s " +
                          $"({2 * results.Length / elapsed.TotalSeconds:N0} transfers/s), {failed} failed");
        foreach (var r in results.Where(r => !r.Succeeded).Take(5))
        {
            Console.WriteLine($"  trade {r.TradeId}: cash {r.Cash.ErrorCode ?? "ok"}, asset {r.Asset.ErrorCode ?? "ok"}");
        }

        // 4. Simulate a settler that crashed and restarted: settle the first
        //    trades again. Every leg must be a replay, and no balance may move.
        int redo = Math.Min(200, log.Trades.Count);
        int replays = 0;
        foreach (var trade in log.Trades.Take(redo))
        {
            var r = await settler.SettleAsync(trade);
            if (r.Cash.Status == TransferStatus.Replayed && r.Asset.Status == TransferStatus.Replayed)
            {
                replays++;
            }
        }
        Console.WriteLine($"re-settled first {redo} trades: {replays}/{redo} were idempotent replays");

        // 5. The ledger must agree with the engine, account by account.
        var after = await Balances(ledger, traderIds, accounts);
        var expected = TradeSettler.ExpectedDeltas(log.Trades, accounts);
        int mismatches = 0;
        foreach (var (account, start) in before)
        {
            long want = start + expected.GetValueOrDefault(account);
            if (after[account] != want)
            {
                mismatches++;
                Console.WriteLine($"  MISMATCH account {account}: ledger {after[account]}, engine implies {want}");
            }
        }
        Console.WriteLine(mismatches == 0
            ? $"ledger matches the engine's trades for all {before.Count} trader accounts"
            : $"{mismatches} accounts disagree with the engine");

        return failed == 0 && mismatches == 0 && replays == redo ? 0 : 1;
    }

    private static async Task<Dictionary<long, long>> Balances(LedgerClient ledger, long[] traders, SettlementAccounts accounts)
    {
        var balances = new Dictionary<long, long>();
        foreach (var t in traders)
        {
            balances[accounts.Cash(t)] = await ledger.GetBalanceAsync(accounts.Cash(t));
            balances[accounts.Asset(t)] = await ledger.GetBalanceAsync(accounts.Asset(t));
        }
        return balances;
    }

    private static async Task Require(Task<TransferOutcome> transfer, string what)
    {
        var outcome = await transfer;
        if (!outcome.Succeeded)
        {
            throw new InvalidOperationException($"{what}: {outcome.HttpStatus} {outcome.ErrorCode}");
        }
    }
}
