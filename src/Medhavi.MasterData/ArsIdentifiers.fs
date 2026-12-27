/// Canonical ARS identifiers for Medhavi.MasterData (Domain Code M, O2 ratified).
module Medhavi.MasterData.ArsIdentifiers

open Medhavi.Foundation.Contracts.ArsArtifact

let domain = "M"

module Capabilities =
    let manageReferenceStandards =
        ofCapability "CA-M-001" "Load, validate, and govern Tier 1 Enterprise Reference Standards"

    let manageEnterpriseMasterData =
        ofCapability "CA-M-002" "Load, validate, and govern Tier 2 Enterprise-Governed Master Data"

    let publishMasterDataCatalog =
        ofCapability "CA-M-003" "Validate, version, publish, and serve authoritative Master Data catalog snapshots"

    let governDataSourceTrust =
        ofCapability "CA-M-004" "Govern data source reliability ratings and provenance"

module Responsibilities =
    let governReferenceStandard =
        ofResponsibility "CR-M-001" "Admit, update, deprecate, or retire a reference standard"

    let governMasterDataEntity =
        ofResponsibility "CR-M-002" "Register, update, deactivate, or retire a master data entity"

    let validateAndPublishCatalog =
        ofResponsibility "CR-M-003" "Validate and publish an immutable MasterDataCatalogSnapshot"

    let serveCatalogQueries =
        ofResponsibility "CR-M-004" "Serve read-only Master Data catalog queries"

    let registerDataSourceReliability =
        ofResponsibility "CR-M-005" "Register or update data source reliability"

module Decisions =
    let validateCatalogSnapshot =
        ofDecision "DE-M-001" "Validate raw Tier 1, Tier 2, and DataSource records into a ValidatedCatalog or errors"

    let evaluateLifecycleTransition =
        ofDecision "DE-M-002" "Evaluate whether a lifecycle state transition is permitted"

    let evaluatePublicationMateriality =
        ofDecision "DE-M-003" "Determine whether a validated snapshot differs materially from the last published snapshot"

module Rules =
    let semanticInvariant =
        ofRule "BR-M-001" "Every Tier 1, Tier 2, and DataSource record must satisfy Medhavi.SemanticModel validation"

    let uniqueIdentifier =
        ofRule "BR-M-002" "Identifiers must be globally unique within their entity type across the loaded catalog"

    let referentialIntegrity =
        ofRule "BR-M-003" "All foreign-key references must resolve to an existing record in the snapshot"

    let bomAcyclicity =
        ofRule "BR-M-004" "Active BillOfMaterials graphs must be acyclic with positive component quantities"

    let distinctLaneLocations =
        ofRule "BR-M-005" "TransportationLane origin and destination locations must be distinct"

    let lifecycleTransition =
        ofRule "BR-M-006" "Lifecycle transitions must comply strictly with SemanticModel transition rules"

    let sourceReliabilityRange =
        ofRule "BR-M-007" "DataSource reliability must be in [0.0, 1.0]; unknown sources fail explicitly"

    let requiredSourceAvailable =
        ofRule "BR-M-008" "Missing, unreadable, or malformed required source documents fail startup explicitly"

module Policies =
    let catalogValidationStrictness =
        ofPolicy "PO-M-001" "Catalog Validation Strictness Policy"

    let catalogPublication =
        ofPolicy "PO-M-002" "Catalog Publication Policy"

module Algorithms =
    let contentFingerprint =
        ofBusinessAlgorithm "BA-M-001" "Deterministic canonical SHA-256 content fingerprint over validated catalog"

    let bomAcyclicityCheck =
        ofBusinessAlgorithm "BA-M-002" "Pure DFS cycle detection over active BillOfMaterials parent-to-component edges"

module Events =
    let referenceStandardChanged =
        ofEnterpriseEvent "EV-M-001" "Reference Standard Admitted or Transitioned"

    let masterDataEntityChanged =
        ofEnterpriseEvent "EV-M-002" "Master Data Entity Registered or Transitioned"

    let catalogSnapshotValidated =
        ofEnterpriseEvent "EV-M-003" "Catalog Snapshot Validated"

    let catalogSnapshotRejected =
        ofEnterpriseEvent "EV-M-004" "Catalog Snapshot Rejected"

    let catalogSnapshotPublished =
        ofEnterpriseEvent "EV-M-005" "Catalog Snapshot Published"

    let dataSourceReliabilityUpdated =
        ofEnterpriseEvent "EV-M-006" "Data Source Reliability Registered or Updated"

module Notifications =
    let catalogPublished =
        ofBusinessNotification "BN-M-001" "Master Data Catalog Snapshot Published Notification"

    let referenceStandardChanged =
        ofBusinessNotification "BN-M-002" "Reference Standard Changed Notification"

    let masterDataEntityChanged =
        ofBusinessNotification "BN-M-003" "Master Data Entity Changed Notification"

    let dataSourceReliabilityUpdated =
        ofBusinessNotification "BN-M-004" "Data Source Reliability Updated Notification"

module Workflows =
    let manageReferenceStandards = ofBusinessWorkflow "BW-M-001" "Manage Reference Standards"
    let manageMasterDataEntities = ofBusinessWorkflow "BW-M-002" "Manage Master Data Entities"
    let publishCatalogSnapshot = ofBusinessWorkflow "BW-M-003" "Validate and Publish Catalog Snapshot"
    let serveCatalogQueries = ofBusinessWorkflow "BW-M-004" "Serve Catalog Queries"
    let governDataSources = ofBusinessWorkflow "BW-M-005" "Govern Data Source Trust Registry"

module FunctionalSpecs =
    let loadReferenceStandards = ofFunctionalSpecification "FS-M-001" "Load and validate Tier 1 Reference Standards"
    let loadMasterDataEntities = ofFunctionalSpecification "FS-M-002" "Load and validate Tier 2 Master Data entities"
    let publishSnapshot = ofFunctionalSpecification "FS-M-003" "Validate, check materiality, commit events, emit BN-M-001"
    let queryCatalog = ofFunctionalSpecification "FS-M-004" "Serve read-only catalog queries"
    let loadDataSources = ofFunctionalSpecification "FS-M-005" "Load and validate DataSource reliability records"
