namespace Medhavi.Supply.CollaborateWithSuppliers.SupplierCommitment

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
open ACL

type SupplierEvaluationFactsProvider = SupplierId -> ItemId -> TaskResult<Decisions.ResponseEvaluationFacts, ApplicationError>

type Capabilities =
    { RecordRequest: RecordEnterpriseRequestReq -> Task<Result<SupplierCommitment, ApplicationError>>
      RecordResponse: RecordSupplierResponseReq -> Task<Result<SupplierCommitment, ApplicationError>> }

module Capabilities =
    let create
        (repo: Repository<SupplierCommitment, SupplierCommitmentId, SupplierCommitmentEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (deps: AggregateStages.EnvelopeStoreDependencies<SupplierCommitmentEvent>)
        (factsProvider: SupplierEvaluationFactsProvider)
        : Capabilities =

        let recordRequest (req: RecordEnterpriseRequestReq) : Task<Result<SupplierCommitment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation (toRecordRequestCmd req)

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: RecordEnterpriseRequestCmd) -> SupplierCommitmentId.ofComposite c.SupplierId c.ItemId c.RequiredDate)
                        recordRequest
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        let recordResponse (req: RecordSupplierResponseReq) : Task<Result<SupplierCommitment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation (toRecordResponseCmd req)
                let commitmentId = SupplierCommitmentId.ofComposite cmd.SupplierId cmd.ItemId cmd.RequiredDate

                let! (_existing: SupplierCommitment) =
                    repo.Get commitmentId
                    |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError
                    |> TaskResult.ofOption(
                        DomainError.notFound("SupplierCommitment", (ItemId.value cmd.ItemId), $"{SupplierId.value cmd.SupplierId}#{ItemId.value cmd.ItemId}")
                        |> ApplicationError.fromDomainError
                    )

                let! (facts: Decisions.ResponseEvaluationFacts) =
                    factsProvider cmd.SupplierId cmd.ItemId

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: RecordSupplierResponseCmd) -> SupplierCommitmentId.ofComposite c.SupplierId c.ItemId c.RequiredDate)
                        (recordResponse facts)
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        { RecordRequest = recordRequest
          RecordResponse = recordResponse }
