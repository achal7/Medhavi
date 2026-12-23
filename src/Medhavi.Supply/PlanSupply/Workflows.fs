namespace Medhavi.Supply.PlanSupply

open System
open System.Threading
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Supply
open Medhavi.Supply.PlanSupply.SupplyPlan.Model

type PlanSupplyWorkflowDependencies =
    { PlanCodec: Codec<SupplyPlanDto>
      Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
      Apis: PlanSupply.Capabilities
      GetPlanTriggerVersions: PlanningScopeId -> TaskResult<PlanTriggerVersionsFact, ApplicationError>
      DefaultScopeId: string
      DefaultHorizonId: string }

/// CA-S-002 Plan Supply Workflows
/// Traces to: BW-S-010, BW-S-011, BW-S-012, FS-S-010, FS-S-011, FS-S-012
module Workflows =

    /// FS-S-010 / BW-S-010: Workflow triggering Supply Plan generation
    /// Subscribes to BN-S-001 (Supply Understanding Published) and BN-D-011 (Forecast Published)
    let createPlanTriggerWorkflow
        (deps: PlanSupplyWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                let triggerRes =
                    if envelope.EventType = ArsIdentifiers.BusinessNotifications.supplyUnderstandingPublished.Id then
                        match Medhavi.Foundation.Codec.json<SupplyUnderstandingPublishedNotification>.Decode envelope.DataJson with
                        | Ok n -> Ok(Some (n.PlanningScopeId, Some n.Version, None, Some n.EvidencePictureVersion))
                        | Error err ->
                            Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-002.BN-S-001:{envelope.EventId}: {err}"))
                    elif envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id then
                        match Medhavi.Foundation.Codec.json<ForecastPublishedNotification>.Decode envelope.DataJson with
                        | Ok n -> Ok(Some (n.PlanningScopeId, None, Some n.VersionNumber, None))
                        | Error err ->
                            Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-002.BN-D-011:{envelope.EventId}: {err}"))
                    else
                        Ok None

                match triggerRes with
                | Error pf -> return Error pf
                | Ok None -> return Ok()
                | Ok(Some (scopeId, notifSupplyVer, notifForecastVer, notifPicVer)) ->
                    match! deps.GetPlanTriggerVersions scopeId with
                    | Error err -> return Error err
                    | Ok portVersions ->
                        let supplyVerOpt = notifSupplyVer |> Option.orElse portVersions.SupplyUnderstandingVersion
                        let forecastVerOpt = notifForecastVer |> Option.orElse portVersions.ForecastPublicationVersion
                        let picVerOpt = notifPicVer |> Option.orElse portVersions.EnterprisePictureVersion

                        match supplyVerOpt, forecastVerOpt, picVerOpt with
                        | Some supplyVer, Some forecastVer, Some picVer when supplyVer > 0 && forecastVer > 0 && picVer > 0L ->
                            let req: GenerateSupplyPlanReq =
                                { PlanningScopeId = PlanningScopeId.value scopeId
                                  ForecastHorizonId = deps.DefaultHorizonId
                                  SupplyUnderstandingVersion = supplyVer
                                  ForecastPublicationVersion = forecastVer
                                  EnterprisePictureVersion = picVer }

                            match! deps.Apis.Plan.Generate req with
                            | Ok _ -> return Ok()
                            | Error err -> return Error err
                        | _ ->
                            // Prerequisite versions not yet all published; wait for subsequent trigger notification.
                            return Ok()
            }

        let filter =
            [ ArsIdentifiers.BusinessNotifications.supplyUnderstandingPublished.Id
              ArsIdentifiers.BusinessNotifications.forecastPublished.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// FS-S-011 / BW-S-011: Workflow evaluating Draft Supply Plan upon generation (EV-S-010 -> DE-S-011 -> EV-S-011)
    let createPlanEvaluationWorkflow
        (deps: PlanSupplyWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                match Medhavi.Foundation.Codec.json<SupplyPlanEvent>.Decode envelope.DataJson with
                | Ok (SupplyPlanGenerated(plan, draftVer)) ->
                    let req: EvaluateSupplyPlanReq =
                        { PlanningScopeId = PlanningScopeId.value plan.PlanningScopeId
                          ForecastHorizonId = ForecastHorizonId.value plan.ForecastHorizonId
                          VersionNumber = draftVer }

                    match! deps.Apis.Plan.Evaluate req with
                    | Ok _ -> return Ok()
                    | Error err -> return Error err
                | Ok _ -> return Ok()
                | Error err ->
                    return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-002.EV-S-010:{envelope.EventId}: {err}"))
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.supplyPlanGenerated.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// FS-S-012 / BW-S-012: Workflow publishing accepted Supply Plan (EV-S-011 -> DE-S-012 -> EV-S-012 -> BN-S-010)
    let createPlanPublishWorkflow
        (deps: PlanSupplyWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                match Medhavi.Foundation.Codec.json<SupplyPlanEvent>.Decode envelope.DataJson with
                | Ok (SupplyPlanEvaluated(plan, ver, _)) ->
                    let req: PublishSupplyPlanReq =
                        { PlanningScopeId = PlanningScopeId.value plan.PlanningScopeId
                          ForecastHorizonId = ForecastHorizonId.value plan.ForecastHorizonId
                          VersionNumber = ver
                          IsOutCycle = false }

                    match! deps.Apis.Plan.Publish req with
                    | Ok _ -> return Ok()
                    | Error err -> return Error err
                | Ok _ -> return Ok()
                | Error err ->
                    return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-002.EV-S-011:{envelope.EventId}: {err}"))
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.supplyPlanEvaluated.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    /// BW-S-012 Notification Node: Dispatches BN-S-010 Supply Plan Published strictly after EV-S-012 exists
    let createNotificationNodeWorkflow
        (deps: PlanSupplyWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                if envelope.EventType = ArsIdentifiers.EnterpriseEvents.supplyPlanPublished.Id then
                    match Medhavi.Foundation.Codec.json<SupplyPlanEvent>.Decode envelope.DataJson with
                    | Ok (SupplyPlanPublished(plan, pubVer, supVerOpt)) ->
                        let scopeId = PlanningScopeId.value plan.PlanningScopeId
                        let horizonId = ForecastHorizonId.value plan.ForecastHorizonId

                        match plan.Versions |> List.tryFind (fun v -> v.VersionNumber = pubVer) with
                        | None ->
                            return
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Serialization
                                            $"CA-S-002.EV-S-012:{envelope.EventId}: version {pubVer} missing from SupplyPlan '{scopeId}#{horizonId}'."
                                    )
                                )
                        | Some v ->
                            let notif: SupplyPlanPublishedNotification =
                                { PlanningScopeId = scopeId
                                  ForecastHorizonId = horizonId
                                  PublishedVersionNumber = pubVer
                                  SupersededVersionIdentifier =
                                      supVerOpt |> Option.map (fun sv -> $"{scopeId}#{horizonId}#v{sv}")
                                  PublicationTimestamp = envelope.CreatedUtc
                                  PlanConfidenceScore = v.PlanConfidenceScore
                                  ConstraintSummary =
                                      if not (List.isEmpty v.ConstraintViolations) then
                                          $"{v.ConstraintViolations.Length} constraint violations recorded"
                                      else
                                          "Operational constraints satisfied"
                                  PlanningAssumptionsSummary = "Supply plan based on validated enterprise parameters"
                                  MaterialPlanningChanges = "Plan baseline published" }

                            return!
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id
                                    ArsIdentifiers.Capabilities.planSupply.Id
                                    ArsIdentifiers.SemanticObjects.supplyPlan.Id
                                    envelope.AggregateId
                                    notif
                    | Ok _ -> return Ok()
                    | Error err ->
                        return Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"CA-S-002.EV-S-012:{envelope.EventId}: {err}"))
                else
                    return Ok()
            }

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.supplyPlanPublished.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct
