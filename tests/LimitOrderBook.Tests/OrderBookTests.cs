namespace LimitOrderBook.Tests;

internal sealed class TradeLog : ITradeListener
{
    public List<Trade> Trades { get; } = [];

    public void OnTrade(in Trade trade) => Trades.Add(trade);
}

public class OrderBookTests
{
    private readonly TradeLog _log = new();
    private readonly OrderBook _book;

    public OrderBookTests() => _book = new OrderBook(_log);

    private PlaceResult Buy(long id, long price, long qty, long trader = 1) =>
        _book.Place(OrderRequest.Limit(id, trader, Side.Buy, price, qty));

    private PlaceResult Sell(long id, long price, long qty, long trader = 2) =>
        _book.Place(OrderRequest.Limit(id, trader, Side.Sell, price, qty));

    private void AssertConsistent() => Assert.Empty(_book.CheckInvariants());

    [Fact]
    public void NonCrossingOrdersRest()
    {
        Assert.Equal(new PlaceResult(RejectReason.None, 0, 10, 0), Buy(1, 99, 10));
        Assert.Equal(new PlaceResult(RejectReason.None, 0, 5, 0), Sell(2, 101, 5));
        Assert.Empty(_log.Trades);
        Assert.Equal(99, _book.BestBid);
        Assert.Equal(101, _book.BestAsk);
        AssertConsistent();
    }

    [Fact]
    public void TradesAtRestingPrice()
    {
        Sell(1, 100, 10);
        var result = Buy(2, 105, 10); // willing to pay 105, gets 100

        Assert.Equal(new PlaceResult(RejectReason.None, 10, 0, 0), result);
        var trade = Assert.Single(_log.Trades);
        Assert.Equal(new Trade(1, 100, 10, BuyOrderId: 2, SellOrderId: 1, BuyerId: 1, SellerId: 2, Side.Buy), trade);
        Assert.Null(_book.BestAsk);
        Assert.Null(_book.BestBid);
        AssertConsistent();
    }

    [Fact]
    public void PartialFillRestsRemainder()
    {
        Sell(1, 100, 4);
        var result = Buy(2, 100, 10);

        Assert.Equal(new PlaceResult(RejectReason.None, 4, 6, 0), result);
        Assert.Equal(100, _book.BestBid);
        Assert.Equal(new[] { new LevelSnapshot(100, 6, 1) }, _book.Depth(Side.Buy));
        AssertConsistent();
    }

    [Fact]
    public void SweepsLevelsBestPriceFirst()
    {
        Sell(1, 102, 5);
        Sell(2, 100, 5);
        Sell(3, 101, 5);

        Buy(4, 101, 12);

        Assert.Equal(new[] { 100L, 101L }, _log.Trades.Select(t => t.Price));
        Assert.Equal(new[] { 5L, 5L }, _log.Trades.Select(t => t.Quantity));
        Assert.Equal(new[] { new LevelSnapshot(101, 2, 1) }, _book.Depth(Side.Buy));
        Assert.Equal(new[] { new LevelSnapshot(102, 5, 1) }, _book.Depth(Side.Sell));
        AssertConsistent();
    }

    [Fact]
    public void OldestOrderFillsFirstWithinALevel()
    {
        Sell(1, 100, 5, trader: 10);
        Sell(2, 100, 5, trader: 11);
        Sell(3, 100, 5, trader: 12);

        Buy(4, 100, 7);

        Assert.Equal(new[] { 1L, 2L }, _log.Trades.Select(t => t.SellOrderId));
        Assert.Equal(new[] { 5L, 2L }, _log.Trades.Select(t => t.Quantity));
        Assert.Equal(new[] { new LevelSnapshot(100, 8, 2) }, _book.Depth(Side.Sell));
        AssertConsistent();
    }

    [Fact]
    public void SellerAggressorHitsHighestBid()
    {
        Buy(1, 98, 5);
        Buy(2, 99, 5);
        var result = _book.Place(OrderRequest.Limit(3, 2, Side.Sell, 90, 7));

        Assert.Equal(new PlaceResult(RejectReason.None, 7, 0, 0), result);
        Assert.Equal(new[] { 99L, 98L }, _log.Trades.Select(t => t.Price));
        Assert.All(_log.Trades, t => Assert.Equal(Side.Sell, t.AggressorSide));
        AssertConsistent();
    }

