/* =====================================================================
   06_SyncAuditLog.sql  —  DMS_SyncAuditLog (run ONCE before deploying)
   One row per ERP call (dealer + date range), one summary row per table
   per FY run, one "Skipped" row per dealer-date range not fetched, and
   one row per Cogxim JobReport push.
   Status values:
     Success | NoData | Split | Failed | WindowClosed           (each ERP call)
     TableReplaced | TablePartial | TableNotReplaced           (Endpoint = 'TABLE')
     Skipped                                                    (unit not fetched; reason in ErrorMessage)
     Success | PartialFailed | Failed                           (ApiName = 'JobReport', Cogxim push)
   CreatedAt is UTC; queries below show IST (+330 min).
   ===================================================================== */
IF OBJECT_ID(N'dbo.DMS_SyncAuditLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DMS_SyncAuditLog
    (
        Id           BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_DMS_SyncAuditLog PRIMARY KEY,
        RunType      NVARCHAR(50)   NULL,   -- FyRefresh:scheduler, Historical:..., CogximPush
        RunKey       NVARCHAR(40)   NULL,   -- same for all rows of one run
        ApiName      NVARCHAR(50)   NOT NULL,  -- ServiceHistory / VehicleSales / VehicleDispatches / LineOrderReport / JobReport
        Endpoint     NVARCHAR(20)   NULL,   -- djr / vsr / vdr / lor / TABLE / cogxim-push
        DealerCode   NVARCHAR(50)   NULL,   -- ALL = all-dealer call, MULTI(n) = push with n dealers
        FromDate     DATE           NULL,
        ToDate       DATE           NULL,
        Status       NVARCHAR(30)   NOT NULL,
        RowsFetched  INT            NOT NULL CONSTRAINT DF_SyncAudit_Fetched DEFAULT 0,  -- rows returned by the API
        RowsSaved    INT            NOT NULL CONSTRAINT DF_SyncAudit_Saved   DEFAULT 0,  -- rows written / staged
        DurationMs   INT            NOT NULL CONSTRAINT DF_SyncAudit_Ms      DEFAULT 0,
        ErrorMessage NVARCHAR(2000) NULL,   -- why it failed / was skipped
        CreatedAt    DATETIME2(0)   NOT NULL CONSTRAINT DF_SyncAudit_Created DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_SyncAudit_Created ON dbo.DMS_SyncAuditLog (CreatedAt);
    CREATE INDEX IX_SyncAudit_Api     ON dbo.DMS_SyncAuditLog (ApiName, Status, CreatedAt) INCLUDE (DealerCode, FromDate, ToDate, RowsFetched);
    CREATE INDEX IX_SyncAudit_Run     ON dbo.DMS_SyncAuditLog (RunKey);
END
GO

/* ---------- USEFUL QUERIES ---------- */

-- 1) Today's summary per API: calls, rows pulled, failures
SELECT ApiName, Status, COUNT(*) AS Calls, SUM(RowsFetched) AS RowsFetched, SUM(RowsSaved) AS RowsSaved,
       MIN(DATEADD(MINUTE,330,CreatedAt)) AS FirstIst, MAX(DATEADD(MINUTE,330,CreatedAt)) AS LastIst
FROM dbo.DMS_SyncAuditLog
WHERE CreatedAt >= DATEADD(MINUTE,-330, CAST(CAST(DATEADD(MINUTE,330,SYSUTCDATETIME()) AS DATE) AS DATETIME2))
GROUP BY ApiName, Status ORDER BY ApiName, Status;

-- 2) Errors: which API / dealer / dates failed and WHY (last 2 days)
SELECT TOP 500 DATEADD(MINUTE,330,CreatedAt) AS AtIst, ApiName, Endpoint, DealerCode, FromDate, ToDate, Status, ErrorMessage
FROM dbo.DMS_SyncAuditLog
WHERE Status IN ('Failed','WindowClosed','Split','Skipped','TableNotReplaced','PartialFailed')
  AND CreatedAt >= DATEADD(DAY,-2,SYSUTCDATETIME())
ORDER BY Id DESC;

-- 3) Table result per FY run (replaced or not, range, rows)
SELECT DATEADD(MINUTE,330,CreatedAt) AS AtIst, RunKey, ApiName, FromDate, ToDate, Status, RowsFetched, RowsSaved, ErrorMessage
FROM dbo.DMS_SyncAuditLog WHERE Endpoint = 'TABLE' ORDER BY Id DESC;

-- 4) Synced up to which date, per API (last successful call)
SELECT ApiName, MAX(ToDate) AS SyncedUpTo, MAX(DATEADD(MINUTE,330,CreatedAt)) AS LastSuccessIst
FROM dbo.DMS_SyncAuditLog WHERE Status IN ('Success','NoData') AND Endpoint <> 'TABLE'
GROUP BY ApiName;

-- 5) Skipped dealer-dates of the LATEST run (not fetched; previous data kept)
SELECT ApiName, DealerCode, FromDate, ToDate, ErrorMessage
FROM dbo.DMS_SyncAuditLog
WHERE Status = 'Skipped' AND RunKey = (SELECT TOP 1 RunKey FROM dbo.DMS_SyncAuditLog WHERE Status = 'Skipped' ORDER BY Id DESC)
ORDER BY ApiName, DealerCode;

-- 6) Cogxim JobReport pushes today
SELECT DATEADD(MINUTE,330,CreatedAt) AS AtIst, DealerCode, FromDate, ToDate, Status, RowsFetched AS Received, RowsSaved, ErrorMessage
FROM dbo.DMS_SyncAuditLog WHERE ApiName = 'JobReport' AND CreatedAt >= DATEADD(DAY,-1,SYSUTCDATETIME()) ORDER BY Id DESC;
