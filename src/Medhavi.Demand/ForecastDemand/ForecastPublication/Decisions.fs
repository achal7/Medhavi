/// Forecast Demand Business Decisions
/// Traces to: DE-D-013, DE-D-003, DE-D-005, DE-D-004 (Specification Chapter 6)
module Medhavi.Demand.ForecastDemand.ForecastPublication.Decisions

open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Demand
open Policies
open Rules

// =============================================================================
// DE-D-013 — Select Champion Model
// =============================================================================

type ChampionModelAlternative =
    | PromoteChampion of ModelId: string
    | RetainCurrentChampion of ModelId: string

type ChampionModelDecision =
    { SelectedAlternative: ChampionModelAlternative
      SelectedModelId: string
      Rationale: string }

let selectChampionModel
    (rules: Rule<ChampionModelSelectionInput> list)
    (input: ChampionModelSelectionInput)
    (currentChampionId: string)
    : Result<DecisionOutcome<ChampionModelDecision>, DomainError> =
    result {
        let! evaluations = Rule.evaluateAll rules input
        let passed = evaluations |> List.forall (fun e -> e.Passed)

        let selectedAlternative, selectedModel, rationale =
            match passed, input.WapeImprovementPercentage, input.EvaluationPeriodsCount with
            | true, Some wape, Some periods when
                periods >= input.Policy.MinEvaluationPeriods
                && wape >= input.Policy.MinWapeImprovementPercentage ->
                PromoteChampion input.CandidateModelId,
                input.CandidateModelId,
                sprintf
                    "Candidate model %s demonstrated %.2f%% WAPE improvement over %d evaluation periods per PO-D-017."
                    input.CandidateModelId
                    wape
                    periods
            | false, _, _ ->
                RetainCurrentChampion currentChampionId,
                currentChampionId,
                sprintf
                    "Candidate model %s is not authorized under PO-D-017; retaining %s."
                    input.CandidateModelId
                    currentChampionId
            | true, None, _
            | true, _, None ->
                RetainCurrentChampion currentChampionId,
                currentChampionId,
                sprintf
                    "No challenger evaluation metrics available for %s per DE-D-013; retaining champion %s."
                    input.CandidateModelId
                    currentChampionId
            | true, Some wape, Some periods ->
                RetainCurrentChampion currentChampionId,
                currentChampionId,
                sprintf
                    "Candidate model %s (%.2f%% WAPE improvement over %d periods) did not satisfy PO-D-017 thresholds (min %.2f%% over %d periods); retaining %s."
                    input.CandidateModelId
                    wape
                    periods
                    input.Policy.MinWapeImprovementPercentage
                    input.Policy.MinEvaluationPeriods
                    currentChampionId

        let decision =
            { SelectedAlternative = selectedAlternative
              SelectedModelId = selectedModel
              Rationale = rationale }

        return
            { Outcome = decision
              Evaluations = evaluations }
    }

// =============================================================================
// DE-D-003 — Generate Forecast for Series (Forecastability Check)
// =============================================================================

type ForecastabilityAlternative =
    | Forecastable
    | Unforecastable of FallbackMethod: FallbackForecastingMethod

type ForecastabilityDecision =
    { SelectedAlternative: ForecastabilityAlternative
      IsForecastable: bool
      FallbackMethod: FallbackForecastingMethod option
      Rationale: string }

let evaluateSeriesForecastability
    (rules: Rule<SeriesForecastabilityInput> list)
    (input: SeriesForecastabilityInput)
    : Result<DecisionOutcome<ForecastabilityDecision>, DomainError> =
    result {
        let! evaluations = Rule.evaluateAll rules input
        let passed = evaluations |> List.forall (fun e -> e.Passed)

        let alternative, isForecastable, fallback, rationale =
            if passed then
                Forecastable, true, None, "Series meets historical data sufficiency and sparsity requirements per PO-D-019."
            else
                Unforecastable input.Policy.DefaultFallbackMethod,
                false,
                Some input.Policy.DefaultFallbackMethod,
                sprintf "Series possesses insufficient data (%d periods) or excessive sparsity (%.1f%%); applying %A fallback per PO-D-019."
                    input.HistoricalDataPointCount input.SparsityZeroPercentage input.Policy.DefaultFallbackMethod

        let decision =
            { SelectedAlternative = alternative
              IsForecastable = isForecastable
              FallbackMethod = fallback
              Rationale = rationale }

        return
            { Outcome = decision
              Evaluations = evaluations }
    }

