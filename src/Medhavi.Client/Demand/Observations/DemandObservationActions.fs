module Medhavi.Client.Demand.Observations.DemandObservationActions

open System
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let private tryExtractReason (payload: ActionPayload) : string option =
    match payload with
    | CustomParameters p ->
        match Map.tryFind "Reason" p with
        | Some(StringValue r) when not(String.IsNullOrWhiteSpace r) -> Some(r.Trim())
        | _ -> None
    | ReasonedAction(_, Some comment) when not(String.IsNullOrWhiteSpace comment) -> Some(comment.Trim())
    | ReasonedAction(code, None) when not(String.IsNullOrWhiteSpace code) -> Some(code.Trim())
    | _ -> None

/// Authoritative Application Command Handlers for Demand Observations.
let confirmObservation: ActionHandler =
    ActionHandler.forEachTarget
        "No demand observation selected to accept."
        [ DemandObservationGrid.storeId; DataStoreId.literal "demo-demand-store" ]
        (ActionHandler.defaultBatchSummary "demand observation" "accepted")
        (fun obsId ctx ->
            task {
                match tryExtractReason ctx.Payload with
                | None -> return Error "Confirmation reason is required when manually accepting a demand observation."
                | Some reason ->
                    let api = ctx.Domain.Demand.UnderstandDemand.Observation.Commands

                    match! api.Accept { ObservationId = obsId; Reason = reason } with
                    | Ok dto -> return Ok $"Demand observation '{dto.ObservationId}' accepted ({reason})"
                    | Error err -> return Error err.Message
            })

let evaluateObservation: ActionHandler =
    ActionHandler.forEachTarget
        "No demand observation selected to evaluate."
        [ DemandObservationGrid.storeId; DataStoreId.literal "demo-demand-store" ]
        (ActionHandler.defaultBatchSummary "demand observation" "evaluated against acceptance policy")
        (fun obsId ctx ->
            task {
                let api = ctx.Domain.Demand.UnderstandDemand.Observation.Commands

                match!
                    api.Evaluate
                        { ObservationId = obsId
                          EvaluationTime = DateTimeOffset.UtcNow }
                with
                | Ok dto ->
                    return
                        Ok
                            $"Demand observation '{dto.ObservationId}' evaluated against acceptance policy (Lifecycle: {dto.LifecycleState})."
                | Error err -> return Error err.Message
            })

let dismissNoise: ActionHandler =
    ActionHandler.forEachTarget
        "No demand observation selected to dismiss."
        [ DemandObservationGrid.storeId ]
        (ActionHandler.defaultBatchSummary "demand observation" "evaluated for noise dismissal")
        (fun obsId ctx ->
            task {
                match tryExtractReason ctx.Payload with
                | None -> return Error "Dismissal reason is required when rejecting a demand observation as noise."
                | Some reason ->
                    let api = ctx.Domain.Demand.UnderstandDemand.Observation.Commands

                    match! api.Reject { ObservationId = obsId; Reason = reason } with
                    | Ok dto ->
                        let outcomeSummary =
                            match dto.LifecycleState.ToLowerInvariant() with
                            | "rejected" ->
                                $"Observation '{dto.ObservationId}' rejected by operator ({reason})."
                            | "quarantined" ->
                                $"Observation '{dto.ObservationId}' quarantined for manual review by acceptance policy."
                            | "accepted" ->
                                $"Observation '{dto.ObservationId}' evaluated as valid (Accepted); not rejected."
                            | state ->
                                $"Observation '{dto.ObservationId}' updated; lifecycle state is '{state}'."

                        return Ok outcomeSummary
                    | Error err -> return Error err.Message
            })

let classifyPattern: ActionHandler =
    ActionHandler.forSingleTarget
        "No demand observation selected for pattern classification."
        (fun obsId _ctx ->
            task { return Ok(ActionExecutionOutcome.ExplainRequested(obsId, "DemandObservationPattern")) })

let all: (ActionDefId * ActionHandler) list =
    [
        DemandObservationGrid.DemandObservationActions.confirmObservation.Id, confirmObservation
        DemandObservationGrid.DemandObservationActions.dismissNoise.Id, dismissNoise
        DemandObservationGrid.DemandObservationActions.evaluateObservation.Id, evaluateObservation
        DemandObservationGrid.DemandObservationActions.classifyPattern.Id, classifyPattern
    ]
