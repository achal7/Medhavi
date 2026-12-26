/// Subscribes to MasterData BN-M-001 into an autonomous local read model for ItemTransitionManagement (O2 ratified).
module Medhavi.Core.Module

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Core.EnterprisePictureManagement.Model
open Medhavi.Core.ExceptionManagement.Model
open Medhavi.Core.ItemTransitionManagement.Model
open Medhavi.Core.ItemTransitionManagement.Policies

type CoreConfig = { DefaultPlanningScopeId: string }

type private SnapshotMsg =
    | SetSnapshot of MasterDataCatalogPublishedNotification
    | TryGetSnapshot of AsyncReplyChannel<MasterDataCatalogPublishedNotification option>
    | StopSnapshot of AsyncReplyChannel<unit>

let private createMasterDataSnapshotReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformEnvironment) =
    let codec = Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>

    let agent =
        MailboxProcessor<SnapshotMsg>.Start(fun inbox ->
            let rec loop (current: MasterDataCatalogPublishedNotification option) =
                async {
                    match! inbox.Receive() with
                    | StopSnapshot reply ->
                        reply.Reply()
                        return ()
                    | SetSnapshot snap ->
                        let next =
                            match current with
                            | Some prev when prev.CatalogVersion > snap.CatalogVersion -> current
                            | _ -> Some snap

                        return! loop next
                    | TryGetSnapshot reply ->
                        reply.Reply current
                        return! loop current
                }

            loop None)

    let applyEnvelope (env: EnvelopedEvent) : Result<unit, ApplicationError> =
        if env.Envelope.EventType = MasterDataNotificationContracts.catalogPublished.NotificationId then
            match codec.Decode env.Envelope.DataJson with
            | Ok snap ->
                agent.Post(SetSnapshot snap)
                Ok()
            | Error err -> Error(ApplicationError.Infrastructure(InfrastructureError.Serialization $"BN-M-001: {err}"))
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Core.MasterDataSnapshot"
            (SubscriptionMode.Stream "category-MasterDataCatalogSnapshot")
            (fun env -> Task.FromResult(applyEnvelope env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply StopSnapshot |> Async.StartAsTask)

    let getSnapshot () : TaskResult<MasterDataCatalogPublishedNotification option, ApplicationError> =
        task {
            match! agent.PostAndAsyncReply TryGetSnapshot |> Async.StartAsTask with
            | Some snap -> return Ok(Some snap)
            | None ->
                match!
                    platform.EventTransport.ReadStream
                        "category-MasterDataCatalogSnapshot"
                        None
                        None
                        CancellationToken.None
                    |> TaskResult.mapError ApplicationError.Infrastructure
                with
                | Error err -> return Error err
                | Ok events ->
                    let applyRes =
                        events
                        |> List.fold
                            (fun acc ev ->
                                match acc with
                                | Error e -> Error e
                                | Ok() -> applyEnvelope ev)
                            (Ok())

                    match applyRes with
                    | Error err -> return Error err
                    | Ok() ->
                        let! snapOpt = agent.PostAndAsyncReply TryGetSnapshot |> Async.StartAsTask
                        return Ok snapOpt
        }

    getSnapshot

let private adaptQuery<'Entity, 'DomainId, 'Err>
    (parseId: string -> Result<'DomainId, 'Err>)
    (q: Medhavi.Foundation.Contracts.QueryService<'Entity, 'DomainId>)
    : Medhavi.Contracts.QueryService<'Entity, string> =
    {
        GetAll = q.GetAll
        GetById =
            fun rawId ->
                match parseId rawId with
                | Ok id -> q.GetById id |> TaskResult.ofTaskValue
                | Error err -> TaskResult.fail(ApiError.validation $"Invalid identifier '{rawId}': {err}")
        Exists =
            fun rawId ->
                match parseId rawId with
                | Ok id -> q.Exists id |> TaskResult.ofTaskValue
                | Error err -> TaskResult.fail(ApiError.validation $"Invalid identifier '{rawId}': {err}")
        Filter = q.Filter
        SubscribeApiEvents = q.SubscribeApiEvents
    }

let bootstrap
    (config: CoreConfig)
    (platform: PlatformEnvironment)
    : TaskResult<HostedModule<CoreModuleApi>, StartupError> =
    taskResult {
        let! (_: PlanningScopeId) =
            PlanningScopeId.create config.DefaultPlanningScopeId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration("Core", $"Invalid DefaultPlanningScopeId: {e}"))
            |> TaskResult.ofResult

        let runtime = ModuleRuntime.createModuleRuntime "Core" platform
        let knowledge = platform.Knowledge |> KnowledgeRepresentation.withContext "Core"
        let traceCodec = Medhavi.Foundation.Codec.json<DecisionTrace>
        let getMasterData = createMasterDataSnapshotReader runtime platform

        // CA-C-020 Exception Management
        let excRepo = ModuleRuntime.createRepo<Medhavi.SemanticModel.Exception, ExceptionId, ExceptionEvent> runtime
        let excCodec = Medhavi.Foundation.Codec.json<ExceptionEvent>

        let excDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ExceptionManagement"
                ExceptionManagement.ACL.toArsEventId
                (excCodec.Encode >> Result.mapError string)
                traceCodec

        let excProj = ModuleRuntime.createProjectionFactory runtime excCodec

        let! (excCtx: ExceptionManagement.Context.ExceptionManagementContext) =
            ExceptionManagement.Context.create
                excRepo
                excDeps
                knowledge
                excProj
                ExceptionManagement.Policies.ExceptionManagementPolicy.defaultPolicy
            |> TaskResult.mapError(fun err -> StartupError.InfrastructureFailure("Core", err))

        runtime.RegisterStop(fun _ -> task { excCtx.Dispose() })

        // CA-C-019 Enterprise Picture Management
        let epicRepo = ModuleRuntime.createRepo<EnterprisePicture, PlanningScopeId, EnterprisePictureEvent> runtime
        let epicCodec = Medhavi.Foundation.Codec.json<EnterprisePictureEvent>

        let epicDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "EnterprisePictureManagement"
                EnterprisePictureManagement.ACL.toArsEventId
                (epicCodec.Encode >> Result.mapError string)
                traceCodec

        let epicProj = ModuleRuntime.createProjectionFactory runtime epicCodec

        let! (epicCtx: EnterprisePictureManagement.Context.EnterprisePictureContext) =
            EnterprisePictureManagement.Context.create
                epicRepo
                epicDeps
                epicProj
                knowledge
                EnterprisePictureManagement.EnterprisePicturePolicy.defaultPolicy
            |> TaskResult.mapError(fun err -> StartupError.InfrastructureFailure("Core", err))

        runtime.RegisterStop(fun _ -> task { epicCtx.Dispose() })

        // CA-C-021 Item Transition Management — resolves Item from local BN-M-001 replicated read model.
        let transRepo = ModuleRuntime.createRepo<ItemTransition, TransitionId, ItemTransitionEvent> runtime
        let transCodec = Medhavi.Foundation.Codec.json<ItemTransitionEvent>

        let transDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ItemTransitionManagement"
                ItemTransitionManagement.ACL.toArsEventId
                (transCodec.Encode >> Result.mapError string)
                traceCodec

        let transProj = ModuleRuntime.createProjectionFactory runtime transCodec

        let getItemById (itemId: ItemId) : TaskResult<Item option, ApplicationError> =
            task {
                match! getMasterData() with
                | Error err -> return Error err
                | Ok None ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.ExternalService(
                                    "MasterData",
                                    "BN-M-001 catalog snapshot not yet available."
                                )
                            )
                        )
                | Ok(Some snap) ->
                    let target = ItemId.value itemId

                    match snap.Catalog.Items |> List.tryFind(fun i -> i.Id = target) with
                    | None -> return Ok None
                    | Some itemSnap ->
                        let itemTypeRes =
                            match itemSnap.ItemType with
                            | None -> Ok None
                            | Some rawType -> VocabularyEntryId.create rawType |> Result.map Some

                        let itemRolesRes =
                            itemSnap.ItemRoles
                            |> List.fold
                                (fun accRes rawRole ->
                                    match accRes with
                                    | Error e -> Error e
                                    | Ok acc -> VocabularyEntryId.create rawRole |> Result.map(fun r -> r :: acc))
                                (Ok [])
                            |> Result.map List.rev

                        match
                            UnitOfMeasureId.create itemSnap.UnitOfMeasureId,
                            itemTypeRes,
                            itemRolesRes,
                            ReferenceLifecycle.fromString itemSnap.State
                        with
                        | Ok uomId, Ok itemTypeOpt, Ok itemRoles, Ok state ->
                            let item: Item =
                                {
                                    ItemIdentifier = itemId
                                    EnterpriseBusinessIdentifier = itemSnap.EnterpriseBusinessIdentifier
                                    ItemName = itemSnap.Name
                                    ItemType = itemTypeOpt
                                    ItemRoles = itemRoles
                                    UnitOfMeasure = uomId
                                    LifecycleState = state
                                }

                            match Item.validate item with
                            | Ok() -> return Ok(Some item)
                            | Error err ->
                                return
                                    Error(
                                        ApplicationError.Infrastructure(
                                            InfrastructureError.Serialization $"BN-M-001 invalid Item '{target}': {err}"
                                        )
                                    )
                        | Error err, _, _, _
                        | _, Error err, _, _
                        | _, _, Error err, _
                        | _, _, _, Error err ->
                            return
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Serialization
                                            $"BN-M-001 invalid Item '{target}' metadata: {err}"
                                    )
                                )
            }

        let! (transCtx: ItemTransitionManagement.Context.ItemTransitionManagementContext) =
            ItemTransitionManagement.Context.create
                transRepo
                transDeps
                knowledge
                transProj
                ItemTransitionPolicy.defaultPolicy
                getItemById
            |> TaskResult.mapError(fun err -> StartupError.InfrastructureFailure("Core", err))

        runtime.RegisterStop(fun _ -> task { transCtx.Dispose() })

        let api: CoreModuleApi =
            {
                ExceptionManagement =
                    {
                        Commands = excCtx.Commands
                        Queries = adaptQuery ExceptionId.create excCtx.Queries
                    }
                ItemTransitionManagement =
                    {
                        Commands = transCtx.Commands
                        Queries = adaptQuery TransitionId.create transCtx.Queries.BaseQueries
                    }
                EnterprisePicture =
                    {
                        Commands = epicCtx.Commands
                        Queries = adaptQuery PlanningScopeId.create epicCtx.Queries.BaseQueries
                    }
            }

        return
            {
                Name = "Core"
                Api = api
                Start = runtime.Start
                Health = runtime.Health
                Stop = runtime.Stop
            }
    }
