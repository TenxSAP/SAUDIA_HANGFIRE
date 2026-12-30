-- Procedure: SP_TNX_BGPOST_HDR_REFRESH
-- Dependency order: 01 (install first; called by SP_TNX_BGPOST_CLAIM_PREPARE and SP_TNX_BGPOST_SAVE_ONE)
-- Run manually in HANA. Not executed by the service.'

-- To update: run DROP PROCEDURE "SP_TNX_BGPOST_HDR_REFRESH"; then the CREATE below, or use CREATE OR REPLACE only if my HANA revision supports it (unverified).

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
          -- FIX: finished headers have no owner; allow recovery to refresh totals
          AND (COALESCE("U_SVCINST", '') = :iServiceInstance OR COALESCE("U_SVCINST", '') = '');
    END IF;
END;
