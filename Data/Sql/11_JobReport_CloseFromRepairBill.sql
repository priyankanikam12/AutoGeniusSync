/* =====================================================================
   11_JobReport_CloseFromRepairBill.sql
   Close OLD open job cards in DMS_JobReport from DMS_RepairBill:
       JobStatus  = 'Closed'
       JobEndDate = RepairBill.InvoiceDate
   (the live API does the same automatically after every push — this script is for history)

   Which job card belongs to a bill — SAME DEALER + SAME CHASSIS always required:
     Tier 1  bill UniqueKey or UniqueId = Cogxim job-card id (CogximUniqueKey = id + DealerCode)
     Tier 2  only for OLD job cards without a Cogxim id (CogximUniqueKey NULL): the first bill
             of that dealer + chassis on/after the job date, max 90 days later
   Confirmed on data 22.12.2026: bill UniqueKey = Cogxim job-card id (e.g. 91109CUS0277,
   same chassis, same day).
   Joining on the id ALONE is wrong: CUS0288 bill UniqueId 23862 (chassis P6DSC12SPAJ001850)
   is NOT job card 23862CUS0288 (chassis P6DSVFMSPBF009390) — different vehicle.

   1) Run as it is (@apply = 0): PREVIEW only, nothing changes.
   2) Check the list, then set @apply = 1 and run again: job cards are closed, old values
      are saved in dbo.DMS_JobReport_StatusBackup (undo query at the end).
   Change @closed if Cogxim uses another word for a closed job card.
   ===================================================================== */
DECLARE @apply   BIT          = 0;          -- 0 = preview only, 1 = update
DECLARE @closed  NVARCHAR(50) = N'Closed';
DECLARE @maxDays INT          = 90;

IF OBJECT_ID('tempdb..#map') IS NOT NULL DROP TABLE #map;

;WITH bills AS (
    SELECT rb.Id AS BillId, UPPER(LTRIM(RTRIM(rb.DealerCode))) AS Dc, UPPER(LTRIM(RTRIM(rb.ChassisNo))) AS Ch,
           CAST(rb.InvoiceDate AS date) AS InvDate, rb.InvoiceNo, rb.UniqueKey AS BillKey, rb.UniqueId AS BillId2
    FROM dbo.DMS_RepairBill rb
    WHERE rb.InvoiceDate IS NOT NULL AND LTRIM(RTRIM(ISNULL(rb.DealerCode,''))) <> ''
      AND LTRIM(RTRIM(ISNULL(rb.ChassisNo,''))) <> ''
),
k AS (   -- Tier 1: id + same chassis
    SELECT DISTINCT b.BillId, jr.Id AS JrId, b.InvDate, 1 AS Tier
    FROM bills b
    JOIN dbo.DMS_JobReport jr
      ON jr.CogximUniqueKey IN (CONCAT(b.BillKey, b.Dc), CONCAT(b.BillId2, b.Dc))
     AND UPPER(LTRIM(RTRIM(jr.ChassisNo))) = b.Ch
     AND (jr.JobDate IS NULL OR jr.JobDate <= b.InvDate)
),
c AS (   -- Tier 2: same dealer + chassis, latest job card on/before the invoice date
    SELECT b.BillId, jr.Id AS JrId, b.InvDate, 2 AS Tier,
           ROW_NUMBER() OVER (PARTITION BY b.BillId ORDER BY jr.JobDate DESC, jr.Id DESC) AS rn
    FROM bills b
    JOIN dbo.DMS_JobReport jr
      ON UPPER(LTRIM(RTRIM(jr.DealerCode))) = b.Dc
     AND UPPER(LTRIM(RTRIM(jr.ChassisNo)))  = b.Ch
     AND jr.JobDate <= b.InvDate
     AND jr.JobDate >= DATEADD(DAY, -@maxDays, b.InvDate)
     AND jr.CogximUniqueKey IS NULL      -- a job card WITH a Cogxim id is closed only by its own bill (Tier 1)
    WHERE NOT EXISTS (SELECT 1 FROM k WHERE k.BillId = b.BillId)
),
m AS (
    SELECT BillId, JrId, InvDate, Tier FROM k
    UNION ALL
    SELECT BillId, JrId, InvDate, Tier FROM c WHERE rn = 1
)
SELECT JrId, MIN(InvDate) AS InvDate, MIN(Tier) AS Tier, MIN(BillId) AS BillId
INTO #map
FROM m GROUP BY JrId;

