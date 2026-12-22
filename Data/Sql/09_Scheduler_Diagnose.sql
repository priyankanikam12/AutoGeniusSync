/* =====================================================================
   09_Scheduler_Diagnose.sql — why did a window (07-08 / 20-21 IST) not update the 4 tables?
   Run and send the 4 result sets.
   ===================================================================== */

-- 1) Every FY run attempt of the last 4 days (IST), with its result / reason
SELECT TOP 100 Id, DATEADD(MINUTE,330,StartedAt) AS StartedIst, DATEADD(MINUTE,330,CompletedAt) AS EndedIst,
       Status, RecordsFetched, RecordsInserted, LEFT(ErrorMessage, 600) AS Message
FROM dbo.DMS_SyncLog
WHERE SyncType = 'FyRefresh' AND StartedAt >= DATEADD(DAY,-4,SYSUTCDATETIME())
ORDER BY Id DESC;

-- 2) FY runs: which tables were replaced, when
SELECT TOP 10 Id, RunDate, FyStart, ToDate, Status, SwappedTables,
       DATEADD(MINUTE,330,StartedAt) AS StartedIst, DATEADD(MINUTE,330,CompletedAt) AS CompletedIst,
       DATEADD(MINUTE,330,UpdatedAt) AS UpdatedIst, LEFT(Notes, 800) AS Notes
FROM dbo.DMS_FyRefreshState ORDER BY Id DESC;

-- 3) Per window: ERP calls, rows, failures (audit log)
SELECT CAST(DATEADD(MINUTE,330,CreatedAt) AS date) AS DayIst,
       CASE WHEN DATEPART(HOUR, DATEADD(MINUTE,330,CreatedAt)) < 12 THEN 'Morning' ELSE 'Evening' END AS Win,
       ApiName, Status, COUNT(*) AS Calls, SUM(RowsFetched) AS RowsFetched,
       MIN(DATEADD(MINUTE,330,CreatedAt)) AS FirstIst, MAX(DATEADD(MINUTE,330,CreatedAt)) AS LastIst
FROM dbo.DMS_SyncAuditLog
WHERE ApiName <> 'JobReport' AND CreatedAt >= DATEADD(DAY,-4,SYSUTCDATETIME())
GROUP BY CAST(DATEADD(MINUTE,330,CreatedAt) AS date),
         CASE WHEN DATEPART(HOUR, DATEADD(MINUTE,330,CreatedAt)) < 12 THEN 'Morning' ELSE 'Evening' END, ApiName, Status
ORDER BY DayIst DESC, Win, ApiName, Status;

-- 4) Table results (replaced / not replaced) and the latest errors
SELECT TOP 40 DATEADD(MINUTE,330,CreatedAt) AS AtIst, ApiName, Endpoint, Status, FromDate, ToDate, RowsFetched, RowsSaved,
       LEFT(ErrorMessage, 400) AS Reason
FROM dbo.DMS_SyncAuditLog
WHERE ApiName <> 'JobReport' AND (Endpoint = 'TABLE' OR Status IN ('Failed','WindowClosed'))
ORDER BY Id DESC;
