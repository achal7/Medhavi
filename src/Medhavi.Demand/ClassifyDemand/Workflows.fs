/// CA-D-005 — Classify Demand Workflows
/// Traces to: FS-D-012 (Classify Demand Behavior Workflow)
module Medhavi.Demand.ClassifyDemand.Workflows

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
open Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment.Model
open Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment.Projections

/// Dependencies for FS-D-012 Classify Demand Behavior workflow & Notification Node
type DemandBehaviorClassificationWorkflowDependencies =
    {
        UnderstandingCodec: Codec<DemandUnderstandingPublishedNotification>
        BehaviorEventCodec: Codec<DemandBehaviorEvent>
        DemandQueries: DemandManagement.Projections.DemandQueries
        Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
        DispatchEnvelope: Envelope -> Task<unit>
        Ports: DemandPorts
        ClassificationApi: DemandBehaviorClassificationApi
        DefaultLocationId: string
    }

/// FS-D-012: Automated Classify Demand Behavior Workflow
/// Triggered when Demand Understanding is published (BN-D-001)
let createDemandBehaviorClassificationWorkflow
    (deps: DemandBehaviorClassificationWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.UnderstandingCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let! pictureFacts = deps.Ports.GetPictureDemandFacts notif.PlanningScopeId

                    let! resHistoryDemandIds =
                        deps.Ports.GetHistoricalDemands notif.PlanningScopeId 24
                        |> TaskResult.map(List.map DemandId.value)

                    match resHistoryDemandIds with
                    | Error err ->
                        eprintfn
                            $"[CA-D-005 FS-D-012] ClassifyBehavior failed for '{notif.PlanningScopeId}': {err.Message}"
                    | Ok historyDemandIds ->
                        let! history: list<Medhavi.Contracts.SemanticModel.DemandDto> =
                            deps.DemandQueries.BaseQueries.Filter(fun d -> List.exists (fun i -> i = d.Id) historyDemandIds)

                        let seriesByKey =
                            history
                            |> List.groupBy(fun dp -> dp.Item, dp.Location)
                            |> List.map(fun ((itemStr, locStr), pts) ->
                                let values =
                                    pts |> List.sortBy(fun p -> p.BusinessTime()) |> List.map(fun p -> p.Quantity)

                                ((itemStr, locStr), values))
                            |> Map.ofList

                        let pictureKeys =
                            pictureFacts.Demands |> List.map(fun f -> (ItemId.value f.Item, LocationId.value f.Location))

                        let allKeys = (pictureKeys @ (seriesByKey |> Map.toList |> List.map fst)) |> List.distinct

                        for (itemStr, locStr) in allKeys do
                            let quantities = Map.tryFind (itemStr, locStr) seriesByKey |> Option.defaultValue []

                            let req: ClassifyDemandBehaviorReq =
                                {
                                    ItemId = itemStr
                                    LocationId = locStr
                                    Dimension = "StatisticalPattern"
                                    DemandQuantities = quantities
                                }

                            match! deps.ClassificationApi.ClassifyBehavior req with
                            | Ok _ -> ()
                            | Error err ->
                                eprintfn
                                    $"[CA-D-005 FS-D-012] ClassifyBehavior failed for '{itemStr}@{locStr}': {err.Message}"
                | Error err -> eprintfn $"[CA-D-005 FS-D-012] BN-D-001 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.demandUnderstandingPublished.Id ] |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// BW-D-012 Governed Notification Node: Dispatches BN-D-019 strictly after EV-D-019 exists.
let createDemandBehaviorNotificationNodeWorkflow
    (deps: DemandBehaviorClassificationWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let dispatchFromAssignment (assignment: DemandBehaviorAssignment) (evt: BehaviorChangeEvent) =
            task {
                let dto = mapToDto assignment

                let notif: DemandBehaviorClassificationChangedNotification =
                    {
                        AssignmentId = dto.AssignmentId
                        Item = assignment.Item
                        Location = assignment.Location
                        Dimension = dto.Dimension
                        PreviousClassification = evt.FromClassification |> Option.map(fun c -> c.AsString)
                        NewClassification = dto.CurrentClassification
                        ClassificationConfidence = dto.ClassificationConfidence
                        Rationale = dto.AssignmentRationale
                        Timestamp = assignment.LastUpdated
                    }

                match!
                    dispatchNotification
                        deps.DispatchEnvelope
                        ArsIdentifiers.BusinessNotifications.demandBehaviorClassificationChanged.Id
                        ArsIdentifiers.Capabilities.classifyDemand.Id
                        ArsIdentifiers.SemanticObjects.demandBehaviorAssignment.Id
                        dto.AssignmentId
                        notif
                with
                | Ok() -> ()
                | Error err -> eprintfn $"[CA-D-005 NotificationNode] BN-D-019 dispatch error: {err.Message}"
            }

        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.BehaviorEventCodec.Decode envelope.DataJson with
                | Ok(DemandBehaviorClassified(ass, _, evt))
                | Ok(DemandBehaviorOverridden(ass, _, evt)) -> do! dispatchFromAssignment ass evt
                | Error err -> eprintfn $"[CA-D-005 NotificationNode] EV-D-019 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.demandBehaviorClassificationChanged.Id ] |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }
