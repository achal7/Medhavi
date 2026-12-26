/// Opaque Bounded-Context Hosting Boundary for Medhavi.MasterData (Domain Code M, O2 ratified).
/// Loads ReferenceCatalog.json directly into Medhavi.Contracts.SemanticModel.MasterDataCatalog via
/// PlatformDeps.ReadOnlyDocs, validates ALL Tier 1 (SE-C-031..037) and Tier 2 (SE-C-001..010, SE-C-018)
/// records through Medhavi.SemanticModel.*.validate (BR-M-001..008, BA-M-001 SHA-256 fingerprint,
/// BA-M-002 BOM acyclicity), publishes BN-M-001 v3 (MasterDataCatalogPublishedNotification) on Start,
/// and exposes read-only MasterDataModuleApi.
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
        Error $"{label}: State cannot be null."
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
let private detectBomCycles (boms: Medhavi.Contracts.SemanticModel.BillOfMaterials list) : string list =
    let adj =
        boms
        |> List.filter(fun b -> b.State = "Active")
        |> List.groupBy(fun b -> b.ParentItemId)
        |> List.map(fun (p, bs) -> p, bs |> List.collect(fun b -> b.Lines |> List.map(fun l -> l.ComponentItemId)))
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
let private computeFingerprint (doc: Medhavi.Contracts.SemanticModel.MasterDataCatalog) : string =
    let sb = StringBuilder()

    for u in doc.UnitOfMeasures |> List.sortBy(fun x -> x.Id) do
        sb.Append($"U:{u.Id}|{u.Name}|{u.UnitClassification}|{u.State}\n") |> ignore

    for tz in doc.TimeZones |> List.sortBy(fun x -> x.Id) do
        sb.Append($"Z:{tz.Id}|{tz.DisplayName}|{tz.UtcOffset}\n") |> ignore

    for v in doc.VocabularyEntries |> List.sortBy(fun x -> x.CategoryId, x.Id) do
        sb.Append($"V:{v.CategoryId}|{v.Id}|{v.Name}|{v.State}\n") |> ignore

    for cal in doc.Calendars |> List.sortBy(fun x -> x.Id) do
        sb.Append($"K:{cal.Id}|{cal.TimeZoneId}|{cal.CalendarDefinitionReference}|{cal.VersionNumber}|{cal.State}\n")
        |> ignore

    for pp in doc.PlanningPeriods |> List.sortBy(fun x -> x.Id) do
        sb.Append($"PP:{pp.Id}|{pp.Name}|{pp.State}\n") |> ignore

    for i in doc.Items |> List.sortBy(fun x -> x.Id) do
        let roles = i.ItemRoles |> List.sort |> String.concat ","

        sb.Append(
            $"I:{i.Id}|{i.Name}|{i.UnitOfMeasureId}|{i.State}|{i.StandardCogs}|{i.ListPrice}|{i.ShelfLifeDays}|{i.EnterpriseBusinessIdentifier}|{i.ItemType}|{roles}\n"
        )
        |> ignore

    for l in doc.Locations |> List.sortBy(fun x -> x.Id) do
        sb.Append($"L:{l.Id}|{l.Name}|{l.LocationType}|{l.TimeZoneId}|{l.State}\n") |> ignore

    for c in doc.Customers |> List.sortBy(fun x -> x.Id) do
        sb.Append($"C:{c.Id}|{c.Name}|{c.CustomerClass}|{c.State}\n") |> ignore

    for s in doc.Suppliers |> List.sortBy(fun x -> x.Id) do
        sb.Append($"S:{s.Id}|{s.Name}|{s.State}\n") |> ignore

    for rg in doc.ResourceGroups |> List.sortBy(fun x -> x.Id) do
        sb.Append($"RG:{rg.Id}|{rg.ResourceGroupTypeId}|{rg.CalendarId}|{rg.State}\n") |> ignore

    for sr in doc.StandardResources |> List.sortBy(fun x -> x.Id) do
        let cap = sr.ReferenceCapacity

        sb.Append(
            $"SR:{sr.Id}|{sr.ResourceTypeId}|{sr.CalendarId}|{cap.CapacityMeasureId}|{cap.OutputQuantity}|{cap.UnitOfMeasureId}|{cap.TimePeriodMinutes}|{sr.State}\n"
        )
        |> ignore

    for r in doc.Resources |> List.sortBy(fun x -> x.Id) do
        let cap = r.AssignedCapacity

        sb.Append(
            $"R:{r.Id}|{r.LocationId}|{r.ResourceGroupId}|{r.StandardResourceId}|{r.CalendarId}|{cap.CapacityMeasureId}|{cap.OutputQuantity}|{cap.UnitOfMeasureId}|{cap.TimePeriodMinutes}|{r.State}\n"
        )
        |> ignore

    for ln in doc.TransportationLanes |> List.sortBy(fun x -> x.Id) do
        sb.Append($"T:{ln.Id}|{ln.Name}|{ln.OriginLocationId}>{ln.DestinationLocationId}|{ln.State}\n") |> ignore

    for n in doc.Networks |> List.sortBy(fun x -> x.Id) do
        let locs = n.ParticipatingLocationIds |> List.sort |> String.concat ","
        let lanes = n.TransportationLaneIds |> List.sort |> String.concat ","
        sb.Append($"N:{n.Id}|{n.Name}|{locs}|{lanes}|{n.State}\n") |> ignore

    for ps in doc.PlanningScopes |> List.sortBy(fun x -> x.Id) do
        sb.Append($"P:{ps.Id}|{ps.Name}|{ps.State}\n") |> ignore

    for b in doc.Boms |> List.sortBy(fun x -> x.Id) do
        sb.Append($"B:{b.Id}|{b.ParentItemId}|v{b.VersionNumber}|{b.EffectiveDate}|{b.EndDate}|{b.State}\n") |> ignore

        for ln in b.Lines |> List.sortBy(fun x -> x.LineId) do
            sb.Append($"BL:{b.Id}|{ln.LineId}|{ln.SequenceNumber}|{ln.ComponentItemId}|{ln.QuantityPerParent}\n")
            |> ignore

    for (srcKey, score) in doc.SourceReliabilities |> Map.toList |> List.sortBy fst do
        sb.Append($"D:{srcKey}|{score}\n") |> ignore

    use sha = SHA256.Create()
    let bytes = Encoding.UTF8.GetBytes(sb.ToString())
    sha.ComputeHash bytes |> Convert.ToHexString

