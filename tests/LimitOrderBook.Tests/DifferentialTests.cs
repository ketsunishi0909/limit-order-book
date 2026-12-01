namespace LimitOrderBook.Tests;

/// <summary>
/// A deliberately naive order book: flat lists, re-sorted on every match.
/// It is too slow for real use but simple enough to be obviously correct,
/// which makes it a reference to check the fast book against. It records
/// trades and order events into one log, in the order they happen.
/// </summary>
internal sealed class ReferenceBook
{
    private sealed class Resting
    {
        public long Id, Trader, Price, Remaining, Visible, Peak, Priority, Accepted;
        public Side Side;
        public bool PostOnly;
    }

    private sealed class Stop
    {
        public long Id, Trader, StopPrice, LimitPrice, Quantity, Peak, Accepted;
        public Side Side;
        public OrderType Type;
        public TimeInForce TimeInForce;
    }

    private readonly List<Resting> _resting = [];
    private readonly List<Stop> _stops = [];
    private long _priority;
    private long _accepted;
    private long _lastPrice;
    private long _nextTradeId = 1;

    /// <summary>Trades and OrderEvents, interleaved in the order they happened.</summary>
    public List<object> Log { get; } = [];

    public int OrderCount => _resting.Count;

    public int PendingStopCount => _stops.Count;

