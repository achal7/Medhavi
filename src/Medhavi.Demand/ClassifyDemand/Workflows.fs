/// CA-D-005 — Classify Demand Workflows
/// Traces to: FS-D-012 (Classify Demand Behavior Workflow)
module Medhavi.Demand.ClassifyDemand.Workflows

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
open Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment
open Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment.Model

/// Dependencies for FS-D-012 Classify Demand Behavior workflow & Notification Node
type DemandBehaviorClassificationWorkflowDependencies =
    {
        UnderstandingCodec: Codec<DemandUnderstandingPublishedNotification>
        BehaviorEventCodec: Codec<DemandBehaviorEvent>
        DemandQueries: DemandManagement.DemandQueries
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        Ports: DemandPorts
        ClassificationApi: ClassifyDemand.Capabilities
        DefaultLocationId: string
    }

/// FS-D-012: Automated Classify Demand Behavior Workflow
/// Triggered when Demand Understanding is published (BN-D-001)
let createDemandBehaviorClassificationWorkflow
    (deps: DemandBehaviorClassificationWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.UnderstandingCodec.Decode envelope.DataJson with
            | Ok notif ->
                match! deps.Ports.GetPictureDemandFacts notif.PlanningScopeId with
                | Error err -> return Error err
                | Ok pictureFacts ->
                    let! resHistoryDemandIds =
                        deps.Ports.GetHistoricalDemands notif.PlanningScopeId 24 |> TaskResult.map(List.map DemandId.value)

                    match resHistoryDemandIds with
                    | Error err -> return Error(err)
                    | Ok historyDemandIds ->
                        let! history: list<Medhavi.Contracts.SemanticModel.DemandDto> =
                            deps.DemandQueries.BaseQueries.Filter(fun d -> List.exists (fun i -> i = d.Id) historyDemandIds)

                        let seriesByKey =
                            history
                            |> List.groupBy(fun dp -> dp.Item, dp.Location)
                            |> List.map(fun ((itemStr, locStr), pts) ->
                                let values = pts |> List.sortBy(fun p -> p.BusinessTime()) |> List.map(fun p -> p.Quantity)

                                ((itemStr, locStr), values))
                            |> Map.ofList

                        let pictureKeys =
                            pictureFacts.Demands |> List.map(fun f -> (ItemId.value f.Item, LocationId.value f.Location))

                        let allKeys = (pictureKeys @ (seriesByKey |> Map.toList |> List.map fst)) |> List.distinct

                        return!
                            allKeys
                            |> iterTaskResult(fun (itemStr, locStr) ->
                                task {
                                    let quantities = Map.tryFind (itemStr, locStr) seriesByKey |> Option.defaultValue []

                                    let req: ClassifyDemandBehaviorReq =
                                        {
                                            ItemId = itemStr
                                            LocationId = locStr
                                            Dimension = "StatisticalPattern"
                                            DemandQuantities = quantities
                                        }

                                    match! deps.ClassificationApi.ClassifyBehavior req with
                                    | Ok _ -> return Ok()
                                    | Error err -> return Error err
                                })
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-005.BN-D-001:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.BusinessNotifications.demandUnderstandingPublished.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-D-012 Governed Notification Node: Dispatches BN-D-019 strictly after EV-D-019 exists.
let createDemandBehaviorNotificationNodeWorkflow
    (deps: DemandBehaviorClassificationWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let dispatchFromAssignment
        (assignment: DemandBehaviorAssignment)
        (evt: BehaviorChangeEvent)
        : TaskResult<unit, ApplicationError> =
        let dto = Projection.mapToDto assignment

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

        dispatchNotification
            deps.DispatchEnvelope
            ArsIdentifiers.BusinessNotifications.demandBehaviorClassificationChanged.Id
            ArsIdentifiers.Capabilities.classifyDemand.Id
            ArsIdentifiers.SemanticObjects.demandBehaviorAssignment.Id
            dto.AssignmentId
            notif

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.BehaviorEventCodec.Decode envelope.DataJson with
            | Ok(DemandBehaviorClassified(ass, _, evt))
            | Ok(DemandBehaviorOverridden(ass, _, evt)) -> return! dispatchFromAssignment ass evt
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-005.EV-D-019:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.demandBehaviorClassificationChanged.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
