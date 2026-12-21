using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Ctrack.Worker;

/// <summary>
/// Receipt photo retention: removes the photo of an applied scan after Receipts:KeepAppliedPhotosDays
/// (default 30; the receipt, its lines and the entry stay) and deletes scans never applied after
/// Receipts:KeepUnappliedScansDays (default 90). Runs at start and every 6 hours.
/// </summary>
public sealed class ReceiptRetention(NpgsqlDataSource data, IConfiguration config, ILogger<ReceiptRetention> log) : BackgroundService
{
    public int KeepAppliedPhotosDays => config.GetValue("Receipts:KeepAppliedPhotosDays", 30);
    public int KeepUnappliedScansDays => config.GetValue("Receipts:KeepUnappliedScansDays", 90);

    public async Task<(int PhotosPurged, int ScansDeleted)> RunOnceAsync(CancellationToken ct)
    {
        await using var cmd = data.CreateCommand("select photos_purged, scans_deleted from app.purge_receipt_scans(@a, @u)");
        cmd.Parameters.AddWithValue("a", KeepAppliedPhotosDays);
        cmd.Parameters.AddWithValue("u", KeepUnappliedScansDays);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return (r.GetInt32(0), r.GetInt32(1));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var (purged, deleted) = await RunOnceAsync(stoppingToken);
                if (purged + deleted > 0)
                    log.LogInformation("Receipt retention: {Purged} photos removed, {Deleted} old scans deleted", purged, deleted);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(ex, "Receipt retention failed");
            }
            await Task.Delay(TimeSpan.FromHours(6), stoppingToken);
        }
    }
}
