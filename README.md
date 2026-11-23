# Limit Order Book

[![CI](https://github.com/ketsunishi0909/limit-order-book/actions/workflows/ci.yml/badge.svg)](https://github.com/ketsunishi0909/limit-order-book/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

A price-time priority matching engine in C# (.NET 10). Matched trades settle
through my [fault-tolerant payments ledger](https://github.com/ketsunishi0909/fault-tolerant-payments-ledger)
(Go and Postgres), using idempotency keys so that a retried settlement never
moves money twice.

- **Matching**: limit and market orders, good-til-cancel and immediate-or-cancel, cancel by ID,
  self-trade prevention. Trades execute at the resting order's price.
- **Data structures chosen for the hot path**: O(1) cancel, O(log L) best price, no allocation per fill.
- **Tested against a reference implementation**: 200 random streams must produce exactly the same
  trades, results and book as a deliberately naive book.
- **Benchmarked** with BenchmarkDotNet and a throughput/latency runner on a seeded, replayable order stream.
- **Settlement**: every trade becomes two double-entry ledger transfers, and the demo checks the
  ledger's balances against the engine's trades.

```mermaid
flowchart LR
    orders([order stream]) --> book[OrderBook<br/>price-time matching]
    book -- "Trade" --> settler[TradeSettler]
    settler -- "POST /transfers<br/>Idempotency-Key = run + trade + leg" --> ledger[(payments ledger<br/>Go + Postgres)]
    settler -. "retry 503 / timeouts<br/>with the same key" .-> ledger
```

## How matching works

An incoming buy matches the **lowest** ask first. A sell matches the
**highest** bid first. Within one price, the **oldest** order fills first.
Matching continues while the incoming limit price crosses the best opposite
price; a market order takes any price. The trade price is always the resting
order's price, so an aggressive order gets any price improvement.

Whatever is left afterwards either rests on the book (good-til-cancel) or is
cancelled (immediate-or-cancel and market orders). `PlaceResult` reports
`Filled + Resting + Cancelled`, which always equals the order quantity.

**Self-trade prevention.** If an incoming order would trade with a resting
order from the same trader, the resting order is cancelled instead ("cancel
resting"). Exchanges do this to prevent wash trades. It also matters for
settlement, because the ledger rejects a transfer from an account to itself.

Prices are integer ticks (cents) and quantities are integer units. There is
no floating point anywhere in matching, so there are no rounding errors.

## Data structures and complexity

```
OrderBook
├── bids: BookSide ─┬─ SortedSet<long> prices     (red-black tree; Max = best bid)
│                   └─ Dictionary<long, PriceLevel>
├── asks: BookSide ─┬─ SortedSet<long> prices     (Min = best ask)
│                   └─ Dictionary<long, PriceLevel>
└── orders: Dictionary<long, Order>               (order ID -> node, for cancel)

PriceLevel: intrusive doubly linked list of Order nodes, oldest first,
            plus cached TotalQuantity and Count
```

| Operation | Cost | Why |
|---|---|---|
| Best bid / ask | O(log L) | `SortedSet.Min/Max` walks the tree without allocating |
| Place, no match, existing level | O(1) average | Dictionary lookup and append to the list tail |
| Place, new price level | O(log L) | Insert into the tree |
| Each fill | O(1) | Fill at the list head; unlink it if fully filled |
| Cancel | O(1) average, O(log L) if the level empties | Dictionary finds the node; unlink it from the list |
| Depth snapshot | O(L) | Walks the levels; not on the hot path |

Here L is the number of price levels on one side, not the number of orders.

**Design choices worth explaining:**

- **Why an intrusive linked list per level instead of `Queue<Order>`?**
  A queue gives O(1) removal at the head but O(n) cancel from the middle.
  Cancels are often a large share of real order traffic. Making the order
  itself the list node gives O(1) cancel, and a fill allocates nothing.
- **Why `SortedSet<long>` plus a `Dictionary` instead of
  `SortedDictionary<long, PriceLevel>`?** Getting the first element of a
  `SortedDictionary` goes through an enumerator, which allocates internally.
  `SortedSet.Min` and `Max` walk the tree without allocating, and the
  dictionary gives O(1) access to a level that already exists.
- **Why single-threaded?** Matching has to be sequential: each order sees the
  book left by the one before it. Real engines run one thread per instrument
  and parallelise across instruments, not inside one book. Locks would add
  cost and nondeterminism without adding throughput.
- **Why a callback (`ITradeListener`) instead of returning a list of
  trades?** It avoids allocating a list for every order. The listener runs
  synchronously and must not call back into the book.

## Correctness

| Test | What it checks |
|---|---|
| `OrderBookTests` | Price improvement, partial fills, multi-level sweeps, FIFO within a level, market orders and IOC, cancels, rejections, self-trade prevention |
| `DifferentialTests` | 200 seeded random streams of 1,500 operations each, run against `ReferenceBook` (one flat list, re-sorted on every match). Every `PlaceResult`, every trade and the final depth must be identical. The streams use a narrow price band and 4 traders, so sweeps, self-trades, duplicate IDs, invalid orders and cancels of unknown orders happen constantly. |
| `QuantityIsConservedAcrossAStream` | Over 50,000 operations, the quantity filled by incoming orders equals the total quantity traded |
| `CheckInvariants()` | Run after the tests above: every cached level total and count matches its list, the order index matches the levels, no level is empty, and the book is never crossed |
| `SettlementTests` | Trade-to-transfer mapping; retries on 503 and network errors reuse the same key and body; business rejections are final and not retried |

## Settlement through the payments ledger

Each trader has two ledger accounts: cash (USD, in cents) and the asset
(`ACM`, one unit per share, which the ledger treats like any other
currency). A trade of `q` shares at price `p` becomes:

| Leg | From | To | Amount | Idempotency-Key |
|---|---|---|---|---|
| cash | buyer cash | seller cash | `p × q` USD | `lob-{run}-trade-{id}-cash` |
| asset | seller asset | buyer asset | `q` ACM | `lob-{run}-trade-{id}-asset` |

The key depends only on the run, the trade and the leg, so settlement is safe
to retry:

- a 503, a timeout or a dropped connection is retried with **the same key**.
  If the first attempt had committed, the ledger replays its reply instead of
  moving the money again;
- a business rejection such as `insufficient_funds` is the final answer for
  that key, and is not retried.

`lob settle` runs the whole flow against a live ledger:

1. It creates accounts and funds each trader from issuer accounts.
2. It matches a seeded stream and settles every trade concurrently.
3. It **re-settles the first 200 trades**, as a settler that crashed and
   restarted would. Every leg must come back as an `Idempotent-Replayed`
   reply.
4. It checks every trader account in the ledger against the balance changes
   implied by the engine's trades.

**Known limitation.** The two legs are two separate ledger transactions. If
the cash leg succeeds and the asset leg is rejected, the trade is half
settled. Retries with the same keys make it converge eventually, but only if
the rejection is transient. Real systems avoid this with either an atomic
multi-leg transfer or pre-trade checks that reserve funds when the order is
placed. The ledger's next feature would be a multi-leg
`POST /transfers/batch`.

## Running it

Requires the .NET 10 SDK.

```bash
dotnet test                                                        # all tests
dotnet run -c Release --project src/LimitOrderBook.Cli -- bench    # throughput + latency, 1M ops
dotnet run -c Release --project bench/LimitOrderBook.Benchmarks -- --filter '*'   # BenchmarkDotNet

# Settlement demo: start the ledger first (in that repo: make up)
dotnet run -c Release --project src/LimitOrderBook.Cli -- settle --ledger http://localhost:8080
```

## Results

All runs were on an Apple M5 MacBook (10 cores) with .NET 10.0.15 on Arm64.
Raw output is in `results/`.

### Matching engine

**BenchmarkDotNet**, per operation (`OperationsPerInvoke` = 100,000):

| Scenario | Mean | Median | Allocated | Implied rate |
|---|---|---|---|---|
| Mixed stream (70% limit, 5% market, 25% cancel) | 70.5 ns | 68.7 ns | 64 B | ~14M ops/s |
| Place, no match (order rests) | 115.7 ns | 108.9 ns | 166 B | ~8.6M ops/s |
| Place + full match | 24.4 ns | 22.2 ns | 92 B | ~41M ops/s |

**`lob bench`**, 1,000,000 operations (seed 42; 749,883 places, 250,117
cancels, 623,683 trades):

| Throughput (median of 5) | p50 | p99 | p99.9 | Allocated / op |
|---|---|---|---|---|
| **5.58M ops/s** (min 3.17M, max 6.97M) | 250 ns | 1.1 µs | 3.6 µs | 63 B |

**Reading these numbers honestly:**
- `lob bench` is slower than the BenchmarkDotNet mixed stream because its
  1M-operation stream grows the book to 72,868 resting orders. The order
  index and level lists no longer fit in cache, so lookups miss more often.
  The BenchmarkDotNet run uses 100k operations and keeps the book small.
- Per-operation latency is measured with `Stopwatch`, whose clock ticks about
  every 42 ns on macOS. That adds overhead, so the percentiles are upper
  bounds at a coarse resolution.
- The worst single operation took 69 ms, and throughput varied about 2x
  between runs. On a laptop that is most likely a GC pause or OS scheduling,
  not the algorithm, but I haven't verified which. Pinning a core and
  isolating it would be the next step to measure tails properly.
- Allocation is about one `Order` object per resting order. Pooling `Order`
  and `PriceLevel` objects would remove it and the gen0 collections it
  causes. That is the obvious next optimisation, and I left it out to keep
  the code readable.
- **Correctness of the tests themselves:** I planted four bugs, one at a
  time: trading at the taker's price, no self-trade prevention, IOC orders
  resting, and LIFO instead of FIFO within a level. Each one failed 201–202
  of the 224 tests.

### Settlement through the ledger

`lob settle` against the payments ledger running locally in Docker (20
traders, 5,000 operations):

| | |
|---|---|
| Trades matched | 2,968 |
| Ledger transfers | 5,936 in 1.8 s (3,382 transfers/s at concurrency 16), **0 failed** |
| Re-settled after a simulated crash | 200 trades, **200/200 idempotent replays**, no balance moved |
| Ledger vs engine | **all 40 trader accounts match** the engine's trades |
| Ledger invariant check afterwards | **0 violations**, outbox fully published |

## Project layout

| Path | Contents |
|---|---|
| `src/LimitOrderBook` | Matching engine, data structures, seeded workload generator |
| `src/LimitOrderBook.Settlement` | Ledger HTTP client with idempotent retries, trade-to-transfer mapping |
| `src/LimitOrderBook.Cli` | `lob bench` and `lob settle` |
| `tests/LimitOrderBook.Tests` | Unit, differential and settlement tests (xUnit) |
| `bench/LimitOrderBook.Benchmarks` | BenchmarkDotNet suite |

## License

[MIT](LICENSE)
