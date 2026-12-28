/// CA-D-004 — Segment Demand Workflows
/// Traces to: FS-D-011 (Classify Planning Entity Workflow)
module Medhavi.Demand.SegmentDemand.Workflows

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
open Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment
open Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment.Model

/// Dependencies for FS-D-011 Classify Planning Entity workflow & Notification Node
type PlanningClassificationWorkflowDependencies =
    {
        UnderstandingCodec: Codec<DemandUnderstandingPublishedNotification>
        ClassificationEventCodec: Codec<PlanningClassificationEvent>
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        Ports: DemandPorts
        ClassificationApi: SegmentDemand.Capabilities
    }

/// FS-D-011: Automated Classify Planning Entity Workflow
/// Triggered when Demand Understanding is published (BN-D-001)
let createPlanningClassificationWorkflow
    (deps: PlanningClassificationWorkflowDependencies)
    (demandQueries: DemandManagement.DemandQueries)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.UnderstandingCodec.Decode envelope.DataJson with
            | Ok notif ->
                match! deps.Ports.GetPictureDemandFacts notif.PlanningScopeId with
                | Error err -> return Error err
                | Ok pictureFacts ->
                    let! historyRes =
                        deps.Ports.GetHistoricalObservations
                            notif.PlanningScopeId
                            (TimeSpan.FromDays 730.0)
                            notif.PublicationTime

                    match historyRes with
                    | Error err -> return Error err
                    | Ok history ->
                        let seriesByItem =
                            history
                            |> List.groupBy(fun obs -> ItemId.value obs.Item)
                            |> List.map(fun (itemStr, pts) ->
                                let values =
                                    pts
                                    |> List.sortBy(fun p -> p.BusinessTime)
                                    |> List.map(fun p -> Quantity.value p.Quantity)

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

                                let _, shareEntries =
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

                        return!
                            allItemIds
                            |> iterTaskResult(fun itemStr ->
                                task {
                                    let itemValsOpt = Map.tryFind itemStr seriesByItem
                                    let volShareOpt = Map.tryFind itemStr cumulativeParetoShareByItem

                                    let! analogOptRes =
                                        match ItemId.create itemStr with
                                        | Ok iid -> deps.Ports.GetAnalogItem iid
                                        | Error e ->
                                            e
                                            |> Helpers.mapSemanticValidationToDomainError
                                            |> ApplicationError.fromDomainError
                                            |> Error
                                            |> TaskResult.FromResult

                                    match analogOptRes with
                                    | Error err -> return Error(err)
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
                                        | Error err -> return Error err
                                        | Ok _ ->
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
                                            | Ok _ -> return Ok()
                                            | Error err -> return Error err
                                })
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-004.BN-D-001:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.BusinessNotifications.demandUnderstandingPublished.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-D-011 Governed Notification Node: Dispatches BN-D-017 strictly after EV-D-017 exists.
let createPlanningClassificationNotificationNodeWorkflow
    (deps: PlanningClassificationWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let dispatchFromAssignment
        (occurrenceNumber: int64)
        (assignment: PlanningClassificationAssignment)
        (evt: AssignmentChangeEvent)
        : TaskResult<unit, ApplicationError> =
        let dto = Projection.mapToDto assignment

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

        dispatchNotificationWithOccurrence
            deps.DispatchEnvelope
            ArsIdentifiers.BusinessNotifications.planningClassificationChanged.Id
            ArsIdentifiers.Capabilities.segmentDemand.Id
            ArsIdentifiers.SemanticObjects.planningClassificationAssignment.Id
            dto.AssignmentId
            occurrenceNumber
            notif

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.ClassificationEventCodec.Decode envelope.DataJson with
            | Ok(PlanningClassificationAssigned(ass, _, evt))
            | Ok(PlanningClassificationOverridden(ass, _, evt)) ->
                return! dispatchFromAssignment envelope.OccurrenceNumber ass evt
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-004.EV-D-017:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.planningClassificationChanged.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