    public PlaceResult Place(OrderRequest r)
    {
        bool hasLimit = r.Type is OrderType.Limit or OrderType.StopLimit;
        bool isStop = r.Type is OrderType.Stop or OrderType.StopLimit;
        if (r.Quantity <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidQuantity);
        }
        if (hasLimit && r.Price <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidPrice);
        }
        if (isStop && r.StopPrice <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidStopPrice);
        }
        if (r.DisplayQuantity != 0 && (r.DisplayQuantity < 0 || r.DisplayQuantity > r.Quantity || !hasLimit
                                       || r.TimeInForce != TimeInForce.GoodTilCancel))
        {
            return PlaceResult.Rejected(RejectReason.InvalidDisplayQuantity);
        }
        if (r.PostOnly && (r.Type != OrderType.Limit || r.TimeInForce != TimeInForce.GoodTilCancel))
        {
            return PlaceResult.Rejected(RejectReason.UnsupportedCombination);
        }
        if (_resting.Any(o => o.Id == r.OrderId) || _stops.Any(s => s.Id == r.OrderId))
        {
            return PlaceResult.Rejected(RejectReason.DuplicateOrderId);
        }
        if (r.PostOnly && BestOpposite(r.Side) is { } best && Crosses(r.Side, r.Price, best.Price))
        {
            return PlaceResult.Rejected(RejectReason.PostOnlyWouldCross);
        }

        long accepted = _accepted++;
        PlaceResult result;
        if (isStop)
        {
            bool reached = _lastPrice > 0 && (r.Side == Side.Buy ? _lastPrice >= r.StopPrice : _lastPrice <= r.StopPrice);
            if (!reached)
            {
                _stops.Add(new Stop
                {
                    Id = r.OrderId,
                    Trader = r.TraderId,
                    Side = r.Side,
                    Type = r.Type,
                    StopPrice = r.StopPrice,
                    LimitPrice = r.Price,
                    Quantity = r.Quantity,
                    Peak = r.DisplayQuantity,
                    TimeInForce = r.TimeInForce,
                    Accepted = accepted,
                });
                return new PlaceResult(RejectReason.None, 0, 0, 0, Pending: r.Quantity);
            }
            Log.Add(new OrderEvent(OrderEventKind.StopTriggered, r.OrderId, r.StopPrice, r.Quantity));
            result = Execute(Activate(r), accepted);
        }
        else
        {
            result = Execute(r, accepted);
        }
        RunStops();
        return result;
    }

    public PlaceResult Amend(long id, long price, long quantity)
    {
        if (quantity <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidQuantity);
        }
        if (price <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidPrice);
        }
        var o = _resting.FirstOrDefault(x => x.Id == id);
        if (o is null)
        {
            return PlaceResult.Rejected(RejectReason.OrderNotFound);
        }
        if (price == o.Price && quantity <= o.Remaining)
        {
            o.Visible = Math.Min(o.Visible, quantity);
            o.Remaining = quantity;
            Log.Add(new OrderEvent(OrderEventKind.Amended, id, price, quantity));
            return new PlaceResult(RejectReason.None, 0, quantity, 0);
        }
        if (o.PostOnly && BestOpposite(o.Side) is { } best && Crosses(o.Side, price, best.Price))
        {
            return PlaceResult.Rejected(RejectReason.PostOnlyWouldCross);
        }
        _resting.Remove(o);
        Log.Add(new OrderEvent(OrderEventKind.Amended, id, price, quantity));
        var result = Execute(new OrderRequest(id, o.Trader, o.Side, OrderType.Limit, price, quantity,
            TimeInForce.GoodTilCancel, DisplayQuantity: o.Peak, PostOnly: o.PostOnly), o.Accepted);
        RunStops();
        return result;
    }

    public bool Cancel(long id)
    {
        if (_resting.FirstOrDefault(o => o.Id == id) is { } r)
        {
            _resting.Remove(r);
            Log.Add(new OrderEvent(OrderEventKind.Cancelled, id, r.Price, r.Remaining, CancelReason.Requested));
            return true;
        }
        if (_stops.FirstOrDefault(s => s.Id == id) is { } s)
        {
            _stops.Remove(s);
            Log.Add(new OrderEvent(OrderEventKind.Cancelled, id, s.StopPrice, s.Quantity, CancelReason.Requested));
            return true;
        }
        return false;
    }

    public LevelSnapshot[] Depth(Side side) => _resting
        .Where(o => o.Side == side)
        .GroupBy(o => o.Price)
        .OrderBy(g => side == Side.Buy ? -g.Key : g.Key)
        .Select(g => new LevelSnapshot(g.Key, g.Sum(o => o.Visible), g.Count()))
        .ToArray();

    private PlaceResult Execute(OrderRequest r, long accepted)
    {
        if (r.TimeInForce == TimeInForce.FillOrKill)
        {
            long available = _resting
                .Where(o => o.Side != r.Side && o.Trader != r.TraderId && (r.Type == OrderType.Market || Crosses(r.Side, r.Price, o.Price)))
                .Sum(o => o.Remaining);
            if (available < r.Quantity)
            {
                Log.Add(new OrderEvent(OrderEventKind.Cancelled, r.OrderId, r.Price, r.Quantity, CancelReason.FillOrKill));
                return new PlaceResult(RejectReason.None, 0, 0, r.Quantity);
            }
        }

        long remaining = r.Quantity;
        while (remaining > 0)
        {
            var best = BestOpposite(r.Side);
            if (best is null || (r.Type == OrderType.Limit && !Crosses(r.Side, r.Price, best.Price)))
            {
                break;
            }
            if (best.Trader == r.TraderId)
            {
                _resting.Remove(best);
                Log.Add(new OrderEvent(OrderEventKind.Cancelled, best.Id, best.Price, best.Remaining, CancelReason.SelfTrade));
                continue;
            }
            long qty = Math.Min(remaining, best.Visible);
            remaining -= qty;
            best.Remaining -= qty;
            best.Visible -= qty;
            _lastPrice = best.Price;
            Log.Add(r.Side == Side.Buy
                ? new Trade(_nextTradeId++, best.Price, qty, r.OrderId, best.Id, r.TraderId, best.Trader, Side.Buy)
                : new Trade(_nextTradeId++, best.Price, qty, best.Id, r.OrderId, best.Trader, r.TraderId, Side.Sell));
            if (best.Remaining == 0)
            {
                _resting.Remove(best);
            }
            else if (best.Visible == 0)
            {
                best.Visible = Math.Min(best.Peak, best.Remaining);
                best.Priority = _priority++; // refilled iceberg slice goes to the back
            }
        }

        long filled = r.Quantity - remaining;
        if (remaining == 0)
        {
            return new PlaceResult(RejectReason.None, filled, 0, 0);
        }
        if (r.Type == OrderType.Market || r.TimeInForce != TimeInForce.GoodTilCancel)
        {
            Log.Add(new OrderEvent(OrderEventKind.Cancelled, r.OrderId, r.Price, remaining, CancelReason.Unfilled));
            return new PlaceResult(RejectReason.None, filled, 0, remaining);
        }
        _resting.Add(new Resting
        {
            Id = r.OrderId,
            Trader = r.TraderId,
            Side = r.Side,
            Price = r.Price,
            Remaining = remaining,
            Visible = r.DisplayQuantity > 0 ? Math.Min(r.DisplayQuantity, remaining) : remaining,
            Peak = r.DisplayQuantity,
            PostOnly = r.PostOnly,
            Priority = _priority++,
            Accepted = accepted,
        });
        Log.Add(new OrderEvent(OrderEventKind.Rested, r.OrderId, r.Price, remaining));
        return new PlaceResult(RejectReason.None, filled, remaining, 0);
    }

    private void RunStops()
    {
        while (_lastPrice > 0)
        {
            var buy = _stops.Where(s => s.Side == Side.Buy && _lastPrice >= s.StopPrice)
                .OrderBy(s => s.StopPrice).ThenBy(s => s.Accepted).FirstOrDefault();
            var sell = _stops.Where(s => s.Side == Side.Sell && _lastPrice <= s.StopPrice)
                .OrderByDescending(s => s.StopPrice).ThenBy(s => s.Accepted).FirstOrDefault();
            var stop = buy is null ? sell : sell is null ? buy : buy.Accepted < sell.Accepted ? buy : sell;
            if (stop is null)
            {
                return;
            }
            _stops.Remove(stop);
            Log.Add(new OrderEvent(OrderEventKind.StopTriggered, stop.Id, stop.StopPrice, stop.Quantity));
            Execute(new OrderRequest(stop.Id, stop.Trader, stop.Side,
                stop.Type == OrderType.Stop ? OrderType.Market : OrderType.Limit,
                stop.Type == OrderType.StopLimit ? stop.LimitPrice : 0,
                stop.Quantity, stop.TimeInForce, DisplayQuantity: stop.Peak), stop.Accepted);
        }
    }

    private static OrderRequest Activate(OrderRequest r) => new(r.OrderId, r.TraderId, r.Side,
        r.Type == OrderType.Stop ? OrderType.Market : OrderType.Limit,
        r.Type == OrderType.StopLimit ? r.Price : 0,
        r.Quantity, r.TimeInForce, DisplayQuantity: r.DisplayQuantity);

    private Resting? BestOpposite(Side side) => _resting
        .Where(o => o.Side != side)
        .OrderBy(o => side == Side.Buy ? o.Price : -o.Price)
        .ThenBy(o => o.Priority)
        .FirstOrDefault();

    private static bool Crosses(Side side, long limit, long opposite) => side == Side.Buy ? limit >= opposite : limit <= opposite;
}

