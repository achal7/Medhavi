namespace Medhavi.Supply.ProcureMaterials.ProcurementPlan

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
open Behaviors

type ProcurementPlanFactsProvider =
    PlanningScopeId -> TaskResult<RecommendationSummaryFact list * int, ApplicationError>

type Capabilities =
    { Publish: PublishProcurementPlanReq -> Task<Result<ProcurementPlan, ApplicationError>> }

module Capabilities =

    let create
        (repo: Repository<ProcurementPlan, ProcurementPlanId, ProcurementPlanEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (deps: AggregateStages.EnvelopeStoreDependencies<ProcurementPlanEvent>)
        (factsProvider: ProcurementPlanFactsProvider)
        (policy: PlanPublicationPolicyConfig)
        : Capabilities =

        let publish (req: PublishProcurementPlanReq) : Task<Result<ProcurementPlan, ApplicationError>> =
            taskResult {
                let! (cmd: PublishProcurementPlanCmd) = liftValidation (ACL.toPublishPlanCmd req)
                let! (recommendations: RecommendationSummaryFact list, totalActiveReqs: int) =
                    factsProvider cmd.PlanningScopeId

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: PublishProcurementPlanCmd) -> ProcurementPlanId.ofScopeAndPeriod c.PlanningScopeId c.PlanningCycleId)
                        (publishPlan recommendations totalActiveReqs policy)
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        { Publish = publish }
