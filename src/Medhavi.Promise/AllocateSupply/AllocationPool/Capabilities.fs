namespace Medhavi.Promise.AllocateSupply.AllocationPool

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.Promise
open Medhavi.Promise
open Model
open Policies

/// CA-P-002 Allocate Supply and Manage Priority Aggregate Capabilities
type Capabilities =
    { Initialize: InitializeAllocationPoolReq -> Task<Result<AllocationPool, ApplicationError>>
      DrawQuota: DrawAllocationQuotaReq -> Task<Result<AllocationPool, ApplicationError>>
      Rebalance: RebalancePoolsReq -> Task<Result<AllocationPool, ApplicationError>>
      CalculatePriority: CalculateDynamicPriorityReq -> Task<Result<DynamicOrderPriority, ApplicationError>> }

module Capabilities =
    let create
        (repo: Repository<AllocationPool, AllocationPoolId, AllocationPoolEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (govPolicy: AllocationGovernancePolicy)
        (overdrawPolicy: ChannelOverdrawPolicy)
        (priorityPolicy: DynamicOrderPriorityPolicy)
        (deps: AggregateStages.EnvelopeStoreDependencies<AllocationPoolEvent>)
        (ports: PromisePorts)
        : Capabilities =

        let initialize (req: InitializeAllocationPoolReq) : Task<Result<AllocationPool, ApplicationError>> =
            taskResult {
                let! cmd: InitializeAllocationPoolCmd = liftValidation (ACL.toInitializeCmd req)

                do! requireEntityExists ports.PlanningScopeExists cmd.PlanningScopeId "PlanningScope" PlanningScopeId.value
                do! requireEntityExists ports.ItemExists cmd.Item "Item" ItemId.value
                do! requireEntityExists ports.LocationExists cmd.Location "Location" LocationId.value

                let decideFn = Behaviors.initialize govPolicy true true true
                let pipeline = CommandPipeline.create repo (fun (c: InitializeAllocationPoolCmd) -> c.PoolId) decideFn deps
                return! runPipeline pipeline publishKnowledge id cmd
            }

        let drawQuota (req: DrawAllocationQuotaReq) : Task<Result<AllocationPool, ApplicationError>> =
            taskResult {
                let! cmd: DrawAllocationQuotaCmd = liftValidation (ACL.toDrawQuotaCmd req)
                let decideFn = Behaviors.drawQuota govPolicy
                let pipeline = CommandPipeline.create repo (fun (c: DrawAllocationQuotaCmd) -> c.PoolId) decideFn deps
                return! runPipeline pipeline publishKnowledge id cmd
            }

        let rebalance (req: RebalancePoolsReq) : Task<Result<AllocationPool, ApplicationError>> =
            taskResult {
                let! cmd: RebalanceAllocationBucketsCmd = liftValidation (ACL.toRebalanceCmd req)
                let decideFn = Behaviors.rebalance govPolicy overdrawPolicy
                let pipeline = CommandPipeline.create repo (fun (c: RebalanceAllocationBucketsCmd) -> c.SourcePoolId) decideFn deps
                return! runPipeline pipeline publishKnowledge id cmd
            }

        let calculatePriority (req: CalculateDynamicPriorityReq) : Task<Result<DynamicOrderPriority, ApplicationError>> =
            taskResult {
                let! cmd: CalculateDynamicPriorityCmd = liftValidation (ACL.toCalculatePriorityCmd req)

                let! customerExists = ports.CustomerExists cmd.CustomerId
                let! itemExists = ports.ItemExists cmd.Item
                let! customerProfile = ports.GetCustomerProfileFact cmd.CustomerId
                let! itemCost = ports.GetItemCostFact cmd.Item
                let! planningPriority = ports.GetItemPlanningPriority cmd.Item

                let! (customerTier, penaltyRate) =
                    match customerProfile with
                    | Some p -> TaskResult.return' (p.CustomerTier, p.DailyPenaltyRatePct)
                    | None ->
                        TaskResult.fail(
                            ApplicationError.Domain(
                                DomainError.notFound("CustomerProfile", CustomerId.value cmd.CustomerId)
                            )
                        )

                let! standardCogs =
                    match itemCost with
                    | Some c -> TaskResult.return' c.StandardCogs
                    | None ->
                        TaskResult.fail(
                            ApplicationError.Domain(DomainError.notFound("ItemCost", ItemId.value cmd.Item))
                        )

                let! itemCriticalityOpt =
                    match planningPriority with
                    | None -> TaskResult.return' None
                    | Some pp when pp.PriorityScore > 0m -> TaskResult.return' (Some pp.PriorityScore)
                    | Some pp ->
                        match pp.PriorityTier.Trim().ToLowerInvariant() with
                        | "critical" -> TaskResult.return' (Some 100.0m)
                        | "high" -> TaskResult.return' (Some 85.0m)
                        | "medium" -> TaskResult.return' (Some 55.0m)
                        | "low" -> TaskResult.return' (Some 30.0m)
                        | other ->
                            TaskResult.fail(
                                ApplicationError.Domain(
                                    DomainError.validation $"Unrecognized PriorityTier '{other}' for item '{ItemId.value cmd.Item}'."
                                )
                            )

                let priorityResult =
                    Behaviors.calculatePriority
                        priorityPolicy
                        customerExists
                        itemExists
                        customerTier
                        standardCogs
                        penaltyRate
                        itemCriticalityOpt
                        cmd

                return! priorityResult |> Result.mapError ApplicationError.fromDomainError |> TaskResult.ofResult
            }

        { Initialize = initialize
          DrawQuota = drawQuota
          Rebalance = rebalance
          CalculatePriority = calculatePriority }

