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
    { Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      Apis: ManageInventory.Capabilities
      GetScopeItemLocations: PlanningScopeId -> TaskResult<(ItemId * LocationId) list, ApplicationError>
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
        let processEnvelope (_: Envelope) : TaskResult<unit, ApplicationError> =
            // Scope-level notifications (BN-S-001, BN-S-010) are handled at scope level;
            // do not manufacture fake item identities from scope aggregates.
            TaskResult.return' ()

        let filter =
            [ ArsIdentifiers.BusinessNotifications.supplyUnderstandingPublished.Id
              ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// FS-S-021 / BW-S-021: Triggered when Supply Plan (BN-S-010) or Forecast (BN-D-011) is published
    let createPolicyUpdateWorkflow
        (deps: ManageInventoryWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                let scopeRes =
                    if envelope.EventType = ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id then
                        match Medhavi.Foundation.Codec.json<SupplyPlanPublishedNotification>.Decode envelope.DataJson with
                        | Ok n ->
                            PlanningScopeId.create n.PlanningScopeId
                            |> Result.map Some
                            |> Result.mapError(fun e -> ApplicationError.Validation [ ("PlanningScopeId", string e) ])
                        | Error err ->
                            Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-003.BN-S-010:{envelope.EventId}: {err}"))
                    elif envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id then
                        match Medhavi.Foundation.Codec.json<ForecastPublishedNotification>.Decode envelope.DataJson with
                        | Ok n -> Ok(Some n.PlanningScopeId)
                        | Error err ->
                            Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-003.BN-D-011:{envelope.EventId}: {err}"))
                    else
                        Ok None

                match scopeRes with
                | Error pf -> return Error pf
                | Ok None -> return Ok()
                | Ok(Some scopeId) ->
                    match! deps.GetScopeItemLocations scopeId with
                    | Error err -> return Error err
                    | Ok pairs ->
                        return!
                            pairs
                            |> iterTaskResult(fun (item, loc) ->
                                task {
                                    let req: UpdateInventoryPolicyReq =
                                        { ItemId = ItemId.value item
                                          LocationId = LocationId.value loc
                                          TargetServiceLevel = None
                                          ManualOverrideParameters = None }

                                    match! deps.Apis.Policy.Update req with
                                    | Ok _ -> return Ok()
                                    | Error err ->
                                        return Error err
                                })
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id
              ArsIdentifiers.BusinessNotifications.forecastPublished.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// FS-S-022 / BW-S-022: Periodic inventory health publication workflow
    let createHealthAssessmentWorkflow
        (deps: ManageInventoryWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (_envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                let req: PublishInventoryHealthReq =
                    { AssessmentScopeId = deps.DefaultScopeId
                      EvaluationPeriodId = deps.DefaultPeriodId }

                match! deps.Apis.Health.Publish req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// Notification Node: Dispatches BN-S-020, BN-S-021, BN-S-022 strictly after their corresponding events exist
    let createNotificationNodeWorkflow
        (deps: ManageInventoryWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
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
                              OnHandQuantity = Quantity.value assessment.OnHandQuantity
                              AllocatedQuantity = Quantity.value assessment.AllocatedQuantity
                              InTransitQuantity = Quantity.value assessment.InTransitQuantity
                              AvailableQuantity = Quantity.value assessment.AvailableQuantity
                              IsActive = (assessment.LifecycleState = PositionLifecycleState.Active)
                              ChangeTimestamp = Timestamp.value assessment.AssessmentTimestamp
                              ReasonCode = "PositionUpdated" }

                        return!
                            dispatchNotificationWithOccurrence
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.inventoryPositionAssessmentChanged.Id
                                ArsIdentifiers.Capabilities.manageInventory.Id
                                ArsIdentifiers.SemanticObjects.inventoryPositionAssessment.Id
                                envelope.AggregateId
                                envelope.OccurrenceNumber
                                notif
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-003.InventoryPositionEvent:{envelope.EventId}: {decodeErr}"))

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

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.inventoryPolicyAssignmentUpdated.Id
                                ArsIdentifiers.Capabilities.manageInventory.Id
                                ArsIdentifiers.SemanticObjects.inventoryPolicyAssignment.Id
                                envelope.AggregateId
                                notif
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-003.InventoryPolicyEvent:{envelope.EventId}: {decodeErr}"))

                elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.inventoryHealthAssessmentPublished.Id then
                    match Medhavi.Foundation.Codec.json<InventoryHealthEvent>.Decode envelope.DataJson with
                    | Ok (InventoryHealthAssessmentPublished(assessment, ver, _)) ->
                        match assessment.Versions |> List.tryFind (fun v -> v.VersionNumber = ver) with
                        | None ->
                            return
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Serialization
                                            $"CA-S-003.InventoryHealthEvent:{envelope.EventId}: version {ver} missing from InventoryHealthAssessment '{envelope.AggregateId}'."
                                    )
                                )
                        | Some v ->
                            let notif: InventoryHealthAssessmentPublishedNotification =
                                { AssessmentScopeId = PlanningScopeId.value assessment.AssessmentScopeId
                                  EvaluationPeriodId = EvaluationPeriodId.value assessment.EvaluationPeriodId
                                  VersionNumber = ver
                                  TotalExcessValue = v.TotalExcessValue
                                  TotalStockoutRiskExposure = v.TotalStockoutRiskExposure
                                  PublicationTimestamp = envelope.CreatedUtc }

                            return!
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.inventoryHealthAssessmentPublished.Id
                                    ArsIdentifiers.Capabilities.manageInventory.Id
                                    ArsIdentifiers.SemanticObjects.inventoryHealthAssessment.Id
                                    envelope.AggregateId
                                    notif
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-003.InventoryHealthEvent:{envelope.EventId}: {decodeErr}"))
                else
                    return Ok()
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.inventoryPositionAssessmentChanged.Id
              ArsIdentifiers.EnterpriseEvents.inventoryPolicyAssignmentUpdated.Id
              ArsIdentifiers.EnterpriseEvents.inventoryHealthAssessmentPublished.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct
