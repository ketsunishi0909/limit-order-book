namespace LimitOrderBook.Tests;

/// <summary>Hand-worked scenarios for each order type, amend, and the event feeds.</summary>
public class OrderTypeTests
{
    private readonly RecordingListener _rec = new();
    private readonly OrderBook _book;

    public OrderTypeTests() => _book = new OrderBook(_rec);

    private IEnumerable<Trade> Trades => _rec.Log.OfType<Trade>();

    private IEnumerable<OrderEvent> Events => _rec.Log.OfType<OrderEvent>();

    private PlaceResult Buy(long id, long price, long qty, long trader = 1) =>
        _book.Place(OrderRequest.Limit(id, trader, Side.Buy, price, qty));

    private PlaceResult Sell(long id, long price, long qty, long trader = 2) =>
        _book.Place(OrderRequest.Limit(id, trader, Side.Sell, price, qty));

    private static PlaceResult Ok(long filled, long resting, long cancelled, long pending = 0) =>
        new(RejectReason.None, filled, resting, cancelled, pending);

    private void AssertConsistent() => Assert.Empty(_book.CheckInvariants());

    // ---------------------------------------------------------------- fill-or-kill

    [Fact]
    public void FillOrKillFillsAcrossLevelsWhenEnoughIsAvailable()
    {
        Sell(1, 100, 4);
        Sell(2, 101, 6);

        var r = _book.Place(OrderRequest.FillOrKill(3, 1, Side.Buy, 101, 10));

        Assert.Equal(Ok(10, 0, 0), r);
        Assert.Equal(new[] { 4L, 6L }, Trades.Select(t => t.Quantity));
        AssertConsistent();
    }

    [Fact]
    public void FillOrKillDoesNothingWhenItCannotFillCompletely()
    {
        Sell(1, 100, 4);
        Sell(2, 102, 6); // beyond the limit

        var r = _book.Place(OrderRequest.FillOrKill(3, 1, Side.Buy, 101, 5));

        Assert.Equal(Ok(0, 0, 5), r);
        Assert.Empty(Trades);
        Assert.Equal(new[] { new LevelSnapshot(100, 4, 1), new LevelSnapshot(102, 6, 1) }, _book.Depth(Side.Sell));
        Assert.Equal(new OrderEvent(OrderEventKind.Cancelled, 3, 101, 5, CancelReason.FillOrKill), Events.Last());
        AssertConsistent();
    }

    [Fact]
    public void FillOrKillDoesNotCountOrCancelTheTradersOwnOrders()
    {
        Sell(1, 100, 10, trader: 1); // same trader as the FOK buyer
        Sell(2, 100, 3, trader: 2);

        var r = _book.Place(OrderRequest.FillOrKill(3, 1, Side.Buy, 100, 5));

        Assert.Equal(Ok(0, 0, 5), r); // only 3 available from others
        Assert.Equal(2, _book.OrderCount); // the own order was not removed by self-trade prevention
        AssertConsistent();
    }

    [Fact]
    public void FillOrKillCountsHiddenIcebergQuantity()
    {
        _book.Place(OrderRequest.Iceberg(1, 2, Side.Sell, 100, 50, displayQuantity: 5));

        var r = _book.Place(OrderRequest.FillOrKill(2, 1, Side.Buy, 100, 30));

        Assert.Equal(Ok(30, 0, 0), r);
        Assert.Equal(6, Trades.Count()); // six slices of 5
        AssertConsistent();
    }

    // ---------------------------------------------------------------- post-only

    [Fact]
    public void PostOnlyRestsWhenItDoesNotCross()
    {
        Sell(1, 101, 5);
        Assert.Equal(Ok(0, 5, 0), _book.Place(OrderRequest.PostOnlyLimit(2, 1, Side.Buy, 100, 5)));
        Assert.Equal(100, _book.BestBid);
    }

    [Fact]
    public void PostOnlyIsRejectedWhenItWouldTrade()
    {
        Sell(1, 101, 5);
        var r = _book.Place(OrderRequest.PostOnlyLimit(2, 1, Side.Buy, 101, 5));

        Assert.Equal(PlaceResult.Rejected(RejectReason.PostOnlyWouldCross), r);
        Assert.Empty(Trades);
        Assert.Null(_book.BestBid);
    }

