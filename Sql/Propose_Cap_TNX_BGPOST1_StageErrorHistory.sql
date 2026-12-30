-- ============================================================================
-- PROPOSAL ONLY — DO NOT EXECUTE WITHOUT EXPLICIT APPROVAL
-- File: Sql\Propose_Cap_TNX_BGPOST1_StageErrorHistory.sql
-- Purpose: Cap @TNX_BGPOST1.U_STGHST and @TNX_BGPOST1.U_ERRHST JSON arrays to
--          the most recent 10 entries in SP_TNX_BGPOST_CLAIM_PREPARE and
--          SP_TNX_BGPOST_SAVE_ONE (same signatures, same parameters).
--
-- LOST vs. GAINED:
--   LOST   : Stage/error entries older than the most recent 10 entries per line
--            are discarded from U_STGHST / U_ERRHST on the next append.
--            (Note: BackgroundApController.Lines/LineDetails return the raw
--            column strings; Views\BackgroundAp\Index.cshtml does not render
--            them. Full chronological logs remain in C:\10XLogs\Posting\.)
--   GAINED : Bounded NCLOB size per row and O(1) concatenation/rewrite cost on
--            every save regardless of how many times a line is retried.
-- ============================================================================

-- Helper function (optional, or inline in both procedures; HANA SQLScript
-- revision-safe: walks from the right across '},{' object boundaries to keep
-- at most iMaxItems (10) trailing JSON objects in an array '[...]').
CREATE FUNCTION "FN_TNX_BGPOST_CAP_JSON_ARRAY"
(
    IN iJson     NCLOB,
    IN iMaxItems INTEGER
)
RETURNS oJson NCLOB
LANGUAGE SQLSCRIPT
SQL SECURITY INVOKER
AS
BEGIN
    DECLARE vTrimmed NCLOB := TRIM(COALESCE(:iJson, TO_NCLOB('[]')));
    DECLARE vLen     INTEGER := LENGTH(:vTrimmed);
    DECLARE vPos     INTEGER := 0;
    DECLARE vCount   INTEGER := 1;
    DECLARE vCutPos  INTEGER := 0;

    IF :iMaxItems <= 0 THEN
        oJson := TO_NCLOB('[]');
        RETURN;
    END IF;

    IF :vLen <= 2 OR LEFT(:vTrimmed, 1) <> '[' OR RIGHT(:vTrimmed, 1) <> ']' THEN
        oJson := TO_NCLOB('[]');
        RETURN;
    END IF;

    -- Walk backwards through '},{' boundaries until we have kept iMaxItems objects
    vPos := :vLen - 1;
    WHILE :vPos >= 2 AND :vCount < :iMaxItems DO
        IF SUBSTR(:vTrimmed, :vPos - 1, 3) = '},{' THEN
            vCount := :vCount + 1;
            IF :vCount = :iMaxItems THEN
                vCutPos := :vPos + 1; -- starts at '{' of the oldest kept object
            END IF;
        END IF;
        vPos := :vPos - 1;
    END WHILE;

    IF :vCutPos > 2 THEN
        oJson := TO_NCLOB('[') || SUBSTR(:vTrimmed, :vCutPos, :vLen - :vCutPos + 1);
    ELSE
        oJson := :vTrimmed;
    END IF;
END;

-- ============================================================================
-- PROPOSED CHANGE 1: 02_SP_TNX_BGPOST_CLAIM_PREPARE.sql
-- In lt_dtl_eval (around lines 284-285), wrap B."U_STGHST" / B."U_ERRHST"
-- after capping to the most recent 9 existing entries (so +1/+2 appended = <=10):
--
--   CASE WHEN LENGTH("FN_TNX_BGPOST_CAP_JSON_ARRAY"(B."U_STGHST", 8)) <= 2
--        THEN TO_NCLOB('')
--        ELSE LEFT("FN_TNX_BGPOST_CAP_JSON_ARRAY"(B."U_STGHST", 8),
--                  LENGTH("FN_TNX_BGPOST_CAP_JSON_ARRAY"(B."U_STGHST", 8)) - 1) || TO_NCLOB(',')
--   END AS "StgPrefix",
--   CASE WHEN LENGTH("FN_TNX_BGPOST_CAP_JSON_ARRAY"(B."U_ERRHST", 9)) <= 2
--        THEN TO_NCLOB('')
--        ELSE LEFT("FN_TNX_BGPOST_CAP_JSON_ARRAY"(B."U_ERRHST", 9),
--                  LENGTH("FN_TNX_BGPOST_CAP_JSON_ARRAY"(B."U_ERRHST", 9)) - 1) || TO_NCLOB(',')
--   END AS "ErrPrefix"
-- ============================================================================

-- ============================================================================
-- PROPOSED CHANGE 2: 03_SP_TNX_BGPOST_SAVE_ONE.sql
-- Replace lines 88-93:
--
--   vCurStgHst := "FN_TNX_BGPOST_CAP_JSON_ARRAY"(:vCurStgHst, 8);
--   vCurErrHst := "FN_TNX_BGPOST_CAP_JSON_ARRAY"(:vCurErrHst, 9);
--   IF LENGTH(:vCurStgHst) > 2 THEN
--       vStgPrefix := LEFT(:vCurStgHst, LENGTH(:vCurStgHst) - 1) || TO_NCLOB(',');
--   END IF;
--   IF LENGTH(:vCurErrHst) > 2 THEN
--       vErrPrefix := LEFT(:vCurErrHst, LENGTH(:vCurErrHst) - 1) || TO_NCLOB(',');
--   END IF;
-- ============================================================================
