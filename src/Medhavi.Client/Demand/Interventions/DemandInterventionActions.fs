module Medhavi.Client.Demand.Interventions.DemandInterventionActions

open System
open System.Threading.Tasks
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let private resolveImpact (ctx: ActionExecutionContext) : Task<Result<DemandInterventionImpactDto option, string>> =
    task {
        match ActionHandler.trySingleTarget ctx with
        | Some key ->
            match! ctx.Domain.Demand.ModelDemandInterventions.Queries.GetById key with
            | Ok dtoOpt -> return Ok dtoOpt
            | Error err -> return Error err.Message
        | None -> return Ok None
    }

let assessImpact: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.ModelDemandInterventions.Commands
            match! resolveImpact ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            let reqResult: Result<AssessInterventionImpactReq, string> =
                match ctx.Payload with
                | CustomParameters p ->
                    let refOpt =
                        match Map.tryFind "InterventionReference" p with
                        | Some(StringValue r) when not(String.IsNullOrWhiteSpace r) -> Some(r.Trim())
                        | _ -> existingOpt |> Option.map(fun d -> d.InterventionReference)

                    let itemOpt =
                        match Map.tryFind "Item" p with
                        | Some(StringValue i) when not(String.IsNullOrWhiteSpace i) -> Some(i.Trim())
                        | _ -> existingOpt |> Option.map(fun d -> d.Item)

                    let locOpt =
                        match Map.tryFind "Location" p with
                        | Some(StringValue l) when not(String.IsNullOrWhiteSpace l) -> Some(l.Trim())
                        | _ -> existingOpt |> Option.map(fun d -> d.Location)

                    let typeOpt =
                        match Map.tryFind "InterventionType" p with
                        | Some(StringValue t) when not(String.IsNullOrWhiteSpace t) -> Some(t.Trim())
                        | _ -> None

                    let magOpt =
                        match Map.tryFind "InterventionMagnitude" p with
                        | Some(DecimalValue m) -> Some m
                        | Some(IntValue i) -> Some(decimal i)
                        | _ -> None

                    let startOpt =
                        match Map.tryFind "TemporalValidityStart" p with
                        | Some(DateTimeValue d) -> Some d
                        | _ -> existingOpt |> Option.map(fun d -> d.TemporalValidityStart)

                    let endOpt =
                        match Map.tryFind "TemporalValidityEnd" p with
                        | Some(DateTimeValue d) -> Some d
                        | _ -> existingOpt |> Option.map(fun d -> d.TemporalValidityEnd)

                    let baselineOpt =
                        match Map.tryFind "BaselineDemand" p with
                        | Some(DecimalValue b) when b > 0.0m -> Some b
                        | _ -> None

                    match refOpt, itemOpt, locOpt, typeOpt, magOpt, startOpt, endOpt with
                    | Some refId, Some item, Some loc, Some iType, Some mag, Some vStart, Some vEnd ->
                        let impactId =
                            match existingOpt with
                            | Some dto -> dto.ImpactId
                            | None ->
                                ActionHandler.trySingleTarget ctx
                                |> Option.defaultValue ($"IMP-{refId}-{item}")

                        Ok
                            { ImpactId = impactId
                              InterventionReference = refId
                              Item = item
                              Location = loc
                              InterventionType = iType
                              InterventionMagnitude = mag
                              TemporalValidityStart = vStart
                              TemporalValidityEnd = vEnd
                              HistoricalPairs = []
                              BaselineDemand = baselineOpt }
                    | _ ->
                        Error
                            "InterventionReference, Item, Location, InterventionType, InterventionMagnitude, and Temporal Validity window are required."
                | _ -> Error "Intervention parameters must be provided via the assessment form."

            match reqResult with
            | Error msg -> return Error msg
            | Ok req ->
                match! api.AssessImpact req with
                | Ok dto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Intervention impact assessed for '{dto.ImpactId}': Assessed Lift is +{dto.AssessedDemandLift:F1} ({dto.LiftConfidence:P1} confidence).",
                                [ DemandInterventionGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let publishImpact: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.ModelDemandInterventions.Commands
            match! resolveImpact ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            match existingOpt with
            | None -> return Error "Select a Demand Intervention Impact row to publish."
            | Some dto ->
                let req: PublishInterventionImpactReq = { ImpactId = dto.ImpactId }

                match! api.PublishImpact req with
                | Ok pubDto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Demand intervention impact '{pubDto.ImpactId}' published as authoritative (Version {pubDto.Version}).",
                                [ DemandInterventionGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let all: (ActionDefId * ActionHandler) list =
    [ DemandInterventionGrid.DemandInterventionActions.assessImpact.Id, assessImpact
      DemandInterventionGrid.DemandInterventionActions.publishImpact.Id, publishImpact ]
