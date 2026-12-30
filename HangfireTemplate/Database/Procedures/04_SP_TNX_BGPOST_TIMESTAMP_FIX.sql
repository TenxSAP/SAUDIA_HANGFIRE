-- Migration: 04_SP_TNX_BGPOST_TIMESTAMP_FIX.sql
-- Fixes proven Part 3 timestamp bugs without renaming any table, column, or procedure:
-- 1. SP_TNX_BGPOST_HDR_REFRESH: clears U_PEDDT/U_PEDTM/U_PEDTS while header is Posting (IN_PROGRESS)
--    so a previous run's end timestamp is never left populated during a retry run.
-- 2. SP_TNX_BGPOST_CLAIM_PREPARE: sets U_PSTDT/U_PSTTM/U_PSTTS to current run start when claiming
--    an Open header (or blank U_PSTTS), clears U_PEDDT/U_PEDTM/U_PEDTS on header claim,
--    and clears U_CMPDT/U_CMPTM/U_CMPTS when READY children enter PROCESSING.

DROP PROCEDURE "SP_TNX_BGPOST_HDR_REFRESH";

CREATE PROCEDURE "SP_TNX_BGPOST_HDR_REFRESH"
(
    IN iHdrDocEntry     INTEGER,
    IN iServiceInstance NVARCHAR(100),
    IN iNow             NVARCHAR(23)
)
LANGUAGE SQLSCRIPT
SQL SECURITY INVOKER
AS
BEGIN
    DECLARE vNowTs      TIMESTAMP := CURRENT_TIMESTAMP;
    DECLARE vDbNow      NVARCHAR(23) := TO_NVARCHAR(:vNowTs, 'YYYY-MM-DD HH24:MI:SS.FF3');
    DECLARE vUpdD       NVARCHAR(8) := TO_NVARCHAR(:vNowTs, 'YYYYMMDD');
    DECLARE vUpdT       NVARCHAR(8) := TO_NVARCHAR(:vNowTs, 'HH24:MI:SS');
    DECLARE vSapTime    SMALLINT := TO_SMALLINT(HOUR(:vNowTs) * 100 + MINUTE(:vNowTs));
    DECLARE vTot        INTEGER := 0;
    DECLARE vPnd        INTEGER := 0;
    DECLARE vSaved      INTEGER := 0;
    DECLARE vPrc        INTEGER := 0;
    DECLARE vSuc        INTEGER := 0;
    DECLARE vFail       INTEGER := 0;
    DECLARE vProgPos    INTEGER := 0;
    DECLARE vOvrStatus  NVARCHAR(30) := 'Posting';
    DECLARE vPrcStatus  NVARCHAR(30) := 'IN_PROGRESS';
    DECLARE vOvrRes     NVARCHAR(30) := '';
    DECLARE vErrSum     NCLOB := TO_NCLOB('');
    DECLARE vFirstErr   SMALLINT := 1;
    DECLARE CURSOR cur_err FOR
        SELECT
            "LineId",
            COALESCE("U_SRCDN", '') AS "U_SRCDN",
            COALESCE("U_ERRCD", '') AS "U_ERRCD",
            COALESCE("U_ERRMSG", TO_NCLOB('')) AS "U_ERRMSG"
        FROM "@TNX_BGPOST1"
        WHERE "DocEntry" = :iHdrDocEntry
          AND "U_DOCSTS" = 'FAILED'
        ORDER BY "LineId" ASC;

    SELECT
        COUNT(*),
        COALESCE(SUM(CASE WHEN "U_DOCSTS" IN ('CAPTURED', 'QUEUED') THEN 1 ELSE 0 END), 0),
        COALESCE(SUM(CASE WHEN "U_DOCSTS" IN ('SAVED', 'DRAFT') THEN 1 ELSE 0 END), 0),
        COALESCE(SUM(CASE WHEN "U_DOCSTS" = 'PROCESSING' THEN 1 ELSE 0 END), 0),
        COALESCE(SUM(CASE WHEN "U_DOCSTS" = 'COMPLETED'  THEN 1 ELSE 0 END), 0),
        COALESCE(SUM(CASE WHEN "U_DOCSTS" = 'FAILED'     THEN 1 ELSE 0 END), 0)
    INTO vTot, vPnd, vSaved, vPrc, vSuc, vFail
    FROM "@TNX_BGPOST1"
    WHERE "DocEntry" = :iHdrDocEntry;

    IF :vPnd > 0 OR :vPrc > 0 THEN
        vOvrStatus := 'Posting';
        vPrcStatus := 'IN_PROGRESS';
        IF :vTot > 0 THEN
            vProgPos := CASE WHEN (:vSuc + :vFail + 1) < :vTot THEN (:vSuc + :vFail + 1) ELSE :vTot END;
            vOvrRes := LEFT('Posting: Doc ' || TO_NVARCHAR(:vProgPos) || ' of ' || TO_NVARCHAR(:vTot), 30);
        ELSE
            vOvrRes := '0 / 0 Completed';
        END IF;

        UPDATE "@TNX_BGPOST"
        SET "UpdateDate" = :vUpdD,
            "UpdateTime" = :vSapTime,
            "U_UPDDT"    = :vUpdD,
            "U_UPDTM"    = :vUpdT,
            "U_UPDTS"    = :vDbNow,
            "U_PEDDT"    = '',
            "U_PEDTM"    = '',
            "U_PEDTS"    = '',
            "U_STATUS"   = :vOvrStatus,
            "U_PRCSTS"   = :vPrcStatus,
            "U_OVRRES"   = :vOvrRes,
            "U_TOTDOC"   = :vTot,
            "U_PNDDOC"   = :vPnd,
            "U_PRCDOC"   = :vPrc,
            "U_SUCDOC"   = :vSuc,
            "U_FAILDOC"  = :vFail
        WHERE "DocEntry" = :iHdrDocEntry
          AND COALESCE("U_SVCINST", '') = :iServiceInstance;
    ELSE
        IF :vSaved > 0 AND :vSuc = 0 AND :vFail = 0 THEN
            vOvrStatus := 'Open';
            vPrcStatus := 'SAVED_NOT_POSTED';
            vOvrRes := LEFT('0 / ' || TO_NVARCHAR(:vTot) || ' Completed', 30);
        ELSEIF :vTot > 0 AND :vFail = 0 AND :vSaved = 0 THEN
            vOvrStatus := 'Posted';
            vPrcStatus := 'COMPLETED';
            vOvrRes := LEFT(TO_NVARCHAR(:vSuc) || ' / ' || TO_NVARCHAR(:vTot) || ' Completed', 30);
        ELSEIF :vSuc > 0 THEN
            vOvrStatus := 'Open';
            vPrcStatus := 'COMPLETED_WITH_ERRORS';
            vOvrRes := LEFT(TO_NVARCHAR(:vSuc) || ' / ' || TO_NVARCHAR(:vTot) || ' Posted, ' || TO_NVARCHAR(:vFail) || ' Fail', 30);
        ELSE
            vOvrStatus := 'Open';
            vPrcStatus := 'FAILED';
            vOvrRes := LEFT('0 / ' || TO_NVARCHAR(:vTot) || ' Posted, ' || TO_NVARCHAR(:vFail) || ' Fail', 30);
        END IF;

        IF :vFail > 0 THEN
            vErrSum := TO_NCLOB('');
            vFirstErr := 1;
            FOR err_row AS cur_err DO
                IF :vFirstErr = 0 THEN
                    vErrSum := :vErrSum || TO_NCLOB(CHAR(10));
                END IF;
                vErrSum := :vErrSum || TO_NCLOB('Line ' || TO_NVARCHAR(err_row."LineId") || ' (GRPO ' || err_row."U_SRCDN" || '): [' || err_row."U_ERRCD" || '] ') || err_row."U_ERRMSG";
                vFirstErr := 0;
            END FOR;
        END IF;

        UPDATE "@TNX_BGPOST"
        SET "UpdateDate" = :vUpdD,
            "UpdateTime" = :vSapTime,
            "U_UPDDT"    = :vUpdD,
            "U_UPDTM"    = :vUpdT,
            "U_UPDTS"    = :vDbNow,
            "U_PEDDT"    = :vUpdD,
            "U_PEDTM"    = :vUpdT,
            "U_PEDTS"    = :vDbNow,
            "U_STATUS"   = :vOvrStatus,
            "U_PRCSTS"   = :vPrcStatus,
            "U_SVCINST"  = '',
            "U_OVRRES"   = :vOvrRes,
            "U_TOTDOC"   = :vTot,
            "U_PNDDOC"   = :vSaved,
            "U_PRCDOC"   = 0,
            "U_SUCDOC"   = :vSuc,
            "U_FAILDOC"  = :vFail,
            "U_ERRSUM"   = :vErrSum,
            "U_NOTSTS"   = CASE
                               WHEN UPPER(COALESCE("U_NOTSTS", '')) <> 'COMPLETED_SENT'
                                AND COALESCE(NULLIF("U_NOTREC", ''), "U_USRCD", '') <> ''
                               THEN 'COMPLETED_SENT'
                               ELSE "U_NOTSTS"
                           END
        WHERE "DocEntry" = :iHdrDocEntry
          AND COALESCE("U_SVCINST", '') = :iServiceInstance;
    END IF;
