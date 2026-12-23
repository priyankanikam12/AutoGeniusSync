using AutoGeniusSync.Data;
using AutoGeniusSync.DTOs;
using AutoGeniusSync.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using AutoGeniusSync.Helpers;

namespace AutoGeniusSync.Controllers;

[ApiController]
[Route("api/jobreport")]
public class JobReportController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ILogger<JobReportController> _logger;
    private readonly IConfiguration _config;

    public JobReportController(AppDbContext db, ILogger<JobReportController> logger, IConfiguration config)
    {
        _db = db;
        _logger = logger;
        _config = config;
    }

    // The doc you've already handed Shadowfax (page 15/17, section 8) shows
    // "X-API-Key: sfx-bgauss-2024-xK9mP3nQ7rL2vW8t" on every curl example, but
    // nothing in this controller actually checked it — meaning that key did
    // nothing and every endpoint here was wide open. Wired it up for real now,
    // against appsettings "ApiKeys:Shadowfax". Add to appsettings.json:
    //   "ApiKeys": { "Shadowfax": "sfx-bgauss-2024-xK9mP3nQ7rL2vW8t", ... }
    private bool IsValidApiKey(string? apiKey)
    {
        var expected = _config["ApiKeys:Shadowfax"];
        return !string.IsNullOrEmpty(expected) && string.Equals(apiKey, expected, StringComparison.Ordinal);
    }

    // Cogxim's id as sent, trimmed; blank → null. Our own computed key (if a caller echoes it back) is not stored.
    private static string? CleanCogximKey(string? v)
    {
        var t = v?.Trim();
        return string.IsNullOrEmpty(t) || t.Length > 50 ? null : t;
    }

    // Stored value = Cogxim uniqueKey + DealerCode, e.g. 675675 + CUS0967 → "675675CUS0967"
    // (Cogxim's uniqueKey alone is not unique across dealers). Not doubled if already suffixed; null if > 50 chars.
    private static string? CogximKey(string? rawKey, string? dealerCode)
    {
        var k = CleanCogximKey(rawKey);
        if (k == null) return null;
        var dc = dealerCode?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(dc) || k.EndsWith(dc, StringComparison.OrdinalIgnoreCase)) return k;
        var combined = k + dc;
        return combined.Length > 50 ? null : combined;
    }

    private static string BuildKey(string? dealerCode, string? jobNo, DateOnly? jobDate, string? chassisNo)
        => $"{dealerCode?.Trim().ToUpperInvariant()}{jobNo?.Trim().ToUpperInvariant()}{jobDate?.ToString("yyyy-MM-dd")}{chassisNo?.Trim().ToUpperInvariant()}";

    private static DateOnly? ParseDate(string? val)
    {
        if (string.IsNullOrWhiteSpace(val)) return null;
        var formats = new[] { "dd-MM-yyyy", "M/d/yyyy", "MM/dd/yyyy", "yyyy-MM-dd" };
        foreach (var fmt in formats)
        {
            if (DateTime.TryParseExact(val.Trim(), fmt,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var d))
                return DateOnly.FromDateTime(d);
        }
        if (DateTime.TryParse(val, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d2))
            return DateOnly.FromDateTime(d2);
        return null;
    }

    // ── Builds the child Complaints rows for a record, from whichever shape the caller sent ──
    // Prefers the new "Complaints" array; falls back to the legacy single
    // CustomerVoice/ComplaintCode pair so older callers keep working.
    private static List<DmsJobReportComplaint> BuildComplaints(
        List<ComplaintDto>? complaints, string? legacyCustomerVoice, string? legacyComplaintCode)
    {
        var list = new List<DmsJobReportComplaint>();

        if (complaints is { Count: > 0 })
        {
            foreach (var c in complaints)
            {
                if (string.IsNullOrWhiteSpace(c.CustomerVoice) && string.IsNullOrWhiteSpace(c.ComplaintCode))
                    continue;

                list.Add(new DmsJobReportComplaint
                {
                    CustomerVoice = c.CustomerVoice,
                    ComplaintCode = c.ComplaintCode,
                    CreatedAt = DateTime.UtcNow
                });
            }
        }
        else if (!string.IsNullOrWhiteSpace(legacyCustomerVoice) || !string.IsNullOrWhiteSpace(legacyComplaintCode))
        {
            list.Add(new DmsJobReportComplaint
            {
                CustomerVoice = legacyCustomerVoice,
                ComplaintCode = legacyComplaintCode,
                CreatedAt = DateTime.UtcNow
            });
        }

        return list;
    }

    // ── Server-maintained audit trail (the "Action" column) ──
    // Appends one {action, at, payload} entry to whatever JSON array is already
    // stored in Action, and returns the updated array as a string. Never
    // overwrites history: the first insert starts the array, every later
    // update/patch/upsert grows it. Clients never send or see this field on
    // input — it's populated automatically here.
    // Rows per database round-trip / transaction for the bulk and CSV endpoints. Keeps memory flat no
    // matter how large the pushed payload is (the old code loaded and tracked every row at once).
    private const int BatchSize = 500;

    // The Action audit column used to grow by one full payload on EVERY push, without limit — a job card
    // pushed daily carried hundreds of KB of JSON that was loaded again on every upsert (memory + IO).
    // Only the newest JobReport:MaxActionLogEntries entries (default 50) are kept now.
    private int MaxActionLogEntries => Math.Max(1, _config.GetValue("JobReport:MaxActionLogEntries", 50));

    private string AppendActionLog(string? existingLog, string actionType, object? payload)
    {
        var json = AppendActionLogCore(existingLog, actionType, payload);
        var max = MaxActionLogEntries;
        if (System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonArray arr && arr.Count > max)
        {
            while (arr.Count > max) arr.RemoveAt(0);
            json = arr.ToJsonString();
        }
        return json;
    }

    // True when the incoming record carries exactly what is stored already (header fields + complaints) —
    // then the row is NOT updated and no audit entry is added.
    // "Same as stored?" — a field Cogxim did NOT send (null) counts as unchanged (it never wipes stored data,
    // see ApplyJobReport); an empty string "" is a real value (clears the field).
    private static bool SameContent(DmsJobReport row, DmsJobReport incoming)
    {
        static bool Eq(string? a, string? b) => b == null || string.Equals(a?.Trim() ?? "", b.Trim(), StringComparison.Ordinal);
        static bool EqD(DateOnly? a, DateOnly? b) => b == null || a == b;
        if (!(Eq(row.DealerName, incoming.DealerName) && Eq(row.DealerCode, incoming.DealerCode) && Eq(row.DealerLocation, incoming.DealerLocation)
              && Eq(row.City, incoming.City) && Eq(row.State, incoming.State) && Eq(row.JobNo, incoming.JobNo) && EqD(row.JobDate, incoming.JobDate)
              && Eq(row.JobType, incoming.JobType) && Eq(row.ServiceHead, incoming.ServiceHead) && Eq(row.ServiceType, incoming.ServiceType)
              && Eq(row.Kms, incoming.Kms) && Eq(row.CustomerName, incoming.CustomerName) && Eq(row.MobileNo, incoming.MobileNo)
              && Eq(row.ChassisNo, incoming.ChassisNo) && Eq(row.RegNo, incoming.RegNo) && Eq(row.EngineNo, incoming.EngineNo)
              && Eq(row.ItemName, incoming.ItemName)
              && Eq(row.Observation, incoming.Observation) && Eq(row.SupervisorComment, incoming.SupervisorComment) && Eq(row.JobStatus, incoming.JobStatus)
              && Eq(row.BatteryNo, incoming.BatteryNo) && Eq(row.BrandName, incoming.BrandName) && Eq(row.ChargerNo, incoming.ChargerNo)
              && EqD(row.SaleDate, incoming.SaleDate) && Eq(row.Supervisor, incoming.Supervisor) && Eq(row.Technician, incoming.Technician)
              && EqD(row.JobEndDate, incoming.JobEndDate) && Eq(row.CreatedThrough, incoming.CreatedThrough)
              && Eq(row.VehicleType, incoming.VehicleType) && Eq(row.CogximUniqueKey, incoming.CogximUniqueKey)))
            return false;

        if (incoming.Complaints.Count == 0) return true;            // complaints not sent → stored ones kept
        if (row.Complaints.Count != incoming.Complaints.Count) return false;
        var a = row.Complaints.OrderBy(c => c.Id).ToList();
        for (int i = 0; i < a.Count; i++)
            if (!Eq(a[i].CustomerVoice, incoming.Complaints[i].CustomerVoice ?? "") || !Eq(a[i].ComplaintCode, incoming.Complaints[i].ComplaintCode ?? ""))
                return false;
        return true;
    }

    private static string AppendActionLogCore(string? existingLog, string actionType, object? payload)
    {
        System.Text.Json.Nodes.JsonArray array;

        if (!string.IsNullOrWhiteSpace(existingLog))
        {
            try
            {
                array = System.Text.Json.Nodes.JsonNode.Parse(existingLog) as System.Text.Json.Nodes.JsonArray
                        ?? new System.Text.Json.Nodes.JsonArray();
            }
            catch
            {
                // corrupted or pre-existing non-array content — don't lose the row over it,
                // just start a fresh log rather than throwing.
                array = new System.Text.Json.Nodes.JsonArray();
            }
        }
        else
        {
            array = new System.Text.Json.Nodes.JsonArray();
        }

        var entry = new System.Text.Json.Nodes.JsonObject
        {
            ["action"]  = actionType,
            ["at"]      = DateTime.UtcNow.ToString("O"),
            ["payload"] = payload == null ? null : System.Text.Json.JsonSerializer.SerializeToNode(payload)
        };

        array.Add(entry);
        return array.ToJsonString();
    }

    // Used for the CSV upload paths, where the "payload" worth logging is the
    // mapped row's own fields rather than the raw split columns.
    private static object CsvPayloadSnapshot(DmsJobReport r) => new
    {
        r.DealerName, r.DealerCode, r.DealerLocation, r.City, r.State, r.JobNo, r.JobDate, r.JobType,
        r.ServiceHead, r.ServiceType, r.Kms, r.CustomerName, r.MobileNo, r.ChassisNo, r.RegNo, r.EngineNo,
        r.ItemName, r.CustomerVoice, r.ComplaintCode, r.Observation, r.SupervisorComment, r.JobStatus,
        r.BatteryNo, r.BrandName, r.ChargerNo, r.SaleDate, r.Supervisor, r.Technician, r.JobEndDate, r.CreatedThrough
    };

    private static DmsJobReport MapRow(string[] cols)
    {
        string? Get(int i) => i < cols.Length ? cols[i].Trim() : null;

        var dealerCode = Get(1);
        var jobNo      = Get(5);
        var jobDate    = ParseDate(Get(6));
        var chassisNo  = Get(13);
        var customerVoice = Get(17);
        var complaintCode = Get(18);

        var entity = new DmsJobReport
        {
            DealerName        = Get(0),
            DealerCode        = dealerCode,
            DealerLocation    = Get(2),
            City              = Get(3),
            State             = Get(4),
            JobNo             = jobNo,
            JobDate           = jobDate,
            JobType           = Get(7),
            ServiceHead       = Get(8),
            ServiceType       = Get(9),
            Kms               = Get(10),
            CustomerName      = Get(11),
            MobileNo          = Get(12),
            ChassisNo         = chassisNo,
            RegNo             = Get(14),
            EngineNo          = Get(15),
            ItemName          = Get(16),
            CustomerVoice     = customerVoice,
            ComplaintCode     = complaintCode,
            Observation       = Get(19),
            SupervisorComment = Get(20),
            JobStatus         = Get(21),
            BatteryNo         = Get(22),
            BrandName         = Get(23),
            ChargerNo         = Get(24),
            SaleDate          = ParseDate(Get(25)),
            Supervisor        = Get(26),
            Technician        = Get(27),
            JobEndDate        = ParseDate(Get(28)),
            CreatedThrough    = Get(29),
            UniqueKey         = BuildKey(dealerCode, jobNo, jobDate, chassisNo),
            CreatedAt         = DateTime.UtcNow,
            UpdatedAt         = DateTime.UtcNow
        };

        // CSV rows only ever carry one complaint — mirror it into the child table too,
        // so GetAll/GetById responses look the same regardless of ingestion path.
        entity.Complaints = BuildComplaints(null, customerVoice, complaintCode);

        return entity;
    }

    // ═══════════════════════════════════════════════════════
    // FILE UPLOAD ENDPOINTS — still one complaint per CSV row
    // ═══════════════════════════════════════════════════════

    [HttpPost("upload")]
    public async Task<IActionResult> Upload([FromHeader(Name = "X-API-Key")] string? apiKey, IFormFile file)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });

        if (file == null || file.Length == 0)
            return BadRequest(new { error = "No file uploaded." });

        int inserted = 0, skippedAsExisting = 0, skippedOnError = 0;
        var errors = new List<string>();

        using var reader = new StreamReader(file.OpenReadStream());
        var headerLine = await reader.ReadLineAsync();
        var delimiter = headerLine != null && headerLine.Contains('\t') ? '\t' : ',';

        var rows = new List<DmsJobReport>();
        int lineNo = 1;

        while (!reader.EndOfStream)
        {
            lineNo++;
            var line = await reader.ReadLineAsync();
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                var cols = line.Split(delimiter);
                var row = MapRow(cols);
                if (string.IsNullOrEmpty(row.UniqueKey) || row.UniqueKey.Length < 4)
                {
                    skippedOnError++;
                    continue;
                }
                rows.Add(row);
            }
            catch (Exception ex)
            {
                skippedOnError++;
                errors.Add($"Line {lineNo}: {ex.Message}");
            }
        }

        var dedupedRows = rows
            .GroupBy(r => r.UniqueKey)
            .Select(g => g.Last())
            .ToList();

        rows.Clear();

        foreach (var chunk in dedupedRows.Chunk(BatchSize))
        {
            var chunkKeys = chunk.Select(r => r.UniqueKey!).ToList();
            var existingKeys = (await _db.DmsJobReports.AsNoTracking()
                .Where(x => x.UniqueKey != null && chunkKeys.Contains(x.UniqueKey))
                .Select(x => x.UniqueKey!)
                .ToListAsync()).ToHashSet();

            foreach (var row in chunk)
            {
                if (existingKeys.Contains(row.UniqueKey!))
                {
                    skippedAsExisting++;
                    continue;
                }

                row.Action = AppendActionLog(null, "CSV_INSERT", CsvPayloadSnapshot(row));

                _db.DmsJobReports.Add(row);
                inserted++;
                existingKeys.Add(row.UniqueKey!);
            }

            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();
        }

        _logger.LogInformation(
            "JobReport upload (insert-only): {ins} inserted, {skip} skipped (already exist), {err} error(s)",
            inserted, skippedAsExisting, skippedOnError);

        return Ok(new
        {
            Inserted = inserted,
            SkippedAsExisting = skippedAsExisting,
            SkippedOnError = skippedOnError,
            Errors = errors.Take(20)
        });
    }

    [HttpPut("upload")]
    public async Task<IActionResult> UpsertUpload([FromHeader(Name = "X-API-Key")] string? apiKey, IFormFile file)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });

        if (file == null || file.Length == 0)
            return BadRequest(new { error = "No file uploaded." });

        int inserted = 0, updated = 0, skippedOnError = 0;
        var errors = new List<string>();

        using var reader = new StreamReader(file.OpenReadStream());
        var headerLine = await reader.ReadLineAsync();
        var delimiter = headerLine != null && headerLine.Contains('\t') ? '\t' : ',';

        var rows = new List<DmsJobReport>();
        int lineNo = 1;

        while (!reader.EndOfStream)
        {
            lineNo++;
            var line = await reader.ReadLineAsync();
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                var cols = line.Split(delimiter);
                var row = MapRow(cols);
                if (string.IsNullOrEmpty(row.UniqueKey) || row.UniqueKey.Length < 4)
                {
                    skippedOnError++;
                    continue;
                }
                rows.Add(row);
            }
            catch (Exception ex)
            {
                skippedOnError++;
                errors.Add($"Line {lineNo}: {ex.Message}");
            }
        }

        var dedupedRows = rows
            .GroupBy(r => r.UniqueKey)
            .Select(g => g.Last())
            .ToList();

        rows.Clear();
        int unchanged = 0;

        foreach (var chunk in dedupedRows.Chunk(BatchSize))
        {
            var chunkKeys = chunk.Select(r => r.UniqueKey!).ToList();
            var existingRows = await _db.DmsJobReports
                .Include(x => x.Complaints)
                .AsSplitQuery()
                .Where(x => x.UniqueKey != null && chunkKeys.Contains(x.UniqueKey))
                .ToListAsync();
            var existingLookup = existingRows
                .Where(x => x.UniqueKey != null)
                .GroupBy(x => x.UniqueKey!)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (var row in chunk)
            {
                try
                {
                    if (existingLookup.TryGetValue(row.UniqueKey!, out var existing))
                    {
                        if (SameContent(existing, row)) { unchanged++; continue; }

                        existing.DealerName        = row.DealerName;
                        existing.DealerLocation    = row.DealerLocation;
                        existing.City              = row.City;
                        existing.State             = row.State;
                        existing.JobType           = row.JobType;
                        existing.ServiceHead       = row.ServiceHead;
                        existing.ServiceType       = row.ServiceType;
                        existing.Kms               = row.Kms;
                        existing.CustomerName      = row.CustomerName;
                        existing.MobileNo          = row.MobileNo;
                        existing.RegNo             = row.RegNo;
                        existing.EngineNo          = row.EngineNo;
                        existing.ItemName          = row.ItemName;
                        existing.CustomerVoice     = row.CustomerVoice;
                        existing.ComplaintCode     = row.ComplaintCode;
                        existing.Observation       = row.Observation;
                        existing.SupervisorComment = row.SupervisorComment;
                        existing.JobStatus         = row.JobStatus;
                        existing.BatteryNo         = row.BatteryNo;
                        existing.BrandName         = row.BrandName;
                        existing.ChargerNo         = row.ChargerNo;
                        existing.SaleDate          = row.SaleDate;
                        existing.Supervisor        = row.Supervisor;
                        existing.Technician        = row.Technician;
                        existing.JobEndDate        = row.JobEndDate;
                        existing.CreatedThrough    = row.CreatedThrough;
                        existing.UpdatedAt         = DateTime.UtcNow;

                        // Replace complaints wholesale (CSV row still carries only one).
                        existing.Complaints.Clear();
                        foreach (var c in row.Complaints) existing.Complaints.Add(c);

                        existing.Action = AppendActionLog(existing.Action, "CSV_UPDATE", CsvPayloadSnapshot(row));

                        updated++;
                    }
                    else
                    {
                        row.Action = AppendActionLog(null, "CSV_INSERT", CsvPayloadSnapshot(row));
                        _db.DmsJobReports.Add(row);
                        inserted++;
                    }
                }
                catch (Exception ex)
                {
                    skippedOnError++;
                    _logger.LogWarning("Upsert skip job {no}: {msg}", row.JobNo, ex.Message);
                }
            }

            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();
        }

        _logger.LogInformation(
            "JobReport upload (upsert): {ins} inserted, {upd} updated, {unc} unchanged, {err} error(s)",
            inserted, updated, unchanged, skippedOnError);

        return Ok(new
        {
            Inserted = inserted,
            Updated = updated,
            Unchanged = unchanged,
            SkippedOnError = skippedOnError,
            Errors = errors.Take(20)
        });
    }

    // ═══════════════════════════════════════════════════════
    // STANDARD CRUD — single-record JSON API
    // ═══════════════════════════════════════════════════════

    // GET api/jobreport?fromDate=2026-09-01&toDate=2026-09-17&dealerCode=...&chassisNo=...&cogximUniqueKey=127318&page=1&pageSize=100
    //
    // fromDate/toDate filter on JobDate (inclusive on both ends) — this is what
    // "fetch it live with a date range" means once Cogzim's bulk push has synced
    // data in: you don't call their POST endpoint to read anything back (POST/PUT
    // on /api/jobreport/bulk only ever accepts writes) — you call THIS GET
    // endpoint against your own now-populated table. See the reply below for a
    // ready-to-run example.
    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromHeader(Name = "X-API-Key")] string? apiKey,
        [FromQuery] string? dealerCode = null,
        [FromQuery] string? chassisNo = null,
        [FromQuery] DateOnly? fromDate = null,
        [FromQuery] string? cogximUniqueKey = null,
        [FromQuery] DateOnly? toDate = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 100)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });

        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 1000) pageSize = 100;

        var q = _db.DmsJobReports.AsNoTracking().Include(x => x.Complaints).AsSplitQuery().AsQueryable();

        if (!string.IsNullOrEmpty(dealerCode))
            q = q.Where(x => x.DealerCode == dealerCode);

        if (!string.IsNullOrEmpty(chassisNo))
            q = q.Where(x => x.ChassisNo == chassisNo);

        if (!string.IsNullOrEmpty(cogximUniqueKey))
        {
            var ck = cogximUniqueKey.Trim();   // accepts "675675CUS0967" or plain Cogxim key "675675"
            q = q.Where(x => x.CogximUniqueKey == ck || x.CogximUniqueKey == ck + x.DealerCode);
        }

        if (fromDate.HasValue)
            q = q.Where(x => x.JobDate >= fromDate.Value);

        if (toDate.HasValue)
            q = q.Where(x => x.JobDate <= toDate.Value);

        var total = await q.CountAsync();
        var records = await q
            .OrderByDescending(x => x.JobDate)
            .ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return Ok(new { Total = total, Page = page, PageSize = pageSize, Records = records });
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetById([FromHeader(Name = "X-API-Key")] string? apiKey, int id)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });

        var row = await _db.DmsJobReports.AsNoTracking().Include(x => x.Complaints).FirstOrDefaultAsync(x => x.Id == id);
        return row == null ? NotFound(new { error = $"JobReport with Id {id} not found." }) : Ok(row);
    }

    // POST /api/jobreport — CREATE. Body has NO Id field — the client
    // never sends one, since Id is generated by the database.
    [HttpPost]
    public async Task<IActionResult> Create([FromHeader(Name = "X-API-Key")] string? apiKey, [FromBody] JobReportInput input)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });

        if (input == null)
            return BadRequest(new { error = "Request body is required." });

        var uniqueKey = BuildKey(input.DealerCode, input.JobNo, input.JobDate, input.ChassisNo);

        if (string.IsNullOrEmpty(uniqueKey) || uniqueKey.Length < 4)
            return BadRequest(new { error = "DealerCode, JobNo, JobDate, and ChassisNo are required to create a record." });

        var existing = await _db.DmsJobReports.AsNoTracking().Select(x => new { x.Id, x.UniqueKey })
                                               .FirstOrDefaultAsync(x => x.UniqueKey == uniqueKey);
        if (existing != null)
            return Conflict(new { error = "A record with this DealerCode+JobNo+JobDate+ChassisNo already exists.", ExistingId = existing.Id });
        var newCk = CogximKey(CleanCogximKey(input.CogximUniqueKey) ?? CleanCogximKey(input.UniqueKey), input.DealerCode);
        if (newCk != null)
        {
            var dup = await _db.DmsJobReports.AsNoTracking().Where(x => x.CogximUniqueKey == newCk).Select(x => (int?)x.Id).FirstOrDefaultAsync();
            if (dup != null)
            {
                _logger.LogWarning("JobReport create: duplicate Cogxim job card {ck} (row {id}) — not inserted", newCk, dup);
                return Conflict(new { error = "DUPLICATE: this Cogxim job card (CogximUniqueKey) already exists — not inserted. Use PUT to update.",
                                      CogximUniqueKey = newCk, ExistingId = dup });
            }
        }

        var complaints = BuildComplaints(input.Complaints, input.CustomerVoice, input.ComplaintCode);

        var entity = new DmsJobReport
        {
            DealerName        = input.DealerName,
            DealerCode        = input.DealerCode,
            DealerLocation    = input.DealerLocation,
            City              = input.City,
            State             = input.State,
            JobNo             = input.JobNo,
            JobDate           = input.JobDate,
            JobType           = input.JobType,
            ServiceHead       = input.ServiceHead,
            ServiceType       = input.ServiceType,
            Kms               = input.Kms,
            CustomerName      = input.CustomerName,
            MobileNo          = input.MobileNo,
            ChassisNo         = input.ChassisNo,
            RegNo             = input.RegNo,
            EngineNo          = input.EngineNo,
            ItemName          = input.ItemName,
            // Legacy flat columns mirror the first complaint, for old readers.
            CustomerVoice     = complaints.Count > 0 ? complaints[0].CustomerVoice : input.CustomerVoice,
            ComplaintCode     = complaints.Count > 0 ? complaints[0].ComplaintCode : input.ComplaintCode,
            Observation       = input.Observation,
            SupervisorComment = input.SupervisorComment,
            JobStatus         = input.JobStatus,
            BatteryNo         = input.BatteryNo,
            BrandName         = input.BrandName,
            ChargerNo         = input.ChargerNo,
            VehicleType       = input.VehicleType,
            SaleDate          = input.SaleDate,
            Supervisor        = input.Supervisor,
            Technician        = input.Technician,
            JobEndDate        = input.JobEndDate,
            CreatedThrough    = input.CreatedThrough,
            UniqueKey         = uniqueKey,
            CogximUniqueKey   = CogximKey(CleanCogximKey(input.CogximUniqueKey) ?? CleanCogximKey(input.UniqueKey), input.DealerCode),
            CreatedAt         = DateTime.UtcNow,
            UpdatedAt         = DateTime.UtcNow,
            Complaints        = complaints
            // Id is NOT set — the database generates it on insert.
        };

        entity.Action = AppendActionLog(null, "CREATE", input);

        _db.DmsJobReports.Add(entity);

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // DB-level unique index on UniqueKey caught a race: someone else inserted
            // the same DealerCode+JobNo+JobDate+ChassisNo between our check above and this save.
            _logger.LogWarning("JobReport create conflict (unique index) for key {key}", uniqueKey);
            return Conflict(new { error = "A record with this DealerCode+JobNo+JobDate+ChassisNo already exists.", UniqueKey = uniqueKey });
        }

        _logger.LogInformation("JobReport created: Id {id}, Job {jn}", entity.Id, entity.JobNo);

        return CreatedAtAction(nameof(GetById), new { id = entity.Id }, entity);
    }

    // PUT /api/jobreport/{id} — full update. Id comes from the ROUTE,
    // never from the body — the body has no Id field to send.
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update([FromHeader(Name = "X-API-Key")] string? apiKey, int id, [FromBody] JobReportInput input)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });

        if (input == null)
            return BadRequest(new { error = "Request body is required." });

        var existing = await _db.DmsJobReports.Include(x => x.Complaints).FirstOrDefaultAsync(x => x.Id == id);
        if (existing == null)
            return NotFound(new { error = $"JobReport with Id {id} not found." });

        existing.DealerName        = input.DealerName;
        existing.DealerCode        = input.DealerCode;
        existing.DealerLocation    = input.DealerLocation;
        existing.City              = input.City;
        existing.State             = input.State;
        existing.JobNo             = input.JobNo;
        existing.JobDate           = input.JobDate;
        existing.JobType           = input.JobType;
        existing.ServiceHead       = input.ServiceHead;
        existing.ServiceType       = input.ServiceType;
        existing.Kms               = input.Kms;
        existing.CustomerName      = input.CustomerName;
        existing.MobileNo          = input.MobileNo;
        existing.ChassisNo         = input.ChassisNo;
        existing.RegNo             = input.RegNo;
        existing.EngineNo          = input.EngineNo;
        existing.ItemName          = input.ItemName;
        existing.Observation       = input.Observation;
        existing.SupervisorComment = input.SupervisorComment;
        existing.JobStatus         = input.JobStatus;
        existing.BatteryNo         = input.BatteryNo;
        existing.BrandName         = input.BrandName;
        existing.ChargerNo         = input.ChargerNo;
        if (input.VehicleType != null) existing.VehicleType = input.VehicleType;
        existing.SaleDate          = input.SaleDate;
        existing.Supervisor        = input.Supervisor;
        existing.Technician        = input.Technician;
        existing.JobEndDate        = input.JobEndDate;
        existing.CreatedThrough    = input.CreatedThrough;
        existing.UniqueKey         = BuildKey(input.DealerCode, input.JobNo, input.JobDate, input.ChassisNo);
        var cogximKey = CogximKey(CleanCogximKey(input.CogximUniqueKey) ?? CleanCogximKey(input.UniqueKey), input.DealerCode);
        if (cogximKey != null) existing.CogximUniqueKey = cogximKey;
        existing.UpdatedAt         = DateTime.UtcNow;

        // Replace complaints wholesale with whatever this PUT sent.
        var complaints = BuildComplaints(input.Complaints, input.CustomerVoice, input.ComplaintCode);
        existing.Complaints.Clear();
        foreach (var c in complaints) existing.Complaints.Add(c);
        existing.CustomerVoice = complaints.Count > 0 ? complaints[0].CustomerVoice : input.CustomerVoice;
        existing.ComplaintCode = complaints.Count > 0 ? complaints[0].ComplaintCode : input.ComplaintCode;

        existing.Action = AppendActionLog(existing.Action, "UPDATE", input);

        await _db.SaveChangesAsync();

        _logger.LogInformation("JobReport updated: Id {id}, Job {jn}", id, existing.JobNo);

        return Ok(existing);
    }

    private static readonly string[] PatchFields =
    {
        "DealerName","DealerCode","DealerLocation","City","State","JobNo","JobDate","JobType","ServiceHead","ServiceType",
        "Kms","CustomerName","MobileNo","ChassisNo","RegNo","EngineNo","ItemName","CustomerVoice","ComplaintCode","Observation",
        "SupervisorComment","JobStatus","BatteryNo","BrandName","ChargerNo","VehicleType","SaleDate","Supervisor","Technician",
        "JobEndDate","CreatedThrough","CogximUniqueKey"
    };

    // PATCH /api/jobreport/{id} — partial update.
    // NOTE: this dictionary-based endpoint still only edits header fields, not
    // the Complaints list. If you need to add/remove a single complaint from an
    // existing job card without resending the whole record, that should be a
    // dedicated endpoint (e.g. POST/DELETE /api/jobreport/{id}/complaints) —
    // happy to add that if you want it; flagging it rather than guessing at the shape.
    [HttpPatch("{id:int}")]
    public async Task<IActionResult> PartialUpdate([FromHeader(Name = "X-API-Key")] string? apiKey, int id, [FromBody] Dictionary<string, object?> updates)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });

        var existing = await _db.DmsJobReports.FirstOrDefaultAsync(x => x.Id == id);
        if (existing == null)
            return NotFound(new { error = $"JobReport with Id {id} not found." });

        foreach (var kvp in updates)
        {
            // JSON dates arrive as DateTime (Newtonsoft) — format them invariantly, never by server culture.
            var value = kvp.Value switch
            {
                null => null,
                DateTime dt => dt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                DateTimeOffset dto => dto.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                Newtonsoft.Json.Linq.JValue jv when jv.Value is DateTime jdt => jdt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                _ => Convert.ToString(kvp.Value, System.Globalization.CultureInfo.InvariantCulture)
            };
            // Field names are matched case-insensitively ("jobStatus" = "JobStatus").
            var field = PatchFields.FirstOrDefault(f => string.Equals(f, kvp.Key, StringComparison.OrdinalIgnoreCase)) ?? kvp.Key;
            switch (field)
            {
                case "DealerName":        existing.DealerName = value; break;
                case "DealerCode":        existing.DealerCode = value; break;
                case "DealerLocation":    existing.DealerLocation = value; break;
                case "City":              existing.City = value; break;
                case "State":             existing.State = value; break;
                case "JobNo":             existing.JobNo = value; break;
                case "JobDate":           existing.JobDate = ParseDate(value); break;
                case "JobType":           existing.JobType = value; break;
                case "ServiceHead":       existing.ServiceHead = value; break;
                case "ServiceType":       existing.ServiceType = value; break;
                case "Kms":               existing.Kms = value; break;
                case "CustomerName":      existing.CustomerName = value; break;
                case "MobileNo":          existing.MobileNo = value; break;
                case "ChassisNo":         existing.ChassisNo = value; break;
                case "RegNo":             existing.RegNo = value; break;
                case "EngineNo":          existing.EngineNo = value; break;
                case "ItemName":          existing.ItemName = value; break;
                case "CustomerVoice":     existing.CustomerVoice = value; break;
                case "ComplaintCode":     existing.ComplaintCode = value; break;
                case "Observation":       existing.Observation = value; break;
                case "SupervisorComment": existing.SupervisorComment = value; break;
                case "JobStatus":         existing.JobStatus = value; break;
                case "BatteryNo":         existing.BatteryNo = value; break;
                case "BrandName":         existing.BrandName = value; break;
                case "ChargerNo":         existing.ChargerNo = value; break;
                case "VehicleType":       existing.VehicleType = value; break;
                case "SaleDate":          existing.SaleDate = ParseDate(value); break;
                case "Supervisor":        existing.Supervisor = value; break;
                case "Technician":        existing.Technician = value; break;
                case "JobEndDate":        existing.JobEndDate = ParseDate(value); break;
                case "CreatedThrough":    existing.CreatedThrough = value; break;
                case "CogximUniqueKey":   existing.CogximUniqueKey = CogximKey(value, existing.DealerCode); break;
                default:
                    _logger.LogWarning("PATCH JobReport {id}: unknown field '{field}' ignored", id, kvp.Key);
                    break;
            }
        }

        existing.UniqueKey = BuildKey(existing.DealerCode, existing.JobNo, existing.JobDate, existing.ChassisNo);
        existing.UpdatedAt = DateTime.UtcNow;
        existing.Action = AppendActionLog(existing.Action, "PATCH", updates);

        await _db.SaveChangesAsync();

        _logger.LogInformation("JobReport patched: Id {id}, fields: {fields}", id, string.Join(",", updates.Keys));

        return Ok(existing);
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete([FromHeader(Name = "X-API-Key")] string? apiKey, int id)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });

        var existing = await _db.DmsJobReports.FirstOrDefaultAsync(x => x.Id == id);
        if (existing == null)
            return NotFound(new { error = $"JobReport with Id {id} not found." });

        // Complaints cascade-delete via the FK relationship configured in AppDbContext.
        _db.DmsJobReports.Remove(existing);
        await _db.SaveChangesAsync();

        _logger.LogInformation("JobReport deleted: Id {id}, Job {jn}", id, existing.JobNo);

        return NoContent();
    }

    // ── POST /api/jobreport/bulk — used by Cogxim's live integration ──
    // New job cards are inserted. A job card that already exists (same DealerCode+JobNo+JobDate+ChassisNo) is
    // UPDATED when Cogxim sends changed data (e.g. jobStatus Open → Closed, new complaints, CogximUniqueKey) —
    // before, it was skipped and later changes from Cogxim never reached the database. Identical re-sends are
    // skipped (no write, no audit entry) and reported in SkippedDuplicates / SkippedKeys as before.
    [HttpPost("bulk")]
    public async Task<IActionResult> BulkInsert([FromHeader(Name = "X-API-Key")] string? apiKey, [FromBody] List<JobReportRecordDto> records)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });

        if (records is null || records.Count == 0)
            return BadRequest(new { error = "Payload must be a non-empty array of records." });

        var r = await UpsertRecordsAsync(records);
        _logger.LogInformation("JobReport bulk (POST): {ins} inserted, {upd} updated, {unc} unchanged, {fail} failed",
            r.Inserted, r.Updated, r.UnchangedKeys.Count, r.Failed.Count);
        await AuditPushAsync("POST", records, r);
        await CloseFromRepairBillsAsync(records);

        if (r.Failed.Count > 0)
            return Ok(new { Inserted = r.Inserted, Updated = r.Updated, SkippedDuplicates = r.UnchangedKeys.Count, SkippedKeys = r.UnchangedKeys,
                            Failed = r.Failed.Count, FailedKeys = r.Failed.Select(f => f.Key), Errors = r.Failed.Select(f => f.Error).Distinct(),
                            Warnings = r.Warnings });
        if (r.Warnings.Count > 0)
            return Ok(new { Inserted = r.Inserted, Updated = r.Updated, SkippedDuplicates = r.UnchangedKeys.Count, SkippedKeys = r.UnchangedKeys, Warnings = r.Warnings });
        return Ok(new { Inserted = r.Inserted, Updated = r.Updated, SkippedDuplicates = r.UnchangedKeys.Count, SkippedKeys = r.UnchangedKeys });
    }

    // ── PUT /api/jobreport/bulk — upsert ──
    [HttpPut("bulk")]
    public async Task<IActionResult> BulkUpsert([FromHeader(Name = "X-API-Key")] string? apiKey, [FromBody] List<JobReportRecordDto> records)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });

        if (records is null || records.Count == 0)
            return BadRequest(new { error = "Payload must be a non-empty array of records." });

        var r = await UpsertRecordsAsync(records);
        _logger.LogInformation("JobReport bulk upsert: {ins} inserted, {upd} updated, {unc} unchanged, {fail} failed",
            r.Inserted, r.Updated, r.UnchangedKeys.Count, r.Failed.Count);
        await AuditPushAsync("PUT", records, r);
        await CloseFromRepairBillsAsync(records);

        if (r.Failed.Count > 0)
            return Ok(new { Inserted = r.Inserted, Updated = r.Updated, Unchanged = r.UnchangedKeys.Count,
                            Conflicted = r.Failed.Count, ConflictedKeys = r.Failed.Select(f => f.Key), Errors = r.Failed.Select(f => f.Error).Distinct(),
                            Warnings = r.Warnings });
        if (r.Warnings.Count > 0)
            return Ok(new { Inserted = r.Inserted, Updated = r.Updated, Unchanged = r.UnchangedKeys.Count, Warnings = r.Warnings });
        return Ok(new { Inserted = r.Inserted, Updated = r.Updated, Unchanged = r.UnchangedKeys.Count });
    }

    // DMS_SyncAuditLog row per Cogxim push (never fails the request).
    private async Task AuditPushAsync(string verb, List<JobReportRecordDto> records, UpsertOutcome r)
    {
        try
        {
            var audit = HttpContext?.RequestServices.GetService<AutoGeniusSync.Services.SyncAudit>();
            if (audit == null) return;
            var dealers = records.Select(x => x.DealerCode?.Trim()).Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();
            var dates = records.Where(x => x.JobDate.HasValue).Select(x => x.JobDate!.Value).ToList();
            var status = r.Failed.Count > 0 ? (r.Inserted + r.Updated > 0 ? "PartialFailed" : "Failed")
                       : r.Warnings.Count > 0 ? "DuplicateWarning" : "Success";
            var msg = $"{verb}: {r.Inserted} inserted, {r.Updated} updated, {r.UnchangedKeys.Count} unchanged, {r.Failed.Count} failed";
            if (r.Failed.Count > 0)
                msg += " | " + string.Join("; ", r.Failed.Take(10).Select(f => $"{f.Key}: {f.Error}"));
            if (r.Warnings.Count > 0)
                msg += $" | {r.Warnings.Count} warning(s): " + string.Join("; ", r.Warnings.Take(10));
            await audit.LogAsync("JobReport", "cogxim-push", dealers.Count == 1 ? dealers[0] : $"MULTI({dealers.Count})",
                dates.Count > 0 ? dates.Min() : null, dates.Count > 0 ? dates.Max() : null, status,
                records.Count, r.Inserted + r.Updated + r.UnchangedKeys.Count, 0, msg, "CogximPush");
        }
        catch (Exception ex) { _logger.LogDebug("JobReport push audit skipped: {msg}", ex.Message); }
    }

    // A job card already closed (by Cogxim or from its Repair Bill) is NOT reopened by a later push that still
    // says "Open" (Cogxim re-sends stale job cards). JobReport:KeepClosedOnOpenPush = false switches this off.
    private void KeepClosedStatus(DmsJobReport row, JobReportRecordDto r)
    {
        if (!_config.GetValue("JobReport:KeepClosedOnOpenPush", true) || r.JobStatus == null) return;
        var closed = AutoGeniusSync.Services.JobStatusFromRepairBill.ClosedStatuses(_config);
        var open = AutoGeniusSync.Services.JobStatusFromRepairBill.OpenStatuses(_config);
        if (closed.Any(c => string.Equals(row.JobStatus?.Trim(), c.Trim(), StringComparison.OrdinalIgnoreCase))
            && open.Any(o => string.Equals(o.Trim(), r.JobStatus.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            r.JobStatus = null;      // keep stored status
            r.JobEndDate = null;     // and its end date
        }
    }

    // Live: after a push, close the pushed job cards that already have a Repair Bill (never fails the push).
    private async Task CloseFromRepairBillsAsync(List<JobReportRecordDto> records)
    {
        try
        {
            await AutoGeniusSync.Services.JobStatusFromRepairBill.ApplyAsync(_db, _config, _logger,
                records.Select(x => x.ChassisNo), null, null, dryRun: false, HttpContext?.RequestAborted ?? default);
        }
        catch (Exception ex) { _logger.LogWarning("JobReport close-from-repair-bill skipped: {msg}", ex.Message); }
    }

    // POST api/jobreport/status-from-repairbills?dryRun=true&from=2020-01-01&to=2026-12-31
    // Updates OLD job cards: status → JobReport:ClosedStatus and JobEndDate → Repair Bill InvoiceDate.
    // dryRun=true (default) changes nothing and lists what WOULD change (first 500 rows + totals).
    [HttpPost("status-from-repairbills")]
    public async Task<IActionResult> StatusFromRepairBills([FromHeader(Name = "X-API-Key")] string? apiKey,
        [FromQuery] bool dryRun = true, [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null)
    {
        if (!IsValidApiKey(apiKey))
            return Unauthorized(new { error = "Invalid or missing API key." });
        var r = await AutoGeniusSync.Services.JobStatusFromRepairBill.ApplyAsync(_db, _config, _logger, null, from, to, dryRun,
            HttpContext.RequestAborted);
        if (r.Error != null) return StatusCode(500, new { error = r.Error });
        return Ok(new
        {
            DryRun = dryRun,
            ClosedStatus = AutoGeniusSync.Services.JobStatusFromRepairBill.ClosedStatus(_config),
            JobCards = r.Updated, MatchedByJobId = r.Tier1, MatchedByChassisAndDate = r.Tier2,
            Rows = dryRun ? r.Rows : null
        });
    }

    private sealed record UpsertOutcome(int Inserted, int Updated, List<string> UnchangedKeys, List<(string Key, string Error)> Failed,
                                        List<string> Warnings);

    // Same Cogxim job card = same CogximUniqueKey (Cogxim uniqueKey + DealerCode). It is matched FIRST, so a job
    // card whose JobDate / ChassisNo / JobNo changed in Cogxim UPDATES its row instead of inserting a duplicate.
    // Without a Cogxim key the match is our UniqueKey (DealerCode+JobNo+JobDate+ChassisNo), as before.
    private static DmsJobReport? FindMatch(JobReportRecordDto r, List<DmsJobReport> existing, List<string> warnings)
    {
        DmsJobReport? byCk = r.CogximUniqueKey == null ? null
            : existing.Where(x => string.Equals(x.CogximUniqueKey, r.CogximUniqueKey, StringComparison.OrdinalIgnoreCase))
                      .OrderByDescending(x => x.Id).FirstOrDefault();
        var byUk = existing.Where(x => x.UniqueKey == r.UniqueKey).OrderByDescending(x => x.Id).FirstOrDefault();

        if (r.CogximUniqueKey != null)
        {
            var dupCount = existing.Count(x => string.Equals(x.CogximUniqueKey, r.CogximUniqueKey, StringComparison.OrdinalIgnoreCase));
            if (dupCount > 1)
                warnings.Add($"DUPLICATE in DB: CogximUniqueKey {r.CogximUniqueKey} is on {dupCount} rows — latest row updated; run Data/Sql/08_JobReport_RemoveDuplicates.sql");
        }
        if (byCk != null && byUk != null && byCk.Id != byUk.Id)
            warnings.Add($"DUPLICATE in DB: job card {r.CogximUniqueKey} is on row {byCk.Id} and row {byUk.Id} (same DealerCode+JobNo+JobDate+ChassisNo) — row {byCk.Id} updated, no new row inserted");
        if (byCk == null && byUk != null && byUk.CogximUniqueKey != null && r.CogximUniqueKey != null
            && !string.Equals(byUk.CogximUniqueKey, r.CogximUniqueKey, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"Cogxim key changed for {r.UniqueKey}: {byUk.CogximUniqueKey} → {r.CogximUniqueKey} (same DealerCode+JobNo+JobDate+ChassisNo) — row {byUk.Id} updated, no new row inserted");
        return byCk ?? byUk;
    }

    // Our UniqueKey follows the job card's current values — unless another row already holds it (existing duplicate).
    private static void SetUniqueKey(DmsJobReport row, JobReportRecordDto r, List<DmsJobReport> existing)
    {
        if (row.UniqueKey == r.UniqueKey) return;
        if (!existing.Any(x => x.Id != row.Id && x.UniqueKey == r.UniqueKey)) row.UniqueKey = r.UniqueKey;
    }

    private Task<List<DmsJobReport>> LoadCandidatesAsync(IReadOnlyCollection<JobReportRecordDto> recs)
    {
        var keys = recs.Select(r => r.UniqueKey!).Distinct().ToList();
        var ckeys = recs.Where(r => r.CogximUniqueKey != null).Select(r => r.CogximUniqueKey!).Distinct().ToList();
        return _db.DmsJobReports.Include(x => x.Complaints).AsSplitQuery()
            .Where(x => (x.UniqueKey != null && keys.Contains(x.UniqueKey))
                     || (x.CogximUniqueKey != null && ckeys.Contains(x.CogximUniqueKey)))
            .ToListAsync();
    }

    // Shared by POST and PUT /bulk: insert new job cards, update changed ones, skip identical ones. Never inserts a
    // second row for the same Cogxim job card; every duplicate found is returned in "Warnings" and logged.
    private async Task<UpsertOutcome> UpsertRecordsAsync(List<JobReportRecordDto> records)
    {
        foreach (var r in records)
        {
            // Keep Cogxim's own id (sent in "uniqueKey", e.g. 675675) + DealerCode before our key replaces it.
            r.CogximUniqueKey = CogximKey(CleanCogximKey(r.CogximUniqueKey) ?? CleanCogximKey(r.UniqueKey), r.DealerCode);
            r.UniqueKey = UniqueKeyBuilder.JobReport(r.DealerCode, r.JobNo, r.JobDate, r.ChassisNo);
        }

        var warnings = new List<string>();
        var failedEarly = new List<(string Key, string Error)>();
        // A record without DealerCode / JobNo / a valid JobDate cannot be identified — it is rejected ALONE
        // (reported in Failed) instead of failing the whole batch or being stored with a broken key.
        records = records.Where(r =>
        {
            var miss = new List<string>();
            if (string.IsNullOrWhiteSpace(r.DealerCode)) miss.Add("DealerCode");
            if (string.IsNullOrWhiteSpace(r.JobNo)) miss.Add("JobNo");
            if (r.JobDate == null) miss.Add("JobDate (missing or not a date)");
            if (miss.Count == 0) return true;
            failedEarly.Add((r.CogximUniqueKey ?? $"{r.DealerCode}/{r.JobNo}", "invalid record — missing " + string.Join(", ", miss)));
            return false;
        }).ToList();
        // Same job card twice in ONE payload → the last one wins (by Cogxim key, else by our key).
        var deduped = records.GroupBy(r => r.CogximUniqueKey ?? ("UK:" + r.UniqueKey), StringComparer.OrdinalIgnoreCase)
                             .Select(g =>
                             {
                                 if (g.Count() > 1) warnings.Add($"Payload has job card {g.Key} {g.Count()} times — only the last one used");
                                 return g.Last();
                             })
                             .GroupBy(r => r.UniqueKey).Select(g =>
                             {
                                 if (g.Count() > 1)
                                     warnings.Add($"Payload has {g.Count()} job cards with the same DealerCode+JobNo+JobDate+ChassisNo ({g.Key}) but different Cogxim keys "
                                                  + $"({string.Join(", ", g.Select(x => x.CogximUniqueKey))}) — only the last one used");
                                 return g.Last();
                             }).ToList();

        int inserted = 0, updated = 0;
        var unchangedKeys = new List<string>();
        var failed = new List<(string Key, string Error)>(failedEarly);

        foreach (var chunk in deduped.Chunk(BatchSize))
        {
            var existing = await LoadCandidatesAsync(chunk);
            int chunkInserted = 0, chunkUpdated = 0;
            var chunkUnchanged = new List<string>();
            var chunkWarnings = new List<string>();
            foreach (var r in chunk)
            {
                var row = FindMatch(r, existing, chunkWarnings);
                if (row != null) KeepClosedStatus(row, r);
                if (row != null)
                {
                    if (row.UniqueKey == r.UniqueKey && SameContent(row, MapJobReport(r))) { chunkUnchanged.Add(r.UniqueKey!); continue; }
                    ApplyJobReport(row, r);
                    SetUniqueKey(row, r, existing);
                    row.Action = AppendActionLog(row.Action, "BULK_UPDATE", r);
                    row.UpdatedAt = DateTime.UtcNow;
                    chunkUpdated++;
                }
                else
                {
                    var entity = MapJobReport(r);
                    entity.Action = AppendActionLog(null, "BULK_INSERT", r);
                    _db.DmsJobReports.Add(entity);
                    existing.Add(entity);           // a later record of this chunk matches it instead of inserting again
                    chunkInserted++;
                }
            }

            try
            {
                await _db.SaveChangesAsync();
                inserted += chunkInserted;
                updated  += chunkUpdated;
                unchangedKeys.AddRange(chunkUnchanged);
                warnings.AddRange(chunkWarnings);
            }
            catch (DbUpdateException ex)
            {
                // Usually a concurrent insert of the same job card, sometimes one bad value (e.g. text longer than
                // its column). Retry row-by-row so every good record is still saved; bad ones are reported.
                _logger.LogWarning("JobReport bulk save failed ({msg}) — retrying row-by-row",
                    ex.InnerException?.Message ?? ex.Message);
                _db.ChangeTracker.Clear();

                foreach (var r in chunk)
                {
                    try
                    {
                        var cands = await LoadCandidatesAsync(new[] { r });
                        var row = FindMatch(r, cands, warnings);
                        if (row != null) KeepClosedStatus(row, r);
                        if (row != null)
                        {
                            if (row.UniqueKey == r.UniqueKey && SameContent(row, MapJobReport(r))) { unchangedKeys.Add(r.UniqueKey!); continue; }
                            ApplyJobReport(row, r);
                            SetUniqueKey(row, r, cands);
                            row.Action = AppendActionLog(row.Action, "BULK_UPDATE", r);
                            row.UpdatedAt = DateTime.UtcNow;
                            await _db.SaveChangesAsync();
                            updated++;
                        }
                        else
                        {
                            var entity = MapJobReport(r);
                            entity.Action = AppendActionLog(null, "BULK_INSERT", r);
                            _db.DmsJobReports.Add(entity);
                            await _db.SaveChangesAsync();
                            inserted++;
                        }
                    }
                    catch (DbUpdateException rowEx)
                    {
                        var reason = rowEx.InnerException?.Message ?? rowEx.Message;
                        _logger.LogError("JobReport record {key} not saved: {msg}", r.UniqueKey, reason);
                        failed.Add((r.CogximUniqueKey ?? r.UniqueKey ?? "(no key)", reason.Length > 300 ? reason[..300] : reason));
                    }
                    finally
                    {
                        _db.ChangeTracker.Clear();
                    }
                }
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }

        warnings = warnings.Distinct().ToList();
        foreach (var w in warnings) _logger.LogWarning("JobReport push WARNING: {w}", w);
        return new UpsertOutcome(inserted, updated, unchangedKeys, failed, warnings);
    }

    private static DmsJobReport MapJobReport(JobReportRecordDto r)
    {
        var complaints = BuildComplaints(r.Complaints, r.CustomerVoice, r.ComplaintCode);

        return new DmsJobReport
        {
            DealerName = r.DealerName, DealerCode = r.DealerCode, DealerLocation = r.DealerLocation,
            City = r.City, State = r.State, JobNo = r.JobNo, JobDate = r.JobDate, JobType = r.JobType,
            ServiceHead = r.ServiceHead, ServiceType = r.ServiceType, Kms = r.Kms, CustomerName = r.CustomerName,
            MobileNo = r.MobileNo, ChassisNo = r.ChassisNo, RegNo = r.RegNo, EngineNo = r.EngineNo,
            ItemName = r.ItemName,
            // Legacy flat columns mirror the first complaint, for old readers.
            CustomerVoice = complaints.Count > 0 ? complaints[0].CustomerVoice : r.CustomerVoice,
            ComplaintCode = complaints.Count > 0 ? complaints[0].ComplaintCode : r.ComplaintCode,
            Observation = r.Observation, SupervisorComment = r.SupervisorComment, JobStatus = r.JobStatus,
            BatteryNo = r.BatteryNo, BrandName = r.BrandName, ChargerNo = r.ChargerNo, SaleDate = r.SaleDate,
            Supervisor = r.Supervisor, Technician = r.Technician, JobEndDate = r.JobEndDate,
            CreatedThrough = r.CreatedThrough, UniqueKey = r.UniqueKey, CogximUniqueKey = r.CogximUniqueKey,
            VehicleType = r.VehicleType,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            Complaints = complaints
        };
    }

    // Live Cogxim pushes: a field that is NOT sent (null) keeps the stored value — a status-only / partial push
    // can no longer wipe customer, chassis, complaints etc. Send "" to really clear a text field.
    private static void ApplyJobReport(DmsJobReport row, JobReportRecordDto r)
    {
        static void S(string? v, Action<string?> set) { if (v != null) set(v); }
        static void D(DateOnly? v, Action<DateOnly?> set) { if (v != null) set(v); }
        S(r.DealerName, v => row.DealerName = v); S(r.DealerCode, v => row.DealerCode = v); S(r.DealerLocation, v => row.DealerLocation = v);
        S(r.City, v => row.City = v); S(r.State, v => row.State = v); S(r.JobNo, v => row.JobNo = v); D(r.JobDate, v => row.JobDate = v);
        S(r.JobType, v => row.JobType = v); S(r.ServiceHead, v => row.ServiceHead = v); S(r.ServiceType, v => row.ServiceType = v);
        S(r.Kms, v => row.Kms = v); S(r.CustomerName, v => row.CustomerName = v); S(r.MobileNo, v => row.MobileNo = v);
        S(r.ChassisNo, v => row.ChassisNo = v); S(r.RegNo, v => row.RegNo = v); S(r.EngineNo, v => row.EngineNo = v);
        S(r.ItemName, v => row.ItemName = v);
        S(r.Observation, v => row.Observation = v); S(r.SupervisorComment, v => row.SupervisorComment = v); S(r.JobStatus, v => row.JobStatus = v);
        S(r.BatteryNo, v => row.BatteryNo = v); S(r.BrandName, v => row.BrandName = v); S(r.ChargerNo, v => row.ChargerNo = v);
        D(r.SaleDate, v => row.SaleDate = v); S(r.Supervisor, v => row.Supervisor = v); S(r.Technician, v => row.Technician = v);
        D(r.JobEndDate, v => row.JobEndDate = v); S(r.CreatedThrough, v => row.CreatedThrough = v);
        S(r.CogximUniqueKey, v => row.CogximUniqueKey = v); S(r.VehicleType, v => row.VehicleType = v);

        // Complaints: replaced only when this push carries complaints; a push without them keeps the stored ones.
        var complaints = BuildComplaints(r.Complaints, r.CustomerVoice, r.ComplaintCode);
        if (complaints.Count == 0) return;
        row.Complaints.Clear();
        foreach (var c in complaints) row.Complaints.Add(c);
        row.CustomerVoice = complaints[0].CustomerVoice;
        row.ComplaintCode = complaints[0].ComplaintCode;
    }
}
