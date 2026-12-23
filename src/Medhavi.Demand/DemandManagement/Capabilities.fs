namespace Medhavi.Demand.DemandManagement

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.SemanticModel
open Medhavi.Contracts.SemanticModel
open Medhavi.Demand.ArsIdentifiers
open Medhavi.Demand.BoundaryHelpers
open Model
open Policies

type Capabilities =
    {
        Record: RecordDemandReq -> Task<Result<DemandDto, ApplicationError>>
        Satisfy: SatisfyDemandReq -> Task<Result<DemandDto, ApplicationError>>
        Cancel: CancelDemandReq -> Task<Result<DemandDto, ApplicationError>>
    }

module Capabilities =
    let create
        (repo: Repository<Demand, DemandId, DemandEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (policy: DemandManagementPolicy)
        (deps: AggregateStages.EnvelopeStoreDependencies<DemandEvent>)
        : Capabilities =

        let record (req: RecordDemandReq) : Task<Result<DemandDto, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation(ACL.toRecordCmd req)

                let pipeline =
                    CommandPipeline.create repo (fun (c: RecordDemandCmd) -> c.DemandId) (Behaviors.record policy) deps

                return! runPipeline pipeline publishKnowledge Projection.mapToDto cmd
            }

        let satisfy (req: SatisfyDemandReq) : Task<Result<DemandDto, ApplicationError>> =
            taskResult {
                let! cmd: SatisfyDemandCmd = liftValidation(ACL.toSatisfyCmd req)
                let pipeline = CommandPipeline.create repo (fun (c: SatisfyDemandCmd) -> c.DemandId) Behaviors.satisfy deps
                return! runPipeline pipeline publishKnowledge Projection.mapToDto cmd
            }

        let cancel (req: CancelDemandReq) : Task<Result<DemandDto, ApplicationError>> =
            taskResult {
                let! cmd: CancelDemandCmd = liftValidation(ACL.toCancelCmd req)
                let pipeline = CommandPipeline.create repo (fun (c: CancelDemandCmd) -> c.DemandId) Behaviors.cancel deps
                return! runPipeline pipeline publishKnowledge Projection.mapToDto cmd
            }

        {
            Record = record
            Satisfy = satisfy
            Cancel = cancel
        }

    let toPublicApi (internalApi: Capabilities) : DemandApi =
        {
            Record = internalApi.Record >> TaskResult.mapError mapAppErrorToApiError
            Satisfy = internalApi.Satisfy >> TaskResult.mapError mapAppErrorToApiError
            Cancel = internalApi.Cancel >> TaskResult.mapError mapAppErrorToApiError
        }
