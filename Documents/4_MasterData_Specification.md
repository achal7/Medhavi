# Master Data Domain Specification

**Status:** Ratified (`O2` human-ratified 2026-12-22 — `ReferenceCatalog.json` base, canonical identities, Tier 3 split)  
**Domain Code:** `M`  
**Bounded Context:** `Medhavi.MasterData`  
**Governed By:** Medhavi Constitution (`CN-001`–`CN-013`), Specification Meta-Model & Platform Governance (`ARS` §§3–18, §22), Enterprise Semantic Model (`Documents/3_Semantic_Model.md`)  
**Ratification Notice (2026-12-22):** Domain Code `M` and `CA-M-001..004`, `EV-M-001..006`, `BN-M-001..004`, `BR-M-001..008`, `BA-M-001..002` are ratified. Canonical base roster is `ReferenceCatalog.json` (14 items, 10 BOM edges, 4 resources, 4 lanes, 3 locations, 4 suppliers), normalized to `GlobalSupplyChain`, `TitanCloud`, `GlobalLogistics`, `NordicMfg`, and `ApexData`. `Lane-Munich-Frankfurt` is normalized to `TransitLeadTimeDays = 1` / `TransitTimeHours = 24.0` (consistent with `CoreSeedData.json:199` and `days × 24 = hours`). `Battery-Pro` BOM follows `ReferenceCatalog.json` (`PowerSupply-850W` ×1, `LithiumCell-48V` ×4). `Drive-2TB` cost/price (`185.0`/`295.0`) is sourced directly from `ReferenceCatalog.json`. Unregistered data sources fail explicitly (zero fabricated reliability scores).

---

# Chapter 1 — Purpose & Scope

## 1.1 Purpose

Master Data (`Medhavi.MasterData`, Domain Code `M`) is the authoritative operational bounded context responsible for loading, validating, versioning, governing, and publishing **runtime instances** of Enterprise Reference Standards and Enterprise-Governed Master Data across the Medhavi APS ecosystem.

It closes the boundary explicitly left out of Core Intelligence (`Documents/4_Core Domain Specification.md` §1.2, §1.5: *"Master data creation"* and *"Enterprise reference data governance"* are excluded from Core) while keeping `Medhavi.SemanticModel` strictly as compile-time **type and invariant definitions** (no runtime instances, no I/O).

It answers four enterprise questions:

| ID | Enterprise Question | Capability |
|---|---|---|
| `EQ-M-001` | Which Enterprise Reference Standards (units, time zones, vocabularies, calendars, periods) are currently admitted and valid? | `CA-M-001` |
| `EQ-M-002` | What is the validated, referentially integral, lifecycle-governed set of Enterprise Master Data instances (items, locations, customers, suppliers, resources, lanes, networks, BOMs, planning scopes)? | `CA-M-002` |
| `EQ-M-003` | Which authoritative Master Data snapshot/change notifications and read-only catalog views may downstream Intelligence domains and UI clients rely upon? | `CA-M-003` |
| `EQ-M-004` | What is the governed reliability rating and provenance of each registered upstream data source? | `CA-M-004` |

## 1.2 Scope

**Included:**

- Tier 1 **Static Reference Standards** instance management: `UnitOfMeasure` (`SE-C-032`), `TimeZone` (`SE-C-031`), `EnterpriseGovernedVocabulary` (`SE-C-037`), `Calendar` (`SE-C-033`), `PlanningPeriod` (`SE-C-034`).
- Tier 2 **Enterprise-Governed Master Data** instance management: `Item` (`SE-C-001`), `Location` (`SE-C-002`), `Customer` (`SE-C-003`), `Supplier` (`SE-C-004`), `ResourceGroup` (`SE-C-005`), `StandardResource` (`SE-C-006`), `PhysicalResource` (`SE-C-007`), `TransportationLane` (`SE-C-008`), `Network` (`SE-C-009`), `PlanningScope` (`SE-C-010`), `BillOfMaterials` (`SE-C-018`).
- Cross-entity referential integrity, lifecycle transition enforcement, duplicate-ID rejection, and immutable snapshot versioning.
- V1 **file-based reference source** behind a replaceable `ReferenceDataSource` port (swappable to PostgreSQL or ERP/MDM ingestion without changing domain or consumer logic).
- Publication of versioned `BN-M-*` Business Notifications for local downstream BC read-model replication, and read-only `Medhavi.Contracts.MasterData` catalog queries for UI/admin consumers.
- Governed Data Source Trust Registry (`SourceReliability`) replacing hardcoded string matching in `Lookups.fs`.

