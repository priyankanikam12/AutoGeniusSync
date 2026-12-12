/* =====================================================================
   08_JobReport_RemoveDuplicates.sql   (run AFTER 07_JobReport_CogximKey_Dealer.sql)
   1) Shows duplicates in DMS_JobReport
   2) Backs them up to DMS_JobReport_DupBackup_<yyyyMMddHHmm> (+ complaints backup)
   3) Keeps ONE row per job card (latest UpdatedAt/CreatedAt, then highest Id), deletes the others
      (their complaints first)
   4) Adds a UNIQUE index on CogximUniqueKey so the DB itself can never store a duplicate again
   Step 3 is in a transaction. Run step 1 first and check the output.
   ===================================================================== */

-- ---------- 1) PREVIEW ----------
-- a) same Cogxim job card (CogximUniqueKey = Cogxim uniqueKey + DealerCode) on more than one row
SELECT CogximUniqueKey, COUNT(*) AS Rows_, MIN(Id) AS MinId, MAX(Id) AS MaxId
FROM dbo.DMS_JobReport WHERE CogximUniqueKey IS NOT NULL
GROUP BY CogximUniqueKey HAVING COUNT(*) > 1 ORDER BY Rows_ DESC;

-- b) same DealerCode+JobNo+JobDate+ChassisNo (our UniqueKey) on more than one row
SELECT UniqueKey, COUNT(*) AS Rows_, MIN(Id) AS MinId, MAX(Id) AS MaxId
FROM dbo.DMS_JobReport WHERE UniqueKey IS NOT NULL
GROUP BY UniqueKey HAVING COUNT(*) > 1 ORDER BY Rows_ DESC;
GO

-- ---------- 2+3) BACKUP AND DELETE ----------
-- SAFETY: 07 must have run first. With plain Cogxim keys, two DIFFERENT dealers' job cards could share a key
-- and one would be deleted by mistake — so this stops if any key is not yet "Cogxim key + DealerCode".
IF EXISTS (SELECT 1 FROM dbo.DMS_JobReport
           WHERE CogximUniqueKey IS NOT NULL AND DealerCode IS NOT NULL AND LTRIM(RTRIM(DealerCode)) <> ''
             AND CogximUniqueKey NOT LIKE '%' + LTRIM(RTRIM(DealerCode)))
BEGIN
    RAISERROR('STOP: run 07_JobReport_CogximKey_Dealer.sql first (some CogximUniqueKey values have no DealerCode suffix).', 16, 1);
    SET NOEXEC ON;   -- nothing below runs
END
GO
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID('tempdb..#del') IS NOT NULL DROP TABLE #del;
;WITH r AS (
    SELECT Id,
           ROW_NUMBER() OVER (PARTITION BY CogximUniqueKey
                              ORDER BY COALESCE(UpdatedAt, CreatedAt) DESC, Id DESC) AS rnCk,
           ROW_NUMBER() OVER (PARTITION BY UniqueKey
                              ORDER BY COALESCE(UpdatedAt, CreatedAt) DESC, Id DESC) AS rnUk,
           CogximUniqueKey, UniqueKey
    FROM dbo.DMS_JobReport
)
SELECT Id INTO #del FROM r
WHERE (CogximUniqueKey IS NOT NULL AND rnCk > 1)
   OR (UniqueKey IS NOT NULL AND rnUk > 1);

-- backup tables with date-time in the name, e.g. DMS_JobReport_DupBackup_202612051930
DECLARE @sfx NVARCHAR(20) = FORMAT(DATEADD(MINUTE,330,SYSUTCDATETIME()), 'yyyyMMddHHmm');
DECLARE @sql NVARCHAR(MAX) =
  N'SELECT j.* INTO dbo.DMS_JobReport_DupBackup_' + @sfx + N' FROM dbo.DMS_JobReport j WHERE j.Id IN (SELECT Id FROM #del);' +
  N'SELECT c.* INTO dbo.DMS_JobReportComplaints_DupBackup_' + @sfx + N' FROM dbo.DMS_JobReportComplaints c WHERE c.JobReportId IN (SELECT Id FROM #del);';
EXEC sp_executesql @sql;
SELECT 'Backup tables: DMS_JobReport_DupBackup_' + @sfx + ' / DMS_JobReportComplaints_DupBackup_' + @sfx AS Backup_;

DELETE FROM dbo.DMS_JobReportComplaints WHERE JobReportId IN (SELECT Id FROM #del);
DELETE FROM dbo.DMS_JobReport            WHERE Id IN (SELECT Id FROM #del);
SELECT @@ROWCOUNT AS DuplicateRowsDeleted;

COMMIT TRANSACTION;
GO

-- ---------- 4) UNIQUE INDEX (DB-level guard) ----------
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.DMS_JobReport') AND name = N'IX_DMS_JobReport_CogximUniqueKey')
    DROP INDEX IX_DMS_JobReport_CogximUniqueKey ON dbo.DMS_JobReport;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.DMS_JobReport') AND name = N'UQ_DMS_JobReport_CogximUniqueKey')
    CREATE UNIQUE INDEX UQ_DMS_JobReport_CogximUniqueKey ON dbo.DMS_JobReport (CogximUniqueKey) WHERE CogximUniqueKey IS NOT NULL;
GO

-- ---------- CHECK (both must return 0 rows) ----------
SELECT CogximUniqueKey, COUNT(*) FROM dbo.DMS_JobReport WHERE CogximUniqueKey IS NOT NULL GROUP BY CogximUniqueKey HAVING COUNT(*) > 1;
SELECT UniqueKey, COUNT(*)       FROM dbo.DMS_JobReport WHERE UniqueKey IS NOT NULL       GROUP BY UniqueKey       HAVING COUNT(*) > 1;
GO
SET NOEXEC OFF;
