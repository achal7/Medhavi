module Medhavi.MasterData.Lookups

open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.MasterData.Types

/// Queries an explicit DataSource registry; returns NotFound for unregistered sources (BR-M-007)
/// and Conflict for Inactive/Retired sources.
let trySourceReliability
    (registry: Map<string, ValidatedDataSource>)
    (source: string)
    : Result<decimal, ApplicationError> =
    match Map.tryFind source registry with
    | None -> Error(ApplicationError.Domain(DomainError.notFound("DataSource", source)))
    | Some ds when ds.State <> DataSourceState.Active ->
        Error(
            ApplicationError.Domain(
                DomainError.conflict $"DataSource '{source}' is not Active (State = '{DataSourceState.toString ds.State}')."
            )
        )
    | Some ds -> Ok ds.Reliability
