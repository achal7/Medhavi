# Unratified Dependencies & Hardening Backlog (Batches 5–7)

> **Status:** Active persistent register updated at the conclusion of **MasterData + Demand Closure Cleanup** (Gates A–E).
> **Rule:** Every entry below fails honestly with `InfrastructureError.UnratifiedDependency` (`isRetryable = false`, `ErrorCodes.OtherInfra`), or is explicitly detached from live event subscriptions, so zero fabricated defaults, silent empty collections, or DLQ-polluting no-op handlers execute in production.

---

## Summary Counts (Post MasterData + Demand Closure Cleanup)

| Bounded Context | `UnratifiedDependency` Definitions | Overridden Locally | Active Fail-Honest Ports | Detached Workflow Subscriptions |
| :--- | ---: | ---: | ---: | ---: |
| **Core** | 0 | 0 | 0 | 0 (`BN-I-022` retained pending Inventory BC — Q6a) |
| **Demand** | 1 *(was 4)* | 0 *(was 3)* | 1 (`D10` Scenario `O3`) | 0 |
| **Promise** | 4 | 0 | 4 | 9 (Q6b) |
| **Supply** | 22 | 0 | 22 | 5 (2 no-op Q6b + 3 `Default*`/fabricating) |
| **Total** | **27** *(was 30)* | **0** *(was 3)* | **27** | **14** |

---

## Completed in MasterData + Demand Closure Cleanup

