module Medhavi.Demand.UnderstandDemand.DemandObservation.Decisions

open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Demand.ArsIdentifiers

type AcceptanceOutcome =
    | Accept
    | Quarantine of reasons: string list
    | Reject of reasons: string list

/// DE-D-001: Accept Demand Observation
let evaluateObservation
    (rules: Rule<Rules.EvaluateInput> list)
    (input: Rules.EvaluateInput)
    : Result<DecisionOutcome<AcceptanceOutcome>, DomainError> =
    result {
        let! evaluations = Rule.evaluateAll rules input
        let failed = evaluations |> List.filter(fun e -> not e.Passed)

        if failed.IsEmpty then
            return
                { Outcome = Accept
                  Evaluations = evaluations }
        else
            let reasons = failed |> List.map(fun e -> sprintf "[%s] %s" e.RuleId (e.Evidence |> String.concat ", "))

            // Prerequisite, range validity (BR-D-201), and duplicate detection (BR-D-203) failures result in Reject.
            // Marginal quality failures (BR-D-200 timeliness, BR-D-202 source reliability) result in Quarantine.
            let hardRejectRuleIds =
                Set.ofList
                    [ Rules.observationExistencePrerequisite.Id
                      Rules.receivedStatePrerequisite.Id
                      Rules.demandQuantityRangeValidity.Id
                      Rules.duplicateDataDetection.Id ]

            let hasHardFailure = failed |> List.exists(fun e -> Set.contains e.RuleId hardRejectRuleIds)

            if hasHardFailure then
                return
                    { Outcome = Reject reasons
                      Evaluations = evaluations }
            else
                return
                    { Outcome = Quarantine reasons
                      Evaluations = evaluations }
    }
