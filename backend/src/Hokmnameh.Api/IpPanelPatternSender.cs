using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Hokmnameh.Api;

public sealed record AdminDeliverySettings(string ApiKey, string FromNumber, string PatternCode,
    string CodeVariable, string AdminPhone);

// Provider adapter. Never send fixed demo codes through this service.
// All journal fields are locally classified or strictly bounded; raw provider
// text may echo secrets/phone/code and is deliberately never retained.
public sealed class IpPanelPatternSender(HttpClient client, IConfiguration config, SmsDeliveryJournal? journal = null)
{
    private static readonly Uri Endpoint = new("https://edge.ippanel.com/v1/api/send");
    private static readonly Regex Phone = new(@"\A\+[1-9][0-9]{7,14}\z", RegexOptions.CultureInvariant);
    private const int MaxResponseBytes = 16384;

    public Task SendAsync(string phone, string verificationCode, CancellationToken ct) =>
        SendCoreAsync("player", phone, verificationCode, config["Hokm:IpPanel:ApiKey"],
            config["Hokm:IpPanel:FromNumber"], config["Hokm:IpPanel:PatternCode"], config["Hokm:IpPanel:CodeVariable"], ct);

    public Task SendWithSettingsAsync(AdminDeliverySettings settings, string verificationCode, CancellationToken ct) =>
        SendCoreAsync("admin", settings.AdminPhone, verificationCode, settings.ApiKey, settings.FromNumber,
            settings.PatternCode, settings.CodeVariable, ct);

    public Task SendToAsync(AdminDeliverySettings settings, string phone, string verificationCode,
        CancellationToken ct) => SendCoreAsync("player", phone, verificationCode, settings.ApiKey,
            settings.FromNumber, settings.PatternCode, settings.CodeVariable, ct);

    // An authenticated operator may send ONLY to the saved administrator phone.
    // This is a transport test, not a login challenge, and creates no account.
    public Task SendTestAsync(AdminDeliverySettings settings, string verificationCode, CancellationToken ct) =>
        SendCoreAsync("test", settings.AdminPhone, verificationCode, settings.ApiKey, settings.FromNumber,
            settings.PatternCode, settings.CodeVariable, ct);

    private async Task SendCoreAsync(string purpose, string phone, string verificationCode, string? apiKey,
        string? sender, string? pattern, string? variable, CancellationToken ct)
    {
        int? httpStatus = null;
        string? providerCode = null;
        void Record(string outcome, long? outboxId = null) =>
            journal?.Record(new SmsDeliveryEntry(DateTimeOffset.UtcNow, purpose, outcome, httpStatus, providerCode, outboxId));
        InvalidOperationException Failed(string outcome)
        {
            Record(outcome);
            return new InvalidOperationException("IPPanel: " + outcome);
        }

        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(sender) ||
            string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(variable))
            throw Failed("settings_missing");
        if (apiKey.Length > 512 || apiKey.Contains('\r') || apiKey.Contains('\n') ||
            pattern.Length > 128 || !Phone.IsMatch(sender) || !Phone.IsMatch(phone) ||
            !Regex.IsMatch(verificationCode, @"\A[0-9]{6}\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(variable, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant))
            throw Failed("settings_or_input_invalid");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
            if (!request.Headers.TryAddWithoutValidation("Authorization", apiKey))
                throw Failed("settings_or_input_invalid");
            request.Content = JsonContent.Create(new
            {
                sending_type = "pattern", from_number = sender, code = pattern,
                recipients = new[] { phone },
                @params = new Dictionary<string, string> { [variable] = verificationCode }
            });
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            httpStatus = (int)response.StatusCode;
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[MaxResponseBytes + 1];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(count), deadline.Token);
                if (read == 0) break;
                count += read;
            }
            if (count > MaxResponseBytes) throw Failed("response_too_large");
            JsonDocument? json = null;
            try { if (count > 0) json = JsonDocument.Parse(buffer.AsMemory(0, count)); }
            catch (JsonException) { /* HTTP status remains useful even for non-JSON errors. */ }
            using (json)
            {
                JsonElement meta = default;
                if (json?.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("meta", out var candidate) && candidate.ValueKind == JsonValueKind.Object)
                {
                    meta = candidate;
                    if (meta.TryGetProperty("message_code", out var mc) && mc.ValueKind == JsonValueKind.String &&
                        mc.GetString() is string safeCode && Regex.IsMatch(safeCode, @"\A[0-9]{3}-[0-9]{1,4}\z"))
                        providerCode = safeCode;
                }
                if (!response.IsSuccessStatusCode)
                    throw Failed(httpStatus switch
                    {
                        401 or 403 => "provider_auth_rejected",
                        400 or 422 => "provider_request_rejected",
                        402 => "provider_credit_required",
                        429 => "provider_rate_limited",
                        >= 500 => "provider_unavailable",
                        _ => "provider_http_error"
                    });
                if (meta.ValueKind != JsonValueKind.Object || !meta.TryGetProperty("status", out var status))
                    throw Failed("invalid_provider_response");
                if (status.ValueKind == JsonValueKind.False) throw Failed("provider_rejected");
                if (status.ValueKind != JsonValueKind.True ||
                    !json!.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                    !data.TryGetProperty("message_outbox_ids", out var ids) || ids.ValueKind != JsonValueKind.Array ||
                    ids.GetArrayLength() != 1 || ids[0].ValueKind != JsonValueKind.Number ||
                    !ids[0].TryGetInt64(out var id) || id <= 0)
                    throw Failed("invalid_provider_response");
                Record("provider_accepted_not_delivered", id);
            }
        }
        catch (HttpRequestException e)
        {
            throw Failed(e.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "dns_failure",
                HttpRequestError.SecureConnectionError => "tls_failure",
                HttpRequestError.ConnectionError => "connection_failure",
                _ => "network_failure"
            });
        }
        catch (IOException) { throw Failed("network_failure"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Failed("provider_timeout"); }
        catch (OperationCanceledException) { Record("request_cancelled"); throw; }
    }
}
