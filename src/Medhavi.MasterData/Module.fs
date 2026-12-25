/// Opaque Bounded-Context Hosting Boundary for Medhavi.MasterData (Domain Code M, O2 ratified).
/// Loads ReferenceCatalog.json via PlatformDeps.ReadOnlyDocs, validates ALL Tier 1 (SE-C-031..037)
/// and Tier 2 (SE-C-001..010, SE-C-018) records directly through Medhavi.SemanticModel.*.validate
/// (BR-M-001..008, BA-M-001 SHA-256 fingerprint, BA-M-002 BOM acyclicity), publishes BN-M-001 v2
/// (MasterDataCatalogPublishedNotification) on Start, and exposes read-only MasterDataModuleApi.
module Medhavi.MasterData.Module

open System
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.MasterData

type MasterDataConfig = { CatalogDocumentKey: string }

type private RawUoM =
    {
        UnitId: string
        UnitName: string
        UnitClassification: string
        AdoptionState: string
    }

type private RawTimeZone =
    {
        TimeZoneId: string
        DisplayName: string
        UtcOffset: string
    }

type private RawVocabularyEntry =
    {
        CategoryId: string
        EntryId: string
        EntryName: string
        LifecycleState: string
    }

type private RawCalendar =
    {
        CalendarId: string
        CalendarName: string
        TimeZoneId: string
        CalendarDefinitionReference: string
        VersionNumber: int
        AdoptionState: string
    }

type private RawPlanningPeriod =
    {
        PlanningPeriodId: string
        DisplayName: string
        AdoptionState: string
    }

type private RawCapacityRef =
    {
        CapacityMeasureId: string
        OutputQuantity: decimal
        UnitOfMeasureId: string
        TimePeriodMinutes: decimal
    }

type private RawItem =
    {
        ItemId: string
        ItemName: string
        UnitOfMeasureId: string
        LifecycleState: string
        StandardCogs: decimal
        ListPrice: decimal
        ShelfLifeDays: int
    }

type private RawLocation =
    {
        LocationId: string
        LocationName: string
        LocationType: string
        TimeZoneId: string
        LifecycleState: string
    }

type private RawCustomer =
    {
        CustomerId: string
        CustomerName: string
        CustomerClass: string
        LifecycleState: string
    }

type private RawSupplier =
    {
        SupplierId: string
        SupplierName: string
        LifecycleState: string
    }

type private RawResourceGroup =
    {
        ResourceGroupId: string
        ResourceGroupName: string
        ResourceGroupTypeId: string
        CalendarId: string
        LifecycleState: string
    }

type private RawStandardResource =
    {
        StandardResourceId: string
        StandardResourceName: string
        CapabilityDescription: string
        ResourceTypeId: string
        ReferenceCapacity: RawCapacityRef
        CalendarId: string
        LifecycleState: string
    }

type private RawPhysicalResource =
    {
        ResourceId: string
        ResourceName: string
        LocationId: string
        ResourceGroupId: string option
        StandardResourceId: string option
        CalendarId: string
        AssignedCapacity: RawCapacityRef
        LifecycleState: string
    }

type private RawLane =
    {
        LaneId: string
        LaneName: string option
        Origin: string
        Destination: string
        LifecycleState: string
    }

type private RawNetwork =
    {
        NetworkId: string
        NetworkName: string
        ParticipatingLocations: string list
        TransportationLanes: string list
        LifecycleState: string
    }

type private RawPlanningScope =
    {
        PlanningScopeId: string
        ScopeName: string
        BoundaryStatement: string option
        LifecycleState: string
    }

type private RawBomLine =
    {
        LineId: string
        SequenceNumber: int option
        ComponentItem: string
        QuantityPerParent: decimal
    }

type private RawBom =
    {
        BomVersionId: string
        ParentItem: string
        VersionNumber: int
        EffectiveDate: DateTimeOffset option
        EndDate: DateTimeOffset option
        Lines: RawBomLine list
        LifecycleState: string
    }

type private RawCatalogDocument =
    {
        UnitOfMeasures: RawUoM list
        TimeZones: RawTimeZone list
        VocabularyEntries: RawVocabularyEntry list
        Calendars: RawCalendar list
        PlanningPeriods: RawPlanningPeriod list
        Items: RawItem list
        Locations: RawLocation list
        Customers: RawCustomer list
        Suppliers: RawSupplier list
        ResourceGroups: RawResourceGroup list
        StandardResources: RawStandardResource list
        Resources: RawPhysicalResource list
        TransportationLanes: RawLane list
        Networks: RawNetwork list
        PlanningScopes: RawPlanningScope list
        Boms: RawBom list
        SourceReliabilities: Map<string, decimal>
    }

let private parseAdoptionState (label: string) (raw: string) : Result<AdoptionState, string> =
    match (if isNull raw then "" else raw.Trim()) with
    | "Admitted" -> Ok AdoptionState.Admitted
    | "Deprecated" -> Ok AdoptionState.Deprecated
    | "Retired" -> Ok AdoptionState.Retired
    | other -> Error $"{label}: unrecognized AdoptionState '{other}'."

let private parseCalendarState (label: string) (raw: string) : Result<CalendarAdoptionState, string> =
    match (if isNull raw then "" else raw.Trim()) with
    | "Active" -> Ok CalendarAdoptionState.Active
    | "Superseded" -> Ok CalendarAdoptionState.Superseded
    | "Retired" -> Ok CalendarAdoptionState.Retired
    | other -> Error $"{label}: unrecognized CalendarAdoptionState '{other}'."

let private parseCatalogState (label: string) (raw: string) : Result<GovernedCatalogState, string> =
    match (if isNull raw then "" else raw.Trim()) with
    | "Active" -> Ok GovernedCatalogState.Active
    | "Deprecated" -> Ok GovernedCatalogState.Deprecated
    | "Retired" -> Ok GovernedCatalogState.Retired
    | other -> Error $"{label}: unrecognized GovernedCatalogState '{other}'."

let private parseLocationState (label: string) (raw: string) : Result<LocationLifecycleState, string> =
    match (if isNull raw then "" else raw.Trim()) with
    | "Active" -> Ok LocationLifecycleState.Active
    | "Inactive" -> Ok LocationLifecycleState.Inactive
    | "Closed" -> Ok LocationLifecycleState.Closed
    | other -> Error $"{label}: unrecognized LocationLifecycleState '{other}'."

let private parseLocationType (label: string) (raw: string) : Result<LocationType, string> =
    match (if isNull raw then "" else raw.Trim()) with
    | "Plant" -> Ok LocationType.Plant
    | "DistributionCenter" -> Ok LocationType.DistributionCenter
    | "Warehouse" -> Ok LocationType.Warehouse
    | "Store" -> Ok LocationType.Store
    | "CustomerSite" -> Ok LocationType.CustomerSite
    | "SupplierSite" -> Ok LocationType.SupplierSite
    | "Port" -> Ok LocationType.Port
    | "Depot" -> Ok LocationType.Depot
    | "Terminal" -> Ok LocationType.Terminal
    | "Other" -> Ok LocationType.Other
    | other -> Error $"{label}: unrecognized LocationType '{other}'."