END;

DROP PROCEDURE "SP_TNX_BGPOST_CLAIM_PREPARE";

CREATE PROCEDURE "SP_TNX_BGPOST_CLAIM_PREPARE"
(
    IN iServiceInstance NVARCHAR(100),
    IN iLiveLocalPids   NVARCHAR(1000),
    IN iStaleMins       INTEGER,
    IN iNow             NVARCHAR(23)
)
LANGUAGE SQLSCRIPT
SQL SECURITY INVOKER
AS
BEGIN
    USING SQLSCRIPT_STRING AS LIB;

    DECLARE vNowTs      TIMESTAMP := CURRENT_TIMESTAMP;
    DECLARE vDbNow      NVARCHAR(23) := TO_NVARCHAR(:vNowTs, 'YYYY-MM-DD HH24:MI:SS.FF3');
    DECLARE vUpdD       NVARCHAR(8)  := TO_NVARCHAR(:vNowTs, 'YYYYMMDD');
    DECLARE vUpdT       NVARCHAR(8)  := TO_NVARCHAR(:vNowTs, 'HH24:MI:SS');
    DECLARE vSapTime    SMALLINT     := TO_SMALLINT(HOUR(:vNowTs) * 100 + MINUTE(:vNowTs));
    DECLARE vMachine    NVARCHAR(100) := CASE WHEN LOCATE(:iServiceInstance, ':') > 0 THEN LEFT(:iServiceInstance, LOCATE(:iServiceInstance, ':') - 1) ELSE :iServiceInstance END;
    DECLARE vClaimedArr INTEGER ARRAY;
    DECLARE vArrCnt     INTEGER := 0;
    DECLARE vIdx        INTEGER := 1;
    DECLARE vCurHdr     INTEGER := 0;

    lt_tokens = LIB:SPLIT_TO_TABLE(COALESCE(:iLiveLocalPids, ''), ',');
    lt_live_pids =
        SELECT DISTINCT TRIM("RESULT") AS "PidStr"
        FROM :lt_tokens
        WHERE TRIM("RESULT") LIKE_REGEXPR '^[0-9]+$';

    lt_cand =
        SELECT
            H."DocEntry",
            COALESCE(TO_NVARCHAR(H."DocNum"), '') AS "DocNum",
            COALESCE(H."U_REQID", '')   AS "U_REQID",
            COALESCE(H."U_REQNO", '')   AS "U_REQNO",
            COALESCE(H."U_USRCD", '')   AS "U_USRCD",
            COALESCE(NULLIF(TRIM(H."U_USRNM"), ''), COALESCE(U."U_NAME", '')) AS "HdrUserName",
            COALESCE(H."U_NOTREC", '')  AS "U_NOTREC",
            COALESCE(H."U_NOTSTS", '')  AS "U_NOTSTS",
            COALESCE(H."U_SERIES", '')  AS "HdrSeries",
            COALESCE(H."U_BRANCH", '')  AS "HdrBranch",
            COALESCE(H."U_PSTTS", '')   AS "U_PSTTS",
            COALESCE(H."U_STATUS", '')  AS "U_STATUS",
            COALESCE(H."U_PRCSTS", '')  AS "U_PRCSTS",
            COALESCE(H."U_UPDTS", '')   AS "U_UPDTS",
            COALESCE(H."U_SVCINST", '') AS "U_SVCINST",
            CASE WHEN LOCATE(COALESCE(H."U_SVCINST", ''), ':') > 0
                 THEN LEFT(H."U_SVCINST", LOCATE(H."U_SVCINST", ':') - 1)
                 ELSE '' END AS "SvcMachine",
            CASE WHEN LOCATE(COALESCE(H."U_SVCINST", ''), ':') > 0
                 THEN SUBSTR(H."U_SVCINST", LOCATE(H."U_SVCINST", ':') + 1)
                 ELSE '' END AS "SvcPidStr",
            CASE WHEN TRIM(COALESCE(H."U_UPDTS", '')) LIKE_REGEXPR '^[0-9]{4}-[0-9]{2}-[0-9]{2}[ T][0-9]{2}:[0-9]{2}:[0-9]{2}'
                 THEN TO_TIMESTAMP(LEFT(REPLACE(TRIM(H."U_UPDTS"), 'T', ' '), 19), 'YYYY-MM-DD HH24:MI:SS')
                 ELSE NULL END AS "ParsedUpdTs"
        FROM "@TNX_BGPOST" H
        LEFT JOIN "OUSR" U ON U."USER_CODE" = H."U_USRCD"
        WHERE ((H."U_STATUS" = 'Open' AND H."U_PRCSTS" = 'QUEUED_FOR_SERVICE')
           OR  (H."U_STATUS" IN ('Posting', 'QUEUED', 'PROCESSING') AND H."U_PRCSTS" IN ('QUEUED_FOR_SERVICE', 'IN_PROGRESS')))
          AND COALESCE(H."U_STATUS", '') NOT IN ('Posted', 'Closed')
          AND COALESCE(H."U_PRCSTS", '') NOT IN ('SAVED_NOT_POSTED', 'COMPLETED', 'FAILED', 'COMPLETED_WITH_ERRORS', 'CLOSED');

    lt_eval =
        SELECT
            C.*,
            CASE
                WHEN UPPER(C."U_STATUS") = 'POSTING'
                 AND UPPER(C."U_PRCSTS") = 'IN_PROGRESS'
                 AND C."SvcMachine" <> ''
                 AND C."SvcPidStr" LIKE_REGEXPR '^[0-9]+$'
                 AND NOT (UPPER(C."SvcMachine") = UPPER(:vMachine) AND C."SvcPidStr" NOT IN (SELECT "PidStr" FROM :lt_live_pids))
                 AND (
                     (C."ParsedUpdTs" IS NOT NULL AND SECONDS_BETWEEN(C."ParsedUpdTs", :vNowTs) >= -300 AND (SECONDS_BETWEEN(C."ParsedUpdTs", :vNowTs) / 60.0) < :iStaleMins AND UPPER(C."U_SVCINST") <> UPPER(:iServiceInstance))
                     OR (C."ParsedUpdTs" IS NULL AND UPPER(C."U_SVCINST") <> UPPER(:iServiceInstance))
                 )
                THEN 0 ELSE 1 END AS "IsEligible",
            CASE
                WHEN UPPER(C."U_STATUS") = 'POSTING'
                 AND UPPER(C."U_PRCSTS") = 'IN_PROGRESS'
                 AND C."SvcMachine" <> ''
                 AND C."SvcPidStr" LIKE_REGEXPR '^[0-9]+$'
                 AND NOT (UPPER(C."SvcMachine") = UPPER(:vMachine) AND C."SvcPidStr" NOT IN (SELECT "PidStr" FROM :lt_live_pids))
                 AND (
                     (C."ParsedUpdTs" IS NOT NULL AND SECONDS_BETWEEN(C."ParsedUpdTs", :vNowTs) >= -300 AND (SECONDS_BETWEEN(C."ParsedUpdTs", :vNowTs) / 60.0) < :iStaleMins AND UPPER(C."U_SVCINST") <> UPPER(:iServiceInstance))
                     OR (C."ParsedUpdTs" IS NULL AND UPPER(C."U_SVCINST") <> UPPER(:iServiceInstance))
                 )
                THEN
                    CASE
                        WHEN C."ParsedUpdTs" IS NOT NULL AND (SECONDS_BETWEEN(C."ParsedUpdTs", :vNowTs) / 60.0) < :iStaleMins
                        THEN 'Header actively owned by ''' || C."U_SVCINST" || ''', age=' || TO_NVARCHAR(ROUND(SECONDS_BETWEEN(C."ParsedUpdTs", :vNowTs) / 60.0, 1), '0.0') || 'm < staleThreshold=' || TO_NVARCHAR(:iStaleMins) || 'm'
                        ELSE 'Header actively owned by ''' || C."U_SVCINST" || ''' (unparseable U_UPDTS=''' || C."U_UPDTS" || ''')'
                    END
                ELSE ''
            END AS "SkipReason"
        FROM :lt_cand C;

    MERGE INTO "@TNX_BGPOST" AS H
    USING (
        SELECT "DocEntry", "U_STATUS", "U_PRCSTS", "U_SVCINST", "U_UPDTS"
        FROM :lt_eval
        WHERE "IsEligible" = 1
    ) AS E
    ON (H."DocEntry" = E."DocEntry"
        AND COALESCE(H."U_STATUS", '')  = E."U_STATUS"
        AND COALESCE(H."U_PRCSTS", '')  = E."U_PRCSTS"
        AND COALESCE(H."U_SVCINST", '') = E."U_SVCINST"
        AND COALESCE(H."U_UPDTS", '')   = E."U_UPDTS"
        AND COALESCE(H."U_STATUS", '') NOT IN ('Posted', 'Closed')
        AND COALESCE(H."U_PRCSTS", '') NOT IN ('SAVED_NOT_POSTED', 'COMPLETED', 'FAILED', 'COMPLETED_WITH_ERRORS', 'CLOSED'))
    WHEN MATCHED THEN UPDATE SET
        "UpdateDate" = :vUpdD,
        "UpdateTime" = :vSapTime,
        "U_UPDDT"    = :vUpdD,
        "U_UPDTM"    = :vUpdT,
        "U_UPDTS"    = :vDbNow,
        "U_STATUS"   = 'Posting',
        "U_PRCSTS"   = 'IN_PROGRESS',
        "U_SVCINST"  = :iServiceInstance,
        "U_PSTDT"    = CASE WHEN COALESCE(H."U_PSTTS", '') = '' OR COALESCE(H."U_STATUS", '') = 'Open' THEN :vUpdD ELSE H."U_PSTDT" END,
        "U_PSTTM"    = CASE WHEN COALESCE(H."U_PSTTS", '') = '' OR COALESCE(H."U_STATUS", '') = 'Open' THEN :vUpdT ELSE H."U_PSTTM" END,
        "U_PSTTS"    = CASE WHEN COALESCE(H."U_PSTTS", '') = '' OR COALESCE(H."U_STATUS", '') = 'Open' THEN :vDbNow ELSE H."U_PSTTS" END,
        "U_PEDDT"    = '',
        "U_PEDTM"    = '',
        "U_PEDTS"    = '';

    lt_claimed =
        SELECT
            E."DocEntry", E."DocNum", E."U_REQID", E."U_REQNO", E."U_USRCD", E."HdrUserName", E."U_NOTREC",
            E."HdrSeries", E."HdrBranch",
            E."U_NOTSTS" AS "OrigNotSts",
            CASE WHEN (UPPER(E."U_NOTSTS") = 'PENDING' OR E."U_NOTSTS" = '')
                  AND COALESCE(NULLIF(E."U_NOTREC", ''), E."U_USRCD", '') <> ''
                 THEN 1 ELSE 0 END AS "NeedStartNotification"
        FROM :lt_eval E
        INNER JOIN "@TNX_BGPOST" H ON H."DocEntry" = E."DocEntry"
        WHERE E."IsEligible" = 1
          AND H."U_SVCINST" = :iServiceInstance
          AND H."U_STATUS"  = 'Posting'
          AND H."U_PRCSTS"  = 'IN_PROGRESS'
          AND H."U_UPDTS"   = :vDbNow;

    MERGE INTO "@TNX_BGPOST" AS H
    USING (SELECT "DocEntry" FROM :lt_claimed WHERE "NeedStartNotification" = 1) AS S
    ON (H."DocEntry" = S."DocEntry")
    WHEN MATCHED THEN UPDATE SET "U_NOTSTS" = 'START_SENT';

    -- Synchronize child U_SERIES / U_BRANCH from authoritative Header and invalidate stale U_SLJSN
    MERGE INTO "@TNX_BGPOST1" AS C
    USING (SELECT "DocEntry", "HdrSeries", "HdrBranch" FROM :lt_claimed) AS H
    ON (C."DocEntry" = H."DocEntry"
        AND C."U_DOCSTS" IN ('CAPTURED', 'QUEUED', 'PROCESSING')
        AND COALESCE(C."U_RESDE", '') = ''
        AND (COALESCE(C."U_SERIES", '') <> H."HdrSeries" OR COALESCE(C."U_BRANCH", '') <> H."HdrBranch"))
    WHEN MATCHED THEN UPDATE SET
        "U_SERIES" = H."HdrSeries",
        "U_BRANCH" = H."HdrBranch",
        "U_SLJSN"  = TO_NCLOB('');

    -- Confirmed working child retrieval query (exact columns, COALESCEs, JOIN, filters, ORDER BY)
    lt_dtl_base =
        SELECT
            C."DocEntry",
            C."LineId",
            COALESCE(C."U_SRCDE", 0)    AS "U_SRCDE",
            COALESCE(C."U_SRCDN", '')   AS "U_SRCDN",
            COALESCE(C."U_CARDCD", '')  AS "U_CARDCD",
            COALESCE(C."U_BRANCH", '')  AS "U_BRANCH",
            COALESCE(C."U_SERIES", '')  AS "U_SERIES",
            COALESCE(C."U_ATTEMP", 0)   AS "U_ATTEMP",
            COALESCE(C."U_FAILCT", 0)   AS "U_FAILCT",
            COALESCE(C."U_STGHST", TO_NCLOB('[]')) AS "U_STGHST",
            COALESCE(C."U_ERRHST", TO_NCLOB('[]')) AS "U_ERRHST",
            COALESCE(C."U_SLJSN", TO_NCLOB(''))   AS "U_SLJSN",
            COALESCE(C."U_NOTREC", '')  AS "U_NOTREC",
            COALESCE(C."U_NOTSTS", '')  AS "U_NOTSTS"
        FROM "@TNX_BGPOST1" C
        INNER JOIN "@TNX_BGPOST" H
            ON H."DocEntry" = C."DocEntry"
        WHERE C."U_DOCSTS" IN ('CAPTURED', 'QUEUED', 'PROCESSING')
          AND COALESCE(C."U_RESDE", '') = ''
          AND H."DocEntry" IN (SELECT "DocEntry" FROM :lt_claimed)
        ORDER BY C."DocEntry" ASC, C."LineId" ASC;

    lt_grpos = SELECT DISTINCT "U_SRCDE" AS "DocEntry" FROM :lt_dtl_base WHERE "U_SRCDE" > 0;

    lt_dup_exact =
        SELECT
            X."GrpoEntry",
            TO_NVARCHAR(P0."DocEntry") AS "ApDocEntry",
            TO_NVARCHAR(P0."DocNum")   AS "ApDocNum"
        FROM (
            SELECT P1."BaseEntry" AS "GrpoEntry", MIN(P0."DocEntry") AS "MinDocEntry"
            FROM "PCH1" P1
            INNER JOIN "OPCH" P0 ON P0."DocEntry" = P1."DocEntry"
            INNER JOIN :lt_grpos G ON G."DocEntry" = P1."BaseEntry"
            WHERE P0."CANCELED" = 'N' AND P1."BaseType" = 20
            GROUP BY P1."BaseEntry"
        ) X
        INNER JOIN "OPCH" P0 ON P0."DocEntry" = X."MinDocEntry";

    lt_lines =
        SELECT
            L1."DocEntry",
            COUNT(*) AS "OpenLines",
            STRING_AGG('{"BaseEntry":' || TO_NVARCHAR(L1."DocEntry") || ',"BaseLine":' || TO_NVARCHAR(L1."LineNum") || ',"BaseType":20}', ',' ORDER BY L1."LineNum") AS "LinesJson"
        FROM "PDN1" L1
        INNER JOIN :lt_grpos G ON G."DocEntry" = L1."DocEntry"
        WHERE L1."LineStatus" = 'O'
        GROUP BY L1."DocEntry";

    lt_exp =
        SELECT
            E1."DocEntry",
            STRING_AGG(
                '{"ExpenseCode":"' || REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(TO_NVARCHAR(E1."ExpnsCode"), ''), '\', '\\'), '"', '\"'), CHAR(13), ''), CHAR(10), ' '), CHAR(9), ' ') || '"' ||
                ',"LineTotal":' || TO_NVARCHAR(TO_DECIMAL(ROUND(E1."LineTotal", 2), 19, 2)) ||
                CASE WHEN E1."DistrbMthd" = 'Q' THEN ',"DistributionMethod":"aedm_Quantity"'
                     WHEN E1."DistrbMthd" = 'T' THEN ',"DistributionMethod":"aedm_RowTotal"'
                     ELSE '' END ||
                ',"VatGroup":"' || REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(E1."VatGroup", ''), '\', '\\'), '"', '\"'), CHAR(13), ''), CHAR(10), ' '), CHAR(9), ' ') || '"' ||
                ',"BaseDocEntry":"' || TO_NVARCHAR(E1."DocEntry") || '"' ||
                ',"BaseDocLine":"'  || TO_NVARCHAR(E1."LineNum")  || '"' ||
                ',"BaseDocType":20}',
                ',' ORDER BY E1."LineNum"
            ) AS "ExpJson"
        FROM "PDN3" E1
        INNER JOIN :lt_grpos G ON G."DocEntry" = E1."DocEntry"
        WHERE COALESCE(E1."LineTotal", 0) > 0
        GROUP BY E1."DocEntry";

    lt_dtl_eval =
        SELECT
            B.*,
            COALESCE(D."ApDocEntry", '') AS "ExistingApDocEntry",
            COALESCE(D."ApDocNum", '')   AS "ExistingApDocNum",
            B."U_ATTEMP" + 1             AS "NextAttemptNo",
            CASE
                WHEN D."GrpoEntry" IS NOT NULL THEN 'ALREADY_POSTED'
                WHEN B."U_SRCDE" > 0 AND ROW_NUMBER() OVER (PARTITION BY B."U_SRCDE" ORDER BY B."DocEntry" ASC, B."LineId" ASC) > 1 THEN 'GRPO_VALIDATION_FAILED'
                WHEN TRIM(COALESCE(B."U_CARDCD", '')) = '' OR V."CardCode" IS NULL OR COALESCE(V."CardType", '') <> 'S' OR COALESCE(V."frozenFor", 'N') = 'Y' THEN 'GRPO_VALIDATION_FAILED'
                WHEN TRIM(H."HdrBranch") LIKE_REGEXPR '^[0-9]+$' AND TO_INTEGER(TRIM(H."HdrBranch")) > 0 AND (BPL."BPLId" IS NULL OR COALESCE(BPL."Disabled", 'N') = 'Y') THEN 'GRPO_VALIDATION_FAILED'
                WHEN TRIM(H."HdrSeries") LIKE_REGEXPR '^[0-9]+$' AND TO_INTEGER(TRIM(H."HdrSeries")) > 0 AND (SER."Series" IS NULL OR COALESCE(SER."Locked", 'N') = 'Y' OR (SER."BPLId" IS NOT NULL AND TRIM(H."HdrBranch") LIKE_REGEXPR '^[0-9]+$' AND TO_INTEGER(TRIM(H."HdrBranch")) > 0 AND SER."BPLId" <> TO_INTEGER(TRIM(H."HdrBranch")))) THEN 'GRPO_VALIDATION_FAILED'
                WHEN B."U_SRCDE" <= 0 OR G."DocEntry" IS NULL OR G."DocStatus" <> 'O' OR G."CANCELED" <> 'N' OR G."DocType" <> 'I' OR COALESCE(L."OpenLines", 0) <= 0 THEN 'GRPO_VALIDATION_FAILED'
                WHEN COALESCE(L."LinesJson", '') = '' THEN 'EMPTY_PAYLOAD'
                ELSE 'READY'
            END AS "Outcome",
            CASE
                WHEN D."GrpoEntry" IS NOT NULL THEN ''
                WHEN B."U_SRCDE" > 0 AND ROW_NUMBER() OVER (PARTITION BY B."U_SRCDE" ORDER BY B."DocEntry" ASC, B."LineId" ASC) > 1 THEN 'Duplicate GRPO DocEntry ' || TO_NVARCHAR(B."U_SRCDE") || ' in active batch; skipped to prevent double posting.'
                WHEN TRIM(COALESCE(B."U_CARDCD", '')) = '' THEN 'Vendor code (CardCode) is missing for GRPO ' || B."U_SRCDN"
                WHEN V."CardCode" IS NULL OR COALESCE(V."CardType", '') <> 'S' OR COALESCE(V."frozenFor", 'N') = 'Y' THEN 'Vendor ''' || B."U_CARDCD" || ''' does not exist, is not a supplier, or is frozen/inactive in OCRD.'
                WHEN TRIM(H."HdrBranch") LIKE_REGEXPR '^[0-9]+$' AND TO_INTEGER(TRIM(H."HdrBranch")) > 0 AND (BPL."BPLId" IS NULL OR COALESCE(BPL."Disabled", 'N') = 'Y') THEN 'Branch ''' || H."HdrBranch" || ''' is invalid or disabled in OBPL.'
                WHEN TRIM(H."HdrSeries") LIKE_REGEXPR '^[0-9]+$' AND TO_INTEGER(TRIM(H."HdrSeries")) > 0 AND (SER."Series" IS NULL OR COALESCE(SER."Locked", 'N') = 'Y' OR (SER."BPLId" IS NOT NULL AND TRIM(H."HdrBranch") LIKE_REGEXPR '^[0-9]+$' AND TO_INTEGER(TRIM(H."HdrBranch")) > 0 AND SER."BPLId" <> TO_INTEGER(TRIM(H."HdrBranch")))) THEN 'Series ''' || H."HdrSeries" || ''' is invalid, locked, or belongs to a different branch for AP Invoice (ObjectCode=18).'
                WHEN B."U_SRCDE" <= 0 THEN 'Invalid GRPO DocEntry: ' || TO_NVARCHAR(B."U_SRCDE")
                WHEN G."DocEntry" IS NULL THEN 'GRPO DocEntry ' || TO_NVARCHAR(B."U_SRCDE") || ' not found in OPDN.'
                WHEN G."DocStatus" <> 'O' OR G."CANCELED" <> 'N' OR G."DocType" <> 'I' THEN 'GRPO DocEntry ' || TO_NVARCHAR(B."U_SRCDE") || ' is closed, canceled, or invalid DocType.'
                WHEN COALESCE(L."OpenLines", 0) <= 0 THEN 'GRPO DocEntry ' || TO_NVARCHAR(B."U_SRCDE") || ' has no open lines remaining.'
                WHEN COALESCE(L."LinesJson", '') = '' THEN 'Unable to build Service Layer JSON payload for GRPO ' || B."U_SRCDN"
                ELSE ''
            END AS "ErrMsg",
            H."HdrSeries" AS "EffectiveSeries",
            H."HdrBranch" AS "EffectiveBranch",
            0 AS "UsedStoredJson",
            CASE
                WHEN COALESCE(L."LinesJson", '') = '' THEN TO_NCLOB('')
                ELSE TO_NCLOB('{') ||
                    TO_NCLOB('"CardCode":"' || REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(B."U_CARDCD", '\', '\\'), '"', '\"'), CHAR(13), ''), CHAR(10), ' '), CHAR(9), ' ') || '"') ||
                    TO_NCLOB(CASE WHEN TRIM(H."HdrSeries") LIKE_REGEXPR '^[0-9]+$' AND TO_INTEGER(TRIM(H."HdrSeries")) > 0
                                  THEN ',"Series":' || TO_NVARCHAR(TO_INTEGER(TRIM(H."HdrSeries"))) ELSE '' END) ||
                    TO_NCLOB(',"DocDate":"'    || TO_NVARCHAR(G."DocDate", 'YYYY-MM-DD')    || '"') ||
                    TO_NCLOB(',"DocDueDate":"' || TO_NVARCHAR(G."DocDueDate", 'YYYY-MM-DD') || '"') ||
                    TO_NCLOB(',"TaxDate":"'    || TO_NVARCHAR(G."TaxDate", 'YYYY-MM-DD')    || '"') ||
                    TO_NCLOB(',"BPL_IDAssignedToInvoice":' || CASE WHEN TRIM(H."HdrBranch") LIKE_REGEXPR '^-?[0-9]+$' THEN TO_NVARCHAR(TO_INTEGER(TRIM(H."HdrBranch"))) ELSE '0' END) ||
                    TO_NCLOB(',"U_USERCODE":"'  || REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(H."U_USRCD",     '\', '\\'), '"', '\"'), CHAR(13), ''), CHAR(10), ' '), CHAR(9), ' ') || '"') ||
                    TO_NCLOB(',"U_PUSERNAME":"' || REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(H."HdrUserName", '\', '\\'), '"', '\"'), CHAR(13), ''), CHAR(10), ' '), CHAR(9), ' ') || '"') ||
                    TO_NCLOB(CASE WHEN COALESCE(G."Rounding", 'N') = 'Y'
                                  THEN ',"Rounding":"tYES","RoundingDiffAmount":' || TO_NVARCHAR(TO_DECIMAL(COALESCE(G."RoundDif", 0), 19, 6))
                                  ELSE '' END) ||
                    TO_NCLOB(',"DocumentAdditionalExpenses":[') || CASE WHEN COALESCE(G."TotalExpns", 0) > 0 THEN TO_NCLOB(COALESCE(E."ExpJson", '')) ELSE TO_NCLOB('') END || TO_NCLOB(']') ||
                    TO_NCLOB(',"DocumentLines":[') || TO_NCLOB(COALESCE(L."LinesJson", '')) || TO_NCLOB(']') ||
                    TO_NCLOB('}')
            END AS "PayloadJson",
            CASE WHEN B."U_NOTREC" <> '' THEN B."U_NOTREC"
                 WHEN H."U_NOTREC" <> '' THEN H."U_NOTREC"
                 ELSE H."U_USRCD" END AS "ChildNotifyTo",
            CASE WHEN LENGTH(B."U_STGHST") <= 2 THEN TO_NCLOB('') ELSE LEFT(B."U_STGHST", LENGTH(B."U_STGHST") - 1) || TO_NCLOB(',') END AS "StgPrefix",
            CASE WHEN LENGTH(B."U_ERRHST") <= 2 THEN TO_NCLOB('') ELSE LEFT(B."U_ERRHST", LENGTH(B."U_ERRHST") - 1) || TO_NCLOB(',') END AS "ErrPrefix"
        FROM :lt_dtl_base B
        INNER JOIN :lt_claimed H ON H."DocEntry" = B."DocEntry"
        LEFT JOIN "OPDN" G ON G."DocEntry" = B."U_SRCDE"
        LEFT JOIN "OCRD" V ON V."CardCode" = B."U_CARDCD"
        LEFT JOIN "OBPL" BPL ON BPL."BPLId" = CASE WHEN TRIM(H."HdrBranch") LIKE_REGEXPR '^[0-9]+$' THEN TO_INTEGER(TRIM(H."HdrBranch")) ELSE -999999 END
        LEFT JOIN "NNM1" SER ON SER."ObjectCode" = '18' AND SER."Series" = CASE WHEN TRIM(H."HdrSeries") LIKE_REGEXPR '^[0-9]+$' THEN TO_INTEGER(TRIM(H."HdrSeries")) ELSE -999999 END
        LEFT JOIN :lt_dup_exact D ON D."GrpoEntry" = B."U_SRCDE"
        LEFT JOIN :lt_lines L ON L."DocEntry" = B."U_SRCDE"
        LEFT JOIN :lt_exp   E ON E."DocEntry" = B."U_SRCDE";

    -- Update READY children
    MERGE INTO "@TNX_BGPOST1" AS C
    USING (SELECT * FROM :lt_dtl_eval WHERE "Outcome" = 'READY') AS R
    ON (C."DocEntry" = R."DocEntry" AND C."LineId" = R."LineId")
    WHEN MATCHED THEN UPDATE SET
        "U_DOCSTS"  = 'PROCESSING',
        "U_CURSTG"  = 'PROCESSING_STARTED',
        "U_ATTEMP"  = R."NextAttemptNo",
        "U_SVCINST" = :iServiceInstance,
        "U_SERIES"  = R."EffectiveSeries",
        "U_BRANCH"  = R."EffectiveBranch",
        "U_SLJSN"   = R."PayloadJson",
        "U_PSTDT"   = CASE WHEN COALESCE(C."U_PSTTS", '') = '' THEN :vUpdD ELSE C."U_PSTDT" END,
        "U_PSTTM"   = CASE WHEN COALESCE(C."U_PSTTS", '') = '' THEN :vUpdT ELSE C."U_PSTTM" END,
        "U_PSTTS"   = CASE WHEN COALESCE(C."U_PSTTS", '') = '' THEN :vDbNow  ELSE C."U_PSTTS" END,
        "U_CMPDT"   = '',
        "U_CMPTM"   = '',
        "U_CMPTS"   = '',
        "U_UPDDT"   = :vUpdD,
        "U_UPDTM"   = :vUpdT,
        "U_UPDTS"   = :vDbNow,
        "U_RESSTS"  = 'Posting',
        "U_STGHST"  = TO_NCLOB('[') || R."StgPrefix" || TO_NCLOB(
            '{"StageName":"PROCESSING_STARTED","Status":"COMPLETED","StartTimestamp":"' || :vDbNow || '","EndTimestamp":"' || :vDbNow || '","DurationMs":0,"ServiceInstance":"' || :iServiceInstance || '","Result":"Picked up by background service","ErrorCode":"","ErrorMessage":""},' ||
            '{"StageName":"VALIDATION","Status":"COMPLETED","StartTimestamp":"' || :vDbNow || '","EndTimestamp":"' || :vDbNow || '","DurationMs":0,"ServiceInstance":"' || :iServiceInstance || '","Result":"GRPO eligible for AP Invoice","ErrorCode":"","ErrorMessage":""}]'
        );

    -- Update early-resolved children (ALREADY_POSTED, GRPO_VALIDATION_FAILED, EMPTY_PAYLOAD)
    MERGE INTO "@TNX_BGPOST1" AS C
    USING (SELECT * FROM :lt_dtl_eval WHERE "Outcome" <> 'READY') AS R
    ON (C."DocEntry" = R."DocEntry" AND C."LineId" = R."LineId")
    WHEN MATCHED THEN UPDATE SET
        "U_DOCSTS"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN 'COMPLETED' ELSE 'FAILED' END,
        "U_CURSTG"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN 'POSTING_COMPLETED' ELSE 'POSTING_FAILED' END,
        "U_ATTEMP"  = R."NextAttemptNo",
        "U_SVCINST" = :iServiceInstance,
        "U_UPDDT"   = :vUpdD, "U_UPDTM" = :vUpdT, "U_UPDTS" = :vDbNow,
        "U_CMPDT"   = :vUpdD, "U_CMPTM" = :vUpdT, "U_CMPTS" = :vDbNow,
        "U_DURMS"   = 0,
        "U_FINRES"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN 'SUCCESS' ELSE 'FAILED' END,
        "U_RESOBJ"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN '18' ELSE COALESCE(C."U_RESOBJ", '') END,
        "U_RESDE"   = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN R."ExistingApDocEntry" ELSE COALESCE(C."U_RESDE", '') END,
        "U_RESDN"   = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN R."ExistingApDocNum"   ELSE COALESCE(C."U_RESDN", '') END,
        "U_RESDT"   = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN :vUpdD ELSE COALESCE(C."U_RESDT", '') END,
        "U_RESSTS"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN 'Posted' ELSE 'Failed' END,
        "U_RSPJSN"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN C."U_RSPJSN" ELSE TO_NCLOB(R."ErrMsg") END,
        "U_FLSTG"   = CASE WHEN R."Outcome" = 'GRPO_VALIDATION_FAILED' THEN 'VALIDATION' WHEN R."Outcome" = 'EMPTY_PAYLOAD' THEN 'PAYLOAD_PREPARE' ELSE COALESCE(C."U_FLSTG", '') END,
        "U_ERRCD"   = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN '' ELSE R."Outcome" END,
        "U_ERRMSG"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN TO_NCLOB('') ELSE TO_NCLOB(R."ErrMsg") END,
        "U_ERRDTL"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN C."U_ERRDTL" ELSE TO_NCLOB(R."ErrMsg") END,
        "U_ERRTS"   = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN COALESCE(C."U_ERRTS", '') ELSE :vDbNow END,
        "U_FAILCT"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN COALESCE(C."U_FAILCT", 0) ELSE COALESCE(C."U_FAILCT", 0) + 1 END,
        "U_ERRHST"  = CASE
                          WHEN R."Outcome" = 'ALREADY_POSTED' THEN C."U_ERRHST"
                          ELSE TO_NCLOB('[') || R."ErrPrefix" || TO_NCLOB('{"Attempt":' || TO_NVARCHAR(R."NextAttemptNo") || ',"Stage":"' || CASE WHEN R."Outcome" = 'GRPO_VALIDATION_FAILED' THEN 'VALIDATION' ELSE 'PAYLOAD_PREPARE' END || '","ErrorCode":"' || R."Outcome" || '","ErrorMessage":"' || REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(R."ErrMsg", '\', '\\'), '"', '\"'), CHAR(13), ''), CHAR(10), ' '), CHAR(9), ' ') || '","ErrorDetails":"' || REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(R."ErrMsg", '\', '\\'), '"', '\"'), CHAR(13), ''), CHAR(10), ' '), CHAR(9), ' ') || '","Timestamp":"' || :vDbNow || '","ServiceInstance":"' || :iServiceInstance || '"}]')
                      END,
        "U_STGNM"   = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN 'ALREADY_POSTED' WHEN R."Outcome" = 'GRPO_VALIDATION_FAILED' THEN 'VALIDATION' ELSE 'PAYLOAD_PREPARE' END,
        "U_STGSTS"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN 'COMPLETED' ELSE 'FAILED' END,
        "U_STGST"   = :vDbNow, "U_STGET" = :vDbNow, "U_STGDUR" = 0, "U_STGSVC" = :iServiceInstance,
        "U_STGRES"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN 'Linked existing AP Invoice DocEntry=' || R."ExistingApDocEntry" ELSE 'FAILED' END,
        "U_STGECD"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN '' ELSE R."Outcome" END,
        "U_STGEMG"  = CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN TO_NCLOB('') ELSE TO_NCLOB(R."ErrMsg") END,
        "U_STGHST"  = TO_NCLOB('[') || R."StgPrefix" || TO_NCLOB(
            '{"StageName":"' || CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN 'ALREADY_POSTED' WHEN R."Outcome" = 'GRPO_VALIDATION_FAILED' THEN 'VALIDATION' ELSE 'PAYLOAD_PREPARE' END || '",' ||
            '"Status":"' || CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN 'COMPLETED' ELSE 'FAILED' END || '",' ||
            '"StartTimestamp":"' || :vDbNow || '","EndTimestamp":"' || :vDbNow || '","DurationMs":0,"ServiceInstance":"' || :iServiceInstance || '",' ||
            '"Result":"' || CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN 'Linked existing AP Invoice DocEntry=' || R."ExistingApDocEntry" ELSE 'FAILED' END || '",' ||
            '"ErrorCode":"' || CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN '' ELSE R."Outcome" END || '",' ||
            '"ErrorMessage":"' || CASE WHEN R."Outcome" = 'ALREADY_POSTED' THEN '' ELSE REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(R."ErrMsg", '\', '\\'), '"', '\"'), CHAR(13), ''), CHAR(10), ' '), CHAR(9), ' ') END || '"}]'
        ),
        "U_NOTPND"  = 'N',
        "U_NOTSTS"  = 'SENT';

    -- Refresh each claimed header
    vClaimedArr = ARRAY_AGG(:lt_claimed."DocEntry" ORDER BY "DocEntry" ASC);
    vArrCnt := COALESCE(CARDINALITY(:vClaimedArr), 0);
    vIdx := 1;
    WHILE :vIdx <= :vArrCnt DO
        vCurHdr := :vClaimedArr[:vIdx];
        CALL "SP_TNX_BGPOST_HDR_REFRESH"(:vCurHdr, :iServiceInstance, :vDbNow);
        vIdx := :vIdx + 1;
    END WHILE;

    -- Single unified output result set
    SELECT
        'SKIP' AS "RowType", 1 AS "RowSort",
        E."DocEntry", 0 AS "LineId", '' AS "DocNum", '' AS "U_REQID", '' AS "U_REQNO", '' AS "U_USRCD",
        '' AS "U_NOTREC", '' AS "U_NOTSTS", E."U_STATUS", E."U_PRCSTS",
        CASE WHEN E."IsEligible" = 0 AND E."SkipReason" <> '' THEN E."SkipReason" ELSE 'Header claimed or modified concurrently by another process' END AS "SkipReason",
        0 AS "NeedStartNotification", 0 AS "NeedHeaderEndNotification", '' AS "HeaderNotifyTo",
        '' AS "HeaderNotifySubject", '' AS "HeaderNotifyBody", '' AS "OverallStatus",
        0 AS "U_SRCDE", '' AS "U_SRCDN", '' AS "U_CARDCD", '' AS "U_BRANCH", '' AS "U_SERIES",
        '' AS "Outcome", 0 AS "AttemptNo", 0 AS "UsedStoredJson", TO_NCLOB('') AS "PayloadJson",
        '' AS "ResDocEntry", 0 AS "NeedChildNotification", '' AS "ChildNotifyTo",
        '' AS "ChildNotifySubject", '' AS "ChildNotifyBody"
    FROM :lt_eval E
    WHERE E."IsEligible" = 0
       OR (E."IsEligible" = 1 AND E."DocEntry" NOT IN (SELECT "DocEntry" FROM :lt_claimed))
    UNION ALL
    SELECT
        'HDR' AS "RowType", 2 AS "RowSort",
        C."DocEntry", 0 AS "LineId", C."DocNum", C."U_REQID", C."U_REQNO", C."U_USRCD",
        C."U_NOTREC", H."U_NOTSTS", H."U_STATUS", H."U_PRCSTS", '' AS "SkipReason",
        C."NeedStartNotification",
        CASE WHEN H."U_PNDDOC" = 0 AND H."U_PRCDOC" = 0 AND UPPER(C."OrigNotSts") <> 'COMPLETED_SENT' AND COALESCE(NULLIF(C."U_NOTREC", ''), C."U_USRCD", '') <> '' THEN 1 ELSE 0 END AS "NeedHeaderEndNotification",
        COALESCE(NULLIF(C."U_NOTREC", ''), C."U_USRCD", '') AS "HeaderNotifyTo",
        'Background AP Request ' || H."U_STATUS" || ': ' || C."U_REQNO" AS "HeaderNotifySubject",
        'Request ' || C."U_REQNO" || ' (' || C."U_REQID" || ') finished. Total: ' || TO_NVARCHAR(H."U_TOTDOC") || ', Success: ' || TO_NVARCHAR(H."U_SUCDOC") || ', Failed: ' || TO_NVARCHAR(H."U_FAILDOC") || '.' AS "HeaderNotifyBody",
        H."U_STATUS" AS "OverallStatus",
        0 AS "U_SRCDE", '' AS "U_SRCDN", '' AS "U_CARDCD", '' AS "U_BRANCH", '' AS "U_SERIES",
        '' AS "Outcome", 0 AS "AttemptNo", 0 AS "UsedStoredJson", TO_NCLOB('') AS "PayloadJson",
        '' AS "ResDocEntry", 0 AS "NeedChildNotification", '' AS "ChildNotifyTo",
        '' AS "ChildNotifySubject", '' AS "ChildNotifyBody"
    FROM :lt_claimed C
    INNER JOIN "@TNX_BGPOST" H ON H."DocEntry" = C."DocEntry"
    UNION ALL
    SELECT
        'DTL' AS "RowType", 3 AS "RowSort",
        D."DocEntry", D."LineId", '' AS "DocNum", '' AS "U_REQID", '' AS "U_REQNO", '' AS "U_USRCD",
        D."U_NOTREC", D."U_NOTSTS", '' AS "U_STATUS", '' AS "U_PRCSTS",
        CASE
            WHEN D."Outcome" = 'ALREADY_POSTED' THEN 'AP Invoice DocEntry=' || D."ExistingApDocEntry" || ' already exists for GRPO ' || D."U_SRCDN"
            WHEN D."Outcome" IN ('GRPO_VALIDATION_FAILED', 'EMPTY_PAYLOAD') THEN D."ErrMsg"
            ELSE ''
        END AS "SkipReason",
        0 AS "NeedStartNotification", 0 AS "NeedHeaderEndNotification", '' AS "HeaderNotifyTo",
        '' AS "HeaderNotifySubject", '' AS "HeaderNotifyBody", '' AS "OverallStatus",
        D."U_SRCDE", D."U_SRCDN", D."U_CARDCD", D."EffectiveBranch" AS "U_BRANCH", D."EffectiveSeries" AS "U_SERIES",
        D."Outcome", D."NextAttemptNo" AS "AttemptNo", D."UsedStoredJson",
        CASE WHEN D."Outcome" = 'READY' THEN D."PayloadJson" ELSE TO_NCLOB('') END AS "PayloadJson",
        D."ExistingApDocEntry" AS "ResDocEntry",
        CASE WHEN D."Outcome" IN ('GRPO_VALIDATION_FAILED', 'EMPTY_PAYLOAD') AND UPPER(D."U_NOTSTS") <> 'SENT' AND D."ChildNotifyTo" <> '' THEN 1 ELSE 0 END AS "NeedChildNotification",
        D."ChildNotifyTo",
        'AP Invoice Posting Failed (GRPO ' || D."U_SRCDN" || ')' AS "ChildNotifySubject",
        'GRPO ' || D."U_SRCDN" || ' failed [' || D."Outcome" || ']: ' || LEFT(D."ErrMsg", 300) AS "ChildNotifyBody"
    FROM :lt_dtl_eval D
    ORDER BY "RowSort" ASC, "DocEntry" ASC, "LineId" ASC;
END;
