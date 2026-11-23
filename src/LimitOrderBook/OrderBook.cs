namespace LimitOrderBook;

/// <summary>
/// A single-instrument limit order book with price-time priority matching.
///
/// Incoming orders match against the opposite side, best price first and,
/// within a price, oldest order first. Trades execute at the resting order's
/// price. Unfilled limit quantity rests (good-til-cancel) or is cancelled
/// (immediate-or-cancel); market orders never rest.
///
/// Self-trade prevention: if an incoming order would match a resting order
/// from the same trader, the resting order is cancelled instead (the
/// "cancel resting" policy), and matching continues.
///
/// Not thread-safe: like most matching engines, it is meant to be driven by a
/// single thread that owns the book.
/// </summary>
public sealed class OrderBook(ITradeListener? listener = null)
{
    private readonly BookSide _bids = new(isBid: true);
    private readonly BookSide _asks = new(isBid: false);
    private readonly Dictionary<long, Order> _orders = [];
    private long _nextTradeId = 1;

    public long? BestBid => _bids.IsEmpty ? null : _bids.BestPrice;
    public long? BestAsk => _asks.IsEmpty ? null : _asks.BestPrice;

    /// <summary>Number of resting orders.</summary>
    public int OrderCount => _orders.Count;

    public int LevelCount(Side side) => SideOf(side).LevelCount;

    public long TradeCount => _nextTradeId - 1;

    /// <summary>
    /// Places an order and matches it. Trades are reported to the listener as
    /// they happen. Order IDs must be unique among resting orders.
    /// </summary>
    public PlaceResult Place(in OrderRequest request)
    {
        if (request.Quantity <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidQuantity);
        }
        if (request.Type == OrderType.Limit && request.Price <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidPrice);
        }
        if (_orders.ContainsKey(request.OrderId))
        {
            return PlaceResult.Rejected(RejectReason.DuplicateOrderId);
        }

        long remaining = Match(request);
        long filled = request.Quantity - remaining;

        if (remaining == 0)
        {
            return new PlaceResult(RejectReason.None, filled, 0, 0);
        }
        if (request.Type == OrderType.Market || request.TimeInForce == TimeInForce.ImmediateOrCancel)
        {
            return new PlaceResult(RejectReason.None, filled, 0, remaining);
        }

        var order = new Order
        {
            Id = request.OrderId,
            TraderId = request.TraderId,
            Side = request.Side,
            Price = request.Price,
            Remaining = remaining,
        };
        SideOf(request.Side).GetOrAdd(request.Price).Append(order);
        _orders.Add(order.Id, order);
        return new PlaceResult(RejectReason.None, filled, remaining, 0);
    }

    /// <summary>Cancels a resting order in O(1) plus O(log n) if its level empties.</summary>
    public bool Cancel(long orderId)
    {
        if (!_orders.Remove(orderId, out var order))
        {
            return false;
        }
        var level = order.Level;
        level.Remove(order);
        if (level.IsEmpty)
        {
            SideOf(order.Side).RemoveLevel(level);
        }
        return true;
    }

    private long Match(in OrderRequest taker)
    {
        var opposite = taker.Side == Side.Buy ? _asks : _bids;
        long remaining = taker.Quantity;

        while (remaining > 0 && !opposite.IsEmpty)
        {
            var level = opposite.BestLevel;
            if (taker.Type == OrderType.Limit && !Crosses(taker.Side, taker.Price, level.Price))
            {
                break;
            }

            while (remaining > 0 && level.Head is { } maker)
            {
                if (maker.TraderId == taker.TraderId)
                {
                    // Self-trade prevention: cancel the resting order.
                    level.Remove(maker);
                    _orders.Remove(maker.Id);
                    continue;
                }

                long qty = Math.Min(remaining, maker.Remaining);
                remaining -= qty;
                maker.Remaining -= qty;
                level.TotalQuantity -= qty;

                var trade = taker.Side == Side.Buy
                    ? new Trade(_nextTradeId++, level.Price, qty, taker.OrderId, maker.Id, taker.TraderId, maker.TraderId, Side.Buy)
                    : new Trade(_nextTradeId++, level.Price, qty, maker.Id, taker.OrderId, maker.TraderId, taker.TraderId, Side.Sell);
                listener?.OnTrade(trade);

                if (maker.Remaining == 0)
                {
                    level.Remove(maker);
                    _orders.Remove(maker.Id);
                }
            }

            if (level.IsEmpty)
            {
                opposite.RemoveLevel(level);
            }
        }
        return remaining;
    }

    private static bool Crosses(Side side, long limit, long bestOpposite)
        => side == Side.Buy ? limit >= bestOpposite : limit <= bestOpposite;

    private BookSide SideOf(Side side) => side == Side.Buy ? _bids : _asks;

    /// <summary>Aggregated depth, best price first.</summary>
    public IReadOnlyList<LevelSnapshot> Depth(Side side, int maxLevels = int.MaxValue)
    {
        var result = new List<LevelSnapshot>();
        foreach (var level in SideOf(side).BestFirst())
        {
            if (result.Count == maxLevels)
            {
                break;
            }
            result.Add(new LevelSnapshot(level.Price, level.TotalQuantity, level.Count));
        }
        return result;
    }

    /// <summary>
    /// Checks the book's internal consistency; returns one message per
    /// problem, so an empty list means the book is consistent. O(n): for tests.
    /// </summary>
    public IReadOnlyList<string> CheckInvariants()
    {
        var problems = new List<string>();
        int seen = 0;
        foreach (var (book, side) in new[] { (_bids, Side.Buy), (_asks, Side.Sell) })
        {
            foreach (var level in book.BestFirst())
            {
                if (level.IsEmpty)
                {
                    problems.Add($"{side} level {level.Price} is empty but still in the book");
                }
                long total = 0;
                int count = 0;
                foreach (var o in level.Orders())
                {
                    seen++;
                    count++;
                    total += o.Remaining;
                    if (o.Remaining <= 0)
                    {
                        problems.Add($"order {o.Id} rests with quantity {o.Remaining}");
                    }
                    if (o.Price != level.Price || o.Side != side || !ReferenceEquals(o.Level, level))
                    {
                        problems.Add($"order {o.Id} is filed under the wrong level or side");
                    }
                    if (!_orders.TryGetValue(o.Id, out var indexed) || !ReferenceEquals(indexed, o))
                    {
                        problems.Add($"order {o.Id} is missing from the order index");
                    }
                }
                if (total != level.TotalQuantity || count != level.Count)
                {
                    problems.Add($"{side} level {level.Price}: cached {level.TotalQuantity}/{level.Count}, actual {total}/{count}");
                }
            }
        }
        if (seen != _orders.Count)
        {
            problems.Add($"order index has {_orders.Count} orders, levels hold {seen}");
        }
        if (BestBid is { } bid && BestAsk is { } ask && bid >= ask)
        {
            problems.Add($"book is crossed: best bid {bid} >= best ask {ask}");
        }
        return problems;
    }
}
