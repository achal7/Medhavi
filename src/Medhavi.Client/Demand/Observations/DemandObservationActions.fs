module Medhavi.Client.Demand.Observations.DemandObservationActions

open System
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ActionExecution
open Medhavi.Client

/// Authoritative Application Command Handlers for Demand Observations.
let confirmObservation: ActionHandler =
    ActionHandler.forEachTarget
        "No demand observation selected to accept."
        [ DemandObservationGrid.storeId; DataStoreId.literal "demo-demand-store" ]
        (ActionHandler.defaultBatchSummary "demand observation" "accepted")
        (fun obsId ctx ->
            task {
                let api = ctx.Domain.Demand.UnderstandDemand.Observation.Commands

                match! api.Accept { ObservationId = obsId; Reason = "Pending.." } with
                | Ok dto -> return Ok $"Demand observation '{dto.ObservationId}' accepted"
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
                let api = ctx.Domain.Demand.UnderstandDemand.Observation.Commands

                match! api.Reject { ObservationId = obsId; Reason = "Pending..." } with
                | Ok dto ->
                    let outcomeSummary =
                        match dto.LifecycleState.ToLowerInvariant() with
                        | "rejected" ->
                            $"Observation '{dto.ObservationId}' evaluated and rejected by backend acceptance policy."
                        | "quarantined" ->
                            $"Observation '{dto.ObservationId}' evaluated and quarantined for manual review by backend acceptance policy."
                        | "accepted" ->
                            $"Observation '{dto.ObservationId}' evaluated as valid (Accepted) by backend policy; not rejected as noise."
                        | state ->
                            $"Observation '{dto.ObservationId}' evaluated; backend lifecycle state is '{state}'."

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