let private parseCustomerClass (label: string) (raw: string) : Result<CustomerClass, string> =
    match (if isNull raw then "" else raw.Trim()) with
    | "ClassA" -> Ok CustomerClass.ClassA
    | "ClassB" -> Ok CustomerClass.ClassB
    | "ClassC" -> Ok CustomerClass.ClassC
    | "ClassD" -> Ok CustomerClass.ClassD
    | other -> Error $"{label}: unrecognized CustomerClass '{other}'."

let private parseBomState (label: string) (raw: string) : Result<BomLifecycleState, string> =
    match (if isNull raw then "" else raw.Trim()) with
    | "Draft" -> Ok BomLifecycleState.Draft
    | "Active" -> Ok BomLifecycleState.Active
    | "Superseded" -> Ok BomLifecycleState.Superseded
    | "Archived" -> Ok BomLifecycleState.Archived
    | other -> Error $"{label}: unrecognized BomLifecycleState '{other}'."

let private parseRefState (label: string) (raw: string) : Result<ReferenceLifecycleState, string> =
    if isNull raw then
        Error $"{label}: LifecycleState cannot be null."
    else
        ReferenceLifecycle.fromString raw |> Result.mapError(fun e -> $"{label}: {e}")

let private parseUtcOffset (label: string) (raw: string) : Result<TimeSpan, string> =
    if String.IsNullOrWhiteSpace raw then
        Error $"{label}: UtcOffset cannot be empty."
    else
        let trimmed = raw.Trim()
        let isNeg = trimmed.StartsWith("-")

        let cleaned =
            if trimmed.StartsWith("+") || trimmed.StartsWith("-") then
                trimmed.Substring(1)
            else
                trimmed

        match TimeSpan.TryParse(cleaned) with
        | true, ts -> Ok(if isNeg then ts.Negate() else ts)
        | false, _ -> Error $"{label}: invalid UtcOffset '{raw}' (expected e.g. '+01:00')."

let private findDuplicates (kind: string) (ids: string list) : string list =
    ids
    |> List.countBy id
    |> List.choose(fun (key, count) ->
        if count > 1 then
            Some $"Duplicate {kind} identifier '{key}' ({count} occurrences) (BR-M-002)."
        else
            None)