    [Theory]
    [InlineData(OrderType.Market, TimeInForce.ImmediateOrCancel)]
    [InlineData(OrderType.Limit, TimeInForce.ImmediateOrCancel)]
    [InlineData(OrderType.Limit, TimeInForce.FillOrKill)]
    [InlineData(OrderType.StopLimit, TimeInForce.GoodTilCancel)]
    public void PostOnlyOnlyCombinesWithGoodTilCancelLimits(OrderType type, TimeInForce tif)
    {
        var r = _book.Place(new OrderRequest(1, 1, Side.Buy, type, 100, 5, tif, StopPrice: 90, PostOnly: true));
        Assert.Equal(PlaceResult.Rejected(RejectReason.UnsupportedCombination), r);
    }

    // ---------------------------------------------------------------- iceberg

    [Fact]
    public void IcebergShowsOnlyItsPeak()
    {
        Assert.Equal(Ok(0, 100, 0), _book.Place(OrderRequest.Iceberg(1, 2, Side.Sell, 100, 100, displayQuantity: 10)));
        Assert.Equal(new[] { new LevelSnapshot(100, 10, 1) }, _book.Depth(Side.Sell));
    }

    [Fact]
    public void RefilledIcebergLosesTimePriority()
    {
        _book.Place(OrderRequest.Iceberg(1, 2, Side.Sell, 100, 30, displayQuantity: 10));
        Sell(2, 100, 10, trader: 3); // behind the iceberg's first slice

        Buy(3, 100, 10); // takes the iceberg's first slice; it refills behind order 2
        Buy(4, 100, 10); // so this one fills against order 2, not the iceberg

        Assert.Equal(new[] { 1L, 2L }, Trades.Select(t => t.SellOrderId));
        Assert.Equal(new[] { new LevelSnapshot(100, 10, 1) }, _book.Depth(Side.Sell));
        AssertConsistent();
    }

    [Fact]
    public void LargeOrderSweepsHiddenQuantityInPeakSizedSlices()
    {
        _book.Place(OrderRequest.Iceberg(1, 2, Side.Sell, 100, 25, displayQuantity: 10));

        var r = Buy(2, 100, 40);

        Assert.Equal(Ok(25, 15, 0), r);
        Assert.Equal(new[] { 10L, 10L, 5L }, Trades.Select(t => t.Quantity));
        AssertConsistent();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(11)] // larger than the order
    public void RejectsOutOfRangeDisplayQuantity(long display)
    {
        var r = _book.Place(OrderRequest.Iceberg(1, 2, Side.Sell, 100, 10, display));
        Assert.Equal(PlaceResult.Rejected(RejectReason.InvalidDisplayQuantity), r);
    }

    [Fact]
    public void RejectsDisplayQuantityOnOrdersThatCannotRest()
    {
        var r = _book.Place(OrderRequest.Limit(1, 1, Side.Buy, 100, 10, TimeInForce.ImmediateOrCancel) with { DisplayQuantity = 5 });
        Assert.Equal(PlaceResult.Rejected(RejectReason.InvalidDisplayQuantity), r);
    }

    // ---------------------------------------------------------------- stops

    [Fact]
    public void StopWaitsForItsTriggerThenTradesAtMarket()
    {
        Sell(1, 105, 10, trader: 5);
        var placed = _book.Place(OrderRequest.StopMarket(2, 1, Side.Buy, stopPrice: 102, quantity: 4));
        Assert.Equal(Ok(0, 0, 0, pending: 4), placed);
        Assert.Equal(1, _book.PendingStopCount);

        // A trade at 101 is below the stop: nothing happens.
        Sell(3, 101, 1, trader: 6);
        Buy(4, 101, 1, trader: 7);
        Assert.Equal(1, _book.PendingStopCount);

        // A trade at 102 reaches it: the stop buys 4 at the best ask, 105.
        Sell(5, 102, 1, trader: 6);
        Buy(6, 102, 1, trader: 7);

        Assert.Equal(0, _book.PendingStopCount);
        var stopTrade = Trades.Last();
        Assert.Equal((2L, 105L, 4L), (stopTrade.BuyOrderId, stopTrade.Price, stopTrade.Quantity));
        Assert.Contains(new OrderEvent(OrderEventKind.StopTriggered, 2, 102, 4), Events);
        AssertConsistent();
    }

