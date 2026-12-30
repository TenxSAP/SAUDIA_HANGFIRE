-- ============================================================================
-- PROPOSAL ONLY — DO NOT EXECUTE WITHOUT EXPLICIT APPROVAL
-- File: Sql\Propose_Add_Indexes_TNX_BGPOST_Performance.sql
-- Purpose: Read-only SYS.INDEXES + row-count verification and proposed indexes
--          for @TNX_BGPOST1 (and optional check on PCH1).
-- ============================================================================

-- STEP 1: Run this READ-ONLY check on TEST (SGCSRVB1APP02) first to confirm
--         which indexes already exist and actual table row counts:
/*
SELECT "TABLE_NAME", "INDEX_NAME", "INDEX_TYPE", "COLUMN_NAME", "POSITION"
FROM "SYS"."INDEX_COLUMNS"
WHERE "SCHEMA_NAME" = CURRENT_SCHEMA
  AND "TABLE_NAME" IN ('@TNX_BGPOST', '@TNX_BGPOST1', 'OPCH', 'PCH1')
ORDER BY "TABLE_NAME", "INDEX_NAME", "POSITION";

SELECT 'OPCH' AS "Tbl", COUNT(*) AS "Rows" FROM "OPCH"
UNION ALL SELECT 'PCH1', COUNT(*) FROM "PCH1"
UNION ALL SELECT '@TNX_BGPOST', COUNT(*) FROM "@TNX_BGPOST"
UNION ALL SELECT '@TNX_BGPOST1', COUNT(*) FROM "@TNX_BGPOST1";
*/

-- STEP 2: Proposed CREATE INDEX statements (create only those missing above):

-- Supports SweepUncertainDocuments candidate scan (U_DOCSTS/U_ERRCD/U_CURSTG filters) and CLAIM_PREPARE child eligibility
CREATE INDEX "IDX_TNX_BGPOST1_STS_STG_ERR" ON "@TNX_BGPOST1" ("U_DOCSTS", "U_CURSTG", "U_ERRCD");

-- Supports SAVE_ONE recovery duplicate-link NOT EXISTS check (COALESCE(U_RESDE, '') = :vApDocEntry)
CREATE INDEX "IDX_TNX_BGPOST1_RESDE" ON "@TNX_BGPOST1" ("U_RESDE");

-- Supports CLAIM_PREPARE duplicate GRPO partitioning and OPDN/PDN1/PCH1 joins
CREATE INDEX "IDX_TNX_BGPOST1_SRCDE" ON "@TNX_BGPOST1" ("U_SRCDE");

-- Optional (only if SYS.INDEXES shows no (BaseType, BaseEntry) index AND PCH1 row count is large; verify SAP B1 policy first):
-- Supports CheckExistingSapApInvoiceBeforePost, ReconcileUncertainPostWithSap, and CLAIM_PREPARE lt_dup_exact
-- CREATE INDEX "IDX_PCH1_BASETYPE_BASEENTRY" ON "PCH1" ("BaseType", "BaseEntry");
