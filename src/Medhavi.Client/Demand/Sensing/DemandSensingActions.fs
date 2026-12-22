module Medhavi.Client.Demand.Sensing.DemandSensingActions

open System
open System.Threading.Tasks
open Medhavi.Contracts.Demand
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component
open Medhavi.Client.ActionExecution
open Medhavi.Client

let private resolveItemLocation (ctx: ActionExecutionContext) : Task<Result<(string * string) option, string>> =
    task {
        match ActionHandler.trySingleTarget ctx with
        | Some key ->
            if key.Contains("@") then
                let parts = key.Split('@')
                return Ok (Some (parts.[0], parts.[1]))
            elif key.Contains("#") then
                let parts = key.Split('#')
                return Ok (Some (parts.[0], parts.[1]))
            else
                match! ctx.Domain.Demand.SenseDemand.Queries.GetById key with
                | Ok (Some dto) -> return Ok (Some (dto.Item, dto.Location))
                | Ok None -> return Ok None
                | Error err -> return Error err.Message
        | None ->
            // Try extracting from CustomParameters
            match ctx.Payload with
            | CustomParameters p ->
                match Map.tryFind "Item" p, Map.tryFind "Location" p with
                | Some (StringValue item), Some (StringValue loc) -> return Ok (Some (item, loc))
                | _ -> return Ok None
            | _ -> return Ok None
    }

let private computeSampleBaseline (ctx: ActionExecutionContext) (item: string) (loc: string) : Task<Result<decimal * decimal, string>> =
    task {
        let! obs = ctx.Domain.Demand.UnderstandDemand.Observation.Queries.GetAll()

        let quantities =
            obs
            |> List.filter (fun o ->
                o.LifecycleState = "Accepted"
                && o.Item.Equals(item, StringComparison.OrdinalIgnoreCase)
                && o.Location.Equals(loc, StringComparison.OrdinalIgnoreCase))
            |> List.map (fun o -> o.Quantity)

        match quantities with
        | [] -> return Error $"No Accepted Demand Observations found for '{item} @ {loc}' to derive baseline."
        | [ single ] -> return Ok(single, max 1.0m (single * 0.15m))
        | xs ->
            let n = decimal xs.Length
            let mean = (List.sum xs) / n
            let sumSq = xs |> List.sumBy (fun q -> let d = float (q - mean) in d * d)
            let stdDev = decimal (Math.Sqrt(sumSq / float (xs.Length - 1)))
            return Ok(Math.Round(mean, 2), max 1.0m (Math.Round(stdDev, 2)))
    }

let initializeBaseline: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.SenseDemand.Commands
            match! resolveItemLocation ctx with
            | Error msg -> return Error msg
            | Ok itemLocOpt ->

            match itemLocOpt with
            | None -> return Error "Item and Location are required to initialize a sensing baseline."
            | Some(item, loc) ->
                let explicitMean, explicitStd =
                    match ctx.Payload with
                    | CustomParameters p ->
                        let m =
                            match Map.tryFind "BaselineMean" p with
                            | Some(DecimalValue d) -> Some d
                            | _ -> None
                        let s =
                            match Map.tryFind "BaselineStdDev" p with
                            | Some(DecimalValue d) -> Some d
                            | _ -> None
                        m, s
                    | _ -> None, None

                let! baselineRes =
                    match explicitMean, explicitStd with
                    | Some m, Some s when m >= 0.0m && s > 0.0m -> Task.FromResult(Ok(m, s))
                    | _ -> computeSampleBaseline ctx item loc

                match baselineRes with
                | Error msg -> return Error msg
                | Ok(meanVal, stdVal) ->
                    match!
                        api.InitializeBaseline
                            { Item = item
                              Location = loc
                              BaselineMean = meanVal
                              BaselineStdDev = stdVal }
                    with
                    | Ok dto ->
                        return
                            Ok(
                                ActionExecutionOutcome.Completed(
                                    $"Sensing baseline initialized for {dto.Item} @ {dto.Location} (Mean={dto.BaselineMean:F2}, StdDev={dto.BaselineStdDev:F2}).",
                                    [ DemandSensingGrid.storeId ]
                                )
                            )
                    | Error err -> return Error err.Message
        }

let refreshBaseline: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.SenseDemand.Commands
            match! resolveItemLocation ctx with
            | Error msg -> return Error msg
            | Ok itemLocOpt ->

            match itemLocOpt with
            | None -> return Error "Select a demand behavior assessment row to refresh its baseline."
            | Some(item, loc) ->
                match! computeSampleBaseline ctx item loc with
                | Error msg -> return Error msg
                | Ok(meanVal, stdVal) ->
                    match!
                        api.RefreshBaseline
                            { Item = item
                              Location = loc
                              BaselineMean = meanVal
                              BaselineStdDev = stdVal }
                    with
                    | Ok dto ->
                        return
                            Ok(
                                ActionExecutionOutcome.Completed(
                                    $"Sensing baseline refreshed for {dto.Item} @ {dto.Location} from Accepted Observations (Mean={dto.BaselineMean:F2}, StdDev={dto.BaselineStdDev:F2}).",
                                    [ DemandSensingGrid.storeId ]
                                )
                            )
                    | Error err -> return Error err.Message
        }

