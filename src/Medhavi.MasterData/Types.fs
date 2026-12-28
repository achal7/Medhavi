/// Pure MasterData domain types (NO Medhavi.Contracts references).
/// Layer A type-level separation between parsed typed records and invariant-proven ValidatedCatalog.
module Medhavi.MasterData.Types

open Medhavi.SemanticModel

/// BA-M-001 deterministic SHA-256 hex digest computed strictly over ValidatedCatalog.
type ContentFingerprint = private ContentFingerprint of string

module ContentFingerprint =
    let value (ContentFingerprint hex) = hex
    let internal ofHex (hex: string) = ContentFingerprint hex

/// Monotonically increasing snapshot release version (distinct from BN-M-001 wire SchemaVersion).
type CatalogVersion = private CatalogVersion of int

module CatalogVersion =
    let first = CatalogVersion 1
    let value (CatalogVersion v) = v
    let next (CatalogVersion v) = CatalogVersion(v + 1)

    let create (v: int) : Result<CatalogVersion, string> =
        if v >= 1 then Ok(CatalogVersion v)
        else Error $"CatalogVersion must be >= 1, got {v}."

let private formatDiagnostic (entityKind: string) (entityId: string) (field: string option) (ruleId: string) (message: string) =
    let fieldPart = field |> Option.map(fun f -> $".{f}") |> Option.defaultValue ""
    $"{entityKind} '{entityId}'{fieldPart}: {message} ({ruleId})."

/// Structured validation failure produced by ACL / DE-M-001 / BR-M-001..008.
type CatalogValidationError =
    {
        RuleId: string
        EntityKind: string
        EntityId: string
        Field: string option
        Message: string
    }

    member this.Format() =
        formatDiagnostic this.EntityKind this.EntityId this.Field this.RuleId this.Message

module CatalogValidationError =
    let create ruleId entityKind entityId field message =
        { RuleId = ruleId; EntityKind = entityKind; EntityId = entityId; Field = field; Message = message }

    let formatAll (errors: CatalogValidationError list) : string list = errors |> List.map(fun e -> e.Format())

/// Non-fatal governance warning (e.g., Active entity referencing a Deprecated or Superseded standard).
type CatalogWarning =
    {
        RuleId: string
        EntityKind: string
        EntityId: string
        Field: string option
        Message: string
    }

    member this.Format() =
        formatDiagnostic this.EntityKind this.EntityId this.Field this.RuleId this.Message

module CatalogWarning =
    let create ruleId entityKind entityId field message =
        { RuleId = ruleId; EntityKind = entityKind; EntityId = entityId; Field = field; Message = message }

/// Validated Item combining SE-C-001 with its ERP-origin commercial/physical reference attributes.
type ValidatedItem =
    {
        Item: Item
        StandardCogs: decimal
        ListPrice: decimal
        ShelfLifeDays: int
    }

/// Explicit snapshot entity counts shared by EV-M-003, persisted events, and summary DTOs.
type CatalogEntityCounts =
    {
        UnitOfMeasureCount: int
        ItemCount: int
        BomEdgeCount: int
        LocationCount: int
        CustomerCount: int
        ResourceCount: int
        SupplierCount: int
        LaneCount: int
        NetworkCount: int
        PlanningScopeCount: int
        DataSourceCount: int
    }

module CatalogEntityCounts =
    let empty: CatalogEntityCounts =
        {
            UnitOfMeasureCount = 0
            ItemCount = 0
            BomEdgeCount = 0
            LocationCount = 0
            CustomerCount = 0
            ResourceCount = 0
            SupplierCount = 0
            LaneCount = 0
            NetworkCount = 0
            PlanningScopeCount = 0
            DataSourceCount = 0
        }

type DataSourceState =
    | Active
    | Inactive
    | Retired

module DataSourceState =
    let fromString (raw: string) : Result<DataSourceState, string> =
        match (if isNull raw then "" else raw.Trim().ToLowerInvariant()) with
        | "active" -> Ok Active
        | "inactive" -> Ok Inactive
        | "retired" -> Ok Retired
        | other -> Error $"Invalid DataSourceState '{other}' (expected 'Active', 'Inactive', or 'Retired')."

    let toString =
        function
        | Active -> "Active"
        | Inactive -> "Inactive"
        | Retired -> "Retired"

type ValidatedDataSource =
    {
        SourceSystemId: string
        Reliability: decimal
        Provenance: string
        State: DataSourceState
    }

/// Single shared typed catalog shape: produced by ACL (or a future typed source) as CatalogData,
/// then sealed inside ValidatedCatalog's private constructor once Rules.validateCatalog passes.
type CatalogData =
    {
        UnitOfMeasures: UnitOfMeasure list
        TimeZones: TimeZone list
        VocabularyEntries: VocabularyEntry list
        Calendars: Calendar list
        PlanningPeriods: PlanningPeriod list
        Items: ValidatedItem list
        Locations: Location list
        Customers: Customer list
        Suppliers: Supplier list
        ResourceGroups: ResourceGroup list
        StandardResources: StandardResource list
        Resources: PhysicalResource list
        TransportationLanes: TransportationLane list
        Networks: Network list
        PlanningScopes: PlanningScope list
        Boms: BillOfMaterials list
        DataSources: ValidatedDataSource list
    }

/// Private-constructor proof that ALL BR-M-001..005, BR-M-007 checks, PO-M-001 retired-ref rules,
/// and BA-M-002 BOM acyclicity passed.
type ValidatedCatalog = private ValidatedCatalog of CatalogData

module ValidatedCatalog =
    let internal createUnsafe (data: CatalogData) = ValidatedCatalog data
    let data (ValidatedCatalog d) = d

    let entityCounts (catalog: ValidatedCatalog) : CatalogEntityCounts =
        let d = data catalog
        {
            UnitOfMeasureCount = d.UnitOfMeasures.Length
            ItemCount = d.Items.Length
            BomEdgeCount = d.Boms |> List.sumBy(fun b -> b.Lines.Length)
            LocationCount = d.Locations.Length
            CustomerCount = d.Customers.Length
            ResourceCount = d.Resources.Length
            SupplierCount = d.Suppliers.Length
            LaneCount = d.TransportationLanes.Length
            NetworkCount = d.Networks.Length
            PlanningScopeCount = d.PlanningScopes.Length
            DataSourceCount = d.DataSources.Length
        }