**Excluded:**

- Semantic type/invariant definition (remains exclusively in `Medhavi.SemanticModel` / `Documents/3_Semantic_Model.md`).
- Item substitution/supersession lifecycles (`SE-C-040 Item Transition`, owned by `Medhavi.Core` `CA-C-021`).
- Supply-specific planning/inventory/procurement policy parameters (`SafetyStockQty`, `Moq`, `PackagingMultiple`, `PurchasingLeadTimeDays`, `InboundTransitLeadTimeDays`, `QualityInspectionBufferDays`, `GracePeriodDays` — owned by `Medhavi.Supply`).
- Promise-specific commercial profile parameters (`CustomerTier`, `CreditLimit`, `CreditHoldActive`, `DefaultSlaDays`, `AllowSplitShipments`, `MaxSplitShipmentPackages`, `AllowProductSubstitution`, `SubstitutionMarginFloorPct`, `DailyPenaltyRatePct`, `MaxPenaltyCapPct` — owned by `Medhavi.Promise` `CustomerPromiseProfile`).
- Pure temporal/calendar calculations (e.g., `getExpectedDataCount` — moved to pure helper functions, not data lookups).
- Demand/Supply/Promise transactional planning, forecasting, order promising, exception lifecycles, or scenario evaluation.
- Hardcoded heuristic scoring (`.Contains(...)` guesses for revenue, strategic importance, risk exposure, or contractual obligation).

## 1.3 Responsibility Boundary & Tier 3 Attribute Allocation

Under `CN-003` (Single Source of Truth) and `CN-004` (Single Semantic Ownership), every attribute currently mixed into `src/Medhavi.Nexus/Data/ReferenceCatalog.json` and `src/Medhavi.MasterData/Lookups.fs` is allocated to exactly one authoritative owner:

| Attribute / Concept | Prior Location (Defect) | Ratified Owner | Rationale |
|---|---|---|---|
| `UnitOfMeasure`, `TimeZone`, `GovernedVocabulary`, `Calendar`, `PlanningPeriod` | `SemanticModelSeedData.json` | `Medhavi.MasterData` (`CA-M-001`) | Tier 1 Enterprise Reference Standards |
| Structural `Item`, `Location`, `Customer`, `Supplier`, `ResourceGroup`, `StandardResource`, `PhysicalResource`, `TransportationLane`, `Network`, `PlanningScope`, `BillOfMaterials` | Split across `SemanticModelSeedData.json` & `ReferenceCatalog.json` | `Medhavi.MasterData` (`CA-M-002`) | Tier 2 Enterprise-Governed Master Data |
| `SafetyStockQty`, `Moq`, `PackagingMultiple`, `PurchasingLeadTimeDays`, `InboundTransitLeadTimeDays`, `QualityInspectionBufferDays`, `GracePeriodDays`, `LeadTimeDays`, `LeadTimeStdDevDays` | `ReferenceCatalog.json` | `Medhavi.Supply` | Operational planning/inventory/procurement policy & execution parameters |
| `CustomerTier`, `CreditLimit`, `CreditHoldActive`, `DefaultSlaDays`, split-shipment & penalty terms | `ReferenceCatalog.json` (`CustomerProfiles`) | `Medhavi.Promise` (`CustomerPromiseProfile`) | Already an owned aggregate in `Medhavi.Promise` |
| `StandardCogs`, `ListPrice` (valuation/price baselines), `ShelfLifeDays` | `ReferenceCatalog.json` & hardcoded in `ComposeNexus.fs:2353-2374` | `Medhavi.MasterData` (`CA-M-002` Item commercial/physical reference extension — **external ERP read-only fact**, pending ratification) | Shared immutable reference attributes consumed by both `Supply` (inventory valuation) and `Promise` (margin check); no BC owns pricing/costing accounting |
| `SourceReliability` | `Lookups.fs:6-14` (`_ -> 0.90m` fallback) & `ReferenceCatalog.json` | `Medhavi.MasterData` (`CA-M-004` Data Source Trust Registry) | Single registry of ERP/WMS/EDI feed reliability with explicit provenance; unknown source fails validation/quarantines (no silent `0.90m`) |
| `RevenueContribution`, `StrategicImportance`, `RiskExposure`, `ContractualObligation` | `Lookups.fs:16-41` (`.Contains` heuristics) | **Unresolved / External Commercial Analytics Input** — must be supplied as explicit governed data records with provenance (not `.Contains` code). Recommended: external ERP/CRM feed ingested via `Medhavi.Demand` or ratified `MasterData` extension before use. | No current spec defines heuristic string rules; inventing numeric weights violates `CN-002` and Prohibition 2.2 |
| `getExpectedDataCount` | `Lookups.fs:43-47` | Pure temporal helper in `Medhavi.Demand` (calendar-aware where required) | Deterministic date-span calculation (Tier 4), not stored reference data |

