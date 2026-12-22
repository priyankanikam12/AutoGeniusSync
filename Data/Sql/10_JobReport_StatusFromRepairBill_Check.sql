/* =====================================================================
   10_JobReport_StatusFromRepairBill_Check.sql — run BEFORE the backfill
   ===================================================================== */
-- a) Which status values does Cogxim use? (JobReport:ClosedStatus must be one of the "closed" values)
SELECT JobStatus, COUNT(*) AS JobCards FROM dbo.DMS_JobReport GROUP BY JobStatus ORDER BY COUNT(*) DESC;

-- b) Is Repair Bill "uniqueKey" the Cogxim job-card id? (high MatchByJobId = yes)
SELECT COUNT(*) AS Bills,
       SUM(CASE WHEN EXISTS (SELECT 1 FROM dbo.DMS_JobReport jr
                             WHERE jr.CogximUniqueKey = CONCAT(rb.UniqueKey, UPPER(LTRIM(RTRIM(rb.DealerCode))))) THEN 1 ELSE 0 END) AS MatchByJobId,
       SUM(CASE WHEN EXISTS (SELECT 1 FROM dbo.DMS_JobReport jr
                             WHERE jr.DealerCode = rb.DealerCode AND jr.ChassisNo = rb.ChassisNo
                               AND jr.JobDate <= CAST(rb.InvoiceDate AS date)) THEN 1 ELSE 0 END) AS MatchByChassis
FROM dbo.DMS_RepairBill rb;

-- c) 20 examples: bill vs job card found by job id (check that they really belong together)
SELECT TOP 20 rb.DealerCode, rb.UniqueKey AS BillUniqueKey, rb.UniqueId AS BillUniqueId, rb.InvoiceNo, rb.InvoiceDate, rb.ChassisNo AS BillChassis,
       jr.Id AS JobReportId, jr.JobNo, jr.JobDate, jr.ChassisNo AS JobChassis, jr.JobStatus
FROM dbo.DMS_RepairBill rb
JOIN dbo.DMS_JobReport jr ON jr.CogximUniqueKey = CONCAT(rb.UniqueKey, UPPER(LTRIM(RTRIM(rb.DealerCode))))
ORDER BY rb.InvoiceDate DESC;