let private collectErrors (results: Result<'T, string> list) : string list =
    results
    |> List.choose(function
        | Error e -> Some e
        | Ok _ -> None)

/// BA-M-002: Pure DFS cycle detection over BillOfMaterials parent -> component edges (BR-M-004).
let private detectBomCycles (boms: RawBom list) : string list =
    let adj =
        boms
        |> List.filter(fun b -> b.LifecycleState = "Active")
        |> List.groupBy(fun b -> b.ParentItem)
        |> List.map(fun (p, bs) -> p, bs |> List.collect(fun b -> b.Lines |> List.map(fun l -> l.ComponentItem)))
        |> Map.ofList

    let rec dfs (visiting: Set<string>) (visited: Set<string>) (node: string) : Set<string> * string list =
        if Set.contains node visiting then
            visited, [ $"BOM cycle detected involving item '{node}' (BR-M-004)." ]
        elif Set.contains node visited then
            visited, []
        else
            let nextVisiting = Set.add node visiting
            let children = Map.tryFind node adj |> Option.defaultValue []

            let finalVisited, errs =
                children
                |> List.fold
                    (fun (visAcc, errAcc) child ->
                        let v2, e2 = dfs nextVisiting visAcc child
                        v2, errAcc @ e2)
                    (visited, [])

            Set.add node finalVisited, errs

    adj
    |> Map.keys
    |> Seq.fold
        (fun (visAcc, errAcc) root ->
            let v2, e2 = dfs Set.empty visAcc root
            v2, errAcc @ e2)
        (Set.empty, [])
    |> snd
    |> List.distinct

/// BA-M-001: Deterministic SHA-256 content fingerprint over ALL Tier 1 + Tier 2 + CA-M-004 records.
let private computeFingerprint (doc: RawCatalogDocument) : string =
    let sb = StringBuilder()

    for u in doc.UnitOfMeasures |> List.sortBy(fun x -> x.UnitId) do
        sb.Append($"U:{u.UnitId}|{u.UnitName}|{u.UnitClassification}|{u.AdoptionState}\n") |> ignore

    for tz in doc.TimeZones |> List.sortBy(fun x -> x.TimeZoneId) do
        sb.Append($"Z:{tz.TimeZoneId}|{tz.DisplayName}|{tz.UtcOffset}\n") |> ignore

    for v in doc.VocabularyEntries |> List.sortBy(fun x -> x.CategoryId, x.EntryId) do
        sb.Append($"V:{v.CategoryId}|{v.EntryId}|{v.EntryName}|{v.LifecycleState}\n") |> ignore

    for cal in doc.Calendars |> List.sortBy(fun x -> x.CalendarId) do
        sb.Append(
            $"K:{cal.CalendarId}|{cal.TimeZoneId}|{cal.CalendarDefinitionReference}|{cal.VersionNumber}|{cal.AdoptionState}\n"
        )
        |> ignore

    for pp in doc.PlanningPeriods |> List.sortBy(fun x -> x.PlanningPeriodId) do
        sb.Append($"PP:{pp.PlanningPeriodId}|{pp.DisplayName}|{pp.AdoptionState}\n") |> ignore

    for i in doc.Items |> List.sortBy(fun x -> x.ItemId) do
        sb.Append(
            $"I:{i.ItemId}|{i.ItemName}|{i.UnitOfMeasureId}|{i.LifecycleState}|{i.StandardCogs}|{i.ListPrice}|{i.ShelfLifeDays}\n"
        )
        |> ignore

    for l in doc.Locations |> List.sortBy(fun x -> x.LocationId) do
        sb.Append($"L:{l.LocationId}|{l.LocationName}|{l.LocationType}|{l.TimeZoneId}|{l.LifecycleState}\n") |> ignore

    for c in doc.Customers |> List.sortBy(fun x -> x.CustomerId) do
        sb.Append($"C:{c.CustomerId}|{c.CustomerName}|{c.CustomerClass}|{c.LifecycleState}\n") |> ignore

    for s in doc.Suppliers |> List.sortBy(fun x -> x.SupplierId) do
        sb.Append($"S:{s.SupplierId}|{s.SupplierName}|{s.LifecycleState}\n") |> ignore

    for rg in doc.ResourceGroups |> List.sortBy(fun x -> x.ResourceGroupId) do
        sb.Append($"RG:{rg.ResourceGroupId}|{rg.ResourceGroupTypeId}|{rg.CalendarId}|{rg.LifecycleState}\n") |> ignore

    for sr in doc.StandardResources |> List.sortBy(fun x -> x.StandardResourceId) do
        let cap = sr.ReferenceCapacity

        sb.Append(
            $"SR:{sr.StandardResourceId}|{sr.ResourceTypeId}|{sr.CalendarId}|{cap.CapacityMeasureId}|{cap.OutputQuantity}|{cap.UnitOfMeasureId}|{cap.TimePeriodMinutes}|{sr.LifecycleState}\n"
        )
        |> ignore

    for r in doc.Resources |> List.sortBy(fun x -> x.ResourceId) do
        let cap = r.AssignedCapacity

        sb.Append(
            $"R:{r.ResourceId}|{r.LocationId}|{r.ResourceGroupId}|{r.StandardResourceId}|{r.CalendarId}|{cap.CapacityMeasureId}|{cap.OutputQuantity}|{cap.UnitOfMeasureId}|{cap.TimePeriodMinutes}|{r.LifecycleState}\n"
        )
        |> ignore

    for ln in doc.TransportationLanes |> List.sortBy(fun x -> x.LaneId) do
        sb.Append($"T:{ln.LaneId}|{ln.LaneName}|{ln.Origin}>{ln.Destination}|{ln.LifecycleState}\n") |> ignore

    for n in doc.Networks |> List.sortBy(fun x -> x.NetworkId) do
        let locs = n.ParticipatingLocations |> List.sort |> String.concat ","
        let lanes = n.TransportationLanes |> List.sort |> String.concat ","
        sb.Append($"N:{n.NetworkId}|{n.NetworkName}|{locs}|{lanes}|{n.LifecycleState}\n") |> ignore

    for ps in doc.PlanningScopes |> List.sortBy(fun x -> x.PlanningScopeId) do
        sb.Append($"P:{ps.PlanningScopeId}|{ps.ScopeName}|{ps.LifecycleState}\n") |> ignore

    for b in doc.Boms |> List.sortBy(fun x -> x.BomVersionId) do
        sb.Append(
            $"B:{b.BomVersionId}|{b.ParentItem}|v{b.VersionNumber}|{b.EffectiveDate}|{b.EndDate}|{b.LifecycleState}\n"
        )
        |> ignore

        for ln in b.Lines |> List.sortBy(fun x -> x.LineId) do
            sb.Append(
                $"BL:{b.BomVersionId}|{ln.LineId}|{ln.SequenceNumber}|{ln.ComponentItem}|{ln.QuantityPerParent}\n"
            )
            |> ignore

    for (srcKey, score) in doc.SourceReliabilities |> Map.toList |> List.sortBy fst do
        sb.Append($"D:{srcKey}|{score}\n") |> ignore

    use sha = SHA256.Create()
    let bytes = Encoding.UTF8.GetBytes(sb.ToString())
    sha.ComputeHash bytes |> Convert.ToHexString

let private validateCapacityRef
    (label: string)
    (cap: RawCapacityRef)
    (uomSet: Set<string>)
    (vocabSet: Set<string>)
    : Result<Capacity, string> =
    let qtyRes =
        match UnitOfMeasureId.create cap.UnitOfMeasureId with
        | Error e -> Error $"{label}.UnitOfMeasureId: {e}"
        | Ok uomId ->
            Quantity.createWithUoM cap.OutputQuantity uomId |> Result.mapError(fun e -> $"{label}.OutputQuantity: {e}")

    let durRes =
        Duration.fromMinutes cap.TimePeriodMinutes |> Result.mapError(fun e -> $"{label}.TimePeriodMinutes: {e}")

    let measureRes =
        VocabularyEntryId.create cap.CapacityMeasureId |> Result.mapError(fun e -> $"{label}.CapacityMeasureId: {e}")

    match qtyRes, durRes, measureRes with
    | Ok qty, Ok dur, Ok measureId ->
        if not(Set.contains cap.UnitOfMeasureId uomSet) then
            Error $"{label}: UnitOfMeasureId '{cap.UnitOfMeasureId}' not found (BR-M-003)."
        elif not(Set.contains cap.CapacityMeasureId vocabSet) then
            Error $"{label}: CapacityMeasureId '{cap.CapacityMeasureId}' not found in VocabularyEntries (BR-M-003)."
        else
            Capacity.create measureId qty dur
            |> Result.bind(fun c -> Capacity.validateCapacity c |> Result.map(fun () -> c))
            |> Result.mapError(fun e -> $"{label}: {e}")
    | Error e, _, _
    | _, Error e, _
    | _, _, Error e -> Error e

let private validateCatalog (doc: RawCatalogDocument) : Result<unit, string list> =
    let uomIds = doc.UnitOfMeasures |> List.map(fun x -> x.UnitId)
    let uomSet = Set.ofList uomIds
    let tzIds = doc.TimeZones |> List.map(fun x -> x.TimeZoneId)
    let tzSet = Set.ofList tzIds
    let vocabIds = doc.VocabularyEntries |> List.map(fun x -> x.EntryId)
    let vocabSet = Set.ofList vocabIds
    let calIds = doc.Calendars |> List.map(fun x -> x.CalendarId)
    let calSet = Set.ofList calIds
    let ppIds = doc.PlanningPeriods |> List.map(fun x -> x.PlanningPeriodId)
    let itemIds = doc.Items |> List.map(fun x -> x.ItemId)
    let itemSet = Set.ofList itemIds
    let locIds = doc.Locations |> List.map(fun x -> x.LocationId)
    let locSet = Set.ofList locIds
    let custIds = doc.Customers |> List.map(fun x -> x.CustomerId)
    let supIds = doc.Suppliers |> List.map(fun x -> x.SupplierId)
    let rgIds = doc.ResourceGroups |> List.map(fun x -> x.ResourceGroupId)
    let rgSet = Set.ofList rgIds
    let srIds = doc.StandardResources |> List.map(fun x -> x.StandardResourceId)
    let srSet = Set.ofList srIds
    let resIds = doc.Resources |> List.map(fun x -> x.ResourceId)
    let laneIds = doc.TransportationLanes |> List.map(fun x -> x.LaneId)
    let laneSet = Set.ofList laneIds
    let netIds = doc.Networks |> List.map(fun x -> x.NetworkId)
    let scopeIds = doc.PlanningScopes |> List.map(fun x -> x.PlanningScopeId)
    let bomIds = doc.Boms |> List.map(fun x -> x.BomVersionId)

    let duplicateErrors =
        [
            yield! findDuplicates "UnitOfMeasure" uomIds
            yield! findDuplicates "TimeZone" tzIds
            yield! findDuplicates "VocabularyEntry" vocabIds
            yield! findDuplicates "Calendar" calIds
            yield! findDuplicates "PlanningPeriod" ppIds
            yield! findDuplicates "Item" itemIds
            yield! findDuplicates "Location" locIds
            yield! findDuplicates "Customer" custIds
            yield! findDuplicates "Supplier" supIds
            yield! findDuplicates "ResourceGroup" rgIds
            yield! findDuplicates "StandardResource" srIds
            yield! findDuplicates "PhysicalResource" resIds
            yield! findDuplicates "TransportationLane" laneIds
            yield! findDuplicates "Network" netIds
            yield! findDuplicates "PlanningScope" scopeIds
            yield! findDuplicates "BillOfMaterials" bomIds
        ]

    let uomErrors =
        doc.UnitOfMeasures
        |> List.map(fun u ->
            match UnitOfMeasureId.create u.UnitId, parseAdoptionState $"UoM '{u.UnitId}'" u.AdoptionState with
            | Ok uid, Ok state ->
                UnitOfMeasure.validate
                    {
                        UnitIdentifier = uid
                        UnitName = u.UnitName
                        UnitClassification = u.UnitClassification
                        AdoptionState = state
                    }
                |> Result.mapError(fun e -> $"UoM '{u.UnitId}': {e}")
            | Error e, _ -> Error $"UoM '{u.UnitId}': {e}"
            | _, Error e -> Error e)
        |> collectErrors

    let tzErrors =
        doc.TimeZones
        |> List.map(fun t ->
            match TimeZoneId.create t.TimeZoneId, parseUtcOffset $"TimeZone '{t.TimeZoneId}'" t.UtcOffset with
            | Ok tid, Ok off ->
                TimeZone.validate
                    {
                        TimeZoneIdentifier = tid
                        DisplayName = t.DisplayName
                        UtcOffset = off
                    }
                |> Result.mapError(fun e -> $"TimeZone '{t.TimeZoneId}': {e}")
            | Error e, _ -> Error $"TimeZone '{t.TimeZoneId}': {e}"
            | _, Error e -> Error e)
        |> collectErrors

    let vocabErrors =
        doc.VocabularyEntries
        |> List.map(fun v ->
            match
                VocabularyEntryId.create v.CategoryId,
                VocabularyEntryId.create v.EntryId,
                parseCatalogState $"Vocabulary '{v.EntryId}'" v.LifecycleState
            with
            | Ok catId, Ok entryId, Ok state ->
                VocabularyEntry.validate
                    {
                        VocabularyCategoryIdentifier = catId
                        EntryIdentifier = entryId
                        EntryName = v.EntryName
                        LifecycleState = state
                    }
                |> Result.mapError(fun e -> $"Vocabulary '{v.EntryId}': {e}")
            | Error e, _, _
            | _, Error e, _ -> Error $"Vocabulary '{v.EntryId}': {e}"
            | _, _, Error e -> Error e)
        |> collectErrors

    let calErrors =
        doc.Calendars
        |> List.map(fun c ->
            if not(Set.contains c.TimeZoneId tzSet) then
                Error $"Calendar '{c.CalendarId}' references unknown TimeZoneId '{c.TimeZoneId}' (BR-M-003)."
            else
                match
                    CalendarId.create c.CalendarId,
                    TimeZoneId.create c.TimeZoneId,
                    parseCalendarState $"Calendar '{c.CalendarId}'" c.AdoptionState
                with
                | Ok cid, Ok tid, Ok state ->
                    Calendar.validate
                        {
                            CalendarIdentifier = cid
                            CalendarName = c.CalendarName
                            TimeZone = tid
                            CalendarDefinitionReference = c.CalendarDefinitionReference
                            VersionNumber = c.VersionNumber
                            AdoptionState = state
                        }
                    |> Result.mapError(fun e -> $"Calendar '{c.CalendarId}': {e}")
                | Error e, _, _
                | _, Error e, _ -> Error $"Calendar '{c.CalendarId}': {e}"
                | _, _, Error e -> Error e)
        |> collectErrors

    let ppErrors =
        doc.PlanningPeriods
        |> List.map(fun p ->
            match
                PlanningPeriodId.create p.PlanningPeriodId,
                parseAdoptionState $"PlanningPeriod '{p.PlanningPeriodId}'" p.AdoptionState
            with
            | Ok pid, Ok state ->
                PlanningPeriod.validate
                    {
                        PlanningPeriodIdentifier = pid
                        DisplayName = p.DisplayName
                        AdoptionState = state
                    }
                |> Result.mapError(fun e -> $"PlanningPeriod '{p.PlanningPeriodId}': {e}")
            | Error e, _ -> Error $"PlanningPeriod '{p.PlanningPeriodId}': {e}"
            | _, Error e -> Error e)
        |> collectErrors

    let itemErrors =
        doc.Items
        |> List.collect(fun i ->
            [
                if i.StandardCogs < 0m then
                    yield $"Item '{i.ItemId}' StandardCogs cannot be negative."
                if i.ListPrice < 0m then
                    yield $"Item '{i.ItemId}' ListPrice cannot be negative."
                if i.ShelfLifeDays < 0 then
                    yield $"Item '{i.ItemId}' ShelfLifeDays cannot be negative."
                if not(Set.contains i.UnitOfMeasureId uomSet) then
                    yield $"Item '{i.ItemId}' references unknown UnitOfMeasureId '{i.UnitOfMeasureId}' (BR-M-003)."
                match
                    ItemId.create i.ItemId,
                    UnitOfMeasureId.create i.UnitOfMeasureId,
                    parseRefState $"Item '{i.ItemId}'" i.LifecycleState
                with
                | Ok iid, Ok uomId, Ok state ->
                    match
                        Item.validate
                            {
                                ItemIdentifier = iid
                                EnterpriseBusinessIdentifier = None
                                ItemName = i.ItemName
                                ItemType = None
                                ItemRoles = []
                                UnitOfMeasure = uomId
                                LifecycleState = state
                            }
                    with
                    | Ok() -> ()
                    | Error e -> yield $"Item '{i.ItemId}': {e}"
                | Error e, _, _
                | _, Error e, _ -> yield $"Item '{i.ItemId}': {e}"
                | _, _, Error e -> yield e
            ])

    let locErrors =
        doc.Locations
        |> List.map(fun l ->
            if not(Set.contains l.TimeZoneId tzSet) then
                Error $"Location '{l.LocationId}' references unknown TimeZoneId '{l.TimeZoneId}' (BR-M-003)."
            else
                match
                    LocationId.create l.LocationId,
                    TimeZoneId.create l.TimeZoneId,
                    parseLocationType $"Location '{l.LocationId}'" l.LocationType,
                    parseLocationState $"Location '{l.LocationId}'" l.LifecycleState
                with
                | Ok lid, Ok tid, Ok ltype, Ok state ->
                    Location.validate
                        {
                            LocationIdentifier = lid
                            LocationName = l.LocationName
                            LocationType = ltype
                            TimeZone = tid
                            LifecycleState = state
                        }
                    |> Result.mapError(fun e -> $"Location '{l.LocationId}': {e}")
                | Error e, _, _, _
                | _, Error e, _, _ -> Error $"Location '{l.LocationId}': {e}"
                | _, _, Error e, _
                | _, _, _, Error e -> Error e)
        |> collectErrors

    let custErrors =
        doc.Customers
        |> List.map(fun c ->
            match
                CustomerId.create c.CustomerId,
                parseCustomerClass $"Customer '{c.CustomerId}'" c.CustomerClass,
                parseRefState $"Customer '{c.CustomerId}'" c.LifecycleState
            with
            | Ok cid, Ok cls, Ok state ->
                Customer.validate
                    {
                        Id = cid
                        Name = c.CustomerName
                        CustomerClass = cls
                        State = state
                    }
                |> Result.mapError(fun e -> $"Customer '{c.CustomerId}': {e}")
            | Error e, _, _ -> Error $"Customer '{c.CustomerId}': {e}"
            | _, Error e, _
            | _, _, Error e -> Error e)
        |> collectErrors

    let supErrors =
        doc.Suppliers
        |> List.map(fun s ->
            match SupplierId.create s.SupplierId, parseRefState $"Supplier '{s.SupplierId}'" s.LifecycleState with
            | Ok sid, Ok state ->
                Supplier.validate
                    {
                        SupplierIdentifier = sid
                        SupplierName = s.SupplierName
                        LifecycleState = state
                    }
                |> Result.mapError(fun e -> $"Supplier '{s.SupplierId}': {e}")
            | Error e, _ -> Error $"Supplier '{s.SupplierId}': {e}"
            | _, Error e -> Error e)
        |> collectErrors

    let rgErrors =
        doc.ResourceGroups
        |> List.map(fun rg ->
            if not(Set.contains rg.ResourceGroupTypeId vocabSet) then
                Error
                    $"ResourceGroup '{rg.ResourceGroupId}' unknown ResourceGroupTypeId '{rg.ResourceGroupTypeId}' (BR-M-003)."
            elif not(Set.contains rg.CalendarId calSet) then
                Error $"ResourceGroup '{rg.ResourceGroupId}' unknown CalendarId '{rg.CalendarId}' (BR-M-003)."
            else
                match
                    ResourceGroupId.create rg.ResourceGroupId,
                    VocabularyEntryId.create rg.ResourceGroupTypeId,
                    CalendarId.create rg.CalendarId,
                    parseRefState $"ResourceGroup '{rg.ResourceGroupId}'" rg.LifecycleState
                with
                | Ok id, Ok vId, Ok cId, Ok state ->
                    ResourceGroup.validate
                        {
                            ResourceGroupIdentifier = id
                            ResourceGroupName = rg.ResourceGroupName
                            ResourceGroupType = vId
                            Calendar = cId
                            LifecycleState = state
                        }
                    |> Result.mapError(fun e -> $"ResourceGroup '{rg.ResourceGroupId}': {e}")
                | Error e, _, _, _
                | _, Error e, _, _
                | _, _, Error e, _ -> Error $"ResourceGroup '{rg.ResourceGroupId}': {e}"
                | _, _, _, Error e -> Error e)
        |> collectErrors

    let srErrors =
        doc.StandardResources
        |> List.map(fun sr ->
            if not(Set.contains sr.ResourceTypeId vocabSet) then
                Error
                    $"StandardResource '{sr.StandardResourceId}' unknown ResourceTypeId '{sr.ResourceTypeId}' (BR-M-003)."
            elif not(Set.contains sr.CalendarId calSet) then
                Error $"StandardResource '{sr.StandardResourceId}' unknown CalendarId '{sr.CalendarId}' (BR-M-003)."
            else
                match
                    StandardResourceId.create sr.StandardResourceId,
                    VocabularyEntryId.create sr.ResourceTypeId,
                    CalendarId.create sr.CalendarId,
                    validateCapacityRef
                        $"StandardResource '{sr.StandardResourceId}'.ReferenceCapacity"
                        sr.ReferenceCapacity
                        uomSet
                        vocabSet,
                    parseRefState $"StandardResource '{sr.StandardResourceId}'" sr.LifecycleState
                with
                | Ok id, Ok vId, Ok cId, Ok cap, Ok state ->
                    StandardResource.validate
                        {
                            StandardResourceIdentifier = id
                            StandardResourceName = sr.StandardResourceName
                            CapabilityDescription = sr.CapabilityDescription
                            ResourceType = vId
                            ReferenceCapacity = cap
                            Calendar = cId
                            LifecycleState = state
                        }
                    |> Result.mapError(fun e -> $"StandardResource '{sr.StandardResourceId}': {e}")
                | Error e, _, _, _, _
                | _, Error e, _, _, _
                | _, _, Error e, _, _ -> Error $"StandardResource '{sr.StandardResourceId}': {e}"
                | _, _, _, Error e, _
                | _, _, _, _, Error e -> Error e)
        |> collectErrors

    let resErrors =
        doc.Resources
        |> List.map(fun r ->
            if not(Set.contains r.LocationId locSet) then
                Error $"PhysicalResource '{r.ResourceId}' unknown LocationId '{r.LocationId}' (BR-M-003)."
            elif not(Set.contains r.CalendarId calSet) then
                Error $"PhysicalResource '{r.ResourceId}' unknown CalendarId '{r.CalendarId}' (BR-M-003)."
            elif r.ResourceGroupId |> Option.exists(fun g -> not(Set.contains g rgSet)) then
                Error
                    $"PhysicalResource '{r.ResourceId}' unknown ResourceGroupId '{r.ResourceGroupId.Value}' (BR-M-003)."
            elif r.StandardResourceId |> Option.exists(fun s -> not(Set.contains s srSet)) then
                Error
                    $"PhysicalResource '{r.ResourceId}' unknown StandardResourceId '{r.StandardResourceId.Value}' (BR-M-003)."
            else
                match
                    PhysicalResourceId.create r.ResourceId,
                    LocationId.create r.LocationId,
                    CalendarId.create r.CalendarId,
                    validateCapacityRef
                        $"PhysicalResource '{r.ResourceId}'.AssignedCapacity"
                        r.AssignedCapacity
                        uomSet
                        vocabSet,
                    parseRefState $"PhysicalResource '{r.ResourceId}'" r.LifecycleState
                with
                | Ok id, Ok locId, Ok calId, Ok cap, Ok state ->
                    let rgOpt = r.ResourceGroupId |> Option.bind(fun g -> ResourceGroupId.create g |> Result.toOption)

                    let srOpt =
                        r.StandardResourceId |> Option.bind(fun s -> StandardResourceId.create s |> Result.toOption)

                    PhysicalResource.validate
                        {
                            PhysicalResourceIdentifier = id
                            PhysicalResourceName = r.ResourceName
                            Location = locId
                            ResourceGroup = rgOpt
                            StandardResource = srOpt
                            Calendar = calId
                            AssignedCapacity = cap
                            LifecycleState = state
                        }
                    |> Result.mapError(fun e -> $"PhysicalResource '{r.ResourceId}': {e}")
                | Error e, _, _, _, _
                | _, Error e, _, _, _
                | _, _, Error e, _, _ -> Error $"PhysicalResource '{r.ResourceId}': {e}"
                | _, _, _, Error e, _
                | _, _, _, _, Error e -> Error e)
        |> collectErrors

    let laneErrors =
        doc.TransportationLanes
        |> List.map(fun ln ->
            if not(Set.contains ln.Origin locSet) then
                Error $"Lane '{ln.LaneId}' origin '{ln.Origin}' not found in Locations (BR-M-003)."
            elif not(Set.contains ln.Destination locSet) then
                Error $"Lane '{ln.LaneId}' destination '{ln.Destination}' not found in Locations (BR-M-003)."
            else
                match
                    TransportationLaneId.create ln.LaneId,
                    LocationId.create ln.Origin,
                    LocationId.create ln.Destination,
                    parseRefState $"Lane '{ln.LaneId}'" ln.LifecycleState
                with
                | Ok id, Ok orig, Ok dest, Ok state ->
                    TransportationLane.validate
                        {
                            LaneIdentifier = id
                            LaneName = ln.LaneName
                            Origin = orig
                            Destination = dest
                            LifecycleState = state
                        }
                    |> Result.mapError(fun e -> $"Lane '{ln.LaneId}': {e}")
                | Error e, _, _, _
                | _, Error e, _, _
                | _, _, Error e, _ -> Error $"Lane '{ln.LaneId}': {e}"
                | _, _, _, Error e -> Error e)
        |> collectErrors

    let netErrors =
        doc.Networks
        |> List.collect(fun n ->
            [
                for l in n.ParticipatingLocations do
                    if not(Set.contains l locSet) then
                        yield $"Network '{n.NetworkId}' unknown LocationId '{l}' (BR-M-003)."
                for ln in n.TransportationLanes do
                    if not(Set.contains ln laneSet) then
                        yield $"Network '{n.NetworkId}' unknown LaneId '{ln}' (BR-M-003)."
                match NetworkId.create n.NetworkId, parseRefState $"Network '{n.NetworkId}'" n.LifecycleState with
                | Ok nid, Ok state ->
                    let locs = n.ParticipatingLocations |> List.choose(LocationId.create >> Result.toOption)
                    let lanes = n.TransportationLanes |> List.choose(TransportationLaneId.create >> Result.toOption)

                    match
                        Network.validate
                            {
                                NetworkIdentifier = nid
                                NetworkName = n.NetworkName
                                ParticipatingLocations = locs
                                TransportationLanes = lanes
                                LifecycleState = state
                            }
                    with
                    | Ok() -> ()
                    | Error e -> yield $"Network '{n.NetworkId}': {e}"
                | Error e, _ -> yield $"Network '{n.NetworkId}': {e}"
                | _, Error e -> yield e
            ])

    let scopeErrors =
        doc.PlanningScopes
        |> List.map(fun ps ->
            match
                PlanningScopeId.create ps.PlanningScopeId,
                parseRefState $"PlanningScope '{ps.PlanningScopeId}'" ps.LifecycleState
            with
            | Ok id, Ok state ->
                PlanningScope.validate
                    {
                        PlanningScopeIdentifier = id
                        ScopeName = ps.ScopeName
                        BoundaryStatement = ps.BoundaryStatement
                        BoundaryRules = []
                        LifecycleState = state
                    }
                |> Result.mapError(fun e -> $"PlanningScope '{ps.PlanningScopeId}': {e}")
            | Error e, _ -> Error $"PlanningScope '{ps.PlanningScopeId}': {e}"
            | _, Error e -> Error e)
        |> collectErrors

    let bomErrors =
        doc.Boms
        |> List.collect(fun b ->
            [
                if not(Set.contains b.ParentItem itemSet) then
                    yield $"BOM '{b.BomVersionId}' parent item '{b.ParentItem}' not found in Items (BR-M-003)."
                for l in b.Lines do
                    if not(Set.contains l.ComponentItem itemSet) then
                        yield
                            $"BOM '{b.BomVersionId}' line '{l.LineId}' component '{l.ComponentItem}' not found in Items (BR-M-003)."
                yield! findDuplicates $"BomLine in '{b.BomVersionId}'" (b.Lines |> List.map(fun l -> l.LineId))
                let lineModelsRes =
                    b.Lines
                    |> List.fold
                        (fun accRes l ->
                            match accRes with
                            | Error e -> Error e
                            | Ok acc ->
                                match
                                    LineIdentifier.create l.LineId,
                                    ItemId.create l.ComponentItem,
                                    Quantity.create l.QuantityPerParent
                                with
                                | Ok lid, Ok cid, Ok qty ->
                                    Ok(
                                        {
                                            LineIdentifier = lid
                                            SequenceNumber = l.SequenceNumber
                                            ComponentItem = cid
                                            QuantityPerParent = qty
                                        }
                                        :: acc
                                    )
                                | Error e, _, _
                                | _, Error e, _
                                | _, _, Error e -> Error $"BOM '{b.BomVersionId}' line '{l.LineId}': {e}")
                        (Ok [])
                    |> Result.map List.rev

                match
                    BomVersionId.create b.BomVersionId,
                    ItemId.create b.ParentItem,
                    parseBomState $"BOM '{b.BomVersionId}'" b.LifecycleState,
                    lineModelsRes
                with
                | Ok bid, Ok pid, Ok state, Ok lines ->
                    let effTs = b.EffectiveDate |> Option.bind(Timestamp.create >> Result.toOption)
                    let endTs = b.EndDate |> Option.bind(Timestamp.create >> Result.toOption)

                    match
                        BillOfMaterials.validate
                            {
                                BomVersionIdentifier = bid
                                ParentItem = pid
                                VersionNumber = b.VersionNumber
                                EffectiveDate = effTs
                                EndDate = endTs
                                Lines = lines
                                LifecycleState = state
                            }
                    with
                    | Ok() -> ()
                    | Error e -> yield $"BOM '{b.BomVersionId}': {e}"
                | Error e, _, _, _
                | _, Error e, _, _ -> yield $"BOM '{b.BomVersionId}': {e}"
                | _, _, Error e, _
                | _, _, _, Error e -> yield e
            ])

    let sourceErrors =
        doc.SourceReliabilities
        |> Map.toList
        |> List.collect(fun (src, score) ->
            [
                if String.IsNullOrWhiteSpace src then
                    yield "DataSource identifier cannot be empty (BR-M-007)."
                if score < 0m || score > 1m then
                    yield $"DataSource '{src}' reliability {score} must be in [0, 1] (BR-M-007)."
            ])

    let cycleErrors = detectBomCycles doc.Boms

    let allErrors =
        duplicateErrors
        @ uomErrors
        @ tzErrors
        @ vocabErrors
        @ calErrors
        @ ppErrors
        @ itemErrors
        @ locErrors
        @ custErrors
        @ supErrors
        @ rgErrors
        @ srErrors
        @ resErrors
        @ laneErrors
        @ netErrors
        @ scopeErrors
        @ bomErrors
        @ sourceErrors
        @ cycleErrors

    if List.isEmpty allErrors then Ok() else Error allErrors

let bootstrap
    (config: MasterDataConfig)
    (platform: PlatformEnvironment)
    : TaskResult<HostedModule<MasterDataModuleApi>, StartupError> =
    taskResult {
        if String.IsNullOrWhiteSpace config.CatalogDocumentKey then
            return!
                TaskResult.fail(StartupError.InvalidConfiguration("MasterData", "CatalogDocumentKey cannot be empty."))
        else
            let! (rawOpt: string option) =
                platform.ReadOnlyDocs.ReadDocument config.CatalogDocumentKey CancellationToken.None
                |> TaskResult.mapError(fun pf -> StartupError.InfrastructureFailure("MasterData", pf))

            let! (rawJson: string) =
                match rawOpt with
                | Some json -> TaskResult.return' json
                | None ->
                    TaskResult.fail(
                        StartupError.InvalidReferenceData(
                            "MasterData",
                            [
                                $"Required reference document '{config.CatalogDocumentKey}' was not found (BR-M-008)."
                            ]
                        )
                    )

            let! (doc: RawCatalogDocument) =
                match Medhavi.Foundation.Codec.json<RawCatalogDocument>.Decode rawJson with
                | Error decErr ->
                    TaskResult.fail(
                        StartupError.InvalidReferenceData(
                            "MasterData",
                            [ $"Invalid JSON in '{config.CatalogDocumentKey}': {decErr}" ]
                        )
                    )
                | Ok parsed when isNull(box parsed) ->
                    TaskResult.fail(
                        StartupError.InvalidReferenceData(
                            "MasterData",
                            [ $"Document '{config.CatalogDocumentKey}' deserialized to null." ]
                        )
                    )
                | Ok parsed ->
                    match validateCatalog parsed with
                    | Ok() -> TaskResult.return' parsed
                    | Error errs -> TaskResult.fail(StartupError.InvalidReferenceData("MasterData", errs))

            let fingerprint = computeFingerprint doc
            let loadedAt = platform.Clock()

            let! (publishedTs: Timestamp) =
                Timestamp.create loadedAt
                |> Result.mapError(fun e ->
                    StartupError.InvalidReferenceData("MasterData", [ $"Invalid clock timestamp: {e}" ]))
                |> TaskResult.ofResult

            let! (bomSnapshots: MasterDataBomSnapshot list) =
                doc.Boms
                |> List.fold
                    (fun accRes b ->
                        match accRes with
                        | Error e -> Error e
                        | Ok acc ->
                            let effRes =
                                match b.EffectiveDate with
                                | None -> Ok None
                                | Some d -> Timestamp.create d |> Result.map Some |> Result.mapError string

                            let endRes =
                                match b.EndDate with
                                | None -> Ok None
                                | Some d -> Timestamp.create d |> Result.map Some |> Result.mapError string

                            match effRes, endRes with
                            | Ok effOpt, Ok endOpt ->
                                Ok(
                                    ({
                                        BomVersionId = b.BomVersionId
                                        ParentItem = b.ParentItem
                                        VersionNumber = b.VersionNumber
                                        EffectiveDate = effOpt
                                        EndDate = endOpt
                                        Lines =
                                            b.Lines
                                            |> List.map(fun l ->
                                                {
                                                    LineId = l.LineId
                                                    SequenceNumber = l.SequenceNumber
                                                    ComponentItem = l.ComponentItem
                                                    QuantityPerParent = l.QuantityPerParent
                                                })
                                        LifecycleState = b.LifecycleState
                                    }
                                    : MasterDataBomSnapshot)
                                    :: acc
                                )
                            | Error e, _
                            | _, Error e -> Error $"BOM '{b.BomVersionId}': {e}")
                    (Ok [])
                |> Result.map List.rev
                |> Result.mapError(fun e -> StartupError.InvalidReferenceData("MasterData", [ e ]))
                |> TaskResult.ofResult

            let mapCap (c: RawCapacityRef) : MasterDataCapacityRefSnapshot =
                {
                    CapacityMeasureId = c.CapacityMeasureId
                    OutputQuantity = c.OutputQuantity
                    UnitOfMeasureId = c.UnitOfMeasureId
                    TimePeriodMinutes = c.TimePeriodMinutes
                }

            let bomEdgeCount = doc.Boms |> List.sumBy(fun b -> b.Lines.Length)

            let summary: MasterDataCatalogSummaryDto =
                {
                    CatalogVersion = 2
                    ContentFingerprint = fingerprint
                    UnitOfMeasureCount = doc.UnitOfMeasures.Length
                    ItemCount = doc.Items.Length
                    BomEdgeCount = bomEdgeCount
                    LocationCount = doc.Locations.Length
                    CustomerCount = doc.Customers.Length
                    ResourceCount = doc.Resources.Length
                    SupplierCount = doc.Suppliers.Length
                    LaneCount = doc.TransportationLanes.Length
                    NetworkCount = doc.Networks.Length
                    PlanningScopeCount = doc.PlanningScopes.Length
                    DataSourceCount = doc.SourceReliabilities.Count
                    PublishedAt = loadedAt
                }

            let notification: MasterDataCatalogPublishedNotification =
                {
                    CatalogVersion = summary.CatalogVersion
                    ContentFingerprint = fingerprint
                    PublishedAt = publishedTs
                    UnitOfMeasures =
                        doc.UnitOfMeasures
                        |> List.map(fun u ->
                            {
                                UnitId = u.UnitId
                                UnitName = u.UnitName
                                UnitClassification = u.UnitClassification
                                AdoptionState = u.AdoptionState
                            })
                    TimeZones =
                        doc.TimeZones
                        |> List.map(fun tz ->
                            {
                                TimeZoneId = tz.TimeZoneId
                                DisplayName = tz.DisplayName
                                UtcOffset = tz.UtcOffset
                            })
                    VocabularyEntries =
                        doc.VocabularyEntries
                        |> List.map(fun v ->
                            {
                                CategoryId = v.CategoryId
                                EntryId = v.EntryId
                                EntryName = v.EntryName
                                LifecycleState = v.LifecycleState
                            })
                    Calendars =
                        doc.Calendars
                        |> List.map(fun c ->
                            {
                                CalendarId = c.CalendarId
                                CalendarName = c.CalendarName
                                TimeZoneId = c.TimeZoneId
                                CalendarDefinitionReference = c.CalendarDefinitionReference
                                VersionNumber = c.VersionNumber
                                AdoptionState = c.AdoptionState
                            })
                    PlanningPeriods =
                        doc.PlanningPeriods
                        |> List.map(fun p ->
                            {
                                PlanningPeriodId = p.PlanningPeriodId
                                DisplayName = p.DisplayName
                                AdoptionState = p.AdoptionState
                            })
                    Items =
                        doc.Items
                        |> List.map(fun i ->
                            {
                                ItemId = i.ItemId
                                ItemName = i.ItemName
                                UnitOfMeasureId = i.UnitOfMeasureId
                                LifecycleState = i.LifecycleState
                                StandardCogs = i.StandardCogs
                                ListPrice = i.ListPrice
                                ShelfLifeDays = i.ShelfLifeDays
                            })
                    Locations =
                        doc.Locations
                        |> List.map(fun l ->
                            {
                                LocationId = l.LocationId
                                LocationName = l.LocationName
                                LocationType = l.LocationType
                                TimeZoneId = l.TimeZoneId
                                LifecycleState = l.LifecycleState
                            })
                    Customers =
                        doc.Customers
                        |> List.map(fun c ->
                            {
                                CustomerId = c.CustomerId
                                CustomerName = c.CustomerName
                                CustomerClass = c.CustomerClass
                                LifecycleState = c.LifecycleState
                            })
                    Suppliers =
                        doc.Suppliers
                        |> List.map(fun s ->
                            {
                                SupplierId = s.SupplierId
                                SupplierName = s.SupplierName
                                LifecycleState = s.LifecycleState
                            })
                    ResourceGroups =
                        doc.ResourceGroups
                        |> List.map(fun rg ->
                            {
                                ResourceGroupId = rg.ResourceGroupId
                                ResourceGroupName = rg.ResourceGroupName
                                ResourceGroupTypeId = rg.ResourceGroupTypeId
                                CalendarId = rg.CalendarId
                                LifecycleState = rg.LifecycleState
                            })
                    StandardResources =
                        doc.StandardResources
                        |> List.map(fun sr ->
                            {
                                StandardResourceId = sr.StandardResourceId
                                StandardResourceName = sr.StandardResourceName
                                CapabilityDescription = sr.CapabilityDescription
                                ResourceTypeId = sr.ResourceTypeId
                                ReferenceCapacity = mapCap sr.ReferenceCapacity
                                CalendarId = sr.CalendarId
                                LifecycleState = sr.LifecycleState
                            })
                    Resources =
                        doc.Resources
                        |> List.map(fun r ->
                            {
                                ResourceId = r.ResourceId
                                ResourceName = r.ResourceName
                                LocationId = r.LocationId
                                ResourceGroupId = r.ResourceGroupId
                                StandardResourceId = r.StandardResourceId
                                CalendarId = r.CalendarId
                                AssignedCapacity = mapCap r.AssignedCapacity
                                LifecycleState = r.LifecycleState
                            })
                    Lanes =
                        doc.TransportationLanes
                        |> List.map(fun ln ->
                            {
                                LaneId = ln.LaneId
                                LaneName = ln.LaneName
                                Origin = ln.Origin
                                Destination = ln.Destination
                                LifecycleState = ln.LifecycleState
                            })
                    Networks =
                        doc.Networks
                        |> List.map(fun n ->
                            {
                                NetworkId = n.NetworkId
                                NetworkName = n.NetworkName
                                ParticipatingLocations = n.ParticipatingLocations
                                TransportationLanes = n.TransportationLanes
                                LifecycleState = n.LifecycleState
                            })
                    PlanningScopes =
                        doc.PlanningScopes
                        |> List.map(fun ps ->
                            {
                                PlanningScopeId = ps.PlanningScopeId
                                ScopeName = ps.ScopeName
                                BoundaryStatement = ps.BoundaryStatement
                                LifecycleState = ps.LifecycleState
                            })
                    Boms = bomSnapshots
                    SourceReliabilities = doc.SourceReliabilities
                }

            let itemsDto: MasterDataItemRefDto list =
                doc.Items
                |> List.map(fun i ->
                    {
                        ItemId = i.ItemId
                        ItemName = i.ItemName
                        UnitOfMeasureId = i.UnitOfMeasureId
                        LifecycleState = i.LifecycleState
                        StandardCogs = i.StandardCogs
                        ListPrice = i.ListPrice
                        ShelfLifeDays = i.ShelfLifeDays
                    })

            let bomsDto: MasterDataBomEdgeDto list =
                doc.Boms
                |> List.collect(fun b ->
                    b.Lines
                    |> List.map(fun l ->
                        {
                            BomVersionId = b.BomVersionId
                            LineId = l.LineId
                            ParentItem = b.ParentItem
                            ComponentItem = l.ComponentItem
                            QuantityPerParent = l.QuantityPerParent
                        }))

            let lanesDto: MasterDataLaneRefDto list =
                doc.TransportationLanes
                |> List.map(fun ln ->
                    {
                        LaneId = ln.LaneId
                        LaneName = ln.LaneName
                        Origin = ln.Origin
                        Destination = ln.Destination
                        LifecycleState = ln.LifecycleState
                    })

            let api: MasterDataModuleApi =
                {
                    GetSummary = fun () -> Task.FromResult summary
                    GetItems = fun () -> Task.FromResult itemsDto
                    GetBomEdges = fun () -> Task.FromResult bomsDto
                    GetLanes = fun () -> Task.FromResult lanesDto
                    GetSourceReliability =
                        fun source ->
                            match Lookups.trySourceReliability doc.SourceReliabilities source with
                            | Ok score -> Task.FromResult(Ok score)
                            | Error _ -> Task.FromResult(Error(ApiError.notFound "DataSource" source))
                }

            let start (ct: CancellationToken) : TaskResult<unit, StartupError> =
                task {
                    match Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>.Encode notification with
                    | Error encErr ->
                        return
                            Error(
                                StartupError.InfrastructureFailure(
                                    "MasterData",
                                    Medhavi.Foundation.Failure.ApplicationError.Infrastructure(
                                        Medhavi.Foundation.Failure.InfrastructureError.Serialization
                                            $"BN-M-001: {encErr}"
                                    )
                                )
                            )
                    | Ok json ->
                        let env =
                            Envelope.Create(
                                eventType = MasterDataNotificationContracts.catalogPublished.NotificationId,
                                domainCode = "M",
                                aggregateType = "MasterDataCatalogSnapshot",
                                aggregateId = $"catalog-v{summary.CatalogVersion}",
                                occurrenceNumber = int64 summary.CatalogVersion,
                                capabilityId = MasterDataNotificationContracts.catalogPublished.OwnerCapabilityId,
                                dataJson = json
                            )

                        match!
                            platform.EventTransport.Publish
                                "category-MasterDataCatalogSnapshot"
                                [ env ]
                                ExpectedRevision.Any
                                ct
                        with
                        | Ok _ -> return Ok()
                        | Error pf ->
                            return
                                Error(
                                    StartupError.InfrastructureFailure(
                                        "MasterData",
                                        Medhavi.Foundation.Failure.ApplicationError.Infrastructure pf
                                    )
                                )
                }

            let health () : Task<ComponentHealth> =
                Task.FromResult(
                    {
                        ComponentName = "MasterData"
                        Status = Healthy
                        LastChecked = platform.Clock()
                        ResponseTime = None
                        Details =
                            Map
                                [
                                    "CatalogVersion", box summary.CatalogVersion
                                    "Fingerprint", box summary.ContentFingerprint
                                ]
                    }
                )

            let stop (_ct: CancellationToken) : Task<unit> = task { return () }

            return
                {
                    Name = "MasterData"
                    Api = api
                    Start = start
                    Health = health
                    Stop = stop
                }
    }
