namespace LimitOrderBook;

public enum OpKind : byte { Place, Cancel, Amend }

/// <summary>
/// One step of a replayable workload: place an order, cancel one, or amend
/// one. For Amend, OrderId is the target and Order carries the new price and
/// quantity.
/// </summary>
public readonly record struct Op(OpKind Kind, OrderRequest Order, long OrderId)
{
    public static Op Place(in OrderRequest order) => new(OpKind.Place, order, order.OrderId);

    public static Op Cancel(long orderId) => new(OpKind.Cancel, default, orderId);

    public static Op Amend(long orderId, long newPrice, long newQuantity)
        => new(OpKind.Amend, OrderRequest.Limit(orderId, 0, Side.Buy, newPrice, newQuantity), orderId);
}

/// <summary>
/// Generates a seeded, deterministic order stream: the same seed always
/// produces the same operations, so benchmark runs are comparable.
/// </summary>
public static class Workload
{
    public sealed record Options
    {
        public int Traders { get; init; } = 100;
        public long MidPrice { get; init; } = 10_000;
        /// <summary>Standard deviation of limit prices around the mid, in ticks.</summary>
        public double PriceSpread { get; init; } = 10;
        public int MaxQuantity { get; init; } = 100;
        public double CancelRatio { get; init; } = 0.25;
        public double MarketRatio { get; init; } = 0.05;
        public double AmendRatio { get; init; }
        public double StopRatio { get; init; }
        public double IcebergRatio { get; init; }
        public double FillOrKillRatio { get; init; }
        public double PostOnlyRatio { get; init; }

        /// <summary>
        /// Every feature in use: 20% cancels, 5% market, 10% amends, 5% stops,
        /// 5% icebergs, 3% fill-or-kill, 7% post-only, 45% plain limits.
        /// </summary>
        public static Options FullMix { get; } = new()
        {
            CancelRatio = 0.20,
            MarketRatio = 0.05,
            AmendRatio = 0.10,
            StopRatio = 0.05,
            IcebergRatio = 0.05,
            FillOrKillRatio = 0.03,
            PostOnlyRatio = 0.07,
        };
    }

    /// <summary>
    /// Mix (by default): 25% cancels of earlier orders (which may already be
    /// filled, as in real traffic), 5% market orders, 70% limit orders with
    /// prices normally distributed around the mid, so roughly half cross.
    /// The other order types are off unless their ratios are set; with them
    /// off, a seed produces the same stream as before they existed.
    /// </summary>
    public static Op[] Generate(int count, int seed = 42, Options? options = null)
    {
        options ??= new Options();
        var rng = new Random(seed);
        var ops = new Op[count];
        var placed = new List<long>();
        long nextId = 1;

        double cancelEnd = options.CancelRatio;
        double marketEnd = cancelEnd + options.MarketRatio;
        double amendEnd = marketEnd + options.AmendRatio;
        double stopEnd = amendEnd + options.StopRatio;
        double icebergEnd = stopEnd + options.IcebergRatio;
        double fokEnd = icebergEnd + options.FillOrKillRatio;
        double postOnlyEnd = fokEnd + options.PostOnlyRatio;

        for (int i = 0; i < count; i++)
        {
            double roll = rng.NextDouble();
            if (roll < cancelEnd && placed.Count > 0)
            {
                int idx = rng.Next(placed.Count);
                long id = placed[idx];
                placed[idx] = placed[^1];
                placed.RemoveAt(placed.Count - 1);
                ops[i] = Op.Cancel(id);
                continue;
            }

            var side = rng.Next(2) == 0 ? Side.Buy : Side.Sell;
            long qty = 1 + rng.Next(options.MaxQuantity);
            long trader = 1 + rng.Next(options.Traders);

            if (roll >= marketEnd && roll < amendEnd && placed.Count > 0)
            {
                // Mostly price moves (cancel-replace), some size-only reductions.
                long target = placed[rng.Next(placed.Count)];
                ops[i] = Op.Amend(target, Price(rng, options), qty);
                continue;
            }

            long orderId = nextId++;
            if (roll < marketEnd)
            {
                ops[i] = Op.Place(OrderRequest.Market(orderId, trader, side, qty));
                continue;
            }

            long price = Price(rng, options);
            OrderRequest order;
            if (roll < amendEnd)
            {
                order = OrderRequest.Limit(orderId, trader, side, price, qty); // amend with nothing to amend yet
            }
            else if (roll < stopEnd)
            {
                // Stops sit a few ticks away from the mid on the side they protect.
                long distance = 1 + rng.Next((int)Math.Max(1, options.PriceSpread));
                long stop = Math.Max(1, side == Side.Buy ? options.MidPrice + distance : options.MidPrice - distance);
                order = rng.Next(2) == 0
                    ? OrderRequest.StopMarket(orderId, trader, side, stop, qty)
                    : OrderRequest.StopLimit(orderId, trader, side, stop, Math.Max(1, side == Side.Buy ? stop + 2 : stop - 2), qty);
            }
            else if (roll < icebergEnd)
            {
                order = OrderRequest.Iceberg(orderId, trader, side, price, qty * 5, Math.Max(1, qty / 2));
            }
            else if (roll < fokEnd)
            {
                order = OrderRequest.FillOrKill(orderId, trader, side, price, qty);
            }
            else if (roll < postOnlyEnd)
            {
                order = OrderRequest.PostOnlyLimit(orderId, trader, side, price, qty);
            }
            else
            {
                order = OrderRequest.Limit(orderId, trader, side, price, qty);
            }
            ops[i] = Op.Place(order);
            placed.Add(orderId);
        }
        return ops;
    }

    public static void Apply(OrderBook book, in Op op)
    {
        switch (op.Kind)
        {
            case OpKind.Place:
                book.Place(op.Order);
                break;
            case OpKind.Cancel:
                book.Cancel(op.OrderId);
                break;
            default:
                book.Amend(op.OrderId, op.Order.Price, op.Order.Quantity);
                break;
        }
    }

    private static long Price(Random rng, Options options)
    {
        long offset = (long)Math.Round(NextGaussian(rng) * options.PriceSpread);
        return Math.Max(1, options.MidPrice + offset);
    }

    // Box-Muller transform.
    private static double NextGaussian(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}
