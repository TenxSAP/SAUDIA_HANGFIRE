
CREATE PROCEDURE "SP_TNX_BGPOST_SAVE_ONE"
(
    IN iHdrDocEntry     INTEGER,
    IN iLineId          INTEGER,
    IN iAttemptNo       INTEGER,
    IN iServiceInstance NVARCHAR(100),
    IN iNow             NVARCHAR(23),
    IN iOutcome         NVARCHAR(20),
    IN iApDocEntry      NVARCHAR(30),
    IN iApDocNum        NVARCHAR(30),
    IN iHttpStatus      INTEGER,
    IN iErrCode         NVARCHAR(50),
    IN iErrMsg          NCLOB,
    IN iResponseBody    NCLOB,
    IN iPostStartTs     NVARCHAR(23),
    IN iPostEndTs       NVARCHAR(23),
    IN iPostMs          BIGINT,
    IN iPrepMs          BIGINT
)
LANGUAGE SQLSCRIPT
SQL SECURITY INVOKER
AS
BEGIN
    DECLARE vNowTs        TIMESTAMP := CURRENT_TIMESTAMP;
    DECLARE vDbNow        NVARCHAR(23) := TO_NVARCHAR(:vNowTs, 'YYYY-MM-DD HH24:MI:SS.FF3');
    DECLARE vUpdD         NVARCHAR(8) := TO_NVARCHAR(:vNowTs, 'YYYYMMDD');
    DECLARE vUpdT         NVARCHAR(8) := TO_NVARCHAR(:vNowTs, 'HH24:MI:SS');
    DECLARE vFinalOutcome NVARCHAR(20) := :iOutcome;
    DECLARE vApDocEntry   NVARCHAR(30) := COALESCE(:iApDocEntry, '');
    DECLARE vApDocNum     NVARCHAR(30) := COALESCE(:iApDocNum, '');
    DECLARE vSrcDe        INTEGER := 0;
    DECLARE vSrcDn        NVARCHAR(50) := '';
    DECLARE vCurFailCt    INTEGER := 0;
    DECLARE vCurStgHst    NCLOB := TO_NCLOB('[]');
    DECLARE vCurErrHst    NCLOB := TO_NCLOB('[]');
    DECLARE vChildNotRec  NVARCHAR(50) := '';
    DECLARE vChildNotSts  NVARCHAR(30) := '';
    DECLARE vHdrNotRec    NVARCHAR(50) := '';
    DECLARE vHdrUsrCd     NVARCHAR(50) := '';
    DECLARE vHdrNotStsPre NVARCHAR(30) := '';
    DECLARE vHdrReqNo     NVARCHAR(50) := '';
    DECLARE vHdrReqId     NVARCHAR(100) := '';
    DECLARE vApplied      INTEGER := 0;
    DECLARE vEscErrMsg    NCLOB := TO_NCLOB('');
    DECLARE vSafeErrMsg   NCLOB := TO_NCLOB('');
    DECLARE vEscErrDtl    NCLOB := TO_NCLOB('');
    DECLARE vShortErr     NVARCHAR(300) := '';
    DECLARE vStageName    NVARCHAR(50) := 'SERVICE_LAYER_POST';
    DECLARE vNewStgHst    NCLOB := TO_NCLOB('[]');
    DECLARE vNewErrHst    NCLOB := TO_NCLOB('[]');
    DECLARE vStgPrefix    NCLOB := TO_NCLOB('');
    DECLARE vErrPrefix    NCLOB := TO_NCLOB('');
    DECLARE vTot          INTEGER := 0;
    DECLARE vPnd          INTEGER := 0;
    DECLARE vPrc          INTEGER := 0;
    DECLARE vSuc          INTEGER := 0;
    DECLARE vFail         INTEGER := 0;
    DECLARE vOvrStatus    NVARCHAR(30) := '';

    SELECT
        COALESCE(C."U_SRCDE", 0), COALESCE(C."U_SRCDN", ''), COALESCE(C."U_FAILCT", 0),
        COALESCE(C."U_STGHST", TO_NCLOB('[]')), COALESCE(C."U_ERRHST", TO_NCLOB('[]')),
        COALESCE(C."U_NOTREC", ''), COALESCE(C."U_NOTSTS", ''),
        COALESCE(H."U_NOTREC", ''), COALESCE(H."U_USRCD", ''), COALESCE(H."U_NOTSTS", ''),
        COALESCE(H."U_REQNO", ''), COALESCE(H."U_REQID", '')
    INTO vSrcDe, vSrcDn, vCurFailCt, vCurStgHst, vCurErrHst, vChildNotRec, vChildNotSts,
         vHdrNotRec, vHdrUsrCd, vHdrNotStsPre, vHdrReqNo, vHdrReqId
    FROM "@TNX_BGPOST1" C
    INNER JOIN "@TNX_BGPOST" H ON H."DocEntry" = C."DocEntry"
    WHERE C."DocEntry" = :iHdrDocEntry AND C."LineId" = :iLineId;

    IF :vFinalOutcome = 'UNCERTAIN_5XX' THEN
        IF :vApDocEntry <> '' THEN
            vFinalOutcome := 'SUCCESS';
        ELSE
            vFinalOutcome := 'FAILED';
        END IF;
    END IF;

    IF :vFinalOutcome = 'SUCCESS' AND :vApDocEntry <> '' AND :vApDocNum = '' THEN
        SELECT COALESCE(TO_NVARCHAR(MIN("DocNum")), '')
        INTO vApDocNum
        FROM "OPCH"
        WHERE "DocEntry" = TO_INTEGER(:vApDocEntry);
    END IF;

    IF LENGTH(:vCurStgHst) > 2 THEN
        vStgPrefix := LEFT(:vCurStgHst, LENGTH(:vCurStgHst) - 1) || TO_NCLOB(',');
    END IF;
    IF LENGTH(:vCurErrHst) > 2 THEN
        vErrPrefix := LEFT(:vCurErrHst, LENGTH(:vCurErrHst) - 1) || TO_NCLOB(',');
    END IF;

    vSafeErrMsg := CASE WHEN LENGTH(TRIM(COALESCE(:iErrMsg, TO_NCLOB('')))) > 0 THEN :iErrMsg ELSE TO_NCLOB('HTTP ' || TO_NVARCHAR(:iHttpStatus) || ' (' || COALESCE(NULLIF(:iErrCode, ''), 'UNKNOWN') || '): Service Layer returned an empty error message.') END;
    vEscErrMsg := REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(:vSafeErrMsg, TO_NCLOB('\'), TO_NCLOB('\\')), TO_NCLOB('"'), TO_NCLOB('\"')), TO_NCLOB(CHAR(13)), TO_NCLOB('')), TO_NCLOB(CHAR(10)), TO_NCLOB(' ')), TO_NCLOB(CHAR(9)), TO_NCLOB(' '));
    vEscErrDtl := REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(CASE WHEN LENGTH(:iResponseBody) > 0 THEN :iResponseBody ELSE :vSafeErrMsg END, TO_NCLOB('\'), TO_NCLOB('\\')), TO_NCLOB('"'), TO_NCLOB('\"')), TO_NCLOB(CHAR(13)), TO_NCLOB('')), TO_NCLOB(CHAR(10)), TO_NCLOB(' ')), TO_NCLOB(CHAR(9)), TO_NCLOB(' '));
    vShortErr  := CAST(LEFT(:vSafeErrMsg, 300) AS NVARCHAR(300));

    IF :vFinalOutcome = 'SUCCESS' THEN
        vStageName := 'POSTING_COMPLETED';
        IF :iOutcome = 'UNCERTAIN_5XX' THEN
            vNewStgHst := TO_NCLOB('[') || :vStgPrefix || TO_NCLOB('{"StageName":"POSTING_COMPLETED","Status":"COMPLETED","StartTimestamp":"' || :vDbNow || '","EndTimestamp":"' || :vDbNow || '","DurationMs":' || TO_NVARCHAR(:iPostMs) || ',"ServiceInstance":"' || :iServiceInstance || '","Result":"Verified created AP Invoice DocEntry=' || :vApDocEntry || '","ErrorCode":"","ErrorMessage":""}]');
        ELSE
            vNewStgHst := TO_NCLOB('[') || :vStgPrefix ||
                TO_NCLOB('{"StageName":"SERVICE_LAYER_POST","Status":"COMPLETED","StartTimestamp":"' || :iPostStartTs || '","EndTimestamp":"' || :iPostEndTs || '","DurationMs":' || TO_NVARCHAR(:iPostMs) || ',"ServiceInstance":"' || :iServiceInstance || '","Result":"AP Invoice DocEntry=' || :vApDocEntry || '","ErrorCode":"","ErrorMessage":""},') ||
                TO_NCLOB('{"StageName":"POSTING_COMPLETED","Status":"COMPLETED","StartTimestamp":"' || :vDbNow || '","EndTimestamp":"' || :vDbNow || '","DurationMs":' || TO_NVARCHAR(:iPostMs) || ',"ServiceInstance":"' || :iServiceInstance || '","Result":"Posted Successfully","ErrorCode":"","ErrorMessage":""}]');
        END IF;

        UPDATE "@TNX_BGPOST1"
        SET "U_DOCSTS" = 'COMPLETED',
            "U_CURSTG" = 'POSTING_COMPLETED',
            "U_UPDDT"  = :vUpdD, "U_UPDTM" = :vUpdT, "U_UPDTS" = :vDbNow,
            "U_CMPDT"  = :vUpdD, "U_CMPTM" = :vUpdT, "U_CMPTS" = :vDbNow,
            "U_DURMS"  = :iPostMs,
            "U_FINRES" = 'SUCCESS',
            "U_RESOBJ" = '18',
            "U_RESDE"  = :vApDocEntry,
            "U_RESDN"  = :vApDocNum,
            "U_RESDT"  = :vUpdD,
            "U_RESSTS" = 'Posted',
            "U_RSPJSN" = CASE WHEN LENGTH(:iResponseBody) > 0 THEN :iResponseBody ELSE "U_RSPJSN" END,
            "U_ERRCD"  = '',
            "U_ERRMSG" = TO_NCLOB(''),
            "U_ERRDTL" = TO_NCLOB(''),
            "U_ERRTS"  = '',
            "U_FLSTG"  = '',
            "U_STGNM"  = 'POSTING_COMPLETED',
            "U_STGSTS" = 'COMPLETED',
            "U_STGST"  = :iPostStartTs,
            "U_STGET"  = :vDbNow,
            "U_STGDUR" = :iPostMs,
            "U_STGSVC" = :iServiceInstance,
            "U_STGRES" = 'Posted Successfully',
            "U_STGECD" = '',
            "U_STGEMG" = TO_NCLOB(''),
            "U_STGHST" = :vNewStgHst,
            "U_NOTPND" = 'N',
            "U_NOTSTS" = 'SENT'
        WHERE "DocEntry" = :iHdrDocEntry
          AND "LineId"   = :iLineId
          AND (
              (COALESCE("U_SVCINST", '') = :iServiceInstance AND COALESCE("U_ATTEMP", 0) = :iAttemptNo AND "U_DOCSTS" = 'PROCESSING')
              OR (
                  COALESCE("U_RESDE", '') = ''
                  AND LENGTH(COALESCE(:vApDocEntry, '')) > 0
                  AND "U_DOCSTS" IN ('FAILED', 'PROCESSING')
                  AND (COALESCE("U_ERRCD", '') = 'UNCERTAIN_5XX' OR COALESCE("U_CURSTG", '') = 'UNCERTAIN_RECONCILE')
                  AND NOT EXISTS (SELECT 1 FROM "@TNX_BGPOST1" D WHERE COALESCE(D."U_RESDE", '') = :vApDocEntry)
              )
              -- FIX: fill a missing DocNum on an already linked line
              OR (
                  :vApDocEntry <> '' AND :vApDocNum <> ''
                  AND COALESCE("U_RESDE", '') = :vApDocEntry
                  AND COALESCE("U_RESDN", '') = ''
                  AND "U_DOCSTS" IN ('COMPLETED', 'FAILED')
              )
          );

        vApplied := ::ROWCOUNT;
    ELSE
        vStageName := CASE WHEN :iOutcome = 'LOGIN_FAILED' THEN 'SERVICE_LAYER_LOGIN' ELSE 'SERVICE_LAYER_POST' END;
        vNewStgHst := TO_NCLOB('[') || :vStgPrefix || TO_NCLOB('{"StageName":"' || :vStageName || '","Status":"FAILED","StartTimestamp":"' || :iPostStartTs || '","EndTimestamp":"' || :iPostEndTs || '","DurationMs":' || TO_NVARCHAR(:iPostMs) || ',"ServiceInstance":"' || :iServiceInstance || '","Result":"FAILED","ErrorCode":"' || COALESCE(:iErrCode, '') || '","ErrorMessage":"') || :vEscErrMsg || TO_NCLOB('"}]');
        vNewErrHst := TO_NCLOB('[') || :vErrPrefix || TO_NCLOB('{"Attempt":' || TO_NVARCHAR(:iAttemptNo) || ',"Stage":"' || :vStageName || '","ErrorCode":"' || COALESCE(:iErrCode, '') || '","ErrorMessage":"') || :vEscErrMsg || TO_NCLOB('","ErrorDetails":"') || :vEscErrDtl || TO_NCLOB('","Timestamp":"' || :vDbNow || '","ServiceInstance":"' || :iServiceInstance || '"}]');

        UPDATE "@TNX_BGPOST1"
        SET "U_DOCSTS" = 'FAILED',
            "U_CURSTG" = CASE WHEN :iErrCode = 'UNCERTAIN_5XX' THEN 'UNCERTAIN_RECONCILE' ELSE 'POSTING_FAILED' END,
            "U_UPDDT"  = :vUpdD, "U_UPDTM" = :vUpdT, "U_UPDTS" = :vDbNow,
            "U_CMPDT"  = :vUpdD, "U_CMPTM" = :vUpdT, "U_CMPTS" = :vDbNow,
            "U_DURMS"  = :iPostMs,
            "U_FINRES" = 'FAILED',
            "U_RESSTS" = 'Failed',
            "U_RSPJSN" = CASE WHEN LENGTH(:iResponseBody) > 0 THEN :iResponseBody ELSE :vSafeErrMsg END,
            "U_FLSTG"  = :vStageName,
            "U_ERRCD"  = COALESCE(:iErrCode, ''),
            "U_ERRMSG" = :vSafeErrMsg,
            "U_ERRDTL" = CASE WHEN LENGTH(:iResponseBody) > 0 THEN :iResponseBody ELSE :vSafeErrMsg END,
            "U_ERRTS"  = :vDbNow,
            "U_FAILCT" = :vCurFailCt + 1,
            "U_ERRHST" = :vNewErrHst,
            "U_STGNM"  = :vStageName,
            "U_STGSTS" = 'FAILED',
            "U_STGST"  = :iPostStartTs,
            "U_STGET"  = :vDbNow,
            "U_STGDUR" = :iPostMs,
            "U_STGSVC" = :iServiceInstance,
            "U_STGRES" = 'FAILED',
            "U_STGECD" = COALESCE(:iErrCode, ''),
            "U_STGEMG" = :vSafeErrMsg,
            "U_STGHST" = :vNewStgHst,
            "U_NOTPND" = 'N',
            "U_NOTSTS" = 'SENT'
        WHERE "DocEntry" = :iHdrDocEntry
          AND "LineId"   = :iLineId
          AND (
              (COALESCE("U_SVCINST", '') = :iServiceInstance AND COALESCE("U_ATTEMP", 0) = :iAttemptNo AND "U_DOCSTS" = 'PROCESSING')
              OR (
                  COALESCE("U_RESDE", '') = ''
                  AND LENGTH(COALESCE(:vApDocEntry, '')) > 0
                  AND "U_DOCSTS" = 'FAILED'
                  AND (COALESCE("U_ERRCD", '') = 'UNCERTAIN_5XX' OR COALESCE("U_CURSTG", '') = 'UNCERTAIN_RECONCILE')
                  AND NOT EXISTS (SELECT 1 FROM "@TNX_BGPOST1" D WHERE COALESCE(D."U_RESDE", '') = :vApDocEntry)
              )
          );

        vApplied := ::ROWCOUNT;
    END IF;

    -- Batch-end HDR_REFRESH debounce:
    --   * Sweeper / immediate recovery (iServiceInstance = '') always refreshes immediately.
    --   * Active batch (iServiceInstance <> '') refreshes only when no CAPTURED/QUEUED/PROCESSING
    --     lines remain for this header (eliminating O(N^2) child scans across large batches).
    IF COALESCE(:iServiceInstance, '') = ''
       OR NOT EXISTS (
           SELECT 1 FROM "@TNX_BGPOST1" R
           WHERE R."DocEntry" = :iHdrDocEntry
             AND R."U_DOCSTS" IN ('CAPTURED', 'QUEUED', 'PROCESSING')
       ) THEN
        CALL "SP_TNX_BGPOST_HDR_REFRESH"(:iHdrDocEntry, :iServiceInstance, :vDbNow);
    END IF;

    SELECT COALESCE("U_TOTDOC", 0), COALESCE("U_PNDDOC", 0), COALESCE("U_PRCDOC", 0),
           COALESCE("U_SUCDOC", 0), COALESCE("U_FAILDOC", 0), COALESCE("U_STATUS", '')
    INTO vTot, vPnd, vPrc, vSuc, vFail, vOvrStatus
    FROM "@TNX_BGPOST"
    WHERE "DocEntry" = :iHdrDocEntry;

    SELECT
        :vApplied AS "Applied",
        CASE WHEN :vApplied = 1 THEN :vFinalOutcome ELSE 'NOT_APPLIED' END AS "FinalOutcome",
        :vFinalOutcome AS "AttemptedOutcome",
        :vApDocEntry AS "ApDocEntry",
        :vApDocNum AS "ApDocNum",
        CASE WHEN :vApplied = 1 AND UPPER(:vChildNotSts) <> 'SENT' AND COALESCE(NULLIF(:vChildNotRec, ''), NULLIF(:vHdrNotRec, ''), :vHdrUsrCd, '') <> '' THEN 1 ELSE 0 END AS "NeedChildNotification",
        COALESCE(NULLIF(:vChildNotRec, ''), NULLIF(:vHdrNotRec, ''), :vHdrUsrCd, '') AS "ChildNotifyTo",
        CASE WHEN :vFinalOutcome = 'SUCCESS'
             THEN 'AP Invoice Posted (GRPO ' || :vSrcDn || ')'
             ELSE 'AP Invoice Posting Failed (GRPO ' || :vSrcDn || ')' END AS "ChildNotifySubject",
        CASE WHEN :vFinalOutcome = 'SUCCESS'
             THEN 'Request ' || :vHdrReqNo || ': GRPO ' || :vSrcDn || ' (DocEntry ' || TO_NVARCHAR(:vSrcDe) || ') posted to AP Invoice DocEntry ' || :vApDocEntry || ' (DocNum ' || :vApDocNum || ').'
             ELSE 'Request ' || :vHdrReqNo || ': GRPO ' || :vSrcDn || ' (DocEntry ' || TO_NVARCHAR(:vSrcDe) || ') failed at stage ' || :vStageName || '. Error (' || COALESCE(:iErrCode, '') || '): ' || :vShortErr END AS "ChildNotifyBody",
        CASE WHEN :vApplied = 1 AND :vPnd = 0 AND :vPrc = 0 AND UPPER(:vHdrNotStsPre) <> 'COMPLETED_SENT' AND COALESCE(NULLIF(:vHdrNotRec, ''), :vHdrUsrCd, '') <> '' THEN 1 ELSE 0 END AS "NeedHeaderEndNotification",
        COALESCE(NULLIF(:vHdrNotRec, ''), :vHdrUsrCd, '') AS "HeaderNotifyTo",
        'Background AP Request ' || :vOvrStatus || ': ' || :vHdrReqNo AS "HeaderNotifySubject",
        'Request ' || :vHdrReqNo || ' (' || :vHdrReqId || ') finished. Total: ' || TO_NVARCHAR(:vTot) || ', Success: ' || TO_NVARCHAR(:vSuc) || ', Failed: ' || TO_NVARCHAR(:vFail) || '.' AS "HeaderNotifyBody",
        :vOvrStatus AS "OverallStatus",
        :vTot AS "Tot",
        :vSuc AS "Suc",
        :vFail AS "Fail"
    FROM DUMMY;
END;