---

# Chapter 2 — Business Objectives

- `BO-M-001`: Establish a single authoritative, referentially integral runtime source of Enterprise Reference Standards and Master Data (`CN-003`).
- `BO-M-002`: Eliminate silent fallback values (`true`, `None`, `0.90m`, `.Contains` heuristics) from reference validation and lookup paths (`CN-002`).
- `BO-M-003`: Enable autonomous downstream bounded contexts via versioned, immutable `BN-M-*` snapshot/change notifications feeding local replicated read models — eliminating synchronous N+1 cross-BC RPC during planning and order promising.
- `BO-M-004`: Isolate file-based V1 storage behind a replaceable port so future migration to PostgreSQL or ERP/MDM streaming requires zero domain or consumer changes.

---

# Chapter 3 — Enterprise Measurement Model

> **Draft Notice:** Non-standard `EM-M-*` identifiers removed pending ARS §17/§18 ratification. Define formal `KPI-M-*` / `MR-M-*` / `QM-M-*` entries during governance ratification (`O2`).

| Measure | Definition | Target / Gate |
|---|---|---|
| Referential Integrity Rate | % of loaded Tier 1 & Tier 2 records passing all FK, uniqueness, and lifecycle checks | **100%** (fail-fast startup rejection on any violation) |
| Orphan / Duplicate Entity Count | Number of duplicate IDs or conflicting definitions across reference files | **0** |
| Lookup Fallback Rate | Number of lookup queries returning fabricated default values for missing IDs | **0** |
| Snapshot Publication Traceability | % of published `BN-M-*` notifications referencing a committed `EV-M-*` and `SnapshotVersion` | **100%** |

---

# Chapter 4 — Semantic Objects Referenced & Authority Contracts

> **CN-004 Compliance:** `Medhavi.MasterData` does **not** redefine semantic objects owned by `Documents/3_Semantic_Model.md`. It is the runtime **mutation/instance authority** for the Enterprise-Governed Master Data objects listed below, preserving all ESM invariants and lifecycles.

## 4.1 Owned Aggregate: `MasterDataCatalogSnapshot` (Operational Aggregate Root for Catalog Governance)

- **Identity:** `CatalogVersionId` (monotonically increasing version integer per enterprise scope).
- **Authority Specification Contract:**
  - *Business Owner:* `CA-M-003`
  - *Authoritative Representation:* Immutable, validated, referentially integral snapshot of Tier 1 & Tier 2 enterprise reference instances loaded from the active `ReferenceDataSource`.
  - *Business Responsibility:* Guarantee zero duplicates, zero dangling references, and valid lifecycle states before publication.
  - *Authority Scope:* Enterprise-wide (single version lineage per tenant/enterprise).
  - *Intended Consumers:* `Core`, `Demand`, `Supply`, `Promise`, UI/Admin BFF.
  - *Non-Intended Consumers:* External ERP/WMS/MES systems (external systems use `Medhavi.Integration` ACL).
- **Lifecycle Specification Contract:**
  - *States:* `Draft` → `Validated` → `Published` → `Superseded`; `Draft` → `Rejected`.
  - *Terminal States:* `Rejected`, `Superseded` (immutable; history preserved).
  - *Trigger:* Governed load/import command (`FS-M-001`, `FS-M-002`).
  - *Versioning:* Every validated material change produces a strictly higher immutable `CatalogVersion`.
- **Consumer Specification Contract:**
  - *Business Guarantees:* Every published snapshot is internally consistent across all foreign keys and contains only valid lifecycle states.
  - *Known Limitations:* Does not guarantee transactional consistency with live external ERP changes occurring after the snapshot timestamp.
  - *Freshness Expectations:* Published on startup (V1 file-based) and upon governed reload/import.