// =============================================================================
// DE-D-005 — Evaluate Forecast Override
// =============================================================================

type OverrideAlternative =
    | AcceptOverride
    | RejectOverride of Reason: string
    | RequestRevision of Reason: string

type OverrideDecision =
    { SelectedAlternative: OverrideAlternative
      IsAccepted: bool
      Rationale: string }

let evaluateForecastOverride
    (rules: Rule<OverrideEvaluationInput> list)
    (input: OverrideEvaluationInput)
    : Result<DecisionOutcome<OverrideDecision>, DomainError> =
    result {
        let! evaluations = Rule.evaluateAll rules input
        let failedIds = evaluations |> List.filter (fun e -> not e.Passed) |> List.map (fun e -> e.RuleId)

        let justificationFailed =
            failedIds |> List.contains ArsIdentifiers.Rules.overrideReasonCodeMandatory.Id

        let alternative, isAccepted, rationale =
            if failedIds.IsEmpty then
                AcceptOverride,
                true,
                "Planner override satisfies deviation bounds and justification requirements per PO-D-022."
            elif justificationFailed then
                RejectOverride "Justification missing or too short (BR-D-208)",
                false,
                "Override rejected under BR-D-208: non-empty business justification meeting minimum length is required."
            else
                let reasons = failedIds |> String.concat ", "
                RequestRevision reasons,
                false,
                sprintf "Override exceeds deviation limit without Demand Manager authorization (%s); revision or manager approval required per DE-D-005 / PO-D-022." reasons

        let decision =
            { SelectedAlternative = alternative
              IsAccepted = isAccepted
              Rationale = rationale }

        return
            { Outcome = decision
              Evaluations = evaluations }
    }

// =============================================================================
// DE-D-004 — Approve Forecast Publication
// =============================================================================

type PublicationApprovalAlternative =
    | PublishAutomatically
    | RequirePlannerApproval of Reason: string
    | SuppressPublication of Reason: string

type PublicationApprovalDecision =
    { SelectedAlternative: PublicationApprovalAlternative
      IsApproved: bool
      Rationale: string }

let evaluatePublicationApproval
    (rules: Rule<PublicationApprovalInput> list)
    (input: PublicationApprovalInput)
    : Result<DecisionOutcome<PublicationApprovalDecision>, DomainError> =
    result {
        let! evaluations = Rule.evaluateAll rules input
        let failed = evaluations |> List.filter (fun e -> not e.Passed)

        let alternative, isApproved, rationale =
            if not failed.IsEmpty then
                let reasons = failed |> List.map (fun e -> e.RuleId) |> String.concat ", "
                let msg =
                    sprintf
                        "Publication suppressed under %s (lines=%d, completeness=%.1f%%, assumptionsSignedOff=%b)."
                        reasons
                        input.LineCount
                        input.CompletenessScore
                        input.AllAssumptionsSignedOff
                SuppressPublication msg, false, msg
            elif input.ConfidenceIndex < input.Policy.MinOverallConfidenceIndex then
                let msg =
                    sprintf
                        "Publication requires Demand Planner approval: Confidence Index %.2f is below auto-publication threshold %.2f per PO-D-020."
                        input.ConfidenceIndex
                        input.Policy.MinOverallConfidenceIndex
                RequirePlannerApproval msg, false, msg
            else
                PublishAutomatically,
                true,
                sprintf
                    "Forecast publication approved for automatic release (Completeness %.1f%%, Confidence %.2f per PO-D-020)."
                    input.CompletenessScore
                    input.ConfidenceIndex

        let decision =
            { SelectedAlternative = alternative
              IsApproved = isApproved
              Rationale = rationale }

        return
            { Outcome = decision
              Evaluations = evaluations }
    }
