/// Tier-3 interim Entity Business Attributes document loader, validator, and lookup for Medhavi.Demand.
/// Note: Owned outside BN-M-001 pending a ratified upstream ERP/CRM analytics contract (4_MasterData_Specification.md:61).
module Medhavi.Demand.EntityBusinessAttributes

open System
open Medhavi.Common
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel

type BusinessAttributeEntity =
    | Item
    | Customer

    member this.AsString =
        match this with
        | Item -> "Item"
        | Customer -> "Customer"

    static member TryParse(raw: string) : Result<BusinessAttributeEntity, string> =
        let normalized = if isNull raw then "" else raw.Trim()

        match normalized with
        | "Item" -> Ok Item
        | "Customer" -> Ok Customer
        | other -> Error $"Unsupported EntityType '{other}' for business attributes (expected 'Item' or 'Customer')."

type RawRecord =
    {
        EntityType: string
        EntityId: string
        RevenueContribution: decimal
        StrategicImportance: decimal
        RiskExposure: decimal
        ContractualObligation: decimal
    }

type RawDocument =
    {
        SourceSystem: string
        AsOfUtc: DateTimeOffset
        Records: RawRecord list
    }

type ValidatedDocument =
    {
        SourceSystem: string
        AsOfUtc: DateTimeOffset
        RecordsByKey: Map<BusinessAttributeEntity * string, RawRecord>
    }

let private validateCanonicalId (entityType: BusinessAttributeEntity) (rawId: string) =
    match entityType with
    | Item -> ItemId.create rawId |> Result.map ItemId.value
    | Customer -> CustomerId.create rawId |> Result.map CustomerId.value

let validate (doc: RawDocument) : Result<ValidatedDocument, string list> =
    if isNull(box doc) then
        Error [ "EntityBusinessAttributes document cannot be null." ]
    else
        let blankErr =
            if String.IsNullOrWhiteSpace doc.SourceSystem then
                [ "SourceSystem cannot be empty." ]
            else
                []

        let dateErr =
            if doc.AsOfUtc = DateTimeOffset.MinValue then
                [ "AsOfUtc is missing or invalid." ]
            elif doc.AsOfUtc.Offset <> TimeSpan.Zero then
                [ $"AsOfUtc must be UTC (offset +00:00), got {doc.AsOfUtc:O}." ]
            else
                []

        let recordsNullErr =
            if isNull(box doc.Records) then
                [ "Records section is missing or null." ]
            else
                []

        if not(List.isEmpty recordsNullErr) then
            Error(blankErr @ dateErr @ recordsNullErr)
        else
            let nullRowErrs =
                doc.Records
                |> List.mapi(fun i r -> (i, r))
                |> List.choose(fun (i, r) ->
                    if isNull(box r) then
                        Some $"EntityBusinessAttributes[{i}]: Record cannot be null."
                    else
                        None)

            if not(List.isEmpty nullRowErrs) then
                Error(blankErr @ dateErr @ nullRowErrs)
            else
                let normalized =
                    doc.Records
                    |> List.map(fun r ->
                        let entityTypeRes = BusinessAttributeEntity.TryParse r.EntityType
                        let entityIdTrimmed = if isNull r.EntityId then "" else r.EntityId.Trim()

                        let canonicalIdRes =
                            entityTypeRes
                            |> Result.bind(fun et ->
                                validateCanonicalId et entityIdTrimmed |> Result.mapError(fun e -> $"%A{e}"))

                        (r, entityTypeRes, entityIdTrimmed, canonicalIdRes))

                let dupErrors =
                    normalized
                    |> List.choose(fun (_, etRes, _, cidRes) ->
                        match etRes, cidRes with
                        | Ok et, Ok cid -> Some(et, cid)
                        | _ -> None)
                    |> List.countBy id
                    |> List.choose(fun ((et, eid), count) ->
                        if count > 1 then
                            Some $"Duplicate EntityBusinessAttributes key '({et.AsString}, {eid})' ({count} occurrences)."
                        else
                            None)

                let rowErrors =
                    normalized
                    |> List.collect(fun (r, etRes, eid, cidRes) ->
                        let etLabel =
                            match etRes with
                            | Ok et -> et.AsString
                            | Error _ -> if isNull r.EntityType then "" else r.EntityType.Trim()

                        let p = $"EntityBusinessAttributes ({etLabel}, {eid})"

                        let keyErrs =
                            match etRes, cidRes with
                            | Error msg, _ -> [ $"{p}: {msg}" ]
                            | Ok et, Error err -> [ $"{p}: Invalid {et.AsString}Id: {err}" ]
                            | Ok _, Ok _ -> []

                        keyErrs
                        @ [
                            if r.RevenueContribution < 0m then
                                yield $"{p}: RevenueContribution must be >= 0, got {r.RevenueContribution}."
                            if r.StrategicImportance < 0m || r.StrategicImportance > 10m then
                                yield $"{p}: StrategicImportance must be in [0, 10], got {r.StrategicImportance}."
                            if r.RiskExposure < 0m || r.RiskExposure > 10m then
                                yield $"{p}: RiskExposure must be in [0, 10], got {r.RiskExposure}."
                            if r.ContractualObligation < 0m || r.ContractualObligation > 10m then
                                yield $"{p}: ContractualObligation must be in [0, 10], got {r.ContractualObligation}."
                        ])

                let allErrors = blankErr @ dateErr @ dupErrors @ rowErrors

                if not(List.isEmpty allErrors) then
                    Error allErrors
                else
                    let recordsByKey =
                        normalized
                        |> List.choose(fun (r, etRes, _, cidRes) ->
                            match etRes, cidRes with
                            | Ok et, Ok cid ->
                                Some(
                                    (et, cid),
                                    { r with
                                        EntityType = et.AsString
                                        EntityId = cid
                                    }
                                )
                            | _ -> None)
                        |> Map.ofList

                    Ok
                        {
                            SourceSystem = doc.SourceSystem.Trim()
                            AsOfUtc = doc.AsOfUtc
                            RecordsByKey = recordsByKey
                        }