| BC | Item | Resolution |
| :--- | :--- | :--- |
| **Demand** | `D11`, `D12`, `D13` (`basePorts` cleanup) | Hoisted `ivRepo`, `fcRepo`, and `eqRepo` above `basePorts` in [Demand/Module.fs](file:///e:/achal/Medhavi/src/Medhavi.Demand/Module.fs) and wired all 3 directly against typed aggregate repositories (zero redundant `unratifiedPort` stubs or `forecastPorts`/`sensePorts` wrappers). `Demand` now holds strictly **1** `UnratifiedDependency` (`D10` Scenario `O3`). |
| **MasterData** | `Lookups.fs` dead stubs | Deleted unused `getRevenueContribution`, `getStrategicImportance`, `getRiskExposure`, `getContractualObligation` (`Task.FromResult None`), and `getExpectedDataCount` from [Lookups.fs](file:///e:/achal/Medhavi/src/Medhavi.MasterData/Lookups.fs) (retained `trySourceReliability`). |
| **Demand** | Dead `defaultUom` & `BaseLine` | Removed unused `"EA"` + `failwith` `defaultUom` from [ForecastPublication/ACL.fs](file:///e:/achal/Medhavi/src/Medhavi.Demand/ForecastDemand/ForecastPublication/ACL.fs) and unused `BaseLine` / `getBaseline` (`PlanningScopeId.defaultScopeId`) from [DemandManagement/Projections.fs](file:///e:/achal/Medhavi/src/Medhavi.Demand/DemandManagement/Projections.fs). |
| **Contracts / Demand** | `TrackingSignal` flattening (backlog #8) | Widened `TrackingSignal` from `decimal` to `decimal option` in [DemandLearning.fs](file:///e:/achal/Medhavi/src/Medhavi.Contracts/Demand/DemandLearning.fs), [DemandLearning/Model.fs](file:///e:/achal/Medhavi/src/Medhavi.Demand/LearnFromDemand/DemandLearning/Model.fs), [LearnFromDemand/Workflows.fs](file:///e:/achal/Medhavi/src/Medhavi.Demand/LearnFromDemand/Workflows.fs), and [DemandLearning/Algorithms.fs](file:///e:/achal/Medhavi/src/Medhavi.Demand/LearnFromDemand/DemandLearning/Algorithms.fs) (omits `"TrackingSignal"` key from `SummaryStatistics` when `None`). |

---

## Completed in ForecastPublicationSnapshot + Demand Feeds Wave (8 Ports Resolved + `BN-D-011` v2)

| BC | Item | Resolution |
| :--- | :--- | :--- |
| **SharedKernel / Demand** | `BN-D-011` v2 (`ConfidenceIndex`) & `ForecastPublicationSnapshot` | Added `ConfidenceIndex: decimal` to `ForecastPublishedNotification` (`SchemaVersion = 2`, aligned with `4_Demand_Intelligence_Specification.md` §5.2). Added `ForecastSnapshotLine`, `ForecastPublicationSnapshot`, and `ForecastPublicationSnapshotContract` (`category-ForecastPublicationSnapshot`). [ForecastDemand/Workflows.fs](file:///e:/achal/Medhavi/src/Medhavi.Demand/ForecastDemand/Workflows.fs) now resolves the exact `verNum` version (failing `Serialization` if absent) and publishes `ForecastPublicationSnapshot` strictly before `BN-D-011`. |
| **Supply** | `S25` `GetDemandForecast`, `S27` `GetDemandStatistics` | Added autonomous `createLocalForecastSnapshotReader` (`MailboxProcessor` over `category-ForecastPublicationSnapshot`, cold-start `ReadStream` hydration, out-of-order guard on `(PublicationTime, VersionNumber)`). Wired `S25` (1-based ordinal `PeriodBucket`, `NeedDate = BucketStart`, scope-latest pending `S29` `ForecastHorizonId`) and `S27` (strict 1-day bucket check, daily mean & population std dev, `DomainError.conflict` across ambiguous scopes). Updated `S28` blocker to `S36 GetItemLocationInventory`. |
| **Demand** | `D1` `GetHistoricalObservations` | Replaced semantic-buggy `GetHistoricalDemands` (`SE-C-013` open future orders) with `GetHistoricalObservations: PlanningScopeId -> TimeSpan -> Timestamp -> TaskResult<HistoricalObservationFact list, ApplicationError>` over hoisted `obsRepo` (`SE-D-001` `Accepted` observations within `[asOf - lookbackWindow, asOf]`). Migrated all 4 callers (`ForecastPublication/ACL.fs`, `ClassifyDemand/Workflows.fs`, `SegmentDemand/Workflows.fs`, `EvaluateDemandQuality/Workflows.fs`). |
| **Demand** | `D3`–`D6` Commercial Priority Attributes | Extracted `EntityBusinessAttributes` verbatim from `DemandSeedData.json` (10 rows: 6 `Item`s, 4 `Customer`s) into Demand-owned Tier 3 [DemandEntityBusinessAttributes.json](file:///e:/achal/Medhavi/src/Medhavi.Nexus/Data/DemandEntityBusinessAttributes.json) with `SourceSystem` + `AsOfUtc` metadata (configured via `Modules:Demand:EntityBusinessAttributesDocumentKey`). Validated strictly at `bootstrap`; lazily checks `BN-M-001` v2 existence on read; returns `Ok None` for unlisted entities (`BR-D-310` → `Unclassified`). |
| **Demand** | `D7` `GetBaseline` | `getObservationOrDemandBaseline` and `basePorts.GetBaseline` now return `Ok None` when 0 accepted observations exist (honest absence; `SenseDemand` already returns `DomainError.notFound("Baseline", ...)`). Unused `DemandManagement/Projections.fs:77` `getBaseline` was subsequently removed in the closure cleanup. |

---

## Completed in MasterData Steps M1 + M2 (15 Ports Resolved + SemanticModel Alignment)

| BC | Item | Resolution |
| :--- | :--- | :--- |
| **SharedKernel / Contracts / MasterData** | `BN-M-001` v2 & `ReferenceCatalog.json` | Aligned `BN-M-001` (`SchemaVersion = 2`), `Medhavi.Contracts/ModuleApis.fs` DTOs, `Medhavi.MasterData/Module.fs`, and [ReferenceCatalog.json](file:///e:/achal/Medhavi/src/Medhavi.Nexus/Data/ReferenceCatalog.json) strictly to `Medhavi.SemanticModel` Tier 1 (`SE-C-031..037`) + Tier 2 (`SE-C-001..010`, `018`) + `CA-M-004`. Validated all entities via `Medhavi.SemanticModel.*.validate` (`BR-M-001..008`, `BA-M-001` SHA-256 fingerprint, `BA-M-002` active BOM acyclicity). Deleted stale unused `SemanticModelSeedData.json`. |
| **Core** | `C1` `MasterData.Item.UnitOfMeasureId` | Resolved from `BN-M-001` v2 (`ReferenceCatalog.json` now declares ratified `EA` UoM across all 14 items). Core now has **0** `UnratifiedDependency` items. |
| **Demand** | `IsLocationExists`, `IsPlanningScopeExists` | Updated to `BN-M-001` v2 typed snapshot records (`LocationId`, `PlanningScopeId`). |
| **Promise** | `P4` `GetBomComponentFacts`, `P5` `GetTransportationLaneFact` | Extracted Tier 3 Promise fields verbatim into [PromiseOperationalParameters.json](file:///e:/achal/Medhavi/src/Medhavi.Nexus/Data/PromiseOperationalParameters.json) (configured via `Modules:Promise:OperationalParametersDocumentKey`); validated at `bootstrap` (exact `FulfillmentMode` match, non-negative values, duplicates rejected); joined lazily against `BN-M-001` v2 active BOMs and active lanes. Synced missing `ApexData` and `CUST-ACME-CORP` into [PromiseSeedData.json](file:///e:/achal/Medhavi/src/Medhavi.Nexus/Data/PromiseSeedData.json). |
| **Supply** | `S31`–`S35`, `S37`, `S39`–`S41`, `S43`, `S45`, `S46`, `GetItemValuation.RemainingLifetimeDemand` | Extracted Tier 3 Supply fields verbatim into [SupplyOperationalParameters.json](file:///e:/achal/Medhavi/src/Medhavi.Nexus/Data/SupplyOperationalParameters.json) (configured via `Modules:Supply:OperationalParametersDocumentKey`); validated at `bootstrap` (non-negative values, unit intervals, duplicates rejected); joined lazily against `BN-M-001` v2 entities (explicit `DomainError.notFound` / `DomainError.conflict`, zero fabricated fallbacks). |

### Key MasterData Step M1 + M2 Disclosures & Notes

- **Option A Pure SemanticModel:** `SE-C-008` (`TransportationLane.fs`), `SE-C-018` (`BillOfMaterials.fs`), and `SE-C-034` (`PlanningPeriod.fs`) remain strictly pure — `ScrapFactor`, `TransitLeadTimeDays`/`TransitTimeHours`, and future `EvaluationPeriod` boundaries live in BC-owned Tier 3 operational parameter files (not inside `BN-M-001`).
- **Assigned Capacity Derivation:** `TestingCell-1` (`28 × 8 = 224.0 EA / 480 mins`) and `PLANT-MACH-01` (`30 × 8 = 240.0 EA / 480 mins`) were derived directly from their `NominalRunRateUnitsPerHour` over an 8-hour shift (`ResourceGroupId` and `StandardResourceId` left `null`/`None`).
- **V1 Operational Granularity:** `Moq`, `SafetyStockQty`, `LeadTimeDays`, and `PurchasingLeadTimeDays` in `SupplyOperationalParameters.json` are item-level (not per-location); `AvailableCapacity` and `DefaultAllocationRatio` are supplier-level (not per-item-supplier).
- **`S37` `GetLeadTimeStatistics`:** `IsSingleSource = (approvedSuppliersForItem.Length = 1)` and `SupplierReliability = avg HistoricalOTIF` across approved suppliers for the item (returns `DomainError.notFound` if no approved supplier covers the item).
- **`S43` `GetChangeoverMatrix`:** Returns `Matrix = Map.empty` and `DefaultChangeoverHours = res.DefaultChangeoverHours` until item-pair changeover matrices are ratified.
- **Pre-existing `appsettings.json` Mismatch (not silently changed):** `Modules:Supply:DefaultResourceId` is `"WC-ASSEMBLY-LINE-01"` and `Modules:Supply:DefaultSupplierId` is `"SUP-ACME-COMPONENTS"`, which do not match `ReferenceCatalog.json` (`AssemblyLine-1`, `AcmeComponents`). Requires explicit governance decision to align.

---

## Completed in Batch 7a (Notification Fidelity & Fabricated Trigger Hardening)

| BC | Item | Resolution |
| :--- | :--- | :--- |
| **Supply** | `SenseSupplyChanges/Context.fs` | Detached live `createSupplyChangeSensingWorkflow` (`ObservedQuantity = 0.0m`, `UtcNow`, `0.95m`, `"Planned"` fabrication); kept `createNotificationNodeWorkflow` and explicit `Assess`/`Archive` APIs active. |
| **Supply** | `SenseSupplyChanges/Workflows.fs` (`BN-S-080`) | Decodes `SupplyChangeEvent.SupplyChangeAssessmentUpdated` instead of emitting hardcoded strings; `ReferencedEventId = string envelope.EventId`; explicit `Serialization` error on decode failure. |
| **Supply** | `ScheduleProduction/Workflows.fs` (`BN-S-060`) | Decodes `ProductionScheduleEvent.ProductionScheduleActivated` and maps real feasibility, confidence, stability, and hours; explicit `Serialization` error on decode failure. |
| **Supply** | `ManageCapacity`, `ManageInventory`, `PlanSupply`, `CollaborateWithSuppliers` notification nodes | Fail explicitly with `InfrastructureError.Serialization` when published version is missing from aggregate `Versions` (removed `Balanced`/`0.0m`/`1.0m`/`"Published"`/`1` fallbacks; `PublicationOutcome` mapped from real `OverallPublicationOutcome`). |
| **Demand** | `UnderstandDemand/Workflows.fs` (`BN-D-001`) | Fails explicitly with `InfrastructureError.Serialization` when `publishedVerOpt` is `None` (removed `1`/`0`/`true` fallbacks). |

---

## Completed in Batch 5 (2 Ports Resolved + 1 Live Contract Bug Fixed)

| BC | Item | Resolution |
| :--- | :--- | :--- |
| **Promise** | `P7` `GetItemPlanningPriority` | Autonomous local `MailboxProcessor` read model (`createLocalItemPriorityReader`) over `BN-D-020` (`PlanningPriorityChangedNotification`) and `BN-D-017` (`PlanningClassificationChangedNotification`), out-of-order safe via `Timestamp`, cold-start `ReadAll` hydration with explicit error propagation (`Hydrated` flag set only on full `Ok`); returns `Ok None` until `BN-D-020` arrives. Added `ExternalNotifications.{planningClassificationChanged, planningPriorityChanged}` in `Promise/ArsIdentifiers.fs`. |
| **Supply** | `S26` `GetPlanTriggerVersions` | Wired from hoisted `undRepo` (`CurrentPublishedVersion`), autonomous local `BN-D-011` reader (`createLocalForecastVersionReader` with `Hydrated` flag + strict `ReadAll` error propagation), and existing `getPicture scopeId` (`BN-C-001`). |
| **SharedKernel / Supply** | `BN-S-001` Schema Unification | Removed duplicate incompatible `SupplyUnderstandingPublishedNotification` from `Medhavi.Contracts/Supply/SupplyUnderstanding.fs`; widened `SharedKernel` `EvidencePictureVersion` to `int64`; updated `UnderstandSupply/Workflows.fs` to decode `SupplyUnderstandingEvent.SupplyUnderstandingPublished` and compute `MaterialChangeDetected` identically to `Demand/UnderstandDemand/Workflows.fs` (`prev.Interpretation <> cur.Interpretation`), failing on missing published version or decode error. Removed lossy cast in `PlanSupply/Workflows.fs`. |

---

## Completed in Batch 4 (12 Removed + 1 Hardened)

| BC | Item | Resolution |
| :--- | :--- | :--- |
| **Demand** | `D8` `IsHighPriority` | Wired via hoisted `priRepo` (`SE-D-007`); missing / `Unclassified` → `Ok false` (`BR-D-310`); multiple matches → `DomainError.conflict`. |
| **Demand** | `D9` `GetAnalogItem` | Wired via hoisted `segRepo` (`SE-D-005`); latest `LastUpdated` wins; conflicting analogs at same timestamp → `DomainError.conflict`. |
| **Demand** | `GetPictureDemandFacts` | Converted to `TaskResult<PictureFacts, ApplicationError>` propagating `dmRepo.Get` `RepositoryError` (matching `Supply.GetPictureSupplyFacts`). |
| **Demand** | `D2` `GetTotalSeriesCount` | Removed dead field from `DemandPorts` / `Demand/Module.fs` (0 callers; `DemandManagement.Projections.getTotalSeriesCount` preserved). |
| **Supply** | `S1` `IsDuplicate` | Removed dead port (0 callers; `SupplyDataRecord/Capabilities.fs:54` runs `ensureNoDuplicate`). |
| **Supply** | `S4` `GetCorroboratingSignalsCount` | Extended with `excludeSourceId: string` (`BR-S-171` / `PO-S-100`); hoisted `senseRepo`, counts distinct independent `SignalSummary.SourceId`s. |
| **Supply** | `S5` `GetSupplierPortfolio` | Wired via hoisted `supCommitRepo` (`SE-S-050`) + `BN-M-001` `StandardCogs` valuation proxy (fails explicitly if `BN-M-001` or item missing). *(Follow-up: replace `StandardCogs` proxy with contracted PO unit price when ERP price feed exists in Batch 6.)* |
| **Supply** | `S9` `GetPriorActiveScheduleFact` | Wired via hoisted `schedRepo` (`SE-S-070`), reusing `ScheduleProduction.ProductionSchedule.Projection.toActiveScheduleFact`; >1 `Active` → `DomainError.conflict`. |
| **Supply** | `S12` `GetSourceInventoryPositions` | Wired via hoisted `invPosRepo` (`SE-S-030`); omits unassessed locations (never fabricates `0m`), propagates `RepositoryError`. |
| **Supply** | `S13` `IsSupplyPlanPublished` | Wired via hoisted `planRepo` (`SE-S-020`). |
| **Supply** | `S17` `GetPriorPublishedQualityAssessment` | Removed dead port (0 callers across `src/`). |
| **Supply** | `S23` `GetActiveExceptionsForScope` | Wired via hoisted `excRepo` (`SE-S-110`); 1-to-1 field mapping. |
| **Supply** | `S24` `GetScopeItemLocations` | Derived from `BN-C-001` `EnterprisePicture` pinned `recRepo` accepted records (`loadPictureSupplyFacts` shared helper); missing picture → `DomainError.notFound`. |

---

## Batch Roadmap Overview

| Batch | Theme | Primary Owner | Exit Criteria |
| :--- | :--- | :--- | :--- |
| **Batch 5** | **Cross-BC Replicated Read Models (`BN-*` Subscriptions)** | Demand ↔ Supply ↔ Promise | Each consumer BC builds an autonomous local read model fed solely by ratified `Medhavi.SharedKernel.BusinessNotifications` contracts. |
| **Batch 6** | **MasterData / Schema Extensions & ERP Operational Feeds (`O2` + Q2 + Q7 + Batch 4C)** | Human Governance / MasterData / Schema / External ERP | Confirm missing attributes (14 item UoMs, BOM lead time, lane mode/freight/carbon, calendars, purchasing params, ERP/CRM analytics, contracted PO unit prices, and missing aggregate fields/scopes) and wire via ratified contracts — never by bloating `BN-M-001`. |
| **Batch 7** | **Workflows, Spec Collisions & Deferred Features (`Q6a`–`Q6c`, `O3`)** | Architecture / Product Governance | Resolve spec ID collisions, define payload-to-command mappings, re-attach detached workflows, and (separately) ratify Scenario Intelligence (`O3`) and Inventory BC (`BN-I-022`). |

---

## 1. Core Bounded Context (`src/Medhavi.Core/Module.fs`) — 0 Remaining

> **Resolved:** `C1` `MasterData.Item.UnitOfMeasureId` (MasterData Step M1 — `BN-M-001` v2 & `ReferenceCatalog.json`).

### Retained Pending External Subscription (Q6a)

- **`Core/ExceptionManagement/Workflows.fs` → `BN-I-022`:** Explicitly retained per Q6a pending implementation of the future Inventory bounded context (currently 0 publishers in `src/`).

---

## 2. Demand Bounded Context (`src/Medhavi.Demand/Module.fs`) — 1 Remaining

> **Resolved:** `D2`, `D8`, `D9` (Batch 4); `D1`, `D3`–`D7` (`ForecastPublicationSnapshot` + Demand Feeds Wave); `D11`–`D13` (hoisted directly onto `basePorts` in MasterData + Demand Closure Cleanup).

| # | Port Name | Blocker / Why Deferred | Target Batch | Note |
| :--- | :--- | :--- | :--- | :--- |
| D10 | `IsScenarioAdjustmentActive` | `O3` Scenario Intelligence ratification (not yet started; existing spec outdated) | **Batch 7** | Out of current scope |

---

## 3. Promise Bounded Context (`src/Medhavi.Promise/Module.fs`) — 4 Remaining

> **Resolved:** `GetCustomerProfileFact` & `GetCommitmentSummary` (Batch 3); `GetItemPlanningPriority` (`P7`, Batch 5); `GetBomComponentFacts` (`P4`) & `GetTransportationLaneFact` (`P5`) (MasterData Steps M1 + M2).

| # | Port Name | Owner / Blocker | Target Batch |
| :--- | :--- | :--- | :--- |
| P1 | `GetNetworkInventoryFacts` | `BN-S-020` carries status enums only (zero quantities); `BN-I-010` (Inventory BC) has 0 publishers. Needs dedicated snapshot contract or Inventory BC. | **Batch 5/6** |
| P2 | `GetInboundReplenishmentFacts` | `BN-S-040` lacks `DestinationLocation`/`SupplyId`; `BN-S-050` lacks `ItemId`/`LocationId`/`SupplyId`. Needs line-level replenishment contract. | **Batch 5/6** |
| P3 | `GetCapacitySlotFacts` | `BN-S-030` carries status enums only (zero `ShiftDate` / capacity hours). Needs bucket-level capacity contract. | **Batch 5/6** |
| P6 | `GetActiveDisruptionSignals` | `BN-S-080` is not in `SharedKernel` and lacks `PlanningScopeId`, `EstimatedDelayDays`, `AffectedItem`, `AffectedLocation`, `DisruptionType`. | **Batch 5/7** |

---

## 4. Supply Bounded Context (`src/Medhavi.Supply/Module.fs`) — 22 Remaining

### Batch 5 — Cross-BC `BN-*` Replicated Read Models (1 remaining; `S25`, `S26`, `S27` resolved)

| # | Port Name | Upstream BC / Blocker |
| :--- | :--- | :--- |
| S28 | `GetFutureNetGaps` | Blocked on `S36` (`GetItemLocationInventory` on-hand / in-transit / allocated). |

*Note on `S25`: `SE-D-003` (`ForecastPublication`) does not yet carry `ForecastHorizonId` (pending `S29`), so `GetDemandForecast` currently reads the latest published `ForecastPublicationSnapshot` for `PlanningScopeId`.*

### Batch 6 — Schema Extensions & Remaining `O2` Calendars / External Feeds (21 ports; 12 wired in Steps M1 + M2)

#### Reclassified from Batch 4 (15 ports — missing `PlanningScopeId` or required attributes)

| # | Port Name | Missing Field / Schema Gap |
| :--- | :--- | :--- |
| S2 | `GetSupplyChangeAssessments` | `SupplyChangeAssessmentAggregate` lacks `PlanningScopeId`. |
| S3 | `GetBaselineSupplyFact` | Missing `IsCriticalPath`, `BufferDays`. |
| S6 | `GetActiveDisruptionSignals` | `SupplyChangeAssessmentAggregate` is keyed by `MonitoredEntityId`, not `(ItemId, LocationId)`. |
| S7 | `GetPlannedProductionRequirements` | `SupplyPlan` lacks `PlanningPeriodId`, `MaterialAvailableDate`, `ProductionPriority`. |
| S8 | `GetActiveSchedulesForScope` | `ProductionScheduleAggregate` lacks `PlanningScopeId`. |
| S10 | `GetResourceLoadFacts` | `ProductionScheduleAggregate` lacks `DownstreamDependentJobsCount` and committed-vs-planned split. |
| S11 | `GetTransferRequirement` | Lacks `DeploymentPriority`, `IsExpedited`, and `PlannedSupplyOrderId` ↔ `DistributionRequirementId` link. |
| S14 | `GetActiveDistributionRecommendationsForScope` | `DistributionRecommendationAggregate` lacks `PlanningScopeId`. |
| S15 | `GetScopePrerequisites` | `BR-S-260`: 4 of 5 booleans exist locally; `IsEvaluationPeriodComplete` requires `EvaluationPeriod` calendar (`O2`). |
| S16 | `GetDimensionalOutcomesForScope` | Missing external actuals and objective/critical target definitions. |
| S18 | `GetQualityEvaluationContext` | `IsForceMajeure` / `StrategicInvestmentAnnotation` exist only on command input (no owning aggregate). |
| S19 | `GetScopeExceptionPrerequisites` | `BR-S-271`: `SE-S-090` lacks `PlanningScopeId` for scoped prerequisite check. |
| S20 | `GetSupplyChangeEvidence` | Missing `PlanningScopeId` and `StoppageConfirmed`. |
| S21 | `GetQualityEvidence` | Missing `ConsecutiveBreachCount` / `LowestServiceLevel` cross-period contract definition. |
| S22 | `GetOperationalEvidence` | Missing `PlanningScopeId`, `ConsecutiveUnderperformanceMonths`, `IsCriticalEntity` (`SafetyStock` lives on `InventoryPolicyAssignment`). |

#### Remaining `O2` MasterData / Inventory / Calendar Feeds (6 ports)

| # | Port Name | Blocker |
| :--- | :--- | :--- |
| S29 | `ForecastHorizonExists` | `O2` MasterData calendar / horizon ratification (refusing invented horizon list) |
| S30 | `EvaluationPeriodExists` | `O2` MasterData `PlanningPeriod` / `EvaluationPeriod` boundaries (refusing invented dates) |
| S36 | `GetItemLocationInventory` | `O2` MasterData / Inventory fact store |
| S38 | `GetResourceCapacityFacts` | `O2` MasterData shift calendar / outage feed (refusing invented shift hours) |
| S42 | `GetResourceAvailabilityFacts` | `O2` MasterData shift calendar / maintenance window feed (refusing invented shift hours) |
| S44 | `DistributionRequirementExists` | `O2` / `PlanSupply` transfer requirement read model |

---

## 5. Detached Workflow Subscriptions (Batch 7)

### Q6b Option A — 9 Promise No-Op Workflows Detached

1. [Context.fs (AssessPromiseRisk)](file:///e:/achal/Medhavi/src/Medhavi.Promise/AssessPromiseRisk/Context.fs) — `createRiskMonitoringWorkflow`
2. [Context.fs (EstablishCommitments)](file:///e:/achal/Medhavi/src/Medhavi.Promise/EstablishCommitments/Context.fs) — `createCommitmentWorkflow`
3. [Context.fs (EvaluateATP)](file:///e:/achal/Medhavi/src/Medhavi.Promise/EvaluateATP/Context.fs) — `createATPWorkflow`
4. [Context.fs (EvaluateCTP)](file:///e:/achal/Medhavi/src/Medhavi.Promise/EvaluateCTP/Context.fs) — `createCTPWorkflow`
5. [Context.fs (LearnFromPromises)](file:///e:/achal/Medhavi/src/Medhavi.Promise/LearnFromPromises/Context.fs) — `workflows.StartCalibration` (also removed fake `DispatchNotification` field/sink)
6. [Context.fs (ManageBackorders)](file:///e:/achal/Medhavi/src/Medhavi.Promise/ManageBackorders/Context.fs) — `createBackorderWorkflow`
7. [Context.fs (MeasurePerformance)](file:///e:/achal/Medhavi/src/Medhavi.Promise/MeasurePerformance/Context.fs) — `workflows.StartAuditing` (also removed fake `DispatchNotification` field/sink)
8. [Context.fs (ResolveExceptions)](file:///e:/achal/Medhavi/src/Medhavi.Promise/ResolveExceptions/Context.fs) — `createExceptionWorkflow`
9. [Context.fs (UnderstandOrders)](file:///e:/achal/Medhavi/src/Medhavi.Promise/UnderstandOrders/Context.fs) — `createOrderValidationWorkflow`

### Q6b Option A — 2 Supply No-Op Workflows Detached

1. [Context.fs (ManageCapacity)](file:///e:/achal/Medhavi/src/Medhavi.Supply/ManageCapacity/Context.fs) — `createPositionUpdateWorkflow`
2. [Context.fs (ManageInventory)](file:///e:/achal/Medhavi/src/Medhavi.Supply/ManageInventory/Context.fs) — `createPositionUpdateWorkflow`

### Q6c Option A & Batch 7a — 3 Supply Fabricating Trigger Suites Detached (Notification Nodes Kept Intact)

1. [Context.fs (ProcureMaterials)](file:///e:/achal/Medhavi/src/Medhavi.Supply/ProcureMaterials/Context.fs) — `createProcurementRecommendationsWorkflow` and `createProcurementPlanPublicationWorkflow`. Explicit `Create`/`Publish` APIs and `createNotificationNodeWorkflow` remain active.
2. [Context.fs (ScheduleProduction)](file:///e:/achal/Medhavi/src/Medhavi.Supply/ScheduleProduction/Context.fs) — `createScheduleProductionWorkflow` and `createPublishedProductionScheduleWorkflow`. Explicit `Create`/`Publish` APIs and `createNotificationNodeWorkflow` remain active.
3. [Context.fs (SenseSupplyChanges)](file:///e:/achal/Medhavi/src/Medhavi.Supply/SenseSupplyChanges/Context.fs) — `createSupplyChangeSensingWorkflow` (fabricated `0.0m`, `UtcNow`, `0.95m`, `"Planned"`). Explicit `Assess`/`Archive` APIs and `createNotificationNodeWorkflow` remain active.

---

## 6. Specification Collisions & Secondary Backlog Findings

1. **Promise Spec ID Collisions (`Documents/4_Promise Intelligence Specification.md`):**
   - `BN-P-010` is assigned to **both** *Backorder Placement Notification* (L8012) and *ATP Promise Options Generated* (L8941).
   - `BW-P-009` denotes *Confirm Reservation Hold* (L8688) in spec vs. *Risk Monitoring* in code.
   - Must be disambiguated before re-attaching Promise workflows in Batch 7.
2. **`ScheduleProduction/Workflows.fs` `BN-S-060`:** *Resolved in Batch 7a* — now decodes `ProductionScheduleEvent.ProductionScheduleActivated`.
3. **`Supply.GetSupplierPortfolio` (`S5`) Valuation Proxy:**
   - Uses `BN-M-001` `StandardCogs` as standard-cost proxy (consistent with `GetItemValuation`). Replace with contracted PO unit price when external ERP pricing feed is ratified in Batch 6.
4. **Scenario Intelligence (`O3`):**
   - Existing `Documents/4_Scenario Intelligence Specification.md` is outdated; work has not started. Keep `Demand.IsScenarioAdjustmentActive` honestly failing with `UnratifiedDependency`.
5. **`BN-S-080` Contract Location:** Emitter hardcoded fields *resolved in Batch 7a* (`SenseSupplyChanges/Workflows.fs`); migrating `BN-S-080` DTO into `SharedKernel.BusinessNotifications` remains queued with `P6`.
6. **22 Unmigrated `Medhavi.Contracts.Supply.*Notification` DTOs:**
   - Still defined in `Medhavi.Contracts.Supply` instead of `Medhavi.SharedKernel.BusinessNotifications` (only `BN-S-020` and `BN-S-001` have been unified so far). Migrate one contract at a time only when a cross-BC consumer and spec shape are ratified.
7. **Pre-existing `AllocationPool/Capabilities.fs:74-85` Fallbacks:**
   - Retains `Option.defaultValue "Tier 3"`, `Option.defaultValue 0.0m`, and string-tier criticality defaults when `CustomerProfile` / `ItemCost` / `PriorityScore` are absent. Queue for Promise policy governance review.
8. **Pre-existing `LearnFromDemand/Workflows.fs:69` `TrackingSignal` Flattening:** *Resolved in MasterData + Demand Closure Cleanup* (`TrackingSignal: decimal option`; omitted from `SummaryStatistics` when `None`).
