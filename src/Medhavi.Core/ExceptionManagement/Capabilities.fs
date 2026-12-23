namespace Medhavi.Core.ExceptionManagement

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Common.Validation
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.SemanticModel
open Medhavi.Core.ArsIdentifiers
open Model
open Policies
open Medhavi.Core
open Medhavi.Core.BoundaryHelpers

/// CA-C-020 Exception Management Capabilities
type Capabilities =
    {
        ProcessEvidence: ExceptionEvidenceReq -> Task<Result<ExceptionDto, ApplicationError>>
        Resolve: ResolveExceptionReq -> Task<Result<ExceptionDto, ApplicationError>>
    }

module Capabilities =
    let getId (cmd: ExceptionCmd) =
        match cmd with
        | ProcessEvidence c -> c.ExceptionId
        | Resolve c -> c.ExceptionId

    /// Creates the internal ApplicationError-returning API for intra-BC workflow composition.
    let create
        (repo: Repository<CoreException, ExceptionId, ExceptionEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (policy: ExceptionManagementPolicy)
        (deps: AggregateStages.EnvelopeStoreDependencies<ExceptionEvent>)
        (getCurrentSeverity: ExceptionId -> Task<VocabularyEntryId option>)
        =
        {
            ProcessEvidence =
                fun req ->
                    task {
                        let validatedCmd = ACL.toProcessEvidenceCmd req

                        match validatedCmd with
                        | Valid cmd ->
                            let! currentSeverity = getCurrentSeverity cmd.ExceptionId
                            let decider = Behaviors.decide policy currentSeverity
                            let pipeline = CommandPipeline.create repo getId decider deps

                            return!
                                CommandCapabilities.runCapability
                                    (fun c -> Valid(ExceptionCmd.ProcessEvidence c))
                                    pipeline
                                    publishKnowledge
                                    (fun agg -> Projections.mapToDto agg currentSeverity)
                                    id
                                    cmd
                        | Invalid errs ->
                            return Error(DomainError.combineValidationErrors errs |> ApplicationError.fromDomainError)
                    }

            Resolve =
                let cmd = ACL.toResolveCmd >> map ExceptionCmd.Resolve
                let decider = Behaviors.decide policy None
                let pipeline = CommandPipeline.create repo getId decider deps

                CommandCapabilities.runCapability
                    cmd
                    pipeline
                    publishKnowledge
                    (fun agg -> Projections.mapToDto agg None)
                    id
        }

    /// Adapts the internal API to the external ApiError boundary contract.
    let toPublicApi (internalApi: Capabilities) : ExceptionApi =
        {
            ProcessEvidence = internalApi.ProcessEvidence >> TaskResult.mapError mapAppErrorToApiError
            Resolve = internalApi.Resolve >> TaskResult.mapError mapAppErrorToApiError
        }
