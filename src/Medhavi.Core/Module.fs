/// Opaque Bounded-Context Hosting Boundary for Medhavi.Core (CA-C-019, CA-C-020, CA-C-021).
/// Consumes MasterData BN-M-001 strictly via ExternalReadModels (ReplicaRuntime, slim ItemLifecycleSlice).
module Medhavi.Core.Module

open System.Threading
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Core
open Medhavi.Core.EnterprisePictureManagement.Model
open Medhavi.Core.ExceptionManagement.Model
open Medhavi.Core.ItemTransitionManagement.Model
open Medhavi.Core.ItemTransitionManagement.Policies

let private moduleName = "Core"

let bootstrap
    (platform: PlatformEnvironment)
    (ct: CancellationToken)
    : TaskResult<HostedModule<CoreModuleApi>, StartupError> =
    taskResult {
        if ct.IsCancellationRequested then
            return!
                TaskResult.fail(
                    StartupError.InfrastructureFailure(
                        moduleName,
                        Medhavi.Foundation.Failure.ApplicationError.cancelled "Core bootstrap cancelled."
                    )
                )

        let runtime = ModuleRuntime.createModuleRuntime moduleName platform
        let knowledge = platform.Knowledge |> KnowledgeRepresentation.withContext moduleName
        let traceCodec = Medhavi.Foundation.Codec.json<DecisionTrace>

        // Autonomous local BN-M-001 replica (slim Map<ItemId, ReferenceLifecycleState> parsed once on ingest).
        let masterDataReplica = ExternalReadModels.createMasterDataItemsReplica runtime
        let getItemLifecycleState = ExternalReadModels.createGetItemLifecycleState masterDataReplica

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
            |> TaskResult.mapError(fun err -> StartupError.InfrastructureFailure(moduleName, err))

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
            |> TaskResult.mapError(fun err -> StartupError.InfrastructureFailure(moduleName, err))

        runtime.RegisterStop(fun _ -> task { epicCtx.Dispose() })

        // CA-C-021 Item Transition Management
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

        let! (transCtx: ItemTransitionManagement.Context.ItemTransitionManagementContext) =
            ItemTransitionManagement.Context.create
                transRepo
                transDeps
                knowledge
                transProj
                ItemTransitionPolicy.defaultPolicy
                getItemLifecycleState
            |> TaskResult.mapError(fun err -> StartupError.InfrastructureFailure(moduleName, err))

        runtime.RegisterStop(fun _ -> task { transCtx.Dispose() })

        let api: CoreModuleApi =
            {
                ExceptionManagement =
                    {
                        Commands = excCtx.Commands
                        Queries = BoundaryHelpers.adaptQuery ExceptionId.create excCtx.Queries
                    }
                ItemTransitionManagement =
                    {
                        Commands = transCtx.Commands
                        Queries = BoundaryHelpers.adaptQuery TransitionId.create transCtx.Queries.BaseQueries
                    }
                EnterprisePicture =
                    {
                        Commands = epicCtx.Commands
                        Queries = BoundaryHelpers.adaptQuery PlanningScopeId.create epicCtx.Queries.BaseQueries
                    }
            }

        return
            {
                Name = moduleName
                Api = api
                Start = runtime.Start
                Health = runtime.Health
                Stop = runtime.Stop
            }
    }
