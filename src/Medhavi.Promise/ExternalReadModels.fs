/// ACL boundary read models for Medhavi.Promise consuming upstream BN-* notifications via ReplicaRuntime.
module Medhavi.Promise.ExternalReadModels

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.ReplicaRuntime
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Promise

[<Literal>]
let MasterDataCatalogStream = "category-MasterDataCatalogSnapshot"

[<Literal>]
let MasterDataRefReplicaName = "Promise.MasterDataRef"

[<Literal>]
let NetworkCapacityStream = "category-BN-S-030"

[<Literal>]
let NetworkCapacityReplicaName = "Promise.NetworkCapacity"

[<Literal>]
let DisruptionSignalsStream = "category-BN-S-080"

[<Literal>]
let DisruptionSignalsReplicaName = "Promise.DisruptionSignals"

[<Literal>]
let NetworkInventoryStream = "category-BN-S-020"

[<Literal>]
let NetworkInventoryReplicaName = "Promise.NetworkInventory"

[<Literal>]
let PlanningPriorityStream = "category-BN-D-020"

[<Literal>]
let PlanningPriorityReplicaName = "Promise.PlanningPriority"

[<Literal>]
let PlanningClassificationStream = "category-BN-D-017"

[<Literal>]
let PlanningClassificationReplicaName = "Promise.PlanningClassification"

type ItemCostSlice =
    {
        StandardCogs: decimal
        ListPrice: decimal
    }

type BomLineSlice =
    {
        ComponentItemId: ItemId
        QuantityPerParent: decimal
    }

type BomSlice =
    {
        BomId: string
        Lines: BomLineSlice list
    }

type MasterDataRefSlice =
    {
        ItemCosts: Map<ItemId, ItemCostSlice>
        Locations: Set<LocationId>
        Customers: Set<CustomerId>
        PlanningScopes: Set<PlanningScopeId>
        Resources: Set<PhysicalResourceId>
        DataSources: Map<string, decimal * string>
        ActiveBomsByParent: Map<ItemId, BomSlice list>
        ActiveLanesByRoute: Map<LocationId * LocationId, string list>
    }

type CapacityPositionSlice =
    {
        IsActive: bool
        Buckets: CapacitySlotFact list
    }

type DisruptionSignalSlice =
    {
        PlanningScopeId: PlanningScopeId
        ActiveSignal: SupplyDisruptionSignalFact option
    }

type NetworkInventorySlice = { ActiveQuantity: Quantity option }

type PrioritySlice =
    {
        PriorityTier: string
        PriorityScore: decimal
    }

type ClassificationDimension =
    | Abc
    | Xyz

/// Pure keyed snapshot store with an atomically maintained secondary index (no mutation, zero Foundation edits).
type IndexedSnapshotState<'Key, 'Idx, 'View when 'Key: comparison and 'Idx: comparison> =
    {
        ByKey: Map<'Key, VersionedSnapshot<'View>>
        ByIndex: Map<'Idx, Set<'Key>>
    }

let private serializationError (msg: string) : ApplicationError =
    ApplicationError.Infrastructure(InfrastructureError.Serialization msg)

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

let private parseItemCosts
    (items: Medhavi.Contracts.SemanticModel.Item list)
    : Result<Map<ItemId, ItemCostSlice>, ApplicationError> =
    if isNull(box items) then
        Error(serializationError "BN-M-001 Item list cannot be null.")
    else
        let rec loop (acc: Map<ItemId, ItemCostSlice>) (remaining: Medhavi.Contracts.SemanticModel.Item list) =
            match remaining with
            | [] -> Ok acc
            | item :: tail ->
                match ItemId.create item.Id with
                | Error err -> Error(serializationError $"BN-M-001 Item '{item.Id}': %A{err}")
                | Ok id ->
                    if Map.containsKey id acc then
                        Error(serializationError $"BN-M-001 contains duplicate Item identifier '{item.Id}'.")
                    else
                        let slice =
                            {
                                StandardCogs = item.StandardCogs
                                ListPrice = item.ListPrice
                            }

                        loop (Map.add id slice acc) tail

        loop Map.empty items

