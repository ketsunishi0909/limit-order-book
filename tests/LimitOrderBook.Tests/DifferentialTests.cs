namespace LimitOrderBook.Tests;

/// <summary>
/// A deliberately naive order book: one flat list, re-sorted on every match.
/// It is too slow for real use but simple enough to be obviously correct,
/// which makes it a reference to check the fast book against.
/// </summary>
internal sealed class ReferenceBook
{
    private sealed class Resting
    {
        public long Id, Trader, Price, Remaining, Seq;
        public Side Side;
    }

    private readonly List<Resting> _resting = [];
    private long _seq;
    private long _nextTradeId = 1;

    public List<Trade> Trades { get; } = [];

    public PlaceResult Place(OrderRequest r)
    {
        if (r.Quantity <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidQuantity);
        }
        if (r.Type == OrderType.Limit && r.Price <= 0)
        {
            return PlaceResult.Rejected(RejectReason.InvalidPrice);
        }
        if (_resting.Any(o => o.Id == r.OrderId))
        {
            return PlaceResult.Rejected(RejectReason.DuplicateOrderId);
        }

        long remaining = r.Quantity;
        while (remaining > 0)
        {
            var best = _resting
                .Where(o => o.Side != r.Side)
                .OrderBy(o => r.Side == Side.Buy ? o.Price : -o.Price)
                .ThenBy(o => o.Seq)
                .FirstOrDefault();
            if (best is null)
            {
                break;
            }
            if (r.Type == OrderType.Limit && (r.Side == Side.Buy ? r.Price < best.Price : r.Price > best.Price))
            {
                break;
            }
            if (best.Trader == r.TraderId)
            {
                _resting.Remove(best);
                continue;
            }
            long qty = Math.Min(remaining, best.Remaining);
            remaining -= qty;
            best.Remaining -= qty;
            Trades.Add(r.Side == Side.Buy
                ? new Trade(_nextTradeId++, best.Price, qty, r.OrderId, best.Id, r.TraderId, best.Trader, Side.Buy)
                : new Trade(_nextTradeId++, best.Price, qty, best.Id, r.OrderId, best.Trader, r.TraderId, Side.Sell));
            if (best.Remaining == 0)
            {
                _resting.Remove(best);
            }
        }

        long filled = r.Quantity - remaining;
        if (remaining == 0)
        {
            return new PlaceResult(RejectReason.None, filled, 0, 0);
        }
        if (r.Type == OrderType.Market || r.TimeInForce == TimeInForce.ImmediateOrCancel)
        {
            return new PlaceResult(RejectReason.None, filled, 0, remaining);
        }
        _resting.Add(new Resting { Id = r.OrderId, Trader = r.TraderId, Price = r.Price, Remaining = remaining, Side = r.Side, Seq = _seq++ });
        return new PlaceResult(RejectReason.None, filled, remaining, 0);
    }

    public bool Cancel(long id) => _resting.RemoveAll(o => o.Id == id) > 0;

    public LevelSnapshot[] Depth(Side side) => _resting
        .Where(o => o.Side == side)
        .GroupBy(o => o.Price)
        .OrderBy(g => side == Side.Buy ? -g.Key : g.Key)
        .Select(g => new LevelSnapshot(g.Key, g.Sum(o => o.Remaining), g.Count()))
        .ToArray();
}

public class DifferentialTests
{
    public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 200).Select(s => new object[] { s });

    /// <summary>
    /// Random streams with a narrow price range and few traders, so that
    /// multi-level sweeps, partial fills, self-trades, IOC and market orders,
    /// cancels of filled or unknown orders, duplicate IDs and invalid orders
    /// all happen often. Every result, every trade and the final depth must
    /// match the reference book exactly.
    /// </summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public void MatchesReferenceBook(int seed)
    {
        var rng = new Random(seed);
        var log = new TradeLog();
        var fast = new OrderBook(log);
        var reference = new ReferenceBook();
        var ids = new List<long>();
        long nextId = 1;

        for (int step = 0; step < 1_500; step++)
        {
            int roll = rng.Next(100);
            if (roll < 20 && ids.Count > 0)
            {
                long id = rng.Next(10) == 0 ? 999_999 : ids[rng.Next(ids.Count)];
                Assert.Equal(reference.Cancel(id), fast.Cancel(id));
                continue;
            }

            long orderId = roll < 23 && ids.Count > 0 ? ids[rng.Next(ids.Count)] : nextId++; // some duplicates
            var side = rng.Next(2) == 0 ? Side.Buy : Side.Sell;
            long trader = 1 + rng.Next(4);
            long qty = rng.Next(50) == 0 ? 0 : 1 + rng.Next(20);
            long price = rng.Next(80) == 0 ? 0 : 95 + rng.Next(11);

            var req = roll switch
            {
                < 28 => OrderRequest.Market(orderId, trader, side, qty),
                < 35 => OrderRequest.Limit(orderId, trader, side, price, qty, TimeInForce.ImmediateOrCancel),
                _ => OrderRequest.Limit(orderId, trader, side, price, qty),
            };
            ids.Add(orderId);

            var expected = reference.Place(req);
            var actual = fast.Place(req);
            Assert.True(expected == actual, $"seed {seed} step {step}: {req} -> fast {actual}, reference {expected}");
        }

        Assert.Equal(reference.Trades, log.Trades);
        Assert.Equal(reference.Depth(Side.Buy), fast.Depth(Side.Buy));
        Assert.Equal(reference.Depth(Side.Sell), fast.Depth(Side.Sell));
        Assert.Empty(fast.CheckInvariants());
    }
}
