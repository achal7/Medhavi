/// ACL boundary read models for Medhavi.Demand consuming upstream BN-* notifications via ReplicaRuntime.
module Medhavi.Demand.ExternalReadModels

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.ReplicaRuntime
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications

[<Literal>]
let MasterDataCatalogStream = "category-MasterDataCatalogSnapshot"

[<Literal>]
let MasterDataRefReplicaName = "Demand.MasterDataRef"

[<Literal>]
let EnterprisePictureStream = "category-BN-C-001"

[<Literal>]
let EnterprisePictureReplicaName = "Demand.EnterprisePicture"

type MasterDataRefSlice =
    {
        Items: Set<ItemId>
        Customers: Set<CustomerId>
        Locations: Set<LocationId>
        PlanningScopes: Set<PlanningScopeId>
        DataSources: Map<string, decimal * string>
    }

type DemandPictureSlice = { DemandReferences: DemandId list }

let private serializationError (msg: string) : ApplicationError =
    ApplicationError.Infrastructure(InfrastructureError.Serialization msg)

/// Tail-recursive, null- and duplicate-rejecting parser projecting a reference collection to a typed ID set.
let private parseIdSet<'Raw, 'Id when 'Id: comparison>
    (entityLabel: string)
    (getId: 'Raw -> string)
    (createId: string -> Result<'Id, SemanticValidationError>)
    (records: 'Raw list)
    : Result<Set<'Id>, ApplicationError> =
    if isNull(box records) then
        Error(serializationError $"BN-M-001 {entityLabel} list cannot be null.")
    else
        let rec loop (acc: Set<'Id>) (remaining: 'Raw list) =
            match remaining with
            | [] -> Ok acc
            | record :: tail ->
                let rawId = getId record

                match createId rawId with
                | Error err -> Error(serializationError $"BN-M-001 {entityLabel} '{rawId}': %A{err}")
                | Ok id ->
                    if Set.contains id acc then
                        Error(serializationError $"BN-M-001 contains duplicate {entityLabel} identifier '{rawId}'.")
                    else
                        loop (Set.add id acc) tail

        loop Set.empty records

/// Mirrors MasterData/Snapshot/Rules.fs (BR-M-002, BR-M-007, PO-M-001).
let parseDataSources
    (dataSources: Medhavi.Contracts.SemanticModel.DataSourceRegistration list)
    : Result<Map<string, decimal * string>, ApplicationError> =
    if isNull(box dataSources) then
        Error(serializationError "BN-M-001 DataSources list cannot be null.")
    else
        let rec loop (acc: Map<string, decimal * string>) (remaining: Medhavi.Contracts.SemanticModel.DataSourceRegistration list) =
            match remaining with
            | [] -> Ok acc
            | ds :: tail ->
                let srcId = if isNull ds.SourceSystemId then "" else ds.SourceSystemId.Trim()
                let prov = if isNull ds.Provenance then "" else ds.Provenance.Trim()
                let stateNorm = if isNull ds.State then "" else ds.State.Trim().ToLowerInvariant()

                if String.IsNullOrWhiteSpace srcId then
                    Error(serializationError "BN-M-001 DataSources contains an empty SourceSystemId.")
                elif String.IsNullOrWhiteSpace prov then
                    Error(serializationError $"BN-M-001 DataSource '{srcId}' provenance cannot be empty.")
                elif ds.Reliability < 0m || ds.Reliability > 1m then
                    Error(serializationError $"BN-M-001 DataSource '{srcId}' reliability {ds.Reliability} must be in [0, 1].")
                elif Map.containsKey srcId acc then
                    Error(serializationError $"BN-M-001 contains duplicate DataSource identifier '{srcId}'.")
                else
                    match stateNorm with
                    | "active" -> loop (Map.add srcId (ds.Reliability, "Active") acc) tail
                    | "inactive" -> loop (Map.add srcId (ds.Reliability, "Inactive") acc) tail
                    | "retired" -> loop (Map.add srcId (ds.Reliability, "Retired") acc) tail
                    | other -> Error(serializationError $"BN-M-001 DataSource '{srcId}' invalid State '{other}'.")

        loop Map.empty dataSources

let tryActiveSourceReliability (dataSources: Map<string, decimal * string>) (src: string) : Result<decimal, ApplicationError> =
    match Map.tryFind src dataSources with
    | None -> Error(ApplicationError.Domain(DomainError.notFound("SourceReliability", src)))
    | Some(_, state) when state <> "Active" ->
        Error(ApplicationError.Domain(DomainError.conflict $"DataSource '{src}' is not Active (State = '{state}')."))
    | Some(score, _) -> Ok score

let parseMasterDataRefSlice
    (catalog: Medhavi.Contracts.SemanticModel.MasterDataCatalog)
    : Result<MasterDataRefSlice, ApplicationError> =
    parseIdSet "Item" (fun (i: Medhavi.Contracts.SemanticModel.Item) -> i.Id) ItemId.create catalog.Items
    |> Result.bind(fun items ->
        parseIdSet
            "Customer"
            (fun (c: Medhavi.Contracts.SemanticModel.Customer) -> c.Id)
            CustomerId.create
            catalog.Customers
        |> Result.bind(fun customers ->
            parseIdSet
                "Location"
                (fun (l: Medhavi.Contracts.SemanticModel.Location) -> l.Id)
                LocationId.create
                catalog.Locations
            |> Result.bind(fun locations ->
                parseIdSet
                    "PlanningScope"
                    (fun (s: Medhavi.Contracts.SemanticModel.PlanningScope) -> s.Id)
                    PlanningScopeId.create
                    catalog.PlanningScopes
                |> Result.bind(fun scopes ->
                    parseDataSources catalog.DataSources
                    |> Result.map(fun dataSources ->
                        {
                            Items = items
                            Customers = customers
                            Locations = locations
                            PlanningScopes = scopes
                            DataSources = dataSources
                        })))))

/// Validates BN-C-001 DemandReferences are non-null and duplicate-free (matching Core BR rule on Compose).
let parseDemandPictureSlice (demandRefs: DemandId list) : Result<DemandPictureSlice, ApplicationError> =
    if isNull(box demandRefs) then
        Error(serializationError "BN-C-001 DemandReferences list cannot be null.")
    else
        let rec loop (seen: Set<DemandId>) (remaining: DemandId list) =
            match remaining with
            | [] -> Ok { DemandReferences = demandRefs }
            | id :: tail ->
                if Set.contains id seen then
                    Error(serializationError $"BN-C-001 contains duplicate DemandId '{DemandId.value id}'.")
                else
                    loop (Set.add id seen) tail

        loop Set.empty demandRefs

/// Pure Layer E fold for BN-M-001 (zero Task, threads, or EventTransport).
let masterDataRefFold: ReplicaFold<VersionedSnapshot<MasterDataRefSlice> option> =
    ReplicaFold.ofSingleSnapshot
        {
            EventType = MasterDataNotificationContracts.catalogPublished.NotificationId
            Codec = Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>
            ExtractKeyAndHeader =
                fun _env notif ->
                    if notif.CatalogVersion < 1 then
                        Error(serializationError $"BN-M-001 CatalogVersion must be >= 1, got {notif.CatalogVersion}.")
                    elif isNull(box notif.Catalog) then
                        Error(serializationError "BN-M-001 Catalog payload cannot be null.")
                    else
                        SnapshotHeader.create
                            (VersionOnly(int64 notif.CatalogVersion))
                            (Timestamp.value notif.PublishedAt)
                            (Some notif.ContentFingerprint)
                        |> Result.map(fun header -> (), header)
            Compare = SnapshotOrder.compareVersionWithFingerprint
            Project = fun _env notif -> parseMasterDataRefSlice notif.Catalog
        }

/// Pure Layer E fold for BN-C-001 on stream category-BN-C-001 (zero Task, threads, or EventTransport).
let enterprisePictureFold: ReplicaFold<Map<PlanningScopeId, VersionedSnapshot<DemandPictureSlice>>> =
    ReplicaFold.ofKeyedSnapshot
        {
            EventType = CoreNotificationContracts.enterprisePicturePublished.NotificationId
            Codec = Medhavi.Foundation.Codec.json<EnterprisePicturePublishedNotification>
            ExtractKeyAndHeader =
                fun env notif ->
                    let scopeStr = PlanningScopeId.value notif.PlanningScopeId

                    if notif.Version < 0 then
                        Error(
                            serializationError $"BN-C-001 Version must be >= 0 (PictureVersionId), got {notif.Version}."
                        )
                    elif isNull(box notif.DemandReferences) then
                        Error(serializationError "BN-C-001 DemandReferences list cannot be null.")
                    elif env.Envelope.AggregateId <> scopeStr then
                        Error(
                            serializationError
                                $"BN-C-001 envelope AggregateId '{env.Envelope.AggregateId}' does not match PlanningScopeId '{scopeStr}'."
                        )
                    elif env.Envelope.OccurrenceNumber <> int64 notif.Version then
                        Error(
                            serializationError
                                $"BN-C-001 envelope OccurrenceNumber {env.Envelope.OccurrenceNumber} does not match Version {notif.Version}."
                        )
                    else
                        SnapshotHeader.create
                            (VersionOnly(int64 notif.Version))
                            (Timestamp.value notif.PublicationTime)
                            (Some notif.ContentFingerprint)
                        |> Result.map(fun header -> notif.PlanningScopeId, header)
            Compare = SnapshotOrder.compareVersionWithFingerprint
            Project = fun _env notif -> parseDemandPictureSlice notif.DemandReferences
        }

let createMasterDataRefReplica
    (runtime: ModuleRuntime.ModuleRuntime)
    : ReplicaHandle<VersionedSnapshot<MasterDataRefSlice> option> =
    ModuleRuntime.createReplica
        runtime
        MasterDataRefReplicaName
        (SubscriptionMode.Stream MasterDataCatalogStream)
        WholeReplica
        masterDataRefFold

let createEnterprisePictureReplica
    (runtime: ModuleRuntime.ModuleRuntime)
    : ReplicaHandle<Map<PlanningScopeId, VersionedSnapshot<DemandPictureSlice>>> =
    ModuleRuntime.createReplica
        runtime
        EnterprisePictureReplicaName
        (SubscriptionMode.Stream EnterprisePictureStream)
        PerKeyQuarantine
        enterprisePictureFold

let requireMasterData
    (replica: ReplicaHandle<VersionedSnapshot<MasterDataRefSlice> option>)
    : TaskResult<MasterDataRefSlice, ApplicationError> =
    taskResult {
        match! replica.GetState CancellationToken.None with
        | None ->
            return!
                TaskResult.fail(
                    ApplicationError.Infrastructure(
                        InfrastructureError.NotReady("MasterData", "BN-M-001 catalog snapshot not yet available.")
                    )
                )
        | Some snap -> return snap.Value
    }

let private pictureVersionOf (header: SnapshotHeader) : Result<int, ApplicationError> =
    match header.Order with
    | VersionOnly v when v >= 0L && v <= int64 Int32.MaxValue -> Ok(int v)
    | other -> Error(serializationError $"BN-C-001 unexpected SnapshotOrderKey: %A{other}.")

let tryGetPicture
    (replica: ReplicaHandle<Map<PlanningScopeId, VersionedSnapshot<DemandPictureSlice>>>)
    (scopeId: PlanningScopeId)
    : TaskResult<(int * DemandPictureSlice) option, ApplicationError> =
    replica.GetState CancellationToken.None
    |> TaskResult.bind(fun pictures ->
        match Map.tryFind scopeId pictures with
        | None -> TaskResult.return' None
        | Some snap ->
            pictureVersionOf snap.Header |> Result.map(fun version -> Some(version, snap.Value)) |> TaskResult.ofResult)