let private parseDataSources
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

let private parseBomLines
    (bomId: string)
    (lines: Medhavi.Contracts.SemanticModel.BomLine list)
    : Result<BomLineSlice list, ApplicationError> =
    if isNull(box lines) then
        Error(serializationError $"BN-M-001 BOM '{bomId}' Lines cannot be null.")
    else
        let rec loop (acc: BomLineSlice list) (remaining: Medhavi.Contracts.SemanticModel.BomLine list) =
            match remaining with
            | [] -> Ok(List.rev acc)
            | line :: tail ->
                match ItemId.create line.ComponentItemId with
                | Error err ->
                    Error(
                        serializationError
                            $"BN-M-001 BOM '{bomId}' invalid ComponentItemId '{line.ComponentItemId}': %A{err}"
                    )
                | Ok compId ->
                    loop
                        ({
                            ComponentItemId = compId
                            QuantityPerParent = line.QuantityPerParent
                         }
                         :: acc)
                        tail

        loop [] lines

let private parseActiveBoms
    (boms: Medhavi.Contracts.SemanticModel.BillOfMaterials list)
    : Result<Map<ItemId, BomSlice list>, ApplicationError> =
    if isNull(box boms) then
        Error(serializationError "BN-M-001 Boms list cannot be null.")
    else
        let rec loop
            (acc: Map<ItemId, BomSlice list>)
            (remaining: Medhavi.Contracts.SemanticModel.BillOfMaterials list)
            =
            match remaining with
            | [] -> Ok(acc |> Map.map(fun _ v -> List.rev v))
            | bom :: tail when bom.State <> "Active" -> loop acc tail
            | bom :: tail ->
                match ItemId.create bom.ParentItemId, parseBomLines bom.Id bom.Lines with
                | Error err, _ ->
                    Error(
                        serializationError $"BN-M-001 BOM '{bom.Id}' invalid ParentItemId '{bom.ParentItemId}': %A{err}"
                    )
                | _, Error err -> Error err
                | Ok parentId, Ok lines ->
                    let slice = { BomId = bom.Id; Lines = lines }
                    let existing = Map.tryFind parentId acc |> Option.defaultValue []
                    loop (Map.add parentId (slice :: existing) acc) tail

        loop Map.empty boms

let private parseActiveLanes
    (lanes: Medhavi.Contracts.SemanticModel.TransportationLane list)
    : Result<Map<LocationId * LocationId, string list>, ApplicationError> =
    if isNull(box lanes) then
        Error(serializationError "BN-M-001 TransportationLanes list cannot be null.")
    else
        let rec loop
            (acc: Map<LocationId * LocationId, string list>)
            (remaining: Medhavi.Contracts.SemanticModel.TransportationLane list)
            =
            match remaining with
            | [] -> Ok(acc |> Map.map(fun _ v -> List.rev v))
            | lane :: tail when lane.State <> "Active" -> loop acc tail
            | lane :: tail ->
                match LocationId.create lane.OriginLocationId, LocationId.create lane.DestinationLocationId with
                | Error err, _ ->
                    Error(
                        serializationError
                            $"BN-M-001 Lane '{lane.Id}' invalid OriginLocationId '{lane.OriginLocationId}': %A{err}"
                    )
                | _, Error err ->
                    Error(
                        serializationError
                            $"BN-M-001 Lane '{lane.Id}' invalid DestinationLocationId '{lane.DestinationLocationId}': %A{err}"
                    )
                | Ok originId, Ok destId ->
                    let key = (originId, destId)
                    let existing = Map.tryFind key acc |> Option.defaultValue []
                    loop (Map.add key (lane.Id :: existing) acc) tail

        loop Map.empty lanes

