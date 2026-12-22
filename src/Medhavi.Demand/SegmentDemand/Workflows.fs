/// CA-D-004 — Segment Demand Workflows
/// Traces to: FS-D-011 (Classify Planning Entity Workflow)
module Medhavi.Demand.SegmentDemand.Workflows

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
open Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment.Model
open Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment.Projections

/// Dependencies for FS-D-011 Classify Planning Entity workflow & Notification Node
type PlanningClassificationWorkflowDependencies =
    {
        UnderstandingCodec: Codec<DemandUnderstandingPublishedNotification>
        ClassificationEventCodec: Codec<PlanningClassificationEvent>
        Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
        DispatchEnvelope: Envelope -> Task<unit>
        Ports: DemandPorts
        ClassificationApi: PlanningClassificationApi
    }

/// FS-D-011: Automated Classify Planning Entity Workflow
/// Triggered when Demand Understanding is published (BN-D-001)
let createPlanningClassificationWorkflow
    (deps: PlanningClassificationWorkflowDependencies)
    (demandQueries: DemandManagement.Projections.DemandQueries)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.UnderstandingCodec.Decode envelope.DataJson with
                | Ok notif ->
                    let! pictureFacts = deps.Ports.GetPictureDemandFacts notif.PlanningScopeId
                    let! historyRes = deps.Ports.GetHistoricalDemands notif.PlanningScopeId 24

                    match historyRes with
                    | Error err -> eprintfn $"[CA-D-004 FS-D-011] BN-D-001 failed: {err}"
                    | Ok history ->
                        let! historyDemands =
                            demandQueries.BaseQueries.Filter(fun d -> List.exists (fun i -> DemandId.value i = d.Id) history)

                        let seriesByItem =
                            historyDemands
                            |> List.groupBy(fun dp -> dp.Item)
                            |> List.map(fun (itemStr, pts) ->
                                let values =
                                    pts |> List.sortBy(fun p -> p.BusinessTime()) |> List.map(fun p -> p.Quantity)

                                (itemStr, values))
                            |> Map.ofList

                        let totalVolume = seriesByItem |> Map.toSeq |> Seq.sumBy(fun (_, vals) -> List.sum vals)

                        let cumulativeParetoShareByItem =
                            if totalVolume <= 0.0m then
                                Map.empty
                            else
                                let sortedByVolumeDesc =
                                    seriesByItem
                                    |> Map.toList
                                    |> List.map(fun (itemStr, vals) -> (itemStr, List.sum vals))
                                    |> List.sortByDescending snd

                                let (_, shareEntries) =
                                    sortedByVolumeDesc
                                    |> List.fold
                                        (fun (runningSum, acc) (itemStr, itemVol) ->
                                            let nextRunning = runningSum + itemVol
                                            let cumulativePct = (nextRunning / totalVolume) * 100.0m
                                            (nextRunning, (itemStr, cumulativePct) :: acc))
                                        (0.0m, [])

                                shareEntries |> Map.ofList

                        let pictureItems = pictureFacts.Demands |> List.map(fun f -> ItemId.value f.Item)

                        let allItemIds = (pictureItems @ (seriesByItem |> Map.toList |> List.map fst)) |> List.distinct

                        for itemStr in allItemIds do
                            let itemValsOpt = Map.tryFind itemStr seriesByItem
                            let volShareOpt = Map.tryFind itemStr cumulativeParetoShareByItem

                            let! analogOptRes =
                                match ItemId.create itemStr with
                                | Ok iid -> deps.Ports.GetAnalogItem iid
                                | Error e ->
                                    e
                                    |> Helpers.mapSemanticValidationToDomainError
                                    |> Medhavi.Foundation.Failure.ApplicationError.fromDomainError
                                    |> Error
                                    |> TaskResult.FromResult

                            match analogOptRes with
                            | Error err ->
                                eprintfn $"[CA-D-004 FS-D-011] ABC classification failed for '{itemStr}': {err.Message}"
                            | Ok analogOpt ->
                                let analogStrOpt = analogOpt |> Option.map ItemId.value

                                let abcReq: ClassifyPlanningEntityReq =
                                    {
                                        EntityType = "Item"
                                        EntityId = itemStr
                                        ClassificationType = "ABC"
                                        VolumeOrRevenuePercentage = volShareOpt
                                        HistoricalDemandValues = itemValsOpt
                                        AnalogItemId = analogStrOpt
                                    }

                                match! deps.ClassificationApi.ClassifyEntity abcReq with
                                | Ok _ -> ()
                                | Error err ->
                                    eprintfn
                                        $"[CA-D-004 FS-D-011] ABC classification failed for '{itemStr}': {err.Message}"

                                let xyzReq: ClassifyPlanningEntityReq =
                                    {
                                        EntityType = "Item"
                                        EntityId = itemStr
                                        ClassificationType = "XYZ"
                                        VolumeOrRevenuePercentage = volShareOpt
                                        HistoricalDemandValues = itemValsOpt
                                        AnalogItemId = analogStrOpt
                                    }

                                match! deps.ClassificationApi.ClassifyEntity xyzReq with
                                | Ok _ -> ()
                                | Error err ->
                                    eprintfn
                                        $"[CA-D-004 FS-D-011] XYZ classification failed for '{itemStr}': {err.Message}"
                | Error err -> eprintfn $"[CA-D-004 FS-D-011] BN-D-001 decode failed: {err}"
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.demandUnderstandingPublished.Id ] |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }

/// BW-D-011 Governed Notification Node: Dispatches BN-D-017 strictly after EV-D-017 exists.
let createPlanningClassificationNotificationNodeWorkflow
    (deps: PlanningClassificationWorkflowDependencies)
    (ct: CancellationToken)
    : Task<IDisposable> =
    task {
        let dispatchFromAssignment (assignment: PlanningClassificationAssignment) (evt: AssignmentChangeEvent) =
            task {
                let dto = mapToDto assignment

                let notif: PlanningClassificationChangedNotification =
                    {
                        AssignmentId = dto.AssignmentId
                        EntityType = dto.EntityType
                        EntityId = dto.EntityId
                        ClassificationType = dto.ClassificationType
                        PreviousClassification = evt.FromClassification |> Option.map(fun c -> c.AsString)
                        NewClassification = dto.CurrentClassification
                        ClassificationScore = dto.ClassificationScore
                        ClassificationConfidence = dto.ClassificationConfidence
                        Rationale = dto.AssignmentRationale
                        Timestamp = assignment.LastUpdated
                    }

                match!
                    dispatchNotification
                        deps.DispatchEnvelope
                        ArsIdentifiers.BusinessNotifications.planningClassificationChanged.Id
                        ArsIdentifiers.Capabilities.segmentDemand.Id
                        ArsIdentifiers.SemanticObjects.planningClassificationAssignment.Id
                        dto.AssignmentId
                        notif
                with
                | Ok() -> ()
                | Error err -> eprintfn $"[CA-D-004 NotificationNode] BN-D-017 dispatch error: {err.Message}"
            }

        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match deps.ClassificationEventCodec.Decode envelope.DataJson with
                | Ok(PlanningClassificationAssigned(ass, _, evt))
                | Ok(PlanningClassificationOverridden(ass, _, evt)) -> do! dispatchFromAssignment ass evt
                | Error err -> eprintfn $"[CA-D-004 NotificationNode] EV-D-017 decode failed: {err}"
            }

        let filter = [ ArsIdentifiers.EnterpriseEvents.planningClassificationChanged.Id ] |> EnvelopeFilter.EventTypes

        return! deps.Subscribe filter processEnvelope ct
    }
