namespace LimitOrderBook;

/// <summary>
/// A single-instrument limit order book with price-time priority matching.
///
/// Incoming orders match against the opposite side, best price first and,
/// within a price, oldest order first. Trades execute at the resting order's
/// price. Unfilled limit quantity rests (good-til-cancel) or is cancelled
/// (immediate-or-cancel); market orders never rest; a fill-or-kill order
/// fills completely or not at all.
///
/// Iceberg orders show only their peak. When the shown part is filled, it is
/// refilled from the hidden remainder and moves to the back of its level, so
/// it loses time priority as on real exchanges.
///
/// Stop and stop-limit orders wait off-book until the last trade price
/// reaches their stop price (at or above for a buy, at or below for a sell),
/// then execute as market or limit orders. Triggering is checked after each
/// operation's own matching has finished. Triggered stops run one at a time,
/// and the condition is re-checked after each, so stops can cascade. Among
/// stops triggered at the same moment, the best stop price on each side goes
/// first, and between the two sides the one accepted earlier goes first.
///
/// Self-trade prevention: if an incoming order would match a resting order
/// from the same trader, the resting order is cancelled instead (the
/// "cancel resting" policy), and matching continues.
///
/// Not thread-safe: like most matching engines, it is meant to be driven by a
/// single thread that owns the book.
/// </summary>
public sealed partial class OrderBook
{
    private readonly BookSide _bids = new(highestFirst: true, Side.Buy);
    private readonly BookSide _asks = new(highestFirst: false, Side.Sell);
    // Buy stops trigger as the price rises, so the lowest stop is reached first;
    // sell stops trigger as it falls, so the highest is reached first.
    private readonly BookSide _buyStops = new(highestFirst: false, Side.Buy);
    private readonly BookSide _sellStops = new(highestFirst: true, Side.Sell);
    private readonly Dictionary<long, Order> _orders = [];
    private readonly ITradeListener? _listener;
    private readonly IBookListener? _events;
    private readonly ObjectPool _pool;
    private readonly List<PriceLevel> _dirty = [];
    private int _stopCount;
    private long _nextTradeId = 1;
    private long _nextSeq = 1;
    private long _sequence;
    private long _lastTradePrice; // 0 until the first trade; valid prices are > 0

    /// <param name="listener">
    /// Receives trades. If it also implements IBookListener, it receives
    /// order events and level 2 market data as well.
    /// </param>
    /// <param name="pooling">Reuse order and level objects instead of allocating new ones.</param>
    public OrderBook(ITradeListener? listener = null, bool pooling = true)
    {
        _listener = listener;
        _events = listener as IBookListener;
        _pool = new ObjectPool(pooling);
    }

    public long? BestBid => _bids.IsEmpty ? null : _bids.BestPrice;
    public long? BestAsk => _asks.IsEmpty ? null : _asks.BestPrice;
    public long? LastTradePrice => _lastTradePrice > 0 ? _lastTradePrice : null;

    /// <summary>Number of resting orders.</summary>
    public int OrderCount => _orders.Count - _stopCount;

    /// <summary>Number of stop orders waiting for their trigger.</summary>
    public int PendingStopCount => _stopCount;

    public int LevelCount(Side side) => SideOf(side).LevelCount;

    public long TradeCount => _nextTradeId - 1;

    /// <summary>Number of Place, Amend and Cancel calls processed. Market data updates carry it.</summary>
    public long Sequence => _sequence;

    /// <summary>
    /// Places an order and matches it. Trades and events are reported to the
    /// listener as they happen. Order IDs must be unique among resting and
    /// pending stop orders.
    /// </summary>
    public PlaceResult Place(in OrderRequest request)
    {
        _sequence++;
        var result = PlaceNew(request);
        if (result.Accepted && _stopCount > 0)
        {
            TriggerStops();
        }
        if (_dirty.Count > 0)
        {
            Flush();
        }
        return result;
    }

    /// <summary>
    /// Changes a resting order's price and/or quantity. Reducing the quantity
    /// at the same price keeps the order's time priority. Any other change is
    /// a cancel-replace: the order loses priority and, if the new price
    /// crosses, trades as an incoming order. Pending stops cannot be amended.
    /// </summary>
    public PlaceResult Amend(long orderId, long newPrice, long newQuantity)
    {
        _sequence++;
        var result = AmendCore(orderId, newPrice, newQuantity);
        if (result.Accepted && _stopCount > 0)
        {
            TriggerStops();
        }
        if (_dirty.Count > 0)
        {
            Flush();
        }
        return result;
    }

