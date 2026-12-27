namespace Medhavi.Supply.ScheduleProduction.ProductionSchedule

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.Supply
open Medhavi.Supply
open Model
open Policies

/// SE-S-070 — Production Schedule Capability Handler
/// Traces to: Supply Intelligence Specification §4.3.1 (SE-S-070, AB-S-060)
type Capabilities =
    { Create: CreateProductionScheduleReq -> Task<Result<ProductionScheduleAggregate, ApplicationError>> }

module Capabilities =
    let create
        (repo: Repository<ProductionScheduleAggregate, string, ProductionScheduleEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (policy: SchedulingPolicyConfig)
        (deps: AggregateStages.EnvelopeStoreDependencies<ProductionScheduleEvent>)
        (ports: SupplyPorts)
        : Capabilities =

        let handleCreate (req: CreateProductionScheduleReq) : Task<Result<ProductionScheduleAggregate, ApplicationError>> =
            taskResult {
                let! scopeId = liftValidation (validatePlanningScopeId req.PlanningScopeId)
                do! requireEntityExists ports.PlanningScopeExists scopeId "PlanningScope" PlanningScopeId.value

                let! (publishedPlanVerOpt: int option) = ports.GetLatestPublishedSupplyPlanVersion scopeId

                let! sourceSupplyPlanVersion =
                    match publishedPlanVerOpt with
                    | Some ver -> TaskResult.return' ver
                    | None ->
                        TaskResult.fail(
                            ApplicationError.Domain(
                                DomainError.notFound("PublishedSupplyPlan", PlanningScopeId.value scopeId)
                            )
                        )

                let! cmd: CreateProductionScheduleCmd =
                    liftValidation (ACL.toCreateCmd sourceSupplyPlanVersion policy.PolicyVersion req)

                let! (reqs: PlannedProductionRequirementFact list) = ports.GetPlannedProductionRequirements cmd.ResourceId cmd.PlanningPeriodId
                let! (availOpt: ResourceAvailabilityFact option) = ports.GetResourceAvailabilityFacts cmd.ResourceId cmd.PlanningPeriodId
                let! (chgMatrix: ChangeoverMatrixFact) = ports.GetChangeoverMatrix cmd.ResourceId
                let! (priorOpt: ActiveScheduleFact option) = ports.GetPriorActiveScheduleFact cmd.ResourceId cmd.PlanningPeriodId cmd.ScheduleType

                match availOpt with
                | None ->
                    return! TaskResult.fail (Domain (ruleViolationWithDetail ArsIdentifiers.Rules.productionScheduleCreationEligibility $"Resource availability facts not found for {PhysicalResourceId.value cmd.ResourceId}"))
                | Some avail ->
                    let decider = Behaviors.decide reqs avail chgMatrix priorOpt policy
                    let getId (c: CreateProductionScheduleCmd) =
                        $"SCHED-{PhysicalResourceId.value c.ResourceId}-{PlanningPeriodId.value c.PlanningPeriodId}-{c.ScheduleType}"
                    let pipeline = CommandPipeline.create repo getId decider deps
                    return! runPipeline pipeline publishKnowledge id cmd
            }

        { Create = handleCreate }