## 4.2 Managed ESM Reference Instances (Lifecycles Preserved from `Medhavi.SemanticModel`)

| Tier | Object | ESM ID | Lifecycle | Key Foreign-Key Invariants |
|---|---|---|---|---|
| 1 | `UnitOfMeasure` | `SE-C-032` | `Admitted -> Deprecated -> Retired` | Unique `UnitIdentifier` |
| 1 | `TimeZone` | `SE-C-031` | Active/static | Unique `TimeZoneId`, valid offset |
| 1 | `EnterpriseGovernedVocabulary` | `SE-C-037` | `ReferenceLifecycleState` | Unique `EntryId` |
| 1 | `Calendar` | `SE-C-033` | `ReferenceLifecycleState` | `TimeZoneId` exists |
| 1 | `PlanningPeriod` | `SE-C-034` | `AdoptionState` | Valid ordered start/end |
| 2 | `Item` | `SE-C-001` | `ReferenceLifecycleState` | `UnitOfMeasureId` exists (not `Retired` for new admissions) |
| 2 | `Location` | `SE-C-002` | `ReferenceLifecycleState` | `TimeZoneId` exists |
| 2 | `Customer` | `SE-C-003` | `ReferenceLifecycleState` | Unique `CustomerId` |
| 2 | `Supplier` | `SE-C-004` | `ReferenceLifecycleState` | Unique `SupplierId` |
| 2 | `ResourceGroup` | `SE-C-005` | `ReferenceLifecycleState` | `CalendarId`, `ResourceGroupTypeId` exist |
| 2 | `StandardResource` | `SE-C-006` | `ReferenceLifecycleState` | `CalendarId`, `ResourceTypeId`, `UnitOfMeasureId` exist |
| 2 | `PhysicalResource` | `SE-C-007` | `ReferenceLifecycleState` | `LocationId`, `ResourceGroupId`, `StandardResourceId`, `CalendarId` exist |
| 2 | `TransportationLane` | `SE-C-008` | `ReferenceLifecycleState` | `OriginLocationId`, `DestinationLocationId` exist; origin ≠ destination |
| 2 | `Network` | `SE-C-009` | `ReferenceLifecycleState` | All `ParticipatingLocationIds` & `TransportationLaneIds` exist |
| 2 | `PlanningScope` | `SE-C-010` | `ReferenceLifecycleState` | Unique `PlanningScopeId` |
| 2 | `BillOfMaterials` | `SE-C-018` | `ReferenceLifecycleState` | `ParentItemId`, every `ComponentItemId`, `UnitOfMeasureId` exist; acyclic check; `QuantityPerParent > 0` |
| 3 (Ref) | `DataSourceRegistration` | Proposed (`CA-M-004`) | `Active -> Inactive -> Retired` | Unique `SourceSystemId`, `0.0m <= Reliability <= 1.0m`, provenance required |

---

# Chapter 5 — Capability Model

| Capability ID | Name | Responsibilities (`CR-*` → `BW-*` → `FS-*`) |
|---|---|---|
| `CA-M-001` | Manage Reference Standards | `CR-M-001` Admit/Update/Deprecate/Retire Reference Standard → `BW-M-001` → `FS-M-001` |
| `CA-M-002` | Manage Enterprise Master Data | `CR-M-002` Register/Update/Deactivate/Retire Master Data Entity → `BW-M-002` → `FS-M-002` |
| `CA-M-003` | Publish Master Data Catalog | `CR-M-003` Validate & Publish Catalog Snapshot → `BW-M-003` → `FS-M-003`; `CR-M-004` Serve Catalog Read Queries → `BW-M-004` → `FS-M-004` |
| `CA-M-004` | Govern Data Source Trust Registry | `CR-M-005` Register/Update Data Source Reliability → `BW-M-005` → `FS-M-005` |

## 5.1 Enterprise Events (`EV-M-*`, strictly internal to `Medhavi.MasterData`)

