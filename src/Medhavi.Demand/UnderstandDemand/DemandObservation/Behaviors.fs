module Medhavi.Demand.UnderstandDemand.DemandObservation.Behaviors

open System
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Contracts.Decision
open Medhavi.Foundation.Failure
open Medhavi.Demand
open Medhavi.SemanticModel
open Model
open Rules
open Decisions
open Policies

let buildTrace policy decisionId decisionOutcome state events summary =
    let policyId = policy |> Option.map(fun p -> p.PolicyId)
    let policyVersion = policy |> Option.map(fun p -> p.Version)

    buildDecisionWithTrace
        evolve
        state
        events
        decisionId
        []
        ArsIdentifiers.Capabilities.understandDemand.Id
        decisionOutcome
        policyId
        policyVersion
        [ ArsIdentifiers.SemanticObjects.demandObservation.Id ]
        (Some summary)

/// AB-D-001: Receive Demand Observation
let receive: Decide<DemandObservation, ReceiveObservationCmd, ObservationEvent> =
    fun (cmd: ReceiveObservationCmd) (state: DemandObservation option) ->
        result {
            match state with
            | Some _ ->
                return! Error(DomainError.conflict("Observation already exists", ArsIdentifiers.Capabilities.understandDemand.Id))
            | None ->
                let newObs: DemandObservation =
                    { ObservationId = cmd.ObservationId
                      Item = cmd.Item
                      Location = cmd.Location
                      Quantity = cmd.Quantity
                      ObservationType = cmd.ObservationType
                      BusinessTime = cmd.BusinessTime
                      ObservationTime = cmd.ObservationTime
                      SourceSystemProvenance = cmd.SourceSystemProvenance
                      LifecycleState = Received
                      DecisionTraceability = None }

                let events = [ ObservationReceived newObs ]
                let decision = { Outcome = Receive; Evaluations = [] }

                return buildTrace None ArsIdentifiers.Capabilities.understandDemand.Id decision None events "Observation received"
        }

/// AB-D-002: Evaluate Demand Observation
let evaluate
    (policy: DemandDataAcceptancePolicy)
    (sourceReliability: decimal)
    (hasDuplicate: bool)
    : Decide<DemandObservation, EvaluateObservationCmd, ObservationEvent> =
    fun (cmd: EvaluateObservationCmd) (state: DemandObservation option) ->
        result {
            match state with
            | None ->
                return! Error(DomainError.notFound("DemandObservation", DemandObservationId.value cmd.ObservationId))
            | Some obs when obs.LifecycleState <> Received ->
                return!
                    Error(
                        DomainError.conflict(
                            $"Cannot evaluate observation '{DemandObservationId.value cmd.ObservationId}' in non-Received state '{obs.LifecycleState}'",
                            ArsIdentifiers.Capabilities.understandDemand.Id
                        )
                    )
            | Some _ ->
                let input: EvaluateInput =
                    { Cmd = cmd
                      CurrentState = state
                      Policy = policy
                      SourceReliability = sourceReliability
                      HasDuplicateInWindow = hasDuplicate }

                let! decision = evaluateObservation evaluationRules input

                let traceId = Guid.NewGuid().ToString()
                let decisionId = ArsIdentifiers.Decisions.acceptDemandObservation.Id

                match decision.Outcome with
                | Accept ->
                    let events = [ ObservationAccepted(cmd.ObservationId, cmd.EvaluationTime, traceId) ]
                    return buildTrace (Some policy) decisionId decision state events "Observation accepted"

                | Quarantine reasons ->
                    let events = [ ObservationQuarantined(cmd.ObservationId, cmd.EvaluationTime, traceId) ]
                    return buildTrace (Some policy) decisionId decision state events (String.concat "; " reasons)

                | Reject reasons ->
                    let reason = String.concat ", " reasons
                    let events = [ ObservationRejected(cmd.ObservationId, reason, cmd.EvaluationTime, traceId) ]
                    return buildTrace (Some policy) decisionId decision state events reason
        }

let accept: Decide<DemandObservation, AcceptObservationCmd, ObservationEvent> =
    fun (cmd: AcceptObservationCmd) (state: DemandObservation option) ->
        result {
            match state with
            | None ->
                return! Error(DomainError.notFound("DemandObservation", DemandObservationId.value cmd.ObservationId))
            | Some obs ->
                match obs.LifecycleState with
                | Received | Quarantined ->
                    if String.IsNullOrWhiteSpace cmd.Reason then
                        return! Error(DomainError.validation "Acceptance reason is required")
                    else
                        let traceId = Guid.NewGuid().ToString()
                        let events = [ ObservationAccepted(cmd.ObservationId, Timestamp.now(), traceId) ]
                        let decision: DecisionOutcome<AcceptanceOutcome> = { Outcome = Accept; Evaluations = [] }
                        let summary = $"Observation manually accepted: {cmd.Reason}"
                        return buildTrace None ArsIdentifiers.Capabilities.understandDemand.Id decision state events summary
                | Accepted | Rejected ->
                    return!
                        Error(
                            DomainError.conflict(
                                $"Cannot accept observation '{DemandObservationId.value cmd.ObservationId}' in terminal state '{obs.LifecycleState}'",
                                ArsIdentifiers.Capabilities.understandDemand.Id
                            )
                        )
        }


let reject: Decide<DemandObservation, RejectObservationCmd, ObservationEvent> =
    fun (cmd: RejectObservationCmd) (state: DemandObservation option) ->
        result {
            match state with
            | None ->
                return! Error(DomainError.notFound("DemandObservation", DemandObservationId.value cmd.ObservationId))
            | Some obs ->
                match obs.LifecycleState with
                | Received | Quarantined ->
                    if String.IsNullOrWhiteSpace cmd.Reason then
                        return! Error(DomainError.validation "Rejection reason is required")
                    else
                        let traceId = Guid.NewGuid().ToString()
                        let events = [ ObservationRejected(cmd.ObservationId, cmd.Reason, Timestamp.now(), traceId) ]
                        let decision: DecisionOutcome<AcceptanceOutcome> = { Outcome = Reject [ cmd.Reason ]; Evaluations = [] }
                        let summary = $"Observation manually rejected: {cmd.Reason}"
                        return buildTrace None ArsIdentifiers.Capabilities.understandDemand.Id decision state events summary
                | Accepted | Rejected ->
                    return!
                        Error(
                            DomainError.conflict(
                                $"Cannot reject observation '{DemandObservationId.value cmd.ObservationId}' in terminal state '{obs.LifecycleState}'",
                                ArsIdentifiers.Capabilities.understandDemand.Id
                            )
                        )
        }

