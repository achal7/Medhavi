namespace Medhavi.Supply.PlanSupply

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
open Medhavi.Supply.PlanSupply.SupplyPlan.Model

type PlanSupplyWorkflowDependencies =
    { PlanCodec: Codec<SupplyPlanDto>
      Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
      DispatchEnvelope: Envelope -> Task<unit>
      Apis: Capabilities.PlanSupplyApis
      GetPlanTriggerVersions: PlanningScopeId -> Task<PlanTriggerVersionsFact>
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
        task {
            let processEnvelope (envelope: Envelope) : Task<unit> =
                task {
                    let tryResolveFromNotification () =
                        if envelope.EventType = ArsIdentifiers.BusinessNotifications.supplyUnderstandingPublished.Id then
                            match Medhavi.Foundation.Codec.json<SupplyUnderstandingPublishedNotification>.Decode envelope.DataJson with
                            | Ok n -> Some (n.PlanningScopeId, Some n.Version, None, Some (int64 n.EvidencePictureVersion))
                            | Error _ -> None
                        elif envelope.EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id then
                            match Medhavi.Foundation.Codec.json<ForecastPublishedNotification>.Decode envelope.DataJson with
                            | Ok n -> Some (n.PlanningScopeId, None, Some n.VersionNumber, None)
                            | Error _ -> None
                        else
                            None

                    match tryResolveFromNotification () with
                    | None -> ()
                    | Some (scopeId, notifSupplyVer, notifForecastVer, notifPicVer) ->
                        let! portVersions = deps.GetPlanTriggerVersions scopeId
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

                            let! res = deps.Apis.Plan.Generate req
                            match res with
                            | Ok _ -> ()
                            | Error _ -> ()
                        | _ -> ()
                }

            let filter =
                [ ArsIdentifiers.BusinessNotifications.supplyUnderstandingPublished.Id
                  ArsIdentifiers.BusinessNotifications.forecastPublished.Id ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return Error (Infrastructure(EventStore($"Failed to subscribe plan trigger workflow: {ex.Message}")))
        }

    /// FS-S-011 / BW-S-011: Workflow evaluating Draft Supply Plan upon generation (EV-S-010 -> DE-S-011 -> EV-S-011)
    let createPlanEvaluationWorkflow
        (deps: PlanSupplyWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        task {
            let processEnvelope (envelope: Envelope) : Task<unit> =
                task {
                    match Medhavi.Foundation.Codec.json<SupplyPlanEvent>.Decode envelope.DataJson with
                    | Ok (SupplyPlanGenerated(plan, draftVer)) ->
                        let req: EvaluateSupplyPlanReq =
                            { PlanningScopeId = PlanningScopeId.value plan.PlanningScopeId
                              ForecastHorizonId = ForecastHorizonId.value plan.ForecastHorizonId
                              VersionNumber = draftVer }

                        let! res = deps.Apis.Plan.Evaluate req
                        match res with
                        | Ok _ -> ()
                        | Error _ -> ()
                    | _ -> ()
                }

            let filter =
                [ ArsIdentifiers.EnterpriseEvents.supplyPlanGenerated.Id ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return Error (Infrastructure(EventStore($"Failed to subscribe plan evaluation workflow: {ex.Message}")))
        }

    /// FS-S-012 / BW-S-012: Workflow publishing accepted Supply Plan (EV-S-011 -> DE-S-012 -> EV-S-012 -> BN-S-010)
    let createPlanPublishWorkflow
        (deps: PlanSupplyWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        task {
            let processEnvelope (envelope: Envelope) : Task<unit> =
                task {
                    match Medhavi.Foundation.Codec.json<SupplyPlanEvent>.Decode envelope.DataJson with
                    | Ok (SupplyPlanEvaluated(plan, ver, _)) ->
                        let req: PublishSupplyPlanReq =
                            { PlanningScopeId = PlanningScopeId.value plan.PlanningScopeId
                              ForecastHorizonId = ForecastHorizonId.value plan.ForecastHorizonId
                              VersionNumber = ver
                              IsOutCycle = false }

                        let! res = deps.Apis.Plan.Publish req
                        match res with
                        | Ok _ -> ()
                        | Error _ -> ()
                    | _ -> ()
                }

            let filter =
                [ ArsIdentifiers.EnterpriseEvents.supplyPlanEvaluated.Id ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return Error (Infrastructure(EventStore($"Failed to subscribe plan publish workflow: {ex.Message}")))
        }

    /// BW-S-012 Notification Node: Dispatches BN-S-010 Supply Plan Published strictly after EV-S-012 exists
    let createNotificationNodeWorkflow
        (deps: PlanSupplyWorkflowDependencies)
        (ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        task {
            let processEnvelope (envelope: Envelope) : Task<unit> =
                task {
                    if envelope.EventType = ArsIdentifiers.EnterpriseEvents.supplyPlanPublished.Id then
                        match Medhavi.Foundation.Codec.json<SupplyPlanEvent>.Decode envelope.DataJson with
                        | Ok (SupplyPlanPublished(plan, pubVer, supVerOpt)) ->
                            let scopeId = PlanningScopeId.value plan.PlanningScopeId
                            let horizonId = ForecastHorizonId.value plan.ForecastHorizonId
                            let verOpt = plan.Versions |> List.tryFind (fun v -> v.VersionNumber = pubVer)

                            let notif: SupplyPlanPublishedNotification =
                                { PlanningScopeId = scopeId
                                  ForecastHorizonId = horizonId
                                  PublishedVersionNumber = pubVer
                                  SupersededVersionIdentifier =
                                      supVerOpt |> Option.map (fun v -> $"{scopeId}#{horizonId}#v{v}")
                                  PublicationTimestamp = envelope.CreatedUtc
                                  PlanConfidenceScore =
                                      verOpt |> Option.map (fun v -> v.PlanConfidenceScore) |> Option.defaultValue 1.0m
                                  ConstraintSummary =
                                      match verOpt with
                                      | Some v when not (List.isEmpty v.ConstraintViolations) ->
                                          $"{v.ConstraintViolations.Length} constraint violations recorded"
                                      | _ -> "Operational constraints satisfied"
                                  PlanningAssumptionsSummary = "Supply plan based on validated enterprise parameters"
                                  MaterialPlanningChanges = "Plan baseline published" }

                            let! _ =
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.supplyPlanPublished.Id
                                    ArsIdentifiers.Capabilities.planSupply.Id
                                    ArsIdentifiers.SemanticObjects.supplyPlan.Id
                                    envelope.AggregateId
                                    notif
                            ()
                        | _ -> ()
                }

            let filter =
                [ ArsIdentifiers.EnterpriseEvents.supplyPlanPublished.Id ]
                |> EnvelopeFilter.EventTypes

            try
                let! sub = deps.Subscribe filter processEnvelope ct
                return Ok sub
            with ex ->
                return Error (Infrastructure(EventStore($"Failed to subscribe plan notification node workflow: {ex.Message}")))
        }