| ID | Fact | Published By | Payload Summary |
|---|---|---|---|
| `EV-M-001` | Reference Standard Admitted / Transitioned | `AB-M-001` | Entity kind, ID, prior/new lifecycle state, snapshot version, timestamp |
| `EV-M-002` | Master Data Entity Registered / Transitioned | `AB-M-002` | Entity kind, ID, prior/new lifecycle state, attributes, timestamp |
| `EV-M-003` | Catalog Snapshot Validated | `AB-M-003` | `CatalogVersion`, entity counts, content fingerprint |
| `EV-M-004` | Catalog Snapshot Rejected | `AB-M-003` | `CatalogVersion`, accumulated validation errors |
| `EV-M-005` | Catalog Snapshot Published | `AB-M-004` | `CatalogVersion`, superseded version, content fingerprint, publication time |
| `EV-M-006` | Data Source Reliability Registered / Updated | `AB-M-005` | `SourceSystemId`, reliability score, provenance, effective time |

## 5.2 Business Notifications (`BN-M-*`, ARS §14 Compliant)

Published **only** by `Medhavi.MasterData` Business Workflow Notification Nodes **after** referenced `EV-M-*` commits via atomic outbox:

| ID | References EV | Business Information | Delivery | Ordering | Timeliness | Declared Consumers |
|---|---|---|---|---|---|---|
| `BN-M-001` | `EV-M-005` | `MasterDataCatalogPublished`: `CatalogVersion`, `SupersededVersion`, `ContentFingerprint`, `PublicationTime`, changed entity-kind summary | At-least-once | Per Catalog (monotonic version) | Real-time (on startup/reload) | `Core`, `Demand`, `Supply`, `Promise` |
| `BN-M-002` | `EV-M-001` | `ReferenceStandardChanged`: entity kind, identifier, lifecycle state, `CatalogVersion`, effective time | At-least-once | Per Entity | Near-real-time | `Core`, `Demand`, `Supply`, `Promise` |
| `BN-M-003` | `EV-M-002` | `MasterDataEntityChanged`: entity kind, identifier, lifecycle state, canonical `SemanticModel` attributes, `CatalogVersion` | At-least-once | Per Entity | Near-real-time | `Core`, `Demand`, `Supply`, `Promise` |
| `BN-M-004` | `EV-M-006` | `DataSourceReliabilityUpdated`: `SourceSystemId`, reliability score, lifecycle state, provenance, effective time | At-least-once | Per SourceSystem | Near-real-time | `Demand`, `Supply` |

---

# Chapter 6 — Decision Model

| Decision ID | Name | Inputs | Outcomes |
|---|---|---|---|
| `DE-M-001` | Validate Reference Catalog Snapshot | Raw Tier 1, Tier 2, DataSource records + prior published snapshot | `AcceptCatalog of ValidatedSnapshot \| RejectCatalog of MasterDataError list` |
| `DE-M-002` | Evaluate Lifecycle Transition | Entity kind, current state, target state | `PermitTransition \| RejectTransition of ReasonCode` |
| `DE-M-003` | Evaluate Publication Materiality | `ValidatedSnapshot`, prior published `ContentFingerprint` | `Publish of CatalogVersion \| SkipNoMaterialChange` |

---

# Chapter 7 — Rule Model

| Rule ID | Statement | Enforcement Point |
|---|---|---|
| `BR-M-001` | Every Tier 1, Tier 2, and `DataSourceRegistration` record must satisfy its `Medhavi.SemanticModel` invariant validation. | `Validation.fs` / `DE-M-001` |
| `BR-M-002` | Identifiers must be globally unique within their entity type across all loaded source files (zero duplicate IDs). | `Validation.fs` / `DE-M-001` |
| `BR-M-003` | All foreign-key references (`UnitOfMeasureId`, `TimeZoneId`, `CalendarId`, `LocationId`, `ItemId`, `ResourceGroupId`, `StandardResourceId`, `TransportationLaneId`, vocabulary IDs) must resolve to an existing record in the snapshot. | `Validation.fs` / `DE-M-001` |
| `BR-M-004` | `BillOfMaterials` graphs must be acyclic (no self-reference or circular parent/component cycle) and have `QuantityPerParent > 0`. | `Validation.fs` / `DE-M-001` |
| `BR-M-005` | `TransportationLane` origin and destination locations must be distinct. | `Validation.fs` / `DE-M-001` |
| `BR-M-006` | Lifecycle transitions must comply strictly with `AdoptionState.validateTransition` or `ReferenceLifecycle.validateTransition`. | `DE-M-002` |
| `BR-M-007` | `DataSourceRegistration.Reliability` must lie in `[0.0, 1.0]` with non-empty provenance; unknown sources produce `NotFound`, never a default score. | `Validation.fs` / `CA-M-004` |
| `BR-M-008` | Malformed, missing, or unreadable required source files fail catalog loading explicitly (zero silent fallback to empty defaults). | `FileSource.fs` / `FS-M-003` |

