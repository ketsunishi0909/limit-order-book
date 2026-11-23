namespace LimitOrderBook;

public enum OpKind : byte { Place, Cancel }

/// <summary>One step of a replayable workload: place an order or cancel one.</summary>
public readonly record struct Op(OpKind Kind, OrderRequest Order, long CancelId)
{
    public static Op Place(in OrderRequest order) => new(OpKind.Place, order, 0);

    public static Op Cancel(long orderId) => new(OpKind.Cancel, default, orderId);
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
    }

    /// <summary>
    /// Mix (by default): 25% cancels of earlier orders (which may already be
    /// filled, as in real traffic), 5% market orders, 70% limit orders with
    /// prices normally distributed around the mid, so roughly half cross.
    /// </summary>
    public static Op[] Generate(int count, int seed = 42, Options? options = null)
    {
        options ??= new Options();
        var rng = new Random(seed);
        var ops = new Op[count];
        var placed = new List<long>();
        long nextId = 1;

        for (int i = 0; i < count; i++)
        {
            double roll = rng.NextDouble();
            if (roll < options.CancelRatio && placed.Count > 0)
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
            long orderId = nextId++;

            if (roll < options.CancelRatio + options.MarketRatio)
            {
                ops[i] = Op.Place(OrderRequest.Market(orderId, trader, side, qty));
                continue;
            }

            long offset = (long)Math.Round(NextGaussian(rng) * options.PriceSpread);
            long price = Math.Max(1, options.MidPrice + offset);
            ops[i] = Op.Place(OrderRequest.Limit(orderId, trader, side, price, qty));
            placed.Add(orderId);
        }
        return ops;
    }

    public static void Apply(OrderBook book, in Op op)
    {
        if (op.Kind == OpKind.Place)
        {
            book.Place(op.Order);
        }
        else
        {
            book.Cancel(op.CancelId);
        }
    }

    // Box-Muller transform.
    private static double NextGaussian(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble();
        double u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}
