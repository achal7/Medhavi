namespace Medhavi.Core.EnterprisePictureManagement

open Medhavi.SemanticModel
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi
open Model
open Medhavi.Core
open Medhavi.Core.BoundaryHelpers

type EnterprisePictureDto = Contracts.Core.EnterprisePicture

/// CA-C-019 Enterprise Picture Management Capabilities
type Capabilities =
    {
        Compose:
            Contracts.Core.ComposePictureVersionReq
                -> System.Threading.Tasks.Task<Result<EnterprisePictureDto, ApplicationError>>
        Publish:
            Contracts.Core.PublishPictureVersionReq
                -> System.Threading.Tasks.Task<Result<EnterprisePictureDto, ApplicationError>>
    }

module Capabilities =
    let create
        (repo: Repository<EnterprisePicture, PlanningScopeId, EnterprisePictureEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (policy: EnterprisePicturePolicy)
        (deps: AggregateStages.EnvelopeStoreDependencies<EnterprisePictureEvent>)
        : Capabilities =

        let decider = Behaviors.decide policy

        let getId (cmd: EnterprisePictureCmd) = cmd.PlanningScopeId

        let pipeline = CommandPipeline.create repo getId decider deps

        {
            Compose =
                let cmd = ACL.toComposeCmd >> Validation.map EnterprisePictureCmd.Compose

                fun req -> CommandCapabilities.runCapability cmd pipeline publishKnowledge Projection.mapToDto id req
            Publish =
                let cmd = ACL.toPublishCmd >> Validation.map EnterprisePictureCmd.Publish

                fun req -> CommandCapabilities.runCapability cmd pipeline publishKnowledge Projection.mapToDto id req
        }

    /// Adapts the internal API to the external ApiError boundary contract.
    let toPublicApi (internalApi: Capabilities) : Contracts.Core.EnterprisePictureApi =
        {
            Compose = internalApi.Compose >> TaskResult.mapError mapAppErrorToApiError
            Publish = internalApi.Publish >> TaskResult.mapError mapAppErrorToApiError
        }
