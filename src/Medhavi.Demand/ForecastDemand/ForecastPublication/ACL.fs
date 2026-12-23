/// Forecast Demand Anti-Corruption Layer (ACL)
module Medhavi.Demand.ForecastDemand.ForecastPublication.ACL

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Common.Validation
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Validations
open Medhavi.Contracts.Demand
open Medhavi.SemanticModel
open Medhavi.Demand
open Medhavi.Demand.Helpers
open Model

let private defaultUom = UnitOfMeasureId.create "EA" |> Result.defaultWith(fun _ -> failwith "Invalid default UOM")

/// Helper to generate daily buckets across horizon
let private generateBuckets (startTs: Timestamp) (endTs: Timestamp) : ForecastBucket list =
    let rec generate (curr: Timestamp) (acc: ForecastBucket list) =
        if curr >= endTs then
            List.rev acc
        else
            let next = Timestamp.addDays 1.0 curr
            let bEnd = if next > endTs then endTs else next
            let bucket = { Start = curr; End = bEnd }
            generate next (bucket :: acc)

    generate startTs []

/// Translates InitiateForecastCycleReq into InitiateForecastCycleCmd using Applicative validation.
let toInitiateCycleCmd (req: InitiateForecastCycleReq) : Validation<InitiateForecastCycleCmd, DomainError> =

    let validateHorizon =
        if req.HorizonEnd > req.HorizonStart then
            Timestamp.create req.HorizonStart
            |> Result.bind(fun hstart -> Timestamp.create req.HorizonEnd |> Result.map(fun hend -> hstart, hend))
            |> Result.mapError(fun e -> DomainError.validation $"{e}")
            |> fromResult
        else
            Invalid [ DomainError.validation "HorizonEnd must be strictly after HorizonStart" ]

    let create scope (hStart, hEnd) reason =
        let pubId =
            ForecastPublicationId.create(sprintf "PUB-%s-%A" (PlanningScopeId.value scope) hStart)
            |> Result.defaultWith(fun e -> failwith $"Failed to create ForecastPublicationId: {e}")

        {
            PublicationId = pubId
            PlanningScope = scope
            HorizonStart = hStart
            HorizonEnd = hEnd
            InitiationReason = reason
            InitiationTime = Timestamp.now()
        }

    create <!> validatePlanningScopeId req.PlanningScopeId
    <*> validateHorizon
    <*> required "InitiationReason" req.InitiationReason

let private groupHistoricalData
    (rawData: Medhavi.Contracts.Demand.DemandDataPoint list)
    : Map<string, HistoricalDemandDataPoint list> =
    rawData
    |> List.groupBy(fun dp -> sprintf "%s-%s" dp.ItemId dp.LocationId)
    |> List.choose(fun (key, dps) ->
        let parsedPoints =
            dps
            |> List.choose(fun dp ->
                match
                    ItemId.create dp.ItemId,
                    LocationId.create dp.LocationId,
                    Quantity.create dp.Quantity,
                    Timestamp.create dp.BusinessTime
                with
                | Ok item, Ok loc, Ok qty, Ok bt ->
                    Some
                        {
                            Item = item
                            Location = loc
                            Quantity = qty
                            BusinessTime = bt
                        }
                | _ -> None)

        if parsedPoints.IsEmpty then None else Some(key, parsedPoints))
    |> Map.ofList

/// Translates SelectChampionModelReq into SelectChampionModelCmd with optional holdout history.
let toSelectChampionCmd
    (ports: DemandPorts)
    (demandQueries: DemandManagement.DemandQueries)
    (pub: ForecastPublication)
    (req: SelectChampionModelReq)
    : TaskResult<SelectChampionModelCmd, ApplicationError> =
    taskResult {
        let baseValidation =
            (fun pubId modelId -> (pubId, modelId)) <!> validateForecastPublicationId req.PublicationId
            <*> required "ChampionModelId" req.ChampionModelId

        let! pubId, modelId =
            match baseValidation |> toResult with
            | Error errs ->
                let msg = errs |> List.map(fun e -> e.Message) |> String.concat "; "

                Error(ApplicationError.fromDomainError(DomainError.validation msg))
            | Ok values -> Ok values

        let! rawData: list<DemandId> =
            match req.WapeImprovementPercentage, req.EvaluationPeriodsCount with
            | Some _, Some _ -> TaskResult.ofTaskValue(Task.FromResult [])
            | _ -> ports.GetHistoricalDemands pub.PlanningScope 24

        let! rawDemands: list<Medhavi.Contracts.SemanticModel.DemandDto> =
            rawData |> List.map DemandId.value |> demandQueries.GetAll

        let demandPoints =
            rawDemands
            |> List.map(fun d ->
                {
                    ItemId = d.Item
                    LocationId = d.Location
                    Quantity = d.Quantity
                    BusinessTime = d.BusinessTime()
                }
                : DemandDataPoint)

        let series =
            groupHistoricalData demandPoints
            |> Map.toList
            |> List.map(fun (_, pts) -> pts |> List.map(fun p -> Quantity.value p.Quantity))

        return
            {
                PublicationId = pubId
                ChampionModelId = modelId
                WapeImprovementPercentage = req.WapeImprovementPercentage
                EvaluationPeriodsCount = req.EvaluationPeriodsCount
                HistoricalSeries = series
            }
    }

