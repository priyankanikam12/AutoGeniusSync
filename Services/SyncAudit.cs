using System.Data;
using Microsoft.Data.SqlClient;

namespace AutoGeniusSync.Services;

// ─────────────────────────────────────────────────────────────
// DMS_SyncAuditLog — one row per ERP call (dealer + date range) and one summary row per table per run,
// plus one row per Cogxim JobReport push. Answers: which API, which dealer, which dates, how many rows
// the API returned, how many were saved, how long it took, and WHY a call failed / a date was skipped.
//
// Table is created by Data/Sql/06_SyncAuditLog.sql (not by the app). If the table is missing or the
// insert fails, the sync is NEVER affected — auditing just switches itself off for 10 minutes.
// ─────────────────────────────────────────────────────────────
public sealed class SyncAudit
{
    private readonly string? _cs;
    private readonly ILogger<SyncAudit> _logger;
    private readonly bool _enabled;
    private DateTime _disabledUntilUtc = DateTime.MinValue;

    private sealed record RunCtx(string RunType, string RunKey);
    private static readonly AsyncLocal<RunCtx?> _run = new();

    public SyncAudit(IConfiguration config, ILogger<SyncAudit> logger)
    {
        _cs = config.GetConnectionString("DefaultConnection");
        _logger = logger;
        _enabled = config.GetValue("Audit:Enabled", true);
        RetentionDays = Math.Max(7, config.GetValue("Audit:RetentionDays", 90));
    }

    // Called at the start of every sync run (flows to all awaited code of that run).
    public static string BeginRun(string runType, string? trigger = null)
    {
        var key = $"{DateTime.UtcNow.AddHours(5.5):yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        _run.Value = new RunCtx(Trim(runType + (string.IsNullOrEmpty(trigger) ? "" : ":" + trigger), 50)!, key);
        return key;
    }

    public static string CurrentRunType => _run.Value?.RunType ?? "Manual";
    public static string? CurrentRunKey => _run.Value?.RunKey;

    public Task LogAsync(string apiName, string? endpoint, string? dealerCode, DateOnly? from, DateOnly? to,
                         string status, int rowsFetched, int rowsSaved, long durationMs, string? error,
                         string? runType = null)
        => WriteAsync(runType ?? CurrentRunType, CurrentRunKey, apiName, endpoint, dealerCode, from, to,
                      status, rowsFetched, rowsSaved, durationMs, error);

