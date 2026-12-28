namespace Medhavi.Demand.UnderstandDemand.DemandObservation

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Medhavi.Demand.Helpers
open Medhavi.Demand.UnderstandDemand.DemandObservation
open Model
open Policies

type Capabilities =
    {
        Receive: ReceiveObservationReq -> TaskResult<DemandObservationDto, ApplicationError>
        Evaluate: EvaluateObservationReq -> TaskResult<DemandObservationDto, ApplicationError>
        Accept: AcceptObservationReq -> TaskResult<DemandObservationDto, ApplicationError>
        Reject: RejectObservationReq -> TaskResult<DemandObservationDto, ApplicationError>
    }

module Capabilities =
    let private hasDuplicateInWindow
        (repo: Repository<DemandObservation, DemandObservationId, ObservationEvent>)
        (policy: DemandDataAcceptancePolicy)
        (obsId: Option<DemandObservationId>)
        (source: string)
        (obsType: VocabularyEntryId)
        (item: ItemId)
        (location: LocationId)
        (quantity: Quantity)
        (businessTime: Timestamp)
        (observationTime: Timestamp)
        : TaskResult<bool, ApplicationError> =
        taskResult {
            let! windowStart: Timestamp =
                (Timestamp.value observationTime).AddHours(-float policy.DuplicateDetectionWindowHours)
                |> Timestamp.create
                |> Result.mapError(mapSemanticValidationToDomainError >> ApplicationError.fromDomainError)
                |> TaskResult.ofResult

            let windowEnd = observationTime

            let! observations: DemandObservation list =
                repo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

            let recentObs =
                observations
                |> List.filter(fun o ->
                    o.Item = item
                    && o.Location = location
                    && o.SourceSystemProvenance = source
                    && o.ObservationType = obsType
                    && o.ObservationTime >= windowStart
                    && o.ObservationTime <= windowEnd)

            return
                recentObs
                |> List.exists(fun ro ->
                    let isDifferentObservation =
                        match obsId with
                        | Some id -> ro.ObservationId <> id
                        | None -> true

                    isDifferentObservation && ro.Quantity = quantity && ro.BusinessTime = businessTime)
        }

    let private ensureNoDuplicate
        (repo: Repository<DemandObservation, DemandObservationId, ObservationEvent>)
        (policy: DemandDataAcceptancePolicy)
        (obsId: Option<DemandObservationId>)
        (source: string)
        (obsType: VocabularyEntryId)
        (item: ItemId)
        (location: LocationId)
        (quantity: Quantity)
        (businessTime: Timestamp)
        (observationTime: Timestamp)
        : TaskResult<unit, ApplicationError> =
        taskResult {
            let! isDuplicate =
                hasDuplicateInWindow
                    repo
                    policy
                    obsId
                    source
                    obsType
                    item
                    location
                    quantity
                    businessTime
                    observationTime

            if isDuplicate then
                return!
                    TaskResult.fail(
                        Domain(DomainError.conflict $"{Rules.duplicateDataDetection.Id}: Duplicate within window")
                    )
            else
                return ()
        }

    let create
        (repo: Repository<DemandObservation, DemandObservationId, ObservationEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (getPolicy: unit -> Task<DemandDataAcceptancePolicy>)
        (deps: AggregateStages.EnvelopeStoreDependencies<ObservationEvent>)
        (ports: DemandPorts)
        : Capabilities =

        let receive (req: ReceiveObservationReq) : Task<Result<DemandObservationDto, ApplicationError>> =
            taskResult {
                // Step 1: Lift validation
                let! cmd = liftValidation(ACL.toReceiveCmd req)
                let! policy = protect(getPolicy())

                // Step 2: Ensure Item exists (using primitive)
                do! requireEntityExists ports.IsItemExists cmd.Item "Item" ItemId.value

                // Step 3: Ensure Location exists (using primitive)
                do! requireEntityExists ports.IsLocationExists cmd.Location "Location" LocationId.value

                // Step 4: Ensure no duplicate on receipt (FS-D-001)
                let! _: unit =
                    ensureNoDuplicate
                        repo
                        policy
                        (Some cmd.ObservationId)
                        cmd.SourceSystemProvenance
                        cmd.ObservationType
                        cmd.Item
                        cmd.Location
                        cmd.Quantity
                        cmd.BusinessTime
                        cmd.ObservationTime

                // Step 5: Execute pipeline
                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: ReceiveObservationCmd) -> c.ObservationId)
                        Behaviors.receive
                        deps

                return! runPipeline pipeline publishKnowledge Projection.mapToDto cmd
            }

        let evaluate (req: EvaluateObservationReq) : Task<Result<DemandObservationDto, ApplicationError>> =
            taskResult {
                // Step 1: Lift validation
                let! cmd: EvaluateObservationCmd = liftValidation(ACL.toEvaluateCmd req)

                // Step 2: Fetch current observation context from Read Model
                let! obs: DemandObservation =
                    repo.Get cmd.ObservationId
                    |> TaskResult.mapError(Repository.mapRepositoryErrorToApplicationError)
                    |> TaskResult.ofOption(
                        DomainError.notFound("DemandObservation", req.ObservationId) |> ApplicationError.fromDomainError
                    )

                let! policy = protect(getPolicy())

                // Step 3: Fetch source reliability from port
                let! sourceReliability = ports.SourceReliability obs.SourceSystemProvenance

                // Step 4: Evaluate duplicate detection against BusinessTime within governed window (BR-D-203 / DE-D-001)
                let! hasDuplicate =
                    hasDuplicateInWindow
                        repo
                        policy
                        (Some cmd.ObservationId)
                        obs.SourceSystemProvenance
                        obs.ObservationType
                        obs.Item
                        obs.Location
                        obs.Quantity
                        obs.BusinessTime
                        obs.ObservationTime

                // Step 5: Execute pipeline
                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun _ -> cmd.ObservationId)
                        (Behaviors.evaluate policy sourceReliability hasDuplicate (System.Guid.NewGuid().ToString()))
                        deps

                return! runPipeline pipeline publishKnowledge Projection.mapToDto cmd
            }

        let accept (req: AcceptObservationReq) =
            taskResult {
                // Step 1: Lift validation
                let! cmd: AcceptObservationCmd = liftValidation(ACL.toAcceptCmd req)
                let oid = cmd.ObservationId

                // Step 3: Execute pipeline
                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun _ -> oid)
                        (Behaviors.accept (Timestamp.now()) (System.Guid.NewGuid().ToString()))
                        deps
                return! runPipeline pipeline publishKnowledge Projection.mapToDto cmd
            }

        let reject (req: RejectObservationReq) =
            taskResult {
                // Step 1: Lift validation
                let! cmd: RejectObservationCmd = liftValidation(ACL.toRejectCmd req)
                let oid = cmd.ObservationId

                // Step 3: Execute pipeline
                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun _ -> oid)
                        (Behaviors.reject (Timestamp.now()) (System.Guid.NewGuid().ToString()))
                        deps
                return! runPipeline pipeline publishKnowledge Projection.mapToDto cmd
            }

        {
            Receive = receive
            Evaluate = evaluate
            Accept = accept
            Reject = reject
        }
