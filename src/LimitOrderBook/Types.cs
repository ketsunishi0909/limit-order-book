namespace LimitOrderBook;

public enum Side : byte { Buy, Sell }

public enum OrderType : byte
{
    Limit,
    /// <summary>Takes any price and never rests.</summary>
    Market,
    /// <summary>Stop-market: waits until the last trade price reaches StopPrice, then becomes a market order.</summary>
    Stop,
    /// <summary>Waits until the last trade price reaches StopPrice, then becomes a limit order at Price.</summary>
    StopLimit,
}

public enum TimeInForce : byte
{
    /// <summary>Any unfilled quantity rests on the book until filled or cancelled.</summary>
    GoodTilCancel,
    /// <summary>Fill what is possible immediately; cancel the rest.</summary>
    ImmediateOrCancel,
    /// <summary>Fill the whole quantity immediately or do nothing at all.</summary>
    FillOrKill,
}

public enum RejectReason : byte
{
    None,
    InvalidQuantity,
    InvalidPrice,
    DuplicateOrderId,
    InvalidStopPrice,
    /// <summary>Display quantity out of range, or set on an order that can never rest.</summary>
    InvalidDisplayQuantity,
    /// <summary>Post-only on anything other than a good-til-cancel limit order.</summary>
    UnsupportedCombination,
    /// <summary>A post-only order would have traded on arrival.</summary>
    PostOnlyWouldCross,
    /// <summary>Amend of an order that is not resting on the book.</summary>
    OrderNotFound,
}

/// <summary>
/// A new order. Prices are integer ticks (for example cents) and quantities
/// are integer units, so matching never touches floating point.
/// </summary>
/// <param name="Price">Limit price (Limit and StopLimit only).</param>
/// <param name="StopPrice">Trigger price (Stop and StopLimit only).</param>
/// <param name="DisplayQuantity">
/// Iceberg peak: only this much is shown and matchable at a time. When the
/// shown part fills, it is refilled from the hidden remainder and goes to the
/// back of its price level. 0 means a normal, fully displayed order.
/// </param>
/// <param name="PostOnly">Reject instead of trading if the order would cross on arrival.</param>
public readonly record struct OrderRequest(
    long OrderId,
    long TraderId,
    Side Side,
    OrderType Type,
    long Price,
    long Quantity,
    TimeInForce TimeInForce,
    long StopPrice = 0,
    long DisplayQuantity = 0,
    bool PostOnly = false)
{
    public static OrderRequest Limit(long orderId, long traderId, Side side, long price, long quantity,
        TimeInForce timeInForce = TimeInForce.GoodTilCancel)
        => new(orderId, traderId, side, OrderType.Limit, price, quantity, timeInForce);

    /// <summary>A market order takes any price and never rests.</summary>
    public static OrderRequest Market(long orderId, long traderId, Side side, long quantity,
        TimeInForce timeInForce = TimeInForce.ImmediateOrCancel)
        => new(orderId, traderId, side, OrderType.Market, 0, quantity, timeInForce);

    public static OrderRequest FillOrKill(long orderId, long traderId, Side side, long price, long quantity)
        => new(orderId, traderId, side, OrderType.Limit, price, quantity, TimeInForce.FillOrKill);

    public static OrderRequest PostOnlyLimit(long orderId, long traderId, Side side, long price, long quantity)
        => new(orderId, traderId, side, OrderType.Limit, price, quantity, TimeInForce.GoodTilCancel, PostOnly: true);

    public static OrderRequest Iceberg(long orderId, long traderId, Side side, long price, long quantity, long displayQuantity)
        => new(orderId, traderId, side, OrderType.Limit, price, quantity, TimeInForce.GoodTilCancel, DisplayQuantity: displayQuantity);

    /// <summary>A buy stop triggers when the last trade is at or above StopPrice; a sell stop at or below.</summary>
    public static OrderRequest StopMarket(long orderId, long traderId, Side side, long stopPrice, long quantity)
        => new(orderId, traderId, side, OrderType.Stop, 0, quantity, TimeInForce.ImmediateOrCancel, StopPrice: stopPrice);

    public static OrderRequest StopLimit(long orderId, long traderId, Side side, long stopPrice, long limitPrice, long quantity,
        TimeInForce timeInForce = TimeInForce.GoodTilCancel)
        => new(orderId, traderId, side, OrderType.StopLimit, limitPrice, quantity, timeInForce, StopPrice: stopPrice);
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
/// Outcome of placing (or amending) an order, as of the end of that order's
/// own matching. For an accepted order,
/// Filled + Resting + Cancelled + Pending equals the requested quantity.
/// Pending is the quantity of a stop order that is waiting for its trigger.
/// </summary>
public readonly record struct PlaceResult(RejectReason Reject, long Filled, long Resting, long Cancelled, long Pending = 0)
{
    public bool Accepted => Reject == RejectReason.None;

    public static PlaceResult Rejected(RejectReason reason) => new(reason, 0, 0, 0);
}

/// <summary>Aggregated view of one price level. Quantity is the displayed quantity.</summary>
public readonly record struct LevelSnapshot(long Price, long Quantity, int Orders);

/// <summary>
/// Receives trades synchronously during matching. Implementations must not
/// call back into the order book.
/// </summary>
public interface ITradeListener
{
    void OnTrade(in Trade trade);
}

public enum OrderEventKind : byte
{
    /// <summary>Quantity rested on the book at Price (Quantity includes any hidden iceberg part).</summary>
    Rested,
    /// <summary>Quantity left the book or was not executed; see Reason.</summary>
    Cancelled,
    /// <summary>A stop order's trigger was reached; it now executes as a market or limit order.</summary>
    StopTriggered,
    /// <summary>A resting order was amended to Price and Quantity.</summary>
    Amended,
}

public enum CancelReason : byte
{
    None,
    /// <summary>The owner called Cancel.</summary>
    Requested,
    /// <summary>Self-trade prevention removed a resting order.</summary>
    SelfTrade,
    /// <summary>The unfilled remainder of a market or immediate-or-cancel order.</summary>
    Unfilled,
    /// <summary>A fill-or-kill order could not be filled in full.</summary>
    FillOrKill,
}

/// <summary>
/// A change to one order, emitted at the moment it happens, in the same
/// sequence as the trades. Together with the trades this is the full life of
/// every order, including stops that trigger long after they were placed.
/// </summary>
public readonly record struct OrderEvent(
    OrderEventKind Kind,
    long OrderId,
    long Price,
    long Quantity,
    CancelReason Reason = CancelReason.None);

/// <summary>
/// Level 2 market data: the new displayed state of one price level.
/// Quantity 0 and Orders 0 mean the level is gone. Updates are coalesced:
/// a level that changes several times in one operation is reported once,
/// with its final state, when the operation completes.
/// </summary>
public readonly record struct LevelUpdate(long Sequence, Side Side, long Price, long Quantity, int Orders);

/// <summary>
/// Optional richer listener. Pass one to the OrderBook constructor to also
/// receive order events and market data; plain ITradeListeners pay nothing.
/// </summary>
public interface IBookListener : ITradeListener
{
    void OnOrderEvent(in OrderEvent orderEvent);

    void OnLevelUpdate(in LevelUpdate update);
}