    [Fact]
    public void MarketOrderNeverRests()
    {
        Sell(1, 100, 3);
        Sell(2, 150, 3);
        var result = _book.Place(OrderRequest.Market(3, 1, Side.Buy, 10));

        Assert.Equal(new PlaceResult(RejectReason.None, 6, 0, 4), result);
        Assert.Equal(new[] { 100L, 150L }, _log.Trades.Select(t => t.Price));
        Assert.Equal(0, _book.OrderCount);

        var empty = _book.Place(OrderRequest.Market(4, 1, Side.Sell, 5));
        Assert.Equal(new PlaceResult(RejectReason.None, 0, 0, 5), empty);
        AssertConsistent();
    }

    [Fact]
    public void ImmediateOrCancelDoesNotRest()
    {
        Sell(1, 100, 3);
        var result = _book.Place(OrderRequest.Limit(2, 1, Side.Buy, 100, 10, TimeInForce.ImmediateOrCancel));

        Assert.Equal(new PlaceResult(RejectReason.None, 3, 0, 7), result);
        Assert.Null(_book.BestBid);
        AssertConsistent();
    }

    [Fact]
    public void CancelRemovesOrderAndEmptyLevel()
    {
        Buy(1, 100, 5);
        Buy(2, 100, 5);
        Buy(3, 99, 5);

        Assert.True(_book.Cancel(1));
        Assert.Equal(new[] { new LevelSnapshot(100, 5, 1), new LevelSnapshot(99, 5, 1) }, _book.Depth(Side.Buy));
        Assert.True(_book.Cancel(2));
        Assert.Equal(99, _book.BestBid);
        Assert.False(_book.Cancel(2));
        Assert.False(_book.Cancel(12345));
        AssertConsistent();
    }

    [Fact]
    public void CancelledOrderIsNeverMatched()
    {
        Sell(1, 100, 5);
        _book.Cancel(1);
        var result = Buy(2, 100, 5);

        Assert.Empty(_log.Trades);
        Assert.Equal(5, result.Resting);
        AssertConsistent();
    }

    [Fact]
    public void FilledOrderCannotBeCancelled()
    {
        Sell(1, 100, 5);
        Buy(2, 100, 5);
        Assert.False(_book.Cancel(1));
    }

    [Theory]
    [InlineData(0, 100, RejectReason.InvalidQuantity)]
    [InlineData(-5, 100, RejectReason.InvalidQuantity)]
    [InlineData(5, 0, RejectReason.InvalidPrice)]
    [InlineData(5, -1, RejectReason.InvalidPrice)]
    public void RejectsInvalidOrders(long qty, long price, RejectReason reason)
    {
        var result = _book.Place(OrderRequest.Limit(1, 1, Side.Buy, price, qty));
        Assert.Equal(PlaceResult.Rejected(reason), result);
        Assert.Equal(0, _book.OrderCount);
    }

    [Fact]
    public void RejectsDuplicateRestingOrderId()
    {
        Buy(1, 100, 5);
        Assert.Equal(PlaceResult.Rejected(RejectReason.DuplicateOrderId), Sell(1, 200, 5));
        Assert.Equal(1, _book.OrderCount);
    }

    [Fact]
    public void SelfTradeCancelsRestingOrder()
    {
        Sell(1, 100, 5, trader: 7);
        Sell(2, 100, 5, trader: 8);

        var result = _book.Place(OrderRequest.Limit(3, 7, Side.Buy, 100, 8));

        // Trader 7's own ask is cancelled, not traded; the fill comes from trader 8.
        var trade = Assert.Single(_log.Trades);
        Assert.Equal(8, trade.SellerId);
        Assert.Equal(new PlaceResult(RejectReason.None, 5, 3, 0), result);
        Assert.False(_book.Cancel(1));
        AssertConsistent();
    }

    [Fact]
    public void TradeIdsAreSequential()
    {
        Sell(1, 100, 1);
        Sell(2, 101, 1);
        Sell(3, 102, 1);
        Buy(4, 102, 3);
        Assert.Equal(new[] { 1L, 2L, 3L }, _log.Trades.Select(t => t.TradeId));
        Assert.Equal(3, _book.TradeCount);
    }

    [Fact]
    public void QuantityIsConservedAcrossAStream()
    {
        // Every unit an incoming order fills is a unit some trade moved, and
        // every accepted order's quantity is accounted for exactly once.
        long filled = 0;
        int places = 0;
        foreach (var op in Workload.Generate(50_000, seed: 3))
        {
            if (op.Kind == OpKind.Place)
            {
                var r = _book.Place(op.Order);
                Assert.Equal(op.Order.Quantity, r.Filled + r.Resting + r.Cancelled);
                filled += r.Filled;
                places++;
            }
            else
            {
                _book.Cancel(op.CancelId);
            }
        }
        Assert.True(places > 30_000);
        Assert.True(_log.Trades.Count > 1_000);
        Assert.Equal(filled, _log.Trades.Sum(t => t.Quantity));
        AssertConsistent();
    }
}
