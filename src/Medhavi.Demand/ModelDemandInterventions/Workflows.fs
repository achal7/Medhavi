/// CA-D-011 Model Demand Interventions Workflows
/// Traces to: FS-D-018, FS-D-019
module Medhavi.Demand.ModelDemandInterventions.Workflows

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Demand
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact
open Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact.Model

type DemandInterventionWorkflowDependencies =
    {
        ScenarioAdjustmentCodec: Codec<ScenarioAdjustmentPublishedNotification>
        ImpactEventCodec: Codec<DemandInterventionImpactEvent>
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        CapabilityApi: ModelDemandInterventions.Capabilities
    }

/// FS-D-018: Assess Demand Intervention Impact Workflow
/// Triggered when an active Scenario Adjustment (SE-C-039) is published/updated.
let createDemandInterventionAssessmentWorkflow
    (deps: DemandInterventionWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.ScenarioAdjustmentCodec.Decode envelope.DataJson with
            | Ok notif when notif.IsActive ->
                let itemStr = ItemId.value notif.Item
                let locStr = LocationId.value notif.Location

                let req: AssessInterventionImpactReq =
                    {
                        ImpactId = $"IMP-{notif.AdjustmentId}-{itemStr}-{locStr}"
                        InterventionReference = notif.AdjustmentId
                        Item = itemStr
                        Location = locStr
                        InterventionType = notif.InterventionType
                        InterventionMagnitude = notif.Magnitude
                        TemporalValidityStart = Timestamp.value notif.TemporalValidityStart
                        TemporalValidityEnd = Timestamp.value notif.TemporalValidityEnd
                        HistoricalPairs = []
                        BaselineDemand = None
                    }

                match! deps.CapabilityApi.AssessImpact req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            | Ok _ -> return Ok()
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-011.SE-C-039:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.ExternalNotifications.scenarioAdjustmentPublished.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// FS-D-019: Publish Demand Intervention Impact Workflow
/// Triggered strictly when a Draft impact assessment has been computed (InterventionImpactAssessed).
let createDemandInterventionPublishWorkflow
    (deps: DemandInterventionWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.ImpactEventCodec.Decode envelope.DataJson with
            | Ok(InterventionImpactAssessed draftImpact) ->
                let impactId = DemandInterventionImpactId.value draftImpact.ImpactId
                let req: PublishInterventionImpactReq = { ImpactId = impactId }

                match! deps.CapabilityApi.PublishImpact req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            | Ok(InterventionImpactPublished _) -> return Ok()
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-011.EV-D-023:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.demandInterventionImpactPublished.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-D-019 Governed Notification Node: Dispatches BN-D-026 strictly after InterventionImpactPublished exists.
let createDemandInterventionNotificationNodeWorkflow
    (deps: DemandInterventionWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.ImpactEventCodec.Decode envelope.DataJson with
            | Ok(InterventionImpactPublished(domainAgg, _)) ->
                let dto = Projection.mapToDto domainAgg

                let notif: DemandInterventionImpactPublishedNotification =
                    {
                        ImpactId = dto.ImpactId
                        InterventionReference = dto.InterventionReference
                        Item = domainAgg.Item
                        Location = domainAgg.Location
                        AssessedDemandLift = domainAgg.AssessedDemandLift
                        LiftConfidence = dto.LiftConfidence
                        TemporalValidityStart = domainAgg.TemporalValidity.Start
                        TemporalValidityEnd = domainAgg.TemporalValidity.End
                        ModelProvenance = dto.ModelProvenance
                        Timestamp = domainAgg.CreatedAt
                    }

                return!
                    dispatchNotification
                        deps.DispatchEnvelope
                        ArsIdentifiers.BusinessNotifications.demandInterventionImpactPublished.Id
                        ArsIdentifiers.Capabilities.modelDemandInterventions.Id
                        ArsIdentifiers.SemanticObjects.demandInterventionImpact.Id
                        dto.ImpactId
                        notif
            | Ok(InterventionImpactAssessed _) -> return Ok()
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-011.NotificationNode:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.demandInterventionImpactPublished.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
