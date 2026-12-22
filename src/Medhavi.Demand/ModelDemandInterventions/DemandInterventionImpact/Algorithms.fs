/// Model Demand Interventions Algorithms
/// Traces to: BA-D-016 Model Intervention Lift (Specification Chapter 10)
module Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact.Algorithms

open System
open MathNet.Numerics
open MathNet.Numerics.LinearRegression
open MathNet.Numerics.Statistics
open Medhavi.Common
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Demand
open Model
open Policies

/// Result payload computed by BA-D-016
type LiftAssessmentResult =
    { AssessedLift: Quantity
      LiftConfidence: decimal
      ApproachUsed: ModelingApproach
      Rationale: string }

/// Estimates price elasticity via log-log regression: ln(Quantity) = a + e * ln(Price)
let computeLogLogElasticity (pairs: (float * float) list) : (float * float) option =
    let validPairs =
        pairs
        |> List.filter (fun (q, p) -> q > 0.0 && p > 0.0)
        |> List.map (fun (q, p) -> (log p, log q))

    if validPairs.Length < 3 then
        None
    else
        let xs = validPairs |> List.map fst |> List.toArray
        let ys = validPairs |> List.map snd |> List.toArray
        let r = Correlation.Pearson(xs, ys)
        let rSquared = if Double.IsNaN r then 0.0 else r * r
        let struct (_intercept, slope) = SimpleRegression.Fit(xs, ys)
        Some(slope, rSquared)

let private computeElasticityLift
    (interventionType: InterventionType)
    (magnitude: decimal)
    (baseline: decimal)
    (elasticity: decimal)
    : decimal =
    let percentChange = magnitude / 100.0m

    match interventionType with
    | PriceChange -> baseline * (max 0.0m (elasticity * percentChange))
    | Promotion -> baseline * (max 0.0m ((elasticity * 0.8m + 0.3m) * percentChange))
    | MarketingEvent -> baseline * (max 0.0m (percentChange * 0.25m))
    | NewProductIntroduction -> baseline * (max 0.0m (percentChange * 0.50m))
    | ChannelShift -> baseline * (max 0.0m (percentChange * 0.15m))

let private tryElasticityBasedLift
    (pairs: (decimal * decimal) list)
    (minPeriods: int)
    (interventionType: InterventionType)
    (magnitude: decimal)
    (baseline: decimal)
    (approach: ModelingApproach)
    : LiftAssessmentResult option =
    let validPairs = pairs |> List.filter (fun (f, a) -> f > 0.0m && a > 0.0m)
    let pairCount = validPairs.Length

    if pairCount < minPeriods then
        None
    else
        let floatPairs = validPairs |> List.map (fun (f, a) -> (float a, float f))

        match computeLogLogElasticity floatPairs with
        | Some(slope, r2) when not (Double.IsNaN slope) && not (Double.IsInfinity slope) ->
            let elasticity = decimal (abs slope)
            let safeLift = max 0.0m (computeElasticityLift interventionType magnitude baseline elasticity)
            let qty = Quantity.create safeLift |> Result.defaultValue Quantity.zero

            let sampleBonus = min 0.15m (decimal pairCount / 100.0m)
            let fitBonus = min 0.20m (decimal r2 * 0.20m)

            let confidence =
                match approach with
                | HistoricalElasticity -> min 0.95m (0.60m + sampleBonus + fitBonus)
                | AnalogBased -> min 0.80m (0.55m + (sampleBonus * 0.5m) + (fitBonus * 0.5m))
                | ExpertJudgment -> 0.45m

            let approachLabel =
                match approach with
                | AnalogBased -> "Analog-Based Elasticity"
                | _ -> "Historical Elasticity"

            let rationale =
                sprintf
                    "Assessed lift of %.2f units using %s (elasticity = %.2f, R² = %.2f, sample size = %d periods)."
                    safeLift
                    approachLabel
                    elasticity
                    r2
                    pairCount

            Some
                { AssessedLift = qty
                  LiftConfidence = confidence
                  ApproachUsed = approach
                  Rationale = rationale }
        | _ -> None

/// BA-D-016: Model Intervention Lift (PO-D-050: HistoricalElasticity -> AnalogBased -> ExpertJudgment)
let modelInterventionLift
    (interventionType: InterventionType)
    (magnitude: decimal)
    (historicalPairs: (decimal * decimal) list)
    (baselineDemandOpt: decimal option)
    (analogHistoricalPairs: (decimal * decimal) list)
    (analogBaselineOpt: decimal option)
    (policy: InterventionModelingGovernancePolicy)
    : Result<LiftAssessmentResult, DomainError> =

    let resolvedBaselineOpt =
        match baselineDemandOpt, analogBaselineOpt with
        | Some b, _ when b > 0.0m -> Some b
        | _, Some ab when ab > 0.0m -> Some ab
        | _ -> None

    match resolvedBaselineOpt with
    | None ->
        Error(
            DomainError.validation
                "BA-D-016 requires positive BaselineDemand (from request or DemandPorts baseline/analog lookup); refusing fabricated default."
        )
    | Some baseline ->
        let historicalAttempt =
            tryElasticityBasedLift
                historicalPairs
                policy.MinHistoricalPeriodsForElasticity
                interventionType
                magnitude
                baseline
                HistoricalElasticity

        let analogAttempt () =
            tryElasticityBasedLift
                analogHistoricalPairs
                policy.MinHistoricalPeriodsForElasticity
                interventionType
                magnitude
                baseline
                AnalogBased

        match historicalAttempt with
        | Some res -> Ok res
        | None ->
            match analogAttempt () with
            | Some res -> Ok res
            | None ->
                // Step 3: Fallback to Expert Judgment using policy priors and verified baseline
                let elasticity = abs policy.DefaultPriceElasticity
                let percentChange = magnitude / 100.0m

                let liftQty =
                    match interventionType with
                    | PriceChange -> baseline * (max 0.0m (elasticity * percentChange))
                    | Promotion -> baseline * (max 0.0m ((policy.DefaultPromotionLiftMultiplier - 1.0m) * percentChange))
                    | MarketingEvent -> baseline * (max 0.0m (percentChange * 0.20m))
                    | NewProductIntroduction -> baseline * (max 0.0m (percentChange * 0.40m))
                    | ChannelShift -> baseline * (max 0.0m (percentChange * 0.10m))

                let safeLift = max 0.0m liftQty
                let qty = Quantity.create safeLift |> Result.defaultValue Quantity.zero
                let validHistoricalCount = historicalPairs |> List.filter (fun (f, a) -> f > 0.0m && a > 0.0m) |> List.length
                let confidence = if validHistoricalCount > 0 then 0.55m else 0.45m

                let rationale =
                    sprintf
                        "Assessed lift of %.2f units using Expert Judgment fallback (default elasticity = %.2f, historical periods = %d < min required %d)."
                        safeLift
                        elasticity
                        validHistoricalCount
                        policy.MinHistoricalPeriodsForElasticity

                Ok
                    { AssessedLift = qty
                      LiftConfidence = confidence
                      ApproachUsed = ExpertJudgment
                      Rationale = rationale }
