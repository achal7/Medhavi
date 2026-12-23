// Traceability: BW-S-120 (FS-S-120), BW-S-121 (FS-S-121), BN-S-120, BN-S-121
module Medhavi.Supply.LearnFromSupply.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Supply
open Medhavi.Supply
open Medhavi.Supply.ArsIdentifiers

type SupplyLearningWorkflowDependencies =
    {
        Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        LearningApi: Capabilities
    }

/// BW-S-120 / FS-S-120: Automated Supply Learning Discovery Workflow
/// Triggered by periodic quality publication (EV-S-090) or understanding publication (EV-S-004)
let createSupplyLearningDiscoveryWorkflow
    (deps: SupplyLearningWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            let scopeId = envelope.AggregateId

            if not(String.IsNullOrWhiteSpace scopeId) then
                let now = DateTimeOffset.UtcNow

                let emptyBundle: HistoricalSupplyEvidenceBundleDto =
                    {
                        Scope = scopeId
                        WindowStart = now.AddDays(-180.0)
                        WindowEnd = now
                        QualitySummaries = []
                        ExceptionSummaries = []
                        PlanStabilitySummaries = []
                        CapacitySummaries = []
                        SupplierSummaries = []
                        InventorySummaries = []
                    }

                let req: DeriveSupplyLearningsReq =
                    {
                        Scope = scopeId
                        WindowStart = now.AddDays(-180.0)
                        WindowEnd = now
                        EvidenceBundle = emptyBundle
                    }

                match! deps.LearningApi.DeriveLearnings req with
                | Ok candidates ->
                    return!
                        candidates
                        |> iterTaskResult(fun cand ->
                            task {
                                let learningId = $"{cand.SubjectType}#{cand.SubjectId}#{cand.LearningType}#v1"

                                let recordReq: RecordSupplyLearningReq =
                                    {
                                        LearningId = learningId
                                        SubjectType = cand.SubjectType
                                        SubjectId = cand.SubjectId
                                        LearningType = cand.LearningType
                                        Scope = cand.LearningScope
                                        TimeHorizonStart = cand.TimeHorizonStart
                                        TimeHorizonEnd = cand.TimeHorizonEnd
                                        PatternDescription = cand.LearningStatement
                                        RecurrenceCount = cand.RecurrenceCount
                                        RecurrenceFrequency = cand.RecurrenceFrequency
                                        StatisticalSignificance = cand.StatisticalSignificance
                                        LearningStatement = cand.LearningStatement
                                        PatternConfidence = cand.PatternConfidence
                                        PatternConfidenceScore = cand.PatternConfidenceScore
                                        ImprovementOpportunities = cand.ImprovementOpportunities
                                        SupportingEvidence = cand.SupportingEvidence
                                        SourceEvidenceVersionSet = []
                                        PolicyVersion = Policies.learningPolicy.Id
                                    }

                                match! deps.LearningApi.RecordLearning recordReq with
                                | Ok _ -> return Ok()
                                | Error err -> return Error err
                            })
                | Error err -> return Error err
            else
                return Ok()
        }

    let filter =
        [
            EnterpriseEvents.supplyQualityAssessmentPublished.Id
            EnterpriseEvents.supplyUnderstandingPublished.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-S-120 / BW-S-121 Notification Node: Dispatches BN-S-120 and BN-S-121 strictly after enterprise events exist
let createNotificationNodeWorkflow
    (deps: SupplyLearningWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            if envelope.EventType = EnterpriseEvents.supplyLearningRecorded.Id then
                let notif: SupplyLearningRecordedNotificationDto =
                    {
                        LearningId = envelope.AggregateId
                        LearningStatementSummary = "Candidate supply learning discovered and recorded"
                        LearningOutcome = None
                        PatternConfidence = "Medium"
                        InterventionConfidenceSummary = "Discovered pattern under governance review"
                        GenerationTimestamp = envelope.CreatedUtc
                    }

                return!
                    dispatchNotification
                        deps.DispatchEnvelope
                        BusinessNotifications.supplyLearningRecordedNotification.Id
                        Capabilities.learnFromSupply.Id
                        "SupplyLearning"
                        envelope.AggregateId
                        notif
            elif envelope.EventType = EnterpriseEvents.supplyLearningOutcomeRecorded.Id then
                let notif: SupplyLearningOutcomeRecordedNotificationDto =
                    {
                        LearningId = envelope.AggregateId
                        LearningOutcome = "Approved"
                        RecordingTimestamp = envelope.CreatedUtc
                        Authority = "Enterprise Governance Authority"
                    }

                return!
                    dispatchNotification
                        deps.DispatchEnvelope
                        BusinessNotifications.supplyLearningOutcomeRecordedNotification.Id
                        Capabilities.learnFromSupply.Id
                        "SupplyLearning"
                        envelope.AggregateId
                        notif
            else
                return Ok()
        }

    let filter =
        [
            EnterpriseEvents.supplyLearningRecorded.Id
            EnterpriseEvents.supplyLearningOutcomeRecorded.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
