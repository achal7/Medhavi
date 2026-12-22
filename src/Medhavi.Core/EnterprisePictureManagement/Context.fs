module Medhavi.Core.EnterprisePictureManagement.Context

open System.Threading
open Medhavi
open Medhavi.SemanticModel
open Medhavi.Common
open Medhavi.Contracts.Core
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.Core.EnterprisePictureManagement.Workflows
open Model
open Projection

type EnterprisePictureContext =
    {
        Commands: EnterprisePictureApi
        Queries: Projection
        Dispose: unit -> unit
    }

type CrossDomainQueryPorts =
    {
        GetActiveDemandReferences: PlanningScopeId -> Tasks.Task<DemandId list>
        GetAvailableSupplyReferences: PlanningScopeId -> Tasks.Task<SupplyId list>
        GetCurrentInventoryReferences: PlanningScopeId -> Tasks.Task<InventoryId list>
    }

let create
    (repo: Repository<SemanticModel.EnterprisePicture, SemanticModel.PlanningScopeId, EnterprisePictureEvent>)
    (deps: EnvelopeStoreDependencies<EnterprisePictureEvent>)
    (createQueryService:
        CreateQueryService<EnterprisePictureEvent, EnterprisePictureDto, SemanticModel.PlanningScopeId>)
    (publishKnowledge: KnowledgeRepresentation)
    (policy: EnterprisePicturePolicy)
    : TaskResult<EnterprisePictureContext, ApplicationError> =
    taskResult {

        // 1. Create capabilities
        let commands = Capabilities.create repo publishKnowledge policy deps

        // 2. Projection
        let! aggregates: SemanticModel.EnterprisePicture list =
            repo.GetAll()
            |> TaskResult.mapError(fun repoErr -> Infrastructure(Database $"%A{repoErr}"))

        let! projection, dispose = createProjection createQueryService aggregates

        // 3. Wire FS-C-002: Picture Publication Workflow (materiality gate)
        let publicationDeps: PicturePublication.PublicationDependencies =
            {
                EnterprisePictureApi = commands
                Subscribe = deps.Subscribe
                Codec = Foundation.Codec.json<SharedKernel.BusinessNotifications.PictureVersionComposedNotification>
            }

        let! publicationSubscription: System.IDisposable =
            PicturePublication.create publicationDeps CancellationToken.None
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError(fun err ->
                Infrastructure(EventStore($"Failed to create picture publication workflow: {err}")))

        // 4. Wire BN-C-001 Notification Node strictly after EV-C-002 exists
        let notificationDeps: PictureNotification.NotificationDependencies =
            {
                Subscribe = deps.Subscribe
                DispatchEnvelope = deps.DispatchEnvelope
                LoadPicture = repo.Get
                EventCodec = Foundation.Codec.json<EnterprisePictureEvent>
            }

        let! notificationSubscription: System.IDisposable =
            PictureNotification.create notificationDeps CancellationToken.None
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError(fun err ->
                Infrastructure(EventStore($"Failed to create picture notification workflow: {err}")))

        let dispose () =
            dispose()
            publicationSubscription.Dispose()
            notificationSubscription.Dispose()

        return
            {
                Commands = commands
                Queries = projection
                Dispose = dispose
            }
    }