/// Translates ProduceForecastProjectionReq into ProduceForecastProjectionCmd with historical data & intervention fetching.
let toProduceProjectionCmd
    (ports: DemandPorts)
    (demandQueries: DemandManagement.DemandQueries)
    (pub: ForecastPublication)
    (_req: ProduceForecastProjectionReq)
    : Task<Result<ProduceForecastProjectionCmd, ApplicationError>> =
    taskResult {
        let! rawData = ports.GetHistoricalDemands pub.PlanningScope 24

        let! rawDemands: list<Medhavi.Contracts.SemanticModel.DemandDto> =
            rawData |> List.map DemandId.value |> demandQueries.GetAll

        let demandPoints =
            rawDemands
            |> List.map(fun d ->
                {
                    ItemId = d.Item
                    LocationId = d.Location
                    Quantity = d.Quantity
                    BusinessTime = d.BusinessTime()
                }
                : DemandDataPoint)

        let groupedData = groupHistoricalData demandPoints
        let buckets = generateBuckets pub.HorizonStart pub.HorizonEnd
        let activeVersion = pub.Versions |> List.head

        let itemLocations =
            groupedData
            |> Map.toList
            |> List.choose(fun (_, pts) -> pts |> List.tryHead |> Option.map(fun p -> (p.Item, p.Location)))
            |> List.distinct

        let! interventionArrays =
            itemLocations
            |> List.map(fun (item, loc) -> ports.GetPublishedInterventions item loc pub.HorizonStart pub.HorizonEnd)
            |> Task.WhenAll
            |> TaskResult.ofTaskValue

        let! publishedInterventions =
            interventionArrays
            |> Array.fold
                (fun accRes res ->
                    match accRes, res with
                    | Error e, _ -> Error e
                    | Ok _, Error e -> Error e
                    | Ok acc, Ok items -> Ok(acc @ items))
                (Ok [])
            |> TaskResult.ofResult

        return
            {
                PublicationId = pub.PublicationId
                HistoricalData = groupedData
                Buckets = buckets
                ChampionModelId = activeVersion.ChampionModelId
                PublishedInterventions = publishedInterventions
            }
    }

/// Translates ApplyPlannerOverrideReq into ApplyPlannerOverrideCmd.
let toApplyOverrideCmd (req: ApplyPlannerOverrideReq) : Validation<ApplyPlannerOverrideCmd, DomainError> =
    let create pubId item loc qty just planner bstart =
        {
            PublicationId = pubId
            Item = item
            Location = loc
            BucketStart = bstart
            NewValue = qty
            Justification = just
            PlannerId = planner
            IsDemandManagerApproved = req.IsDemandManagerApproved
            OverrideTime = Timestamp.now()
        }

    create <!> validateForecastPublicationId req.PublicationId
    <*> validateItemId req.ItemId
    <*> validateLocationId req.LocationId
    <*> validateQty req.NewValue
    <*> required "Justification" req.Justification
    <*> required "PlannerId" req.PlannerId
    <*> validateTimestamp req.BucketStart

/// Translates PublishForecastPublicationReq into PublishForecastPublicationCmd.
let toPublishCmd (req: PublishForecastPublicationReq) : Validation<PublishForecastPublicationCmd, DomainError> =
    let create pubId =
        {
            PublicationId = pubId
            PublicationTime = Timestamp.now()
        }

    create <!> validateForecastPublicationId req.PublicationId

/// Outbound ACL: maps domain events to canonical ARS Enterprise Event identifiers.
let toArsEventId =
    function
    | ForecastCycleEstablished _ -> ArsIdentifiers.EnterpriseEvents.forecastCycleEstablished.Id
    | ChampionModelSelected _ -> ArsIdentifiers.EnterpriseEvents.championModelSelected.Id
    | ForecastProjectionProduced _ -> ArsIdentifiers.EnterpriseEvents.forecastProjectionProduced.Id
    | ForecastOverrideRecorded _ -> ArsIdentifiers.EnterpriseEvents.forecastOverrideRecorded.Id
    | ForecastPublicationPublished _ -> ArsIdentifiers.EnterpriseEvents.forecastPublicationPublished.Id
    | ForecastPublicationApprovalRequested _ -> ArsIdentifiers.EnterpriseEvents.forecastPublicationPublished.Id
    | ForecastPublicationSuppressed _ -> ArsIdentifiers.EnterpriseEvents.forecastPublicationPublished.Id
    | ForecastPublicationSuperseded _ -> ArsIdentifiers.EnterpriseEvents.forecastPublicationPublished.Id
