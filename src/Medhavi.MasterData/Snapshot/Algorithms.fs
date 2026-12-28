/// Deterministic pure Business Algorithms for MasterData (BA-M-001, BA-M-002)
module Medhavi.MasterData.Snapshot.Algorithms

open System
open System.Globalization
open System.Security.Cryptography
open System.Text
open Medhavi.SemanticModel
open Medhavi.MasterData
open Medhavi.MasterData.Types

/// BA-M-001: Pure, deterministic, order-independent, collision-free SHA-256 content fingerprint
/// over every domain field of ValidatedCatalog using injective length-prefixed framing.
let computeFingerprint (catalog: ValidatedCatalog) : ContentFingerprint =
    let d = ValidatedCatalog.data catalog
    let sb = StringBuilder()
    let tag (t: string) = sb.Append(t).Append('|') |> ignore
    let eol () = sb.Append('\n') |> ignore

    let str (v: string) =
        let s = if isNull v then "" else v
        sb.Append(s.Length).Append(':').Append(s).Append(';') |> ignore

    let opt (v: string option) =
        match v with
        | None -> sb.Append("0;") |> ignore
        | Some s ->
            sb.Append("1:") |> ignore
            str s

    let num (v: int) = str(v.ToString(CultureInfo.InvariantCulture))
    let optNum (v: int option) = opt(v |> Option.map(fun x -> x.ToString(CultureInfo.InvariantCulture)))
    let dec (v: decimal) = str(v.ToString("G29", CultureInfo.InvariantCulture))
    let st (state: 'T) = str(sprintf "%A" state)

    // Matches Medhavi.SemanticModel.Timestamp (UTC) and Medhavi.Foundation.IdsFactory ("O").
    let ts (v: Timestamp option) =
        opt(v |> Option.map(fun t -> (Timestamp.value t).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)))

    let cap (c: Capacity) =
        str(VocabularyEntryId.value(Capacity.measure c))
        dec(Quantity.value(Capacity.outputQuantity c))
        str(UnitOfMeasureId.value(Quantity.unitOfMeasure(Capacity.outputQuantity c)))
        dec(Duration.toDecimal(Capacity.timePeriod c))

    let sortedList (xs: string list) =
        let sorted = List.sort xs
        num sorted.Length

        for x in sorted do
            str x

    for u in d.UnitOfMeasures |> List.sortBy(fun x -> UnitOfMeasureId.value x.UnitIdentifier) do
        tag "U"
        str(UnitOfMeasureId.value u.UnitIdentifier)
        str u.UnitName
        str u.UnitClassification
        st u.AdoptionState
        eol()

    for tz in d.TimeZones |> List.sortBy(fun x -> TimeZoneId.value x.TimeZoneIdentifier) do
        tag "Z"
        str(TimeZoneId.value tz.TimeZoneIdentifier)
        str tz.DisplayName
        str(tz.UtcOffset.ToString("c", CultureInfo.InvariantCulture))
        eol()

    for v in
        d.VocabularyEntries
        |> List.sortBy(fun x ->
            VocabularyEntryId.value x.VocabularyCategoryIdentifier, VocabularyEntryId.value x.EntryIdentifier) do
        tag "V"
        str(VocabularyEntryId.value v.VocabularyCategoryIdentifier)
        str(VocabularyEntryId.value v.EntryIdentifier)
        str v.EntryName
        st v.LifecycleState
        eol()

    for cal in d.Calendars |> List.sortBy(fun x -> CalendarId.value x.CalendarIdentifier) do
        tag "K"
        str(CalendarId.value cal.CalendarIdentifier)
        str cal.CalendarName
        str(TimeZoneId.value cal.TimeZone)
        str cal.CalendarDefinitionReference
        num cal.VersionNumber
        st cal.AdoptionState
        eol()

    for pp in d.PlanningPeriods |> List.sortBy(fun x -> PlanningPeriodId.value x.PlanningPeriodIdentifier) do
        tag "PP"
        str(PlanningPeriodId.value pp.PlanningPeriodIdentifier)
        str pp.DisplayName
        st pp.AdoptionState
        eol()

    for vi in d.Items |> List.sortBy(fun x -> ItemId.value x.Item.ItemIdentifier) do
        let i = vi.Item
        tag "I"
        str(ItemId.value i.ItemIdentifier)
        opt i.EnterpriseBusinessIdentifier
        str i.ItemName
        opt(i.ItemType |> Option.map VocabularyEntryId.value)
        sortedList(i.ItemRoles |> List.map VocabularyEntryId.value)
        str(UnitOfMeasureId.value i.UnitOfMeasure)
        dec vi.StandardCogs
        dec vi.ListPrice
        num vi.ShelfLifeDays
        st i.LifecycleState
        eol()

    for l in d.Locations |> List.sortBy(fun x -> LocationId.value x.LocationIdentifier) do
        tag "L"
        str(LocationId.value l.LocationIdentifier)
        str l.LocationName
        st l.LocationType
        str(TimeZoneId.value l.TimeZone)
        st l.LifecycleState
        eol()

    for c in d.Customers |> List.sortBy(fun x -> CustomerId.value x.Id) do
        tag "C"
        str(CustomerId.value c.Id)
        str c.Name
        st c.CustomerClass
        st c.State
        eol()

    for s in d.Suppliers |> List.sortBy(fun x -> SupplierId.value x.SupplierIdentifier) do
        tag "S"
        str(SupplierId.value s.SupplierIdentifier)
        str s.SupplierName
        st s.LifecycleState
        eol()

    for rg in d.ResourceGroups |> List.sortBy(fun x -> ResourceGroupId.value x.ResourceGroupIdentifier) do
        tag "RG"
        str(ResourceGroupId.value rg.ResourceGroupIdentifier)
        str rg.ResourceGroupName
        str(VocabularyEntryId.value rg.ResourceGroupType)
        str(CalendarId.value rg.Calendar)
        st rg.LifecycleState
        eol()

    for sr in d.StandardResources |> List.sortBy(fun x -> StandardResourceId.value x.StandardResourceIdentifier) do
        tag "SR"
        str(StandardResourceId.value sr.StandardResourceIdentifier)
        str sr.StandardResourceName
        str sr.CapabilityDescription
        str(VocabularyEntryId.value sr.ResourceType)
        str(CalendarId.value sr.Calendar)
        cap sr.ReferenceCapacity
        st sr.LifecycleState
        eol()

    for r in d.Resources |> List.sortBy(fun x -> PhysicalResourceId.value x.PhysicalResourceIdentifier) do
        tag "R"
        str(PhysicalResourceId.value r.PhysicalResourceIdentifier)
        str r.PhysicalResourceName
        str(LocationId.value r.Location)
        opt(r.ResourceGroup |> Option.map ResourceGroupId.value)
        opt(r.StandardResource |> Option.map StandardResourceId.value)
        str(CalendarId.value r.Calendar)
        cap r.AssignedCapacity
        st r.LifecycleState
        eol()

    for ln in d.TransportationLanes |> List.sortBy(fun x -> TransportationLaneId.value x.LaneIdentifier) do
        tag "T"
        str(TransportationLaneId.value ln.LaneIdentifier)
        opt ln.LaneName
        str(LocationId.value ln.Origin)
        str(LocationId.value ln.Destination)
        st ln.LifecycleState
        eol()

    for n in d.Networks |> List.sortBy(fun x -> NetworkId.value x.NetworkIdentifier) do
        tag "N"
        str(NetworkId.value n.NetworkIdentifier)
        str n.NetworkName
        sortedList(n.ParticipatingLocations |> List.map LocationId.value)
        sortedList(n.TransportationLanes |> List.map TransportationLaneId.value)
        st n.LifecycleState
        eol()

    for ps in d.PlanningScopes |> List.sortBy(fun x -> PlanningScopeId.value x.PlanningScopeIdentifier) do
        tag "P"
        str(PlanningScopeId.value ps.PlanningScopeIdentifier)
        str ps.ScopeName
        opt ps.BoundaryStatement
        st ps.LifecycleState
        eol()

    for b in d.Boms |> List.sortBy(fun x -> BomVersionId.value x.BomVersionIdentifier) do
        tag "B"
        str(BomVersionId.value b.BomVersionIdentifier)
        str(ItemId.value b.ParentItem)
        num b.VersionNumber
        ts b.EffectiveDate
        ts b.EndDate
        st b.LifecycleState
        eol()

        for ln in b.Lines |> List.sortBy(fun x -> LineIdentifier.value x.LineIdentifier) do
            tag "BL"
            str(BomVersionId.value b.BomVersionIdentifier)
            str(LineIdentifier.value ln.LineIdentifier)
            optNum ln.SequenceNumber
            str(ItemId.value ln.ComponentItem)
            dec(Quantity.value ln.QuantityPerParent)
            eol()

    for ds in d.DataSources |> List.sortBy(fun x -> x.SourceSystemId) do
        tag "D"
        str ds.SourceSystemId
        dec ds.Reliability
        str ds.Provenance
        str(DataSourceState.toString ds.State)
        eol()

    Encoding.UTF8.GetBytes(sb.ToString()) |> SHA256.HashData |> Convert.ToHexString |> ContentFingerprint.ofHex

