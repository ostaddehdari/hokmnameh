using System.Net;
using System.Text;
using Hokmnameh.Api;
using Microsoft.Extensions.Configuration;

internal static class SmsProviderDiagnosticsSmoke
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            response(request, ct);
    }
    public static async Task RunAsync(Action<bool, string> assert)
    {
        const string secret = "ci-secret-not-real";
        const string code = "613821";
        const string phone = "+12025550123";
        var settings = new AdminDeliverySettings(secret, "+983000505", "test-pattern", "verify_code", phone);
        var configuration = new ConfigurationBuilder().Build();
        var journal = new SmsDeliveryJournal();
        async Task Check(HttpStatusCode http, string body, string outcome, string? expectedCode = null, long? id = null)
        {
            using var client = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(http)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            })));
            var sender = new IpPanelPatternSender(client, configuration, journal);
            bool failed = false;
            try { await sender.SendTestAsync(settings, code, CancellationToken.None); }
            catch (InvalidOperationException ex)
            {
                failed = true;
                assert(!ex.Message.Contains(secret) && !ex.Message.Contains(code) && !ex.Message.Contains(phone), "provider exception redacted");
            }
            var item = journal.Snapshot()[0];
            assert(failed == (id is null) && item.Outcome == outcome && item.HttpStatus == (int)http &&
                item.ProviderCode == expectedCode && item.OutboxId == id && item.Purpose == "test", "IPPanel classification " + outcome);
            var logged = System.Text.Json.JsonSerializer.Serialize(item);
            assert(!logged.Contains(secret) && !logged.Contains(code) && !logged.Contains(phone), "SMS history redacted");
        }
        await Check(HttpStatusCode.OK, """{"data":{"message_outbox_ids":[4321]},"meta":{"status":true,"message_code":"200-1"}}""",
            "provider_accepted_not_delivered", "200-1", 4321);
        await Check(HttpStatusCode.Unauthorized, """{"meta":{"status":false,"message_code":"400-1","message":"ci-secret-not-real 613821 +12025550123"}}""",
            "provider_auth_rejected", "400-1");
        await Check(HttpStatusCode.UnprocessableEntity, """{"meta":{"status":false,"message_code":"400-2"}}""",
            "provider_request_rejected", "400-2");
        await Check(HttpStatusCode.TooManyRequests, "not-json", "provider_rate_limited");
        await Check(HttpStatusCode.ServiceUnavailable, "", "provider_unavailable");
        await Check(HttpStatusCode.OK, """{"meta":{"status":false,"message_code":"400-2"}}""", "provider_rejected", "400-2");
        await Check(HttpStatusCode.OK, """{"meta":{"status":true}}""", "invalid_provider_response");
        await Check(HttpStatusCode.OK, "", "invalid_provider_response");
        await Check(HttpStatusCode.OK, "[]", "invalid_provider_response");
        await Check(HttpStatusCode.OK, new string('x', 16385), "response_too_large");
        await Check(HttpStatusCode.OK, """{"meta":{"status":false,"message_code":"ci-secret-not-real"}}""", "provider_rejected");
        using var network = new HttpClient(new Handler((_, _) =>
            throw new HttpRequestException(HttpRequestError.NameResolutionError, "secret remote body")));
        try { await new IpPanelPatternSender(network, configuration, journal).SendTestAsync(settings, code, CancellationToken.None); }
        catch (InvalidOperationException) { }
        assert(journal.Snapshot()[0].Outcome == "dns_failure", "IPPanel DNS failure classified");
        assert(journal.TryBeginTest() && !journal.TryBeginTest(), "admin test requires process-wide cooldown");
        for (int i = 0; i < 120; i++) journal.Record(new SmsDeliveryEntry(DateTimeOffset.UtcNow, "test", "fixture"));
        assert(journal.Snapshot().Length == 100, "operator history is bounded");
    }
}
