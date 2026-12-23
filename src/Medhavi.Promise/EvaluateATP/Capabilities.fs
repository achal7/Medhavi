namespace Medhavi.Promise.EvaluateATP

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Contracts.Promise
open Medhavi.Promise
open Model
open Policies

/// CA-P-004 Evaluate Multi-Option ATP Capabilities
type Capabilities =
    { Evaluate: EvaluateATPOptionsReq -> Task<Result<ATPFeasibilityAssessment, ApplicationError>> }

module Capabilities =
    let create
        (policy: MultiOptionPromisingPolicy)
        (ports: PromisePorts)
        : Capabilities =

        let evaluate (req: EvaluateATPOptionsReq) : Task<Result<ATPFeasibilityAssessment, ApplicationError>> =
            taskResult {
                let! cmd: EvaluateATPOptionsCmd = liftValidation (ACL.toEvaluateCmd req)

                let! itemExists = ports.ItemExists cmd.Item
                let! destExists = ports.LocationExists cmd.DestinationLocation
                let! custExists = ports.CustomerExists cmd.CustomerId
                let! inventoryFacts = ports.GetNetworkInventoryFacts cmd.Item
                let! itemCostOpt = ports.GetItemCostFact cmd.Item
                let! itemCost =
                    match itemCostOpt with
                    | Some cost -> TaskResult.return' cost
                    | None -> TaskResult.fail(ApplicationError.Domain(DomainError.notFound("ItemCost", ItemId.value cmd.Item)))

                let distinctOrigins = inventoryFacts |> List.map (fun f -> f.Location) |> List.distinct
                let! laneResults =
                    distinctOrigins
                    |> List.map (fun origin ->
                        taskResult {
                            let! (laneOpt: TransportationLaneFact option) = ports.GetTransportationLaneFact origin cmd.DestinationLocation
                            return origin, laneOpt
                        })
                    |> Task.WhenAll
                    |> TaskResult.ofTaskValue

                let! laneEntries =
                    laneResults
                    |> Array.fold
                        (fun accRes itemRes ->
                            match accRes, itemRes with
                            | Error e, _ -> Error e
                            | Ok _, Error e -> Error e
                            | Ok acc, Ok entry -> Ok(entry :: acc))
                        (Ok [])
                    |> TaskResult.ofResult

                let laneByOrigin =
                    laneEntries
                    |> List.choose (fun (origin, laneOpt) -> laneOpt |> Option.map (fun l -> origin, l))
                    |> Map.ofList

                let laneFinder origin dest =
                    if dest = cmd.DestinationLocation then
                        Map.tryFind origin laneByOrigin
                    else
                        None

                let assessmentResult =
                    Behaviors.evaluateATP
                        policy
                        itemExists
                        destExists
                        custExists
                        inventoryFacts
                        laneFinder
                        itemCost.StandardCogs
                        itemCost.ListPrice
                        cmd

                return! assessmentResult |> Result.mapError ApplicationError.fromDomainError |> TaskResult.ofResult
            }

        { Evaluate = evaluate }

