namespace LimitOrderBook;

public enum Side : byte { Buy, Sell }

public enum OrderType : byte { Limit, Market }

public enum TimeInForce : byte
{
    /// <summary>Any unfilled quantity rests on the book until filled or cancelled.</summary>
    GoodTilCancel,
    /// <summary>Fill what is possible immediately; cancel the rest.</summary>
    ImmediateOrCancel,
}

public enum RejectReason : byte { None, InvalidQuantity, InvalidPrice, DuplicateOrderId }

/// <summary>
/// A new order. Prices are integer ticks (for example cents) and quantities
/// are integer units, so matching never touches floating point.
/// </summary>
public readonly record struct OrderRequest(
    long OrderId,
    long TraderId,
    Side Side,
    OrderType Type,
    long Price,
    long Quantity,
    TimeInForce TimeInForce)
{
    public static OrderRequest Limit(long orderId, long traderId, Side side, long price, long quantity,
        TimeInForce timeInForce = TimeInForce.GoodTilCancel)
        => new(orderId, traderId, side, OrderType.Limit, price, quantity, timeInForce);

    /// <summary>A market order takes any price and never rests.</summary>
    public static OrderRequest Market(long orderId, long traderId, Side side, long quantity)
        => new(orderId, traderId, side, OrderType.Market, 0, quantity, TimeInForce.ImmediateOrCancel);
}

/// <summary>
/// One fill. Price is always the resting (maker) order's price, so an
/// aggressive order gets any price improvement.
/// </summary>
public readonly record struct Trade(
    long TradeId,
    long Price,
    long Quantity,
    long BuyOrderId,
    long SellOrderId,
    long BuyerId,
    long SellerId,
    Side AggressorSide);

/// <summary>
/// Outcome of placing an order. For an accepted order,
/// Filled + Resting + Cancelled equals the requested quantity.
/// </summary>
public readonly record struct PlaceResult(RejectReason Reject, long Filled, long Resting, long Cancelled)
{
    public bool Accepted => Reject == RejectReason.None;

    public static PlaceResult Rejected(RejectReason reason) => new(reason, 0, 0, 0);
}

/// <summary>Aggregated view of one price level.</summary>
public readonly record struct LevelSnapshot(long Price, long Quantity, int Orders);

/// <summary>
/// Receives trades synchronously during matching. Implementations must not
/// call back into the order book.
/// </summary>
public interface ITradeListener
{
    void OnTrade(in Trade trade);
}
