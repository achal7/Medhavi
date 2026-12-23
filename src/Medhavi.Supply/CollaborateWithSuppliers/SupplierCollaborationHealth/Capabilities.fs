namespace Medhavi.Supply.CollaborateWithSuppliers.SupplierCollaborationHealth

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
open Behaviors
open ACL

type ScopeAssessmentsProvider = PlanningScopeId -> TaskResult<SupplierCommitmentAssessmentFact list, ApplicationError>

type Capabilities =
    { Publish: PublishSupplierCollaborationHealthAssessmentReq -> Task<Result<SupplierCollaborationHealthAssessment, ApplicationError>> }

module Capabilities =
    let create
        (repo: Repository<SupplierCollaborationHealthAssessment, SupplierCollaborationHealthAssessmentId, SupplierCollaborationHealthEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (deps: AggregateStages.EnvelopeStoreDependencies<SupplierCollaborationHealthEvent>)
        (assessmentsProvider: ScopeAssessmentsProvider)
        (policy: SupplierCollaborationHealthPolicy)
        : Capabilities =

        let publish (req: PublishSupplierCollaborationHealthAssessmentReq) : Task<Result<SupplierCollaborationHealthAssessment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation (toPublishCmd req)

                let! (assessments: SupplierCommitmentAssessmentFact list) =
                    assessmentsProvider cmd.AssessmentScopeId

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: PublishSupplierCollaborationHealthCmd) ->
                            SupplierCollaborationHealthAssessmentId.ofScopeAndPeriod c.AssessmentScopeId c.EvaluationPeriodId)
                        (publish assessments policy)
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        { Publish = publish }