    [Fact]
    public void StopLimitRestsAtItsLimitAfterTriggering()
    {
        Sell(1, 110, 10, trader: 5);
        _book.Place(OrderRequest.StopLimit(2, 1, Side.Buy, stopPrice: 100, limitPrice: 101, quantity: 4));

        Sell(3, 100, 1, trader: 6);
        Buy(4, 100, 1, trader: 7);

        Assert.Equal(101, _book.BestBid); // triggered, could not fill at 101, so it rests
        Assert.Contains(new OrderEvent(OrderEventKind.Rested, 2, 101, 4), Events);
        AssertConsistent();
    }

    [Fact]
    public void StopsCascade()
    {
        // Bids at 99, 98, 97. Two sell stops at 99 and 98.
        Buy(1, 99, 1, trader: 5);
        Buy(2, 98, 1, trader: 5);
        Buy(3, 97, 5, trader: 5);
        _book.Place(OrderRequest.StopMarket(10, 1, Side.Sell, stopPrice: 99, quantity: 1));
        _book.Place(OrderRequest.StopMarket(11, 2, Side.Sell, stopPrice: 98, quantity: 1));

        // A sale at 99 triggers stop 10, which sells at 98, which triggers stop 11, which sells at 97.
        _book.Place(OrderRequest.Market(20, 3, Side.Sell, 1));

        Assert.Equal(new[] { 99L, 98L, 97L }, Trades.Select(t => t.Price));
        Assert.Equal(new[] { 20L, 10L, 11L }, Trades.Select(t => t.SellOrderId));
        Assert.Equal(0, _book.PendingStopCount);
        Assert.Equal(97, _book.LastTradePrice);
        AssertConsistent();
    }

    [Fact]
    public void StopAlreadyReachedTriggersImmediately()
    {
        Sell(1, 100, 1, trader: 5);
        Buy(2, 100, 1, trader: 6); // last trade 100
        Sell(3, 103, 5, trader: 5);

        var r = _book.Place(OrderRequest.StopMarket(4, 1, Side.Buy, stopPrice: 99, quantity: 2));

        Assert.Equal(Ok(2, 0, 0), r);
        Assert.Equal(103, Trades.Last().Price);
    }

    [Fact]
    public void NoStopTriggersBeforeTheFirstTrade()
    {
        var r = _book.Place(OrderRequest.StopMarket(1, 1, Side.Sell, stopPrice: 1_000_000, quantity: 2));
        Assert.Equal(Ok(0, 0, 0, pending: 2), r);
    }

    [Fact]
    public void PendingStopCanBeCancelledButNotAmended()
    {
        _book.Place(OrderRequest.StopMarket(1, 1, Side.Buy, 100, 2));

        Assert.Equal(PlaceResult.Rejected(RejectReason.OrderNotFound), _book.Amend(1, 101, 2));
        Assert.True(_book.Cancel(1));
        Assert.Equal(0, _book.PendingStopCount);
        Assert.Equal(new OrderEvent(OrderEventKind.Cancelled, 1, 100, 2, CancelReason.Requested), Events.Last());
        AssertConsistent();
    }

    [Fact]
    public void RejectsStopWithoutStopPrice()
    {
        var r = _book.Place(OrderRequest.StopMarket(1, 1, Side.Buy, stopPrice: 0, quantity: 2));
        Assert.Equal(PlaceResult.Rejected(RejectReason.InvalidStopPrice), r);
    }

    // ---------------------------------------------------------------- amend

    [Fact]
    public void ReducingQuantityKeepsTimePriority()
    {
        Sell(1, 100, 10, trader: 5);
        Sell(2, 100, 10, trader: 6);

        Assert.Equal(Ok(0, 4, 0), _book.Amend(1, 100, 4));
        Buy(3, 100, 4);

        Assert.Equal(1, Trades.Single().SellOrderId);
        AssertConsistent();
    }

    [Fact]
    public void IncreasingQuantityLosesTimePriority()
    {
        Sell(1, 100, 10, trader: 5);
        Sell(2, 100, 10, trader: 6);

        _book.Amend(1, 100, 15);
        Buy(3, 100, 4);

        Assert.Equal(2, Trades.Single().SellOrderId);
        AssertConsistent();
    }

