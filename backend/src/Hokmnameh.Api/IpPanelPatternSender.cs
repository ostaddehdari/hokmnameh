using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Hokmnameh.Api;

public sealed record AdminDeliverySettings(string ApiKey, string FromNumber, string PatternCode,
    string CodeVariable, string AdminPhone);

// Provider adapter. Never send fixed demo codes through this service.
public sealed class IpPanelPatternSender(HttpClient client, IConfiguration config)
{
    private static readonly Uri Endpoint = new("https://edge.ippanel.com/v1/api/send");

    public async Task SendAsync(string phone, string verificationCode, CancellationToken ct)
    {
        var apiKey = config["Hokm:IpPanel:ApiKey"];
        var sender = config["Hokm:IpPanel:FromNumber"];
        var pattern = config["Hokm:IpPanel:PatternCode"];
        var variable = config["Hokm:IpPanel:CodeVariable"];
        await SendAsync(phone, verificationCode, apiKey, sender, pattern, variable, ct);
    }

    public Task SendWithSettingsAsync(AdminDeliverySettings settings, string verificationCode, CancellationToken ct) =>
        SendAsync(settings.AdminPhone, verificationCode, settings.ApiKey, settings.FromNumber,
            settings.PatternCode, settings.CodeVariable, ct);

    public Task SendToAsync(AdminDeliverySettings settings, string phone, string verificationCode,
        CancellationToken ct) => SendAsync(phone, verificationCode, settings.ApiKey,
            settings.FromNumber, settings.PatternCode, settings.CodeVariable, ct);

    private async Task SendAsync(string phone, string verificationCode, string? apiKey,
        string? sender, string? pattern, string? variable, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(sender) ||
            string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(variable))
            throw new InvalidOperationException("IPPanel pattern settings are incomplete");
        if (!Regex.IsMatch(phone, @"^\+[1-9][0-9]{7,14}$", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(verificationCode, @"^[0-9]{6}$", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(variable, @"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant))
            throw new ArgumentException("Invalid IPPanel pattern input");

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.TryAddWithoutValidation("Authorization", apiKey);
        request.Content = JsonContent.Create(new
        {
            sending_type = "pattern", from_number = sender, code = pattern,
            recipients = new[] { phone },
            @params = new Dictionary<string, string> { [variable] = verificationCode }
        });
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("IPPanel pattern delivery failed");
        var body = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body)) return;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("meta", out var meta) &&
                meta.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.False)
                throw new InvalidOperationException("IPPanel pattern delivery rejected");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("IPPanel returned an invalid response");
        }
    }
}
