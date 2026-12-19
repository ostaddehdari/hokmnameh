using System.Globalization;
using System.Text.Json;
using Npgsql;
using Microsoft.Extensions.Configuration;

namespace Hokmnameh.Api;

// Local operator CLI, aggregate-only. Existing operational credential and
// process access controls apply. No schema writes or public route.
internal static class RoyalOperationalHealthReader
{
    internal static async Task<int> RunAsync(string[] args, IConfiguration config)
    {
        if (args is not ["--royal-health", var first, var last] ||
            !DateOnly.TryParseExact(first, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !DateOnly.TryParseExact(last, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            end > DateOnly.FromDateTime(DateTime.UtcNow) || !new RoyalHealthWindow(start, end).Valid)
        {
            Console.Error.WriteLine("Usage: --royal-health YYYY-MM-DD YYYY-MM-DD (closed UTC days; maximum 31 days)");
            return 2;
        }

        string? configured = config.GetConnectionString("Postgres");
        if (string.IsNullOrWhiteSpace(configured))
        {
            Console.Error.WriteLine("Royal health database is not configured.");
            return 2;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            var window = new RoyalHealthWindow(start, end);
            var report = await RoyalHealthReadStore.ReadAsync(configured, window, deadline.Token);
            if (report is null)
            {
                Console.Error.WriteLine("Royal health report is unavailable for this window. Select a shorter window.");
                return 3;
            }
            Console.WriteLine(JsonSerializer.Serialize(report,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            return 0;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or ArgumentException or
            OperationCanceledException or InvalidOperationException)
        {
            Console.Error.WriteLine("Royal health report is unavailable.");
            return 3;
        }
    }

}
