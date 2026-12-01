namespace LimitOrderBook;

/// <summary>
/// A resting order, or a stop order waiting for its trigger. It is also a
/// node in its price level's queue. Kept small (96 bytes) because a large
/// book holds one per resting order; stop-only data lives in StopOrder.
/// </summary>
internal class Order
{
    public long Id;
    public long TraderId;
    public Side Side;
    /// <summary>Price of the level the order sits in: the limit price, or the stop price while a stop is pending.</summary>
    public long Price;
    /// <summary>Total unfilled quantity, including any hidden iceberg part.</summary>
    public long Remaining;
    /// <summary>Displayed, matchable quantity. Equals Remaining unless the order is an iceberg.</summary>
    public long Visible;
    /// <summary>Iceberg peak, or 0 for a fully displayed order.</summary>
    public long Peak;
    public bool PostOnly;
    /// <summary>True for a StopOrder; cheaper to test than a type check.</summary>
    public bool IsStop;

    public PriceLevel Level = null!;
    public Order? Prev;
    public Order? Next;

    public static long VisibleFor(long remaining, long peak) => peak > 0 && peak < remaining ? peak : remaining;
}

/// <summary>A stop or stop-limit order waiting off-book. Price is the stop price. Not pooled: stops are rare.</summary>
internal sealed class StopOrder : Order
{
    /// <summary>Acceptance order; breaks ties between buy and sell stops triggering together.</summary>
    public long Seq;
    public OrderType Type;
    public long LimitPrice;
    public TimeInForce TimeInForce;
}

/// <summary>
/// All orders at one price, in time priority. It is an intrusive doubly
/// linked list: the orders are the nodes, so appending, removing the head and
/// cancelling from the middle are all O(1) and allocate nothing.
/// </summary>
internal sealed class PriceLevel
{
    public long Price;
    public Order? Head;
    private Order? _tail;

    /// <summary>Sum of Visible over the queue, kept up to date by the book.</summary>
    public long TotalQuantity;
    public int Count;

    /// <summary>Changed during the current operation; its market data update is pending.</summary>
    public bool Dirty;
    public Side Side;

    public bool IsEmpty => Head is null;

    public void Reset()
    {
        Head = null;
        _tail = null;
        TotalQuantity = 0;
        Count = 0;
        Dirty = false;
    }

    public void Append(Order order)
    {
        order.Level = this;
        order.Prev = _tail;
        order.Next = null;
        if (_tail is null)
        {
            Head = order;
        }
        else
        {
            _tail.Next = order;
        }
        _tail = order;
        TotalQuantity += order.Visible;
        Count++;
    }

    public void Remove(Order order)
    {
        if (order.Prev is null)
        {
            Head = order.Next;
        }
        else
        {
            order.Prev.Next = order.Next;
        }
        if (order.Next is null)
        {
            _tail = order.Prev;
        }
        else
        {
            order.Next.Prev = order.Prev;
        }
        order.Prev = null;
        order.Next = null;
        TotalQuantity -= order.Visible;
        Count--;
    }
}

/// <summary>
/// One side of the book (or of the stop book). Prices are held in a
/// red-black tree (SortedSet), so the best price is O(log n) to find without
/// allocating. The price-to-level map gives O(1) access to an existing level.
/// "Best" is the highest price when highestFirst, otherwise the lowest.
/// </summary>
internal sealed class BookSide(bool highestFirst, Side side)
{
    private readonly SortedSet<long> _prices = [];
    private readonly Dictionary<long, PriceLevel> _levels = [];
    private readonly Dictionary<long, PriceLevel> _retired = [];

    public bool HighestFirst { get; } = highestFirst;
    public Side Side { get; } = side;
    public bool IsEmpty => _prices.Count == 0;
    public int LevelCount => _prices.Count;

    /// <summary>Best price. Only valid when not empty.</summary>
    public long BestPrice => HighestFirst ? _prices.Max : _prices.Min;

    public PriceLevel BestLevel => _levels[BestPrice];

    public PriceLevel GetOrAdd(long price, ObjectPool pool)
    {
        if (!_levels.TryGetValue(price, out var level))
        {
            if (!_retired.Remove(price, out level))
            {
                level = pool.RentLevel(price, Side);
            }
            _levels.Add(price, level);
            _prices.Add(price);
        }
        return level;
    }

    /// <summary>
    /// Removes an empty level. A level whose market data update is still
    /// pending is set aside instead of recycled: if its price comes back
    /// within the same operation, the same object (and its one pending
    /// update) is reused, so subscribers see a single update for the price.
    /// </summary>
    public void RemoveLevel(PriceLevel level, ObjectPool pool)
    {
        _levels.Remove(level.Price);
        _prices.Remove(level.Price);
        if (level.Dirty)
        {
            _retired.Add(level.Price, level);
        }
        else
        {
            pool.Return(level);
        }
    }

    /// <summary>Recycles a set-aside level once its update has been published.</summary>
    public void ReleaseRetired(PriceLevel level, ObjectPool pool)
    {
        _retired.Remove(level.Price);
        pool.Return(level);
    }

    /// <summary>Levels from best to worst price. Not for the hot path.</summary>
    public IEnumerable<PriceLevel> BestFirst()
    {
        var prices = HighestFirst ? _prices.Reverse() : _prices;
        foreach (var price in prices)
        {
            yield return _levels[price];
        }
    }
}

/// <summary>
/// Free lists for Order and PriceLevel objects, so that a book in steady
/// state allocates nothing: a filled or cancelled order's node is reused by
/// the next order that rests. Single-threaded, like the book.
/// </summary>
internal sealed class ObjectPool(bool enabled)
{
    private readonly Stack<Order> _orders = new();
    private readonly Stack<PriceLevel> _levels = new();

    public Order RentOrder() => enabled && _orders.TryPop(out var o) ? o : new Order();

    public void Return(Order order)
    {
        if (!enabled || order.IsStop)
        {
            return;
        }
        order.Level = null!;
        order.Prev = null;
        order.Next = null;
        _orders.Push(order);
    }

    public PriceLevel RentLevel(long price, Side side)
    {
        var level = enabled && _levels.TryPop(out var l) ? l : new PriceLevel();
        level.Price = price;
        level.Side = side;
        return level;
    }

    public void Return(PriceLevel level)
    {
        if (!enabled)
        {
            return;
        }
        level.Reset();
        _levels.Push(level);
    }
}