let evaluateSignal: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.SenseDemand.Commands
            match! resolveItemLocation ctx with
            | Error msg -> return Error msg
            | Ok itemLocOpt ->

            match itemLocOpt with
            | Some(item, loc) ->
                let qtyOpt =
                    match ctx.Payload with
                    | QuantityValue q -> Some q
                    | CustomParameters p ->
                        match Map.tryFind "Quantity" p with
                        | Some(DecimalValue d) -> Some d
                        | Some(IntValue i) -> Some(decimal i)
                        | _ -> None
                    | _ -> None

                match qtyOpt with
                | None -> return Error "Observed signal Quantity is required (refusing fabricated default)."
                | Some qty when qty < 0.0m -> return Error "Signal Quantity must be non-negative."
                | Some qty ->
                    let sources =
                        match ctx.Payload with
                        | CustomParameters p ->
                            match Map.tryFind "CorroboratingSources" p with
                            | Some(StringValue s) when not(String.IsNullOrWhiteSpace s) ->
                                s.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
                                |> Array.toList
                            | Some(StringListValue xs) when not(List.isEmpty xs) -> xs
                            | _ -> [ "SensingStudio-Operator" ]
                        | _ -> [ "SensingStudio-Operator" ]

                    let isHighPriority =
                        match ctx.Payload with
                        | CustomParameters p ->
                            match Map.tryFind "IsHighPriority" p with
                            | Some(BooleanValue b) -> b
                            | _ -> false
                        | _ -> false

                    let req: EvaluateDemandSignalReq =
                        { Item = item
                          Location = loc
                          Quantity = qty
                          SignalTimestamp = DateTimeOffset.UtcNow
                          CorroboratingSources = sources
                          IsHighPriority = isHighPriority }

                    match! api.EvaluateSignal req with
                    | Ok dto ->
                        return
                            Ok(
                                ActionExecutionOutcome.Completed(
                                    $"Demand signal evaluated for {dto.Item} @ {dto.Location}. State: {dto.CurrentState}, Confidence: {dto.AssessmentConfidence}.",
                                    [ DemandSensingGrid.storeId ]
                                )
                            )
                    | Error err -> return Error err.Message
            | None -> return Error "No item and location identified for demand signal evaluation."
        }

let evaluateRefresh: ActionHandler =
    fun ctx ->
        task {
            let api = ctx.Domain.Demand.SenseDemand.Commands
            match! resolveItemLocation ctx with
            | Error msg -> return Error msg
            | Ok itemLocOpt ->
            match itemLocOpt with
            | Some (item, loc) ->
                let ageHoursOpt =
                    match ctx.Payload with
                    | CustomParameters p ->
                        match Map.tryFind "ForecastAgeHours" p with
                        | Some (IntValue h) -> Some h
                        | _ -> None
                    | _ -> None

                let wapeGainOpt =
                    match ctx.Payload with
                    | CustomParameters p ->
                        match Map.tryFind "ExpectedAccuracyImprovementWape" p with
                        | Some (DecimalValue w) -> Some w
                        | _ -> None
                    | _ -> None

                let req: EvaluateForecastRefreshReq =
                    { Item = item
                      Location = loc
                      ForecastAgeHours = ageHoursOpt
                      ExpectedAccuracyImprovementWape = wapeGainOpt }

                match! api.EvaluateForecastRefresh req with
                | Ok decision ->
                    return
                        Ok(
                            ActionExecutionOutcome.Completed(
                                $"Forecast refresh evaluation for {item} @ {loc}: {decision.SelectedAlternative}. {decision.Rationale}",
                                [ DemandSensingGrid.storeId ]
                            )
                        )
                | Error err -> return Error err.Message
            | None -> return Error "No item and location identified for forecast refresh evaluation."
        }

let all: (ActionDefId * ActionHandler) list =
    [ DemandSensingGrid.DemandSensingActions.evaluateSignal.Id, evaluateSignal
      DemandSensingGrid.DemandSensingActions.evaluateRefresh.Id, evaluateRefresh
      DemandSensingGrid.DemandSensingActions.initializeBaseline.Id, initializeBaseline
      DemandSensingGrid.DemandSensingActions.refreshBaseline.Id, refreshBaseline ]