let private validateCapacityRef
    (label: string)
    (cap: Medhavi.Contracts.SemanticModel.Capacity)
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

let private parseOptionalTimestamp (label: string) (opt: DateTimeOffset option) : Result<Timestamp option, string> =
    match opt with
    | None -> Ok None
    | Some dto -> Timestamp.create dto |> Result.map Some |> Result.mapError(fun e -> $"{label}: {e}")

let private validateCatalog (doc: Medhavi.Contracts.SemanticModel.MasterDataCatalog) : Result<unit, string list> =
    let uomIds = doc.UnitOfMeasures |> List.map(fun x -> x.Id)
    let uomSet = Set.ofList uomIds
    let tzIds = doc.TimeZones |> List.map(fun x -> x.Id)
    let tzSet = Set.ofList tzIds
    let vocabIds = doc.VocabularyEntries |> List.map(fun x -> x.Id)
    let vocabSet = Set.ofList vocabIds
    let calIds = doc.Calendars |> List.map(fun x -> x.Id)
    let calSet = Set.ofList calIds
    let ppIds = doc.PlanningPeriods |> List.map(fun x -> x.Id)
    let itemIds = doc.Items |> List.map(fun x -> x.Id)
    let itemSet = Set.ofList itemIds
    let locIds = doc.Locations |> List.map(fun x -> x.Id)
    let locSet = Set.ofList locIds
    let custIds = doc.Customers |> List.map(fun x -> x.Id)
    let supIds = doc.Suppliers |> List.map(fun x -> x.Id)
    let rgIds = doc.ResourceGroups |> List.map(fun x -> x.Id)
    let rgSet = Set.ofList rgIds
    let srIds = doc.StandardResources |> List.map(fun x -> x.Id)
    let srSet = Set.ofList srIds
    let resIds = doc.Resources |> List.map(fun x -> x.Id)
    let laneIds = doc.TransportationLanes |> List.map(fun x -> x.Id)
    let laneSet = Set.ofList laneIds
    let netIds = doc.Networks |> List.map(fun x -> x.Id)
    let scopeIds = doc.PlanningScopes |> List.map(fun x -> x.Id)
    let bomIds = doc.Boms |> List.map(fun x -> x.Id)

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
            match UnitOfMeasureId.create u.Id, parseAdoptionState $"UoM '{u.Id}'" u.State with
            | Ok uid, Ok state ->
                UnitOfMeasure.validate
                    {
                        UnitIdentifier = uid
                        UnitName = u.Name
                        UnitClassification = u.UnitClassification
                        AdoptionState = state
                    }
                |> Result.mapError(fun e -> $"UoM '{u.Id}': {e}")
            | Error e, _ -> Error $"UoM '{u.Id}': {e}"
            | _, Error e -> Error e)
        |> collectErrors

    let tzErrors =
        doc.TimeZones
        |> List.map(fun t ->
            match TimeZoneId.create t.Id, parseUtcOffset $"TimeZone '{t.Id}'" t.UtcOffset with
            | Ok tid, Ok off ->
                TimeZone.validate
                    {
                        TimeZoneIdentifier = tid
                        DisplayName = t.DisplayName
                        UtcOffset = off
                    }
                |> Result.mapError(fun e -> $"TimeZone '{t.Id}': {e}")
            | Error e, _ -> Error $"TimeZone '{t.Id}': {e}"
            | _, Error e -> Error e)
        |> collectErrors

    let vocabErrors =
        doc.VocabularyEntries
        |> List.map(fun v ->
            match
                VocabularyEntryId.create v.CategoryId,
                VocabularyEntryId.create v.Id,
                parseCatalogState $"Vocabulary '{v.Id}'" v.State
            with
            | Ok catId, Ok entryId, Ok state ->
                VocabularyEntry.validate
                    {
                        VocabularyCategoryIdentifier = catId
                        EntryIdentifier = entryId
                        EntryName = v.Name
                        LifecycleState = state
                    }
                |> Result.mapError(fun e -> $"Vocabulary '{v.Id}': {e}")
            | Error e, _, _
            | _, Error e, _ -> Error $"Vocabulary '{v.Id}': {e}"
            | _, _, Error e -> Error e)
        |> collectErrors

    let calErrors =
        doc.Calendars
        |> List.map(fun c ->
            if not(Set.contains c.TimeZoneId tzSet) then
                Error $"Calendar '{c.Id}' references unknown TimeZoneId '{c.TimeZoneId}' (BR-M-003)."
            else
                match
                    CalendarId.create c.Id,
                    TimeZoneId.create c.TimeZoneId,
                    parseCalendarState $"Calendar '{c.Id}'" c.State
                with
                | Ok cid, Ok tid, Ok state ->
                    Calendar.validate
                        {
                            CalendarIdentifier = cid
                            CalendarName = c.Name
                            TimeZone = tid
                            CalendarDefinitionReference = c.CalendarDefinitionReference
                            VersionNumber = c.VersionNumber
                            AdoptionState = state
                        }
                    |> Result.mapError(fun e -> $"Calendar '{c.Id}': {e}")
                | Error e, _, _
                | _, Error e, _ -> Error $"Calendar '{c.Id}': {e}"
                | _, _, Error e -> Error e)
        |> collectErrors

    let ppErrors =
        doc.PlanningPeriods
        |> List.map(fun p ->
            match PlanningPeriodId.create p.Id, parseAdoptionState $"PlanningPeriod '{p.Id}'" p.State with
            | Ok pid, Ok state ->
                PlanningPeriod.validate
                    {
                        PlanningPeriodIdentifier = pid
                        DisplayName = p.Name
                        AdoptionState = state
                    }
                |> Result.mapError(fun e -> $"PlanningPeriod '{p.Id}': {e}")
            | Error e, _ -> Error $"PlanningPeriod '{p.Id}': {e}"
            | _, Error e -> Error e)
        |> collectErrors

    let itemErrors =
        doc.Items
        |> List.collect(fun i ->
            [
                if i.StandardCogs < 0m then
                    yield $"Item '{i.Id}' StandardCogs cannot be negative."
                if i.ListPrice < 0m then
                    yield $"Item '{i.Id}' ListPrice cannot be negative."
                if i.ShelfLifeDays < 0 then
                    yield $"Item '{i.Id}' ShelfLifeDays cannot be negative."
                if not(Set.contains i.UnitOfMeasureId uomSet) then
                    yield $"Item '{i.Id}' references unknown UnitOfMeasureId '{i.UnitOfMeasureId}' (BR-M-003)."
                match i.ItemType with
                | Some rawType when not(Set.contains rawType vocabSet) ->
                    yield $"Item '{i.Id}' references unknown ItemType '{rawType}' in VocabularyEntries (BR-M-003)."
                | _ -> ()
                for role in i.ItemRoles do
                    if not(Set.contains role vocabSet) then
                        yield $"Item '{i.Id}' references unknown ItemRole '{role}' in VocabularyEntries (BR-M-003)."
                let itemTypeRes =
                    match i.ItemType with
                    | None -> Ok None
                    | Some rawType ->
                        VocabularyEntryId.create rawType
                        |> Result.map Some
                        |> Result.mapError(fun e -> $"Item '{i.Id}'.ItemType: {e}")
                let itemRolesRes =
                    i.ItemRoles
                    |> List.fold
                        (fun accRes rawRole ->
                            match accRes with
                            | Error e -> Error e
                            | Ok acc ->
                                VocabularyEntryId.create rawRole
                                |> Result.map(fun r -> r :: acc)
                                |> Result.mapError(fun e -> $"Item '{i.Id}'.ItemRoles: {e}"))
                        (Ok [])
                    |> Result.map List.rev
                match
                    ItemId.create i.Id,
                    UnitOfMeasureId.create i.UnitOfMeasureId,
                    itemTypeRes,
                    itemRolesRes,
                    parseRefState $"Item '{i.Id}'" i.State
                with
                | Ok iid, Ok uomId, Ok itemTypeOpt, Ok itemRoles, Ok state ->
                    match
                        Item.validate
                            {
                                ItemIdentifier = iid
                                EnterpriseBusinessIdentifier = i.EnterpriseBusinessIdentifier
                                ItemName = i.Name
                                ItemType = itemTypeOpt
                                ItemRoles = itemRoles
                                UnitOfMeasure = uomId
                                LifecycleState = state
                            }
                    with
                    | Ok() -> ()
                    | Error e -> yield $"Item '{i.Id}': {e}"
                | Error e, _, _, _, _
                | _, Error e, _, _, _ -> yield $"Item '{i.Id}': {e}"
                | _, _, Error e, _, _
                | _, _, _, Error e, _
                | _, _, _, _, Error e -> yield e
            ])

    let locErrors =
        doc.Locations
        |> List.map(fun l ->
            if not(Set.contains l.TimeZoneId tzSet) then
                Error $"Location '{l.Id}' references unknown TimeZoneId '{l.TimeZoneId}' (BR-M-003)."
            else
                match
                    LocationId.create l.Id,
                    TimeZoneId.create l.TimeZoneId,
                    parseLocationType $"Location '{l.Id}'" l.LocationType,
                    parseLocationState $"Location '{l.Id}'" l.State
                with
                | Ok lid, Ok tid, Ok ltype, Ok state ->
                    Location.validate
                        {
                            LocationIdentifier = lid
                            LocationName = l.Name
                            LocationType = ltype
                            TimeZone = tid
                            LifecycleState = state
                        }
                    |> Result.mapError(fun e -> $"Location '{l.Id}': {e}")
                | Error e, _, _, _
                | _, Error e, _, _ -> Error $"Location '{l.Id}': {e}"
                | _, _, Error e, _
                | _, _, _, Error e -> Error e)
        |> collectErrors

    let custErrors =
        doc.Customers
        |> List.map(fun c ->
            match
                CustomerId.create c.Id,
                parseCustomerClass $"Customer '{c.Id}'" c.CustomerClass,
                parseRefState $"Customer '{c.Id}'" c.State
            with
            | Ok cid, Ok cls, Ok state ->
                Customer.validate
                    {
                        Id = cid
                        Name = c.Name
                        CustomerClass = cls
                        State = state
                    }
                |> Result.mapError(fun e -> $"Customer '{c.Id}': {e}")
            | Error e, _, _ -> Error $"Customer '{c.Id}': {e}"
            | _, Error e, _
            | _, _, Error e -> Error e)
        |> collectErrors

    let supErrors =
        doc.Suppliers
        |> List.map(fun s ->
            match SupplierId.create s.Id, parseRefState $"Supplier '{s.Id}'" s.State with
            | Ok sid, Ok state ->
                Supplier.validate
                    {
                        SupplierIdentifier = sid
                        SupplierName = s.Name
                        LifecycleState = state
                    }
                |> Result.mapError(fun e -> $"Supplier '{s.Id}': {e}")
            | Error e, _ -> Error $"Supplier '{s.Id}': {e}"
            | _, Error e -> Error e)
        |> collectErrors

    let rgErrors =
        doc.ResourceGroups
        |> List.map(fun rg ->
            if not(Set.contains rg.ResourceGroupTypeId vocabSet) then
                Error $"ResourceGroup '{rg.Id}' unknown ResourceGroupTypeId '{rg.ResourceGroupTypeId}' (BR-M-003)."
            elif not(Set.contains rg.CalendarId calSet) then
                Error $"ResourceGroup '{rg.Id}' unknown CalendarId '{rg.CalendarId}' (BR-M-003)."
            else
                match
                    ResourceGroupId.create rg.Id,
                    VocabularyEntryId.create rg.ResourceGroupTypeId,
                    CalendarId.create rg.CalendarId,
                    parseRefState $"ResourceGroup '{rg.Id}'" rg.State
                with
                | Ok id, Ok vId, Ok cId, Ok state ->
                    ResourceGroup.validate
                        {
                            ResourceGroupIdentifier = id
                            ResourceGroupName = rg.Name
                            ResourceGroupType = vId
                            Calendar = cId
                            LifecycleState = state
                        }
                    |> Result.mapError(fun e -> $"ResourceGroup '{rg.Id}': {e}")
                | Error e, _, _, _
                | _, Error e, _, _
                | _, _, Error e, _ -> Error $"ResourceGroup '{rg.Id}': {e}"
                | _, _, _, Error e -> Error e)
        |> collectErrors

    let srErrors =
        doc.StandardResources
        |> List.map(fun sr ->
            if not(Set.contains sr.ResourceTypeId vocabSet) then
                Error $"StandardResource '{sr.Id}' unknown ResourceTypeId '{sr.ResourceTypeId}' (BR-M-003)."
            elif not(Set.contains sr.CalendarId calSet) then
                Error $"StandardResource '{sr.Id}' unknown CalendarId '{sr.CalendarId}' (BR-M-003)."
            else
                match
                    StandardResourceId.create sr.Id,
                    VocabularyEntryId.create sr.ResourceTypeId,
                    CalendarId.create sr.CalendarId,
                    validateCapacityRef $"StandardResource '{sr.Id}'.ReferenceCapacity" sr.ReferenceCapacity uomSet vocabSet,
                    parseRefState $"StandardResource '{sr.Id}'" sr.State
                with
                | Ok id, Ok vId, Ok cId, Ok cap, Ok state ->
                    StandardResource.validate
                        {
                            StandardResourceIdentifier = id
                            StandardResourceName = sr.Name
                            CapabilityDescription = sr.CapabilityDescription
                            ResourceType = vId
                            ReferenceCapacity = cap
                            Calendar = cId
                            LifecycleState = state
                        }
                    |> Result.mapError(fun e -> $"StandardResource '{sr.Id}': {e}")
                | Error e, _, _, _, _
                | _, Error e, _, _, _
                | _, _, Error e, _, _ -> Error $"StandardResource '{sr.Id}': {e}"
                | _, _, _, Error e, _
                | _, _, _, _, Error e -> Error e)
        |> collectErrors

    let resErrors =
        doc.Resources
        |> List.map(fun r ->
            if not(Set.contains r.LocationId locSet) then
                Error $"PhysicalResource '{r.Id}' unknown LocationId '{r.LocationId}' (BR-M-003)."
            elif not(Set.contains r.CalendarId calSet) then
                Error $"PhysicalResource '{r.Id}' unknown CalendarId '{r.CalendarId}' (BR-M-003)."
            elif r.ResourceGroupId |> Option.exists(fun g -> not(Set.contains g rgSet)) then
                Error $"PhysicalResource '{r.Id}' unknown ResourceGroupId '{r.ResourceGroupId.Value}' (BR-M-003)."
            elif r.StandardResourceId |> Option.exists(fun s -> not(Set.contains s srSet)) then
                Error $"PhysicalResource '{r.Id}' unknown StandardResourceId '{r.StandardResourceId.Value}' (BR-M-003)."
            else
                let rgOptRes =
                    match r.ResourceGroupId with
                    | None -> Ok None
                    | Some g -> ResourceGroupId.create g |> Result.map Some |> Result.mapError string

                let srOptRes =
                    match r.StandardResourceId with
                    | None -> Ok None
                    | Some s -> StandardResourceId.create s |> Result.map Some |> Result.mapError string

                match
                    PhysicalResourceId.create r.Id,
                    LocationId.create r.LocationId,
                    CalendarId.create r.CalendarId,
                    rgOptRes,
                    srOptRes,
                    validateCapacityRef $"PhysicalResource '{r.Id}'.AssignedCapacity" r.AssignedCapacity uomSet vocabSet,
                    parseRefState $"PhysicalResource '{r.Id}'" r.State
                with
                | Ok id, Ok locId, Ok calId, Ok rgOpt, Ok srOpt, Ok cap, Ok state ->
                    PhysicalResource.validate
                        {
                            PhysicalResourceIdentifier = id
                            PhysicalResourceName = r.Name
                            Location = locId
                            ResourceGroup = rgOpt
                            StandardResource = srOpt
                            Calendar = calId
                            AssignedCapacity = cap
                            LifecycleState = state
                        }
                    |> Result.mapError(fun e -> $"PhysicalResource '{r.Id}': {e}")
                | Error e, _, _, _, _, _, _
                | _, Error e, _, _, _, _, _
                | _, _, Error e, _, _, _, _ -> Error $"PhysicalResource '{r.Id}': {e}"
                | _, _, _, Error e, _, _, _
                | _, _, _, _, Error e, _, _ -> Error $"PhysicalResource '{r.Id}': {e}"
                | _, _, _, _, _, Error e, _
                | _, _, _, _, _, _, Error e -> Error e)
        |> collectErrors

    let laneErrors =
        doc.TransportationLanes
        |> List.map(fun ln ->
            if not(Set.contains ln.OriginLocationId locSet) then
                Error $"Lane '{ln.Id}' origin '{ln.OriginLocationId}' not found in Locations (BR-M-003)."
            elif not(Set.contains ln.DestinationLocationId locSet) then
                Error $"Lane '{ln.Id}' destination '{ln.DestinationLocationId}' not found in Locations (BR-M-003)."
            else
                match
                    TransportationLaneId.create ln.Id,
                    LocationId.create ln.OriginLocationId,
                    LocationId.create ln.DestinationLocationId,
                    parseRefState $"Lane '{ln.Id}'" ln.State
                with
                | Ok id, Ok orig, Ok dest, Ok state ->
                    TransportationLane.validate
                        {
                            LaneIdentifier = id
                            LaneName = ln.Name
                            Origin = orig
                            Destination = dest
                            LifecycleState = state
                        }
                    |> Result.mapError(fun e -> $"Lane '{ln.Id}': {e}")
                | Error e, _, _, _
                | _, Error e, _, _
                | _, _, Error e, _ -> Error $"Lane '{ln.Id}': {e}"
                | _, _, _, Error e -> Error e)
        |> collectErrors

    let netErrors =
        doc.Networks
        |> List.collect(fun n ->
            [
                for l in n.ParticipatingLocationIds do
                    if not(Set.contains l locSet) then
                        yield $"Network '{n.Id}' unknown LocationId '{l}' (BR-M-003)."
                for ln in n.TransportationLaneIds do
                    if not(Set.contains ln laneSet) then
                        yield $"Network '{n.Id}' unknown LaneId '{ln}' (BR-M-003)."
                let locsRes =
                    n.ParticipatingLocationIds
                    |> List.fold
                        (fun accRes l ->
                            match accRes with
                            | Error e -> Error e
                            | Ok acc -> LocationId.create l |> Result.map(fun id -> id :: acc) |> Result.mapError string)
                        (Ok [])
                    |> Result.map List.rev

                let lanesRes =
                    n.TransportationLaneIds
                    |> List.fold
                        (fun accRes ln ->
                            match accRes with
                            | Error e -> Error e
                            | Ok acc ->
                                TransportationLaneId.create ln
                                |> Result.map(fun id -> id :: acc)
                                |> Result.mapError string)
                        (Ok [])
                    |> Result.map List.rev

                match NetworkId.create n.Id, locsRes, lanesRes, parseRefState $"Network '{n.Id}'" n.State with
                | Ok nid, Ok locs, Ok lanes, Ok state ->
                    match
                        Network.validate
                            {
                                NetworkIdentifier = nid
                                NetworkName = n.Name
                                ParticipatingLocations = locs
                                TransportationLanes = lanes
                                LifecycleState = state
                            }
                    with
                    | Ok() -> ()
                    | Error e -> yield $"Network '{n.Id}': {e}"
                | Error e, _, _, _ -> yield $"Network '{n.Id}': {e}"
                | _, Error e, _, _
                | _, _, Error e, _ -> yield $"Network '{n.Id}': {e}"
                | _, _, _, Error e -> yield e
            ])

    let scopeErrors =
        doc.PlanningScopes
        |> List.map(fun ps ->
            match PlanningScopeId.create ps.Id, parseRefState $"PlanningScope '{ps.Id}'" ps.State with
            | Ok id, Ok state ->
                PlanningScope.validate
                    {
                        PlanningScopeIdentifier = id
                        ScopeName = ps.Name
                        BoundaryStatement = ps.BoundaryStatement
                        BoundaryRules = []
                        LifecycleState = state
                    }
                |> Result.mapError(fun e -> $"PlanningScope '{ps.Id}': {e}")
            | Error e, _ -> Error $"PlanningScope '{ps.Id}': {e}"
            | _, Error e -> Error e)
        |> collectErrors

    let bomErrors =
        doc.Boms
        |> List.collect(fun b ->
            [
                if not(Set.contains b.ParentItemId itemSet) then
                    yield $"BOM '{b.Id}' parent item '{b.ParentItemId}' not found in Items (BR-M-003)."
                for l in b.Lines do
                    if not(Set.contains l.ComponentItemId itemSet) then
                        yield $"BOM '{b.Id}' line '{l.LineId}' component '{l.ComponentItemId}' not found in Items (BR-M-003)."
                yield! findDuplicates $"BomLine in '{b.Id}'" (b.Lines |> List.map(fun l -> l.LineId))
                let lineModelsRes =
                    b.Lines
                    |> List.fold
                        (fun accRes l ->
                            match accRes with
                            | Error e -> Error e
                            | Ok acc ->
                                match
                                    LineIdentifier.create l.LineId,
                                    ItemId.create l.ComponentItemId,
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
                                | _, _, Error e -> Error $"BOM '{b.Id}' line '{l.LineId}': {e}")
                        (Ok [])
                    |> Result.map List.rev

                match
                    BomVersionId.create b.Id,
                    ItemId.create b.ParentItemId,
                    parseBomState $"BOM '{b.Id}'" b.State,
                    parseOptionalTimestamp $"BOM '{b.Id}'.EffectiveDate" b.EffectiveDate,
                    parseOptionalTimestamp $"BOM '{b.Id}'.EndDate" b.EndDate,
                    lineModelsRes
                with
                | Ok bid, Ok pid, Ok state, Ok effTs, Ok endTs, Ok lines ->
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
                    | Error e -> yield $"BOM '{b.Id}': {e}"
                | Error e, _, _, _, _, _
                | _, Error e, _, _, _, _ -> yield $"BOM '{b.Id}': {e}"
                | _, _, Error e, _, _, _
                | _, _, _, Error e, _, _
                | _, _, _, _, Error e, _
                | _, _, _, _, _, Error e -> yield e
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

            let! (doc: Medhavi.Contracts.SemanticModel.MasterDataCatalog) =
                match Medhavi.Foundation.Codec.json<Medhavi.Contracts.SemanticModel.MasterDataCatalog>.Decode rawJson with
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

            let bomEdgeCount = doc.Boms |> List.sumBy(fun b -> b.Lines.Length)

            let summary: MasterDataCatalogSummaryDto =
                {
                    CatalogVersion = MasterDataNotificationContracts.catalogPublished.SchemaVersion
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
                    Catalog = doc
                }

            let bomsDto: MasterDataBomEdgeDto list =
                doc.Boms
                |> List.collect(fun b ->
                    b.Lines
                    |> List.map(fun l ->
                        {
                            BomVersionId = b.Id
                            LineId = l.LineId
                            ParentItem = b.ParentItemId
                            ComponentItem = l.ComponentItemId
                            QuantityPerParent = l.QuantityPerParent
                        }))

            let api: MasterDataModuleApi =
                {
                    GetSummary = fun () -> Task.FromResult summary
                    GetItems = fun () -> Task.FromResult doc.Items
                    GetBomEdges = fun () -> Task.FromResult bomsDto
                    GetLanes = fun () -> Task.FromResult doc.TransportationLanes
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