type private DfsFrame =
    | Enter of ItemId
    | Exit of ItemId

/// BA-M-002: Stack-safe iterative DFS cycle detection over active typed BillOfMaterials (BR-M-004).
let detectBomCycles (boms: BillOfMaterials list) : CatalogValidationError list =
    let adj =
        boms
        |> List.filter(fun b -> b.LifecycleState = BomLifecycleState.Active)
        |> List.groupBy(fun b -> b.ParentItem)
        |> List.map(fun (p, group) -> p, group |> List.collect(fun b -> b.Lines |> List.map(fun l -> l.ComponentItem)))
        |> Map.ofList

    let rec walk stack visiting visited reported errors =
        match stack with
        | [] -> visited, reported, errors
        | Exit node :: rest -> walk rest (Set.remove node visiting) (Set.add node visited) reported errors
        | Enter node :: rest ->
            if Set.contains node visiting then
                let reported', errors' =
                    if Set.contains node reported then
                        reported, errors
                    else
                        let name = ItemId.value node

                        let e =
                            CatalogValidationError.create
                                ArsIdentifiers.Rules.bomAcyclicity.Id
                                "BillOfMaterials"
                                name
                                (Some "ComponentItem")
                                $"BOM cycle detected involving item '{name}'."

                        Set.add node reported, e :: errors

                walk rest visiting visited reported' errors'
            elif Set.contains node visited then
                walk rest visiting visited reported errors
            else
                let children = Map.tryFind node adj |> Option.defaultValue []

                walk
                    ((children |> List.map Enter) @ (Exit node :: rest))
                    (Set.add node visiting)
                    visited
                    reported
                    errors

    adj
    |> Map.keys
    |> Seq.fold (fun (vis, rep, errs) root -> walk [ Enter root ] Set.empty vis rep errs) (Set.empty, Set.empty, [])
    |> fun (_, _, errs) -> List.rev errs
