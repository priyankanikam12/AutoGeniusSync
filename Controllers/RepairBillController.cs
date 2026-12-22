using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoGeniusSync.Data;
using AutoGeniusSync.DTOs;
using AutoGeniusSync.Helpers;
using AutoGeniusSync.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AutoGeniusSync.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class RepairBillController : ControllerBase
    {
        // NOTE: swap "AppDbContext" for whatever your actual DbContext class is named
        // (same one your existing controllers inject) if it differs.
        private readonly AppDbContext _context;
        private readonly IConfiguration _config;

        public RepairBillController(AppDbContext context, IConfiguration config)
        {
            _context = context;
            _config = config;
        }

        // Gate for all write endpoints (POST/PUT/DELETE) — reads appsettings "ApiKeys:Cogzim".
        private bool IsValidApiKey(string? apiKey)
        {
            var expected = _config["ApiKeys:Cogzim"];
            return !string.IsNullOrEmpty(expected) && string.Equals(apiKey, expected, StringComparison.Ordinal);
        }

        // GET api/repairbill?dealerCode=Cus9999&page=1&pageSize=50
        [HttpGet]
        public async Task<IActionResult> Get([FromQuery] string? dealerCode, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        {
            if (page < 1) page = 1;
            if (pageSize < 1 || pageSize > 500) pageSize = 50;

            var query = _context.RepairBills.Include(p => p.Items).AsQueryable();

            if (!string.IsNullOrWhiteSpace(dealerCode))
                query = query.Where(p => p.DealerCode == dealerCode);

            var total = await query.CountAsync();
            var items = await query
                .OrderByDescending(p => p.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            return Ok(new { total, page, pageSize, records = items });
        }

        // GET api/repairbill/all
        [HttpGet("all")]
        public async Task<IActionResult> GetAll()
        {
            var items = await _context.RepairBills.Include(p => p.Items).ToListAsync();
            return Ok(items);
        }

        // GET api/repairbill/5
        [HttpGet("{id:int}")]
        public async Task<IActionResult> GetById(int id)
        {
            var item = await _context.RepairBills.Include(p => p.Items).FirstOrDefaultAsync(p => p.Id == id);
            if (item == null) return NotFound();
            return Ok(item);
        }

        // GET api/repairbill/dealer/Cus9999
        [HttpGet("dealer/{dealerCode}")]
        public async Task<IActionResult> GetByDealer(string dealerCode)
        {
            var items = await _context.RepairBills
                .Include(p => p.Items)
                .Where(p => p.DealerCode == dealerCode)
                .ToListAsync();
            return Ok(items);
        }

        // GET api/repairbill/chassis/P6DEC12NPBC000004
        [HttpGet("chassis/{chassisNo}")]
        public async Task<IActionResult> GetByChassis(string chassisNo)
        {
            var items = await _context.RepairBills
                .Include(p => p.Items)
                .Where(p => p.ChassisNo == chassisNo)
                .ToListAsync();
            return Ok(items);
        }

        // POST api/repairbill/bulk and PUT api/repairbill/bulk — LIVE UPSERT (same behaviour for both):
        // new (uniqueId, uniqueKey) → inserted; existing → header + line items replaced with what Cogxim sends now.
        // Before, POST skipped existing bills, so later changes from Cogxim never reached the database.
        // After saving, the job cards of these bills are closed (JobStatus / JobEndDate = InvoiceDate) — see
        // Services/JobStatusFromRepairBill.
        [HttpPost("bulk")]
        public Task<IActionResult> BulkInsert([FromHeader(Name = "X-API-Key")] string? apiKey, [FromBody] List<RepairBillRecordDto> records)
            => UpsertEndpointAsync(apiKey, records, "POST");

        [HttpPut("bulk")]
        public Task<IActionResult> BulkUpsert([FromHeader(Name = "X-API-Key")] string? apiKey, [FromBody] List<RepairBillRecordDto> records)
            => UpsertEndpointAsync(apiKey, records, "PUT");

        private async Task<IActionResult> UpsertEndpointAsync(string? apiKey, List<RepairBillRecordDto> records, string verb)
        {
            if (!IsValidApiKey(apiKey))
                return Unauthorized(new { error = "Invalid or missing API key." });

            if (records == null || records.Count == 0)
                return BadRequest("No records supplied.");

            // same bill twice in one payload → the last one wins
            var mapped = records.Select(r => MapToEntity(r))
                                .GroupBy(e => e.ComputedUniqueKey).Select(g => g.Last()).ToList();
            var keys = mapped.Select(e => e.ComputedUniqueKey).ToList();

            int inserted = 0, updated = 0, unchanged = 0;
            var failed = new List<string>();
            try
            {
                var existing = await _context.RepairBills.Include(p => p.Items)
                    .Where(p => keys.Contains(p.ComputedUniqueKey))
                    .ToDictionaryAsync(p => p.ComputedUniqueKey);
                foreach (var entity in mapped)
                {
                    if (existing.TryGetValue(entity.ComputedUniqueKey, out var current))
                    {
                        if (SameBill(current, entity)) { unchanged++; continue; }
                        Replace(current, entity); updated++;
                    }
                    else { _context.RepairBills.Add(entity); inserted++; }
                }
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // e.g. the same bill inserted at the same moment by a parallel push → retry one by one;
                // an insert that collides becomes an update.
                _context.ChangeTracker.Clear();
                inserted = 0; updated = 0; unchanged = 0;
                foreach (var entity in mapped)
                {
                    try
                    {
                        var current = await _context.RepairBills.Include(p => p.Items)
                            .FirstOrDefaultAsync(p => p.ComputedUniqueKey == entity.ComputedUniqueKey);
                        if (current != null && SameBill(current, entity)) { unchanged++; continue; }
                        if (current != null) { Replace(current, entity); updated++; }
                        else { _context.RepairBills.Add(entity); inserted++; }
                        await _context.SaveChangesAsync();
                    }
                    catch (DbUpdateException ex)
                    {
                        failed.Add($"{entity.ComputedUniqueKey}: {(ex.InnerException?.Message ?? ex.Message)}");
                    }
                    finally { _context.ChangeTracker.Clear(); }
                }
            }
            finally { _context.ChangeTracker.Clear(); }

            // job cards of these bills → closed with the invoice date (never fails the push)
            var closed = 0;
            try
            {
                var log = HttpContext.RequestServices.GetRequiredService<ILogger<RepairBillController>>();
                var r = await AutoGeniusSync.Services.JobStatusFromRepairBill.ApplyAsync(_context, _config, log,
                    mapped.Select(e => e.ChassisNo), null, null, dryRun: false, HttpContext.RequestAborted);
                closed = r.Updated;
            }
            catch { /* status update is best effort */ }

            if (failed.Count > 0)
                return Ok(new { inserted, updated, unchanged, skipped = unchanged, skippedKeys = Array.Empty<string>(), jobCardsClosed = closed,
                                failed = failed.Count, errors = failed });
            return Ok(new { inserted, updated, unchanged, skipped = unchanged, skippedKeys = Array.Empty<string>(), jobCardsClosed = closed });
        }

        // Identical re-send → no write.
        private static bool SameBill(DmsRepairBill a, DmsRepairBill b)
        {
            static bool S(string? x, string? y) => string.Equals(x?.Trim() ?? "", y?.Trim() ?? "", StringComparison.Ordinal);
            if (!(S(a.DealerName, b.DealerName) && S(a.DealerCode, b.DealerCode) && a.UniqueKey == b.UniqueKey && a.UniqueId == b.UniqueId
                  && a.InvoiceNo == b.InvoiceNo && a.InvoiceDate == b.InvoiceDate && S(a.Location, b.Location) && S(a.PartyName, b.PartyName)
                  && a.BillType == b.BillType && S(a.CashType, b.CashType) && S(a.CashAccount, b.CashAccount)
                  && S(a.RegNo, b.RegNo) && S(a.ChassisNo, b.ChassisNo)))
                return false;
            var x = a.Items.OrderBy(i => i.Id).ToList(); var y = b.Items.ToList();
            if (x.Count != y.Count) return false;
            for (int i = 0; i < x.Count; i++)
            {
                var p = x[i]; var q = y[i];
                if (!(p.SourceItemId == q.SourceItemId && p.ItemIdno == q.ItemIdno && S(p.ItemCode, q.ItemCode) && S(p.ItemDesc, q.ItemDesc)
                      && S(p.ItemType, q.ItemType) && p.Qty == q.Qty && p.Rate == q.Rate && S(p.IssueType, q.IssueType)
                      && p.SgstPer == q.SgstPer && p.SgstAmount == q.SgstAmount && p.CgstPer == q.CgstPer && p.CgstAmount == q.CgstAmount
                      && p.IgstPer == q.IgstPer && p.IgstAmount == q.IgstAmount && p.WavRate == q.WavRate && p.TotAmnt == q.TotAmnt
                      && S(p.MtrlIssue, q.MtrlIssue)))
                    return false;
            }
            return true;
        }

        private void Replace(DmsRepairBill current, DmsRepairBill entity)
        {
            ApplyHeaderFields(current, entity);
            _context.RepairBillItems.RemoveRange(current.Items);
            current.Items = entity.Items;
            current.UpdatedAt = DateTime.UtcNow;
        }

        // DELETE api/repairbill/5
        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Delete(int id, [FromHeader(Name = "X-API-Key")] string? apiKey)
        {
            if (!IsValidApiKey(apiKey))
                return Unauthorized(new { error = "Invalid or missing API key." });

            var item = await _context.RepairBills.FindAsync(id);
            if (item == null) return NotFound();
            _context.RepairBills.Remove(item);
            await _context.SaveChangesAsync();
            return NoContent();
        }

        // DELETE api/repairbill/bulk  — body: [ { "uniqueId": 19, "uniqueKey": 21 }, ... ]
        [HttpDelete("bulk")]
        public async Task<IActionResult> BulkDelete([FromHeader(Name = "X-API-Key")] string? apiKey, [FromBody] List<RepairBillDeleteRequestDto> requests)
        {
            if (!IsValidApiKey(apiKey))
                return Unauthorized(new { error = "Invalid or missing API key." });

            if (requests == null || requests.Count == 0)
                return BadRequest("No records supplied.");

            var keys = requests.Select(r => UniqueKeyBuilder.RepairBill(r.UniqueId, r.UniqueKey)).ToList();

            var toDelete = await _context.RepairBills
                .Where(p => keys.Contains(p.ComputedUniqueKey))
                .ToListAsync();

            _context.RepairBills.RemoveRange(toDelete);
            await _context.SaveChangesAsync();

            return Ok(new { deleted = toDelete.Count });
        }

        private static DmsRepairBill MapToEntity(RepairBillRecordDto r)
        {
            return new DmsRepairBill
            {
                DealerName = r.DealerName,
                DealerCode = r.DealerCode,
                UniqueKey = r.UniqueKey,
                UniqueId = r.UniqueId,
                InvoiceNo = r.InvoiceNo,
                InvoiceDate = r.InvoiceDate,
                Location = r.Location,
                PartyName = r.PartyName,
                BillType = r.BillType,
                CashType = r.CashType,
                CashAccount = r.CashAccount,
                RegNo = r.RegNo,
                ChassisNo = r.ChassisNo,
                ComputedUniqueKey = UniqueKeyBuilder.RepairBill(r.UniqueId, r.UniqueKey),
                Items = (r.ProformaDetl ?? new List<RepairBillDetailDto>()).Select(d => new DmsRepairBillItem
                {
                    SourceItemId = d.Id,
                    ItemIdno = d.ItemIdno,
                    ItemCode = d.ItemCode,
                    ItemDesc = d.ItemDesc,
                    ItemType = d.ItemType,
                    Qty = d.Qty,
                    Rate = d.Rate,
                    IssueType = d.IssueType,
                    SgstPer = d.SgstPer,
                    SgstAmount = d.SgstAmount,
                    CgstPer = d.CgstPer,
                    CgstAmount = d.CgstAmount,
                    IgstPer = d.IgstPer,
                    IgstAmount = d.IgstAmount,
                    WavRate = d.WavRate,
                    TotAmnt = d.TotAmnt,
                    MtrlIssue = d.MtrlIssue
                }).ToList()
            };
        }

        private static void ApplyHeaderFields(DmsRepairBill target, DmsRepairBill source)
        {
            target.DealerName = source.DealerName;
            target.DealerCode = source.DealerCode;
            target.UniqueKey = source.UniqueKey;
            target.UniqueId = source.UniqueId;
            target.InvoiceNo = source.InvoiceNo;
            target.InvoiceDate = source.InvoiceDate;
            target.Location = source.Location;
            target.PartyName = source.PartyName;
            target.BillType = source.BillType;
            target.CashType = source.CashType;
            target.CashAccount = source.CashAccount;
            target.RegNo = source.RegNo;
            target.ChassisNo = source.ChassisNo;
        }
    }
}