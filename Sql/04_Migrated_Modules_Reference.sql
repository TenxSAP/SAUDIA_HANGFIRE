-- ============================================================================
-- Reference HANA Objects for Migrated Windows Service Workloads
-- Target: SAP Business One on HANA (Tenant Schemas)
-- NOTE: Do NOT execute destructively against Production. These objects are
--       already expected in the SAP B1 tenant schema; verify existence before
--       enabling each module.
-- ============================================================================

-- 1. Close PO / PR / STR (CloseDocsService)
--   OPOR / OCRD.U_POCDT / OADM.U_POCDT (PO Close)
--   OPRQ / OADM.U_PRCDT (PR Close)
--   "@ME_STR" (U_MESTS, U_MEDOCDT) / OADM.U_STRCDT (STR Close, UDO: ME_OSTR)

-- 2. Bulk Price Update (BulkPriceUpdateService)
--   "@SBO_PL" (U_BPS, U_DocSts, U_Serstat)
--   "@SBO_PL_C0" (U_ICode, U_PLIST, U_NPrice, U_MPricelt, U_MNprice, U_VCode, U_VPrice, U_Status, U_Remarks)
--   OITM, ITM1, ITM9, OPLN, OSPP, SPP1, SPP2, OCRD, OADM

-- 3. MRP Service (MrpRunService — 06:00 AM & 07:00 AM)
--   Procedures:
--     "TNX_MRP_STRCheck"()
--     "TNX_MRP_STRPosting"(ItemGroupCode NVARCHAR, Branch NVARCHAR, ToWhs NVARCHAR)
--   Tables / UDOs:
--     "@ME_STR", "@ME_STR_C0" (UDO: ME_OSTR)
--     "@TNX_MRPLOG" (UDO: TNX_MRPLOG)
--     OITW, OWHS (U_DocType), OITM (U_DocType, U_NSTK, U_VSubGroup, U_PIC), OUOM, OIGE, IGE1 (U_METWHSCD, U_GR)

-- 4. LS POS to SAP Sales Posting (LsPosSyncService — Continuous)
--   Procedures:
--     "SBO_ARINVOICECREATION_DOCNUM"()
--     "SBO_ARINVOICECREATION"(DocEntry NVARCHAR)
--     "SBO_ARCREDITCREATION_DOCNUM"()
--     "SBO_ARCREDITMEMOCREATION"(DocEntry NVARCHAR)
--   Tables / UDOs:
--     "@10X_OLST" (U_SAPSTATUS), "@10X_LST1" (U_STATUS)
--     "@10X_OLCN" (U_SAPSTATUS), "@10X_LCN1" (U_STATUS)
--     OINV / INV1 (U_LSENTRY, U_LSLINE), ORIN / RIN1 (U_LSENTRY, U_LSLINE)

-- Verification Query (Read-Only):
SELECT 'PROCEDURES' AS "Kind", PROCEDURE_NAME AS "Name"
FROM SYS.PROCEDURES
WHERE SCHEMA_NAME = CURRENT_SCHEMA
  AND PROCEDURE_NAME IN (
    'TNX_MRP_STRCheck', 'TNX_MRP_STRPosting',
    'SBO_ARINVOICECREATION_DOCNUM', 'SBO_ARINVOICECREATION',
    'SBO_ARCREDITCREATION_DOCNUM', 'SBO_ARCREDITMEMOCREATION'
  )
UNION ALL
SELECT 'TABLES', TABLE_NAME
FROM SYS.TABLES
WHERE SCHEMA_NAME = CURRENT_SCHEMA
  AND TABLE_NAME IN ('@ME_STR', '@ME_STR_C0', '@SBO_PL', '@SBO_PL_C0', '@10X_OLST', '@10X_LST1', '@10X_OLCN', '@10X_LCN1');