    private async Task WriteAsync(string runType, string? runKey, string apiName, string? endpoint, string? dealerCode,
                                  DateOnly? from, DateOnly? to, string status, int fetched, int saved, long ms, string? error)
    {
        if (!_enabled || string.IsNullOrEmpty(_cs) || DateTime.UtcNow < _disabledUntilUtc) return;
        try
        {
            await using var conn = new SqlConnection(_cs);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(@"
INSERT INTO dbo.DMS_SyncAuditLog
 (RunType, RunKey, ApiName, Endpoint, DealerCode, FromDate, ToDate, Status, RowsFetched, RowsSaved, DurationMs, ErrorMessage, CreatedAt)
VALUES (@rt, @rk, @api, @ep, @dc, @f, @t, @st, @rf, @rs, @ms, @err, SYSUTCDATETIME());", conn) { CommandTimeout = 30 };
            cmd.Parameters.Add("@rt", SqlDbType.NVarChar, 50).Value = (object?)Trim(runType, 50) ?? DBNull.Value;
            cmd.Parameters.Add("@rk", SqlDbType.NVarChar, 40).Value = (object?)Trim(runKey, 40) ?? DBNull.Value;
            cmd.Parameters.Add("@api", SqlDbType.NVarChar, 50).Value = Trim(apiName, 50) ?? "";
            cmd.Parameters.Add("@ep", SqlDbType.NVarChar, 20).Value = (object?)Trim(endpoint, 20) ?? DBNull.Value;
            cmd.Parameters.Add("@dc", SqlDbType.NVarChar, 50).Value = (object?)Trim(dealerCode, 50) ?? DBNull.Value;
            cmd.Parameters.Add("@f", SqlDbType.Date).Value = from.HasValue ? from.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
            cmd.Parameters.Add("@t", SqlDbType.Date).Value = to.HasValue ? to.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
            cmd.Parameters.Add("@st", SqlDbType.NVarChar, 30).Value = Trim(status, 30) ?? "";
            cmd.Parameters.Add("@rf", SqlDbType.Int).Value = fetched;
            cmd.Parameters.Add("@rs", SqlDbType.Int).Value = saved;
            cmd.Parameters.Add("@ms", SqlDbType.Int).Value = (int)Math.Min(int.MaxValue, Math.Max(0, ms));
            cmd.Parameters.Add("@err", SqlDbType.NVarChar, 2000).Value = (object?)Trim(error, 2000) ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            _disabledUntilUtc = DateTime.UtcNow.AddMinutes(10);
            _logger.LogWarning("Audit log write failed (auditing paused 10 min; sync not affected). Run Data/Sql/06_SyncAuditLog.sql if the table is missing. {msg}", ex.Message);
        }
    }

    // Retention: delete audit rows older than Audit:RetentionDays (default 90). Never throws.
    public async Task CleanupAsync()
    {
        if (!_enabled || string.IsNullOrEmpty(_cs)) return;
        try
        {
            await using var conn = new SqlConnection(_cs);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(
                "DELETE TOP (50000) FROM dbo.DMS_SyncAuditLog WHERE CreatedAt < DATEADD(DAY, -@d, SYSUTCDATETIME());", conn) { CommandTimeout = 120 };
            cmd.Parameters.Add("@d", SqlDbType.Int).Value = RetentionDays;
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex) { _logger.LogDebug("Audit cleanup skipped: {msg}", ex.Message); }
    }

    public int RetentionDays { get; }

    // GET api/admin/reload/audit
    public async Task<List<Dictionary<string, object?>>> QueryAsync(string? api, string? status, string? dealer,
        DateOnly? date, string? runKey, int top, CancellationToken ct)
    {
        var rows = new List<Dictionary<string, object?>>();
        if (string.IsNullOrEmpty(_cs)) return rows;
        await using var conn = new SqlConnection(_cs);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(@"
SELECT TOP (@top) Id, RunType, RunKey, ApiName, Endpoint, DealerCode, FromDate, ToDate, Status,
       RowsFetched, RowsSaved, DurationMs, ErrorMessage, DATEADD(MINUTE, 330, CreatedAt) AS CreatedAtIst
FROM dbo.DMS_SyncAuditLog
WHERE (@api IS NULL OR ApiName = @api)
  AND (@st IS NULL OR Status = @st)
  AND (@dc IS NULL OR DealerCode = @dc)
  AND (@rk IS NULL OR RunKey = @rk)
  AND (@d IS NULL OR (@d BETWEEN FromDate AND ToDate))
ORDER BY Id DESC;", conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@top", SqlDbType.Int).Value = Math.Clamp(top, 1, 5000);
        cmd.Parameters.Add("@api", SqlDbType.NVarChar, 50).Value = (object?)api ?? DBNull.Value;
        cmd.Parameters.Add("@st", SqlDbType.NVarChar, 30).Value = (object?)status ?? DBNull.Value;
        cmd.Parameters.Add("@dc", SqlDbType.NVarChar, 50).Value = (object?)dealer ?? DBNull.Value;
        cmd.Parameters.Add("@rk", SqlDbType.NVarChar, 40).Value = (object?)runKey ?? DBNull.Value;
        cmd.Parameters.Add("@d", SqlDbType.Date).Value = date.HasValue ? date.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>();
            for (int i = 0; i < rd.FieldCount; i++) row[rd.GetName(i)] = rd.IsDBNull(i) ? null : rd.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    private static string? Trim(string? s, int max) => s == null ? null : (s.Length <= max ? s : s[..max]);
}
