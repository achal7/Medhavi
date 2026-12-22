module Medhavi.Demand.DemandManagement.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Observation
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.SemanticModel
open Medhavi.Contracts
open Medhavi.Contracts.SemanticModel
open Medhavi.Demand.ArsIdentifiers
open Medhavi.Demand.BoundaryHelpers
open Model
open Policies

let create
    (repo: Repository<Demand, DemandId, DemandEvent>)
    (publishKnowledge: KnowledgeRepresentation)
    (policy: DemandManagementPolicy)
    (deps: AggregateStages.EnvelopeStoreDependencies<DemandEvent>)
    : DemandApi =

    let record (req: RecordDemandReq) : Task<Result<DemandDto, ApiError>> =
        taskResult {
            let! cmd = liftValidation(ACL.toRecordCmd req)

            let pipeline =
                CommandPipeline.create repo (fun (c: RecordDemandCmd) -> c.DemandId) (Behaviors.record policy) deps

            return! runPipeline pipeline publishKnowledge Projections.mapToDto cmd
        }
        |> TaskResult.mapError mapAppErrorToApiError

    let satisfy (req: SatisfyDemandReq) : Task<Result<DemandDto, ApiError>> =
        taskResult {
            let! cmd: SatisfyDemandCmd = liftValidation(ACL.toSatisfyCmd req)
            let pipeline = CommandPipeline.create repo (fun (c: SatisfyDemandCmd) -> c.DemandId) Behaviors.satisfy deps
            return! runPipeline pipeline publishKnowledge Projections.mapToDto cmd
        }
        |> TaskResult.mapError mapAppErrorToApiError

    let cancel (req: CancelDemandReq) : Task<Result<DemandDto, ApiError>> =
        taskResult {
            let! cmd: CancelDemandCmd = liftValidation(ACL.toCancelCmd req)
            let pipeline = CommandPipeline.create repo (fun (c: CancelDemandCmd) -> c.DemandId) Behaviors.cancel deps
            return! runPipeline pipeline publishKnowledge Projections.mapToDto cmd
        }
        |> TaskResult.mapError mapAppErrorToApiError

    {
        Record = record
        Satisfy = satisfy
        Cancel = cancel
    }
