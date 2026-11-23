namespace LimitOrderBook.Settlement;

/// <summary>
/// Maps traders to ledger accounts. Every trader has a cash account (in
/// CashCurrency, minor units) and an asset account. The asset is modelled
/// as a 3-letter "currency" whose unit is one share, which the ledger's
/// double-entry rules handle like any other currency.
/// </summary>
public sealed record SettlementAccounts(
    long CashIssuer = 7_000_000,
    long AssetIssuer = 7_000_001,
    long CashAccountBase = 7_100_000,
    long AssetAccountBase = 7_200_000,
    string CashCurrency = "USD",
    string AssetCode = "ACM")
{
    public long Cash(long traderId) => CashAccountBase + traderId;

    public long Asset(long traderId) => AssetAccountBase + traderId;
}

public readonly record struct SettlementResult(long TradeId, TransferOutcome Cash, TransferOutcome Asset)
{
    public bool Succeeded => Cash.Succeeded && Asset.Succeeded;
}

/// <summary>
/// Settles each trade as two ledger transfers:
///   cash:  buyer's cash account  -> seller's cash account   (price x quantity)
///   asset: seller's asset account -> buyer's asset account  (quantity)
///
/// Each leg's idempotency key is derived from the run and the trade ID, so
/// settling the same trade again (after a crash, a timeout, or a duplicate
/// message) replays the original result instead of moving money twice.
/// </summary>
public sealed class TradeSettler(LedgerClient ledger, SettlementAccounts accounts, string runId)
{
    public static string CashKey(string runId, long tradeId) => $"lob-{runId}-trade-{tradeId}-cash";

    public static string AssetKey(string runId, long tradeId) => $"lob-{runId}-trade-{tradeId}-asset";

    public async Task<SettlementResult> SettleAsync(Trade trade, CancellationToken ct = default)
    {
        var cash = await ledger.TransferAsync(
            CashKey(runId, trade.TradeId),
            accounts.Cash(trade.BuyerId), accounts.Cash(trade.SellerId),
            checked(trade.Price * trade.Quantity), accounts.CashCurrency, ct);

        var asset = await ledger.TransferAsync(
            AssetKey(runId, trade.TradeId),
            accounts.Asset(trade.SellerId), accounts.Asset(trade.BuyerId),
            trade.Quantity, accounts.AssetCode, ct);

        return new SettlementResult(trade.TradeId, cash, asset);
    }

    /// <summary>
    /// Expected balance change per ledger account implied by a set of trades.
    /// Used to check the ledger against the engine after settlement.
    /// </summary>
    public static Dictionary<long, long> ExpectedDeltas(IEnumerable<Trade> trades, SettlementAccounts accounts)
    {
        var deltas = new Dictionary<long, long>();
        void Add(long account, long amount) =>
            deltas[account] = deltas.GetValueOrDefault(account) + amount;

        foreach (var t in trades)
        {
            long notional = checked(t.Price * t.Quantity);
            Add(accounts.Cash(t.BuyerId), -notional);
            Add(accounts.Cash(t.SellerId), notional);
            Add(accounts.Asset(t.SellerId), -t.Quantity);
            Add(accounts.Asset(t.BuyerId), t.Quantity);
        }
        return deltas;
    }
}
