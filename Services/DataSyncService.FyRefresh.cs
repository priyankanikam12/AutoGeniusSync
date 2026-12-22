using System.Data;
using AutoGeniusSync.Data;
using AutoGeniusSync.DTOs;
using AutoGeniusSync.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace AutoGeniusSync.Services;

// ─────────────────────────────────────────────────────────────
// CURRENT FINANCIAL YEAR — FULL REFRESH (Sync:Mode = "FyRefresh"), every night from 12:00 AM IST.
//
// For ServiceHistory, VehicleSales, VehicleDispatches and LineOrderReport:
//   FY start  = 1 April of the financial year that contains YESTERDAY (Apr–Mar). Example: run on
//               18.11.2026 → 01.04.2026 … 17.11.2026. (A run on 01.04.2027 refreshes the closing FY
//               01.04.2026 … 31.03.2027 one last time.)
//   Rows dated before FY start are never touched. Nothing is fetched before FY start (no 2020 load).
//
// SAFE REPLACE — the live tables are never emptied:
//   1. FETCH   every unit (dealer × month, or all-dealers × day where configured) from the ERP into a
//              separate staging table  DMS_<table>_FyStage. The live table is NOT touched in this phase.
//              Progress is kept per unit in DMS_SyncCheckpoint (ApiName "FY_<table>"), so after an IIS stop /
//              recycle / reboot the run continues with the units still missing (same staging data).
//   2. CHECK   a table is replaced ONLY when ALL of its units were fetched successfully AND the staged
//              row count is plausible (≥ FyRefresh:MinRowRatio of the rows it replaces) AND the staged
//              rows really belong to the FY date range (detects a wrong FyRefresh:DateColumns setting).
//   3. SWAP    one SQL transaction per table: DELETE the table's FY rows (date column between FY start
//              and yesterday) + rows with the same UniqueKey, INSERT the staged rows, COMMIT.
//              Any error → ROLLBACK: yesterday's data stays exactly as it was.
//   A failed ERP fetch therefore never leaves FY data deleted or half-loaded: the table simply keeps the
//   previous night's data and the run reports which units failed (they are retried on the next attempt).
// ─────────────────────────────────────────────────────────────
public partial class DataSyncService
{
    internal const string FyApiPrefix = "FY_";
    private const string FyUnitColumn = "FyUnitKey";

    // ServiceHistory (job cards) first — highest priority, and with short ERP windows the last report in the
    // list is the one that waits. A report whose ERP endpoint keeps failing is skipped (see FetchFyUnitsAsync),
    // so it can never block the other reports.
    private static readonly string[] FyApiOrder =
        { SyncApi.ServiceHistory, SyncApi.LineOrderReport, SyncApi.VehicleSales, SyncApi.VehicleDispatches };

    internal static DateOnly FinancialYearStart(DateOnly d)
        => d.Month >= 4 ? new DateOnly(d.Year, 4, 1) : new DateOnly(d.Year - 1, 4, 1);

    // FyRefresh:RecentMonths (0 = whole current FY). With N > 0 the nightly delete + reload covers only the last
    // N calendar months up to yesterday (never before 1 April of the current FY) — needed because the ERP allows
    // calls only in short windows (Sync:ErpWindowsIst). Older months are kept current by the upsert-only
    // previous-periods sync (never deleted). Example N = 2, run on 15.12.2026 → 01.11.2026 … 14.12.2026.
    internal int RecentMonths => Math.Max(0, _config.GetValue("FyRefresh:RecentMonths", 0));

    // FyRefresh:IncludeToday = true → the run also loads TODAY's job cards created so far (e.g. the 20:00 window
    // loads everything up to that time); otherwise up to yesterday.
    internal bool IncludeToday => _config.GetValue("FyRefresh:IncludeToday", false);

    private HashSet<string> CfgApis(string key) =>
        (_config.GetSection(key).Get<string[]>() ?? Array.Empty<string>())
            .Select(SyncApi.Normalize).Where(a => a != null).Select(a => a!).ToHashSet();

    // FyRefresh:FullFyApis (e.g. ["ServiceHistory"]): these reports are deleted + reloaded for the WHOLE current FY
    // (1 April → to-date); the others only for the last FyRefresh:RecentMonths months.
    internal DateOnly TableRangeStart(string api, DateOnly toDate)
        => CfgApis("FyRefresh:FullFyApis").Contains(api) ? FinancialYearStart(toDate) : RefreshRangeStart(toDate);

    // "Today's refresh is done": with IncludeToday in ERP-window mode a run completed in an EARLIER window today
    // does not count — the next window loads the job cards created since then.
    internal bool IsRunDoneForNow(DmsFyRefreshState? last, DateOnly today) => IsRunDoneForNow(_config, last, today);

    internal static bool IsRunDoneForNow(IConfiguration config, DmsFyRefreshState? last, DateOnly today)
    {
        if (last == null || last.Status != "Completed" || last.RunDate != today) return false;
        if (!config.GetValue("FyRefresh:IncludeToday", false) || !ErpWindow.IsRestricted(config)) return true;
        var winStart = ErpWindow.CurrentWindowStartUtc(config, DateTime.UtcNow);
        return winStart == null || (last.CompletedAt ?? last.UpdatedAt) >= winStart.Value;
    }

    internal DateOnly RefreshRangeStart(DateOnly yesterday)
    {
        var fy = FinancialYearStart(yesterday);
        if (RecentMonths <= 0) return fy;
        var start = new DateOnly(yesterday.Year, yesterday.Month, 1).AddMonths(-(RecentMonths - 1));
        return start < fy ? fy : start;
    }

    // Date column that decides "this row belongs to the current FY". Must be the date the ERP report filters
    // on; a mismatch is detected before any delete (see CHECK above). Override: FyRefresh:DateColumns:<Api>.
    private string FyDateProperty(string api) => _config[$"FyRefresh:DateColumns:{api}"] ?? api switch
    {
        SyncApi.ServiceHistory    => "JobDate",
        SyncApi.VehicleSales      => "InvoiceDate",
        SyncApi.VehicleDispatches => "SaleDate",
        SyncApi.LineOrderReport   => "JobDate",
        _ => throw new ArgumentException(api)
    };

    private static Type FyEntity(string api) => api switch
    {
        SyncApi.ServiceHistory    => typeof(DmsServiceHistory),
        SyncApi.VehicleSales      => typeof(DmsVehicleSale),
        SyncApi.VehicleDispatches => typeof(DmsVehicleDispatch),
        SyncApi.LineOrderReport   => typeof(DmsLineOrderReport),
        _ => throw new ArgumentException(api)
    };

    // Table / column names straight from the EF model (no hard-coded column lists).
    private sealed record FyTableInfo(string Api, string Main, string Stage, string DateColumn,
                                      List<(System.Reflection.PropertyInfo Prop, string Column, Type ClrType)> Columns)
    {
        // every DATE column of the table — used to find the date the ERP really filters on
        public IEnumerable<string> DateColumns => Columns.Where(c => c.ClrType == typeof(DateOnly)).Select(c => c.Column);
    }

