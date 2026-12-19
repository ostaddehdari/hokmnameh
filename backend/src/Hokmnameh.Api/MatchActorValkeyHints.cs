using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Hokmnameh.Api;

// An optional low-volume ephemeral channel. PostgreSQL validates every hint
// and exclusively owns the authoritative fence, roster and event sequence.
internal sealed class MatchActorValkeyHints(string host, int port, bool tls, string? username,
    string? password, string keyPrefix)
{
    private const string QueueScript = """
        redis.call('LPUSH', KEYS[1], ARGV[1])
        redis.call('LTRIM', KEYS[1], 0, 127)
        return redis.call('PEXPIRE', KEYS[1], 20000)
        """;

    internal static MatchActorValkeyHints? Configure(IConfiguration configuration)
    {
        var scope = configuration.GetSection("Hokm:MatchActors:Valkey");
        if (!scope.GetValue<bool>("Enabled")) return null;
        string hostname = scope["Host"] ?? "";
        int port = scope.GetValue<int?>("Port") ?? 6379;
        string keyspace = scope["Namespace"] ?? "";
        string? username = scope["Username"];
        string? password = scope["Password"];
        if (Uri.CheckHostName(hostname) == UriHostNameType.Unknown || port is < 1 or > 65535 ||
            keyspace.Length is < 2 or > 40 ||
            !keyspace.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') ||
            username?.Length > 100 || password?.Length > 512 ||
            (!string.IsNullOrWhiteSpace(username) && string.IsNullOrWhiteSpace(password)))
            throw new InvalidOperationException("Match actor Valkey hint configuration is invalid.");
        return new(hostname, port, scope.GetValue<bool?>("Tls") ?? true, username, password,
            "hkm:" + keyspace + ":actors:v1:");
    }

    internal Task<Guid?> PollAsync(Guid worker, CancellationToken ct) => ExchangeAsync(async (stream, limit) =>
    {
        await SendAsync(stream, ["SET", keyPrefix + "worker:" + worker.ToString("D"), "present", "PX", "10000"], limit);
        var hint = await SendAsync(stream, ["LPOP", keyPrefix + "wake"], limit);
        return Guid.TryParseExact(hint, "D", out var match) && match != Guid.Empty ? match : null;
    }, ct);

    internal async Task HintAsync(Guid matchId, CancellationToken ct)
    {
        if (matchId == Guid.Empty) return;
        await ExchangeAsync(async (stream, limit) =>
        {
            await SendAsync(stream, ["EVAL", QueueScript, "1", keyPrefix + "wake", matchId.ToString("D")], limit);
            return null;
        }, ct);
    }

    private async Task<Guid?> ExchangeAsync(Func<Stream, CancellationToken, Task<Guid?>> exchange, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMilliseconds(350));
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, limit.Token);
            await using var network = tcp.GetStream();
            if (!tls) return await AuthenticatedAsync(network, exchange, limit.Token);
            await using var secured = new SslStream(network, leaveInnerStreamOpen: true);
            await secured.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, limit.Token);
            return await AuthenticatedAsync(secured, exchange, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (SocketException) { return null; }
        catch (IOException) { return null; }
        catch (AuthenticationException) { return null; }
    }

    private async Task<Guid?> AuthenticatedAsync(Stream stream, Func<Stream, CancellationToken, Task<Guid?>> exchange,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(password))
        {
            string? status = await SendAsync(stream, string.IsNullOrEmpty(username)
                ? ["AUTH", password] : ["AUTH", username, password], ct);
            if (status != "OK") return null;
        }
        return await exchange(stream, ct);
    }

    private static async Task<string?> SendAsync(Stream stream, string[] elements, CancellationToken ct)
    {
        using var payload = new MemoryStream();
        try
        {
            WriteAscii(payload, "*" + Id(elements.Length) + "\r\n");
            foreach (string value in elements)
            {
                byte[] field = Encoding.UTF8.GetBytes(value);
                try
                {
                    WriteAscii(payload, "$" + Id(field.Length) + "\r\n");
                    payload.Write(field);
                    WriteAscii(payload, "\r\n");
                }
                finally { CryptographicOperations.ZeroMemory(field); }
            }
            await stream.WriteAsync(payload.GetBuffer().AsMemory(0, checked((int)payload.Length)), ct);
            await stream.FlushAsync(ct);
        }
        finally { CryptographicOperations.ZeroMemory(payload.GetBuffer()); }

        string header = await ReadHeaderAsync(stream, ct);
        if (header.Length < 1) throw new IOException("Invalid Valkey reply.");
        if (header[0] is '+' or ':') return header[1..];
        if (header == "$-1") return null;
        if (header[0] != '$' || !int.TryParse(header.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture,
                out int length) || length is < 0 or > 128)
            throw new IOException("Invalid Valkey reply.");
        var body = new byte[length + 2];
        await stream.ReadExactlyAsync(body, ct);
        if (body[^2] != '\r' || body[^1] != '\n') throw new IOException("Invalid Valkey reply.");
        return Encoding.ASCII.GetString(body, 0, length);
    }

    private static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[128];
        for (int i = 0; i < header.Length; i++)
        {
            await stream.ReadExactlyAsync(header.AsMemory(i, 1), ct);
            if (header[i] != '\n') continue;
            if (i == 0 || header[i - 1] != '\r') throw new IOException("Invalid Valkey reply.");
            return Encoding.ASCII.GetString(header, 0, i - 1);
        }
        throw new IOException("Invalid Valkey reply.");
    }

    private static void WriteAscii(Stream stream, string value) => stream.Write(Encoding.ASCII.GetBytes(value));
    private static string Id(int value) => value.ToString(CultureInfo.InvariantCulture);
}
