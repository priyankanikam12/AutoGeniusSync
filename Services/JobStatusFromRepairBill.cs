using System.Data;
using AutoGeniusSync.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AutoGeniusSync.Services;

// ─────────────────────────────────────────────────────────────
// DMS_JobReport.JobStatus from DMS_RepairBill.
// Cogxim does not always push the job card again when it is billed, so old job cards stay "Open".
// A Repair Bill (invoice) means the job is finished: its job card is set to JobReport:ClosedStatus
// (default "Closed") and JobEndDate = the bill's InvoiceDate.
//
// Which job card belongs to a bill:
//   Tier 1  bill uniqueKey or uniqueId = Cogxim job-card id (JobReport.CogximUniqueKey = id + DealerCode)
//           AND the same chassis (ids alone are NOT safe: different documents can share an id),
//           job date not after the invoice date
//   Tier 2  no Tier-1 match: same DealerCode + ChassisNo, the LATEST job card dated on/before the invoice date,
//           at most JobReport:BillToJobMaxDays (default 90) days before it
// Only job cards whose status is empty or in JobReport:OpenStatuses (default ["Open"]) are changed.
// Every change is appended to the job card's Action log (STATUS_FROM_REPAIRBILL, previous status, bill id).
// Runs: live after each Repair Bill push and each Job Report push (only those chassis), and on demand for
// all history: POST api/jobreport/status-from-repairbills (dryRun first).
// ─────────────────────────────────────────────────────────────
public static class JobStatusFromRepairBill
{
    public sealed record Result(int Updated, int Tier1, int Tier2, List<Dictionary<string, object?>> Rows, string? Error);

