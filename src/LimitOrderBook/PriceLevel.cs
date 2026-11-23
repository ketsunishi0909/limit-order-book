namespace LimitOrderBook;

/// <summary>A resting order. It is also a node in its price level's queue.</summary>
internal sealed class Order
{
    public long Id;
    public long TraderId;
    public Side Side;
    public long Price;
    public long Remaining;

    public PriceLevel Level = null!;
    public Order? Prev;
    public Order? Next;
}

/// <summary>
/// All resting orders at one price, oldest first (time priority).
/// It is an intrusive doubly linked list: the orders are the nodes, so
/// appending, removing the head and cancelling from the middle are all O(1)
/// and allocate nothing.
/// </summary>
internal sealed class PriceLevel(long price)
{
    public readonly long Price = price;
    public Order? Head;
    private Order? _tail;

    /// <summary>Sum of Remaining over the queue, kept up to date by the book.</summary>
    public long TotalQuantity;
    public int Count;

    public bool IsEmpty => Head is null;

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
        TotalQuantity += order.Remaining;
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
        TotalQuantity -= order.Remaining;
        Count--;
    }

    public IEnumerable<Order> Orders()
    {
        for (var o = Head; o is not null; o = o.Next)
        {
            yield return o;
        }
    }
}

/// <summary>
/// One side of the book. Prices are held in a red-black tree (SortedSet), so
/// the best price is O(log n) to find without allocating. The price-to-level
/// map gives O(1) access to an existing level.
/// </summary>
internal sealed class BookSide(bool isBid)
{
    private readonly SortedSet<long> _prices = [];
    private readonly Dictionary<long, PriceLevel> _levels = [];

    public bool IsBid { get; } = isBid;
    public bool IsEmpty => _prices.Count == 0;
    public int LevelCount => _prices.Count;

    /// <summary>Highest bid or lowest ask. Only valid when not empty.</summary>
    public long BestPrice => IsBid ? _prices.Max : _prices.Min;

    public PriceLevel BestLevel => _levels[BestPrice];

    public PriceLevel GetOrAdd(long price)
    {
        if (!_levels.TryGetValue(price, out var level))
        {
            level = new PriceLevel(price);
            _levels.Add(price, level);
            _prices.Add(price);
        }
        return level;
    }

    public void RemoveLevel(PriceLevel level)
    {
        _levels.Remove(level.Price);
        _prices.Remove(level.Price);
    }

    /// <summary>Levels from best to worst price. Not for the hot path.</summary>
    public IEnumerable<PriceLevel> BestFirst()
    {
        var prices = IsBid ? _prices.Reverse() : _prices;
        foreach (var price in prices)
        {
            yield return _levels[price];
        }
    }
}
