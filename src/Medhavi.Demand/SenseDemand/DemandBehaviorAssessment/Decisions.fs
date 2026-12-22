/// Sense Demand Business Decisions
/// Traces to: DE-D-006, DE-D-007 (Specification Chapter 6)
module Medhavi.Demand.SenseDemand.DemandBehaviorAssessment.Decisions

open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Demand
open Model
open Policies
open Algorithms
open Rules

/// DE-D-006: Decision Alternatives for Signal Evaluation
type StateChangeAlternative =
    | NoChange
    | TransitionToElevated
    | TransitionToDepressed
    | TransitionToCritical
    | TransitionToNormal

/// DE-D-006 Decision Result payload
type StateChangeDecision =
    { SelectedAlternative: StateChangeAlternative
      DeterminedState: DemandBehaviorState
      Deviation: DeviationAssessment
      Determination: StateDetermination }

/// DE-D-006 — Evaluate Demand Signal for State Change
let evaluateSignalStateChange
    (rules: Rule<SignalEvaluationInput> list)
    (input: SignalEvaluationInput)
    (currentState: DemandBehaviorState)
    (timestamp: Timestamp)
    : Result<DecisionOutcome<StateChangeDecision>, DomainError> =
    result {
        // 1. Evaluate all business rules
        let! evaluations = Rule.evaluateAll rules input

        // 2. Perform algorithmic assessment of deviation and state
        let deviation =
            assessDeviation
                (Quantity.value input.SignalQuantity)
                input.BaselineMean
                input.BaselineStdDev
                input.CorroborationCount
                input.Policy
                input.IsHighPriority
                timestamp

        let determination = determineState currentState deviation input.Policy

        // 3. Map determined state to decision alternative
        let alternative =
            if not determination.StateTransitionOccurred then
                NoChange
            else
                match determination.DeterminedState with
                | Elevated -> TransitionToElevated
                | Depressed -> TransitionToDepressed
                | DemandBehaviorState.Critical -> TransitionToCritical
                | Normal -> TransitionToNormal

        let decision =
            { SelectedAlternative = alternative
              DeterminedState = determination.DeterminedState
              Deviation = deviation
              Determination = determination }

        return
            { Outcome = decision
              Evaluations = evaluations }
    }

/// DE-D-007: Decision Alternatives for Forecast Refresh
type ForecastRefreshAlternative =
    | TriggerRefresh
    | DeferToNextScheduledCycle
    | NotApplicable

/// DE-D-007 Decision Result payload
type ForecastRefreshDecision =
    { SelectedAlternative: ForecastRefreshAlternative
      Rationale: string }

/// DE-D-007 — Trigger Forecast Refresh on Critical State
let evaluateForecastRefresh
    (rules: Rule<RefreshEvaluationInput> list)
    (input: RefreshEvaluationInput)
    : Result<DecisionOutcome<ForecastRefreshDecision>, DomainError> =
    result {
        match input.ForecastAgeHours with
        | None ->
            let evaluations: RuleEvaluation list =
                [ { RuleId = ArsIdentifiers.Rules.forecastRefreshEvaluation.Id
                    Passed = false
                    Evidence = [ "SE-D-003 ForecastPublication: Absent" ]
                    ReasonCode = Some "SE_D_003_NOT_FOUND" } ]

            let decision =
                { SelectedAlternative = NotApplicable
                  Rationale =
                    "DE-D-007 not applicable: no current Forecast Publication (SE-D-003) exists for this Item-Location." }

            return
                { Outcome = decision
                  Evaluations = evaluations }
        | Some ageHours ->
            let! evaluations = Rule.evaluateAll rules input
            let passed = evaluations |> List.forall(fun e -> e.Passed)

            let alternative = if passed then TriggerRefresh else DeferToNextScheduledCycle

            let rationale =
                if passed then
                    match input.ExpectedAccuracyImprovementWape with
                    | Some wape ->
                        sprintf
                            "Forecast age (%d hrs) and expected WAPE improvement (%.2f%%) warrant out-of-cycle forecast refresh per PO-D-032."
                            ageHours
                            (wape * 100m)
                    | None ->
                        sprintf
                            "Forecast age (%d hrs) exceeds freshness threshold (%d hrs); expected WAPE improvement unknown, defaulting to Trigger Refresh for Critical item per PO-D-032 / DE-D-007."
                            ageHours
                            input.Policy.ForecastFreshnessThresholdHours
                elif ageHours <= input.Policy.ForecastFreshnessThresholdHours then
                    sprintf
                        "Current forecast age (%d hrs) is within PO-D-032 freshness threshold (%d hrs); deferring to next scheduled cycle."
                        ageHours
                        input.Policy.ForecastFreshnessThresholdHours
                else
                    "Criteria for out-of-cycle forecast refresh not met under PO-D-032; deferring to next scheduled cycle."

            let decision =
                { SelectedAlternative = alternative
                  Rationale = rationale }

            return
                { Outcome = decision
                  Evaluations = evaluations }
    }
