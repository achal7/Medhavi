/// ACL boundary read models for Medhavi.Supply consuming upstream BN-* and snapshot streams via ReplicaRuntime.
module Medhavi.Supply.ExternalReadModels

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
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
let MasterDataRefReplicaName = "Supply.MasterDataRef"

[<Literal>]
let EnterprisePictureStream = "category-BN-C-001"

[<Literal>]
let EnterprisePictureReplicaName = "Supply.EnterprisePicture"

[<Literal>]
let ForecastSnapshotReplicaName = "Supply.ForecastPublicationSnapshot"

[<Literal>]
let AllocationSnapshotReplicaName = "Supply.InventoryAllocationSnapshot"

[<Literal>]
let ForecastPublishedStream = "category-BN-D-011"

[<Literal>]
let ForecastPublishedVersionReplicaName = "Supply.ForecastPublishedVersion"

type ItemRefSlice =
    {
        StandardCogs: decimal
        ShelfLifeDays: int
    }

type CalendarSlice =
    {
        CalendarDefinitionReference: string
        TimeZoneId: string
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

type ActiveLaneSlice =
    {
        LaneId: TransportationLaneId
        OriginLocationId: LocationId
        DestinationLocationId: LocationId
    }

type MasterDataRefSlice =
    {
        Items: Map<ItemId, ItemRefSlice>
        Locations: Set<LocationId>
        Suppliers: Set<SupplierId>
        PlanningScopes: Set<PlanningScopeId>
        Resources: Map<PhysicalResourceId, string>
        Calendars: Map<string, CalendarSlice>
        TimeZones: Set<string>
        PlanningPeriods: Map<string, string>
        DataSources: Map<string, decimal * string>
        ActiveBomsByParent: Map<ItemId, BomSlice list>
        ActiveLanes: ActiveLaneSlice list
        ActiveLanesByDestination: Map<LocationId, ActiveLaneSlice list>
    }

type SupplyPictureSlice =
    {
        SupplyReferences: SupplyId list
        InventoryReferences: InventoryId list
    }

type AllocationSnapshotSlice =
    {
        QuantitiesByItemLoc: Map<ItemId * LocationId, decimal>
    }

/// Pure keyed snapshot store with atomically maintained multi-key secondary index.
type MultiIndexedSnapshotState<'Key, 'Idx, 'View when 'Key: comparison and 'Idx: comparison> =
    {
        ByKey: Map<'Key, VersionedSnapshot<'View>>
        ByIndex: Map<'Idx, Set<'Key>>
    }

let private serializationError (msg: string) : ApplicationError =
    ApplicationError.Infrastructure(InfrastructureError.Serialization msg)

let private appendLengthPrefixed (ms: MemoryStream) (value: string) =
    let bytes = Encoding.UTF8.GetBytes value
    let lenBytes = BitConverter.GetBytes bytes.Length
    ms.Write(lenBytes, 0, lenBytes.Length)
    ms.Write(bytes, 0, bytes.Length)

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

let private parseStringMap<'Raw, 'Val>
    (entityLabel: string)
    (getId: 'Raw -> string)
    (project: 'Raw -> Result<'Val, ApplicationError>)
    (records: 'Raw list)
    : Result<Map<string, 'Val>, ApplicationError> =
    if isNull(box records) then
        Error(serializationError $"BN-M-001 {entityLabel} list cannot be null.")
    else
        let rec loop (acc: Map<string, 'Val>) (remaining: 'Raw list) =
            match remaining with
            | [] -> Ok acc
            | record :: tail ->
                let rawId = getId record

                if String.IsNullOrWhiteSpace rawId then
                    Error(serializationError $"BN-M-001 {entityLabel} identifier cannot be empty.")
                elif Map.containsKey rawId acc then
                    Error(serializationError $"BN-M-001 contains duplicate {entityLabel} identifier '{rawId}'.")
                else
                    match project record with
                    | Error err -> Error err
                    | Ok v -> loop (Map.add rawId v acc) tail

        loop Map.empty records

let private parseItems
    (items: Medhavi.Contracts.SemanticModel.Item list)
    : Result<Map<ItemId, ItemRefSlice>, ApplicationError> =
    if isNull(box items) then
        Error(serializationError "BN-M-001 Item list cannot be null.")
    else
        let rec loop (acc: Map<ItemId, ItemRefSlice>) (remaining: Medhavi.Contracts.SemanticModel.Item list) =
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
                                ShelfLifeDays = item.ShelfLifeDays
                            }

                        loop (Map.add id slice acc) tail

        loop Map.empty items

let private parseResources
    (resources: Medhavi.Contracts.SemanticModel.PhysicalResource list)
    : Result<Map<PhysicalResourceId, string>, ApplicationError> =
    if isNull(box resources) then
        Error(serializationError "BN-M-001 Resource list cannot be null.")
    else
        let rec loop
            (acc: Map<PhysicalResourceId, string>)
            (remaining: Medhavi.Contracts.SemanticModel.PhysicalResource list)
            =
            match remaining with
            | [] -> Ok acc
            | r :: tail ->
                match PhysicalResourceId.create r.Id with
                | Error err -> Error(serializationError $"BN-M-001 PhysicalResource '{r.Id}': %A{err}")
                | Ok id ->
                    if Map.containsKey id acc then
                        Error(serializationError $"BN-M-001 contains duplicate PhysicalResource identifier '{r.Id}'.")
                    else
                        loop (Map.add id r.CalendarId acc) tail

        loop Map.empty resources

let private parseTimeZones
    (timeZones: Medhavi.Contracts.SemanticModel.TimeZone list)
    : Result<Set<string>, ApplicationError> =
    if isNull(box timeZones) then
        Error(serializationError "BN-M-001 TimeZones list cannot be null.")
    else
        let rec loop (acc: Set<string>) (remaining: Medhavi.Contracts.SemanticModel.TimeZone list) =
            match remaining with
            | [] -> Ok acc
            | tz :: tail ->
                if String.IsNullOrWhiteSpace tz.Id then
                    Error(serializationError "BN-M-001 TimeZone identifier cannot be empty.")
                elif Set.contains tz.Id acc then
                    Error(serializationError $"BN-M-001 contains duplicate TimeZone identifier '{tz.Id}'.")
                else
                    loop (Set.add tz.Id acc) tail

        loop Set.empty timeZones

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
    : Result<ActiveLaneSlice list * Map<LocationId, ActiveLaneSlice list>, ApplicationError> =
    if isNull(box lanes) then
        Error(serializationError "BN-M-001 TransportationLanes list cannot be null.")
    else
        let rec loop (acc: ActiveLaneSlice list) (remaining: Medhavi.Contracts.SemanticModel.TransportationLane list) =
            match remaining with
            | [] ->
                let ordered = List.rev acc
                let byDest = ordered |> List.groupBy(fun l -> l.DestinationLocationId) |> Map.ofList
                Ok(ordered, byDest)
            | lane :: tail when lane.State <> "Active" -> loop acc tail
            | lane :: tail ->
                match
                    TransportationLaneId.create lane.Id,
                    LocationId.create lane.OriginLocationId,
                    LocationId.create lane.DestinationLocationId
                with
                | Ok laneId, Ok originId, Ok destId ->
                    let slice =
                        {
                            LaneId = laneId
                            OriginLocationId = originId
                            DestinationLocationId = destId
                        }

                    loop (slice :: acc) tail
                | Error err, _, _
                | _, Error err, _
                | _, _, Error err ->
                    Error(serializationError $"BN-M-001 invalid TransportationLane '{lane.Id}': %A{err}")

        loop [] lanes

let parseMasterDataRefSlice
    (catalog: Medhavi.Contracts.SemanticModel.MasterDataCatalog)
    : Result<MasterDataRefSlice, ApplicationError> =
    parseItems catalog.Items
    |> Result.bind(fun items ->
        parseIdSet
            "Location"
            (fun (l: Medhavi.Contracts.SemanticModel.Location) -> l.Id)
            LocationId.create
            catalog.Locations
        |> Result.bind(fun locations ->
            parseIdSet
                "Supplier"
                (fun (s: Medhavi.Contracts.SemanticModel.Supplier) -> s.Id)
                SupplierId.create
                catalog.Suppliers
            |> Result.bind(fun suppliers ->
                parseIdSet
                    "PlanningScope"
                    (fun (s: Medhavi.Contracts.SemanticModel.PlanningScope) -> s.Id)
                    PlanningScopeId.create
                    catalog.PlanningScopes
                |> Result.bind(fun scopes ->
                    parseResources catalog.Resources
                    |> Result.bind(fun resources ->
                        parseStringMap
                            "Calendar"
                            (fun (c: Medhavi.Contracts.SemanticModel.Calendar) -> c.Id)
                            (fun c ->
                                Ok
                                    {
                                        CalendarDefinitionReference = c.CalendarDefinitionReference
                                        TimeZoneId = c.TimeZoneId
                                    })
                            catalog.Calendars
                        |> Result.bind(fun calendars ->
                            parseTimeZones catalog.TimeZones
                            |> Result.bind(fun timeZones ->
                                parseStringMap
                                    "PlanningPeriod"
                                    (fun (p: Medhavi.Contracts.SemanticModel.PlanningPeriod) -> p.Id)
                                    (fun p -> Ok p.State)
                                    catalog.PlanningPeriods
                                |> Result.bind(fun periods ->
                                    parseDataSources catalog.DataSources
                                    |> Result.bind(fun dataSources ->
                                        parseActiveBoms catalog.Boms
                                        |> Result.bind(fun activeBoms ->
                                            parseActiveLanes catalog.TransportationLanes
                                            |> Result.map(fun (activeLanes, byDest) ->
                                                {
                                                    Items = items
                                                    Locations = locations
                                                    Suppliers = suppliers
                                                    PlanningScopes = scopes
                                                    Resources = resources
                                                    Calendars = calendars
                                                    TimeZones = timeZones
                                                    PlanningPeriods = periods
                                                    DataSources = dataSources
                                                    ActiveBomsByParent = activeBoms
                                                    ActiveLanes = activeLanes
                                                    ActiveLanesByDestination = byDest
                                                })))))))))))

let private ensureUniqueList<'T when 'T: comparison>
    (label: string)
    (format: 'T -> string)
    (items: 'T list)
    : Result<'T list, ApplicationError> =
    if isNull(box items) then
        Error(serializationError $"{label} cannot be null.")
    else
        let rec loop (seen: Set<'T>) (remaining: 'T list) =
            match remaining with
            | [] -> Ok items
            | item :: tail ->
                if Set.contains item seen then
                    Error(serializationError $"{label} contains duplicate identifier '{format item}'.")
                else
                    loop (Set.add item seen) tail

        loop Set.empty items

let private computeAllocationFingerprint (snap: InventoryAllocationSnapshot) : string =
    use ms = new MemoryStream()
    appendLengthPrefixed ms snap.SourceKind
    appendLengthPrefixed ms snap.SourceId
    appendLengthPrefixed ms (string snap.OccurrenceNumber)
    appendLengthPrefixed ms (string snap.Lines.Length)

    for line in snap.Lines do
        appendLengthPrefixed ms (ItemId.value line.Item)
        appendLengthPrefixed ms (LocationId.value line.Location)
        appendLengthPrefixed ms (string(Quantity.value line.Quantity))

    SHA256.HashData(ms.ToArray()) |> Convert.ToHexString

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

let private multiIndexedKeyedFold<'Key, 'Idx, 'Raw, 'View when 'Key: comparison and 'Idx: comparison>
    (spec: KeyedSnapshotSpec<'Key, 'Raw, 'View>)
    (getIndices: 'View -> Set<'Idx>)
    : ReplicaFold<MultiIndexedSnapshotState<'Key, 'Idx, 'View>> =
    let applyNew
        (state: MultiIndexedSnapshotState<'Key, 'Idx, 'View>)
        (key: 'Key)
        (header: SnapshotHeader)
        (view: 'View)
        =
        let newIndices = getIndices view

        let oldIndices =
            match Map.tryFind key state.ByKey with
            | Some prev -> getIndices prev.Value
            | None -> Set.empty

        let afterRemovals =
            Set.difference oldIndices newIndices |> Set.fold (fun m idx -> removeFromIndex idx key m) state.ByIndex

        let afterAdds =
            Set.difference newIndices oldIndices |> Set.fold (fun m idx -> addToIndex idx key m) afterRemovals

        {
            ByKey = Map.add key { Header = header; Value = view } state.ByKey
            ByIndex = afterAdds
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

/// 1. Pure Layer E fold for BN-M-001 (11 slim typed slices).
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

/// 2. Pure Layer E fold for BN-C-001 on stream category-BN-C-001 (stores Supply + Inventory refs only).
let enterprisePictureFold: ReplicaFold<Map<PlanningScopeId, VersionedSnapshot<SupplyPictureSlice>>> =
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
                    elif isNull(box notif.SupplyReferences) || isNull(box notif.InventoryReferences) then
                        Error(serializationError "BN-C-001 SupplyReferences/InventoryReferences cannot be null.")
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
            Project =
                fun _env notif ->
                    ensureUniqueList "BN-C-001 SupplyReferences" SupplyId.value notif.SupplyReferences
                    |> Result.bind(fun supRefs ->
                        ensureUniqueList "BN-C-001 InventoryReferences" InventoryId.toString notif.InventoryReferences
                        |> Result.map(fun invRefs ->
                            {
                                SupplyReferences = supRefs
                                InventoryReferences = invRefs
                            }))
        }

/// 3. Pure Layer E fold for ForecastPublicationSnapshot (AsOfAndVersion(PublicationTime, streamPos) prevents dropping newer PublicationIds).
let forecastSnapshotFold: ReplicaFold<Map<PlanningScopeId, VersionedSnapshot<ForecastPublicationSnapshot>>> =
    ReplicaFold.ofKeyedSnapshot
        {
            EventType = ForecastPublicationSnapshotContract.eventType
            Codec = Medhavi.Foundation.Codec.json<ForecastPublicationSnapshot>
            ExtractKeyAndHeader =
                fun ev snap ->
                    if isNull(box snap.Lines) then
                        Error(
                            serializationError
                                $"ForecastPublicationSnapshot '{snap.PublicationId}' Lines cannot be null."
                        )
                    else
                        asOfStreamHeader "ForecastPublicationSnapshot" ev (Timestamp.value snap.PublicationTime)
                        |> Result.map(fun header -> snap.PlanningScopeId, header)
            Compare = SnapshotOrder.compareVersionWithFingerprint
            Project = fun _ev snap -> Ok snap
        }

/// 4. Pure Layer E fold for InventoryAllocationSnapshot (OccurrenceNumber-first fixes NTP clock-skew drop; multi-key index by (ItemId, LocationId)).
let allocationSnapshotFold
    : ReplicaFold<MultiIndexedSnapshotState<string * string, ItemId * LocationId, AllocationSnapshotSlice>> =
    multiIndexedKeyedFold
        {
            EventType = InventoryAllocationSnapshotContract.eventType
            Codec = Medhavi.Foundation.Codec.json<InventoryAllocationSnapshot>
            ExtractKeyAndHeader =
                fun _ev snap ->
                    if String.IsNullOrWhiteSpace snap.SourceKind || String.IsNullOrWhiteSpace snap.SourceId then
                        Error(serializationError "InventoryAllocationSnapshot SourceKind and SourceId cannot be empty.")
                    elif isNull(box snap.Lines) then
                        Error(
                            serializationError
                                $"InventoryAllocationSnapshot '{snap.SourceKind}:{snap.SourceId}' Lines cannot be null."
                        )
                    else
                        let fp = computeAllocationFingerprint snap

                        SnapshotHeader.create (VersionOnly snap.OccurrenceNumber) snap.EventTimestamp (Some fp)
                        |> Result.map(fun header -> (snap.SourceKind, snap.SourceId), header)
            Compare = SnapshotOrder.compareVersionWithFingerprint
            Project =
                fun _ev snap ->
                    let byItemLoc =
                        snap.Lines
                        |> List.fold
                            (fun acc line ->
                                let k = (line.Item, line.Location)
                                let prev = Map.tryFind k acc |> Option.defaultValue 0m
                                Map.add k (prev + Quantity.value line.Quantity) acc)
                            Map.empty

                    Ok { QuantitiesByItemLoc = byItemLoc }
        }
        (fun slice -> slice.QuantitiesByItemLoc |> Map.keys |> Set.ofSeq)

/// 5. Pure Layer E fold for BN-D-011 on stream category-BN-D-011 (preserves VersionOnly VersionNumber per scope).
let forecastPublishedVersionFold: ReplicaFold<Map<PlanningScopeId, VersionedSnapshot<int>>> =
    ReplicaFold.ofKeyedSnapshot
        {
            EventType = ArsIdentifiers.BusinessNotifications.forecastPublished.Id
            Codec = Medhavi.Foundation.Codec.json<ForecastPublishedNotification>
            ExtractKeyAndHeader =
                fun _env notif ->
                    if notif.VersionNumber < 0 then
                        Error(serializationError $"BN-D-011 VersionNumber must be >= 0, got {notif.VersionNumber}.")
                    else
                        SnapshotHeader.create
                            (VersionOnly(int64 notif.VersionNumber))
                            (Timestamp.value notif.PublicationTime)
                            None
                        |> Result.map(fun header -> notif.PlanningScopeId, header)
            Compare = SnapshotOrder.compareVersionWithFingerprint
            Project = fun _env notif -> Ok notif.VersionNumber
        }

// ---------------------------------------------------------------------------
// Replica Factories & Port Adapters (WholeReplica poison scope — honest Phase 5 boundary)
// ---------------------------------------------------------------------------

let createMasterDataRefReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        MasterDataRefReplicaName
        (SubscriptionMode.Stream MasterDataCatalogStream)
        WholeReplica
        masterDataRefFold

let createEnterprisePictureReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        EnterprisePictureReplicaName
        (SubscriptionMode.Stream EnterprisePictureStream)
        PerKeyQuarantine
        enterprisePictureFold

let createForecastSnapshotReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        ForecastSnapshotReplicaName
        (SubscriptionMode.Stream ForecastPublicationSnapshotContract.streamName)
        PerKeyQuarantine
        forecastSnapshotFold

let createAllocationSnapshotReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        AllocationSnapshotReplicaName
        (SubscriptionMode.Stream InventoryAllocationSnapshotContract.streamName)
        PerKeyQuarantine
        allocationSnapshotFold

let createForecastPublishedVersionReplica (runtime: ModuleRuntime.ModuleRuntime) =
    ModuleRuntime.createReplica
        runtime
        ForecastPublishedVersionReplicaName
        (SubscriptionMode.Stream ForecastPublishedStream)
        PerKeyQuarantine
        forecastPublishedVersionFold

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

let private pictureVersionOf (header: SnapshotHeader) : Result<int64, ApplicationError> =
    match header.Order with
    | VersionOnly v when v >= 0L -> Ok v
    | other -> Error(serializationError $"BN-C-001 unexpected SnapshotOrderKey: %A{other}.")

let tryGetPicture
    (replica: ReplicaHandle<Map<PlanningScopeId, VersionedSnapshot<SupplyPictureSlice>>>)
    (scopeId: PlanningScopeId)
    : TaskResult<(int64 * SupplyPictureSlice) option, ApplicationError> =
    replica.GetState CancellationToken.None
    |> TaskResult.bind(fun pictures ->
        match Map.tryFind scopeId pictures with
        | None -> TaskResult.return' None
        | Some snap ->
            pictureVersionOf snap.Header |> Result.map(fun version -> Some(version, snap.Value)) |> TaskResult.ofResult)

let getForecastSnapshots
    (replica: ReplicaHandle<Map<PlanningScopeId, VersionedSnapshot<ForecastPublicationSnapshot>>>)
    : TaskResult<Map<PlanningScopeId, ForecastPublicationSnapshot>, ApplicationError> =
    replica.GetState CancellationToken.None |> TaskResult.map(Map.map(fun _ snap -> snap.Value))

let getAllocatedQuantity
    (replica: ReplicaHandle<MultiIndexedSnapshotState<string * string, ItemId * LocationId, AllocationSnapshotSlice>>)
    (itemId: ItemId)
    (locationId: LocationId)
    : TaskResult<decimal, ApplicationError> =
    let key = (itemId, locationId)

    replica.GetState CancellationToken.None
    |> TaskResult.map(fun indexed ->
        match Map.tryFind key indexed.ByIndex with
        | None -> 0m
        | Some sourceKeys ->
            sourceKeys
            |> Seq.sumBy(fun srcKey ->
                Map.tryFind srcKey indexed.ByKey
                |> Option.bind(fun snap -> Map.tryFind key snap.Value.QuantitiesByItemLoc)
                |> Option.defaultValue 0m))

let getLatestForecastVersion
    (replica: ReplicaHandle<Map<PlanningScopeId, VersionedSnapshot<int>>>)
    (scopeId: PlanningScopeId)
    : TaskResult<int option, ApplicationError> =
    replica.GetState CancellationToken.None |> TaskResult.map(Map.tryFind scopeId >> Option.map(fun s -> s.Value))
