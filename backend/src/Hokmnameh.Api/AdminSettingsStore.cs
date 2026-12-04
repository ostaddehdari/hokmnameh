using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Hokmnameh.Api;

public sealed record AdminSettings(bool HasApiKey, string FromNumber, string PatternCode,
    string CodeVariable, string AdminPhone);

public sealed class AdminSettingsStore(IConfiguration config)
{
    private readonly string _connectionString = config.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("PostgreSQL required");
    private readonly string _auditKey = config["Hokm:AuditKeyBase64"] ?? "";
    private byte[] Key()
    {
        byte[] audit;
        try { audit = Convert.FromBase64String(_auditKey); }
        catch (FormatException) { throw new InvalidOperationException("Audit key is invalid"); }
        if (audit.Length != 32) throw new InvalidOperationException("Audit key is invalid");
        return HMACSHA256.HashData(audit, Encoding.UTF8.GetBytes("hokm-admin-ip-panel-settings-v1"));
    }
    public async Task<AdminSettings> ReadAsync(CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "SELECT from_number,pattern_code,code_variable,admin_phone FROM admin_ip_panel_settings_v1 WHERE id=1", c);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new AdminSettings(true,reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3)) :
            new AdminSettings(false,"","","","");
    }
    public async Task<bool> SmsReadyAsync(CancellationToken ct)
    {
        var value = await ReadAsync(ct);
        return value.HasApiKey && !string.IsNullOrEmpty(value.AdminPhone);
    }
    public Task<AdminDeliverySettings?> DeliveryAsync(CancellationToken ct) => LoadProviderAsync(true, ct);

    // Player OTP can use the protected dashboard values or the operator's existing .env.
    // Never expose either source in a public response.
    public async Task<AdminDeliverySettings?> ProviderAsync(CancellationToken ct)
    {
        var stored = await LoadProviderAsync(false, ct);
        if (stored != null) return stored;
        var key = config["Hokm:IpPanel:ApiKey"];
        var from = config["Hokm:IpPanel:FromNumber"];
        var pattern = config["Hokm:IpPanel:PatternCode"];
        var variable = config["Hokm:IpPanel:CodeVariable"];
        return string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(from) ||
            string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(variable)
            ? null : new AdminDeliverySettings(key, from, pattern, variable, "");
    }

    private async Task<AdminDeliverySettings?> LoadProviderAsync(bool requireAdminPhone, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "SELECT api_key_cipher,api_key_nonce,from_number,pattern_code,code_variable,admin_phone FROM admin_ip_panel_settings_v1 WHERE id=1", c);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || (requireAdminPhone && string.IsNullOrEmpty(reader.GetString(5)))) return null;
        var cipher = reader.GetFieldValue<byte[]>(0);
        var nonce = reader.GetFieldValue<byte[]>(1);
        var length = cipher.Length - 16;
        if (length <= 0) throw new InvalidOperationException("Invalid encrypted settings");
        var plain = new byte[length];
        using (var aes = new AesGcm(Key(),16))
            aes.Decrypt(nonce,cipher.AsSpan(0,length),cipher.AsSpan(length,16),plain);
        var apiKey = Encoding.UTF8.GetString(plain);
        CryptographicOperations.ZeroMemory(plain);
        return new AdminDeliverySettings(apiKey,reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetString(5));
    }
    public async Task SaveAsync(string apiKey, string from, string pattern, string variable,
        string adminPhone, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(from) || from.Length > 32 ||
            string.IsNullOrWhiteSpace(pattern) || pattern.Length > 128 ||
            !Regex.IsMatch(variable, @"^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant) ||
            apiKey.Length > 512 ||
            (adminPhone.Length > 0 && !Regex.IsMatch(adminPhone, @"^\+[1-9][0-9]{7,14}$")))
            throw new ArgumentException("Invalid settings");
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        byte[]? cipher = null, nonce = null;
        if (string.IsNullOrEmpty(apiKey))
        {
            await using var read = new NpgsqlCommand(
                "SELECT api_key_cipher,api_key_nonce FROM admin_ip_panel_settings_v1 WHERE id=1 FOR UPDATE", c, tx);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) { cipher = reader.GetFieldValue<byte[]>(0); nonce = reader.GetFieldValue<byte[]>(1); }
        }
        else
        {
            nonce = RandomNumberGenerator.GetBytes(12);
            var plain = Encoding.UTF8.GetBytes(apiKey);
            cipher = new byte[plain.Length+16];
            using var aes = new AesGcm(Key(),16);
            aes.Encrypt(nonce,plain,cipher.AsSpan(0,plain.Length),cipher.AsSpan(plain.Length,16));
            CryptographicOperations.ZeroMemory(plain);
        }
        if (cipher == null || nonce == null) throw new ArgumentException("API key is required");
        await using var write = new NpgsqlCommand("""
            INSERT INTO admin_ip_panel_settings_v1(id,api_key_cipher,api_key_nonce,from_number,pattern_code,code_variable,admin_phone)
            VALUES (1,@cipher,@nonce,@from,@pattern,@variable,@phone)
            ON CONFLICT(id) DO UPDATE SET api_key_cipher=@cipher,api_key_nonce=@nonce,
              from_number=@from,pattern_code=@pattern,code_variable=@variable,admin_phone=@phone,updated_at=now()
            """, c, tx);
        write.Parameters.AddWithValue("cipher",cipher);write.Parameters.AddWithValue("nonce",nonce);
        write.Parameters.AddWithValue("from",from);write.Parameters.AddWithValue("pattern",pattern);
        write.Parameters.AddWithValue("variable",variable);
        write.Parameters.AddWithValue("phone",adminPhone);
        await write.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }
}
