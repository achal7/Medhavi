namespace Medhavi.Supply.ProcureMaterials

open System
open System.Threading
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Supply
open Medhavi.Supply.ProcureMaterials.ProcurementRecommendation.Model
open Medhavi.Supply.ProcureMaterials.ProcurementPlan.Model

type ProcureMaterialsWorkflowDependencies =
    {
        Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        Apis: Capabilities
        DefaultRequirementId: string
        DefaultPlanId: string
        DefaultItemId: string
        DefaultLocationId: string
        DefaultScopeId: string
        DefaultCycleId: string
        DefaultAuthority: string
        DefaultRequiredQuantity: decimal
        DefaultLeadTimeDays: float
    }

/// CA-S-006 Procure Materials Workflows
/// Traces to: BW-S-060, BW-S-061, FS-S-060, FS-S-061
module Workflows =

    /// FS-S-060 / BW-S-060: Create Procurement Recommendations Workflow
    /// Subscribes to Supply Plan (BN-S-010), Inventory (BN-S-020), Capacity (BN-S-030), Supplier Commitments (BN-S-040)
    let createProcurementRecommendationsWorkflow
        (deps: ProcureMaterialsWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                let req: CreateProcurementRecommendationReq =
                    {
                        RequirementId = deps.DefaultRequirementId
                        SourceSupplyPlanId = deps.DefaultPlanId
                        ItemId = deps.DefaultItemId
                        LocationId = deps.DefaultLocationId
                        RequiredDate = envelope.CreatedUtc.AddDays(deps.DefaultLeadTimeDays)
                        RequiredQuantity = deps.DefaultRequiredQuantity
                        EvaluationTimestamp = envelope.CreatedUtc
                    }

                match! deps.Apis.Recommendation.Create req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            }

        let filter =
            [
                ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id
                ArsIdentifiers.BusinessNotifications.inventoryPositionAssessmentChanged.Id
                ArsIdentifiers.BusinessNotifications.capacityPositionAssessmentChanged.Id
                ArsIdentifiers.BusinessNotifications.supplierCommitmentChanged.Id
            ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// FS-S-061 / BW-S-061: Publish Procurement Plan Workflow
    /// Triggered on governed planning cadence
    let createProcurementPlanPublicationWorkflow
        (deps: ProcureMaterialsWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                let req: PublishProcurementPlanReq =
                    {
                        PlanningScopeId = deps.DefaultScopeId
                        PlanningCycleId = deps.DefaultCycleId
                        PublicationAuthority = deps.DefaultAuthority
                        PublicationTimestamp = envelope.CreatedUtc
                    }

                match! deps.Apis.Plan.Publish req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            }

        let filter = [ ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id ] |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// BW-S-060 / BW-S-061 Notification Node: Dispatches BN-S-050, BN-S-051 strictly after events exist
    let createNotificationNodeWorkflow
        (deps: ProcureMaterialsWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                if envelope.EventType = ArsIdentifiers.EnterpriseEvents.procurementRecommendationCreated.Id then
                    match Medhavi.Foundation.Codec.json<ProcurementRecommendationEvent>.Decode envelope.DataJson with
                    | Ok(ProcurementRecommendationEvent.RecommendationCreated rec') ->
                        let feasibilityStatus, _ =
                            ProcurementRecommendation.Projection.mapFeasibilityToDto rec'.Feasibility

                        let notif: ProcurementRecommendationCreatedNotification =
                            {
                                RequirementId = ProcurementRequirementId.value rec'.RequirementId
                                VersionNumber = rec'.VersionNumber
                                SourcingStrategy = ProcurementRecommendation.Projection.mapStrategyToDto rec'.Strategy
                                SupplierAllocations =
                                    rec'.Allocations
                                    |> List.map ProcurementRecommendation.Projection.mapAllocationToDto
                                ProcurementFeasibility = feasibilityStatus
                                OverallConfidence =
                                    ProcurementRecommendation.Projection.mapConfidenceToDto rec'.OverallConfidence
                                GovernanceStatus =
                                    ProcurementRecommendation.Projection.mapGovernanceStatusToDto rec'.GovernanceStatus
                                DeliveryGuarantee = "At-least-once, per requirement, near-real-time"
                            }

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.procurementRecommendationCreated.Id
                                ArsIdentifiers.Capabilities.procureMaterials.Id
                                "ProcurementRecommendation"
                                envelope.AggregateId
                                notif
                    | Ok _ -> return Ok()
                    | Error decodeErr ->
                        return
                            Error(
                                ApplicationError.Infrastructure(
                                    InfrastructureError.Serialization
                                        $"CA-S-006.ProcurementRecommendationEvent:{envelope.EventId}: {decodeErr}"
                                )
                            )
                elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.procurementPlanPublished.Id then
                    match Medhavi.Foundation.Codec.json<ProcurementPlanEvent>.Decode envelope.DataJson with
                    | Ok(ProcurementPlanEvent.PlanPublished(ver, _ts, _auth, plan)) ->
                        let notif: ProcurementPlanPublishedNotification =
                            {
                                PlanningScopeId = PlanningScopeId.value plan.PlanningScopeId
                                PlanningCycleId = plan.PlanningCycleId
                                VersionNumber = ver
                                AggregateMetrics = ProcurementPlan.Projection.mapMetricsToDto plan.AggregateMetrics
                                RiskSignals = ProcurementPlan.Projection.mapRiskSignalsToDto plan.RiskSignals
                                RecommendationSignals =
                                    ProcurementPlan.Projection.mapSignalsToDto plan.RecommendationSignals
                                DeliveryGuarantee = "At-least-once, per plan, near-real-time"
                            }

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.procurementPlanPublished.Id
                                ArsIdentifiers.Capabilities.procureMaterials.Id
                                "ProcurementPlan"
                                envelope.AggregateId
                                notif
                    | Ok _ -> return Ok()
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-006.ProcurementPlanEvent:{envelope.EventId}: {decodeErr}"))
                else
                    return Ok()
            }

        let filter =
            [
                ArsIdentifiers.EnterpriseEvents.procurementRecommendationCreated.Id
                ArsIdentifiers.EnterpriseEvents.procurementPlanPublished.Id
            ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct
