/// CA-D-011 Model Demand Interventions Workflows
/// Traces to: FS-D-018, FS-D-019
module Medhavi.Demand.ModelDemandInterventions.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Contracts.Demand
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact.Model
open Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact.Projections

type DemandInterventionWorkflowDependencies =
    { ScenarioAdjustmentCodec: Codec<ScenarioAdjustmentPublishedNotification>
      ImpactEventCodec: Codec<DemandInterventionImpactEvent>
      Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
      DispatchEnvelope: Envelope -> Task<unit>
      CapabilityApi: DemandInterventionApi }

/// FS-D-018: Assess Demand Intervention Impact Workflow
/// Triggered when an active Scenario Adjustment (SE-C-039) is published/updated.
let createDemandInterventionAssessmentWorkflow
    (deps: DemandInterventionWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.ScenarioAdjustmentCodec.Decode envelope.DataJson with
                | Ok notif when notif.IsActive ->
                    let itemStr = ItemId.value notif.Item
                    let locStr = LocationId.value notif.Location

                    let req: AssessInterventionImpactReq =
                        { ImpactId = $"IMP-{notif.AdjustmentId}-{itemStr}-{locStr}"
                          InterventionReference = notif.AdjustmentId
                          Item = itemStr
                          Location = locStr
                          InterventionType = notif.InterventionType
                          InterventionMagnitude = notif.Magnitude
                          TemporalValidityStart = Timestamp.value notif.TemporalValidityStart
                          TemporalValidityEnd = Timestamp.value notif.TemporalValidityEnd
                          HistoricalPairs = []
                          BaselineDemand = None }

                    match! deps.CapabilityApi.AssessImpact req with
                    | Ok _ -> ()
                    | Error err -> eprintfn $"[CA-D-011 FS-D-018] AssessImpact failed for '{req.ImpactId}': {err.Message}"
                | Ok _ -> ()
                | Error err -> eprintfn $"[CA-D-011 FS-D-018] SE-C-039 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.ExternalNotifications.scenarioAdjustmentPublished.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// FS-D-019: Publish Demand Intervention Impact Workflow
/// Triggered strictly when a Draft impact assessment has been computed (InterventionImpactAssessed).
let createDemandInterventionPublishWorkflow
    (deps: DemandInterventionWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.ImpactEventCodec.Decode envelope.DataJson with
                | Ok(InterventionImpactAssessed draftImpact) ->
                    let impactId = DemandInterventionImpactId.value draftImpact.ImpactId
                    let req: PublishInterventionImpactReq = { ImpactId = impactId }

                    match! deps.CapabilityApi.PublishImpact req with
                    | Ok _ -> ()
                    | Error err -> eprintfn $"[CA-D-011 FS-D-019] PublishImpact deferred for '{impactId}': {err.Message}"
                | Ok(InterventionImpactPublished _) -> ()
                | Error err -> eprintfn $"[CA-D-011 FS-D-019] EV-D-023 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.demandInterventionImpactPublished.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// BW-D-019 Governed Notification Node: Dispatches BN-D-026 strictly after InterventionImpactPublished exists.
let createDemandInterventionNotificationNodeWorkflow
    (deps: DemandInterventionWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.ImpactEventCodec.Decode envelope.DataJson with
                | Ok(InterventionImpactPublished(domainAgg, _)) ->
                    let dto = mapToDto domainAgg

                    let notif: DemandInterventionImpactPublishedNotification =
                        { ImpactId = dto.ImpactId
                          InterventionReference = dto.InterventionReference
                          Item = domainAgg.Item
                          Location = domainAgg.Location
                          AssessedDemandLift = domainAgg.AssessedDemandLift
                          LiftConfidence = dto.LiftConfidence
                          TemporalValidityStart = domainAgg.TemporalValidity.Start
                          TemporalValidityEnd = domainAgg.TemporalValidity.End
                          ModelProvenance = dto.ModelProvenance
                          Timestamp = domainAgg.CreatedAt }

                    match!
                        dispatchNotification
                            deps.DispatchEnvelope
                            ArsIdentifiers.BusinessNotifications.demandInterventionImpactPublished.Id
                            ArsIdentifiers.Capabilities.modelDemandInterventions.Id
                            ArsIdentifiers.SemanticObjects.demandInterventionImpact.Id
                            dto.ImpactId
                            notif
                    with
                    | Ok() -> ()
                    | Error err -> eprintfn $"[CA-D-011 NotificationNode] BN-D-026 dispatch error: {err.Message}"
                | Ok(InterventionImpactAssessed _) -> ()
                | Error err -> eprintfn $"[CA-D-011 NotificationNode] EV-D-023 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.demandInterventionImpactPublished.Id ]
            |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }
