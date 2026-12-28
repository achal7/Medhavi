/// ACL boundary read models for Medhavi.Core consuming upstream BN-* notifications via ReplicaRuntime.
module Medhavi.Core.ExternalReadModels

open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.ReplicaRuntime
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Core

type ItemLifecycleSlice = Map<ItemId, ReferenceLifecycleState>

[<Literal>]
let MasterDataCatalogStream = "category-MasterDataCatalogSnapshot"

[<Literal>]
let MasterDataItemsReplicaName = "Core.MasterDataItems"

/// Tail-recursive, duplicate-rejecting projection of BN-M-001 Items to ItemId -> ReferenceLifecycleState.
let parseItemLifecycleMap
    (items: Medhavi.Contracts.SemanticModel.Item list)
    : Result<ItemLifecycleSlice, ApplicationError> =
    if isNull(box items) then
        Error(ApplicationError.Infrastructure(InfrastructureError.Serialization "BN-M-001 Items list cannot be null."))
    else
        let rec loop (acc: ItemLifecycleSlice) (remaining: Medhavi.Contracts.SemanticModel.Item list) =
            match remaining with
            | [] -> Ok acc
            | item :: tail ->
                match ItemId.create item.Id, ReferenceLifecycle.fromString item.State with
                | Error err, _
                | _, Error err ->
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"BN-M-001 Item '{item.Id}': %A{err}"
                        )
                    )
                | Ok itemId, Ok state ->
                    if Map.containsKey itemId acc then
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization
                                    $"BN-M-001 contains duplicate Item identifier '{item.Id}'."
                            )
                        )
                    else
                        loop (Map.add itemId state acc) tail

        loop Map.empty items

/// Pure Layer E fold (unit-testable with plain List.fold; zero Task, threads, or EventTransport).
let masterDataItemsFold: ReplicaFold<VersionedSnapshot<ItemLifecycleSlice> option> =
    ReplicaFold.ofSingleSnapshot
        {
            EventType = MasterDataNotificationContracts.catalogPublished.NotificationId
            Codec = Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>
            ExtractKeyAndHeader =
                fun _env notif ->
                    if notif.CatalogVersion < 1 then
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization
                                    $"BN-M-001 CatalogVersion must be >= 1, got {notif.CatalogVersion}."
                            )
                        )
                    elif isNull(box notif.Catalog) then
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization "BN-M-001 Catalog payload cannot be null."
                            )
                        )
                    else
                        SnapshotHeader.create
                            (VersionOnly(int64 notif.CatalogVersion))
                            (Timestamp.value notif.PublishedAt)
                            (Some notif.ContentFingerprint)
                        |> Result.map(fun header -> (), header)
            Compare = SnapshotOrder.compareVersionWithFingerprint
            Project = fun _env notif -> parseItemLifecycleMap notif.Catalog.Items
        }

let createMasterDataItemsReplica
    (runtime: ModuleRuntime.ModuleRuntime)
    : ReplicaHandle<VersionedSnapshot<ItemLifecycleSlice> option> =
    ModuleRuntime.createReplica
        runtime
        MasterDataItemsReplicaName
        (SubscriptionMode.Stream MasterDataCatalogStream)
        WholeReplica
        masterDataItemsFold

let createGetItemLifecycleState
    (replica: ReplicaHandle<VersionedSnapshot<ItemLifecycleSlice> option>)
    : GetItemLifecycleState =
    fun (itemId: ItemId) ->
        taskResult {
            match! replica.GetState CancellationToken.None with
            | None ->
                return!
                    TaskResult.fail(
                        ApplicationError.Infrastructure(
                            InfrastructureError.NotReady("MasterData", "BN-M-001 catalog snapshot not yet available.")
                        )
                    )
            | Some snap -> return Map.tryFind itemId snap.Value
        }
