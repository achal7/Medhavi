// =============================================================================
// Traceability: CA-M-001, CA-M-002, CA-M-003, CA-M-004 Master Data Catalog
// Canonical flat contract shared by ReferenceCatalog.json and BN-M-001 v4.
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

/// CA-M-004 DataSourceRegistration read-side contract (BR-M-007, PO-M-001).
type DataSourceRegistration =
    {
        SourceSystemId: string
        Reliability: decimal
        Provenance: string
        State: string
    }

/// Flat Tier 1 (SE-C-031..037), Tier 2 (SE-C-001..010, SE-C-018), and CA-M-004 source-trust catalog.
type MasterDataCatalog =
    {
        UnitOfMeasures: UnitOfMeasure list
        TimeZones: TimeZone list
        VocabularyEntries: VocabularyEntry list
        Calendars: Calendar list
        PlanningPeriods: PlanningPeriod list
        Items: Item list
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
        DataSources: DataSourceRegistration list
    }