---

# Chapter 8 — Policy Model

| Policy ID | Name | Key Parameters |
|---|---|---|
| `PO-M-001` | Catalog Validation Strictness Policy | `FailFastOnStartup = true`, `RejectRetiredReferences = true`, `RequireSourceProvenance = true` |
| `PO-M-002` | Catalog Publication Policy | `PublishOnMaterialFingerprintChange = true`, `RetainSupersededSnapshots = true` |

---

# Chapter 9 — Functional Specifications

- `FS-M-001`: Load, validate, and register/transition Tier 1 Reference Standards (`UnitOfMeasure`, `TimeZone`, `Vocabulary`, `Calendar`, `PlanningPeriod`).
- `FS-M-002`: Load, validate, and register/transition Tier 2 Master Data entities (`Item`, `Location`, `Customer`, `Supplier`, `ResourceGroup`, `StandardResource`, `PhysicalResource`, `TransportationLane`, `Network`, `PlanningScope`, `BillOfMaterials`).
- `FS-M-003`: Execute atomic catalog validation (`DE-M-001`), materiality check (`DE-M-003`), commit `EV-M-003` / `EV-M-005`, and emit `BN-M-001` (+ delta `BN-M-002` / `BN-M-003`) via Workflow Notification Node.
- `FS-M-004`: Serve read-only `Medhavi.Contracts.MasterData` catalog queries (`QueryService<'Dto, string>`) with explicit error reporting on invalid IDs (never silent `None`/`false`).
- `FS-M-005`: Load, validate, and publish `DataSourceRegistration` reliability records (`EV-M-006` → `BN-M-004`).

---

# Chapter 10 — Business Algorithms

- `BA-M-001` **Content Fingerprint Computation** (pure, deterministic, idempotent): canonical sorted hash over validated Tier 1 + Tier 2 + DataSource records to detect material catalog changes without depending on JSON whitespace or file ordering.
- `BA-M-002` **BOM Acyclicity Check** (pure, deterministic): DFS/topological cycle detection over `BillOfMaterials` parent→component edges (`BR-M-004`).

---

# Appendix A — V1 File-Based Data Preparation Layout & Reconciliation Required

Canonical V1 location: `Medhavi.MasterData/Data/` (or external path supplied opaquely via `PlatformDeps.ReadOnlyDocs` — `Medhavi.Nexus` never parses these files):

```text
Data/
├── Reference/                         # Tier 1
│   ├── unit-of-measures.json
│   ├── time-zones.json
│   ├── vocabulary.json
│   ├── calendars.json
│   └── planning-periods.json
├── Entities/                          # Tier 2
│   ├── planning-scopes.json
│   ├── locations.json
│   ├── items.json                     # incl. optional ERP-origin ref attributes (StandardCogs, ListPrice, ShelfLifeDays)
│   ├── customers.json                 # structural identity only (NOT CustomerPromiseProfile terms)
│   ├── suppliers.json
│   ├── resource-groups.json
│   ├── standard-resources.json
│   ├── physical-resources.json
│   ├── transportation-lanes.json
│   ├── networks.json
│   └── boms.json
└── Registry/
    └── data-sources.json              # CA-M-004 SourceReliability entries with provenance
```

> **Mandatory Reconciliation Items Before Migrating Seed Data:**
> 1. `SemanticModelSeedData.json` has **8** Items and **2** BOMs; `ReferenceCatalog.json` has **14** Items (incl. `Drive-500GB`, `Battery-Legacy`, etc.) and **10** BOMs. Human governance must confirm the canonical item/BOM roster (no silent drop or invention).
> 2. `SemanticModelSeedData.json` omits `Customers`, `Suppliers`, `PlanningScopes`, and `PlanningPeriods` — reconcile canonical entries from existing `CoreSeedData.json` / `PromiseSeedData.json` / `ReferenceCatalog.json`.
> 3. Remove `SafetyStockQty`, `Moq`, `PackagingMultiple`, lead-time policy fields → move to `Medhavi.Supply` seed data.
> 4. Remove `CustomerProfiles` promise terms → move exclusively to `Medhavi.Promise` seed data.
