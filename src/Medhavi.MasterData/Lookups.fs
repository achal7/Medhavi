module Medhavi.MasterData.Lookups

open Medhavi.Foundation.Failure

/// Queries an explicit SourceReliability map; returns DomainEntityNotFound for unregistered sources (BR-M-007).
let trySourceReliability (registry: Map<string, decimal>) (source: string) : Result<decimal, ApplicationError> =
    match Map.tryFind source registry with
    | Some score -> Ok score
    | None -> Error(ApplicationError.Domain(DomainError.notFound("DataSource", source)))
