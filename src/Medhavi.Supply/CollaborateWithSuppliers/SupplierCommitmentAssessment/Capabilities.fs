namespace Medhavi.Supply.CollaborateWithSuppliers.SupplierCommitmentAssessment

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

type SupplierAssessmentFactsProvider = SupplierId -> TaskResult<SupplierOpenPortfolioFact * SupplierTelemetryFact, ApplicationError>

type Capabilities =
    { Update: UpdateSupplierCommitmentAssessmentReq -> Task<Result<SupplierCommitmentAssessment, ApplicationError>> }

module Capabilities =
    let create
        (repo: Repository<SupplierCommitmentAssessment, SupplierId, SupplierCommitmentAssessmentEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (deps: AggregateStages.EnvelopeStoreDependencies<SupplierCommitmentAssessmentEvent>)
        (factsProvider: SupplierAssessmentFactsProvider)
        (policy: SupplierCollaborationPolicy)
        : Capabilities =

        let update (req: UpdateSupplierCommitmentAssessmentReq) : Task<Result<SupplierCommitmentAssessment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation (toUpdateCmd req)

                let! portfolio, telemetry =
                    factsProvider cmd.SupplierId

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: UpdateSupplierCommitmentAssessmentCmd) -> c.SupplierId)
                        (update portfolio telemetry policy)
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        { Update = update }
