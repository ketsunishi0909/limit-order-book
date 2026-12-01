using System.Diagnostics;
using System.Runtime.InteropServices;
using LimitOrderBook;
using LimitOrderBook.Persistence;
using LimitOrderBook.Settlement;

return args.FirstOrDefault() switch
{
    "bench" => Bench.Run(Args.Parse(args[1..])),
    "settle" => await Settle.RunAsync(Args.Parse(args[1..])),
    "journal" => JournalDemo.Run(Args.Parse(args[1..])),
    _ => Usage(),
};

static int Usage()
{
    Console.WriteLine("""
        usage:
          lob bench  [--orders 1000000] [--seed 42] [--mix basic|full] [--pooling on|off]
              Replay a seeded order stream; report throughput and per-order latency.
              basic: limit, market and cancel. full: also amends, stops, icebergs,
              fill-or-kill and post-only orders.
          lob journal [--orders 1000000] [--seed 42] [--dir <temp>]
              Journal a full-mix stream at each durability level, then crash it
              (cut the journal mid-record), recover, and check the recovered book
              against one that never crashed. Reports throughput and recovery time.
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
        string mix = a.Str("mix", "basic");
        bool pooling = a.Str("pooling", "on") != "off";
        var ops = Workload.Generate(n, seed, mix == "full" ? Workload.Options.FullMix : null);
        int places = ops.Count(o => o.Kind == OpKind.Place);
        int amends = ops.Count(o => o.Kind == OpKind.Amend);

        // Warm-up: let tiered JIT and PGO settle before measuring.
        for (int i = 0; i < 3; i++)
        {
            Replay(ops, pooling);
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
            book = Replay(ops, pooling);
            double secs = Stopwatch.GetElapsedTime(t0).TotalSeconds;
            rates[r] = n / secs;
            allocated = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            gen0 = GC.CollectionCount(0) - gc0;
        }
        Array.Sort(rates);

        // Latency: time each operation individually. Stopwatch adds ~20-40 ns
        // per sample, so these are upper bounds.
        var ticks = new long[n];
        var timed = new OrderBook(pooling: pooling);
        for (int i = 0; i < n; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            Workload.Apply(timed, ops[i]);
            ticks[i] = Stopwatch.GetTimestamp() - t0;
        }
        Array.Sort(ticks);
        double Ns(double p) => ticks[Math.Min(n - 1, (int)(p * n))] * 1e9 / Stopwatch.Frequency;

        Console.WriteLine($"""
            workload:        {n:N0} ops (seed {seed}, {mix} mix, pooling {(pooling ? "on" : "off")}): {places:N0} places, {amends:N0} amends, {n - places - amends:N0} cancels
            trades:          {book.TradeCount:N0}; resting at end: {book.OrderCount:N0} orders, {book.PendingStopCount:N0} pending stops, {book.LevelCount(Side.Buy)} bid / {book.LevelCount(Side.Sell)} ask levels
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

    private static OrderBook Replay(Op[] ops, bool pooling)
    {
        var book = new OrderBook(pooling: pooling);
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

static class JournalDemo
{
    public static int Run(Args a)
    {
        int n = a.Int("orders", 1_000_000);
        int seed = a.Int("seed", 42);
        string root = a.Str("dir", Path.Combine(Path.GetTempPath(), "lob-journal-" + Guid.NewGuid().ToString("N")[..8]));
        var ops = Workload.Generate(n, seed, Workload.Options.FullMix);
        Console.WriteLine($"{n:N0} full-mix ops (seed {seed}) in {root}");

        // Warm-up, so that JIT compilation is not timed: run the engine and the
        // journal code on a throwaway copy first.
        string warmDir = Path.Combine(root, "warmup");
        using (var j = JournaledOrderBook.Open(warmDir, options: JournalOptions.Buffered))
        {
            foreach (var op in ops.AsSpan(0, Math.Min(n, 200_000)))
            {
                j.Apply(op);
            }
        }
        using (var j = JournaledOrderBook.Open(warmDir))
        {
            j.Checkpoint();
        }
        JournaledOrderBook.Recover(warmDir);
        for (int w = 0; w < 2; w++)
        {
            var warm = new OrderBook();
            foreach (ref readonly var op in ops.AsSpan())
            {
                Workload.Apply(warm, op);
            }
        }

        // Baseline: the same stream with no journal at all.
        var plain = new OrderBook();
        long t0 = Stopwatch.GetTimestamp();
        foreach (ref readonly var op in ops.AsSpan())
        {
            Workload.Apply(plain, op);
        }
        Console.WriteLine($"  {"no journal",-34} {n / Stopwatch.GetElapsedTime(t0).TotalSeconds,12:N0} ops/s");

        // fsync per command is far slower; time it on a prefix.
        var modes = new (string Name, JournalOptions Options, int Ops)[]
        {
            ("buffered (write per 1,000)", JournalOptions.Buffered, n),
            ("process-crash-safe (write per op)", JournalOptions.ProcessCrashSafe, n),
            ("group commit (fsync per 1,000)", JournalOptions.GroupCommit, n),
            ("fsync every op", JournalOptions.EveryCommandSynced, Math.Min(n, 20_000)),
        };
        string? fullJournalDir = null;
        foreach (var (name, options, count) in modes)
        {
            string dir = Path.Combine(root, name.Split(' ')[0] + (options.Fsync ? "-fsync" : "") + options.FlushEveryRecords);
            Directory.CreateDirectory(dir);
            t0 = Stopwatch.GetTimestamp();
            using (var j = JournaledOrderBook.Open(dir, options: options))
            {
                for (int i = 0; i < count; i++)
                {
                    j.Apply(ops[i]);
                }
            }
            double secs = Stopwatch.GetElapsedTime(t0).TotalSeconds;
            string suffix = count < n ? $"  (first {count:N0} ops)" : "";
            Console.WriteLine($"  {name,-34} {count / secs,12:N0} ops/s{suffix}");
            fullJournalDir ??= dir;
        }

        // Crash: cut the journal in the middle of a record near 70%.
        string journal = Path.Combine(fullJournalDir!, JournaledOrderBook.JournalFile);
        long size = new FileInfo(journal).Length;
        long cut = size * 7 / 10 + 3;
        using (var f = new FileStream(journal, FileMode.Open, FileAccess.Write))
        {
            f.SetLength(cut);
        }
        var (recovered, r) = JournaledOrderBook.Recover(fullJournalDir!);
        var reference = new OrderBook();
        for (long i = 0; i < r.RecordsReplayed; i++)
        {
            Workload.Apply(reference, ops[i]);
        }
        bool same = Snapshot(recovered).AsSpan().SequenceEqual(Snapshot(reference));
        Console.WriteLine($"""
            crash: journal cut at byte {cut:N0} of {size:N0}
              recovered {r.RecordsReplayed:N0} commands in {r.Elapsed.TotalMilliseconds:N0} ms ({r.RecordsReplayed / r.Elapsed.TotalSeconds:N0} commands/s); discarded {r.DiscardedBytes} torn bytes ({r.DiscardReason})
              recovered book {(same ? "matches" : "DOES NOT MATCH")} a book that applied the same {r.RecordsReplayed:N0} commands without crashing
            """);

        // Snapshot: checkpoint, then recovery only loads the snapshot.
        using (var j = JournaledOrderBook.Open(fullJournalDir!))
        {
            j.Checkpoint();
        }
        var (_, fromSnapshot) = JournaledOrderBook.Recover(fullJournalDir!);
        Console.WriteLine($"""
            snapshot: {new FileInfo(Path.Combine(fullJournalDir!, JournaledOrderBook.SnapshotFile)).Length:N0} bytes for {recovered.OrderCount:N0} resting orders and {recovered.PendingStopCount:N0} stops
              recovery from snapshot: {fromSnapshot.Elapsed.TotalMilliseconds:N0} ms (replayed {fromSnapshot.RecordsReplayed} journal records)
            """);

        if (!a.Str("keep", "no").Equals("yes"))
        {
            Directory.Delete(root, recursive: true);
        }
        return same ? 0 : 1;
    }

    private static byte[] Snapshot(OrderBook book)
    {
        using var ms = new MemoryStream();
        book.WriteSnapshot(ms);
        return ms.ToArray();
    }
}
