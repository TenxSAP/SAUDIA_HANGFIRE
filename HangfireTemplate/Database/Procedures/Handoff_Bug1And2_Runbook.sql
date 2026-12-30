-- ============================================================================
-- HANDOFF RUNBOOK: BUG #1 & BUG #2 (HANA STUDIO ON SGCSRVB1APP02, SCHEMA TEST)
-- ============================================================================

-- STEP 1: Read-only catalog & duplicate check
SELECT INDEX_NAME, CONSTRAINT FROM SYS.INDEXES
WHERE SCHEMA_NAME = CURRENT_SCHEMA AND TABLE_NAME = '@TNX_BGPOST1' AND INDEX_NAME LIKE '%RESDE%';

SELECT "U_RESDE" AS "DuplicatedApDocEntry", COUNT(*) AS "TimesLinked"
FROM "@TNX_BGPOST1"
WHERE COALESCE("U_RESDE", '') <> ''
GROUP BY "U_RESDE"
HAVING COUNT(*) > 1;

-- STEP 2 (CHECKPOINT): Read-only inspection of Row 26/2 & any sibling stale COMPLETED rows
SELECT "DocEntry" AS "Req", "LineId", "U_RESDE", "U_ERRCD", "U_CURSTG"
FROM "@TNX_BGPOST1"
WHERE "DocEntry" IN (25, 26)
  AND "U_DOCSTS" = 'COMPLETED'
  AND COALESCE("U_RESDE", '') <> ''
  AND (COALESCE("U_ERRCD", '') <> '' OR COALESCE("U_CURSTG", '') LIKE 'UNCERTAIN%');

-- *** STOP AND APPROVE THE EXACT ROWS ABOVE BEFORE RUNNING STEP 3 ***

-- STEP 3 (APPROVED CLEANUP): Clear stale U_ERRCD / U_CURSTG on COMPLETED rows
-- UPDATE "@TNX_BGPOST1"
-- SET "U_ERRCD" = '', "U_CURSTG" = 'POSTING_COMPLETED'
-- WHERE "U_DOCSTS" = 'COMPLETED'
--   AND COALESCE("U_RESDE", '') <> ''
--   AND (COALESCE("U_ERRCD", '') <> '' OR COALESCE("U_CURSTG", '') LIKE 'UNCERTAIN%');

-- STEP 4: Deploy updated 03_SP_TNX_BGPOST_SAVE_ONE.sql (DROP + CREATE) and start HangfireTemplate service.

-- STEP 5: Final Verification Queries (after sweeper runs)
SELECT
    C."DocEntry" AS "Req", C."LineId", C."U_SRCDE" AS "GrpoDocEntry", C."U_CARDCD" AS "CardCode",
    C."U_DOCSTS", C."U_ERRCD", C."U_CURSTG", C."U_RESDE" AS "QueueApDocEntry", C."U_RESDN" AS "QueueApDocNum",
    O."DocEntry" AS "SapOpchDocEntry", O."DocNum" AS "SapOpchDocNum", O."CANCELED"
FROM "@TNX_BGPOST1" C
LEFT JOIN "PCH1" P ON P."BaseType" = 20 AND P."BaseEntry" = C."U_SRCDE"
LEFT JOIN "OPCH" O ON O."DocEntry" = P."DocEntry" AND O."CardCode" = C."U_CARDCD" AND O."CANCELED" = 'N'
WHERE C."DocEntry" IN (25, 26)
ORDER BY C."DocEntry", C."LineId";

SELECT "U_RESDE" AS "DuplicatedApDocEntry", COUNT(*) AS "TimesLinked"
FROM "@TNX_BGPOST1"
WHERE COALESCE("U_RESDE", '') <> ''
GROUP BY "U_RESDE"
HAVING COUNT(*) > 1;
