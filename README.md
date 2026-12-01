# Limit Order Book

[![CI](https://github.com/ketsunishi0909/limit-order-book/actions/workflows/ci.yml/badge.svg)](https://github.com/ketsunishi0909/limit-order-book/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

A price-time priority matching engine in C# (.NET 10). It journals every
command so it can rebuild the exact same book after a crash, publishes order
events and level 2 market data, and settles matched trades through my
[fault-tolerant payments ledger](https://github.com/ketsunishi0909/fault-tolerant-payments-ledger)
(Go and Postgres) using idempotency keys, so a retried settlement never moves
money twice.

- **Order types**: limit, market, stop, stop-limit, iceberg, post-only; good-til-cancel,
  immediate-or-cancel and fill-or-kill; amend (keeps priority when only reducing size);
  cancel by ID; self-trade prevention. Trades execute at the resting order's price.
- **Feeds**: an event for every change to an order (rested, cancelled with a reason, stop
  triggered, amended), and coalesced level 2 updates, one per changed price level per operation.
- **Crash recovery**: a checksummed write-ahead journal plus atomic snapshots. Cut the journal
  at any byte and recovery rebuilds the book of the last complete command, down to queue
  positions and trade IDs.
- **Data structures chosen for the hot path**: O(1) cancel, O(log L) best price, pooled order
  and level objects, so a book in steady state allocates nothing per order.
- **Tested against a reference implementation**: 200 random streams covering every order type
  must produce exactly the same results, trades, order events and depth as a deliberately naive
  book, after every single operation.
- **Benchmarked** with BenchmarkDotNet and a throughput/latency runner on seeded, replayable order streams.
- **Settlement**: every trade becomes two double-entry ledger transfers, and the demo checks the
  ledger's balances against the engine's trades.

```mermaid
flowchart LR
    orders([commands]) --> journal[(journal.log<br/>CRC per record)]
    journal --> book[OrderBook<br/>price-time matching]
    book -- "Trade" --> settler[TradeSettler]
    book -- "OrderEvent" --> clients([order owners])
    book -- "LevelUpdate" --> md([market data])
    book -. "Checkpoint" .-> snap[(snapshot.bin)]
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
`Filled + Resting + Cancelled + Pending`, which always equals the order
quantity. `Pending` is a stop order's quantity while it waits for its trigger.

**Self-trade prevention.** If an incoming order would trade with a resting
order from the same trader, the resting order is cancelled instead ("cancel
resting"). Exchanges do this to prevent wash trades. It also matters for
settlement, because the ledger rejects a transfer from an account to itself.

Prices are integer ticks (cents) and quantities are integer units. There is
no floating point anywhere in matching, so there are no rounding errors.

### Order types

| Type | Behaviour |
|---|---|
| **Fill-or-kill** | Fills the whole quantity immediately or does nothing at all. The engine first checks whether enough crossing quantity exists, counting hidden iceberg quantity and skipping the trader's own orders, so a killed order leaves the book untouched. |
| **Post-only** | Rests without trading. If it would cross on arrival it is rejected (`PostOnlyWouldCross`), so the trader only ever provides liquidity. Only valid on good-til-cancel limits. |
| **Iceberg** | Shows only `DisplayQuantity` at a time. When the shown slice fills, the next slice is shown **at the back of the queue**, so it loses time priority, as on real exchanges. Depth and market data show only the displayed part. |
| **Stop / stop-limit** | Waits off the book until the last trade reaches the stop price (at or above it for a buy, at or below for a sell), then executes as a market or limit order. A stop whose trigger is already reached on arrival executes at once. |
| **Amend** | Reducing size at the same price keeps time priority. Any other change is a cancel-replace: the order goes to the back of the queue at the new price and trades if it crosses. A post-only amend that would cross is rejected and the order is left as it was. |

**Stop triggering.** Stops are checked after each operation's own matching
has finished, not in the middle of a sweep. Triggered stops run one at a
time and the condition is re-checked after each, so stops cascade: a stop's
trades can trigger the next stop. When several are triggered together, the
best stop price on each side goes first, and between the buy and sell sides
the one accepted earlier goes first. `PlaceResult` describes the order
itself; what happens to stops it triggers is reported through events.

### Events and market data

A listener that implements `IBookListener` (rather than just
`ITradeListener`) also receives:

- **`OrderEvent`**: `Rested`, `Cancelled` (with a reason: `Requested`,
  `SelfTrade`, `Unfilled` for an IOC or market remainder, `FillOrKill`),
  `StopTriggered` and `Amended`. These are emitted in order with the trades,
  so together they describe the whole life of every order, including stops
  that trigger long after they were placed.
- **`LevelUpdate`**: the new displayed quantity and order count of a price
  level; zero means the level is gone. Updates are **coalesced**: a level that
  changes several times in one operation, for example during a sweep, is
  published once with its final state when the operation ends. Each update
  carries the book's sequence number, so a subscriber knows which operation
  produced it.

A plain `ITradeListener` pays nothing for any of this.

## Crash recovery

`JournaledOrderBook` writes each command (place, amend, cancel) to
`journal.log` **before** applying it. The engine is deterministic, so
replaying the journal rebuilds exactly the same book, down to queue
positions, iceberg slices, pending stops and trade IDs.

```
journal.log  = "LOBJ" | version | record*
record       = u32 length | u32 CRC-32(payload) | payload
payload      = u64 sequence | u8 kind | fields
```

- **Torn writes.** A crash can stop a write at any byte. Recovery reads
  records until the first one that is incomplete, fails its CRC, does not
  decode, or breaks the sequence. It replays everything before that point,
  then cuts the bad tail off the file so new records append cleanly.
- **Snapshots.** `Checkpoint()` fsyncs the journal, then writes the full book
  state to a temporary file, fsyncs it and renames it over `snapshot.bin`. A
  crash at any point leaves either the old snapshot or the new one. The
  snapshot starts with the journal offset it covers, so recovery loads it and
  seeks straight to the records after it.
- **Durability is a dial.** `JournalOptions` chooses how often records are
  handed to the OS and whether to fsync them (numbers in
  [Results](#crash-recovery-1)):

| Option | What survives | Cost |
|---|---|---|
| `Buffered` | Up to the last batch of 1,000 commands is lost in a crash | Cheapest |
| `ProcessCrashSafe` | A process crash loses nothing; a power loss can lose what the OS had not written | One `write` per command |
| `GroupCommit` | A power loss loses at most the last 1,000 commands | One fsync per 1,000 commands |
| `EveryCommandSynced` | Nothing acknowledged is ever lost | One fsync per command |

Recovery also re-delivers the replayed trades to the listener. Trade IDs are
deterministic, so the settlement's idempotency keys turn those repeats into
replays instead of second transfers.

## Data structures and complexity

```
OrderBook
├── bids, asks: BookSide ─┬─ SortedSet<long> prices      (red-black tree; best = Max / Min)
│                         └─ Dictionary<long, PriceLevel>
├── buy stops, sell stops: BookSide                      (same structure, keyed by stop price)
├── orders: Dictionary<long, Order>                      (order ID -> node, for cancel and amend)
└── pool: free lists of Order and PriceLevel nodes

PriceLevel: intrusive doubly linked list of Order nodes, oldest first,
            plus cached displayed TotalQuantity and Count
```

| Operation | Cost | Why |
|---|---|---|
| Best bid / ask | O(log L) | `SortedSet.Min/Max` walks the tree without allocating |
| Place, no match, existing level | O(1) average | Dictionary lookup and append to the list tail |
| Place, new price level | O(log L) | Insert into the tree |
| Each fill | O(1) | Fill at the list head; unlink it if fully filled, or move an iceberg's refill to the tail |
| Cancel, amend | O(1) average, O(log L) if a level is added or emptied | Dictionary finds the node; unlink it from the list |
| Fill-or-kill check | O(orders within the limit price), stopping once enough is found | Walks the crossing levels before any matching |
| Stop trigger check | O(1) when no stops are pending, else O(log S) | Only the best stop on each side can be triggered first |
| Depth snapshot | O(L) | Walks the levels; not on the hot path |

Here L is the number of price levels on one side and S the number of stop prices.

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
- **Why pool the nodes?** Every resting order used to be a new object, which
  the garbage collector later had to clean up. Filled and cancelled nodes now
  go to a free list and are reused, so a book in steady state allocates
  nothing per order (a test checks this). The pool is only touched by the
  thread that owns the book.
- **Why keep order nodes small?** A large book holds one node per resting
  order, so node size shows up directly in cache misses and GC work. The
  fields only a pending stop needs (trigger type, limit price, time in force,
  acceptance sequence) live in a `StopOrder` subclass, which keeps the common
  node at 96 bytes instead of 112.
- **How are market data updates coalesced?** A level that changes is marked
  dirty and added to a list; the list is published once at the end of the
  operation. If a level empties and the same price is reused within the same
  operation (an amend that leaves a price and comes back to it), the emptied
  level object is set aside and reused rather than recycled, so subscribers
  still see one update for that price.
- **Why single-threaded?** Matching has to be sequential: each order sees the
  book left by the one before it. Real engines run one thread per instrument
  and parallelise across instruments, not inside one book. Locks would add
  cost and nondeterminism without adding throughput. Single-threaded
  determinism is also what makes journal replay exact.
- **Why a callback (`ITradeListener`) instead of returning a list of
  trades?** It avoids allocating a list for every order. The listener runs
  synchronously and must not call back into the book.

## Correctness

| Test | What it checks |
|---|---|
| `OrderBookTests` | Price improvement, partial fills, multi-level sweeps, FIFO within a level, market orders and IOC, cancels, rejections, self-trade prevention |
| `OrderTypeTests` | Hand-worked scenarios for each order type: FOK across levels, killed FOK leaves the book untouched and ignores the trader's own orders; post-only rest and reject; iceberg display, refill losing priority, sweeping hidden quantity; stop triggering, stop-limit resting, a three-stop cascade; amend keeping or losing priority; coalesced market data; a full order life cycle in events; zero allocation in steady state with pooling |
| `DifferentialTests` | 200 seeded random streams of 1,500 operations each, run against `ReferenceBook` (flat lists, re-sorted on every match). After **every** operation: the result and the trades and order events it produced must match the reference exactly, the depth must match, and a replica built only from `LevelUpdate`s must equal the book's depth, with at most one update per level. The same stream also runs through a book without pooling and a book with only a trade listener, and both must agree. The streams use a narrow price band and 4 traders, so sweeps, self-trades, stop cascades, iceberg refills, FOK kills, amends, duplicate IDs, invalid combinations and cancels of unknown orders happen constantly; each stream must contain at least one stop trigger, amend, FOK kill and self-trade. |
| `PersistenceTests` | CRC-32 check value; journal round trip; replay rebuilds a byte-identical book and the same trades; **the journal cut at 200+ byte offsets** (random, plus every byte of the last records) recovers exactly the last complete command, then resumes and recovers to the same state as a book that never crashed; a flipped bit stops replay before the damaged record; snapshot + journal tail, then 10,000 more operations side by side with a book that never crashed, with identical trades; damaged snapshots and journals that lost committed records are rejected |
| `QuantityIsConservedAcrossAStream` | Over 50,000 operations, the quantity filled by incoming orders equals the total quantity traded |
| `CheckInvariants()` | Run after the tests above: every cached level total and count matches its list, every order's displayed quantity is consistent with its iceberg peak, the order index matches the levels and the stop book, no level is empty, no market data update is left unpublished, and the book is never crossed |
| `SettlementTests` | Trade-to-transfer mapping; retries on 503 and network errors reuse the same key and body; business rejections are final and not retried |

**Checking the tests themselves.** I planted 12 bugs, one at a time, and ran
the 268 tests against each:

| Planted bug | Tests failed |
|---|---|
| Trade at the taker's price instead of the maker's | 205 |
| No self-trade prevention | 201 |
| IOC remainder rests instead of being cancelled | 202 |
| LIFO instead of FIFO within a level | 207 |
| Iceberg refill keeps its time priority | 201 |
| Buy stop triggers only above its stop price, not at it | 202 |
| Fill-or-kill counts the trader's own orders as available | 199 |
| Amend that increases size keeps priority | 38 |
| Only one stop triggers per operation (no cascade) | 201 |
| Post-only not enforced | 201 |
| A reused pooled node keeps a stale post-only flag | 76 |
| Market data not coalesced when a level is re-created | 31 |

Building the persistence tests also caught a real bug: a pooled node that had
been a stop kept its old stop fields after being reused as a plain order.
Matching never read them, but snapshots of two identical books came out
different. Moving stop-only fields into `StopOrder` made that impossible.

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
dotnet run -c Release --project src/LimitOrderBook.Cli -- bench --mix full        # every order type
dotnet run -c Release --project src/LimitOrderBook.Cli -- bench --pooling off     # without object pooling
dotnet run -c Release --project src/LimitOrderBook.Cli -- journal  # durability cost, crash + recovery
dotnet run -c Release --project bench/LimitOrderBook.Benchmarks -- --filter '*'   # BenchmarkDotNet

# Settlement demo: start the ledger first (in that repo: make up)
dotnet run -c Release --project src/LimitOrderBook.Cli -- settle --ledger http://localhost:8080
```

## Results

All runs were on an Apple M5 MacBook (10 cores) with .NET 10.0.15 on Arm64.
Raw output is in `results/`.

**Read across rows, not across sessions.** On this laptop the same
benchmark's absolute throughput varied about 2x between sessions (likely
power and thermal state). Every comparison below was run back to back in one
session, with `main` (before these changes) checked out in a separate
worktree.

### Matching engine

**BenchmarkDotNet**, per operation (`OperationsPerInvoke` = 100,000):

| Scenario | Before (`main`) | After | Allocated before → after |
|---|---|---|---|
| Mixed stream (70% limit, 5% market, 25% cancel) | 125.4 ns | **117.1 ns** | 64 B → **22 B** |
| Full mix (all order types) | n/a | 138.1 ns | 30 B |
| Place + full match | 33.2 ns | 35.6 ns | 92 B → **24 B** |
| Place, no match (order rests) | 202.4 ns | 228.0 ns | 166 B → 182 B |

**`lob bench`**, 1,000,000 operations (seed 42; same 623,683 trades and
72,868 resting orders before and after, so behaviour on the original
workload is unchanged):

| | Throughput (median of 5) | p50 | p99 | Allocated / op | Gen0 GCs / run |
|---|---|---|---|---|---|
| `main` | 6.93M ops/s | 83 ns | 375 ns | 63 B | 7 |
| After, pooling off | 6.41M ops/s | 83 ns | 417 ns | 71 B | 7 |
| **After, pooling on** | **7.44M ops/s** | 83 ns | 416 ns | **22 B** | **2** |
| After, full mix, pooling on | 6.76M ops/s | 125 ns | 875 ns | 30 B | 3 |

**Reading these numbers honestly:**
- On the original workload the engine is now about 7% faster and allocates a
  third as much, because of pooling. Without pooling the new engine is about
  8% *slower* than before: nodes are bigger (iceberg and post-only fields)
  and each operation checks for stops and market data. Pooling more than pays
  that back.
- **Resting an order got about 13% slower** (202 → 228 ns). In that benchmark
  the book only grows, so there is nothing to reuse, and each node is 16 bytes
  bigger than before. A large one-sided book pays this cost.
- `place + full match` is 7% slower per operation but allocates a quarter as
  much, so it causes far fewer GCs in a long run.
- `lob bench` is slower than the BenchmarkDotNet mixed stream because its
  1M-operation stream grows the book to 72,868 resting orders. The order
  index and level lists no longer fit in cache, so lookups miss more often.
- Per-operation latency is measured with `Stopwatch`, whose clock ticks about
  every 42 ns on macOS. That adds overhead, so the percentiles are upper
  bounds at a coarse resolution.
- The worst single operation still takes milliseconds. On a laptop that is
  most likely a GC pause or OS scheduling, not the algorithm, but I haven't
  verified which. Pinning a core and isolating it would be the next step to
  measure tails properly.
- The remaining ~22 bytes per operation are the book growing: new nodes for
  the 72,868 orders still resting at the end, and the dictionaries and trees
  resizing as they fill. A book that is not growing allocates nothing per order.

### Crash recovery

`lob journal`, 1,000,000 full-mix operations:

| Journal mode | Throughput |
|---|---|
| No journal | 6.69M ops/s |
| Buffered (write per 1,000 commands) | 2.45M ops/s |
| Process-crash-safe (write per command) | 0.33M ops/s |
| Group commit (fsync per 1,000 commands) | 0.24M ops/s |
| fsync every command | 289 ops/s |

| Recovery | |
|---|---|
| Journal cut mid-record at 70% (40 MB) | **699,981 commands replayed in 286 ms** (2.4M commands/s); 65 torn bytes discarded; recovered book byte-identical to one that never crashed |
| From a snapshot (1.6 MB: 31,856 resting orders, 73 stops) | **32 ms** |

- fsync dominates: about 3.5 ms each on this laptop's SSD, so durable
  per-command writes give ~290 commands/s. That is why real matching engines
  batch (group commit) or replicate the journal to another machine instead
  of fsyncing every order. With group commit, an order should only be
  acknowledged once the batch containing it has been fsynced (`Commit()`).
- "Process-crash-safe" throughput swung between 330k and 660k ops/s between
  runs; it is one system call per command, which is sensitive to whatever
  else the OS is doing.
- **Not done yet:** the journal is never compacted. Recovery skips the part a
  snapshot covers, but the file keeps growing. The next step would be journal
  segments, deleting old segments once a snapshot covers them.

### Settlement through the ledger

`lob settle` against the payments ledger running locally in Docker (20
traders, 5,000 operations; measured before these changes, and the settlement
path did not change):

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
| `src/LimitOrderBook` | Matching engine, order types, events and market data, object pool, snapshots, seeded workload generator |
| `src/LimitOrderBook/Persistence` | Write-ahead journal, CRC-32, `JournaledOrderBook` and recovery |
| `src/LimitOrderBook.Settlement` | Ledger HTTP client with idempotent retries, trade-to-transfer mapping |
| `src/LimitOrderBook.Cli` | `lob bench`, `lob journal` and `lob settle` |
| `tests/LimitOrderBook.Tests` | Unit, order-type, differential, persistence and settlement tests (xUnit) |
| `bench/LimitOrderBook.Benchmarks` | BenchmarkDotNet suite |

## License

[MIT](LICENSE)