    public static bool Enabled(IConfiguration c) => c.GetValue("JobReport:CloseFromRepairBill", true);
    public static string ClosedStatus(IConfiguration c) => c["JobReport:ClosedStatus"] ?? "Closed";
    // every value that means "finished" (Cogxim sends "Close" / "Completed"; we write ClosedStatus)
    public static string[] ClosedStatuses(IConfiguration c) =>
        (c.GetSection("JobReport:ClosedStatuses").Get<string[]>() ?? new[] { "Closed", "Close", "Completed" })
        .Append(ClosedStatus(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    public static string[] OpenStatuses(IConfiguration c) =>
        c.GetSection("JobReport:OpenStatuses").Get<string[]>() is { Length: > 0 } s ? s : new[] { "Open" };

    public static async Task<Result> ApplyAsync(AppDbContext db, IConfiguration cfg, ILogger log,
        IEnumerable<string?>? chassis, DateOnly? from, DateOnly? to, bool dryRun, CancellationToken ct, int previewRows = 500)
    {
        if (!Enabled(cfg)) return new Result(0, 0, 0, new(), "disabled (JobReport:CloseFromRepairBill = false)");
        var chs = chassis?.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim().ToUpperInvariant()).Distinct().ToList();
        if (chs != null && chs.Count == 0) return new Result(0, 0, 0, new(), null);

        var cte = @"
;WITH bills AS (
    SELECT rb.Id AS BillId, UPPER(LTRIM(RTRIM(rb.DealerCode))) AS Dc, UPPER(LTRIM(RTRIM(rb.ChassisNo))) AS Ch,
           CAST(rb.InvoiceDate AS date) AS InvDate, rb.UniqueKey AS BillKey, rb.UniqueId AS BillId2
    FROM dbo.DMS_RepairBill rb
    WHERE rb.InvoiceDate IS NOT NULL AND rb.DealerCode IS NOT NULL AND LTRIM(RTRIM(rb.DealerCode)) <> ''
      AND (@from IS NULL OR CAST(rb.InvoiceDate AS date) >= @from)
      AND (@to   IS NULL OR CAST(rb.InvoiceDate AS date) <= @to)
      AND (@chs  IS NULL OR UPPER(LTRIM(RTRIM(rb.ChassisNo))) IN (SELECT UPPER(LTRIM(RTRIM([value]))) FROM OPENJSON(@chs)))
),
k AS (   -- Tier 1: a bill id (uniqueKey or uniqueId) = Cogxim job-card id AND the SAME chassis.
         -- The chassis check is required: ids of different Cogxim documents can be equal
         -- (e.g. CUS0288 bill uniqueId 23862 ≠ job card 23862 — different vehicle).
    SELECT DISTINCT b.BillId, jr.Id AS JrId, b.InvDate, 1 AS Tier
    FROM bills b
    JOIN dbo.DMS_JobReport jr
      ON jr.CogximUniqueKey IN (CONCAT(b.BillKey, b.Dc), CONCAT(b.BillId2, b.Dc))
     AND b.Ch IS NOT NULL AND b.Ch <> '' AND UPPER(LTRIM(RTRIM(jr.ChassisNo))) = b.Ch
     AND (jr.JobDate IS NULL OR jr.JobDate <= b.InvDate)
),
c AS (   -- Tier 2: same dealer + chassis, latest job card on/before the invoice date
    SELECT b.BillId, jr.Id AS JrId, b.InvDate, 2 AS Tier,
           ROW_NUMBER() OVER (PARTITION BY b.BillId ORDER BY jr.JobDate DESC, jr.Id DESC) AS rn
    FROM bills b
    JOIN dbo.DMS_JobReport jr
      ON UPPER(LTRIM(RTRIM(jr.DealerCode))) = b.Dc
     AND UPPER(LTRIM(RTRIM(jr.ChassisNo))) = b.Ch
     AND jr.JobDate <= b.InvDate
     AND jr.JobDate >= DATEADD(DAY, -@maxDays, b.InvDate)
     AND jr.CogximUniqueKey IS NULL      -- a job card WITH a Cogxim id is closed only by its own bill (Tier 1)
    WHERE b.Ch IS NOT NULL AND b.Ch <> ''
      AND NOT EXISTS (SELECT 1 FROM k WHERE k.BillId = b.BillId)
),
m AS (
    SELECT BillId, JrId, InvDate, Tier FROM k
    UNION ALL
    SELECT BillId, JrId, InvDate, Tier FROM c WHERE rn = 1
),
t AS (   -- one row per job card (earliest bill after the job = the job's invoice)
    SELECT JrId, MIN(InvDate) AS InvDate, MIN(Tier) AS Tier, MIN(BillId) AS BillId FROM m GROUP BY JrId
)";
        var openFilter = "(jr.JobStatus IS NULL OR LTRIM(RTRIM(jr.JobStatus)) = '' OR LTRIM(RTRIM(jr.JobStatus)) IN (SELECT LTRIM(RTRIM([value])) FROM OPENJSON(@open)))";

        var sql = dryRun
            ? cte + $@"
SELECT TOP (@top) jr.Id AS JobReportId, jr.DealerCode, jr.JobNo, jr.JobDate, jr.ChassisNo, jr.JobStatus AS CurrentStatus,
       jr.JobEndDate AS CurrentJobEndDate, t.InvDate AS InvoiceDate, t.Tier, t.BillId AS RepairBillId,
       COUNT(*) OVER () AS TotalToUpdate, SUM(CASE WHEN t.Tier = 1 THEN 1 ELSE 0 END) OVER () AS Tier1,
       SUM(CASE WHEN t.Tier = 2 THEN 1 ELSE 0 END) OVER () AS Tier2
FROM t JOIN dbo.DMS_JobReport jr ON jr.Id = t.JrId
WHERE {openFilter}
ORDER BY jr.JobDate DESC, jr.Id DESC;"
            : cte + $@"
UPDATE jr SET
    JobStatus  = @closed,
    JobEndDate = t.InvDate,
    UpdatedAt  = SYSUTCDATETIME(),
    Action = CASE
        WHEN jr.Action IS NULL OR LTRIM(RTRIM(jr.Action)) = '' OR ISJSON(jr.Action) = 0 OR LEFT(LTRIM(jr.Action), 1) <> '['
            THEN N'[' + e.Entry + N']'
        ELSE JSON_MODIFY(jr.Action, 'append $', JSON_QUERY(e.Entry)) END
OUTPUT t.Tier
FROM dbo.DMS_JobReport jr
JOIN t ON t.JrId = jr.Id
CROSS APPLY (SELECT CONCAT(N'{{""action"":""STATUS_FROM_REPAIRBILL"",""at"":""', CONVERT(varchar(33), SYSUTCDATETIME(), 126), N'Z"",""payload"":{{""repairBillId"":',
       t.BillId, N',""invoiceDate"":""', CONVERT(char(10), t.InvDate, 23), N'"",""matchTier"":', t.Tier,
       N',""previousStatus"":', CASE WHEN jr.JobStatus IS NULL THEN N'null' ELSE N'""' + STRING_ESCAPE(jr.JobStatus, 'json') + N'""' END,
       N',""previousJobEndDate"":', CASE WHEN jr.JobEndDate IS NULL THEN N'null' ELSE N'""' + CONVERT(char(10), jr.JobEndDate, 23) + N'""' END,
       N'}}}}') AS Entry) e
WHERE {openFilter};";

        var conn = (SqlConnection)db.Database.GetDbConnection();
        var opened = false;
        try
        {
            if (conn.State != ConnectionState.Open) { await conn.OpenAsync(ct); opened = true; }
            await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = chs == null ? 1800 : 60 };
            var tx = db.Database.CurrentTransaction?.GetDbTransaction() as SqlTransaction;
            if (tx != null) cmd.Transaction = tx;
            cmd.Parameters.Add("@from", SqlDbType.Date).Value = from.HasValue ? from.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
            cmd.Parameters.Add("@to", SqlDbType.Date).Value = to.HasValue ? to.Value.ToDateTime(TimeOnly.MinValue) : DBNull.Value;
            cmd.Parameters.Add("@chs", SqlDbType.NVarChar, -1).Value = chs == null ? DBNull.Value : System.Text.Json.JsonSerializer.Serialize(chs);
            cmd.Parameters.Add("@open", SqlDbType.NVarChar, -1).Value = System.Text.Json.JsonSerializer.Serialize(OpenStatuses(cfg));
            cmd.Parameters.Add("@closed", SqlDbType.NVarChar, 50).Value = ClosedStatus(cfg);
            cmd.Parameters.Add("@maxDays", SqlDbType.Int).Value = Math.Max(1, cfg.GetValue("JobReport:BillToJobMaxDays", 90));
            cmd.Parameters.Add("@top", SqlDbType.Int).Value = Math.Clamp(previewRows, 1, 5000);

            var rows = new List<Dictionary<string, object?>>();
            int total = 0, t1 = 0, t2 = 0;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                if (dryRun)
                {
                    var row = new Dictionary<string, object?>();
                    for (int i = 0; i < rd.FieldCount; i++) row[rd.GetName(i)] = rd.IsDBNull(i) ? null : rd.GetValue(i);
                    total = Convert.ToInt32(row["TotalToUpdate"]); t1 = Convert.ToInt32(row["Tier1"]); t2 = Convert.ToInt32(row["Tier2"]);
                    row.Remove("TotalToUpdate"); row.Remove("Tier1"); row.Remove("Tier2");
                    rows.Add(row);
                }
                else
                {
                    total++;
                    if (rd.GetInt32(0) == 1) t1++; else t2++;
                }
            }
            if (!dryRun && total > 0)
                log.LogInformation("JobReport: {n} job card(s) set to '{st}' from Repair Bill invoice date (tier1 {t1}, tier2 {t2}).",
                    total, ClosedStatus(cfg), t1, t2);
            return new Result(total, t1, t2, rows, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("JobReport status from Repair Bill skipped: {msg}", ex.Message);
            return new Result(0, 0, 0, new(), ex.Message);
        }
        finally
        {
            if (opened) await conn.CloseAsync();
        }
    }
}
