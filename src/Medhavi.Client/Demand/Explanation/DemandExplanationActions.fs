module Medhavi.Client.Demand.Explanation.DemandExplanationActions

open System
open System.Threading.Tasks
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let private resolveExplanation (ctx: ActionExecutionContext) : Task<Result<DemandExplanationDto option, string>> =
    task {
        match ActionHandler.trySingleTarget ctx with
        | Some key ->
            match! ctx.Domain.Demand.ExplainDemand.Queries.GetById key with
            | Ok dtoOpt -> return Ok dtoOpt
            | Error err -> return Error err.Message
        | None -> return Ok None
    }

let establishExplanation: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.ExplainDemand.Commands
            match! resolveExplanation ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            let reqResult: Result<EstablishDemandExplanationReq, string> =
                match existingOpt with
                | Some dto ->
                    let whatIf =
                        match ctx.Payload with
                        | CustomParameters p ->
                            match Map.tryFind "WhatIfAssumption" p with
                            | Some(StringValue w) when not(String.IsNullOrWhiteSpace w) -> Some(w.Trim())
                            | _ -> dto.WhatIfAssumption
                        | _ -> dto.WhatIfAssumption

                    Ok
                        {
                            ExplainedArtifactType = dto.ExplainedArtifactType
                            ExplainedArtifactId = dto.ExplainedArtifactId
                            Version = dto.Version
                            TemplateVersion = Some dto.TemplateVersion
                            WhatIfAssumption = whatIf
                            EvidenceRefs = []
                        }
                | None ->
                    match ctx.Payload with
                    | CustomParameters p ->
                        let aTypeOpt =
                            match Map.tryFind "ExplainedArtifactType" p with
                            | Some(StringValue t) when not(String.IsNullOrWhiteSpace t) -> Some(t.Trim())
                            | _ -> None

                        let aIdOpt =
                            match Map.tryFind "ExplainedArtifactId" p with
                            | Some(StringValue i) when not(String.IsNullOrWhiteSpace i) -> Some(i.Trim())
                            | _ -> ActionHandler.trySingleTarget ctx

                        let whatIf =
                            match Map.tryFind "WhatIfAssumption" p with
                            | Some(StringValue w) when not(String.IsNullOrWhiteSpace w) -> Some(w.Trim())
                            | _ -> None

                        match aTypeOpt, aIdOpt with
                        | Some aType, Some aId ->
                            Ok
                                {
                                    ExplainedArtifactType = aType
                                    ExplainedArtifactId = aId
                                    Version = 1
                                    TemplateVersion = Some "v1.0"
                                    WhatIfAssumption = whatIf
                                    EvidenceRefs = []
                                }
                        | _ -> Error "ExplainedArtifactType and ExplainedArtifactId are required to establish an explanation."
                    | _ -> Error "Select an existing explanation row or specify ExplainedArtifactType and ExplainedArtifactId."

            match reqResult with
            | Error msg -> return Error msg
            | Ok req ->
                match! api.EstablishExplanation req with
                | Ok dto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Demand explanation established for '{dto.ExplainedArtifactType}:{dto.ExplainedArtifactId}' (Explainability Score: {dto.ExplainabilityScore:P1}).",
                                [ DemandExplanationGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let all: (ActionDefId * ActionHandler) list =
    [
        DemandExplanationGrid.DemandExplanationActions.establishExplanation.Id, establishExplanation
    ]
