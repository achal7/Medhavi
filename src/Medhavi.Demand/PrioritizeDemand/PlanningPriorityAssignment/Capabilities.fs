namespace Medhavi.Demand.PrioritizeDemand.PlanningPriorityAssignment

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Model
open Policies

type Capabilities =
    { Prioritize: PrioritizePlanningEntityReq -> Task<Result<PlanningPriorityAssignment, ApplicationError>>
      Override: OverridePlanningPriorityReq -> Task<Result<PlanningPriorityAssignment, ApplicationError>> }

module Capabilities =
    let private liftValidation validationResult =
        validationResult
        |> Validation.toResult
        |> Result.mapError(fun errs ->
            let domainErrs = errs |> List.map(fun e -> ("", $"{e}"))
            ApplicationError.Validation domainErrs)

    let create
        (repo: Repository<PlanningPriorityAssignment, PlanningPriorityAssignmentId, PlanningPriorityEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (getPolicy: unit -> Task<PrioritizationPolicy>)
        (getOverridePolicy: unit -> Task<PrioritizationOverridePolicy>)
        (deps: EnvelopeStoreDependencies<PlanningPriorityEvent>)
        (ports: DemandPorts)
        : Capabilities =

        let prioritize (req: PrioritizePlanningEntityReq) : Task<Result<PlanningPriorityAssignment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation(ACL.toPrioritizeCmd (Medhavi.SemanticModel.Timestamp.now()) req)
                let! policy = protect(getPolicy ())

                // Attempt to enrich missing dimensions via ports
                let! effectiveCmd =
                    taskResult {
                        let! revOpt =
                            match cmd.RevenueContribution with
                            | Some v -> TaskResult.return'(Some v)
                            | None -> ports.GetRevenueContribution cmd.EntityType.AsString cmd.EntityId

                        let! stratOpt =
                            match cmd.StrategicImportance with
                            | Some v -> TaskResult.return'(Some v)
                            | None -> ports.GetStrategicImportance cmd.EntityType.AsString cmd.EntityId

                        let! riskOpt =
                            match cmd.RiskExposure with
                            | Some v -> TaskResult.return'(Some v)
                            | None -> ports.GetRiskExposure cmd.EntityType.AsString cmd.EntityId

                        let! contOpt =
                            match cmd.ContractualObligation with
                            | Some v -> TaskResult.return'(Some v)
                            | None -> ports.GetContractualObligation cmd.EntityType.AsString cmd.EntityId

                        return
                            { cmd with
                                RevenueContribution = revOpt
                                StrategicImportance = stratOpt
                                RiskExposure = riskOpt
                                ContractualObligation = contOpt }
                    }

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: PrioritizePlanningEntityCmd) -> c.AssignmentId)
                        (Behaviors.prioritizePlanningEntity policy (System.Guid.NewGuid().ToString()))
                        deps

                return! runPipeline pipeline publishKnowledge id effectiveCmd
            }

        let overridePriority
            (req: OverridePlanningPriorityReq)
            : Task<Result<PlanningPriorityAssignment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation(ACL.toOverrideCmd (Medhavi.SemanticModel.Timestamp.now()) req)
                let! overridePolicy = protect(getOverridePolicy ())

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: OverridePlanningPriorityCmd) -> c.AssignmentId)
                        (Behaviors.overridePlanningPriority overridePolicy (System.Guid.NewGuid().ToString()))
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        { Prioritize = prioritize
          Override = overridePriority }
