using System.Net;
using System.Text;
using System.Text.Json;
using LimitOrderBook.Settlement;

namespace LimitOrderBook.Tests;

/// <summary>Scripted HTTP responses; records every request it receives.</summary>
internal sealed class FakeLedger(params Func<HttpRequestMessage, HttpResponseMessage>[] script) : HttpMessageHandler
{
    private int _calls;

    public List<(string Path, string? Key, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        string? key = request.Headers.TryGetValues("Idempotency-Key", out var v) ? v.Single() : null;
        Requests.Add((request.RequestUri!.AbsolutePath, key, body));
        var step = script[Math.Min(_calls++, script.Length - 1)];
        return step(request);
    }

    public static HttpResponseMessage Status(HttpStatusCode code, string json = "{}", bool replayed = false)
    {
        var resp = new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (replayed)
        {
            resp.Headers.Add("Idempotent-Replayed", "true");
        }
        return resp;
    }
}

public class SettlementTests
{
    private static readonly LedgerClient.RetryPolicy Fast = new(MaxAttempts: 4, BaseDelay: TimeSpan.FromMilliseconds(1));

    private static LedgerClient Client(FakeLedger fake) =>
        new(new HttpClient(fake) { BaseAddress = new Uri("http://ledger.test") }, Fast);

    private static readonly Trade SampleTrade =
        new(TradeId: 42, Price: 10_050, Quantity: 3, BuyOrderId: 1, SellOrderId: 2, BuyerId: 5, SellerId: 9, Side.Buy);

    [Fact]
    public async Task SettlesTradeAsCashAndAssetLegs()
    {
        var fake = new FakeLedger(_ => FakeLedger.Status(HttpStatusCode.Created));
        var accounts = new SettlementAccounts();
        var result = await new TradeSettler(Client(fake), accounts, "run1").SettleAsync(SampleTrade);

        Assert.True(result.Succeeded);
        Assert.Equal(2, fake.Requests.Count);

        var cash = JsonDocument.Parse(fake.Requests[0].Body).RootElement;
        Assert.Equal("lob-run1-trade-42-cash", fake.Requests[0].Key);
        Assert.Equal(accounts.Cash(5), cash.GetProperty("from_account").GetInt64());
        Assert.Equal(accounts.Cash(9), cash.GetProperty("to_account").GetInt64());
        Assert.Equal(30_150, cash.GetProperty("amount").GetInt64());
        Assert.Equal("USD", cash.GetProperty("currency").GetString());

        var asset = JsonDocument.Parse(fake.Requests[1].Body).RootElement;
        Assert.Equal("lob-run1-trade-42-asset", fake.Requests[1].Key);
        Assert.Equal(accounts.Asset(9), asset.GetProperty("from_account").GetInt64());
        Assert.Equal(accounts.Asset(5), asset.GetProperty("to_account").GetInt64());
        Assert.Equal(3, asset.GetProperty("amount").GetInt64());
        Assert.Equal("ACM", asset.GetProperty("currency").GetString());
    }

    [Fact]
    public async Task RetriesUnavailableAndNetworkErrorsWithTheSameKey()
    {
        var fake = new FakeLedger(
            _ => FakeLedger.Status(HttpStatusCode.ServiceUnavailable),
            _ => throw new HttpRequestException("connection reset"),
            _ => FakeLedger.Status(HttpStatusCode.Created, replayed: true));

        var outcome = await Client(fake).TransferAsync("k-1", 1, 2, 100, "USD");

        Assert.Equal(TransferStatus.Replayed, outcome.Status);
        Assert.Equal(3, fake.Requests.Count);
        Assert.All(fake.Requests, r => Assert.Equal("k-1", r.Key));
        Assert.Single(fake.Requests.Select(r => r.Body).Distinct());
    }

    [Fact]
    public async Task BusinessRejectionIsFinalAndNotRetried()
    {
        var fake = new FakeLedger(_ => FakeLedger.Status(HttpStatusCode.UnprocessableEntity,
            """{"error":"insufficient_funds","message":"insufficient funds"}"""));

        var outcome = await Client(fake).TransferAsync("k-2", 1, 2, 100, "USD");

        Assert.Equal(new TransferOutcome(TransferStatus.Rejected, 422, "insufficient_funds"), outcome);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task GivesUpAfterMaxAttempts()
    {
        var fake = new FakeLedger(_ => FakeLedger.Status(HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<HttpRequestException>(() => Client(fake).TransferAsync("k-3", 1, 2, 100, "USD"));
        Assert.Equal(Fast.MaxAttempts, fake.Requests.Count);
    }

    [Fact]
    public void ExpectedDeltasBalanceToZeroPerCurrency()
    {
        var accounts = new SettlementAccounts();
        var trades = new[]
        {
            SampleTrade,
            SampleTrade with { TradeId = 43, BuyerId = 9, SellerId = 5, Price = 9_900, Quantity = 10 },
        };
        var deltas = TradeSettler.ExpectedDeltas(trades, accounts);

        Assert.Equal(-30_150 + 99_000, deltas[accounts.Cash(5)]);
        Assert.Equal(30_150 - 99_000, deltas[accounts.Cash(9)]);
        Assert.Equal(3 - 10, deltas[accounts.Asset(5)]);
        Assert.Equal(-3 + 10, deltas[accounts.Asset(9)]);
        Assert.Equal(0, deltas.Values.Sum());
    }
}
