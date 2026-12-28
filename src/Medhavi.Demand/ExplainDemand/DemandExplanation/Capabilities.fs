namespace Medhavi.Demand.ExplainDemand.DemandExplanation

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
    {
        Establish: EstablishDemandExplanationReq -> Task<Result<DemandExplanation, ApplicationError>>
        GetById: DemandExplanationId -> Task<Result<DemandExplanation option, ApplicationError>>
    }

module Capabilities =
    let private liftValidation validationResult =
        validationResult
        |> Validation.toResult
        |> Result.mapError(fun errs ->
            let domainErrs = errs |> List.map(fun e -> ("", $"{e}"))
            ApplicationError.Validation domainErrs)

    let create
        (repo: Repository<DemandExplanation, DemandExplanationId, DemandExplanationEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (getPolicy: unit -> Task<ExplanationGovernancePolicy>)
        (deps: EnvelopeStoreDependencies<DemandExplanationEvent>)
        (explainPorts: Ports.ExplainDemandPorts)
        : Capabilities =

        let establish (req: EstablishDemandExplanationReq) : Task<Result<DemandExplanation, ApplicationError>> =
            taskResult {
                let! policy = protect(getPolicy())
                let! directTraces = explainPorts.GetDecisionTraces req.ExplainedArtifactType req.ExplainedArtifactId

                let causalIds = directTraces |> List.collect(fun t -> t.CausalDecisionIds) |> List.distinct

                let! chainedTraces =
                    if causalIds.IsEmpty then
                        TaskResult.return' []
                    else
                        explainPorts.GetCausalChain causalIds

                let! sourceRefs = explainPorts.GetSourceArtifactRefs req.ExplainedArtifactType req.ExplainedArtifactId

                let allTraces = (directTraces @ chainedTraces) |> List.distinctBy(fun t -> t.DecisionId)

                let! cmd = liftValidation(ACL.toEstablishCmdWithEvidence (Medhavi.SemanticModel.Timestamp.now()) policy allTraces sourceRefs req)

                // 1. Check idempotency: If explanation already exists for this exact artifact version, return existing
                let! existingOpt =
                    repo.Get cmd.ExplanationId
                    |> TaskResult.ofTask
                    |> TaskResult.mapError(fun repoErr -> Infrastructure(Database(sprintf "%A" repoErr)))

                match existingOpt with
                | Some existing -> return existing
                | None ->
                    let pipeline =
                        CommandPipeline.create
                            repo
                            (fun (c: EstablishExplanationCmd) -> c.ExplanationId)
                            (Behaviors.establishExplanation policy)
                            deps

                    return! runPipeline pipeline publishKnowledge id cmd
            }

        let getById (id: DemandExplanationId) : Task<Result<DemandExplanation option, ApplicationError>> =
            repo.Get id
            |> TaskResult.ofTask
            |> TaskResult.mapError(fun repoErr -> Infrastructure(Database(sprintf "%A" repoErr)))

        {
            Establish = establish
            GetById = getById
        }
