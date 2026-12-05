/* =====================================================================
   07_JobReport_CogximKey_Dealer.sql  —  run ONCE after deploying
   CogximUniqueKey = Cogxim uniqueKey + DealerCode  (675675 + CUS0967 = 675675CUS0967)
   Converts existing rows (incl. those filled by 03_Backfill). Safe to re-run.
   ===================================================================== */
-- Preview
SELECT TOP 20 Id, DealerCode, CogximUniqueKey AS OldKey,
       CogximUniqueKey + UPPER(LTRIM(RTRIM(DealerCode))) AS NewKey
FROM dbo.DMS_JobReport
WHERE CogximUniqueKey IS NOT NULL AND DealerCode IS NOT NULL AND LTRIM(RTRIM(DealerCode)) <> ''
  AND CogximUniqueKey NOT LIKE '%' + LTRIM(RTRIM(DealerCode));

BEGIN TRANSACTION;
UPDATE dbo.DMS_JobReport
   SET CogximUniqueKey = CogximUniqueKey + UPPER(LTRIM(RTRIM(DealerCode))),
       UpdatedAt = SYSUTCDATETIME()
 WHERE CogximUniqueKey IS NOT NULL AND DealerCode IS NOT NULL AND LTRIM(RTRIM(DealerCode)) <> ''
   AND CogximUniqueKey NOT LIKE '%' + LTRIM(RTRIM(DealerCode))
   AND LEN(CogximUniqueKey + LTRIM(RTRIM(DealerCode))) <= 50;
SELECT @@ROWCOUNT AS RowsUpdated;
COMMIT TRANSACTION;

-- Check: duplicates of the combined key (should be 0 rows)
SELECT CogximUniqueKey, COUNT(*) AS N FROM dbo.DMS_JobReport
WHERE CogximUniqueKey IS NOT NULL GROUP BY CogximUniqueKey HAVING COUNT(*) > 1;
