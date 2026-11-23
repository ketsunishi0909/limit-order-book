using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LimitOrderBook.Settlement;

public enum TransferStatus { Created, Replayed, Rejected }

/// <summary>
/// Final answer for one transfer. Rejected carries the ledger's error code,
/// such as "insufficient_funds".
/// </summary>
public readonly record struct TransferOutcome(TransferStatus Status, int HttpStatus, string? ErrorCode)
{
    public bool Succeeded => Status is TransferStatus.Created or TransferStatus.Replayed;
}

/// <summary>
/// Client for the fault-tolerant payments ledger
/// (github.com/ketsunishi0909/fault-tolerant-payments-ledger).
///
/// The ledger runs each Idempotency-Key at most once and replays the original
/// reply for retries. So this client retries anything that did not produce a
/// final answer (a network error, a timeout, or a 503) with the same key; a
/// retry can never move money twice.
/// </summary>
public sealed class LedgerClient(HttpClient http, LedgerClient.RetryPolicy? retry = null)
{
    public sealed record RetryPolicy(int MaxAttempts = 6, TimeSpan? BaseDelay = null)
    {
        public TimeSpan Delay(int attempt) =>
            TimeSpan.FromTicks((BaseDelay ?? TimeSpan.FromMilliseconds(50)).Ticks << Math.Min(attempt, 10));
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly RetryPolicy _retry = retry ?? new RetryPolicy();

    private sealed record TransferBody(long FromAccount, long ToAccount, long Amount, string Currency);
    private sealed record AccountBody(long Id, string Currency, bool OverdraftAllowed);
    private sealed record AccountView(long Id, string Currency, long Balance);
    private sealed record ErrorView(string? Error, string? Message);

    /// <summary>Creates the account, or does nothing if it already exists.</summary>
    public async Task EnsureAccountAsync(long id, string currency, bool overdraftAllowed, CancellationToken ct = default)
    {
        using var resp = await http.PostAsJsonAsync("/accounts", new AccountBody(id, currency, overdraftAllowed), Json, ct);
        if (resp.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.Conflict))
        {
            throw new HttpRequestException($"create account {id}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync(ct)}");
        }
    }

    public async Task<long> GetBalanceAsync(long id, CancellationToken ct = default)
    {
        var account = await http.GetFromJsonAsync<AccountView>($"/accounts/{id}", Json, ct)
            ?? throw new HttpRequestException($"account {id}: empty response");
        return account.Balance;
    }

    /// <summary>
    /// Moves amount from one account to another exactly once for key,
    /// retrying with the same key until the ledger gives a final answer.
    /// </summary>
    public async Task<TransferOutcome> TransferAsync(string key, long from, long to, long amount, string currency,
        CancellationToken ct = default)
    {
        var body = new TransferBody(from, to, amount, currency);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/transfers")
                {
                    Content = JsonContent.Create(body, options: Json),
                };
                req.Headers.Add("Idempotency-Key", key);
                using var resp = await http.SendAsync(req, ct);

                if (resp.StatusCode == HttpStatusCode.Created)
                {
                    bool replayed = resp.Headers.TryGetValues("Idempotent-Replayed", out var v) && v.Contains("true");
                    return new TransferOutcome(replayed ? TransferStatus.Replayed : TransferStatus.Created, 201, null);
                }
                if (resp.StatusCode != HttpStatusCode.ServiceUnavailable)
                {
                    // A business rejection (or bad request) is the key's final answer.
                    var error = await ReadErrorAsync(resp, ct);
                    return new TransferOutcome(TransferStatus.Rejected, (int)resp.StatusCode, error);
                }
                // 503: nothing was recorded; retry with the same key.
            }
            catch (HttpRequestException) when (attempt + 1 < _retry.MaxAttempts)
            {
                // Connection failed or dropped. The transfer may or may not have
                // committed; the retry's reply will tell us which.
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested && attempt + 1 < _retry.MaxAttempts)
            {
                // HttpClient timeout: same ambiguity, same answer.
            }

            if (attempt + 1 >= _retry.MaxAttempts)
            {
                throw new HttpRequestException($"transfer {key}: no final answer after {_retry.MaxAttempts} attempts");
            }
            await Task.Delay(_retry.Delay(attempt), ct);
        }
    }

    private static async Task<string?> ReadErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var error = await resp.Content.ReadFromJsonAsync<ErrorView>(Json, ct);
            return error?.Error;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