    /// <summary>
    /// Cancels a resting order or a pending stop in O(1), plus O(log n) if its
    /// level empties.
    /// </summary>
    public bool Cancel(long orderId)
    {
        _sequence++;
        if (!_orders.Remove(orderId, out var order))
        {
            return false;
        }
        Unlink(order);
        Emit(OrderEventKind.Cancelled, order.Id, order.Price, order.Remaining, CancelReason.Requested);
        _pool.Return(order);
        if (_dirty.Count > 0)
        {
            Flush();
        }
        return true;
    }

    private static RejectReason Validate(in OrderRequest r)
    {
        if (r.Quantity <= 0)
        {
            return RejectReason.InvalidQuantity;
        }
        bool hasLimit = r.Type is OrderType.Limit or OrderType.StopLimit;
        if (hasLimit && r.Price <= 0)
        {
            return RejectReason.InvalidPrice;
        }
        if (r.Type is OrderType.Stop or OrderType.StopLimit && r.StopPrice <= 0)
        {
            return RejectReason.InvalidStopPrice;
        }
        if (r.DisplayQuantity != 0 &&
            (r.DisplayQuantity < 0 || r.DisplayQuantity > r.Quantity || !hasLimit || r.TimeInForce != TimeInForce.GoodTilCancel))
        {
            return RejectReason.InvalidDisplayQuantity;
        }
        if (r.PostOnly && (r.Type != OrderType.Limit || r.TimeInForce != TimeInForce.GoodTilCancel))
        {
            return RejectReason.UnsupportedCombination;
        }
        return RejectReason.None;
    }

    private PlaceResult PlaceNew(in OrderRequest request)
    {
        var reject = Validate(request);
        if (reject != RejectReason.None)
        {
            return PlaceResult.Rejected(reject);
        }
        if (_orders.ContainsKey(request.OrderId))
        {
            return PlaceResult.Rejected(RejectReason.DuplicateOrderId);
        }
        if (request.PostOnly && WouldCross(request.Side, request.Price))
        {
            return PlaceResult.Rejected(RejectReason.PostOnlyWouldCross);
        }

        if (request.Type is OrderType.Stop or OrderType.StopLimit)
        {
            if (!StopReached(request.Side, request.StopPrice))
            {
                AddStop(request, _nextSeq++);
                return new PlaceResult(RejectReason.None, 0, 0, 0, Pending: request.Quantity);
            }
            Emit(OrderEventKind.StopTriggered, request.OrderId, request.StopPrice, request.Quantity);
            return Execute(Activated(request));
        }
        return Execute(request);
    }

    /// <summary>Matches a limit or market order, then rests or cancels what is left.</summary>
    private PlaceResult Execute(in OrderRequest r)
    {
        if (r.TimeInForce == TimeInForce.FillOrKill && !CanFillCompletely(r))
        {
            Emit(OrderEventKind.Cancelled, r.OrderId, r.Price, r.Quantity, CancelReason.FillOrKill);
            return new PlaceResult(RejectReason.None, 0, 0, r.Quantity);
        }

        long remaining = Match(r);
        long filled = r.Quantity - remaining;

        if (remaining == 0)
        {
            return new PlaceResult(RejectReason.None, filled, 0, 0);
        }
        if (r.Type == OrderType.Market || r.TimeInForce != TimeInForce.GoodTilCancel)
        {
            Emit(OrderEventKind.Cancelled, r.OrderId, r.Price, remaining, CancelReason.Unfilled);
            return new PlaceResult(RejectReason.None, filled, 0, remaining);
        }

        var order = _pool.RentOrder();
        order.Id = r.OrderId;
        order.TraderId = r.TraderId;
        order.Side = r.Side;
        order.Price = r.Price;
        order.Remaining = remaining;
        order.Peak = r.DisplayQuantity;
        order.Visible = Order.VisibleFor(remaining, r.DisplayQuantity);
        order.PostOnly = r.PostOnly;
        order.IsStop = false;
        var level = SideOf(r.Side).GetOrAdd(r.Price, _pool);
        level.Append(order);
        MarkDirty(level);
        _orders.Add(order.Id, order);
        Emit(OrderEventKind.Rested, r.OrderId, r.Price, remaining);
        return new PlaceResult(RejectReason.None, filled, remaining, 0);
    }