    private FyTableInfo GetFyTable(AppDbContext db, string api)
    {
        var et = db.Model.FindEntityType(FyEntity(api))!;
        var table = et.GetTableName()!;
        var modelSchema = et.GetSchema();                       // null = default schema in the EF model
        var schema = modelSchema ?? "dbo";
        var store = StoreObjectIdentifier.Table(table, modelSchema);

        var cols = et.GetProperties()
            .Where(p => p.PropertyInfo != null && !p.IsPrimaryKey()
                        && p.ValueGenerated != ValueGenerated.OnAddOrUpdate)       // skip computed (JobStatus)
            .Select(p => (p.PropertyInfo!, p.GetColumnName(store)!, Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType))
            .ToList();

        var dateProp = FyDateProperty(api);
        var dateCol = et.FindProperty(dateProp)?.GetColumnName(store)
                      ?? throw new InvalidOperationException($"FyRefresh:DateColumns:{api} = '{dateProp}' is not a property of {et.ClrType.Name}.");

        return new FyTableInfo(api, $"[{schema}].[{table}]", $"[{schema}].[{table}_FyStage]", dateCol, cols);
    }

    // ── entry point (called through NightlyReloadRunner, under the single-sync lock) ──
    // erpDeadlineUtc: no new ERP unit is started after this time (end of the ERP window). Units still missing
    // are fetched in the next window; tables whose units are all fetched are replaced right away (DB only).
    public async Task<SyncResult> RunFyRefreshAsync(CancellationToken ct, DateTime? erpDeadlineUtc = null)
    {
        var overall = new SyncResult { SyncType = "FyRefresh" };
        var problems = new List<string>();
        var notes = new List<string>();

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var log = new DmsSyncLog { SyncType = "FyRefresh", StartedAt = DateTime.UtcNow, Status = "Running",
                                   SyncDate = DateOnly.FromDateTime(TodayIst()) };
        db.DmsSyncLogs.Add(log);
        await db.SaveChangesAsync(CancellationToken.None);

        async Task Progress(string text)
        {
            _logger.LogInformation("FY refresh — {step}", text);
            log.ErrorMessage = Trunc("Progress: " + text, 1800);
            try { await db.SaveChangesAsync(CancellationToken.None); } catch { /* progress only */ }
        }

        try
        {
            var state = await GetOrStartFyRunAsync(db, Progress, ct);
            if (state == null)
            {
                log.Status = "Success";
                log.ErrorMessage = "Today's current-FY refresh is already completed.";
                return overall;
            }

            var tables = FyApiOrder.ToDictionary(a => a, a => GetFyTable(db, a));
            var swapped = (state.SwappedTables ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();

            // 1 ── FETCH into staging (resumable)
            // Order inside a window: the first table (ServiceHistory) first, then tables CARRIED OVER from the
            // previous window (already partly fetched — finish them before starting fresh ones, so a table is never
            // starved), then the rest. Without this, tables refreshed in every window could keep the last table
            // (VehicleDispatches) waiting for days.
            var partlyFetched = (await db.DmsSyncCheckpoints.AsNoTracking()
                    .Where(c => c.ApiName.StartsWith(FyApiPrefix) && c.Status == SyncCheckpointStatus.Completed)
                    .Select(c => c.ApiName).Distinct().ToListAsync(CancellationToken.None))
                .Select(a => a.Substring(FyApiPrefix.Length)).ToHashSet();
            var fetchOrder = FyApiOrder.Where(a => !swapped.Contains(a))
                .OrderBy(a => a == FyApiOrder[0] ? 0 : partlyFetched.Contains(a) ? 1 : 2)
                .ThenBy(a => Array.IndexOf(FyApiOrder, a)).ToList();
            foreach (var api in fetchOrder)
            {
                ct.ThrowIfCancellationRequested();
                await Progress($"fetching {api} {state.FyStart:dd.MM.yyyy}–{state.ToDate:dd.MM.yyyy} into staging");
                var r = await FetchFyUnitsAsync(api, tables[api], state, ct, erpDeadlineUtc);
                overall.RecordsFetched += r.Fetched;
                if (r.StopReason != null) { problems.Add($"{api}: {r.StopReason}"); if (r.Fatal) break; }
            }

            // 2+3 ── CHECK and SWAP, table by table
            foreach (var api in FyApiOrder.Where(a => !swapped.Contains(a)))
            {
                ct.ThrowIfCancellationRequested();
                var unitStats = await db.DmsSyncCheckpoints.AsNoTracking()
                    .Where(c => c.ApiName == FyApiPrefix + api)
                    .GroupBy(c => c.Status == SyncCheckpointStatus.Completed)
                    .Select(g => new { Done = g.Key, N = g.Count() })
                    .ToListAsync(CancellationToken.None);
                var notDone = unitStats.Where(x => !x.Done).Sum(x => x.N);
                var totalUnits = unitStats.Sum(x => x.N);

                // PARTIAL replace (fallback): a few dealer-months keep failing (e.g. the ERP cannot answer one
                // dealer's month at all) — after FyRefresh:PartialSwapAfterHours of trying, the table is replaced
                // anyway EXCEPT those dealer-months, which keep their previous data. Without this one bad unit
                // would block the whole table (and the previous-years update) until the run is abandoned.
                var partial = false;
                if (notDone > 0)
                {
                    var partialAfterHours = _config.GetValue("FyRefresh:PartialSwapAfterHours", RecentMonths > 0 ? 10.0 : 20.0);
                    var maxFailedRatio    = _config.GetValue("FyRefresh:MaxFailedUnitRatio", 0.02);
                    var age = DateTime.UtcNow - state.StartedAt;
                    if (partialAfterHours > 0 && age >= TimeSpan.FromHours(partialAfterHours)
                        && notDone <= Math.Max(1, (int)Math.Floor(totalUnits * maxFailedRatio)))
                    {
                        partial = true;
                        _logger.LogWarning("FY refresh — {api}: {n} of {t} unit(s) still failing after {h:0.#} h; replacing the rest, " +
                                           "those dealer-months keep their previous data.", api, notDone, totalUnits, age.TotalHours);
                    }
                    else
                    {
                        problems.Add($"{api}: NOT replaced — {notDone} of {totalUnits} unit(s) not fetched yet/failed; previous data kept, retried on the next attempt");
                        await AuditFyTableAsync(db, api, state, "TableNotReplaced", 0,
                            $"{notDone} of {totalUnits} dealer unit(s) not fetched yet/failed — previous data kept; retried in the next ERP window");
                        continue;
                    }
                }

                await Progress($"checking and replacing {api} FY data{(partial ? $" (partial: {notDone} failed unit(s) keep previous data)" : "")}");
                var newSwapped = string.Join(",", swapped.Append(api));
                // Delete + reload range of THIS table = exactly the range its units covered (never wider).
                var rangeStart = await db.DmsSyncCheckpoints.AsNoTracking()
                    .Where(c => c.ApiName == FyApiPrefix + api).MinAsync(c => (DateOnly?)c.PeriodStart, CancellationToken.None)
                    ?? state.FyStart;
                var rangeEnd = await db.DmsSyncCheckpoints.AsNoTracking()
                    .Where(c => c.ApiName == FyApiPrefix + api).MaxAsync(c => (DateOnly?)c.PeriodEnd, CancellationToken.None)
                    ?? state.ToDate;
                var swap = await SwapFyTableAsync(db, tables[api], state, rangeStart, newSwapped, partial, ct, rangeEnd);
                if (swap.Error != null)
                {
                    problems.Add($"{api}: NOT replaced — {swap.Error}");
                    await AuditFyTableAsync(db, api, state, "TableNotReplaced", 0, swap.Error, rangeStart);
                    continue;
                }
                await AuditFyTableAsync(db, api, state, partial ? "TablePartial" : "TableReplaced", swap.Inserted,
                    $"deleted {swap.Deleted}, inserted {swap.Inserted}" + (partial ? $"; {notDone} failed unit(s) kept previous data" : ""), rangeStart);

                overall.RecordsInserted += swap.Inserted;
                notes.Add($"{api}: replaced {swap.Deleted} FY row(s) with {swap.Inserted} fresh row(s)"
                          + (partial ? $"; {notDone} failed dealer-month unit(s) kept previous data" : ""));
                if (partial) problems.Add($"{api}: {notDone} unit(s) could not be fetched — their previous data was kept");
                swapped.Add(api);
                state.SwappedTables = newSwapped;          // already written inside the swap transaction
                state.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(CancellationToken.None);
            }

            var allDone = FyApiOrder.All(swapped.Contains);
            state.Status = allDone ? "Completed" : "Fetching";
            if (allDone) state.CompletedAt = DateTime.UtcNow;
            state.Notes = Trunc(string.Join(" | ", notes.Concat(problems)), 3900);
            state.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);

            var summary = $"FY {state.FyStart:dd.MM.yyyy}–{state.ToDate:dd.MM.yyyy}: " + string.Join(" | ", notes);
            if (problems.Count == 0)
            {
                log.Status = "Success";
                log.ErrorMessage = Trunc("OK — " + summary, 1800);
            }
            else
            {
                log.Status = "PartialFailure";
                log.ErrorMessage = Trunc(string.Join(" | ", problems) + " || " + summary, 1800);
                overall.Error = log.ErrorMessage;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            log.Status = "Interrupted";
            log.ErrorMessage = "Stopped (app shutdown / IIS recycle). Live data unchanged for tables not yet replaced; the run resumes from staging on the next start.";
            overall.Error = log.ErrorMessage;
            throw;
        }
        catch (Exception ex)
        {
            log.Status = "Failed";
            log.ErrorMessage = Trunc("FAILED — live data of tables not yet replaced is unchanged: " + (ex.InnerException?.Message ?? ex.Message), 1800);
            overall.Error = log.ErrorMessage;
            _logger.LogError(ex, "FY refresh failed");
        }
        finally
        {
            log.CompletedAt     = DateTime.UtcNow;
            log.RecordsFetched  = overall.RecordsFetched;
            log.RecordsInserted = overall.RecordsInserted;
            try { await db.SaveChangesAsync(CancellationToken.None); } catch (Exception e) { _logger.LogWarning("FY log save failed: {m}", e.Message); }
        }
        return overall;
    }

    // Resume an unfinished run, or start today's. Returns null when today's run is already completed.
    private async Task<DmsFyRefreshState?> GetOrStartFyRunAsync(AppDbContext db, Func<string, Task> progress, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(TodayIst());
        var yesterday = today.AddDays(-1);
        var abandonAfter = TimeSpan.FromHours(Math.Max(1, _config.GetValue("FyRefresh:AbandonAfterHours", 48)));

        var last = await db.DmsFyRefreshStates.OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct);
        if (IsRunDoneForNow(last, today))
            return null;
        var toDate = IncludeToday ? today : yesterday;

        // Unfinished run (e.g. stopped by an IIS recycle, or still busy from last night): continue it with its
        // own date range — its staging data and completed units are kept. Failed units get fresh attempts.
        // Recent-months mode (one run fits in one ERP window): an unfinished run of an EARLIER day is replaced by
        // today's run (new range up to yesterday) instead of being resumed with its old end date.
        var restartDaily = RecentMonths > 0 && _config.GetValue("FyRefresh:RestartDaily", false);   // false: a run that needs several ERP windows always finishes
        if (last != null && last.Status == "Fetching" && DateTime.UtcNow - last.StartedAt < abandonAfter
            && !(restartDaily && last.RunDate < today))
        {
            await progress($"resuming run of {last.RunDate:dd.MM.yyyy} (FY {last.FyStart:dd.MM.yyyy}–{last.ToDate:dd.MM.yyyy})");
            foreach (var api in FyApiOrder) await FixStageShapeAsync(db, GetFyTable(db, api), ct);
            var reset = await db.DmsSyncCheckpoints
                .Where(c => c.ApiName.StartsWith(FyApiPrefix) && c.Status != SyncCheckpointStatus.Completed)
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.Status, SyncCheckpointStatus.Pending)
                                          .SetProperty(c => c.Attempts, 0), ct);
            if (reset > 0) _logger.LogInformation("FY refresh — {n} unfinished/failed unit(s) queued again.", reset);
            await ReplanWholeRangeApisAsync(db, last, today, progress, ct);
            await RefreshEveryWindowApisAsync(db, last, today, progress, ct);
            return last;
        }
        if (last != null && last.Status == "Fetching")
        {
            last.Status = "Abandoned";
            last.UpdatedAt = DateTime.UtcNow;
        }

        var state = new DmsFyRefreshState
        {
            RunDate = today, FyStart = FyApiOrder.Min(a => TableRangeStart(a, toDate)), ToDate = toDate,
            Status = "Fetching", StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        db.DmsFyRefreshStates.Add(state);
        await db.SaveChangesAsync(ct);
        await progress($"new run: FY {state.FyStart:dd.MM.yyyy}–{state.ToDate:dd.MM.yyyy}; preparing staging tables");

        // Fresh staging tables (same columns as the live table + FyUnitKey). Only *_FyStage work tables are dropped.
        foreach (var api in FyApiOrder)
        {
            var t = GetFyTable(db, api);
            var sql = $@"
IF OBJECT_ID(N'{t.Stage}', N'U') IS NOT NULL DROP TABLE {t.Stage};
SELECT TOP 0 * INTO {t.Stage} FROM {t.Main};
ALTER TABLE {t.Stage} ADD [{FyUnitColumn}] NVARCHAR(150) NULL;
CREATE INDEX [IX_FyStage_Unit] ON {t.Stage} ([{FyUnitColumn}]);
CREATE INDEX [IX_FyStage_Key] ON {t.Stage} ([UniqueKey]);";
#pragma warning disable EF1002 // names come from the EF model, not from input
            await db.Database.ExecuteSqlRawAsync(sql, ct);
#pragma warning restore EF1002
            await FixStageShapeAsync(db, t, ct);
        }

        // Units for this run
        await db.DmsSyncCheckpoints.Where(c => c.ApiName.StartsWith(FyApiPrefix)).ExecuteDeleteAsync(ct);
        var dealers = await GetSyncDealerCodesAsync(ct);
        if (dealers.Count == 0)
        {
            await SyncAllDealersAsync();
            dealers = await GetSyncDealerCodesAsync(ct);
        }
        var perDayApis = (_config.GetSection("FyRefresh:AllDealersPerDayApis").Get<string[]>() ?? Array.Empty<string>())
            .Select(SyncApi.Normalize).Where(a => a != null && a != SyncApi.LineOrderReport).ToHashSet();   // LOR needs a dealer

        var now = DateTime.UtcNow;
        // FyRefresh:WholeRangeUnitApis (e.g. ["ServiceHistory"]): ONE ERP call per dealer for the whole range
        // (527 calls instead of 527 × months — fits the 1-hour ERP window). A dealer whose answer is too large /
        // makes the ERP fail is split automatically into smaller date windows.
        var wholeRangeApis = CfgApis("FyRefresh:WholeRangeUnitApis");
        var units = new List<DmsSyncCheckpoint>();
        foreach (var api in FyApiOrder)
        {
            var tStart = TableRangeStart(api, state.ToDate);
            if (perDayApis.Contains(api))
            {
                for (var d = tStart; d <= state.ToDate; d = d.AddDays(1))
                    units.Add(NewUnit(api, "", d, d, now));
            }
            else if (wholeRangeApis.Contains(api))
            {
                foreach (var dealer in dealers) units.Add(NewUnit(api, dealer, tStart, state.ToDate, now));
            }
            else
            {
                for (var m = tStart; m <= state.ToDate; m = m.AddMonths(1))
                {
                    var end = m.AddMonths(1).AddDays(-1);
                    if (end > state.ToDate) end = state.ToDate;
                    foreach (var dealer in dealers) units.Add(NewUnit(api, dealer, m, end, now));
                }
            }
        }
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        foreach (var chunk in units.Chunk(1000))
        {
            db.DmsSyncCheckpoints.AddRange(chunk);
            await db.SaveChangesAsync(ct);
            foreach (var u in chunk) db.Entry(u).State = EntityState.Detached;
        }
        db.ChangeTracker.AutoDetectChangesEnabled = true;

        _logger.LogInformation("FY refresh {from:dd.MM.yyyy}–{to:dd.MM.yyyy}: {n} ERP unit(s) planned ({d} dealers; all-dealer per-day APIs: {pd}).",
            state.FyStart, state.ToDate, units.Count, dealers.Count, perDayApis.Count == 0 ? "none" : string.Join(",", perDayApis));
        return state;
    }

    // A run planned with month-wise units (e.g. before FyRefresh:WholeRangeUnitApis was extended) is switched to
    // ONE unit per dealer for tables not replaced yet — 527 ERP calls instead of 1054+, so it fits the ERP windows.
    private async Task ReplanWholeRangeApisAsync(AppDbContext db, DmsFyRefreshState state, DateOnly today,
                                                 Func<string, Task> progress, CancellationToken ct)
    {
        var whole = CfgApis("FyRefresh:WholeRangeUnitApis");
        var swapped = (state.SwappedTables ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        List<string>? dealers = null;
        foreach (var api in FyApiOrder.Where(a => whole.Contains(a) && !swapped.Contains(a)))
        {
            var perDealer = await db.DmsSyncCheckpoints.AsNoTracking()
                .Where(c => c.ApiName == FyApiPrefix + api && c.DealerCode != "")
                .GroupBy(c => c.DealerCode).Select(g => g.Count()).ToListAsync(ct);
            if (perDealer.Count == 0 || perDealer.Max() <= 1) continue;    // already one unit per dealer

            var toDate = IncludeToday ? today : today.AddDays(-1);
            var tStart = TableRangeStart(api, toDate);
            await progress($"{api}: switching to one ERP call per dealer ({tStart:dd.MM.yyyy}–{toDate:dd.MM.yyyy})");
            dealers ??= await GetSyncDealerCodesAsync(ct);
            var t = GetFyTable(db, api);
#pragma warning disable EF1002 // name comes from the EF model
            await db.Database.ExecuteSqlRawAsync($"TRUNCATE TABLE {t.Stage};", ct);
#pragma warning restore EF1002
            await db.DmsSyncCheckpoints.Where(c => c.ApiName == FyApiPrefix + api).ExecuteDeleteAsync(ct);
            var now = DateTime.UtcNow;
            var units = dealers.Select(d => NewUnit(api, d, tStart, toDate, now)).ToList();
            db.DmsSyncCheckpoints.AddRange(units);
            await db.SaveChangesAsync(ct);
            foreach (var u in units) db.Entry(u).State = EntityState.Detached;
            _logger.LogInformation("FY refresh — {api}: re-planned as {n} dealer unit(s) {from:dd.MM.yyyy}–{to:dd.MM.yyyy}.", api, units.Count, tStart, toDate);
        }
    }

    // FyRefresh:EveryWindowApis (e.g. ["ServiceHistory"]): these tables are fetched and replaced again in EVERY ERP
    // window (07–08 and 20–21), even while the other tables of the same run are still being fetched. When such a
    // table was already replaced with data fetched before the current window started, its units are re-planned
    // up to TODAY and it is fetched first again. Delete + insert by UniqueKey in one transaction → never duplicates.
    private async Task RefreshEveryWindowApisAsync(AppDbContext db, DmsFyRefreshState state, DateOnly today,
                                                   Func<string, Task> progress, CancellationToken ct)
    {
        var apis = CfgApis("FyRefresh:EveryWindowApis");
        if (apis.Count == 0) return;
        var winStart = ErpWindow.CurrentWindowStartUtc(_config, DateTime.UtcNow);
        var swapped = (state.SwappedTables ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        var toDate = IncludeToday ? today : today.AddDays(-1);
        var wholeRangeApis = CfgApis("FyRefresh:WholeRangeUnitApis");
        List<string>? dealers = null;

        foreach (var api in FyApiOrder.Where(apis.Contains))
        {
            if (!swapped.Contains(api)) continue;   // not replaced yet in this run → it is being fetched anyway
            var lastFetch = await db.DmsSyncCheckpoints.AsNoTracking()
                .Where(c => c.ApiName == FyApiPrefix + api).MaxAsync(c => c.CompletedAt, ct);
            if (lastFetch != null && winStart != null && lastFetch >= winStart) continue;   // already fresh in this window

            await progress($"{api}: refreshing again in this ERP window (range up to {toDate:dd.MM.yyyy})");
            dealers ??= await GetSyncDealerCodesAsync(ct);
            var t = GetFyTable(db, api);
#pragma warning disable EF1002 // name comes from the EF model
            await db.Database.ExecuteSqlRawAsync($"TRUNCATE TABLE {t.Stage};", ct);
#pragma warning restore EF1002
            await db.DmsSyncCheckpoints.Where(c => c.ApiName == FyApiPrefix + api).ExecuteDeleteAsync(ct);

            var now = DateTime.UtcNow; var tStart = TableRangeStart(api, toDate);
            var units = new List<DmsSyncCheckpoint>();
            if (wholeRangeApis.Contains(api))
                foreach (var d in dealers) units.Add(NewUnit(api, d, tStart, toDate, now));
            else
                for (var m = tStart; m <= toDate; m = m.AddMonths(1))
                {
                    var end = m.AddMonths(1).AddDays(-1); if (end > toDate) end = toDate;
                    foreach (var d in dealers) units.Add(NewUnit(api, d, m, end, now));
                }
            db.DmsSyncCheckpoints.AddRange(units);
            await db.SaveChangesAsync(ct);
            foreach (var u in units) db.Entry(u).State = EntityState.Detached;

            swapped.Remove(api);
            state.SwappedTables = string.Join(",", swapped);
            state.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("FY refresh — {api}: {n} unit(s) re-planned for this ERP window ({from:dd.MM.yyyy}–{to:dd.MM.yyyy}).",
                api, units.Count, tStart, toDate);
        }
    }

    // SELECT INTO copies computed columns as ordinary NOT NULL columns (DMS_ServiceHistory.JobStatus) and keeps
    // NOT NULL on columns the sync never fills — bulk copy then fails. The staging table only needs the
    // columns the sync writes: drop every other column (except Id and FyUnitKey). Idempotent.
    private async Task FixStageShapeAsync(AppDbContext db, FyTableInfo t, CancellationToken ct)
    {
        var keep = t.Columns.Select(c => c.Column).Append("Id").Append(FyUnitColumn)
                    .Select(c => c.Replace("'", "''")).ToList();
        var list = string.Join(",", keep.Select(c => $"N'{c}'"));
        var sql = $@"
DECLARE @sql NVARCHAR(MAX) = N'';
SELECT @sql = @sql + N'ALTER TABLE {t.Stage} DROP COLUMN ' + QUOTENAME(c.name) + N';'
FROM sys.columns c
WHERE c.object_id = OBJECT_ID(N'{t.Stage}') AND c.name NOT IN ({list});
IF LEN(@sql) > 0 EXEC sp_executesql @sql;";
#pragma warning disable EF1002 // names come from the EF model, not from input
        await db.Database.ExecuteSqlRawAsync(sql, ct);
#pragma warning restore EF1002
    }

    private static DmsSyncCheckpoint NewUnit(string api, string dealer, DateOnly from, DateOnly to, DateTime now) => new()
    {
        ApiName = FyApiPrefix + api, DealerCode = dealer, PeriodStart = from, PeriodEnd = to,
        Status = SyncCheckpointStatus.Pending, CreatedAt = now, UpdatedAt = now
    };

    private sealed record FyFetchResult(int Fetched, string? StopReason, bool Fatal);

    // Fetch all pending units of one table into staging. Two passes: failed units get one more try at the end.
    private async Task<FyFetchResult> FetchFyUnitsAsync(string api, FyTableInfo table, DmsFyRefreshState state, CancellationToken ct,
                                                       DateTime? erpDeadlineUtc = null)
    {
        const string windowEnded = "ERP window ended — remaining units continue in the next ERP window";
        var maxAttempts      = Math.Max(1, _config.GetValue("HistoricalSync:MaxAttemptsPerPeriod", 5));
        var unavailableLimit = Math.Max(1, _config.GetValue("HistoricalSync:ErpUnavailableConsecutiveLimit", 3));
        var coolDown         = TimeSpan.FromMinutes(Math.Max(1, _config.GetValue("HistoricalSync:ErpCoolDownMinutes", 10)));
        var maxCoolDowns     = Math.Max(0, _config.GetValue("HistoricalSync:MaxCoolDownsPerRun", 3));
        int fetched = 0, consecutive = 0, coolDowns = 0;

        for (var pass = 1; pass <= 2; pass++)
        {
            List<DmsSyncCheckpoint> work;
            using (var scope = _scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                work = await db.DmsSyncCheckpoints.AsNoTracking()
                    .Where(c => c.ApiName == FyApiPrefix + api && c.Status != SyncCheckpointStatus.Completed && c.Attempts < maxAttempts)
                    .OrderBy(c => c.PeriodStart).ThenBy(c => c.DealerCode)
                    .ToListAsync(ct);
            }
            if (work.Count == 0) break;
            _logger.LogInformation("FY refresh — {api}: {n} unit(s) to fetch (pass {p}).", api, work.Count, pass);

            var done = 0;
            foreach (var cp in work)
            {
                ct.ThrowIfCancellationRequested();
                var wEnd = ErpWindow.CurrentWindowEndUtc(_config, DateTime.UtcNow);
                if ((erpDeadlineUtc.HasValue && DateTime.UtcNow >= erpDeadlineUtc.Value)
                    || wEnd == null || DateTime.UtcNow >= wEnd.Value - ErpWindow.StopBeforeEnd)
                    return new FyFetchResult(fetched, windowEnded, true);
                var r = await ProcessFyUnitAsync(api, table, cp, ct);
                if (r.WindowClosed)
                    return new FyFetchResult(fetched, "ERP time window closed (ERP: \"Invalid time period\") — remaining units continue in the next ERP window", true);
                fetched += r.Fetched;
                if (r.Error == null) consecutive = 0;
                else
                {
                    if (r.AuthError) return new FyFetchResult(fetched, "ERP refused authorization — run stopped", true);
                    if (r.ErpUnavailable && ++consecutive >= unavailableLimit)
                    {
                        // Short ERP windows: do not spend the window waiting for one broken report endpoint —
                        // move on to the next report; this one's remaining units are retried next window.
                        if (ErpWindow.IsRestricted(_config))
                            return new FyFetchResult(fetched,
                                "ERP unavailable for this report — skipped to the next report; remaining units retried in the next ERP window", false);
                        if (coolDowns >= maxCoolDowns)
                            return new FyFetchResult(fetched, "ERP unavailable repeatedly — fetching stopped, resumes on the next attempt", true);
                        if (erpDeadlineUtc.HasValue && DateTime.UtcNow + coolDown >= erpDeadlineUtc.Value)
                            return new FyFetchResult(fetched, "ERP unavailable — no time left in this ERP window, continues in the next one", true);
                        coolDowns++;
                        _logger.LogWarning("FY refresh — ERP unavailable {n}x in a row; pausing {m} min.", consecutive, coolDown.TotalMinutes);
                        await Task.Delay(coolDown, ct);
                        consecutive = 0;
                    }
                }
                if (++done % 50 == 0)
                    _logger.LogInformation("FY refresh — {api}: {done}/{n} unit(s) processed (pass {p}).", api, done, work.Count, pass);
            }
        }
        return new FyFetchResult(fetched, null, false);
    }

    private async Task<PeriodResult> ProcessFyUnitAsync(string api, FyTableInfo table, DmsSyncCheckpoint cp, CancellationToken ct)
    {
        var unitKey = $"{api}|{cp.DealerCode}|{cp.PeriodStart:yyyyMMdd}";
        var now = DateTime.UtcNow;
        await UpdateCheckpointAsync(cp.Id, s => s
            .SetProperty(c => c.Status, SyncCheckpointStatus.InProgress)
            .SetProperty(c => c.Attempts, c => c.Attempts + 1)
            .SetProperty(c => c.StartedAt, now)
            .SetProperty(c => c.UpdatedAt, now), ct);

        var counts = new UpsertCounts();
        try
        {
            // A unit interrupted half-way left some rows in staging — remove them before fetching again.
            using (var scope = _scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
#pragma warning disable EF1002
                await db.Database.ExecuteSqlRawAsync($"DELETE FROM {table.Stage} WHERE [{FyUnitColumn}] = {{0}}", new object[] { unitKey }, ct);
#pragma warning restore EF1002
            }

            var token = await _erpApi.GetValidTokenAsync();
            await FetchAndUpsertWindowAsync(api, cp.DealerCode,
                cp.PeriodStart.ToDateTime(TimeOnly.MinValue), cp.PeriodEnd.ToDateTime(TimeOnly.MinValue),
                cp.PeriodEnd, cp.DealerCode.Length > 0, token, counts, ct,
                (type, rows, _, _, c, t) => BulkCopyToStageAsync(table, type, rows, unitKey, c, t));

            var doneAt = DateTime.UtcNow;
            await UpdateCheckpointAsync(cp.Id, s => s
                .SetProperty(c => c.Status, SyncCheckpointStatus.Completed)
                .SetProperty(c => c.RecordsFetched, counts.Fetched)
                .SetProperty(c => c.RecordsInserted, counts.Inserted)
                .SetProperty(c => c.RecordsSkipped, counts.Skipped)
                .SetProperty(c => c.LastError, (string?)null)
                .SetProperty(c => c.CompletedAt, doneAt)
                .SetProperty(c => c.UpdatedAt, doneAt), CancellationToken.None);
            return new PeriodResult(counts.Fetched, counts.Inserted, 0, 0, counts.Skipped, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   // unit stays InProgress → fetched again on resume (its staged rows are deleted first)
        }
        catch (ErpWindowClosedException wex)
        {
            // Outside the ERP time window: unit back to Pending (attempt not counted), resumes next window.
            try
            {
                var at = DateTime.UtcNow;
                await UpdateCheckpointAsync(cp.Id, s => s
                    .SetProperty(c => c.Status, SyncCheckpointStatus.Pending)
                    .SetProperty(c => c.Attempts, c => c.Attempts > 0 ? c.Attempts - 1 : 0)
                    .SetProperty(c => c.LastError, Trunc(wex.Message, 1900))
                    .SetProperty(c => c.UpdatedAt, at), CancellationToken.None);
            }
            catch (Exception saveEx) { _logger.LogError(saveEx, "Could not reset FY unit {id}", cp.Id); }
            return new PeriodResult(counts.Fetched, 0, 0, 0, 0, wex.Message, ErpUnavailable: true, WindowClosed: true);
        }
        catch (Exception ex)
        {
            var msg = Trunc(ex is ErpUnavailableException or ErpAuthorizationException or ErpInvalidResponseException or ErpServerErrorException
                ? ex.Message : (ex.InnerException?.Message ?? ex.Message), 1900);
            _logger.LogWarning("FY refresh {api} {from:dd.MM.yyyy} dealer '{dc}' FAILED: {msg}", api, cp.PeriodStart, cp.DealerCode, msg);
            var failedAt = DateTime.UtcNow;
            try
            {
                await UpdateCheckpointAsync(cp.Id, s => s
                    .SetProperty(c => c.Status, SyncCheckpointStatus.Failed)
                    .SetProperty(c => c.LastError, msg)
                    .SetProperty(c => c.UpdatedAt, failedAt), CancellationToken.None);
            }
            catch (Exception saveEx) { _logger.LogError(saveEx, "Could not record FY unit failure {id}", cp.Id); }
            return new PeriodResult(counts.Fetched, 0, 0, 0, 0, msg,
                AuthError: ex is ErpAuthorizationException || IsErpAuthError(ex.Message),
                ErpUnavailable: ex is ErpUnavailableException or ErpServerErrorException);
        }
    }

    // Rows of one ERP window → staging table, via SqlBulkCopy (fast, constant memory, no change tracking).
    private async Task BulkCopyToStageAsync(FyTableInfo table, Type type, System.Collections.IList rows, string unitKey,
                                            UpsertCounts counts, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        var list = rows.Cast<IErpSyncRow>().GroupBy(r => r.UniqueKey ?? Guid.NewGuid().ToString(), StringComparer.Ordinal)
                       .Select(g => g.Last()).ToList();
        counts.Skipped += rows.Count - list.Count;
        rows.Clear();

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var meta = RowMeta.For(db, type);
        var now = DateTime.UtcNow;

        using var dt = new DataTable();
        foreach (var c in table.Columns)
            dt.Columns.Add(c.Column, c.ClrType == typeof(DateOnly) ? typeof(DateTime) : c.ClrType);
        dt.Columns.Add(FyUnitColumn, typeof(string));

        foreach (var r in list)
        {
            r.RowHash = meta.Hash(r);
            r.CreatedAt = now;
            r.UpdatedAt = now;
            var values = new object[table.Columns.Count + 1];
            for (int i = 0; i < table.Columns.Count; i++)
            {
                var v = table.Columns[i].Prop.GetValue(r);
                values[i] = v switch
                {
                    null => DBNull.Value,
                    DateOnly d => d.ToDateTime(TimeOnly.MinValue),
                    _ => v
                };
            }
            values[^1] = unitKey;
            dt.Rows.Add(values);
        }

        var conn = (SqlConnection)db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);
        using var bulk = new SqlBulkCopy(conn) { DestinationTableName = table.Stage, BulkCopyTimeout = 600, BatchSize = 5000 };
        foreach (DataColumn c in dt.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        await bulk.WriteToServerAsync(dt, ct);
        counts.Inserted += list.Count;
    }

    private sealed record FySwapResult(int Deleted, int Inserted, string? Error);

    private async Task<FySwapResult> SwapFyTableAsync(AppDbContext db, FyTableInfo t, DmsFyRefreshState state, DateOnly rangeStart,
                                                      string newSwapped, bool partial, CancellationToken ct, DateOnly? rangeEnd = null)
    {
        var fyStart = rangeStart; var toDate = rangeEnd ?? state.ToDate;
        var minRatio  = _config.GetValue("FyRefresh:MinRowRatio", 0.5);
        var maxOutside = _config.GetValue("FyRefresh:MaxOutOfRangeRatio", 0.02);
        var conn = (SqlConnection)db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync(ct);

        SqlCommand Cmd(string sql, int timeout = 600)
        {
            var c = new SqlCommand(sql, conn) { CommandTimeout = timeout };
            c.Parameters.Add("@fy", SqlDbType.Date).Value = fyStart.ToDateTime(TimeOnly.MinValue);
            c.Parameters.Add("@to", SqlDbType.Date).Value = toDate.ToDateTime(TimeOnly.MinValue);
            c.Parameters.Add("@fyApi", SqlDbType.NVarChar, 100).Value = FyApiPrefix + t.Api;
            c.Parameters.Add("@api", SqlDbType.NVarChar, 100).Value = t.Api;
            c.Parameters.Add("@done", SqlDbType.NVarChar, 20).Value = SyncCheckpointStatus.Completed;
            c.Parameters.Add("@stateId", SqlDbType.Int).Value = state.Id;
            c.Parameters.Add("@swapped", SqlDbType.NVarChar, 200).Value = newSwapped;
            return c;
        }

        // Checkpoint / state tables from the EF model.
        var cpT = Tbl(db, typeof(DmsSyncCheckpoint)); var stT = Tbl(db, typeof(DmsFyRefreshState));
        string Col(Type type, string prop) => Tbl(db, type).Col(prop);
        var cpApi = Col(typeof(DmsSyncCheckpoint), nameof(DmsSyncCheckpoint.ApiName));
        var cpDealer = Col(typeof(DmsSyncCheckpoint), nameof(DmsSyncCheckpoint.DealerCode));
        var cpFrom = Col(typeof(DmsSyncCheckpoint), nameof(DmsSyncCheckpoint.PeriodStart));
        var cpTo = Col(typeof(DmsSyncCheckpoint), nameof(DmsSyncCheckpoint.PeriodEnd));
        var cpStatus = Col(typeof(DmsSyncCheckpoint), nameof(DmsSyncCheckpoint.Status));
        // Dealer column of the data table (VehicleDispatches has none → a failed unit keeps the whole period).
        var mainDealer = db.Model.FindEntityType(FyEntity(t.Api))!.FindProperty("DealerCode") != null
            ? Col(FyEntity(t.Api), "DealerCode") : null;

        // Partial replace: rows of the units that could not be fetched are kept (not deleted).
        var dealerMatch = mainDealer == null ? "" : $" AND (u.[{cpDealer}] = N'' OR u.[{cpDealer}] = m.[{mainDealer}])";
        string Keep(string dc) => !partial ? "" : $@"
   AND NOT EXISTS (SELECT 1 FROM {cpT.Name} u WHERE u.[{cpApi}] = @fyApi AND u.[{cpStatus}] <> @done{dealerMatch}
                   AND {dc} >= u.[{cpFrom}] AND {dc} <= u.[{cpTo}])";
        // …and their partially staged rows (windows fetched before the unit failed) are not used.
        var dropFailedStage = !partial ? "" : $@"
DELETE s FROM {t.Stage} s
 WHERE EXISTS (SELECT 1 FROM {cpT.Name} u WHERE u.[{cpApi}] = @fyApi AND u.[{cpStatus}] <> @done
               AND s.[{FyUnitColumn}] = @api + N'|' + u.[{cpDealer}] + N'|' + CONVERT(CHAR(8), u.[{cpFrom}], 112));";

        if (partial)
            await using (var c = Cmd(dropFailedStage)) await c.ExecuteNonQueryAsync(ct);

        // Which date column does the ERP filter on? The configured one is checked first; if too many fetched rows
        // fall outside the FY range on it, every other DATE column is measured and the one whose values are all
        // inside the range is used (e.g. VDR: SaleDate is empty for unsold vehicles, InvoiceDate is the filter).
        var candidates = new[] { t.DateColumn }.Concat(t.DateColumns.Where(d => d != t.DateColumn)).ToList();
        var outsideSql = string.Join(",\n  ", candidates.Select(d =>
            $"(SELECT COUNT(*) FROM {t.Stage} WHERE [{d}] IS NULL OR [{d}] < @fy OR [{d}] > @to)"));
        long staged; var outsideBy = new Dictionary<string, long>();
        await using (var c = Cmd($@"
SELECT
  (SELECT COUNT(*) FROM (SELECT UniqueKey, ROW_NUMBER() OVER (PARTITION BY UniqueKey ORDER BY Id DESC) rn FROM {t.Stage}) x
     WHERE x.UniqueKey IS NULL OR x.rn = 1),
  {outsideSql};"))
        await using (var rd = await c.ExecuteReaderAsync(ct))
        {
            await rd.ReadAsync(ct);
            staged = Convert.ToInt64(rd[0]);
            for (int i = 0; i < candidates.Count; i++) outsideBy[candidates[i]] = Convert.ToInt64(rd[i + 1]);
        }

        var dateColumn = t.DateColumn;
        if (staged > 0 && outsideBy[dateColumn] > staged * maxOutside)
        {
            var best = candidates.OrderBy(d => outsideBy[d]).ThenBy(d => candidates.IndexOf(d)).First();
            if (outsideBy[best] > staged * maxOutside)
                return new FySwapResult(0, 0,
                    $"no date column matches the ERP range (best: {best}, {outsideBy[best]} of {staged} rows outside " +
                    $"{fyStart:dd.MM.yyyy}–{toDate:dd.MM.yyyy}). Previous data kept");
            _logger.LogWarning("FY refresh — {api}: {cfg} has {o} of {n} rows outside the FY range; using {best} " +
                               "(all rows inside) as the FY date. Set FyRefresh:DateColumns:{api} = \"{bestProp}\" to make it permanent.",
                t.Api, dateColumn, outsideBy[dateColumn], staged, best, t.Api, best);
            dateColumn = best;
        }

        var dc = $"m.[{dateColumn}]";
        long existing;
        await using (var c = Cmd($"SELECT COUNT(*) FROM {t.Main} m WHERE {dc} >= @fy AND {dc} <= @to{Keep(dc)};"))
            existing = Convert.ToInt64(await c.ExecuteScalarAsync(ct));

        if (existing > 0 && staged < existing * minRatio)
            return new FySwapResult(0, 0,
                $"only {staged} row(s) fetched vs {existing} in the table for this FY (< {minRatio:P0}, FyRefresh:MinRowRatio) — looks like an incomplete ERP answer; previous data kept");

        var cols = string.Join(", ", t.Columns.Select(c => $"[{c.Column}]"));

        // Columns the ERP does not send (ServiceHistory.RepairType/CompletionDate, LOR.MaterialCode/MaterialDate,
        // filled by uploads / other APIs) and the original CreatedAt are carried over from the row being
        // replaced (same UniqueKey) — otherwise every nightly replace would wipe them for the whole FY.
        var keepCols = t.Columns.Where(c => RowMeta.NotFromErp.Contains(c.Prop.Name) && c.Prop.Name != "UniqueKey"
                                            && c.Prop.Name != "RowHash" && c.Prop.Name != "UpdatedAt" && c.Prop.Name != "Id")
                                .Select(c => c.Column).ToList();
        var createdCol = t.Columns.Where(x => x.Prop.Name == "CreatedAt").Select(x => x.Column).FirstOrDefault();
        var carryOver = keepCols.Count == 0 ? "" : $@"
UPDATE s SET {string.Join(", ", keepCols.Select(c => c == createdCol
                                                     ? $"s.[{c}] = COALESCE(m.[{c}], s.[{c}])"
                                                     : $"s.[{c}] = COALESCE(s.[{c}], m.[{c}])"))}
FROM {t.Stage} s JOIN {t.Main} m ON m.UniqueKey = s.UniqueKey
WHERE s.UniqueKey IS NOT NULL;";

        var swapSql = $@"
SET XACT_ABORT ON;
DECLARE @del1 INT, @del2 INT, @ins INT;
BEGIN TRANSACTION;{carryOver}
DELETE m FROM {t.Main} m WHERE {dc} >= @fy AND {dc} <= @to{Keep(dc)};
SET @del1 = @@ROWCOUNT;
DELETE m FROM {t.Main} m
 WHERE m.UniqueKey IS NOT NULL AND EXISTS (SELECT 1 FROM {t.Stage} s WHERE s.UniqueKey = m.UniqueKey);
SET @del2 = @@ROWCOUNT;
INSERT INTO {t.Main} ({cols})
SELECT {cols} FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY UniqueKey ORDER BY Id DESC) AS __rn FROM {t.Stage}) x
 WHERE x.UniqueKey IS NULL OR x.__rn = 1;
SET @ins = @@ROWCOUNT;
-- progress is recorded in the SAME transaction: a crash right after COMMIT can never re-run this replace
UPDATE {stT.Name} SET [{Col(typeof(DmsFyRefreshState), nameof(DmsFyRefreshState.SwappedTables))}] = @swapped,
       [{Col(typeof(DmsFyRefreshState), nameof(DmsFyRefreshState.UpdatedAt))}] = SYSUTCDATETIME()
 WHERE [{Col(typeof(DmsFyRefreshState), nameof(DmsFyRefreshState.Id))}] = @stateId;
COMMIT TRANSACTION;
SELECT @del1 + @del2, @ins;";
        try
        {
            await using var c = Cmd(swapSql, timeout: Math.Max(300, _config.GetValue("FyRefresh:SwapTimeoutSeconds", 3600)));
            await using var rd = await c.ExecuteReaderAsync(ct);
            await rd.ReadAsync(ct);
            var deleted = Convert.ToInt32(rd[0]); var inserted = Convert.ToInt32(rd[1]);
            await rd.CloseAsync();

            // free the staging space of this table (work table only)
            await using (var tr = new SqlCommand($"TRUNCATE TABLE {t.Stage};", conn) { CommandTimeout = 300 })
                await tr.ExecuteNonQueryAsync(CancellationToken.None);

            _logger.LogInformation("FY refresh — {api}: replaced {del} row(s) with {ins} fresh row(s) ({from:dd.MM.yyyy}–{to:dd.MM.yyyy}).",
                t.Api, deleted, inserted, fyStart, toDate);
            return new FySwapResult(deleted, inserted, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // XACT_ABORT + no COMMIT reached → SQL Server rolled the whole replacement back.
            _logger.LogError(ex, "FY refresh — {api}: replacement rolled back, previous data kept.", t.Api);
            return new FySwapResult(0, 0, "database error during replace, rolled back, previous data kept: " + Trunc(ex.Message, 300));
        }
    }

    // Audit: one summary row per table + one "Skipped" row per dealer unit that is not fetched (why = its last error).
    private async Task AuditFyTableAsync(AppDbContext db, string api, DmsFyRefreshState state, string status, int saved,
                                         string message, DateOnly? rangeStart = null)
    {
        if (_audit == null) return;
        try
        {
            var units = await db.DmsSyncCheckpoints.AsNoTracking()
                .Where(c => c.ApiName == FyApiPrefix + api)
                .Select(c => new { c.DealerCode, c.PeriodStart, c.PeriodEnd, c.Status, c.RecordsFetched, c.Attempts, c.LastError })
                .ToListAsync(CancellationToken.None);
            var from = rangeStart ?? (units.Count > 0 ? units.Min(u => u.PeriodStart) : state.FyStart);
            var fetched = units.Where(u => u.Status == SyncCheckpointStatus.Completed).Sum(u => (long)u.RecordsFetched);
            var notDone = units.Where(u => u.Status != SyncCheckpointStatus.Completed).ToList();
            await _audit.LogAsync(api, "TABLE", null, from, units.Count > 0 ? units.Max(u => u.PeriodEnd) : state.ToDate, status, (int)Math.Min(int.MaxValue, fetched), saved, 0,
                $"{message} | units: {units.Count - notDone.Count} done, {notDone.Count} not done", "FyRefresh");
            var max = Math.Max(0, _config.GetValue("Audit:MaxSkippedRowsPerTable", 1000));
            foreach (var u in notDone.Take(max))
                await _audit.LogAsync(api, ErpEndpoint(api), string.IsNullOrEmpty(u.DealerCode) ? "ALL" : u.DealerCode,
                    u.PeriodStart, u.PeriodEnd, "Skipped", 0, 0, 0,
                    $"{u.Status}, attempts {u.Attempts}: {u.LastError ?? "not fetched yet (ERP window ended before this unit)"}", "FyRefresh");
        }
        catch (Exception ex) { _logger.LogDebug("FY audit skipped: {msg}", ex.Message); }
    }

    private sealed record TblInfo(string Name, Func<string, string> Col);
    private static TblInfo Tbl(AppDbContext db, Type type)
    {
        var et = db.Model.FindEntityType(type)!;
        var store = StoreObjectIdentifier.Table(et.GetTableName()!, et.GetSchema());
        return new TblInfo($"[{et.GetSchema() ?? "dbo"}].[{et.GetTableName()}]",
                           prop => et.FindProperty(prop)!.GetColumnName(store)!);
    }

    // GET api/admin/reload/fy — status of the current FY refresh.
    public async Task<object> GetFyRefreshStatusAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var last = await db.DmsFyRefreshStates.AsNoTracking().OrderByDescending(s => s.Id).Take(5).ToListAsync(ct);
        var units = await db.DmsSyncCheckpoints.AsNoTracking()
            .Where(c => c.ApiName.StartsWith(FyApiPrefix))
            .GroupBy(c => new { c.ApiName, c.Status })
            .Select(g => new { g.Key.ApiName, g.Key.Status, Units = g.Count(), Rows = g.Sum(x => (long)x.RecordsFetched) })
            .OrderBy(x => x.ApiName).ThenBy(x => x.Status)
            .ToListAsync(ct);
        return new { runs = last, units };
    }
}
