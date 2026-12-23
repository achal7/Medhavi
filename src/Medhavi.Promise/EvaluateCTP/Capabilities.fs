namespace Medhavi.Promise.EvaluateCTP

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Contracts.Promise
open Medhavi.Promise
open Model
open Policies

/// CA-P-005 Evaluate Capable-to-Promise Capabilities
type Capabilities =
    { Evaluate: EvaluateCTPOptionsReq -> Task<Result<CTPFeasibilityAssessment, ApplicationError>> }

module Capabilities =
    let create
        (policy: CapableToPromisePolicy)
        (atpPolicy: EvaluateATP.Policies.MultiOptionPromisingPolicy)
        (ports: PromisePorts)
        : Capabilities =

        let evaluate (req: EvaluateCTPOptionsReq) : Task<Result<CTPFeasibilityAssessment, ApplicationError>> =
            taskResult {
                let! cmd: EvaluateCTPOptionsCmd = liftValidation (ACL.toEvaluateCmd req)

                let! itemExists = protect (ports.ItemExists cmd.Item)
                let! plantExists = protect (ports.LocationExists cmd.PlantLocation)
                let! custExists = protect (ports.CustomerExists cmd.CustomerId)
                let! bomComponents = protect (ports.GetBomComponentFacts cmd.Item)
                let! itemCostOpt = protect (ports.GetItemCostFact cmd.Item)
                let! itemCost =
                    match itemCostOpt with
                    | Some cost -> TaskResult.return' cost
                    | None -> TaskResult.fail(ApplicationError.Domain(DomainError.notFound("ItemCost", ItemId.value cmd.Item)))

                let! lane = protect (ports.GetTransportationLaneFact cmd.PlantLocation cmd.DestinationLocation)

                let shiftEnd =
                    let fin = (Timestamp.value cmd.RequestedDeliveryDate).AddDays(30.0)
                    Timestamp.create fin |> Result.defaultWith (fun _ -> cmd.RequestedDeliveryDate)

                let! capacitySlots = protect (ports.GetCapacitySlotFacts cmd.ResourceId cmd.RequestedDeliveryDate shiftEnd)

                let assessmentResult =
                    Behaviors.evaluateCTP
                        policy
                        atpPolicy
                        itemExists
                        plantExists
                        custExists
                        bomComponents
                        capacitySlots
                        lane
                        itemCost.StandardCogs
                        itemCost.ListPrice
                        cmd

                return! assessmentResult |> Result.mapError ApplicationError.fromDomainError |> TaskResult.ofResult
            }

        { Evaluate = evaluate }

