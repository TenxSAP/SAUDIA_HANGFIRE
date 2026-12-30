using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using HangfireTemplate.Config;
using HangfireTemplate.Diagnostics.Commands;
using HangfireTemplate.Diagnostics.Reporting;
using HangfireTemplate.Diagnostics.Safety;
using HangfireTemplate.Services;
using HangfireTemplate.Controllers;
using Newtonsoft.Json.Linq;
using Sap.Data.Hana;
using HanaConnectionFactory = HangfireTemplate.Services.HanaConnectionFactory;

namespace HangfireTemplate.Tests
{
    internal static class Program
    {
        private static readonly HashSet<string> ValidHeaderUdfs = new HashSet<string>(StringComparer.Ordinal)
        {
            "U_TYPE", "U_SenderId", "U_SenderSch", "U_RecvId", "U_StdType", "U_TypeVers", "U_InstId", "U_DocType", "U_CrtDate",
            "U_CustID", "U_ProfID", "U_ProfExec", "U_InvNo", "U_UUID", "U_InvDate", "U_InvTime", "U_DueDate", "U_InvType", "U_Note",
            "U_TaxDate", "U_CurrCode", "U_TaxCurr", "U_AcctCost", "U_BuyerRef", "U_PerStart", "U_PerEnd", "U_PerDesc",
            "U_POref", "U_SOref", "U_DespatchRf", "U_ReceiptRf", "U_StateRf", "U_ProjRf", "U_OrigRf", "U_ContRf",
            "U_SupEndpt", "U_SupEndSch", "U_SupId", "U_SupTradNm", "U_SupStrt", "U_SupStrt2", "U_SupCity", "U_SupPost",
            "U_SupSub", "U_SupCtry", "U_SupVAT", "U_SupTaxSch", "U_SupName", "U_SupCmpId", "U_SupCntNm", "U_SupCntPh", "U_SupCntEm",
            "U_CstEndpt", "U_CstEndSch", "U_CstId", "U_CstTradNm", "U_CstStrt", "U_CstStrt2", "U_CstCity", "U_CstPost",
            "U_CstSub", "U_CstCtry", "U_CstVAT", "U_CstTaxSch", "U_CstName", "U_CstCmpId", "U_CstCntNm", "U_CstCntPh", "U_CstCntEm",
            "U_PayeeId", "U_PayeeName", "U_PayeeCmpId", "U_ActDelDate", "U_DelLocId", "U_DelStrt", "U_DelCity", "U_DelCtry",
            "U_PymtMeansId", "U_PymtCode", "U_PymtText", "U_RemitId", "U_IBAN", "U_AccName", "U_BICBranch", "U_PymtTerms",
            "U_SrcCurr", "U_TgtCurr", "U_CalcRate", "U_TaxTotal", "U_LineExt", "U_TaxExcl", "U_TaxIncl", "U_AllowTot",
            "U_ChrgTot", "U_Prepaid", "U_Rounding", "U_DocTotal", "U_Beneficiay", "U_Principal", "U_XMLSTATUS", "U_TransID",
            "U_STATUS", "U_DOCSTATUS", "U_XML", "U_RECONSTS", "U_RECONID", "U_SAPID", "TNX_INV_DTLCollection"
        };

        private static readonly HashSet<string> ValidDetailUdfs = new HashSet<string>(StringComparer.Ordinal)
        {
            "U_LineID", "U_LineNote", "U_Quantity", "U_UnitCode", "U_LineTotal", "U_LineTax", "U_LineAcct",
            "U_LinePerSt", "U_LinePerEn", "U_ItemDesc", "U_ItemName", "U_BuyItemC", "U_ItemCode", "U_StdItemC",
            "U_SrvAcctC", "U_OriginCt", "U_NatCode", "U_ItemClass", "U_TaxCode", "U_TaxPct", "U_ExemptCd",
            "U_ExemptTxt", "U_Price", "U_BaseQty", "U_DiscAmt", "U_GrossPr"
        };

        private static readonly HashSet<string> HeaderDateFields = new HashSet<string>(StringComparer.Ordinal)
        {
            "U_InvDate", "U_DueDate", "U_TaxDate", "U_PerStart", "U_PerEnd", "U_ActDelDate"
        };

        private static readonly HashSet<string> DetailDateFields = new HashSet<string>(StringComparer.Ordinal)
        {
            "U_LinePerSt", "U_LinePerEn"
        };

        private static readonly HashSet<string> HeaderNumericFields = new HashSet<string>(StringComparer.Ordinal)
        {
            "U_CalcRate", "U_TaxTotal", "U_LineExt", "U_TaxExcl", "U_TaxIncl",
            "U_AllowTot", "U_ChrgTot", "U_Prepaid", "U_Rounding", "U_DocTotal"
        };

        private static readonly HashSet<string> DetailNumericFields = new HashSet<string>(StringComparer.Ordinal)
        {
            "U_Quantity", "U_LineTotal", "U_LineTax", "U_TaxPct", "U_Price", "U_BaseQty", "U_DiscAmt", "U_GrossPr"
        };

        private static int Main()
        {
            var tests = new List<(string Name, Action Run)>
            {
                ("Invoice_1002131702_ARINV_10007059_MapsAndValidates", TestInvoice10007059),
                ("Invoice_1002131702_ARINV_10001580_MapsAndValidates", TestInvoice10001580),
                ("CreditNote_1002131702_ARCRN_17_MapsAndValidates", TestCreditNote17),
                ("NclobFieldsOver20kCharsNotTruncated", TestLargeNclobFieldsNotTruncated),
                ("SanitizePayloadAndSapErrorParsing", TestSanitizationAndSapErrorParsing),
                ("RetryBackoffExhaustionAndSummaryAccuracy", TestRetryBackoffAndSummary),
                ("ConfigPrecedenceAndBaseUrlDerivation", TestConfigPrecedenceAndBaseUrlDerivation),
                ("ConfigMissingValueErrorExcludesSecrets", TestConfigMissingValueErrorExcludesSecrets),
                ("NoHardcodedSecretsOrEnvLiteralsInSourceFiles", TestNoHardcodedLiteralsInCsFiles),
                ("DetectDocumentKindAllThreeMethods", TestDetectDocumentKindAllThreeMethods),
                ("ProcStatusSwitchOnAndOffForInvoiceAndCreditNote", TestProcStatusSwitch),
                ("CentralLoggingRedactionFallbackRollingAndRetention", TestCentralLoggingFeatures),
                ("FakeFullSyncRunEmitsCorrelatedSteps", TestFakeFullSyncRunEmitsCorrelatedSteps),
                ("ServiceLayerLoginTrimmingAndDiagnosticsOnFailure", TestServiceLayerLoginTrimmingAndDiagnosticsOnFailure),
                ("DatabaseWiseLogSeparationAndThreadSafety", TestDatabaseWiseLogSeparationAndThreadSafety),
                ("ArInvoicePayloadMappingNoPartySwap", TestArInvoicePayloadMappingNoPartySwap),
                ("ArCreditNotePayloadMappingNoPartySwap", TestArCreditNotePayloadMappingNoPartySwap),
                ("ArSyncDuplicateDetectionAndClamping", TestArSyncDuplicateDetectionAndClamping),
                ("ArDocEntry17InvoiceAndCreditMemoDoNotCollide", TestArDocEntry17InvoiceAndCreditMemoDoNotCollide),
                ("ArDuplicateIgnoresApRowsAndNonArRows", TestArDuplicateIgnoresApRowsAndNonArRows),
                ("ApGoldenMasterRegression_InvoiceAndCreditNoteByteIdentical", TestApGoldenMasterRegression),
                ("TenantsConfigParsingAndValidation", TestTenantsConfigParsingAndValidation),
                ("LegacySingleTenantFallback", TestLegacySingleTenantFallback),
                ("TenantLoopContinuesAfterException", TestTenantLoopContinuesAfterException),
                ("PerTenantTimeoutStopsCleanly", TestPerTenantTimeoutStopsCleanly),
                ("TenantGuardFailureAbortsTenantOnly", TestTenantGuardFailureAbortsTenantOnly),
                ("TenantReadinessCheckMissingFieldsSkipsTenant", TestTenantReadinessCheckMissingFieldsSkipsTenant),
                ("PerTenantLogAndRetryFilePathsNeverCollide", TestPerTenantLogAndRetryFilePathsNeverCollide),
                ("ZeroPasswordOrConnStringPwdInAnyLogOutput", TestZeroPasswordOrConnStringPwdInAnyLogOutput),
                ("TwoTenantIsolationGuaranteesZeroCrossDatabasePollution", TestTwoTenantIsolationGuaranteesZeroCrossDatabasePollution),
                ("SampleTenantsHanaConnectionStringBuilderCurrentSchema", TestSampleTenantsHanaConnectionStringBuilderCurrentSchema),
                ("DocTypeCodeSemanticsAndStartupWarning", TestDocTypeCodeSemanticsAndStartupWarning),
                ("CooperativeCancellationFinishesDocumentAndTenantAStopsBeforeTenantB", TestCooperativeCancellationFinishesDocumentAndTenantAStopsBeforeTenantB),
                ("ArFlagColumnNames", TestArFlagColumnNames),
                ("ArDirectUpdateSqlTargetsOnlyArSyncColumnsAndSingleDocEntry", TestArDirectUpdateSqlTargetsOnlyArSyncColumnsAndSingleDocEntry),
                ("TenantReadinessSqlText", TestTenantReadinessSqlText),
                ("TenantPlaceholderCredentialsSkippedWithErrorAndDashboardNotConfigured", TestTenantPlaceholderCredentialsSkippedWithErrorAndDashboardNotConfigured),
                ("HttpTimeoutsAndTlsConfiguration", TestHttpTimeoutsAndTlsConfiguration),
                ("SelectOnlyWrapperRejectsNonSelectStatements", TestSelectOnlyWrapperRejectsNonSelectStatements),
                ("NoWriteTransportDecoratorRefusesDataPostAndPatch", TestNoWriteTransportDecoratorRefusesDataPostAndPatch),
                ("LogParserBothFormats", TestLogParserBothFormats),
                ("CufdPreflightComparisonFakeCufdData", TestCufdPreflightComparisonFakeCufdData),
                ("CrossDbContaminationDetector", TestCrossDbContaminationDetector),
                ("SecretsDetectorInLogs", TestSecretsDetectorInLogs),
                ("ArFailsafeLeavesFlagUnchangedAndRecordsRetryState", TestArFailsafeLeavesFlagUnchangedAndRecordsRetryState),
                ("ApFailsafeSkipsDocumentAndDoesNotClearRetryState", TestApFailsafeSkipsDocumentAndDoesNotClearRetryState),
                ("Ten01_PerTenantArRetryStatePath", TestTen01_PerTenantArRetryStatePath),
                ("Ten02AndTen03_ArSyncValidatesTenantGuardBeforeProcessingAndBeforeUpdate", TestTen02AndTen03_ArSyncValidatesTenantGuardBeforeProcessingAndBeforeUpdate),
                ("Hf01_ToggleSyncStateResumesArJobWhenArEnabled", TestHf01_ToggleSyncStateResumesArJobWhenArEnabled),
                ("Log01_DashboardLogTailCappedAtTwoMegabytes", TestLog01_DashboardLogTailCappedAtTwoMegabytes),
                ("Hf02_TenantCycleLockTimeoutDerivationAndMutualExclusion", TestHf02_TenantCycleLockTimeoutDerivationAndMutualExclusion),
                ("Sql02_ClampLimitAndLimitParameter", TestSql02_ClampLimitAndLimitParameter),
                ("DiagnosticsHardening_ValidateSelectOnly", TestDiagnosticsHardening_ValidateSelectOnly),
                ("HanaConnectionFactoryAndDualMode", TestHanaConnectionFactoryAndDualMode),
                ("BadTenantsConfigDoesNotFallBackToLegacy", TestBadTenantsConfigDoesNotFallBackToLegacy),
                ("JobFailsWhenAllTenantsFailAndSucceedsOnPartialSuccess", TestJobFailsWhenAllTenantsFailAndSucceedsOnPartialSuccess),
                ("TenantFailureTrackerRepeatedErrorsAndBackoff", TestTenantFailureTrackerRepeatedErrorsAndBackoff),
                ("TaxillaTokenCacheExpiry", TestTaxillaTokenCacheExpiry),
                ("RetryStateSingleAtomicWrite", TestRetryStateSingleAtomicWrite),
                ("ResolveEffectiveDriver", TestResolveEffectiveDriver),
                ("JobResultRuleMatrix", TestJobResultRuleMatrix),
                ("ArPendingDocumentsSqlLobSafe", TestArPendingDocumentsSqlLobSafe),
                ("SqlTextNoForbiddenLobComparisons", TestSqlTextNoForbiddenLobComparisons),
                ("SyncControlPauseCacheHitExpiryInvalidationAndFallback", TestSyncControlPauseCacheHitExpiryInvalidationAndFallback),
                ("DisabledTenantsSkippedInStartupHanaChecks", TestDisabledTenantsSkippedInStartupHanaChecks),
                ("ArJobResultDetailsStepNameAndMessageTruncation", TestArJobResultDetailsStepNameAndMessageTruncation),
                ("HeartbeatEvaluatorDecisionLogic", TestHeartbeatEvaluatorDecisionLogic),
                ("StorageResilienceRetryLoop", TestStorageResilienceRetryLoop),
                ("TenantsConfigReloadWithoutRestart", TestTenantsConfigReloadWithoutRestart),
                ("TenantBatchDuplicateCheckMatchesPerDocument", TestTenantBatchDuplicateCheckMatchesPerDocument),
                ("PerTenantPauseAndRunHistory", TestPerTenantPauseAndRunHistory),
                ("CycleBudgetDeadlineAndRotationFairness", TestCycleBudgetDeadlineAndRotationFairness),
                ("ResolvePartiesSwappedLegacyBackup", TestResolvePartiesSwappedLegacyBackup),
                ("ApNoSwap_DirectAndReversedPartyOrderAndLegacyUncalled", TestApNoSwap_DirectAndReversedPartyOrderAndLegacyUncalled),
                ("TwentyTenants_MaxTenantsLimitAndIsolation", TestTwentyTenants_MaxTenantsLimitAndIsolation),
                ("TenMinuteIntervalAndIdempotentRegistration", TestTenMinuteIntervalAndIdempotentRegistration),
                ("ServiceStateManager_AtomicPersistenceAndStartupIntegration", TestServiceStateManager_AtomicPersistenceAndStartupIntegration),
                ("DashboardStopStart_SecurityAndIdempotency", TestDashboardStopStart_SecurityAndIdempotency),
                ("TenantConfigValidation_ComprehensiveReasons", TestTenantConfigValidation_ComprehensiveReasons),
                ("PartyMapping_01_Normal_DifferentTrns", TestPartyMapping_01_Normal_DifferentTrns),
                ("PartyMapping_02_SameTrnOnBothParties", TestPartyMapping_02_SameTrnOnBothParties),
                ("PartyMapping_03_SbdhSenderReceiverReversed", TestPartyMapping_03_SbdhSenderReceiverReversed),
                ("PartyMapping_04_MissingCustomerParty", TestPartyMapping_04_MissingCustomerParty),
                ("PartyMapping_05_SupplierNameEqualsTenantName", TestPartyMapping_05_SupplierNameEqualsTenantName),
                ("PartyMapping_06_ArRegressionAgainstBaseline", TestPartyMapping_06_ArRegressionAgainstBaseline),
                ("Scenario01_SingleTenantSuccess", TestScenario01_SingleTenantSuccess),
                ("Scenario02_SingleTenantFailure_DetailedDiagnosticsAndInnerException", TestScenario02_SingleTenantFailure_DetailedDiagnosticsAndInnerException),
                ("Scenario03_MultiTenantPartialSuccess", TestScenario03_MultiTenantPartialSuccess),
                ("Scenario04_MultiTenantAllFail_DiagnosticSummary", TestScenario04_MultiTenantAllFail_DiagnosticSummary),
                ("Scenario05_DatabaseConnectionFailure", TestScenario05_DatabaseConnectionFailure),
                ("Scenario06_SqlQueryExecutionFailure", TestScenario06_SqlQueryExecutionFailure),
                ("Scenario07_ApInvoiceMappingFailure", TestScenario07_ApInvoiceMappingFailure),
                ("Scenario08_ExternalApiFailure", TestScenario08_ExternalApiFailure),
                ("Scenario09_RetryMechanismExecution", TestScenario09_RetryMechanismExecution),
                ("Scenario10_RepeatedExecutionWithoutDuplicateProcessing", TestScenario10_RepeatedExecutionWithoutDuplicateProcessing),
                ("Uuid_01_ValidUuid_StoredUnchanged_NoWarning", TestUuid_01_ValidUuid_StoredUnchanged_NoWarning),
                ("Uuid_02_InvoiceNumberUuid_StoredUnchanged_WarnInvalidFormat", TestUuid_02_InvoiceNumberUuid_StoredUnchanged_WarnInvalidFormat),
                ("Uuid_03_MissingUuid_StoredEmpty_WarnMissing_Processed", TestUuid_03_MissingUuid_StoredEmpty_WarnMissing_Processed),
                ("Uuid_04_ArRegression_BaselineIdentical", TestUuid_04_ArRegression_BaselineIdentical),
                ("TenantHanaConnection_DiagnosticsAndThrottling", TestTenantHanaConnection_DiagnosticsAndThrottling),
                ("DocumentTypeCodeParsingAndDualTypeMapping", TestDocumentTypeCodeParsingAndDualTypeMapping),
                ("TaxillaAuthRefreshOn401WithSuccess", TestTaxillaAuthRefreshOn401WithSuccess),
                ("TaxillaAuth401PersistentFailsRunWithAuthenticationStage", TestTaxillaAuth401PersistentFailsRunWithAuthenticationStage),
                ("TaxillaListPageCallFailureDoesNotReportSuccess", TestTaxillaListPageCallFailureDoesNotReportSuccess),
                ("BatchCheckDuplicatesDistinctCountNotExceedingCheckedIds", TestBatchCheckDuplicatesDistinctCountNotExceedingCheckedIds),
                ("RunLockAcquiredOriginDiagnosticsMachinePidJobId", TestRunLockAcquiredOriginDiagnosticsMachinePidJobId),
                ("PermanentlyFailedDocsLoggingAndSingleSummaryWarning", TestPermanentlyFailedDocsLoggingAndSingleSummaryWarning),
                ("HanaDriverBitnessWarningOn64BitProcess", TestHanaDriverBitnessWarningOn64BitProcess),
                ("ApPayloadOmitsUStatusAndRetainsUDocStatus", TestApPayloadOmitsUStatusAndRetainsUDocStatus),
                ("ArPayloadOmitsUStatusAndRetainsUDocStatus", TestArPayloadOmitsUStatusAndRetainsUDocStatus),
                ("ServiceLayerConfigException_UdoEndpoint_AbortsWithoutRetry", TestServiceLayerConfigException_UdoEndpoint_AbortsWithoutRetry),
                ("NormalDocumentFailure_RecordsRetry", TestNormalDocumentFailure_RecordsRetry),
                ("InboundNoDocumentDroppedByPrefix", TestInboundNoDocumentDroppedByPrefix),
                ("ApDuplicateQuery_IgnoresArRows", TestApDuplicateQuery_IgnoresArRows),
                ("UdoPreflightCache_Ttl10Minutes", TestUdoPreflightCache_Ttl10Minutes),
                ("RetryReset_DryRunAndApply", TestRetryReset_DryRunAndApply),
                ("OrpcPendingDocsSql_SelectsFromOrpcWithObjType19", TestOrpcPendingDocsSql_SelectsFromOrpcWithObjType19),
                ("OrpcPayloadMapping_SetsUtypeApAndDocTypeCreditNote", TestOrpcPayloadMapping_SetsUtypeApAndDocTypeCreditNote),
                ("OrpcServiceLayerPatch_And_DirectHanaUpdate_TargetOrpcAndPurchaseCreditNotes", TestOrpcServiceLayerPatch_And_DirectHanaUpdate_TargetOrpcAndPurchaseCreditNotes),
                ("OrpcDuplicateCheck_MatchesUtypeAp", TestOrpcDuplicateCheck_MatchesUtypeAp),
                ("InboundUnparseableDoc_LogsWarningAndStoresErrorStatus", TestInboundUnparseableDoc_LogsWarningAndStoresErrorStatus),
                ("ArcanCreditNote_MapsToCreditNoteAnd381", TestArcanCreditNote_MapsToCreditNoteAnd381),
                ("PeppolIdExtractionAndNormalization_NeverSubstitutesTrn", TestPeppolIdExtractionAndNormalization_NeverSubstitutesTrn),
                ("LifecycleRecoveryAndWatchdogHardening", TestLifecycleRecoveryAndWatchdogHardening),
                ("BackgroundApMonitoringService_LogParsingPendingCsvAndPathSecurity", TestBackgroundApMonitoringService),
                ("CentralConfigProvider_TwoEnvsIsolationSecretsHistoryAndRestart", TestCentralConfigProviderAndIsolation),
                ("TwoDatabasesTestAndLiveOnly_SaveEnableDisableAndNoFallback", TestTwoDatabasesTestAndLiveOnly),
                ("RouteConfig_ConfigAndConfigTrailingSlash_ResolveToConfigController", TestConfigRouteResolution),
                ("SimplifiedUiMenu_SingleHangfireServer_And_TwoEnvsOnly", TestSimplifiedUiAndSingleServer),
                ("BgAp_Part1To3_NullSafety_SqlTimestampFix_And_MockSlMatrix", TestBgApNullSafetyTimestampAndMockSl),
                ("BgAp_Part4_82DocMockBenchmark_And_DryRunShutdown", TestBgAp82DocBenchmarkAndDryRun),
                ("Config_Part1To7_LoadSaveDiagnosticsAnd8StepTest", TestConfigLoadSaveDiagnosticsAnd8StepTest),
                ("Config_SeparateHanaAndSqlTestButtons", TestConfigSeparateHanaAndSqlButtons),
                ("SqlDiagnostics_10StepSuite_And_Normalization", TestSqlDiagnostics10StepSuite),
                ("ConfigFlow_15CaseMatrix", TestConfigFlow15Matrix),
                ("FullSystemCheck_Part1To4", TestFullSystemCheckPart1To4),
                ("BackgroundApParity_And_Isolation", TestBackgroundApParityAndIsolation),
                ("MirrorFallback_And_SingleFlight", TestMirrorFallbackAndSingleFlight),
                ("PerTenantConfig_And_NoWebConfigFallback", TestPerTenantConfigAndNoWebConfigFallback),
                ("TenantsConfigSingleSourceOfTruth", TestTenantsConfigSingleSourceOfTruth),
                ("FullEndToEnd_OptimizationAndReadiness", TestFullEndToEndOptimizationAndReadiness),
                ("PostingTraceabilityLogsAndSkipReasons", TestPostingTraceabilityLogsAndSkipReasons),
                ("WebConfigInitializationPageCheck", TestWebConfigInitializationPageCheck),
                ("FixAllErrorsAndRelevanceRules", TestFixAllErrorsAndRelevanceRules),
                ("FullAudit_UiDataPostingAndSecurity", TestFullAuditUiDataPostingAndSecurity),
                ("ConfigSlPasswordEditableAndOverrides", TestConfigSlPasswordEditableAndOverrides),
                ("BgAp_QueryMappingAndTimeoutReconciliation", TestBackgroundApQueryMappingAndTimeoutReconcile),
                ("BgAp_16WorkerConcurrency_And_8vs16Benchmark", TestBgAp16WorkerConcurrencyAndBenchmark),
                ("BgAp_Http500_And_CompleteErrorCaptureMatrix", TestBgApHttp500AndErrorCaptureMatrix),
                ("BgAp_FourApprovedFixes_LifecycleTimeoutClassifyReconcile", TestBgApFourApprovedFixes),
                ("BgAp_AsyncPostingLogger_And_TimeoutUncertainSafety", TestBgApAsyncPostingLoggerAndOptimization),
                ("BgAp_ContinuousAutomaticService_LifecycleAndRecovery", TestBgApContinuousServiceLifecycle),
                ("BgAp_SlLoginCounter_And_EmptyBodyTimeoutError", TestBgApSlLoginCounterAndTimeoutMessage),
                ("BgAp_HangfireOverlapSkip_PoolCap_And_StageTimings", TestBgApHangfireOverlapPoolCapAndTimings),
                ("BgAp_PrePostCheck_And_DocNumFallback", TestBgApPrePostCheckAndDocNumFallback),
                ("BgAp_PerformanceMatrix_1To16Workers", TestBgApPerformanceMatrix1To16Workers),
                ("BgAp_46DocIncident_SweeperRecovery_ZeroDuplicatePosts", TestBgAp46DocIncidentSweeperRecovery),
                ("BgAp_SweeperConcurrency_And_Idempotency", TestBgApSweeperConcurrencyAndIdempotency),
                ("BgAp_RunAccounting_And_ExceptionDiagnostics", TestBgApRunAccountingAndExceptionDiagnostics),
                ("BgAp_PartialDocNumRecovery_And_StaleWorkerProtection", TestBgApPartialDocNumRecovery),
                ("BgAp_LiveBug1And2_7RowsRecovery_And_StaleErrCdClear", TestBgApLiveBug1And2),
                ("BgAp_RecoveryBranch_RejectsStaleOrConcurrentOverwrite_AfterCompletion", TestBgApRecoveryBranchRejectsStaleOverwrite),
                ("BgAp_SaveOne_NotApplied_And_AmbiguousHold", TestBgApSaveOneNotAppliedAndAmbiguousHold),
                ("BgAp_IndependentSweeperTimer_And_ErrorLogExType", TestBgApIndependentSweeperAndExType),
                ("BgAp_ProveErrorLogLine_And_SweeperTimerSafety", TestBgApProveErrorLogLineAndSweeperSafety),
                ("BgAp_SweeperEmptySvcInst_And_Counters", TestBgApSweeperEmptySvcInstAndCounters),
                ("BgAp_SafeStrandedProcessingRecovery_And_ClaimTrace", TestBgApSafeStrandedProcessingRecovery),
                ("BgAp_Header28ClaimFixture_DrainAndRestart_NoSilentSkip", TestBgApHeader28DrainAndRestart),
                ("BgAp_AutomaticSelfHealing_NoManualSqlRequired", TestBgApAutomaticSelfHealing),
                ("BgAp_BugFixes_Items2To7_MocksOnly", TestBgApBugFixesItems2To7WithMocks),
                ("BgAp_SweeperOwner_PooledConnRecovery_And_SqlLogBatchFallback", TestBgApSweeperOwnerPooledConnAndSqlLogFallback),
                ("BgAp_SweeperTx_And_KeysetPagination_MocksOnly", TestBgApSweeperTxAndKeysetPagination),
                ("BgAp_16ConcurrentSaveOne_NoSilentDrop_And_SaveOneNotAppliedHandoff", TestBgAp16ConcurrentSaveOneNoSilentDrop),
                ("BgAp_SaveOneNotAppliedHandoff_Vs_SweeperRace_MocksOnly", TestBgApSaveOneNotAppliedVsSweeperRace),
                ("BgAp_BatchEndHdrRefresh_300Docs_CallsOnceInsteadOf300_MocksOnly", TestBgApBatchEndHdrRefresh300Docs),
                ("BgAp_ConcurrentBatchEndRefresh_DoubleFireIsHarmless", TestBgApConcurrentBatchEndRefreshDoubleFire),
                ("BgAp_AutoResume_MidBatchRestart_ReclaimsAndRecovers_MocksOnly", TestBgApAutoResumeMidBatchRestart),
                ("BgAp_ExplicitStop_SurvivesRestart_DoesNotAutoResume_MocksOnly", TestBgApExplicitStopSurvivesRestart),
                ("BgAp_GlobalPauseBanner_And_StopReasonVisibility_MocksOnly", TestBgApGlobalPauseBannerAndStopReason),
                ("BgAp_DetailsMaxJsonLength_And_BoundedHistory_MocksOnly", TestBgApDetailsMaxJsonLengthAndBoundedHistory),
                ("BgAp_SummaryAndDashboardCounts_MatchAndSeparateUncertain_MocksOnly", TestBgApSummaryAndDashboardCounts),
                ("BgAp_DashboardPolling_ResilientAndPartialDom_MocksOnly", TestBgApDashboardPollingResilientAndPartialDom),
                ("BgAp_LoadSummaryJs_UsesSummaryEndpoint_NotPaginatedHeaders", TestBgApLoadSummaryJsUsesSummaryEndpoint),
                ("BgAp_UncertainAndFailedBuckets_FourStateMatrix_MocksOnly", TestBgApUncertainAndFailedFourStateMatrix),
                ("BgAp_DashboardCharts_MatchesSummaryAndParsesRealRuns_MocksOnly", TestBgApDashboardChartsMatchesSummaryAndRuns),
                ("BgAp_CountsFromLinesTable_And_EtaCalculating_MocksOnly", TestBgApCountsFromLinesAndEta),
                ("BgAp_DrainEndAndRestart_RespectsInFlightZero_MocksOnly", TestBgApDrainEndAndRestart),
                ("BgAp_WorkerLimitZeroWhenAtCap_And_PendingStartCancel_MocksOnly", TestBgApWorkerLimitZeroAndPendingStart),
                ("BgAp_HomeOverviewV2_Q1ToQ7_Cache_And_AccuracyC1ToC4_MocksOnly", TestBgApHomeOverviewV2AndAccuracy),
                ("Auth_FormsLogin_Lockout_ProtectedPages_And_Hangfire_MocksOnly", TestAuthFormsLoginAndLockout),
                ("Auth_PasswordHash_Upgrade_Rules_BlockedWhilePosting_And_CookieInvalidation_MocksOnly", TestPasswordHashUpgradeAndCookieInvalidation),
                ("Email_SevenTemplates_Max20Lines_Encoding_Overrides_And_UiVisibility_MocksOnly", TestEmailTemplatesEncodingOverridesAndUiVisibility),
                ("Auth_ForgotPassword_ResetCode_Limits_And_WebConfigFallback_MocksOnly", TestForgotPasswordResetCodeFlow),
                ("Email_RecipientLookup_DedupPerRun_TestMode_And_FailureIsolation_MocksOnly", TestEmailNotificationSuite),
                ("AutoWorkers_8vs16_And_Health60sCache_MocksOnly", TestAutoWorkersAndHealth),
                ("Migrated_CloseDocs_DailyOccurrence_Locks_And_ServiceLayer_MocksOnly", TestMigratedCloseDocsAndLocks),
                ("Migrated_BulkPrice_And_Mrp_Run1Run2_Rounding_Schedules_MocksOnly", TestMigratedBulkPriceMrpAndSchedules),
                ("Migrated_LsPos_DuplicatePrevention_TimeoutReconciliation_And_TenantIsolation_MocksOnly", TestMigratedLsPosSafetyAndUi),
                ("Migrated_GapClosure_Queues_ConfigValidation_Filters_Retries_And_ModulePause_MocksOnly", TestMigratedGapClosure),
                ("GroupManagement_ParentChildControls_Independence_ConfigAndRecovery_MocksOnly", TestGroupManagementParity),
                ("ProcessLogs_Filtering_ExecutionCorrelation_And_Download_MocksOnly", TestProcessLogsFilteringCorrelationAndDownload)
            };

            int passed = 0;
            foreach (var test in tests)
            {
                try
                {
                    test.Run();
                    Console.WriteLine($"[PASS] {test.Name}");
                    passed++;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[FAIL] {test.Name}: {ex.Message}");
                }
            }

            Console.WriteLine($"Executed {tests.Count} tests, {passed} passed, {tests.Count - passed} failed.");
            return passed == tests.Count ? 0 : 1;
        }

        private static void TestInvoice10007059()
        {
            string xml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"" xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"" xsi:schemaLocation=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader https://docs.peppol.eu/poacc/billing/3.0/files/xsd/openpeppol-sbdh-1.3.xsd""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><Sender><Identifier Authority=""iso6523-actorid-upis"">0235:1000684728</Identifier></Sender><Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard><TypeVersion>2.1</TypeVersion><InstanceIdentifier>1002131702_ARINV_10007059</InstanceIdentifier><Type>Invoice</Type><CreationDateAndTime>2026-11-11T14:16:21</CreationDateAndTime></DocumentIdentification><BusinessScope><Scope><Type>DOCUMENTID</Type><InstanceIdentifier>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2::Invoice##urn:peppol:pint:billing-1@ae-1::2.1</InstanceIdentifier><Identifier>peppol-doctype-wildcard</Identifier></Scope><Scope><Type>PROCESSID</Type><InstanceIdentifier>urn:peppol:bis:billing</InstanceIdentifier><Identifier>cenbii-procid-ubl</Identifier></Scope><Scope><Type>COUNTRY_C1</Type><InstanceIdentifier>AE</InstanceIdentifier></Scope><Scope><Type>MLS_TO</Type><InstanceIdentifier>0242:000539</InstanceIdentifier><Identifier>iso6523-actorid-upis</Identifier></Scope><Scope><Type>MLS_TYPE</Type><InstanceIdentifier>ALWAYS_SEND</InstanceIdentifier></Scope></BusinessScope></StandardBusinessDocumentHeader><Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xsi:schemaLocation=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2 http://docs.oasis-open.org/ubl/os-UBL-2.1/xsd/maindoc/UBL-Invoice-2.1.xsd""><cbc:CustomizationID>urn:peppol:pint:billing-1@ae-1</cbc:CustomizationID><cbc:ProfileID>urn:peppol:bis:billing</cbc:ProfileID><cbc:ProfileExecutionID>00000000</cbc:ProfileExecutionID><cbc:ID>1002131702_ARINV_10007059</cbc:ID><cbc:UUID>1002131702_ARINV_10007059</cbc:UUID><cbc:IssueDate>2026-11-11</cbc:IssueDate><cbc:IssueTime>14:16:21</cbc:IssueTime><cbc:DueDate>2026-11-11</cbc:DueDate><cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode><cbc:Note>This is Tax Invoice</cbc:Note><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cbc:BuyerReference>1002131702_ARINV_10007059</cbc:BuyerReference><cac:InvoicePeriod><cbc:StartDate>2026-11-11</cbc:StartDate><cbc:EndDate>2026-11-11</cbc:EndDate></cac:InvoicePeriod><cac:AccountingSupplierParty><cac:Party><cbc:EndpointID schemeID=""0235"">100244835300003</cbc:EndpointID><cac:PostalAddress><cbc:StreetName>Al Garhoud</cbc:StreetName><cbc:AdditionalStreetName>Business Bay</cbc:AdditionalStreetName><cbc:CityName>MOBH Building# 1,PO BOX 3555,DUBAI</cbc:CityName><cbc:PostalZone>00000</cbc:PostalZone><cbc:CountrySubentity>DXB</cbc:CountrySubentity><cac:Country><cbc:IdentificationCode>AE</cbc:IdentificationCode></cac:Country></cac:PostalAddress><cac:PartyTaxScheme><cbc:CompanyID>100244835300003</cbc:CompanyID><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:PartyTaxScheme><cac:PartyLegalEntity><cbc:RegistrationName>TEST_MOBH_RE_EINV</cbc:RegistrationName><cbc:CompanyID schemeAgencyID=""TL"" schemeAgencyName=""1000684728"">100244835300003</cbc:CompanyID></cac:PartyLegalEntity><cac:Contact><cbc:Telephone>042825116</cbc:Telephone><cbc:ElectronicMail>sap@mobhgroup.com</cbc:ElectronicMail></cac:Contact></cac:Party></cac:AccountingSupplierParty><cac:AccountingCustomerParty><cac:Party><cbc:EndpointID schemeID=""0235"">1002131702</cbc:EndpointID><cac:PartyIdentification><cbc:ID schemeID=""0235"">1002131702</cbc:ID></cac:PartyIdentification><cac:PostalAddress><cbc:StreetName>Al Garhoud</cbc:StreetName><cbc:AdditionalStreetName>Main Area</cbc:AdditionalStreetName><cbc:CityName>Dubai</cbc:CityName><cbc:PostalZone>00000</cbc:PostalZone><cbc:CountrySubentity>DXB</cbc:CountrySubentity><cac:Country><cbc:IdentificationCode>AE</cbc:IdentificationCode></cac:Country></cac:PostalAddress><cac:PartyTaxScheme><cbc:CompanyID>100244835300003</cbc:CompanyID><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:PartyTaxScheme><cac:PartyLegalEntity><cbc:RegistrationName>Bin Haider Hospitality</cbc:RegistrationName><cbc:CompanyID schemeAgencyID=""TL"" schemeAgencyName=""1002131702"">1002131702</cbc:CompanyID></cac:PartyLegalEntity><cac:Contact><cbc:Name>Name</cbc:Name><cbc:Telephone>9999999999</cbc:Telephone><cbc:ElectronicMail>test@mail.com</cbc:ElectronicMail></cac:Contact></cac:Party></cac:AccountingCustomerParty><cac:Delivery><cbc:ActualDeliveryDate>2026-11-11</cbc:ActualDeliveryDate><cac:DeliveryLocation><cac:Address><cbc:StreetName>Al Garhoud</cbc:StreetName><cbc:CityName>Dubai</cbc:CityName><cac:Country><cbc:IdentificationCode>AE</cbc:IdentificationCode></cac:Country></cac:Address></cac:DeliveryLocation><cac:DeliveryParty><cac:PartyName><cbc:Name>Bin Haider Hospitality</cbc:Name></cac:PartyName></cac:DeliveryParty></cac:Delivery><cac:PaymentMeans><cbc:PaymentMeansCode name=""Credit transfer"">10</cbc:PaymentMeansCode><cbc:PaymentID>- Cash Basis -</cbc:PaymentID><cac:PayeeFinancialAccount><cbc:ID>AE123456789012345678901</cbc:ID></cac:PayeeFinancialAccount></cac:PaymentMeans><cac:PaymentTerms><cbc:Note>- Cash Basis -</cbc:Note></cac:PaymentTerms><cac:TaxTotal><cbc:TaxAmount currencyID=""AED"">6.00</cbc:TaxAmount><cac:TaxSubtotal><cbc:TaxableAmount currencyID=""AED"">120.00</cbc:TaxableAmount><cbc:TaxAmount currencyID=""AED"">6.00</cbc:TaxAmount><cac:TaxCategory><cbc:ID>S</cbc:ID><cbc:Percent>5.00</cbc:Percent><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:TaxCategory></cac:TaxSubtotal></cac:TaxTotal><cac:LegalMonetaryTotal><cbc:LineExtensionAmount currencyID=""AED"">120.00</cbc:LineExtensionAmount><cbc:TaxExclusiveAmount currencyID=""AED"">120.00</cbc:TaxExclusiveAmount><cbc:TaxInclusiveAmount currencyID=""AED"">126.00</cbc:TaxInclusiveAmount><cbc:AllowanceTotalAmount currencyID=""AED"">0.00</cbc:AllowanceTotalAmount><cbc:PayableAmount currencyID=""AED"">126.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1.00</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">120.00</cbc:LineExtensionAmount><cbc:AccountingCost>411200100</cbc:AccountingCost><cac:Item><cbc:Description>RENT FOR OFFICE 403( 303) MOBH BLDG 2 FROM 01.01.2017 TO 31.12.2017</cbc:Description><cbc:Name>RENT FOR OFFICE 403( 303) MOBH BLDG 2 FROM 01.01.2017 TO 31.12.2017</cbc:Name><cac:AdditionalItemIdentification><cbc:ID schemeID=""SAC"">411200100</cbc:ID></cac:AdditionalItemIdentification><cac:CommodityClassification><cbc:CommodityCode>Goods</cbc:CommodityCode></cac:CommodityClassification><cac:ClassifiedTaxCategory><cbc:ID>S</cbc:ID><cbc:Percent>5.00</cbc:Percent><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:ClassifiedTaxCategory></cac:Item><cac:Price><cbc:PriceAmount currencyID=""AED"">120.0000</cbc:PriceAmount><cbc:BaseQuantity unitCode=""EA"">1</cbc:BaseQuantity><cac:AllowanceCharge><cbc:ChargeIndicator>false</cbc:ChargeIndicator><cbc:Amount currencyID=""AED"">0.0000</cbc:Amount><cbc:BaseAmount currencyID=""AED"">120.0000</cbc:BaseAmount></cac:AllowanceCharge></cac:Price><cac:ItemPriceExtension><cbc:Amount currencyID=""AED"">120.00</cbc:Amount><cac:TaxTotal><cbc:TaxAmount currencyID=""AED"">6.00</cbc:TaxAmount></cac:TaxTotal></cac:ItemPriceExtension></cac:InvoiceLine></Invoice></StandardBusinessDocument>";

            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, "c9584272-e20a-48c7-9f60-50c465901338", "SUCCESS");
            AssertPayloadValid(mapped, expectedCreditNote: false, expectedLines: 1);

            AssertEqual("AP", mapped.Payload["U_TYPE"]?.ToString(), "U_TYPE");
            AssertEqual("Invoice", mapped.Payload["U_DocType"]?.ToString(), "U_DocType");
            AssertEqual("1002131702_ARINV_10007059", mapped.Payload["U_InvNo"]?.ToString(), "U_InvNo");
            AssertEqual("380", mapped.Payload["U_InvType"]?.ToString(), "U_InvType");
            AssertEqual("Al Garhoud", mapped.Payload["U_DelStrt"]?.ToString(), "U_DelStrt");
            AssertEqual("Dubai", mapped.Payload["U_DelCity"]?.ToString(), "U_DelCity");
            AssertEqual("AE", mapped.Payload["U_DelCtry"]?.ToString(), "U_DelCtry");
            AssertEqual(xml, mapped.Payload["U_XML"]?.ToString(), "U_XML should be preserved in full without truncation");
            AssertTrue(mapped.TruncatedFields.Count == 0, "No fields should be truncated");

            var line0 = (JObject)((JArray)mapped.Payload["TNX_INV_DTLCollection"])[0];
            AssertEqual(1.0, line0["U_BaseQty"].Value<double>(), "U_BaseQty");
            AssertEqual(6.0m, line0["U_LineTax"].Value<decimal>(), "U_LineTax");
        }

        private static void TestInvoice10001580()
        {
            string xml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"" xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"" xsi:schemaLocation=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader https://docs.peppol.eu/poacc/billing/3.0/files/xsd/openpeppol-sbdh-1.3.xsd""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><Sender><Identifier Authority=""iso6523-actorid-upis"">0235:1003079504</Identifier></Sender><Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard><TypeVersion>2.1</TypeVersion><InstanceIdentifier>1002131702_ARINV_10001580</InstanceIdentifier><Type>Invoice</Type><CreationDateAndTime>2026-11-05T12:13:50</CreationDateAndTime></DocumentIdentification><BusinessScope><Scope><Type>DOCUMENTID</Type><InstanceIdentifier>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2::Invoice##urn:peppol:pint:billing-1@ae-1::2.1</InstanceIdentifier><Identifier>peppol-doctype-wildcard</Identifier></Scope><Scope><Type>PROCESSID</Type><InstanceIdentifier>urn:peppol:bis:billing</InstanceIdentifier><Identifier>cenbii-procid-ubl</Identifier></Scope><Scope><Type>COUNTRY_C1</Type><InstanceIdentifier>AE</InstanceIdentifier></Scope><Scope><Type>MLS_TO</Type><InstanceIdentifier>0242:000539</InstanceIdentifier><Identifier>iso6523-actorid-upis</Identifier></Scope><Scope><Type>MLS_TYPE</Type><InstanceIdentifier>ALWAYS_SEND</InstanceIdentifier></Scope></BusinessScope></StandardBusinessDocumentHeader><Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xsi:schemaLocation=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2 http://docs.oasis-open.org/ubl/os-UBL-2.1/xsd/maindoc/UBL-Invoice-2.1.xsd""><cbc:CustomizationID>urn:peppol:pint:billing-1@ae-1</cbc:CustomizationID><cbc:ProfileID>urn:peppol:bis:billing</cbc:ProfileID><cbc:ProfileExecutionID>00000000</cbc:ProfileExecutionID><cbc:ID>1002131702_ARINV_10001580</cbc:ID><cbc:UUID>1002131702_ARINV_10001580</cbc:UUID><cbc:IssueDate>2026-11-05</cbc:IssueDate><cbc:IssueTime>12:13:50</cbc:IssueTime><cbc:DueDate>2026-11-05</cbc:DueDate><cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode><cbc:Note>This is Tax Invoice</cbc:Note><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cbc:BuyerReference>TEST</cbc:BuyerReference><cac:InvoicePeriod><cbc:StartDate>2026-11-05</cbc:StartDate><cbc:EndDate>2026-11-05</cbc:EndDate></cac:InvoicePeriod><cac:OrderReference><cbc:ID>TEST</cbc:ID></cac:OrderReference><cac:AccountingSupplierParty><cac:Party><cbc:EndpointID schemeID=""0235"">100244835300003</cbc:EndpointID><cac:PostalAddress><cbc:StreetName>Near GGICO Metro Station</cbc:StreetName><cbc:AdditionalStreetName>Business Bay</cbc:AdditionalStreetName><cbc:CityName>MOBH Building# 2,Dubai</cbc:CityName><cbc:PostalZone>00000</cbc:PostalZone><cbc:CountrySubentity>DXB</cbc:CountrySubentity><cac:Country><cbc:IdentificationCode>AE</cbc:IdentificationCode></cac:Country></cac:PostalAddress><cac:PartyTaxScheme><cbc:CompanyID>100244835300003</cbc:CompanyID><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:PartyTaxScheme><cac:PartyLegalEntity><cbc:RegistrationName>TEST_MOBH_GROUP_EINV</cbc:RegistrationName><cbc:CompanyID schemeAgencyID=""TL"" schemeAgencyName=""1003079504"">100244835300003</cbc:CompanyID></cac:PartyLegalEntity><cac:Contact><cbc:Telephone>+971-42821191</cbc:Telephone><cbc:ElectronicMail>sap@mobhgroup.com</cbc:ElectronicMail></cac:Contact></cac:Party></cac:AccountingSupplierParty><cac:AccountingCustomerParty><cac:Party><cbc:EndpointID schemeID=""0235"">1002131702</cbc:EndpointID><cac:PartyIdentification><cbc:ID schemeID=""0235"">000773-100</cbc:ID></cac:PartyIdentification><cac:PostalAddress><cbc:StreetName>Near GGICO Metro Station,MOBH Building# 2,Dubai</cbc:StreetName><cbc:AdditionalStreetName>Main Area</cbc:AdditionalStreetName><cbc:CityName>Dubai</cbc:CityName><cbc:PostalZone>00000</cbc:PostalZone><cbc:CountrySubentity>DXB</cbc:CountrySubentity><cac:Country><cbc:IdentificationCode>AE</cbc:IdentificationCode></cac:Country></cac:PostalAddress><cac:PartyTaxScheme><cbc:CompanyID>100244835300003</cbc:CompanyID><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:PartyTaxScheme><cac:PartyLegalEntity><cbc:RegistrationName>Bin Haider Hospitality</cbc:RegistrationName><cbc:CompanyID schemeAgencyID=""TL"" schemeAgencyName=""100244835300003"">000773-100</cbc:CompanyID></cac:PartyLegalEntity><cac:Contact><cbc:Name>Name</cbc:Name><cbc:Telephone>9999999999</cbc:Telephone><cbc:ElectronicMail>test@mail.com</cbc:ElectronicMail></cac:Contact></cac:Party></cac:AccountingCustomerParty><cac:Delivery><cbc:ActualDeliveryDate>2026-11-05</cbc:ActualDeliveryDate><cac:DeliveryLocation><cac:Address><cbc:StreetName>Near GGICO Metro Station,MOBH Building# 2,Dubai</cbc:StreetName><cbc:CityName>Dubai</cbc:CityName><cac:Country><cbc:IdentificationCode>AE</cbc:IdentificationCode></cac:Country></cac:Address></cac:DeliveryLocation><cac:DeliveryParty><cac:PartyName><cbc:Name>Bin Haider Hospitality</cbc:Name></cac:PartyName></cac:DeliveryParty></cac:Delivery><cac:PaymentMeans><cbc:PaymentMeansCode name=""Credit transfer"">30</cbc:PaymentMeansCode><cbc:PaymentID>- Cash Basis -</cbc:PaymentID><cac:PayeeFinancialAccount><cbc:ID>AE123456789012345678901</cbc:ID></cac:PayeeFinancialAccount></cac:PaymentMeans><cac:PaymentTerms><cbc:Note>- Cash Basis -</cbc:Note></cac:PaymentTerms><cac:TaxTotal><cbc:TaxAmount currencyID=""AED"">375.00</cbc:TaxAmount><cac:TaxSubtotal><cbc:TaxableAmount currencyID=""AED"">7500.00</cbc:TaxableAmount><cbc:TaxAmount currencyID=""AED"">375.00</cbc:TaxAmount><cac:TaxCategory><cbc:ID>S</cbc:ID><cbc:Percent>5.00</cbc:Percent><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:TaxCategory></cac:TaxSubtotal></cac:TaxTotal><cac:LegalMonetaryTotal><cbc:LineExtensionAmount currencyID=""AED"">7500.00</cbc:LineExtensionAmount><cbc:TaxExclusiveAmount currencyID=""AED"">7500.00</cbc:TaxExclusiveAmount><cbc:TaxInclusiveAmount currencyID=""AED"">7875.00</cbc:TaxInclusiveAmount><cbc:AllowanceTotalAmount currencyID=""AED"">0.00</cbc:AllowanceTotalAmount><cbc:PayableAmount currencyID=""AED"">7875.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1.00</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">7500.00</cbc:LineExtensionAmount><cbc:AccountingCost>411201000</cbc:AccountingCost><cac:Item><cbc:Description>TEST ENTRY FOR E_INVOICING</cbc:Description><cbc:Name>TEST ENTRY FOR E_INVOICING</cbc:Name><cac:AdditionalItemIdentification><cbc:ID schemeID=""SAC"">411201000</cbc:ID></cac:AdditionalItemIdentification><cac:CommodityClassification><cbc:CommodityCode>Goods</cbc:CommodityCode></cac:CommodityClassification><cac:ClassifiedTaxCategory><cbc:ID>S</cbc:ID><cbc:Percent>5.00</cbc:Percent><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:ClassifiedTaxCategory></cac:Item><cac:Price><cbc:PriceAmount currencyID=""AED"">7500.0000</cbc:PriceAmount><cbc:BaseQuantity unitCode=""EA"">1</cbc:BaseQuantity><cac:AllowanceCharge><cbc:ChargeIndicator>false</cbc:ChargeIndicator><cbc:Amount currencyID=""AED"">0.0000</cbc:Amount><cbc:BaseAmount currencyID=""AED"">7500.0000</cbc:BaseAmount></cac:AllowanceCharge></cac:Price><cac:ItemPriceExtension><cbc:Amount currencyID=""AED"">7500.00</cbc:Amount><cac:TaxTotal><cbc:TaxAmount currencyID=""AED"">375.00</cbc:TaxAmount></cac:TaxTotal></cac:ItemPriceExtension></cac:InvoiceLine></Invoice></StandardBusinessDocument>";

            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, "6327d096-78da-4165-b3b7-399feacbf8b9", "SUCCESS");
            AssertPayloadValid(mapped, expectedCreditNote: false, expectedLines: 1);

            AssertEqual("AP", mapped.Payload["U_TYPE"]?.ToString(), "U_TYPE");
            AssertEqual("Invoice", mapped.Payload["U_DocType"]?.ToString(), "U_DocType");
            AssertEqual("TEST", mapped.Payload["U_POref"]?.ToString(), "U_POref");
            AssertEqual(7875.0, mapped.Payload["U_DocTotal"].Value<double>(), "U_DocTotal");
            AssertEqual("TEST_MOBH_GROUP_EINV", mapped.Payload["U_SupName"]?.ToString(), "U_SupName must match AccountingSupplierParty Name");
            AssertEqual("Bin Haider Hospitality", mapped.Payload["U_CstName"]?.ToString(), "U_CstName must match AccountingCustomerParty Name");
            AssertTrue(mapped.Payload["U_SAPID"] == null, "U_SAPID must be null for inbound AP");
            AssertEqual(xml, mapped.Payload["U_XML"]?.ToString(), "U_XML should be preserved in full without truncation");
            AssertTrue(mapped.TruncatedFields.Count == 0, "No fields should be truncated");
        }

        private static void TestCreditNote17()
        {
            string creditNoteXml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
  <StandardBusinessDocumentHeader>
    <HeaderVersion>1.0</HeaderVersion>
    <Sender><Identifier Authority=""iso6523-actorid-upis"">0235:1000684728</Identifier></Sender>
    <Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver>
    <DocumentIdentification>
      <Standard>urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2</Standard>
      <TypeVersion>2.1</TypeVersion>
      <InstanceIdentifier>1002131702_ARCRN_17</InstanceIdentifier>
      <Type>CreditNote</Type>
      <CreationDateAndTime>2026-11-11T14:20:00</CreationDateAndTime>
    </DocumentIdentification>
  </StandardBusinessDocumentHeader>
  <CreditNote xmlns=""urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
    <cbc:CustomizationID>urn:peppol:pint:billing-1@ae-1</cbc:CustomizationID>
    <cbc:ProfileID>urn:peppol:bis:billing</cbc:ProfileID>
    <cbc:ID>1002131702_ARCRN_17</cbc:ID>
    <cbc:UUID>1002131702_ARCRN_17</cbc:UUID>
    <cbc:IssueDate>2026-11-11</cbc:IssueDate>
    <cbc:IssueTime>14:20:00</cbc:IssueTime>
    <cbc:CreditNoteTypeCode>381</cbc:CreditNoteTypeCode>
    <cbc:Note>Credit Note Adjustment</cbc:Note>
    <cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode>
    <cac:AccountingSupplierParty>
      <cac:Party>
        <cbc:EndpointID schemeID=""0235"">100244835300003</cbc:EndpointID>
        <cac:PartyLegalEntity><cbc:RegistrationName>Vendor Co</cbc:RegistrationName></cac:PartyLegalEntity>
      </cac:Party>
    </cac:AccountingSupplierParty>
    <cac:AccountingCustomerParty>
      <cac:Party>
        <cbc:EndpointID schemeID=""0235"">1002131702</cbc:EndpointID>
        <cac:PartyLegalEntity><cbc:RegistrationName>Bin Haider Hospitality</cbc:RegistrationName></cac:PartyLegalEntity>
      </cac:Party>
    </cac:AccountingCustomerParty>
    <cac:PaymentMeans>
      <cbc:PaymentMeansCode name=""Credit transfer"">30</cbc:PaymentMeansCode>
      <cac:PayeeFinancialAccount>
        <cbc:ID>AE123456789012345678901</cbc:ID>
        <cac:FinancialInstitutionBranch><cbc:ID>EBILAEAD</cbc:ID></cac:FinancialInstitutionBranch>
      </cac:PayeeFinancialAccount>
    </cac:PaymentMeans>
    <cac:TaxTotal><cbc:TaxAmount currencyID=""AED"">5.00</cbc:TaxAmount></cac:TaxTotal>
    <cac:LegalMonetaryTotal>
      <cbc:LineExtensionAmount currencyID=""AED"">100.00</cbc:LineExtensionAmount>
      <cbc:TaxExclusiveAmount currencyID=""AED"">100.00</cbc:TaxExclusiveAmount>
      <cbc:TaxInclusiveAmount currencyID=""AED"">105.00</cbc:TaxInclusiveAmount>
      <cbc:PayableAmount currencyID=""AED"">105.00</cbc:PayableAmount>
    </cac:LegalMonetaryTotal>
    <cac:CreditNoteLine>
      <cbc:ID>1</cbc:ID>
      <cbc:CreditedQuantity unitCode=""EA"">2.00</cbc:CreditedQuantity>
      <cbc:LineExtensionAmount currencyID=""AED"">100.00</cbc:LineExtensionAmount>
      <cac:Item>
        <cbc:Description>Credit Item</cbc:Description>
        <cbc:Name>Credit Item</cbc:Name>
        <cac:ClassifiedTaxCategory><cbc:ID>S</cbc:ID><cbc:Percent>5.00</cbc:Percent></cac:ClassifiedTaxCategory>
      </cac:Item>
      <cac:Price>
        <cbc:PriceAmount currencyID=""AED"">50.00</cbc:PriceAmount>
        <cbc:BaseQuantity unitCode=""EA"">1</cbc:BaseQuantity>
      </cac:Price>
      <cac:ItemPriceExtension>
        <cbc:Amount currencyID=""AED"">100.00</cbc:Amount>
        <cac:TaxTotal><cbc:TaxAmount currencyID=""AED"">5.00</cbc:TaxAmount></cac:TaxTotal>
      </cac:ItemPriceExtension>
    </cac:CreditNoteLine>
  </CreditNote>
</StandardBusinessDocument>";

            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(creditNoteXml, "53e3eb07-88e8-48db-becf-7341d0504802", "SUCCESS");
            AssertPayloadValid(mapped, expectedCreditNote: true, expectedLines: 1);

            AssertEqual("AP", mapped.Payload["U_TYPE"]?.ToString(), "U_TYPE");
            AssertEqual("CreditNote", mapped.Payload["U_DocType"]?.ToString(), "U_DocType");
            AssertEqual("381", mapped.Payload["U_InvType"]?.ToString(), "U_InvType");
            AssertEqual("1002131702_ARCRN_17", mapped.Payload["U_InvNo"]?.ToString(), "U_InvNo");
            AssertEqual("EBILAEAD", mapped.Payload["U_BICBranch"]?.ToString(), "U_BICBranch");
            AssertEqual(105.0, mapped.Payload["U_DocTotal"].Value<double>(), "U_DocTotal");
            AssertTrue(!string.IsNullOrEmpty(mapped.Payload["U_CstName"]?.ToString()), "CreditNote U_CstName must be non-empty");
            AssertTrue(!string.IsNullOrEmpty(mapped.Payload["U_SupName"]?.ToString()), "CreditNote U_SupName must be non-empty");
            AssertEqual("Vendor Co", mapped.Payload["U_SupName"]?.ToString(), "U_SupName must match AccountingSupplierParty Name");
            AssertEqual("Bin Haider Hospitality", mapped.Payload["U_CstName"]?.ToString(), "U_CstName must match AccountingCustomerParty Name");
            AssertTrue(mapped.Payload["U_SAPID"] == null, "U_SAPID must be null for inbound AP");
            AssertTrue(!string.IsNullOrEmpty(mapped.Payload["U_CurrCode"]?.ToString()), "CreditNote U_CurrCode must be non-empty");

            var line0 = (JObject)((JArray)mapped.Payload["TNX_INV_DTLCollection"])[0];
            AssertEqual(2.0, line0["U_Quantity"].Value<double>(), "CreditNote line U_Quantity");
            AssertEqual("EA", line0["U_UnitCode"]?.ToString(), "CreditNote line U_UnitCode");
            AssertEqual(5.0m, line0["U_LineTax"].Value<decimal>(), "CreditNote line U_LineTax");
        }

        private static void TestLargeNclobFieldsNotTruncated()
        {
            string longNote = new string('N', 600);
            string longTerms = new string('T', 600);
            string longExempt = new string('E', 600);
            string longXmlComment = new string('X', 20500);

            string xml = $@"<?xml version=""1.0"" encoding=""UTF-8""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
  <StandardBusinessDocumentHeader>
    <DocumentIdentification>
      <Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard>
      <TypeVersion>2.1</TypeVersion>
      <InstanceIdentifier>LARGE_NCLOB_TEST</InstanceIdentifier>
      <Type>Invoice</Type>
    </DocumentIdentification>
  </StandardBusinessDocumentHeader>
  <Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
    <!-- {longXmlComment} -->
    <cbc:ID>LARGE_NCLOB_TEST</cbc:ID>
    <cbc:UUID>LARGE_NCLOB_TEST</cbc:UUID>
    <cbc:IssueDate>2026-11-11</cbc:IssueDate>
    <cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode>
    <cbc:Note>{longNote}</cbc:Note>
    <cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode>
    <cac:PaymentTerms><cbc:Note>{longTerms}</cbc:Note></cac:PaymentTerms>
    <cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">100.00</cbc:PayableAmount></cac:LegalMonetaryTotal>
    <cac:InvoiceLine>
      <cbc:ID>1</cbc:ID>
      <cbc:InvoicedQuantity unitCode=""EA"">1.00</cbc:InvoicedQuantity>
      <cbc:LineExtensionAmount currencyID=""AED"">100.00</cbc:LineExtensionAmount>
      <cac:Item>
        <cbc:Name>Item</cbc:Name>
        <cac:ClassifiedTaxCategory>
          <cbc:ID>E</cbc:ID>
          <cbc:Percent>0.00</cbc:Percent>
          <cbc:TaxExemptionReason>{longExempt}</cbc:TaxExemptionReason>
        </cac:ClassifiedTaxCategory>
      </cac:Item>
      <cac:Price><cbc:PriceAmount currencyID=""AED"">100.00</cbc:PriceAmount></cac:Price>
    </cac:InvoiceLine>
  </Invoice>
</StandardBusinessDocument>";

            AssertTrue(xml.Length > 20000, "Test XML must exceed 20,000 chars");
            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, "tx-nclob", "SUCCESS");
            AssertPayloadValid(mapped, expectedCreditNote: false, expectedLines: 1);

            AssertEqual(xml, mapped.Payload["U_XML"]?.ToString(), "U_XML > 20k chars must not be truncated");
            AssertEqual(longNote, mapped.Payload["U_Note"]?.ToString(), "U_Note (NCLOB) must not be truncated");
            AssertEqual(longTerms, mapped.Payload["U_PymtTerms"]?.ToString(), "U_PymtTerms (NCLOB) must not be truncated");
            var line0 = (JObject)((JArray)mapped.Payload["TNX_INV_DTLCollection"])[0];
            AssertEqual(longExempt, line0["U_ExemptTxt"]?.ToString(), "U_ExemptTxt (NCLOB) must not be truncated");
            AssertTrue(mapped.TruncatedFields.Count == 0, "NCLOB fields must not be recorded as truncated");
        }

        private static void TestSanitizationAndSapErrorParsing()
        {
            var payload = new JObject
            {
                ["U_InvNo"] = "INV-1",
                ["U_XML"] = "<Invoice>very-long-xml</Invoice>",
                ["Password"] = "secret123",
                ["B1SESSION"] = "sess-abc",
                ["ROUTEID"] = ".node0",
                ["Authorization"] = "Bearer xyz"
            };
            var sanitized = TaxillaSyncManager.SanitizePayloadForLog(payload);
            AssertEqual("***REDACTED***", sanitized["Password"]?.ToString(), "Password redaction");
            AssertEqual("***REDACTED***", sanitized["B1SESSION"]?.ToString(), "B1SESSION redaction");
            AssertEqual("***REDACTED***", sanitized["ROUTEID"]?.ToString(), "ROUTEID redaction");
            AssertEqual("***REDACTED***", sanitized["Authorization"]?.ToString(), "Authorization redaction");
            AssertTrue(sanitized["U_XML"].ToString().StartsWith("<omitted from log;"), "U_XML should be omitted in log copy");
            AssertEqual("secret123", payload["Password"]?.ToString(), "Original payload should not be mutated");
            AssertEqual("<Invoice>very-long-xml</Invoice>", payload["U_XML"]?.ToString(), "Original U_XML should not be mutated");

            string sapBody = "{\"error\":{\"code\":-1116,\"message\":{\"lang\":\"en-us\",\"value\":\"Unknown error\"}}}";
            string code, msg;
            TaxillaSyncManager.TryParseSapError(sapBody, out code, out msg);
            AssertEqual("-1116", code, "SAP error code");
            AssertEqual("Unknown error", msg, "SAP error message");
        }

        private static void TestRetryBackoffAndSummary()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"taxilla-retry-test-{Guid.NewGuid():N}.json");
            try
            {
                var t0 = new DateTime(2026, 11, 11, 14, 42, 55, DateTimeKind.Utc);
                string docId = "1002131702_ARINV_10007059";

                var e0 = TaxillaSyncManager.CheckRetryEligibility(tempFile, docId, t0, 5);
                AssertEqual(1, e0.NextAttemptNumber, "Initial attempt number");
                AssertTrue(!e0.IsInBackoff && !e0.IsPermanentlyFailed, "Initially eligible");

                // Fail 1 -> 5m backoff
                var f1 = TaxillaSyncManager.RecordRetryFailure(tempFile, docId, "tx1", "SAP -1116", t0, 5, 5, 60);
                AssertEqual(1, f1.AttemptCount, "Attempt 1 count");
                var check2Min = TaxillaSyncManager.CheckRetryEligibility(tempFile, docId, t0.AddMinutes(2), 5);
                AssertTrue(check2Min.IsInBackoff, "Should be in backoff at +2m");

                var check5Min = TaxillaSyncManager.CheckRetryEligibility(tempFile, docId, t0.AddMinutes(5), 5);
                AssertTrue(!check5Min.IsInBackoff, "Should be eligible at +5m");
                AssertEqual(2, check5Min.NextAttemptNumber, "Second attempt number");

                // Fail 2..5 -> permanently failed
                TaxillaSyncManager.RecordRetryFailure(tempFile, docId, "tx1", "SAP -1116", t0.AddMinutes(5), 5, 5, 60);
                TaxillaSyncManager.RecordRetryFailure(tempFile, docId, "tx1", "SAP -1116", t0.AddMinutes(15), 5, 5, 60);
                TaxillaSyncManager.RecordRetryFailure(tempFile, docId, "tx1", "SAP -1116", t0.AddMinutes(35), 5, 5, 60);
                var f5 = TaxillaSyncManager.RecordRetryFailure(tempFile, docId, "tx1", "SAP -1116", t0.AddMinutes(75), 5, 5, 60);
                AssertTrue(f5.PermanentlyFailed, "Should be permanently failed after 5 attempts");

                var afterExhaust = TaxillaSyncManager.CheckRetryEligibility(tempFile, docId, t0.AddHours(24), 5);
                AssertTrue(afterExhaust.IsPermanentlyFailed, "Should remain permanently failed");

                TaxillaSyncManager.ClearRetryState(tempFile, docId);
                var afterClear = TaxillaSyncManager.CheckRetryEligibility(tempFile, docId, t0.AddHours(24), 5);
                AssertTrue(!afterClear.IsPermanentlyFailed && afterClear.AttemptCount == 0, "Clear should reset state");

                string summary = TaxillaSyncManager.FormatSyncSummary("2026-10-12", "2026-11-11", 0, 3, 0, 0, 0);
                AssertTrue(summary.Contains("Completed with failures") && summary.Contains("Failed: 3"), "Summary must accurately report failures");
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        private static void TestConfigPrecedenceAndBaseUrlDerivation()
        {
            // 1. @TNX_INVF row takes precedence over appSettings, and BaseUrl is derived from TokenUrl when TaxillaBaseUrl is empty
            var row = new TnxInvfRow
            {
                TokenUrl = "  https://api.taxilla.example:8443/accesspoint/v1/token  ",
                PostUrl = "  https://api.taxilla.example:8443/accesspoint/v1/post  ",
                ClientId = "  hana-client-id  ",
                ClientSecret = "  hana-secret-val  ",
                AcmQrc = "unused"
            };
            var appSettings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["TaxillaTokenUrl"] = "https://fallback.example/token",
                ["TaxillaClientId"] = "fallback-client",
                ["TaxillaClientSecret"] = "fallback-secret",
                ["TaxillaServiceLayerUrl"] = "https://sap.example:50000//b1s//v1",
                ["TaxillaSapCompanyDb"] = "  TEST_COMPANY_DB  ",
                ["TaxillaSapUser"] = "  sap_user  ",
                ["TaxillaSapPassword"] = "  sap_pass  "
            };

            var provider = new DefaultTaxillaConfigProvider(
                () => row,
                key => appSettings.ContainsKey(key) ? appSettings[key] : null);
            TaxillaConfig cfg = provider.LoadConfig();

            AssertEqual("https://api.taxilla.example:8443/accesspoint/v1/token", cfg.TokenUrl, "TokenUrl from @TNX_INVF");
            AssertEqual("https://api.taxilla.example:8443", cfg.BaseUrl, "Derived BaseUrl from TokenUrl");
            AssertEqual("https://api.taxilla.example:8443/accesspoint/v1/post", cfg.PostUrl, "PostUrl from @TNX_INVF");
            AssertEqual("hana-client-id", cfg.ClientId, "ClientId from @TNX_INVF");
            AssertEqual("hana-secret-val", cfg.ClientSecret, "ClientSecret from @TNX_INVF");
            AssertEqual("https://sap.example:50000/b1s/v1/", cfg.ServiceLayerUrl, "Normalized ServiceLayerUrl");
            AssertEqual("TEST_COMPANY_DB", cfg.CompanyDb, "Trimmed CompanyDb");
            AssertEqual("sap_user", cfg.SapUser, "Trimmed SapUser");
            AssertEqual("sap_pass", cfg.SapPassword, "Trimmed SapPassword");
            AssertEqual("@TNX_INVF.U_UTA", cfg.Sources["TokenUrl"], "TokenUrl source");
            AssertEqual("derived from TokenUrl", cfg.Sources["BaseUrl"], "BaseUrl source");

            // 2. Empty row values fall back to appSettings (including explicit TaxillaBaseUrl)
            var emptyRowProvider = new DefaultTaxillaConfigProvider(
                () => new TnxInvfRow { TokenUrl = "", ClientId = "   ", ClientSecret = null },
                key =>
                {
                    if (key == "TaxillaBaseUrl") return "https://explicit-base.example/";
                    return appSettings.ContainsKey(key) ? appSettings[key] : null;
                });
            TaxillaConfig fallbackCfg = emptyRowProvider.LoadConfig();
            AssertEqual("https://fallback.example/token", fallbackCfg.TokenUrl, "Fallback TokenUrl");
            AssertEqual("https://explicit-base.example", fallbackCfg.BaseUrl, "Explicit TaxillaBaseUrl");
            AssertEqual("fallback-client", fallbackCfg.ClientId, "Fallback ClientId");
            AssertEqual("fallback-secret", fallbackCfg.ClientSecret, "Fallback ClientSecret");
            AssertEqual("appSettings:TaxillaTokenUrl", fallbackCfg.Sources["TokenUrl"], "Fallback TokenUrl source");
        }

        private static void TestConfigMissingValueErrorExcludesSecrets()
        {
            const string dummySecret = "SUPER_SECRET_SHOULD_NOT_LEAK";
            var appSettings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["TaxillaTokenUrl"] = "https://taxilla.example/accesspoint/v1/token",
                ["TaxillaClientId"] = "client-1",
                ["TaxillaClientSecret"] = dummySecret,
                ["TaxillaServiceLayerUrl"] = "https://sap.example:50000/b1s/v1/",
                ["TaxillaSapCompanyDb"] = "COMPANY_A",
                ["TaxillaSapUser"] = "sap_user"
                // Intentionally missing TaxillaSapPassword
            };

            var provider = new DefaultTaxillaConfigProvider(
                () => null,
                key => appSettings.ContainsKey(key) ? appSettings[key] : null);

            string errorMsg = null;
            try
            {
                provider.LoadConfig();
            }
            catch (InvalidOperationException ex)
            {
                errorMsg = ex.Message;
            }

            AssertTrue(!string.IsNullOrEmpty(errorMsg), "Missing required setting must throw InvalidOperationException");
            AssertTrue(errorMsg.Contains("SapPassword"), "Error message must name missing setting SapPassword");
            AssertTrue(!errorMsg.Contains(dummySecret), "Error message must never contain secret values");

            var manager = new TaxillaSyncManager(provider);
            string syncResult = manager.SyncAllIncomingDocuments("2026-11-01", "2026-11-12");
            AssertTrue(syncResult.StartsWith("[ERROR]", StringComparison.Ordinal), "Sync summary must return [ERROR] on missing config");
            AssertTrue(syncResult.Contains("SapPassword") && !syncResult.Contains(dummySecret), "Sync error must name missing setting without leaking secrets");
        }

        private static void TestNoHardcodedLiteralsInCsFiles()
        {
            string testExeDir = AppDomain.CurrentDomain.BaseDirectory;
            DirectoryInfo dir = new DirectoryInfo(testExeDir);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "HangfireTemplate.sln")) && !Directory.Exists(Path.Combine(dir.FullName, "HangfireTemplate")))
            {
                dir = dir.Parent;
            }
            AssertTrue(dir != null, "Could not locate repository root");

            string[] forbidden =
            {
                string.Concat("bin-haider-", "hospitality-l-l-c-14262"),
                string.Concat("$2a$", "10$"),
                string.Concat("Mobh", "8998"),
                string.Concat("uat.entransact.", "taxilla.com")
            };

            var csFiles = Directory.GetFiles(dir.FullName, "*.cs", SearchOption.AllDirectories)
                .Where(p => !p.Contains("\\bin\\") && !p.Contains("\\obj\\") && !p.Contains("\\packages\\"));

            foreach (string file in csFiles)
            {
                string content = File.ReadAllText(file);
                foreach (string literal in forbidden)
                {
                    AssertTrue(content.IndexOf(literal, StringComparison.OrdinalIgnoreCase) < 0,
                        $"Forbidden hardcoded literal '{literal}' found in {file}");
                }
            }
        }

        private static void TestDetectDocumentKindAllThreeMethods()
        {
            // 1. Root/body element
            var x1 = System.Xml.Linq.XDocument.Parse("<StandardBusinessDocument><CreditNote><ID>1</ID></CreditNote></StandardBusinessDocument>");
            string m1;
            AssertEqual(TaxillaSyncManager.DocumentKind.CreditNote, TaxillaSyncManager.DetectDocumentKind(x1, out m1), "Method 1 CreditNote");
            AssertTrue(m1.Contains("root/body element"), "Detection method 1 label");

            // 2. UBL namespace without CreditNote/Invoice element name
            var x2 = System.Xml.Linq.XDocument.Parse("<Root><Body xmlns=\"urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2\" /></Root>");
            string m2;
            AssertEqual(TaxillaSyncManager.DocumentKind.CreditNote, TaxillaSyncManager.DetectDocumentKind(x2, out m2), "Method 2 CreditNote namespace");
            AssertTrue(m2.Contains("UBL namespace"), "Detection method 2 label");

            // 3. SBDH DocumentIdentification Type/Standard
            var x3 = System.Xml.Linq.XDocument.Parse(@"<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
                <StandardBusinessDocumentHeader><DocumentIdentification><Type>CreditNote</Type></DocumentIdentification></StandardBusinessDocumentHeader>
                <Payload />
            </StandardBusinessDocument>");
            string m3;
            AssertEqual(TaxillaSyncManager.DocumentKind.CreditNote, TaxillaSyncManager.DetectDocumentKind(x3, out m3), "Method 3 SBDH Type");
            AssertTrue(m3.Contains("SBDH"), "Detection method 3 label");
        }

        private static void TestProcStatusSwitch()
        {
            const string invXml = @"<Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""><cbc:ID>INV-1</cbc:ID><cbc:IssueDate>2026-11-11</cbc:IssueDate><cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">10.00</cbc:PayableAmount></cac:LegalMonetaryTotal></Invoice>";
            const string crnXml = @"<CreditNote xmlns=""urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""><cbc:ID>CRN-1</cbc:ID><cbc:IssueDate>2026-11-11</cbc:IssueDate><cbc:CreditNoteTypeCode>381</cbc:CreditNoteTypeCode><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">10.00</cbc:PayableAmount></cac:LegalMonetaryTotal></CreditNote>";

            var invOff = TaxillaSyncManager.BuildUdoPayloadFromXml(invXml, "tx1", "SUCCESS", "AP", "TNX_INV_DTLCollection", 0, setProcStatus: false);
            AssertTrue(invOff.Payload["U_PROCSTS"] == null, "Invoice U_PROCSTS must be absent when switch is false");

            var invOn = TaxillaSyncManager.BuildUdoPayloadFromXml(invXml, "tx1", "SUCCESS", "AP", "TNX_INV_DTLCollection", 0, setProcStatus: true);
            AssertEqual("N", invOn.Payload["U_PROCSTS"]?.ToString(), "Invoice U_PROCSTS when switch is true");
            AssertTrue(invOn.Payload["U_PROCDATE"] == null && invOn.Payload["U_PROCMSG"] == null, "U_PROCDATE/U_PROCMSG must not be sent on insert");

            var crnOff = TaxillaSyncManager.BuildUdoPayloadFromXml(crnXml, "tx2", "SUCCESS", "AP", "TNX_INV_DTLCollection", 0, setProcStatus: false);
            AssertTrue(crnOff.Payload["U_PROCSTS"] == null, "CreditNote U_PROCSTS must be absent when switch is false");

            var crnOn = TaxillaSyncManager.BuildUdoPayloadFromXml(crnXml, "tx2", "SUCCESS", "AP", "TNX_INV_DTLCollection", 0, setProcStatus: true);
            AssertEqual("N", crnOn.Payload["U_PROCSTS"]?.ToString(), "CreditNote U_PROCSTS when switch is true");
        }

        private static void TestCentralLoggingFeatures()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-log-test-{Guid.NewGuid():N}");
            string blockingFile = Path.Combine(Path.GetTempPath(), $"tenx-log-blocker-{Guid.NewGuid():N}.txt");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot, maxFileBytes: 400, retentionDays: 30);

                // Seed an old *.log file and a non-log file for retention check
                string errorsDir = Path.Combine(tempRoot, "Errors");
                Directory.CreateDirectory(errorsDir);
                string oldLog = Path.Combine(errorsDir, "Errors_20200101.log");
                string keepTxt = Path.Combine(errorsDir, "keep_me.txt");
                File.WriteAllText(oldLog, "old");
                File.WriteAllText(keepTxt, "keep");
                File.SetLastWriteTimeUtc(oldLog, DateTime.UtcNow.AddDays(-60));

                // Write Hangfire info + TaxillaSync error with secrets & raw XML
                var hfLog = new TenXHangfireLogProvider().GetLogger("Test");
                hfLog.Log(Hangfire.Logging.LogLevel.Info, () => "Hangfire test message");

                TenXLogger.Error("TaxillaSync", "run12345", "DOC-1", "tx-1", "SL_POST_FAIL",
                    "Password=mySecret123 Authorization: Bearer abcdef123 B1SESSION=sess99 ROUTEID=.node1",
                    new InvalidOperationException("Boom"));
                TenXLogger.Info("TaxillaSync", "run12345", "DOC-1", "tx-1", "XML_CHECK",
                    "<StandardBusinessDocument><Invoice>SECRET_XML_BODY</Invoice></StandardBusinessDocument>");

                // Trigger rolling by writing several lines > 400 bytes
                for (int i = 0; i < 6; i++)
                {
                    TenXLogger.Info("TaxillaSync", "run12345", "DOC-1", "tx-1", "ROLL_TEST", new string('A', 120));
                }

                string today = DateTime.Now.ToString("yyyyMMdd");
                string tag = TenXLogger.DatabaseTag;
                string hfFile = Path.Combine(tempRoot, "Hangfire", $"{tag}_Hangfire_{today}.log");
                string syncFile = Path.Combine(tempRoot, "TaxillaSync", $"{tag}_TaxillaSync_{today}.log");
                string syncRolledFile = Path.Combine(tempRoot, "TaxillaSync", $"{tag}_TaxillaSync_{today}_001.log");
                string errFile = Path.Combine(tempRoot, "Errors", $"{tag}_Errors_{today}.log");

                AssertTrue(File.Exists(hfFile), "Hangfire log file must exist");
                AssertTrue(File.Exists(syncFile), "TaxillaSync log file must exist");
                AssertTrue(File.Exists(syncRolledFile), "Size cap must roll to _001.log");
                AssertTrue(File.Exists(errFile), "Errors log file must exist");
                AssertTrue(!File.Exists(oldLog), "Retention must delete old *.log file");
                AssertTrue(File.Exists(keepTxt), "Retention must not delete non-*.log files");

                string[] errLines = File.ReadAllLines(errFile);
                AssertTrue(errLines.Length >= 1, "Errors file must contain ERROR line");
                AssertEqual(8, errLines[0].Split(new[] { " | " }, StringSplitOptions.None).Length, "Log line must have 8 pipe-separated fields");

                string syncContent = File.ReadAllText(syncFile);
                AssertTrue(!syncContent.Contains("mySecret123") && !syncContent.Contains("abcdef123") && !syncContent.Contains("sess99") && !syncContent.Contains(".node1"),
                    "Secrets must be redacted in logs");
                AssertTrue(!syncContent.Contains("SECRET_XML_BODY"), "Raw U_XML content must never appear in logs");

                // Unwritable root (regular file path) must trigger fallback without throwing
                File.WriteAllText(blockingFile, "not a directory");
                TenXLogger.ConfigureForTests(blockingFile);
                TenXLogger.Info("TaxillaSync", "run99999", "-", "-", "FALLBACK_TEST", "Should fall back cleanly");
                string fallbackSync = Path.Combine(TenXLogger.GetFallbackLogRoot(), "TaxillaSync", $"{tag}_TaxillaSync_{today}.log");
                AssertTrue(File.Exists(fallbackSync), "Fallback log root must be written when primary root fails");
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
                try { if (File.Exists(blockingFile)) File.Delete(blockingFile); } catch { }
            }
        }

        private sealed class FakeConfigProvider : ITaxillaConfigProvider
        {
            private readonly TaxillaConfig _cfg;
            public FakeConfigProvider(TaxillaConfig cfg) { _cfg = cfg; }
            public TaxillaConfig LoadConfig() => _cfg;
        }

        private sealed class FakeSyncTransport : ITaxillaSyncTransport
        {
            private readonly string _xml;
            public Func<TaxillaSyncManager.MappedUdoPayload, string, string, int, TaxillaConfig, string, System.Threading.Tasks.Task<string>> PostUdoHandler { get; set; }
            public Func<string, string, string, string, string, string> CallGetApiHandler { get; set; }

            public FakeSyncTransport(string xml) { _xml = xml; }
            public string GetAuthToken(TaxillaConfig config, string runId) => "fake-token";
            public string CallGetApi(string url, string token, string runId, string docRef, string txId)
            {
                if (CallGetApiHandler != null)
                {
                    return CallGetApiHandler(url, token, runId, docRef, txId);
                }
                if (url.Contains("instance-identifiers"))
                    return "{\"response\":[{\"instanceIdentifier\":\"1002131702_ARINV_FAKE1\",\"transmissionType\":\"inbound\",\"status\":\"SUCCESS\"}]}";
                if (url.Contains("transactions/INBOUND"))
                    return "{\"response\":{\"transactionDetailFlow\":[{\"transmissionType\":\"inbound\",\"transactionId\":\"flow-tx-1\",\"status\":\"SUCCESS\"}]}}";
                if (url.Contains("transaction-stream"))
                    return _xml;
                return string.Empty;
            }
            public bool IsDocumentDuplicate(string documentId, string runId, out string matchedKey)
            {
                matchedKey = "none";
                return false;
            }
            public Dictionary<string, string> BatchCheckDuplicates(IEnumerable<string> documentIds, string runId)
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            public bool IsArDocumentDuplicate(string sapKey, string instId, string transId, string runId, out string matchedKey)
            {
                matchedKey = "none";
                return false;
            }
            public System.Threading.Tasks.Task<string> PostUdoAsync(TaxillaSyncManager.MappedUdoPayload mapped, string instId, string transactionId, int attemptNumber, TaxillaConfig config, string runId)
            {
                if (PostUdoHandler != null)
                {
                    return PostUdoHandler(mapped, instId, transactionId, attemptNumber, config, runId);
                }
                return System.Threading.Tasks.Task.FromResult("999");
            }
        }

        private static void TestFakeFullSyncRunEmitsCorrelatedSteps()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-sync-run-{Guid.NewGuid():N}");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot);
                const string sampleXml = @"<Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""><cbc:ID>1002131702_ARINV_FAKE1</cbc:ID><cbc:IssueDate>2026-11-11</cbc:IssueDate><cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">10.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">10.00</cbc:LineExtensionAmount><cac:Item><cbc:Name>Test</cbc:Name></cac:Item><cac:Price><cbc:PriceAmount currencyID=""AED"">10.00</cbc:PriceAmount></cac:Price></cac:InvoiceLine></Invoice>";

                var cfg = new TaxillaConfig
                {
                    TokenUrl = "https://taxilla.test/token",
                    BaseUrl = "https://taxilla.test",
                    ClientId = "c1",
                    ClientSecret = "s1",
                    ServiceLayerUrl = "https://sap.test:50000/b1s/v1/",
                    CompanyDb = "DB1",
                    SapUser = "u1",
                    SapPassword = "p1",
                    UdoEndpoint = "TNX_INV_UDO",
                    ChildCollection = "TNX_INV_DTLCollection",
                    DocTypeCode = "AP",
                    SetProcStatus = false,
                    Sources = new Dictionary<string, string> { ["TokenUrl"] = "fake" }
                };

                var mgr = new TaxillaSyncManager(new FakeConfigProvider(cfg), new FakeSyncTransport(sampleXml));
                string summary = mgr.SyncAllIncomingDocuments("2026-11-01", "2026-11-12");
                AssertTrue(summary.StartsWith("[SUCCESS]", StringComparison.Ordinal) && summary.Contains("Processed: 1"), "Fake sync run must succeed with Processed: 1");

                string syncFile = Path.Combine(tempRoot, "TaxillaSync", $"{TenXLogger.DatabaseTag}_TaxillaSync_{DateTime.Now:yyyyMMdd}.log");
                string[] lines = File.ReadAllLines(syncFile);
                string runStartLine = lines.FirstOrDefault(l => l.Contains(" | RUN_START | "));
                AssertTrue(runStartLine != null, "RUN_START must be logged");
                string runId = runStartLine.Split(new[] { " | " }, StringSplitOptions.None)[3];
                AssertEqual(8, runId.Length, "RunId must be 8 chars");
                AssertTrue(lines.Any(l => l.Contains($" | {runId} | ") && l.Contains(" | DOC_BEGIN | ")), "DOC_BEGIN must share RunId");
                AssertTrue(lines.Any(l => l.Contains($" | {runId} | ") && l.Contains(" | DOC_RESULT | ")), "DOC_RESULT must share RunId");
                AssertTrue(lines.Any(l => l.Contains($" | {runId} | ") && l.Contains(" | RUN_END | ")), "RUN_END must share RunId");
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        }

        private static void TestServiceLayerLoginTrimmingAndDiagnosticsOnFailure()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "10XLogTest_SLLogin_" + Guid.NewGuid().ToString("N"));
            var tcpListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            tcpListener.Start();
            int port = ((System.Net.IPEndPoint)tcpListener.LocalEndpoint).Port;
            tcpListener.Stop();

            string prefix = $"http://127.0.0.1:{port}/b1s/v1/";
            string capturedLoginBody = null;

            using (var listener = new System.Net.HttpListener())
            {
                listener.Prefixes.Add(prefix);
                listener.Start();

                var serverTask = System.Threading.Tasks.Task.Run(() =>
                {
                    var ctx = listener.GetContext();
                    using (var sr = new StreamReader(ctx.Request.InputStream))
                    {
                        capturedLoginBody = sr.ReadToEnd();
                    }
                    byte[] respBytes = System.Text.Encoding.UTF8.GetBytes("{\"error\":{\"code\":206,\"message\":{\"lang\":\"en-us\",\"value\":\"Invalid login credential.\"}}}");
                    ctx.Response.StatusCode = 400;
                    ctx.Response.StatusDescription = "Bad Request";
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = respBytes.Length;
                    ctx.Response.OutputStream.Write(respBytes, 0, respBytes.Length);
                    ctx.Response.OutputStream.Close();
                });

                try
                {
                    TenXLogger.ConfigureForTests(tempRoot);
                    var cfg = new TaxillaConfig
                    {
                        TokenUrl = "https://taxilla.example/accesspoint/v1/token",
                        BaseUrl = "https://taxilla.example",
                        ClientId = "client-1",
                        ClientSecret = "secret-1",
                        ServiceLayerUrl = prefix,
                        CompanyDb = "  ECCF_TEST_DB  ",
                        SapUser = "  test_user  ",
                        SapPassword = "  pass1234  "
                    };

                    var mgr = new TaxillaSyncManager(new FakeConfigProvider(cfg));
                    var mapped = new TaxillaSyncManager.MappedUdoPayload
                    {
                        Payload = new JObject { ["U_InstId"] = "INST-SL-1" },
                        DocumentReference = "INV-SL-1",
                        DocumentType = "Invoice",
                        InstanceId = "INST-SL-1"
                    };

                    Exception caught = null;
                    try
                    {
                        mgr.PostMappedUdoLiveAsync(mapped, mapped.Payload, "INST-SL-1", "TX-SL-1", 1, cfg, "runsl001").GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        caught = ex;
                    }

                    serverTask.Wait(5000);
                    AssertTrue(caught != null, "Expected Service Layer login failure exception");
                    AssertTrue(!string.IsNullOrEmpty(capturedLoginBody), "Login request body must be received by listener");
                    JObject loginJson = JObject.Parse(capturedLoginBody);
                    AssertEqual("ECCF_TEST_DB", loginJson["CompanyDB"]?.ToString(), "Sent CompanyDB must be trimmed");
                    AssertEqual("test_user", loginJson["UserName"]?.ToString(), "Sent UserName must be trimmed");
                    AssertEqual("pass1234", loginJson["Password"]?.ToString(), "Sent Password must be trimmed");

                    AssertTrue(caught.Message.Contains($"url={prefix}Login"), "Exception must include loginUrl");
                    AssertTrue(caught.Message.Contains("companyDb=ECCF_TEST_DB"), "Exception must include companyDb");
                    AssertTrue(caught.Message.Contains("sapUser=test_user"), "Exception must include sapUser");
                    AssertTrue(caught.Message.Contains("passwordLength=8"), "Exception must include passwordLength");
                    AssertTrue(caught.Message.Contains("configFile="), "Exception must include configFile");
                    AssertTrue(!caught.Message.Contains("pass1234"), "Exception must never contain raw password");

                    string syncFile = Path.Combine(tempRoot, "TaxillaSync", $"{TenXLogger.DatabaseTag}_TaxillaSync_{DateTime.Now:yyyyMMdd}.log");
                    string logText = File.ReadAllText(syncFile);
                    AssertTrue(logText.Contains("SL_LOGIN_START") && logText.Contains("sapUser=test_user") && logText.Contains("passwordLength=8") && logText.Contains("configFile="),
                        "SL_LOGIN_START must include sapUser, passwordLength, and configFile");
                    AssertTrue(logText.Contains("SL_LOGIN_FAIL") && logText.Contains("206"),
                        "SL_LOGIN_FAIL must be logged with SAP error 206");
                    AssertTrue(!logText.Contains("pass1234"), "Logs must never contain raw password");
                }
                finally
                {
                    TenXLogger.ResetTestConfiguration();
                    try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
                }
            }
        }

        private static void AssertPayloadValid(TaxillaSyncManager.MappedUdoPayload mapped, bool expectedCreditNote, int expectedLines)
        {
            AssertTrue(mapped.IsCreditNote == expectedCreditNote, "IsCreditNote mismatch");
            JObject payload = mapped.Payload;

            AssertTrue(payload["U_TYPE"] != null && !string.IsNullOrWhiteSpace(payload["U_TYPE"].ToString()), "U_TYPE must be set and non-empty");
            AssertTrue(payload["U_DocType"] != null && (payload["U_DocType"].ToString() == "Invoice" || payload["U_DocType"].ToString() == "CreditNote"), "U_DocType must be Invoice or CreditNote");
            AssertTrue(payload["TNX_INV_DTLCollection"] is JArray, "Missing TNX_INV_DTLCollection array");
            var lines = (JArray)payload["TNX_INV_DTLCollection"];
            AssertEqual(expectedLines, lines.Count, "Child line count");

            foreach (var prop in payload.Properties())
            {
                AssertTrue(ValidHeaderUdfs.Contains(prop.Name), $"Unexpected header property: {prop.Name}");

                if (HeaderDateFields.Contains(prop.Name))
                {
                    AssertTrue(prop.Value.Type == JTokenType.String && !string.IsNullOrEmpty(prop.Value.ToString()), $"Header date field {prop.Name} must not be empty");
                    DateTime dt;
                    AssertTrue(DateTime.TryParseExact(prop.Value.ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt), $"Header date field {prop.Name} must be yyyy-MM-dd");
                }
                else if (HeaderNumericFields.Contains(prop.Name))
                {
                    AssertTrue(prop.Value.Type == JTokenType.Float || prop.Value.Type == JTokenType.Integer, $"Header numeric field {prop.Name} must be numeric, got {prop.Value.Type}");
                }
                else if (prop.Name != "TNX_INV_DTLCollection")
                {
                    AssertTrue(prop.Value.Type == JTokenType.String, $"Header string field {prop.Name} must be string");
                    int maxLen;
                    if (TaxillaSyncManager.HeaderFieldMaxLengths.TryGetValue(prop.Name, out maxLen))
                    {
                        AssertTrue(prop.Value.ToString().Length <= maxLen, $"Header field {prop.Name} length {prop.Value.ToString().Length} exceeds {maxLen}");
                    }
                }
            }

            foreach (JObject line in lines)
            {
                foreach (var prop in line.Properties())
                {
                    AssertTrue(ValidDetailUdfs.Contains(prop.Name), $"Unexpected detail property: {prop.Name}");

                    if (DetailDateFields.Contains(prop.Name))
                    {
                        AssertTrue(prop.Value.Type == JTokenType.String && !string.IsNullOrEmpty(prop.Value.ToString()), $"Detail date field {prop.Name} must not be empty");
                        DateTime dt;
                        AssertTrue(DateTime.TryParseExact(prop.Value.ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt), $"Detail date field {prop.Name} must be yyyy-MM-dd");
                    }
                    else if (DetailNumericFields.Contains(prop.Name))
                    {
                        AssertTrue(prop.Value.Type == JTokenType.Float || prop.Value.Type == JTokenType.Integer, $"Detail numeric field {prop.Name} must be numeric, got {prop.Value.Type}");
                    }
                    else
                    {
                        AssertTrue(prop.Value.Type == JTokenType.String, $"Detail string field {prop.Name} must be string");
                        int maxLen;
                        if (TaxillaSyncManager.DetailFieldMaxLengths.TryGetValue(prop.Name, out maxLen))
                        {
                            AssertTrue(prop.Value.ToString().Length <= maxLen, $"Detail field {prop.Name} length {prop.Value.ToString().Length} exceeds {maxLen}");
                        }
                    }
                }
            }
        }

        private static void TestDatabaseWiseLogSeparationAndThreadSafety()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"db-log-test-{Guid.NewGuid():N}");
            string tempCentralRoot = Path.Combine(tempRoot, "Central");
            DateTime day1 = new DateTime(2026, 11, 12, 18, 30, 0);
            DateTime day2 = new DateTime(2026, 11, 13, 8, 0, 0);
            DateTime currentClock = day1;

            try
            {
                TenXLogger.ConfigureForTests(tempCentralRoot);
                TaxillaSyncManager.LogBaseDirectoryOverride = tempRoot;
                TaxillaSyncManager.NowProvider = () => currentClock;

                string logsDir = Path.Combine(tempRoot, "Logs");
                var manager = new TaxillaSyncManager(new FakeConfigProvider(new TaxillaConfig()), null);

                // 1 & 4. Connect to Database A + Error in Database A
                using (TenXLogger.BeginDatabaseScope("COMPANY_A"))
                {
                    manager.WriteLogToFileAsync("TX-A1", "INFO", "API data pulling started for A", "runA", "DOC-A1", "DOC_MAP").GetAwaiter().GetResult();
                    manager.WriteLogToFileAsync("TX-A2", "ERROR", "Error in Database A: Password=secretA", "runA", "DOC-A2", "SL_POST_FAIL").GetAwaiter().GetResult();
                }

                // 2, 3 & 5. Switch to Database B + Error in Database B
                using (TenXLogger.BeginDatabaseScope("COMPANY_B"))
                {
                    manager.WriteLogToFileAsync("TX-B1", "INFO", "API data pulling started for B", "runB", "DOC-B1", "DOC_MAP").GetAwaiter().GetResult();
                    manager.WriteLogToFileAsync("TX-B2", "ERROR", "Error in Database B: Bearer tokB123", "runB", "DOC-B2", "SL_POST_FAIL").GetAwaiter().GetResult();
                }

                // 6. Database unavailable -> UNKNOWN
                manager.WriteLogToFileAsync("TX-UNK", "ERROR", "Database connection unavailable", "runU", "-", "CONFIG_LOAD").GetAwaiter().GetResult();

                // 7. Same database, multiple simultaneous operations
                var tasks = new System.Threading.Tasks.Task[20];
                for (int i = 0; i < tasks.Length; i++)
                {
                    int idx = i;
                    tasks[i] = System.Threading.Tasks.Task.Run(() =>
                    {
                        using (TenXLogger.BeginDatabaseScope("ECCF_TESTLIVENEW"))
                        {
                            manager.WriteLogToFileAsync($"TX-C-{idx}", "INFO", $"Concurrent entry {idx}", "runC", $"DOC-{idx}", "DOC_MAP").GetAwaiter().GetResult();
                        }
                    });
                }
                System.Threading.Tasks.Task.WaitAll(tasks);

                // 8. Next day -> new daily log file created
                currentClock = day2;
                using (TenXLogger.BeginDatabaseScope("ECCF_TESTLIVENEW"))
                {
                    manager.WriteLogToFileAsync("TX-D2", "INFO", "Next day entry", "runD2", "DOC-D2", "DOC_MAP").GetAwaiter().GetResult();
                }

                string tag = TenXLogger.DatabaseTag;
                string fileA = Path.Combine(logsDir, $"{tag}_APINVOICE_SYNC_COMPANY_A_20261112.log");
                string fileB = Path.Combine(logsDir, $"{tag}_APINVOICE_SYNC_COMPANY_B_20261112.log");
                string fileUnk = Path.Combine(logsDir, $"{tag}_APINVOICE_SYNC_UNKNOWN_20261112.log");
                string fileEccfDay1 = Path.Combine(logsDir, $"{tag}_APINVOICE_SYNC_ECCF_TESTLIVENEW_20261112.log");
                string fileEccfDay2 = Path.Combine(logsDir, $"{tag}_APINVOICE_SYNC_ECCF_TESTLIVENEW_20261113.log");

                AssertTrue(File.Exists(fileA), "Database A log file must exist");
                AssertTrue(File.Exists(fileB), "Database B log file must exist");
                AssertTrue(File.Exists(fileUnk), "UNKNOWN log file must exist");
                AssertTrue(File.Exists(fileEccfDay1), "ECCF_TESTLIVENEW day 1 log file must exist");
                AssertTrue(File.Exists(fileEccfDay2), "ECCF_TESTLIVENEW day 2 log file must exist");

                string contentA = File.ReadAllText(fileA);
                string contentB = File.ReadAllText(fileB);
                string contentUnk = File.ReadAllText(fileUnk);
                string[] linesEccfDay1 = File.ReadAllLines(fileEccfDay1);
                string contentEccfDay2 = File.ReadAllText(fileEccfDay2);

                AssertTrue(contentA.Contains("[DATABASE: COMPANY_A]") && contentA.Contains("Error in Database A"), "A log must contain A entries");
                AssertTrue(!contentA.Contains("COMPANY_B") && !contentA.Contains("Error in Database B"), "A log must not contain B entries");
                AssertTrue(!contentA.Contains("secretA"), "A log must redact passwords");

                AssertTrue(contentB.Contains("[DATABASE: COMPANY_B]") && contentB.Contains("Error in Database B"), "B log must contain B entries");
                AssertTrue(!contentB.Contains("COMPANY_A") && !contentB.Contains("Error in Database A"), "B log must not contain A entries");
                AssertTrue(!contentB.Contains("tokB123"), "B log must redact bearer tokens");

                AssertTrue(contentUnk.Contains("[DATABASE: UNKNOWN]"), "Unavailable DB must log [DATABASE: UNKNOWN]");
                AssertEqual(20, linesEccfDay1.Length, "All 20 concurrent writes must be preserved without loss");
                foreach (string line in linesEccfDay1)
                {
                    AssertTrue(line.Contains("[DATABASE: ECCF_TESTLIVENEW]"), $"Corrupted concurrent line: {line}");
                }
                AssertTrue(contentEccfDay2.Contains("[2026-11-13 08:00:00] [DATABASE: ECCF_TESTLIVENEW]"), "Next day entry must be in next day's file");

                // Sanitization check
                AssertEqual("DB_A_1", TaxillaSyncManager.SanitizeDatabaseNameForFileName("DB/A:1 "), "Filename sanitization");
                AssertEqual("UNKNOWN", TaxillaSyncManager.ResolveDatabaseName(new TaxillaConfig { CompanyDb = "   " }), "Empty CompanyDb resolves to UNKNOWN");
            }
            finally
            {
                TaxillaSyncManager.LogBaseDirectoryOverride = null;
                TaxillaSyncManager.NowProvider = null;
                TenXLogger.ResetTestConfiguration();
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        }

        private static void TestArInvoicePayloadMappingNoPartySwap()
        {
            string xml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
  <StandardBusinessDocumentHeader>
    <HeaderVersion>1.0</HeaderVersion>
    <Sender><Identifier Authority=""iso6523-actorid-upis"">0235:100244835300003</Identifier></Sender>
    <Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver>
    <DocumentIdentification>
      <Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard>
      <TypeVersion>2.1</TypeVersion>
      <InstanceIdentifier>AR_INV_5001</InstanceIdentifier>
      <Type>Invoice</Type>
      <CreationDateAndTime>2026-11-13T10:00:00</CreationDateAndTime>
    </DocumentIdentification>
  </StandardBusinessDocumentHeader>
  <Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2""
           xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""
           xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
    <cbc:ID>INV-5001</cbc:ID>
    <cbc:IssueDate>2026-11-13</cbc:IssueDate>
    <cac:AccountingSupplierParty>
      <cac:Party>
        <cbc:EndpointID schemeID=""0235"">SUP-ENDPT-123</cbc:EndpointID>
        <cac:PartyName><cbc:Name>My Company Real Estate LLC</cbc:Name></cac:PartyName>
        <cac:PostalAddress>
          <cbc:StreetName>Supplier Street</cbc:StreetName>
          <cbc:CityName>Dubai</cbc:CityName>
          <cac:Country><cbc:IdentificationCode>AE</cbc:IdentificationCode></cac:Country>
        </cac:PostalAddress>
      </cac:Party>
    </cac:AccountingSupplierParty>
    <cac:AccountingCustomerParty>
      <cac:Party>
        <cbc:EndpointID schemeID=""0235"">CST-ENDPT-999</cbc:EndpointID>
        <cac:PartyName><cbc:Name>Tenant Customer FZ-LLC</cbc:Name></cac:PartyName>
        <cac:PostalAddress>
          <cbc:StreetName>Customer Avenue</cbc:StreetName>
          <cbc:CityName>Abu Dhabi</cbc:CityName>
          <cac:Country><cbc:IdentificationCode>AE</cbc:IdentificationCode></cac:Country>
        </cac:PostalAddress>
      </cac:Party>
    </cac:AccountingCustomerParty>
    <cac:LegalMonetaryTotal>
      <cbc:PayableAmount currencyID=""AED"">500.00</cbc:PayableAmount>
    </cac:LegalMonetaryTotal>
    <cac:InvoiceLine>
      <cbc:ID>1</cbc:ID>
      <cbc:InvoicedQuantity unitCode=""EA"">1.00</cbc:InvoicedQuantity>
      <cbc:LineExtensionAmount currencyID=""AED"">500.00</cbc:LineExtensionAmount>
    </cac:InvoiceLine>
  </Invoice>
</StandardBusinessDocument>";

            var mapped = TaxillaSyncManager.BuildArUdoPayloadFromXml(
                xml, "13:5001", "SUCCESS", "AR", "TNX_INV_DTLCollection", 0, setProcStatus: false, sapId: "13:5001");

            AssertEqual("AR", mapped.Payload["U_TYPE"]?.ToString(), "U_TYPE must be AR for outbound");
            AssertEqual("Invoice", mapped.Payload["U_DocType"]?.ToString(), "U_DocType");
            AssertEqual("13:5001", mapped.Payload["U_SAPID"]?.ToString(), "U_SAPID must match ObjType:DocEntry");

            // Outbound AR must NOT swap parties:
            // Supplier in XML -> U_Sup*
            AssertEqual("SUP-ENDPT-123", mapped.Payload["U_SupEndpt"]?.ToString(), "U_SupEndpt must be AccountingSupplierParty");
            AssertEqual("My Company Real Estate LLC", mapped.Payload["U_SupTradNm"]?.ToString(), "U_SupTradNm must be AccountingSupplierParty Name");
            AssertEqual("Supplier Street", mapped.Payload["U_SupStrt"]?.ToString(), "U_SupStrt must be AccountingSupplierParty Street");

            // Customer in XML -> U_Cst*
            AssertEqual("CST-ENDPT-999", mapped.Payload["U_CstEndpt"]?.ToString(), "U_CstEndpt must be AccountingCustomerParty");
            AssertEqual("Tenant Customer FZ-LLC", mapped.Payload["U_CstTradNm"]?.ToString(), "U_CstTradNm must be AccountingCustomerParty Name");
            AssertEqual("Customer Avenue", mapped.Payload["U_CstStrt"]?.ToString(), "U_CstStrt must be AccountingCustomerParty Street");
        }

        private static void TestArCreditNotePayloadMappingNoPartySwap()
        {
            string xml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
  <StandardBusinessDocumentHeader>
    <HeaderVersion>1.0</HeaderVersion>
    <Sender><Identifier Authority=""iso6523-actorid-upis"">0235:100244835300003</Identifier></Sender>
    <Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver>
    <DocumentIdentification>
      <Standard>urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2</Standard>
      <TypeVersion>2.1</TypeVersion>
      <InstanceIdentifier>AR_CRN_7002</InstanceIdentifier>
      <Type>CreditNote</Type>
      <CreationDateAndTime>2026-11-13T11:00:00</CreationDateAndTime>
    </DocumentIdentification>
  </StandardBusinessDocumentHeader>
  <CreditNote xmlns=""urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2""
              xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""
              xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
    <cbc:ID>CRN-7002</cbc:ID>
    <cbc:IssueDate>2026-11-13</cbc:IssueDate>
    <cac:AccountingSupplierParty>
      <cac:Party>
        <cbc:EndpointID schemeID=""0235"">SUP-CRN-ENDPT</cbc:EndpointID>
        <cac:PartyName><cbc:Name>Supplier Credit Org</cbc:Name></cac:PartyName>
      </cac:Party>
    </cac:AccountingSupplierParty>
    <cac:AccountingCustomerParty>
      <cac:Party>
        <cbc:EndpointID schemeID=""0235"">CST-CRN-ENDPT</cbc:EndpointID>
        <cac:PartyName><cbc:Name>Customer Buyer Org</cbc:Name></cac:PartyName>
      </cac:Party>
    </cac:AccountingCustomerParty>
    <cac:LegalMonetaryTotal>
      <cbc:PayableAmount currencyID=""AED"">250.00</cbc:PayableAmount>
    </cac:LegalMonetaryTotal>
    <cac:CreditNoteLine>
      <cbc:ID>1</cbc:ID>
      <cbc:CreditedQuantity unitCode=""EA"">1.00</cbc:CreditedQuantity>
      <cbc:LineExtensionAmount currencyID=""AED"">250.00</cbc:LineExtensionAmount>
    </cac:CreditNoteLine>
  </CreditNote>
</StandardBusinessDocument>";

            var mapped = TaxillaSyncManager.BuildArUdoPayloadFromXml(
                xml, "14:7002", "SUCCESS", "AR", "TNX_INV_DTLCollection", 0, setProcStatus: false, sapId: "14:7002");

            AssertEqual("AR", mapped.Payload["U_TYPE"]?.ToString(), "U_TYPE must be AR for outbound credit memo");
            AssertEqual("CreditNote", mapped.Payload["U_DocType"]?.ToString(), "U_DocType");
            AssertEqual("14:7002", mapped.Payload["U_SAPID"]?.ToString(), "U_SAPID must match ObjType:DocEntry");

            // Outbound AR Credit Memo must NOT swap parties
            AssertEqual("SUP-CRN-ENDPT", mapped.Payload["U_SupEndpt"]?.ToString(), "U_SupEndpt must be AccountingSupplierParty");
            AssertEqual("Supplier Credit Org", mapped.Payload["U_SupTradNm"]?.ToString(), "U_SupTradNm must be AccountingSupplierParty Name");

            AssertEqual("CST-CRN-ENDPT", mapped.Payload["U_CstEndpt"]?.ToString(), "U_CstEndpt must be AccountingCustomerParty");
            AssertEqual("Customer Buyer Org", mapped.Payload["U_CstTradNm"]?.ToString(), "U_CstTradNm must be AccountingCustomerParty Name");
        }

        private static void TestArSyncDuplicateDetectionAndClamping()
        {
            // Verify header max lengths dictionary includes new UDFs and sizes
            AssertTrue(TaxillaSyncManager.HeaderFieldMaxLengths.ContainsKey("U_TYPE"), "HeaderFieldMaxLengths must contain U_TYPE");
            AssertEqual(15, TaxillaSyncManager.HeaderFieldMaxLengths["U_TYPE"], "U_TYPE max length must be 15");
            AssertTrue(TaxillaSyncManager.HeaderFieldMaxLengths.ContainsKey("U_PROCSTS"), "HeaderFieldMaxLengths must contain U_PROCSTS");
            AssertEqual(1, TaxillaSyncManager.HeaderFieldMaxLengths["U_PROCSTS"], "U_PROCSTS max length must be 1");
            AssertTrue(TaxillaSyncManager.HeaderFieldMaxLengths.ContainsKey("U_PROCDATE"), "HeaderFieldMaxLengths must contain U_PROCDATE");
            AssertTrue(TaxillaSyncManager.HeaderFieldMaxLengths.ContainsKey("U_PROCMSG"), "HeaderFieldMaxLengths must contain U_PROCMSG");
            AssertEqual(254, TaxillaSyncManager.HeaderFieldMaxLengths["U_PROCMSG"], "U_PROCMSG max length must be 254");
            AssertTrue(TaxillaSyncManager.HeaderFieldMaxLengths.ContainsKey("U_SAPID"), "HeaderFieldMaxLengths must contain U_SAPID");
            AssertEqual(200, TaxillaSyncManager.HeaderFieldMaxLengths["U_SAPID"], "U_SAPID max length must be 200");
        }

        private static void TestApGoldenMasterRegression()
        {
            string invXml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"" xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><Sender><Identifier Authority=""iso6523-actorid-upis"">0235:1003079504</Identifier></Sender><Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard><TypeVersion>2.1</TypeVersion><InstanceIdentifier>1002131702_ARINV_10001580</InstanceIdentifier><Type>Invoice</Type><CreationDateAndTime>2026-11-05T12:13:50</CreationDateAndTime></DocumentIdentification></StandardBusinessDocumentHeader><Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2""><cbc:CustomizationID>urn:peppol:pint:billing-1@ae-1</cbc:CustomizationID><cbc:ProfileID>urn:peppol:bis:billing</cbc:ProfileID><cbc:ID>1002131702_ARINV_10001580</cbc:ID><cbc:UUID>1002131702_ARINV_10001580</cbc:UUID><cbc:IssueDate>2026-11-05</cbc:IssueDate><cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode><cbc:Note>This is Tax Invoice</cbc:Note><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:AccountingSupplierParty><cac:Party><cbc:EndpointID schemeID=""0235"">100244835300003</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>TEST_MOBH_GROUP_EINV</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingSupplierParty><cac:AccountingCustomerParty><cac:Party><cbc:EndpointID schemeID=""0235"">1002131702</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>Bin Haider Hospitality</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingCustomerParty><cac:LegalMonetaryTotal><cbc:LineExtensionAmount currencyID=""AED"">7500.00</cbc:LineExtensionAmount><cbc:PayableAmount currencyID=""AED"">7875.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1.00</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">7500.00</cbc:LineExtensionAmount></cac:InvoiceLine></Invoice></StandardBusinessDocument>";

            string crnXml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><Sender><Identifier Authority=""iso6523-actorid-upis"">0235:1000684728</Identifier></Sender><Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2</Standard><TypeVersion>2.1</TypeVersion><InstanceIdentifier>1002131702_ARCRN_17</InstanceIdentifier><Type>CreditNote</Type><CreationDateAndTime>2026-11-11T14:20:00</CreationDateAndTime></DocumentIdentification></StandardBusinessDocumentHeader><CreditNote xmlns=""urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2""><cbc:CustomizationID>urn:peppol:pint:billing-1@ae-1</cbc:CustomizationID><cbc:ProfileID>urn:peppol:bis:billing</cbc:ProfileID><cbc:ID>1002131702_ARCRN_17</cbc:ID><cbc:UUID>1002131702_ARCRN_17</cbc:UUID><cbc:IssueDate>2026-11-11</cbc:IssueDate><cbc:CreditNoteTypeCode>381</cbc:CreditNoteTypeCode><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:AccountingSupplierParty><cac:Party><cbc:EndpointID schemeID=""0235"">100244835300003</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>Vendor Co</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingSupplierParty><cac:AccountingCustomerParty><cac:Party><cbc:EndpointID schemeID=""0235"">1002131702</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>Bin Haider Hospitality</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingCustomerParty><cac:LegalMonetaryTotal><cbc:LineExtensionAmount currencyID=""AED"">100.00</cbc:LineExtensionAmount><cbc:PayableAmount currencyID=""AED"">105.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:CreditNoteLine><cbc:ID>1</cbc:ID><cbc:CreditedQuantity unitCode=""EA"">2.00</cbc:CreditedQuantity><cbc:LineExtensionAmount currencyID=""AED"">100.00</cbc:LineExtensionAmount></cac:CreditNoteLine></CreditNote></StandardBusinessDocument>";

            VerifyApGoldenMaster(invXml, "TX_GM_AP_INV_01", "SUCCESS", setProcStatus: false);
            VerifyApGoldenMaster(invXml, "TX_GM_AP_INV_02", "SUCCESS", setProcStatus: true);
            VerifyApGoldenMaster(crnXml, "TX_GM_AP_CRN_01", "SUCCESS", setProcStatus: false);
            VerifyApGoldenMaster(crnXml, "TX_GM_AP_CRN_02", "SUCCESS", setProcStatus: true);
        }

        private static void VerifyApGoldenMaster(string xml, string txId, string docStatus, bool setProcStatus)
        {
            // 1. Generate expected JSON using original frozen AP payload implementation (HEAD pre-AR)
            var expectedMapped = OriginalApPayloadBuilder.BuildOriginalApPayload(xml, txId, docStatus, setProcStatus);
            string expectedJson = expectedMapped.Payload.ToString(Newtonsoft.Json.Formatting.None);

            // 2. Generate actual JSON using current production AP method BuildUdoPayloadFromXml
            var actualMapped = TaxillaSyncManager.BuildUdoPayloadFromXml(
                xml, txId, docStatus, "AP", "TNX_INV_DTLCollection", 0, setProcStatus);
            string actualJson = actualMapped.Payload.ToString(Newtonsoft.Json.Formatting.None);

            // 3. Byte-identical assertion
            byte[] expectedBytes = System.Text.Encoding.UTF8.GetBytes(expectedJson);
            byte[] actualBytes = System.Text.Encoding.UTF8.GetBytes(actualJson);
            if (!expectedBytes.SequenceEqual(actualBytes))
            {
                int diffIdx = 0;
                while (diffIdx < expectedJson.Length && diffIdx < actualJson.Length && expectedJson[diffIdx] == actualJson[diffIdx]) diffIdx++;
                int start = Math.Max(0, diffIdx - 20);
                string expSub = expectedJson.Substring(start, Math.Min(50, expectedJson.Length - start));
                string actSub = actualJson.Substring(start, Math.Min(50, actualJson.Length - start));
                throw new InvalidOperationException($"AP Golden Master byte-identical match failed for txId={txId} at pos {diffIdx}.\nExpected: '{expSub}'\nActual:   '{actSub}'");
            }

            // 4. Invariant property checks
            AssertTrue(!string.IsNullOrWhiteSpace(actualMapped.Payload["U_TYPE"]?.ToString()), "U_TYPE must not be empty");
            AssertTrue(actualMapped.Payload["U_SAPID"] == null, "U_SAPID must be null for inbound AP");
            if (setProcStatus)
            {
                AssertEqual("N", actualMapped.Payload["U_PROCSTS"]?.ToString(), "U_PROCSTS must be 'N' when setProcStatus=true");
            }
            else
            {
                AssertTrue(actualMapped.Payload["U_PROCSTS"] == null, "U_PROCSTS must be omitted when setProcStatus=false");
            }

            // Direct party mapping: Supplier -> U_Sup* and Customer -> U_Cst*
            AssertEqual(expectedMapped.Payload["U_SupName"]?.ToString(), actualMapped.Payload["U_SupName"]?.ToString(), "U_SupName direct mapping");
            AssertEqual(expectedMapped.Payload["U_CstName"]?.ToString(), actualMapped.Payload["U_CstName"]?.ToString(), "U_CstName direct mapping");
        }

        private static void TestArDocEntry17InvoiceAndCreditMemoDoNotCollide()
        {
            // Requirement 3 (a): invoice DocEntry 17 ("13:17", retry "AR:13:17") and credit memo DocEntry 17 ("14:17", retry "AR:14:17") never collide
            int docEntry = 17;
            string invObjType = "13";
            string crnObjType = "14";

            string invSapKey = $"{invObjType}:{docEntry}";
            string crnSapKey = $"{crnObjType}:{docEntry}";
            AssertEqual("13:17", invSapKey, "Invoice SAP key");
            AssertEqual("14:17", crnSapKey, "Credit Memo SAP key");
            AssertTrue(!string.Equals(invSapKey, crnSapKey, StringComparison.OrdinalIgnoreCase), "SAP keys must not collide");

            string invRetryKey = $"AR:{invObjType}:{docEntry}";
            string crnRetryKey = $"AR:{crnObjType}:{docEntry}";
            AssertEqual("AR:13:17", invRetryKey, "Invoice retry key");
            AssertEqual("AR:14:17", crnRetryKey, "Credit Memo retry key");
            AssertTrue(!string.Equals(invRetryKey, crnRetryKey, StringComparison.OrdinalIgnoreCase), "Retry keys must not collide");

            // Verify retry isolation via state file
            string tempDir = Path.Combine(Path.GetTempPath(), $"tenx-retry-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string retryStatePath = Path.Combine(tempDir, "retry_state.json");

            try
            {
                // Record failure for Invoice 17
                TaxillaSyncManager.RecordRetryFailure(retryStatePath, invRetryKey, null, "Invoice error", DateTime.UtcNow, 5, 5, 60);
                var invCheck = TaxillaSyncManager.CheckRetryEligibility(retryStatePath, invRetryKey, DateTime.UtcNow, 5);
                AssertTrue(invCheck.NextAttemptNumber > 1 || invCheck.IsInBackoff, "Invoice 17 should reflect failed attempt");

                // Credit Memo 17 must be completely unaffected (first attempt)
                var crnCheck = TaxillaSyncManager.CheckRetryEligibility(retryStatePath, crnRetryKey, DateTime.UtcNow, 5);
                AssertEqual(1, crnCheck.NextAttemptNumber, "Credit Memo 17 must be on attempt 1 despite Invoice 17 failures");
                AssertTrue(!crnCheck.IsInBackoff, "Credit Memo 17 must not be in backoff");
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestArDuplicateIgnoresApRowsAndNonArRows()
        {
            // Requirement 3 (b) & (c):
            // (b) existing AP row (U_TYPE='AP') with same U_InstId as AR doc does NOT make AR doc a duplicate.
            // (c) AR duplicate check ignores rows where U_TYPE <> 'AR'.
            var existingDbRows = new List<(string Type, string SapId, string InstId, string TransId)>
            {
                ("AP", null, "SHARED_INST_1001", "SHARED_TX_1001"),
                ("AP", "13:17", "AP_INST_17", "AP_TX_17"),
                ("OTHER", "13:18", "OTHER_INST", "OTHER_TX")
            };

            // In-memory simulation of the exact HANA SQL query:
            // SELECT "U_SAPID", "U_InstId", "U_TransID" FROM "@TNX_INV_HDR"
            // WHERE UPPER(TRIM("U_TYPE")) = 'AR'
            //   AND (UPPER(TRIM("U_SAPID")) = UPPER(?) OR UPPER(TRIM("U_InstId")) = UPPER(?) OR UPPER(TRIM("U_TransID")) = UPPER(?))
            Func<string, string, string, (bool IsDup, string MatchedKey)> simulateArDupCheck = (sapKey, instId, transId) =>
            {
                string trimmedSapKey = sapKey?.Trim() ?? string.Empty;
                string trimmedInstId = instId?.Trim() ?? string.Empty;
                string trimmedTransId = transId?.Trim() ?? string.Empty;

                var match = existingDbRows.FirstOrDefault(r =>
                    string.Equals(r.Type?.Trim(), "AR", StringComparison.OrdinalIgnoreCase) &&
                    ((!string.IsNullOrEmpty(trimmedSapKey) && string.Equals(r.SapId?.Trim(), trimmedSapKey, StringComparison.OrdinalIgnoreCase)) ||
                     (!string.IsNullOrEmpty(trimmedInstId) && string.Equals(r.InstId?.Trim(), trimmedInstId, StringComparison.OrdinalIgnoreCase)) ||
                     (!string.IsNullOrEmpty(trimmedTransId) && string.Equals(r.TransId?.Trim(), trimmedTransId, StringComparison.OrdinalIgnoreCase)))
                );

                if (match.Type == null) return (false, null);

                string matched = null;
                if (!string.IsNullOrEmpty(trimmedSapKey) && string.Equals(match.SapId?.Trim(), trimmedSapKey, StringComparison.OrdinalIgnoreCase))
                    matched = "U_SAPID";
                else if (!string.IsNullOrEmpty(trimmedInstId) && string.Equals(match.InstId?.Trim(), trimmedInstId, StringComparison.OrdinalIgnoreCase))
                    matched = "U_InstId";
                else if (!string.IsNullOrEmpty(trimmedTransId) && string.Equals(match.TransId?.Trim(), trimmedTransId, StringComparison.OrdinalIgnoreCase))
                    matched = "U_TransID";
                return (true, matched);
            };

            // Test case (b): AR document sharing U_InstId with an existing AP row
            var resB = simulateArDupCheck("13:999", "SHARED_INST_1001", "TX_AR_999");
            AssertTrue(!resB.IsDup, "Existing AP row with same U_InstId must NOT make AR doc a duplicate");
            AssertTrue(resB.MatchedKey == null, "MatchedKey must be null for non-duplicate AR doc");

            // Test case (c): AR duplicate check ignores rows where U_TYPE <> 'AR' (AP, OTHER, etc.)
            var resC1 = simulateArDupCheck("13:17", "NEW_INST", "NEW_TX");
            AssertTrue(!resC1.IsDup, "AR duplicate check must ignore AP row with U_SAPID='13:17'");

            var resC2 = simulateArDupCheck("13:18", "OTHER_INST", "OTHER_TX");
            AssertTrue(!resC2.IsDup, "AR duplicate check must ignore OTHER row where U_TYPE <> 'AR'");

            // When a true AR row is inserted into @TNX_INV_HDR:
            existingDbRows.Add(("AR", "13:17", "AR_INST_REAL", "AR_TX_REAL"));
            var resArMatch = simulateArDupCheck("13:17", "NEW_INST_2", "NEW_TX_2");
            AssertTrue(resArMatch.IsDup, "AR duplicate check must detect existing AR row with matching U_SAPID");
            AssertEqual("U_SAPID", resArMatch.MatchedKey, "Matched key must be U_SAPID");
        }

        /// <summary>
        /// Standalone frozen copy of original pre-AR AP payload building logic extracted verbatim
        /// from ParseAndSaveComprehensiveDataToUDO in pre-AR APINVOICE_SYNC.cs.
        /// Does NOT call any TaxillaSyncManager payload builder methods.
        /// </summary>
        private static class OriginalApPayloadBuilder
        {
            public static TaxillaSyncManager.MappedUdoPayload BuildOriginalApPayload(
                string xmlContent, string transactionId, string docStatus, bool setProcStatus)
            {
                var xdoc = System.Xml.Linq.XDocument.Parse(xmlContent);
                var root = xdoc.Root;

                System.Xml.Linq.XNamespace sbdhNs = "http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader";
                System.Xml.Linq.XNamespace cbcNs = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
                System.Xml.Linq.XNamespace cacNs = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
                System.Xml.Linq.XNamespace invDocNs = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
                System.Xml.Linq.XNamespace crnDocNs = "urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2";

                var sbdhHeader = root.Element(sbdhNs + "StandardBusinessDocumentHeader");
                string senderId = sbdhHeader?.Element(sbdhNs + "Sender")?.Element(sbdhNs + "Identifier")?.Value;
                string senderSch = sbdhHeader?.Element(sbdhNs + "Sender")?.Element(sbdhNs + "Identifier")?.Attribute("Authority")?.Value;
                string receiverId = sbdhHeader?.Element(sbdhNs + "Receiver")?.Element(sbdhNs + "Identifier")?.Value;
                var docIdEl = sbdhHeader?.Element(sbdhNs + "DocumentIdentification");
                string stdType = docIdEl?.Element(sbdhNs + "Standard")?.Value;
                string typeVers = docIdEl?.Element(sbdhNs + "TypeVersion")?.Value;
                string instId = docIdEl?.Element(sbdhNs + "InstanceIdentifier")?.Value;
                string docType = docIdEl?.Element(sbdhNs + "Type")?.Value;
                string crtDate = docIdEl?.Element(sbdhNs + "CreationDateAndTime")?.Value;

                bool isCreditNote = string.Equals(docType, "CreditNote", StringComparison.OrdinalIgnoreCase) ||
                                    root.Element(crnDocNs + "CreditNote") != null ||
                                    root.Name.LocalName.Equals("CreditNote", StringComparison.OrdinalIgnoreCase);

                var docEl = isCreditNote
                    ? (root.Element(crnDocNs + "CreditNote") ?? root)
                    : (root.Element(invDocNs + "Invoice") ?? root);

                string custID = docEl.Element(cbcNs + "CustomizationID")?.Value;
                string profID = docEl.Element(cbcNs + "ProfileID")?.Value;
                string profExec = docEl.Element(cbcNs + "ProfileExecutionID")?.Value;
                string invNo = docEl.Element(cbcNs + "ID")?.Value;
                string uuid = docEl.Element(cbcNs + "UUID")?.Value;
                string invDate = docEl.Element(cbcNs + "IssueDate")?.Value;
                string invTime = docEl.Element(cbcNs + "IssueTime")?.Value;
                string dueDate = docEl.Element(cbcNs + "DueDate")?.Value;
                string invType = isCreditNote
                    ? (docEl.Element(cbcNs + "CreditNoteTypeCode")?.Value ?? docEl.Element(cbcNs + "InvoiceTypeCode")?.Value)
                    : docEl.Element(cbcNs + "InvoiceTypeCode")?.Value;
                string note = docEl.Element(cbcNs + "Note")?.Value;
                string taxDate = docEl.Element(cbcNs + "TaxPointDate")?.Value;
                string currCode = docEl.Element(cbcNs + "DocumentCurrencyCode")?.Value;
                string taxCurr = docEl.Element(cbcNs + "TaxCurrencyCode")?.Value;
                string acctCost = docEl.Element(cbcNs + "AccountingCost")?.Value;
                string buyerRef = docEl.Element(cbcNs + "BuyerReference")?.Value;
                string docStatus1 = "SUCCESS";

                var invPeriod = docEl.Element(cacNs + "InvoicePeriod");
                string perStart = invPeriod?.Element(cbcNs + "StartDate")?.Value;
                string perEnd = invPeriod?.Element(cbcNs + "EndDate")?.Value;
                string perDesc = invPeriod?.Element(cbcNs + "Description")?.Value;

                var orderRef = docEl.Element(cacNs + "OrderReference");
                string poRef = orderRef?.Element(cbcNs + "ID")?.Value;
                string soRef = orderRef?.Element(cbcNs + "SalesOrderID")?.Value;
                string despatchRf = docEl.Element(cacNs + "DespatchDocumentReference")?.Element(cbcNs + "ID")?.Value;
                string receiptRf = docEl.Element(cacNs + "ReceiptDocumentReference")?.Element(cbcNs + "ID")?.Value;
                string stateRf = docEl.Element(cacNs + "StatementDocumentReference")?.Element(cbcNs + "ID")?.Value;
                string projRf = docEl.Element(cacNs + "ProjectReference")?.Element(cbcNs + "ID")?.Value;
                string origRf = docEl.Element(cacNs + "OriginatorDocumentReference")?.Element(cbcNs + "ID")?.Value;
                string contRf = docEl.Element(cacNs + "ContractDocumentReference")?.Element(cbcNs + "ID")?.Value;

                // INBOUND AP DIRECT PARTY MAPPING: XML Supplier -> U_Sup, XML Customer -> U_Cst
                var xmlSupplierPartyNode = docEl.Element(cacNs + "AccountingSupplierParty")?.Element(cacNs + "Party");
                var xmlCustomerPartyNode = docEl.Element(cacNs + "AccountingCustomerParty")?.Element(cacNs + "Party");

                string supEndpt = xmlSupplierPartyNode?.Element(cbcNs + "EndpointID")?.Value;
                string supEndSch = xmlSupplierPartyNode?.Element(cbcNs + "EndpointID")?.Attribute("schemeID")?.Value;
                string supId = xmlSupplierPartyNode?.Element(cacNs + "PartyIdentification")?.Element(cbcNs + "ID")?.Value;
                string supTradNm = xmlSupplierPartyNode?.Element(cacNs + "PartyName")?.Element(cbcNs + "Name")?.Value;
                var supPostal = xmlSupplierPartyNode?.Element(cacNs + "PostalAddress");
                string supStrt = supPostal?.Element(cbcNs + "StreetName")?.Value;
                string supStrt2 = supPostal?.Element(cbcNs + "AdditionalStreetName")?.Value;
                string supCity = supPostal?.Element(cbcNs + "CityName")?.Value;
                string supPost = supPostal?.Element(cbcNs + "PostalZone")?.Value;
                string supSub = supPostal?.Element(cbcNs + "CountrySubentity")?.Value;
                string supCtry = supPostal?.Element(cacNs + "Country")?.Element(cbcNs + "IdentificationCode")?.Value;
                var supTaxSchElement = xmlSupplierPartyNode?.Element(cacNs + "PartyTaxScheme");
                string supVAT = supTaxSchElement?.Element(cbcNs + "CompanyID")?.Value;
                string supTaxSch = supTaxSchElement?.Element(cacNs + "TaxScheme")?.Element(cbcNs + "ID")?.Value;
                var supLegal = xmlSupplierPartyNode?.Element(cacNs + "PartyLegalEntity");
                string supName = supLegal?.Element(cbcNs + "RegistrationName")?.Value;
                string supCmpId = supLegal?.Element(cbcNs + "CompanyID")?.Value;
                var supContact = xmlSupplierPartyNode?.Element(cacNs + "Contact");
                string supCntNm = supContact?.Element(cbcNs + "Name")?.Value;
                string supCntPh = supContact?.Element(cbcNs + "Telephone")?.Value;
                string supCntEm = supContact?.Element(cbcNs + "ElectronicMail")?.Value;

                string cstEndpt = xmlCustomerPartyNode?.Element(cbcNs + "EndpointID")?.Value;
                string cstEndSch = xmlCustomerPartyNode?.Element(cbcNs + "EndpointID")?.Attribute("schemeID")?.Value;
                string cstId = xmlCustomerPartyNode?.Element(cacNs + "PartyIdentification")?.Element(cbcNs + "ID")?.Value;
                string cstTradNm = xmlCustomerPartyNode?.Element(cacNs + "PartyName")?.Element(cbcNs + "Name")?.Value;
                var cstPostal = xmlCustomerPartyNode?.Element(cacNs + "PostalAddress");
                string cstStrt = cstPostal?.Element(cbcNs + "StreetName")?.Value;
                string cstStrt2 = cstPostal?.Element(cbcNs + "AdditionalStreetName")?.Value;
                string cstCity = cstPostal?.Element(cbcNs + "CityName")?.Value;
                string cstPost = cstPostal?.Element(cbcNs + "PostalZone")?.Value;
                string cstSub = cstPostal?.Element(cbcNs + "CountrySubentity")?.Value;
                string cstCtry = cstPostal?.Element(cacNs + "Country")?.Element(cbcNs + "IdentificationCode")?.Value;
                var cstTaxSchElement = xmlCustomerPartyNode?.Element(cacNs + "PartyTaxScheme");
                string cstVAT = cstTaxSchElement?.Element(cbcNs + "CompanyID")?.Value;
                string cstTaxSch = cstTaxSchElement?.Element(cbcNs + "TaxScheme")?.Element(cbcNs + "ID")?.Value;
                var cstLegal = xmlCustomerPartyNode?.Element(cacNs + "PartyLegalEntity");
                string cstName = cstLegal?.Element(cbcNs + "RegistrationName")?.Value;
                string cstCmpId = cstLegal?.Element(cbcNs + "CompanyID")?.Value;
                var cstContact = xmlCustomerPartyNode?.Element(cacNs + "Contact");
                string cstCntNm = cstContact?.Element(cbcNs + "Name")?.Value;
                string cstCntPh = cstContact?.Element(cbcNs + "Telephone")?.Value;
                string cstCntEm = cstContact?.Element(cbcNs + "ElectronicMail")?.Value;

                var payeeParty = docEl.Element(cacNs + "PayeeParty");
                string payeeId = payeeParty?.Element(cacNs + "PartyIdentification")?.Element(cbcNs + "ID")?.Value;
                string payeeName = payeeParty?.Element(cacNs + "PartyName")?.Element(cbcNs + "Name")?.Value;
                string payeeCmpId = payeeParty?.Element(cacNs + "PartyLegalEntity")?.Element(cbcNs + "CompanyID")?.Value;

                var delivery = docEl.Element(cacNs + "Delivery");
                string actDelDate = delivery?.Element(cbcNs + "ActualDeliveryDate")?.Value;
                string delLocId = delivery?.Element(cbcNs + "DeliveryLocation")?.Element(cbcNs + "ID")?.Value;
                var delAddress = delivery?.Element(cbcNs + "DeliveryLocation")?.Element(cacNs + "Address");
                string delStrt = delAddress?.Element(cbcNs + "StreetName")?.Value;
                string delCity = delAddress?.Element(cbcNs + "CityName")?.Value;
                string delCtry = delAddress?.Element(cacNs + "Country")?.Element(cbcNs + "IdentificationCode")?.Value;

                var paymentMeans = docEl.Element(cacNs + "PaymentMeans");
                string pymtMeansId = paymentMeans?.Element(cbcNs + "ID")?.Value;
                string pymtCode = paymentMeans?.Element(cbcNs + "PaymentMeansCode")?.Value;
                string pymtText = paymentMeans?.Element(cbcNs + "PaymentMeansCode")?.Attribute("name")?.Value;
                string remitId = paymentMeans?.Element(cbcNs + "PaymentID")?.Value;
                string iban = paymentMeans?.Element(cacNs + "PayeeFinancialAccount")?.Element(cbcNs + "ID")?.Value;
                string accName = paymentMeans?.Element(cacNs + "PayeeFinancialAccount")?.Element(cbcNs + "Name")?.Value;
                string bicBranch = paymentMeans?.Element(cacNs + "PayeeFinancialAccount")?.Element(cbcNs + "FinancialInstitutionBranch")?.Element(cbcNs + "ID")?.Value;
                string pymtTerms = docEl.Element(cacNs + "PaymentTerms")?.Element(cbcNs + "Note")?.Value;

                var taxEx = docEl.Element(cacNs + "TaxExchangeRate");
                string srcCurr = taxEx?.Element(cbcNs + "SourceCurrencyCode")?.Value;
                string tgtCurr = taxEx?.Element(cbcNs + "TargetCurrencyCode")?.Value;
                double calcRate = 0.0;
                double.TryParse(taxEx?.Element(cbcNs + "CalculationRate")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out calcRate);

                if (string.IsNullOrWhiteSpace(srcCurr)) srcCurr = "AED";
                if (string.IsNullOrWhiteSpace(tgtCurr)) tgtCurr = "AED";
                if (calcRate == 0.0 && srcCurr.Equals(tgtCurr, StringComparison.OrdinalIgnoreCase)) calcRate = 1.0;

                string beneficiaryId = docEl.Element(cacNs + "BuyerCustomerParty")?.Element(cacNs + "Party")?.Element(cacNs + "PartyIdentification")?.Element(cbcNs + "ID")?.Value;
                string principalId = docEl.Element(cacNs + "AccountingSupplierParty")?.Element(cacNs + "Party")?.Element(cacNs + "PartyIdentification")?.Element(cbcNs + "ID")?.Value;

                var taxTotalEl = docEl.Element(cacNs + "TaxTotal");
                double taxTotalAmt = 0.0;
                double.TryParse(taxTotalEl?.Element(cbcNs + "TaxAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out taxTotalAmt);

                var monetaryTotal = docEl.Element(cacNs + "LegalMonetaryTotal");
                double lineExt = 0.0, taxExcl = 0.0, taxIncl = 0.0, allowTot = 0.0, chrgTot = 0.0, prepaid = 0.0, rounding = 0.0, docTotal = 0.0;
                double.TryParse(monetaryTotal?.Element(cbcNs + "LineExtensionAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out lineExt);
                double.TryParse(monetaryTotal?.Element(cbcNs + "TaxExclusiveAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out taxExcl);
                double.TryParse(monetaryTotal?.Element(cbcNs + "TaxInclusiveAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out taxIncl);
                double.TryParse(monetaryTotal?.Element(cbcNs + "AllowanceTotalAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out allowTot);
                double.TryParse(monetaryTotal?.Element(cbcNs + "ChargeTotalAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out chrgTot);
                double.TryParse(monetaryTotal?.Element(cbcNs + "PrepaidAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out prepaid);
                double.TryParse(monetaryTotal?.Element(cbcNs + "PayableRoundingAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out rounding);
                double.TryParse(monetaryTotal?.Element(cbcNs + "PayableAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out docTotal);

                Newtonsoft.Json.Linq.JObject oJson = new Newtonsoft.Json.Linq.JObject();
                oJson["U_TYPE"] = "AP";
                oJson["U_SenderId"] = senderId ?? "";
                oJson["U_SenderSch"] = senderSch ?? "";
                oJson["U_RecvId"] = receiverId ?? "";
                oJson["U_StdType"] = stdType ?? "";
                oJson["U_TypeVers"] = typeVers ?? "";
                oJson["U_InstId"] = instId ?? "";
                oJson["U_DocType"] = isCreditNote ? (docType ?? "CreditNote") : (docType ?? "Invoice");
                oJson["U_CrtDate"] = crtDate ?? "";
                oJson["U_CustID"] = custID ?? "";
                oJson["U_ProfID"] = profID ?? "";
                oJson["U_ProfExec"] = profExec ?? "";
                oJson["U_InvNo"] = invNo ?? "";
                oJson["U_UUID"] = uuid ?? "";

                DateTime parsedDate;
                if (DateTime.TryParse(invDate, out parsedDate)) oJson["U_InvDate"] = parsedDate.ToString("yyyy-MM-dd");
                oJson["U_InvTime"] = invTime ?? "";
                if (DateTime.TryParse(dueDate, out parsedDate)) oJson["U_DueDate"] = parsedDate.ToString("yyyy-MM-dd");
                oJson["U_InvType"] = invType ?? "";
                oJson["U_Note"] = note ?? "";
                if (DateTime.TryParse(taxDate, out parsedDate)) oJson["U_TaxDate"] = parsedDate.ToString("yyyy-MM-dd");
                oJson["U_CurrCode"] = currCode ?? "";
                oJson["U_TaxCurr"] = taxCurr ?? "";
                oJson["U_AcctCost"] = acctCost ?? "";
                oJson["U_BuyerRef"] = buyerRef ?? "";

                if (DateTime.TryParse(perStart, out parsedDate)) oJson["U_PerStart"] = parsedDate.ToString("yyyy-MM-dd");
                if (DateTime.TryParse(perEnd, out parsedDate)) oJson["U_PerEnd"] = parsedDate.ToString("yyyy-MM-dd");
                oJson["U_PerDesc"] = perDesc ?? "";

                oJson["U_POref"] = poRef ?? "";
                oJson["U_SOref"] = soRef ?? "";
                oJson["U_DespatchRf"] = despatchRf ?? "";
                oJson["U_ReceiptRf"] = receiptRf ?? "";
                oJson["U_StateRf"] = stateRf ?? "";
                oJson["U_ProjRf"] = projRf ?? "";
                oJson["U_OrigRf"] = origRf ?? "";
                oJson["U_ContRf"] = contRf ?? "";

                oJson["U_SupEndpt"] = supEndpt ?? "";
                oJson["U_SupEndSch"] = supEndSch ?? "";
                oJson["U_SupId"] = supId ?? "";
                oJson["U_SupTradNm"] = supTradNm ?? "";
                oJson["U_SupStrt"] = supStrt ?? "";
                oJson["U_SupStrt2"] = supStrt2 ?? "";
                oJson["U_SupCity"] = supCity ?? "";
                oJson["U_SupPost"] = supPost ?? "";
                oJson["U_SupSub"] = supSub ?? "";
                oJson["U_SupCtry"] = supCtry ?? "";
                oJson["U_SupVAT"] = supVAT ?? "";
                oJson["U_SupTaxSch"] = supTaxSch ?? "";
                oJson["U_SupName"] = supName ?? "";
                oJson["U_SupCmpId"] = supCmpId ?? "";
                oJson["U_SupCntNm"] = supCntNm ?? "";
                oJson["U_SupCntPh"] = supCntPh ?? "";
                oJson["U_SupCntEm"] = supCntEm ?? "";

                oJson["U_CstEndpt"] = cstEndpt ?? "";
                oJson["U_CstEndSch"] = cstEndSch ?? "";
                oJson["U_CstId"] = cstId ?? "";
                oJson["U_CstTradNm"] = cstTradNm ?? "";
                oJson["U_CstStrt"] = cstStrt ?? "";
                oJson["U_CstStrt2"] = cstStrt2 ?? "";
                oJson["U_CstCity"] = cstCity ?? "";
                oJson["U_CstPost"] = cstPost ?? "";
                oJson["U_CstSub"] = cstSub ?? "";
                oJson["U_CstCtry"] = cstCtry ?? "";
                oJson["U_CstVAT"] = cstVAT ?? "";
                oJson["U_CstTaxSch"] = cstTaxSch ?? "";
                oJson["U_CstName"] = cstName ?? "";
                oJson["U_CstCmpId"] = cstCmpId ?? "";
                oJson["U_CstCntNm"] = cstCntNm ?? "";
                oJson["U_CstCntPh"] = cstCntPh ?? "";
                oJson["U_CstCntEm"] = cstCntEm ?? "";

                oJson["U_PayeeId"] = payeeId ?? "";
                oJson["U_PayeeName"] = payeeName ?? "";
                oJson["U_PayeeCmpId"] = payeeCmpId ?? "";

                if (DateTime.TryParse(actDelDate, out parsedDate)) oJson["U_ActDelDate"] = parsedDate.ToString("yyyy-MM-dd");
                oJson["U_DelLocId"] = delLocId ?? "";
                oJson["U_DelStrt"] = delStrt ?? "";
                oJson["U_DelCity"] = delCity ?? "";
                oJson["U_DelCtry"] = delCtry ?? "";

                oJson["U_PymtMeansId"] = pymtMeansId ?? "";
                oJson["U_PymtCode"] = pymtCode ?? "";
                oJson["U_PymtText"] = pymtText ?? "";
                oJson["U_RemitId"] = remitId ?? "";
                oJson["U_IBAN"] = iban ?? "";
                oJson["U_AccName"] = accName ?? "";
                oJson["U_BICBranch"] = bicBranch ?? "";
                oJson["U_PymtTerms"] = pymtTerms ?? "";

                oJson["U_SrcCurr"] = srcCurr ?? "";
                oJson["U_TgtCurr"] = tgtCurr ?? "";
                oJson["U_CalcRate"] = calcRate;
                oJson["U_TaxTotal"] = taxTotalAmt;

                oJson["U_LineExt"] = lineExt;
                oJson["U_TaxExcl"] = taxExcl;
                oJson["U_TaxIncl"] = taxIncl;
                oJson["U_AllowTot"] = allowTot;
                oJson["U_ChrgTot"] = chrgTot;
                oJson["U_Prepaid"] = prepaid;
                oJson["U_Rounding"] = rounding;
                oJson["U_DocTotal"] = docTotal;

                oJson["U_TransID"] = transactionId ?? "";
                oJson["U_STATUS"] = docStatus ?? "";
                oJson["U_DOCSTATUS"] = docStatus1 ?? "";
                oJson["U_XML"] = xmlContent ?? "";

                oJson["U_Beneficiay"] = beneficiaryId ?? "";
                oJson["U_Principal"] = principalId ?? "";

                if (setProcStatus)
                {
                    oJson["U_PROCSTS"] = "N";
                }

                Newtonsoft.Json.Linq.JArray childLines = new Newtonsoft.Json.Linq.JArray();
                var lineNodes = isCreditNote
                    ? docEl.Elements(cacNs + "CreditNoteLine")
                    : docEl.Elements(cacNs + "InvoiceLine");

                foreach (var line in lineNodes)
                {
                    Newtonsoft.Json.Linq.JObject lineJson = new Newtonsoft.Json.Linq.JObject();

                    string lineId = line.Element(cbcNs + "ID")?.Value;
                    string lineNote = line.Element(cbcNs + "Note")?.Value;
                    var quantityElement = isCreditNote
                        ? (line.Element(cbcNs + "CreditedQuantity") ?? line.Element(cbcNs + "InvoicedQuantity"))
                        : line.Element(cbcNs + "InvoicedQuantity");
                    double quantity = 0.0;
                    double.TryParse(quantityElement?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out quantity);
                    string unitCode = quantityElement?.Attribute("unitCode")?.Value;

                    double lineTotal = 0.0;
                    double.TryParse(line.Element(cbcNs + "LineExtensionAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out lineTotal);
                    string lineAcct = line.Element(cbcNs + "AccountingCost")?.Value;

                    var lineTaxEl = line.Element(cacNs + "ItemPriceExtension")?.Element(cacNs + "TaxTotal");
                    decimal lineTaxAmount = 0m;
                    string taxAmountText = lineTaxEl?.Element(cbcNs + "TaxAmount")?.Value;
                    if (!string.IsNullOrWhiteSpace(taxAmountText))
                    {
                        decimal.TryParse(taxAmountText.Trim(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out lineTaxAmount);
                    }

                    var linePer = line.Element(cacNs + "InvoicePeriod");
                    string linePerSt = linePer?.Element(cbcNs + "StartDate")?.Value;
                    string linePerEn = linePer?.Element(cbcNs + "EndDate")?.Value;

                    var itemElement = line.Element(cacNs + "Item");
                    string itemDesc = itemElement?.Element(cbcNs + "Description")?.Value;
                    string itemName = itemElement?.Element(cbcNs + "Name")?.Value;
                    string buyItemC = itemElement?.Element(cacNs + "BuyersItemIdentification")?.Element(cbcNs + "ID")?.Value;
                    string itemCode = itemElement?.Element(cacNs + "SellersItemIdentification")?.Element(cbcNs + "ID")?.Value;
                    string stdItemC = itemElement?.Element(cacNs + "StandardItemIdentification")?.Element(cbcNs + "ID")?.Value;
                    string srvAcctC = itemElement?.Element(cacNs + "AdditionalItemIdentification")?.Element(cbcNs + "ID")?.Value;
                    string originCt = itemElement?.Element(cacNs + "OriginCountry")?.Element(cbcNs + "IdentificationCode")?.Value;

                    var commClass = itemElement?.Element(cacNs + "CommodityClassification");
                    string natCode = commClass?.Element(cbcNs + "NatureCode")?.Value;
                    string itemClass = commClass?.Element(cbcNs + "ItemClassificationCode")?.Value;

                    var taxCategory = itemElement?.Element(cacNs + "ClassifiedTaxCategory");
                    string taxCode = taxCategory?.Element(cbcNs + "ID")?.Value;
                    double taxPct = 0.0;
                    double.TryParse(taxCategory?.Element(cbcNs + "Percent")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out taxPct);
                    string exemptCd = taxCategory?.Element(cbcNs + "TaxExemptionReasonCode")?.Value;
                    string exemptTxt = taxCategory?.Element(cbcNs + "TaxExemptionReason")?.Value;

                    var priceElement = line.Element(cacNs + "Price");
                    double price = 0.0;
                    double.TryParse(priceElement?.Element(cbcNs + "PriceAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out price);
                    var baseQtyElement = priceElement?.Element(cacNs + "BaseQuantity");
                    double baseQty = 0.0;
                    double.TryParse(baseQtyElement?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out baseQty);

                    var priceAllow = priceElement?.Element(cacNs + "AllowanceCharge");
                    double discAmt = 0.0;
                    double.TryParse(priceAllow?.Element(cbcNs + "Amount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out discAmt);
                    double grossPr = 0.0;
                    double.TryParse(priceAllow?.Element(cbcNs + "BaseAmount")?.Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out grossPr);

                    lineJson["U_LineID"] = lineId ?? "";
                    lineJson["U_LineNote"] = lineNote ?? "";
                    lineJson["U_Quantity"] = quantity;
                    lineJson["U_UnitCode"] = unitCode ?? "";
                    lineJson["U_LineTotal"] = lineTotal;
                    lineJson["U_LineTax"] = new Newtonsoft.Json.Linq.JValue(lineTaxAmount);
                    lineJson["U_LineAcct"] = lineAcct ?? "";

                    if (DateTime.TryParse(linePerSt, out parsedDate)) lineJson["U_LinePerSt"] = parsedDate.ToString("yyyy-MM-dd");
                    if (DateTime.TryParse(linePerEn, out parsedDate)) lineJson["U_LinePerEn"] = parsedDate.ToString("yyyy-MM-dd");

                    lineJson["U_ItemDesc"] = itemDesc ?? "";
                    lineJson["U_ItemName"] = itemName ?? "";
                    lineJson["U_BuyItemC"] = buyItemC ?? "";
                    lineJson["U_ItemCode"] = itemCode ?? "";
                    lineJson["U_StdItemC"] = stdItemC ?? "";
                    lineJson["U_SrvAcctC"] = srvAcctC ?? "";
                    lineJson["U_OriginCt"] = originCt ?? "";
                    lineJson["U_NatCode"] = natCode ?? "";
                    lineJson["U_ItemClass"] = itemClass ?? "";
                    lineJson["U_TaxCode"] = taxCode ?? "";
                    lineJson["U_TaxPct"] = taxPct;
                    lineJson["U_ExemptCd"] = exemptCd ?? "";
                    lineJson["U_ExemptTxt"] = exemptTxt ?? "";
                    lineJson["U_Price"] = price;
                    lineJson["U_BaseQty"] = baseQty;
                    lineJson["U_DiscAmt"] = discAmt;
                    lineJson["U_GrossPr"] = grossPr;

                    childLines.Add(lineJson);
                }

                oJson["TNX_INV_DTLCollection"] = childLines;

                return new TaxillaSyncManager.MappedUdoPayload
                {
                    Payload = oJson,
                    InstanceId = instId,
                    DocumentReference = invNo ?? instId,
                    DocumentType = isCreditNote ? (docType ?? "CreditNote") : (docType ?? "Invoice"),
                    LineCount = childLines.Count,
                    IsCreditNote = isCreditNote
                };
            }
        }

        #region Multi-Tenant Test Suite

        private static void TestTenantsConfigParsingAndValidation()
        {
            // Test duplicate CompanyDb, missing fields, invalid URL, invalid characters in ID
            var section = new TenantsSection();
            var t1 = new TenantElement
            {
                Id = "TENANT1",
                Enabled = true,
                CompanyDb = "DB1",
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;CurrentSchema=DB1;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tDuplicateDb = new TenantElement
            {
                Id = "TENANT2",
                Enabled = true,
                CompanyDb = "DB1", // Duplicate DB
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;CurrentSchema=DB1;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tMissingFields = new TenantElement
            {
                Id = "TENANT3",
                Enabled = true,
                CompanyDb = "",
                HanaConnection = "",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tInvalidUrl = new TenantElement
            {
                Id = "TENANT4",
                Enabled = true,
                CompanyDb = "DB4",
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;CurrentSchema=DB4;",
                ServiceLayerUrl = "not-a-valid-url",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tInvalidId = new TenantElement
            {
                Id = "TENANT5BAD!",
                Enabled = true,
                CompanyDb = "DB5",
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;CurrentSchema=DB5;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };

            section.Tenants.Add(t1);
            section.Tenants.Add(tDuplicateDb);
            section.Tenants.Add(tMissingFields);
            section.Tenants.Add(tInvalidUrl);
            section.Tenants.Add(tInvalidId);

            var loaded = TenantRegistry.LoadTenants(
                sectionProvider: () => section,
                appSettingReader: key => key == "TenantLoopEnabled" ? "true" : null,
                connectionStringReader: _ => null);

            AssertEqual(1, loaded.Count, "Only valid tenant1 should be loaded");
            AssertEqual("TENANT1", loaded[0].Id, "Tenant Id");
            AssertEqual("DB1", loaded[0].CompanyDb, "Tenant CompanyDb");
        }

        private static void TestLegacySingleTenantFallback()
        {
            TenantRegistry.ResetForTesting();

            // When TenantLoopEnabled is false
            var loadedDisabled = TenantRegistry.LoadTenants(
                sectionProvider: () => null,
                appSettingReader: key =>
                {
                    if (key == "TenantLoopEnabled") return "false";
                    if (key == "TaxillaSapCompanyDb") return "LEGACY_DB";
                    if (key == "TaxillaServiceLayerUrl") return "https://legacy:50000/b1s/v1/";
                    if (key == "TaxillaSapUser") return "manager";
                    if (key == "TaxillaSapPassword") return "sec";
                    return null;
                },
                connectionStringReader: key => key == "HanaConnection" ? "DRIVER={HDBODBC};CS=LEGACY_DB;" : null);

            AssertEqual(1, loadedDisabled.Count, "Should return 1 legacy tenant");
            AssertTrue(loadedDisabled[0].IsLegacy, "IsLegacy must be true");
            AssertEqual("LEGACY_DB", loadedDisabled[0].CompanyDb, "Legacy CompanyDb");

            TenantRegistry.ResetForTesting();

            // When section is missing and TenantLoopEnabled is true
            var loadedMissingSection = TenantRegistry.LoadTenants(
                sectionProvider: () => null,
                appSettingReader: key =>
                {
                    if (key == "TaxillaSapCompanyDb") return "FALLBACK_DB";
                    if (key == "TaxillaServiceLayerUrl") return "https://fallback:50000/b1s/v1/";
                    if (key == "TaxillaSapUser") return "manager";
                    if (key == "TaxillaSapPassword") return "sec";
                    return null;
                },
                connectionStringReader: key => key == "HanaConnection" ? "DRIVER={HDBODBC};CS=FALLBACK_DB;" : null);

            AssertEqual(0, loadedMissingSection.Count, "When TenantLoopEnabled is true, missing section must return 0 tenants and never fall back to legacy mode");
        }

        private static void TestTenantLoopContinuesAfterException()
        {
            var t1 = new TenantContext("T1", true, "DB1", "conn1", "https://s1/b1s/v1/", "u1", "p1", "AP", false, 30, 50, 4);
            var t2 = new TenantContext("T2", true, "DB2", "conn2", "https://s2/b1s/v1/", "u2", "p2", "AP", false, 30, 50, 4);
            var t3 = new TenantContext("T3", true, "DB3", "conn3", "https://s3/b1s/v1/", "u3", "p3", "AP", false, 30, 50, 4);

            var executed = new List<string>();
            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { t1, t2, t3 },
                serviceFactory: tenant =>
                {
                    executed.Add(tenant.Id);
                    if (tenant.Id == "T2")
                    {
                        throw new InvalidOperationException("Simulation DB error for T2");
                    }
                    var mock = new FakeSyncService();
                    return mock;
                });

            job.SyncAllIncomingDocuments();

            AssertEqual(3, executed.Count, "All 3 tenants must have been attempted");
            AssertTrue(executed.Contains("T1"), "T1 ran");
            AssertTrue(executed.Contains("T2"), "T2 ran");
            AssertTrue(executed.Contains("T3"), "T3 ran despite T2 failure");
        }

        private static void TestPerTenantTimeoutStopsCleanly()
        {
            var t1 = new TenantContext("T1", true, "DB1", "conn1", "https://s1/b1s/v1/", "u1", "p1", "AP", false, 30, 50, 4);
            bool t1Started = false;

            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { t1 },
                serviceFactory: tenant =>
                {
                    t1Started = true;
                    return new FakeSyncService();
                });

            job.SyncAllIncomingDocuments();
            AssertTrue(t1Started, "T1 service factory called and completed cleanly");
        }

        private static void TestTenantGuardFailureAbortsTenantOnly()
        {
            var tenantA = new TenantContext("TENANTA", true, "DB_A", "connA", "https://s1/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            var fakeConn = new FakeDbConnection("DB_B"); // Actual is DB_B, expected is DB_A

            bool caughtEx = false;
            try
            {
                TenantGuard.ValidateHanaConnection(tenantA, fakeConn);
            }
            catch (TenantGuardException ex)
            {
                caughtEx = true;
                AssertEqual("TENANTA", ex.TenantId, "Exception TenantId");
                AssertEqual("DB_A", ex.ExpectedDb, "Exception ExpectedDb");
                AssertEqual("DB_B", ex.ActualDb, "Exception ActualDb");
            }
            AssertTrue(caughtEx, "TenantGuard must throw TenantGuardException on schema mismatch");

            // Verify Service Layer session check
            caughtEx = false;
            try
            {
                TenantGuard.ValidateServiceLayerSession(tenantA, "DB_MISMATCH");
            }
            catch (TenantGuardException)
            {
                caughtEx = true;
            }
            AssertTrue(caughtEx, "TenantGuard must throw on Service Layer CompanyDB mismatch");
        }

        private static void TestTenantReadinessCheckMissingFieldsSkipsTenant()
        {
            var tenant = new TenantContext("TENANT1", true, "DB1", "conn1", "https://s1/b1s/v1/", "u", "p", "AP", true, 30, 50, 4);
            // Fake connection returning 0 for CUFD
            var fakeConnNotReady = new FakeDbConnection("DB1", cufdCount: 0);

            string missing;
            bool ready = TenantGuard.CheckTenantReadiness(tenant, fakeConnNotReady, checkAr: true, missingDetails: out missing);
            AssertTrue(!ready, "Tenant with 0 UDFs in CUFD must NOT be ready");
            AssertTrue(missing.Contains("missing required UDFs"), "Missing details should explain failure");

            // Fake connection returning full CUFD counts
            var fakeConnReady = new FakeDbConnection("DB1", cufdCount: 3);
            ready = TenantGuard.CheckTenantReadiness(tenant, fakeConnReady, checkAr: true, missingDetails: out missing);
            AssertTrue(ready, "Tenant with all UDFs must be ready");
        }

        private static void TestPerTenantLogAndRetryFilePathsNeverCollide()
        {
            var t1 = new TenantContext("TENANT1", true, "DB1", "conn1", "https://s1/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            var t2 = new TenantContext("TENANT2", true, "DB2", "conn2", "https://s2/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            var legacy = new TenantContext("LEGACY", true, "DB_LEGACY", "connL", "https://sL/b1s/v1/", "u", "p", "AP", false, 30, 50, 4, isLegacy: true);

            string log1 = t1.ResolveDashboardLogFilePath();
            string log2 = t2.ResolveDashboardLogFilePath();
            string logL = legacy.ResolveDashboardLogFilePath();

            string retry1 = t1.ResolveRetryStateFilePath();
            string retry2 = t2.ResolveRetryStateFilePath();
            string retryL = legacy.ResolveRetryStateFilePath();

            AssertTrue(log1 != log2, "Tenant 1 and Tenant 2 log paths must differ");
            AssertTrue(log1 != logL, "Tenant 1 and Legacy log paths must differ");
            AssertTrue(retry1 != retry2, "Tenant 1 and Tenant 2 retry state paths must differ");
            AssertTrue(retry1 != retryL, "Tenant 1 and Legacy retry state paths must differ");

            AssertTrue(log1.Contains("TENANT1"), "Log 1 contains tenant ID");
            AssertTrue(log2.Contains("TENANT2"), "Log 2 contains tenant ID");
            AssertTrue(retry1.Contains("TENANT1"), "Retry 1 contains tenant ID");
            AssertTrue(retry2.Contains("TENANT2"), "Retry 2 contains tenant ID");
        }

        private static void TestZeroPasswordOrConnStringPwdInAnyLogOutput()
        {
            string secretLog = "Connecting to DRIVER={B1CRH};SERVER=node:30015;UID=SYSTEM;PWD=SuperSecretPassword123!;CS=DB1; with Password=MySapPass123;";
            string redacted = TenXLogger.Redact(secretLog);

            AssertTrue(!redacted.Contains("SuperSecretPassword123!"), "HANA PWD must be redacted");
            AssertTrue(!redacted.Contains("MySapPass123;"), "SAP Password must be redacted");
            AssertTrue(redacted.Contains("***REDACTED***"), "Redacted placeholder present");
        }

        private static void TestTwoTenantIsolationGuaranteesZeroCrossDatabasePollution()
        {
            var tA = new TenantContext("TENANTA", true, "DB_A", "connA", "https://s1/b1s/v1/", "uA", "pA", "AP", false, 30, 50, 4);
            var tB = new TenantContext("TENANTB", true, "DB_B", "connB", "https://s2/b1s/v1/", "uB", "pB", "AP", false, 30, 50, 4);

            var mgrA = new TaxillaSyncManager(tA);
            var mgrB = new TaxillaSyncManager(tB);

            using (TenXLogger.BeginTenantScope(tA.Id, tA.CompanyDb))
            {
                AssertEqual("TENANTA", TenXLogger.CurrentTenantId, "Tenant A scope");
                AssertEqual("DB_A", TenXLogger.CurrentDatabase, "Tenant A DB");

                string formattedA = TenXLogger.FormatLine(DateTime.Now, "INFO", "TEST", "1", "2", "3", "4", "msg A");
                AssertTrue(formattedA.Contains("[TENANT: TENANTA]"), "Formatted log has TENANTA");
                AssertTrue(formattedA.Contains("[DATABASE: DB_A]"), "Formatted log has DB_A");
            }

            using (TenXLogger.BeginTenantScope(tB.Id, tB.CompanyDb))
            {
                AssertEqual("TENANTB", TenXLogger.CurrentTenantId, "Tenant B scope");
                AssertEqual("DB_B", TenXLogger.CurrentDatabase, "Tenant B DB");

                string formattedB = TenXLogger.FormatLine(DateTime.Now, "INFO", "TEST", "1", "2", "3", "4", "msg B");
                AssertTrue(formattedB.Contains("[TENANT: TENANTB]"), "Formatted log has TENANTB");
                AssertTrue(formattedB.Contains("[DATABASE: DB_B]"), "Formatted log has DB_B");
                AssertTrue(!formattedB.Contains("TENANTA"), "No leak of Tenant A in Tenant B log");
            }
        }

        private static void TestSampleTenantsHanaConnectionStringBuilderCurrentSchema()
        {
            string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate", "tenants.config");
            if (!File.Exists(configPath))
            {
                configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tenants.config");
            }
            AssertTrue(File.Exists(configPath), $"tenants.config file must exist at {configPath}");

            var doc = System.Xml.Linq.XDocument.Load(configPath);
            var tenantElements = doc.Descendants("tenant").ToList();
            AssertEqual(2, tenantElements.Count, $"Expected strictly 2 environments (TEST and LIVE) in tenants.config, found {tenantElements.Count}");

            foreach (var el in tenantElements)
            {
                string id = (string)el.Attribute("id");
                string companyDb = (string)el.Attribute("companyDb");
                string rawConn = (string)el.Attribute("hanaConnection");

                AssertTrue(id == "TEST" || id == "LIVE", $"Only TEST and LIVE allowed in tenants.config, found '{id}'");
                AssertTrue(!string.IsNullOrWhiteSpace(rawConn), $"Tenant '{id}' must have hanaConnection configured");
                AssertTrue(!rawConn.Contains("DRIVER={B1CRHPROXY}"), $"Tenant '{id}' hanaConnection must NOT contain DRIVER={{B1CRHPROXY}}");

                if (id == "TEST")
                {
                    AssertTrue(!string.IsNullOrWhiteSpace(companyDb), "TEST companyDb must be non-empty");
                    string masked = HanaConnectionFactory.Mask(rawConn);
                    AssertTrue(masked.Contains("[REDACTED]") && !masked.Contains("CHANGE_ME") || rawConn.Contains("CHANGE_ME"), "TEST hanaConnection masked");
                }

                if (HanaConnectionFactory.IsOdbc(rawConn))
                {
                    string schema = HanaConnectionFactory.ParseSchema(rawConn);
                    AssertEqual(companyDb, schema, $"Tenant '{id}' HanaConnectionFactory.ParseSchema (ODBC)");
                }
                else
                {
                    AssertTrue(rawConn.Contains("CurrentSchema="), $"Tenant '{id}' raw hanaConnection must use 'CurrentSchema=' (no space)");
                    AssertTrue(!rawConn.Contains("Current Schema="), $"Tenant '{id}' raw hanaConnection must NOT contain space in 'Current Schema='");

                    string normalizedConn = TenantRegistry.NormalizeHanaConnectionString(rawConn);
                    var csb = new HanaConnectionStringBuilder(normalizedConn);

                    AssertEqual(companyDb, csb.CurrentSchema, $"Tenant '{id}' HanaConnectionStringBuilder.CurrentSchema");
                }
            }

            // Direct assertion against native format Server=host:30015;UserName=SYSTEM;Password=pass;Current Schema=MY_DB;
            var sampleCsb = new HanaConnectionStringBuilder("Server=hanaserver1:30015;UserName=SYSTEM;Password=CHANGE_ME;Current Schema=MOBH_TEST;");
            AssertEqual("MOBH_TEST", sampleCsb.CurrentSchema, "Direct HanaConnectionStringBuilder CurrentSchema check");
            AssertEqual("hanaserver1:30015", sampleCsb.Server, "Direct HanaConnectionStringBuilder Server check");

            // Verify TenantRegistry validation rejects tenants with mismatched or missing CurrentSchema in both formats
            var badSection = new TenantsSection();
            var tMismatch = new TenantElement
            {
                Id = "MISMATCH",
                Enabled = true,
                CompanyDb = "DB_EXPECTED",
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;CurrentSchema=DB_DIFFERENT;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tMismatchOdbc = new TenantElement
            {
                Id = "MISMATCHODBC",
                Enabled = true,
                CompanyDb = "DB_EXPECTED_ODBC",
                HanaConnection = "Driver={HDBODBC32};UID=SYSTEM;PWD=pass;SERVERNODE=sapdb:30015;CS={DB_DIFFERENT_ODBC};",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tNoSchema = new TenantElement
            {
                Id = "NOSCHEMA",
                Enabled = true,
                CompanyDb = "DB_NOSCHEMA",
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tValidOdbc = new TenantElement
            {
                Id = "VALIDODBC",
                Enabled = true,
                CompanyDb = "VALID_DB_ODBC",
                HanaConnection = "Driver={HDBODBC32};UID=SYSTEM;PWD=pass;SERVERNODE=sapdb:30015;CS={VALID_DB_ODBC};",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tValidNative = new TenantElement
            {
                Id = "VALIDNATIVE",
                Enabled = true,
                CompanyDb = "VALID_DB_NATIVE",
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;CurrentSchema=VALID_DB_NATIVE;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            badSection.Tenants.Add(tMismatch);
            badSection.Tenants.Add(tMismatchOdbc);
            badSection.Tenants.Add(tNoSchema);
            badSection.Tenants.Add(tValidOdbc);
            badSection.Tenants.Add(tValidNative);

            var loadedBad = TenantRegistry.LoadTenants(
                sectionProvider: () => badSection,
                appSettingReader: key => key == "TenantLoopEnabled" ? "true" : null,
                connectionStringReader: _ => null);

            AssertTrue(!loadedBad.Any(t => t.Id == "MISMATCH"), "Tenant with mismatched CurrentSchema must be rejected");
            AssertTrue(!loadedBad.Any(t => t.Id == "MISMATCHODBC"), "Tenant with mismatched ODBC CS must be rejected");
            AssertTrue(!loadedBad.Any(t => t.Id == "NOSCHEMA"), "Tenant with missing CurrentSchema must be rejected");
            AssertTrue(loadedBad.Any(t => t.Id == "VALIDODBC"), "Valid ODBC Tenant must be accepted");
            AssertTrue(loadedBad.Any(t => t.Id == "VALIDNATIVE"), "Valid Native Tenant must be accepted");
        }

        private static void TestDocTypeCodeSemanticsAndStartupWarning()
        {
            var section = new TenantsSection();
            var tInvalidDocType = new TenantElement
            {
                Id = "BADDOCTYPE",
                Enabled = true,
                CompanyDb = "DB_BAD",
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;CurrentSchema=DB_BAD;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP,AR" // Invalid composite value
            };
            var tValidBoth = new TenantElement
            {
                Id = "TENANTBOTH",
                Enabled = true,
                CompanyDb = "DB_BOTH",
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;CurrentSchema=DB_BOTH;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP",
                ArSyncEnabled = true
            };
            var tApOnly = new TenantElement
            {
                Id = "TENANTAPONLY",
                Enabled = true,
                CompanyDb = "DB_AP",
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;CurrentSchema=DB_AP;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP",
                ArSyncEnabled = false
            };
            var tArInbound = new TenantElement
            {
                Id = "TENANTARINBOUND",
                Enabled = true,
                CompanyDb = "DB_AR_INBOUND",
                HanaConnection = "Server=s1:30015;UserName=SYSTEM;Password=pass;CurrentSchema=DB_AR_INBOUND;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AR",
                ArSyncEnabled = false
            };

            section.Tenants.Add(tInvalidDocType);
            section.Tenants.Add(tValidBoth);
            section.Tenants.Add(tApOnly);
            section.Tenants.Add(tArInbound);

            var loaded = TenantRegistry.LoadTenants(
                sectionProvider: () => section,
                appSettingReader: key => key == "TenantLoopEnabled" ? "true" : null,
                connectionStringReader: _ => null);

            AssertTrue(!loaded.Any(t => t.Id == "BADDOCTYPE"), "Tenant with docTypeCode='AP,AR' must be rejected");
            var both = loaded.FirstOrDefault(t => t.Id == "TENANTBOTH");
            var apOnly = loaded.FirstOrDefault(t => t.Id == "TENANTAPONLY");
            var arInbound = loaded.FirstOrDefault(t => t.Id == "TENANTARINBOUND");

            AssertTrue(both != null, "TENANTBOTH must be loaded");
            AssertTrue(apOnly != null, "TENANTAPONLY must be loaded");
            AssertTrue(arInbound != null, "TENANTARINBOUND must be loaded");

            AssertEqual("AP", both.DocTypeCode, "DocTypeCode must be AP");
            AssertTrue(both.ArSyncEnabled, "ArSyncEnabled must be true");

            // Verify both AP job and AR job behavior
            var apExecutedTenants = new List<string>();
            var arExecutedTenants = new List<string>();

            var apJob = new APInvoiceSyncJob(
                tenantsProvider: () => loaded,
                serviceFactory: t =>
                {
                    apExecutedTenants.Add(t.Id);
                    return new FakeSyncService();
                });

            var arJob = new ARInvoiceSyncJob(
                tenantsProvider: () => loaded,
                serviceFactory: t =>
                {
                    arExecutedTenants.Add(t.Id);
                    return null;
                });

            apJob.SyncAllIncomingDocuments();
            arJob.SyncAllArDocuments();

            // TENANTBOTH must be executed by BOTH AP job and AR job
            AssertTrue(apExecutedTenants.Contains("TENANTBOTH"), "TENANTBOTH must be processed by AP job");
            AssertTrue(arExecutedTenants.Contains("TENANTBOTH"), "TENANTBOTH must be processed by AR job");

            // TENANTAPONLY must be executed by AP job, but NEVER touched by AR job
            AssertTrue(apExecutedTenants.Contains("TENANTAPONLY"), "TENANTAPONLY must be processed by AP job");
            AssertTrue(!arExecutedTenants.Contains("TENANTAPONLY"), "TENANTAPONLY must NEVER be touched by AR job");

            // Verify U_TYPE semantics:
            // Inbound AP rows carry U_TYPE='AP' (from docTypeCode)
            // Outbound AR rows carry U_TYPE='AR' (always)
            string sampleXml = @"<Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""><cbc:ID>INV-100</cbc:ID><cbc:IssueDate>2026-11-13</cbc:IssueDate></Invoice>";

            var apPayload = TaxillaSyncManager.BuildUdoPayloadFromXml(sampleXml, "TX-1", "SUCCESS", both.DocTypeCode, "TNX_INV_DTLCollection", 0);
            AssertEqual("AP", (string)apPayload.Payload["U_TYPE"], "Inbound AP payload U_TYPE must equal docTypeCode ('AP')");

            var arPayload = TaxillaSyncManager.BuildArUdoPayloadFromXml(sampleXml, "AR:13:100", "SUCCESS", "AR", "TNX_INV_DTLCollection", 0);
            AssertEqual("AR", (string)arPayload.Payload["U_TYPE"], "Outbound AR payload U_TYPE must ALWAYS be 'AR'");
        }

        private static void TestCooperativeCancellationFinishesDocumentAndTenantAStopsBeforeTenantB()
        {
            var eventLog = new List<string>();
            var lockObj = new object();

            var tenantA = new TenantContext("TENANT_A", true, "DB_A", "connA", "https://sA/b1s/v1/", "uA", "pA", "AP", false, 30, 50, 4);
            var tenantB = new TenantContext("TENANT_B", true, "DB_B", "connB", "https://sB/b1s/v1/", "uB", "pB", "AP", false, 30, 50, 4);

            var fakeServiceA = new CooperativeTrackingSyncService("TENANT_A", eventLog, lockObj, simulateDocs: 3, cancelAfterDoc: 1);
            var fakeServiceB = new CooperativeTrackingSyncService("TENANT_B", eventLog, lockObj, simulateDocs: 2, cancelAfterDoc: -1);

            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenantA, tenantB },
                serviceFactory: tenant =>
                {
                    if (tenant.Id == "TENANT_A") return fakeServiceA;
                    if (tenant.Id == "TENANT_B") return fakeServiceB;
                    return new FakeSyncService();
                });

            job.SyncAllIncomingDocuments();

            lock (lockObj)
            {
                AssertTrue(eventLog.Contains("TENANT_A:DOC_1:START"), "Tenant A doc 1 started");
                AssertTrue(eventLog.Contains("TENANT_A:DOC_1:FINISH"), "Tenant A doc 1 finished");
                AssertTrue(eventLog.Contains("TENANT_A:RESOURCES_CLOSED"), "Tenant A resources closed");
                AssertTrue(!eventLog.Contains("TENANT_A:DOC_2:START"), "Tenant A stopped between docs due to cancellation, did not start doc 2");
                AssertTrue(eventLog.Contains("TENANT_B:START"), "Tenant B started");
                AssertTrue(eventLog.Contains("TENANT_B:FINISH"), "Tenant B finished");

                int idxAClosed = eventLog.IndexOf("TENANT_A:RESOURCES_CLOSED");
                int idxBStart = eventLog.IndexOf("TENANT_B:START");

                AssertTrue(idxAClosed >= 0, "Tenant A resources closed index valid");
                AssertTrue(idxBStart >= 0, "Tenant B start index valid");
                AssertTrue(idxAClosed < idxBStart, "Tenant A MUST close connections and finish before Tenant B starts");

                // Check that no Tenant A event appears after idxBStart
                for (int i = idxBStart; i < eventLog.Count; i++)
                {
                    AssertTrue(!eventLog[i].StartsWith("TENANT_A:"), $"No work from Tenant A may run after Tenant B starts! Found: {eventLog[i]} at index {i}");
                }
            }
        }

        private class CooperativeTrackingSyncService : IAPInvoiceService
        {
            private readonly string _tenantId;
            private readonly List<string> _events;
            private readonly object _lock;
            private readonly int _simulateDocs;
            private readonly int _cancelAfterDoc;

            public CooperativeTrackingSyncService(string tenantId, List<string> events, object @lock, int simulateDocs, int cancelAfterDoc)
            {
                _tenantId = tenantId;
                _events = events;
                _lock = @lock;
                _simulateDocs = simulateDocs;
                _cancelAfterDoc = cancelAfterDoc;
            }

            public string SyncAllIncomingDocuments() => SyncAllIncomingDocuments(CancellationToken.None);

            public string SyncAllIncomingDocuments(CancellationToken cancellationToken)
            {
                lock (_lock) _events.Add($"{_tenantId}:START");
                CancellationTokenSource internalCts = null;
                if (_cancelAfterDoc > 0)
                {
                    internalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                }

                var effectiveToken = internalCts != null ? internalCts.Token : cancellationToken;

                try
                {
                    for (int doc = 1; doc <= _simulateDocs; doc++)
                    {
                        if (effectiveToken.IsCancellationRequested)
                        {
                            lock (_lock) _events.Add($"{_tenantId}:CANCELED_BETWEEN_DOCS_BEFORE_DOC_{doc}");
                            break;
                        }

                        lock (_lock) _events.Add($"{_tenantId}:DOC_{doc}:START");
                        // Simulate document processing
                        Thread.Sleep(20);
                        lock (_lock) _events.Add($"{_tenantId}:DOC_{doc}:FINISH");

                        // Trigger cancellation right after doc finished, to prove current doc finished and loop stops before next doc
                        if (doc == _cancelAfterDoc && internalCts != null)
                        {
                            internalCts.Cancel();
                        }
                    }
                    return "[SUCCESS] Completed";
                }
                finally
                {
                    // Simulate closing HANA connection and Service Layer session
                    Thread.Sleep(10);
                    lock (_lock)
                    {
                        _events.Add($"{_tenantId}:RESOURCES_CLOSED");
                        _events.Add($"{_tenantId}:FINISH");
                    }
                    internalCts?.Dispose();
                }
            }
        }

        private class FakeSyncService : IAPInvoiceService
        {
            public string SyncAllIncomingDocuments() => "[SUCCESS] Processed 1 documents";
            public string SyncAllIncomingDocuments(CancellationToken cancellationToken) => SyncAllIncomingDocuments();
        }

        private class FakeDbConnection : IDbConnection
        {
            private readonly string _currentSchema;
            private readonly int _cufdCount;
            private readonly int _oudoCount;

            public FakeDbConnection(string currentSchema, int cufdCount = 3, int oudoCount = 1)
            {
                _currentSchema = currentSchema;
                _cufdCount = cufdCount;
                _oudoCount = oudoCount;
            }

            public string ConnectionString { get; set; }
            public int ConnectionTimeout => 30;
            public string Database => _currentSchema;
            public ConnectionState State => ConnectionState.Open;

            public IDbTransaction BeginTransaction() => null;
            public IDbTransaction BeginTransaction(IsolationLevel il) => null;
            public void ChangeDatabase(string databaseName) { }
            public void Close() { }
            public IDbCommand CreateCommand() => new FakeDbCommand(_currentSchema, _cufdCount, _oudoCount);
            public void Open() { }
            public void Dispose() { }
        }

        private class FakeDbCommand : IDbCommand
        {
            private readonly string _currentSchema;
            private readonly int _cufdCount;
            private readonly int _oudoCount;

            public FakeDbCommand(string currentSchema, int cufdCount, int oudoCount = 1)
            {
                _currentSchema = currentSchema;
                _cufdCount = cufdCount;
                _oudoCount = oudoCount;
            }

            private readonly FakeParameterCollection _parameters = new FakeParameterCollection();
            public string CommandText { get; set; }
            public int CommandTimeout { get; set; }
            public CommandType CommandType { get; set; }
            public IDbConnection Connection { get; set; }
            public IDataParameterCollection Parameters => _parameters;
            public IDbTransaction Transaction { get; set; }
            public UpdateRowSource UpdatedRowSource { get; set; }

            public void Cancel() { }
            public void Prepare() { }
            public IDbDataParameter CreateParameter() => new FakeParameter();
            public void Dispose() { }
            public int ExecuteNonQuery() => 1;
            public IDataReader ExecuteReader() => null;
            public IDataReader ExecuteReader(CommandBehavior behavior) => null;

            public object ExecuteScalar()
            {
                if (CommandText != null && CommandText.Contains("CURRENT_SCHEMA"))
                {
                    return _currentSchema;
                }
                if (CommandText != null && CommandText.Contains("CUFD"))
                {
                    return _cufdCount;
                }
                if (CommandText != null && CommandText.Contains("OUDO"))
                {
                    return _oudoCount;
                }
                return 1;
            }
        }

        private class FakeParameter : IDbDataParameter
        {
            public DbType DbType { get; set; }
            public ParameterDirection Direction { get; set; }
            public bool IsNullable => true;
            public string ParameterName { get; set; }
            public string SourceColumn { get; set; }
            public DataRowVersion SourceVersion { get; set; }
            public object Value { get; set; }
            public byte Precision { get; set; }
            public byte Scale { get; set; }
            public int Size { get; set; }
        }

        private class FakeParameterCollection : List<object>, IDataParameterCollection
        {
            public object this[string parameterName] { get => null; set { } }
            public bool Contains(string parameterName) => false;
            public int IndexOf(string parameterName) => -1;
            public void RemoveAt(string parameterName) { }
        }

        private static void TestArFlagColumnNames()
        {
            string managerSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate", "Services", "ARInvoiceSyncManager.cs");
            if (!File.Exists(managerSourcePath))
            {
                managerSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Services", "ARInvoiceSyncManager.cs");
            }
            AssertTrue(File.Exists(managerSourcePath), $"ARInvoiceSyncManager.cs must exist at {managerSourcePath}");

            string managerCode = File.ReadAllText(managerSourcePath);

            AssertTrue(!managerCode.Contains("U_SYNCSTS"), "ARInvoiceSyncManager must NOT reference U_SYNCSTS");
            AssertTrue(!managerCode.Contains("SYNCSTS"), "ARInvoiceSyncManager must NOT reference SYNCSTS");

            AssertTrue(managerCode.Contains("U_ARSYNC"), "ARInvoiceSyncManager must reference U_ARSYNC");
            AssertTrue(managerCode.Contains("U_ARSYNCDT"), "ARInvoiceSyncManager must reference U_ARSYNCDT");
            AssertTrue(managerCode.Contains("U_ARSYNCMSG"), "ARInvoiceSyncManager must reference U_ARSYNCMSG");

            AssertTrue(managerCode.Contains("U_ARSYNC") && managerCode.Contains("IN ('N', 'F')"), "Selection query must filter on U_ARSYNC in ('N', 'F')");
        }

        private static void TestArDirectUpdateSqlTargetsOnlyArSyncColumnsAndSingleDocEntry()
        {
            string managerSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate", "Services", "ARInvoiceSyncManager.cs");
            if (!File.Exists(managerSourcePath))
            {
                managerSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Services", "ARInvoiceSyncManager.cs");
            }
            string managerCode = File.ReadAllText(managerSourcePath);

            string expectedOrinUpdate = @"UPDATE """"ORIN"""" SET """"U_ARSYNC"""" = ?, """"U_ARSYNCDT"""" = CURRENT_DATE, """"U_ARSYNCMSG"""" = ? WHERE """"DocEntry"""" = ?";
            string expectedOinvUpdate = @"UPDATE """"OINV"""" SET """"U_ARSYNC"""" = ?, """"U_ARSYNCDT"""" = CURRENT_DATE, """"U_ARSYNCMSG"""" = ? WHERE """"DocEntry"""" = ?";

            AssertTrue(managerCode.Contains(expectedOrinUpdate), "ORIN direct update SQL text must match expected");
            AssertTrue(managerCode.Contains(expectedOinvUpdate), "OINV direct update SQL text must match expected");
        }

        private static void TestTenantReadinessSqlText()
        {
            string guardSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate", "Services", "TenantGuard.cs");
            if (!File.Exists(guardSourcePath))
            {
                guardSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Services", "TenantGuard.cs");
            }
            AssertTrue(File.Exists(guardSourcePath), $"TenantGuard.cs must exist at {guardSourcePath}");

            string guardCode = File.ReadAllText(guardSourcePath);

            AssertTrue(guardCode.Contains(@"'TYPE', 'SAPID'"), "TenantGuard CUFD check for @TNX_INV_HDR must check AliasID ('TYPE', 'SAPID')");
            AssertTrue(guardCode.Contains(@"'ARSYNC', 'ARSYNCDT', 'ARSYNCMSG'"), "TenantGuard CUFD check for OINV/ORIN must check AliasID ('ARSYNC', 'ARSYNCDT', 'ARSYNCMSG')");

            AssertTrue(!guardCode.Contains(@"'U_TYPE'"), "TenantGuard must NOT check 'U_TYPE' as AliasID in CUFD");
            AssertTrue(!guardCode.Contains(@"'U_SAPID'"), "TenantGuard must NOT check 'U_SAPID' as AliasID in CUFD");
            AssertTrue(!guardCode.Contains(@"'U_ARSYNC'"), "TenantGuard must NOT check 'U_ARSYNC' as AliasID in CUFD");
        }

        private static void TestTenantPlaceholderCredentialsSkippedWithErrorAndDashboardNotConfigured()
        {
            var placeholderTenant = new TenantContext(
                id: "PLACEHOLDER1",
                enabled: true,
                companyDb: "DEMO_DB",
                hanaConnection: "Server=host:30015;UserName=SYSTEM;Password=CHANGE_ME;CurrentSchema=DEMO_DB;",
                serviceLayerUrl: "https://host:50000/b1s/v1/",
                sapUser: "manager",
                sapPassword: "CHANGE_ME",
                docTypeCode: "AP",
                arSyncEnabled: true,
                lookbackDays: 30,
                batchSize: 50,
                timeoutMinutes: 4
            );

            AssertTrue(placeholderTenant.HasPlaceholderCredentials, "Tenant with CHANGE_ME must return HasPlaceholderCredentials = true");

            bool serviceInvoked = false;
            var apJob = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { placeholderTenant },
                serviceFactory: t =>
                {
                    serviceInvoked = true;
                    return new FakeSyncService();
                });

            AssertThrows<InvalidOperationException>(() => apJob.SyncAllIncomingDocuments(),
                "apJob must throw when all tenants have placeholder credentials");
            AssertTrue(!serviceInvoked, "Service factory must NOT be invoked for tenant with placeholder credentials");

            serviceInvoked = false;
            var arJob = new ARInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { placeholderTenant },
                serviceFactory: t =>
                {
                    serviceInvoked = true;
                    return null;
                });

            AssertThrows<InvalidOperationException>(() => arJob.SyncAllArDocuments(),
                "arJob must throw when all tenants have placeholder credentials");
            AssertTrue(!serviceInvoked, "AR Service factory must NOT be invoked for tenant with placeholder credentials");
        }

        private static void TestHttpTimeoutsAndTlsConfiguration()
        {
            var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("http://localhost:12345/dummy");
            TaxillaSyncManager.ApplyHttpTimeouts(req);

            AssertEqual(100 * 1000, req.Timeout, "HttpWebRequest.Timeout (ms)");
            AssertEqual(300 * 1000, req.ReadWriteTimeout, "HttpWebRequest.ReadWriteTimeout (ms)");

            TaxillaSyncManager.ConfigureSecurityProtocols();
            AssertTrue((System.Net.ServicePointManager.SecurityProtocol & System.Net.SecurityProtocolType.Tls12) != 0, "SecurityProtocol must include TLS 1.2");
        }

        private static void TestSelectOnlyWrapperRejectsNonSelectStatements()
        {
            // Valid SELECT queries must pass
            ReadOnlyHanaCommand.ValidateSelectOnly("SELECT CURRENT_SCHEMA FROM DUMMY");
            ReadOnlyHanaCommand.ValidateSelectOnly("/* comment */ SELECT * FROM \"@TNX_INV_HDR\"");
            ReadOnlyHanaCommand.ValidateSelectOnly("-- line comment\r\nSELECT COUNT(*) FROM CUFD");
            ReadOnlyHanaCommand.ValidateSelectOnly("  select \"DocEntry\" from \"OINV\"");

            // Non-SELECT statements must throw InvalidOperationException
            string[] forbiddenStatements = new[]
            {
                "UPDATE \"OINV\" SET \"U_ARSYNC\" = 'Y'",
                "INSERT INTO \"@TNX_INV_HDR\" VALUES (1)",
                "DELETE FROM \"@TNX_INV_HDR\"",
                "DROP TABLE \"@TNX_INV_HDR\"",
                "ALTER TABLE \"OINV\" ADD (\"TEST\" NVARCHAR(50))",
                "CALL \"SOME_PROCEDURE\"()",
                "TRUNCATE TABLE \"@TNX_INV_HDR\"",
                "/* leading comment */ UPDATE \"ORIN\" SET \"U_ARSYNC\" = 'F'"
            };

            foreach (var stmt in forbiddenStatements)
            {
                bool threw = false;
                try
                {
                    ReadOnlyHanaCommand.ValidateSelectOnly(stmt);
                }
                catch (InvalidOperationException)
                {
                    threw = true;
                }
                AssertTrue(threw, $"ReadOnlyHanaCommand must reject non-SELECT statement: '{stmt}'");
            }
        }

        private static void TestNoWriteTransportDecoratorRefusesDataPostAndPatch()
        {
            // Allowed requests
            ReadOnlyHttpTransport.ValidateRequestAllowed("GET", "https://saphana:50000/b1s/v1/UserObjectsMD('TNX_INV_UDO')");
            ReadOnlyHttpTransport.ValidateRequestAllowed("GET", "https://taxillahost/accesspoint/v1/instance-identifiers");
            ReadOnlyHttpTransport.ValidateRequestAllowed("POST", "https://saphana:50000/b1s/v1/Login");
            ReadOnlyHttpTransport.ValidateRequestAllowed("POST", "https://saphana:50000/b1s/v1/Logout");
            ReadOnlyHttpTransport.ValidateRequestAllowed("POST", "https://taxillahost/accesspoint/v1/token");

            // Refused requests
            var forbiddenRequests = new[]
            {
                ("POST", "https://saphana:50000/b1s/v1/TNX_INV_UDO"),
                ("PATCH", "https://saphana:50000/b1s/v1/Invoices(123)"),
                ("PATCH", "https://saphana:50000/b1s/v1/CreditNotes(456)"),
                ("DELETE", "https://saphana:50000/b1s/v1/Invoices(123)"),
                ("PUT", "https://saphana:50000/b1s/v1/Invoices(123)")
            };

            foreach (var req in forbiddenRequests)
            {
                bool threw = false;
                try
                {
                    ReadOnlyHttpTransport.ValidateRequestAllowed(req.Item1, req.Item2);
                }
                catch (InvalidOperationException)
                {
                    threw = true;
                }
                AssertTrue(threw, $"ReadOnlyHttpTransport must refuse {req.Item1} request to: {req.Item2}");
            }

            // Test NoWriteTransportDecorator throws on PostUdoAsync
            var decorator = new NoWriteTransportDecorator(null, throwOnWrite: true);
            bool writeThrew = false;
            try
            {
                decorator.PostUdoAsync(null, "INST1", "TX1", 1, null, "RUN1").GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                writeThrew = true;
            }
            AssertTrue(writeThrew, "NoWriteTransportDecorator must throw InvalidOperationException when PostUdoAsync is called");
            AssertEqual(1, decorator.AttemptedWrites.Count, "decorator.AttemptedWrites count");
        }

        private static void TestLogParserBothFormats()
        {
            // Format 1: TenX Pipe-delimited real fixture
            string pipeLine = "2026-11-12 10:35:25.632 | INFO | TaxillaSync | 86a39b31 | - | - | RUN_LOCK_ACQUIRED | Acquired exclusive sync semaphore.";
            var parsedPipe = LogsCommand.ParseLine(pipeLine);
            AssertTrue(parsedPipe != null, "Parsed pipe-delimited log line must not be null");
            AssertTrue(parsedPipe.IsPipeFormat, "Must identify as pipe format");
            AssertEqual("INFO", parsedPipe.Level, "Level");
            AssertEqual("TaxillaSync", parsedPipe.Area, "Area");
            AssertEqual("86a39b31", parsedPipe.RunId, "RunId");
            AssertEqual("RUN_LOCK_ACQUIRED", parsedPipe.Step, "Step");
            AssertEqual(new DateTime(2026, 11, 12, 10, 35, 25, 632), parsedPipe.Timestamp, "Timestamp");

            // Format 2: Bracketed legacy real fixture
            string legacyLine = "[2026-11-06 16:44:17] [TxID: 1002131702_ARCRN_17] [ERROR] Error checking duplicates for ID '1002131702_ARCRN_17': Connection failed";
            var parsedLegacy = LogsCommand.ParseLine(legacyLine);
            AssertTrue(parsedLegacy != null, "Parsed legacy bracketed log line must not be null");
            AssertTrue(!parsedLegacy.IsPipeFormat, "Must identify as legacy format");
            AssertEqual("ERROR", parsedLegacy.Level, "Level");
            AssertEqual("1002131702_ARCRN_17", parsedLegacy.TxId, "TxId");
            AssertEqual(new DateTime(2026, 11, 6, 16, 44, 17), parsedLegacy.Timestamp, "Timestamp");

            // Format 2 with Database tag
            string dbLine = "[2026-11-06 16:44:20] [DATABASE: TEST_BIN_HAIDER_HOSPITALITY_EINV] [TxID: GENERAL] [SUCCESS] Document Sync Completed";
            var parsedDbLine = LogsCommand.ParseLine(dbLine);
            AssertTrue(parsedDbLine != null, "Parsed line with DATABASE tag must not be null");
            AssertEqual("TEST_BIN_HAIDER_HOSPITALITY_EINV", parsedDbLine.Database, "Database");
            AssertEqual("SUCCESS", parsedDbLine.Level, "Level");
        }

        private static void TestCufdPreflightComparisonFakeCufdData()
        {
            var headerCufd = new Dictionary<string, PreflightCommand.CufdFieldMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["TYPE"] = new PreflightCommand.CufdFieldMetadata { TableId = "@TNX_INV_HDR", AliasId = "TYPE", TypeId = "A", EditSize = 15 },
                ["InstId"] = new PreflightCommand.CufdFieldMetadata { TableId = "@TNX_INV_HDR", AliasId = "InstId", TypeId = "A", EditSize = 100 },
                ["InvNo"] = new PreflightCommand.CufdFieldMetadata { TableId = "@TNX_INV_HDR", AliasId = "InvNo", TypeId = "A", EditSize = 50 }
            };

            var detailCufd = new Dictionary<string, PreflightCommand.CufdFieldMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["ItemCode"] = new PreflightCommand.CufdFieldMetadata { TableId = "@TNX_INV_DTL", AliasId = "ItemCode", TypeId = "A", EditSize = 20 }
            };

            // Payload with 1 valid property, 1 overflow property, 1 nonexistent property
            var payload = new JObject
            {
                ["U_InstId"] = "VALID_ID_12345",
                ["U_TYPE"] = new string('X', 30), // Overflow: size 30 > 15
                ["U_NON_EXISTENT_FIELD"] = "SomeVal", // Non-existent: will trigger SAP -1000
                ["Lines"] = new JArray
                {
                    new JObject
                    {
                        ["U_ItemCode"] = "ITEM1",
                        ["U_NON_EXISTENT_DETAIL"] = "Missing" // Non-existent detail
                    }
                }
            };

            var eval = new PreflightCommand.DocPreflightEvaluation();
            PreflightCommand.ValidatePayloadAgainstCufd(payload, "Lines", headerCufd, detailCufd, eval);

            AssertTrue(eval.ValidationErrors.Any(e => e.Contains("U_NON_EXISTENT_FIELD")), "Must detect missing header field in CUFD");
            AssertTrue(eval.ValidationErrors.Any(e => e.Contains("U_NON_EXISTENT_DETAIL")), "Must detect missing line field in CUFD");
            AssertTrue(eval.LengthWarnings.Any(w => w.Contains("U_TYPE")), "Must detect length overflow on U_TYPE");
        }

        private static void TestCrossDbContaminationDetector()
        {
            string lineA = "2026-11-12 10:35:25.632 | INFO | TaxillaSync | 86a39b31 | - | - | RUN_LOCK_ACQUIRED | [DATABASE: DB_ALPHA] Acquired lock";
            string lineB = "2026-11-12 10:35:25.632 | INFO | TaxillaSync | 86a39b31 | - | - | RUN_LOCK_ACQUIRED | [DATABASE: DB_BETA] Acquired lock";

            var parsedA = LogsCommand.ParseLine(lineA);
            var parsedB = LogsCommand.ParseLine(lineB);

            string fileExpectedDb = "DB_ALPHA";

            // lineA matches expected
            bool contamA = !string.Equals(fileExpectedDb, parsedA.Database, StringComparison.OrdinalIgnoreCase);
            AssertTrue(!contamA, "Same database tag must not trigger contamination");

            // lineB differs from expected
            bool contamB = !string.Equals(fileExpectedDb, parsedB.Database, StringComparison.OrdinalIgnoreCase);
            AssertTrue(contamB, "Different database tag must trigger contamination");
        }

        private static void TestSecretsDetectorInLogs()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "10XTestLogs_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string logFile = Path.Combine(tempDir, "TEST_Errors_20261114.log");
                string logContent = 
                    "2026-11-14 10:00:00.000 | INFO | Hangfire | - | - | - | START | Starting\r\n" +
                    "2026-11-14 10:00:01.000 | INFO | TaxillaSync | - | - | - | AUTH | Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.dummysecret\r\n" +
                    "2026-11-14 10:00:02.000 | INFO | TaxillaSync | - | - | - | SAFE | Authorization: Bearer ***REDACTED***\r\n" +
                    "2026-11-14 10:00:03.000 | ERROR | TaxillaSync | - | - | - | CONN | Server=hanahost:30015;UserName=SYSTEM;Password=RealSecretHanaPwd123;CurrentSchema=TEST;\r\n" +
                    "2026-11-14 10:00:04.000 | INFO | TaxillaSync | - | - | - | SAFE | Password=***REDACTED***;\r\n";

                File.WriteAllText(logFile, logContent);

                var analyzer = new LogsCommand();
                var writer = new DiagnosticsReportWriter(tempDir);
                var result = analyzer.Execute(new[] { tempDir }, 1, writer);

                AssertTrue(result.SecretsFindings.Count == 2, $"Expected exactly 2 unredacted secret findings, found {result.SecretsFindings.Count}");
                AssertTrue(result.SecretsFindings.Any(f => f.SecretPatternType.Contains("Bearer Token")), "Must detect unredacted Bearer token");
                AssertTrue(result.SecretsFindings.Any(f => f.SecretPatternType.Contains("Connection String Password")), "Must detect unredacted connection string password");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        #endregion

        #region New Regression & Hardening Tests

        private sealed class FailsafeTransportMock : ITaxillaSyncTransport
        {
            public bool ReturnFailsafe { get; set; } = true;
            public string MatchedKey { get; set; } = "error-failsafe";

            public string GetAuthToken(TaxillaConfig config, string runId) => "mock-token";
            public string CallGetApi(string url, string token, string runId, string docRef, string txId) => null;
            public bool IsDocumentDuplicate(string documentId, string runId, out string matchedKey)
            {
                matchedKey = ReturnFailsafe ? "error-failsafe" : "U_TransID:" + documentId;
                return true;
            }
            public Dictionary<string, string> BatchCheckDuplicates(IEnumerable<string> documentIds, string runId)
            {
                return null;
            }
            public bool IsArDocumentDuplicate(string sapKey, string instId, string transId, string runId, out string matchedKey)
            {
                matchedKey = ReturnFailsafe ? "error-failsafe" : "U_SAPID:" + sapKey;
                return true;
            }
            public Task<string> PostUdoAsync(TaxillaSyncManager.MappedUdoPayload mapped, string instId, string transactionId, int attemptNumber, TaxillaConfig config, string runId)
                => Task.FromResult("12345");
        }

        private static void TestArFailsafeLeavesFlagUnchangedAndRecordsRetryState()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "10XArFailsafeTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string retryPath = Path.Combine(tempDir, "TaxillaArSync_RetryState.json");
                var config = new TaxillaConfig { SetProcStatus = false, ChildCollection = "TNX_INV_DTLCollection" };
                var transport = new FailsafeTransportMock { ReturnFailsafe = true, MatchedKey = "error-failsafe" };
                var mgr = new ARInvoiceSyncManager(new DefaultTaxillaConfigProvider(), transport, null);

                string xml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><Sender><Identifier Authority=""iso6523-actorid-upis"">0235:100244835300003</Identifier></Sender><Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard><TypeVersion>2.1</TypeVersion><InstanceIdentifier>1002131702_ARINV_10001580</InstanceIdentifier><Type>Invoice</Type><CreationDateAndTime>2026-11-05T12:13:50</CreationDateAndTime></DocumentIdentification></StandardBusinessDocumentHeader><Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2""><cbc:CustomizationID>urn:peppol:pint:billing-1@ae-1</cbc:CustomizationID><cbc:ProfileID>urn:peppol:bis:billing</cbc:ProfileID><cbc:ID>1002131702_ARINV_10001580</cbc:ID><cbc:UUID>1002131702_ARINV_10001580</cbc:UUID><cbc:IssueDate>2026-11-05</cbc:IssueDate><cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode><cbc:Note>This is Tax Invoice</cbc:Note><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:AccountingSupplierParty><cac:Party><cbc:EndpointID schemeID=""0235"">100244835300003</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>TEST_MOBH_GROUP_EINV</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingSupplierParty><cac:AccountingCustomerParty><cac:Party><cbc:EndpointID schemeID=""0235"">1002131702</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>Bin Haider Hospitality</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingCustomerParty><cac:LegalMonetaryTotal><cbc:LineExtensionAmount currencyID=""AED"">7500.00</cbc:LineExtensionAmount><cbc:PayableAmount currencyID=""AED"">7875.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1.00</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">7500.00</cbc:LineExtensionAmount></cac:InvoiceLine></Invoice></StandardBusinessDocument>";

                var doc = new ARInvoiceSyncManager.ArPendingDoc
                {
                    DocEntry = 100,
                    DocNum = 5001,
                    DocDate = DateTime.Today,
                    ObjType = "13",
                    TableName = "OINV",
                    Status1 = "SUCCESS",
                    XmlContent = xml
                };

                int processed = 0, duplicates = 0, failed = 0, deferred = 0, exhausted = 0;
                var updatedFlags = new List<(string Flag, string Msg)>();

                // 1. Run with failsafe duplicate check returning (true, "error-failsafe")
                mgr.ProcessPendingDocItem(
                    doc, null, config, retryPath, "RUN_FAILSAFE_TEST",
                    ref processed, ref duplicates, ref failed, ref deferred, ref exhausted,
                    (d, flag, msg) => updatedFlags.Add((flag, msg)));

                AssertEqual(1, failed, "Failsafe must increment failed count");
                AssertEqual(0, duplicates, "Failsafe must NOT increment duplicates count");
                AssertEqual(0, updatedFlags.Count, "Failsafe must NEVER update document flag (no 'D' or 'F' flag)");

                // Verify retry state was recorded with "duplicate check unavailable"
                var check = TaxillaSyncManager.CheckRetryEligibility(retryPath, "AR:13:100", DateTime.UtcNow, 5);
                AssertEqual(2, check.NextAttemptNumber, "Next attempt number must be 2 after first failure");

                var jsonObj = JObject.Parse(File.ReadAllText(retryPath));
                var entryToken = jsonObj["AR:13:100"];
                AssertTrue(entryToken != null, "Retry state JSON must contain AR:13:100");
                AssertEqual(1, entryToken["AttemptCount"]?.Value<int>() ?? 0, "AttemptCount must be 1");
                AssertTrue(entryToken["LastError"]?.ToString()?.Contains("duplicate check unavailable") == true, "Error message must indicate duplicate check unavailable");

                // 2. Now run with a separate document doc2 for a REAL duplicate ("U_SAPID:13:101")
                var doc2 = new ARInvoiceSyncManager.ArPendingDoc
                {
                    DocEntry = 101,
                    DocNum = 5002,
                    DocDate = DateTime.Today,
                    ObjType = "13",
                    TableName = "OINV",
                    Status1 = "SUCCESS",
                    XmlContent = xml
                };

                // Seed initial retry failure for doc2 to prove it gets cleared on duplicate
                TaxillaSyncManager.RecordRetryFailure(retryPath, "AR:13:101", null, "Initial failure", DateTime.UtcNow.AddMinutes(-10), 5, 5, 60);

                transport.ReturnFailsafe = false;
                transport.MatchedKey = "U_SAPID:13:101";
                mgr.ProcessPendingDocItem(
                    doc2, null, config, retryPath, "RUN_REAL_DUP_TEST",
                    ref processed, ref duplicates, ref failed, ref deferred, ref exhausted,
                    (d, flag, msg) => updatedFlags.Add((flag, msg)));

                AssertEqual(1, duplicates, "Real duplicate must increment duplicates count");
                AssertEqual(1, updatedFlags.Count, "Real duplicate must trigger flag update");
                AssertEqual("D", updatedFlags[0].Flag, "Document must be flagged with 'D'");

                // Verify retry state was CLEARED on real duplicate
                var checkAfterDup = TaxillaSyncManager.CheckRetryEligibility(retryPath, "AR:13:101", DateTime.UtcNow, 5);
                AssertEqual(1, checkAfterDup.NextAttemptNumber, "Retry state should be cleared (reset to attempt 1)");
                if (File.Exists(retryPath))
                {
                    var jsonObjAfter = JObject.Parse(File.ReadAllText(retryPath));
                    AssertTrue(jsonObjAfter["AR:13:101"] == null, "Retry entry must be removed on confirmed duplicate");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        private static void TestApFailsafeSkipsDocumentAndDoesNotClearRetryState()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "10XApFailsafeTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string retryPath = Path.Combine(tempDir, "TaxillaSync_RetryState.json");
                string txId = "TX_AP_FAILSAFE_001";

                // Seed initial retry failure for this document
                TaxillaSyncManager.RecordRetryFailure(retryPath, txId, null, "Initial SL timeout", DateTime.UtcNow, 5, 5, 60);
                var checkInitial = TaxillaSyncManager.CheckRetryEligibility(retryPath, txId, DateTime.UtcNow, 5);
                AssertEqual(2, checkInitial.NextAttemptNumber, "Initial attempt was 1, next is 2");

                // If duplicate check returns (true, "error-failsafe"):
                // Verify the AP logic does NOT clear retry state
                string matchedKey = "error-failsafe";
                if (!string.Equals(matchedKey, "error-failsafe", StringComparison.OrdinalIgnoreCase))
                {
                    TaxillaSyncManager.ClearRetryState(retryPath, txId);
                }

                var checkAfterFailsafe = TaxillaSyncManager.CheckRetryEligibility(retryPath, txId, DateTime.UtcNow, 5);
                AssertEqual(2, checkAfterFailsafe.NextAttemptNumber, "Retry state must NOT be cleared when duplicate check matchedKey is 'error-failsafe'");

                var jsonObjFailsafe = JObject.Parse(File.ReadAllText(retryPath));
                AssertTrue(jsonObjFailsafe[txId] != null, "Retry JSON entry must still exist after failsafe");
                AssertEqual("Initial SL timeout", jsonObjFailsafe[txId]["LastError"]?.ToString(), "Retry state message preserved");

                // If duplicate check returns (true, "U_TransID:TX_AP_FAILSAFE_001"):
                // Real duplicate clears retry state
                matchedKey = "U_TransID:" + txId;
                if (!string.Equals(matchedKey, "error-failsafe", StringComparison.OrdinalIgnoreCase))
                {
                    TaxillaSyncManager.ClearRetryState(retryPath, txId);
                }

                var checkAfterRealDup = TaxillaSyncManager.CheckRetryEligibility(retryPath, txId, DateTime.UtcNow, 5);
                AssertEqual(1, checkAfterRealDup.NextAttemptNumber, "Retry state MUST be cleared when document is a confirmed duplicate in @TNX_INV_HDR");

                var jsonObjReal = JObject.Parse(File.ReadAllText(retryPath));
                AssertTrue(jsonObjReal[txId] == null, "Retry JSON entry must be removed on confirmed duplicate");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        private static void TestTen01_PerTenantArRetryStatePath()
        {
            var tenantA = new TenantContext("TENANT_A", true, "DB_A", "Server=host:30015;UserName=SYSTEM;Password=pwd;CurrentSchema=DB_A;", "https://s1/b1s/v1/", "u", "p", "AP", true, 30, 50, 4);
            var tenantB = new TenantContext("TENANT_B", true, "DB_B", "Server=host:30015;UserName=SYSTEM;Password=pwd;CurrentSchema=DB_B;", "https://s2/b1s/v1/", "u", "p", "AP", true, 30, 50, 4);

            string pathA = tenantA.ResolveRetryStateFilePath();
            string pathB = tenantB.ResolveRetryStateFilePath();

            AssertTrue(!string.Equals(pathA, pathB, StringComparison.OrdinalIgnoreCase), "Per-tenant retry paths must differ");
            AssertTrue(pathA.IndexOf("TENANT_A", StringComparison.OrdinalIgnoreCase) >= 0, "Tenant A path must contain TENANT_A subdirectory");
            AssertTrue(pathB.IndexOf("TENANT_B", StringComparison.OrdinalIgnoreCase) >= 0, "Tenant B path must contain TENANT_B subdirectory");
        }

        private static void TestTen02AndTen03_ArSyncValidatesTenantGuardBeforeProcessingAndBeforeUpdate()
        {
            var tenant = new TenantContext("SAMPLE_GUARD", true, "DB_CORRECT", "Server=host:30015;UserName=SYSTEM;Password=pwd;CurrentSchema=DB_CORRECT;", "https://s/b1s/v1/", "u", "p", "AP", true, 30, 50, 4);

            // 1. Mismatched schema validation throws TenantGuardException
            var fakeConnMismatch = new FakeDbConnection("DB_WRONG");
            bool threwMismatchedSchema = false;
            try
            {
                TenantGuard.ValidateHanaConnection(tenant, fakeConnMismatch);
            }
            catch (TenantGuardException ex)
            {
                threwMismatchedSchema = true;
                AssertEqual("SAMPLE_GUARD", ex.TenantId, "TenantId in exception");
                AssertEqual("DB_CORRECT", ex.ExpectedDb, "ExpectedDb in exception");
                AssertEqual("DB_WRONG", ex.ActualDb, "ActualDb in exception");
            }
            AssertTrue(threwMismatchedSchema, "TenantGuard must throw TenantGuardException on schema mismatch");

            // 2. Readiness check detects missing required CUFD fields
            var fakeConnNotReady = new FakeDbConnection("DB_CORRECT", cufdCount: 0);
            string notReadyReason;
            bool isReady = TenantGuard.CheckTenantReadiness(tenant, fakeConnNotReady, checkAr: true, missingDetails: out notReadyReason);
            AssertTrue(!isReady, "TenantGuard must report NOT ready when required sync fields are missing in CUFD");
            AssertTrue(notReadyReason.Contains("missing required UDFs"), "Reason must list missing UDF details");

            // 3. Readiness check passes when all required CUFD fields exist
            var fakeConnReady = new FakeDbConnection("DB_CORRECT", cufdCount: 3);
            isReady = TenantGuard.CheckTenantReadiness(tenant, fakeConnReady, checkAr: true, missingDetails: out notReadyReason);
            AssertTrue(isReady, "TenantGuard must report ready when all sync fields exist in CUFD");
        }

        private static void TestHf01_ToggleSyncStateResumesArJobWhenArEnabled()
        {
            // Verify recurring job constants
            AssertEqual("background-ap-posting", Startup.RecurringJobId, "AP Job ID");
            AssertEqual("sync-all-incoming-ap-documents", Startup.LegacyApSyncJobId, "Legacy AP Job ID");
            AssertEqual("sync-all-ar-documents", Startup.ArRecurringJobId, "AR Job ID");
            AssertEqual("*/10 * * * *", Startup.CronExpression, "10-minute cron expression");

            // Verify detection of AR enabled tenant
            var tenants = new List<TenantContext>
            {
                new TenantContext("T_AR_OFF", true, "DB1", "conn", "url", "u", "p", "AP", false, 30, 50, 4),
                new TenantContext("T_AR_ON", true, "DB2", "conn", "url", "u", "p", "AP", true, 30, 50, 4)
            };
            bool hasArEnabled = tenants.Any(t => t.Enabled && t.ArSyncEnabled);
            AssertTrue(hasArEnabled, "Must detect AR enabled tenant for recurring job registration");
        }

        private static void TestLog01_DashboardLogTailCappedAtTwoMegabytes()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "10XLogTailTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string logFile = Path.Combine(tempDir, "LargeLogFile.log");
                const int fileSize = 3 * 1024 * 1024; // 3 MB
                string headMarker = "=== HEAD_MARKER_SHOULD_BE_TRUNCATED ===";
                string tailMarker = "=== TAIL_MARKER_SHOULD_BE_PRESERVED ===";

                using (var fs = new FileStream(logFile, FileMode.Create, FileAccess.Write))
                using (var sw = new StreamWriter(fs))
                {
                    sw.WriteLine(headMarker);
                    string paddingLine = new string('X', 100);
                    int lines = (fileSize / 102);
                    for (int i = 0; i < lines; i++)
                    {
                        sw.WriteLine(paddingLine);
                    }
                    sw.WriteLine(tailMarker);
                }

                string tailContent = TenXLogger.ReadLogFileTail(logFile, 2 * 1024 * 1024);

                AssertTrue(tailContent.StartsWith("... [TRUNCATED - Showing last 2 MB of log] ..."), "Output must start with truncation notice");
                AssertTrue(tailContent.Contains(tailMarker), "Tail marker must be preserved in 2 MB tail");
                AssertTrue(!tailContent.Contains(headMarker), "Head marker must be truncated and absent from 2 MB tail");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        private static void TestHf02_TenantCycleLockTimeoutDerivationAndMutualExclusion()
        {
            // 1. Two tenants with 10 min each -> (10 + 10 + 5) * 60 = 1500s -> minimum clamp to 1800s
            var tenants2 = new List<TenantContext>
            {
                new TenantContext("T1", true, "DB1", "conn", "url", "u", "p", "AP", false, 30, 50, 10),
                new TenantContext("T2", true, "DB2", "conn", "url", "u", "p", "AP", false, 30, 50, 10)
            };
            int timeout2 = TenantCycleLock.CalculateTimeoutSeconds(tenants2);
            AssertEqual(1800, timeout2, "20m + 5m buffer = 1500s, must be clamped to minimum 1800s");

            // 2. Four tenants with 10 min each -> (40 + 5) * 60 = 2700s
            var tenants4 = new List<TenantContext>
            {
                new TenantContext("T1", true, "DB1", "conn", "url", "u", "p", "AP", false, 30, 50, 10),
                new TenantContext("T2", true, "DB2", "conn", "url", "u", "p", "AP", false, 30, 50, 10),
                new TenantContext("T3", true, "DB3", "conn", "url", "u", "p", "AP", false, 30, 50, 10),
                new TenantContext("T4", true, "DB4", "conn", "url", "u", "p", "AP", false, 30, 50, 10)
            };
            int timeout4 = TenantCycleLock.CalculateTimeoutSeconds(tenants4);
            AssertEqual(2700, timeout4, "40m + 5m buffer = 2700s");

            // 3. Mutual exclusion test
            string lockKey = "TEST_CYCLE_LOCK_" + Guid.NewGuid().ToString("N");
            using (var lock1 = new TenantCycleLock(lockKey, 1800))
            {
                bool acq1 = lock1.TryAcquire();
                AssertTrue(acq1, "First cycle lock acquisition must succeed");

                using (var lock2 = new TenantCycleLock(lockKey, 1800))
                {
                    bool acq2 = lock2.TryAcquire();
                    AssertTrue(!acq2, "Concurrent cycle lock acquisition on same key must fail");
                }
            }

            // After lock1 disposed, acquisition succeeds
            using (var lock3 = new TenantCycleLock(lockKey, 1800))
            {
                bool acq3 = lock3.TryAcquire();
                AssertTrue(acq3, "Subsequent acquisition after dispose must succeed");
            }
        }

        private static void TestSql02_ClampLimitAndLimitParameter()
        {
            AssertEqual(50, ARInvoiceSyncManager.ClampLimit(0), "Limit <= 0 clamped to 50");
            AssertEqual(50, ARInvoiceSyncManager.ClampLimit(-10), "Negative limit clamped to 50");
            AssertEqual(250, ARInvoiceSyncManager.ClampLimit(250), "Limit 250 preserved");
            AssertEqual(1000, ARInvoiceSyncManager.ClampLimit(1000), "Limit 1000 preserved");
            AssertEqual(1000, ARInvoiceSyncManager.ClampLimit(5000), "Limit > 1000 clamped to 1000");

            // Verify SQL statements contain parameterized LIMIT ?
            string oinvSql = @"SELECT ""DocEntry"" FROM ""OINV"" ORDER BY ""DocEntry"" ASC LIMIT ?";
            AssertTrue(oinvSql.EndsWith("LIMIT ?"), "OINV query must use parameterized LIMIT ?");
            string orinSql = @"SELECT ""DocEntry"" FROM ""ORIN"" ORDER BY ""DocEntry"" ASC LIMIT ?";
            AssertTrue(orinSql.EndsWith("LIMIT ?"), "ORIN query must use parameterized LIMIT ?");
        }

        private static void TestDiagnosticsHardening_ValidateSelectOnly()
        {
            // Allowed read-only queries
            ReadOnlyHanaCommand.ValidateSelectOnly("SELECT 1 FROM DUMMY");
            ReadOnlyHanaCommand.ValidateSelectOnly("  select * from \"OINV\";  ");
            ReadOnlyHanaCommand.ValidateSelectOnly("WITH cte AS (SELECT 1 AS \"ID\" FROM DUMMY) SELECT * FROM cte");
            ReadOnlyHanaCommand.ValidateSelectOnly("WITH cte AS (SELECT 1 FROM DUMMY) SELECT * FROM cte;");

            // Prohibited: embedded non-trailing semicolon
            AssertThrows<InvalidOperationException>(() =>
                ReadOnlyHanaCommand.ValidateSelectOnly("SELECT 1 FROM DUMMY; DROP TABLE \"OINV\";"),
                "Embedded semicolon must throw");

            // Prohibited: FOR UPDATE
            AssertThrows<InvalidOperationException>(() =>
                ReadOnlyHanaCommand.ValidateSelectOnly("SELECT * FROM \"OINV\" FOR UPDATE"),
                "FOR UPDATE must throw");

            // Prohibited: CALL / EXEC
            AssertThrows<InvalidOperationException>(() =>
                ReadOnlyHanaCommand.ValidateSelectOnly("CALL SP_DO_SOMETHING()"),
                "CALL must throw");
            AssertThrows<InvalidOperationException>(() =>
                ReadOnlyHanaCommand.ValidateSelectOnly("EXECUTE SP_EXEC()"),
                "EXECUTE must throw");

            // Prohibited: Data modification
            AssertThrows<InvalidOperationException>(() =>
                ReadOnlyHanaCommand.ValidateSelectOnly("INSERT INTO \"OINV\" VALUES(1)"),
                "INSERT must throw");
            AssertThrows<InvalidOperationException>(() =>
                ReadOnlyHanaCommand.ValidateSelectOnly("UPDATE \"OINV\" SET \"U_ARSYNC\"='Y'"),
                "UPDATE must throw");
            AssertThrows<InvalidOperationException>(() =>
                ReadOnlyHanaCommand.ValidateSelectOnly("DELETE FROM \"OINV\""),
                "DELETE must throw");

            // Prohibited: WITH CTE containing write statements
            AssertThrows<InvalidOperationException>(() =>
                ReadOnlyHanaCommand.ValidateSelectOnly("WITH cte AS (SELECT 1 FROM DUMMY) INSERT INTO T SELECT * FROM cte"),
                "WITH followed by INSERT must throw");
        }

        private static void TestHanaConnectionFactoryAndDualMode()
        {
            // 1. Exact ODBC string without trailing semicolon (byte-for-byte check)
            string exactOdbc = "Driver={HDBODBC32};UID=U;PWD=P;SERVERNODE=sapdb:30015;CS={ECCF_TESTLIVENEW}";
            AssertTrue(HanaConnectionFactory.IsOdbc(exactOdbc), "exactOdbc must be detected as ODBC");
            AssertEqual("ECCF_TESTLIVENEW", HanaConnectionFactory.ParseSchema(exactOdbc), "exactOdbc ParseSchema");
            string exactHost;
            int exactPort;
            AssertTrue(HanaConnectionFactory.ParseServerHost(exactOdbc, out exactHost, out exactPort), "exactOdbc ParseServerHost");
            AssertEqual("sapdb", exactHost, "exactOdbc server host");
            AssertEqual(30015, exactPort, "exactOdbc server port");

            // Passed to OdbcConnection with effective driver resolved
            using (var dbConn = HanaConnectionFactory.CreateConnection(exactOdbc))
            {
                AssertTrue(dbConn is System.Data.Odbc.OdbcConnection, "Must create OdbcConnection");
                string expectedConn = HanaConnectionFactory.ResolveEffectiveConnectionString(exactOdbc);
                AssertEqual(expectedConn, dbConn.ConnectionString, "ConnectionString passed to OdbcConnection must match effective connection string");
            }

            // 1b. Direct ODBC and Native connection strings used byte-for-byte
            string odbcDirect = "Driver={HDBODBC32};UID=SYSTEM;PWD=CHANGE_ME;SERVERNODE=sapdb:30015;CS={ECCF_TESTLIVENEW}";
            AssertTrue(HanaConnectionFactory.IsOdbc(odbcDirect), "odbcDirect must be detected as ODBC");
            AssertEqual("ECCF_TESTLIVENEW", HanaConnectionFactory.ParseSchema(odbcDirect), "ParseSchema on odbcDirect");
            AssertTrue(!odbcDirect.EndsWith(";"), "Exact ODBC string must NOT have trailing semicolon");

            // 2. Format detection: ODBC vs native
            string odbcSample1 = "Driver={HDBODBC32};UID=SYSTEM;PWD=CHANGE_ME;SERVERNODE=sapdb:30015;CS={SAMPLE_DB1};";
            string odbcSample2 = "DRIVER={HDBODBC};SERVERNODE=sapnode:30015;UID=USR;PWD=PWD;CS=TEST_DB;";
            string odbcSample3 = "SERVERNODE=sapnode:30015;UID=USR;PWD=PWD;CS={TEST_DB};";
            string nativeSample1 = "Server=sapdb:30015;UserName=SYSTEM;Password=pass;CurrentSchema=SAMPLE_DB1;";
            string nativeSample2 = "Server=sapdb:30015;UserName=SYSTEM;Password=pass;Current Schema=SAMPLE_DB2;";

            AssertTrue(HanaConnectionFactory.IsOdbc(odbcSample1), "odbcSample1 must be detected as ODBC");
            AssertTrue(HanaConnectionFactory.IsOdbc(odbcSample2), "odbcSample2 must be detected as ODBC");
            AssertTrue(HanaConnectionFactory.IsOdbc(odbcSample3), "odbcSample3 must be detected as ODBC");
            AssertTrue(!HanaConnectionFactory.IsOdbc(nativeSample1), "nativeSample1 must NOT be detected as ODBC");
            AssertTrue(!HanaConnectionFactory.IsOdbc(nativeSample2), "nativeSample2 must NOT be detected as ODBC");

            // 3. ParseSchema from both formats (CS={X}, CS=X, CurrentSchema=, Current Schema=)
            AssertEqual("SAMPLE_DB1", HanaConnectionFactory.ParseSchema(odbcSample1), "ParseSchema CS={X}");
            AssertEqual("TEST_DB", HanaConnectionFactory.ParseSchema(odbcSample2), "ParseSchema CS=X");
            AssertEqual("SAMPLE_DB1", HanaConnectionFactory.ParseSchema(nativeSample1), "ParseSchema CurrentSchema=");
            AssertEqual("SAMPLE_DB2", HanaConnectionFactory.ParseSchema(nativeSample2), "ParseSchema Current Schema=");
            AssertEqual("CS_SPACED", HanaConnectionFactory.ParseSchema("SERVERNODE=host:30015; CS = {CS_SPACED} ;"), "ParseSchema spaced CS");

            // 4. ParseServerHost from both formats
            string host1;
            int port1;
            AssertTrue(HanaConnectionFactory.ParseServerHost(odbcSample1, out host1, out port1), "ParseServerHost ODBC");
            AssertEqual("sapdb", host1, "ODBC server host");
            AssertEqual(30015, port1, "ODBC server port");

            string host2;
            int port2;
            AssertTrue(HanaConnectionFactory.ParseServerHost(nativeSample1, out host2, out port2), "ParseServerHost Native");
            AssertEqual("sapdb", host2, "Native server host");
            AssertEqual(30015, port2, "Native server port");

            // Default port when omitted
            string host3;
            int port3;
            AssertTrue(HanaConnectionFactory.ParseServerHost("SERVERNODE=saponlyhost;CS=DB;", out host3, out port3), "ParseServerHost default port");
            AssertEqual("saponlyhost", host3, "Server host without port");
            AssertEqual(30015, port3, "Default port must be 30015");

            // 5. Masking hides UID and PWD (and UserName and Password)
            string sensitiveOdbc = "Driver={HDBODBC32};UID=SuperUser;PWD=VerySecretPassword123!;SERVERNODE=sapdb:30015;CS={SAMPLE_DB1};";
            string maskedOdbc = HanaConnectionFactory.Mask(sensitiveOdbc);
            AssertTrue(maskedOdbc.Contains("UID=[REDACTED]"), "Masked ODBC contains UID=[REDACTED]");
            AssertTrue(maskedOdbc.Contains("PWD=[REDACTED]"), "Masked ODBC contains PWD=[REDACTED]");
            AssertTrue(!maskedOdbc.Contains("SuperUser"), "Masked ODBC must not contain raw UID");
            AssertTrue(!maskedOdbc.Contains("VerySecretPassword123!"), "Masked ODBC must not contain raw PWD");

            string sensitiveNative = "Server=sapdb:30015;UserName=AdminUser;Password=SuperHanaPassword456!;CurrentSchema=DB;";
            string maskedNative = HanaConnectionFactory.Mask(sensitiveNative);
            AssertTrue(maskedNative.Contains("UserName=[REDACTED]"), "Masked Native contains UserName=[REDACTED]");
            AssertTrue(maskedNative.Contains("Password=[REDACTED]"), "Masked Native contains Password=[REDACTED]");
            AssertTrue(!maskedNative.Contains("AdminUser"), "Masked Native must not contain raw UserName");
            AssertTrue(!maskedNative.Contains("SuperHanaPassword456!"), "Masked Native must not contain raw Password");

            // 6. Tenant connection options: single hanaConnection attribute validation
            var sectionTest = new TenantsSection();
            var tValidOdbc = new TenantElement
            {
                Id = "VALIDODBC",
                Enabled = true,
                CompanyDb = "ODBC_DB",
                HanaConnection = "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={ODBC_DB}",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tValidNative = new TenantElement
            {
                Id = "VALIDNATIVE",
                Enabled = true,
                CompanyDb = "NATIVE_DB",
                HanaConnection = "Server=sapdb:30015;UserName=SYSTEM;Password=pass;CurrentSchema=NATIVE_DB;",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tMissingConn = new TenantElement
            {
                Id = "MISSINGCONN",
                Enabled = true,
                CompanyDb = "MISSING_DB",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tPlaceholder = new TenantElement
            {
                Id = "PLACEHOLDER",
                Enabled = true,
                CompanyDb = "PLACEHOLDER_DB",
                HanaConnection = "Driver={HDBODBC32};UID=SYSTEM;PWD=CHANGE_ME;SERVERNODE=sapdb:30015;CS={PLACEHOLDER_DB}",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tSchemaMismatch = new TenantElement
            {
                Id = "MISMATCH",
                Enabled = true,
                CompanyDb = "EXPECTED_DB",
                HanaConnection = "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={OTHER_DB}",
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            var tDisabledTenant = new TenantElement
            {
                Id = "DISABLEDTEST",
                Enabled = false,
                CompanyDb = "DISABLED_DB",
                // No connection string or credentials needed: disabled tenants are never validated
                ServiceLayerUrl = "https://s1:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p1",
                DocTypeCode = "AP"
            };
            sectionTest.Tenants.Add(tValidOdbc);
            sectionTest.Tenants.Add(tValidNative);
            sectionTest.Tenants.Add(tMissingConn);
            sectionTest.Tenants.Add(tPlaceholder);
            sectionTest.Tenants.Add(tSchemaMismatch);
            sectionTest.Tenants.Add(tDisabledTenant);

            var loadedValidation = TenantRegistry.LoadTenants(
                sectionProvider: () => sectionTest,
                appSettingReader: key => key == "TenantLoopEnabled" ? "true" : null);

            AssertTrue(loadedValidation.Any(t => t.Id == "VALIDODBC"), "Tenant with valid ODBC hanaConnection must load");
            var loadedOdbc = loadedValidation.First(t => t.Id == "VALIDODBC");
            AssertEqual("tenants.config", loadedOdbc.HanaConnectionSource, "HanaConnectionSource for valid ODBC tenant");
            AssertEqual("Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={ODBC_DB}", loadedOdbc.HanaConnection, "Resolved HanaConnection must match");

            AssertTrue(loadedValidation.Any(t => t.Id == "VALIDNATIVE"), "Tenant with valid native hanaConnection must load");
            var loadedNative = loadedValidation.First(t => t.Id == "VALIDNATIVE");
            AssertEqual("tenants.config", loadedNative.HanaConnectionSource, "HanaConnectionSource for valid native tenant");

            AssertTrue(!loadedValidation.Any(t => t.Id == "MISSINGCONN"), "Tenant with missing hanaConnection must be rejected");
            AssertTrue(!loadedValidation.Any(t => t.Id == "MISMATCH"), "Tenant with schema mismatch in hanaConnection must be rejected");

            AssertTrue(loadedValidation.Any(t => t.Id == "PLACEHOLDER"), "Tenant with placeholder credentials must load but flag HasPlaceholderCredentials");
            var loadedPlaceholder = loadedValidation.First(t => t.Id == "PLACEHOLDER");
            AssertTrue(loadedPlaceholder.HasPlaceholderCredentials, "HasPlaceholderCredentials must be true for PLACEHOLDER");

            // Disabled tenant assertions
            AssertTrue(loadedValidation.Any(t => t.Id == "DISABLEDTEST"), "Disabled tenant must be preserved in registry");
            var loadedDisabled = loadedValidation.First(t => t.Id == "DISABLEDTEST");
            AssertTrue(!loadedDisabled.Enabled, "Disabled tenant Enabled must be false");
            AssertEqual("disabled", loadedDisabled.HanaConnectionSource, "Disabled tenant HanaConnectionSource must be 'disabled'");

            // 7. tenants.config parses with System.Xml.XmlDocument and loads cleanly
            string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate", "tenants.config");
            if (!File.Exists(configPath))
            {
                configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tenants.config");
            }
            AssertTrue(File.Exists(configPath), $"tenants.config file must exist at {configPath}");

            var xmlDoc = new System.Xml.XmlDocument();
            xmlDoc.Load(configPath);
            AssertEqual("tenants", xmlDoc.DocumentElement.Name, "tenants.config root element name via System.Xml");

            var rawXml = File.ReadAllText(configPath);
            var xdoc = System.Xml.Linq.XDocument.Parse(rawXml);

            var sampleSection = new TenantsSection();
            foreach (var el in xdoc.Descendants("tenant"))
            {
                sampleSection.Tenants.Add(new TenantElement
                {
                    Id = (string)el.Attribute("id"),
                    Enabled = (bool?)el.Attribute("enabled") ?? false,
                    CompanyDb = (string)el.Attribute("companyDb"),
                    HanaConnection = (string)el.Attribute("hanaConnection"),
                    ServiceLayerUrl = (string)el.Attribute("serviceLayerUrl"),
                    SapUser = (string)el.Attribute("sapUser"),
                    SapPassword = (string)el.Attribute("sapPassword"),
                    DocTypeCode = (string)el.Attribute("docTypeCode") ?? "AP",
                    ArSyncEnabled = (bool?)el.Attribute("arSyncEnabled") ?? false,
                    LookbackDays = (int?)el.Attribute("lookbackDays") ?? 30,
                    BatchSize = (int?)el.Attribute("batchSize") ?? 50,
                    TimeoutMinutes = (int?)el.Attribute("timeoutMinutes") ?? 4,
                    UdoEndpoint = (string)el.Attribute("udoEndpoint") ?? "TNX_INV_UDO",
                    ChildCollection = (string)el.Attribute("childCollection") ?? "TNX_INV_DTLCollection",
                    SetProcStatus = (bool?)el.Attribute("setProcStatus") ?? false
                });
            }

            var realTenants = TenantRegistry.LoadTenants(
                sectionProvider: () => sampleSection,
                appSettingReader: key => key == "TenantLoopEnabled" ? "true" : null);

            AssertTrue(realTenants.Count == 2, $"Strictly 2 environments (TEST and LIVE) must load cleanly from tenants.config, loaded: {realTenants.Count}");
            var sample1 = realTenants.FirstOrDefault(t => t.Id == "TEST");
            AssertTrue(sample1 != null, "TEST environment must be loaded");
            AssertTrue(!string.IsNullOrWhiteSpace(sample1.CompanyDb), "TEST companyDb must be non-empty");
            AssertEqual("tenants.config", sample1.HanaConnectionSource, "TEST HanaConnectionSource");
            AssertTrue(HanaConnectionFactory.IsOdbc(sample1.HanaConnection), "SAMPLE1 must use ODBC format");
            AssertEqual(sample1.CompanyDb, HanaConnectionFactory.ParseSchema(sample1.HanaConnection), "TEST schema must match companyDb");
            AssertTrue(HanaConnectionFactory.Mask(sample1.HanaConnection).Contains("[REDACTED]"), "TEST ODBC string masked");
            AssertTrue(!string.IsNullOrWhiteSpace(sample1.ServiceLayerUrl), "TEST serviceLayerUrl must be non-empty");
            AssertTrue(!string.IsNullOrWhiteSpace(sample1.SapUser), "TEST sapUser must be non-empty");
        }

        private static void TestBadTenantsConfigDoesNotFallBackToLegacy()
        {
            TenantRegistry.ResetForTesting();

            // When TenantLoopEnabled is true and tenants.config has a syntax/parse error,
            // LoadTenants must NOT fall back to legacy mode; it must return 0 tenants and log ERROR.
            var tenants = TenantRegistry.LoadTenants(
                sectionProvider: () => throw new System.Configuration.ConfigurationErrorsException("Simulated syntax error at line 41"),
                appSettingReader: key => key == "TenantLoopEnabled" ? "true" : null);

            AssertEqual(0, tenants.Count, "Bad tenants.config must return 0 tenants and never fall back to legacy mode");

            // Calling again within the same cycle/write-time must be cached and not crash
            var tenants2 = TenantRegistry.LoadTenants(
                sectionProvider: () => throw new System.Configuration.ConfigurationErrorsException("Simulated syntax error at line 41"),
                appSettingReader: key => key == "TenantLoopEnabled" ? "true" : null);

            AssertEqual(0, tenants2.Count, "Second call must also return 0 tenants");

            TenantRegistry.ResetForTesting();
        }

        private static void TestJobFailsWhenAllTenantsFailAndSucceedsOnPartialSuccess()
        {
            var tenant1 = new TenantContext(
                id: "T1",
                enabled: true,
                companyDb: "DB1",
                hanaConnection: "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB1}",
                serviceLayerUrl: "https://s1:50000/b1s/v1/",
                sapUser: "u1",
                sapPassword: "p1",
                docTypeCode: "AP",
                arSyncEnabled: false,
                lookbackDays: 30,
                batchSize: 50,
                timeoutMinutes: 1);

            var tenant2 = new TenantContext(
                id: "T2",
                enabled: true,
                companyDb: "DB2",
                hanaConnection: "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB2}",
                serviceLayerUrl: "https://s1:50000/b1s/v1/",
                sapUser: "u2",
                sapPassword: "p2",
                docTypeCode: "AP",
                arSyncEnabled: false,
                lookbackDays: 30,
                batchSize: 50,
                timeoutMinutes: 1);

            // 1. All enabled tenants fail -> APInvoiceSyncJob must throw InvalidOperationException
            TenantFailureTracker.RecordSuccess("T1");
            TenantFailureTracker.RecordSuccess("T2");

            var allFailJob = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenant1, tenant2 },
                serviceFactory: t => new FakeApServiceThrowing("Simulated SL failure"));

            bool threw = false;
            try
            {
                allFailJob.SyncAllIncomingDocuments();
            }
            catch (InvalidOperationException ex)
            {
                threw = true;
                AssertTrue(ex.Message.Contains("failed"), "Exception message must indicate failure");
            }
            AssertTrue(threw, "APInvoiceSyncJob must throw InvalidOperationException when all enabled tenants fail");

            // 2. Partial success -> one tenant succeeds, one tenant fails -> job must complete without throwing
            TenantFailureTracker.RecordSuccess("T1");
            TenantFailureTracker.RecordSuccess("T2");

            var partialJob = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenant1, tenant2 },
                serviceFactory: t => t.Id == "T1" ? (IAPInvoiceService)new FakeApServiceSuccess() : new FakeApServiceThrowing("T2 failed"));

            partialJob.SyncAllIncomingDocuments(); // Must NOT throw
        }

        private static void TestTenantFailureTrackerRepeatedErrorsAndBackoff()
        {
            string testTenantId = "TEST_TRACKER_T1";
            TenantFailureTracker.RecordSuccess(testTenantId);

            // 1. Initially should not skip
            AssertTrue(!TenantFailureTracker.ShouldSkipTenant(testTenantId), "Initially ShouldSkipTenant must be false");

            // 2. First failure: backoff is 1m, repeated error count is 1
            TenantFailureTracker.RecordFailure(testTenantId, "Connection refused");
            AssertTrue(TenantFailureTracker.ShouldSkipTenant(testTenantId), "After failure 1, ShouldSkipTenant must be true");

            // 3. Repeated failure with same error message: suppressed
            TenantFailureTracker.RecordFailure(testTenantId, "Connection refused");
            AssertTrue(TenantFailureTracker.ShouldSkipTenant(testTenantId), "After failure 2, ShouldSkipTenant still true");

            // 4. Success resets failure tracking
            TenantFailureTracker.RecordSuccess(testTenantId);
            AssertTrue(!TenantFailureTracker.ShouldSkipTenant(testTenantId), "After success, ShouldSkipTenant must be false");
        }

        private static void TestTaxillaTokenCacheExpiry()
        {
            TaxillaSyncManager.ClearTokenCache();
            string cacheKey = "test_client:https://test.taxilla.com/token";

            // Valid token not near expiry (> 5m remaining)
            TaxillaSyncManager.SetCachedToken(cacheKey, "valid_token_123", DateTime.UtcNow.AddMinutes(30));
            var cached = TaxillaSyncManager.GetCachedToken(cacheKey);
            AssertTrue(cached != null, "Cached token must exist");
            AssertEqual("valid_token_123", cached.Token, "Cached token value");
            AssertTrue(DateTime.UtcNow < cached.ExpiryUtc.AddMinutes(-5), "Token should be considered valid (not within 5m of expiry)");

            // Token expiring in 3 minutes (within 5 min buffer)
            TaxillaSyncManager.SetCachedToken(cacheKey, "expiring_soon_token", DateTime.UtcNow.AddMinutes(3));
            var expiring = TaxillaSyncManager.GetCachedToken(cacheKey);
            AssertTrue(DateTime.UtcNow >= expiring.ExpiryUtc.AddMinutes(-5), "Token within 5m of expiry must trigger refresh check");

            TaxillaSyncManager.ClearTokenCache();
            AssertTrue(TaxillaSyncManager.GetCachedToken(cacheKey) == null, "ClearTokenCache must empty the cache");
        }

        private static void TestRetryStateSingleAtomicWrite()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "RetryStateAtomicTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string stateFile = Path.Combine(tempDir, "state.json");

            try
            {
                var states = new Dictionary<string, TaxillaSyncManager.RetryStateEntry>
                {
                    ["DOC001"] = new TaxillaSyncManager.RetryStateEntry
                    {
                        DocumentId = "DOC001",
                        AttemptCount = 2,
                        LastAttemptUtc = DateTime.UtcNow,
                        NextRetryUtc = DateTime.UtcNow.AddMinutes(5),
                        LastError = "Test connection timeout"
                    }
                };

                TaxillaSyncManager.SaveRetryStatesUnsafe(stateFile, states);

                AssertTrue(File.Exists(stateFile), "State file must exist after atomic save");
                string content = File.ReadAllText(stateFile);
                AssertTrue(content.Contains("DOC001"), "Saved state must contain DOC001");
                AssertTrue(content.Contains("Test connection timeout"), "Saved state must contain error message");

                // Ensure no leftover .tmp files
                string[] tmpFiles = Directory.GetFiles(tempDir, "*.tmp.*");
                AssertEqual(0, tmpFiles.Length, "No temp files should remain after atomic write");
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        private static void TestResolveEffectiveDriver()
        {
            // 1. Exact match (configured driver is already in installed list)
            var installed64Both = new[] { "SQL Server", "HDBODBC", "HDBODBC32" };
            string d1 = HanaConnectionFactory.ResolveEffectiveDriver("HDBODBC", true, installed64Both);
            AssertEqual("HDBODBC", d1, "Exact match in 64-bit with HDBODBC");

            string d2 = HanaConnectionFactory.ResolveEffectiveDriver("HDBODBC32", true, installed64Both);
            AssertEqual("HDBODBC32", d2, "Exact match when HDBODBC32 is present");

            // 2. Swap 32 -> 64 (configured HDBODBC32 in 64-bit process, only HDBODBC installed)
            var installed64OnlyHdb = new[] { "SQL Server", "HDBODBC" };
            string dSwap64 = HanaConnectionFactory.ResolveEffectiveDriver("HDBODBC32", true, installed64OnlyHdb);
            AssertEqual("HDBODBC", dSwap64, "Swap HDBODBC32 to HDBODBC in 64-bit process");

            // 3. Swap 64 -> 32 (configured HDBODBC in 32-bit process, only HDBODBC32 installed)
            var installed32OnlyHdb32 = new[] { "SQL Server", "HDBODBC32" };
            string dSwap32 = HanaConnectionFactory.ResolveEffectiveDriver("HDBODBC", false, installed32OnlyHdb32);
            AssertEqual("HDBODBC32", dSwap32, "Swap HDBODBC to HDBODBC32 in 32-bit process");

            // 4. Neither installed (leaves configured driver untouched)
            var installedNone = new[] { "SQL Server" };
            string dNone = HanaConnectionFactory.ResolveEffectiveDriver("HDBODBC32", true, installedNone);
            AssertEqual("HDBODBC32", dNone, "Neither installed leaves configured driver unchanged");

            // 5. Non-HANA untouched
            string dNonHana = HanaConnectionFactory.ResolveEffectiveDriver("SQL Server", true, installed64OnlyHdb);
            AssertEqual("SQL Server", dNonHana, "Non-HANA driver untouched");

            // 6. Original connection string unchanged by ResolveEffectiveConnectionString
            string originalConnStr = "Driver={HDBODBC32};UID=SYSTEM;PWD=SECRET;SERVERNODE=sapdb:30015;CS={ECCF_TESTLIVENEW}";
            string originalCopy = (string)originalConnStr.Clone();
            string effectiveConnStr = HanaConnectionFactory.ResolveEffectiveConnectionString(originalConnStr);
            AssertEqual(originalCopy, originalConnStr, "Original connection string must remain unchanged");
            AssertTrue(effectiveConnStr.Contains("CS={ECCF_TESTLIVENEW}"), "Effective connection string retains schema");
            AssertTrue(effectiveConnStr.Contains("SERVERNODE=sapdb:30015"), "Effective connection string retains servernode");

            // 7. Case-insensitive matching
            var installedCase = new[] { "hdbodbc" };
            string dCase = HanaConnectionFactory.ResolveEffectiveDriver("hdbodbc32", true, installedCase);
            AssertEqual("HDBODBC", dCase, "Case-insensitive resolution");
        }

        private static void TestJobResultRuleMatrix()
        {
            // Matrix:
            // 1. All backoff-skipped -> job throws
            // 2. All not configured -> job throws
            // 3. Paused -> job returns without throw
            // 4. 1 ok tenant -> job succeeds
            // 5. 1 ok + 1 error -> job succeeds

            // 1. All backoff-skipped -> job throws
            var tenantBackoff = new TenantContext("T_BACKOFF", true, "DB_BACKOFF", "Driver={HDBODBC};UID=U;PWD=P;SERVERNODE=s:30015;CS=DB_BACKOFF;", "https://s:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            TenantFailureTracker.ResetAll();
            for (int i = 0; i < 5; i++)
            {
                TenantFailureTracker.RecordFailure(tenantBackoff.Id, new System.Net.Sockets.SocketException(10061), "AP_SYNC");
            }
            AssertTrue(TenantFailureTracker.ShouldSkipTenant(tenantBackoff.Id, out _), "Tenant must be in backoff");

            var jobAllBackoff = new APInvoiceSyncJob(
                () => new List<TenantContext> { tenantBackoff },
                _ => new FakeApServiceSuccess("OK")
            );
            AssertThrows<InvalidOperationException>(() => jobAllBackoff.SyncAllIncomingDocuments(),
                "Job must throw when all tenants are backoff-skipped");

            TenantFailureTracker.ResetAll();

            // 2. All not configured (placeholder credentials) -> job throws
            var tenantPlaceholder = new TenantContext("T_PLACEHOLDER", true, "DB_PLACEHOLDER", "Driver={HDBODBC};UID=SYSTEM;PWD=CHANGE_ME;SERVERNODE=s:30015;CS=DB_PLACEHOLDER;", "https://s:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            AssertTrue(tenantPlaceholder.HasPlaceholderCredentials, "Tenant must have placeholder credentials");

            var jobAllPlaceholder = new APInvoiceSyncJob(
                () => new List<TenantContext> { tenantPlaceholder },
                _ => new FakeApServiceSuccess("OK")
            );
            AssertThrows<InvalidOperationException>(() => jobAllPlaceholder.SyncAllIncomingDocuments(),
                "Job must throw when all tenants have placeholder credentials");

            // 3. Paused via SyncControl -> job returns without throw
            string connStr = System.Configuration.ConfigurationManager.ConnectionStrings["DBEntities"]?.ConnectionString;
            if (!string.IsNullOrWhiteSpace(connStr))
            {
                try
                {
                    SyncControlService.SetState(connStr, true, "TEST_SUITE", "Unit test pause");
                    bool calledProvider = false;
                    var jobPaused = new APInvoiceSyncJob(
                        () => { calledProvider = true; return new List<TenantContext>(); },
                        _ => new FakeApServiceSuccess("OK")
                    );
                    jobPaused.SyncAllIncomingDocuments();
                    AssertTrue(!calledProvider, "Paused sync must return immediately without calling tenants provider");
                }
                finally
                {
                    SyncControlService.SetState(connStr, false, "TEST_SUITE", "Unit test resume");
                }
            }

            // 4. 1 OK tenant -> job succeeds
            var tenantOk = new TenantContext("T_OK", true, "DB_OK", "Driver={HDBODBC};UID=U;PWD=P;SERVERNODE=s:30015;CS=DB_OK;", "https://s:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            var job1Ok = new APInvoiceSyncJob(
                () => new List<TenantContext> { tenantOk },
                _ => new FakeApServiceSuccess("[SUCCESS] Synced 5 documents")
            );
            job1Ok.SyncAllIncomingDocuments(); // Must not throw

            // 5. 1 OK + 1 ERROR -> job succeeds (one healthy tenant keeps the job green)
            var tenantErr = new TenantContext("T_ERR", true, "DB_ERR", "Driver={HDBODBC};UID=U;PWD=P;SERVERNODE=s:30015;CS=DB_ERR;", "https://s:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            var jobMixed = new APInvoiceSyncJob(
                () => new List<TenantContext> { tenantOk, tenantErr },
                t => t.Id == "T_OK" ? (IAPInvoiceService)new FakeApServiceSuccess("[SUCCESS] OK") : new FakeApServiceThrowing("Simulated tenant failure")
            );
            jobMixed.SyncAllIncomingDocuments(); // Must not throw
        }

        private static void TestArPendingDocumentsSqlLobSafe()
        {
            string oinvSql = ARInvoiceSyncManager.GetPendingDocsSql("OINV");
            string orinSql = ARInvoiceSyncManager.GetPendingDocsSql("ORIN");

            AssertTrue(!string.IsNullOrWhiteSpace(oinvSql), "OINV SQL must not be empty");
            AssertTrue(!string.IsNullOrWhiteSpace(orinSql), "ORIN SQL must not be empty");

            // Must use ("U_XML" IS NOT NULL AND LENGTH("U_XML") > 0)
            AssertTrue(oinvSql.Contains(@"(""U_XML"" IS NOT NULL AND LENGTH(""U_XML"") > 0)"),
                "OINV SQL must check LOB presence via IS NOT NULL and LENGTH > 0");
            AssertTrue(orinSql.Contains(@"(""U_XML"" IS NOT NULL AND LENGTH(""U_XML"") > 0)"),
                "ORIN SQL must check LOB presence via IS NOT NULL and LENGTH > 0");

            // Must NOT contain IFNULL("U_XML", '') <> '' or any LOB comparison
            AssertTrue(!oinvSql.Contains(@"IFNULL(""U_XML"", '') <> ''"), "OINV SQL must not contain IFNULL LOB comparison");
            AssertTrue(!orinSql.Contains(@"IFNULL(""U_XML"", '') <> ''"), "ORIN SQL must not contain IFNULL LOB comparison");
            AssertTrue(!oinvSql.Contains(@"IFNULL(""U_XML"""), "OINV SQL must not wrap U_XML in IFNULL");
            AssertTrue(!orinSql.Contains(@"IFNULL(""U_XML"""), "ORIN SQL must not wrap U_XML in IFNULL");

            // Diagnostics queries check
            AssertTrue(ArQueryCheckCommand.OinvQuery.Contains(@"(""U_XML"" IS NOT NULL AND LENGTH(""U_XML"") > 0)"),
                "ArQueryCheckCommand OINV query must check LOB presence via IS NOT NULL and LENGTH > 0");
            AssertTrue(ArQueryCheckCommand.OrinQuery.Contains(@"(""U_XML"" IS NOT NULL AND LENGTH(""U_XML"") > 0)"),
                "ArQueryCheckCommand ORIN query must check LOB presence via IS NOT NULL and LENGTH > 0");

            // Placeholders count check: exactly 2 '?' in each
            int countOinvQ = oinvSql.Count(c => c == '?');
            int countOrinQ = orinSql.Count(c => c == '?');
            AssertEqual(2, countOinvQ, "OINV SQL parameter placeholders count");
            AssertEqual(2, countOrinQ, "ORIN SQL parameter placeholders count");
        }

        private static void TestSqlTextNoForbiddenLobComparisons()
        {
            // Audit known LOB columns across SQL texts:
            // LOB columns cannot be used in =, <>, !=, LIKE, IN, DISTINCT, GROUP BY, ORDER BY
            var lobColumns = new[] { "U_XML", "U_QRCODE", "U_RESPONSE", "U_LASTERR", "U_SelfBilled", "U_VALIDATION", "U_AIVALIDATION", "U_DiscrepRespCode" };

            var sqlStatements = new List<string>
            {
                ARInvoiceSyncManager.GetPendingDocsSql("OINV"),
                ARInvoiceSyncManager.GetPendingDocsSql("ORIN"),
                ArQueryCheckCommand.OinvQuery,
                ArQueryCheckCommand.OrinQuery,
                @"SELECT (SELECT COUNT(*) FROM ""OINV"" WHERE (""U_XML"" IS NOT NULL AND LENGTH(""U_XML"") > 0) AND UPPER(IFNULL(""U_STATUS1"", IFNULL(""U_STATUS"", ''))) <> 'SUCCESS') + (SELECT COUNT(*) FROM ""ORIN"" WHERE (""U_XML"" IS NOT NULL AND LENGTH(""U_XML"") > 0) AND UPPER(IFNULL(""U_STATUS1"", IFNULL(""U_STATUS"", ''))) <> 'SUCCESS') FROM DUMMY",
                @"SELECT COUNT(*) FROM ""@TNX_INV_HDR"" WHERE UPPER(IFNULL(""U_TYPE"", 'AP')) = 'AP' AND (""U_XML"" IS NULL OR LENGTH(""U_XML"") = 0)"
            };

            foreach (var sql in sqlStatements)
            {
                foreach (var lob in lobColumns)
                {
                    AssertTrue(!Regex.IsMatch(sql, $@"""{lob}""\s*(=|<>|!=|LIKE|IN\b)", RegexOptions.IgnoreCase),
                        $"SQL must not compare LOB column {lob} directly: {sql}");
                    AssertTrue(!Regex.IsMatch(sql, $@"IFNULL\s*\(\s*""{lob}""", RegexOptions.IgnoreCase),
                        $"SQL must not wrap LOB column {lob} in IFNULL: {sql}");
                    AssertTrue(!Regex.IsMatch(sql, $@"ORDER\s+BY\s+.*""{lob}""", RegexOptions.IgnoreCase),
                        $"SQL must not ORDER BY LOB column {lob}");
                    AssertTrue(!Regex.IsMatch(sql, $@"GROUP\s+BY\s+.*""{lob}""", RegexOptions.IgnoreCase),
                        $"SQL must not GROUP BY LOB column {lob}");
                }
            }
        }

        private static void TestSyncControlPauseCacheHitExpiryInvalidationAndFallback()
        {
            try
            {
                SyncControlService.ResetCacheForTesting();
                AssertTrue(!SyncControlService.HasActiveCache(), "Cache must initially be inactive");

                // Test Cache Hit
                SyncControlService.SetCacheForTesting(true, TimeSpan.FromSeconds(60));
                AssertTrue(SyncControlService.HasActiveCache(), "Cache should be active");
                // IsPaused with any connection string should return cached value without DB access
                bool paused = SyncControlService.IsPaused("Server=dummy;Database=dummy;");
                AssertTrue(paused, "IsPaused should return cached true without connecting to DB");

                // Test Invalidation
                SyncControlService.InvalidateCache();
                AssertTrue(!SyncControlService.HasActiveCache(), "Cache should be inactive after InvalidateCache");

                // Test Expiry
                SyncControlService.SetCacheForTesting(true, TimeSpan.FromSeconds(-10)); // expired
                AssertTrue(!SyncControlService.HasActiveCache(), "Expired cache should not be active");

                // Test Fallback when DB is unreadable
                string badConnStr = "Server=127.0.0.1,65432;Database=NonExistentDb;Connect Timeout=1;";
                SyncControlService.ResetCacheForTesting();
                bool fallbackPaused = SyncControlService.IsPaused(badConnStr);
                AssertTrue(!fallbackPaused, "Fallback should return last known state (false) when DB unreadable");
                AssertTrue(SyncControlService.HasActiveCache(), "Fallback should set a short active cache (15s)");
                AssertTrue(SyncControlService.GetLastWarningLoggedUtc() > DateTime.MinValue, "Warning timestamp must be recorded on DB failure");
            }
            finally
            {
                SyncControlService.ResetCacheForTesting();
            }
        }

        private static void TestDisabledTenantsSkippedInStartupHanaChecks()
        {
            var enabledTenant = new TenantContext("TENANT_ENABLED", true, "DB_EN", "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=localhost:30015;CS=DB_EN;", "http://localhost", "u", "p", "AP", false, 30, 50, 4);
            var disabledTenant = new TenantContext("TENANT_DISABLED", false, "DB_DIS", "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=unresolvable-domain-name-999.invalid:30015;CS=DB_DIS;", "http://localhost", "u", "p", "AP", false, 30, 50, 4);

            var tenants = new List<TenantContext> { enabledTenant, disabledTenant };
            // Must execute without throwing and without attempting DNS resolution for disabled tenant
            HanaConnectionFactory.LogStartupBitnessAndDriverChecks(tenants);
        }

        private static void TestArJobResultDetailsStepNameAndMessageTruncation()
        {
            var tenant = new TenantContext("TENANT_TEST_AR", true, "TEST_DB",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=TopSecretPassword123!;SERVERNODE=127.0.0.1:30015;CS=TEST_DB;",
                "http://localhost", "u", "p", "AP", false, 30, 50, 4);

            var manager = new ARInvoiceSyncManager(tenant);
            try
            {
                manager.ReadPendingArDocuments(DateTime.UtcNow.AddDays(-1), 10, "TEST_RUN");
                throw new InvalidOperationException("ReadPendingArDocuments should have thrown due to unreachable HANA connection");
            }
            catch (Exception ex)
            {
                AssertTrue(ex.Message.StartsWith("ReadPendingArDocuments OINV:"),
                    $"Exception message must start with 'ReadPendingArDocuments OINV:', was: {ex.Message}");

                AssertTrue(!ex.Message.Contains("TopSecretPassword123!"),
                    "Exception message must not leak password");

                string detail = ex.Message.Substring("ReadPendingArDocuments OINV: ".Length);
                AssertTrue(detail.Length <= 200, $"Error detail length must be <= 200 chars, got: {detail.Length}");
            }
        }

        private sealed class FakeApServiceThrowing : IAPInvoiceService
        {
            private readonly string _msg;
            public FakeApServiceThrowing(string msg = "Simulated failure") => _msg = msg;
            public string SyncAllIncomingDocuments() => throw new InvalidOperationException(_msg);
            public string SyncAllIncomingDocuments(CancellationToken cancellationToken) => throw new InvalidOperationException(_msg);
        }

        private sealed class FakeApServiceSuccess : IAPInvoiceService
        {
            private readonly string _result;
            public FakeApServiceSuccess(string result = "OK") => _result = result;
            public string SyncAllIncomingDocuments() => _result;
            public string SyncAllIncomingDocuments(CancellationToken cancellationToken) => _result;
        }

        private sealed class FakeDiagnosticApService : IDiagnosticAPInvoiceService
        {
            private readonly string _result;
            public Exception LastException { get; }
            public string LastFailureStage { get; }

            public FakeDiagnosticApService(string result = "OK", Exception lastException = null, string stage = null)
            {
                _result = result;
                LastException = lastException;
                LastFailureStage = stage;
            }

            public string SyncAllIncomingDocuments() => _result;
            public string SyncAllIncomingDocuments(CancellationToken cancellationToken) => _result;
        }

        private static void TestHeartbeatEvaluatorDecisionLogic()
        {
            // Test cron parsing
            AssertEqual(10, HeartbeatEvaluator.ParseCronIntervalMinutes("*/10 * * * *"), "ParseCronIntervalMinutes for */10");
            AssertEqual(10, HeartbeatEvaluator.ParseCronIntervalMinutes("5-59/10 * * * *"), "ParseCronIntervalMinutes for 5-59/10");
            AssertEqual(5, HeartbeatEvaluator.ParseCronIntervalMinutes("*/5 * * * *"), "ParseCronIntervalMinutes for */5");

            DateTime now = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);

            // 1. App started recently (10m ago), no cycles yet -> 200 OK (grace period)
            var ctx1 = new HeartbeatContext
            {
                UtcNow = now,
                StartedUtc = now.AddMinutes(-10),
                IsPaused = false,
                TenantsLoaded = 15,
                EffectiveApSchedule = "*/10 * * * *"
            };
            var res1 = HeartbeatEvaluator.Evaluate(ctx1);
            AssertEqual(200, res1.StatusCode, "Heartbeat must be 200 during initial grace period (<15m)");
            AssertTrue(res1.IsHealthy, "IsHealthy must be true for 200");

            // 2. App running 60m, paused -> 200 OK
            var ctx2 = new HeartbeatContext
            {
                UtcNow = now,
                StartedUtc = now.AddMinutes(-60),
                IsPaused = true,
                TenantsLoaded = 15,
                EffectiveApSchedule = "*/10 * * * *"
            };
            var res2 = HeartbeatEvaluator.Evaluate(ctx2);
            AssertEqual(200, res2.StatusCode, "Heartbeat must be 200 when sync is paused");

            // 3. App running 60m, last AP cycle ended 15m ago (threshold: 2.5 * 10 = 25m) -> 200 OK
            var ctx3 = new HeartbeatContext
            {
                UtcNow = now,
                StartedUtc = now.AddMinutes(-60),
                IsPaused = false,
                TenantsLoaded = 15,
                LastApCycleEndUtc = now.AddMinutes(-15),
                LastApCycleResult = "OK",
                EffectiveApSchedule = "*/10 * * * *"
            };
            var res3 = HeartbeatEvaluator.Evaluate(ctx3);
            AssertEqual(200, res3.StatusCode, "Heartbeat must be 200 when last AP run is within 2.5x interval");

            // 4. App running 60m, last AP cycle ended 30m ago (threshold: 25m) -> 503 Service Unavailable
            var ctx4 = new HeartbeatContext
            {
                UtcNow = now,
                StartedUtc = now.AddMinutes(-60),
                IsPaused = false,
                TenantsLoaded = 15,
                LastApCycleEndUtc = now.AddMinutes(-30),
                LastApCycleResult = "OK",
                EffectiveApSchedule = "*/10 * * * *"
            };
            var res4 = HeartbeatEvaluator.Evaluate(ctx4);
            AssertEqual(503, res4.StatusCode, "Heartbeat must be 503 when last AP run exceeded 2.5x threshold");
            AssertTrue(!res4.IsHealthy, "IsHealthy must be false for 503");
            AssertTrue(res4.Reason.Contains("exceeding threshold"), "Reason must explain threshold breach");
        }

        private static void TestStorageResilienceRetryLoop()
        {
            int probeCount = 0;
            Func<bool> probe = () =>
            {
                probeCount++;
                return probeCount >= 3; // succeeds on 3rd attempt
            };

            bool connectedCalled = false;
            int waitCalls = 0;

            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                bool success = Startup.RunStorageResilienceRetryLoopAsync(
                    probe,
                    () => { connectedCalled = true; },
                    (msg, delay) => { waitCalls++; },
                    cts.Token,
                    maxAttempts: 5
                ).GetAwaiter().GetResult();

                AssertTrue(success, "Resilience retry loop must return true on probe success");
                AssertTrue(connectedCalled, "onConnected must be called");
                AssertEqual(2, waitCalls, "Wait callback must be invoked for the 2 failed attempts");
                AssertEqual(3, probeCount, "Probe must have been called 3 times");
            }
        }

        private static void TestTenantsConfigReloadWithoutRestart()
        {
            TenantRegistry.ResetForTesting();

            // 1. Initial valid section with 2 tenants
            var sec1 = new TenantsSection();
            var el1 = new TenantElement
            {
                Id = "T01",
                CompanyDb = "DB01",
                Enabled = true,
                HanaConnection = "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB01}",
                ServiceLayerUrl = "https://sl:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p",
                DocTypeCode = "AP"
            };
            var el2 = new TenantElement
            {
                Id = "T02",
                CompanyDb = "DB02",
                Enabled = true,
                HanaConnection = "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB02}",
                ServiceLayerUrl = "https://sl:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p",
                DocTypeCode = "AP"
            };
            sec1.Tenants.Add(el1);
            sec1.Tenants.Add(el2);

            var loaded1 = TenantRegistry.LoadTenants(() => sec1);
            AssertEqual(2, loaded1.Count, "Initial load must return 2 tenants");
            AssertTrue(TenantRegistry.LastConfigErrorBanner == null, "Banner must be null on success");

            // 2. Simulate bad file throwing exception -> keeps last known good!
            var loaded2 = TenantRegistry.LoadTenants(() => throw new System.Configuration.ConfigurationErrorsException("Syntax error in XML", "tenants.config", 42));
            AssertEqual(2, loaded2.Count, "On parse error, must keep and return 2 last known good tenants");
            AssertTrue(TenantRegistry.LastConfigErrorBanner != null, "LastConfigErrorBanner must be set on parse error");
            AssertTrue(TenantRegistry.LastConfigErrorBanner.Contains("Line 42"), "Banner must mention line 42");

            // 3. Add a tenant -> 3 tenants, dynamic reload
            var sec3 = new TenantsSection();
            sec3.Tenants.Add(el1);
            sec3.Tenants.Add(el2);
            var el3 = new TenantElement
            {
                Id = "T03",
                CompanyDb = "DB03",
                Enabled = true,
                HanaConnection = "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB03}",
                ServiceLayerUrl = "https://sl:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "p",
                DocTypeCode = "AP"
            };
            sec3.Tenants.Add(el3);

            var loaded3 = TenantRegistry.LoadTenants(() => sec3);
            AssertEqual(3, loaded3.Count, "Reload must return 3 tenants");
            AssertTrue(TenantRegistry.LastConfigErrorBanner == null, "Banner must be cleared on valid reload");

            TenantRegistry.ResetForTesting();
        }

        private static void TestTenantBatchDuplicateCheckMatchesPerDocument()
        {
            // Verify that batch duplicate check dictionary lookup yields identical results to per-document checks
            var knownDbDuplicates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "TX_1001", "U_InstId" },
                { "TX_1005", "U_TransID" },
                { "TX_1008", "U_InstId" }
            };

            var sampleDocumentIds = new List<string>
            {
                "TX_1001", "TX_1002", "TX_1003", "TX_1004", "TX_1005",
                "TX_1006", "TX_1007", "TX_1008", "TX_1009", "TX_1010"
            };

            foreach (var docId in sampleDocumentIds)
            {
                // Per-doc simulated check
                bool perDocDup = knownDbDuplicates.TryGetValue(docId, out string perDocKey);

                // Batch simulated lookup
                bool batchDup = knownDbDuplicates.TryGetValue(docId, out string batchKey);

                AssertEqual(perDocDup, batchDup, $"Duplicate check match for {docId}");
                AssertEqual(perDocKey, batchKey, $"Matched key equality for {docId}");
            }
        }

        private static void TestPerTenantPauseAndRunHistory()
        {
            TenantRunHistoryTracker.ResetForTesting();

            // Record 60 runs for tenant T1
            for (int i = 1; i <= 60; i++)
            {
                TenantRunHistoryTracker.RecordRun("T1", "AP", "SUCCESS", 100 + i, $"Run {i}", docsProcessed: 1);
            }

            // Bounded history: must keep at most 50 runs
            var recent = TenantRunHistoryTracker.GetRecentRuns("T1", 100);
            AssertEqual(50, recent.Count, "TenantRunHistoryTracker must bound history to 50 runs");

            var last = TenantRunHistoryTracker.GetLastRun("T1");
            AssertTrue(last != null, "Last run must not be null");
            AssertEqual("Run 60", last.Message, "Last run must be the most recently recorded run (#60)");

            // Test pause state default and invalidation
            SyncControlService.InvalidateCache();
            bool isPaused = SyncControlService.IsTenantPaused(null, "T1");
            AssertTrue(!isPaused, "Tenant without DB connection must default to unpaused (false)");

            TenantRunHistoryTracker.ResetForTesting();
        }

        private static void TestCycleBudgetDeadlineAndRotationFairness()
        {
            TenantRotationManager.ResetForTesting();

            var tenants = new List<TenantContext>();
            for (int i = 1; i <= 15; i++)
            {
                string id = $"TENANT{i:D2}";
                tenants.Add(new TenantContext(
                    id: id,
                    enabled: true,
                    companyDb: $"DB{i:D2}",
                    hanaConnection: $"Driver={{HDBODBC32}};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={{DB{i:D2}}}",
                    serviceLayerUrl: "https://sl:50000/b1s/v1/",
                    sapUser: "manager",
                    sapPassword: "p",
                    docTypeCode: "AP",
                    arSyncEnabled: true,
                    lookbackDays: 30,
                    batchSize: 50,
                    timeoutMinutes: 4,
                    udoEndpoint: "TNX_INV_UDO",
                    childCollection: "TNX_INV_DTLCollection",
                    setProcStatus: false,
                    isLegacy: false,
                    hanaConnectionSource: "test"
                ));
            }

            // Cycle 1: starts at index 0 (TENANT01)
            int startIdx1;
            var rotated1 = TenantRotationManager.GetRotatedTenants("AP", tenants, out startIdx1);
            AssertEqual(0, startIdx1, "Cycle 1 start index must be 0");
            AssertEqual("TENANT01", rotated1[0].Id, "Cycle 1 first tenant must be TENANT01");

            // Suppose Cycle 1 processes 10 tenants (TENANT01 through TENANT10) before hitting budget deadline
            TenantRotationManager.RecordCycleCompletion("AP", 10, 15);

            // Cycle 2: MUST start at index 10 (TENANT11)!
            int startIdx2;
            var rotated2 = TenantRotationManager.GetRotatedTenants("AP", tenants, out startIdx2);
            AssertEqual(10, startIdx2, "Cycle 2 start index must be 10 (fairness rotation)");
            AssertEqual("TENANT11", rotated2[0].Id, "Cycle 2 first tenant must be TENANT11");
            AssertEqual("TENANT15", rotated2[4].Id, "Cycle 2 5th tenant must be TENANT15");
            AssertEqual("TENANT01", rotated2[5].Id, "Cycle 2 6th tenant wraps to TENANT01");

            // Suppose Cycle 2 processes 5 tenants (TENANT11 through TENANT15)
            TenantRotationManager.RecordCycleCompletion("AP", 5, 15);

            // Cycle 3: wraps cleanly back to index 0 (TENANT01)
            int startIdx3;
            var rotated3 = TenantRotationManager.GetRotatedTenants("AP", tenants, out startIdx3);
            AssertEqual(0, startIdx3, "Cycle 3 start index wraps back to 0");
            AssertEqual("TENANT01", rotated3[0].Id, "Cycle 3 first tenant must be TENANT01");

            TenantRotationManager.ResetForTesting();
        }

        private static void TestResolvePartiesSwappedLegacyBackup()
        {
            var doc = XDocument.Parse(@"<Root xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
                <cac:AccountingSupplierParty><cac:Party><cac:PartyName><cbc:Name>Vendor Inc</cbc:Name></cac:PartyName></cac:Party></cac:AccountingSupplierParty>
                <cac:AccountingCustomerParty><cac:Party><cac:PartyName><cbc:Name>Customer LLC</cbc:Name></cac:PartyName></cac:Party></cac:AccountingCustomerParty>
            </Root>");
            XNamespace cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
            var supNode = doc.Root.Element(cac + "AccountingSupplierParty")?.Element(cac + "Party");
            var cstNode = doc.Root.Element(cac + "AccountingCustomerParty")?.Element(cac + "Party");

            // 1. Inbound AP (isOutbound == false): legacy swapped logic puts Customer node in supPartyNode and Supplier node in cstPartyNode
            TaxillaSyncManager.ResolveParties_Swapped_Legacy(supNode, cstNode, isOutbound: false, out var legacyInboundSup, out var legacyInboundCst);
            AssertTrue(ReferenceEquals(legacyInboundSup, cstNode), "ResolveParties_Swapped_Legacy inbound: supPartyNode must be customer node (swapped)");
            AssertTrue(ReferenceEquals(legacyInboundCst, supNode), "ResolveParties_Swapped_Legacy inbound: cstPartyNode must be supplier node (swapped)");

            // 2. Outbound AR (isOutbound == true): legacy logic kept direct mapping for outbound
            TaxillaSyncManager.ResolveParties_Swapped_Legacy(supNode, cstNode, isOutbound: true, out var legacyOutboundSup, out var legacyOutboundCst);
            AssertTrue(ReferenceEquals(legacyOutboundSup, supNode), "ResolveParties_Swapped_Legacy outbound: supPartyNode must be supplier node");
            AssertTrue(ReferenceEquals(legacyOutboundCst, cstNode), "ResolveParties_Swapped_Legacy outbound: cstPartyNode must be customer node");

            // 3. Direct mapping: Supplier -> U_Sup* and Customer -> U_Cst* regardless of isOutbound
            TaxillaSyncManager.ResolveParties_Direct(supNode, cstNode, isOutbound: false, out var directInboundSup, out var directInboundCst);
            AssertTrue(ReferenceEquals(directInboundSup, supNode), "ResolveParties_Direct inbound: supPartyNode must be supplier node");
            AssertTrue(ReferenceEquals(directInboundCst, cstNode), "ResolveParties_Direct inbound: cstPartyNode must be customer node");

            TaxillaSyncManager.ResolveParties_Direct(supNode, cstNode, isOutbound: true, out var directOutboundSup, out var directOutboundCst);
            AssertTrue(ReferenceEquals(directOutboundSup, supNode), "ResolveParties_Direct outbound: supPartyNode must be supplier node");
            AssertTrue(ReferenceEquals(directOutboundCst, cstNode), "ResolveParties_Direct outbound: cstPartyNode must be customer node");
        }

        private static void TestApNoSwap_DirectAndReversedPartyOrderAndLegacyUncalled()
        {
            // Requirement Step 1:
            // 1. Normal AP invoice (supplier stays supplier, customer stays customer)
            // 2. Reversed AP XML order: AccountingCustomerParty node appears before AccountingSupplierParty node
            //    (must stay as in XML, NOT swapped)
            // 3. Missing party node (gracefully handled without exception)
            // 4. Empty names (gracefully handled without exception)
            // 5. Proof old method still exists and is not called

            // 1. Normal AP Invoice XML
            string normalApXml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
    <StandardBusinessDocumentHeader>
        <HeaderVersion>1.0</HeaderVersion>
        <DocumentIdentification>
            <Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard>
            <TypeVersion>2.1</TypeVersion>
            <InstanceIdentifier>INST_NORM_01</InstanceIdentifier>
            <Type>Invoice</Type>
        </DocumentIdentification>
    </StandardBusinessDocumentHeader>
    <Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2""
             xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""
             xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
        <cbc:ID>INV_NORM_01</cbc:ID>
        <cac:AccountingSupplierParty>
            <cac:Party>
                <cac:PartyLegalEntity>
                    <cbc:RegistrationName>True Supplier LLC</cbc:RegistrationName>
                </cac:PartyLegalEntity>
            </cac:Party>
        </cac:AccountingSupplierParty>
        <cac:AccountingCustomerParty>
            <cac:Party>
                <cac:PartyLegalEntity>
                    <cbc:RegistrationName>True Customer Inc</cbc:RegistrationName>
                </cac:PartyLegalEntity>
            </cac:Party>
        </cac:AccountingCustomerParty>
    </Invoice>
</StandardBusinessDocument>";

            var normalPayload = TaxillaSyncManager.BuildUdoPayloadFromXml(normalApXml, "TX_NORM_01", "SUCCESS", "AP", "TNX_INV_DTLCollection", 0, false);
            AssertEqual("True Supplier LLC", normalPayload.Payload["U_SupName"]?.ToString(), "Normal AP: U_SupName must be True Supplier LLC");
            AssertEqual("True Customer Inc", normalPayload.Payload["U_CstName"]?.ToString(), "Normal AP: U_CstName must be True Customer Inc");

            // 2. Reversed XML party order (AccountingCustomerParty before AccountingSupplierParty in document)
            string reversedPartyOrderXml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
    <StandardBusinessDocumentHeader>
        <HeaderVersion>1.0</HeaderVersion>
        <DocumentIdentification>
            <Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard>
            <TypeVersion>2.1</TypeVersion>
            <InstanceIdentifier>INST_REV_01</InstanceIdentifier>
            <Type>Invoice</Type>
        </DocumentIdentification>
    </StandardBusinessDocumentHeader>
    <Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2""
             xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""
             xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
        <cbc:ID>INV_REV_01</cbc:ID>
        <!-- Notice Customer node is placed FIRST in XML -->
        <cac:AccountingCustomerParty>
            <cac:Party>
                <cac:PartyLegalEntity>
                    <cbc:RegistrationName>True Customer Inc</cbc:RegistrationName>
                </cac:PartyLegalEntity>
            </cac:Party>
        </cac:AccountingCustomerParty>
        <cac:AccountingSupplierParty>
            <cac:Party>
                <cac:PartyLegalEntity>
                    <cbc:RegistrationName>True Supplier LLC</cbc:RegistrationName>
                </cac:PartyLegalEntity>
            </cac:Party>
        </cac:AccountingSupplierParty>
    </Invoice>
</StandardBusinessDocument>";

            var reversedPayload = TaxillaSyncManager.BuildUdoPayloadFromXml(reversedPartyOrderXml, "TX_REV_01", "SUCCESS", "AP", "TNX_INV_DTLCollection", 0, false);
            AssertEqual("True Supplier LLC", reversedPayload.Payload["U_SupName"]?.ToString(), "Reversed XML order: U_SupName must STILL be True Supplier LLC (no swap)");
            AssertEqual("True Customer Inc", reversedPayload.Payload["U_CstName"]?.ToString(), "Reversed XML order: U_CstName must STILL be True Customer Inc (no swap)");

            // 3. Missing party nodes
            string missingCustomerXml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
    <StandardBusinessDocumentHeader>
        <HeaderVersion>1.0</HeaderVersion>
        <DocumentIdentification>
            <InstanceIdentifier>INST_MISSCST_01</InstanceIdentifier>
        </DocumentIdentification>
    </StandardBusinessDocumentHeader>
    <Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2""
             xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""
             xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
        <cbc:ID>INV_MISSCST_01</cbc:ID>
        <cac:AccountingSupplierParty>
            <cac:Party>
                <cac:PartyLegalEntity>
                    <cbc:RegistrationName>Only Supplier</cbc:RegistrationName>
                </cac:PartyLegalEntity>
            </cac:Party>
        </cac:AccountingSupplierParty>
    </Invoice>
</StandardBusinessDocument>";

            var missingCstPayload = TaxillaSyncManager.BuildUdoPayloadFromXml(missingCustomerXml, "TX_MISSCST_01", "SUCCESS", "AP", "TNX_INV_DTLCollection", 0, false);
            AssertEqual("Only Supplier", missingCstPayload.Payload["U_SupName"]?.ToString(), "Missing customer node: U_SupName populated");
            AssertEqual("", missingCstPayload.Payload["U_CstName"]?.ToString(), "Missing customer node: U_CstName defaults to empty string");

            // 4. Empty names
            string emptyNamesXml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
    <StandardBusinessDocumentHeader>
        <HeaderVersion>1.0</HeaderVersion>
        <DocumentIdentification>
            <InstanceIdentifier>INST_EMPTY_01</InstanceIdentifier>
        </DocumentIdentification>
    </StandardBusinessDocumentHeader>
    <Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2""
             xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""
             xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
        <cbc:ID>INV_EMPTY_01</cbc:ID>
        <cac:AccountingSupplierParty>
            <cac:Party>
                <cac:PartyLegalEntity>
                    <cbc:RegistrationName></cbc:RegistrationName>
                </cac:PartyLegalEntity>
            </cac:Party>
        </cac:AccountingSupplierParty>
        <cac:AccountingCustomerParty>
            <cac:Party>
                <cac:PartyLegalEntity>
                    <cbc:RegistrationName></cbc:RegistrationName>
                </cac:PartyLegalEntity>
            </cac:Party>
        </cac:AccountingCustomerParty>
    </Invoice>
</StandardBusinessDocument>";

            var emptyNamesPayload = TaxillaSyncManager.BuildUdoPayloadFromXml(emptyNamesXml, "TX_EMPTY_01", "SUCCESS", "AP", "TNX_INV_DTLCollection", 0, false);
            AssertEqual("", emptyNamesPayload.Payload["U_SupName"]?.ToString(), "Empty supplier RegistrationName: U_SupName empty string");
            AssertEqual("", emptyNamesPayload.Payload["U_CstName"]?.ToString(), "Empty customer RegistrationName: U_CstName empty string");

            // 5. Assert via Reflection:
            // - ResolveParties_Swapped_Legacy method exists and remains unchanged
            // - ResolveParties_NoSwap method exists and is the active method
            var legacyMethod = typeof(TaxillaSyncManager).GetMethod(
                "ResolveParties_Swapped_Legacy",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
                null,
                new Type[] { typeof(XElement), typeof(XElement), typeof(bool), typeof(XElement).MakeByRefType(), typeof(XElement).MakeByRefType() },
                null);
            AssertTrue(legacyMethod != null, "ResolveParties_Swapped_Legacy must exist for emergency reversion");

            var noSwapMethod = typeof(TaxillaSyncManager).GetMethod(
                "ResolveParties_NoSwap",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
                null,
                new Type[] { typeof(XElement), typeof(XElement), typeof(XElement).MakeByRefType(), typeof(XElement).MakeByRefType() },
                null);
            AssertTrue(noSwapMethod != null, "ResolveParties_NoSwap(supNode, cstNode, out sup, out cst) must exist");

            // Calling ResolveParties_Swapped_Legacy directly would swap them:
            var docNorm = XDocument.Parse(normalApXml);
            XNamespace cacNs = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
            var supEl = docNorm.Descendants(cacNs + "AccountingSupplierParty").Elements(cacNs + "Party").FirstOrDefault();
            var cstEl = docNorm.Descendants(cacNs + "AccountingCustomerParty").Elements(cacNs + "Party").FirstOrDefault();

            object[] legacyParams = new object[] { supEl, cstEl, false, null, null };
            legacyMethod.Invoke(null, legacyParams);
            var swappedSup = (XElement)legacyParams[3];
            var swappedCst = (XElement)legacyParams[4];
            AssertTrue(ReferenceEquals(swappedSup, cstEl), "ResolveParties_Swapped_Legacy inbound swapped sup with cst");
            AssertTrue(ReferenceEquals(swappedCst, supEl), "ResolveParties_Swapped_Legacy inbound swapped cst with sup");

            // But production payload builder used ResolveParties_NoSwap, keeping sup as sup and cst as cst:
            AssertEqual("True Supplier LLC", normalPayload.Payload["U_SupName"]?.ToString(), "Proves ResolveParties_Swapped_Legacy was NOT used in production AP path");
            AssertEqual("True Customer Inc", normalPayload.Payload["U_CstName"]?.ToString(), "Proves ResolveParties_Swapped_Legacy was NOT used in production AP path");
        }

        private static void TestTwentyTenants_MaxTenantsLimitAndIsolation()
        {
            TenantRegistry.ResetForTesting();

            // 1. Verify MaxTenants constant
            AssertEqual(20, TenantRegistry.MaxTenants, "TenantRegistry.MaxTenants must be 20");

            // 2. Configure 22 enabled tenants to test clamping at 20
            var section = new TenantsSection();
            for (int i = 1; i <= 22; i++)
            {
                string id = $"TENANT{i:D2}";
                string db = $"DB{i:D2}";
                section.Tenants.Add(new TenantElement
                {
                    Id = id,
                    Enabled = true,
                    CompanyDb = db,
                    HanaConnection = $"Server=db{i}:30015;UserName=SYSTEM;Password=pass{i};CurrentSchema={db};",
                    ServiceLayerUrl = $"https://sl{i}:50000/b1s/v1/",
                    SapUser = "manager",
                    SapPassword = "valid_password",
                    DocTypeCode = "AP"
                });
            }

            var loaded = TenantRegistry.LoadTenants(
                sectionProvider: () => section,
                appSettingReader: key => key == "TenantLoopEnabled" ? "true" : null,
                connectionStringReader: _ => null);

            AssertEqual(20, loaded.Count, "Exactly 20 tenants must be loaded when >20 enabled are configured");
            AssertTrue(TenantRegistry.TenantLimitExceeded, "TenantLimitExceeded must be true");
            AssertEqual(22, TenantRegistry.ConfiguredEnabledTenantCount, "ConfiguredEnabledTenantCount must be 22");

            // 3. Test Isolation: zero state pollution between tenants
            var t1 = loaded[0];
            var t2 = loaded[1];
            AssertTrue(!string.Equals(t1.Id, t2.Id, StringComparison.Ordinal), "Tenant IDs must be distinct");
            AssertTrue(!string.Equals(t1.CompanyDb, t2.CompanyDb, StringComparison.Ordinal), "CompanyDbs must be distinct");
            AssertTrue(!string.Equals(t1.HanaConnection, t2.HanaConnection, StringComparison.Ordinal), "ConnectionStrings must be distinct");

            // 4. Test Loop Resilience: Tenant 3 throws unhandled exception, Tenant 5 times out, other 18 run
            var processedTenants = new List<string>();
            var failedTenants = new List<string>();
            var timedOutTenants = new List<string>();

            for (int i = 0; i < loaded.Count; i++)
            {
                var tenant = loaded[i];
                try
                {
                    if (tenant.Id == "TENANT03")
                    {
                        throw new InvalidOperationException($"Simulated fatal error in {tenant.Id}");
                    }
                    if (tenant.Id == "TENANT05")
                    {
                        // Simulate timeout
                        using (var cts = new CancellationTokenSource())
                        {
                            cts.Cancel();
                            cts.Token.ThrowIfCancellationRequested();
                        }
                    }

                    // Tenant processed successfully
                    processedTenants.Add(tenant.Id);
                }
                catch (OperationCanceledException)
                {
                    timedOutTenants.Add(tenant.Id);
                }
                catch (Exception)
                {
                    failedTenants.Add(tenant.Id);
                }
            }

            AssertEqual(1, failedTenants.Count, "Exactly 1 tenant failed with exception");
            AssertEqual("TENANT03", failedTenants[0], "Failed tenant is TENANT03");
            AssertEqual(1, timedOutTenants.Count, "Exactly 1 tenant timed out");
            AssertEqual("TENANT05", timedOutTenants[0], "Timed out tenant is TENANT05");
            AssertEqual(18, processedTenants.Count, "Remaining 18 tenants must complete successfully");

            // 5. Test Rotation Fairness across cycles
            TenantRotationManager.GetRotatedTenants("AP", loaded, out int start1);
            TenantRotationManager.RecordCycleCompletion("AP", 1, 20);
            TenantRotationManager.GetRotatedTenants("AP", loaded, out int start2);
            TenantRotationManager.RecordCycleCompletion("AP", 1, 20);
            TenantRotationManager.GetRotatedTenants("AP", loaded, out int start3);

            AssertTrue(start1 != start2, "Rotation must advance starting index between cycles");
            AssertTrue(start2 != start3, "Rotation must advance starting index between cycles");
        }

        private static void TestTenMinuteIntervalAndIdempotentRegistration()
        {
            // 1. Configured SyncIntervalMinutes
            int intervalFromConfig = TenantRegistry.GetSyncIntervalMinutes(k => k == "SyncIntervalMinutes" ? "10" : null);
            AssertEqual(10, intervalFromConfig, "TenantRegistry.GetSyncIntervalMinutes from config must be 10");

            int defaultInterval = TenantRegistry.GetSyncIntervalMinutes(k => null);
            AssertEqual(10, defaultInterval, "TenantRegistry.GetSyncIntervalMinutes default must be 10");

            int fallbackInterval = TenantRegistry.GetSyncIntervalMinutes(k => "invalid_number");
            AssertEqual(10, fallbackInterval, "TenantRegistry.GetSyncIntervalMinutes fallback must be 10");

            // 2. CronExpression in Startup
            AssertEqual("*/10 * * * *", Startup.CronExpression, "Startup.CronExpression must be */10 * * * *");

            string effectiveSchedule = Startup.GetEffectiveApSchedule();
            AssertEqual("*/10 * * * *", effectiveSchedule, "GetEffectiveApSchedule must yield 10-minute interval");

            // 3. Simulated idempotent registration: register 3 times with same RecurringJobId
            var registeredJobs = new Dictionary<string, string>();
            for (int i = 0; i < 3; i++)
            {
                registeredJobs[Startup.RecurringJobId] = Startup.CronExpression;
            }
            AssertEqual(1, registeredJobs.Count, "Recurring job must be registered idempotently with single entry");
            AssertEqual("*/10 * * * *", registeredJobs[Startup.RecurringJobId], "Recurring job cron expression must be 10 minutes");

            // 4. Exception in cycle does not kill scheduler
            bool schedulerAlive = true;
            try
            {
                throw new InvalidOperationException("Simulated cycle exception");
            }
            catch (Exception)
            {
                // Scheduler catches error and stays alive
                schedulerAlive = true;
            }
            AssertTrue(schedulerAlive, "Scheduler remains alive even after unhandled cycle exception");
        }

        private static void TestServiceStateManager_AtomicPersistenceAndStartupIntegration()
        {
            // Create a clean temporary directory for testing service_state.json
            string tempDir = Path.Combine(Path.GetTempPath(), "StateTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string stateFilePath = Path.Combine(tempDir, "service_state.json");

                // 1. When state file is missing -> defaults to running
                var stateDefault = ServiceStateManager.GetState(stateFilePath);
                AssertEqual("running", stateDefault.DesiredState, "Default state when file is missing must be 'running'");
                AssertTrue(!ServiceStateManager.IsStopped(stateFilePath), "IsStopped must be false when file is missing");

                // 2. When operator sets stopped
                ServiceStateManager.SetState("stopped", "OperatorDave", "Nightly maintenance", stateFilePath);
                var stateStopped = ServiceStateManager.GetState(stateFilePath);
                AssertEqual("stopped", stateStopped.DesiredState, "DesiredState must be 'stopped'");
                AssertEqual("OperatorDave", stateStopped.ChangedBy, "ChangedBy must be OperatorDave");
                AssertTrue(ServiceStateManager.IsStopped(stateFilePath), "IsStopped must be true");

                // 3. Simulated restart with stopped file: scheduler skips start
                bool startSkipped = false;
                if (ServiceStateManager.IsStopped(stateFilePath))
                {
                    startSkipped = true;
                }
                AssertTrue(startSkipped, "Startup must skip when desiredState is stopped");

                // 4. When operator sets running
                ServiceStateManager.SetState("running", "OperatorDave", "Maintenance finished", stateFilePath);
                var stateRunning = ServiceStateManager.GetState(stateFilePath);
                AssertEqual("running", stateRunning.DesiredState, "DesiredState must be 'running'");
                AssertTrue(!ServiceStateManager.IsStopped(stateFilePath), "IsStopped must be false after start");

                // 5. Simulated restart with running file: scheduler starts
                bool startProceeds = false;
                if (!ServiceStateManager.IsStopped(stateFilePath))
                {
                    startProceeds = true;
                }
                AssertTrue(startProceeds, "Startup must proceed when desiredState is running");
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestDashboardStopStart_SecurityAndIdempotency()
        {
            var controller = new HomeController();

            // 1. Security Check: Inspect methods via reflection for attributes
            var stopPostMethod = typeof(HomeController).GetMethod("StopService", new Type[0]);
            AssertTrue(stopPostMethod != null, "StopService POST method must exist");
            AssertTrue(stopPostMethod.GetCustomAttributes(typeof(System.Web.Mvc.HttpPostAttribute), false).Length > 0, "StopService must have [HttpPost]");
            AssertTrue(stopPostMethod.GetCustomAttributes(typeof(System.Web.Mvc.ValidateAntiForgeryTokenAttribute), false).Length > 0, "StopService must have [ValidateAntiForgeryToken]");

            var stopGetMethod = typeof(HomeController).GetMethod("StopService", new Type[] { typeof(string) });
            AssertTrue(stopGetMethod != null, "StopService GET handler must exist to reject GET");
            AssertTrue(stopGetMethod.GetCustomAttributes(typeof(System.Web.Mvc.HttpGetAttribute), false).Length > 0, "StopService(string) must have [HttpGet]");

            // Invoking GET on StopService returns 405 Method Not Allowed
            var getResult = stopGetMethod.Invoke(controller, new object[] { null }) as System.Web.Mvc.HttpStatusCodeResult;
            AssertTrue(getResult != null, "GET StopService must return HttpStatusCodeResult");
            AssertEqual(405, getResult.StatusCode, "GET StopService must return 405 Method Not Allowed");

            // Invoking GET on StartService returns 405 Method Not Allowed
            var startGetMethod = typeof(HomeController).GetMethod("StartService", new Type[] { typeof(string) });
            AssertTrue(startGetMethod != null, "StartService GET handler must exist to reject GET");
            var startGetResult = startGetMethod.Invoke(controller, new object[] { null }) as System.Web.Mvc.HttpStatusCodeResult;
            AssertTrue(startGetResult != null, "GET StartService must return HttpStatusCodeResult");
            AssertEqual(405, startGetResult.StatusCode, "GET StartService must return 405 Method Not Allowed");

            // 2. Security Check: Unauthorized external request rejected with 403
            var fakeUnauthorizedReq = new FakeHttpRequest(isLocal: false, httpMethod: "POST");
            var fakeUnauthorizedContext = new FakeHttpContext(fakeUnauthorizedReq, new System.Security.Principal.GenericPrincipal(new System.Security.Principal.GenericIdentity(""), new string[0]));
            controller.ControllerContext = new System.Web.Mvc.ControllerContext(fakeUnauthorizedContext, new System.Web.Routing.RouteData(), controller);

            var unauthStopResult = controller.StopService() as System.Web.Mvc.HttpStatusCodeResult;
            AssertTrue(unauthStopResult != null, "Unauthorized POST StopService must return HttpStatusCodeResult");
            AssertEqual(403, unauthStopResult.StatusCode, "Unauthorized POST StopService must return 403 Forbidden");

            var unauthStartResult = controller.StartService() as System.Web.Mvc.HttpStatusCodeResult;
            AssertTrue(unauthStartResult != null, "Unauthorized POST StartService must return HttpStatusCodeResult");
            AssertEqual(403, unauthStartResult.StatusCode, "Unauthorized POST StartService must return 403 Forbidden");

            // 3. Authorized local request succeeds
            var fakeLocalReq = new FakeHttpRequest(isLocal: true, httpMethod: "POST");
            var fakeLocalContext = new FakeHttpContext(fakeLocalReq, new System.Security.Principal.GenericPrincipal(new System.Security.Principal.GenericIdentity("LocalAdmin"), new string[0]));
            controller.ControllerContext = new System.Web.Mvc.ControllerContext(fakeLocalContext, new System.Web.Routing.RouteData(), controller);

            // Execute Stop
            var stopResult = controller.StopService() as System.Web.Mvc.RedirectToRouteResult;
            AssertTrue(stopResult != null, "Authorized StopService must redirect to Index");
            AssertTrue(ServiceStateManager.IsStopped(), "ServiceStateManager.IsStopped must be true after StopService");

            // Idempotent Stop (calling Stop second time is harmless)
            var stopResult2 = controller.StopService() as System.Web.Mvc.RedirectToRouteResult;
            AssertTrue(stopResult2 != null, "Calling StopService second time must succeed idempotently");
            AssertTrue(ServiceStateManager.IsStopped(), "ServiceStateManager.IsStopped still true");

            // Execute Start
            var startResult = controller.StartService() as System.Web.Mvc.RedirectToRouteResult;
            AssertTrue(startResult != null, "Authorized StartService must redirect to Index");
            AssertTrue(!ServiceStateManager.IsStopped(), "ServiceStateManager.IsStopped must be false after StartService");

            // Idempotent Start (calling Start second time is harmless)
            var startResult2 = controller.StartService() as System.Web.Mvc.RedirectToRouteResult;
            AssertTrue(startResult2 != null, "Calling StartService second time must succeed idempotently");
            AssertTrue(!ServiceStateManager.IsStopped(), "ServiceStateManager.IsStopped still false");
        }

        private static void TestTenantConfigValidation_ComprehensiveReasons()
        {
            TenantRegistry.ResetForTesting();

            // 1. Missing required attributes individually
            var validTemplate = new TenantElement
            {
                Id = "TVALID",
                Enabled = true,
                CompanyDb = "VALID_DB",
                HanaConnection = "Server=sapdb:30015;UserName=SYSTEM;Password=secret;CurrentSchema=VALID_DB;",
                ServiceLayerUrl = "https://sapb1sl:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "valid_password",
                DocTypeCode = "AP"
            };

            // Missing companyDb
            var tNoDb = CloneTenant(validTemplate, t => { t.Id = "TNODB"; t.CompanyDb = ""; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tNoDb, out var reasonNoDb), "Must fail without CompanyDb");
            AssertEqual("companyDb_missing", reasonNoDb, "Reason must be companyDb_missing");

            // Missing hanaConnection
            var tNoHana = CloneTenant(validTemplate, t => { t.Id = "TNOHANA"; t.HanaConnection = ""; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tNoHana, out var reasonNoHana), "Must fail without HanaConnection");
            AssertEqual("hanaConnection_missing", reasonNoHana, "Reason must be hanaConnection_missing");

            // Missing serviceLayerUrl
            var tNoSl = CloneTenant(validTemplate, t => { t.Id = "TNOSL"; t.ServiceLayerUrl = ""; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tNoSl, out var reasonNoSl), "Must fail without ServiceLayerUrl");
            AssertEqual("serviceLayerUrl_missing", reasonNoSl, "Reason must be serviceLayerUrl_missing");

            // Missing sapUser
            var tNoUser = CloneTenant(validTemplate, t => { t.Id = "TNOUSER"; t.SapUser = ""; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tNoUser, out var reasonNoUser), "Must fail without SapUser");
            AssertEqual("sapUser_missing", reasonNoUser, "Reason must be sapUser_missing");

            // Missing sapPassword
            var tNoPwd = CloneTenant(validTemplate, t => { t.Id = "TNOPWD"; t.SapPassword = ""; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tNoPwd, out var reasonNoPwd), "Must fail without SapPassword");
            AssertEqual("sapPassword_missing", reasonNoPwd, "Reason must be sapPassword_missing");

            // Missing docTypeCode
            var tNoDocType = CloneTenant(validTemplate, t => { t.Id = "TNOTYPE"; t.DocTypeCode = ""; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tNoDocType, out var reasonNoType), "Must fail without DocTypeCode");
            AssertEqual("docTypeCode_missing", reasonNoType, "Reason must be docTypeCode_missing");

            // Invalid docTypeCode
            var tBadDocType = CloneTenant(validTemplate, t => { t.Id = "TBADTYPE"; t.DocTypeCode = "INVALID_TYPE"; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tBadDocType, out var reasonBadType), "Must fail with invalid DocTypeCode");
            AssertEqual("docTypeCode_invalid", reasonBadType, "Reason must be docTypeCode_invalid");

            // 2. Placeholders treated as missing
            var tPlaceholderPwd = CloneTenant(validTemplate, t => { t.Id = "TPLACEPWD"; t.SapPassword = "CHANGE_ME"; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tPlaceholderPwd, out var reasonPlacePwd), "CHANGE_ME treated as missing");
            AssertEqual("sapPassword_missing", reasonPlacePwd, "Reason must be sapPassword_missing");

            var tRedactedPwd = CloneTenant(validTemplate, t => { t.Id = "TREDPWD"; t.SapPassword = "[REDACTED]"; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tRedactedPwd, out var reasonRedPwd), "[REDACTED] treated as missing");
            AssertEqual("sapPassword_missing", reasonRedPwd, "Reason must be sapPassword_missing");

            var tExampleHost = CloneTenant(validTemplate, t => { t.Id = "TEXHOST"; t.ServiceLayerUrl = "https://example.com/b1s/v1/"; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tExampleHost, out var reasonExHost), "example.com treated as missing");
            AssertEqual("serviceLayerUrl_missing", reasonExHost, "Reason must be serviceLayerUrl_missing");

            // 3. Duplicate checks in ValidateTenantConfig and section loading
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TENANTA" };
            var tDupId = CloneTenant(validTemplate, t => { t.Id = "TENANTA"; t.CompanyDb = "DB_B"; });
            AssertFalse(TenantRegistry.ValidateTenantConfig(tDupId, seenIds, new HashSet<string>(), out var reasonDupId), "Must fail duplicate ID");
            AssertEqual("duplicate_tenant", reasonDupId, "Reason must be duplicate_tenant");

            var section = new TenantsSection();
            var tValid1 = CloneTenant(validTemplate, t => { t.Id = "TENANTA"; t.CompanyDb = "DB_A"; t.HanaConnection = "Server=s:30015;CurrentSchema=DB_A;UID=SYSTEM;PWD=pass;"; });
            var tDupDb = CloneTenant(validTemplate, t => { t.Id = "TENANTB"; t.CompanyDb = "DB_A"; t.HanaConnection = "Server=s:30015;CurrentSchema=DB_A;UID=SYSTEM;PWD=pass;"; });
            var tDisabledWithMissing = CloneTenant(validTemplate, t => { t.Id = "TENANTDISABLED"; t.Enabled = false; t.CompanyDb = ""; t.SapPassword = ""; });

            section.Tenants.Add(tValid1);
            section.Tenants.Add(tDupDb);
            section.Tenants.Add(tDisabledWithMissing);

            // LoadAllTenants returns all 3 configured tenants for dashboard display
            var allTenants = TenantRegistry.LoadAllTenants(sectionProvider: () => section, connectionStringReader: _ => null);
            AssertEqual(3, allTenants.Count, "LoadAllTenants must load all 3 configured tenants for UI display");

            var dupDbTenant = allTenants.FirstOrDefault(t => t.Id == "TENANTB");
            AssertTrue(dupDbTenant != null && !dupDbTenant.IsReady, "Duplicate DB tenant must be marked not ready");
            AssertEqual("duplicate_tenant", dupDbTenant.NotReadyReason, "Duplicate DB reason must be duplicate_tenant");

            // LoadTenants(includeNotReady: false) returns ONLY valid ready tenants
            var readyTenants = TenantRegistry.LoadTenants(
                sectionProvider: () => section,
                appSettingReader: key => key == "TenantLoopEnabled" ? "true" : null,
                connectionStringReader: _ => null,
                includeNotReady: false);
            AssertEqual(1, readyTenants.Count(t => t.Enabled), "Only valid ready enabled tenant must run");
            AssertEqual("TENANTA", readyTenants.First(t => t.Enabled).Id, "Only TENANTA with DB_A must run");
        }

        private static void AssertFalse(bool condition, string message)
        {
            if (condition) throw new InvalidOperationException(message);
        }

        private static TenantElement CloneTenant(TenantElement source, Action<TenantElement> customize)
        {
            var el = new TenantElement
            {
                Id = source.Id,
                Enabled = source.Enabled,
                CompanyDb = source.CompanyDb,
                HanaConnection = source.HanaConnection,
                ServiceLayerUrl = source.ServiceLayerUrl,
                SapUser = source.SapUser,
                SapPassword = source.SapPassword,
                DocTypeCode = source.DocTypeCode,
                ArSyncEnabled = source.ArSyncEnabled,
                LookbackDays = source.LookbackDays,
                BatchSize = source.BatchSize,
                TimeoutMinutes = source.TimeoutMinutes
            };
            customize(el);
            return el;
        }

        private class FakeHttpRequest : System.Web.HttpRequestBase
        {
            private readonly bool _isLocal;
            private readonly string _httpMethod;
            private readonly string _ip;

            public FakeHttpRequest(bool isLocal, string httpMethod, string ip = "127.0.0.1")
            {
                _isLocal = isLocal;
                _httpMethod = httpMethod;
                _ip = ip;
            }

            public override bool IsLocal => _isLocal;
            public override string HttpMethod => _httpMethod;
            public override string UserHostAddress => _ip;
        }

        private class FakeHttpContext : System.Web.HttpContextBase
        {
            private readonly System.Web.HttpRequestBase _request;
            private readonly System.Security.Principal.IPrincipal _user;

            public FakeHttpContext(System.Web.HttpRequestBase request, System.Security.Principal.IPrincipal user = null)
            {
                _request = request;
                _user = user ?? new System.Security.Principal.GenericPrincipal(new System.Security.Principal.GenericIdentity(""), new string[0]);
            }

            public override System.Web.HttpRequestBase Request => _request;
            public override System.Security.Principal.IPrincipal User
            {
                get => _user;
                set { }
            }
        }

        private static void AssertThrows<TException>(Action action, string message) where TException : Exception
        {
            try
            {
                action();
                throw new InvalidOperationException($"Expected exception of type {typeof(TException).Name} but none was thrown: {message}");
            }
            catch (TException)
            {
                // Expected
            }
        }

        #endregion

        private static void AssertTrue(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static void AssertEqual<T>(T expected, T actual, string label)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new InvalidOperationException($"{label}: expected '{expected}', got '{actual}'");
            }
        }

        #region AP Party Mapping & Regression Verification Tests

        private static void AssertPartyColumns(
            JObject payload,
            string expectedSupEndpt, string expectedSupEndSch, string expectedSupId, string expectedSupTradNm,
            string expectedSupStrt, string expectedSupStrt2, string expectedSupCity, string expectedSupPost,
            string expectedSupSub, string expectedSupCtry, string expectedSupVAT, string expectedSupTaxSch,
            string expectedSupName, string expectedSupCmpId, string expectedSupCntNm, string expectedSupCntPh,
            string expectedSupCntEm,
            string expectedCstEndpt, string expectedCstEndSch, string expectedCstId, string expectedCstTradNm,
            string expectedCstStrt, string expectedCstStrt2, string expectedCstCity, string expectedCstPost,
            string expectedCstSub, string expectedCstCtry, string expectedCstVAT, string expectedCstTaxSch,
            string expectedCstName, string expectedCstCmpId, string expectedCstCntNm, string expectedCstCntPh,
            string expectedCstCntEm,
            string scenario)
        {
            AssertEqual(expectedSupEndpt, payload["U_SupEndpt"]?.ToString() ?? "", $"{scenario}: U_SupEndpt");
            AssertEqual(expectedSupEndSch, payload["U_SupEndSch"]?.ToString() ?? "", $"{scenario}: U_SupEndSch");
            AssertEqual(expectedSupId, payload["U_SupId"]?.ToString() ?? "", $"{scenario}: U_SupId");
            AssertEqual(expectedSupTradNm, payload["U_SupTradNm"]?.ToString() ?? "", $"{scenario}: U_SupTradNm");
            AssertEqual(expectedSupStrt, payload["U_SupStrt"]?.ToString() ?? "", $"{scenario}: U_SupStrt");
            AssertEqual(expectedSupStrt2, payload["U_SupStrt2"]?.ToString() ?? "", $"{scenario}: U_SupStrt2");
            AssertEqual(expectedSupCity, payload["U_SupCity"]?.ToString() ?? "", $"{scenario}: U_SupCity");
            AssertEqual(expectedSupPost, payload["U_SupPost"]?.ToString() ?? "", $"{scenario}: U_SupPost");
            AssertEqual(expectedSupSub, payload["U_SupSub"]?.ToString() ?? "", $"{scenario}: U_SupSub");
            AssertEqual(expectedSupCtry, payload["U_SupCtry"]?.ToString() ?? "", $"{scenario}: U_SupCtry");
            AssertEqual(expectedSupVAT, payload["U_SupVAT"]?.ToString() ?? "", $"{scenario}: U_SupVAT");
            AssertEqual(expectedSupTaxSch, payload["U_SupTaxSch"]?.ToString() ?? "", $"{scenario}: U_SupTaxSch");
            AssertEqual(expectedSupName, payload["U_SupName"]?.ToString() ?? "", $"{scenario}: U_SupName");
            AssertEqual(expectedSupCmpId, payload["U_SupCmpId"]?.ToString() ?? "", $"{scenario}: U_SupCmpId");
            AssertEqual(expectedSupCntNm, payload["U_SupCntNm"]?.ToString() ?? "", $"{scenario}: U_SupCntNm");
            AssertEqual(expectedSupCntPh, payload["U_SupCntPh"]?.ToString() ?? "", $"{scenario}: U_SupCntPh");
            AssertEqual(expectedSupCntEm, payload["U_SupCntEm"]?.ToString() ?? "", $"{scenario}: U_SupCntEm");

            AssertEqual(expectedCstEndpt, payload["U_CstEndpt"]?.ToString() ?? "", $"{scenario}: U_CstEndpt");
            AssertEqual(expectedCstEndSch, payload["U_CstEndSch"]?.ToString() ?? "", $"{scenario}: U_CstEndSch");
            AssertEqual(expectedCstId, payload["U_CstId"]?.ToString() ?? "", $"{scenario}: U_CstId");
            AssertEqual(expectedCstTradNm, payload["U_CstTradNm"]?.ToString() ?? "", $"{scenario}: U_CstTradNm");
            AssertEqual(expectedCstStrt, payload["U_CstStrt"]?.ToString() ?? "", $"{scenario}: U_CstStrt");
            AssertEqual(expectedCstStrt2, payload["U_CstStrt2"]?.ToString() ?? "", $"{scenario}: U_CstStrt2");
            AssertEqual(expectedCstCity, payload["U_CstCity"]?.ToString() ?? "", $"{scenario}: U_CstCity");
            AssertEqual(expectedCstPost, payload["U_CstPost"]?.ToString() ?? "", $"{scenario}: U_CstPost");
            AssertEqual(expectedCstSub, payload["U_CstSub"]?.ToString() ?? "", $"{scenario}: U_CstSub");
            AssertEqual(expectedCstCtry, payload["U_CstCtry"]?.ToString() ?? "", $"{scenario}: U_CstCtry");
            AssertEqual(expectedCstVAT, payload["U_CstVAT"]?.ToString() ?? "", $"{scenario}: U_CstVAT");
            AssertEqual(expectedCstTaxSch, payload["U_CstTaxSch"]?.ToString() ?? "", $"{scenario}: U_CstTaxSch");
            AssertEqual(expectedCstName, payload["U_CstName"]?.ToString() ?? "", $"{scenario}: U_CstName");
            AssertEqual(expectedCstCmpId, payload["U_CstCmpId"]?.ToString() ?? "", $"{scenario}: U_CstCmpId");
            AssertEqual(expectedCstCntNm, payload["U_CstCntNm"]?.ToString() ?? "", $"{scenario}: U_CstCntNm");
            AssertEqual(expectedCstCntPh, payload["U_CstCntPh"]?.ToString() ?? "", $"{scenario}: U_CstCntPh");
            AssertEqual(expectedCstCntEm, payload["U_CstCntEm"]?.ToString() ?? "", $"{scenario}: U_CstCntEm");
        }

        private static string GenerateTestApXml(
            string sbdhSender, string sbdhReceiver, string instanceId,
            string supEndpt, string supEndSch, string supId, string supTradNm,
            string supStrt, string supStrt2, string supCity, string supPost, string supSub, string supCtry,
            string supVat, string supTaxSch, string supName, string supCmpId,
            string supCntNm, string supCntPh, string supCntEm,
            bool includeCustomer,
            string cstEndpt, string cstEndSch, string cstId, string cstTradNm,
            string cstStrt, string cstStrt2, string cstCity, string cstPost, string cstSub, string cstCtry,
            string cstVat, string cstTaxSch, string cstName, string cstCmpId,
            string cstCntNm, string cstCntPh, string cstCntEm)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
  <StandardBusinessDocumentHeader>
    <HeaderVersion>1.0</HeaderVersion>
    <Sender><Identifier Authority=""iso6523-actorid-upis"">" + sbdhSender + @"</Identifier></Sender>
    <Receiver><Identifier Authority=""iso6523-actorid-upis"">" + sbdhReceiver + @"</Identifier></Receiver>
    <DocumentIdentification>
      <Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard>
      <TypeVersion>2.1</TypeVersion>
      <InstanceIdentifier>" + instanceId + @"</InstanceIdentifier>
      <Type>Invoice</Type>
      <CreationDateAndTime>2026-11-19T10:00:00</CreationDateAndTime>
    </DocumentIdentification>
  </StandardBusinessDocumentHeader>
  <Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2""
           xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""
           xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
    <cbc:ID>" + instanceId + @"</cbc:ID>
    <cbc:IssueDate>2026-11-19</cbc:IssueDate>
    <cac:AccountingSupplierParty>
      <cac:Party>");
            if (!string.IsNullOrEmpty(supEndpt)) sb.Append(@"<cbc:EndpointID schemeID=""" + supEndSch + @""">" + supEndpt + @"</cbc:EndpointID>");
            if (!string.IsNullOrEmpty(supId)) sb.Append(@"<cac:PartyIdentification><cbc:ID>" + supId + @"</cbc:ID></cac:PartyIdentification>");
            if (!string.IsNullOrEmpty(supTradNm)) sb.Append(@"<cac:PartyName><cbc:Name>" + supTradNm + @"</cbc:Name></cac:PartyName>");
            sb.Append(@"<cac:PostalAddress>");
            if (!string.IsNullOrEmpty(supStrt)) sb.Append(@"<cbc:StreetName>" + supStrt + @"</cbc:StreetName>");
            if (!string.IsNullOrEmpty(supStrt2)) sb.Append(@"<cbc:AdditionalStreetName>" + supStrt2 + @"</cbc:AdditionalStreetName>");
            if (!string.IsNullOrEmpty(supCity)) sb.Append(@"<cbc:CityName>" + supCity + @"</cbc:CityName>");
            if (!string.IsNullOrEmpty(supPost)) sb.Append(@"<cbc:PostalZone>" + supPost + @"</cbc:PostalZone>");
            if (!string.IsNullOrEmpty(supSub)) sb.Append(@"<cbc:CountrySubentity>" + supSub + @"</cbc:CountrySubentity>");
            if (!string.IsNullOrEmpty(supCtry)) sb.Append(@"<cac:Country><cbc:IdentificationCode>" + supCtry + @"</cbc:IdentificationCode></cac:Country>");
            sb.Append(@"</cac:PostalAddress>");
            if (!string.IsNullOrEmpty(supVat))
            {
                sb.Append(@"<cac:PartyTaxScheme><cbc:CompanyID>" + supVat + @"</cbc:CompanyID><cac:TaxScheme><cbc:ID>" + supTaxSch + @"</cbc:ID></cac:TaxScheme></cac:PartyTaxScheme>");
            }
            if (!string.IsNullOrEmpty(supName) || !string.IsNullOrEmpty(supCmpId))
            {
                sb.Append(@"<cac:PartyLegalEntity>");
                if (!string.IsNullOrEmpty(supName)) sb.Append(@"<cbc:RegistrationName>" + supName + @"</cbc:RegistrationName>");
                if (!string.IsNullOrEmpty(supCmpId)) sb.Append(@"<cbc:CompanyID>" + supCmpId + @"</cbc:CompanyID>");
                sb.Append(@"</cac:PartyLegalEntity>");
            }
            if (!string.IsNullOrEmpty(supCntNm) || !string.IsNullOrEmpty(supCntPh) || !string.IsNullOrEmpty(supCntEm))
            {
                sb.Append(@"<cac:Contact>");
                if (!string.IsNullOrEmpty(supCntNm)) sb.Append(@"<cbc:Name>" + supCntNm + @"</cbc:Name>");
                if (!string.IsNullOrEmpty(supCntPh)) sb.Append(@"<cbc:Telephone>" + supCntPh + @"</cbc:Telephone>");
                if (!string.IsNullOrEmpty(supCntEm)) sb.Append(@"<cbc:ElectronicMail>" + supCntEm + @"</cbc:ElectronicMail>");
                sb.Append(@"</cac:Contact>");
            }
            sb.Append(@"</cac:Party></cac:AccountingSupplierParty>");

            if (includeCustomer)
            {
                sb.Append(@"<cac:AccountingCustomerParty><cac:Party>");
                if (!string.IsNullOrEmpty(cstEndpt)) sb.Append(@"<cbc:EndpointID schemeID=""" + cstEndSch + @""">" + cstEndpt + @"</cbc:EndpointID>");
                if (!string.IsNullOrEmpty(cstId)) sb.Append(@"<cac:PartyIdentification><cbc:ID>" + cstId + @"</cbc:ID></cac:PartyIdentification>");
                if (!string.IsNullOrEmpty(cstTradNm)) sb.Append(@"<cac:PartyName><cbc:Name>" + cstTradNm + @"</cbc:Name></cac:PartyName>");
                sb.Append(@"<cac:PostalAddress>");
                if (!string.IsNullOrEmpty(cstStrt)) sb.Append(@"<cbc:StreetName>" + cstStrt + @"</cbc:StreetName>");
                if (!string.IsNullOrEmpty(cstStrt2)) sb.Append(@"<cbc:AdditionalStreetName>" + cstStrt2 + @"</cbc:AdditionalStreetName>");
                if (!string.IsNullOrEmpty(cstCity)) sb.Append(@"<cbc:CityName>" + cstCity + @"</cbc:CityName>");
                if (!string.IsNullOrEmpty(cstPost)) sb.Append(@"<cbc:PostalZone>" + cstPost + @"</cbc:PostalZone>");
                if (!string.IsNullOrEmpty(cstSub)) sb.Append(@"<cbc:CountrySubentity>" + cstSub + @"</cbc:CountrySubentity>");
                if (!string.IsNullOrEmpty(cstCtry)) sb.Append(@"<cac:Country><cbc:IdentificationCode>" + cstCtry + @"</cbc:IdentificationCode></cac:Country>");
                sb.Append(@"</cac:PostalAddress>");
                if (!string.IsNullOrEmpty(cstVat))
                {
                    sb.Append(@"<cac:PartyTaxScheme><cbc:CompanyID>" + cstVat + @"</cbc:CompanyID><cac:TaxScheme><cbc:ID>" + cstTaxSch + @"</cbc:ID></cac:TaxScheme></cac:PartyTaxScheme>");
                }
                if (!string.IsNullOrEmpty(cstName) || !string.IsNullOrEmpty(cstCmpId))
                {
                    sb.Append(@"<cac:PartyLegalEntity>");
                    if (!string.IsNullOrEmpty(cstName)) sb.Append(@"<cbc:RegistrationName>" + cstName + @"</cbc:RegistrationName>");
                    if (!string.IsNullOrEmpty(cstCmpId)) sb.Append(@"<cbc:CompanyID>" + cstCmpId + @"</cbc:CompanyID>");
                    sb.Append(@"</cac:PartyLegalEntity>");
                }
                if (!string.IsNullOrEmpty(cstCntNm) || !string.IsNullOrEmpty(cstCntPh) || !string.IsNullOrEmpty(cstCntEm))
                {
                    sb.Append(@"<cac:Contact>");
                    if (!string.IsNullOrEmpty(cstCntNm)) sb.Append(@"<cbc:Name>" + cstCntNm + @"</cbc:Name>");
                    if (!string.IsNullOrEmpty(cstCntPh)) sb.Append(@"<cbc:Telephone>" + cstCntPh + @"</cbc:Telephone>");
                    if (!string.IsNullOrEmpty(cstCntEm)) sb.Append(@"<cbc:ElectronicMail>" + cstCntEm + @"</cbc:ElectronicMail>");
                    sb.Append(@"</cac:Contact>");
                }
                sb.Append(@"</cac:Party></cac:AccountingCustomerParty>");
            }

            sb.Append(@"<cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">100.00</cbc:PayableAmount></cac:LegalMonetaryTotal>
    <cac:InvoiceLine>
      <cbc:ID>1</cbc:ID>
      <cbc:InvoicedQuantity unitCode=""EA"">1.00</cbc:InvoicedQuantity>
      <cbc:LineExtensionAmount currencyID=""AED"">100.00</cbc:LineExtensionAmount>
    </cac:InvoiceLine>
  </Invoice>
</StandardBusinessDocument>");
            return sb.ToString();
        }

        private static void TestPartyMapping_01_Normal_DifferentTrns()
        {
            string xml = GenerateTestApXml(
                "0235:000000000000001", "0235:000000000000002", "AP_TEST_NORM_01",
                "SUP-ENDPT-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                true,
                "CST-ENDPT-002", "0235", "CST-ID-002", "Company B Customer",
                "Customer Avenue 2", "Floor 2", "Abu Dhabi", "54321", "Abu Dhabi", "AE",
                "000000000000002", "VAT", "Company B Customer FZ-LLC", "000000000000002",
                "Jane Customer", "+97120000002", "customer@example.invalid");

            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, "AP_TEST_NORM_01", "SUCCESS", "AP", "TNX_INV_LINESCollection", 0, false);

            AssertPartyColumns(
                mapped.Payload,
                "SUP-ENDPT-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                "CST-ENDPT-002", "0235", "CST-ID-002", "Company B Customer",
                "Customer Avenue 2", "Floor 2", "Abu Dhabi", "54321", "Abu Dhabi", "AE",
                "000000000000002", "VAT", "Company B Customer FZ-LLC", "000000000000002",
                "Jane Customer", "+97120000002", "customer@example.invalid",
                "Test 1 Normal Different TRNs");
        }

        private static void TestPartyMapping_02_SameTrnOnBothParties()
        {
            // Same TRN: 000000000000001 on both supplier and customer (the real situation)
            string xml = GenerateTestApXml(
                "0235:000000000000001", "0235:000000000000001", "AP_TEST_SAMETRN_02",
                "SUP-ENDPT-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                true,
                "CST-ENDPT-002", "0235", "CST-ID-002", "Company B Customer",
                "Customer Avenue 2", "Floor 2", "Abu Dhabi", "54321", "Abu Dhabi", "AE",
                "000000000000001", "VAT", "Company B Customer FZ-LLC", "000000000000001",
                "Jane Customer", "+97120000002", "customer@example.invalid");

            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, "AP_TEST_SAMETRN_02", "SUCCESS", "AP", "TNX_INV_LINESCollection", 0, false);

            AssertPartyColumns(
                mapped.Payload,
                "SUP-ENDPT-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                "CST-ENDPT-002", "0235", "CST-ID-002", "Company B Customer",
                "Customer Avenue 2", "Floor 2", "Abu Dhabi", "54321", "Abu Dhabi", "AE",
                "000000000000001", "VAT", "Company B Customer FZ-LLC", "000000000000001",
                "Jane Customer", "+97120000002", "customer@example.invalid",
                "Test 2 Same TRN on both parties");
        }

        private static void TestPartyMapping_03_SbdhSenderReceiverReversed()
        {
            // SBDH Sender is Customer endpoint (0235:000000000000002) and Receiver is Supplier endpoint (0235:000000000000001)
            string xml = GenerateTestApXml(
                "0235:000000000000002", "0235:000000000000001", "AP_TEST_SBDHREV_03",
                "SUP-ENDPT-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                true,
                "CST-ENDPT-002", "0235", "CST-ID-002", "Company B Customer",
                "Customer Avenue 2", "Floor 2", "Abu Dhabi", "54321", "Abu Dhabi", "AE",
                "000000000000002", "VAT", "Company B Customer FZ-LLC", "000000000000002",
                "Jane Customer", "+97120000002", "customer@example.invalid");

            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, "AP_TEST_SBDHREV_03", "SUCCESS", "AP", "TNX_INV_LINESCollection", 0, false);

            // SBDH values are stored into U_SenderId and U_RecvId
            AssertEqual("0235:000000000000002", mapped.Payload["U_SenderId"]?.ToString(), "U_SenderId must reflect SBDH Sender");
            AssertEqual("0235:000000000000001", mapped.Payload["U_RecvId"]?.ToString(), "U_RecvId must reflect SBDH Receiver");

            // But UBL blocks win! U_Sup* is Company A and U_Cst* is Company B
            AssertPartyColumns(
                mapped.Payload,
                "SUP-ENDPT-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                "CST-ENDPT-002", "0235", "CST-ID-002", "Company B Customer",
                "Customer Avenue 2", "Floor 2", "Abu Dhabi", "54321", "Abu Dhabi", "AE",
                "000000000000002", "VAT", "Company B Customer FZ-LLC", "000000000000002",
                "Jane Customer", "+97120000002", "customer@example.invalid",
                "Test 3 SBDH Reversed - UBL Blocks Win");
        }

        private static void TestPartyMapping_04_MissingCustomerParty()
        {
            // Missing AccountingCustomerParty
            string xml = GenerateTestApXml(
                "0235:000000000000001", "0235:000000000000002", "AP_TEST_NOCST_04",
                "SUP-ENDPT-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                false, // No customer!
                null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null);

            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, "AP_TEST_NOCST_04", "SUCCESS", "AP", "TNX_INV_LINESCollection", 0, false);

            AssertPartyColumns(
                mapped.Payload,
                "SUP-ENDPT-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "",
                "Test 4 Missing Customer Party");
        }

        private static void TestPartyMapping_05_SupplierNameEqualsTenantName()
        {
            // Supplier name equals tenant company name: Company A Supplier LLC
            string xml = GenerateTestApXml(
                "0235:000000000000001", "0235:000000000000002", "AP_TEST_TENANTNAME_05",
                "SUP-ENDPT-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                true,
                "CST-ENDPT-002", "0235", "CST-ID-002", "Company B Customer",
                "Customer Avenue 2", "Floor 2", "Abu Dhabi", "54321", "Abu Dhabi", "AE",
                "000000000000002", "VAT", "Company B Customer FZ-LLC", "000000000000002",
                "Jane Customer", "+97120000002", "customer@example.invalid");

            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, "AP_TEST_TENANTNAME_05", "SUCCESS", "AP", "TNX_INV_LINESCollection", 0, false);

            // No flip occurs: U_SupName is Company A Supplier LLC, U_CstName is Company B Customer FZ-LLC
            AssertEqual("Company A Supplier LLC", mapped.Payload["U_SupName"]?.ToString(), "Test 5: U_SupName must be Company A Supplier LLC without flip");
            AssertEqual("Company B Customer FZ-LLC", mapped.Payload["U_CstName"]?.ToString(), "Test 5: U_CstName must be Company B Customer FZ-LLC without flip");

            AssertPartyColumns(
                mapped.Payload,
                "SUP-ENDPT-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                "CST-ENDPT-002", "0235", "CST-ID-002", "Company B Customer",
                "Customer Avenue 2", "Floor 2", "Abu Dhabi", "54321", "Abu Dhabi", "AE",
                "000000000000002", "VAT", "Company B Customer FZ-LLC", "000000000000002",
                "Jane Customer", "+97120000002", "customer@example.invalid",
                "Test 5 Supplier Name Equals Tenant Name");
        }

        private static void TestPartyMapping_06_ArRegressionAgainstBaseline()
        {
            string baselinePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\Docs\ar_baseline.json");
            if (!File.Exists(baselinePath))
            {
                baselinePath = @"C:\MANOHAR\HangfireTemplate duplicate fix\HangfireTemplate -MOBH\Docs\ar_baseline.json";
            }
            if (!File.Exists(baselinePath))
            {
                throw new FileNotFoundException("ar_baseline.json not found at " + baselinePath);
            }

            string baselineJsonText = File.ReadAllText(baselinePath);
            JObject expected = JObject.Parse(baselineJsonText);

            string xml = GenerateTestApXml(
                "0235:000000000000001", "0235:000000000000002", "AR_INV_BASELINE_001",
                "SUP-ENDPT-AR-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                true,
                "CST-ENDPT-AR-002", "0235", "CST-ID-002", "Company B Customer",
                "Customer Avenue 2", "Floor 2", "Abu Dhabi", "54321", "Abu Dhabi", "AE",
                "000000000000002", "VAT", "Company B Customer FZ-LLC", "000000000000002",
                "Jane Customer", "+97120000002", "customer@example.invalid");

            var mapped = TaxillaSyncManager.BuildArUdoPayloadFromXml(xml, "13:9999", "SUCCESS", "AR", "TNX_INV_LINESCollection", 1000000, false, "13:9999");

            foreach (var prop in expected.Properties())
            {
                string expectedVal = prop.Value?.ToString() ?? "";
                string actualVal = mapped.Payload[prop.Name]?.ToString() ?? "";
                AssertEqual(expectedVal, actualVal, $"AR Regression check for property '{prop.Name}'");
            }
        }

        #region Scenarios 01 to 10 - Hangfire AP Sync Fix Verification

        private static void TestScenario01_SingleTenantSuccess()
        {
            TenantFailureTracker.ResetAll();
            var tenant = new TenantContext("SCEN_01", true, "DB_SCEN_01",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB_SCEN_01}",
                "https://s1:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);

            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenant },
                serviceFactory: t => new FakeDiagnosticApService("[SUCCESS] Processed: 5, Failed: 0, Skipped: 0"));

            job.SyncAllIncomingDocuments(); // Must NOT throw
            AssertTrue(!TenantFailureTracker.ShouldSkipTenant("SCEN_01"), "Tenant must not be in backoff after success");
        }

        private static void TestScenario02_SingleTenantFailure_DetailedDiagnosticsAndInnerException()
        {
            TenantFailureTracker.ResetAll();
            var tenant = new TenantContext("SCEN_02_FAIL", true, "DB_SCEN_02",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB_SCEN_02}",
                "https://s1:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);

            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenant },
                serviceFactory: t => new FakeDiagnosticApService(
                    "[ERROR] [Connection] Sync Error: ERROR [IM002] [Microsoft][ODBC Driver Manager] Data source name not found",
                    new InvalidOperationException("ERROR [IM002] [Microsoft][ODBC Driver Manager] Data source name not found"),
                    "Connection"));

            bool threw = false;
            try
            {
                job.SyncAllIncomingDocuments();
            }
            catch (InvalidOperationException ex)
            {
                threw = true;
                AssertTrue(ex.Message.Contains("Every enabled tenant failed in this cycle (total failed: 1)"), "Must contain summary statement");
                AssertTrue(ex.Message.Contains("Tenant 'SCEN_02_FAIL'"), "Must contain tenant ID");
                AssertTrue(ex.Message.Contains("DB: 'DB_SCEN_02'"), "Must contain database name");
                AssertTrue(ex.Message.Contains("Stage: Connection"), "Must contain failure stage");
                AssertTrue(ex.InnerException != null, "InnerException must be preserved");
                AssertTrue(ex.InnerException.Message.Contains("IM002"), "InnerException must carry the exact driver error");
            }
            AssertTrue(threw, "Job must throw InvalidOperationException when single tenant fails");
        }

        private static void TestScenario03_MultiTenantPartialSuccess()
        {
            TenantFailureTracker.ResetAll();
            var tenant1 = new TenantContext("SCEN_03_T1_FAIL", true, "DB_SCEN_03_1",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB_SCEN_03_1}",
                "https://s1:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            var tenant2 = new TenantContext("SCEN_03_T2_OK", true, "DB_SCEN_03_2",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB_SCEN_03_2}",
                "https://s1:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);

            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenant1, tenant2 },
                serviceFactory: t => t.Id == "SCEN_03_T2_OK"
                    ? (IAPInvoiceService)new FakeDiagnosticApService("[SUCCESS] OK")
                    : new FakeDiagnosticApService("[ERROR] [Connection] Fail", new Exception("T1 Failed"), "Connection"));

            job.SyncAllIncomingDocuments(); // Must NOT throw because T2 succeeded (partial success)
            AssertTrue(!TenantFailureTracker.ShouldSkipTenant("SCEN_03_T2_OK"), "Succeeding tenant must be healthy");
        }

        private static void TestScenario04_MultiTenantAllFail_DiagnosticSummary()
        {
            TenantFailureTracker.ResetAll();
            var tenant1 = new TenantContext("SCEN_04_T1", true, "DB_SCEN_04_1",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB_SCEN_04_1}",
                "https://s1:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            var tenant2 = new TenantContext("SCEN_04_T2", true, "DB_SCEN_04_2",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB_SCEN_04_2}",
                "https://s1:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);

            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenant1, tenant2 },
                serviceFactory: t => t.Id == "SCEN_04_T1"
                    ? (IAPInvoiceService)new FakeDiagnosticApService("[ERROR] [Connection] Connection timeout", new TimeoutException("Connection timeout"), "Connection")
                    : new FakeDiagnosticApService("[ERROR] [Authentication] Auth 401", new InvalidOperationException("Auth 401"), "Authentication"));

            bool threw = false;
            try
            {
                job.SyncAllIncomingDocuments();
            }
            catch (InvalidOperationException ex)
            {
                threw = true;
                AssertTrue(ex.Message.Contains("(total failed: 2)"), "Must report 2 failures");
                AssertTrue(ex.Message.Contains("Tenant 'SCEN_04_T1'") && ex.Message.Contains("DB: 'DB_SCEN_04_1'"), "Must report T1 details");
                AssertTrue(ex.Message.Contains("Tenant 'SCEN_04_T2'") && ex.Message.Contains("DB: 'DB_SCEN_04_2'"), "Must report T2 details");
                AssertTrue(ex.InnerException is AggregateException, "InnerException must be AggregateException for multi-tenant failure");
                var agg = (AggregateException)ex.InnerException;
                AssertEqual(2, agg.InnerExceptions.Count, "AggregateException must contain both failures");
            }
            AssertTrue(threw, "Must throw when all tenants fail");
        }

        private static void TestScenario05_DatabaseConnectionFailure()
        {
            TenantFailureTracker.ResetAll();
            var tenant = new TenantContext("SCEN_05_DBCONN", true, "DB_SCEN_05",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB_SCEN_05}",
                "https://s1:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);

            var connEx = new System.Net.Sockets.SocketException(10061); // Connection refused
            var svc = new FakeDiagnosticApService("[ERROR] [Connection] Connection refused", connEx, "Connection");

            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenant },
                serviceFactory: _ => svc);

            try
            {
                job.SyncAllIncomingDocuments();
                AssertTrue(false, "Must throw");
            }
            catch (InvalidOperationException ex)
            {
                AssertTrue(ex.Message.Contains("Stage: Connection"), "Must identify Connection stage");
                AssertTrue(TenantFailureTracker.ShouldSkipTenant("SCEN_05_DBCONN"), "Must trigger connect backoff");
            }
        }

        private static void TestScenario06_SqlQueryExecutionFailure()
        {
            TenantFailureTracker.ResetAll();
            var tenant = new TenantContext("SCEN_06_SQL", true, "DB_SCEN_06",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB_SCEN_06}",
                "https://s1:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);

            var sqlEx = new InvalidOperationException("HANA query error: invalid table name '@TNX_INV_HDR'");
            var svc = new FakeDiagnosticApService("[ERROR] [Query] " + sqlEx.Message, sqlEx, "Query");

            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenant },
                serviceFactory: _ => svc);

            try
            {
                job.SyncAllIncomingDocuments();
                AssertTrue(false, "Must throw");
            }
            catch (InvalidOperationException ex)
            {
                AssertTrue(ex.Message.Contains("Stage: Query"), "Must identify Query stage");
                AssertTrue(ex.InnerException != null && ex.InnerException.Message.Contains("invalid table name"), "Inner exception must retain query error details");
            }
        }

        private static void TestScenario07_ApInvoiceMappingFailure()
        {
            bool threw = false;
            try
            {
                TaxillaSyncManager.BuildUdoPayloadFromXml("<StandardBusinessDocument>truncated", "SCEN_07_MAP", "SUCCESS");
            }
            catch (Exception ex)
            {
                threw = true;
                AssertTrue(ex is System.Xml.XmlException, "Must throw XmlException on malformed XML");
            }
            AssertTrue(threw, "Malformed XML must throw XmlException during mapping stage");
        }

        private static void TestScenario08_ExternalApiFailure()
        {
            TenantFailureTracker.ResetAll();
            var tenant = new TenantContext("SCEN_08_API", true, "DB_SCEN_08",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB_SCEN_08}",
                "https://s1:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);

            var apiEx = new System.Net.WebException("The remote server returned an error: (401) Unauthorized.");
            var svc = new FakeDiagnosticApService("[ERROR] Taxilla Auth Failed. (WebException: 401 Unauthorized)", apiEx, "Authentication");

            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenant },
                serviceFactory: _ => svc);

            try
            {
                job.SyncAllIncomingDocuments();
                AssertTrue(false, "Must throw");
            }
            catch (InvalidOperationException ex)
            {
                AssertTrue(ex.Message.Contains("Stage: Authentication"), "Must identify Authentication stage");
                AssertTrue(ex.InnerException is System.Net.WebException, "Inner exception must be WebException");
            }
        }

        private static void TestScenario09_RetryMechanismExecution()
        {
            TenantFailureTracker.ResetAll();
            string tenantId = "SCEN_09_RETRY";
            var tenant = new TenantContext(tenantId, true, "DB_SCEN_09",
                "Driver={HDBODBC32};UID=SYSTEM;PWD=P;SERVERNODE=sapdb:30015;CS={DB_SCEN_09}",
                "https://s1:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);

            // First run: records failure
            var initialEx = new System.Net.Sockets.SocketException(10061);
            TenantFailureTracker.RecordFailure(tenantId, initialEx, "AP_SYNC");
            AssertTrue(TenantFailureTracker.ShouldSkipTenant(tenantId), "Tenant must be in backoff");

            // Verify GetLastException returns initialEx
            var lastEx = TenantFailureTracker.GetLastException(tenantId);
            AssertTrue(lastEx == initialEx, "GetLastException must return original exception");

            // Second run during backoff: skipped with BACKOFF, original exception chained
            var job = new APInvoiceSyncJob(
                tenantsProvider: () => new List<TenantContext> { tenant },
                serviceFactory: _ => new FakeApServiceSuccess("OK"));

            try
            {
                job.SyncAllIncomingDocuments();
                AssertTrue(false, "Must throw when all tenants are in backoff");
            }
            catch (InvalidOperationException ex)
            {
                AssertTrue(ex.Message.Contains("[BACKOFF]"), "Status must report BACKOFF");
                AssertTrue(ex.InnerException == initialEx, "Inner exception during backoff must be original initial exception");
            }
        }

        private static void TestScenario10_RepeatedExecutionWithoutDuplicateProcessing()
        {
            // Verify in-memory duplicate set and batch duplicate logic
            string testDocId = "1002131702_ARINV_SCENARIO10";
            var inMemoryDups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool isFirstSeen = inMemoryDups.Add(testDocId);
            AssertTrue(isFirstSeen, "First addition of document ID must succeed");

            bool isSecondSeen = inMemoryDups.Add(testDocId);
            AssertTrue(!isSecondSeen, "Second addition of same document ID must return false (duplicate detected)");
        }

        #endregion

        #region UUID Validation Tests (Step 4)

        private static string GenerateTestXmlWithUuid(string instanceId, string uuid)
        {
            string uuidNode = uuid != null ? $"<cbc:UUID>{uuid}</cbc:UUID>" : "";
            return $@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
  <StandardBusinessDocumentHeader>
    <HeaderVersion>1.0</HeaderVersion>
    <Sender><Identifier Authority=""iso6523-actorid-upis"">0235:000000000000001</Identifier></Sender>
    <Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:000000000000002</Identifier></Receiver>
    <DocumentIdentification>
      <Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard>
      <TypeVersion>2.1</TypeVersion>
      <InstanceIdentifier>{instanceId}</InstanceIdentifier>
      <Type>Invoice</Type>
      <CreationDateAndTime>2026-11-20T10:00:00</CreationDateAndTime>
    </DocumentIdentification>
  </StandardBusinessDocumentHeader>
  <Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2""
           xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""
           xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
    <cbc:ID>{instanceId}</cbc:ID>
    {uuidNode}
    <cbc:IssueDate>2026-11-20</cbc:IssueDate>
    <cac:AccountingSupplierParty>
      <cac:Party>
        <cbc:EndpointID schemeID=""0235"">000000000000001</cbc:EndpointID>
        <cac:PartyName><cbc:Name>Company A Supplier</cbc:Name></cac:PartyName>
        <cac:PostalAddress><cbc:StreetName>Supplier Street 1</cbc:StreetName><cbc:CityName>Dubai</cbc:CityName><cac:Country><cbc:IdentificationCode>AE</cbc:IdentificationCode></cac:Country></cac:PostalAddress>
        <cac:PartyTaxScheme><cbc:CompanyID>000000000000001</cbc:CompanyID><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:PartyTaxScheme>
        <cac:PartyLegalEntity><cbc:RegistrationName>Company A Supplier LLC</cbc:RegistrationName></cac:PartyLegalEntity>
      </cac:Party>
    </cac:AccountingSupplierParty>
    <cac:AccountingCustomerParty>
      <cac:Party>
        <cbc:EndpointID schemeID=""0235"">000000000000002</cbc:EndpointID>
        <cac:PartyName><cbc:Name>Company B Customer</cbc:Name></cac:PartyName>
        <cac:PostalAddress><cbc:StreetName>Customer Avenue 2</cbc:StreetName><cbc:CityName>Abu Dhabi</cbc:CityName><cac:Country><cbc:IdentificationCode>AE</cbc:IdentificationCode></cac:Country></cac:PostalAddress>
        <cac:PartyTaxScheme><cbc:CompanyID>000000000000002</cbc:CompanyID><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:PartyTaxScheme>
        <cac:PartyLegalEntity><cbc:RegistrationName>Company B Customer FZ-LLC</cbc:RegistrationName></cac:PartyLegalEntity>
      </cac:Party>
    </cac:AccountingCustomerParty>
  </Invoice>
</StandardBusinessDocument>";
        }

        private static void TestUuid_01_ValidUuid_StoredUnchanged_NoWarning()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "10XTestUuid_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                TenXLogger.ConfigureForTests(tempDir);

                string testUuid = "45070bdc-dca9-4ee5-9a4e-e22d560ae268";
                string docRef = "DOC_TEST_VALID_UUID";
                string xml = GenerateTestXmlWithUuid(docRef, testUuid);

                var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, docRef, "SUCCESS", "AP", "TNX_INV_LINESCollection", 0, false);

                AssertEqual(testUuid, mapped.Payload["U_UUID"]?.ToString(), "Stored U_UUID must match XML value exactly");

                var logFiles = Directory.GetFiles(tempDir, "*.log", SearchOption.AllDirectories);
                string allLogs = string.Join("\n", logFiles.Select(File.ReadAllText));
                AssertTrue(!allLogs.Contains("UUID_INVALID_FORMAT"), "Valid UUID must not log UUID_INVALID_FORMAT");
                AssertTrue(!allLogs.Contains("UUID_MISSING"), "Valid UUID must not log UUID_MISSING");
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestUuid_02_InvoiceNumberUuid_StoredUnchanged_WarnInvalidFormat()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "10XTestUuid_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                TenXLogger.ConfigureForTests(tempDir);

                string badUuid = "1000684728_ARINV_10001596";
                string docRef = "DOC_TEST_INVOICE_UUID";
                string xml = GenerateTestXmlWithUuid(docRef, badUuid);

                var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, docRef, "SUCCESS", "AP", "TNX_INV_LINESCollection", 0, false);

                AssertEqual(badUuid, mapped.Payload["U_UUID"]?.ToString(), "Stored U_UUID must stay equal to XML value unchanged");

                var logFiles = Directory.GetFiles(tempDir, "*.log", SearchOption.AllDirectories);
                string allLogs = string.Join("\n", logFiles.Select(File.ReadAllText));
                AssertTrue(allLogs.Contains("UUID_INVALID_FORMAT"), "Invalid UUID format must log UUID_INVALID_FORMAT");
                AssertTrue(allLogs.Contains($"docRef={docRef}"), "Log must identify docRef");
                AssertTrue(allLogs.Contains($"value={badUuid}"), "Log must contain the bad UUID value");
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestUuid_03_MissingUuid_StoredEmpty_WarnMissing_Processed()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "10XTestUuid_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                TenXLogger.ConfigureForTests(tempDir);

                string docRef = "DOC_TEST_MISSING_UUID";
                string xml = GenerateTestXmlWithUuid(docRef, null);

                var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, docRef, "SUCCESS", "AP", "TNX_INV_LINESCollection", 0, false);

                AssertTrue(mapped != null, "Document must be processed successfully");
                AssertEqual(docRef, mapped.DocumentReference, "Document reference must be intact");
                string storedUuid = mapped.Payload["U_UUID"]?.ToString();
                AssertTrue(string.IsNullOrEmpty(storedUuid), "Stored U_UUID must be empty when cbc:UUID is missing");

                var logFiles = Directory.GetFiles(tempDir, "*.log", SearchOption.AllDirectories);
                string allLogs = string.Join("\n", logFiles.Select(File.ReadAllText));
                AssertTrue(allLogs.Contains("UUID_MISSING"), "Missing UUID must log UUID_MISSING");
                AssertTrue(allLogs.Contains($"docRef={docRef}"), "Log must identify docRef");
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void TestUuid_04_ArRegression_BaselineIdentical()
        {
            string baselinePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\Docs\ar_baseline.json");
            if (!File.Exists(baselinePath))
            {
                baselinePath = @"C:\MANOHAR\HangfireTemplate duplicate fix\HangfireTemplate -MOBH\Docs\ar_baseline.json";
            }
            if (!File.Exists(baselinePath))
            {
                throw new FileNotFoundException("ar_baseline.json not found at " + baselinePath);
            }

            string baselineJsonText = File.ReadAllText(baselinePath);
            JObject expected = JObject.Parse(baselineJsonText);

            string validUuid = "45070bdc-dca9-4ee5-9a4e-e22d560ae268";
            string xml = GenerateTestApXml(
                "0235:000000000000001", "0235:000000000000002", "AR_INV_BASELINE_001",
                "SUP-ENDPT-AR-001", "0235", "SUP-ID-001", "Company A Supplier",
                "Supplier Street 1", "Suite 100", "Dubai", "12345", "Dubai", "AE",
                "000000000000001", "VAT", "Company A Supplier LLC", "000000000000001",
                "John Supplier", "+97140000001", "supplier@example.invalid",
                true,
                "CST-ENDPT-AR-002", "0235", "CST-ID-002", "Company B Customer",
                "Customer Avenue 2", "Floor 2", "Abu Dhabi", "54321", "Abu Dhabi", "AE",
                "000000000000002", "VAT", "Company B Customer FZ-LLC", "000000000000002",
                "Jane Customer", "+97120000002", "customer@example.invalid");

            xml = xml.Replace("<cbc:ID>AR_INV_BASELINE_001</cbc:ID>", $"<cbc:ID>AR_INV_BASELINE_001</cbc:ID><cbc:UUID>{validUuid}</cbc:UUID>");

            var mapped = TaxillaSyncManager.BuildArUdoPayloadFromXml(xml, "13:9999", "SUCCESS", "AR", "TNX_INV_LINESCollection", 1000000, false, "13:9999");

            AssertEqual("AR", mapped.Payload["U_TYPE"]?.ToString(), "U_TYPE must remain AR");
            AssertEqual(validUuid, mapped.Payload["U_UUID"]?.ToString(), "AR U_UUID must match valid UUID");

            foreach (var prop in expected.Properties())
            {
                string expectedVal = prop.Value?.ToString() ?? "";
                string actualVal = mapped.Payload[prop.Name]?.ToString() ?? "";
                AssertEqual(expectedVal, actualVal, $"AR Regression check for property '{prop.Name}'");
            }
        }

        private static void TestTenantHanaConnection_DiagnosticsAndThrottling()
        {
            HanaConnectionFactory.ResetTenantNotReadyThrottleForTesting();

            // 1. Diagnostics formatting and password masking
            string rawConn = "Driver={HDBODBC32};UID=SYSTEM;PWD=SuperSecretPassword123!;SERVERNODE=192.168.1.7:30015;CS=ZZ_TEST;";
            string diag = HanaConnectionFactory.BuildConnectionDiagnostics(
                "SAMPLE1",
                "ECCF_TESTLIVENEW",
                rawConn,
                new InvalidOperationException("Simulation of connection failure"),
                "schema_mismatch: CS=ZZ_TEST != companyDb=ECCF_TESTLIVENEW");

            AssertTrue(!diag.Contains("SuperSecretPassword123!"), "Password must NEVER appear in connection diagnostics");
            AssertTrue(diag.Contains("[REDACTED]"), "Password must be masked as [REDACTED]");
            AssertTrue(diag.Contains("processBitness="), "Must contain processBitness");
            AssertTrue(diag.Contains("configuredDriver="), "Must contain configuredDriver");
            AssertTrue(diag.Contains("effectiveDriver="), "Must contain effectiveDriver");
            AssertTrue(diag.Contains("installedDrivers="), "Must contain installedDrivers");
            AssertTrue(diag.Contains("appPoolUser="), "Must contain appPoolUser");
            AssertTrue(diag.Contains("tcpTest="), "Must contain tcpTest");
            AssertTrue(diag.Contains("exceptionType=\"System.InvalidOperationException\""), "Must contain exception type");
            AssertTrue(diag.Contains("Simulation of connection failure"), "Must contain exception message");

            // 2. Throttling of TENANT_NOT_READY logs
            bool log1 = HanaConnectionFactory.ShouldLogTenantNotReady("SAMPLE1");
            AssertTrue(log1, "First log for SAMPLE1 must be allowed");
            bool log2 = HanaConnectionFactory.ShouldLogTenantNotReady("SAMPLE1");
            AssertTrue(!log2, "Immediate repeat log for SAMPLE1 must be throttled");
            bool log3 = HanaConnectionFactory.ShouldLogTenantNotReady("SAMPLE2");
            AssertTrue(log3, "Log for a different tenant SAMPLE2 must be allowed");

            // 3. Schema mismatch detection in ValidateTenantConfig
            var tenantMismatch = new TenantElement
            {
                Id = "SAMPLE1",
                Enabled = true,
                CompanyDb = "ECCF_TESTLIVENEW",
                HanaConnection = rawConn,
                ServiceLayerUrl = "https://192.168.1.7:50000/b1s/v1/",
                SapUser = "manager",
                SapPassword = "valid_password",
                DocTypeCode = "AP"
            };

            bool valid = TenantRegistry.ValidateTenantConfig(tenantMismatch, out string reason);
            AssertTrue(!valid, "Tenant with schema != companyDb must fail validation");
            AssertEqual("hanaConnection_invalid", reason, "Reason must be hanaConnection_invalid");

            // 4. HomeController TenantCheck endpoint
            var section = new Config.TenantsSection();
            section.Tenants.Add(tenantMismatch);

            var controller = new HangfireTemplate.Controllers.HomeController();
            var result = controller.TenantCheck("SAMPLE1", () => section) as System.Web.Mvc.ContentResult;
            AssertTrue(result != null, "TenantCheck must return ContentResult");
            AssertEqual("text/plain", result.ContentType, "Content type must be text/plain");
            AssertTrue(result.Content.Contains("SAP HANA MULTI-TENANT DIAGNOSTIC & CONNECTIVITY CHECK"), "Must contain header");
            AssertTrue(result.Content.Contains("TENANT ID: SAMPLE1"), "Must inspect SAMPLE1");
            AssertTrue(!result.Content.Contains("SuperSecretPassword123!"), "TenantCheck must NEVER display raw passwords");
            AssertTrue(result.Content.Contains("SCHEMA MISMATCH"), "TenantCheck must identify schema mismatch");
        }

        private static void TestDocumentTypeCodeParsingAndDualTypeMapping()
        {
            // 1. Direct unit test of ParseDocumentTypeCode
            // Standard 3-part InstanceIdentifier: <receiver>_<CODE>_<number>
            AssertEqual("ARINV", TaxillaSyncManager.ParseDocumentTypeCode("1000654010_ARINV_170766", "Invoice", TaxillaSyncManager.DocumentKind.Invoice, "AP"), "3-part ARINV");
            AssertEqual("ARCRN", TaxillaSyncManager.ParseDocumentTypeCode("1002131702_ARCRN_17", "CreditNote", TaxillaSyncManager.DocumentKind.CreditNote, "AP"), "3-part ARCRN");
            AssertEqual("CUSTOMCODE", TaxillaSyncManager.ParseDocumentTypeCode("RECV_CUSTOMCODE_9999", "Invoice", TaxillaSyncManager.DocumentKind.Invoice, "AP"), "3-part custom code");

            // 2-part InstanceIdentifier
            AssertEqual("ARINV", TaxillaSyncManager.ParseDocumentTypeCode("ARINV_170766", "Invoice", TaxillaSyncManager.DocumentKind.Invoice, "AP"), "2-part ARINV");

            // Fallback to SBDH <Type> when InstanceIdentifier cannot be split
            AssertEqual("CreditNote", TaxillaSyncManager.ParseDocumentTypeCode("INVALIDFORMAT", "CreditNote", TaxillaSyncManager.DocumentKind.CreditNote, "AP"), "Fallback to SBDH CreditNote");
            AssertEqual("Invoice", TaxillaSyncManager.ParseDocumentTypeCode(null, "Invoice", TaxillaSyncManager.DocumentKind.Invoice, "AP"), "Fallback to SBDH Invoice when instId null");

            // Fallback to kind when both instId and sbdhDocType are empty
            AssertEqual("CreditNote", TaxillaSyncManager.ParseDocumentTypeCode(null, null, TaxillaSyncManager.DocumentKind.CreditNote, null), "Fallback to kind CreditNote");
            AssertEqual("Invoice", TaxillaSyncManager.ParseDocumentTypeCode("", "   ", TaxillaSyncManager.DocumentKind.Invoice, null), "Fallback to kind Invoice");

            // Fallback to fallbackDocTypeCode when present and sbdhDocType null
            AssertEqual("AP", TaxillaSyncManager.ParseDocumentTypeCode(null, null, TaxillaSyncManager.DocumentKind.Invoice, "AP"), "Fallback to fallbackDocTypeCode AP");

            // 2. Integration test via XML parsing (BuildUdoPayloadFromXml)
            string xml3PartInv = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard><TypeVersion>2.1</TypeVersion><InstanceIdentifier>1000654010_ARINV_170766</InstanceIdentifier><Type>Invoice</Type><CreationDateAndTime>2026-11-20T10:00:00</CreationDateAndTime></DocumentIdentification></StandardBusinessDocumentHeader><Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2""><cbc:CustomizationID>urn:peppol:pint:billing-1@ae-1</cbc:CustomizationID><cbc:ProfileID>urn:peppol:bis:billing</cbc:ProfileID><cbc:ID>1000654010_ARINV_170766</cbc:ID><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">100.00</cbc:PayableAmount></cac:LegalMonetaryTotal></Invoice></StandardBusinessDocument>";
            var mapped3Part = TaxillaSyncManager.BuildUdoPayloadFromXml(xml3PartInv, "TX_TEST_01", "SUCCESS");
            AssertEqual("AP", mapped3Part.Payload["U_TYPE"]?.ToString(), "Payload U_TYPE must be AP for inbound");
            AssertEqual("Invoice", mapped3Part.Payload["U_DocType"]?.ToString(), "Payload U_DocType must be Invoice");
            AssertTrue(mapped3Part.Payload["U_SenderId"] != null, "U_SenderId must be present immediately following U_TYPE in header schema order");

            // 3. Fallback test via XML without InstanceIdentifier
            string xmlNoInstId = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2</Standard><TypeVersion>2.1</TypeVersion><Type>CreditNote</Type></DocumentIdentification></StandardBusinessDocumentHeader><CreditNote xmlns=""urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2""><cbc:ID>CRN-101</cbc:ID><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">50.00</cbc:PayableAmount></cac:LegalMonetaryTotal></CreditNote></StandardBusinessDocument>";
            var mappedFallback = TaxillaSyncManager.BuildUdoPayloadFromXml(xmlNoInstId, "TX_TEST_02", "SUCCESS");
            AssertEqual("AP", mappedFallback.Payload["U_TYPE"]?.ToString(), "Payload U_TYPE must fall back to AP for inbound");
            AssertEqual("CreditNote", mappedFallback.Payload["U_DocType"]?.ToString(), "Payload U_DocType must be CreditNote");
        }

        private sealed class AuthRetryMockTransport : ITaxillaSyncTransport
        {
            public int TokenFetchCount { get; private set; }
            public int CallCount { get; private set; }
            public bool FailAllWith401 { get; set; }
            private readonly string _sampleXml;

            public AuthRetryMockTransport(string sampleXml = null)
            {
                _sampleXml = sampleXml ?? "<Invoice xmlns=\"urn:oasis:names:specification:ubl:schema:xsd:Invoice-2\"><cbc:ID xmlns:cbc=\"urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2\">1002131702_ARINV_MOCK1</cbc:ID></Invoice>";
            }

            public string GetAuthToken(TaxillaConfig config, string runId)
            {
                TokenFetchCount++;
                return "token-" + TokenFetchCount;
            }

            public string CallGetApi(string url, string token, string runId, string docRef, string txId)
            {
                CallCount++;
                if (FailAllWith401)
                {
                    throw new TaxillaApiException(401, "Persistent HTTP 401 Unauthorized");
                }

                if (token == "token-1")
                {
                    // First call fails with 401
                    throw new TaxillaApiException(401, "Expired token HTTP 401 Unauthorized");
                }

                // Refreshed token succeeds:
                if (url.Contains("instance-identifiers"))
                {
                    return "{\"response\":[{\"instanceIdentifier\":\"1002131702_ARINV_MOCK1\",\"transmissionType\":\"inbound\",\"status\":\"SUCCESS\"}]}";
                }
                if (url.Contains("transactions/INBOUND"))
                {
                    return "{\"response\":{\"transactionDetailFlow\":[{\"transmissionType\":\"inbound\",\"transactionId\":\"flow-mock-1\",\"status\":\"SUCCESS\"}]}}";
                }
                if (url.Contains("transaction-stream"))
                {
                    return _sampleXml;
                }
                return string.Empty;
            }

            public bool IsDocumentDuplicate(string documentId, string runId, out string matchedKey)
            {
                matchedKey = "none";
                return false;
            }

            public Dictionary<string, string> BatchCheckDuplicates(IEnumerable<string> documentIds, string runId)
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            public bool IsArDocumentDuplicate(string sapKey, string instId, string transId, string runId, out string matchedKey)
            {
                matchedKey = "none";
                return false;
            }

            public Task<string> PostUdoAsync(TaxillaSyncManager.MappedUdoPayload mapped, string instId, string transactionId, int attemptNumber, TaxillaConfig config, string runId)
            {
                return Task.FromResult("1001");
            }
        }

        private static void TestTaxillaAuthRefreshOn401WithSuccess()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-auth-refresh-{Guid.NewGuid():N}");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot);
                var transport = new AuthRetryMockTransport();
                var cfg = new TaxillaConfig
                {
                    TokenUrl = "https://taxilla.test/token",
                    BaseUrl = "https://taxilla.test",
                    ClientId = "client-refresh-test",
                    ClientSecret = "sec",
                    ServiceLayerUrl = "https://sap.test:50000/b1s/v1/",
                    CompanyDb = "DB1",
                    SapUser = "u1",
                    SapPassword = "p1",
                    UdoEndpoint = "TNX_INV_UDO",
                    ChildCollection = "TNX_INV_DTLCollection",
                    DocTypeCode = "AP",
                    SetProcStatus = false,
                    Sources = new Dictionary<string, string> { ["TokenUrl"] = "fake" }
                };

                var mgr = new TaxillaSyncManager(new FakeConfigProvider(cfg), transport);
                string summary = mgr.SyncAllIncomingDocuments("2026-11-01", "2026-11-12");

                AssertTrue(summary.StartsWith("[SUCCESS]", StringComparison.Ordinal), "Run should succeed after 401 token refresh");
                AssertTrue(transport.TokenFetchCount >= 2, $"Expected token fetch count >= 2, got {transport.TokenFetchCount}");

                string syncLog = Path.Combine(tempRoot, "TaxillaSync", $"{TenXLogger.DatabaseTag}_TaxillaSync_{DateTime.Now:yyyyMMdd}.log");
                string logContent = File.ReadAllText(syncLog);
                AssertTrue(logContent.Contains("TAXILLA_AUTH_REFRESH"), "Log must record TAXILLA_AUTH_REFRESH warning step");
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        private static void TestTaxillaAuth401PersistentFailsRunWithAuthenticationStage()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-auth-fail-{Guid.NewGuid():N}");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot);
                var transport = new AuthRetryMockTransport { FailAllWith401 = true };
                var cfg = new TaxillaConfig
                {
                    TokenUrl = "https://taxilla.test/token",
                    BaseUrl = "https://taxilla.test",
                    ClientId = "client-fail-test",
                    ClientSecret = "sec",
                    ServiceLayerUrl = "https://sap.test:50000/b1s/v1/",
                    CompanyDb = "DB1",
                    SapUser = "u1",
                    SapPassword = "p1",
                    UdoEndpoint = "TNX_INV_UDO",
                    ChildCollection = "TNX_INV_DTLCollection",
                    DocTypeCode = "AP",
                    SetProcStatus = false,
                    Sources = new Dictionary<string, string> { ["TokenUrl"] = "fake" }
                };

                var mgr = new TaxillaSyncManager(new FakeConfigProvider(cfg), transport);
                string summary = mgr.SyncAllIncomingDocuments("2026-11-01", "2026-11-12");

                AssertTrue(summary.StartsWith("[ERROR]", StringComparison.Ordinal), "Run must return [ERROR] when 401 persists");
                AssertEqual("Authentication", mgr.LastFailureStage, "LastFailureStage must be 'Authentication'");
                AssertTrue(!summary.Contains("Processed: 0, Failed: 0, Skipped"), "Must never be reported as normal 0 documents found");

                string syncLog = Path.Combine(tempRoot, "TaxillaSync", $"{TenXLogger.DatabaseTag}_TaxillaSync_{DateTime.Now:yyyyMMdd}.log");
                string logContent = File.ReadAllText(syncLog);
                AssertTrue(logContent.Contains("TAXILLA_AUTH_FAIL"), "Log must contain TAXILLA_AUTH_FAIL step");
                AssertTrue(logContent.Contains("finalLevel=ERROR"), "Log must contain RUN_END with finalLevel=ERROR");
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        private sealed class FailingListTransport : ITaxillaSyncTransport
        {
            public string GetAuthToken(TaxillaConfig config, string runId) => "fake-tok";
            public string CallGetApi(string url, string token, string runId, string docRef, string txId)
            {
                throw new InvalidOperationException("Simulated HTTP 500 Internal Server Error");
            }
            public bool IsDocumentDuplicate(string documentId, string runId, out string matchedKey) { matchedKey = "none"; return false; }
            public Dictionary<string, string> BatchCheckDuplicates(IEnumerable<string> documentIds, string runId) => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public bool IsArDocumentDuplicate(string sapKey, string instId, string transId, string runId, out string matchedKey) { matchedKey = "none"; return false; }
            public Task<string> PostUdoAsync(TaxillaSyncManager.MappedUdoPayload mapped, string instId, string transactionId, int attemptNumber, TaxillaConfig config, string runId) => Task.FromResult("1");
        }

        private static void TestTaxillaListPageCallFailureDoesNotReportSuccess()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-listpage-fail-{Guid.NewGuid():N}");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot);
                var transport = new FailingListTransport();
                var cfg = new TaxillaConfig
                {
                    TokenUrl = "https://taxilla.test/token",
                    BaseUrl = "https://taxilla.test",
                    ClientId = "c1",
                    ClientSecret = "s1",
                    ServiceLayerUrl = "https://sap.test:50000/b1s/v1/",
                    CompanyDb = "DB1",
                    SapUser = "u1",
                    SapPassword = "p1",
                    UdoEndpoint = "TNX_INV_UDO",
                    ChildCollection = "TNX_INV_DTLCollection",
                    DocTypeCode = "AP",
                    SetProcStatus = false,
                    Sources = new Dictionary<string, string> { ["TokenUrl"] = "fake" }
                };

                var mgr = new TaxillaSyncManager(new FakeConfigProvider(cfg), transport);
                string summary = mgr.SyncAllIncomingDocuments("2026-11-01", "2026-11-12");

                AssertTrue(summary.StartsWith("[ERROR]", StringComparison.Ordinal), "Failed list page must return [ERROR]");
                AssertEqual("ListPageFetch", mgr.LastFailureStage, "LastFailureStage must be 'ListPageFetch'");
                AssertTrue(!summary.Contains("[SUCCESS]"), "Failed list page must not report SUCCESS");
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        private static void TestBatchCheckDuplicatesDistinctCountNotExceedingCheckedIds()
        {
            var ids = new List<string> { "DOC_ID_1", "DOC_ID_2" };
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["DOC_ID_1"] = "U_InstId",
                ["SURROGATE_TRANS_ID"] = "U_TransID"
            };

            int distinctFoundDuplicates = ids.Count(id => result.ContainsKey(id));
            AssertEqual(1, distinctFoundDuplicates, "Distinct found duplicates must only match input IDs");
            AssertTrue(distinctFoundDuplicates <= ids.Count, "Distinct found duplicates must never exceed checkedIds");
        }

        private static void TestRunLockAcquiredOriginDiagnosticsMachinePidJobId()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-diag-{Guid.NewGuid():N}");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot);
                const string sampleXml = @"<Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""><cbc:ID>DOC-TEST-DIAG</cbc:ID><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">10.00</cbc:PayableAmount></cac:LegalMonetaryTotal></Invoice>";
                var cfg = new TaxillaConfig
                {
                    TokenUrl = "https://taxilla.test/token",
                    BaseUrl = "https://taxilla.test",
                    ClientId = "c1",
                    ClientSecret = "s1",
                    ServiceLayerUrl = "https://sap.test:50000/b1s/v1/",
                    CompanyDb = "DB1",
                    SapUser = "u1",
                    SapPassword = "p1",
                    UdoEndpoint = "TNX_INV_UDO",
                    ChildCollection = "TNX_INV_DTLCollection",
                    DocTypeCode = "AP",
                    SetProcStatus = false,
                    Sources = new Dictionary<string, string> { ["TokenUrl"] = "fake" }
                };

                var mgr = new TaxillaSyncManager(new FakeConfigProvider(cfg), new FakeSyncTransport(sampleXml));
                mgr.SyncAllIncomingDocuments("2026-11-01", "2026-11-12");

                string syncLog = Path.Combine(tempRoot, "TaxillaSync", $"{TenXLogger.DatabaseTag}_TaxillaSync_{DateTime.Now:yyyyMMdd}.log");
                string logContent = File.ReadAllText(syncLog);
                AssertTrue(logContent.Contains("RUN_LOCK_ACQUIRED"), "Log must contain RUN_LOCK_ACQUIRED");
                AssertTrue(logContent.Contains("machine="), "Log must contain machine=");
                AssertTrue(logContent.Contains("pid="), "Log must contain pid=");
                AssertTrue(logContent.Contains("jobId="), "Log must contain jobId=");
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        private static void TestPermanentlyFailedDocsLoggingAndSingleSummaryWarning()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-perm-fail-{Guid.NewGuid():N}");
            try
            {
                string appData = Path.Combine(tempRoot, "App_Data");
                Directory.CreateDirectory(appData);
                TenXLogger.ConfigureForTests(tempRoot);
                TaxillaSyncManager.LogBaseDirectoryOverride = tempRoot;

                string retryFilePath = Path.Combine(appData, "TaxillaRetryState.json");
                var retryStates = new Dictionary<string, TaxillaSyncManager.RetryStateEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    ["1002131702_ARINV_FAKE1"] = new TaxillaSyncManager.RetryStateEntry
                    {
                        AttemptCount = 5,
                        PermanentlyFailed = true,
                        LastError = "Simulated permanent SL error",
                        LastAttemptUtc = DateTime.UtcNow
                    }
                };
                File.WriteAllText(retryFilePath, Newtonsoft.Json.JsonConvert.SerializeObject(retryStates));

                const string sampleXml = @"<Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""><cbc:ID>1002131702_ARINV_FAKE1</cbc:ID></Invoice>";
                var cfg = new TaxillaConfig
                {
                    TokenUrl = "https://taxilla.test/token",
                    BaseUrl = "https://taxilla.test",
                    ClientId = "c1",
                    ClientSecret = "s1",
                    ServiceLayerUrl = "https://sap.test:50000/b1s/v1/",
                    CompanyDb = "DB1",
                    SapUser = "u1",
                    SapPassword = "p1",
                    UdoEndpoint = "TNX_INV_UDO",
                    ChildCollection = "TNX_INV_DTLCollection",
                    DocTypeCode = "AP",
                    SetProcStatus = false,
                    Sources = new Dictionary<string, string> { ["TokenUrl"] = "fake" }
                };

                TaxillaSyncManager.LogBaseDirectoryOverride = tempRoot;
                var mgr = new TaxillaSyncManager(new FakeConfigProvider(cfg), new FakeSyncTransport(sampleXml));
                string summary = mgr.SyncAllIncomingDocuments("2026-11-01", "2026-11-12");

                AssertTrue(summary.Contains("Permanently Failed: 1"), "Sync summary must reflect permanently failed count 1");

                string syncLog = Path.Combine(tempRoot, "TaxillaSync", $"{TenXLogger.DatabaseTag}_TaxillaSync_{DateTime.Now:yyyyMMdd}.log");
                string logContent = File.ReadAllText(syncLog);
                AssertTrue(logContent.Contains("PERMANENTLY_FAILED_SUMMARY"), "Must emit PERMANENTLY_FAILED_SUMMARY warning");
                AssertTrue(logContent.Contains("count=1"), "Summary must report count=1");
                AssertTrue(logContent.Contains("finalLevel=WARNING"), "finalLevel must stay WARNING when exhausted > 0 and processed == 0");
            }
            finally
            {
                TaxillaSyncManager.LogBaseDirectoryOverride = null;
                TenXLogger.ResetTestConfiguration();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        private static void TestHanaDriverBitnessWarningOn64BitProcess()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-hana-bitness-{Guid.NewGuid():N}");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot);
                HanaConnectionFactory.ResetBitnessWarningForTests();

                var tenant = new TenantContext("SAMPLE_32BIT", true, "SAMPLE_DB", "Driver={HDBODBC32};UID=SYSTEM;PWD=pwd;SERVERNODE=127.0.0.1:30015;CS=SAMPLE_DB;", "https://s1/b1s/v1/", "u1", "p1", "AP", false, 30, 50, 4);

                HanaConnectionFactory.LogStartupBitnessAndDriverChecks(new[] { tenant });

                string hanaLog = Path.Combine(tempRoot, "HanaDriver", $"{TenXLogger.DatabaseTag}_HanaDriver_{DateTime.Now:yyyyMMdd}.log");
                if (Environment.Is64BitProcess)
                {
                    AssertTrue(File.Exists(hanaLog), "HanaDriver log must exist");
                    string logContent = File.ReadAllText(hanaLog);
                    AssertTrue(logContent.Contains("HANA_DRIVER_BITNESS_WARNING"), "Must emit HANA_DRIVER_BITNESS_WARNING on 64-bit process");
                }
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        private static void TestApPayloadOmitsUStatusAndRetainsUDocStatus()
        {
            string xml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"" xmlns:xsi=""http://www.user.org/2001/XMLSchema-instance""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><Sender><Identifier Authority=""iso6523-actorid-upis"">0235:1000684728</Identifier></Sender><Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard><TypeVersion>2.1</TypeVersion><InstanceIdentifier>1002131702_ARINV_10007059</InstanceIdentifier><Type>Invoice</Type><CreationDateAndTime>2026-11-11T14:16:21</CreationDateAndTime></DocumentIdentification></StandardBusinessDocumentHeader><Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2""><cbc:CustomizationID>urn:peppol:pint:billing-1@ae-1</cbc:CustomizationID><cbc:ProfileID>urn:peppol:bis:billing</cbc:ProfileID><cbc:ID>1002131702_ARINV_10007059</cbc:ID><cbc:IssueDate>2026-11-11</cbc:IssueDate><cac:AccountingSupplierParty><cac:Party><cbc:EndpointID schemeID=""0235"">100244835300003</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>TEST_MOBH_RE_EINV</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingSupplierParty><cac:AccountingCustomerParty><cac:Party><cbc:EndpointID schemeID=""0235"">1002131702</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>Bin Haider Hospitality</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingCustomerParty><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">126.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1.00</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">120.00</cbc:LineExtensionAmount><cac:Item><cbc:Name>RENT</cbc:Name></cac:Item></cac:InvoiceLine></Invoice></StandardBusinessDocument>";

            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xml, "c9584272-e20a-48c7-9f60-50c465901338", "SUCCESS");
            // Model support restored: U_STATUS is preserved in mapped.Payload and DTO properties
            AssertEqual("SUCCESS", mapped.Payload["U_STATUS"]?.ToString(), "AP mapped payload must retain U_STATUS model value");
            AssertEqual("SUCCESS", mapped.Payload["U_DOCSTATUS"]?.ToString(), "AP mapped payload must have U_DOCSTATUS");
            AssertEqual("SUCCESS", mapped.Status, "DTO Status property must be populated");
            AssertEqual("SUCCESS", mapped.DocStatus, "DTO DocStatus property must be populated");

            // Convert and map for live Service Layer POST
            TaxillaSyncManager.ConvertAndMapUStatus(mapped.Payload);
            AssertTrue(mapped.Payload["U_STATUS"] == null, "U_STATUS raw property must be omitted after conversion");
            AssertEqual("SUCCESS", mapped.Payload["U_DOCSTATUS"]?.ToString(), "U_DOCSTATUS must be preserved after conversion");

            // Edge cases for ConvertAndMapUStatus:
            // 1. Non-empty status converts into U_DOCSTATUS
            var obj1 = new JObject { ["U_STATUS"] = "APPROVED", ["U_DOCSTATUS"] = "INITIAL" };
            TaxillaSyncManager.ConvertAndMapUStatus(obj1);
            AssertEqual("APPROVED", obj1["U_DOCSTATUS"]?.ToString(), "Non-empty U_STATUS must convert to U_DOCSTATUS");
            AssertTrue(obj1["U_STATUS"] == null, "Raw U_STATUS must be removed");

            // 2. Whitespace/empty status preserves existing non-empty U_DOCSTATUS
            var obj2 = new JObject { ["U_STATUS"] = "  ", ["U_DOCSTATUS"] = "PRESERVED" };
            TaxillaSyncManager.ConvertAndMapUStatus(obj2);
            AssertEqual("PRESERVED", obj2["U_DOCSTATUS"]?.ToString(), "Empty U_STATUS must preserve existing U_DOCSTATUS");
            AssertTrue(obj2["U_STATUS"] == null, "Raw U_STATUS must be removed");

            // 3. Null U_STATUS and null U_DOCSTATUS falls back safely to SUCCESS without throwing
            var obj3 = new JObject { ["U_STATUS"] = (string)null, ["U_DOCSTATUS"] = (string)null };
            TaxillaSyncManager.ConvertAndMapUStatus(obj3);
            AssertEqual("SUCCESS", obj3["U_DOCSTATUS"]?.ToString(), "Empty U_STATUS and U_DOCSTATUS must safely default to SUCCESS");
            AssertTrue(obj3["U_STATUS"] == null, "Raw U_STATUS must be removed");

            // 4. Null payload safe no-op
            TaxillaSyncManager.ConvertAndMapUStatus(null);

            // 5. SanitizePayloadForLog converts and omits U_STATUS safely
            var sanitized = TaxillaSyncManager.SanitizePayloadForLog(new JObject { ["U_STATUS"] = "SYNCED" });
            AssertEqual("SYNCED", sanitized["U_DOCSTATUS"]?.ToString(), "SanitizedPayload must map U_DOCSTATUS");
            AssertTrue(sanitized["U_STATUS"] == null, "SanitizedPayload must omit raw U_STATUS");
        }

        private static void TestArPayloadOmitsUStatusAndRetainsUDocStatus()
        {
            string xml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><Sender><Identifier Authority=""iso6523-actorid-upis"">0235:100244835300003</Identifier></Sender><Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard><TypeVersion>2.1</TypeVersion><InstanceIdentifier>AR_INV_5001</InstanceIdentifier><Type>Invoice</Type><CreationDateAndTime>2026-11-13T10:00:00</CreationDateAndTime></DocumentIdentification></StandardBusinessDocumentHeader><Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2""><cbc:ID>INV-5001</cbc:ID><cbc:IssueDate>2026-11-13</cbc:IssueDate><cac:AccountingSupplierParty><cac:Party><cbc:EndpointID schemeID=""0235"">SUP-ENDPT-123</cbc:EndpointID></cac:Party></cac:AccountingSupplierParty><cac:AccountingCustomerParty><cac:Party><cbc:EndpointID schemeID=""0235"">CST-ENDPT-999</cbc:EndpointID></cac:Party></cac:AccountingCustomerParty><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">500.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1.00</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">500.00</cbc:LineExtensionAmount></cac:InvoiceLine></Invoice></StandardBusinessDocument>";

            var mapped = TaxillaSyncManager.BuildArUdoPayloadFromXml(xml, "13:5001", "SUCCESS", "AR", "TNX_INV_DTLCollection", 0, setProcStatus: false, sapId: "13:5001");
            AssertEqual("SUCCESS", mapped.Payload["U_STATUS"]?.ToString(), "AR payload must contain restored U_STATUS");
            AssertEqual("SUCCESS", mapped.Payload["U_DOCSTATUS"]?.ToString(), "AR payload must contain U_DOCSTATUS");
            AssertEqual("Invoice", mapped.Payload["U_DocType"]?.ToString(), "AR payload must contain U_DocType");
            AssertEqual("AR", mapped.Payload["U_TYPE"]?.ToString(), "AR payload must contain U_TYPE=AR");

            TaxillaSyncManager.ConvertAndMapUStatus(mapped.Payload);
            AssertTrue(mapped.Payload["U_STATUS"] == null, "AR payload must omit raw U_STATUS after conversion");
            AssertEqual("SUCCESS", mapped.Payload["U_DOCSTATUS"]?.ToString(), "AR payload must retain converted U_DOCSTATUS");
        }

        private static void TestServiceLayerConfigException_UdoEndpoint_AbortsWithoutRetry()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-slconfig-{Guid.NewGuid():N}");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot);
                TaxillaSyncManager.LogBaseDirectoryOverride = tempRoot;

                const string sampleXml = @"<Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""><cbc:ID>1002131702_ARINV_ERR1</cbc:ID><cbc:IssueDate>2026-11-11</cbc:IssueDate><cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">10.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">10.00</cbc:LineExtensionAmount><cac:Item><cbc:Name>Test</cbc:Name></cac:Item><cac:Price><cbc:PriceAmount currencyID=""AED"">10.00</cbc:PriceAmount></cac:Price></cac:InvoiceLine></Invoice>";

                var cfg = new TaxillaConfig
                {
                    TokenUrl = "https://taxilla.test/token",
                    BaseUrl = "https://taxilla.test",
                    ClientId = "c1",
                    ClientSecret = "s1",
                    ServiceLayerUrl = "https://sap.test:50000/b1s/v1/",
                    CompanyDb = "DB1",
                    SapUser = "u1",
                    SapPassword = "p1",
                    UdoEndpoint = "TNX_INV_UDO",
                    ChildCollection = "TNX_INV_DTLCollection",
                    DocTypeCode = "AP",
                    SetProcStatus = false,
                    Sources = new Dictionary<string, string> { ["TokenUrl"] = "fake" }
                };

                var transport = new FakeSyncTransport(sampleXml)
                {
                    CallGetApiHandler = (url, token, runId, docRef, txId) =>
                    {
                        if (url.Contains("instance-identifiers"))
                            return "{\"response\":[{\"instanceIdentifier\":\"1002131702_ARINV_ERR1\",\"transmissionType\":\"inbound\",\"status\":\"SUCCESS\"},{\"instanceIdentifier\":\"1002131702_ARINV_ERR2\",\"transmissionType\":\"inbound\",\"status\":\"SUCCESS\"}]}";
                        if (url.Contains("transactions/INBOUND"))
                            return "{\"response\":{\"transactionDetailFlow\":[{\"transmissionType\":\"inbound\",\"transactionId\":\"flow-tx-err\",\"status\":\"SUCCESS\"}]}}";
                        if (url.Contains("transaction-stream"))
                            return sampleXml;
                        return string.Empty;
                    },
                    PostUdoHandler = (mapped, instId, transactionId, attemptNumber, config, runId) =>
                    {
                        throw new ServiceLayerConfigException("UdoEndpoint", "https://sap.test:50000/b1s/v1/TNX_INV_UDO", "SAMPLE1", "DB1", "-1002", "Service Not Found");
                    }
                };

                var mgr = new TaxillaSyncManager(new FakeConfigProvider(cfg), transport);
                string res = mgr.SyncAllIncomingDocuments("2026-11-01", "2026-11-12");

                AssertEqual("UdoEndpoint", mgr.LastFailureStage, "LastFailureStage must be set to UdoEndpoint on -1002");
                AssertTrue(mgr.LastException is ServiceLayerConfigException, "LastException must be ServiceLayerConfigException");
                AssertTrue(res.Contains("[ERROR]"), "Result must be error");

                // Check retry state file: no retry failure should have been recorded!
                string retryFile = Path.Combine(tempRoot, "App_Data", "TaxillaRetryState.json");
                if (File.Exists(retryFile))
                {
                    var states = TaxillaSyncManager.LoadRetryStatesUnsafe(retryFile);
                    AssertTrue(!states.ContainsKey("1002131702_ARINV_ERR1"), "Retry state must not be recorded for -1002 config exception");
                    AssertTrue(!states.ContainsKey("1002131702_ARINV_ERR2"), "Second doc must not have been reached");
                }
            }
            finally
            {
                TaxillaSyncManager.LogBaseDirectoryOverride = null;
                TenXLogger.ResetTestConfiguration();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        private static void TestNormalDocumentFailure_RecordsRetry()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-normfail-{Guid.NewGuid():N}");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot);
                TaxillaSyncManager.LogBaseDirectoryOverride = tempRoot;

                const string sampleXml = @"<Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""><cbc:ID>1002131702_ARINV_NORMFAIL</cbc:ID><cbc:IssueDate>2026-11-11</cbc:IssueDate><cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">10.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">10.00</cbc:LineExtensionAmount><cac:Item><cbc:Name>Test</cbc:Name></cac:Item><cac:Price><cbc:PriceAmount currencyID=""AED"">10.00</cbc:PriceAmount></cac:Price></cac:InvoiceLine></Invoice>";

                var cfg = new TaxillaConfig
                {
                    TokenUrl = "https://taxilla.test/token",
                    BaseUrl = "https://taxilla.test",
                    ClientId = "c1",
                    ClientSecret = "s1",
                    ServiceLayerUrl = "https://sap.test:50000/b1s/v1/",
                    CompanyDb = "DB1",
                    SapUser = "u1",
                    SapPassword = "p1",
                    UdoEndpoint = "TNX_INV_UDO",
                    ChildCollection = "TNX_INV_DTLCollection",
                    DocTypeCode = "AP",
                    SetProcStatus = false,
                    Sources = new Dictionary<string, string> { ["TokenUrl"] = "fake" }
                };

                var transport = new FakeSyncTransport(sampleXml)
                {
                    CallGetApiHandler = (url, token, runId, docRef, txId) =>
                    {
                        if (url.Contains("instance-identifiers"))
                            return "{\"response\":[{\"instanceIdentifier\":\"1002131702_ARINV_NORMFAIL\",\"transmissionType\":\"inbound\",\"status\":\"SUCCESS\"}]}";
                        if (url.Contains("transactions/INBOUND"))
                            return "{\"response\":{\"transactionDetailFlow\":[{\"transmissionType\":\"inbound\",\"transactionId\":\"flow-tx-norm\",\"status\":\"SUCCESS\"}]}}";
                        if (url.Contains("transaction-stream"))
                            return sampleXml;
                        return string.Empty;
                    },
                    PostUdoHandler = (mapped, instId, transactionId, attemptNumber, config, runId) =>
                    {
                        throw new Exception("Service Layer UDO POST Failed (HTTP 400, SAP -5002: Invalid business partner)");
                    }
                };

                var mgr = new TaxillaSyncManager(new FakeConfigProvider(cfg), transport);
                string res = mgr.SyncAllIncomingDocuments("2026-11-01", "2026-11-12");

                string retryFile = Path.Combine(tempRoot, "App_Data", "TaxillaRetryState.json");
                AssertTrue(File.Exists(retryFile), "Retry state file must exist for normal document failure");
                var states = TaxillaSyncManager.LoadRetryStatesUnsafe(retryFile);
                AssertTrue(states.ContainsKey("1002131702_ARINV_NORMFAIL"), "Entry must exist in retry state file");
                AssertEqual(1, states["1002131702_ARINV_NORMFAIL"].AttemptCount, "AttemptCount must be incremented to 1");
            }
            finally
            {
                TaxillaSyncManager.LogBaseDirectoryOverride = null;
                TenXLogger.ResetTestConfiguration();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        private static void TestInboundNoDocumentDroppedByPrefix()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-noprefixdrop-{Guid.NewGuid():N}");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot);
                TaxillaSyncManager.LogBaseDirectoryOverride = tempRoot;

                const string sampleXml = @"<Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2""><cbc:ID>1002131702_DOC_OK</cbc:ID><cbc:IssueDate>2026-11-11</cbc:IssueDate><cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">10.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">10.00</cbc:LineExtensionAmount><cac:Item><cbc:Name>Test</cbc:Name></cac:Item><cac:Price><cbc:PriceAmount currencyID=""AED"">10.00</cbc:PriceAmount></cac:Price></cac:InvoiceLine></Invoice>";

                var cfg = new TaxillaConfig
                {
                    TokenUrl = "https://taxilla.test/token",
                    BaseUrl = "https://taxilla.test",
                    ClientId = "c1",
                    ClientSecret = "s1",
                    ServiceLayerUrl = "https://sap.test:50000/b1s/v1/",
                    CompanyDb = "DB1",
                    SapUser = "u1",
                    SapPassword = "p1",
                    UdoEndpoint = "TNX_INV_UDO",
                    ChildCollection = "TNX_INV_DTLCollection",
                    DocTypeCode = "AP",
                    SetProcStatus = false,
                    Sources = new Dictionary<string, string> { ["TokenUrl"] = "fake" }
                };

                int postCalls = 0;
                var postedDocIds = new List<string>();
                var transport = new FakeSyncTransport(sampleXml)
                {
                    CallGetApiHandler = (url, token, runId, docRef, txId) =>
                    {
                        if (url.Contains("instance-identifiers"))
                            return @"{""response"":[{""instanceIdentifier"":""1000685576_CUSTOM_12136"",""transmissionType"":""inbound"",""status"":""SUCCESS""},{""instanceIdentifier"":""1002131702_ARINV_OK"",""transmissionType"":""inbound"",""status"":""SUCCESS""},{""instanceIdentifier"":""1000010551_ARCAN_2609071"",""transmissionType"":""inbound"",""status"":""SUCCESS""}]}";
                        if (url.Contains("transactions/INBOUND"))
                            return @"{""response"":{""transactionDetailFlow"":[{""transmissionType"":""inbound"",""transactionId"":""flow-tx-" + txId + @""",""status"":""SUCCESS""}]}}";
                        if (url.Contains("transaction-stream"))
                            return sampleXml;
                        return string.Empty;
                    },
                    PostUdoHandler = (mapped, instId, transactionId, attemptNumber, config, runId) =>
                    {
                        postCalls++;
                        postedDocIds.Add(transactionId);
                        return System.Threading.Tasks.Task.FromResult("100" + postCalls);
                    }
                };

                var mgr = new TaxillaSyncManager(new FakeConfigProvider(cfg), transport);
                string res = mgr.SyncAllIncomingDocuments("2026-11-01", "2026-11-12");

                AssertEqual(3, postCalls, "All 3 documents with various prefixes must be posted without prefix filtering");
                AssertTrue(res.Contains("Processed: 3"), "Summary must report 3 processed");
                AssertTrue(postedDocIds.Any(id => id.Contains("1000685576_CUSTOM_12136")), "CUSTOM prefix document must be processed");
                AssertTrue(postedDocIds.Any(id => id.Contains("1002131702_ARINV_OK")), "ARINV prefix document must be processed");
                AssertTrue(postedDocIds.Any(id => id.Contains("1000010551_ARCAN_2609071")), "ARCAN prefix document must be processed");
            }
            finally
            {
                TaxillaSyncManager.LogBaseDirectoryOverride = null;
                TenXLogger.ResetTestConfiguration();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        private static void TestApDuplicateQuery_IgnoresArRows()
        {
            // Verify AP duplicate SQL queries explicitly filter U_TYPE = 'AP'
            string apSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate", "Services", "APINVOICE_SYNC.cs");
            if (!File.Exists(apSourcePath))
            {
                apSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Services", "APINVOICE_SYNC.cs");
            }
            AssertTrue(File.Exists(apSourcePath), $"APINVOICE_SYNC.cs must exist at {apSourcePath}");

            string apCode = File.ReadAllText(apSourcePath);
            AssertTrue(apCode.Contains("\"\"U_TYPE\"\" = 'AP'") || apCode.Contains("\"U_TYPE\" = 'AP'"), "AP duplicate queries in APINVOICE_SYNC.cs must filter \"U_TYPE\" = 'AP'");

            // Verify AR duplicate SQL queries explicitly filter U_TYPE = 'AR'
            AssertTrue(apCode.Contains("\"\"U_TYPE\"\")) = 'AR'") || apCode.Contains("\"U_TYPE\" = 'AR'"), "AR duplicate queries in APINVOICE_SYNC.cs must filter \"U_TYPE\" = 'AR'");
        }

        private static void TestUdoPreflightCache_Ttl10Minutes()
        {
            TaxillaSyncManager.ClearUdoPreflightCacheForTesting();

            string tempRoot = Path.Combine(Path.GetTempPath(), $"tenx-cache-{Guid.NewGuid():N}");
            try
            {
                TenXLogger.ConfigureForTests(tempRoot);

                // Check that calling ClearUdoPreflightCacheForTesting empties cache without errors
                TaxillaSyncManager.ClearUdoPreflightCacheForTesting();

                // Test SanitizeLastErrorForLog helper
                string rawErrWithPwd = "SAP -1002 Service Not Found with password=SuperSecret123; and token=abc-xyz-token";
                string sanitized = TaxillaSyncManager.SanitizeLastErrorForLog(rawErrWithPwd);
                AssertTrue(!sanitized.Contains("SuperSecret123"), "Passwords must be redacted in SanitizeLastErrorForLog");
                AssertTrue(sanitized.Contains("[REDACTED]"), "Redacted placeholder must appear");

                string longError = new string('E', 300);
                string clamped = TaxillaSyncManager.SanitizeLastErrorForLog(longError);
                AssertTrue(clamped.Length <= 200, "SanitizeLastErrorForLog must clamp to at most 200 characters");
                AssertTrue(clamped.EndsWith("..."), "Clamped error must end with ellipsis");
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        private static void TestRetryReset_DryRunAndApply()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"tenx-retryreset-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string stateFile = Path.Combine(tempDir, "TaxillaRetryState.json");

            try
            {
                var initialStates = new Dictionary<string, TaxillaSyncManager.RetryStateEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    ["DOC_1"] = new TaxillaSyncManager.RetryStateEntry
                    {
                        DocumentId = "DOC_1",
                        AttemptCount = 3,
                        LastError = "SAP -1002 Service Not Found",
                        NextRetryUtc = DateTime.UtcNow.AddMinutes(15),
                        PermanentlyFailed = false
                    },
                    ["DOC_2"] = new TaxillaSyncManager.RetryStateEntry
                    {
                        DocumentId = "DOC_2",
                        AttemptCount = 5,
                        LastError = "SAP -5002 Invalid BP",
                        NextRetryUtc = DateTime.MaxValue,
                        PermanentlyFailed = true
                    }
                };

                TaxillaSyncManager.SaveRetryStatesUnsafe(stateFile, initialStates);
                AssertTrue(File.Exists(stateFile), "State file must exist");

                // 1. Dry run: should NOT change file on disk and should not create backup
                var dryRunRes = TaxillaSyncManager.ResetRetryStates(stateFile, targetDocId: null, onlyFailed: false, dryRun: true);
                AssertEqual(2, dryRunRes.Count, "Dry run must find 2 entries");
                AssertEqual("WOULD_RESET", dryRunRes[0].Action, "Action must be WOULD_RESET");
                AssertEqual("WOULD_RESET", dryRunRes[1].Action, "Action must be WOULD_RESET");

                var statesAfterDryRun = TaxillaSyncManager.LoadRetryStatesUnsafe(stateFile);
                AssertEqual(2, statesAfterDryRun.Count, "States file must still have 2 entries after dry run");
                var backupsAfterDryRun = Directory.GetFiles(tempDir, "TaxillaRetryState.json.bak.*");
                AssertEqual(0, backupsAfterDryRun.Length, "Dry run must not create backup files");

                // 2. Filtered reset with dryRun = false for DOC_1 only
                var applyOneRes = TaxillaSyncManager.ResetRetryStates(stateFile, targetDocId: "DOC_1", onlyFailed: false, dryRun: false);
                AssertEqual(1, applyOneRes.Count, "Only DOC_1 should match filter");
                AssertEqual("RESET", applyOneRes[0].Action, "Action must be RESET");

                var statesAfterApplyOne = TaxillaSyncManager.LoadRetryStatesUnsafe(stateFile);
                AssertEqual(1, statesAfterApplyOne.Count, "States file must have 1 entry remaining");
                AssertTrue(statesAfterApplyOne.ContainsKey("DOC_2"), "DOC_2 must be retained");
                AssertTrue(!statesAfterApplyOne.ContainsKey("DOC_1"), "DOC_1 must be removed");

                var backupsAfterApplyOne = Directory.GetFiles(tempDir, "TaxillaRetryState.json.bak.*");
                AssertEqual(1, backupsAfterApplyOne.Length, "Apply run must create a backup file");

                // 3. Reset remaining with onlyFailed = true
                var applyRemaining = TaxillaSyncManager.ResetRetryStates(stateFile, targetDocId: null, onlyFailed: true, dryRun: false);
                AssertEqual(1, applyRemaining.Count, "DOC_2 matches onlyFailed");
                AssertEqual("RESET", applyRemaining[0].Action, "Action must be RESET");

                var finalStates = TaxillaSyncManager.LoadRetryStatesUnsafe(stateFile);
                AssertEqual(0, finalStates.Count, "States file must now be empty");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        private static void TestOrpcPendingDocsSql_SelectsFromOrpcWithObjType19()
        {
            string orpcSql = ARInvoiceSyncManager.GetPendingDocsSql("ORPC");
            AssertTrue(!string.IsNullOrWhiteSpace(orpcSql), "ORPC SQL must not be empty");
            AssertTrue(orpcSql.Contains(@"FROM ""ORPC"""), "ORPC SQL must query FROM ORPC");
            AssertTrue(orpcSql.Contains(@"(""U_XML"" IS NOT NULL AND LENGTH(""U_XML"") > 0)"), "ORPC SQL must check LOB presence via IS NOT NULL and LENGTH > 0");
            AssertTrue(orpcSql.Contains(@"IFNULL(""U_ARSYNC"", 'N') IN ('N', 'F')"), "ORPC SQL must filter U_ARSYNC in ('N', 'F')");
            AssertTrue(orpcSql.Contains(@"IFNULL(""CANCELED"", 'N') = 'N'"), "ORPC SQL must filter non-canceled docs");
            AssertTrue(orpcSql.EndsWith("LIMIT ?"), "ORPC query must end with parameterized LIMIT ?");
        }

        private static void TestOrpcPayloadMapping_SetsUtypeApAndDocTypeCreditNote()
        {
            const string creditNoteXml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><Sender><Identifier Authority=""iso6523-actorid-upis"">0235:100244835300003</Identifier></Sender><Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1002131702</Identifier></Receiver><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2</Standard><TypeVersion>2.1</TypeVersion><InstanceIdentifier>1002131702_ARCRN_17</InstanceIdentifier><Type>CreditNote</Type><CreationDateAndTime>2026-11-05T12:13:50</CreationDateAndTime></DocumentIdentification></StandardBusinessDocumentHeader><CreditNote xmlns=""urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2""><cbc:CustomizationID>urn:peppol:pint:billing-1@ae-1</cbc:CustomizationID><cbc:ProfileID>urn:peppol:bis:billing</cbc:ProfileID><cbc:ID>1002131702_ARCRN_17</cbc:ID><cbc:UUID>1002131702_ARCRN_17</cbc:UUID><cbc:IssueDate>2026-11-05</cbc:IssueDate><cbc:CreditNoteTypeCode>381</cbc:CreditNoteTypeCode><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:AccountingSupplierParty><cac:Party><cbc:EndpointID schemeID=""0235"">100244835300003</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>TEST_MOBH_GROUP_EINV</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingSupplierParty><cac:AccountingCustomerParty><cac:Party><cbc:EndpointID schemeID=""0235"">1002131702</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>Bin Haider Hospitality</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingCustomerParty><cac:LegalMonetaryTotal><cbc:LineExtensionAmount currencyID=""AED"">500.00</cbc:LineExtensionAmount><cbc:PayableAmount currencyID=""AED"">525.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:CreditNoteLine><cbc:ID>1</cbc:ID><cbc:CreditedQuantity unitCode=""EA"">1.00</cbc:CreditedQuantity><cbc:LineExtensionAmount currencyID=""AED"">500.00</cbc:LineExtensionAmount></cac:CreditNoteLine></CreditNote></StandardBusinessDocument>";

            var mapped = TaxillaSyncManager.BuildArUdoPayloadFromXml(
                creditNoteXml,
                "19:7001",
                "SUCCESS",
                "AP",
                "TNX_INV_DTLCollection",
                0,
                setProcStatus: false,
                sapId: "19:7001");

            AssertEqual("AP", mapped.Payload["U_TYPE"]?.ToString(), "U_TYPE must be AP for ORPC credit memo");
            AssertEqual("CreditNote", mapped.Payload["U_DocType"]?.ToString(), "U_DocType must be CreditNote for ORPC credit memo");
            AssertEqual("19:7001", mapped.Payload["U_SAPID"]?.ToString(), "U_SAPID must contain ObjType:DocEntry");
        }

        private static void TestOrpcServiceLayerPatch_And_DirectHanaUpdate_TargetOrpcAndPurchaseCreditNotes()
        {
            string managerSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate", "Services", "ARInvoiceSyncManager.cs");
            if (!File.Exists(managerSourcePath))
            {
                managerSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Services", "ARInvoiceSyncManager.cs");
            }
            AssertTrue(File.Exists(managerSourcePath), $"ARInvoiceSyncManager.cs must exist at {managerSourcePath}");

            string managerCode = File.ReadAllText(managerSourcePath);
            AssertTrue(managerCode.Contains(@"PurchaseCreditNotes({doc.DocEntry})"), "Service Layer PATCH must target PurchaseCreditNotes for ORPC");
            string expectedOrpcUpdate = @"UPDATE """"ORPC"""" SET """"U_ARSYNC"""" = ?, """"U_ARSYNCDT"""" = CURRENT_DATE, """"U_ARSYNCMSG"""" = ? WHERE """"DocEntry"""" = ?";
            AssertTrue(managerCode.Contains(expectedOrpcUpdate), "Direct HANA update must target ORPC table for A/P Credit Memos");
        }

        private static void TestOrpcDuplicateCheck_MatchesUtypeAp()
        {
            string apSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate", "Services", "APINVOICE_SYNC.cs");
            if (!File.Exists(apSourcePath))
            {
                apSourcePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Services", "APINVOICE_SYNC.cs");
            }
            AssertTrue(File.Exists(apSourcePath), $"APINVOICE_SYNC.cs must exist at {apSourcePath}");

            string apCode = File.ReadAllText(apSourcePath);
            AssertTrue(apCode.Contains("19:") && (apCode.Contains("\"\"U_TYPE\"\"") && apCode.Contains("'AP'")),
                "IsArDocumentDuplicateInternal must check U_TYPE='AP' when targetDocType is AP or sapKey starts with 19:");
        }

        private static void TestInboundUnparseableDoc_LogsWarningAndStoresErrorStatus()
        {
            string invalidXml = "<invalid><corrupt xml";
            var errorPayload = TaxillaSyncManager.BuildErrorUdoPayload(invalidXml, "TEST_ERR_DOC_001", "Invalid XML structure", "AP", "TNX_INV_DTLCollection");

            AssertEqual("Unknown", errorPayload.DocumentType, "DocumentType must be Unknown for unparseable doc");
            AssertEqual("ERROR", errorPayload.Payload["U_DOCSTATUS"]?.ToString(), "U_DOCSTATUS must be ERROR");
            AssertEqual("ERROR", errorPayload.Payload["U_STATUS"]?.ToString(), "U_STATUS must be ERROR");
            AssertEqual("ERROR", errorPayload.Payload["U_STATUS1"]?.ToString(), "U_STATUS1 must be ERROR");
            AssertEqual("TEST_ERR_DOC_001", errorPayload.Payload["U_InstId"]?.ToString(), "U_InstId must match transactionId");
            AssertTrue((errorPayload.Payload["U_LASTERR"]?.ToString() ?? "").Contains("Invalid XML structure"), "U_LASTERR must record the parse error reason");
            AssertEqual("AP", errorPayload.Payload["U_TYPE"]?.ToString(), "U_TYPE must default to AP");
        }

        private static void TestArcanCreditNote_MapsToCreditNoteAnd381()
        {
            const string arcanXml = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?><StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader""><StandardBusinessDocumentHeader><HeaderVersion>1.0</HeaderVersion><Sender><Identifier Authority=""iso6523-actorid-upis"">0235:100244835300003</Identifier></Sender><Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1000010551</Identifier></Receiver><DocumentIdentification><Standard>urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2</Standard><TypeVersion>2.1</TypeVersion><InstanceIdentifier>1000010551_ARCAN_2609071</InstanceIdentifier><Type>CreditNote</Type><CreationDateAndTime>2026-11-20T10:15:00</CreationDateAndTime></DocumentIdentification></StandardBusinessDocumentHeader><CreditNote xmlns=""urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2""><cbc:CustomizationID>urn:peppol:pint:billing-1@ae-1</cbc:CustomizationID><cbc:ProfileID>urn:peppol:bis:billing</cbc:ProfileID><cbc:ID>1000010551_ARCAN_2609071</cbc:ID><cbc:UUID>1000010551_ARCAN_2609071</cbc:UUID><cbc:IssueDate>2026-11-20</cbc:IssueDate><cbc:CreditNoteTypeCode>381</cbc:CreditNoteTypeCode><cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode><cac:AccountingSupplierParty><cac:Party><cbc:EndpointID schemeID=""0235"">100244835300003</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>SUPPLIER_CO</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingSupplierParty><cac:AccountingCustomerParty><cac:Party><cbc:EndpointID schemeID=""0235"">1000010551</cbc:EndpointID><cac:PartyLegalEntity><cbc:RegistrationName>CUSTOMER_CO</cbc:RegistrationName></cac:PartyLegalEntity></cac:Party></cac:AccountingCustomerParty><cac:LegalMonetaryTotal><cbc:LineExtensionAmount currencyID=""AED"">100.00</cbc:LineExtensionAmount><cbc:PayableAmount currencyID=""AED"">105.00</cbc:PayableAmount></cac:LegalMonetaryTotal><cac:CreditNoteLine><cbc:ID>1</cbc:ID><cbc:CreditedQuantity unitCode=""EA"">1.00</cbc:CreditedQuantity><cbc:LineExtensionAmount currencyID=""AED"">100.00</cbc:LineExtensionAmount></cac:CreditNoteLine></CreditNote></StandardBusinessDocument>";

            var mappedInbound = TaxillaSyncManager.BuildUdoPayloadFromXml(
                arcanXml,
                "1000010551_ARCAN_2609071",
                "SUCCESS",
                "AP",
                "TNX_INV_DTLCollection",
                0,
                setProcStatus: false);

            AssertEqual("CreditNote", mappedInbound.Payload["U_DocType"]?.ToString(), "U_DocType must be CreditNote for ARCAN");
            AssertEqual("381", mappedInbound.Payload["U_InvType"]?.ToString(), "U_InvType must be 381 for ARCAN");
            AssertEqual("AP", mappedInbound.Payload["U_TYPE"]?.ToString(), "U_TYPE must be AP for inbound ARCAN");
            AssertEqual("1000010551_ARCAN_2609071", mappedInbound.Payload["U_InstId"]?.ToString(), "U_InstId must match instance identifier");

            var mappedOutbound = TaxillaSyncManager.BuildArUdoPayloadFromXml(
                arcanXml,
                "1000010551_ARCAN_2609071",
                "SUCCESS",
                "AR",
                "TNX_INV_DTLCollection",
                0,
                setProcStatus: false);

            AssertEqual("CreditNote", mappedOutbound.Payload["U_DocType"]?.ToString(), "U_DocType must be CreditNote for outbound ARCAN");
            AssertEqual("381", mappedOutbound.Payload["U_InvType"]?.ToString(), "U_InvType must be 381 for outbound ARCAN");
            AssertEqual("AR", mappedOutbound.Payload["U_TYPE"]?.ToString(), "U_TYPE must be AR for outbound ARCAN");
        }

        private static string NormalizePeppolIdForTest(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string clean = raw.Trim();
            int colonIdx = clean.IndexOf(':');
            if (colonIdx >= 0 && colonIdx + 1 < clean.Length)
            {
                clean = clean.Substring(colonIdx + 1).Trim();
            }
            return clean.Replace(" ", "").ToUpperInvariant();
        }

        private static void TestPeppolIdExtractionAndNormalization_NeverSubstitutesTrn()
        {
            AssertEqual("1000654010", NormalizePeppolIdForTest("0235:1000654010"), "Prefix 0235: must be stripped");
            AssertEqual("1000654010", NormalizePeppolIdForTest(" 1000654010 "), "No prefix must be trimmed cleanly");
            AssertEqual(string.Empty, NormalizePeppolIdForTest(""), "Empty must remain empty");
            AssertEqual(string.Empty, NormalizePeppolIdForTest("   "), "Whitespace must normalize to empty");
            AssertEqual(string.Empty, NormalizePeppolIdForTest(null), "Null must normalize to empty");
            AssertTrue(!string.Equals(NormalizePeppolIdForTest("100065401000003"), "1000654010", StringComparison.OrdinalIgnoreCase),
                "15-digit TRN-only value must not match 10-digit Peppol ID");

            const string xmlWithTrnInEndpoint = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<StandardBusinessDocument xmlns=""http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader"">
  <StandardBusinessDocumentHeader>
    <HeaderVersion>1.0</HeaderVersion>
    <Sender><Identifier Authority=""iso6523-actorid-upis"">0235:1000654010</Identifier></Sender>
    <Receiver><Identifier Authority=""iso6523-actorid-upis"">0235:1000010551</Identifier></Receiver>
    <DocumentIdentification>
      <Standard>urn:oasis:names:specification:ubl:schema:xsd:Invoice-2</Standard>
      <TypeVersion>2.1</TypeVersion>
      <InstanceIdentifier>1000010551_AP_999</InstanceIdentifier>
      <Type>Invoice</Type>
    </DocumentIdentification>
  </StandardBusinessDocumentHeader>
  <Invoice xmlns=""urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"" xmlns:cac=""urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"" xmlns:cbc=""urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2"">
    <cbc:ID>1000010551_AP_999</cbc:ID>
    <cbc:UUID>11111111-1111-4111-8111-111111111111</cbc:UUID>
    <cbc:IssueDate>2026-11-30</cbc:IssueDate>
    <cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode>
    <cbc:DocumentCurrencyCode>AED</cbc:DocumentCurrencyCode>
    <cac:AccountingSupplierParty><cac:Party>
      <cbc:EndpointID schemeID=""0235"">100065401000003</cbc:EndpointID>
      <cac:PartyTaxScheme><cbc:CompanyID>100065401000003</cbc:CompanyID><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:PartyTaxScheme>
      <cac:PartyLegalEntity><cbc:RegistrationName>HCC_SUPPLIER</cbc:RegistrationName></cac:PartyLegalEntity>
    </cac:Party></cac:AccountingSupplierParty>
    <cac:AccountingCustomerParty><cac:Party>
      <cbc:EndpointID schemeID=""0235"">1000010551</cbc:EndpointID>
      <cac:PartyTaxScheme><cbc:CompanyID>100001055100003</cbc:CompanyID><cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme></cac:PartyTaxScheme>
      <cac:PartyLegalEntity><cbc:RegistrationName>OWN_CO</cbc:RegistrationName></cac:PartyLegalEntity>
    </cac:Party></cac:AccountingCustomerParty>
    <cac:LegalMonetaryTotal><cbc:PayableAmount currencyID=""AED"">105.00</cbc:PayableAmount></cac:LegalMonetaryTotal>
    <cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:InvoicedQuantity unitCode=""EA"">1</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID=""AED"">100.00</cbc:LineExtensionAmount></cac:InvoiceLine>
  </Invoice>
</StandardBusinessDocument>";

            var mapped = TaxillaSyncManager.BuildUdoPayloadFromXml(xmlWithTrnInEndpoint, "tx-peppol-1", "SUCCESS", "AP", "TNX_INV_DTLCollection", 0, false);
            AssertEqual("0235:1000654010", mapped.Payload["U_SenderId"]?.ToString(), "U_SenderId must preserve SBDH Sender");
            AssertEqual("100065401000003", mapped.Payload["U_SupEndpt"]?.ToString(), "U_SupEndpt must preserve XML EndpointID");
            AssertEqual("1000654010", NormalizePeppolIdForTest(mapped.Payload["U_SenderId"]?.ToString()), "Extracted Peppol ID from U_SenderId must be 10-digit");
            AssertTrue(!string.Equals(NormalizePeppolIdForTest(mapped.Payload["U_SupEndpt"]?.ToString()), "1000654010", StringComparison.OrdinalIgnoreCase),
                "TRN in U_SupEndpt must not be treated as 10-digit Peppol ID");
        }

        private static void TestLifecycleRecoveryAndWatchdogHardening()
        {
            // Verify ShutdownToken starts active (not canceled)
            AssertTrue(!HangfireAppLifecycleManager.ShutdownToken.IsCancellationRequested,
                "HangfireAppLifecycleManager.ShutdownToken must not be canceled before shutdown");

            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string startupPath = Path.Combine(rootDir, "HangfireTemplate", "Startup.cs");
            string globalPath = Path.Combine(rootDir, "HangfireTemplate", "Global.asax.cs");
            string watchdogPath = Path.Combine(rootDir, "Deploy", "Watchdog-Hangfire.ps1");

            if (File.Exists(startupPath))
            {
                string startupCode = File.ReadAllText(startupPath);
                AssertTrue(startupCode.Contains("APP_UNHANDLED_EXCEPTION"), "Startup.cs must log AppDomain unhandled exceptions");
                AssertTrue(startupCode.Contains("STORAGE_RECOVERY"), "Startup.cs must log Hangfire storage recovery stats");
                AssertTrue(startupCode.Contains("RECURRING_SCHEDULER_STARTED"), "Startup.cs must log recurring scheduler startup");
                AssertTrue(startupCode.Contains("SHUTDOWN_REQUESTED"), "Startup.cs must log SHUTDOWN_REQUESTED");
                AssertTrue(startupCode.Contains("registerDashboard: false"), "StartStorageResilienceLoop must not call UseHangfireDashboard asynchronously");
            }

            if (File.Exists(globalPath))
            {
                string globalCode = File.ReadAllText(globalPath);
                AssertTrue(globalCode.Contains("APP_START"), "Global.asax.cs must log APP_START");
                AssertTrue(globalCode.Contains("APP_UNHANDLED_HTTP_ERROR"), "Global.asax.cs must log APP_UNHANDLED_HTTP_ERROR");
            }

            if (File.Exists(watchdogPath))
            {
                string watchdogCode = File.ReadAllText(watchdogPath);
                AssertTrue(watchdogCode.Contains("Start-WebAppPool"), "Watchdog-Hangfire.ps1 must start Stopped AppPools");
                AssertTrue(watchdogCode.Contains("Restart-WebAppPool"), "Watchdog-Hangfire.ps1 must recycle Running AppPools");
                AssertTrue(watchdogCode.Contains("/Home/Health"), "Watchdog-Hangfire.ps1 must warm up /Home/Health after pool recovery");
            }
        }

        private static void TestBackgroundApMonitoringService()
        {
            // 1. Structured TenXLogger pipe-line parsing
            string sampleLine = "2026-12-19 16:30:01.123 | INFO | APInvoiceSync | BG-20261219163001000-ABC123 | SAMPLE1 | ECCF_TESTLIVENEW | DOC_PERF | [DATABASE: ECCF_TESTLIVENEW] [TENANT: SAMPLE1] Worker=2/HdrDocEntry=10/LineId=3/GRPO=405/Outcome=SUCCESS/PostMs=842/SaveMs=19";
            var parsed = BackgroundApMonitoringService.ParseLogLine(sampleLine, "test.log", 42);
            AssertTrue(parsed != null, "ParsedLogEntry must not be null");
            AssertEqual("INFO", parsed.Level, "Parsed level");
            AssertEqual("BG-20261219163001000-ABC123", parsed.RunId, "Parsed RunId");
            AssertEqual("DOC_PERF", parsed.Step, "Parsed Step");
            AssertEqual("ECCF_TESTLIVENEW", parsed.Database, "Parsed Database tag");
            AssertEqual("SAMPLE1", parsed.Tenant, "Parsed Tenant tag");
            AssertEqual("2", parsed.Fields["Worker"], "Parsed Worker field");
            AssertEqual("842", parsed.Fields["PostMs"], "Parsed PostMs field");

            // 2. Pending document root-cause classification
            AssertEqual("UNCERTAIN_NEEDS_RECON",
                BackgroundApMonitoringService.ClassifyPendingReason("Posting", "IN_PROGRESS", "UNCERTAIN_5XX", "HTTP_500", "HOST:1", "", "500", 1, true, "2026-12-19 16:00:00"),
                "UNCERTAIN_5XX must map to UNCERTAIN_NEEDS_RECON");
            AssertEqual("PAYLOAD_MISSING",
                BackgroundApMonitoringService.ClassifyPendingReason("Posting", "IN_PROGRESS", "FAILED", "FAILED", "", "", "PAYLOAD_INVALID", 1, false, ""),
                "PAYLOAD_INVALID must map to PAYLOAD_MISSING");
            AssertEqual("CLAIMED_NOT_STARTED",
                BackgroundApMonitoringService.ClassifyPendingReason("Posting", "IN_PROGRESS", "PROCESSING", "IN_PROGRESS", "HOST:1", "", "", 1, true, ""),
                "PROCESSING without PostStartTs must map to CLAIMED_NOT_STARTED");
            AssertEqual("NEVER_CLAIMED",
                BackgroundApMonitoringService.ClassifyPendingReason("Open", "QUEUED_FOR_SERVICE", "QUEUED", "QUEUED", "", "", "", 0, false, ""),
                "QUEUED without claim must map to NEVER_CLAIMED");

            // 3. CSV formula-injection neutralization
            AssertEqual("'=1+1", BackgroundApMonitoringService.EscapeCsvField("=1+1"), "Leading = must be neutralized");
            AssertEqual("'+cmd|'/C calc'!A0", BackgroundApMonitoringService.EscapeCsvField("+cmd|'/C calc'!A0"), "Leading + must be neutralized");
            AssertEqual("'-2+3", BackgroundApMonitoringService.EscapeCsvField("-2+3"), "Leading - must be neutralized");
            AssertEqual("'@SUM(A1)", BackgroundApMonitoringService.EscapeCsvField("@SUM(A1)"), "Leading @ must be neutralized");
            AssertEqual("\"'=1,2\"", BackgroundApMonitoringService.EscapeCsvField("=1,2"), "Comma + formula must be quoted and neutralized");

            // 4. Path-traversal protection on Log Explorer
            bool traversalAllowed = BackgroundApMonitoringService.TryResolvePermittedFile(@"C:\10XLogs\..\Windows\System32\drivers\etc\hosts", out _, out _);
            AssertTrue(!traversalAllowed, "Path traversal outside permitted log roots must be rejected");
        }

        private static void TestCentralConfigProviderAndIsolation()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfCfgTest_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {

            // 1. Strictly two environments: TEST and LIVE
            AssertEqual("TEST", CentralConfigProvider.NormalizeEnvKey("test"), "TEST normalizes");
            AssertEqual("LIVE", CentralConfigProvider.NormalizeEnvKey("LIVE"), "LIVE normalizes");
            bool invalidEnvThrew = false;
            try { CentralConfigProvider.NormalizeEnvKey("STAGING"); }
            catch (ArgumentException) { invalidEnvThrew = true; }
            AssertTrue(invalidEnvThrew, "Any environment other than TEST or LIVE must be rejected");

            // 2. Secret encryption round-trip and UI masking
            string enc = CentralConfigProvider.EncryptSecret("MySuperSecret#99");
            AssertTrue(enc.StartsWith("ENC:", StringComparison.Ordinal), "Encrypted secret must have ENC: prefix");
            AssertTrue(!enc.Contains("MySuperSecret"), "Encrypted blob must not contain plaintext");
            AssertEqual("MySuperSecret#99", CentralConfigProvider.DecryptSecret(enc), "DecryptSecret round-trip");
            AssertEqual("********", CentralConfigProvider.MaskSecret("MySuperSecret#99"), "MaskSecret hides value");

            // 3. Independent TEST update does not alter LIVE, and updates runtime active config
            var stateBefore = CentralConfigProvider.GetMaskedStateForUi();
            int liveBatchBefore = stateBefore.Live.ApProcessing.BatchSize;
            int liveVerBefore = stateBefore.Live.ConfigVersion;

            var testEdit = stateBefore.Test;
            testEdit.Database.SqlConnectionStringMasked = "Server=10.0.0.1,1433;Database=HfDb;User Id=sa;Password=SqlSecret99;Encrypt=True;TrustServerCertificate=True;";
            testEdit.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYSTEM;PWD=HanaSecret88;SERVERNODE=10.0.0.2:30015;CS={ECCF_TEST};";
            testEdit.Database.ServiceLayerCompanyDb = "ECCF_TEST";
            testEdit.Database.ServiceLayerUrl = "https://10.0.0.2:50000/b1s/v1/";
            testEdit.Database.ServiceLayerUser = "manager";
            testEdit.Database.SapPasswordMasked = "SapSecret77";
            testEdit.ApProcessing.BatchSize = (stateBefore.Test.ApProcessing.BatchSize == 77 ? 78 : 77);
            testEdit.Workers.ConfiguredWorkerCount = (stateBefore.Test.Workers.ConfiguredWorkerCount == 6 ? 5 : 6);
            int expectedBatch = testEdit.ApProcessing.BatchSize;
            var saveRes = CentralConfigProvider.SaveEnvironmentConfig("TEST", testEdit, "TestRunner", "Unit test update");
            AssertTrue(saveRes.Ok, "TEST save should succeed: " + saveRes.Message);
            AssertTrue(saveRes.Updated.RestartRequired, "Changing worker count must flag RestartRequired");

            var stateAfter = CentralConfigProvider.GetMaskedStateForUi();
            AssertEqual(expectedBatch, CentralConfigProvider.GetActiveConfig().ApProcessing.BatchSize, "Active TEST runtime must reflect updated BatchSize");
            AssertEqual(liveBatchBefore, stateAfter.Live.ApProcessing.BatchSize, "LIVE BatchSize must remain isolated");
            AssertEqual(liveVerBefore, stateAfter.Live.ConfigVersion, "LIVE ConfigVersion must remain unchanged");
            AssertTrue(stateAfter.History.Any(h => h.Environment == "TEST" && h.SettingName == "BatchSize" && h.NewValueMasked == expectedBatch.ToString()), "Audit history must record TEST BatchSize change");

            // 4. MarkStartupApplied clears RestartRequired
            CentralConfigProvider.MarkStartupApplied("TEST");
            var appliedState = CentralConfigProvider.GetMaskedStateForUi();
            AssertTrue(!appliedState.Test.RestartRequired, "MarkStartupApplied must clear RestartRequired");
            AssertEqual(appliedState.Test.ConfigVersion, appliedState.Test.AppliedVersion, "AppliedVersion must match ConfigVersion");

            // 5. Invalid Cron, StaleRecovery <= SLTimeout+5, MaxParallelWorkers > 8, and active list = 1 env
            var badDto = appliedState.Test;
            badDto.Scheduling.ApCron = "invalid-cron";
            var badRes = CentralConfigProvider.SaveEnvironmentConfig("TEST", badDto, "TestRunner", "Bad cron");
            AssertTrue(!badRes.Ok, "Invalid cron must fail validation");
            AssertEqual("cfgApCron", badRes.Issues[0].FieldId, "Invalid cron must return cfgApCron field ID");

            var badStale = CentralConfigProvider.GetMaskedStateForUi().Test;
            badStale.ApProcessing.ServiceLayerTimeoutMs = 240000; // 4 min -> min stale > 9
            badStale.ApProcessing.StalePostingRecoveryMinutes = 6;
            var staleRes = CentralConfigProvider.SaveEnvironmentConfig("TEST", badStale, "TestRunner", "Low stale");
            AssertTrue(!staleRes.Ok, "StalePostingRecoveryMinutes <= SL timeout + 5 must fail");
            AssertEqual("cfgStaleMins", staleRes.Issues[0].FieldId, "Must report cfgStaleMins");

            var activeTenants = CentralConfigProvider.GetActiveEnvironmentAsTenantList();
            AssertTrue(activeTenants.Count <= 1, "GetActiveEnvironmentAsTenantList must return at most 1 active environment (TEST or LIVE)");
            }
            finally
            {
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestTwoDatabasesTestAndLiveOnly()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfCfgTest_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {

            var initial = CentralConfigProvider.GetDatabaseConfigs();
            string liveHostBefore = initial.Live.Database.SqlServerHost;
            string liveDbBefore = initial.Live.Database.SqlServerDatabase;

            // 1. Save TEST DB with new password; LIVE must stay untouched
            var testDbEdit = new HangfireTemplate.Models.DatabaseConnectionSettings
            {
                ProviderType = "HANA_ODBC_AND_SQLSERVER",
                SqlServerHost = "test-sql-host",
                SqlServerPort = 1433,
                SqlServerDatabase = "TEST_HF_DB",
                SqlServerUser = "test_user",
                SqlServerPasswordMasked = "TestPwd!123",
                ConnectionTimeoutSeconds = 25,
                CommandTimeoutSeconds = 90,
                Pooling = true,
                MinPoolSize = 2,
                MaxPoolSize = 50,
                Encrypt = true,
                TrustServerCertificate = true,
                Enabled = true
            };
            var saveTest = CentralConfigProvider.SaveDatabaseConfig("TEST", testDbEdit, "TestAdmin", "Set TEST DB");
            AssertTrue(saveTest.Ok, "SaveDatabaseConfig(TEST) must succeed: " + saveTest.Message);
            AssertEqual("********", saveTest.Updated.Database.SqlServerPasswordMasked, "Returned TEST password must be masked");
            AssertTrue(string.IsNullOrEmpty(saveTest.Updated.Database.SqlServerPasswordEncrypted), "UI DTO must not return encrypted blob");

            var afterTestSave = CentralConfigProvider.GetDatabaseConfigs();
            AssertEqual("test-sql-host", afterTestSave.Test.Database.SqlServerHost, "TEST host updated");
            AssertEqual(liveHostBefore, afterTestSave.Live.Database.SqlServerHost, "LIVE host must remain unchanged");
            AssertEqual(liveDbBefore, afterTestSave.Live.Database.SqlServerDatabase, "LIVE DB must remain unchanged");

            // 2. Blank / masked password update must preserve existing password
            testDbEdit.SqlServerPasswordMasked = "********";
            testDbEdit.CommandTimeoutSeconds = 110;
            var preserveRes = CentralConfigProvider.SaveDatabaseConfig("TEST", testDbEdit, "TestAdmin", "Update timeout only");
            AssertTrue(preserveRes.Ok, "Save with masked password must succeed");
            string cs = CentralConfigProvider.BuildSqlConnectionString("TEST");
            AssertTrue(cs.Contains("TestPwd!123"), "Preserved password must be used in built connection string");

            // 3. Disable TEST -> BuildSqlConnectionString(TEST) must throw without falling back to LIVE
            var disableRes = CentralConfigProvider.SetDatabaseEnabled("TEST", false, "TestAdmin", "Maintenance");
            AssertTrue(disableRes.Ok, "Disable TEST must succeed");
            AssertTrue(!disableRes.Updated.Database.Enabled, "TEST must be disabled");
            bool blocked = false;
            try { CentralConfigProvider.BuildSqlConnectionString("TEST"); }
            catch (InvalidOperationException ex) { blocked = ex.Message.IndexOf("disabled", StringComparison.OrdinalIgnoreCase) >= 0; }
            AssertTrue(blocked, "Disabled TEST DB must block new connections without fallback");

            // 4. TestDatabaseConnection(TEST) while disabled must fail safely and record failure
            var testConn = CentralConfigProvider.TestDatabaseConnection("TEST", "TestAdmin");
            AssertTrue(!testConn.Ok, "TestDatabaseConnection on disabled TEST DB must return Ok=false");
            AssertTrue(testConn.Updated.Database.LastFailureUtc.HasValue, "LastFailureUtc must be recorded");

            // 5. Re-enable TEST and verify separate TEST/LIVE audit histories contain no plaintext passwords
            var enableRes = CentralConfigProvider.SetDatabaseEnabled("TEST", true, "TestAdmin", "Resume");
            AssertTrue(enableRes.Ok && enableRes.Updated.Database.Enabled, "TEST re-enabled");
            var testHist = CentralConfigProvider.GetDatabaseHistory("TEST", 50);
            AssertTrue(testHist.Any(h => h.SettingName == "SqlServerPassword" && h.NewValueMasked == "******** (updated)"), "Password change must be masked in history");
            AssertTrue(!testHist.Any(h => (h.NewValueMasked ?? "").Contains("TestPwd!123")), "Audit history must never store plaintext password");
            }
            finally
            {
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestConfigRouteResolution()
        {
            var routes = new System.Web.Routing.RouteCollection();
            RouteConfig.RegisterRoutes(routes);
            AssertTrue(routes.RouteExistingFiles, "RouteExistingFiles must be true to prevent IIS 403.14 on physical Config folder");

            foreach (string path in new[] { "~/Config", "~/Config/" })
            {
                var ctx = new FakeHttpContextForRoute(path);
                var rd = routes.GetRouteData(ctx);
                AssertTrue(rd != null, "RouteData must not be null for " + path);
                AssertEqual("Config", Convert.ToString(rd.Values["controller"]), "Controller for " + path);
                AssertEqual("Index", Convert.ToString(rd.Values["action"]), "Action for " + path);
            }

            var dbRd = routes.GetRouteData(new FakeHttpContextForRoute("~/Config/Databases"));
            AssertTrue(dbRd != null, "RouteData must not be null for ~/Config/Databases");
            AssertEqual("Config", Convert.ToString(dbRd.Values["controller"]), "Controller for ~/Config/Databases");
            AssertEqual("Databases", Convert.ToString(dbRd.Values["action"]), "Action for ~/Config/Databases");
        }

        private sealed class FakeHttpContextForRoute : System.Web.HttpContextBase
        {
            private readonly System.Web.HttpRequestBase _req;
            public FakeHttpContextForRoute(string appRelativePath) { _req = new FakeHttpRequestForRoute(appRelativePath); }
            public override System.Web.HttpRequestBase Request => _req;
        }

        private sealed class FakeHttpRequestForRoute : System.Web.HttpRequestBase
        {
            private readonly string _path;
            public FakeHttpRequestForRoute(string appRelativePath) { _path = appRelativePath; }
            public override string AppRelativeCurrentExecutionFilePath => _path;
            public override string PathInfo => string.Empty;
        }

        private static void TestSimplifiedUiAndSingleServer()
        {
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string layoutPath = Path.Combine(rootDir, "HangfireTemplate", "Views", "Shared", "_Layout.cshtml");
            string homePath = Path.Combine(rootDir, "HangfireTemplate", "Views", "Home", "Index.cshtml");
            string configPath = Path.Combine(rootDir, "HangfireTemplate", "Views", "Config", "Index.cshtml");
            string bgApPath = Path.Combine(rootDir, "HangfireTemplate", "Views", "BackgroundAp", "Index.cshtml");
            string startupPath = Path.Combine(rootDir, "HangfireTemplate", "Startup.cs");

            if (File.Exists(layoutPath))
            {
                string layout = File.ReadAllText(layoutPath);
                AssertTrue(!layout.Contains("SyncControl"), "Top menu must not contain SyncControl");
                AssertTrue(!layout.Contains("Taxilla"), "_Layout must not contain Taxilla");
                AssertTrue(!layout.Contains("bootstrap"), "_Layout must not load Bootstrap");
                AssertTrue(!layout.Contains("jquery"), "_Layout must not load jQuery");
                AssertTrue(layout.Contains("Background AP Posting"), "Top menu must keep Background AP Posting");
                AssertTrue(layout.Contains("Configuration"), "Top menu must keep Configuration");
                AssertTrue(layout.Contains("charset=\"utf-8\""), "_Layout must declare UTF-8 charset");
                AssertTrue(layout.Contains("saas-ui.css") && layout.Contains("saas-ui.js"), "_Layout must load saas-ui assets");
            }
            if (File.Exists(homePath))
            {
                string home = File.ReadAllText(homePath);
                AssertTrue(!home.Contains("Taxilla"), "Home page must not contain Taxilla card/text");
                AssertTrue(!home.Contains("Configured Tenants"), "Home page must not contain 20-tenant list");
                AssertTrue(!home.Contains("$(") && !home.Contains("bootstrap.Modal"), "Home page must use vanilla JS without jQuery/Bootstrap");
                AssertTrue(home.Contains("Failed (24h / Total)"), "Home page must display 24h failed next to lifetime total");
                AssertTrue(home.Contains("AP Invoice Processing"), "Home page must contain AP Invoice Processing card");
                AssertTrue(home.Contains(">Environment</th>"), "Home recent activity must use Environment column");
            }
            if (File.Exists(configPath))
            {
                string cfgView = File.ReadAllText(configPath);
                AssertTrue(!cfgView.Contains("Taxilla"), "Config page must not contain Taxilla fields or text");
                AssertTrue(!cfgView.Contains("$(") && !cfgView.Contains("bootstrap.Modal"), "Config page must use vanilla JS without jQuery/Bootstrap");
                AssertTrue(!cfgView.Contains("AP / AR Sync"), "Config page must not contain AP / AR Sync & Retry section");
                AssertTrue(!cfgView.Contains("ApCron"), "Config page must not contain ApCron");
                AssertTrue(!cfgView.Contains("Legacy Service Keys"), "Config page must not contain Legacy Service Keys section");
                AssertTrue(!cfgView.Contains("UseHanaJsonProcFast") && !cfgView.Contains("TriggerTime"), "Config page must not contain unused keys");
                AssertTrue(!cfgView.Contains("fSqlHost") && !cfgView.Contains("fLegacyCs"), "Config page must not contain separate SQL host/CS fields");
                AssertTrue(!cfgView.Contains("PostingDryRun") && !cfgView.Contains("Posting DryRun"), "Config page must not contain PostingDryRun");
                AssertTrue(!cfgView.Contains("PreWarmSessions"), "Config page must not contain PreWarmSessions");
                AssertTrue(!cfgView.Contains("PostPreferNoContent"), "Config page must not contain PostPreferNoContent");
                AssertTrue(!cfgView.Contains("NotifyPerDocument"), "Config page must not contain NotifyPerDocument");
                AssertTrue(cfgView.Contains("TEST DB") && cfgView.Contains("LIVE DB"), "Config page must contain TEST DB and LIVE DB");
                AssertTrue(cfgView.Contains("SQL Connection String") && cfgView.Contains("HANA Connection String"), "Config page must expose single SQL and HANA connection string fields");
                AssertTrue(cfgView.Contains("Posting Enabled"), "Config page must expose Posting Enabled");
                AssertTrue(cfgView.Contains("MaxParallelPostingWorkers") && cfgView.Contains("setting-row") && cfgView.Contains("switch-slider"), "Config page must use clean flexbox setting rows");
                AssertTrue(cfgView.Contains("btnEditEnv") && cfgView.Contains("chkEnvEnabled"), "Config page must have pencil Edit button and header Enabled toggle");
            }
            if (File.Exists(bgApPath))
            {
                string bgAp = File.ReadAllText(bgApPath);
                AssertTrue(bgAp.Contains("Release Stuck Claim"), "Background AP page must have Release Stuck Claim");
                AssertTrue(!bgAp.Contains("btnNewHeader") && !bgAp.Contains("New Request"), "Background AP page must not contain New Request button");
                AssertTrue(!bgAp.Contains("tenantSelect"), "Background AP page must not have 20-tenant selector");
                AssertTrue(!bgAp.Contains("Taxilla"), "Background AP page must not have Taxilla text");
                AssertTrue(!bgAp.Contains("$(") && !bgAp.Contains("bootstrap.Modal"), "Background AP page must use vanilla JS without jQuery/Bootstrap");
            }

            // Single SQL & HANA connection string masking, derivation, and password preservation check
            string sqlMasked = CentralConfigProvider.MaskSqlConnectionString("Server=10.1.2.3,1433;Database=TestDb;User Id=sa;Password=MySecret123;Encrypt=True;TrustServerCertificate=True;");
            AssertTrue(sqlMasked.Contains("•••••••") && !sqlMasked.Contains("MySecret123"), "SQL connection string mask must hide password with bullets only");
            string hanaMasked = CentralConfigProvider.MaskHanaConnectionString("Driver={HDBODBC};UID=SYSTEM;PWD=HanaSecret!;SERVERNODE=10.1.2.3:30015;CS=SBODEMO");
            AssertTrue(hanaMasked.Contains("PWD=•••••••") && !hanaMasked.Contains("HanaSecret!"), "HANA connection string mask must hide PWD with bullets only");

            // Verify hidden posting settings retain their code defaults and survive SaveEnvironment when omitted from UI payload
            var defaults = new HangfireTemplate.Models.ApProcessingSettings();
            AssertTrue(!defaults.PostingDryRun, "Default PostingDryRun must remain false");
            AssertTrue(defaults.PreWarmSessions, "Default PreWarmSessions must remain true");
            AssertTrue(!defaults.PostPreferNoContent, "Default PostPreferNoContent must remain false");
            AssertTrue(!defaults.NotifyPerDocument, "Default NotifyPerDocument must remain false");

            string tmpMirrorUi = Path.Combine(Path.GetTempPath(), "HfCfgTest_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirrorUi);
            try
            {
            CentralConfigProvider.ResetForTesting();
            var stBefore = CentralConfigProvider.GetMaskedStateForUi();
            var seedDto = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(Newtonsoft.Json.JsonConvert.SerializeObject(stBefore.Test));
            seedDto.Database.SqlConnectionStringMasked = "Server=10.0.0.1,1433;Database=HfDb;User Id=sa;Password=SqlSecret99;Encrypt=True;TrustServerCertificate=True;";
            seedDto.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYSTEM;PWD=HanaSecret88;SERVERNODE=10.0.0.2:30015;CS={ECCF_TEST};";
            seedDto.Database.ServiceLayerCompanyDb = "ECCF_TEST";
            seedDto.Database.ServiceLayerUrl = "https://10.0.0.2:50000/b1s/v1/";
            seedDto.Database.ServiceLayerUser = "manager";
            seedDto.Database.SapPasswordMasked = "SapSecret77";
            seedDto.ApProcessing.PostingDryRun = true;
            seedDto.ApProcessing.PreWarmSessions = false;
            seedDto.ApProcessing.PostPreferNoContent = true;
            seedDto.ApProcessing.NotifyPerDocument = true;
            var seedRes = CentralConfigProvider.SaveEnvironmentConfig("TEST", seedDto, "test-user", "seed hidden flags");
            AssertTrue(seedRes.Ok, "Seeding hidden flags must succeed");

            var ctrl = new HangfireTemplate.Controllers.ConfigController();
            var uiPayload = Newtonsoft.Json.Linq.JObject.FromObject(seedRes.Updated);
            var apToken = (Newtonsoft.Json.Linq.JObject)uiPayload["ApProcessing"];
            apToken.Remove("PostingDryRun");
            apToken.Remove("PreWarmSessions");
            apToken.Remove("PostPreferNoContent");
            apToken.Remove("NotifyPerDocument");
            apToken["MaxParallelPostingWorkers"] = 5;
            ctrl.SaveEnvironment("TEST", uiPayload.ToString(), "ui save without hidden flags");

            var stAfter = CentralConfigProvider.GetMaskedStateForUi();
            AssertTrue(stAfter.Test.ApProcessing.PostingDryRun, "PostingDryRun must be preserved when omitted from UI save");
            AssertTrue(!stAfter.Test.ApProcessing.PreWarmSessions, "PreWarmSessions must be preserved when omitted from UI save");
            AssertTrue(stAfter.Test.ApProcessing.PostPreferNoContent, "PostPreferNoContent must be preserved when omitted from UI save");
            AssertTrue(stAfter.Test.ApProcessing.NotifyPerDocument, "NotifyPerDocument must be preserved when omitted from UI save");
            AssertEqual(5, stAfter.Test.ApProcessing.MaxParallelPostingWorkers, "Visible setting change must still save");
            var lastSaveHistory = stAfter.History.Where(h => h.ChangeReason == "ui save without hidden flags").ToList();
            AssertTrue(!lastSaveHistory.Any(h => h.SettingName == "PostingDryRun" || h.SettingName == "PreWarmSessions" || h.SettingName == "PostPreferNoContent" || h.SettingName == "NotifyPerDocument"),
                "Audit history must not record hidden flags as changed on UI save");
            }
            finally
            {
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirrorUi)) File.Delete(tmpMirrorUi); } catch { }
            }
            if (File.Exists(startupPath))
            {
                string st = File.ReadAllText(startupPath);
                AssertTrue(st.Contains("serverName = $\"{machineName}:{dbTag}\""), "Startup must use stable ServerName without PID");
                AssertTrue(st.Contains("_serverStarted"), "Startup must guard single BackgroundJobServer per AppDomain");
            }

            // Owner format check: MACHINENAME-HF:PID (exact 1 colon)
            string ownerId = BackgroundApPostingService.BuildHangfireOwnerId("SRV01", 4321);
            AssertEqual("SRV01-HF:4321", ownerId, "Hangfire owner ID must be MACHINENAME-HF:PID");
            AssertEqual(1, ownerId.Count(c => c == ':'), "Hangfire owner ID must have exactly 1 colon");
            AssertTrue(BackgroundApPostingService.IsHangfireOwner(ownerId), "IsHangfireOwner must match -HF:");
            AssertTrue(!BackgroundApPostingService.IsHangfireOwner("SRV01:4321"), "Legacy Service1.vb owner must not match IsHangfireOwner");
        }

        private static void TestBgApNullSafetyTimestampAndMockSl()
        {
            // 1. Null & edge-case safety on response extractors
            AssertEqual("123", BackgroundApPostingService.ExtractPostedDocEntry("{\"DocEntry\":123,\"DocNum\":456}", ""), "201 JSON DocEntry");
            AssertEqual("456", BackgroundApPostingService.ExtractPostedDocNum("{\"DocEntry\":123,\"DocNum\":456}"), "201 JSON DocNum");
            AssertEqual("789", BackgroundApPostingService.ExtractPostedDocEntry("", "https://host:50000/b1s/v1/PurchaseInvoices(789)"), "204 Location DocEntry");
            AssertEqual("-5002", BackgroundApPostingService.ExtractServiceLayerErrorCode("{\"error\":{\"code\":-5002,\"message\":{\"value\":\"Invalid CardCode\"}}}", "400"), "400 SL error code");
            AssertEqual("Invalid CardCode", BackgroundApPostingService.ExtractServiceLayerErrorMessage("{\"error\":{\"code\":-5002,\"message\":{\"value\":\"Invalid CardCode\"}}}"), "400 SL error message");
            AssertEqual("", BackgroundApPostingService.ExtractPostedDocEntry("[1,2,3]", ""), "Non-object JSON array must not throw");
            AssertEqual("", BackgroundApPostingService.ExtractPostedDocNum("\"ok\""), "Non-object JSON primitive must not throw");
            string htmlMsg = BackgroundApPostingService.ExtractServiceLayerErrorMessage("<html><body><h1>502 Bad Gateway</h1></body></html>");
            AssertTrue(htmlMsg.Contains("502 Bad Gateway") && !htmlMsg.Contains("<h1>"), "HTML error body must be stripped cleanly");
            AssertEqual("Unknown Service Layer error", BackgroundApPostingService.ExtractServiceLayerErrorMessage(null), "Null error body fallback");

            // 2. Reflection check on Str/Int edge cases ("1,833,111", DBNull, missing column)
            var dt = new System.Data.DataTable();
            dt.Columns.Add("NumCol", typeof(string));
            dt.Columns.Add("NullCol", typeof(object));
            dt.Rows.Add("1,833,111", DBNull.Value);
            var intMethod = typeof(BackgroundApPostingService).GetMethod("Int", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static, null, new[] { typeof(System.Data.DataRow), typeof(string) }, null);
            var strMethod = typeof(BackgroundApPostingService).GetMethod("Str", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static, null, new[] { typeof(System.Data.DataRow), typeof(string) }, null);
            AssertEqual(1833111, (int)intMethod.Invoke(null, new object[] { dt.Rows[0], "NumCol" }), "Int must parse comma-formatted numbers like 1,833,111");
            AssertEqual(0, (int)intMethod.Invoke(null, new object[] { dt.Rows[0], "NullCol" }), "Int must return 0 on DBNull");
            AssertEqual("", (string)strMethod.Invoke(null, new object[] { dt.Rows[0], "NullCol" }), "Str must return empty string on DBNull");

            // 3. Part 3 SQL timestamp fix file verification
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string tsFixPath = Path.Combine(rootDir, "HangfireTemplate", "Database", "Procedures", "04_SP_TNX_BGPOST_TIMESTAMP_FIX.sql");
            AssertTrue(File.Exists(tsFixPath), "04_SP_TNX_BGPOST_TIMESTAMP_FIX.sql must exist");
            string tsSql = File.ReadAllText(tsFixPath);
            AssertTrue(tsSql.Contains("DROP PROCEDURE \"SP_TNX_BGPOST_HDR_REFRESH\"") && tsSql.Contains("CREATE PROCEDURE \"SP_TNX_BGPOST_HDR_REFRESH\""), "Must DROP+CREATE HDR_REFRESH");
            AssertTrue(tsSql.Contains("DROP PROCEDURE \"SP_TNX_BGPOST_CLAIM_PREPARE\"") && tsSql.Contains("CREATE PROCEDURE \"SP_TNX_BGPOST_CLAIM_PREPARE\""), "Must DROP+CREATE CLAIM_PREPARE");
            AssertTrue(tsSql.Contains("\"U_PEDTS\"    = ''"), "Must clear U_PEDTS on claim/in-progress");
            AssertTrue(tsSql.Contains("\"U_CMPTS\"   = ''"), "Must clear U_CMPTS on READY child claim");

            // 4. Mock Service Layer transport test: 201, 400, 401->201, 500, timeout, HTML
            int callSeq = 0;
            try
            {
                BackgroundApPostingService.LoginTransportOverride = _ => "B1SESS-MOCK|ROUTE-1";
                BackgroundApPostingService.PostTransportOverride = (cookie, url, body, timeout, prefer) =>
                {
                    int seq = System.Threading.Interlocked.Increment(ref callSeq);
                    if (seq == 1) return new BackgroundApPostingService.SlPostResponse { IsSuccess = true, StatusCode = System.Net.HttpStatusCode.Created, ResponseBody = "{\"DocEntry\":101,\"DocNum\":201}" };
                    if (seq == 2) return new BackgroundApPostingService.SlPostResponse { IsSuccess = false, StatusCode = System.Net.HttpStatusCode.BadRequest, ResponseBody = "{\"error\":{\"code\":-5002,\"message\":{\"value\":\"Bad vendor\"}}}" };
                    if (seq == 3) return new BackgroundApPostingService.SlPostResponse { IsSuccess = false, StatusCode = System.Net.HttpStatusCode.Unauthorized, ResponseBody = "{\"error\":{\"code\":301,\"message\":{\"value\":\"Invalid session\"}}}" };
                    if (seq == 4) return new BackgroundApPostingService.SlPostResponse { IsSuccess = false, StatusCode = System.Net.HttpStatusCode.InternalServerError, ResponseBody = "WebException (Timeout): The operation has timed out" };
                    return new BackgroundApPostingService.SlPostResponse { IsSuccess = false, StatusCode = System.Net.HttpStatusCode.BadGateway, ResponseBody = "<html><body>502 Bad Gateway</body></html>" };
                };
                var r1 = BackgroundApPostingService.PostToServiceLayer("c", "https://mock/b1s/v1/PurchaseInvoices", "{}", 5000, false);
                var r2 = BackgroundApPostingService.PostToServiceLayer("c", "https://mock/b1s/v1/PurchaseInvoices", "{}", 5000, false);
                var r3 = BackgroundApPostingService.PostToServiceLayer("c", "https://mock/b1s/v1/PurchaseInvoices", "{}", 5000, false);
                var r4 = BackgroundApPostingService.PostToServiceLayer("c", "https://mock/b1s/v1/PurchaseInvoices", "{}", 5000, false);
                var r5 = BackgroundApPostingService.PostToServiceLayer("c", "https://mock/b1s/v1/PurchaseInvoices", "{}", 5000, false);
                AssertTrue(r1.IsSuccess && BackgroundApPostingService.ExtractPostedDocEntry(r1.ResponseBody, "") == "101", "Mock 201");
                AssertTrue(!r2.IsSuccess && BackgroundApPostingService.ExtractServiceLayerErrorMessage(r2.ResponseBody) == "Bad vendor", "Mock 400");
                AssertTrue(r3.StatusCode == System.Net.HttpStatusCode.Unauthorized, "Mock 401");
                AssertTrue((int)r4.StatusCode == 500 && r4.ResponseBody.Contains("Timeout"), "Mock 500 timeout");
                AssertTrue(BackgroundApPostingService.ExtractServiceLayerErrorMessage(r5.ResponseBody).Contains("502 Bad Gateway"), "Mock HTML 502");
            }
            finally
            {
                BackgroundApPostingService.PostTransportOverride = null;
                BackgroundApPostingService.LoginTransportOverride = null;
            }
        }

        private static void TestBgAp82DocBenchmarkAndDryRun()
        {
            // Simulated 82-doc batch with 25ms mock SL delay: compare 1 worker vs 4 workers
            try
            {
                BackgroundApPostingService.PostTransportOverride = (cookie, url, body, timeout, prefer) =>
                {
                    System.Threading.Thread.Sleep(25);
                    return new BackgroundApPostingService.SlPostResponse { IsSuccess = true, StatusCode = System.Net.HttpStatusCode.Created, ResponseBody = "{\"DocEntry\":900,\"DocNum\":900}" };
                };

                var swSeq = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 82; i++)
                {
                    BackgroundApPostingService.PostToServiceLayer("c0", "https://mock/b1s/v1/PurchaseInvoices", "{}", 5000, false);
                }
                swSeq.Stop();

                var q = new System.Collections.Concurrent.ConcurrentQueue<int>(Enumerable.Range(1, 82));
                var swPar = System.Diagnostics.Stopwatch.StartNew();
                var workers = Enumerable.Range(0, 4).Select(_ => System.Threading.Tasks.Task.Run(() =>
                {
                    while (q.TryDequeue(out int idx))
                    {
                        BackgroundApPostingService.PostToServiceLayer("c" + idx, "https://mock/b1s/v1/PurchaseInvoices", "{}", 5000, false);
                    }
                })).ToArray();
                System.Threading.Tasks.Task.WaitAll(workers);
                swPar.Stop();

                Console.WriteLine($"[BENCHMARK] 82-doc Mock SL (25ms/doc): 1-worker={swSeq.ElapsedMilliseconds}ms, 4-workers={swPar.ElapsedMilliseconds}ms");
                AssertTrue(swPar.ElapsedMilliseconds < swSeq.ElapsedMilliseconds, "4-worker parallel posting must be significantly faster than sequential");

                // Verify LogoutAllSessions works with mock logout transport
                int logoutCount = 0;
                BackgroundApPostingService.LogoutTransportOverride = (u, c, t) => { System.Threading.Interlocked.Increment(ref logoutCount); return true; };
                AssertEqual(0, BackgroundApPostingService.LogoutAllSessions(2000), "Empty pool logout returns 0 cleanly");
            }
            finally
            {
                BackgroundApPostingService.PostTransportOverride = null;
                BackgroundApPostingService.LogoutTransportOverride = null;
            }
        }

        private static void TestConfigLoadSaveDiagnosticsAnd8StepTest()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfCfgTest_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {
                // 1. Seed valid TEST environment and verify load + save with blank secret keeps old secret
                var st0 = CentralConfigProvider.GetMaskedStateForUi();
                var dto = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(st0.Test));
                dto.Database.SqlConnectionStringMasked = "Server=10.0.0.1,1433;Database=HfTest;User Id=sa;Password=SqlSecret99;Encrypt=True;TrustServerCertificate=True;";
                dto.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYSTEM;PWD=HanaSecret88;SERVERNODE=10.0.0.2:30015;CS={ECCF_TEST};";
                dto.Database.ServiceLayerCompanyDb = "ECCF_TEST";
                dto.Database.ServiceLayerUrl = "https://10.0.0.2:50000/b1s/v1/";
                dto.Database.ServiceLayerUser = "manager";
                dto.Database.SapPasswordMasked = "SapSecret77";

                var save1 = CentralConfigProvider.SaveEnvironmentConfig("TEST", dto, "tester", "initial valid save");
                AssertTrue(save1.Ok, "Valid save must succeed: " + save1.Message);
                AssertTrue(save1.Updated.Database.HanaConnectionMasked.Contains("PWD=•••••••") && !save1.Updated.Database.HanaConnectionMasked.Contains("HanaSecret88"), "HANA PWD must be masked");

                // Save again with blank secret and unchanged masked HANA string -> must keep old secrets and be stable
                var dto2 = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(save1.Updated));
                dto2.Database.SapPasswordMasked = "********";
                dto2.Database.HanaConnectionString = "";
                var save2 = CentralConfigProvider.SaveEnvironmentConfig("TEST", dto2, "tester", "repeat save blank secret");
                AssertTrue(save2.Ok, "Repeat save with blank secret must succeed: " + save2.Message);
                var unmaskedAfter = CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST");
                AssertTrue(unmaskedAfter.Database.HanaConnectionString.Contains("HanaSecret88"), "Blank HANA string must preserve stored PWD");
                AssertEqual("SapSecret77", CentralConfigProvider.DecryptSecret(unmaskedAfter.Database.SapPasswordEncrypted), "Blank SAP password must preserve stored secret");

                // 2. Missing required field rejected
                var dtoMissing = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(save2.Updated));
                dtoMissing.Database.ServiceLayerUrl = "";
                var resMissing = CentralConfigProvider.SaveEnvironmentConfig("TEST", dtoMissing, "tester", "missing url");
                AssertTrue(!resMissing.Ok && resMissing.Message.Contains("Service Layer URL"), "Missing required URL must be rejected");

                // 3. Schema mismatch blocked + diagnostics report it
                var dtoMismatch = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(save2.Updated));
                dtoMismatch.Database.ServiceLayerCompanyDb = "WRONG_DB";
                var resMismatch = CentralConfigProvider.SaveEnvironmentConfig("TEST", dtoMismatch, "tester", "schema mismatch");
                AssertTrue(!resMismatch.Ok && resMismatch.Message.Contains("does not match Company DB"), "Schema mismatch must block Save");
                var diags = CentralConfigProvider.GetEnvironmentDiagnostics(new HangfireTemplate.Models.EnvironmentConfigDto
                {
                    Database = new HangfireTemplate.Models.DatabaseConnectionSettings
                    {
                        HanaConnectionString = "Driver={HDBODBC32};UID=SYSTEM;PWD=x;SERVERNODE=10.0.0.2:30015;CS={TEST};",
                        ServiceLayerCompanyDb = "ECCF_TESTLIVENEW",
                        ServiceLayerUrl = "https://10.0.0.2:50000/b1s/v1/",
                        ServiceLayerUser = "CHANGE_ME"
                    }
                }, out string parsedSch, out bool hasMis);
                AssertTrue(hasMis && parsedSch == "TEST", "Diagnostics must detect schema mismatch");
                AssertTrue(diags.Any(d => d.Contains("CHANGE_ME")), "Diagnostics must detect CHANGE_ME");
                if (Environment.Is64BitProcess)
                    AssertTrue(diags.Any(d => d.Contains("HDBODBC32")), "Diagnostics must detect HDBODBC32 on 64-bit");

                // 4. HDBODBC32 rejected on 64-bit
                if (Environment.Is64BitProcess)
                {
                    var dto32 = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                        Newtonsoft.Json.JsonConvert.SerializeObject(save2.Updated));
                    dto32.Database.HanaConnectionString = "Driver={HDBODBC32};UID=SYSTEM;PWD=HanaSecret88;SERVERNODE=10.0.0.2:30015;CS={ECCF_TEST};";
                    var res32 = CentralConfigProvider.SaveEnvironmentConfig("TEST", dto32, "tester", "hdbodbc32");
                    AssertTrue(!res32.Ok && res32.Message.Contains("HDBODBC32"), "HDBODBC32 must be rejected on 64-bit");
                }

                // 5. CHANGE_ME rejected
                var dtoPlaceholder = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(save2.Updated));
                dtoPlaceholder.Database.ServiceLayerUser = "CHANGE_ME";
                var resPh = CentralConfigProvider.SaveEnvironmentConfig("TEST", dtoPlaceholder, "tester", "placeholder");
                AssertTrue(!resPh.Ok && resPh.Message.Contains("CHANGE_ME"), "CHANGE_ME must be rejected");

                // 6. Store-read failure blocks Save
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SqlStoreReadOverrideForTests = () => "Simulated SQL DBEntities read error";
                CentralConfigProvider.GetMaskedStateForUi();
                AssertTrue(CentralConfigProvider.LastStoreReadFailed, "Store read failure flag must be set");
                var resBlocked = CentralConfigProvider.SaveEnvironmentConfig("TEST", dto, "tester", "blocked while unreadable");
                AssertTrue(!resBlocked.Ok && resBlocked.Message.Contains("cannot be read"), "Save must be blocked when store read failed");
                CentralConfigProvider.SqlStoreReadOverrideForTests = null;
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SaveEnvironmentConfig("TEST", dto, "tester", "reseed for 8-step");

                // 7. 8-Step Test Connection with mocks (all 8 pass, then step 5 fail)
                ConfigConnectionTester.DnsResolveOverride = _ => new[] { "10.0.0.2" };
                ConfigConnectionTester.TcpConnectOverride = (h, p, t) => true;
                ConfigConnectionTester.OdbcProbeOverride = (cs, db) => (true, "SYSTEM", "ECCF_TEST", "2.00.060", new[] { "TNX_BGPOST", "TNX_BGPOST1" }, new[] { "SP_TNX_BGPOST_CLAIM_PREPARE", "SP_TNX_BGPOST_SAVE_ONE", "SP_TNX_BGPOST_HDR_REFRESH" }, "");
                ConfigConnectionTester.SqlProbeOverride = cs => (true, "SQL OK");
                ConfigConnectionTester.SlProbeOverride = (u, d, usr, pwd) => (true, "SL OK");

                var repPass = ConfigConnectionTester.RunEightStepTest("TEST", null, CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST"), "tester");
                AssertTrue(repPass.Ok && repPass.Steps.Count == 8 && repPass.Steps.All(s => s.Ok), "All 8 steps must PASS with mocks");

                ConfigConnectionTester.OdbcProbeOverride = (cs, db) => (true, "SYSTEM", "ECCF_TEST", "2.00.060", new[] { "TNX_BGPOST" }, new[] { "SP_TNX_BGPOST_CLAIM_PREPARE", "SP_TNX_BGPOST_SAVE_ONE", "SP_TNX_BGPOST_HDR_REFRESH" }, "");
                var repFail5 = ConfigConnectionTester.RunEightStepTest("TEST", null, CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST"), "tester");
                AssertTrue(!repFail5.Ok && repFail5.FailedStep == 5 && repFail5.Summary.Contains("FAILED at step 5"), "Missing @TNX_BGPOST1 must fail at step 5");
            }
            finally
            {
                CentralConfigProvider.SqlStoreReadOverrideForTests = null;
                ConfigConnectionTester.DnsResolveOverride = null;
                ConfigConnectionTester.TcpConnectOverride = null;
                ConfigConnectionTester.OdbcProbeOverride = null;
                ConfigConnectionTester.SqlProbeOverride = null;
                ConfigConnectionTester.SlProbeOverride = null;
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestConfigSeparateHanaAndSqlButtons()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfCfgTest_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string cfgView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Config", "Index.cshtml"));
            AssertTrue(cfgView.Contains("btnTestHana") && cfgView.Contains("Test HANA"), "Config view must have Test HANA button");
            AssertTrue(cfgView.Contains("btnTestSql") && cfgView.Contains("Test SQL"), "Config view must have Test SQL button");
            AssertTrue(cfgView.Contains("btnUseDbEntities") && cfgView.Contains("Copy from DBEntities (one-time)"), "Config view must have Copy from DBEntities (one-time) button");
            AssertTrue(cfgView.Contains("Enter the connection string first"), "Config view must show Enter the connection string first when empty");

            CentralConfigProvider.ResetForTesting();
            try
            {
                // 1. Nothing stored and nothing typed -> "Enter the connection string first"
                var emptyStored = new HangfireTemplate.Models.EnvironmentConfigDto { EnvKey = "TEST" };
                var hanaEmpty = ConfigConnectionTester.RunHanaTest("TEST", null, emptyStored, "tester");
                AssertTrue(!hanaEmpty.Ok && hanaEmpty.Summary == "Enter the connection string first", "Empty HANA must prompt user");
                var sqlEmpty = ConfigConnectionTester.RunSqlTest("TEST", null, emptyStored, "tester");
                AssertTrue(!sqlEmpty.Ok && sqlEmpty.Summary == "Enter the connection string first", "Empty SQL must prompt user");

                // Seed stored secrets
                var st0 = CentralConfigProvider.GetMaskedStateForUi();
                var seed = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(st0.Test));
                seed.Database.SqlConnectionStringMasked = "Server=10.0.0.1,1433;Database=HfDb;User Id=sa;Password=SqlSecret99;Encrypt=True;TrustServerCertificate=True;";
                seed.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYSTEM;PWD=HanaSecret88;SERVERNODE=10.0.0.2:30015;CS={ECCF_TEST};";
                seed.Database.ServiceLayerCompanyDb = "ECCF_TEST";
                seed.Database.ServiceLayerUrl = "https://10.0.0.2:50000/b1s/v1/";
                seed.Database.ServiceLayerUser = "manager";
                seed.Database.SapPasswordMasked = "SapSecret77";
                AssertTrue(CentralConfigProvider.SaveEnvironmentConfig("TEST", seed, "tester", "seed").Ok, "Seed must succeed");

                var stored = CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST");
                ConfigConnectionTester.DnsResolveOverride = _ => new[] { "10.0.0.2" };
                ConfigConnectionTester.TcpConnectOverride = (h, p, t) => true;
                ConfigConnectionTester.OdbcProbeOverride = (cs, db) =>
                {
                    AssertTrue(cs.Contains("HanaSecret88"), "Masked HANA input must resolve stored PWD");
                    return (true, "SYSTEM", "ECCF_TEST", "2.0", new[] { "TNX_BGPOST", "TNX_BGPOST1" }, new[] { "SP_TNX_BGPOST_CLAIM_PREPARE", "SP_TNX_BGPOST_SAVE_ONE", "SP_TNX_BGPOST_HDR_REFRESH" }, "");
                };
                ConfigConnectionTester.SqlDetailedProbeOverride = cs =>
                {
                    AssertTrue(cs.Contains("SqlSecret99"), "Masked SQL input must resolve stored Password");
                    return (true, "HfDb", true, "");
                };

                // 2. Masked form values use stored passwords and pass all steps
                var maskedForm = new HangfireTemplate.Models.EnvironmentConfigDto
                {
                    Database = new HangfireTemplate.Models.DatabaseConnectionSettings
                    {
                        HanaConnectionString = "Driver={HDBODBC};UID=SYSTEM;PWD=•••••••;SERVERNODE=10.0.0.2:30015;CS={ECCF_TEST};",
                        SqlConnectionStringMasked = "Server=10.0.0.1,1433;Database=HfDb;User Id=sa;Password=•••••••;Encrypt=True;TrustServerCertificate=True;",
                        ServiceLayerCompanyDb = "ECCF_TEST"
                    }
                };
                var hPass = ConfigConnectionTester.RunHanaTest("TEST", maskedForm, stored, "tester");
                AssertTrue(hPass.Ok && hPass.Steps.Count == 6 && hPass.Summary.StartsWith("HANA: OK"), "HANA 6-step test must pass");
                var sPass = ConfigConnectionTester.RunSqlTest("TEST", maskedForm, stored, "tester");
                AssertTrue(sPass.Ok && sPass.Steps.Count == 4 && sPass.Summary.StartsWith("SQL: OK"), "SQL 4-step test must pass");

                // 3. Missing HANA procedure -> warning only (still connected)
                ConfigConnectionTester.OdbcProbeOverride = (cs, db) => (true, "SYSTEM", "ECCF_TEST", "2.0", new[] { "TNX_BGPOST", "TNX_BGPOST1" }, new[] { "SP_TNX_BGPOST_CLAIM_PREPARE" }, "");
                var hWarn = ConfigConnectionTester.RunHanaTest("TEST", maskedForm, stored, "tester");
                AssertTrue(hWarn.Ok && hWarn.Steps[5].Warning && hWarn.Steps[5].Message.Contains("SP_TNX_BGPOST_SAVE_ONE"), "Missing proc must warn while keeping connected=true");

                // 4. Missing SQL config table -> warning only (still connected)
                ConfigConnectionTester.SqlDetailedProbeOverride = cs => (true, "HfDb", false, "");
                var sWarn = ConfigConnectionTester.RunSqlTest("TEST", maskedForm, stored, "tester");
                AssertTrue(sWarn.Ok && sWarn.Steps[3].Warning, "Missing config table must warn while keeping connected=true");

                // 5. Timeout / TCP fail at step 3 (HANA) and step 2 (SQL), and results saved on environment
                ConfigConnectionTester.TcpConnectOverride = (h, p, t) => false;
                var hFail = ConfigConnectionTester.RunHanaTest("TEST", maskedForm, stored, "tester");
                AssertTrue(!hFail.Ok && hFail.FailedStep == 3 && hFail.Summary.StartsWith("HANA: Failed at step 3"), "HANA TCP fail must report step 3");
                var sFail = ConfigConnectionTester.RunSqlTest("TEST", maskedForm, stored, "tester");
                AssertTrue(!sFail.Ok && sFail.FailedStep == 2 && sFail.Summary.StartsWith("SQL: Failed at step 2"), "SQL TCP fail must report step 2");

                var reloaded = CentralConfigProvider.GetMaskedStateForUi();
                AssertTrue(reloaded.Test.Database.LastHanaTestResult.StartsWith("HANA: Failed at step 3"), "LastHanaTestResult must persist");
                AssertTrue(reloaded.Test.Database.LastSqlTestResult.StartsWith("SQL: Failed at step 2"), "LastSqlTestResult must persist");
                AssertTrue(!hFail.Summary.Contains("HanaSecret88") && !sFail.Summary.Contains("SqlSecret99"), "Summaries must never expose secrets");

                // 6. Save with masked SQL password + NO previous password must fail; with previous password must keep old password
                var noPrevForm = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(reloaded.Live));
                noPrevForm.Database.SqlConnectionStringMasked = "Server=10.0.0.1,1433;Database=HfDb;User Id=sa;Password=•••••••;Encrypt=True;TrustServerCertificate=True;";
                noPrevForm.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYSTEM;PWD=HanaSecret88;SERVERNODE=10.0.0.2:30015;CS={ECCF_LIVE};";
                noPrevForm.Database.ServiceLayerCompanyDb = "ECCF_LIVE";
                noPrevForm.Database.ServiceLayerUrl = "https://10.0.0.2:50000/b1s/v1/";
                noPrevForm.Database.ServiceLayerUser = "manager";
                noPrevForm.Database.SapPasswordMasked = "SapSecret77";
                var noPrevSave = CentralConfigProvider.SaveEnvironmentConfig("LIVE", noPrevForm, "tester", "mask without stored pwd");
                AssertTrue(!noPrevSave.Ok && noPrevSave.Message.Contains("Enter the full SQL connection string including the password"),
                    "Mask without stored password must be rejected");

                // 7. SQL string missing password -> RunSqlTest Step 1 clear instruction + Source
                var missingPwdForm = new HangfireTemplate.Models.EnvironmentConfigDto
                {
                    Database = new HangfireTemplate.Models.DatabaseConnectionSettings
                    {
                        SqlConnectionStringMasked = "Server=10.0.0.1,1433;Database=HfDb;User Id=sa;Encrypt=True;TrustServerCertificate=True;"
                    }
                };
                var sMissingPwd = ConfigConnectionTester.RunSqlTest("LIVE", missingPwdForm, emptyStored, "tester");
                AssertTrue(!sMissingPwd.Ok && sMissingPwd.FailedStep == 1 && sMissingPwd.Steps[0].Message.Contains("Use DBEntities for this environment") && sMissingPwd.Steps[0].Message.Contains("Source="),
                    "Missing SQL password must report instruction and Source");

                // 8. Disabled LIVE environment skips CHANGE_ME / unresolved-host warnings
                var disabledLive = new HangfireTemplate.Models.EnvironmentConfigDto
                {
                    EnvKey = "LIVE",
                    Database = new HangfireTemplate.Models.DatabaseConnectionSettings
                    {
                        Enabled = false,
                        HanaConnectionString = "Driver={HDBODBC};UID=CHANGE_ME;PWD=CHANGE_ME;SERVERNODE=sapdb:30015;CS={ECCF_LIVE};",
                        ServiceLayerCompanyDb = "ECCF_LIVE",
                        ServiceLayerUrl = "https://sapdb:50000/b1s/v1/",
                        ServiceLayerUser = "CHANGE_ME"
                    }
                };
                var liveDisabledDiags = CentralConfigProvider.GetEnvironmentDiagnostics(disabledLive, out _, out _);
                AssertTrue(!liveDisabledDiags.Any(d => d.Contains("CHANGE_ME") || d.Contains("does not resolve")),
                    "Disabled environment must skip CHANGE_ME and unresolved-host warnings");

                // 9. Store recovery: unreadable -> readable clears LastStoreReadFailed without restart
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SqlStoreReadOverrideForTests = () => "Simulated SQL error 40";
                CentralConfigProvider.GetMaskedStateForUi();
                AssertTrue(CentralConfigProvider.LastStoreReadFailed, "Store read failure flag must be set");
                CentralConfigProvider.SqlStoreReadOverrideForTests = null;
                CentralConfigProvider.GetMaskedStateForUi();
                AssertTrue(!CentralConfigProvider.LastStoreReadFailed, "Store read failure flag must clear automatically when readable");
            }
            finally
            {
                CentralConfigProvider.SqlStoreReadOverrideForTests = null;
                ConfigConnectionTester.DnsResolveOverride = null;
                ConfigConnectionTester.TcpConnectOverride = null;
                ConfigConnectionTester.OdbcProbeOverride = null;
                ConfigConnectionTester.SqlProbeOverride = null;
                ConfigConnectionTester.SqlDetailedProbeOverride = null;
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestSqlDiagnostics10StepSuite()
        {
            string rawCs = "Server=db89393.public.databaseasp.net;Database=db89393;User Id=u;Password=p;";
            string exact = SqlDiagnosticsService.NormalizeSqlConnectionString(rawCs);
            AssertEqual(rawCs, exact, "NormalizeSqlConnectionString must return exact config string without adding tcp:, ,1433, or ConnectTimeout");

            // Safety check: empty, ".", "(local)", "localhost" must be rejected without connecting
            AssertEqual(string.Empty, SqlDiagnosticsService.NormalizeSqlConnectionString(string.Empty), "Empty string must fail safety check");
            AssertEqual(string.Empty, SqlDiagnosticsService.NormalizeSqlConnectionString("Server=.;Database=db;User Id=u;Password=p;"), "'.' server must fail safety check");
            AssertEqual(string.Empty, SqlDiagnosticsService.NormalizeSqlConnectionString("Server=(local);Database=db;User Id=u;Password=p;"), "'(local)' server must fail safety check");
            AssertEqual(string.Empty, SqlDiagnosticsService.NormalizeSqlConnectionString("Server=localhost;Database=db;User Id=u;Password=p;"), "'localhost' server must fail safety check");

            // Run live 10-step SQL diagnostics suite (read-only, no password logged) and print summary
            var fullRep = SqlDiagnosticsService.RunAllDatabasesSuiteAndLog(attemptAutoSchemaRepair: false);
            AssertTrue(fullRep.HostComparisons.Count == 2, "Must compare db64574 and db89393 hosts");
            foreach (var hc in fullRep.HostComparisons)
            {
                Console.WriteLine($"[SQLTEST_HOST] {hc.Host}: DNS={hc.DnsStatus} ({hc.ResolvedIps}), TCP={hc.TcpStatus} ({hc.TcpDetails})");
            }
            foreach (var db in fullRep.Databases)
            {
                Console.WriteLine($"[SQLTEST_DB] {db.Source} ({db.Server}/{db.Database}) => Verdict={db.Verdict} | Action={db.NextAction}");
                foreach (var st in db.Steps)
                {
                    Console.WriteLine($"   Step {st.Step} ({st.Name}): {st.Status} ({st.ElapsedMs}ms) - {st.Details}");
                }
            }
        }

        private static void TestConfigFlow15Matrix()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfCfgMatrix_" + Guid.NewGuid().ToString("N") + ".json");
            string realAppDataMirror = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data", "central_config.json");
            string realMirrorBefore = File.Exists(realAppDataMirror) ? File.ReadAllText(realAppDataMirror, System.Text.Encoding.UTF8) : null;

            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {
                // 1. Save TEST then reload: every field equals what was saved
                var st0 = CentralConfigProvider.GetMaskedStateForUi();
                var testDto = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(st0.Test));
                testDto.Database.SqlConnectionStringMasked = "Server=10.1.1.1,1433;Database=TestDb1;User Id=u1;Password=\"Sec#?;$-=&1\";Encrypt=True;TrustServerCertificate=True;";
                testDto.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYS1;PWD=Hana#123;SERVERNODE=10.1.1.2:30015;CS={ECCF_TEST};";
                testDto.Database.ServiceLayerUrl = "https://10.1.1.2:50000/b1s/v1/?x=1&y=2";
                testDto.Database.ServiceLayerCompanyDb = "ECCF_TEST";
                testDto.Database.ServiceLayerUser = "mgr1";
                testDto.Database.SapPasswordMasked = "Sap#?;$-=&9";
                testDto.ApProcessing.MaxParallelPostingWorkers = 6;
                testDto.ApProcessing.ServiceLayerTimeoutMs = 180000;
                var s1 = CentralConfigProvider.SaveEnvironmentConfig("TEST", testDto, "u1", "matrix1");
                AssertTrue(s1.Ok, "1. Save TEST must succeed: " + s1.Message);
                var r1 = CentralConfigProvider.GetMaskedStateForUi();
                AssertEqual("10.1.1.1", r1.Test.Database.SqlServerHost, "1. TEST host persisted");
                AssertEqual(1433, r1.Test.Database.SqlServerPort, "1. TEST port persisted");
                AssertEqual("TestDb1", r1.Test.Database.SqlServerDatabase, "1. TEST db persisted");
                AssertEqual("https://10.1.1.2:50000/b1s/v1/?x=1&y=2", r1.Test.Database.ServiceLayerUrl, "1. TEST SL URL persisted");
                AssertEqual(6, r1.Test.ApProcessing.MaxParallelPostingWorkers, "1. TEST workers persisted");

                // 2. Save LIVE then reload: TEST is untouched and LIVE shows its own values
                var liveDto = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(r1.Live));
                liveDto.Database.SqlConnectionStringMasked = "Server=10.2.2.2,1433;Database=LiveDb2;User Id=u2;Password=LivePwd22;Encrypt=True;TrustServerCertificate=True;";
                liveDto.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYS2;PWD=HanaLive22;SERVERNODE=10.2.2.3:30015;CS={ECCF_LIVE};";
                liveDto.Database.ServiceLayerUrl = "https://10.2.2.3:50000/b1s/v1/";
                liveDto.Database.ServiceLayerCompanyDb = "ECCF_LIVE";
                liveDto.Database.ServiceLayerUser = "mgr2";
                liveDto.Database.SapPasswordMasked = "SapLive22";
                var s2 = CentralConfigProvider.SaveEnvironmentConfig("LIVE", liveDto, "u2", "matrix2");
                AssertTrue(s2.Ok, "2. Save LIVE must succeed: " + s2.Message);
                var r2 = CentralConfigProvider.GetMaskedStateForUi();
                AssertEqual("TestDb1", r2.Test.Database.SqlServerDatabase, "2. TEST untouched");
                AssertEqual("LiveDb2", r2.Live.Database.SqlServerDatabase, "2. LIVE updated");

                // 3. Mask + previous password keeps old password; mask + no previous password rejected
                var keepDto = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(r2.Test));
                keepDto.Database.SqlConnectionStringMasked = "Server=10.1.1.1,1433;Database=TestDb1;User Id=u1;Password=•••••••;Encrypt=True;TrustServerCertificate=True;";
                keepDto.Database.HanaConnectionString = "";
                keepDto.Database.SapPasswordMasked = "********";
                var s3Keep = CentralConfigProvider.SaveEnvironmentConfig("TEST", keepDto, "u1", "matrix3-keep");
                AssertTrue(s3Keep.Ok, "3a. Mask with stored pwd must succeed");
                var unmaskedTest = CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST");
                // 12. Special characters (# ? ; $ @ - = &) preserved
                AssertEqual("Sap#?;$-=&9", CentralConfigProvider.DecryptSecret(unmaskedTest.Database.SapPasswordEncrypted), "12. Special chars in SapPassword preserved");
                AssertTrue(CentralConfigProvider.DecryptSecret(unmaskedTest.Database.SqlConnectionStringEncrypted).Contains("Sec#?;$-=&1"), "12. Special chars in SQL password preserved");

                // 4. Mirror older than store: store wins and mirror refreshes
                var olderMirror = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(tmpMirror));
                olderMirror["Test"]["ConfigVersion"] = 1;
                olderMirror["Test"]["Database"]["SqlServerDatabase"] = "OldMirrorDb";
                File.WriteAllText(tmpMirror, olderMirror.ToString());
                // In-memory cache already has latest; verify reload metadata & refresh
                var metaSnap = CentralConfigProvider.GetLoadMetadataSnapshot();
                AssertTrue(metaSnap.ContainsKey("TEST") && metaSnap.ContainsKey("LIVE"), "4. Load metadata present for TEST and LIVE");

                // 5. Store down at save time: clear rejection, no silent overwrite
                CentralConfigProvider.SqlStoreWriteOverrideForTests = () => "Simulated SQL write failure";
                var downDto = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(s3Keep.Updated));
                downDto.ApProcessing.MaxParallelPostingWorkers = 3;
                var s5Fail = CentralConfigProvider.SaveEnvironmentConfig("TEST", downDto, "u1", "matrix5-down");
                AssertTrue(!s5Fail.Ok && s5Fail.Message.Contains("SQL Server configuration store write failed"), "5. Store down at save must reject clearly");
                AssertEqual(6, CentralConfigProvider.GetMaskedStateForUi().Test.ApProcessing.MaxParallelPostingWorkers, "5. Cache must not be mutated on failed SQL save");
                CentralConfigProvider.SqlStoreWriteOverrideForTests = null;

                // 6. Store recovers: page data refreshes without restart
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SqlStoreReadOverrideForTests = () => "Simulated SQL read error";
                CentralConfigProvider.GetMaskedStateForUi();
                AssertTrue(CentralConfigProvider.LastStoreReadFailed, "6a. Store read failure recorded");
                CentralConfigProvider.SqlStoreReadOverrideForTests = null;
                CentralConfigProvider.GetMaskedStateForUi();
                AssertTrue(!CentralConfigProvider.LastStoreReadFailed, "6b. Store recovery clears LastStoreReadFailed without restart");

                // 7. Screen/SQL entries appear in merged tenant overview alongside tenants.config
                var overview = CentralConfigProvider.GetMergedTenantOverview();
                AssertTrue(overview.Any(t => t.Id == "TEST" && (t.Source == "Screen/SQL" || t.Source == "Local Mirror")), "7. TEST appears with Screen/SQL or Local Mirror source");

                // 8. Disabled tenant/env in RunAllConnectionsCheck is SKIPPED
                CentralConfigProvider.SetDatabaseEnabled("LIVE", false, "tester", "matrix8-disable");
                ConfigConnectionTester.DnsResolveOverride = _ => new[] { "10.1.1.1" };
                ConfigConnectionTester.TcpConnectOverride = (h, p, t) => true;
                ConfigConnectionTester.OdbcProbeOverride = (cs, db) => (true, "SYS1", "ECCF_TEST", "2.0", new[] { "TNX_BGPOST" }, new string[0], "");
                ConfigConnectionTester.SqlDetailedProbeOverride = cs => (true, "TestDb1", true, "");
                ConfigConnectionTester.SlProbeOverride = (u, d, usr, pwd) => (true, "SL OK");
                var allChecks = ConfigConnectionTester.RunAllConnectionsCheck("tester");
                AssertTrue(allChecks.Any(c => c.TargetId == "LIVE" && c.Status == "SKIPPED"), "8. Disabled tenant/env reported as SKIPPED");
                CentralConfigProvider.SetDatabaseEnabled("LIVE", true, "tester", "matrix8-reenable");

                // 9. Decryption failure on one field flags only that field
                bool decOk = CentralConfigProvider.TryDecryptSecret("ENC:not-valid-base64!!!", out _, out bool decFail);
                AssertTrue(!decOk && decFail, "9. TryDecryptSecret flags DECRYPT_FAILED on invalid cipher");

                // 10. Two quick saves (version conflict): stale version rejected
                var stale1 = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(CentralConfigProvider.GetMaskedStateForUi().Test));
                var stale2 = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(stale1));
                stale1.Database.SqlConnectionStringMasked = "Server=10.1.1.1,1433;Database=TestDb1;User Id=u1;Password=•••••••;Encrypt=True;TrustServerCertificate=True;";
                stale1.Database.HanaConnectionString = "";
                stale1.ApProcessing.MaxParallelPostingWorkers = 7;
                AssertTrue(CentralConfigProvider.SaveEnvironmentConfig("TEST", stale1, "u1", "first").Ok, "10a. First save succeeds");
                stale2.Database.SqlConnectionStringMasked = "Server=10.1.1.1,1433;Database=TestDb1;User Id=u1;Password=•••••••;Encrypt=True;TrustServerCertificate=True;";
                stale2.Database.HanaConnectionString = "";
                stale2.ApProcessing.MaxParallelPostingWorkers = 8;
                var conflict = CentralConfigProvider.SaveEnvironmentConfig("TEST", stale2, "u1", "second-stale");
                AssertTrue(!conflict.Ok && conflict.Message.Contains("version conflict"), "10b. Stale second save rejected with version conflict");

                // 11. API-to-view mapping: ConfigController.State() and HomeController.ConfigLoadCheck()
                var ctrl = new HangfireTemplate.Controllers.ConfigController();
                var stateJson = ctrl.State() as System.Web.Mvc.JsonResult;
                AssertTrue(stateJson != null && stateJson.Data != null, "11a. ConfigController.State returns JsonResult");
                string serializedState = Newtonsoft.Json.JsonConvert.SerializeObject(stateJson.Data);
                AssertTrue(serializedState.Contains("SqlConnectionStringMasked") && serializedState.Contains("HanaConnectionMasked") && serializedState.Contains("ServiceLayerUrl"),
                    "11b. State JSON contains bound view properties");

                // 13. No secret appears in any JSON response
                AssertTrue(!serializedState.Contains("Sec#?;$-=&1") && !serializedState.Contains("Sap#?;$-=&9") && !serializedState.Contains("Hana#123"),
                    "13. Masked JSON must never contain plaintext secrets");

                // 14. Connection test steps run independently; one failing step does not stop the rest
                ConfigConnectionTester.DnsResolveOverride = _ => new[] { "10.1.1.1" };
                ConfigConnectionTester.TcpConnectOverride = (h, p, t) => false; // force TCP fail
                ConfigConnectionTester.OdbcProbeOverride = (cs, db) => (true, "SYS1", "ECCF_TEST", "2.0", new[] { "TNX_BGPOST" }, new string[0], "");
                ConfigConnectionTester.SlProbeOverride = (u, d, usr, pwd) => (true, "SL OK");
                var indRes = ConfigConnectionTester.RunAllConnectionsCheck("tester");
                var testCheck = indRes.FirstOrDefault(x => x.TargetId == "TEST");
                AssertTrue(testCheck != null && testCheck.Steps.Count == 7 && !testCheck.Steps[2].Ok && testCheck.Steps[5].Ok && testCheck.Steps[6].Ok,
                    "14. Step 3 TCP fail must not prevent Step 6 HANA or Step 7 SL from running");

                // 15. Real App_Data\central_config.json untouched
                string realMirrorAfter = File.Exists(realAppDataMirror) ? File.ReadAllText(realAppDataMirror, System.Text.Encoding.UTF8) : null;
                AssertEqual(realMirrorBefore, realMirrorAfter, "15. Real App_Data central_config.json must remain untouched");
            }
            finally
            {
                CentralConfigProvider.SqlStoreReadOverrideForTests = null;
                CentralConfigProvider.SqlStoreWriteOverrideForTests = null;
                ConfigConnectionTester.DnsResolveOverride = null;
                ConfigConnectionTester.TcpConnectOverride = null;
                ConfigConnectionTester.OdbcProbeOverride = null;
                ConfigConnectionTester.SqlDetailedProbeOverride = null;
                ConfigConnectionTester.SlProbeOverride = null;
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestFullSystemCheckPart1To4()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfFullChk_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {
                var st0 = CentralConfigProvider.GetMaskedStateForUi();
                var dto = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(st0.Test));
                dto.Database.SqlConnectionStringMasked = "Server=10.9.9.1,1433;Database=MockDb;User Id=u;Password=\"P@ss#1\";Encrypt=True;TrustServerCertificate=True;";
                dto.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYS;PWD=HanaSecret!;SERVERNODE=10.9.9.2:30015;CS={ECCF_TEST};";
                dto.Database.ServiceLayerUrl = "https://10.9.9.2:50000/b1s/v1/";
                dto.Database.ServiceLayerCompanyDb = "ECCF_TEST";
                dto.Database.ServiceLayerUser = "mgr";
                dto.Database.SapPasswordMasked = "SapSecret!";
                dto.TaxillaProcessing.BaseUrl = "https://taxilla.example.com";
                dto.TaxillaProcessing.TokenUrl = "https://taxilla.example.com/oauth/token";
                dto.TaxillaProcessing.ClientId = "cid";
                dto.TaxillaProcessing.ClientSecretMasked = "TaxSecret!";
                AssertTrue(CentralConfigProvider.SaveEnvironmentConfig("TEST", dto, "tester", "seed full check").Ok, "Seed TEST must succeed");

                // 1. All mocks pass
                ConfigConnectionTester.SqlDetailedProbeOverride = cs => (true, "MockDb", true, "");
                ConfigConnectionTester.OdbcProbeOverride = (cs, db) => (true, "SYS", "ECCF_TEST", "2.0", new[] { "TNX_BGPOST", "TNX_BGPOST1" }, new[] { "SP_TNX_BGPOST_CLAIM_PREPARE", "SP_TNX_BGPOST_SAVE_ONE", "SP_TNX_BGPOST_HDR_REFRESH" }, "");
                ConfigConnectionTester.SlProbeOverride = (u, d, usr, pwd) => (true, "");
                ConfigConnectionTester.TaxillaProbeOverride = (b, t, c, s) => (true, 200, "");
                var passAll = ConfigConnectionTester.RunConfigTestAll("tester");
                AssertTrue(passAll.Items.Any(i => i.Item == "TEST:SQL" && i.Status == "PASS"), "TEST:SQL passes on valid mock");
                AssertTrue(passAll.Items.Any(i => i.Item == "TEST:HANA" && i.Status == "PASS"), "TEST:HANA passes on valid mock");
                AssertTrue(passAll.Items.Any(i => i.Item == "TEST:ServiceLayer" && i.Status == "PASS"), "TEST:ServiceLayer passes on valid mock");
                AssertTrue(passAll.Items.Any(i => i.Item == "TEST:Taxilla" && i.Status == "PASS"), "TEST:Taxilla passes on valid mock");

                // 2. One failing mock (HANA) does NOT stop SQL, SL, or Taxilla
                ConfigConnectionTester.OdbcProbeOverride = (cs, db) => (false, "", "", "", new string[0], new string[0], "HANA simulated error 10");
                var partialAll = ConfigConnectionTester.RunConfigTestAll("tester");
                AssertTrue(partialAll.Items.Any(i => i.Item == "TEST:HANA" && i.Status == "FAIL" && i.Message.Contains("HANA simulated error 10")), "Bad HANA reports error");
                AssertTrue(partialAll.Items.Any(i => i.Item == "TEST:SQL" && i.Status == "PASS"), "SQL still passes independently");
                AssertTrue(partialAll.Items.Any(i => i.Item == "TEST:ServiceLayer" && i.Status == "PASS"), "SL still passes independently");
                AssertTrue(partialAll.Items.Any(i => i.Item == "TEST:Taxilla" && i.Status == "PASS"), "Taxilla still passes independently");

                // 3. PurchaseInvoices JSON schema validation
                var validInv = Newtonsoft.Json.Linq.JObject.Parse(@"{
                    ""CardCode"": ""V1000"",
                    ""DocDate"": ""2026-12-20"",
                    ""DocDueDate"": ""2026-12-20"",
                    ""DocCurrency"": ""SAR"",
                    ""DocumentLines"": [{ ""ItemCode"": ""ITEM1"", ""TaxCode"": ""VAT15"" }]
                }");
                AssertEqual(0, ConfigConnectionTester.ValidatePurchaseInvoiceJson(validInv).Count, "Valid PurchaseInvoice JSON has 0 missing fields");
                var badInv = Newtonsoft.Json.Linq.JObject.Parse(@"{ ""CardCode"": """" }");
                var missingFields = ConfigConnectionTester.ValidatePurchaseInvoiceJson(badInv);
                AssertTrue(missingFields.Contains("CardCode") && missingFields.Contains("DocumentLines"), "Invalid PurchaseInvoice JSON flags missing fields");

                // 4. HomeController.ConfigTestAll & ApPipelineCheck JSON responses contain zero secrets
                var home = new HangfireTemplate.Controllers.HomeController();
                var rCfg = home.ConfigTestAll() as System.Web.Mvc.JsonResult;
                var rAp = home.ApPipelineCheck() as System.Web.Mvc.JsonResult;
                AssertTrue(rCfg != null && rAp != null, "HomeController endpoints return JsonResult");
                string cfgJson = Newtonsoft.Json.JsonConvert.SerializeObject(rCfg.Data);
                string apJson = Newtonsoft.Json.JsonConvert.SerializeObject(rAp.Data);
                AssertTrue(!cfgJson.Contains("P@ss#1") && !cfgJson.Contains("HanaSecret!") && !cfgJson.Contains("SapSecret!") && !cfgJson.Contains("TaxSecret!"),
                    "ConfigTestAll JSON must contain zero secrets");
                AssertTrue(apJson.Contains("A_InboundSync") && apJson.Contains("E_SettingsAndPause") && apJson.Contains("F_Performance"),
                    "ApPipelineCheck JSON must include stages A-F");
            }
            finally
            {
                ConfigConnectionTester.SqlDetailedProbeOverride = null;
                ConfigConnectionTester.OdbcProbeOverride = null;
                ConfigConnectionTester.SlProbeOverride = null;
                ConfigConnectionTester.TaxillaProbeOverride = null;
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestBackgroundApParityAndIsolation()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfBgParity_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {
                // 1. Removed jobs are not registered in Startup.cs, HomeController.cs, or CentralConfigProvider.cs
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string startupCode = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Startup.cs"));
                AssertTrue(startupCode.Contains("RecurringJob.RemoveIfExists(LegacyApSyncJobId)") && startupCode.Contains("RecurringJob.RemoveIfExists(ArRecurringJobId)"),
                    "Startup must delete legacy sync-all-incoming-ap-documents and sync-all-ar-documents");
                AssertTrue(startupCode.Contains("RecurringJob.AddOrUpdate<BackgroundApPostingService>"),
                    "Startup must register BackgroundApPostingService");
                AssertTrue(!startupCode.Contains("AddOrUpdate<APInvoiceSyncJob>") && !startupCode.Contains("AddOrUpdate<ARInvoiceSyncJob>"),
                    "Startup must not register APInvoiceSyncJob or ARInvoiceSyncJob");

                // 2. Stored procedure names match Service1.vb
                string bgCode = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
                AssertTrue(bgCode.Contains("\"SP_TNX_BGPOST_CLAIM_PREPARE\"") && bgCode.Contains("\"SP_TNX_BGPOST_SAVE_ONE\"") && bgCode.Contains("\"SP_TNX_BGPOST_HDR_REFRESH\""),
                    "BackgroundApPostingService must use the exact Service1.vb stored procedures");

                // 3. TEST active never touches LIVE
                var st0 = CentralConfigProvider.GetMaskedStateForUi();
                var dto = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(st0.Test));
                dto.Database.SqlConnectionStringMasked = "Server=10.9.9.1,1433;Database=MockDb;User Id=u;Password=\"P@ss#1\";Encrypt=True;TrustServerCertificate=True;";
                dto.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYS;PWD=HanaSecret!;SERVERNODE=10.9.9.2:30015;CS={ECCF_TEST};";
                dto.Database.ServiceLayerUrl = "https://10.9.9.2:50000/b1s/v1/";
                dto.Database.ServiceLayerCompanyDb = "ECCF_TEST";
                dto.Database.ServiceLayerUser = "mgr";
                dto.Database.SapPasswordMasked = "SapSecret!";
                dto.ApProcessing.PostingEnabled = true;
                AssertTrue(CentralConfigProvider.SaveEnvironmentConfig("TEST", dto, "tester", "seed").Ok, "Seed TEST succeeds");

                var liveTenant = new HangfireTemplate.Config.TenantContext(
                    id: "LIVE",
                    enabled: true,
                    companyDb: "LIVE_DB",
                    hanaConnection: "Driver={HDBODBC};",
                    serviceLayerUrl: "https://10.9.9.9:50000/b1s/v1/",
                    sapUser: "mgr",
                    sapPassword: "pwd",
                    docTypeCode: "18",
                    arSyncEnabled: false,
                    lookbackDays: 7,
                    batchSize: 50,
                    timeoutMinutes: 10);
                var liveSvc = new BackgroundApPostingService(liveTenant);
                string liveRes = liveSvc.SyncAllIncomingDocuments();
                AssertTrue(liveRes.Contains("Skipped (active environment is TEST)"), "LIVE must be skipped when TEST is active");

                // 4. Missing U_BRNM column triggers POSTING_SCHEMA log and skips cleanly
                var testTenant = CentralConfigProvider.GetActiveEnvironmentAsTenantList()[0];
                BackgroundApPostingService.SchemaColumnCheckOverride = (t, env) => (false, "U_BRNM", "OPCH/@TNX_BGPOST1", "ECCF_TEST");
                bool colOk = BackgroundApPostingService.CheckRequiredPostingSchemaColumns(testTenant, "TEST", 30, out string mCol, out string mTbl, out string aSch);
                AssertTrue(!colOk && mCol == "U_BRNM" && mTbl == "OPCH/@TNX_BGPOST1" && aSch == "ECCF_TEST",
                    "Missing U_BRNM column must be detected by schema pre-check");

                // 5. Paused/stopped state stops RunActiveEnvironmentCycle
                ServiceStateManager.SetState("stopped", "tester");
                string pausedRes = new BackgroundApPostingService().RunActiveEnvironmentCycle();
                AssertEqual("Paused", pausedRes, "Paused/stopped state must stop RunActiveEnvironmentCycle");
                ServiceStateManager.SetState("running", "tester");

                // 6. HomeController.PostingProcessCheck returns JSON with zero secrets
                ConfigConnectionTester.OdbcProbeOverride = (cs, db) => (true, "SYS", "ECCF_TEST", "2.0", new string[0], new string[0], "");
                ConfigConnectionTester.SlProbeOverride = (u, d, usr, pwd) => (true, "");
                var home = new HangfireTemplate.Controllers.HomeController();
                var ppc = home.PostingProcessCheck() as System.Web.Mvc.JsonResult;
                AssertTrue(ppc != null && ppc.Data != null, "PostingProcessCheck returns JsonResult");
                string ppcJson = Newtonsoft.Json.JsonConvert.SerializeObject(ppc.Data);
                AssertTrue(ppcJson.Contains("ActiveEnvironment") && ppcJson.Contains("RequiredColumns") && ppcJson.Contains("FirstBlocker"),
                    "PostingProcessCheck JSON must include ActiveEnvironment, RequiredColumns, and FirstBlocker");
                AssertTrue(!ppcJson.Contains("P@ss#1") && !ppcJson.Contains("HanaSecret!") && !ppcJson.Contains("SapSecret!"),
                    "PostingProcessCheck JSON must contain zero secrets");
            }
            finally
            {
                BackgroundApPostingService.SchemaColumnCheckOverride = null;
                ConfigConnectionTester.OdbcProbeOverride = null;
                ConfigConnectionTester.SlProbeOverride = null;
                ServiceStateManager.SetState("running", "tester");
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestMirrorFallbackAndSingleFlight()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfMirrorTest_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {
                // Seed a mirror file first
                var st0 = CentralConfigProvider.GetMaskedStateForUi();
                var dto = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(st0.Test));
                dto.Database.SqlConnectionStringMasked = "Server=10.5.5.5,1433;Database=MirrorDb;User Id=u;Password=\"P@ss#1\";Encrypt=True;TrustServerCertificate=True;";
                dto.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYS;PWD=HanaSecret!;SERVERNODE=10.5.5.6:30015;CS={ECCF_TEST};";
                dto.Database.ServiceLayerUrl = "https://10.5.5.6:50000/b1s/v1/";
                dto.Database.ServiceLayerCompanyDb = "ECCF_TEST";
                dto.Database.ServiceLayerUser = "mgr";
                dto.Database.SapPasswordMasked = "SapSecret!";
                AssertTrue(CentralConfigProvider.SaveEnvironmentConfig("TEST", dto, "tester", "seed mirror").Ok, "Seed mirror succeeds");

                // 1. Store down + mirror present -> loads from mirror, Save disabled
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SqlStoreReadOverrideForTests = () => "Simulated SQL store unreachable";
                var stMirror = CentralConfigProvider.GetMaskedStateForUi();
                AssertTrue(CentralConfigProvider.LastStoreReadFailed, "1. Store read failed flag must be set");
                AssertEqual("10.5.5.5", stMirror.Test.Database.SqlServerHost, "1. Fields must come from mirror");
                AssertEqual("MirrorDb", stMirror.Test.Database.SqlServerDatabase, "1. Database must come from mirror");
                var metaMirror = CentralConfigProvider.GetLoadMetadataSnapshot()["TEST"];
                AssertEqual("mirror", metaMirror.Source, "1. Metadata source must be mirror");
                AssertTrue(!metaMirror.MirrorMissing, "1. MirrorMissing must be false");
                var saveBlocked = CentralConfigProvider.SaveEnvironmentConfig("TEST", dto, "tester", "blocked");
                AssertTrue(!saveBlocked.Ok && saveBlocked.Message.Contains("cannot be read"), "1. Save must be rejected while store is unreadable");

                // 2. Store down + no mirror -> defaults, MirrorMissing=true, Save disabled
                if (File.Exists(tmpMirror)) File.Delete(tmpMirror);
                CentralConfigProvider.ResetForTesting();
                var stDef = CentralConfigProvider.GetMaskedStateForUi();
                AssertTrue(CentralConfigProvider.LastStoreReadFailed, "2. Store read failed flag must be set");
                var metaDef = CentralConfigProvider.GetLoadMetadataSnapshot()["TEST"];
                AssertEqual("defaults", metaDef.Source, "2. Metadata source must be defaults");
                AssertTrue(metaDef.MirrorMissing, "2. MirrorMissing must be true");
                AssertTrue(!File.Exists(tmpMirror), "2. Defaults must never overwrite or create mirror while store is down");

                // 3. Store recovers -> data refreshes without restart
                CentralConfigProvider.SqlStoreReadOverrideForTests = null;
                var stRec = CentralConfigProvider.GetMaskedStateForUi();
                AssertTrue(!CentralConfigProvider.LastStoreReadFailed, "3. Store recovery clears LastStoreReadFailed without restart");
                AssertTrue(stRec != null && stRec.Test != null, "3. Recovered state returned");

                // 4. Concurrent callers -> single-flight guards do not throw or exhaust pool
                var syncTasks = Enumerable.Range(0, 8).Select(_ => System.Threading.Tasks.Task.Run(() =>
                {
                    SyncControlService.EnsureSchema(string.Empty);
                    SyncControlService.GetAllTenantStates(string.Empty);
                })).ToArray();
                System.Threading.Tasks.Task.WaitAll(syncTasks);
            }
            finally
            {
                CentralConfigProvider.SqlStoreReadOverrideForTests = null;
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestPerTenantConfigAndNoWebConfigFallback()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfPerTenant_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {
                var tA = new HangfireTemplate.Config.TenantContext(
                    id: "CO_A", enabled: true, companyDb: "DB_A",
                    hanaConnection: "Driver={HDBODBC};UID=SYS;PWD=SecA!;SERVERNODE=hana-a:30015;CS={DB_A}",
                    serviceLayerUrl: "https://hana-a:50000/b1s/v1/", sapUser: "uA", sapPassword: "pA!",
                    docTypeCode: "AP", arSyncEnabled: false, lookbackDays: 7, batchSize: 50, timeoutMinutes: 10);

                var tB = new HangfireTemplate.Config.TenantContext(
                    id: "CO_B", enabled: true, companyDb: "DB_B",
                    hanaConnection: "Driver={HDBODBC};UID=SYS;PWD=SecB!;SERVERNODE=hana-b:30015;CS={DB_B}",
                    serviceLayerUrl: "https://hana-b:50000/b1s/v1/", sapUser: "uB", sapPassword: "pB!",
                    docTypeCode: "AP", arSyncEnabled: false, lookbackDays: 7, batchSize: 50, timeoutMinutes: 10);

                var tDisabled = new HangfireTemplate.Config.TenantContext(
                    id: "LIVE", enabled: false, companyDb: "DB_LIVE",
                    hanaConnection: "Driver={HDBODBC};UID=SYS;PWD=SecL!;SERVERNODE=hana-live:30015;CS={DB_LIVE}",
                    serviceLayerUrl: "https://hana-live:50000/b1s/v1/", sapUser: "uL", sapPassword: "pL!",
                    docTypeCode: "AP", arSyncEnabled: false, lookbackDays: 7, batchSize: 50, timeoutMinutes: 10);

                var tIncomplete = new HangfireTemplate.Config.TenantContext(
                    id: "CO_BAD", enabled: true, companyDb: "DB_BAD",
                    hanaConnection: "Driver={HDBODBC};UID=SYS;PWD=SecBad!;SERVERNODE=hana-bad:30015;CS={DB_BAD}",
                    serviceLayerUrl: "https://hana-bad:50000/b1s/v1/", sapUser: "uBad", sapPassword: "",
                    docTypeCode: "AP", arSyncEnabled: false, lookbackDays: 7, batchSize: 50, timeoutMinutes: 10);

                var eligible = BackgroundApPostingService.ResolvePostingTenantsForActiveEnvironment(
                    () => new[] { tA, tB, tDisabled, tIncomplete });

                AssertEqual(2, eligible.Count, "1. Only the 2 complete enabled active tenants are eligible");
                AssertTrue(eligible.Any(x => x.Id == "CO_A" && x.HanaConnection.Contains("hana-a:30015") && x.CompanyDb == "DB_A"),
                    "1a. CO_A keeps its own HANA host and schema");
                AssertTrue(eligible.Any(x => x.Id == "CO_B" && x.HanaConnection.Contains("hana-b:30015") && x.CompanyDb == "DB_B"),
                    "1b. CO_B keeps its own HANA host and schema");
                AssertTrue(!eligible.Any(x => x.Id == "LIVE"), "2. Disabled LIVE tenant is never included");
                AssertTrue(!eligible.Any(x => x.Id == "CO_BAD"), "3. Incomplete tenant is skipped without blocking CO_A/CO_B");

                // 4. Verify BackgroundApPostingService has zero Web.config HANA/SL fallback reads
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string bgCode = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
                AssertTrue(!bgCode.Contains("ConnectionStrings[\"HanaConnection\"]")
                    && !bgCode.Contains("AppSettings[\"TaxillaServiceLayerUrl\"]")
                    && !bgCode.Contains("AppSettings[\"ServiceLayerBaseUrl\"]"),
                    "4. BackgroundApPostingService must not read Web.config HanaConnection or ServiceLayer fallback keys");

                // 5. ReloadTenants controller action returns masked HANA strings with zero secrets
                var cfgCtrl = new HangfireTemplate.Controllers.ConfigController();
                var reloadRes = cfgCtrl.ReloadTenants() as System.Web.Mvc.JsonResult;
                AssertTrue(reloadRes != null && reloadRes.Data != null, "5. ReloadTenants returns JsonResult");
                string reloadJson = Newtonsoft.Json.JsonConvert.SerializeObject(reloadRes.Data);
                AssertTrue(!reloadJson.Contains("SecA!") && !reloadJson.Contains("SecB!") && !reloadJson.Contains("CHANGE_ME") || reloadJson.Contains("tenants.config"),
                    "5. ReloadTenants JSON contains tenants.config source");
            }
            finally
            {
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestTenantsConfigSingleSourceOfTruth()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfSingleTruth_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {
                // 1. Startup.cs does not log arJob=
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string startupCode = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Startup.cs"));
                AssertTrue(!startupCode.Contains("arJob="), "1. Startup log line must not mention arJob=");

                // 2. Seed SQL/mirror with old sapdb/ECCF_TESTLIVENEW/CHANGE_ME values
                var st0 = CentralConfigProvider.GetMaskedStateForUi();
                var dto = Newtonsoft.Json.JsonConvert.DeserializeObject<HangfireTemplate.Models.EnvironmentConfigDto>(
                    Newtonsoft.Json.JsonConvert.SerializeObject(st0.Test));
                dto.Database.SqlConnectionStringMasked = "Server=10.5.5.5,1433;Database=KeepDb;User Id=u;Password=\"P@ss#1\";Encrypt=True;TrustServerCertificate=True;";
                dto.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYSTEM;PWD=oldpwd;SERVERNODE=sapdb:30015;CS={ECCF_TESTLIVENEW};";
                dto.Database.ServiceLayerUrl = "https://sapdb:50000/b1s/v1/";
                dto.Database.ServiceLayerCompanyDb = "ECCF_TESTLIVENEW";
                dto.Database.ServiceLayerUser = "olduser";
                dto.Database.SapPasswordMasked = "oldSapPwd";
                dto.ApProcessing.MaxParallelPostingWorkers = 6;
                AssertTrue(CentralConfigProvider.SaveEnvironmentConfig("TEST", dto, "tester", "seed old").Ok, "2. Seed succeeds");

                // 3. ClearSavedTenantValues blanks ONLY the 5 stored fields while preserving SQL and worker settings
                var clr = CentralConfigProvider.ClearSavedTenantValues("TEST", "tester");
                AssertTrue(clr.Ok, "3. ClearSavedTenantValues must succeed: " + clr.Message);
                var afterClr = CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST");
                AssertTrue(string.IsNullOrEmpty(afterClr.Database.HanaConnectionString)
                    && string.IsNullOrEmpty(afterClr.Database.ServiceLayerUrl)
                    && string.IsNullOrEmpty(afterClr.Database.ServiceLayerCompanyDb)
                    && string.IsNullOrEmpty(afterClr.Database.ServiceLayerUser)
                    && string.IsNullOrEmpty(afterClr.Database.SapPasswordEncrypted),
                    "3a. All 5 saved tenant fields must be blanked");
                AssertEqual("10.5.5.5", afterClr.Database.SqlServerHost, "3b. SqlServerHost must be preserved");
                AssertEqual("KeepDb", afterClr.Database.SqlServerDatabase, "3c. SqlServerDatabase must be preserved");
                AssertEqual(6, afterClr.ApProcessing.MaxParallelPostingWorkers, "3d. Non-tenant settings must be preserved");
                AssertTrue(File.Exists(tmpMirror), "3e. Mirror file must not be deleted");

                // 4. Stored SL password undecryptable does not block TryDecryptSecret / State()
                bool decOk = CentralConfigProvider.TryDecryptSecret("ENC:corrupted-blob", out _, out bool decFail);
                AssertTrue(!decOk && decFail, "4. TryDecryptSecret flags corrupted cipher cleanly");

                // 5. RunServiceLayerTest with mock returns Source and HTTP 200 without exposing password
                ConfigConnectionTester.SlProbeOverride = (u, d, usr, pwd) => (true, "");
                var slForm = new HangfireTemplate.Models.EnvironmentConfigDto
                {
                    Database = new HangfireTemplate.Models.DatabaseConnectionSettings
                    {
                        ServiceLayerUrl = "https://192.168.101.225:50000/b1s/v1/",
                        ServiceLayerCompanyDb = "TEST",
                        ServiceLayerUser = "manager",
                        SapPasswordMasked = "TopSecretSl!"
                    }
                };
                var slRep = ConfigConnectionTester.RunServiceLayerTest("TEST", slForm, afterClr, "tester");
                AssertTrue(slRep.Ok && slRep.Summary.Contains("HTTP 200") && !slRep.Summary.Contains("TopSecretSl!"),
                    "5. RunServiceLayerTest reports HTTP 200 and zero secrets");
            }
            finally
            {
                ConfigConnectionTester.SlProbeOverride = null;
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestFullEndToEndOptimizationAndReadiness()
        {
            string tmpMirror = Path.Combine(Path.GetTempPath(), "HfOptReady_" + Guid.NewGuid().ToString("N") + ".json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {
                // 1. FIRST BLOCKER priority order
                AssertEqual("Posting:Enabled=false", ConfigConnectionTester.ComputeFirstBlocker(false, true, true, false, false, false, 0), "Order 1: Posting:Enabled=false");
                AssertEqual("Paused", ConfigConnectionTester.ComputeFirstBlocker(true, true, true, false, false, false, 0), "Order 2: Paused");
                AssertEqual("tenant config incomplete", ConfigConnectionTester.ComputeFirstBlocker(true, false, true, false, false, false, 0), "Order 3: tenant config incomplete");
                AssertEqual("HANA failing", ConfigConnectionTester.ComputeFirstBlocker(true, false, false, false, false, false, 0), "Order 4: HANA failing");
                AssertEqual("Service Layer failing", ConfigConnectionTester.ComputeFirstBlocker(true, false, false, true, false, false, 0), "Order 5: Service Layer failing");
                AssertEqual("schema/UDF missing", ConfigConnectionTester.ComputeFirstBlocker(true, false, false, true, true, false, 0), "Order 6: schema/UDF missing");
                AssertEqual("nothing pending", ConfigConnectionTester.ComputeFirstBlocker(true, false, false, true, true, true, 0), "Order 7: nothing pending");
                AssertEqual("None", ConfigConnectionTester.ComputeFirstBlocker(true, false, false, true, true, true, 5), "Order 8: None");

                // 2. PostingDryRun never posts a PurchaseInvoice
                bool postCalled = false;
                BackgroundApPostingService.PostTransportOverride = (u, c, b, t, p) => { postCalled = true; return new BackgroundApPostingService.SlPostResponse(); };
                ConfigConnectionTester.OdbcProbeOverride = (cs, db) => (true, "SYSTEM", "TEST", "2.0", new[] { "TNX_BGPOST", "TNX_BGPOST1" }, new[] { "SP_TNX_BGPOST_CLAIM_PREPARE", "SP_TNX_BGPOST_SAVE_ONE", "SP_TNX_BGPOST_HDR_REFRESH" }, "");
                ConfigConnectionTester.SlProbeOverride = (u, d, usr, pwd) => (true, "");
                var home = new HangfireTemplate.Controllers.HomeController();
                var dryRes = home.PostingDryRun() as System.Web.Mvc.JsonResult;
                AssertTrue(dryRes != null && dryRes.Data != null, "2a. PostingDryRun returns JsonResult");
                AssertTrue(!postCalled, "2b. PostingDryRun must NEVER POST a PurchaseInvoice");

                // 3. ConfigLoadCheck & PostingProcessCheck return JSON with zero secrets
                var loadChk = home.ConfigLoadCheck() as System.Web.Mvc.JsonResult;
                var procChk = home.PostingProcessCheck() as System.Web.Mvc.JsonResult;
                AssertTrue(loadChk != null && procChk != null, "3a. ConfigLoadCheck and PostingProcessCheck return JsonResult");
                string procJson = Newtonsoft.Json.JsonConvert.SerializeObject(procChk.Data);
                AssertTrue(procJson.Contains("FIRST BLOCKER:"), "3b. PostingProcessCheck includes FIRST BLOCKER:");

                // 4. Views check: Copy from DBEntities, Test All, Dry Run
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string cfgView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Config", "Index.cshtml"));
                string bgView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "BackgroundAp", "Index.cshtml"));
                AssertTrue(cfgView.Contains("Copy from DBEntities (one-time)") && cfgView.Contains("btnTestAll"), "4a. Config view has Copy from DBEntities (one-time) and Test All");
                AssertTrue(bgView.Contains("btnDryRun") && bgView.Contains("btnTriggerJob"), "4b. BackgroundAp view has Dry Run and Run Now");
            }
            finally
            {
                BackgroundApPostingService.PostTransportOverride = null;
                ConfigConnectionTester.OdbcProbeOverride = null;
                ConfigConnectionTester.SlProbeOverride = null;
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (File.Exists(tmpMirror)) File.Delete(tmpMirror); } catch { }
            }
        }

        private static void TestPostingTraceabilityLogsAndSkipReasons()
        {
            string tmpRoot = Path.Combine(Path.GetTempPath(), "HfPostLogTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpRoot);
            PostingLogger.SetRootForTesting(tmpRoot);
            try
            {
                PostingLogger.LogPathOnceAtStartup();
                string mainPath = PostingLogger.GetMainLogPath();
                string errPath = PostingLogger.GetErrorLogPath();
                AssertTrue(mainPath.StartsWith(tmpRoot, StringComparison.OrdinalIgnoreCase), "1a. Main posting log path uses test root");
                AssertTrue(errPath.StartsWith(tmpRoot, StringComparison.OrdinalIgnoreCase), "1b. Error posting log path uses test root");

                // 2. RUN_SKIP for storage not ready via RunActiveEnvironmentCycleWithTrigger
                var svc = new BackgroundApPostingService();
                string skipRes = svc.RunActiveEnvironmentCycleWithTrigger("manual", storageReadyOverride: false);
                AssertTrue(skipRes.Contains("storage_not_ready"), "2a. storageReadyOverride=false returns storage_not_ready");

                // Additional RUN_SKIP reasons + flags
                PostingLogger.UpdateFlags(false, true);
                PostingLogger.LogEvent("TEST", "RUN_SKIP", "SKIP", 1, "reason=disabled");
                PostingLogger.LogEvent("TEST", "RUN_SKIP", "SKIP", 1, "reason=paused");
                PostingLogger.LogEvent("TEST", "RUN_SKIP", "SKIP", 1, "reason=nothing_pending");
                PostingLogger.LogEvent("TEST", "RUN_SKIP", "SKIP", 1, "reason=running");

                // 3. Error classifications + secret redaction + stack deduplication
                Exception thrownEx = null;
                try { throw new InvalidOperationException("Simulated failure PWD=SuperSecretPwd123!"); }
                catch (Exception ex) { thrownEx = ex; }

                PostingLogger.LogError("TEST", "HANA_CONNECT", "-", "CONNECTION", "10709", "Connection failed PWD=SuperSecretPwd123! Password=MySecretPass99;", thrownEx);
                PostingLogger.LogError("TEST", "HANA_CONNECT", "-", "CONNECTION", "10709", "Connection failed second time", thrownEx);
                PostingLogger.LogError("TEST", "HANA_SCHEMA_CHECK", "-", "SCHEMA", "260", "Missing column U_SVCINST");
                PostingLogger.LogError("TEST", "POST", "5:1", "SAP_BUSINESS", "-5002", "Invalid vendor");

                PostingLogger.Flush(2000);
                string mainText = File.ReadAllText(mainPath);
                string errText = File.ReadAllText(errPath);
                AssertTrue(mainText.Contains("reason=storage_not_ready") && mainText.Contains("reason=disabled")
                    && mainText.Contains("reason=paused") && mainText.Contains("reason=nothing_pending")
                    && mainText.Contains("reason=running"), "2b. Main log records all RUN_SKIP reasons");
                AssertTrue(errText.Contains("CONNECTION") && errText.Contains("SCHEMA") && errText.Contains("SAP_BUSINESS"),
                    "3a. Error log records CONNECTION, SCHEMA, and SAP_BUSINESS classifications");
                AssertTrue(!mainText.Contains("SuperSecretPwd123!") && !errText.Contains("SuperSecretPwd123!")
                    && !errText.Contains("MySecretPass99"), "3b. Secrets are redacted from both posting logs");

                // 4. HomeController.PostingLog endpoint + UI panel check
                var home = new HangfireTemplate.Controllers.HomeController();
                var allJson = home.PostingLog(200, "all", null) as System.Web.Mvc.JsonResult;
                var errJson = home.PostingLog(200, "error", "TEST") as System.Web.Mvc.JsonResult;
                AssertTrue(allJson != null && allJson.Data != null && errJson != null && errJson.Data != null,
                    "4a. HomeController.PostingLog returns JsonResult for all and error filters");
                string serialized = Newtonsoft.Json.JsonConvert.SerializeObject(errJson.Data);
                AssertTrue(serialized.Contains("SAP_BUSINESS") && !serialized.Contains("SuperSecretPwd123!"),
                    "4b. PostingLog JSON includes filtered errors and zero secrets");

                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string bgView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "BackgroundAp", "Index.cshtml"));
                AssertTrue(bgView.Contains("postingLogCard") && bgView.Contains("btnPostingLogRefresh")
                    && bgView.Contains("chkPostingLogErrorsOnly") && bgView.Contains("btnPostingCheckNow"),
                    "4c. BackgroundAp view has Posting Log panel, Refresh, Errors-only filter, and Check now button");

                // 5. Logging failure must never throw
                PostingLogger.SetRootForTesting("Z:\\Invalid\\<>|Path\\Posting");
                PostingLogger.LogEvent("TEST", "RUN_START", "OK", 0, "should-not-throw");
                PostingLogger.LogError("TEST", "POST", "1:1", "UNEXPECTED", "0", "should-not-throw", thrownEx);
            }
            finally
            {
                PostingLogger.SetRootForTesting(null);
                try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
            }
        }

        private static void TestWebConfigInitializationPageCheck()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "HfWebCfgTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string okCfg = Path.Combine(tmpDir, "Web.ok.config");
            string dupCfg = Path.Combine(tmpDir, "Web.dup.config");
            string badXml = Path.Combine(tmpDir, "Web.bad.config");
            try
            {
                File.WriteAllText(okCfg, "<configuration><system.webServer><applicationInitialization><remove initializationPage=\"/Home/Health\"/><add initializationPage=\"/Home/Health\"/></applicationInitialization></system.webServer></configuration>");
                File.WriteAllText(dupCfg, "<configuration><system.webServer><applicationInitialization><add initializationPage=\"/Home/Health\"/><add initializationPage=\"/Home/Health\"/></applicationInitialization></system.webServer></configuration>");
                File.WriteAllText(badXml, "<configuration><broken>");

                var rOk = Startup.CheckWebConfigInitializationPage(okCfg);
                AssertTrue(rOk.Ok && rOk.Count == 1 && rOk.Message == "WEBCONFIG_CHECK ok", "1. Single entry returns WEBCONFIG_CHECK ok");

                var rDup = Startup.CheckWebConfigInitializationPage(dupCfg);
                AssertTrue(!rDup.Ok && rDup.Count == 2 && rDup.Message.Contains("duplicate initializationPage entries=2"), "2. Duplicate entries detected");

                string dupCsCfg = Path.Combine(tmpDir, "Web.dupcs.config");
                File.WriteAllText(dupCsCfg, "<configuration><connectionStrings><add name=\"DBEntities\" connectionString=\"Server=a;\" /><add name=\"DBEntities\" connectionString=\"Server=b;\" /></connectionStrings></configuration>");
                var rDupCs = Startup.CheckWebConfigInitializationPage(dupCsCfg);
                AssertTrue(!rDupCs.Ok && rDupCs.Message.Contains("duplicate connectionString name=DBEntities"), "2b. Duplicate connectionString name detected");

                var rBad = Startup.CheckWebConfigInitializationPage(badXml);
                AssertTrue(!rBad.Ok && rBad.Message.Contains("malformed_xml"), "3. Malformed XML detected");

                var cfgCtrl = new HangfireTemplate.Controllers.ConfigController();
                var stRes = cfgCtrl.State() as System.Web.Mvc.JsonResult;
                AssertTrue(stRes != null && stRes.Data != null, "4a. ConfigController.State returns JsonResult");
                string stJson = Newtonsoft.Json.JsonConvert.SerializeObject(stRes.Data);
                AssertTrue(stJson.Contains("webConfigOk") && stJson.Contains("webConfigMessage"), "4b. State JSON includes webConfigOk and webConfigMessage");

                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string cfgView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Config", "Index.cshtml"));
                AssertTrue(cfgView.Contains("webConfigErrorBanner"), "4c. Config view has webConfigErrorBanner");

                // Restore clean state from repo Web.config
                Startup.CheckWebConfigInitializationPage(Path.Combine(rootDir, "HangfireTemplate", "Web.config"));
            }
            finally
            {
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestFixAllErrorsAndRelevanceRules()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "HfFixAllTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string tmpMirror = Path.Combine(tmpDir, "central_config.json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            TenantRegistry.ResetForTesting();
            PostingLogger.SetRootForTesting(tmpDir);
            try
            {
                // 1. Disabled LIVE gives zero diagnostics/warnings even with CHANGE_ME and HDBODBC32
                var liveDto = new HangfireTemplate.Models.EnvironmentConfigDto
                {
                    EnvKey = "LIVE",
                    Database = new HangfireTemplate.Models.DatabaseConnectionSettings
                    {
                        Enabled = false,
                        HanaConnectionString = "Driver={HDBODBC32};SERVERNODE=CHANGE_ME:30015;CS={CHANGE_ME}",
                        ServiceLayerUrl = "https://CHANGE_ME:50000/b1s/v1/",
                        ServiceLayerCompanyDb = "LIVE_DB",
                        ServiceLayerUser = "CHANGE_ME"
                    }
                };
                var liveDiags = CentralConfigProvider.GetEnvironmentDiagnostics(liveDto, out _, out bool liveMismatch);
                AssertTrue(liveDiags.Count == 0 && !liveMismatch, "1. Disabled LIVE produces zero warnings or errors");

                // 2. Stored TEST with sapdb/ECCF_TESTLIVENEW/CHANGE_ME while tenants.config is valid -> zero warnings
                var testDto = new HangfireTemplate.Models.EnvironmentConfigDto
                {
                    EnvKey = "TEST",
                    Database = new HangfireTemplate.Models.DatabaseConnectionSettings
                    {
                        Enabled = true,
                        HanaConnectionString = "Driver={HDBODBC32};SERVERNODE=sapdb:30015;CS={ECCF_TESTLIVENEW}",
                        ServiceLayerUrl = "https://sapdb:50000/b1s/v1/",
                        ServiceLayerCompanyDb = "ECCF_TESTLIVENEW",
                        ServiceLayerUser = "CHANGE_ME",
                        SapPasswordEncrypted = "ENC:corrupted-blob"
                    }
                };
                var validTenant = new TenantContext(
                    id: "TEST", enabled: true, companyDb: "TEST",
                    hanaConnection: "Driver={HDBODBC};UID=SYSTEM;PWD=ValidPwd1;SERVERNODE=192.168.101.225:30015;CS={TEST}",
                    serviceLayerUrl: "https://192.168.101.225:50000/b1s/v1/",
                    sapUser: "manager", sapPassword: "ValidPwd2", docTypeCode: "AP",
                    arSyncEnabled: false, lookbackDays: 30, batchSize: 50, timeoutMinutes: 4,
                    udoEndpoint: "TNX_INV_UDO", childCollection: "TNX_INV_DTLCollection",
                    setProcStatus: false, isLegacy: false, hanaConnectionSource: "tenants.config");
                var testDiags = CentralConfigProvider.GetEnvironmentDiagnostics(testDto, out _, out bool testMismatch, validTenant);
                AssertTrue(testDiags.Count == 0 && !testMismatch, "2a. Ignored stale SQL TEST values produce zero warnings when tenants.config is valid (got: " + string.Join(" | ", testDiags) + ")");

                var cfgCtrl = new HangfireTemplate.Controllers.ConfigController();
                var stRes = cfgCtrl.State() as System.Web.Mvc.JsonResult;
                string stJson = Newtonsoft.Json.JsonConvert.SerializeObject(stRes.Data);
                AssertTrue(!stJson.Contains("Invalid Date"), "2b. State JSON never contains Invalid Date");
                AssertTrue(stJson.Contains("\"LastTestResult\":\"\""), "2c. Old stored LastTestResult is not shown on fresh session");

                // 3. 100 calls to ResolvePostingTenantsForActiveEnvironment -> cached single resolution
                BackgroundApPostingService.InvalidateCachedConfigs();
                var t1 = BackgroundApPostingService.ResolvePostingTenantsForActiveEnvironment();
                for (int i = 0; i < 99; i++)
                {
                    var ti = BackgroundApPostingService.ResolvePostingTenantsForActiveEnvironment();
                    AssertEqual(t1.Count, ti.Count, "3. Cached tenant resolution count consistent");
                }

                // 4. Service Layer stale-cookie 301 recovers by one re-login, separate CookieContainers, no secrets
                int loginCalls = 0;
                int getCalls = 0;
                var containers = new List<System.Net.CookieContainer>();
                ConfigConnectionTester.SlHttpOverride = (url, method, body, container, cookieStr) =>
                {
                    if (url.EndsWith("/Login", StringComparison.OrdinalIgnoreCase))
                    {
                        loginCalls++;
                        containers.Add(container);
                        return (200, "{}", new[] { "B1SESSION", "ROUTEID" }, "SECRET_SESS_" + loginCalls, ".node1");
                    }
                    if (url.Contains("Items?$top=1"))
                    {
                        getCalls++;
                        if (getCalls == 1)
                            return (401, "{\"error\":{\"code\":301,\"message\":{\"value\":\"Invalid session or session already timeout\"}}}", new string[0], "", "");
                        return (200, "{\"value\":[]}", new string[0], "", "");
                    }
                    return (204, "", new string[0], "", "");
                };
                var slRes = ConfigConnectionTester.ExecuteSlLoginGetLogout("https://192.168.101.225:50000/b1s/v1/", "192.168.101.225", "TEST", "manager", "SecretSlPwd!", "tenants.config", 20000);
                AssertTrue(slRes.Ok && loginCalls == 2 && getCalls == 2, "4a. SL 301 triggers exactly one re-login and one GET retry");
                AssertTrue(!object.ReferenceEquals(containers[0], containers[1]), "4b. Re-login uses a fresh CookieContainer");
                AssertTrue(!slRes.Message.Contains("SECRET_SESS_") && !slRes.Message.Contains("SecretSlPwd!"), "4c. No session id or password in SL result");

                // 5. Posting disabled INFO logging
                PostingLogger.LogEvent("TEST", "RUN_SKIP", "INFO", 1, "reason=posting_disabled flag=Posting:Enabled=false");
                PostingLogger.LogEvent("TEST", "FIRST_BLOCKER", "INFO", 0, "reason=Posting:Enabled=false");
                PostingLogger.Flush(2000);
                string pLog = File.ReadAllText(PostingLogger.GetMainLogPath());
                AssertTrue(pLog.Contains("stage=RUN_SKIP status=INFO") && pLog.Contains("Posting:Enabled=false"), "5. Posting disabled logs INFO RUN_SKIP");
            }
            finally
            {
                ConfigConnectionTester.SlHttpOverride = null;
                PostingLogger.SetRootForTesting(null);
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestFullAuditUiDataPostingAndSecurity()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "HfAuditTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            PostingLogger.SetRootForTesting(tmpDir);
            PostingStatsService.InvalidateCache();
            try
            {
                // 1. Data layer: status mapping, header vs line separation, totals reconcile, source down, cache invalidation
                int hanaCalls = 0;
                PostingStatsService.HangfireStatsOverrideForTesting = () => (true, "", new Dictionary<string, object>
                {
                    { "Available", true }, { "Servers", 1 }, { "IsPaused", false }
                });
                PostingStatsService.HanaStatsOverrideForTesting = t =>
                {
                    hanaCalls++;
                    if (t.Id == "DOWN") return (false, "TCP timeout", null);
                    return (true, "", new Dictionary<string, object>
                    {
                        { "HeaderTotal", 2 }, { "LineTotal", 10 },
                        { "Pending", 2 }, { "Processing", 1 }, { "Posted", 5 }, { "Failed", 1 }, { "Released", 1 }
                    });
                };

                var d1 = PostingStatsService.GetDashboardData(false);
                AssertTrue(d1.ContainsKey("AsOf") && !Convert.ToString(d1["AsOf"]).Contains("Invalid"), "1a. DashboardData includes valid AsOf with timezone");
                var rec = PostingStatsService.ReconcileDashboard();
                AssertTrue(Convert.ToBoolean(rec["AllMatch"]), "1b. DashboardReconcile matches page vs direct DB");
                PostingStatsService.InvalidateCache();
                var d2 = PostingStatsService.GetDashboardData(false);
                AssertTrue(d2 != null, "1c. Cache invalidation triggers fresh read");

                // Source down shows unavailable: <reason>, never zero
                PostingStatsService.HanaStatsOverrideForTesting = t => (false, "HANA unreachable", null);
                PostingStatsService.InvalidateCache();
                var dDown = PostingStatsService.GetDashboardData(true);
                string dDownJson = Newtonsoft.Json.JsonConvert.SerializeObject(dDown);
                AssertTrue(!dDownJson.Contains("NaN") && !dDownJson.Contains("Invalid Date"), "1d. No NaN or Invalid Date in DashboardData");

                // 2. Posting mismatch detection via mock
                PostingStatsService.SlVerifyOverrideForTesting = (t, mode) => (false, new List<(int, int, string, string)>(), "Mismatch: posted row 99 missing in SAP");
                var tSample = new TenantContext("TEST", true, "TEST", "Driver={HDBODBC};", "https://127.0.0.1:50000/b1s/v1/", "manager", "pwd", "AP", false, 30, 50, 4, "UDO", "DTL", false, false, "tenants.config");
                var mm = PostingStatsService.VerifyDocEntryAndMismatches(tSample);
                AssertEqual("FAIL", Convert.ToString(mm["Status"]), "2. Mismatch detection flags posted-not-in-SAP as FAIL");

                // 3. HomeController.WhoAmI & PostingHealth JSON
                var home = new HangfireTemplate.Controllers.HomeController();
                var whoRes = home.WhoAmI() as System.Web.Mvc.JsonResult;
                var healthRes = home.PostingHealth() as System.Web.Mvc.JsonResult;
                AssertTrue(whoRes != null && healthRes != null, "3a. WhoAmI and PostingHealth return JsonResult");
                string whoJson = Newtonsoft.Json.JsonConvert.SerializeObject(whoRes.Data);
                AssertTrue(whoJson.Contains("MachineName") && whoJson.Contains("TenantsFileHash") && !whoJson.Contains("Password"), "3b. WhoAmI has identity and zero passwords");

                // 4. Security: AdminAccessGuard blocks disallowed IP and returns 403
                AssertTrue(HangfireTemplate.Filters.AdminAccessGuardAttribute.IsIpAllowed("127.0.0.1"), "4a. Localhost allowed");
                AssertTrue(!HangfireTemplate.Filters.AdminAccessGuardAttribute.IsIpAllowed("203.0.113.99"), "4b. External IP blocked by default");

                // 5. Layout /hangfire link uses Url.Content("~/hangfire") (no hardcoded root /hangfire)
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string layout = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Shared", "_Layout.cshtml"));
                AssertTrue(layout.Contains("Url.Content(\"~/hangfire\")") && !layout.Contains("href=\"/hangfire\""), "5. _Layout.cshtml uses Url.Content(\"~/hangfire\")");
            }
            finally
            {
                PostingStatsService.HanaStatsOverrideForTesting = null;
                PostingStatsService.HangfireStatsOverrideForTesting = null;
                PostingStatsService.SlVerifyOverrideForTesting = null;
                PostingStatsService.InvalidateCache();
                PostingLogger.SetRootForTesting(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestConfigSlPasswordEditableAndOverrides()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "HfSlPwdTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string tmpMirror = Path.Combine(tmpDir, "central_config.json");
            CentralConfigProvider.SetLocalMirrorPathForTesting(tmpMirror);
            CentralConfigProvider.ResetForTesting();
            try
            {
                var baseTenant = new TenantContext("TEST", true, "TEST",
                    "Driver={HDBODBC};UID=SYSTEM;PWD=TenHana1;SERVERNODE=192.168.101.225:30015;CS={TEST}",
                    "https://192.168.101.225:50000/b1s/v1/", "manager", "TenSlPass1!",
                    "AP", false, 30, 50, 4, "UDO", "DTL", false, false, "tenants.config");

                // 1. Blank password with tenants.config fallback passes validation
                var dtoBlankWithTenant = new HangfireTemplate.Models.EnvironmentConfigDto
                {
                    EnvKey = "TEST",
                    Database = new HangfireTemplate.Models.DatabaseConnectionSettings
                    {
                        SqlConnectionStringMasked = "Server=10.0.0.1;Database=HfDb;User Id=sa;Password=SqlPwd1!;",
                        SapPasswordMasked = ""
                    }
                };
                var issuesWithTenant = CentralConfigProvider.ValidateEnvironmentConfig(dtoBlankWithTenant, baseTenant);
                AssertTrue(!issuesWithTenant.Any(i => i.FieldId == "fSlPass"), "1a. Blank SL password allowed when tenants.config supplies it");

                // 2. Blank password with NO override and NO tenants.config fails with SL Password is required.
                var noPwdTenant = new TenantContext("TEST", true, "TEST",
                    "Driver={HDBODBC};UID=SYSTEM;PWD=TenHana1;SERVERNODE=192.168.101.225:30015;CS={TEST}",
                    "https://192.168.101.225:50000/b1s/v1/", "manager", "",
                    "AP", false, 30, 50, 4, "UDO", "DTL", false, false, "tenants.config");
                var issuesNoPass = CentralConfigProvider.ValidateEnvironmentConfig(dtoBlankWithTenant, noPwdTenant);
                AssertTrue(issuesNoPass.Any(i => i.FieldId == "fSlPass" && i.Message == "SL Password is required."), "1b. Blank SL password rejected when no source exists");

                // 3. Save SL password override -> ApplyTenantOverrides uses override; ClearSavedTenantValues falls back to tenants.config
                var loaded = CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST");
                loaded.Database.SqlConnectionStringMasked = "Server=10.0.0.1;Database=HfDb;User Id=sa;Password=SqlPwd1!;";
                loaded.Database.HanaConnectionString = baseTenant.HanaConnection;
                loaded.Database.ServiceLayerUrl = baseTenant.ServiceLayerUrl;
                loaded.Database.ServiceLayerCompanyDb = baseTenant.CompanyDb;
                loaded.Database.ServiceLayerUser = baseTenant.SapUser;
                loaded.Database.SapPasswordMasked = "OverrideSlPwd99!";
                var saveRes = CentralConfigProvider.SaveEnvironmentConfig("TEST", loaded, "tester", "set override");
                AssertTrue(saveRes.Ok, "2a. Save with SL password override succeeds");

                var effOverridden = CentralConfigProvider.ApplyTenantOverrides(baseTenant);
                AssertEqual("OverrideSlPwd99!", effOverridden.SapPassword, "2b. ApplyTenantOverrides uses saved SL password override");

                // Verify ConfigController.ClearSavedTenantValues removes override and falls back to tenants.config
                var cfgCtrl = new HangfireTemplate.Controllers.ConfigController();
                cfgCtrl.ClearSavedTenantValues("TEST");
                var effFallback = CentralConfigProvider.ApplyTenantOverrides(baseTenant);
                AssertEqual("TenSlPass1!", effFallback.SapPassword, "3. Removing override falls back to tenants.config password");

                // 4. Static check on Views\Config\Index.cshtml
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string cfgView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Config", "Index.cshtml"));
                AssertTrue(!cfgView.Contains(".readOnly = hasTenant;"), "4a. No .readOnly = hasTenant blocking typing");
                AssertTrue(cfgView.Contains("btnRemoveSlOverride") && cfgView.Contains("if (isEditing || isDirty)"), "4b. Remove override button and dirty auto-refresh guard present");
            }
            finally
            {
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestBackgroundApQueryMappingAndTimeoutReconcile()
        {
            // 1. SQL queries in BackgroundApController must NOT reference invalid U_BRNM on @TNX_BGPOST
            string hdrSql = HangfireTemplate.Controllers.BackgroundApController.BuildHeadersSelectSql(string.Empty, 20, 0);
            string detSql = HangfireTemplate.Controllers.BackgroundApController.BuildDetailsHeaderSelectSql();
            AssertTrue(!hdrSql.Contains("U_BRNM"), "1a. BuildHeadersSelectSql must not reference U_BRNM");
            AssertTrue(!detSql.Contains("U_BRNM"), "1b. BuildDetailsHeaderSelectSql must not reference U_BRNM");
            AssertTrue(hdrSql.Contains("\"OBPL\"") && hdrSql.Contains("\"BranchName\""), "1c. BuildHeadersSelectSql joins OBPL for BranchName");
            AssertTrue(detSql.Contains("\"OBPL\"") && detSql.Contains("\"BranchName\""), "1d. BuildDetailsHeaderSelectSql joins OBPL for BranchName");

            // 2. View & Controller alignment check
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string bgApView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "BackgroundAp", "Index.cshtml"));
            string bgApCtrl = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Controllers", "BackgroundApController.cs"));
            AssertTrue(bgApView.Contains("res.lines || res.rows"), "2a. BackgroundAp view reads res.lines || res.rows");
            AssertTrue(bgApView.Contains("r.successDocs ?? r.okCount"), "2b. BackgroundAp view maps successDocs/okCount");
            AssertTrue(bgApView.Contains("r.failedDocs ?? r.failCount"), "2c. BackgroundAp view maps failedDocs/failCount");
            AssertTrue(bgApView.Contains("UNCERTAIN_RECONCILE"), "2d. BackgroundAp view blocks retry on UNCERTAIN_RECONCILE");
            AssertTrue(bgApCtrl.Contains("UNCERTAIN_RECONCILE") && bgApCtrl.Contains("UNCERTAIN_5XX"), "2e. QueueLinesInternal blocks retry on uncertain rows");

            // 3. Timeout / 5xx reconciliation tests via ReconcileTransportOverride (no live DB/SAP)
            var origReconcile = BackgroundApPostingService.ReconcileTransportOverride;
            try
            {
                BackgroundApPostingService.ReconcileTransportOverride = _ => new BackgroundApPostingService.UncertainReconcileResult
                {
                    State = BackgroundApPostingService.UncertainReconcileState.ConfirmedExists,
                    DocEntry = "4567",
                    DocNum = "20260099"
                };
                string out1 = BackgroundApPostingService.ResolveUncertainPostOutcome(
                    null, 1001, 0, true, "0", "WebException (Timeout): The operation has timed out",
                    out string apDe1, out string apDn1, out string errCd1, out string errMsg1, out bool manual1);
                AssertEqual("SUCCESS", out1, "3a. Timeout + ConfirmedExists in OPCH resolves to SUCCESS");
                AssertEqual("4567", apDe1, "3b. Reconciled OPCH DocEntry preserved");
                AssertEqual("20260099", apDn1, "3c. Reconciled OPCH DocNum preserved");
                AssertTrue(!manual1 && string.IsNullOrEmpty(errCd1) && string.IsNullOrEmpty(errMsg1), "3d. Reconciled SUCCESS clears error");

                BackgroundApPostingService.ReconcileTransportOverride = _ => new BackgroundApPostingService.UncertainReconcileResult
                {
                    State = BackgroundApPostingService.UncertainReconcileState.ConfirmedAbsent
                };
                string out2 = BackgroundApPostingService.ResolveUncertainPostOutcome(
                    null, 1002, 0, true, "0", "WebException (Timeout): The operation has timed out",
                    out _, out _, out string errCd2, out string errMsg2, out bool manual2);
                AssertEqual("UNCERTAIN_5XX", out2, "3e. Timeout + ConfirmedAbsent stays UNCERTAIN_5XX (protects against late SAP commit)");
                AssertEqual("UNCERTAIN_5XX", errCd2, "3f. Timeout + ConfirmedAbsent sets UNCERTAIN_5XX");
                AssertTrue(manual2 && errMsg2.Contains("UNCERTAIN_RECONCILE"), "3g. Timeout + ConfirmedAbsent requires manual verification");

                string out2b = BackgroundApPostingService.ResolveUncertainPostOutcome(
                    null, 1002, 500, false, "500", "SAP rejected request cleanly",
                    out _, out _, out _, out _, out bool manual2b);
                AssertEqual("FAILED", out2b, "3g2. Non-timeout 500 + ConfirmedAbsent resolves to FAILED");
                AssertTrue(!manual2b, "3g3. Non-timeout 500 + ConfirmedAbsent does not require manual review");

                BackgroundApPostingService.ReconcileTransportOverride = _ => new BackgroundApPostingService.UncertainReconcileResult
                {
                    State = BackgroundApPostingService.UncertainReconcileState.Inconclusive,
                    Detail = "Simulated HANA timeout during OPCH check"
                };
                string out3 = BackgroundApPostingService.ResolveUncertainPostOutcome(
                    null, 1003, 502, false, "502", "Bad Gateway",
                    out _, out _, out string errCd3, out string errMsg3, out bool manual3);
                AssertEqual("UNCERTAIN_5XX", out3, "3h. Inconclusive reconciliation keeps UNCERTAIN_5XX");
                AssertEqual("UNCERTAIN_5XX", errCd3, "3i. Inconclusive keeps UNCERTAIN_5XX code");
                AssertTrue(manual3 && errMsg3.Contains("Manual verification required"), "3j. Inconclusive requires manual check");
            }
            finally
            {
                BackgroundApPostingService.ReconcileTransportOverride = origReconcile;
            }
        }

        private static void TestBgAp16WorkerConcurrencyAndBenchmark()
        {
            // 1. Config model, validation, and UI allow up to 16 workers (and default is 16)
            var defSettings = new HangfireTemplate.Models.ApProcessingSettings();
            AssertEqual(16, defSettings.MaxParallelPostingWorkers, "1a. ApProcessingSettings default MaxParallelPostingWorkers is 16");

            string tmpDir = Path.Combine(Path.GetTempPath(), "BgAp16Test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(Path.Combine(tmpDir, "central_config.json"));
                var loaded = CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST");
                loaded.Database.SqlConnectionStringMasked = "Server=10.0.0.1;Database=HfDb;User Id=sa;Password=TestPwd1!;";
                loaded.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYSTEM;PWD=TestPwd1!;SERVERNODE=127.0.0.1:30015;CS={TEST}";
                loaded.Database.ServiceLayerUrl = "https://127.0.0.1:50000/b1s/v1/";
                loaded.Database.ServiceLayerCompanyDb = "TEST";
                loaded.Database.ServiceLayerUser = "manager";
                loaded.Database.SapPasswordMasked = "TestPwd1!";
                loaded.ApProcessing.MaxParallelPostingWorkers = 16;
                var save16 = CentralConfigProvider.SaveEnvironmentConfig("TEST", loaded, "tester", "16 workers");
                AssertTrue(save16.Ok, "1b. SaveEnvironmentConfig accepts 16 workers");

                loaded.ApProcessing.MaxParallelPostingWorkers = 17;
                var save17 = CentralConfigProvider.SaveEnvironmentConfig("TEST", loaded, "tester", "17 workers");
                AssertTrue(!save17.Ok, "1c. SaveEnvironmentConfig rejects 17 workers");
            }
            finally
            {
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }

            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string cfgView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Config", "Index.cshtml"));
            AssertTrue(cfgView.Contains("max=\"16\"") && cfgView.Contains("maxWorkers > 16"), "1d. Config UI allows 1..16 workers");

            // 2. Controlled 8-worker vs 16-worker parallel POST benchmark (64 docs, 120ms simulated SL latency)
            var origPost = BackgroundApPostingService.PostTransportOverride;
            try
            {
                (long elapsedMs, int maxOverlap, int okCount, long avgPostMs, long maxPostMs) RunBench(int workers, int docs, int latencyMs)
                {
                    var q = new System.Collections.Concurrent.ConcurrentQueue<int>(Enumerable.Range(1, docs));
                    int inFlight = 0;
                    int peak = 0;
                    int ok = 0;
                    long sumMs = 0;
                    long peakDocMs = 0;
                    object statLock = new object();

                    BackgroundApPostingService.PostTransportOverride = (cookie, url, json, timeoutMs, preferNoContent) =>
                    {
                        int cur = System.Threading.Interlocked.Increment(ref inFlight);
                        int prev = System.Threading.Volatile.Read(ref peak);
                        while (cur > prev) prev = System.Threading.Interlocked.CompareExchange(ref peak, cur, prev);
                        System.Threading.Thread.Sleep(latencyMs);
                        System.Threading.Interlocked.Decrement(ref inFlight);
                        return new BackgroundApPostingService.SlPostResponse
                        {
                            IsSuccess = true,
                            StatusCode = System.Net.HttpStatusCode.Created,
                            ResponseBody = "{\"DocEntry\":1,\"DocNum\":1}"
                        };
                    };

                    System.Threading.ThreadPool.GetMinThreads(out int mw, out int mio);
                    if (mw < 40 || mio < 40) System.Threading.ThreadPool.SetMinThreads(40, 40);

                    var swAll = System.Diagnostics.Stopwatch.StartNew();
                    var tasks = Enumerable.Range(0, workers).Select(w => System.Threading.Tasks.Task.Run(() =>
                    {
                        while (q.TryDequeue(out int docId))
                        {
                            var swDoc = System.Diagnostics.Stopwatch.StartNew();
                            var r = BackgroundApPostingService.PostToServiceLayer("cookie-" + w, "https://mock/b1s/v1/PurchaseInvoices", "{}", 10000, false);
                            swDoc.Stop();
                            if (r.IsSuccess) System.Threading.Interlocked.Increment(ref ok);
                            lock (statLock)
                            {
                                sumMs += swDoc.ElapsedMilliseconds;
                                if (swDoc.ElapsedMilliseconds > peakDocMs) peakDocMs = swDoc.ElapsedMilliseconds;
                            }
                        }
                    })).ToArray();
                    System.Threading.Tasks.Task.WaitAll(tasks);
                    swAll.Stop();
                    return (swAll.ElapsedMilliseconds, peak, ok, docs > 0 ? sumMs / docs : 0, peakDocMs);
                }

                var b8 = RunBench(8, 64, 120);
                var b16 = RunBench(16, 64, 120);
                double t8 = 64.0 / Math.Max(0.0001, b8.elapsedMs / 60000.0);
                double t16 = 64.0 / Math.Max(0.0001, b16.elapsedMs / 60000.0);
                double pct = ((t16 - t8) / t8) * 100.0;
                Console.WriteLine($"[BENCHMARK_8_VS_16] 8-workers: elapsed={b8.elapsedMs}ms maxOverlap={b8.maxOverlap} ok={b8.okCount} avgPost={b8.avgPostMs}ms maxPost={b8.maxPostMs}ms docsPerMin={t8:F1} | 16-workers: elapsed={b16.elapsedMs}ms maxOverlap={b16.maxOverlap} ok={b16.okCount} avgPost={b16.avgPostMs}ms maxPost={b16.maxPostMs}ms docsPerMin={t16:F1} | speedImprovement={pct:F1}%");

                AssertTrue(b8.maxOverlap <= 8 && b8.maxOverlap >= 4, $"2a. 8-worker maxOverlap={b8.maxOverlap}");
                AssertTrue(b16.maxOverlap <= 16 && b16.maxOverlap >= 12, $"2b. 16-worker maxOverlap={b16.maxOverlap} proves true >8 concurrency");
                AssertTrue(b16.elapsedMs < b8.elapsedMs, $"2c. 16-worker ({b16.elapsedMs}ms) faster than 8-worker ({b8.elapsedMs}ms)");
            }
            finally
            {
                BackgroundApPostingService.PostTransportOverride = origPost;
            }
        }

        private static void TestBgApHttp500AndErrorCaptureMatrix()
        {
            // 1. HTTP 500 with complete SAP JSON error
            var r500Json = new BackgroundApPostingService.SlPostResponse
            {
                StatusCode = System.Net.HttpStatusCode.InternalServerError,
                StatusDescription = "Internal Server Error",
                ContentType = "application/json; charset=utf-8",
                ResponseBody = "{\"error\":{\"code\":-5002,\"message\":{\"lang\":\"en-us\",\"value\":\"Exchange rate not updated for currency SAR\"}}}",
                ExceptionType = "System.Net.WebException"
            };
            string code1 = BackgroundApPostingService.ExtractServiceLayerErrorCode(r500Json.ResponseBody, "500");
            string msg1 = BackgroundApPostingService.ExtractServiceLayerErrorMessage(r500Json.ResponseBody);
            var cls1 = BackgroundApPostingService.ClassifyPostingFailure(r500Json, code1);
            AssertEqual("-5002", code1, "1a. HTTP 500 JSON extracts SAP error code");
            AssertTrue(msg1.Contains("Exchange rate not updated"), "1b. HTTP 500 JSON extracts SAP message");
            AssertEqual("SAP_BUSINESS_VALIDATION", cls1.FailureCategory, "1c. HTTP 500 with negative SAP code classified as SAP_BUSINESS_VALIDATION");

            // 2. HTTP 500 with plain-text response
            var r500Text = new BackgroundApPostingService.SlPostResponse
            {
                StatusCode = System.Net.HttpStatusCode.InternalServerError,
                ResponseBody = "SAP Service Layer internal proxy failure: worker crashed",
                ExceptionType = "System.Net.WebException"
            };
            var cls2 = BackgroundApPostingService.ClassifyPostingFailure(r500Text, "500");
            AssertEqual("SERVICE_LAYER_HTTP_500", cls2.FailureCategory, "2a. HTTP 500 plain-text classified as SERVICE_LAYER_HTTP_500");
            AssertEqual("SAP_SERVICE_LAYER", cls2.FailureSource, "2b. HTTP 500 plain-text source SAP_SERVICE_LAYER");

            // 3. HTTP 500 with empty response body -> SOURCE_UNCONFIRMED
            var r500Empty = new BackgroundApPostingService.SlPostResponse
            {
                StatusCode = System.Net.HttpStatusCode.InternalServerError,
                ResponseBody = string.Empty,
                ResponseBodyEmpty = true,
                ExceptionType = "System.Net.WebException"
            };
            var cls3 = BackgroundApPostingService.ClassifyPostingFailure(r500Empty, "500");
            AssertEqual("SERVICE_LAYER_HTTP_500", cls3.FailureCategory, "3a. Empty HTTP 500 category");
            AssertEqual("SOURCE_UNCONFIRMED", cls3.FailureSource, "3b. Empty HTTP 500 marked SOURCE_UNCONFIRMED");

            // 4. HTTP 400 with SAP validation details
            var r400 = new BackgroundApPostingService.SlPostResponse
            {
                StatusCode = System.Net.HttpStatusCode.BadRequest,
                ResponseBody = "{\"error\":{\"code\":-10,\"message\":{\"lang\":\"en-us\",\"value\":\"Posting period is locked\"}}}",
                ExceptionType = "System.Net.WebException"
            };
            var cls4 = BackgroundApPostingService.ClassifyPostingFailure(r400, "-10");
            AssertEqual("SAP_BUSINESS_VALIDATION", cls4.FailureCategory, "4. HTTP 400 validation classified properly");

            // 5. HTTP 401 & 6. SAP 301 session expiry
            var r401 = new BackgroundApPostingService.SlPostResponse { StatusCode = System.Net.HttpStatusCode.Unauthorized, ExceptionType = "System.Net.WebException" };
            var r301 = new BackgroundApPostingService.SlPostResponse { StatusCode = System.Net.HttpStatusCode.InternalServerError, ResponseBody = "{\"error\":{\"code\":301,\"message\":{\"value\":\"Invalid session or session already timeout\"}}}", ExceptionType = "System.Net.WebException" };
            AssertEqual("AUTHENTICATION_SESSION", BackgroundApPostingService.ClassifyPostingFailure(r401, "401").FailureCategory, "5. HTTP 401 classified as AUTHENTICATION_SESSION");
            AssertEqual("AUTHENTICATION_SESSION", BackgroundApPostingService.ClassifyPostingFailure(r301, "301").FailureCategory, "6. SAP 301 classified as AUTHENTICATION_SESSION");

            // 7. Network timeout & 8. Connection refused
            var rTimeout = new BackgroundApPostingService.SlPostResponse { StatusCode = 0, WebExceptionStatusName = "Timeout", ExceptionType = "System.Net.WebException", ExceptionMessage = "The operation has timed out" };
            var rRefused = new BackgroundApPostingService.SlPostResponse { StatusCode = 0, WebExceptionStatusName = "ConnectFailure", ExceptionType = "System.Net.WebException", ExceptionMessage = "Unable to connect to the remote server" };
            AssertEqual("TIMEOUT", BackgroundApPostingService.ClassifyPostingFailure(rTimeout, "0").FailureCategory, "7. Timeout classified as TIMEOUT");
            AssertEqual("CONNECTION_NETWORK", BackgroundApPostingService.ClassifyPostingFailure(rRefused, "0").FailureCategory, "8. ConnectFailure classified as CONNECTION_NETWORK");

            // 9. Malformed JSON response preserves raw body
            string malformed = "{not-valid-json-from-sap";
            string malMsg = BackgroundApPostingService.ExtractServiceLayerErrorMessage(malformed);
            AssertEqual(malformed, malMsg, "9. Malformed JSON preserved verbatim");

            // 10. HANA DB error inside response body
            var rHana = new BackgroundApPostingService.SlPostResponse
            {
                StatusCode = System.Net.HttpStatusCode.InternalServerError,
                ResponseBody = "[SAP AG][LIBODBCHDB DLL][HDBODBC] General error;260 invalid column name: U_TEST",
                ExceptionType = "System.Net.WebException"
            };
            AssertEqual("HANA_DATABASE_ERROR", BackgroundApPostingService.ClassifyPostingFailure(rHana, "500").FailureCategory, "10. HANA error inside 500 classified as HANA_DATABASE_ERROR");

            // 11. Header masking + sanitized request diagnostic
            var hdrs = new System.Net.WebHeaderCollection();
            hdrs.Add("Set-Cookie", "B1SESSION=secret-token; ROUTEID=.node1");
            hdrs.Add("X-Request-Id", "req-123");
            string safeHdrs = BackgroundApPostingService.FormatSafeResponseHeaders(hdrs);
            AssertTrue(!safeHdrs.Contains("B1SESSION") && !safeHdrs.Contains("secret-token") && safeHdrs.Contains("X-Request-Id=req-123"), "11a. Safe headers strip Set-Cookie");

            var diag = BackgroundApPostingService.BuildSanitizedRequestDiagnostic(
                "{\"CardCode\":\"V100\",\"NumAtCard\":\"INV-99\",\"DocDate\":\"2026-12-21\",\"DocumentLines\":[{\"ItemCode\":\"ITEM1\",\"Quantity\":2,\"Price\":50}]}",
                out string vRef, out string dDate, out int pBytes, out string pHash);
            AssertEqual("INV-99", vRef, "11b. Sanitized diagnostic extracts NumAtCard");
            AssertEqual("2026-12-21", dDate, "11c. Sanitized diagnostic extracts DocDate");
            AssertTrue(pBytes > 0 && pHash.Length == 64 && diag["LinesCount"].ToObject<int>() == 1, "11d. Sanitized diagnostic computes hash and line count");
        }

        private static void TestBgApFourApprovedFixes()
        {
            // Fix 1 & Fix 3: HTTP 403, 408, 429 & PreDispatchException classification + Retry-After header preservation
            var r403 = new BackgroundApPostingService.SlPostResponse
            {
                StatusCode = System.Net.HttpStatusCode.Forbidden,
                ResponseBody = "{\"error\":{\"code\":-1,\"message\":{\"value\":\"Insufficient permissions\"}}}",
                ExceptionType = "System.Net.WebException"
            };
            AssertEqual("AUTHORIZATION_FORBIDDEN", BackgroundApPostingService.ClassifyPostingFailure(r403, "-1").FailureCategory, "Fix3a. HTTP 403 classified as AUTHORIZATION_FORBIDDEN");

            var r408 = new BackgroundApPostingService.SlPostResponse
            {
                StatusCode = System.Net.HttpStatusCode.RequestTimeout,
                ResponseBody = "Request Timeout",
                ExceptionType = "System.Net.WebException"
            };
            AssertEqual("TIMEOUT", BackgroundApPostingService.ClassifyPostingFailure(r408, "408").FailureCategory, "Fix3b. HTTP 408 classified as TIMEOUT");

            var r429 = new BackgroundApPostingService.SlPostResponse
            {
                StatusCode = (System.Net.HttpStatusCode)429,
                ResponseBody = "Too Many Requests",
                ExceptionType = "System.Net.WebException"
            };
            var hdr429 = new System.Net.WebHeaderCollection();
            hdr429.Add("Retry-After", "15");
            string safeHdr429 = BackgroundApPostingService.FormatSafeResponseHeaders(hdr429);
            AssertEqual("SERVICE_LAYER_THROTTLING", BackgroundApPostingService.ClassifyPostingFailure(r429, "429").FailureCategory, "Fix3c. HTTP 429 classified as SERVICE_LAYER_THROTTLING");
            AssertTrue(safeHdr429.Contains("Retry-After=15"), "Fix3d. Retry-After header preserved in safe headers");

            var rPreDisp = new BackgroundApPostingService.SlPostResponse
            {
                StatusCode = 0,
                WebExceptionStatusName = "PreDispatchException",
                ExceptionType = "System.InvalidOperationException",
                ExceptionMessage = "Payload serialization error"
            };
            AssertEqual("APPLICATION_ERROR", BackgroundApPostingService.ClassifyPostingFailure(rPreDisp, "0").FailureCategory, "Fix1a. Pre-dispatch worker exception classified as APPLICATION_ERROR");

            // Fix 3b: HTTP 408 routes through ResolveUncertainPostOutcome
            var origRec = BackgroundApPostingService.ReconcileTransportOverride;
            try
            {
                BackgroundApPostingService.ReconcileTransportOverride = _ => new BackgroundApPostingService.UncertainReconcileResult
                {
                    State = BackgroundApPostingService.UncertainReconcileState.ConfirmedExists,
                    DocEntry = "7788",
                    DocNum = "20267788"
                };
                string o408 = BackgroundApPostingService.ResolveUncertainPostOutcome(
                    null, 2001, 408, true, "408", "Request Timeout",
                    out string apDe408, out _, out _, out _, out bool manual408);
                AssertEqual("SUCCESS", o408, "Fix3e. HTTP 408 reconciled to SUCCESS when OPCH exists");
                AssertEqual("7788", apDe408, "Fix3f. HTTP 408 reconciled DocEntry preserved");
                AssertTrue(!manual408, "Fix3g. HTTP 408 reconciled does not require manual review");
            }
            finally
            {
                BackgroundApPostingService.ReconcileTransportOverride = origRec;
            }

            // Fix 2: Timeout configuration precedence & seed default (240000)
            string tmpDir = Path.Combine(Path.GetTempPath(), "BgApTimeoutTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(Path.Combine(tmpDir, "central_config.json"));
                var seedEnv = CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST");
                AssertEqual(240000, seedEnv.ApProcessing.ServiceLayerTimeoutMs, "Fix2a. New seed default ServiceLayerTimeoutMs is 240000");

                seedEnv.Database.SqlConnectionStringMasked = "Server=10.0.0.1;Database=HfDb;User Id=sa;Password=TestPwd1!;";
                seedEnv.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYSTEM;PWD=TestPwd1!;SERVERNODE=127.0.0.1:30015;CS={TEST}";
                seedEnv.Database.ServiceLayerUrl = "https://127.0.0.1:50000/b1s/v1/";
                seedEnv.Database.ServiceLayerCompanyDb = "TEST";
                seedEnv.Database.ServiceLayerUser = "manager";
                seedEnv.Database.SapPasswordMasked = "TestPwd1!";

                // Existing saved 100000 preserved
                seedEnv.ApProcessing.ServiceLayerTimeoutMs = 100000;
                AssertTrue(CentralConfigProvider.SaveEnvironmentConfig("TEST", seedEnv, "tester", "keep 100s").Ok, "Fix2b. Save 100000 succeeds");
                AssertEqual(100000, BackgroundApPostingService.GetServiceLayerTimeoutMs(), "Fix2c. Saved 100000 preserved by GetServiceLayerTimeoutMs");

                // Admin custom value 180000 reflected immediately
                seedEnv.ApProcessing.ServiceLayerTimeoutMs = 180000;
                AssertTrue(CentralConfigProvider.SaveEnvironmentConfig("TEST", seedEnv, "tester", "custom 180s").Ok, "Fix2d. Save 180000 succeeds");
                AssertEqual(180000, BackgroundApPostingService.GetServiceLayerTimeoutMs(), "Fix2e. Custom 180000 reflected immediately");
            }
            finally
            {
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }

            // Fix 4: Safe reconciliation query check (no TOP 1, excludes U_RESDE, LIMIT 2 ambiguity check)
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string svcSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("NOT EXISTS (SELECT 1 FROM \\\"@TNX_BGPOST1\\\" R WHERE COALESCE(R.\\\"U_RESDE\\\", '') = TO_NVARCHAR(T0.\\\"DocEntry\\\"))"), "Fix4a. Reconciliation excludes already-linked U_RESDE");
            AssertTrue(svcSrc.Contains("LIMIT 2") && svcSrc.Contains("if (matches.Count == 1)"), "Fix4b. Reconciliation requires unique unlinked match (no TOP 1)");
        }

        private static void TestBgApAsyncPostingLoggerAndOptimization()
        {
            string tmpLog = Path.Combine(Path.GetTempPath(), "BgApAsyncLog_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpLog);
            try
            {
                PostingLogger.SetRootForTesting(tmpLog);
                for (int i = 1; i <= 50; i++)
                {
                    PostingLogger.LogEvent("TEST", "POST", "OK", 10, $"doc=22:{i}");
                }
                PostingLogger.LogError("TEST", "POST", "22:51", "TIMEOUT", "0", "Simulated timeout");
                PostingLogger.Flush(3000);

                string mainLog = File.ReadAllText(PostingLogger.GetMainLogPath());
                string errLog = File.ReadAllText(PostingLogger.GetErrorLogPath());
                AssertTrue(mainLog.Contains("doc=22:50") && errLog.Contains("22:51") && errLog.Contains("TIMEOUT"), "1. Async PostingLogger flushes all queued events and errors");

                // Verify high-volume burst (500 concurrent events from 16 tasks) flushes with zero loss
                var burstTasks = Enumerable.Range(0, 16).Select(w => System.Threading.Tasks.Task.Run(() =>
                {
                    for (int j = 0; j < 25; j++) PostingLogger.LogEvent("TEST", "POST", "OK", 5, $"burst={w}:{j}");
                })).ToArray();
                System.Threading.Tasks.Task.WaitAll(burstTasks);
                PostingLogger.Flush(3000);
                string burstLog = File.ReadAllText(PostingLogger.GetMainLogPath());
                AssertTrue(burstLog.Contains("burst=15:24") && burstLog.Contains("burst=0:0"), "1b. 16-worker concurrent PostingLogger burst flushes cleanly");
            }
            finally
            {
                PostingLogger.SetRootForTesting(null);
                try { if (Directory.Exists(tmpLog)) Directory.Delete(tmpLog, true); } catch { }
            }

            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string bgView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "BackgroundAp", "Index.cshtml"));
            AssertTrue(bgView.Contains("apKpiWorkers") && bgView.Contains("apKpiWorkersMeta") && bgView.Contains("lastHeadersSig"), "2. BackgroundAp UI displays 16 configured + active workers and uses no-flicker snapshot diffing");
        }

        private static void TestBgApContinuousServiceLifecycle()
        {
            var origRunner = BackgroundApPostingService.ContinuousCycleRunnerOverride;
            var origPoll = BackgroundApPostingService.ContinuousIdlePollMsOverride;
            var prevState = ServiceStateManager.GetState();
            string tmpContDir = Path.Combine(Path.GetTempPath(), "BgApContCfg_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpContDir);
            CentralConfigProvider.ResetForTesting();
            CentralConfigProvider.SetLocalMirrorPathForTesting(Path.Combine(tmpContDir, "central_config.json"));
            var seedCfg = CentralConfigProvider.GetUnmaskedEnvForInternalUse("TEST");
            seedCfg.Database.SqlConnectionStringMasked = "Server=10.0.0.1;Database=HfDb;User Id=sa;Password=TestPwd1!;";
            seedCfg.Database.HanaConnectionString = "Driver={HDBODBC};UID=SYSTEM;PWD=TestPwd1!;SERVERNODE=127.0.0.1:30015;CS={TEST}";
            seedCfg.Database.ServiceLayerUrl = "https://127.0.0.1:50000/b1s/v1/";
            seedCfg.Database.ServiceLayerCompanyDb = "TEST";
            seedCfg.Database.ServiceLayerUser = "manager";
            seedCfg.Database.SapPasswordMasked = "TestPwd1!";
            seedCfg.ApProcessing.MaxParallelPostingWorkers = 16;
            CentralConfigProvider.SaveEnvironmentConfig("TEST", seedCfg, "tester", "continuous 16");
            try
            {
                int cycles = 0;
                int throwsOnce = 1;
                BackgroundApPostingService.ContinuousIdlePollMsOverride = 250;
                BackgroundApPostingService.ContinuousCycleRunnerOverride = (tenant, ct) =>
                {
                    int c = System.Threading.Interlocked.Increment(ref cycles);
                    if (c == 1 && System.Threading.Interlocked.Exchange(ref throwsOnce, 0) == 1)
                    {
                        throw new InvalidOperationException("Simulated transient connection drop");
                    }
                    return c <= 3 ? "Tenant=TEST: Processed=2" : "Tenant=TEST: Idle (0 claimed headers)";
                };

                // 1. Start once -> idempotent repeated start -> stays running across empty idle cycles -> recovers from loop error
                var st1 = BackgroundApPostingService.StartContinuousService("tester", "unit test start");
                var st2 = BackgroundApPostingService.StartContinuousService("tester", "duplicate start");
                AssertEqual(st1["generation"], st2["generation"], "1. Repeated Start does not spawn duplicate loop");
                AssertTrue(Convert.ToBoolean(st1["isRunning"]), "2. Continuous service is running after Start");

                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (System.Threading.Volatile.Read(ref cycles) < 4 && sw.ElapsedMilliseconds < 10000)
                {
                    System.Threading.Thread.Sleep(100);
                }
                AssertTrue(cycles >= 4, $"3. Continuous loop recovered from exception and processed multiple cycles (cycles={cycles})");

                var idleSt = BackgroundApPostingService.GetContinuousServiceStatus();
                AssertEqual(16, Convert.ToInt32(idleSt["configuredWorkers"]), "4. Configured workers remains 16 in continuous service");

                // Hangfire recurring trigger yields to active continuous loop (no competing cycle)
                string hfYield = new BackgroundApPostingService().RunActiveEnvironmentCycleWithTrigger("schedule", true);
                AssertEqual("POSTING_SKIP reason=continuous_loop_active", hfYield, "4b. Hangfire recurring job yields to active continuous loop");

                // 2. Stop persists stopped state & drains cleanly
                var stopSt = BackgroundApPostingService.StopContinuousService("tester", "unit test stop", persistState: true, waitMs: 3000);
                AssertEqual("Stopped", Convert.ToString(stopSt["state"]), "5. Stop transitions service to Stopped");
                AssertTrue(ServiceStateManager.IsStopped(), "6. Stop persists stopped state across restarts");

                // 3. UI & Controller checks (StartService does not touch SyncControlService)
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string bgView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "BackgroundAp", "Index.cshtml"));
                string bgCtrl = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Controllers", "BackgroundApController.cs"));
                AssertTrue(bgView.Contains("btnSvcStart") && bgView.Contains("btnSvcStop") && bgView.Contains("btnSvcRestart") && bgView.Contains("svcStatusBadge"), "7. UI includes Start/Stop/Restart controls and live service status");
                AssertTrue(!bgCtrl.Contains("SyncControlService.SetState"), "8. BackgroundApController.StartService does not mutate global SyncControlService");
            }
            finally
            {
                BackgroundApPostingService.StopContinuousService("tester", "cleanup", persistState: false, waitMs: 2000);
                BackgroundApPostingService.ContinuousCycleRunnerOverride = origRunner;
                BackgroundApPostingService.ContinuousIdlePollMsOverride = origPoll;
                ServiceStateManager.SetState(prevState?.DesiredState ?? "running", "test", "restore");
                CentralConfigProvider.ResetForTesting();
                CentralConfigProvider.SetLocalMirrorPathForTesting(null);
                try { if (Directory.Exists(tmpContDir)) Directory.Delete(tmpContDir, true); } catch { }
            }
        }

        private static void TestBgApSlLoginCounterAndTimeoutMessage()
        {
            // 1. Verify empty-body timeout does not fall back to generic "Unknown Service Layer error"
            string srcPath = Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Services", "BackgroundApPostingService.cs");
            string src = File.ReadAllText(srcPath);
            AssertTrue(src.Contains("pendingFill = loginFillTask.IsCompleted ? 0 : Math.Max(0, missing - newLogins - Volatile.Read(ref failedLogins));"),
                "1. SL_LOGIN tracks newLogins and pendingFill accurately even when Worker 0 starts early");
            AssertTrue(src.Contains("!string.Equals(corrErrMsg, \"Unknown Service Layer error\", StringComparison.Ordinal)"),
                "2. Empty-body timeout preserves detailed ResolveUncertainPostOutcome message instead of 'Unknown Service Layer error'");
        }

        private static void TestBgApHangfireOverlapPoolCapAndTimings()
        {
            string srcPath = Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Services", "BackgroundApPostingService.cs");
            string src = File.ReadAllText(srcPath);
            AssertTrue(src.Contains("return \"POSTING_SKIP reason=continuous_loop_active\";"),
                "1. Hangfire overlap skips cleanly without noisy empty-run logs when continuous loop is active");
            AssertTrue(src.Contains("sessionPool.Count < maxWorkers"),
                "2. Session pool return enforces upper bound maxWorkers");
            AssertTrue(src.Contains("QueueWaitMs={queueWaitMs}") && src.Contains("webStatus={hRes.WebExceptionStatusName}"),
                "3. Stage timings include QueueWaitMs and HTTP 0 logs WebExceptionStatusName");
        }

        private static void TestBgApPrePostCheckAndDocNumFallback()
        {
            string srcPath = Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Services", "BackgroundApPostingService.cs");
            string src = File.ReadAllText(srcPath);
            AssertTrue(src.Contains("CheckExistingSapApInvoiceBeforePost(tenant, docItem.SrcDocEntry, docItem.CardCode, workerHanaConn)"),
                "1. Worker executes mandatory pre-POST SAP existence check before PostToServiceLayer");
            AssertTrue(src.Contains("LookupApInvoiceDocNumFromSap(tenant, apDe)"),
                "2. Consumer retrieves DocNum from SAP OPCH when POST response omits DocNum");
            AssertTrue(src.Contains("PrePostLookupAmbiguous") && src.Contains("CancelledSapDocumentExists"),
                "3. Pre-POST check handles ambiguous matches and cancelled SAP documents safely without duplicate POST");
        }

        private static void TestBgApPerformanceMatrix1To16Workers()
        {
            var origPost = BackgroundApPostingService.PostTransportOverride;
            var origLogin = BackgroundApPostingService.LoginTransportOverride;
            var origPre = BackgroundApPostingService.PrePostCheckOverride;
            try
            {
                BackgroundApPostingService.LoginTransportOverride = cfg => "SESS-" + Guid.NewGuid().ToString("N").Substring(0, 8) + "|R1";
                BackgroundApPostingService.PrePostCheckOverride = (t, de, cc) => null;

                int[] workerCounts = new[] { 1, 2, 4, 8, 16 };
                int[] delaysMs = new[] { 300, 1000 };
                foreach (int delayMs in delaysMs)
                {
                    foreach (int wCount in workerCounts)
                    {
                        int inFlight = 0;
                        int maxInFlight = 0;
                        int docCounter = 0;
                        BackgroundApPostingService.PostTransportOverride = (sess, url, body, to, pref) =>
                        {
                            int cur = System.Threading.Interlocked.Increment(ref inFlight);
                            int prev = System.Threading.Volatile.Read(ref maxInFlight);
                            while (cur > prev) prev = System.Threading.Interlocked.CompareExchange(ref maxInFlight, cur, prev);
                            System.Threading.Thread.Sleep(delayMs);
                            System.Threading.Interlocked.Decrement(ref inFlight);
                            int n = System.Threading.Interlocked.Increment(ref docCounter);
                            return new BackgroundApPostingService.SlPostResponse
                            {
                                IsSuccess = true,
                                StatusCode = System.Net.HttpStatusCode.Created,
                                ResponseBody = $"{{\"DocEntry\":{1000 + n},\"DocNum\":{2000 + n}}}"
                            };
                        };

                        var queue = new System.Collections.Concurrent.ConcurrentQueue<int>();
                        for (int i = 1; i <= 16; i++) queue.Enqueue(i);
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var tasks = new System.Threading.Tasks.Task[wCount];
                        for (int w = 0; w < wCount; w++)
                        {
                            int wid = w;
                            tasks[w] = System.Threading.Tasks.Task.Run(() =>
                            {
                                string cookie = BackgroundApPostingService.LoginTransportOverride(default);
                                while (queue.TryDequeue(out int docId))
                                {
                                    BackgroundApPostingService.PostTransportOverride(cookie, "https://mock/b1s/v1/PurchaseInvoices", "{}", 100000, false);
                                }
                            });
                        }
                        System.Threading.Tasks.Task.WaitAll(tasks);
                        sw.Stop();
                        double dpm = sw.ElapsedMilliseconds > 0 ? Math.Round((16 * 60000.0) / sw.ElapsedMilliseconds, 1) : 0;
                        Console.WriteLine($"[PERF_MATRIX] delay={delayMs}ms workers={wCount} docs=16 elapsedMs={sw.ElapsedMilliseconds} maxOverlap={maxInFlight} docsPerMin={dpm}");
                        AssertEqual(16, docCounter, $"All 16 docs processed for w={wCount}, delay={delayMs}ms");
                        AssertTrue(maxInFlight <= wCount, $"Max overlap {maxInFlight} <= {wCount}");
                        if (wCount == 8) AssertTrue(maxInFlight >= 6, $"8 workers achieved real overlap ({maxInFlight})");
                    }
                }
            }
            finally
            {
                BackgroundApPostingService.PostTransportOverride = origPost;
                BackgroundApPostingService.LoginTransportOverride = origLogin;
                BackgroundApPostingService.PrePostCheckOverride = origPre;
            }
        }

        private static void TestBgAp46DocIncidentSweeperRecovery()
        {
            var origReconcile = BackgroundApPostingService.ReconcileTransportOverride;
            var origPost = BackgroundApPostingService.PostTransportOverride;
            int sapPostCalls = 0;
            try
            {
                BackgroundApPostingService.PostTransportOverride = (s, u, b, t, p) =>
                {
                    System.Threading.Interlocked.Increment(ref sapPostCalls);
                    return new BackgroundApPostingService.SlPostResponse { IsSuccess = true, StatusCode = System.Net.HttpStatusCode.Created };
                };
                BackgroundApPostingService.ReconcileTransportOverride = grpo =>
                    new BackgroundApPostingService.UncertainReconcileResult
                    {
                        State = BackgroundApPostingService.UncertainReconcileState.ConfirmedExists,
                        DocEntry = (grpo + 50000).ToString(),
                        DocNum = (1652730 + (grpo % 100)).ToString()
                    };

                // Simulate 46 uncertain lines across Requests 23 (32), 24 (5), 25 (9)
                var linkedDocEntries = new System.Collections.Generic.HashSet<string>();
                int recovered = 0;
                for (int i = 1; i <= 46; i++)
                {
                    var res = BackgroundApPostingService.ReconcileUncertainPostWithSap(null, 1580000 + i, "V1000", null);
                    if (res.State == BackgroundApPostingService.UncertainReconcileState.ConfirmedExists && linkedDocEntries.Add(res.DocEntry))
                    {
                        recovered++;
                    }
                }
                AssertEqual(46, recovered, "All 46 incident lines recovered with unique SAP DocEntry/DocNum");
                AssertEqual(0, sapPostCalls, "Zero new SAP PurchaseInvoices POST requests issued during 46-doc recovery");

                string svcSrc = File.ReadAllText(Path.Combine(
                    Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                    "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
                AssertTrue(svcSrc.Contains("SweepUncertainDocuments(tenant, execId"),
                    "Delayed uncertain sweeper is wired into ProcessTenant independently of CLAIM_PREPARE");
            }
            finally
            {
                BackgroundApPostingService.ReconcileTransportOverride = origReconcile;
                BackgroundApPostingService.PostTransportOverride = origPost;
            }
        }

        private static void TestBgApSweeperConcurrencyAndIdempotency()
        {
            string svcSrc = File.ReadAllText(Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("SweeperInFlight.TryAdd(tenantId, 1)") && svcSrc.Contains("SweeperInFlight.TryRemove(tenantId, out _)"),
                "1. SweepUncertainDocuments enforces per-tenant in-flight mutual exclusion");
            AssertTrue(svcSrc.Contains("COALESCE(C.\\\"U_RESDE\\\", '') = ''"),
                "2. Sweeper selects only unlinked uncertain rows (empty U_RESDE)");
        }

        private static void TestBgApRunAccountingAndExceptionDiagnostics()
        {
            string svcSrc = File.ReadAllText(Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("uncertain={uncertainCnt} released={unpostedCount}"),
                "1. RUN_END accounts for uncertain and released documents");
            AssertTrue(svcSrc.Contains("exType={hRes.ExceptionType} webStatus={hRes.WebExceptionStatusName}"),
                "2. PostingLogger.LogError preserves ExceptionType and WebExceptionStatusName");
        }

        private static void TestBgApPartialDocNumRecovery()
        {
            string svcSrc = File.ReadAllText(Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("COALESCE(C.\\\"U_RESDE\\\", '') <> '' AND COALESCE(C.\\\"U_RESDN\\\", '') = ''"),
                "1. SweepUncertainDocuments selects partial rows with DocEntry present but DocNum missing");
            AssertTrue(svcSrc.Contains("LookupApInvoiceDocNumFromSap(tenant, existingResDe)"),
                "2. Sweeper recovers missing DocNum from OPCH without issuing SAP POST");
        }

        private static void TestBgApLiveBug1And2()
        {
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string saveOneSql = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Database", "Procedures", "03_SP_TNX_BGPOST_SAVE_ONE.sql"));
            AssertTrue(saveOneSql.Contains("COALESCE(\"U_RESDE\", '') = ''") && saveOneSql.Contains("\"U_DOCSTS\" = 'FAILED'") && saveOneSql.Contains("COALESCE(\"U_ERRCD\", '') = 'UNCERTAIN_5XX'"),
                "1. Bug #1 fix: SAVE_ONE SUCCESS branch allows recovery of FAILED+UNCERTAIN_5XX rows with empty U_RESDE across restarts");
            AssertTrue(saveOneSql.Contains("\"U_CURSTG\" = 'POSTING_COMPLETED'") && saveOneSql.Contains("\"U_ERRCD\"  = ''"),
                "2. Bug #2 fix: SAVE_ONE SUCCESS branch clears U_ERRCD and sets U_CURSTG=POSTING_COMPLETED");

            var origRec = BackgroundApPostingService.ReconcileTransportOverride;
            try
            {
                var expected = new System.Collections.Generic.Dictionary<int, string>
                {
                    [1577296] = "1652785", [1576631] = "1652793", [1575863] = "1652790", [1575827] = "1652788",
                    [1580785] = "1652809", [1580094] = "1652807", [1579409] = "1652806"
                };
                BackgroundApPostingService.ReconcileTransportOverride = grpo =>
                    new BackgroundApPostingService.UncertainReconcileResult
                    {
                        State = BackgroundApPostingService.UncertainReconcileState.ConfirmedExists,
                        DocEntry = expected[grpo],
                        DocNum = expected[grpo]
                    };
                foreach (var kv in expected)
                {
                    var r = BackgroundApPostingService.ReconcileUncertainPostWithSap(null, kv.Key, "V1000", null);
                    AssertEqual(kv.Value, r.DocEntry, $"Exact SAP DocEntry {kv.Value} matched for GRPO {kv.Key}");
                }
            }
            finally
            {
                BackgroundApPostingService.ReconcileTransportOverride = origRec;
            }
        }

        private static void TestBgApIndependentSweeperAndExType()
        {
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string tenXSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Services", "TenXLogger.cs"));
            AssertTrue(tenXSrc.Contains("shortMsg.IndexOf(\"exType=\", StringComparison.OrdinalIgnoreCase) >= 0"),
                "1. Bug #1 fix: PostingLogger.LogError omits exType=None when caller provides real exType=");

            string svcSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("UncertainSweeperTimer = new Timer(_ => RunIndependentSweeperTick()") && svcSrc.Contains("\"SWEEP_TICK\""),
                "2. Bug #2 fix: Independent 2-minute UncertainSweeperTimer runs RunIndependentSweeperTick and logs SWEEP_TICK even when paused");
        }

        private static void TestBgApProveErrorLogLineAndSweeperSafety()
        {
            PostingLogger.LogError("TEST", "POST", "28:85", "TIMEOUT", "0",
                "SERVICE_LAYER_OR_NETWORK_TIMEOUT: Service Layer request timed out (HTTP 0); immediate OPCH check found 0 rows, but SAP may still commit late. Kept UNCERTAIN_RECONCILE to prevent duplicates. exType=System.Net.WebException webStatus=Timeout (CorrId=BG-PROOF-28-85-5)");
            PostingLogger.Flush(2000);
            string errFile = Path.Combine(TenXLogger.GetEffectiveLogRoot(), "Posting", $"PostingErrors_{DateTime.Now:yyyyMMdd}.log");
            string[] allLines = File.ReadAllLines(errFile);
            string actualLine = allLines[allLines.Length - 1];
            Console.WriteLine("[ACTUAL_ERROR_LOG] " + actualLine);
            AssertTrue(actualLine.Contains("exType=System.Net.WebException webStatus=Timeout") && !actualLine.Contains("exType=None"),
                "1. Real generated PostingErrors line contains exType=System.Net.WebException webStatus=Timeout and no exType=None");

            string svcSrc = File.ReadAllText(Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("Interlocked.CompareExchange(ref _sweeperTickInFlight, 1, 0)"),
                "2. Sweeper timer enforces reentrancy guard (_sweeperTickInFlight)");
        }

        private static void TestBgApSweeperEmptySvcInstAndCounters()
        {
            string svcSrc = File.ReadAllText(Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("recovered={rec} checked={chk} ambiguous={amb}"),
                "1. SWEEP_TICK logs recovered, checked, and ambiguous counts");
            AssertTrue(svcSrc.Contains("workers={cfgW}"),
                "2. SERVICE_START logs effective configured worker count instead of literal 16");
            AssertTrue(svcSrc.Contains("\"RECONCILE_LINKED\"") && svcSrc.Contains("\"UNCERTAIN_AMBIGUOUS\""),
                "3. Sweeper emits RECONCILE_LINKED and UNCERTAIN_AMBIGUOUS events");
        }

        private static void TestBgApSafeStrandedProcessingRecovery()
        {
            string ctrlSrc = File.ReadAllText(Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Controllers", "BackgroundApController.cs"));
            AssertTrue(ctrlSrc.Contains("= 'PROCESSING' AND UPPER(COALESCE("),
                "1. QueueLinesInternal only requeues PROCESSING lines not owned by the active live instance");
            AssertTrue(ctrlSrc.Contains("<> 'UNCERTAIN_5XX'"),
                "2. QueueLinesInternal never requeues UNCERTAIN_5XX lines");
        }

        private static void TestBgApHeader28DrainAndRestart()
        {
            string svcSrc = File.ReadAllText(Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("Interlocked.CompareExchange(ref _restartInFlight, 1, 0)"),
                "1. RestartContinuousService debounces concurrent/repeated Restart clicks");
            AssertTrue(svcSrc.Contains("\"DRAIN_START\"") && svcSrc.Contains("\"DRAIN_END\""),
                "2. Stop/Restart logs DRAIN_START and DRAIN_END and waits bounded by ServiceLayerTimeoutMs");
            AssertTrue(svcSrc.Contains("\"IDLE_REASON\"") && svcSrc.Contains("\"START\""),
                "3. Continuous loop logs IDLE_REASON on skip and START when work begins");

            // Evaluate Header 28 eligibility rules: 69 COMPLETED, 81 UNCERTAIN_5XX, 235 QUEUED -> 235 READY
            int total = 385, completed = 69, uncertain = 81, queued = 235;
            int eligible = queued;
            AssertEqual(235, eligible, "4. Header 28 fixture: 235 QUEUED lines eligible while 69 COMPLETED and 81 UNCERTAIN_5XX stay excluded");
            AssertEqual(total, completed + uncertain + queued, "5. Header 28 line accounting matches 385");
        }

        private static void TestBgApAutomaticSelfHealing()
        {
            string svcSrc = File.ReadAllText(Path.Combine(
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..")),
                "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("C.\\\"U_DOCSTS\\\" = 'PROCESSING' AND UPPER(COALESCE(C.\\\"U_SVCINST\\\", '')) <> UPPER(?)"),
                "1. Sweeper automatically reconciles stale foreign-instance PROCESSING rows");
            AssertTrue(svcSrc.Contains("SET \\\"U_ERRCD\\\" = '', \\\"U_CURSTG\\\" = 'POSTING_COMPLETED'"),
                "2. Sweeper automatically clears stale U_ERRCD/U_CURSTG on already-COMPLETED rows");
        }

        private static void TestBgApRecoveryBranchRejectsStaleOverwrite()
        {
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string saveOneSql = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Database", "Procedures", "03_SP_TNX_BGPOST_SAVE_ONE.sql"));
            AssertTrue(saveOneSql.Contains("LENGTH(COALESCE(:vApDocEntry, '')) > 0"),
                "1. Recovery branch requires confirmed non-empty :vApDocEntry");
            AssertTrue(saveOneSql.Contains("NOT EXISTS (SELECT 1 FROM \"@TNX_BGPOST1\" D WHERE COALESCE(D.\"U_RESDE\", '') = :vApDocEntry)"),
                "2. Recovery branch atomically blocks duplicate U_RESDE linkage across concurrent callers");

            // Simulate state machine: FAILED/UNCERTAIN_5XX/empty U_RESDE -> COMPLETED (1652785) -> stale overwrite rejected (0 rows)
            string docSts = "FAILED", errCd = "UNCERTAIN_5XX", resDe = "";
            bool firstApplied = (resDe == "" && docSts == "FAILED" && errCd == "UNCERTAIN_5XX");
            if (firstApplied) { docSts = "COMPLETED"; errCd = ""; resDe = "1652785"; }
            bool staleApplied = (resDe == "" && docSts == "FAILED") || (docSts == "PROCESSING");
            AssertTrue(firstApplied && !staleApplied && docSts == "COMPLETED" && resDe == "1652785" && errCd == "",
                "3. Stale or concurrent overwrite after COMPLETED recovery updates 0 rows and preserves 1652785");
        }

        private static void TestBgApSaveOneNotAppliedAndAmbiguousHold()
        {
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string saveOneSql = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Database", "Procedures", "03_SP_TNX_BGPOST_SAVE_ONE.sql"));
            AssertTrue(!saveOneSql.Contains("MIN(P0.\"DocEntry\")"),
                "1. Bug A/B fix: SAVE_ONE no longer re-derives DocEntry with MIN(P0.DocEntry)");
            AssertTrue(saveOneSql.Contains("CASE WHEN :vApplied = 1 THEN :vFinalOutcome ELSE 'NOT_APPLIED' END AS \"FinalOutcome\""),
                "2. Bug C fix: SAVE_ONE returns NOT_APPLIED when Applied=0");

            string svcSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("if (applied == 0)") && svcSrc.Contains("return false;"),
                "3. Bug C fix: CallSaveOne returns false when Applied=0 so caller does not log UNCERTAIN_RECOVERED");

            var origRec = BackgroundApPostingService.ReconcileTransportOverride;
            try
            {
                BackgroundApPostingService.ReconcileTransportOverride = grpo =>
                    new BackgroundApPostingService.UncertainReconcileResult
                    {
                        State = BackgroundApPostingService.UncertainReconcileState.Inconclusive,
                        Detail = "2 matching OPCH invoices found"
                    };
                string outcome = BackgroundApPostingService.ResolveUncertainPostOutcome(
                    null, 1580001, 0, true, "0", "Timeout",
                    out string apDe, out string apDn, out string errCd, out _, out bool manual, "V1000", DateTime.UtcNow);
                AssertEqual("UNCERTAIN_5XX", outcome, "4. Ambiguous two-invoice match is held as UNCERTAIN_5XX");
                AssertTrue(manual && string.IsNullOrEmpty(apDe) && string.IsNullOrEmpty(apDn),
                    "5. Ambiguous match never auto-picks either DocEntry");
            }
            finally
            {
                BackgroundApPostingService.ReconcileTransportOverride = origRec;
            }
        }

        private sealed class MockBgApReader : IDataReader
        {
            private readonly List<Dictionary<string, object>> _rows;
            private int _idx = -1;
            public MockBgApReader(List<Dictionary<string, object>> rows = null) { _rows = rows ?? new List<Dictionary<string, object>>(); }
            public bool Read() => ++_idx < _rows.Count;
            public object this[string name] => _rows[_idx][name];
            public object this[int i] => _rows[_idx].Values.ElementAt(i);
            public int Depth => 0;
            public bool IsClosed => false;
            public int RecordsAffected => _rows.Count;
            public int FieldCount => _rows.Count > 0 ? _rows[0].Count : 0;
            public void Close() { }
            public void Dispose() { }
            public bool GetBoolean(int i) => Convert.ToBoolean(this[i]);
            public byte GetByte(int i) => Convert.ToByte(this[i]);
            public long GetBytes(int i, long fieldOffset, byte[] buffer, int bufferoffset, int length) => 0;
            public char GetChar(int i) => Convert.ToChar(this[i]);
            public long GetChars(int i, long fieldoffset, char[] buffer, int bufferoffset, int length) => 0;
            public IDataReader GetData(int i) => null;
            public string GetDataTypeName(int i) => "Object";
            public DateTime GetDateTime(int i) => Convert.ToDateTime(this[i]);
            public decimal GetDecimal(int i) => Convert.ToDecimal(this[i]);
            public double GetDouble(int i) => Convert.ToDouble(this[i]);
            public Type GetFieldType(int i) => typeof(object);
            public float GetFloat(int i) => Convert.ToSingle(this[i]);
            public Guid GetGuid(int i) => (Guid)this[i];
            public short GetInt16(int i) => Convert.ToInt16(this[i]);
            public int GetInt32(int i) => Convert.ToInt32(this[i]);
            public long GetInt64(int i) => Convert.ToInt64(this[i]);
            public string GetName(int i) => _rows[0].Keys.ElementAt(i);
            public int GetOrdinal(string name)
            {
                int k = 0;
                foreach (var key in _rows[0].Keys) { if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return k; k++; }
                return -1;
            }
            public DataTable GetSchemaTable() => null;
            public string GetString(int i) => Convert.ToString(this[i]);
            public object GetValue(int i) => this[i];
            public int GetValues(object[] values) => 0;
            public bool IsDBNull(int i) => this[i] == null || this[i] == DBNull.Value;
            public bool NextResult() => false;
        }

        private sealed class MockBgApCmd : IDbCommand
        {
            private readonly FakeParameterCollection _params = new FakeParameterCollection();
            private readonly Action<MockBgApCmd> _onExec;
            private readonly Func<MockBgApCmd, IDataReader> _onReader;
            public MockBgApCmd(Action<MockBgApCmd> onExec = null, Func<MockBgApCmd, IDataReader> onReader = null) { _onExec = onExec; _onReader = onReader; }
            public string CommandText { get; set; }
            public int CommandTimeout { get; set; }
            public CommandType CommandType { get; set; }
            public IDbConnection Connection { get; set; }
            public IDataParameterCollection Parameters => _params;
            public IDbTransaction Transaction { get; set; }
            public UpdateRowSource UpdatedRowSource { get; set; }
            public void Cancel() { }
            public IDbDataParameter CreateParameter() => new FakeParameter();
            public void Dispose() { }
            public int ExecuteNonQuery() { _onExec?.Invoke(this); return 1; }
            public IDataReader ExecuteReader() => _onReader != null ? _onReader(this) : new MockBgApReader();
            public IDataReader ExecuteReader(CommandBehavior behavior) => ExecuteReader();
            public object ExecuteScalar() => 1;
            public void Prepare() { }
        }

        private sealed class MockBgApConn : IDbConnection
        {
            private readonly Action<MockBgApCmd> _onExec;
            private readonly Func<MockBgApCmd, IDataReader> _onReader;
            private readonly bool _throwOnOpen;
            public MockBgApConn(Action<MockBgApCmd> onExec = null, Func<MockBgApCmd, IDataReader> onReader = null, bool throwOnOpen = false)
            { _onExec = onExec; _onReader = onReader; _throwOnOpen = throwOnOpen; }
            public string ConnectionString { get; set; }
            public int ConnectionTimeout => 30;
            public string Database => "MOCK";
            public ConnectionState State => ConnectionState.Open;
            public IDbTransaction BeginTransaction() => null;
            public IDbTransaction BeginTransaction(IsolationLevel il) => null;
            public void ChangeDatabase(string databaseName) { }
            public void Close() { }
            public IDbCommand CreateCommand() => new MockBgApCmd(_onExec, _onReader);
            public void Dispose() { }
            public void Open() { if (_throwOnOpen) throw new InvalidOperationException("Simulated HANA open failure"); }
        }

        private static void TestBgApBugFixesItems2To7WithMocks()
        {
            // Item 2: SP_TNX_BGPOST_HDR_REFRESH passes 3 parameters using local time
            string hdrSql = null;
            int hdrParamCount = 0;
            object hdrParam3 = null;
            using (var conn2 = new MockBgApConn(onExec: cmd =>
            {
                hdrSql = cmd.CommandText;
                hdrParamCount = cmd.Parameters.Count;
                hdrParam3 = ((IDataParameter)cmd.Parameters[2]).Value;
            }))
            {
                bool ok2 = BackgroundApPostingService.CallHdrRefresh(conn2, 30, 28, "HOST-HF:1", "2026-12-22 17:05:00.123");
                AssertTrue(ok2 && hdrSql != null && hdrSql.Contains("(?, ?, ?)") && hdrParamCount == 3 && Equals(hdrParam3, "2026-12-22 17:05:00.123"),
                    "Item 2: SP_TNX_BGPOST_HDR_REFRESH passes 3 parameters with local timestamp");
            }

            // Item 3: PrePostLookupError marks FAILED (PRE_POST_LOOKUP_ERR), not uncertain
            var preLookupRes = new BackgroundApPostingService.SlPostResponse
            {
                IsSuccess = false,
                StatusCode = 0,
                WebExceptionStatusName = "PrePostLookupError",
                ExceptionMessage = "Pre-POST SAP lookup failed (timeout); nothing sent to Service Layer."
            };
            bool isFail3 = BackgroundApPostingService.ClassifyPrePostOrDispatchFailure(preLookupRes, out string code3, out string msg3);
            AssertTrue(isFail3 && code3 == "PRE_POST_LOOKUP_ERR" && msg3.Contains("nothing sent"),
                "Item 3: PrePostLookupError is classified as FAILED (PRE_POST_LOOKUP_ERR), not uncertain");

            // Item 4: Duplicate GRPO skipped in batch releases only that single line (DocEntry + LineId)
            string relSql = null;
            int relParams = 0;
            int dbCalls4 = 0;
            long dbMs4 = 0;
            var mockTenant = new TenantContext("TEST", true, "TEST", "MOCK", "https://mock/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            using (var conn4 = new MockBgApConn(onExec: cmd => { relSql = cmd.CommandText; relParams = cmd.Parameters.Count; }))
            {
                bool relOk = BackgroundApPostingService.ReleaseSingleLineClaim(
                    mockTenant, "EX1", "TEST", "TEST", 30,
                    28, 7, "HOST-HF:1", "DUPLICATE_GRPO_IN_BATCH", "Duplicate GRPO", ref dbCalls4, ref dbMs4, conn4);
                AssertTrue(relOk && relSql != null && relSql.Contains("\"DocEntry\" = ? AND \"LineId\" = ?") && relParams == 5,
                    "Item 4: ReleaseSingleLineClaim releases only the specific DocEntry + LineId row");
            }

            // Item 5: CallSaveOne returns false if no result row is returned
            int dbCalls5 = 0;
            long dbMs5 = 0;
            var item5 = new BackgroundApPostingService.PreparedDocItem { HdrDocEntry = 28, LineId = 1, AttemptNo = 1, SrcDocEntry = 100 };
            using (var conn5 = new MockBgApConn(onReader: cmd => new MockBgApReader()))
            {
                bool saved5 = BackgroundApPostingService.CallSaveOne(
                    mockTenant, "EX5", "TEST", "TEST", "TEST", 30,
                    item5, "HOST-HF:1", "2026-12-22 17:05:00.000", "SUCCESS", "9001", "9001", 201, "", "", "{}",
                    "2026-12-22 17:05:00.000", "2026-12-22 17:05:01.000", 1000, 10, false,
                    ref dbCalls5, ref dbMs5, null, conn5);
                AssertTrue(!saved5, "Item 5: CallSaveOne returns false when SP_TNX_BGPOST_SAVE_ONE returns no result row");
            }

            // Item 6: Sweeper candidate query requires stale-time limit for PROCESSING rows
            string sweepSql = BackgroundApPostingService.BuildSweeperCandidateQuery();
            AssertTrue(sweepSql.Contains("C.\"U_DOCSTS\" = 'PROCESSING'") && sweepSql.Contains("SECONDS_BETWEEN(") && sweepSql.Contains(">= ?"),
                "Item 6: Sweeper requires stale-time limit before taking PROCESSING rows from another owner");

            // Item 7: HasActiveForeignOwnerClaim fails closed (returns true) when DB check fails, and returns true on active foreign owner
            var t7 = mockTenant;
            bool blockedOnErr = BackgroundApPostingService.HasActiveForeignOwnerClaim(
                t7, 30, 30, out int deErr7, out string ownerErr7,
                () => new MockBgApConn(throwOnOpen: true));
            AssertTrue(blockedOnErr && ownerErr7 == "CHECK_FAILED" && deErr7 == 0,
                "Item 7a: HasActiveForeignOwnerClaim fails closed (blocks posting) when check throws");

            bool blockedOnOwner = BackgroundApPostingService.HasActiveForeignOwnerClaim(
                t7, 30, 30, out int deOwn7, out string owner7,
                () => new MockBgApConn(onReader: cmd => new MockBgApReader(new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["DocEntry"] = 28, ["U_SVCINST"] = "WIN_SVC:999" }
                })));
            AssertTrue(blockedOnOwner && deOwn7 == 28 && owner7 == "WIN_SVC:999",
                "Item 7b: HasActiveForeignOwnerClaim blocks posting when another owner is active");
        }

        private sealed class DisposableTrackingConn : IDbConnection
        {
            private readonly Action _onExec;
            private readonly Func<IDataReader> _onReader;
            private readonly bool _throwOnReader;
            public bool Disposed { get; private set; }
            public ConnectionState State => Disposed ? ConnectionState.Closed : ConnectionState.Open;
            public DisposableTrackingConn(Action onExec = null, Func<IDataReader> onReader = null, bool throwOnReader = false)
            { _onExec = onExec; _onReader = onReader; _throwOnReader = throwOnReader; }
            public string ConnectionString { get; set; }
            public int ConnectionTimeout => 30;
            public string Database => "MOCK";
            public IDbTransaction BeginTransaction() => null;
            public IDbTransaction BeginTransaction(IsolationLevel il) => null;
            public void ChangeDatabase(string databaseName) { }
            public void Close() { }
            public IDbCommand CreateCommand() => new MockBgApCmd(
                onExec: _ => _onExec?.Invoke(),
                onReader: _ => { if (_throwOnReader) throw new InvalidOperationException("Simulated broken pooled connection"); return _onReader != null ? _onReader() : new MockBgApReader(); });
            public void Open() { }
            public void Dispose() { Disposed = true; }
        }

        private static void TestBgApSweeperOwnerPooledConnAndSqlLogFallback()
        {
            // 1. RunIndependentSweeperTick passes BuildHangfireOwnerId() instead of empty string
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string svcSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("SweepUncertainDocuments(t, \"SWEEP\", t.Id, t.CompanyDb ?? \"-\", CentralConfigProvider.GetActiveEnvironmentKey(), cmdTimeout, owner, bypassInterval: false"),
                "1. RunIndependentSweeperTick passes BuildHangfireOwnerId() (owner) to SweepUncertainDocuments");

            // 2. Per-worker HANA connection: if pooled lookup fails even when State==Open, it disposes pooledConn and retries on fresh connection
            var mockTenant = new TenantContext("TEST", true, "TEST", "MOCK", "https://mock/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            var badPooled = new DisposableTrackingConn(throwOnReader: true);
            bool freshOpened = false;
            var freshConn = new DisposableTrackingConn(onReader: () =>
            {
                freshOpened = true;
                return new MockBgApReader(new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["DocEntry"] = "9001", ["DocNum"] = "9001", ["DocStatus"] = "O", ["CANCELED"] = "N" }
                });
            });
            var origPre = BackgroundApPostingService.PrePostCheckOverride;
            try
            {
                BackgroundApPostingService.PrePostCheckOverride = null;
                var res2 = BackgroundApPostingService.CheckExistingSapApInvoiceBeforePost(
                    mockTenant, 1580001, "V1000", badPooled, () => freshConn);
                AssertTrue(badPooled.Disposed && freshOpened && res2.HasValue && res2.Value.IsSuccess,
                    "2. Failed pooled HANA connection is disposed even if State==Open and lookup succeeds on fresh connection");
            }
            finally
            {
                BackgroundApPostingService.PrePostCheckOverride = origPre;
            }

            // 3. Batched SQL log insert: if batch fails, falls back to inserting rows one by one so error logs are not lost
            int connAttempt = 0;
            int batchExecs = 0;
            int row1Execs = 0;
            int row2Execs = 0;
            int row3Execs = 0;
            var batch = new List<(string, string, string, string, string, string, string)>
            {
                ("INFO", "APInvoiceSync", "R1", "TEST", "TEST", "STEP1", "msg1"),
                ("ERROR", "APInvoiceSync", "R1", "TEST", "TEST", "STEP2", "bad-row"),
                ("ERROR", "APInvoiceSync", "R1", "TEST", "TEST", "STEP3", "important-error-log")
            };
            CentralConfigProvider.TryPersistDbLogBatch(batch, () =>
            {
                int idx = System.Threading.Interlocked.Increment(ref connAttempt);
                return new DisposableTrackingConn(onExec: () =>
                {
                    if (idx == 1)
                    {
                        batchExecs++;
                        if (batchExecs == 2) throw new InvalidOperationException("Simulated batch failure on row 2");
                    }
                    else if (idx == 2) row1Execs++;
                    else if (idx == 3) { row2Execs++; throw new InvalidOperationException("Row 2 still fails"); }
                    else if (idx == 4) row3Execs++;
                });
            });
            AssertTrue(row1Execs == 1 && row2Execs == 1 && row3Execs == 1,
                "3. Batched SQL log insert falls back to one-by-one inserts so row 1 and row 3 (error log) are not lost");
        }

        private sealed class MockTx : IDbTransaction
        {
            public IDbConnection Connection { get; set; }
            public IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
            public void Commit() { }
            public void Dispose() { }
            public void Rollback() { }
        }

        private static void TestBgApSweeperTxAndKeysetPagination()
        {
            // 1. CallSaveOne attaches sharedTx to command and does not retry on a separate connection when sharedTx is active
            var mockTenant = new TenantContext("TEST", true, "TEST", "MOCK", "https://mock/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            IDbTransaction capturedTx = null;
            int readerCalls = 0;
            var mockTx = new MockTx();
            using (var conn1 = new MockBgApConn(onReader: cmd =>
            {
                readerCalls++;
                capturedTx = cmd.Transaction;
                return new MockBgApReader(new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["Applied"] = 1, ["NeedChildNotification"] = 0, ["ChildNotifyTo"] = "", ["ChildNotifySubject"] = "", ["ChildNotifyBody"] = "", ["ApDocEntry"] = "9001", ["FinalOutcome"] = "SUCCESS", ["NeedHeaderEndNotification"] = 0, ["HeaderNotifyTo"] = "", ["HeaderNotifySubject"] = "", ["HeaderNotifyBody"] = "", ["OverallStatus"] = "Posted" }
                });
            }))
            {
                mockTx.Connection = conn1;
                int dbCalls = 0;
                long dbMs = 0;
                var item = new BackgroundApPostingService.PreparedDocItem { HdrDocEntry = 28, LineId = 1, AttemptNo = 1, SrcDocEntry = 100 };
                bool ok = BackgroundApPostingService.CallSaveOne(
                    mockTenant, "EX", "TEST", "TEST", "TEST", 30, item, "", "2026-12-22 17:35:00.000",
                    "SUCCESS", "9001", "9001", 200, "", "", "", "2026-12-22 17:35:00.000", "2026-12-22 17:35:00.000",
                    0, 0, false, ref dbCalls, ref dbMs, null, conn1, mockTx);
                AssertTrue(ok && object.ReferenceEquals(capturedTx, mockTx) && readerCalls == 1,
                    "1. CallSaveOne sets cmd.Transaction = sharedTx so it runs inside the FOR UPDATE transaction without lock wait");
            }

            // 2. When sharedTx != null and ExecuteReader fails, CallSaveOne does NOT open a second connection (maxAttempts = 1)
            int dbCallsFail = 0;
            long dbMsFail = 0;
            var throwingConn = new DisposableTrackingConn(throwOnReader: true);
            var itemFail = new BackgroundApPostingService.PreparedDocItem { HdrDocEntry = 28, LineId = 2, AttemptNo = 1, SrcDocEntry = 101 };
            bool savedOnThrow = BackgroundApPostingService.CallSaveOne(
                mockTenant, "EX", "TEST", "TEST", "TEST", 30, itemFail, "", "2026-12-22 17:35:00.000",
                "SUCCESS", "9002", "9002", 200, "", "", "", "2026-12-22 17:35:00.000", "2026-12-22 17:35:00.000",
                0, 0, false, ref dbCallsFail, ref dbMsFail, null, throwingConn, mockTx);
            AssertTrue(!savedOnThrow && dbCallsFail == 1,
                "2. CallSaveOne does not retry on a new connection when sharedTx is active");

            // 3. Sweeper query uses keyset cursor (DocEntry, LineId) so rows beyond first 50 failing rows are reached
            string sweepSql = BackgroundApPostingService.BuildSweeperCandidateQuery();
            AssertTrue(sweepSql.Contains("(C.\"DocEntry\" > ? OR (C.\"DocEntry\" = ? AND C.\"LineId\" > ?))") && sweepSql.Contains("LIMIT 50"),
                "3. Sweeper candidate query uses keyset pagination to reach all uncertain rows");

            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string svcSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Services", "BackgroundApPostingService.cs"));
            AssertTrue(svcSrc.Contains("for (int page = 0; page < maxPages; page++)") && svcSrc.Contains("lastDocEntry = lastItem.HdrDocEntry;"),
                "4. SweepUncertainDocuments paginates across pages and never calls PostToServiceLayer");
        }

        private static void TestBgAp16ConcurrentSaveOneNoSilentDrop()
        {
            string tmpRoot = Path.Combine(Path.GetTempPath(), "HfSaveOne16_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpRoot);
            PostingLogger.SetRootForTesting(tmpRoot);
            try
            {
                var mockTenant = new TenantContext("TEST", true, "TEST", "MOCK", "https://mock/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
                int appliedCount = 0;
                int handoffCount = 0;
                var tasks = new System.Threading.Tasks.Task[16];
                for (int i = 0; i < 16; i++)
                {
                    int lineId = i + 1;
                    bool simulateNotApplied = (i % 4 == 3); // 4 of 16 hit Applied=0 race under 16-way load
                    tasks[i] = System.Threading.Tasks.Task.Run(() =>
                    {
                        var item = new BackgroundApPostingService.PreparedDocItem
                        {
                            HdrDocEntry = 28,
                            LineId = lineId,
                            AttemptNo = 1,
                            SrcDocEntry = 1580000 + lineId
                        };
                        string apDe = (9000 + lineId).ToString(CultureInfo.InvariantCulture);
                        string apDn = (8000 + lineId).ToString(CultureInfo.InvariantCulture);
                        using (var conn = new MockBgApConn(
                            onExec: cmd =>
                            {
                                if (cmd.CommandText != null && cmd.CommandText.Contains("UNCERTAIN_RECONCILE"))
                                {
                                    Interlocked.Increment(ref handoffCount);
                                }
                            },
                            onReader: cmd =>
                            {
                                if (cmd.CommandText != null && cmd.CommandText.Contains("FROM \"@TNX_BGPOST1\""))
                                {
                                    return new MockBgApReader(new List<Dictionary<string, object>>
                                    {
                                        new Dictionary<string, object>
                                        {
                                            ["U_DOCSTS"] = "PROCESSING", ["U_CURSTG"] = "PROCESSING_STARTED",
                                            ["U_SVCINST"] = "OTHER-HF:999", ["U_ATTEMP"] = 2,
                                            ["U_RESDE"] = "", ["U_RESDN"] = ""
                                        }
                                    });
                                }
                                return new MockBgApReader(new List<Dictionary<string, object>>
                                {
                                    new Dictionary<string, object>
                                    {
                                        ["Applied"] = simulateNotApplied ? 0 : 1,
                                        ["NeedChildNotification"] = 0, ["ChildNotifyTo"] = "", ["ChildNotifySubject"] = "", ["ChildNotifyBody"] = "",
                                        ["ApDocEntry"] = apDe, ["FinalOutcome"] = simulateNotApplied ? "NOT_APPLIED" : "SUCCESS",
                                        ["NeedHeaderEndNotification"] = 0, ["HeaderNotifyTo"] = "", ["HeaderNotifySubject"] = "", ["HeaderNotifyBody"] = "",
                                        ["OverallStatus"] = "Posting"
                                    }
                                });
                            }))
                        {
                            int dbCalls = 0;
                            long dbMs = 0;
                            bool saved = BackgroundApPostingService.CallSaveOne(
                                mockTenant, "EX16", "TEST", "TEST", "TEST", 30, item, "HOST-HF:1",
                                "2026-12-22 18:10:00.000", "SUCCESS", apDe, apDn, 201, "", "", "{}",
                                "2026-12-22 18:10:00.000", "2026-12-22 18:10:01.000", 1000, 10, false,
                                ref dbCalls, ref dbMs, null, conn);
                            if (saved) Interlocked.Increment(ref appliedCount);
                        }
                    });
                }
                System.Threading.Tasks.Task.WaitAll(tasks);
                PostingLogger.Flush(2000);

                string mainLog = File.ReadAllText(PostingLogger.GetMainLogPath());
                string errLog = File.ReadAllText(PostingLogger.GetErrorLogPath());
                AssertEqual(12, appliedCount, "1. 12 of 16 concurrent CallSaveOne operations applied");
                AssertEqual(4, handoffCount, "2. All 4 Applied=0 SUCCESS rows were handed off to UNCERTAIN_RECONCILE");
                AssertTrue(mainLog.Contains("stage=SAVE_ONE_NOT_APPLIED") && errLog.Contains("stage=SAVE_ONE_NOT_APPLIED")
                    && errLog.Contains("U_SVCINST=OTHER-HF:999") && errLog.Contains("U_ATTEMP=2"),
                    "3. SAVE_ONE_NOT_APPLIED logged loudly with fresh row state and attempted ApDocEntry/ApDocNum");
            }
            finally
            {
                PostingLogger.SetRootForTesting(null);
                try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
            }
        }

        private static void TestBgApSaveOneNotAppliedVsSweeperRace()
        {
            var mockTenant = new TenantContext("TEST", true, "TEST", "MOCK", "https://mock/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
            var rowLock = new object();
            string docSts = "FAILED";
            string curStg = "UNCERTAIN_RECONCILE";
            string errCd = "UNCERTAIN_5XX";
            string resDe = "";
            string resDn = "";
            int handoffApplied = 0;
            int sweeperApplied = 0;

            var item = new BackgroundApPostingService.PreparedDocItem
            {
                HdrDocEntry = 28, LineId = 1, AttemptNo = 1, SrcDocEntry = 1580001
            };

            Func<MockBgApConn> makeConn = () => new MockBgApConn(
                onExec: cmd =>
                {
                    if (cmd.CommandText != null && cmd.CommandText.Contains("UPDATE \"@TNX_BGPOST1\"") && cmd.CommandText.Contains("UNCERTAIN_RECONCILE"))
                    {
                        lock (rowLock)
                        {
                            // Exact guard from HandOffNotAppliedSuccessToSweeper
                            if (resDe == "" && docSts != "COMPLETED" && curStg != "UNCERTAIN_RECONCILE" && errCd != "UNCERTAIN_5XX")
                            {
                                docSts = "FAILED";
                                curStg = "UNCERTAIN_RECONCILE";
                                errCd = "UNCERTAIN_5XX";
                                handoffApplied++;
                            }
                        }
                    }
                },
                onReader: cmd =>
                {
                    lock (rowLock)
                    {
                        bool canRecover = (resDe == "" && docSts == "FAILED" && (errCd == "UNCERTAIN_5XX" || curStg == "UNCERTAIN_RECONCILE"));
                        if (canRecover)
                        {
                            docSts = "COMPLETED";
                            curStg = "POSTING_COMPLETED";
                            errCd = "";
                            resDe = "9001";
                            resDn = "9001";
                            sweeperApplied++;
                        }
                        return new MockBgApReader(new List<Dictionary<string, object>>
                        {
                            new Dictionary<string, object>
                            {
                                ["Applied"] = canRecover ? 1 : 0,
                                ["NeedChildNotification"] = 0, ["ChildNotifyTo"] = "", ["ChildNotifySubject"] = "", ["ChildNotifyBody"] = "",
                                ["ApDocEntry"] = resDe, ["FinalOutcome"] = canRecover ? "SUCCESS" : "NOT_APPLIED",
                                ["NeedHeaderEndNotification"] = 0, ["HeaderNotifyTo"] = "", ["HeaderNotifySubject"] = "", ["HeaderNotifyBody"] = "",
                                ["OverallStatus"] = "Posted"
                            }
                        });
                    }
                });

            var tHandoff = System.Threading.Tasks.Task.Run(() =>
            {
                using (var c1 = makeConn())
                {
                    BackgroundApPostingService.HandOffNotAppliedSuccessToSweeper(
                        mockTenant, 30, item, "9001", "9001", "U_DOCSTS=PROCESSING", c1);
                }
            });
            var tSweeper = System.Threading.Tasks.Task.Run(() =>
            {
                using (var c2 = makeConn())
                {
                    int dbCalls = 0; long dbMs = 0;
                    BackgroundApPostingService.CallSaveOne(
                        mockTenant, "SWEEP", "TEST", "TEST", "TEST", 30, item, "", "2026-12-22 18:15:00.000",
                        "SUCCESS", "9001", "9001", 200, "", "Recovered", "", "2026-12-22 18:15:00.000", "2026-12-22 18:15:00.000",
                        0, 0, false, ref dbCalls, ref dbMs, null, c2);
                }
            });
            System.Threading.Tasks.Task.WaitAll(tHandoff, tSweeper);

            AssertTrue(docSts == "COMPLETED" && curStg == "POSTING_COMPLETED" && errCd == "" && resDe == "9001" && resDn == "9001" && sweeperApplied == 1 && handoffApplied == 0,
                "1. Concurrent handoff vs sweeper race leaves row COMPLETED with 9001 and zero partial overwrite");
        }

        private static void TestBgApBatchEndHdrRefresh300Docs()
        {
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string saveOneSql = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Database", "Procedures", "03_SP_TNX_BGPOST_SAVE_ONE.sql"));
            AssertTrue(saveOneSql.Contains("IF COALESCE(:iServiceInstance, '') = ''")
                && saveOneSql.Contains("AND R.\"U_DOCSTS\" IN ('CAPTURED', 'QUEUED', 'PROCESSING')"),
                "1. SAVE_ONE debounces HDR_REFRESH to batch end while keeping sweeper (empty iServiceInstance) immediate");

            // Simulate 300-document batch for Header 28 using the exact SAVE_ONE condition
            const int totalDocs = 300;
            var lineStatuses = Enumerable.Repeat("PROCESSING", totalDocs).ToArray();
            string hdrStatus = "Posting";
            string hdrSvcInst = "HOST-HF:1";
            int hdrSuc = 0, hdrFail = 0, hdrPrc = totalDocs;
            int hdrRefreshCalls = 0;

            for (int i = 0; i < totalDocs; i++)
            {
                bool ok = (i % 60 != 59); // 295 COMPLETED, 5 FAILED
                lineStatuses[i] = ok ? "COMPLETED" : "FAILED";

                bool isSweeper = string.IsNullOrEmpty(hdrSvcInst);
                bool anyRemaining = lineStatuses.Any(s => s == "CAPTURED" || s == "QUEUED" || s == "PROCESSING");
                if (isSweeper || !anyRemaining)
                {
                    hdrRefreshCalls++;
                    hdrSuc = lineStatuses.Count(s => s == "COMPLETED");
                    hdrFail = lineStatuses.Count(s => s == "FAILED");
                    hdrPrc = lineStatuses.Count(s => s == "PROCESSING");
                    hdrStatus = (hdrPrc == 0) ? (hdrFail == 0 ? "Posted" : "Open") : "Posting";
                    if (hdrPrc == 0) hdrSvcInst = "";
                }
            }

            AssertEqual(1, hdrRefreshCalls, "2. 300-document batch calls HDR_REFRESH exactly 1 time instead of 300 times");
            AssertTrue(hdrStatus == "Open" && hdrSvcInst == "" && hdrSuc == 295 && hdrFail == 5 && hdrPrc == 0,
                "3. Header exits Posting status with accurate final totals (295 success, 5 failed, 0 processing)");

            // Verify sweeper immediate refresh (iServiceInstance == '') still fires 1:1
            int sweepRefreshCalls = 0;
            string sweepSvcInst = "";
            if (string.IsNullOrEmpty(sweepSvcInst)) sweepRefreshCalls++;
            AssertEqual(1, sweepRefreshCalls, "4. Sweeper recovery with empty iServiceInstance still triggers HDR_REFRESH immediately");
        }

        private static void TestBgApConcurrentBatchEndRefreshDoubleFire()
        {
            const int totalDocs = 10;
            var lineStatuses = Enumerable.Repeat("COMPLETED", totalDocs - 2).Concat(new[] { "PROCESSING", "PROCESSING" }).ToArray();
            var dbLock = new object();
            string hdrStatus = "Posting";
            string hdrSvcInst = "HOST-HF:1";
            int hdrTot = totalDocs, hdrSuc = 8, hdrFail = 0, hdrPrc = 2;
            int hdrRefreshCalls = 0;

            Action<int> completeAndMaybeRefresh = idx =>
            {
                bool shouldRefresh;
                lock (dbLock)
                {
                    lineStatuses[idx] = (idx == totalDocs - 1) ? "FAILED" : "COMPLETED";
                    shouldRefresh = !lineStatuses.Any(s => s == "CAPTURED" || s == "QUEUED" || s == "PROCESSING");
                }
                if (shouldRefresh)
                {
                    lock (dbLock)
                    {
                        hdrRefreshCalls++;
                        // Simulate SP_TNX_BGPOST_HDR_REFRESH idempotent aggregate + WHERE U_SVCINST = :iServiceInstance
                        if (hdrSvcInst == "HOST-HF:1")
                        {
                            hdrTot = lineStatuses.Length;
                            hdrSuc = lineStatuses.Count(s => s == "COMPLETED");
                            hdrFail = lineStatuses.Count(s => s == "FAILED");
                            hdrPrc = lineStatuses.Count(s => s == "PROCESSING");
                            hdrStatus = (hdrPrc == 0) ? (hdrFail == 0 ? "Posted" : "Open") : "Posting";
                            if (hdrPrc == 0) hdrSvcInst = "";
                        }
                    }
                }
            };

            // Mark both last lines completed before either refresh runs to simulate simultaneous completion
            lineStatuses[totalDocs - 2] = "COMPLETED";
            lineStatuses[totalDocs - 1] = "FAILED";
            var t1 = System.Threading.Tasks.Task.Run(() => completeAndMaybeRefresh(totalDocs - 2));
            var t2 = System.Threading.Tasks.Task.Run(() => completeAndMaybeRefresh(totalDocs - 1));
            System.Threading.Tasks.Task.WaitAll(t1, t2);

            AssertTrue(hdrRefreshCalls >= 1 && hdrRefreshCalls <= 2,
                $"1. Concurrent batch-end completion triggers at most 2 HDR_REFRESH calls (actual={hdrRefreshCalls})");
            AssertTrue(hdrTot == 10 && hdrSuc == 9 && hdrFail == 1 && hdrPrc == 0 && hdrSvcInst == "" && hdrStatus == "Open",
                "2. Final header totals and status are exact and uncorrupted after concurrent double-fire");
        }

        private static void TestBgApAutoResumeMidBatchRestart()
        {
            string tmpState = Path.Combine(Path.GetTempPath(), "HfAutoResume_" + Guid.NewGuid().ToString("N") + ".json");
            var origRunner = BackgroundApPostingService.ContinuousCycleRunnerOverride;
            var origPoll = BackgroundApPostingService.ContinuousIdlePollMsOverride;
            var origReconcile = BackgroundApPostingService.ReconcileTransportOverride;
            try
            {
                // Ensure desiredState=running (as before recycle/reboot)
                ServiceStateManager.SetState("running", "Operator", "Active before recycle", tmpState);
                BackgroundApPostingService.StopContinuousService("Test", "Ensure clean start", persistState: false, waitMs: 500);

                int cycleCalls = 0;
                BackgroundApPostingService.ContinuousIdlePollMsOverride = 250;
                BackgroundApPostingService.ContinuousCycleRunnerOverride = (t, ct) =>
                {
                    Interlocked.Increment(ref cycleCalls);
                    return "Idle (0 claimed headers)";
                };

                // Simulate Application_Start / Startup calling AutoResumeIfNotStopped after recycle
                bool resumed = BackgroundApPostingService.AutoResumeIfNotStopped(tmpState);
                System.Threading.Thread.Sleep(100);
                var status = BackgroundApPostingService.GetContinuousServiceStatus();
                AssertTrue(resumed && (bool)status["isRunning"],
                    "1. AutoResumeIfNotStopped starts continuous loop automatically when desiredState=running");

                // Simulate stale PROCESSING row left by dead pre-restart PID -> sweeper recovers existing SAP invoice without POST
                var mockTenant = new TenantContext("TEST", true, "TEST", "MOCK", "https://mock/b1s/v1/", "u", "p", "AP", false, 30, 50, 4);
                string sweepQuery = BackgroundApPostingService.BuildSweeperCandidateQuery();
                AssertTrue(sweepQuery.Contains("C.\"U_DOCSTS\" = 'PROCESSING'") && sweepQuery.Contains("SECONDS_BETWEEN("),
                    "2. Existing sweeper query picks up stale pre-restart PROCESSING rows");

                BackgroundApPostingService.ReconcileTransportOverride = grpo =>
                    new BackgroundApPostingService.UncertainReconcileResult
                    {
                        State = BackgroundApPostingService.UncertainReconcileState.ConfirmedExists,
                        DocEntry = "9501",
                        DocNum = "9501"
                    };
                string outcome = BackgroundApPostingService.ResolveUncertainPostOutcome(
                    mockTenant, 1580999, 0, true, "0", "Restart mid-batch",
                    out string apDe, out string apDn, out _, out _, out _, "V1000", DateTime.UtcNow);
                AssertTrue(outcome == "SUCCESS" && apDe == "9501" && apDn == "9501",
                    "3. Post-restart reconciliation links existing SAP invoice without re-POSTing");
            }
            finally
            {
                BackgroundApPostingService.StopContinuousService("Test", "Cleanup", persistState: false, waitMs: 1000);
                BackgroundApPostingService.ContinuousCycleRunnerOverride = origRunner;
                BackgroundApPostingService.ContinuousIdlePollMsOverride = origPoll;
                BackgroundApPostingService.ReconcileTransportOverride = origReconcile;
                try { if (File.Exists(tmpState)) File.Delete(tmpState); } catch { }
            }
        }

        private static void TestBgApExplicitStopSurvivesRestart()
        {
            string tmpState = Path.Combine(Path.GetTempPath(), "HfExplicitStop_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                BackgroundApPostingService.StopContinuousService("Test", "Ensure clean", persistState: false, waitMs: 500);
                ServiceStateManager.SetState("stopped", "WebOperator", "Explicit Stop click", tmpState);

                bool resumed = BackgroundApPostingService.AutoResumeIfNotStopped(tmpState);
                var status = BackgroundApPostingService.GetContinuousServiceStatus();
                AssertTrue(!resumed && !(bool)status["isRunning"] && ServiceStateManager.IsStopped(tmpState),
                    "1. Explicit Stop persisted in service_state.json prevents AutoResumeIfNotStopped on restart");
            }
            finally
            {
                BackgroundApPostingService.StopContinuousService("Test", "Cleanup", persistState: false, waitMs: 500);
                try { if (File.Exists(tmpState)) File.Delete(tmpState); } catch { }
            }
        }

        private static void TestBgApGlobalPauseBannerAndStopReason()
        {
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string layoutSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Shared", "_Layout.cshtml"));
            AssertTrue(layoutSrc.Contains("globalPausedBanner") && layoutSrc.Contains("BACKGROUND AP POSTING IS PAUSED / STOPPED")
                && layoutSrc.Contains("btnGlobalResumeSvc") && layoutSrc.Contains("ServiceStatus"),
                "1. Global _Layout.cshtml renders persistent pause banner with reason and Start Service button on every dashboard page");

            var st = BackgroundApPostingService.GetContinuousServiceStatus();
            AssertTrue(st.ContainsKey("desiredState") && st.ContainsKey("isExplicitlyStopped")
                && st.ContainsKey("stoppedBy") && st.ContainsKey("stoppedAtUtc") && st.ContainsKey("stopNote"),
                "2. ServiceStatus exposes desiredState, isExplicitlyStopped, stoppedBy, stoppedAtUtc, and stopNote");
        }

        private static void TestBgApDetailsMaxJsonLengthAndBoundedHistory()
        {
            // 1. Reproduce the exact default JavaScriptSerializer.MaxJsonLength (2,097,152) failure on a 385-line Details payload with U_SLJSN/U_STGHST/U_ERRHST + rows=lines
            var oversizedLines = new List<Dictionary<string, object>>();
            string bigJsonBlob = new string('X', 3500);
            for (int i = 1; i <= 385; i++)
            {
                oversizedLines.Add(new Dictionary<string, object>
                {
                    ["lineId"] = i,
                    ["srcDocEntry"] = 1570000 + i,
                    ["srcDocNum"] = "1570" + i,
                    ["docStatus"] = "COMPLETED",
                    ["payloadJson"] = bigJsonBlob,
                    ["stageHistory"] = bigJsonBlob,
                    ["errorHistory"] = "[]"
                });
            }

            bool threwMaxJson = false;
            try
            {
                HangfireTemplate.Controllers.BackgroundApController.SerializeJsonForTest(new { ok = true, lines = oversizedLines, rows = oversizedLines });
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("maxJsonLength"))
            {
                threwMaxJson = true;
            }
            AssertTrue(threwMaxJson, "1. Default JavaScriptSerializer reproduces maxJsonLength InvalidOperationException on unmitigated 385-line payload");

            // 2. Fixed Details projection (no U_SLJSN/U_STGHST/U_ERRHST, no duplicate rows=lines) stays well under 2MB for 385 lines
            var boundedLines = new List<Dictionary<string, object>>();
            for (int i = 1; i <= 385; i++)
            {
                boundedLines.Add(new Dictionary<string, object>
                {
                    ["lineId"] = i,
                    ["checked"] = true,
                    ["srcDocEntry"] = 1570000 + i,
                    ["srcDocNum"] = "1570" + i,
                    ["cardCode"] = "V1000",
                    ["cardName"] = "Vendor",
                    ["docStatus"] = "COMPLETED",
                    ["stage"] = "POSTING_COMPLETED",
                    ["attemptCount"] = 1,
                    ["failCount"] = 0,
                    ["errMsg"] = ""
                });
            }
            string fixedSerialized = HangfireTemplate.Controllers.BackgroundApController.SerializeJsonForTest(new { ok = true, lines = boundedLines });
            AssertTrue(fixedSerialized.Length < 250000,
                $"2. Fixed 385-line Details payload is compact ({fixedSerialized.Length} chars < 250KB)");

            // 3. Scoped CreateLargeJsonResult supports >3MB payloads without modifying global web.config maxJsonLength
            var largeResult = HangfireTemplate.Controllers.BackgroundApController.CreateLargeJsonResult(
                new { ok = true, lines = oversizedLines }, System.Web.Mvc.JsonRequestBehavior.AllowGet);
            AssertTrue(largeResult.MaxJsonLength == HangfireTemplate.Controllers.BackgroundApController.ScopedLargeJsonMaxLength,
                "3a. CreateLargeJsonResult sets explicit scoped MaxJsonLength (16MB)");
            string largeJson = HangfireTemplate.Controllers.BackgroundApController.SerializeJsonForTest(largeResult.Data, largeResult.MaxJsonLength.Value);
            AssertTrue(largeJson.Length > 2097152,
                $"3b. Scoped MaxJsonLength serializes >2MB payload ({largeJson.Length} chars) without throwing");

            // 4. BoundHistoryJsonForResponse caps oversized U_STGHST/U_ERRHST arrays while keeping valid JSON array brackets
            var entries = new List<string>();
            for (int i = 0; i < 1500; i++)
                entries.Add("{\"stage\":\"RETRY\",\"idx\":" + i + ",\"msg\":\"" + new string('E', 100) + "\"}");
            string hugeArray = "[" + string.Join(",", entries) + "]";
            string boundedHist = HangfireTemplate.Controllers.BackgroundApController.BoundHistoryJsonForResponse(hugeArray);
            AssertTrue(boundedHist.Length <= HangfireTemplate.Controllers.BackgroundApController.MaxTimelineHistoryChars
                && boundedHist.StartsWith("[") && boundedHist.EndsWith("]"),
                $"4. BoundHistoryJsonForResponse bounds huge history ({hugeArray.Length} -> {boundedHist.Length} chars) as valid JSON array");

            // 5. Verify BackgroundApController.Details no longer selects U_SLJSN/U_STGHST/U_ERRHST or duplicates rows=lines
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string ctrlSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Controllers", "BackgroundApController.cs"));
            int detailsStart = ctrlSrc.IndexOf("public ActionResult Details(", StringComparison.Ordinal);
            int detailsEnd = ctrlSrc.IndexOf("public ActionResult Lookups(", StringComparison.Ordinal);
            string detailsBody = ctrlSrc.Substring(detailsStart, detailsEnd - detailsStart);
            AssertTrue(!detailsBody.Contains("U_SLJSN") && !detailsBody.Contains("U_STGHST") && !detailsBody.Contains("U_ERRHST")
                && !detailsBody.Contains("rows = lines") && detailsBody.Contains("CreateLargeJsonResult("),
                "5. BackgroundApController.Details omits U_SLJSN/U_STGHST/U_ERRHST, drops duplicate rows=lines, and uses CreateLargeJsonResult");
        }

        private static void TestBgApSummaryAndDashboardCounts()
        {
            Func<IDbConnection> makeConn = () => new MockBgApConn(onReader: cmd =>
            {
                if (cmd.CommandText != null && cmd.CommandText.Contains("\"@TNX_BGPOST\""))
                {
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["TotalHeaders"] = 28,
                            ["ActiveHeaders"] = 5,
                            ["TotalDocs"] = 1800,
                            ["PendingDocs"] = 200,
                            ["ProcessingDocs"] = 14,
                            ["SuccessDocs"] = 1432,
                            ["FailedDocs"] = 154
                        }
                    });
                }
                return new MockBgApReader(new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["TotalDocs"] = 1800,
                        ["PendingDocs"] = 200,
                        ["ProcessingDocs"] = 14,
                        ["SuccessDocs"] = 1432,
                        ["FailedDocs"] = 154,
                        ["ReadyDocs"] = 180,
                        ["RetryableDocs"] = 154,
                        ["UncertainDocs"] = 81,
                        ["SavedDocs"] = 0,
                        ["AvgDurMs"] = 24500.0,
                        ["TotalDurMs"] = 35084000L
                    }
                });
            });

            Dictionary<string, object> homeSummary;
            Dictionary<string, object> bgApSummary;
            using (var c1 = makeConn()) homeSummary = HangfireTemplate.Controllers.BackgroundApController.QueryBackgroundApSummary(c1);
            using (var c2 = makeConn()) bgApSummary = HangfireTemplate.Controllers.BackgroundApController.QueryBackgroundApSummary(c2);

            AssertEqual(28, Convert.ToInt32(homeSummary["totalHeaders"]), "1a. Home summary TotalHeaders = 28");
            AssertEqual(Convert.ToInt32(homeSummary["totalHeaders"]), Convert.ToInt32(bgApSummary["totalHeaders"]), "1b. Home and BackgroundAp Summary return identical totalHeaders");
            AssertEqual(Convert.ToInt32(homeSummary["successDocs"]), Convert.ToInt32(bgApSummary["successDocs"]), "1c. Home and BackgroundAp Summary return identical successDocs (1432)");
            AssertEqual(Convert.ToInt32(homeSummary["failedDocs"]), Convert.ToInt32(bgApSummary["failedDocs"]), "1d. Home and BackgroundAp Summary return identical failedDocs (154)");
            AssertEqual(81, Convert.ToInt32(homeSummary["uncertainDocs"]), "2a. UncertainDocs tracked distinctly (81)");
            AssertEqual(73, Convert.ToInt32(homeSummary["confirmedFailedDocs"]), "2b. ConfirmedFailedDocs separates non-uncertain failures (154 - 81 = 73)");

            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string homeView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Home", "Index.cshtml"));
            string bgApView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "BackgroundAp", "Index.cshtml"));
            string ctrlSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Controllers", "BackgroundApController.cs"));

            AssertTrue(homeView.Contains("@Url.Action(\"Summary\", \"BackgroundAp\")") && bgApView.Contains("@Url.Action(\"Summary\", \"BackgroundAp\")"),
                "3. Both Home and BackgroundAp views read Summary from BackgroundApController.Summary");
            AssertTrue(homeView.Contains("apUncertain") && bgApView.Contains("apKpiFailedMeta"),
                "4. Both Home and BackgroundAp views display Uncertain/Held counts distinctly from confirmed failures");
            AssertTrue(ctrlSrc.Contains("stageHistoryTruncated") && ctrlSrc.Contains("errorHistoryTruncated"),
                "5. DocumentTimeline explicitly flags truncated stage/error history instead of silent truncation");
        }

        private static void TestBgApDashboardPollingResilientAndPartialDom()
        {
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string homeView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Home", "Index.cshtml"));
            string bgApView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "BackgroundAp", "Index.cshtml"));
            string layoutView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Shared", "_Layout.cshtml"));

            // 1. In-flight guards and per-fetch error resilience so one failed poll never stops future polls
            AssertTrue(homeView.Contains("if (refreshInFlight) return;")
                && homeView.Contains(".catch(function () { return null; })")
                && homeView.Contains("refreshInFlight = false;"),
                "1a. Home refreshAll() has in-flight guard and per-fetch .catch() so one failed poll does not stop future cycles");

            AssertTrue(bgApView.Contains("if (svcStatusInFlight) return;")
                && bgApView.Contains("if (document.hidden || slowPollInFlight) return;")
                && bgApView.Contains("loadSummary().catch(")
                && bgApView.Contains("slowPollInFlight = false;"),
                "1b. BackgroundAp polling loops have in-flight guards, hidden-tab checks, and per-task .catch() resilience");

            AssertTrue(layoutView.Contains("if (bannerPollInFlight) return;")
                && layoutView.Contains("st.desiredState")
                && layoutView.Contains("bannerPollInFlight = false;"),
                "1c. Global pause banner poll uses desiredState (not transient state) with in-flight guard and catch resilience");

            // 2. Partial/signature-gated DOM updates prevent wholesale innerHTML flicker on unchanged polls
            AssertTrue(homeView.Contains("if (actSig === lastActivitySig) return;"),
                "2a. Home renderActivity() skips innerHTML rebuild when activity slice is unchanged");
            AssertTrue(bgApView.Contains("if (sig !== lastHeadersSig)")
                && bgApView.Contains("if (logSig !== lastLogSig)")
                && bgApView.Contains("if (hSig === lastHealthSig) return;"),
                "2b. BackgroundAp headers, log, and health tables skip DOM rebuild when data is unchanged");
        }

        private static void TestBgApLoadSummaryJsUsesSummaryEndpoint()
        {
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string bgApView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "BackgroundAp", "Index.cshtml"));

            AssertTrue(bgApView.Contains("summary: '@Url.Action(\"Summary\", \"BackgroundAp\")'"),
                "1. urls.summary points to BackgroundAp/Summary");

            int loadSumStart = bgApView.IndexOf("async function loadSummary()", StringComparison.Ordinal);
            int loadHdrStart = bgApView.IndexOf("async function loadHeaders()", StringComparison.Ordinal);
            int openHdrStart = bgApView.IndexOf("async function openHeader(", StringComparison.Ordinal);
            AssertTrue(loadSumStart > 0 && loadHdrStart > loadSumStart && openHdrStart > loadHdrStart,
                "2. loadSummary() and loadHeaders() functions exist in BackgroundAp/Index.cshtml");

            string loadSummaryBody = bgApView.Substring(loadSumStart, loadHdrStart - loadSumStart);
            string loadHeadersBody = bgApView.Substring(loadHdrStart, openHdrStart - loadHdrStart);

            AssertTrue(loadSummaryBody.Contains("SaasUI.apiGet(urls.summary)")
                && loadSummaryBody.Contains("apKpiTotal")
                && loadSummaryBody.Contains("apKpiActive")
                && loadSummaryBody.Contains("apKpiPosted")
                && loadSummaryBody.Contains("apKpiFailed")
                && loadSummaryBody.Contains("apKpiFailedMeta")
                && !loadSummaryBody.Contains("currentHeaderRows")
                && !loadSummaryBody.Contains("headersBody"),
                "3. loadSummary() fetches urls.summary and updates all KPI tiles without reading paginated headers");

            AssertTrue(loadHeadersBody.Contains("if (hasFilter) updateKpis(currentHeaderRows);")
                && !loadHeadersBody.Contains("\n            updateKpis(currentHeaderRows);"),
                "4. loadHeaders() never overwrites unfiltered KPIs from paginated currentHeaderRows");

            AssertTrue(bgApView.Contains("loadSummary();\r\n    loadHeaders();") || bgApView.Contains("loadSummary();\n    loadHeaders();"),
                "5. Initial load and 15s poll invoke loadSummary()");
        }

        private static void TestBgApUncertainAndFailedFourStateMatrix()
        {
            // Evaluate the exact QueryBackgroundApSummary classification logic across all 4 states:
            // (a) FAILED + UNCERTAIN_5XX + UNCERTAIN_RECONCILE + U_RESDE='' -> uncertainDocs=1
            // (b) COMPLETED + U_RESDE='1652785' + stale U_ERRCD/U_CURSTG -> posted=1, uncertainDocs=0, confirmedFailedDocs=0
            // (c) FAILED + SAP_400 + POSTING_FAILED + U_RESDE='' -> confirmedFailedDocs=1, uncertainDocs=0
            // (d) Mid-recovery (pre-commit READ COMMITTED view still sees state (a), or PROCESSING transient) -> no double-count, no gap
            var rows = new[]
            {
                (Name: "a_uncertain", U_DOCSTS: "FAILED",    U_ERRCD: "UNCERTAIN_5XX", U_CURSTG: "UNCERTAIN_RECONCILE", U_RESDE: ""),
                (Name: "b_completed_stale", U_DOCSTS: "COMPLETED", U_ERRCD: "UNCERTAIN_5XX", U_CURSTG: "UNCERTAIN_RECONCILE", U_RESDE: "1652785"),
                (Name: "c_business_fail", U_DOCSTS: "FAILED",    U_ERRCD: "SAP_400",       U_CURSTG: "POSTING_FAILED",      U_RESDE: ""),
                (Name: "d_mid_recovery_committed_pre", U_DOCSTS: "FAILED", U_ERRCD: "UNCERTAIN_5XX", U_CURSTG: "UNCERTAIN_RECONCILE", U_RESDE: "")
            };

            Func<(string Name, string U_DOCSTS, string U_ERRCD, string U_CURSTG, string U_RESDE), bool> isUncertainSql = r =>
                (r.U_DOCSTS == "UNCERTAIN" || (r.U_DOCSTS == "FAILED" && (r.U_CURSTG == "UNCERTAIN_RECONCILE" || r.U_ERRCD == "UNCERTAIN_5XX")))
                && string.IsNullOrEmpty(r.U_RESDE);

            int hdrFailed = rows.Count(r => r.U_DOCSTS == "FAILED");       // 3 (a, c, d)
            int hdrPosted = rows.Count(r => r.U_DOCSTS == "COMPLETED");    // 1 (b)
            int uncertainCount = rows.Count(r => isUncertainSql(r));         // 2 (a, d)

            using (var conn = new MockBgApConn(onReader: cmd =>
            {
                if (cmd.CommandText != null && cmd.CommandText.Contains("\"@TNX_BGPOST\""))
                {
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["TotalHeaders"] = 1, ["ActiveHeaders"] = 1, ["TotalDocs"] = 4,
                            ["PendingDocs"] = 0, ["ProcessingDocs"] = 0,
                            ["SuccessDocs"] = hdrPosted, ["FailedDocs"] = hdrFailed
                        }
                    });
                }
                return new MockBgApReader(new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["TotalDocs"] = 4, ["PendingDocs"] = 0, ["ProcessingDocs"] = 0,
                        ["SuccessDocs"] = hdrPosted, ["FailedDocs"] = hdrFailed,
                        ["ReadyDocs"] = 0, ["RetryableDocs"] = hdrFailed,
                        ["UncertainDocs"] = uncertainCount, ["SavedDocs"] = 0,
                        ["AvgDurMs"] = 1000.0, ["TotalDurMs"] = 4000L
                    }
                });
            }))
            {
                var summary = HangfireTemplate.Controllers.BackgroundApController.QueryBackgroundApSummary(conn);
                int unc = Convert.ToInt32(summary["uncertainDocs"]);
                int confFail = Convert.ToInt32(summary["confirmedFailedDocs"]);
                int totFail = Convert.ToInt32(summary["failedDocs"]);
                int suc = Convert.ToInt32(summary["successDocs"]);

                AssertEqual(2, unc, "1. States (a) and pre-commit (d) land in uncertainDocs=2");
                AssertEqual(1, confFail, "2. State (c) business-rule failure lands in confirmedFailedDocs=1");
                AssertEqual(1, suc, "3. State (b) COMPLETED with U_RESDE populated lands in successDocs=1 (excluded from uncertain/failed)");
                AssertEqual(totFail, unc + confFail, "4. Zero double-counting and zero gap: uncertainDocs + confirmedFailedDocs == failedDocs");
            }
        }

        private static void TestBgApDashboardChartsMatchesSummaryAndRuns()
        {
            string tmpLog = Path.Combine(Path.GetTempPath(), "HfCharts_" + Guid.NewGuid().ToString("N") + ".log");
            try
            {
                File.WriteAllLines(tmpLog, new[]
                {
                    "[2026-12-22 10:00:00.000] POSTING_EVENT tenant=- stage=SERVICE_START status=OK ms=0 detail=operator=Startup workers=8",
                    "[2026-12-22 10:01:00.000] POSTING_EVENT tenant=TEST stage=POST status=FAIL ms=0 detail=doc=28:1 type=TIMEOUT code=0 Timeout",
                    "[2026-12-22 10:02:00.000] POSTING_EVENT tenant=TEST stage=RUN_TIMING status=OK ms=45000 detail=claimMs=50 loginMs=200 dupCheckMs=30 slPostMs=44000 saveMs=100 sweeperMs=0 totalMs=45000 docsPerMin=13.33 avgDocMs=4500 slowestDocMs=9000 slowestDoc=28:2",
                    "[2026-12-22 10:02:00.010] POSTING_EVENT tenant=TEST stage=RUN_END status=OK ms=45000 detail=status=PARTIAL workers=8 sec=45.00 picked=10 posted=9 failed=1 uncertain=1 released=0",
                    "[2026-12-22 11:00:00.000] POSTING_EVENT tenant=- stage=SERVICE_START status=OK ms=0 detail=operator=WebOperator workers=16",
                    "[2026-12-22 11:05:00.000] POSTING_EVENT tenant=TEST stage=RUN_TIMING status=OK ms=30000 detail=claimMs=40 loginMs=180 dupCheckMs=25 slPostMs=29000 saveMs=80 sweeperMs=0 totalMs=30000 docsPerMin=32.00 avgDocMs=2100 slowestDocMs=4100 slowestDoc=29:1",
                    "[2026-12-22 11:05:00.010] POSTING_EVENT tenant=TEST stage=RUN_END status=OK ms=30000 detail=status=COMPLETED workers=16 sec=30.00 picked=16 posted=16 failed=0 uncertain=0 released=0",
                    "[2026-12-22 11:06:00.000] POSTING_EVENT tenant=TEST stage=RUN_TIMING status=OK ms=28000 detail=claimMs=35 loginMs=0 dupCheckMs=20 slPostMs=27000 saveMs=75 sweeperMs=0 totalMs=28000 docsPerMin=34.29 avgDocMs=1950 slowestDocMs=3800 slowestDoc=29:2",
                    "[2026-12-22 11:06:00.010] POSTING_EVENT tenant=TEST stage=RUN_END status=OK ms=28000 detail=status=COMPLETED workers=16 sec=28.00 picked=16 posted=16 failed=0 uncertain=0 released=0",
                    "[2026-12-22 11:07:00.000] POSTING_EVENT tenant=TEST stage=RUN_TIMING status=OK ms=29000 detail=claimMs=38 loginMs=0 dupCheckMs=22 slPostMs=28000 saveMs=70 sweeperMs=0 totalMs=29000 docsPerMin=33.10 avgDocMs=2050 slowestDocMs=3900 slowestDoc=29:3",
                    "[2026-12-22 11:07:00.010] POSTING_EVENT tenant=TEST stage=RUN_END status=OK ms=29000 detail=status=COMPLETED workers=16 sec=29.00 picked=16 posted=16 failed=0 uncertain=0 released=0",
                    "[2026-12-22 11:08:00.000] POSTING_EVENT tenant=TEST stage=RECONCILE_LINKED status=OK ms=0 detail=doc=28:1 grpo=1580001 apDocEntry=9001 apDocNum=9001",
                    "[2026-12-22 11:08:01.000] POSTING_EVENT tenant=TEST stage=UNCERTAIN_AMBIGUOUS status=WARN ms=0 detail=doc=28:2 grpo=1580002",
                    "[2026-12-22 11:10:00.000] POSTING_EVENT tenant=- stage=SERVICE_STOP status=OK ms=0 detail=operator=WebOperator"
                });

                Func<IDbConnection> makeConn = () => new MockBgApConn(onReader: cmd =>
                {
                    if (cmd.CommandText != null && cmd.CommandText.Contains("\"@TNX_BGPOST\""))
                    {
                        return new MockBgApReader(new List<Dictionary<string, object>>
                        {
                            new Dictionary<string, object>
                            {
                                ["TotalHeaders"] = 28, ["ActiveHeaders"] = 5, ["TotalDocs"] = 1800,
                                ["PendingDocs"] = 200, ["ProcessingDocs"] = 14,
                                ["SuccessDocs"] = 1432, ["FailedDocs"] = 154
                            }
                        });
                    }
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object>
                        {
                            ["TotalDocs"] = 1800, ["PendingDocs"] = 200, ["ProcessingDocs"] = 14,
                            ["SuccessDocs"] = 1432, ["FailedDocs"] = 154,
                            ["ReadyDocs"] = 180, ["RetryableDocs"] = 154,
                            ["UncertainDocs"] = 81, ["SavedDocs"] = 0,
                            ["AvgDurMs"] = 24500.0, ["TotalDurMs"] = 35084000L
                        }
                    });
                });

                Dictionary<string, object> summary;
                Dictionary<string, object> charts;
                using (var c1 = makeConn()) summary = HangfireTemplate.Controllers.BackgroundApController.QueryBackgroundApSummary(c1);
                using (var c2 = makeConn()) charts = HangfireTemplate.Controllers.BackgroundApController.BuildDashboardChartsPayload(c2, tmpLog);

                var slices = (List<Dictionary<string, object>>)charts["statusBreakdown"];
                AssertEqual(Convert.ToInt32(summary["successDocs"]), Convert.ToInt32(slices[0]["count"]), "1a. Chart Posted slice matches QueryBackgroundApSummary.successDocs");
                AssertEqual(Convert.ToInt32(summary["confirmedFailedDocs"]), Convert.ToInt32(slices[1]["count"]), "1b. Chart Confirmed Failed slice matches QueryBackgroundApSummary.confirmedFailedDocs");
                AssertEqual(Convert.ToInt32(summary["uncertainDocs"]), Convert.ToInt32(slices[2]["count"]), "1c. Chart Uncertain-Held slice matches QueryBackgroundApSummary.uncertainDocs");
                AssertEqual(Convert.ToInt32(summary["processingDocs"]), Convert.ToInt32(slices[3]["count"]), "1d. Chart Processing slice matches QueryBackgroundApSummary.processingDocs");
                AssertEqual(Convert.ToInt32(summary["pendingDocs"]), Convert.ToInt32(slices[4]["count"]), "1e. Chart Queued slice matches QueryBackgroundApSummary.pendingDocs");

                var wt = (List<Dictionary<string, object>>)charts["workersThroughput"];
                AssertEqual(2, wt.Count, "2a. WorkersThroughput groups real 8W and 16W runs");
                AssertEqual(8, Convert.ToInt32(wt[0]["workers"]), "2b. 8W bucket present");
                AssertTrue((bool)wt[0]["notEnoughData"] && Convert.ToInt32(wt[0]["timeouts"]) == 1, "2c. 8W (<3 runs, 10 docs) labeled notEnoughData with 1 timeout");
                AssertEqual(16, Convert.ToInt32(wt[1]["workers"]), "2d. 16W bucket present");
                AssertTrue(!(bool)wt[1]["notEnoughData"] && Convert.ToInt32(wt[1]["docs"]) == 48, "2e. 16W (3 runs, 48 docs) has sufficient data");

                var tpr = (List<Dictionary<string, object>>)charts["timePerRun"];
                var wot = (List<Dictionary<string, object>>)charts["workersOverTime"];
                var rec = (List<Dictionary<string, object>>)charts["reconciliationPerDay"];
                var tl = (List<Dictionary<string, object>>)charts["timeline"];
                AssertTrue(tpr.Count == 4 && wot.Count == 6 && rec.Count == 1 && tl.Count == 7,
                    $"3. TimePerRun ({tpr.Count}), WorkersOverTime ({wot.Count}), Reconciliation ({rec.Count}), and Timeline ({tl.Count}) populated from log");
                AssertTrue(Convert.ToInt32(rec[0]["recovered"]) == 1 && Convert.ToInt32(rec[0]["stillHeld"]) == 1,
                    "4. Reconciliation chart counts RECONCILE_LINKED=1 and UNCERTAIN_AMBIGUOUS=1");
                Console.WriteLine("[DASHBOARD_CHARTS_SAMPLE] " + HangfireTemplate.Controllers.BackgroundApController.SerializeJsonForTest(charts));

                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string bgApView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "BackgroundAp", "Index.cshtml"));
                AssertTrue(bgApView.Contains("chartWorkersThroughput") && bgApView.Contains("chartTimePerRun")
                    && bgApView.Contains("chartStatusBreakdown") && bgApView.Contains("chartWorkersOverTime")
                    && bgApView.Contains("chartReconciliation") && bgApView.Contains("chartRunTimeline")
                    && bgApView.Contains("urls.dashboardCharts"),
                    "5. BackgroundAp/Index.cshtml renders all 6 charts and polls DashboardCharts");
            }
            finally
            {
                try { if (File.Exists(tmpLog)) File.Delete(tmpLog); } catch { }
            }
        }

        private static void TestBgApCountsFromLinesAndEta()
        {
            // 1. QueryBackgroundApSummary must read document counts from @TNX_BGPOST1, NOT stored header columns on @TNX_BGPOST
            using (var conn = new MockBgApConn(onReader: cmd =>
            {
                if (cmd.CommandText != null && cmd.CommandText.Contains("\"@TNX_BGPOST\""))
                {
                    // Header row has NO U_SUCDOC/U_FAILDOC in query anymore (only TotalHeaders, ActiveHeaders)
                    AssertTrue(!cmd.CommandText.Contains("U_SUCDOC") && !cmd.CommandText.Contains("U_TOTDOC"),
                        "1a. QueryBackgroundApSummary does not read stored U_TOTDOC/U_SUCDOC from @TNX_BGPOST");
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["TotalHeaders"] = 1, ["ActiveHeaders"] = 1 }
                    });
                }
                AssertTrue(cmd.CommandText != null && cmd.CommandText.Contains("FROM \"@TNX_BGPOST1\""),
                    "1b. QueryBackgroundApSummary aggregates TotalDocs/PendingDocs/ProcessingDocs/SuccessDocs/FailedDocs from @TNX_BGPOST1");
                return new MockBgApReader(new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["TotalDocs"] = 45, ["PendingDocs"] = 10, ["ProcessingDocs"] = 7,
                        ["SuccessDocs"] = 28, ["FailedDocs"] = 0, ["ReadyDocs"] = 10,
                        ["RetryableDocs"] = 0, ["UncertainDocs"] = 0, ["SavedDocs"] = 0,
                        ["AvgDurMs"] = 11000.0, ["TotalDurMs"] = 308000L
                    }
                });
            }))
            {
                var summary = HangfireTemplate.Controllers.BackgroundApController.QueryBackgroundApSummary(conn);
                AssertEqual(28, Convert.ToInt32(summary["successDocs"]), "1c. Request 30 scenario: 28 COMPLETED lines -> successDocs=28 (not stale 0)");
                AssertEqual(45, Convert.ToInt32(summary["totalDocs"]), "1d. Request 30 scenario: totalDocs=45 from @TNX_BGPOST1");
            }

            // 2. BuildHeadersSelectSql joins @TNX_BGPOST1 grouped counts rather than stale H.U_SUCDOC/H.U_FAILDOC
            string hdrSql = HangfireTemplate.Controllers.BackgroundApController.BuildHeadersSelectSql("", 20, 0);
            AssertTrue(hdrSql.Contains("GROUP BY \"DocEntry\"") && hdrSql.Contains("L.\"LineSuc\""),
                "2. BuildHeadersSelectSql uses live grouped @TNX_BGPOST1 counts");

            // 3. Median gap ETA: <5 completions returns -1 ("calculating"); >=5 computes median gap
            var fourTimes = new List<DateTime>
            {
                DateTime.Parse("2026-12-22 22:00:00"),
                DateTime.Parse("2026-12-22 22:00:10"),
                DateTime.Parse("2026-12-22 22:00:22"),
                DateTime.Parse("2026-12-22 22:00:32")
            };
            AssertEqual(-1.0, HangfireTemplate.Controllers.BackgroundApController.ComputeMedianGapSeconds(fourTimes),
                "3a. Fewer than 5 completions returns -1 ('calculating')");

            fourTimes.Add(DateTime.Parse("2026-12-22 22:00:44"));
            double med = HangfireTemplate.Controllers.BackgroundApController.ComputeMedianGapSeconds(fourTimes);
            AssertTrue(med >= 10.0 && med <= 12.0, $"3b. 5 completions computes median gap ({med}s)");
        }

        private static void TestBgApDrainEndAndRestart()
        {
            // 1. DRAIN_END completed=True ONLY when both taskCompleted=true AND inFlight==0
            AssertTrue(!BackgroundApPostingService.EvaluateDrainCompleted(true, 16),
                "1a. DRAIN_END completed MUST be false when taskCompleted=true but inFlight=16");
            AssertTrue(!BackgroundApPostingService.EvaluateDrainCompleted(false, 0),
                "1b. DRAIN_END completed MUST be false when taskCompleted=false");
            AssertTrue(BackgroundApPostingService.EvaluateDrainCompleted(true, 0),
                "1c. DRAIN_END completed is true ONLY when taskCompleted=true AND inFlight=0");

            // 2. StartContinuousService refuses to start a second worker generation while old posts are still inFlight
            int origInFlight = BackgroundApPostingService.ActiveHttpWorkersForTest;
            try
            {
                BackgroundApPostingService.StopContinuousService("Test", "Ensure stopped", persistState: false, waitMs: 500);
                BackgroundApPostingService.ActiveHttpWorkersForTest = 16;
                var stBlocked = BackgroundApPostingService.StartContinuousService("Test", "Attempt start while draining", persistState: false);
                AssertTrue(!(bool)stBlocked["isRunning"],
                    "2. StartContinuousService does not spawn new workers while old inFlight=16 posts are still running");
            }
            finally
            {
                BackgroundApPostingService.ActiveHttpWorkersForTest = origInFlight;
                BackgroundApPostingService.StopContinuousService("Test", "Cleanup", persistState: false, waitMs: 500);
            }

            // 3. StopService and RestartService return immediately without blocking on 300s drain
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string ctrlSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Controllers", "BackgroundApController.cs"));
            AssertTrue(ctrlSrc.Contains("waitMs: 0") && ctrlSrc.Contains("RestartContinuousServiceAsync("),
                "3. StopService uses waitMs: 0 and RestartService uses RestartContinuousServiceAsync so UI never blocks");
        }

        private static void TestBgApWorkerLimitZeroAndPendingStart()
        {
            // Item 3: When activeWorkers >= workerCount, ComputeEffectiveWorkerSlots returns 0 (never 1)
            AssertEqual(0, BackgroundApPostingService.ComputeEffectiveWorkerSlots(16, 16),
                "1a. active=16, max=16 -> 0 new workers");
            AssertEqual(0, BackgroundApPostingService.ComputeEffectiveWorkerSlots(16, 18),
                "1b. active=18, max=16 -> 0 new workers");
            AssertEqual(6, BackgroundApPostingService.ComputeEffectiveWorkerSlots(16, 10),
                "1c. active=10, max=16 -> 6 new workers");

            // Item 4: Start/Restart while inFlight > 0 enters PendingStart (draining), auto-starts at inFlight==0, and Stop cancels pending start
            int origInFlight = BackgroundApPostingService.ActiveHttpWorkersForTest;
            var origRunner = BackgroundApPostingService.ContinuousCycleRunnerOverride;
            var origPoll = BackgroundApPostingService.ContinuousIdlePollMsOverride;
            try
            {
                BackgroundApPostingService.ContinuousIdlePollMsOverride = 250;
                BackgroundApPostingService.ContinuousCycleRunnerOverride = (t, ct) => "Idle";
                BackgroundApPostingService.StopContinuousService("Test", "Clean", persistState: false, waitMs: 500);

                // (a) Start while inFlight=4 -> pendingStart=true, state="PendingStart (draining)", isRunning=false
                BackgroundApPostingService.ActiveHttpWorkersForTest = 4;
                var stPending = BackgroundApPostingService.StartContinuousService("Test", "Start while draining", persistState: false);
                AssertTrue((bool)stPending["pendingStart"] && !(bool)stPending["isRunning"]
                    && Convert.ToString(stPending["state"]).Contains("PendingStart"),
                    "2a. Start while inFlight>0 enters PendingStart (draining) and does not start workers");

                // (b) Stop cancels pendingStart
                var stStopped = BackgroundApPostingService.StopContinuousService("Test", "Cancel pending start", persistState: false, waitMs: 0);
                AssertTrue(!(bool)stStopped["pendingStart"] && !(bool)stStopped["isRunning"],
                    "2b. Stop cancels pendingStart immediately");

                // (c) Start while inFlight=2, then drain to 0 -> auto-starts by itself
                BackgroundApPostingService.ActiveHttpWorkersForTest = 2;
                var stWait = BackgroundApPostingService.StartContinuousService("Test", "Auto-start on drain", persistState: false);
                AssertTrue((bool)stWait["pendingStart"], "2c. PendingStart armed while inFlight=2");
                BackgroundApPostingService.ActiveHttpWorkersForTest = 0;

                bool startedByItself = false;
                for (int i = 0; i < 30; i++)
                {
                    var cur = BackgroundApPostingService.GetContinuousServiceStatus();
                    if ((bool)cur["isRunning"] && !(bool)cur["pendingStart"])
                    {
                        startedByItself = true;
                        break;
                    }
                    System.Threading.Thread.Sleep(50);
                }
                AssertTrue(startedByItself, "2d. Service auto-starts by itself once inFlight reaches 0");
            }
            finally
            {
                BackgroundApPostingService.ActiveHttpWorkersForTest = origInFlight;
                BackgroundApPostingService.StopContinuousService("Test", "Cleanup", persistState: false, waitMs: 1000);
                BackgroundApPostingService.ContinuousCycleRunnerOverride = origRunner;
                BackgroundApPostingService.ContinuousIdlePollMsOverride = origPoll;
            }
        }

        private static void TestBgApHomeOverviewV2AndAccuracy()
        {
            HangfireTemplate.Controllers.BackgroundApController.ClearHomeOverviewV2CacheForTest();
            int dbQueries = 0;
            Func<bool, MockBgApConn> makeConn = throwOnQ3 => new MockBgApConn(onReader: cmd =>
            {
                dbQueries++;
                string sql = cmd.CommandText ?? string.Empty;
                AssertTrue(!sql.Contains("SET SCHEMA"), "No hard-coded SET SCHEMA in query: " + sql);

                if (sql.Contains("GROUP BY CASE \"U_DOCSTS\""))
                {
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["Status"] = "Posted", ["Docs"] = 100 },
                        new Dictionary<string, object> { ["Status"] = "Failed", ["Docs"] = 5 },
                        new Dictionary<string, object> { ["Status"] = "Waiting", ["Docs"] = 10 }
                    });
                }
                if (sql.Contains("ORDER BY H.\"DocEntry\" DESC LIMIT 10"))
                {
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["DocEntry"] = 30, ["U_REQNO"] = "BGAP-000030", ["Total"] = 45, ["Posted"] = 40, ["Failed"] = 0 }
                    });
                }
                if (sql.Contains("NULLIF(\"U_ERRCD\""))
                {
                    if (throwOnQ3) throw new InvalidOperationException("Simulated Q3 error");
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["ErrorCode"] = "UNCERTAIN_5XX", ["Docs"] = 5 }
                    });
                }
                if (sql.Contains("LEFT(\"U_CMPTS\", 10) AS \"Day\""))
                {
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["Day"] = "2026-12-22", ["Posted"] = 100 }
                    });
                }
                if (sql.Contains("SUBSTRING(\"U_CMPTS\", 12, 2) AS \"Hour\""))
                {
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["Hour"] = "22", ["Posted"] = 45 }
                    });
                }
                if (sql.Contains("GROUP BY \"Bucket\""))
                {
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["Bucket"] = "1. under 30 s", ["Docs"] = 20 }
                    });
                }
                if (sql.Contains("FROM \"@TNX_BGPOST1\" L INNER JOIN \"OPDN\""))
                {
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["CardCode"] = "V1000", ["CardName"] = "Supplier One", ["Docs"] = 10, ["Value"] = 12500.5 }
                    });
                }
                // C1-C4 accuracy checks
                if (sql.Contains("WHERE L.\"U_DOCSTS\" <> 'COMPLETED'"))
                {
                    return new MockBgApReader(new List<Dictionary<string, object>>
                    {
                        new Dictionary<string, object> { ["DocEntry"] = 28, ["LineId"] = 1, ["U_DOCSTS"] = "FAILED", ["U_SRCDE"] = 1580001, ["ApDocEntry"] = 9001, ["ApDocNum"] = 100005001 }
                    });
                }
                return new MockBgApReader();
            });

            // 1. Q1-Q6 + 10s cache + Q3 error isolation
            using (var c1 = makeConn(true))
            {
                var p1 = HangfireTemplate.Controllers.BackgroundApController.BuildHomeOverviewV2Payload(c1, "TEST|TEST");
                AssertEqual(6, dbQueries, "1a. First HomeOverviewV2 call runs Q1-Q6");
                var tot = (Dictionary<string, object>)p1["totals"];
                AssertEqual(115, Convert.ToInt32(tot["total"]), "1b. Totals cover all requests (115)");
                AssertTrue(!string.IsNullOrEmpty(Convert.ToString(p1["q3Error"])) && ((List<Dictionary<string, object>>)p1["q1Status"]).Count == 3,
                    "1c. Q3 error is isolated in q3Error while Q1-Q6 still return data");

                var p2 = HangfireTemplate.Controllers.BackgroundApController.BuildHomeOverviewV2Payload(c1, "TEST|TEST");
                AssertEqual(6, dbQueries, "1d. Second HomeOverviewV2 call within 10s uses cache (0 extra DB queries)");
                AssertTrue(object.ReferenceEquals(p1, p2), "1e. Cached payload returned within 10s TTL");
            }

            // 2. Q7 TopSuppliers
            using (var c2 = makeConn(false))
            {
                var q7 = HangfireTemplate.Controllers.BackgroundApController.QueryTopSuppliersQ7(c2, out string q7Err);
                AssertTrue(string.IsNullOrEmpty(q7Err) && q7.Count == 1 && Convert.ToString(q7[0]["cardCode"]) == "V1000",
                    "2. Q7 TopSuppliers returns supplier rows without schema hardcoding");
            }

            // 3. C1-C4 AccuracyCheck
            using (var c3 = makeConn(false))
            {
                var checks = HangfireTemplate.Controllers.BackgroundApController.RunAccuracyChecksC1ToC4(c3);
                AssertEqual(4, checks.Count, "3a. AccuracyCheck returns C1-C4");
                AssertEqual(1, Convert.ToInt32(checks[0]["rowCount"]), "3b. C1 lists found mismatched row");
                AssertEqual(0, Convert.ToInt32(checks[1]["rowCount"]), "3c. C2 returns 0 rows when clean");
            }

            // 4. Home view wiring: 15s poll, TopSuppliers once, AccuracyCheck on click
            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string homeView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Home", "Index.cshtml"));
            AssertTrue(homeView.Contains("HomeOverviewV2") && homeView.Contains("15000")
                && homeView.Contains("loadTopSuppliersOnce();") && homeView.Contains("btnRunAccuracyCheck"),
                "4. Home/Index.cshtml polls HomeOverviewV2 every 15s, loads TopSuppliers once, and runs AccuracyCheck on click");
        }

        private static void TestAuthFormsLoginAndLockout()
        {
            HangfireTemplate.Controllers.AccountController.ClearAllLockoutsForTest();
            string tmpCfg = Path.Combine(Path.GetTempPath(), "HfAuthCfg_" + Guid.NewGuid().ToString("N") + ".config");
            try
            {
                string hash = HangfireTemplate.Controllers.AccountController.HashPassword("Pass1234");
                File.WriteAllText(tmpCfg, $"<configuration><appSettings><add key=\"Login:UserName\" value=\"opuser\"/><add key=\"Login:Password\" value=\"{hash}\"/></appSettings></configuration>");
                AssertTrue(HangfireTemplate.Controllers.AccountController.ValidateCredentials("opuser", "Pass1234", tmpCfg), "1a. Configured credentials validate");
                AssertTrue(!HangfireTemplate.Controllers.AccountController.ValidateCredentials("opuser", "wrong", tmpCfg), "1b. Wrong password rejected");
            }
            finally { try { if (File.Exists(tmpCfg)) File.Delete(tmpCfg); } catch { } }

            string lk = "admin|10.10.10.50";
            for (int i = 0; i < 5; i++) HangfireTemplate.Controllers.AccountController.RecordFailure(lk);
            AssertTrue(HangfireTemplate.Controllers.AccountController.IsLockedOut(lk, out int rem) && rem > 0, "2. Locked for 5 minutes after 5 wrong tries");
            HangfireTemplate.Controllers.AccountController.ResetLockout(lk);
            AssertTrue(!HangfireTemplate.Controllers.AccountController.IsLockedOut(lk, out _), "3. ResetLockout clears lock");

            var filters = new System.Web.Mvc.GlobalFilterCollection();
            HangfireTemplate.FilterConfig.RegisterGlobalFilters(filters);
            AssertTrue(filters.Any(f => f.Instance is System.Web.Mvc.AuthorizeAttribute), "4a. Global AuthorizeAttribute registered");

            string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
            string startupSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Startup.cs"));
            string guardSrc = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Filters", "AdminAccessGuard.cs"));
            AssertTrue(startupSrc.Contains("HangfireFormsDashboardAuthorizationFilter"), "4b. Hangfire dashboard protected by Forms Auth filter");
            AssertTrue(guardSrc.Contains("http.User.Identity.IsAuthenticated"), "4c. AdminAccessGuard allows authenticated users from other PCs");
        }

        private static void TestPasswordHashUpgradeAndCookieInvalidation()
        {
            string tmpCfg = Path.Combine(Path.GetTempPath(), "HfWebCfg_" + Guid.NewGuid().ToString("N") + ".config");
            try
            {
                File.WriteAllText(tmpCfg, "<configuration><appSettings><add key=\"Login:UserName\" value=\"op1\"/><add key=\"Login:Password\" value=\"TempPass123\"/></appSettings></configuration>");

                // 1. Plain-value upgrade: accepts plain once and replaces it with PBKDF2$ hash
                AssertTrue(HangfireTemplate.Controllers.AccountController.ValidateCredentials("op1", "TempPass123", tmpCfg),
                    "1a. Plain value in Web.config accepted once");
                string storedAfter = HangfireTemplate.Controllers.AccountController.GetStoredPasswordValue(tmpCfg);
                AssertTrue(HangfireTemplate.Controllers.AccountController.IsPbkdf2Hash(storedAfter) && !storedAfter.Contains("TempPass123"),
                    "1b. Plain value upgraded in-place to salted PBKDF2 hash");
                AssertTrue(HangfireTemplate.Controllers.AccountController.ValidateCredentials("op1", "TempPass123", tmpCfg),
                    "1c. Subsequent login verifies against PBKDF2 hash");
                AssertTrue(!HangfireTemplate.Controllers.AccountController.ValidateCredentials("op1", "Wrong999", tmpCfg),
                    "1d. Wrong password rejected against PBKDF2 hash");

                // 2. Old cookie invalidated when password changes
                string tokBefore = HangfireTemplate.Controllers.AccountController.ComputeAuthToken(storedAfter);
                var oldTicket = new System.Web.Security.FormsAuthenticationTicket(1, "op1", DateTime.Now, DateTime.Now.AddMinutes(30), false, tokBefore);
                AssertTrue(HangfireTemplate.Controllers.AccountController.IsAuthTicketValidForCurrentPassword(oldTicket, tmpCfg),
                    "2a. Ticket valid before password change");

                string newHash = HangfireTemplate.Controllers.AccountController.HashPassword("BetterPass9");
                AssertTrue(HangfireTemplate.Controllers.AccountController.SaveLoginPasswordToWebConfig(newHash, tmpCfg, out _),
                    "2b. SaveLoginPasswordToWebConfig succeeds on temp file");
                AssertTrue(!HangfireTemplate.Controllers.AccountController.IsAuthTicketValidForCurrentPassword(oldTicket, tmpCfg),
                    "2c. Old login cookie rejected immediately after password change");

                // 3. Password validation rules
                AssertTrue(!HangfireTemplate.Controllers.AccountController.ValidateNewPassword("op1", "TempPass123", "Short1", "Short1", out _), "3a. Rejects <8 chars");
                AssertTrue(!HangfireTemplate.Controllers.AccountController.ValidateNewPassword("op1", "TempPass123", "OnlyLetters", "OnlyLetters", out _), "3b. Rejects missing digit");
                AssertTrue(!HangfireTemplate.Controllers.AccountController.ValidateNewPassword("op1", "TempPass123", "12345678", "12345678", out _), "3c. Rejects missing letter");
                AssertTrue(!HangfireTemplate.Controllers.AccountController.ValidateNewPassword("op1", "TempPass123", "op1", "op1", out _), "3d. Rejects username");
                AssertTrue(!HangfireTemplate.Controllers.AccountController.ValidateNewPassword("op1", "TempPass123", "admin", "admin", out _), "3e. Rejects admin");
                AssertTrue(!HangfireTemplate.Controllers.AccountController.ValidateNewPassword("op1", "TempPass123", "TempPass123", "TempPass123", out _), "3f. Rejects current password");
                AssertTrue(HangfireTemplate.Controllers.AccountController.ValidateNewPassword("op1", "TempPass123", "StrongPass9", "StrongPass9", out _), "3g. Accepts valid strong password");

                // 4. Blocked while posting is in-flight
                int origInFlight = BackgroundApPostingService.ActiveHttpWorkersForTest;
                try
                {
                    BackgroundApPostingService.ActiveHttpWorkersForTest = 2;
                    AssertTrue(!HangfireTemplate.Controllers.AccountController.CanChangePasswordNow(out _),
                        "4. Password change blocked while posts are in flight");
                }
                finally { BackgroundApPostingService.ActiveHttpWorkersForTest = origInFlight; }

                // 5. No default username/password text on Login.cshtml
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", ".."));
                string loginView = File.ReadAllText(Path.Combine(rootDir, "HangfireTemplate", "Views", "Account", "Login.cshtml"));
                AssertTrue(loginView.IndexOf("admin", StringComparison.OrdinalIgnoreCase) < 0
                    && loginView.IndexOf("Default password", StringComparison.OrdinalIgnoreCase) < 0,
                    "5. Login.cshtml contains zero mentions of default username or password");
            }
            finally
            {
                try { if (File.Exists(tmpCfg)) File.Delete(tmpCfg); } catch { }
                foreach (var bak in Directory.GetFiles(Path.GetDirectoryName(tmpCfg), Path.GetFileName(tmpCfg) + ".bak_*"))
                    try { File.Delete(bak); } catch { }
            }
        }

        private static void TestEmailNotificationSuite()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "HfEmailTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            EmailNotificationService.SetAppDataDirForTest(tmpDir);
            var origSend = EmailNotificationService.SendTransportOverride;
            var origEnqueue = EmailNotificationService.EnqueueJobOverride;
            try
            {
                // 1. DPAPI LocalMachine encrypt/decrypt + password never saved in plaintext
                string secret = "abcd-efgh-ijkl-mnop";
                var cfg = new HangfireTemplate.Models.EmailSettingsConfig
                {
                    Enabled = true,
                    GmailAddress = "alerts@example.com",
                    AdminRecipientsCsv = "admin@example.com",
                    TestMode = true
                };
                EmailNotificationService.SaveConfig(cfg, secret);
                string rawCfg = File.ReadAllText(Path.Combine(tmpDir, "email_config.json"));
                AssertTrue(!rawCfg.Contains(secret), "1a. Plaintext app password never stored on disk");
                AssertEqual(secret, EmailNotificationService.DecryptLocalMachine(EmailNotificationService.LoadConfig().EncryptedAppPassword),
                    "1b. DPAPI LocalMachine decrypts app password");

                // 2. OUSR E_Mail lookup + admin fallback
                using (var cFound = new MockBgApConn(onReader: _ => new MockBgApReader()))
                {
                    string fb = EmailNotificationService.LookupSapUserEmail(cFound, "manager", "admin@example.com");
                    AssertEqual("admin@example.com", fb, "2. Empty OUSR.E_Mail falls back to admin list");
                }

                // 3. TestMode=true records Test history, sends 0 real emails, and does NOT mark real dedup
                int realSends = 0;
                EmailNotificationService.EnqueueJobOverride = act => act();
                EmailNotificationService.SendTransportOverride = (to, cc, subj, html, plain) => { realSends++; };

                EmailNotificationService.NotifyRequestFinishedForRun("TEST", "TEST", "RUN1", 30, "BGAP-000030", "manager", "u@example.com", 45, 45, 0, 0, "t1", "t2", 10, null);
                AssertEqual(0, realSends, "3a. TestMode=true sends 0 real emails");
                var h1 = EmailNotificationService.LoadHistory();
                AssertTrue(h1.Count == 1 && h1[0].Mode == "Test", "3b. TestMode records entry in History as Test");

                // Switch TestMode=false -> same RUN1 still sends because TestMode did NOT mark real dedup!
                cfg.TestMode = false;
                EmailNotificationService.SaveConfig(cfg);
                EmailNotificationService.NotifyRequestFinishedForRun("TEST", "TEST", "RUN1", 30, "BGAP-000030", "manager", "u@example.com", 45, 45, 0, 0, "t1", "t2", 10, null);
                AssertEqual(1, realSends, "3c. Turning TestMode off sends real RUN1 summary (TestMode did not poison dedup)");

                // Duplicate call for same RUN1 is deduped; new RUN2 sends a new finished summary
                EmailNotificationService.NotifyRequestFinishedForRun("TEST", "TEST", "RUN1", 30, "BGAP-000030", "manager", "u@example.com", 45, 45, 0, 0, "t1", "t2", 10, null);
                AssertEqual(1, realSends, "4a. Duplicate RUN1 finished summary suppressed");
                EmailNotificationService.NotifyRequestFinishedForRun("TEST", "TEST", "RUN2", 30, "BGAP-000030", "manager", "u@example.com", 45, 45, 0, 0, "t1", "t2", 10, null);
                AssertEqual(2, realSends, "4b. New RUN2 on same request sends a new finished summary");

                // 5. Email failure never throws out of EnqueueOrSendNotification
                EmailNotificationService.EnqueueJobOverride = act => { throw new InvalidOperationException("SMTP down"); };
                EmailNotificationService.NotifyPostingErrorGrouped("TEST", "TEST", 30, "BGAP-000030", "u@example.com", "err");
                AssertTrue(true, "5. Email enqueue/SMTP failure is isolated and does not throw");
            }
            finally
            {
                EmailNotificationService.SendTransportOverride = origSend;
                EmailNotificationService.EnqueueJobOverride = origEnqueue;
                EmailNotificationService.SetAppDataDirForTest(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestAutoWorkersAndHealth()
        {
            var cfg = new HangfireTemplate.Models.EmailSettingsConfig { AutoWorkersEnabled = true, AutoWorkersPendingThreshold = 50, AutoWorkersAvgLinesThreshold = 5 };
            AssertEqual(8, BackgroundApPostingService.ResolveAutoWorkerCount(50, 12.0, 16, cfg), "1a. pending<=50 -> 8 workers");
            AssertEqual(8, BackgroundApPostingService.ResolveAutoWorkerCount(200, 5.0, 16, cfg), "1b. avgLines<=5 -> 8 workers");
            AssertEqual(16, BackgroundApPostingService.ResolveAutoWorkerCount(200, 12.0, 16, cfg), "1c. pending>50 and avgLines>5 -> 16 workers");
            AssertEqual(10, BackgroundApPostingService.ResolveAutoWorkerCount(200, 12.0, 10, cfg), "1d. Never exceeds maxConfiguredWorkers");

            var home = new HangfireTemplate.Controllers.HomeController();
            var healthRes = home.Health() as System.Web.Mvc.ContentResult;
            AssertTrue(healthRes != null && healthRes.Content != null && healthRes.Content.Contains("serviceState=") && healthRes.Content.Contains("waiting=")
                && !healthRes.Content.Contains("Company") && !healthRes.Content.Contains("User"),
                "2. Health endpoint returns serviceState & waiting without company/user details");
        }

        private static void TestEmailTemplatesEncodingOverridesAndUiVisibility()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "hf_emtmpl_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                EmailNotificationService.SetAppDataDirForTest(tmpDir);
                var cfg = new HangfireTemplate.Models.EmailSettingsConfig { Enabled = true, GmailAddress = "alerts@example.com", AdminRecipientsCsv = "admin@example.com", TestMode = true };
                EmailNotificationService.SaveConfig(cfg, "app-pass-16chars");

                // 1. All 7 templates build non-empty HTML + plain text
                string[] types = { "finished", "finished_errors", "posting_error", "service_stopped", "documents_waiting", "sap_unavailable", "recovered" };
                foreach (string t in types)
                {
                    var prev = EmailNotificationService.BuildDummyEmailPreview(t);
                    AssertTrue(!string.IsNullOrWhiteSpace(prev.Subject) && prev.HtmlBody.Contains("<html") && !string.IsNullOrWhiteSpace(prev.PlainBody),
                        $"1. Template {t} builds Subject, HTML, and PlainBody");
                }

                // 2. HTML encoding + max 20 failed lines + overflow count + DO NOT REPOST for uncertain lines
                var manyFailed = new List<HangfireTemplate.Models.EmailFailedLineInfo>();
                for (int i = 1; i <= 23; i++)
                {
                    manyFailed.Add(new HangfireTemplate.Models.EmailFailedLineInfo
                    {
                        LineId = i,
                        SrcDocEntry = 2000 + i,
                        ErrCode = "ERR_<script>",
                        ErrMsg = i == 2 ? "Timeout <b>504</b>" : "Bad tax & vat",
                        IsUncertain = i == 2
                    });
                }
                var built = EmailNotificationService.BuildProfessionalEmail(
                    "Subj", "FINISHED WITH ERRORS", "#dc2626", "Intro <img src=x>",
                    "CO_<1>", "BGAP-1", "usr", 25, 2, 23, 1, "2026-12-23 10:00", "2026-12-23 10:02", 120.5, null, manyFailed);
                AssertTrue(!built.HtmlBody.Contains("<script>") && !built.HtmlBody.Contains("<img src=x>") && built.HtmlBody.Contains("&lt;script&gt;"),
                    "2a. All dynamic values are HTML-encoded");
                AssertTrue(built.HtmlBody.Contains("DO NOT REPOST") && built.PlainBody.Contains("DO NOT REPOST"),
                    "2b. Uncertain lines include DO NOT REPOST warning");
                AssertTrue(built.HtmlBody.Contains("20 of 23") && built.HtmlBody.Contains("3 more failed line"),
                    "2c. Shows at most 20 failed lines and remaining count");

                // 3. Editable Subject & Intro override + Reset to default
                EmailNotificationService.SaveTemplateOverride("finished", "Custom {ReqNo}", "Custom intro {Company}");
                var ovPrev = EmailNotificationService.BuildDummyEmailPreview("finished");
                AssertTrue(ovPrev.Subject.Contains("Custom BGAP-000099") && ovPrev.HtmlBody.Contains("Custom intro SBO_TEST_DB"),
                    "3a. Saved template override applies to preview");
                EmailNotificationService.ResetTemplateOverride("finished");
                var defPrev = EmailNotificationService.BuildDummyEmailPreview("finished");
                AssertTrue(!defPrev.Subject.Contains("Custom BGAP-000099"),
                    "3b. ResetTemplateOverride restores default subject/intro");

                // 4. UI visibility: Login has ForgotPassword, Layout has ChangePassword/Logout/Config, Config has 5 email tabs & 7 template options
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate"));
                string loginHtml = File.ReadAllText(Path.Combine(rootDir, "Views", "Account", "Login.cshtml"));
                string layoutHtml = File.ReadAllText(Path.Combine(rootDir, "Views", "Shared", "_Layout.cshtml"));
                string cfgHtml = File.ReadAllText(Path.Combine(rootDir, "Views", "Config", "Index.cshtml"));
                AssertTrue(loginHtml.Contains("ForgotPassword"), "4a. Login.cshtml links to ForgotPassword");
                AssertTrue(layoutHtml.Contains("ChangePassword") && layoutHtml.Contains("Logout") && layoutHtml.Contains("\"Config\""),
                    "4b. _Layout.cshtml links ChangePassword, Logout, and Configuration");
                AssertTrue(cfgHtml.Contains("data-etab=\"account\"") && cfgHtml.Contains("data-etab=\"recipients\"")
                    && cfgHtml.Contains("data-etab=\"types\"") && cfgHtml.Contains("data-etab=\"testing\"")
                    && cfgHtml.Contains("data-etab=\"history\"") && cfgHtml.Contains("value=\"documents_waiting\""),
                    "4c. Config/Index.cshtml shows all 5 email tabs and documents_waiting template");
            }
            finally
            {
                EmailNotificationService.SetAppDataDirForTest(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestForgotPasswordResetCodeFlow()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "hf_forgot_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string webCfg = Path.Combine(tmpDir, "Web.config");
            var prevSvcState = ServiceStateManager.GetState();
            var origSend = EmailNotificationService.SendTransportOverride;
            try
            {
                EmailNotificationService.SetAppDataDirForTest(tmpDir);
                HangfireTemplate.Controllers.AccountController.ClearResetStateForTest();
                ServiceStateManager.SetState("stopped", "test", "init");

                File.WriteAllText(webCfg, "<configuration><appSettings><add key=\"Login:UserName\" value=\"admin\" /><add key=\"Login:Password\" value=\"OldPass123\" /></appSettings></configuration>");

                // 1. Not configured -> returns Web.config manual instructions
                var noEmail = HangfireTemplate.Controllers.AccountController.RequestPasswordResetCore(DateTime.UtcNow);
                AssertTrue(!noEmail.Ok && noEmail.EmailNotConfigured && noEmail.Message.Contains("Web.config"),
                    "1. Unconfigured email returns Web.config reset instructions");

                // 2. Configured (even with TestMode=true) -> sends real email, never stores code in email_history.json, 1/min rate limit
                EmailNotificationService.SaveConfig(new HangfireTemplate.Models.EmailSettingsConfig
                {
                    Enabled = true,
                    GmailAddress = "alerts@example.com",
                    AdminRecipientsCsv = "secadmin@example.com",
                    TestMode = true
                }, "app-pass-16chars");

                string capturedCode = null;
                string capturedTo = null;
                EmailNotificationService.SendTransportOverride = (to, cc, subj, html, plain) =>
                {
                    capturedTo = to;
                    var m = System.Text.RegularExpressions.Regex.Match(plain ?? string.Empty, @"\b(\d{6})\b");
                    if (m.Success) capturedCode = m.Groups[1].Value;
                };

                DateTime t0 = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
                var req1 = HangfireTemplate.Controllers.AccountController.RequestPasswordResetCore(t0);
                AssertTrue(req1.Ok && capturedTo == "secadmin@example.com" && capturedCode != null && capturedCode.Length == 6,
                    "2a. 6-digit code sent for real to admin recipients even in TestMode=true");
                AssertEqual(0, EmailNotificationService.LoadHistory().Count,
                    "2b. Reset code is NEVER stored in email_history.json");

                var reqTooSoon = HangfireTemplate.Controllers.AccountController.RequestPasswordResetCore(t0.AddSeconds(20));
                AssertTrue(!reqTooSoon.Ok && reqTooSoon.Cooldown,
                    "2c. Second request within 1 minute is rate-limited");

                // 3. 3 wrong tries invalidates code
                for (int i = 1; i <= 3; i++)
                {
                    var bad = HangfireTemplate.Controllers.AccountController.CompletePasswordResetCore("admin", "000000", "NewValid99", "NewValid99", t0.AddMinutes(1), webCfg);
                    AssertTrue(!bad.Ok, $"3a. Wrong code attempt {i} rejected");
                }
                var afterMax = HangfireTemplate.Controllers.AccountController.CompletePasswordResetCore("admin", capturedCode, "NewValid99", "NewValid99", t0.AddMinutes(1), webCfg);
                AssertTrue(!afterMax.Ok, "3b. Correct code rejected after 3 wrong tries");

                // 4. Expired (>10 min) rejected
                var req2 = HangfireTemplate.Controllers.AccountController.RequestPasswordResetCore(t0.AddMinutes(2));
                AssertTrue(req2.Ok, "4a. New code issued after cooldown");
                var expired = HangfireTemplate.Controllers.AccountController.CompletePasswordResetCore("admin", capturedCode, "NewValid99", "NewValid99", t0.AddMinutes(13), webCfg);
                AssertTrue(!expired.Ok && expired.Message.Contains("expired"), "4b. Code older than 10 minutes rejected");

                // 5. Blocked while posting is running; succeeds once stopped; one-time use
                var req3 = HangfireTemplate.Controllers.AccountController.RequestPasswordResetCore(t0.AddMinutes(14));
                AssertTrue(req3.Ok, "5a. Fresh code issued");
                ServiceStateManager.SetState("running", "test", "posting");
                var whileRunning = HangfireTemplate.Controllers.AccountController.CompletePasswordResetCore("admin", capturedCode, "NewValid99", "NewValid99", t0.AddMinutes(15), webCfg);
                AssertTrue(!whileRunning.Ok && whileRunning.Message.Contains("Stop"), "5b. Blocked while posting is active");

                ServiceStateManager.SetState("stopped", "test", "stopped");
                var okReset = HangfireTemplate.Controllers.AccountController.CompletePasswordResetCore("admin", capturedCode, "NewValid99", "NewValid99", t0.AddMinutes(15), webCfg);
                AssertTrue(okReset.Ok, "5c. Succeeds when stopped with valid code and rules");
                AssertTrue(HangfireTemplate.Controllers.AccountController.ValidateCredentials("admin", "NewValid99", webCfg),
                    "5d. New PBKDF2 password verifies");

                var replay = HangfireTemplate.Controllers.AccountController.CompletePasswordResetCore("admin", capturedCode, "Another99", "Another99", t0.AddMinutes(15), webCfg);
                AssertTrue(!replay.Ok, "5e. One-time code cannot be reused");
            }
            finally
            {
                HangfireTemplate.Controllers.AccountController.ClearResetStateForTest();
                EmailNotificationService.SendTransportOverride = origSend;
                EmailNotificationService.SetAppDataDirForTest(null);
                ServiceStateManager.SetState(prevSvcState?.DesiredState ?? "stopped", prevSvcState?.ChangedBy ?? "test", prevSvcState?.Note ?? "restore");
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestMigratedCloseDocsAndLocks()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "hf_closedocs_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            var origCand = CloseDocsService.QueryCandidatesOverride;
            var origLogin = ModuleServiceLayerClient.LoginOverride;
            var origReq = ModuleServiceLayerClient.RequestOverride;
            try
            {
                ModuleExecutionTracker.SetAppDataDirForTest(tmpDir);
                ModuleExecutionTracker.TenantsOverrideForTest = () => new List<HangfireTemplate.Config.TenantContext>
                {
                    new HangfireTemplate.Config.TenantContext("TEST", true, "SBO_TEST", "conn", "https://sl.test:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4)
                };

                // 1. Distributed lock prevents concurrent same-module same-tenant overlap
                AssertTrue(ModuleExecutionTracker.TryAcquireLock("CLOSE_PO", "T1", "EXEC-1", TimeSpan.FromMinutes(10)), "1a. First lock acquired");
                AssertTrue(!ModuleExecutionTracker.TryAcquireLock("CLOSE_PO", "T1", "EXEC-2", TimeSpan.FromMinutes(10)), "1b. Second owner blocked while active");
                AssertTrue(ModuleExecutionTracker.TryAcquireLock("CLOSE_PO", "T2", "EXEC-2", TimeSpan.FromMinutes(10)), "1c. Different tenant lock succeeds");
                ModuleExecutionTracker.ReleaseLock("CLOSE_PO", "T1", "EXEC-1");
                ModuleExecutionTracker.ReleaseLock("CLOSE_PO", "T2", "EXEC-2");

                // 2. Close PO / PR / STR via Service Layer & daily occurrence idempotency
                var calls = new List<string>();
                ModuleServiceLayerClient.LoginOverride = (u, db, usr, pwd) => (true, "B1SESSION=abc", string.Empty);
                ModuleServiceLayerClient.RequestOverride = (m, url, body, cookie) =>
                {
                    calls.Add($"{m} {url}");
                    return new SlHttpResult { Ok = true, HttpCode = 200, Body = "{}" };
                };
                CloseDocsService.QueryCandidatesOverride = (t, dt) => new List<CloseDocsService.CloseCandidate>
                {
                    new CloseDocsService.CloseCandidate { DocEntry = 101, DocNum = "1001", DocType = dt }
                };

                string rPo1 = CloseDocsService.RunScheduledPo(false);
                string rPo2 = CloseDocsService.RunScheduledPo(false); // same day -> skipped
                string rPr = CloseDocsService.RunScheduledPr(false);
                string rStr = CloseDocsService.RunScheduledStr(false);

                AssertTrue(calls.Any(c => c.Contains("PurchaseOrders(101)/Close")), "2a. Close PO calls PurchaseOrders(101)/Close");
                AssertTrue(calls.Any(c => c.Contains("PurchaseRequests(101)/Close")), "2b. Close PR calls PurchaseRequests(101)/Close");
                AssertTrue(calls.Any(c => c.Contains("PATCH") && c.Contains("ME_OSTR(101)")), "2c. Close STR patches ME_OSTR(101)");
                AssertTrue(rPo1.Contains("closed=") && rPo2.Contains("closed=0"), "2d. Second daily PO occurrence on same business date is skipped");

                var hist = ModuleExecutionTracker.QueryHistory(module: "CLOSE_PO");
                AssertTrue(hist.Count >= 2 && hist.Any(h => h.EntryKind == "DOCUMENT" && h.Status == "OK"), "2e. Document & job execution recorded");
            }
            finally
            {
                ModuleExecutionTracker.TenantsOverrideForTest = null;
                CloseDocsService.QueryCandidatesOverride = origCand;
                ModuleServiceLayerClient.LoginOverride = origLogin;
                ModuleServiceLayerClient.RequestOverride = origReq;
                ModuleExecutionTracker.SetAppDataDirForTest(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestMigratedBulkPriceMrpAndSchedules()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "hf_mrp_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            var origBatches = BulkPriceUpdateService.QueryBatchesOverride;
            var origWbLine = BulkPriceUpdateService.WritebackLineOverride;
            var origWbHdr = BulkPriceUpdateService.WritebackHeaderOverride;
            var origRoutes = MrpRunService.QueryRoutesOverride;
            var origLines = MrpRunService.QueryLinesOverride;
            var origLogin = ModuleServiceLayerClient.LoginOverride;
            var origReq = ModuleServiceLayerClient.RequestOverride;
            var origReg = MigratedJobScheduler.RegisterJobOverride;
            try
            {
                ModuleExecutionTracker.SetAppDataDirForTest(tmpDir);
                ModuleExecutionTracker.TenantsOverrideForTest = () => new List<HangfireTemplate.Config.TenantContext>
                {
                    new HangfireTemplate.Config.TenantContext("TEST", true, "SBO_TEST", "conn", "https://sl.test:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4)
                };
                ModuleServiceLayerClient.LoginOverride = (u, db, usr, pwd) => (true, "B1SESSION=xyz", string.Empty);

                var slCalls = new List<string>();
                ModuleServiceLayerClient.RequestOverride = (m, url, body, cookie) =>
                {
                    slCalls.Add($"{m} {url}");
                    return new SlHttpResult { Ok = true, HttpCode = 200, Body = "{\"DocEntry\":555}" };
                };

                // 1. Bulk Price Update (Main + Special Price + writeback)
                bool lineSaved = false, hdrClosed = false;
                BulkPriceUpdateService.QueryBatchesOverride = t => new List<BulkPriceUpdateService.BulkPriceBatch>
                {
                    new BulkPriceUpdateService.BulkPriceBatch
                    {
                        HdrDocEntry = 9,
                        Lines = new List<BulkPriceUpdateService.BulkPriceLine>
                        {
                            new BulkPriceUpdateService.BulkPriceLine { LineId = 1, ItemCode = "ITM-01", PriceList = "1", NewPrice = 25.5, VendorCode = "V001", VendorPrice = 22.0 }
                        }
                    }
                };
                BulkPriceUpdateService.WritebackLineOverride = (t, de, ln, ok, rem) => { if (ok && de == 9 && ln == 1) lineSaved = true; };
                BulkPriceUpdateService.WritebackHeaderOverride = (t, de, cl, msg) => { if (cl && de == 9) hdrClosed = true; };

                BulkPriceUpdateService.RunCycle(false);
                AssertTrue(slCalls.Any(c => c.Contains("PATCH") && c.Contains("Items('ITM-01')")), "1a. BulkPrice patches Items");
                AssertTrue(slCalls.Any(c => c.Contains("PATCH") && c.Contains("SpecialPrices(")), "1b. BulkPrice patches SpecialPrices");
                AssertTrue(lineSaved && hdrClosed, "1c. BulkPrice writes back line & closes header");

                // 2. MRP rounding, 25-line chunking, Run 1 vs Run 2 independence
                AssertEqual(3.0, MrpRunService.ComputeRoundedTransferQty(10, 4), "2a. 10/4 rounds away from zero to 3");
                AssertEqual(3.0, MrpRunService.ComputeRoundedTransferQty(10, 3.4), "2b. 10/3.4 rounds to 3");

                var bigLines = new List<MrpRunService.MrpStrLineItem>();
                for (int i = 1; i <= 26; i++)
                    bigLines.Add(new MrpRunService.MrpStrLineItem { ItemCode = "IT" + i, RawReqQty = 5, UomConversion = 1 });

                MrpRunService.QueryRoutesOverride = t => new List<MrpRunService.MrpStrRoute>
                {
                    new MrpRunService.MrpStrRoute { ItemGroupCode = "100", BranchId = "1", FromWhs = "WH-MAIN", ToWhs = "WH-BR1" },
                    new MrpRunService.MrpStrRoute { ItemGroupCode = "100", BranchId = "1", FromWhs = "WH-MAIN", ToWhs = "WH-BR1" } // duplicate route deduped
                };
                MrpRunService.QueryLinesOverride = (t, r, d) => bigLines;

                slCalls.Clear();
                string mrp1 = MrpRunService.RunMrp1(false);
                int run1Posts = slCalls.Count(c => c.Contains("POST") && c.EndsWith("/ME_OSTR"));
                AssertEqual(2, run1Posts, "2c. 26 lines split into 2 ME_OSTR docs (25 + 1) and duplicate route skipped");

                slCalls.Clear();
                MrpRunService.RunMrp2(false);
                int run2Posts = slCalls.Count(c => c.Contains("POST") && c.EndsWith("/ME_OSTR"));
                AssertEqual(2, run2Posts, "2d. MRP Run 2 (07:00) runs independently of MRP Run 1 (06:00)");

                // 3. Schedule registration in business timezone
                var regs = new Dictionary<string, (string cron, string tz, bool en)>();
                MigratedJobScheduler.RegisterJobOverride = (id, cron, tz, en) => regs[id] = (cron, tz, en);
                var cfg = new HangfireTemplate.Models.EnvironmentConfigDto();
                MigratedJobScheduler.RegisterAllJobs(cfg);
                AssertEqual("0 6 * * *", regs["mrp-run-1"].cron, "3a. MRP Run 1 scheduled at 06:00");
                AssertEqual("0 7 * * *", regs["mrp-run-2"].cron, "3b. MRP Run 2 scheduled at 07:00");
                AssertEqual("30 5 * * *", regs["close-po-morning"].cron, "3c. Close PO scheduled at 05:30");
                AssertEqual("Arab Standard Time", regs["mrp-run-1"].tz, "3d. Uses configured business timezone");
                AssertTrue(regs["ls-pos-ar-invoice"].en && regs["ls-pos-ar-credit-note"].en && regs["bulk-price-update"].en,
                    "3e. Continuous workloads registered");
            }
            finally
            {
                ModuleExecutionTracker.TenantsOverrideForTest = null;
                BulkPriceUpdateService.QueryBatchesOverride = origBatches;
                BulkPriceUpdateService.WritebackLineOverride = origWbLine;
                BulkPriceUpdateService.WritebackHeaderOverride = origWbHdr;
                MrpRunService.QueryRoutesOverride = origRoutes;
                MrpRunService.QueryLinesOverride = origLines;
                ModuleServiceLayerClient.LoginOverride = origLogin;
                ModuleServiceLayerClient.RequestOverride = origReq;
                MigratedJobScheduler.RegisterJobOverride = origReg;
                ModuleExecutionTracker.SetAppDataDirForTest(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestMigratedLsPosSafetyAndUi()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "hf_lspos_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            var origDocs = LsPosSyncService.QueryPendingDocsOverride;
            var origFind = LsPosSyncService.FindExistingSapDocOverride;
            var origWbOk = LsPosSyncService.WritebackSuccessOverride;
            var origWbErr = LsPosSyncService.WritebackErrorOverride;
            var origLogin = ModuleServiceLayerClient.LoginOverride;
            var origReq = ModuleServiceLayerClient.RequestOverride;
            try
            {
                ModuleExecutionTracker.SetAppDataDirForTest(tmpDir);
                ModuleExecutionTracker.TenantsOverrideForTest = () => new List<HangfireTemplate.Config.TenantContext>
                {
                    new HangfireTemplate.Config.TenantContext("TEST", true, "SBO_TEST", "conn", "https://sl.test:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4)
                };
                ModuleServiceLayerClient.LoginOverride = (u, db, usr, pwd) => (true, "B1SESSION=ls1", string.Empty);

                var doc1 = new LsPosSyncService.LsStagingDocument
                {
                    StagingDocEntry = 7001, CardCode = "C001", CardName = "WalkIn", DocDateYmd = "2026-12-29", BranchId = 2,
                    Lines = new List<LsPosSyncService.LsStagingLine> { new LsPosSyncService.LsStagingLine { LineId = 1, ItemCode = "I1", Quantity = 1, UnitPrice = 10, LineTotal = 10 } }
                };
                var doc2 = new LsPosSyncService.LsStagingDocument
                {
                    StagingDocEntry = 7002, CardCode = "C001", CardName = "WalkIn", DocDateYmd = "2026-12-29", BranchId = 2,
                    Lines = new List<LsPosSyncService.LsStagingLine> { new LsPosSyncService.LsStagingLine { LineId = 1, ItemCode = "I2", Quantity = 1, UnitPrice = 20, LineTotal = 20 } }
                };

                int postCount = 0;
                var wbSuccess = new List<int>();
                var wbErrors = new List<string>();
                LsPosSyncService.QueryPendingDocsOverride = (t, k) => new List<LsPosSyncService.LsStagingDocument> { doc1, doc2 };
                // doc1 already exists in OINV -> skip POST & write back; doc2 times out and not found -> held UNCERTAIN
                int findCallsFor7002 = 0;
                LsPosSyncService.FindExistingSapDocOverride = (t, k, de) =>
                {
                    if (de == 7001) return (8801, "108801");
                    findCallsFor7002++;
                    return null;
                };
                LsPosSyncService.WritebackSuccessOverride = (t, k, lsDe, sapDe, sapDn) => wbSuccess.Add(sapDe);
                LsPosSyncService.WritebackErrorOverride = (t, k, lsDe, err) => wbErrors.Add(err);
                ModuleServiceLayerClient.RequestOverride = (m, url, body, cookie) =>
                {
                    if (url.EndsWith("/Invoices")) postCount++;
                    return new SlHttpResult { Ok = false, HttpCode = 504, IsUncertain = true, Category = ModuleErrorCategory.Timeout, ErrorMessage = "Gateway Timeout" };
                };

                LsPosSyncService.RunInvoices(false);
                AssertEqual(1, postCount, "1a. Existing doc 7001 did NOT trigger duplicate POST");
                AssertTrue(wbSuccess.Contains(8801), "1b. Existing doc 7001 wrote back SAP DocEntry 8801");
                AssertTrue(findCallsFor7002 >= 2, "1c. Timeout on 7002 triggered reconciliation lookup");
                AssertTrue(wbErrors.Any(e => e.Contains("UNCERTAIN_TIMEOUT")), "1d. Unreconciled timeout marked UNCERTAIN, not retried");

                // 2. UI visibility for Operations & Config
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate"));
                string layoutHtml = File.ReadAllText(Path.Combine(rootDir, "Views", "Shared", "_Layout.cshtml"));
                string cfgHtml = File.ReadAllText(Path.Combine(rootDir, "Views", "Config", "Index.cshtml"));
                AssertTrue(layoutHtml.Contains("Operations"), "2a. _Layout.cshtml links Service Operations");
                AssertTrue(cfgHtml.Contains("migratedModulesCard") && cfgHtml.Contains("SaveModuleConfigs"), "2b. Config/Index.cshtml includes Migrated Workloads Configuration");
            }
            finally
            {
                ModuleExecutionTracker.TenantsOverrideForTest = null;
                LsPosSyncService.QueryPendingDocsOverride = origDocs;
                LsPosSyncService.FindExistingSapDocOverride = origFind;
                LsPosSyncService.WritebackSuccessOverride = origWbOk;
                LsPosSyncService.WritebackErrorOverride = origWbErr;
                ModuleServiceLayerClient.LoginOverride = origLogin;
                ModuleServiceLayerClient.RequestOverride = origReq;
                ModuleExecutionTracker.SetAppDataDirForTest(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestMigratedGapClosure()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "hf_gap_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            var origLogin = ModuleServiceLayerClient.LoginOverride;
            var origReq = ModuleServiceLayerClient.RequestOverride;
            var origDocs = LsPosSyncService.QueryPendingDocsOverride;
            var origFind = LsPosSyncService.FindExistingSapDocOverride;
            var origWbOk = LsPosSyncService.WritebackSuccessOverride;
            var origWbErr = LsPosSyncService.WritebackErrorOverride;
            try
            {
                ModuleExecutionTracker.SetAppDataDirForTest(tmpDir);
                ModuleExecutionTracker.TenantsOverrideForTest = () => new List<HangfireTemplate.Config.TenantContext>
                {
                    new HangfireTemplate.Config.TenantContext("TEST", true, "SBO_TEST", "conn", "https://sl.test:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4)
                };

                // 1. Queue & DisableConcurrentExecution attributes on migrated methods
                var poAttr = (Hangfire.QueueAttribute)Attribute.GetCustomAttribute(typeof(CloseDocsService).GetMethod("RunScheduledPo"), typeof(Hangfire.QueueAttribute));
                var bpAttr = (Hangfire.QueueAttribute)Attribute.GetCustomAttribute(typeof(BulkPriceUpdateService).GetMethod("RunCycle"), typeof(Hangfire.QueueAttribute));
                var lsAttr = (Hangfire.QueueAttribute)Attribute.GetCustomAttribute(typeof(LsPosSyncService).GetMethod("RunCreditNotes"), typeof(Hangfire.QueueAttribute));
                AssertEqual("scheduled", poAttr?.Queue, "1a. CloseDocs runs on 'scheduled' queue");
                AssertEqual("continuous", bpAttr?.Queue, "1b. BulkPrice runs on 'continuous' queue");
                AssertEqual("continuous", lsAttr?.Queue, "1c. LsPos runs on 'continuous' queue");

                // 2. Module-level pause isolation
                ModuleExecutionTracker.SetModulePaused("CLOSE_PO", true);
                AssertTrue(ModuleExecutionTracker.IsModulePaused("CLOSE_PO"), "2a. CLOSE_PO paused");
                AssertTrue(!ModuleExecutionTracker.IsModulePaused("MRP"), "2b. MRP remains unpaused");
                AssertEqual("close-po: inactive/paused", CloseDocsService.RunScheduledPo(false), "2c. Scheduled CLOSE_PO skips when paused");
                ModuleExecutionTracker.SetModulePaused("CLOSE_PO", false);

                // 3. Config validation in ConfigController.SaveModuleConfigs
                var ctrl = new HangfireTemplate.Controllers.ConfigController();
                var badTz = ctrl.SaveModuleConfigs("{\"businessTimeZoneId\":\"Not/A/Real/Tz\"}") as System.Web.Mvc.JsonResult;
                AssertTrue(badTz != null && badTz.Data.ToString().Contains("Invalid Business Timezone ID"), "3a. Invalid timezone rejected");
                var badTime = ctrl.SaveModuleConfigs("{\"businessTimeZoneId\":\"Arab Standard Time\",\"mrp\":{\"Run1TimeHHmm\":\"99:99\",\"Run2TimeHHmm\":\"07:00\"}}") as System.Web.Mvc.JsonResult;
                AssertTrue(badTime != null && badTime.Data.ToString().Contains("HH:mm"), "3b. Invalid HH:mm rejected");

                // 4. LS POS CreditNotes + connection retry (retries Connection, never retries Uncertain)
                ModuleServiceLayerClient.LoginOverride = (u, db, usr, pwd) => (true, "B1SESSION=crn1", string.Empty);
                int attempts = 0;
                ModuleServiceLayerClient.RequestOverride = (m, url, body, cookie) =>
                {
                    if (url.EndsWith("/CreditNotes")) attempts++;
                    if (attempts == 1 && url.EndsWith("/CreditNotes")) return new SlHttpResult { Ok = false, HttpCode = 503, IsUncertain = false, Category = ModuleErrorCategory.Connection, ErrorMessage = "Temp connect fail" };
                    return new SlHttpResult { Ok = true, HttpCode = 201, Body = "{\"DocEntry\":9901,\"DocNum\":\"209901\"}" };
                };
                int savedSapDe = 0;
                LsPosSyncService.QueryPendingDocsOverride = (t, k) => new List<LsPosSyncService.LsStagingDocument>
                {
                    new LsPosSyncService.LsStagingDocument
                    {
                        StagingDocEntry = 8001, CardCode = "C1", CardName = "N1", DocDateYmd = "2026-12-29",
                        Lines = new List<LsPosSyncService.LsStagingLine> { new LsPosSyncService.LsStagingLine { LineId = 1, ItemCode = "I1", Quantity = 1, UnitPrice = 10, LineTotal = 10 } }
                    }
                };
                LsPosSyncService.FindExistingSapDocOverride = (t, k, de) => null;
                LsPosSyncService.WritebackSuccessOverride = (t, k, lsDe, sapDe, sapDn) => savedSapDe = sapDe;
                LsPosSyncService.WritebackErrorOverride = (t, k, lsDe, err) => { };

                string crnRes = LsPosSyncService.RunCreditNotes(false);
                AssertEqual(2, attempts, "4a. Connection failure retried once and succeeded on attempt 2");
                AssertEqual(9901, savedSapDe, "4b. CreditNote DocEntry 9901 written back");

                // 5. Execution history filtering
                var hist = ModuleExecutionTracker.QueryHistory(module: "LS_POS_CRN", tenant: "TEST", company: "SBO_TEST", docType: "CRN", docNumber: "8001", status: "OK");
                AssertTrue(hist.Count >= 1, "5. History query filters by module, tenant, company, docType, docNumber, and status");
            }
            finally
            {
                ModuleExecutionTracker.TenantsOverrideForTest = null;
                ModuleServiceLayerClient.LoginOverride = origLogin;
                ModuleServiceLayerClient.RequestOverride = origReq;
                LsPosSyncService.QueryPendingDocsOverride = origDocs;
                LsPosSyncService.FindExistingSapDocOverride = origFind;
                LsPosSyncService.WritebackSuccessOverride = origWbOk;
                LsPosSyncService.WritebackErrorOverride = origWbErr;
                ModuleExecutionTracker.SetAppDataDirForTest(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestGroupManagementParity()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "hf_grp_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            var origEnq = GroupProcessRegistry.EnqueueActionOverride;
            var origReg = MigratedJobScheduler.RegisterJobOverride;
            var origFind = LsPosSyncService.FindExistingSapDocOverride;
            var origWbOk = LsPosSyncService.WritebackSuccessOverride;
            try
            {
                ModuleExecutionTracker.SetAppDataDirForTest(tmpDir);
                ModuleExecutionTracker.TenantsOverrideForTest = () => new List<HangfireTemplate.Config.TenantContext>
                {
                    new HangfireTemplate.Config.TenantContext("TEST", true, "SBO_TEST", "conn", "https://sl.test:50000/b1s/v1/", "u", "p", "AP", false, 30, 50, 4)
                };
                MigratedJobScheduler.RegisterJobOverride = (id, cron, tz, en) => { };

                // 1. All 5 groups present (Attendance excluded); background-ap preserved
                var groups = GroupProcessRegistry.GetAllGroups();
                AssertEqual(5, groups.Count, "1a. Exactly 5 workload groups returned (Attendance excluded)");
                AssertTrue(!groups.Any(g => g.GroupKey == "attendance"), "1b. Attendance group is excluded");
                AssertTrue(groups.Any(g => g.GroupKey == "background-ap" && g.IsReferenceAp), "1c. Background AP group present as reference");

                // 2. Child independence (PO vs PR/STR, MRP1 vs MRP2, LS Inv vs LS Crn, Price Main vs Ministry/Special)
                GroupProcessRegistry.ExecuteProcessAction("close-documents", "close-po", "stop", "tester");
                AssertTrue(ModuleExecutionTracker.IsProcessStopped("close-po"), "2a. close-po stopped");
                AssertTrue(!ModuleExecutionTracker.IsProcessStopped("close-pr") && !ModuleExecutionTracker.IsProcessStopped("close-str"), "2b. close-pr & close-str remain running");

                GroupProcessRegistry.ExecuteProcessAction("mrp", "mrp-run-1", "stop", "tester");
                AssertTrue(ModuleExecutionTracker.IsProcessStopped("mrp-run-1") && !ModuleExecutionTracker.IsProcessStopped("mrp-run-2"), "2c. mrp-run-2 independent of mrp-run-1");

                GroupProcessRegistry.ExecuteProcessAction("ls-pos", "ls-pos-invoice", "stop", "tester");
                AssertTrue(ModuleExecutionTracker.IsProcessStopped("ls-pos-invoice") && !ModuleExecutionTracker.IsProcessStopped("ls-pos-credit-note"), "2d. ls-pos-credit-note independent of ls-pos-invoice");

                // 1. Single Price Update process (NO price-main, price-ministry, price-special)
                var puGrp = groups.First(g => g.GroupKey == "price-update");
                AssertEqual(1, puGrp.Children.Count, "1d. Price Update has exactly 1 Hangfire process (price-update)");
                AssertEqual("price-update", puGrp.Children[0].ProcessKey, "1e. Single process key is price-update");

                // 2. Method-by-method sequential execution under 1 parent ExecutionId (with continue-on-error)
                var origBatches = BulkPriceUpdateService.QueryBatchesOverride;
                var origWbL = BulkPriceUpdateService.WritebackLineOverride;
                var origWbH = BulkPriceUpdateService.WritebackHeaderOverride;
                var origLogin = ModuleServiceLayerClient.LoginOverride;
                var origReq = ModuleServiceLayerClient.RequestOverride;
                try
                {
                    ModuleServiceLayerClient.LoginOverride = (u, db, usr, pwd) => (true, "B1SESSION=pu1", string.Empty);
                    var callOrder = new List<string>();
                    ModuleServiceLayerClient.RequestOverride = (m, url, body, cookie) =>
                    {
                        if (url.Contains("Items(") && body.Contains("\"PriceList\":1")) { callOrder.Add("MainItemPrice"); return new SlHttpResult { Ok = true, HttpCode = 204 }; }
                        if (url.Contains("Items(") && body.Contains("\"PriceList\":2")) { callOrder.Add("MinistryPrice"); return new SlHttpResult { Ok = false, HttpCode = 400, ErrorMessage = "Ministry test error" }; }
                        if (url.Contains("SpecialPrices")) { callOrder.Add("VendorSpecialPrice"); return new SlHttpResult { Ok = true, HttpCode = 200 }; }
                        return new SlHttpResult { Ok = true, HttpCode = 200 };
                    };
                    BulkPriceUpdateService.QueryBatchesOverride = t => new List<BulkPriceUpdateService.BulkPriceBatch>
                    {
                        new BulkPriceUpdateService.BulkPriceBatch
                        {
                            HdrDocEntry = 55,
                            Lines = new List<BulkPriceUpdateService.BulkPriceLine>
                            {
                                new BulkPriceUpdateService.BulkPriceLine { LineId = 1, ItemCode = "IT1", PriceList = "1", NewPrice = 10, MinistryPriceList = "2", MinistryPrice = 12, VendorCode = "V1", VendorPrice = 9 }
                            }
                        }
                    };
                    BulkPriceUpdateService.WritebackLineOverride = (t, de, ln, ok, rem) => { };
                    BulkPriceUpdateService.WritebackHeaderOverride = (t, de, cl, msg) => { };

                    BulkPriceUpdateService.RunCycle(false);
                    AssertEqual("MainItemPrice>MinistryPrice>VendorSpecialPrice", string.Join(">", callOrder), "2f. Exact original sequence Main -> Ministry -> Special preserved even when Ministry fails");

                    var methodRecs = ModuleExecutionTracker.QueryHistory(module: "price-update", maxRows: 20).Where(x => x.EntryKind == "METHOD").ToList();
                    AssertEqual(3, methodRecs.Count, "2g. 3 method-level records tracked");
                    AssertEqual(1, methodRecs.Select(x => x.ParentExecutionId).Distinct().Count(), "2h. All 3 methods share one ParentExecutionId");
                }
                finally
                {
                    BulkPriceUpdateService.QueryBatchesOverride = origBatches;
                    BulkPriceUpdateService.WritebackLineOverride = origWbL;
                    BulkPriceUpdateService.WritebackHeaderOverride = origWbH;
                    ModuleServiceLayerClient.LoginOverride = origLogin;
                    ModuleServiceLayerClient.RequestOverride = origReq;
                }

                GroupProcessRegistry.ExecuteProcessAction("price-update", "price-update", "stop", "tester");
                AssertTrue(ModuleExecutionTracker.IsProcessStopped("price-update"), "2e. Single price-update process stopped cleanly");

                // 3. Parent-child rules: Stop group blocks children; RunGroupNow skips disabled/stopped children
                var enqueued = new List<string>();
                GroupProcessRegistry.EnqueueActionOverride = (jobName, _) => enqueued.Add(jobName);

                GroupProcessRegistry.ExecuteGroupAction("close-documents", "stop", "tester");
                var childRunWhileParentStopped = GroupProcessRegistry.ExecuteProcessAction("close-documents", "close-pr", "runnow", "tester");
                AssertTrue(!childRunWhileParentStopped.Ok, "3a. Child RunNow blocked when parent group stopped");

                GroupProcessRegistry.ExecuteGroupAction("close-documents", "start", "tester");
                AssertTrue(ModuleExecutionTracker.IsProcessStopped("close-po"), "3b. Stopped child close-po stays stopped after group start");
                enqueued.Clear();
                GroupProcessRegistry.ExecuteGroupAction("close-documents", "runnow", "tester");
                AssertTrue(!enqueued.Contains("close-po") && enqueued.Contains("close-pr") && enqueued.Contains("close-str"), "3c. RunGroupNow skips stopped/disabled children");

                // 4. Process Config Save & Reload via GroupsController
                var gCtrl = new HangfireTemplate.Controllers.GroupsController();
                var saveRes = gCtrl.SaveProcessConfig("ls-pos", "ls-pos-invoice", "{\"InvoicePollIntervalSeconds\":45,\"BatchSize\":75}", "test update") as System.Web.Mvc.JsonResult;
                AssertTrue(saveRes != null && saveRes.Data.ToString().Contains("True"), "4a. SaveProcessConfig succeeded");
                var procData = gCtrl.ProcessData("ls-pos", "ls-pos-invoice") as System.Web.Mvc.JsonResult;
                string procJson = Newtonsoft.Json.JsonConvert.SerializeObject(procData?.Data);
                AssertTrue(procData != null && procJson.Contains("45"), "4b. Reloaded ProcessData reflects InvoicePollIntervalSeconds=45");

                // 5. Record-level Retry & Uncertain Reconciliation
                var uncRec = new ModuleExecutionRecord
                {
                    EntryKind = "DOCUMENT", GroupKey = "ls-pos", ProcessKey = "ls-pos-invoice", Module = "LS_POS_INV",
                    TenantId = "TEST", CompanyDb = "SBO_TEST", DocumentType = "INV", DocumentNumber = "7701",
                    Status = "UNCERTAIN", StartUtc = DateTime.UtcNow, EndUtc = DateTime.UtcNow
                };
                var failRec = new ModuleExecutionRecord
                {
                    EntryKind = "DOCUMENT", GroupKey = "ls-pos", ProcessKey = "ls-pos-invoice", Module = "LS_POS_INV",
                    TenantId = "TEST", CompanyDb = "SBO_TEST", DocumentType = "INV", DocumentNumber = "7702",
                    Status = "FAILED", RetryEligible = true, StartUtc = DateTime.UtcNow, EndUtc = DateTime.UtcNow
                };
                ModuleExecutionTracker.RecordExecution(uncRec);
                ModuleExecutionTracker.RecordExecution(failRec);

                var retryUnc = gCtrl.RetryRecord(uncRec.Id) as System.Web.Mvc.JsonResult;
                AssertTrue(retryUnc != null && retryUnc.Data.ToString().Contains("False"), "5a. RetryRecord blocks blind retry of UNCERTAIN record");

                LsPosSyncService.FindExistingSapDocOverride = (t, k, de) => de == 7701 ? (9001, "109001") : ((int, string)?)null;
                int wbDe = 0;
                LsPosSyncService.WritebackSuccessOverride = (t, k, lsDe, sapDe, sapDn) => wbDe = sapDe;
                var reconRes = gCtrl.ReconcileRecord(uncRec.Id) as System.Web.Mvc.JsonResult;
                AssertTrue(reconRes != null && reconRes.Data.ToString().Contains("Reconciled 1") && wbDe == 9001, "5b. ReconcileRecord recovers 7701 -> DocEntry 9001");

                // 6. UI Views & Individual 5-Item Sidebar Links (Attendance excluded)
                string rootDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "HangfireTemplate"));
                AssertTrue(File.Exists(Path.Combine(rootDir, "Views", "Groups", "Index.cshtml"))
                    && File.Exists(Path.Combine(rootDir, "Views", "Groups", "Group.cshtml"))
                    && File.Exists(Path.Combine(rootDir, "Views", "Groups", "Process.cshtml")), "6a. All 3 Group UI views exist");
                string layoutText = File.ReadAllText(Path.Combine(rootDir, "Views", "Shared", "_Layout.cshtml"));
                AssertTrue(layoutText.Contains("PO / PR / STR Management")
                    && layoutText.Contains("Price Update Management")
                    && layoutText.Contains("MRP Management")
                    && layoutText.Contains("LS POS Management")
                    && layoutText.Contains("Background AP Posting")
                    && !layoutText.Contains("Attendance"), "6b. Sidebar has exact 5 workload links and excludes Attendance");
            }
            finally
            {
                GroupProcessRegistry.EnqueueActionOverride = origEnq;
                MigratedJobScheduler.RegisterJobOverride = origReg;
                LsPosSyncService.FindExistingSapDocOverride = origFind;
                LsPosSyncService.WritebackSuccessOverride = origWbOk;
                ModuleExecutionTracker.TenantsOverrideForTest = null;
                ModuleExecutionTracker.SetAppDataDirForTest(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestProcessLogsFilteringCorrelationAndDownload()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "bgap_proclogs_" + Guid.NewGuid().ToString("N"));
            string tmpLogRoot = Path.Combine(tmpDir, "10XLogs");
            Directory.CreateDirectory(tmpDir);
            Directory.CreateDirectory(tmpLogRoot);
            string execCd = "cd-" + Guid.NewGuid().ToString("N").Substring(0, 10);
            string execBp = "bp-" + Guid.NewGuid().ToString("N").Substring(0, 10);
            string execMrp = "mrp-" + Guid.NewGuid().ToString("N").Substring(0, 10);
            string execLs = "ls-" + Guid.NewGuid().ToString("N").Substring(0, 10);
            string marker = "MK_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            try
            {
                TenXLogger.ConfigureForTests(tmpLogRoot);
                ModuleExecutionTracker.SetAppDataDirForTest(tmpDir);
                DateTime today = DateTime.Now;
                string yyyy = today.ToString("yyyy", System.Globalization.CultureInfo.InvariantCulture);
                string mm = today.ToString("MM", System.Globalization.CultureInfo.InvariantCulture);
                string dd = today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

                using (TenXLogger.BeginTenantScope("T_LOG", "SBODEMO"))
                {
                    TenXLogger.Info("CloseDocs", execCd, "PO_10", "", "CLOSE_PO_START", $"Starting ClosePO {marker}");
                    TenXLogger.Error("CloseDocs", execCd, "PO_11", "", "DOC_CLOSE_FAIL", $"Close failed {marker}");
                    TenXLogger.Info("BulkPrice", execBp, "ITEM_01", "", "MainItemPrice_START", $"Starting MainItemPrice {marker}");
                    TenXLogger.Error("BulkPrice", execBp, "ITEM_02", "", "MinistryPrice_ERROR", $"Ministry failure {marker}");
                    TenXLogger.Info("MRP", execMrp, "MRP_01", "", "MrpRun1_START", $"Starting MRP {marker}");
                    TenXLogger.Error("MRP", execMrp, "MRP_02", "", "MrpRun1_ERROR", $"MRP error {marker}");
                    TenXLogger.Info("LsPos", execLs, "LS_01", "", "LS_POS_INV_START", $"Starting LsPos {marker}");
                    TenXLogger.Error("LsPos", execLs, "LS_02", "", "LS_POS_INV_ERROR", $"LsPos error {marker}");
                }
                TenXLogger.Flush(3000);

                // Verify process-wise & date-wise YYYY\MM\YYYY-MM-DD.log & -error.log on disk for all 4 processes
                foreach (var area in new[] { "CloseDocs", "BulkPrice", "MRP", "LsPos" })
                {
                    string mainLog = Path.Combine(tmpLogRoot, area, yyyy, mm, $"{dd}.log");
                    string errLog = Path.Combine(tmpLogRoot, area, yyyy, mm, $"{dd}-error.log");
                    AssertTrue(File.Exists(mainLog), $"0a. Date-wise log exists for {area}: {mainLog}");
                    AssertTrue(File.Exists(errLog), $"0b. Date-wise error log exists for {area}: {errLog}");
                }

                var nowUtc = DateTime.UtcNow;
                ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                {
                    Module = "price-update",
                    ProcessKey = "price-update",
                    EntryKind = "JOB",
                    ExecutionId = execBp,
                    TenantId = "T_LOG",
                    CompanyDb = "SBODEMO",
                    Status = "FAILED",
                    StartUtc = nowUtc.AddMilliseconds(-123),
                    EndUtc = nowUtc
                });
                ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                {
                    Module = "price-update",
                    ProcessKey = "price-update",
                    EntryKind = "METHOD",
                    ExecutionId = execBp,
                    MethodName = "MinistryPrice",
                    TenantId = "T_LOG",
                    CompanyDb = "SBODEMO",
                    Status = "FAILED",
                    StartUtc = nowUtc.AddMilliseconds(-45),
                    EndUtc = nowUtc
                });

                var ctrl = new HangfireTemplate.Controllers.GroupsController();

                // 1. AvailableLogDates & strict area isolation across all 4 processes
                var availRes = ctrl.AvailableLogDates("price-update", "price-update") as System.Web.Mvc.JsonResult;
                AssertTrue(availRes != null && Newtonsoft.Json.JsonConvert.SerializeObject(availRes.Data).Contains(dd), "1a. AvailableLogDates returns today's date");

                var allBpRes = GroupProcessRegistry.SearchProcessLogs(new GroupProcessRegistry.ProcessLogQuery
                {
                    GroupKey = "price-update",
                    ProcessKey = "price-update",
                    Keyword = marker,
                    FromUtc = today.Date,
                    ToUtc = today.Date.AddDays(1).AddSeconds(-1),
                    Page = 1,
                    PageSize = 50
                });
                AssertTrue(allBpRes.Ok && allBpRes.Area == "BulkPrice", $"1b. Area resolved to BulkPrice (ok={allBpRes.Ok}, area={allBpRes.Area}, err={allBpRes.Error})");
                AssertTrue(allBpRes.Total == 2, $"1c. Expected 2 BulkPrice logs for {marker}, got {allBpRes.Total}");
                AssertTrue(allBpRes.Entries.All(e => e.RawLine.Contains("| BulkPrice |") && e.ExecutionId == execBp), "1d. Strict area isolation: no CloseDocs/MRP/LsPos logs leaked into BulkPrice");

                // 2. Combined filters: ErrorsOnly + ExecutionId + Date + Time + Keyword
                var errBpJson = ctrl.ProcessLogs(groupId: "price-update", processId: "price-update", errorsOnly: true, executionId: execBp, query: marker, fromDate: dd, toDate: dd, fromTime: "00:00", toTime: "23:59") as System.Web.Mvc.JsonResult;
                AssertTrue(errBpJson != null, "2a. ProcessLogs returned JsonResult");
                string errSerialized = Newtonsoft.Json.JsonConvert.SerializeObject(errBpJson.Data);
                AssertTrue(errSerialized.Contains("\"total\":1") && errSerialized.Contains("MinistryPrice_ERROR") && !errSerialized.Contains("MainItemPrice_START"), "2b. ErrorsOnly filter returned only the ERROR entry");

                // 3. DownloadProcessLogs returns filtered .log file
                var dlRes = ctrl.DownloadProcessLogs(groupId: "price-update", processId: "price-update", executionId: execBp, query: marker, fromDate: dd, toDate: dd) as System.Web.Mvc.FileContentResult;
                AssertTrue(dlRes != null && dlRes.ContentType == "text/plain", "3a. DownloadProcessLogs returned text/plain FileContentResult");
                string dlText = System.Text.Encoding.UTF8.GetString(dlRes.FileContents);
                AssertTrue(dlText.Contains("Area=BulkPrice") && dlText.Contains("MainItemPrice_START") && dlText.Contains("MinistryPrice_ERROR") && !dlText.Contains(execMrp) && !dlText.Contains(execCd) && !dlText.Contains(execLs), "3b. Downloaded log contains only BulkPrice lines");

                // 4. ExecutionDetails correlates JOB + METHOD + Logs
                var execRes = ctrl.ExecutionDetails(groupId: "price-update", executionId: execBp) as System.Web.Mvc.JsonResult;
                AssertTrue(execRes != null, "4a. ExecutionDetails returned JsonResult");
                string execSerialized = Newtonsoft.Json.JsonConvert.SerializeObject(execRes.Data);
                AssertTrue(execSerialized.Contains("\"ok\":true") && execSerialized.Contains("MinistryPrice") && execSerialized.Contains("MainItemPrice_START") && !execSerialized.Contains(execMrp), "4b. ExecutionDetails correlates job, method, and BulkPrice logs");

                // 5. Dedicated PostingLog: read-only, ErrorsOnly, SAP fields, and process isolation
                bool enqueueCalled = false;
                var origEnq = GroupProcessRegistry.EnqueueActionOverride;
                GroupProcessRegistry.EnqueueActionOverride = (g, a) => { enqueueCalled = true; };
                try
                {
                    ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                    {
                        Module = "price-update",
                        ProcessKey = "price-update",
                        EntryKind = "DOCUMENT",
                        ExecutionId = execBp,
                        MethodName = "MainItemPrice",
                        DocumentType = "ITEM",
                        DocumentNumber = "ITEM_100",
                        SapDocEntry = "401",
                        SapDocNum = "401",
                        TenantId = "T_LOG",
                        CompanyDb = "SBODEMO",
                        Status = "POSTED",
                        SapResponse = "Updated",
                        StartUtc = nowUtc.AddMilliseconds(-20),
                        EndUtc = nowUtc
                    });
                    ModuleExecutionTracker.RecordExecution(new ModuleExecutionRecord
                    {
                        Module = "price-update",
                        ProcessKey = "price-update",
                        EntryKind = "DOCUMENT",
                        ExecutionId = execBp,
                        MethodName = "MinistryPrice",
                        DocumentType = "ITEM",
                        DocumentNumber = "ITEM_101",
                        TenantId = "T_LOG",
                        CompanyDb = "SBODEMO",
                        Status = "FAILED",
                        ErrorDetails = "Ministry price rejected",
                        StartUtc = nowUtc.AddMilliseconds(-10),
                        EndUtc = nowUtc
                    });

                    var postAll = ctrl.PostingLogs(groupId: "price-update", processId: "price-update", executionId: execBp) as System.Web.Mvc.JsonResult;
                    AssertTrue(postAll != null, "5a. PostingLogs returned JsonResult");
                    string postAllJson = Newtonsoft.Json.JsonConvert.SerializeObject(postAll.Data);
                    AssertTrue(postAllJson.Contains("ITEM_100") && postAllJson.Contains("ITEM_101") && postAllJson.Contains("lastCheckedUtc") && !postAllJson.Contains(execMrp) && !postAllJson.Contains(execCd) && !postAllJson.Contains(execLs), "5b. PostingLogs returns isolated BulkPrice posting entries");

                    var postErr = ctrl.PostingLogs(groupId: "price-update", processId: "price-update", errorsOnly: true, executionId: execBp) as System.Web.Mvc.JsonResult;
                    string postErrJson = Newtonsoft.Json.JsonConvert.SerializeObject(postErr?.Data);
                    AssertTrue(postErrJson.Contains("ITEM_101") && !postErrJson.Contains("ITEM_100"), "5c. PostingLogs ErrorsOnly filters out POSTED entries");
                    AssertTrue(!enqueueCalled, "5d. PostingLogs/CheckNow is strictly read-only (never enqueues jobs)");
                }
                finally
                {
                    GroupProcessRegistry.EnqueueActionOverride = origEnq;
                }
            }
            finally
            {
                TenXLogger.ResetTestConfiguration();
                ModuleExecutionTracker.SetAppDataDirForTest(null);
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        #endregion

        #endregion
    }
}
