namespace Medhavi.Supply.ManageInventory

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Supply
open Medhavi.Supply.ManageInventory.InventoryPosition.Model
open Medhavi.Supply.ManageInventory.InventoryPolicy.Model
open Medhavi.Supply.ManageInventory.InventoryHealth.Model

type ManageInventoryWorkflowDependencies =
    { Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
      DispatchEnvelope: Envelope -> Task<unit>
      Apis: ManageInventoryApis
      GetScopeItemLocations: PlanningScopeId -> Task<(ItemId * LocationId) list>
      DefaultScopeId: string
      DefaultLocationId: string
      DefaultPeriodId: string }

/// CA-S-003 Manage Inventory Workflows
/// Traces to: BW-S-020, BW-S-021, BW-S-022, FS-S-020, FS-S-021, FS-S-022
module Workflows =

    /// FS-S-020 / BW-S-020: Triggered when Supply Understanding (BN-S-001) or Supply Plan (BN-S-010) is published
    let createPositionUpdateWorkflow
        (deps: ManageInventoryWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        task {
            let processEnvelope (_: Envelope) : Task<unit> =
                task {
                    // Scope-level notifications (BN-S-001, BN-S-010) are handled at scope level;
                    // do not manufacture fake item identities from scope aggregates.
                    ()
                }

            let filter =
                [ ArsIdentifiers.BusinessNotifications.supplyUnderstandingPublished.Id
                  ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return Error (Infrastructure(EventStore($"Failed to subscribe position update workflow: {ex.Message}")))
        }

    /// FS-S-021 / BW-S-021: Triggered when Supply Plan (BN-S-010) or Forecast (BN-D-011) is published
    let createPolicyUpdateWorkflow
        (deps: ManageInventoryWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        task {
            let processEnvelope (envelope: Envelope) : Task<unit> =
                task {
                    let scopeOpt =
                        if envelope.EventType = ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id then
                            match Medhavi.Foundation.Codec.json<SupplyPlanPublishedNotification>.Decode envelope.DataJson with
                            | Ok n -> PlanningScopeId.create n.PlanningScopeId |> Result.toOption
                            | Error _ -> None
                        elif envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id then
                            match Medhavi.Foundation.Codec.json<ForecastPublishedNotification>.Decode envelope.DataJson with
                            | Ok n -> Some n.PlanningScopeId
                            | Error _ -> None
                        else
                            None

                    match scopeOpt with
                    | None -> ()
                    | Some scopeId ->
                        let! pairs = deps.GetScopeItemLocations scopeId

                        for item, loc in pairs do
                            let req: UpdateInventoryPolicyReq =
                                { ItemId = ItemId.value item
                                  LocationId = LocationId.value loc
                                  TargetServiceLevel = None
                                  ManualOverrideParameters = None }

                            let! _ = deps.Apis.Policy.Update req
                            ()
                }

            let filter =
                [ ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id
                  ArsIdentifiers.BusinessNotifications.forecastPublished.Id ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return Error (Infrastructure(EventStore($"Failed to subscribe policy update workflow: {ex.Message}")))
        }

    /// FS-S-022 / BW-S-022: Periodic inventory health publication workflow
    let createHealthAssessmentWorkflow
        (deps: ManageInventoryWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        task {
            let processEnvelope (_envelope: Envelope) : Task<unit> =
                task {
                    let req: PublishInventoryHealthReq =
                        { AssessmentScopeId = deps.DefaultScopeId
                          EvaluationPeriodId = deps.DefaultPeriodId }

                    let! res = deps.Apis.Health.Publish req
                    match res with
                    | Ok _ -> ()
                    | Error _ -> ()
                }

            let filter =
                [ ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return Error (Infrastructure(EventStore($"Failed to subscribe health assessment workflow: {ex.Message}")))
        }

    /// Notification Node: Dispatches BN-S-020, BN-S-021, BN-S-022 strictly after their corresponding events exist
    let createNotificationNodeWorkflow
        (deps: ManageInventoryWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        task {
            let processEnvelope (envelope: Envelope) : Task<unit> =
                task {
                    if envelope.EventType = ArsIdentifiers.EnterpriseEvents.inventoryPositionAssessmentChanged.Id then
                        match Medhavi.Foundation.Codec.json<InventoryPositionEvent>.Decode envelope.DataJson with
                        | Ok (InventoryPositionAssessmentChanged(assessment, _)) ->
                            let notif: InventoryPositionAssessmentChangedNotification =
                                { ItemId = ItemId.value assessment.Item
                                  LocationId = LocationId.value assessment.Location
                                  HealthStatus = $"%A{assessment.HealthStatus}"
                                  RiskLevel = $"%A{assessment.RiskLevel}"
                                  CoverageStatus = $"%A{assessment.CoverageStatus}"
                                  ChangeTimestamp = Timestamp.value assessment.AssessmentTimestamp
                                  ReasonCode = "PositionUpdated" }

                            let! _ =
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.inventoryPositionAssessmentChanged.Id
                                    ArsIdentifiers.Capabilities.manageInventory.Id
                                    ArsIdentifiers.SemanticObjects.inventoryPositionAssessment.Id
                                    envelope.AggregateId
                                    notif
                            ()
                        | Error decodeErr ->
                            return raise(InvalidOperationException($"CA-S-003 InventoryPositionEvent decode failed for '{envelope.EventId}': {decodeErr}"))

                    elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.inventoryPolicyAssignmentUpdated.Id then
                        match Medhavi.Foundation.Codec.json<InventoryPolicyEvent>.Decode envelope.DataJson with
                        | Ok (InventoryPolicyAssignmentUpdated(assignment, _)) ->
                            let notif: InventoryPolicyAssignmentUpdatedNotification =
                                { ItemId = ItemId.value assignment.Item
                                  LocationId = LocationId.value assignment.Location
                                  ReplenishmentStrategy = $"%A{assignment.Parameters.ReplenishmentStrategy}"
                                  SafetyStockQuantity = Quantity.value assignment.Parameters.SafetyStockQuantity
                                  ReorderPointQuantity = assignment.Parameters.ReorderPointQuantity |> Option.map Quantity.value
                                  AssignmentTimestamp = Timestamp.value assignment.AssignmentTimestamp }

                            let! _ =
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.inventoryPolicyAssignmentUpdated.Id
                                    ArsIdentifiers.Capabilities.manageInventory.Id
                                    ArsIdentifiers.SemanticObjects.inventoryPolicyAssignment.Id
                                    envelope.AggregateId
                                    notif
                            ()
                        | Error decodeErr ->
                            return raise(InvalidOperationException($"CA-S-003 InventoryPolicyEvent decode failed for '{envelope.EventId}': {decodeErr}"))

                    elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.inventoryHealthAssessmentPublished.Id then
                        match Medhavi.Foundation.Codec.json<InventoryHealthEvent>.Decode envelope.DataJson with
                        | Ok (InventoryHealthAssessmentPublished(assessment, ver, _)) ->
                            let verOpt = assessment.Versions |> List.tryFind (fun v -> v.VersionNumber = ver)
                            let notif: InventoryHealthAssessmentPublishedNotification =
                                { AssessmentScopeId = PlanningScopeId.value assessment.AssessmentScopeId
                                  EvaluationPeriodId = EvaluationPeriodId.value assessment.EvaluationPeriodId
                                  VersionNumber = ver
                                  TotalExcessValue = verOpt |> Option.map (fun v -> v.TotalExcessValue) |> Option.defaultValue 0.0m
                                  TotalStockoutRiskExposure = verOpt |> Option.map (fun v -> v.TotalStockoutRiskExposure) |> Option.defaultValue 0.0m
                                  PublicationTimestamp = envelope.CreatedUtc }

                            let! _ =
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.inventoryHealthAssessmentPublished.Id
                                    ArsIdentifiers.Capabilities.manageInventory.Id
                                    ArsIdentifiers.SemanticObjects.inventoryHealthAssessment.Id
                                    envelope.AggregateId
                                    notif
                            ()
                        | Error decodeErr ->
                            return raise(InvalidOperationException($"CA-S-003 InventoryHealthEvent decode failed for '{envelope.EventId}': {decodeErr}"))
                }

            let filter =
                [ ArsIdentifiers.EnterpriseEvents.inventoryPositionAssessmentChanged.Id
                  ArsIdentifiers.EnterpriseEvents.inventoryPolicyAssignmentUpdated.Id
                  ArsIdentifiers.EnterpriseEvents.inventoryHealthAssessmentPublished.Id ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return Error (Infrastructure(EventStore($"Failed to subscribe inventory notification node workflow: {ex.Message}")))
        }