    [Fact]
    public void AmendingToACrossingPriceTrades()
    {
        Sell(1, 105, 10, trader: 5);
        Buy(2, 100, 6);

        var r = _book.Amend(2, 105, 6);

        Assert.Equal(Ok(6, 0, 0), r);
        Assert.Equal((2L, 105L, 6L), (Trades.Single().BuyOrderId, Trades.Single().Price, Trades.Single().Quantity));
        AssertConsistent();
    }

    [Fact]
    public void PostOnlyAmendThatWouldCrossIsRejectedAndLeavesTheOrder()
    {
        Sell(1, 105, 10, trader: 5);
        _book.Place(OrderRequest.PostOnlyLimit(2, 1, Side.Buy, 100, 6));

        Assert.Equal(PlaceResult.Rejected(RejectReason.PostOnlyWouldCross), _book.Amend(2, 105, 6));
        Assert.Equal(new[] { new LevelSnapshot(100, 6, 1) }, _book.Depth(Side.Buy));
        AssertConsistent();
    }

    [Fact]
    public void AmendOfUnknownOrderIsRejected()
    {
        Assert.Equal(PlaceResult.Rejected(RejectReason.OrderNotFound), _book.Amend(42, 100, 1));
    }

    // ---------------------------------------------------------------- feeds

    [Fact]
    public void MarketDataIsOneUpdatePerLevelPerOperation()
    {
        Sell(1, 100, 5, trader: 5);
        Sell(2, 100, 5, trader: 6);
        Sell(3, 101, 5, trader: 7);
        _rec.Updates.Clear();

        Buy(4, 101, 12); // empties 100 (two fills) and takes 2 from 101

        Assert.Equal(new[]
        {
            new LevelUpdate(_book.Sequence, Side.Sell, 100, 0, 0),
            new LevelUpdate(_book.Sequence, Side.Sell, 101, 3, 1),
        }, _rec.Updates);
    }

    [Fact]
    public void OrderEventsDescribeTheWholeLifeOfAnOrder()
    {
        Sell(1, 100, 3, trader: 5);
        _book.Place(OrderRequest.Limit(2, 1, Side.Buy, 100, 10, TimeInForce.ImmediateOrCancel));
        Buy(3, 99, 4);
        _book.Cancel(3);

        Assert.Equal(new object[]
        {
            new OrderEvent(OrderEventKind.Rested, 1, 100, 3),
            new Trade(1, 100, 3, 2, 1, 1, 5, Side.Buy),
            new OrderEvent(OrderEventKind.Cancelled, 2, 100, 7, CancelReason.Unfilled),
            new OrderEvent(OrderEventKind.Rested, 3, 99, 4),
            new OrderEvent(OrderEventKind.Cancelled, 3, 99, 4, CancelReason.Requested),
        }, _rec.Log);
    }

    // ---------------------------------------------------------------- pooling

    [Fact]
    public void PooledBookAllocatesNothingInSteadyState()
    {
        static long AllocatedByRestCancelCycles(OrderBook book)
        {
            book.Place(OrderRequest.Limit(1, 1, Side.Buy, 100, 5)); // keeps the level alive
            for (int i = 0; i < 1_000; i++) // warm-up: JIT, dictionary growth
            {
                book.Place(OrderRequest.Limit(10 + i, 1, Side.Buy, 100, 5));
                book.Cancel(10 + i);
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10_000; i++)
            {
                book.Place(OrderRequest.Limit(100_000 + i, 1, Side.Buy, 100, 5));
                book.Cancel(100_000 + i);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        // 20,000 operations. The pooled book may see a few hundred bytes of
        // one-off runtime allocation (tiered JIT recompiling the loop), but
        // nothing per order; without pooling every rested order is a new object.
        long pooled = AllocatedByRestCancelCycles(new OrderBook());
        long unpooled = AllocatedByRestCancelCycles(new OrderBook(pooling: false));
        Assert.True(pooled < 2_000, $"pooled book allocated {pooled} bytes");
        Assert.True(unpooled > 10_000 * 64, $"unpooled book allocated {unpooled} bytes");
    }
}