/// <summary>
/// Records everything a book reports: trades and order events into one log,
/// and level 2 updates into a replica of the book's displayed depth.
/// </summary>
internal sealed class RecordingListener : IBookListener
{
    public List<object> Log { get; } = [];

    public Dictionary<(Side Side, long Price), LevelSnapshot> Replica { get; } = [];

    /// <summary>Updates since the last call to TakeUpdates.</summary>
    public List<LevelUpdate> Updates { get; } = [];

    public void OnTrade(in Trade trade) => Log.Add(trade);

    public void OnOrderEvent(in OrderEvent orderEvent) => Log.Add(orderEvent);

    public void OnLevelUpdate(in LevelUpdate update)
    {
        Updates.Add(update);
        if (update.Orders == 0)
        {
            Replica.Remove((update.Side, update.Price));
        }
        else
        {
            Replica[(update.Side, update.Price)] = new LevelSnapshot(update.Price, update.Quantity, update.Orders);
        }
    }

    public LevelSnapshot[] ReplicaDepth(Side side) => Replica
        .Where(kv => kv.Key.Side == side)
        .Select(kv => kv.Value)
        .OrderBy(l => side == Side.Buy ? -l.Price : l.Price)
        .ToArray();
}

public class DifferentialTests
{
    public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 200).Select(s => new object[] { s });

    /// <summary>
    /// Random streams with a narrow price range and few traders, so that
    /// multi-level sweeps, partial fills, self-trades, IOC, FOK, market and
    /// post-only orders, iceberg refills, stop cascades, amends, cancels of
    /// filled or unknown orders, duplicate IDs and invalid orders all happen
    /// often.
    ///
    /// After every operation: the result, and the trades and order events it
    /// produced, must match the reference book exactly; the market data
    /// replica built only from level updates must equal the book's depth; and
    /// each level appears at most once per operation (updates are coalesced).
    ///
    /// The same stream also runs through a book without pooling and a book
    /// with a plain trade listener (no events, so levels are recycled
    /// immediately); both must produce the same trades and depth.
    /// </summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public void MatchesReferenceBook(int seed)
    {
        var rng = new Random(seed);
        var recorder = new RecordingListener();
        var fast = new OrderBook(recorder);
        var unpooledLog = new RecordingListener();
        var unpooled = new OrderBook(unpooledLog, pooling: false);
        var tradesOnly = new TradeLog();
        var plain = new OrderBook(tradesOnly);
        var reference = new ReferenceBook();
        var ids = new List<long>();
        long nextId = 1;

        for (int step = 0; step < 1_500; step++)
        {
            var op = NextOp(rng, ids, ref nextId);
            int logStart = recorder.Log.Count;
            recorder.Updates.Clear();

            object expected, actual;
            switch (op.Kind)
            {
                case OpKind.Cancel:
                    expected = reference.Cancel(op.OrderId);
                    actual = fast.Cancel(op.OrderId);
                    Assert.Equal(actual, unpooled.Cancel(op.OrderId));
                    Assert.Equal(actual, plain.Cancel(op.OrderId));
                    break;
                case OpKind.Amend:
                    expected = reference.Amend(op.OrderId, op.Order.Price, op.Order.Quantity);
                    actual = fast.Amend(op.OrderId, op.Order.Price, op.Order.Quantity);
                    Assert.Equal(actual, unpooled.Amend(op.OrderId, op.Order.Price, op.Order.Quantity));
                    Assert.Equal(actual, plain.Amend(op.OrderId, op.Order.Price, op.Order.Quantity));
                    break;
                default:
                    expected = reference.Place(op.Order);
                    actual = fast.Place(op.Order);
                    Assert.Equal(actual, unpooled.Place(op.Order));
                    Assert.Equal(actual, plain.Place(op.Order));
                    break;
            }

            string where = $"seed {seed} step {step}: {op}";
            Assert.True(expected.Equals(actual), $"{where} -> fast {actual}, reference {expected}");
            var expectedLog = reference.Log.Skip(logStart).ToList();
            var actualLog = recorder.Log.Skip(logStart).ToList();
            Assert.True(expectedLog.SequenceEqual(actualLog),
                $"{where}\n  reference: {string.Join("; ", expectedLog)}\n  fast:      {string.Join("; ", actualLog)}");

            Assert.All(recorder.Updates, u => Assert.Equal(fast.Sequence, u.Sequence));
            Assert.Equal(recorder.Updates.Count, recorder.Updates.Select(u => (u.Side, u.Price)).Distinct().Count());
            foreach (var side in new[] { Side.Buy, Side.Sell })
            {
                var depth = fast.Depth(side);
                Assert.Equal(reference.Depth(side), depth);
                Assert.Equal(depth, recorder.ReplicaDepth(side));
            }
        }

        Assert.Equal(reference.OrderCount, fast.OrderCount);
        Assert.Equal(reference.PendingStopCount, fast.PendingStopCount);
        Assert.Equal(recorder.Log, unpooledLog.Log);
        Assert.Equal(recorder.Log.OfType<Trade>(), tradesOnly.Trades);
        Assert.Equal(fast.Depth(Side.Buy), plain.Depth(Side.Buy));
        Assert.Equal(fast.Depth(Side.Sell), plain.Depth(Side.Sell));
        Assert.Empty(fast.CheckInvariants());
        Assert.Empty(unpooled.CheckInvariants());
        Assert.Empty(plain.CheckInvariants());

        // The streams must actually exercise the features they claim to.
        Assert.Contains(recorder.Log, e => e is OrderEvent { Kind: OrderEventKind.StopTriggered });
        Assert.Contains(recorder.Log, e => e is OrderEvent { Kind: OrderEventKind.Amended });
        Assert.Contains(recorder.Log, e => e is OrderEvent { Reason: CancelReason.FillOrKill });
        Assert.Contains(recorder.Log, e => e is OrderEvent { Reason: CancelReason.SelfTrade });
    }

    private static Op NextOp(Random rng, List<long> ids, ref long nextId)
    {
        int roll = rng.Next(100);
        if (roll < 15 && ids.Count > 0)
        {
            return Op.Cancel(rng.Next(10) == 0 ? 999_999 : ids[rng.Next(ids.Count)]);
        }
        if (roll < 25 && ids.Count > 0)
        {
            long target = rng.Next(10) == 0 ? 999_999 : ids[rng.Next(ids.Count)];
            long amendPrice = rng.Next(60) == 0 ? 0 : 95 + rng.Next(11);
            long amendQty = rng.Next(40) == 0 ? 0 : 1 + rng.Next(20);
            return Op.Amend(target, amendPrice, amendQty);
        }

        long orderId = roll < 28 && ids.Count > 0 ? ids[rng.Next(ids.Count)] : nextId++; // some duplicates
        var side = rng.Next(2) == 0 ? Side.Buy : Side.Sell;
        long trader = 1 + rng.Next(4);
        long qty = rng.Next(50) == 0 ? 0 : 1 + rng.Next(20);
        long price = rng.Next(80) == 0 ? 0 : 95 + rng.Next(11);
        long stop = rng.Next(80) == 0 ? 0 : 95 + rng.Next(11);
        var tif = (TimeInForce)rng.Next(3);
        ids.Add(orderId);

        var order = rng.Next(100) switch
        {
            < 8 => OrderRequest.Market(orderId, trader, side, qty, rng.Next(4) == 0 ? TimeInForce.FillOrKill : TimeInForce.ImmediateOrCancel),
            < 14 => OrderRequest.Limit(orderId, trader, side, price, qty, TimeInForce.ImmediateOrCancel),
            < 20 => OrderRequest.FillOrKill(orderId, trader, side, price, qty),
            < 28 => OrderRequest.PostOnlyLimit(orderId, trader, side, price, qty),
            < 38 => OrderRequest.Iceberg(orderId, trader, side, price, qty * 3, rng.Next(15) == 0 ? qty * 4 : 1 + rng.Next(5)),
            < 45 => OrderRequest.StopMarket(orderId, trader, side, stop, qty),
            < 52 => OrderRequest.StopLimit(orderId, trader, side, stop, price, qty, tif),
            < 55 => new OrderRequest(orderId, trader, side, (OrderType)rng.Next(4), price, qty, tif, stop,
                DisplayQuantity: rng.Next(3) - 1 + rng.Next(3) * qty, PostOnly: rng.Next(2) == 0), // odd combinations
            _ => OrderRequest.Limit(orderId, trader, side, price, qty),
        };
        return Op.Place(order);
    }
}