let decodeAndValidate (documentKey: string) (rawJson: string) : Result<ValidatedDocument, string list> =
    match Medhavi.Foundation.Codec.json<RawDocument>.Decode rawJson with
    | Error decErr -> Error [ $"Invalid JSON in '{documentKey}': {decErr}" ]
    | Ok parsed -> validate parsed

/// Asymmetric lookup: missing in BN-M-001 returns NotFound; present in BN-M-001 but absent here returns Ok None (BR-D-310).
let lookup
    (requireMasterData: unit -> TaskResult<ExternalReadModels.MasterDataRefSlice, ApplicationError>)
    (bizAttrs: ValidatedDocument)
    (selector: RawRecord -> decimal)
    (rawEntityType: string)
    (rawEntityId: string)
    : TaskResult<decimal option, ApplicationError> =
    taskResult {
        match BusinessAttributeEntity.TryParse rawEntityType with
        | Error msg -> return! TaskResult.fail(ApplicationError.Domain(DomainError.validation msg))
        | Ok entityType ->
            let! (slice: ExternalReadModels.MasterDataRefSlice) = requireMasterData()

            let! canonicalKey, exists =
                match entityType with
                | Item ->
                    ItemId.create rawEntityId
                    |> Result.map(fun id -> (ItemId.value id, Set.contains id slice.Items))
                    |> Result.mapError(fun e ->
                        ApplicationError.validation [ ("entityId", $"Invalid ItemId '{rawEntityId}': %A{e}") ])
                    |> TaskResult.ofResult
                | Customer ->
                    CustomerId.create rawEntityId
                    |> Result.map(fun id -> (CustomerId.value id, Set.contains id slice.Customers))
                    |> Result.mapError(fun e ->
                        ApplicationError.validation [ ("entityId", $"Invalid CustomerId '{rawEntityId}': %A{e}") ])
                    |> TaskResult.ofResult

            if not exists then
                return!
                    TaskResult.fail(ApplicationError.Domain(DomainError.notFound(entityType.AsString, canonicalKey)))
            else
                return Map.tryFind (entityType, canonicalKey) bizAttrs.RecordsByKey |> Option.map selector
    }
