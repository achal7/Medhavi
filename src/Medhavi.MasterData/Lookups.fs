module Medhavi.MasterData.Lookups

open System.Threading.Tasks
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel

/// Queries an explicit SourceReliability map; returns DomainEntityNotFound for unregistered sources (BR-M-007).
let trySourceReliability (registry: Map<string, decimal>) (source: string) : Result<decimal, ApplicationError> =
    match Map.tryFind source registry with
    | Some score -> Ok score
    | None -> Error(ApplicationError.Domain(DomainError.notFound("DataSource", source)))

/// Commercial weights require explicit governed ERP/CRM analytics records (no .Contains heuristics).
let getRevenueContribution (_entityType: string) (_entityId: string) : Task<decimal option> = Task.FromResult None

let getStrategicImportance (_entityType: string) (_entityId: string) : Task<decimal option> = Task.FromResult None

let getRiskExposure (_entityType: string) (_entityId: string) : Task<decimal option> = Task.FromResult None

let getContractualObligation (_entityType: string) (_entityId: string) : Task<decimal option> = Task.FromResult None

/// Tier 4 pure temporal span calculation (not stored reference data).
let getExpectedDataCount (_seriesKey: string) (fromTime: Timestamp) (toTime: Timestamp) : Task<int> =
    task {
        let span = (Timestamp.value toTime) - (Timestamp.value fromTime)
        return max 1 (int span.TotalDays)
    }