-- ---------- STEP 1: PREVIEW (changes nothing) ----------
SELECT COUNT(*) AS JobCardsToClose,
       SUM(CASE WHEN t.Tier = 1 THEN 1 ELSE 0 END) AS ByJobId,
       SUM(CASE WHEN t.Tier = 2 THEN 1 ELSE 0 END) AS ByChassisAndDate
FROM #map t JOIN dbo.DMS_JobReport jr ON jr.Id = t.JrId
WHERE jr.JobStatus IS NULL OR LTRIM(RTRIM(jr.JobStatus)) IN ('', 'Open');

SELECT TOP 200 jr.Id, jr.DealerCode, jr.JobNo, jr.JobDate, jr.ChassisNo, jr.CogximUniqueKey,
       jr.JobStatus AS CurrentStatus, jr.JobEndDate AS CurrentEndDate,
       rb.InvoiceNo, t.InvDate AS InvoiceDate, rb.UniqueKey AS BillUniqueKey, rb.UniqueId AS BillUniqueId,
       rb.ChassisNo AS BillChassis, t.Tier
FROM #map t
JOIN dbo.DMS_JobReport jr ON jr.Id = t.JrId
JOIN dbo.DMS_RepairBill rb ON rb.Id = t.BillId
WHERE jr.JobStatus IS NULL OR LTRIM(RTRIM(jr.JobStatus)) IN ('', 'Open')
ORDER BY jr.JobDate DESC;

-- ---------- STEP 2: UPDATE (only when @apply = 1) ----------
IF OBJECT_ID(N'dbo.DMS_JobReport_StatusBackup', N'U') IS NULL
    CREATE TABLE dbo.DMS_JobReport_StatusBackup (JobReportId INT, OldStatus NVARCHAR(50), OldJobEndDate DATE,
                                                 NewStatus NVARCHAR(50), NewJobEndDate DATE, RepairBillId INT, Tier INT,
                                                 ChangedAt DATETIME2 DEFAULT SYSUTCDATETIME());
IF @apply = 1
BEGIN
    SET XACT_ABORT ON;
    BEGIN TRANSACTION;

    UPDATE jr SET
        JobStatus  = @closed,
        JobEndDate = t.InvDate,
        UpdatedAt  = SYSUTCDATETIME()
    OUTPUT deleted.Id, deleted.JobStatus, deleted.JobEndDate, inserted.JobStatus, inserted.JobEndDate, t.BillId, t.Tier, SYSUTCDATETIME()
    INTO dbo.DMS_JobReport_StatusBackup (JobReportId, OldStatus, OldJobEndDate, NewStatus, NewJobEndDate, RepairBillId, Tier, ChangedAt)
    FROM dbo.DMS_JobReport jr
    JOIN #map t ON t.JrId = jr.Id
    WHERE jr.JobStatus IS NULL OR LTRIM(RTRIM(jr.JobStatus)) IN ('', 'Open');

    SELECT @@ROWCOUNT AS JobCardsClosed;
    COMMIT TRANSACTION;
END

-- UNDO (only if needed):
-- UPDATE jr SET JobStatus = b.OldStatus, JobEndDate = b.OldJobEndDate
-- FROM dbo.DMS_JobReport jr JOIN dbo.DMS_JobReport_StatusBackup b ON b.JobReportId = jr.Id;