    private PlaceResult AmendCore(long orderId, long newPrice, long newQuantity)
    {
        if (newQuantity <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidQuantity);
        }
        if (newPrice <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidPrice);
        }
        if (!_orders.TryGetValue(orderId, out var order) || order.IsStop)
        {
            return PlaceResult.Rejected(RejectReason.OrderNotFound);
        }

        if (newPrice == order.Price && newQuantity <= order.Remaining)
        {
            // Same price, smaller size: amend in place and keep priority.
            long visible = Math.Min(order.Visible, newQuantity);
            order.Level.TotalQuantity -= order.Visible - visible;
            order.Visible = visible;
            order.Remaining = newQuantity;
            MarkDirty(order.Level);
            Emit(OrderEventKind.Amended, orderId, newPrice, newQuantity);
            return new PlaceResult(RejectReason.None, 0, newQuantity, 0);
        }

        if (order.PostOnly && WouldCross(order.Side, newPrice))
        {
            return PlaceResult.Rejected(RejectReason.PostOnlyWouldCross);
        }

        // Cancel-replace: the order goes to the back of the queue at its new price.
        var replacement = new OrderRequest(orderId, order.TraderId, order.Side, OrderType.Limit, newPrice, newQuantity,
            TimeInForce.GoodTilCancel, DisplayQuantity: order.Peak, PostOnly: order.PostOnly);
        _orders.Remove(orderId);
        Unlink(order);
        _pool.Return(order);
        Emit(OrderEventKind.Amended, orderId, newPrice, newQuantity);
        return Execute(replacement);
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
                    MarkDirty(level);
                    Emit(OrderEventKind.Cancelled, maker.Id, maker.Price, maker.Remaining, CancelReason.SelfTrade);
                    _pool.Return(maker);
                    continue;
                }

                long qty = Math.Min(remaining, maker.Visible);
                remaining -= qty;
                maker.Remaining -= qty;
                maker.Visible -= qty;
                level.TotalQuantity -= qty;
                _lastTradePrice = level.Price;

                var trade = taker.Side == Side.Buy
                    ? new Trade(_nextTradeId++, level.Price, qty, taker.OrderId, maker.Id, taker.TraderId, maker.TraderId, Side.Buy)
                    : new Trade(_nextTradeId++, level.Price, qty, maker.Id, taker.OrderId, maker.TraderId, taker.TraderId, Side.Sell);
                _listener?.OnTrade(trade);

                if (maker.Remaining == 0)
                {
                    level.Remove(maker);
                    _orders.Remove(maker.Id);
                    _pool.Return(maker);
                }
                else if (maker.Visible == 0)
                {
                    // Iceberg: show the next slice at the back of the queue.
                    level.Remove(maker);
                    maker.Visible = Order.VisibleFor(maker.Remaining, maker.Peak);
                    level.Append(maker);
                }
                MarkDirty(level);
            }

            if (level.IsEmpty)
            {
                RemoveLevel(opposite, level);
            }
        }
        return remaining;
    }

    /// <summary>
    /// Whether matching would fill the whole order. Counts hidden iceberg
    /// quantity (it is refilled and reached in the same sweep) and skips the
    /// trader's own orders (self-trade prevention removes them instead).
    /// </summary>
    private bool CanFillCompletely(in OrderRequest r)
    {
        var opposite = r.Side == Side.Buy ? _asks : _bids;
        long needed = r.Quantity;
        foreach (var level in opposite.BestFirst())
        {
            if (r.Type == OrderType.Limit && !Crosses(r.Side, r.Price, level.Price))
            {
                break;
            }
            for (var o = level.Head; o is not null; o = o.Next)
            {
                if (o.TraderId != r.TraderId && (needed -= o.Remaining) <= 0)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void AddStop(in OrderRequest r, long seq)
    {
        var order = new StopOrder
        {
            Id = r.OrderId,
            TraderId = r.TraderId,
            Side = r.Side,
            Price = r.StopPrice,
            Remaining = r.Quantity,
            Visible = r.Quantity,
            Peak = r.DisplayQuantity,
            IsStop = true,
            Seq = seq,
            Type = r.Type,
            LimitPrice = r.Price,
            TimeInForce = r.TimeInForce,
        };
        StopSideOf(r.Side).GetOrAdd(r.StopPrice, _pool).Append(order);
        _orders.Add(order.Id, order);
        _stopCount++;
    }

    private bool StopReached(Side side, long stopPrice)
        => _lastTradePrice > 0 && (side == Side.Buy ? _lastTradePrice >= stopPrice : _lastTradePrice <= stopPrice);

    private void TriggerStops()
    {
        while (_lastTradePrice > 0)
        {
            var buy = !_buyStops.IsEmpty && _buyStops.BestPrice <= _lastTradePrice ? (StopOrder?)_buyStops.BestLevel.Head : null;
            var sell = !_sellStops.IsEmpty && _sellStops.BestPrice >= _lastTradePrice ? (StopOrder?)_sellStops.BestLevel.Head : null;
            var stop = buy is null ? sell : sell is null ? buy : buy.Seq < sell.Seq ? buy : sell;
            if (stop is null)
            {
                return;
            }

            var request = new OrderRequest(stop.Id, stop.TraderId, stop.Side,
                stop.Type == OrderType.Stop ? OrderType.Market : OrderType.Limit,
                stop.Type == OrderType.StopLimit ? stop.LimitPrice : 0,
                stop.Remaining, stop.TimeInForce, DisplayQuantity: stop.Peak);
            _orders.Remove(stop.Id);
            Unlink(stop);
            Emit(OrderEventKind.StopTriggered, request.OrderId, stop.Price, request.Quantity);
            Execute(request);
        }
    }

    private static OrderRequest Activated(in OrderRequest stop) => stop with
    {
        Type = stop.Type == OrderType.Stop ? OrderType.Market : OrderType.Limit,
        Price = stop.Type == OrderType.StopLimit ? stop.Price : 0,
        StopPrice = 0,
    };

    /// <summary>Takes an order (already removed from the index) out of its level.</summary>
    private void Unlink(Order order)
    {
        var level = order.Level;
        level.Remove(order);
        BookSide side;
        if (order.IsStop)
        {
            side = StopSideOf(order.Side);
            _stopCount--;
        }
        else
        {
            side = SideOf(order.Side);
            MarkDirty(level);
        }
        if (level.IsEmpty)
        {
            RemoveLevel(side, level);
        }
    }

    private void RemoveLevel(BookSide side, PriceLevel level) => side.RemoveLevel(level, _pool);

    private void MarkDirty(PriceLevel level)
    {
        if (_events is not null && !level.Dirty)
        {
            level.Dirty = true;
            _dirty.Add(level);
        }
    }

    /// <summary>Publishes one coalesced update per level changed by the operation.</summary>
    private void Flush()
    {
        if (_dirty.Count == 0)
        {
            return;
        }
        foreach (var level in _dirty)
        {
            _events!.OnLevelUpdate(new LevelUpdate(_sequence, level.Side, level.Price, level.TotalQuantity, level.Count));
            level.Dirty = false;
            if (level.Count == 0)
            {
                SideOf(level.Side).ReleaseRetired(level, _pool); // already out of the book
            }
        }
        _dirty.Clear();
    }

    private void Emit(OrderEventKind kind, long orderId, long price, long quantity, CancelReason reason = CancelReason.None)
        => _events?.OnOrderEvent(new OrderEvent(kind, orderId, price, quantity, reason));

    private bool WouldCross(Side side, long price)
    {
        var opposite = side == Side.Buy ? _asks : _bids;
        return !opposite.IsEmpty && Crosses(side, price, opposite.BestPrice);
    }

    private static bool Crosses(Side side, long limit, long bestOpposite)
        => side == Side.Buy ? limit >= bestOpposite : limit <= bestOpposite;

    private BookSide SideOf(Side side) => side == Side.Buy ? _bids : _asks;

    private BookSide StopSideOf(Side side) => side == Side.Buy ? _buyStops : _sellStops;

    /// <summary>Aggregated displayed depth, best price first.</summary>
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
        int seen = 0, stops = 0;
        foreach (var (book, side, isStop) in new[]
                 {
                     (_bids, Side.Buy, false), (_asks, Side.Sell, false),
                     (_buyStops, Side.Buy, true), (_sellStops, Side.Sell, true),
                 })
        {
            string where = isStop ? $"{side} stop" : $"{side}";
            foreach (var level in book.BestFirst())
            {
                if (level.IsEmpty)
                {
                    problems.Add($"{where} level {level.Price} is empty but still in the book");
                }
                if (level.Dirty)
                {
                    problems.Add($"{where} level {level.Price} still has an unpublished update");
                }
                long total = 0;
                int count = 0;
                for (var o = level.Head; o is not null; o = o.Next)
                {
                    seen++;
                    count++;
                    total += o.Visible;
                    if (o.IsStop)
                    {
                        stops++;
                    }
                    if (o.Remaining <= 0 || o.Visible <= 0 || o.Visible > o.Remaining ||
                        (o.Peak == 0 && !isStop && o.Visible != o.Remaining) || (o.Peak > 0 && !isStop && o.Visible > o.Peak))
                    {
                        problems.Add($"order {o.Id} has remaining {o.Remaining}, visible {o.Visible}, peak {o.Peak}");
                    }
                    if (o.Price != level.Price || o.Side != side || o.IsStop != isStop || !ReferenceEquals(o.Level, level))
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
                    problems.Add($"{where} level {level.Price}: cached {level.TotalQuantity}/{level.Count}, actual {total}/{count}");
                }
            }
        }
        if (seen != _orders.Count)
        {
            problems.Add($"order index has {_orders.Count} orders, levels hold {seen}");
        }
        if (stops != _stopCount)
        {
            problems.Add($"stop count is {_stopCount}, stop levels hold {stops}");
        }
        if (BestBid is { } bid && BestAsk is { } ask && bid >= ask)
        {
            problems.Add($"book is crossed: best bid {bid} >= best ask {ask}");
        }
        if (_dirty.Count != 0)
        {
            problems.Add($"{_dirty.Count} market data updates were never published");
        }
        return problems;
    }
}