let parseMasterDataRefSlice
    (catalog: Medhavi.Contracts.SemanticModel.MasterDataCatalog)
    : Result<MasterDataRefSlice, ApplicationError> =
    parseItemCosts catalog.Items
    |> Result.bind(fun itemCosts ->
        parseIdSet
            "Location"
            (fun (l: Medhavi.Contracts.SemanticModel.Location) -> l.Id)
            LocationId.create
            catalog.Locations
        |> Result.bind(fun locations ->
            parseIdSet
                "Customer"
                (fun (c: Medhavi.Contracts.SemanticModel.Customer) -> c.Id)
                CustomerId.create
                catalog.Customers
            |> Result.bind(fun customers ->
                parseIdSet
                    "PlanningScope"
                    (fun (s: Medhavi.Contracts.SemanticModel.PlanningScope) -> s.Id)
                    PlanningScopeId.create
                    catalog.PlanningScopes
                |> Result.bind(fun scopes ->
                    parseIdSet
                        "Resource"
                        (fun (r: Medhavi.Contracts.SemanticModel.PhysicalResource) -> r.Id)
                        PhysicalResourceId.create
                        catalog.Resources
                    |> Result.bind(fun resources ->
                        parseDataSources catalog.DataSources
                        |> Result.bind(fun dataSources ->
                            parseActiveBoms catalog.Boms
                            |> Result.bind(fun activeBoms ->
                                parseActiveLanes catalog.TransportationLanes
                                |> Result.map(fun activeLanes ->
                                    {
                                        ItemCosts = itemCosts
                                        Locations = locations
                                        Customers = customers
                                        PlanningScopes = scopes
                                        Resources = resources
                                        DataSources = dataSources
                                        ActiveBomsByParent = activeBoms
                                        ActiveLanesByRoute = activeLanes
                                    }))))))))

/// Total ordering header for versionless streams: (UTC Timestamp, StreamPosition).
/// Prevents same-tick false conflicts while remaining strictly idempotent on replay without unbounded SeenEventIds.
let private asOfStreamHeader
    (eventLabel: string)
    (ev: EnvelopedEvent)
    (ts: DateTimeOffset)
    : Result<SnapshotHeader, ApplicationError> =
    match ev.Position.StreamPosition with
    | None ->
        Error(
            serializationError
                $"{eventLabel} event '{EventId.toString ev.Envelope.EventId}' missing Position.StreamPosition."
        )
    | Some streamPos -> SnapshotHeader.create (AsOfAndVersion(ts, streamPos)) ts None

let private removeFromIndex (idx: 'Idx) (key: 'Key) (indexMap: Map<'Idx, Set<'Key>>) : Map<'Idx, Set<'Key>> =
    match Map.tryFind idx indexMap with
    | None -> indexMap
    | Some keys ->
        let remaining = Set.remove key keys

        if Set.isEmpty remaining then
            Map.remove idx indexMap
        else
            Map.add idx remaining indexMap

let private addToIndex (idx: 'Idx) (key: 'Key) (indexMap: Map<'Idx, Set<'Key>>) : Map<'Idx, Set<'Key>> =
    let existing = Map.tryFind idx indexMap |> Option.defaultValue Set.empty
    Map.add idx (Set.add key existing) indexMap

let private summarizeKeyedMap (entries: Map<'Key, VersionedSnapshot<'View>>) : SnapshotSummary =
    if Map.isEmpty entries then
        Empty
    else
        let winner = entries |> Map.values |> Seq.map(fun s -> s.Header) |> Seq.maxBy(fun h -> h.Order)

        Keyed(entries.Count, winner)

