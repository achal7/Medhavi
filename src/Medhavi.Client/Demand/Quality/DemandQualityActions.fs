module Medhavi.Client.Demand.Quality.DemandQualityActions

open System
open System.Threading.Tasks
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let private resolveAssessment (ctx: ActionExecutionContext) : Task<Result<ForecastQualityAssessmentDto option, string>> =
    task {
        match ActionHandler.trySingleTarget ctx with
        | Some key ->
            match! ctx.Domain.Demand.EvaluateDemandQuality.Queries.GetById key with
            | Ok dtoOpt -> return Ok dtoOpt
            | Error err -> return Error err.Message
        | None -> return Ok None
    }

let evaluateQuality: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.EvaluateDemandQuality.Commands
            match! resolveAssessment ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            let scopeIdOpt =
                match existingOpt with
                | Some dto -> Some dto.ScopeId
                | None ->
                    match ctx.Payload with
                    | CustomParameters p ->
                        match Map.tryFind "ScopeId" p with
                        | Some(StringValue s) when not(String.IsNullOrWhiteSpace s) -> Some(s.Trim())
                        | _ -> ctx.PlanningContext.ScopeId
                    | _ -> ctx.PlanningContext.ScopeId

            match scopeIdOpt with
            | None -> return Error "No planning scope selected or active in PlanningContext for quality evaluation."
            | Some scopeId ->
                let! allPubs = ctx.Domain.Demand.ForecastDemand.Queries.GetAll()
                let! allObs = ctx.Domain.Demand.UnderstandDemand.Observation.Queries.GetAll()

                let acceptedObs =
                    allObs
                    |> List.filter(fun o -> o.LifecycleState = "Accepted")

                let matchingPubOpt =
                    allPubs
                    |> List.filter(fun p -> p.PlanningScopeId = scopeId && not(List.isEmpty p.Lines))
                    |> List.sortByDescending(fun p -> p.PublicationTime |> Option.defaultValue p.HorizonStart)
                    |> List.tryHead

                let obsBySeriesDay =
                    acceptedObs
                    |> List.groupBy(fun o -> (o.Item, o.Location, o.BusinessTime.Date))
                    |> List.map(fun (k, grp) -> k, grp |> List.sumBy(fun o -> o.Quantity))
                    |> Map.ofList

                let matchedPairs, periodStart, periodEnd, pubIdOpt, completenessPct =
                    match matchingPubOpt with
                    | Some pub ->
                        let lines = pub.Lines

                        let pairs =
                            lines
                            |> List.choose(fun l ->
                                let key = (l.ItemId, l.LocationId, l.BucketStart.Date)

                                match Map.tryFind key obsBySeriesDay with
                                | Some actualQty ->
                                    Some
                                        { ItemId = l.ItemId
                                          LocationId = l.LocationId
                                          Period = l.BucketStart
                                          SystemForecast = l.OriginalMean |> Option.defaultValue l.Mean
                                          FinalForecast = l.Mean
                                          ActualDemand = actualQty }
                                | None -> None)

                        let totalLines = max 1 lines.Length
                        let comp = Math.Round((decimal pairs.Length / decimal totalLines) * 100.0m, 2)

                        let pS, pE =
                            match existingOpt with
                            | Some dto -> dto.EvaluationPeriodStart, dto.EvaluationPeriodEnd
                            | None -> pub.HorizonStart, pub.HorizonEnd

                        pairs, pS, pE, Some pub.PublicationId, comp
                    | None ->
                        let pS, pE =
                            match existingOpt with
                            | Some dto -> dto.EvaluationPeriodStart, dto.EvaluationPeriodEnd
                            | None ->
                                match acceptedObs with
                                | [] -> DateTimeOffset.UtcNow.AddDays(-7.0), DateTimeOffset.UtcNow
                                | xs ->
                                    (xs |> List.map(fun o -> o.BusinessTime) |> List.min),
                                    (xs |> List.map(fun o -> o.BusinessTime) |> List.max)

                        [], pS, pE, None, 0.0m

                if List.isEmpty matchedPairs then
                    return
                        Error
                            $"No overlapping Accepted Observations matched published forecast lines for scope '{scopeId}'. Ensure a forecast publication and actual observations share matching item-location dates."
                else
                    let req: EvaluateForecastQualityReq =
                        { ScopeId = scopeId
                          EvaluationPeriodStart = periodStart
                          EvaluationPeriodEnd = periodEnd
                          ForecastPublicationId = pubIdOpt
                          Observations = matchedPairs
                          CompletenessScore = completenessPct }

                    match! api.EvaluateQuality req with
                    | Ok dto ->
                        return
                            Ok(
                                ActionExecutionOutcome.Completed(
                                    $"Forecast quality evaluated for scope '{dto.ScopeId}': Quality State is '{dto.LatestQualityState}' (WAPE: {dto.LatestMetrics.Wape:F1}%%, Accuracy: {dto.LatestMetrics.ForecastAccuracy:F1}%%, Completeness: {completenessPct:F1}%%).",
                                    [ DemandQualityGrid.storeId ]
                                )
                            )
                    | Error err -> return Error err.Message
        }

let publishAssessment: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.EvaluateDemandQuality.Commands
            match! resolveAssessment ctx with
            | Error msg -> return Error msg
            | Ok existingOpt ->

            match existingOpt with
            | None -> return Error "Select a Forecast Quality Assessment row to publish."
            | Some dto ->
                let nextVer =
                    dto.Versions
                    |> List.map(fun v -> v.VersionNumber)
                    |> function
                        | [] -> 1
                        | vs -> List.max vs

                let req: PublishForecastQualityAssessmentReq =
                    { ScopeId = dto.ScopeId
                      EvaluationPeriodStart = dto.EvaluationPeriodStart
                      EvaluationPeriodEnd = dto.EvaluationPeriodEnd
                      VersionNumber = nextVer }

                match! api.PublishAssessment req with
                | Ok pubDto ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Forecast quality assessment for scope '{pubDto.ScopeId}' published at version {nextVer}.",
                                [ DemandQualityGrid.storeId
                                  DataStoreId.literal "demand-exception-store"
                                  DataStoreId.literal "demand-learning-store" ]
                            )
                        )
                | Error err -> return Error err.Message
        }

let all: (ActionDefId * ActionHandler) list =
    [ DemandQualityGrid.DemandQualityActions.evaluateQuality.Id, evaluateQuality
      DemandQualityGrid.DemandQualityActions.publishAssessment.Id, publishAssessment ]
