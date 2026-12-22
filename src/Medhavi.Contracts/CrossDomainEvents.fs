/// Cross-domain event type constants for envelope routing
/// These strings are used in Envelope.EventType for inter-domain communication
module Medhavi.Contracts.CrossDomainEvents

// Demand domain notifications consumed by Core
let demandExceptionEvidence = "BN-D-022"
let demandUnderstandingPublished = "BN-D-001"
let demandObservationQuarantined = "BN-D-002"
let demandObservationRejected = "BN-D-003"

// Supply domain notifications consumed by Core (aligned with Documents/4_Supply Intelligence Specification.md & 4_Core Domain Specification.md)
let supplyExceptionEvidence = "BN-S-101"
let supplyUnderstandingPublished = "BN-S-001"
let supplyPlanPublished = "BN-S-010"

// Inventory domain notifications consumed by Core
let inventoryExceptionEvidence = "BN-I-022"
let inventorySnapshotPublished = "BN-I-010"

// Core domain notifications published to other domains (aligned with Documents/4_Core Domain Specification.md)
let exceptionRegistered = "BN-C-002"
let exceptionResolved = "BN-C-003"
let enterprisePicturePublished = "BN-C-001"