let private indexedKeyedFold<'Key, 'Idx, 'Raw, 'View when 'Key: comparison and 'Idx: comparison>
    (spec: KeyedSnapshotSpec<'Key, 'Raw, 'View>)
    (getIndex: 'Key -> 'View -> 'Idx)
    : ReplicaFold<IndexedSnapshotState<'Key, 'Idx, 'View>> =
    let applyNew (state: IndexedSnapshotState<'Key, 'Idx, 'View>) (key: 'Key) (header: SnapshotHeader) (view: 'View) =
        let newIdx = getIndex key view

        let indexWithoutOld =
            match Map.tryFind key state.ByKey with
            | Some prev ->
                let oldIdx = getIndex key prev.Value

                if oldIdx <> newIdx then
                    removeFromIndex oldIdx key state.ByIndex
                else
                    state.ByIndex
            | None -> state.ByIndex

        {
            ByKey = Map.add key { Header = header; Value = view } state.ByKey
            ByIndex = addToIndex newIdx key indexWithoutOld
        }

    {
        Initial =
            {
                ByKey = Map.empty
                ByIndex = Map.empty
            }
        Apply =
            fun state ev ->
                if ev.Envelope.EventType <> spec.EventType then
                    Ok state
                else
                    decodeNonNull spec.Codec ev.Envelope.DataJson
                    |> Result.bind(fun raw ->
                        spec.ExtractKeyAndHeader ev raw
                        |> Result.bind(fun (key, header) ->
                            match Map.tryFind key state.ByKey with
                            | Some existing ->
                                match spec.Compare existing.Header header with
                                | KeepExisting -> Ok state
                                | Conflicting reason -> Error(ApplicationError.Domain(DomainError.conflict reason))
                                | AcceptNewer -> spec.Project ev raw |> Result.map(applyNew state key header)
                            | None -> spec.Project ev raw |> Result.map(applyNew state key header)))
        Summarize = fun state -> summarizeKeyedMap state.ByKey
    }

let private tryMapDisruptionType (entityType: string) (changeType: string) : PromiseDisruptionType option =
    match changeType with
    | "QuantityIncrease"
    | "DeliveryExpedite"
    | "CapacityIncrease"
    | "PriceChange"
    | "RegulatoryChange" -> None
    | "CapacityReduction" -> Some PromiseDisruptionType.WorkCenterCapacityBreakdown
    | "QuantityReduction"
    | "DeliveryDelay"
    | "Disruption"
    | "QualityIssue" ->
        match entityType with
        | "PhysicalResource" -> Some PromiseDisruptionType.WorkCenterCapacityBreakdown
        | "TransportationLane" -> Some PromiseDisruptionType.LogisticsTransitBottleneck
        | _ -> Some PromiseDisruptionType.InboundSupplyShortfall
    | _ -> None

let private mapDisruptionSeverity (changeState: string) (materiality: string) : PromiseRiskTier =
    match changeState, materiality with
    | "Confirmed", "MaterialToPlanning" -> PromiseRiskTier.Critical
    | "Corroborated", "MaterialToPlanning" -> PromiseRiskTier.High
    | "Observed", "MaterialToPlanning" -> PromiseRiskTier.Medium
    | _ -> PromiseRiskTier.Low

/// Pure Layer E fold for BN-M-001 (8 slim slices; ignores unconsumed collections/fields).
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

/// Pure Layer E fold for BN-S-030 (Network Capacity per PhysicalResourceId).
let networkCapacityFold: ReplicaFold<Map<PhysicalResourceId, VersionedSnapshot<CapacityPositionSlice>>> =
    ReplicaFold.ofKeyedSnapshot
        {
            EventType = ArsIdentifiers.ExternalNotifications.capacityPositionAssessmentChanged.Id
            Codec = Medhavi.Foundation.Codec.json<CapacityPositionChangedNotification>
            ExtractKeyAndHeader =
                fun ev notif ->
                    if isNull(box notif.Buckets) then
                        Error(serializationError $"BN-S-030 Buckets cannot be null for '{notif.PhysicalResourceId}'.")
                    else
                        PhysicalResourceId.create notif.PhysicalResourceId
                        |> Result.mapError(fun e ->
                            serializationError
                                $"BN-S-030 invalid PhysicalResourceId '{notif.PhysicalResourceId}': %A{e}")
                        |> Result.bind(fun resId ->
                            asOfStreamHeader "BN-S-030" ev notif.Timestamp |> Result.map(fun header -> resId, header))
            Compare = SnapshotOrder.compareVersionWithFingerprint
            Project =
                fun _ev notif ->
                    if not notif.IsActive then
                        Ok { IsActive = false; Buckets = [] }
                    else
                        PhysicalResourceId.create notif.PhysicalResourceId
                        |> Result.mapError(fun e ->
                            serializationError
                                $"BN-S-030 invalid PhysicalResourceId '{notif.PhysicalResourceId}': %A{e}")
                        |> Result.bind(fun resId ->
                            let rec loop
                                (acc: CapacitySlotFact list)
                                (remaining: CapacityBucketNotificationLine list)
                                =
                                match remaining with
                                | [] ->
                                    Ok
                                        {
                                            IsActive = true
                                            Buckets = List.rev acc
                                        }
                                | b :: tail ->
                                    match Timestamp.create b.StartTime, Timestamp.create b.EndTime with
                                    | Ok shiftTs, Ok shiftEndTs ->
                                        let slot =
                                            {
                                                Resource = resId
                                                ShiftDate = shiftTs
                                                ShiftEndDate = shiftEndTs
                                                TotalPlannedCapacityHours = b.TotalPlannedCapacityHours
                                                AlreadyReservedHours = b.AlreadyReservedHours
                                                AvailableCapacityHours = b.AvailableCapacityHours
                                            }

                                        loop (slot :: acc) tail
                                    | Error e, _
                                    | _, Error e ->
                                        Error(
                                            serializationError
                                                $"BN-S-030 invalid bucket timestamp for '{notif.PhysicalResourceId}': %A{e}"
                                        )

                            loop [] notif.Buckets)
        }

/// Pure Layer E fold for BN-S-080 (Disruption Signals keyed by AggregateId with PlanningScopeId secondary index).
let disruptionSignalFold: ReplicaFold<IndexedSnapshotState<string, PlanningScopeId, DisruptionSignalSlice>> =
    indexedKeyedFold
        {
            EventType = ArsIdentifiers.ExternalNotifications.supplyChangeAssessmentUpdated.Id
            Codec = Medhavi.Foundation.Codec.json<SupplyChangeAssessmentUpdatedNotification>
            ExtractKeyAndHeader =
                fun ev notif ->
                    let aggId = ev.Envelope.AggregateId

                    if String.IsNullOrWhiteSpace aggId then
                        Error(
                            serializationError
                                $"BN-S-080 event '{EventId.toString ev.Envelope.EventId}' has empty AggregateId."
                        )
                    else
                        asOfStreamHeader "BN-S-080" ev notif.Timestamp |> Result.map(fun header -> aggId, header)
            Compare = SnapshotOrder.compareVersionWithFingerprint
            Project =
                fun ev notif ->
                    if not notif.IsActive || notif.ChangeState = "Resolved" then
                        Ok
                            {
                                PlanningScopeId = notif.PlanningScopeId
                                ActiveSignal = None
                            }
                    else
                        match tryMapDisruptionType notif.SupplyEntityType notif.ChangeType with
                        | None ->
                            Ok
                                {
                                    PlanningScopeId = notif.PlanningScopeId
                                    ActiveSignal = None
                                }
                        | Some disType ->
                            let aggId = ev.Envelope.AggregateId

                            let itemRes =
                                if notif.SupplyEntityType = "Item" then
                                    ItemId.create notif.SupplyEntityIdentifier
                                    |> Result.map Some
                                    |> Result.mapError(fun e ->
                                        serializationError $"BN-S-080 invalid entity ID for '{aggId}': %A{e}")
                                else
                                    Ok None

                            let locRes =
                                if notif.SupplyEntityType = "Location" then
                                    LocationId.create notif.SupplyEntityIdentifier
                                    |> Result.map Some
                                    |> Result.mapError(fun e ->
                                        serializationError $"BN-S-080 invalid entity ID for '{aggId}': %A{e}")
                                else
                                    Ok None

                            match itemRes, locRes, Timestamp.create notif.DetectionTime with
                            | Ok itemOpt, Ok locOpt, Ok detTs ->
                                Ok
                                    {
                                        PlanningScopeId = notif.PlanningScopeId
                                        ActiveSignal =
                                            Some
                                                {
                                                    SignalId = aggId
                                                    DisruptionType = disType
                                                    AffectedItem = itemOpt
                                                    AffectedLocation = locOpt
                                                    EstimatedDelayDays = notif.DaysVariance
                                                    Severity = mapDisruptionSeverity notif.ChangeState notif.Materiality
                                                    DetectedAt = detTs
                                                }
                                    }
                            | Error e, _, _
                            | _, Error e, _ -> Error e
                            | _, _, Error e ->
                                Error(serializationError $"BN-S-080 invalid DetectionTime for '{aggId}': %A{e}")
        }
        (fun _ slice -> slice.PlanningScopeId)

/// Pure Layer E fold for BN-S-020 (Network Inventory keyed by (ItemId, LocationId) with ItemId secondary index).
let networkInventoryFold: ReplicaFold<IndexedSnapshotState<ItemId * LocationId, ItemId, NetworkInventorySlice>> =
    indexedKeyedFold
        {
            EventType = ArsIdentifiers.ExternalNotifications.inventoryPositionAssessmentChanged.Id
            Codec = Medhavi.Foundation.Codec.json<InventoryPositionAssessmentChangedNotification>
            ExtractKeyAndHeader =
                fun ev notif ->
                    match ItemId.create notif.ItemId, LocationId.create notif.LocationId with
                    | Error e, _ -> Error(serializationError $"BN-S-020 invalid ItemId '{notif.ItemId}': %A{e}")
                    | _, Error e -> Error(serializationError $"BN-S-020 invalid LocationId '{notif.LocationId}': %A{e}")
                    | Ok itemId, Ok locId ->
                        asOfStreamHeader "BN-S-020" ev notif.ChangeTimestamp
                        |> Result.map(fun header -> (itemId, locId), header)
            Compare = SnapshotOrder.compareVersionWithFingerprint
            Project =
                fun _ev notif ->
                    if not notif.IsActive then
                        Ok { ActiveQuantity = None }
                    else
                        Quantity.create notif.AvailableQuantity
                        |> Result.map(fun qty -> { ActiveQuantity = Some qty })
                        |> Result.mapError(fun e ->
                            serializationError
                                $"BN-S-020 invalid AvailableQuantity for '{notif.ItemId}@{notif.LocationId}': %A{e}")
        }
        (fun (itemId, _) _ -> itemId)

/// Pure Layer E fold for BN-D-020 (filters EntityType = "Item" before parsing/storing; zero non-Item retention).
let planningPriorityFold: ReplicaFold<Map<ItemId, VersionedSnapshot<PrioritySlice>>> =
    let eventType = ArsIdentifiers.ExternalNotifications.planningPriorityChanged.Id
    let codec = Medhavi.Foundation.Codec.json<PlanningPriorityChangedNotification>

    {
        Initial = Map.empty
        Apply =
            fun state ev ->
                if ev.Envelope.EventType <> eventType then
                    Ok state
                else
                    decodeNonNull codec ev.Envelope.DataJson
                    |> Result.bind(fun notif ->
                        if notif.EntityType <> "Item" then
                            Ok state
                        else
                            ItemId.create notif.EntityId
                            |> Result.mapError(fun e ->
                                serializationError $"BN-D-020 invalid ItemId '{notif.EntityId}': %A{e}")
                            |> Result.bind(fun itemId ->
                                asOfStreamHeader "BN-D-020" ev (Timestamp.value notif.Timestamp)
                                |> Result.bind(fun header ->
                                    let nextSlice =
                                        {
                                            PriorityTier = notif.NewPriority
                                            PriorityScore = notif.PriorityScore
                                        }

                                    match Map.tryFind itemId state with
                                    | Some existing ->
                                        match SnapshotOrder.compareVersionWithFingerprint existing.Header header with
                                        | KeepExisting -> Ok state
                                        | Conflicting reason ->
                                            Error(ApplicationError.Domain(DomainError.conflict reason))
                                        | AcceptNewer ->
                                            Ok(Map.add itemId { Header = header; Value = nextSlice } state)
                                    | None -> Ok(Map.add itemId { Header = header; Value = nextSlice } state))))
        Summarize = summarizeKeyedMap
    }

/// Pure Layer E fold for BN-D-017 (filters EntityType = "Item" and ClassificationType = ABC | XYZ before parsing/storing).
let planningClassificationFold: ReplicaFold<Map<ItemId * ClassificationDimension, VersionedSnapshot<string>>> =
    let eventType = ArsIdentifiers.ExternalNotifications.planningClassificationChanged.Id
    let codec = Medhavi.Foundation.Codec.json<PlanningClassificationChangedNotification>

    {
        Initial = Map.empty
        Apply =
            fun state ev ->
                if ev.Envelope.EventType <> eventType then
                    Ok state
                else
                    decodeNonNull codec ev.Envelope.DataJson
                    |> Result.bind(fun notif ->
                        let dimOpt =
                            if notif.EntityType <> "Item" then None
                            elif notif.ClassificationType = "ABC" then Some Abc
                            elif notif.ClassificationType = "XYZ" then Some Xyz
                            else None

                        match dimOpt with
                        | None -> Ok state
                        | Some dim ->
                            ItemId.create notif.EntityId
                            |> Result.mapError(fun e ->
                                serializationError $"BN-D-017 invalid ItemId '{notif.EntityId}': %A{e}")
                            |> Result.bind(fun itemId ->
                                asOfStreamHeader "BN-D-017" ev (Timestamp.value notif.Timestamp)
                                |> Result.bind(fun header ->
                                    let key = (itemId, dim)

                                    match Map.tryFind key state with
                                    | Some existing ->
                                        match SnapshotOrder.compareVersionWithFingerprint existing.Header header with
                                        | KeepExisting -> Ok state
                                        | Conflicting reason ->
                                            Error(ApplicationError.Domain(DomainError.conflict reason))
                                        | AcceptNewer ->
                                            Ok(
                                                Map.add
                                                    key
                                                    {
                                                        Header = header
                                                        Value = notif.NewClassification
                                                    }
                                                    state
                                            )
                                    | None ->
                                        Ok(
                                            Map.add
                                                key
                                                {
                                                    Header = header
                                                    Value = notif.NewClassification
                                                }
                                                state
                                        ))))
        Summarize = summarizeKeyedMap
    }

// ---------------------------------------------------------------------------
// Replica Factories & Port Adapters (WholeReplica poison scope — honest Phase 4 boundary)
// ---------------------------------------------------------------------------

let createMasterDataRefReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        MasterDataRefReplicaName
        (SubscriptionMode.Stream MasterDataCatalogStream)
        WholeReplica
        masterDataRefFold

let createNetworkCapacityReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        NetworkCapacityReplicaName
        (SubscriptionMode.Stream NetworkCapacityStream)
        PerKeyQuarantine
        networkCapacityFold

let createDisruptionSignalsReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        DisruptionSignalsReplicaName
        (SubscriptionMode.Stream DisruptionSignalsStream)
        PerKeyQuarantine
        disruptionSignalFold

let createNetworkInventoryReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        NetworkInventoryReplicaName
        (SubscriptionMode.Stream NetworkInventoryStream)
        PerKeyQuarantine
        networkInventoryFold

let createPlanningPriorityReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        PlanningPriorityReplicaName
        (SubscriptionMode.Stream PlanningPriorityStream)
        PerKeyQuarantine
        planningPriorityFold

let createPlanningClassificationReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        PlanningClassificationReplicaName
        (SubscriptionMode.Stream PlanningClassificationStream)
        PerKeyQuarantine
        planningClassificationFold

let requireMasterData
    (replica: ReplicaHandle<VersionedSnapshot<MasterDataRefSlice> option>)
    : TaskResult<MasterDataRefSlice, ApplicationError> =
    replica.GetState CancellationToken.None
    |> TaskResult.bind(function
        | None ->
            TaskResult.fail(
                ApplicationError.Infrastructure(
                    InfrastructureError.NotReady("MasterData", "BN-M-001 catalog snapshot not yet available.")
                )
            )
        | Some snap -> TaskResult.return' snap.Value)

let createGetCapacitySlotFacts
    (replica: ReplicaHandle<Map<PhysicalResourceId, VersionedSnapshot<CapacityPositionSlice>>>)
    : GetCapacitySlotFactsPort =
    fun resourceId startTs endTs ->
        let winStart = Timestamp.value startTs
        let winEnd = Timestamp.value endTs

        replica.GetState CancellationToken.None
        |> TaskResult.map(fun positions ->
            match Map.tryFind resourceId positions with
            | Some snap when snap.Value.IsActive ->
                snap.Value.Buckets
                |> List.filter(fun b ->
                    Timestamp.value b.ShiftEndDate > winStart && Timestamp.value b.ShiftDate <= winEnd)
            | _ -> [])

let createGetActiveDisruptionSignals
    (replica: ReplicaHandle<IndexedSnapshotState<string, PlanningScopeId, DisruptionSignalSlice>>)
    : GetActiveDisruptionSignalsPort =
    fun scopeId ->
        replica.GetState CancellationToken.None
        |> TaskResult.map(fun indexed ->
            match Map.tryFind scopeId indexed.ByIndex with
            | None -> []
            | Some keys ->
                keys
                |> Seq.choose(fun aggId ->
                    Map.tryFind aggId indexed.ByKey |> Option.bind(fun s -> s.Value.ActiveSignal))
                |> Seq.toList)

let createGetNetworkInventoryFacts
    (replica: ReplicaHandle<IndexedSnapshotState<ItemId * LocationId, ItemId, NetworkInventorySlice>>)
    : GetNetworkInventoryFactsPort =
    fun itemId ->
        replica.GetState CancellationToken.None
        |> TaskResult.map(fun indexed ->
            match Map.tryFind itemId indexed.ByIndex with
            | None -> []
            | Some keys ->
                keys
                |> Seq.choose(fun ((iId, locId) as key) ->
                    Map.tryFind key indexed.ByKey
                    |> Option.bind(fun s -> s.Value.ActiveQuantity)
                    |> Option.map(fun availQty ->
                        {
                            Location = locId
                            Item = iId
                            AvailableQuantity = availQty
                            BatchOrLotNumber = None
                        }))
                |> Seq.toList)

let createGetItemPlanningPriority
    (priorityReplica: ReplicaHandle<Map<ItemId, VersionedSnapshot<PrioritySlice>>>)
    (classificationReplica: ReplicaHandle<Map<ItemId * ClassificationDimension, VersionedSnapshot<string>>>)
    : GetItemPlanningPriorityPort =
    fun itemId ->
        priorityReplica.GetState CancellationToken.None
        |> TaskResult.bind(fun priorities ->
            match Map.tryFind itemId priorities with
            | None -> TaskResult.return' None
            | Some pSnap ->
                classificationReplica.GetState CancellationToken.None
                |> TaskResult.map(fun classes ->
                    Some
                        {
                            Item = itemId
                            PriorityTier = pSnap.Value.PriorityTier
                            PriorityScore = pSnap.Value.PriorityScore
                            AbcSegment = Map.tryFind (itemId, Abc) classes |> Option.map(fun s -> s.Value)
                            XyzSegment = Map.tryFind (itemId, Xyz) classes |> Option.map(fun s -> s.Value)
                        }))
