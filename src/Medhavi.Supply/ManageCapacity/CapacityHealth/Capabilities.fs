namespace Medhavi.Supply.ManageCapacity.CapacityHealth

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
open Medhavi.Supply.ManageCapacity.CapacityHealth
open Policies
open Model

/// SE-S-041 — Capacity Health Command Capabilities
/// Traces to: FS-S-031 (Assess Capacity Health)
type Capabilities =
    { Publish: PublishCapacityHealthReq -> Task<Result<CapacityHealthAssessment, ApplicationError>> }

type ScopePositionsTaskProvider = PlanningScopeId -> TaskResult<CapacityPositionFact list, ApplicationError>

module Capabilities =
    let create
        (repo: Repository<CapacityHealthAssessment, CapacityHealthAssessmentId, CapacityHealthEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (policy: CapacityHealthPolicy)
        (deps: AggregateStages.EnvelopeStoreDependencies<CapacityHealthEvent>)
        (ports: SupplyPorts)
        (positionsProvider: ScopePositionsTaskProvider)
        : Capabilities =

        let publish (req: PublishCapacityHealthReq) : Task<Result<CapacityHealthAssessment, ApplicationError>> =
            taskResult {
                let! cmd: PublishCapacityHealthCmd = liftValidation (ACL.toPublishCmd req)

                do! requireEntityExists ports.PlanningScopeExists cmd.AssessmentScopeId "PlanningScope" PlanningScopeId.value
                do! requireEntityExists ports.EvaluationPeriodExists cmd.EvaluationPeriodId "EvaluationPeriod" EvaluationPeriodId.value

                let! positions = positionsProvider cmd.AssessmentScopeId

                let decide = Behaviors.publish (fun _ -> positions) policy

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: PublishCapacityHealthCmd) -> CapacityHealthAssessmentId.ofScopeAndPeriod c.AssessmentScopeId c.EvaluationPeriodId)
                        decide
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        { Publish = publish }
