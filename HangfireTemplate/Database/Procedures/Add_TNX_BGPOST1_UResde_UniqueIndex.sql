-- REVIEWED SCRIPT (DO NOT AUTO-EXECUTE)
-- 1. First verify zero duplicate non-empty U_RESDE values exist:
--    SELECT "U_RESDE", COUNT(*) FROM "@TNX_BGPOST1" WHERE COALESCE("U_RESDE", '') <> '' GROUP BY "U_RESDE" HAVING COUNT(*) > 1;
-- 2. Note: SAP HANA does not support SQL Server-style filtered unique indexes (WHERE U_RESDE <> '').
--    If U_RESDE is NULL when unset (or after normalizing '' -> NULL), a standard unique index enforces uniqueness:
CREATE UNIQUE INDEX "IX_TNX_BGPOST1_URESDE_UNIQ" ON "@TNX_BGPOST1" ("U_RESDE");
