namespace Medhavi.Supply.ScheduleProduction

open System
open System.Threading
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Supply
open Medhavi.Supply.ScheduleProduction.PublishedProductionSchedule.Model

type ScheduleProductionWorkflowDependencies =
    { Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      Apis: Capabilities
      DefaultResourceId: string
      DefaultPlanningPeriodId: string
      DefaultPlanningScopeId: string
      DefaultScheduleType: Medhavi.Contracts.Supply.ScheduleType }

/// CA-S-007 Schedule Production Workflows
/// Traces to: BW-S-070, BW-S-071, FS-S-070, FS-S-071
module Workflows =

    /// FS-S-070 / BW-S-070: Create Production Schedules Workflow
    /// Subscribes to Supply Plan Published (BN-S-010), Capacity Position Assessment Changed (BN-S-030),
    /// and Inventory Position Assessment Changed (BN-S-020)
    let createScheduleProductionWorkflow
        (deps: ScheduleProductionWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                let req: CreateProductionScheduleReq =
                    { ResourceId = deps.DefaultResourceId
                      PlanningScopeId = deps.DefaultPlanningScopeId
                      PlanningPeriodId = deps.DefaultPlanningPeriodId
                      ScheduleType = deps.DefaultScheduleType
                      Timestamp = envelope.CreatedUtc }

                match! deps.Apis.Schedule.Create req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id
              ArsIdentifiers.BusinessNotifications.capacityPositionAssessmentChanged.Id
              ArsIdentifiers.BusinessNotifications.inventoryPositionAssessmentChanged.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// FS-S-071 / BW-S-071: Publish Production Schedule Baseline Workflow
    /// Triggered on governed planning cadence following supply plan publication
    let createPublishedProductionScheduleWorkflow
        (deps: ScheduleProductionWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                let req: PublishProductionScheduleReq =
                    { PlanningScopeId = deps.DefaultPlanningScopeId
                      PlanningPeriodId = deps.DefaultPlanningPeriodId
                      TriggerType = "CadenceScheduled"
                      Timestamp = envelope.CreatedUtc }

                match! deps.Apis.PublishedBaseline.Publish req with
                | Ok _ -> return Ok()
                | Error err -> return Error err
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// BW-S-070 / BW-S-071 Notification Node: Dispatches BN-S-060, BN-S-061 strictly after events exist
    let createNotificationNodeWorkflow
        (deps: ScheduleProductionWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                if envelope.EventType = ArsIdentifiers.EnterpriseEvents.productionScheduleActivated.Id then
                    match Medhavi.Foundation.Codec.json<ProductionSchedule.Model.ProductionScheduleEvent>.Decode envelope.DataJson with
                    | Ok(ProductionSchedule.Model.ProductionScheduleActivated(schedule, _)) ->
                        let feasibilityStatus =
                            match schedule.Feasibility.Overall with
                            | ScheduleFeasibility.FullyFeasible -> ScheduleFeasibilityStatus.FullyFeasible
                            | ScheduleFeasibility.ConditionallyFeasible _ ->
                                ScheduleFeasibilityStatus.ConditionallyFeasible
                            | ScheduleFeasibility.Infeasible _ -> ScheduleFeasibilityStatus.Infeasible

                        let notif: ProductionScheduleActivatedNotification =
                            { ResourceId = PhysicalResourceId.value schedule.ResourceId
                              PlanningPeriodId = PlanningPeriodId.value schedule.PlanningPeriodId
                              ScheduleId = envelope.AggregateId
                              VersionNumber = schedule.VersionNumber
                              ScheduleType = ProductionSchedule.Projection.mapScheduleType schedule.ScheduleType
                              OverallFeasibility = feasibilityStatus
                              OverallConfidence = ProductionSchedule.Projection.mapConfidence schedule.Confidence.Overall
                              StabilityScore = schedule.Stability.StabilityScore
                              TotalScheduledHours = schedule.TotalScheduledHours
                              TotalChangeoverHours = schedule.TotalChangeoverHours
                              DeliveryGuarantee = "At-least-once, per resource-period, near-real-time" }

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.productionScheduleActivated.Id
                                ArsIdentifiers.Capabilities.scheduleProduction.Id
                                "ProductionSchedule"
                                envelope.AggregateId
                                notif
                    | Ok _ -> return Ok()
                    | Error decodeErr ->
                        return
                            Error(
                                ApplicationError.Infrastructure(
                                    InfrastructureError.Serialization
                                        $"CA-S-007.ProductionScheduleEvent:{envelope.EventId}: {decodeErr}"
                                )
                            )
                elif envelope.EventType = ArsIdentifiers.EnterpriseEvents.productionSchedulePublished.Id then
                    match Medhavi.Foundation.Codec.json<PublishedProductionScheduleEvent>.Decode envelope.DataJson with
                    | Ok (PublishedProductionScheduleEvent.ProductionSchedulePublished(baseline, _)) ->
                        let notif: ProductionSchedulePublishedNotification =
                            { BaselineId = envelope.AggregateId
                              PlanningScopeId = PlanningScopeId.value baseline.PlanningScopeId
                              PlanningPeriodId = PlanningPeriodId.value baseline.PlanningPeriodId
                              PublishedVersionNumber = baseline.VersionNumber
                              FeasibleResourceCount = baseline.Feasibility.FeasibleCount
                              ConditionallyFeasibleResourceCount = baseline.Feasibility.ConditionallyFeasibleCount
                              InfeasibleResourceCount = baseline.Feasibility.InfeasibleCount
                              AverageStabilityScore = baseline.Stability.AverageStabilityScore
                              HighVolatilityResources = baseline.Stability.HighVolatilityResources |> List.map PhysicalResourceId.value
                              ResourcesAtRiskOfDelay = baseline.Risks.ResourcesAtRiskOfDelay |> List.map PhysicalResourceId.value
                              MaterialsAtRiskOfUnavailability = baseline.Risks.MaterialsAtRiskOfUnavailability |> List.map PhysicalResourceId.value
                              BottleneckResources = baseline.Risks.BottleneckResources |> List.map PhysicalResourceId.value
                              OvertimeDependentSchedules = baseline.Risks.OvertimeDependentSchedules |> List.map PhysicalResourceId.value
                              DeliveryGuarantee = "At-least-once, per scope-period, batch" }

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.productionSchedulePublished.Id
                                ArsIdentifiers.Capabilities.scheduleProduction.Id
                                "PublishedProductionSchedule"
                                envelope.AggregateId
                                notif
                    | Error decodeErr ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-007.PublishedProductionScheduleEvent:{envelope.EventId}: {decodeErr}"))
                else
                    return Ok()
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.productionScheduleActivated.Id
              ArsIdentifiers.EnterpriseEvents.productionSchedulePublished.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct
