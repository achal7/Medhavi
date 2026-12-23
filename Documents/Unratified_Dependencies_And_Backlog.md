# Unratified Dependencies & Hardening Backlog (Batches 5–7)

> **Status:** Active persistent register updated at the conclusion of **Batch 5 (Partial — Contract-Ready Ports)** (Gates A–E).
> **Rule:** Every entry below fails honestly with `InfrastructureError.UnratifiedDependency` (`isRetryable = false`, `ErrorCodes.OtherInfra`), or is explicitly detached from live event subscriptions, so zero fabricated defaults, silent empty collections, or DLQ-polluting no-op handlers execute in production.

---

## Summary Counts (Post Batch 5)

| Bounded Context | `UnratifiedDependency` Definitions | Overridden Locally | Active Fail-Honest Ports | Detached Workflow Subscriptions |
| :--- | ---: | ---: | ---: | ---: |
| **Core** | 1 | 0 | 1 | 0 (`BN-I-022` retained pending Inventory BC — Q6a) |
| **Demand** | 10 | 3 (`+1` partial fallback) | 6 (+ `GetBaseline` fallback) | 0 |
| **Promise** | 6 *(was 7)* | 0 | 6 | 9 (Q6b) |
| **Supply** | 36 | 0 | 36 | 5 *(was 4: 2 no-op Q6b + 3 `Default*`/fabricating)* |
| **Total** | **53** | **3 (+1 partial)** | **49 (+1 partial)** | **14 *(was 13)*** |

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

## 1. Core Bounded Context (`src/Medhavi.Core/Module.fs`)

| # | Dependency Identifier | Location | Blocker | Target Batch |
| :--- | :--- | :--- | :--- | :--- |
| C1 | `MasterData.Item.UnitOfMeasureId` | [Module.fs](file:///e:/achal/Medhavi/src/Medhavi.Core/Module.fs#L195) | Q7 Option B: `UnitOfMeasure` is absent from `src/Medhavi.Nexus/Data/ReferenceCatalog.json` for all 14 items. Authoritative human governance confirmation required before wiring (refusing fabricated `"EA"`). | **Batch 6** |

### Retained Pending External Subscription (Q6a)

- **`Core/ExceptionManagement/Workflows.fs` → `BN-I-022`:** Explicitly retained per Q6a pending implementation of the future Inventory bounded context (currently 0 publishers in `src/`).

---

## 2. Demand Bounded Context (`src/Medhavi.Demand/Module.fs`) — 10 Remaining

| # | Port Name | Blocker / Why Deferred | Target Batch | Note |
| :--- | :--- | :--- | :--- | :--- |
| D1 | `GetHistoricalDemands` | `SemanticModel.Demand` holds open orders with future `NeedWindow`, not historical observations or `PlanningScopeId`. Needs time-series historical index. | **Batch 6** | Deferred from Batch 4 (4B) |
| D3 | `GetRevenueContribution` | External ERP/CRM analytics feed (`4_MasterData_Specification §1.3`) | **Batch 6** | External feed |
| D4 | `GetStrategicImportance` | External ERP/CRM analytics feed (`4_MasterData_Specification §1.3`) | **Batch 6** | External feed |
| D5 | `GetRiskExposure` | External ERP/CRM analytics feed (`4_MasterData_Specification §1.3`) | **Batch 6** | External feed |
| D6 | `GetContractualObligation` | External ERP/CRM analytics feed (`4_MasterData_Specification §1.3`) | **Batch 6** | External feed |
| D7 | `GetBaseline` | `DemandManagement.Projection.getBaseline` defaults to `PlanningScopeId.defaultScopeId`; keep `basePorts.GetBaseline` fail-honest until scoped baseline read model exists. | **Batch 6** | Overridden on `enrichedPorts`; hits `basePorts` only when `< 2` accepted obs exist. |
| D10 | `IsScenarioAdjustmentActive` | `O3` Scenario Intelligence ratification (not yet started; existing spec outdated) | **Batch 7** | Out of current scope |
| D11 | `TryGetLatestForecastAgeHours` | Demand forecast age read model | **Batch 5/6** | Overridden on `sensePorts` via `forecastCtx.Queries.GetAll()`. |
| D12 | `TryEstimateRefreshWapeImprovement` | Demand refresh WAPE estimator read model | **Batch 5/6** | Overridden on `sensePorts` via `evaluateCtx.Queries.GetAll()`. |
| D13 | `GetPublishedInterventions` | Demand published interventions read model | **Batch 5/6** | Overridden on `forecastPorts` via `interventionCtx.Queries.GetAll()`. |

---

## 3. Promise Bounded Context (`src/Medhavi.Promise/Module.fs`) — 6 Remaining

> **Resolved:** `GetCustomerProfileFact` & `GetCommitmentSummary` (Batch 3); `GetItemPlanningPriority` (`P7`, Batch 5).

| # | Port Name | Owner / Blocker | Target Batch |
| :--- | :--- | :--- | :--- |
| P1 | `GetNetworkInventoryFacts` | `BN-S-020` carries status enums only (zero quantities); `BN-I-010` (Inventory BC) has 0 publishers. Needs dedicated snapshot contract or Inventory BC. | **Batch 5/6** |
| P2 | `GetInboundReplenishmentFacts` | `BN-S-040` lacks `DestinationLocation`/`SupplyId`; `BN-S-050` lacks `ItemId`/`LocationId`/`SupplyId`. Needs line-level replenishment contract. | **Batch 5/6** |
| P3 | `GetCapacitySlotFacts` | `BN-S-030` carries status enums only (zero `ShiftDate` / capacity hours). Needs bucket-level capacity contract. | **Batch 5/6** |
| P4 | `GetBomComponentFacts` | Q2 Option A: `MasterDataBomEdgeSnapshot` lacks `LeadTimeDays` (stopped hardcoding `0`). Needs authoritative Supply/MasterData owner. | **Batch 6** |
| P5 | `GetTransportationLaneFact` | Q2 Option A: `MasterDataLaneSnapshot` lacks `FulfillmentMode`, `FreightCostPerUnit`, `CarbonEmissionsKgPerUnit`. | **Batch 6** |
| P6 | `GetActiveDisruptionSignals` | `BN-S-080` is not in `SharedKernel`, emits hardcoded strings in `SenseSupplyChanges/Workflows.fs:86-98`, and lacks `PlanningScopeId`, `EstimatedDelayDays`, `AffectedItem`, `AffectedLocation`, `DisruptionType`. | **Batch 5/7** |

---

## 4. Supply Bounded Context (`src/Medhavi.Supply/Module.fs`) — 36 Remaining

### Batch 5 — Cross-BC `BN-*` Replicated Read Models (3 remaining; `S26` resolved)

| # | Port Name | Upstream BC / Blocker |
| :--- | :--- | :--- |
| S25 | `GetDemandForecast` | `BN-D-011` is header-only (`LineCount: int`, zero forecast lines). Needs `ForecastPublicationSnapshot` stream contract (and ratified `PeriodBucket`/`NeedDate` mapping). |
| S27 | `GetDemandStatistics` | Zero `BN-D-*` notifications publish `AverageDemand`/`DemandStdDev`/`ObservationCount` (rejected computing naive stats from `BN-D-006`). Blocked on `S25` or Demand-owned stats contract. |
| S28 | `GetFutureNetGaps` | Blocked on both `S25` (forecast lines) and `S36` (on-hand / scheduled receipts) + `PlanningNetting` read model. |

### Batch 6 — Schema Extensions & `O2` MasterData / ERP Operational Feeds (33 ports)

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

#### `O2` MasterData / ERP Operational Feeds (18 ports)

| # | Port Name | Blocker |
| :--- | :--- | :--- |
| S29 | `ForecastHorizonExists` | `O2` MasterData ratification |
| S30 | `EvaluationPeriodExists` | `O2` MasterData ratification |
| S31 | `GetBomComponents` | Q2 Option A: `MasterDataBomEdgeSnapshot` lacks `ProductionLeadTimeDays` |
| S32 | `GetResourceCapacity` | `O2` MasterData ratification |
| S33 | `GetSourcingAllocations` | Sourcing allocation / vendor split read model |
| S34 | `GetLeadTimeDays` | `O2` MasterData ratification |
| S35 | `GetSafetyStockBuffer` | `O2` MasterData / InventoryPolicy read model |
| S36 | `GetItemLocationInventory` | `O2` MasterData / Inventory fact store |
| S37 | `GetLeadTimeStatistics` | `O2` MasterData / Supplier telemetry |
| S38 | `GetResourceCapacityFacts` | `O2` MasterData ratification |
| S39 | `GetSupplierTelemetry` | Supplier telemetry / ERP performance feed |
| S40 | `GetItemPurchasingParameters` | `O2` MasterData / ERP item purchasing parameters |
| S41 | `GetCandidateSuppliers` | `O2` MasterData / approved vendor list read model |
| S42 | `GetResourceAvailabilityFacts` | `O2` MasterData / maintenance window read model |
| S43 | `GetChangeoverMatrix` | `O2` MasterData ratification |
| S44 | `DistributionRequirementExists` | `O2` / `PlanSupply` transfer requirement read model |
| S45 | `GetCandidateTransportationLanes` | `O2` MasterData lane capacity/transit read model |
| S46 | `GetDockCapacity` | `O2` MasterData / WMS dock capacity read model |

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
8. **Pre-existing `LearnFromDemand/Workflows.fs:69` `TrackingSignal` Flattening:**
   - Flattens `TrackingSignal: decimal option` with `Option.defaultValue 0.0m` (making "uncomputed" appear as zero bias). Queue for DTO widening (`decimal option`) review.
