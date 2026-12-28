/// Forecast Demand Anti-Corruption Layer (ACL)
module Medhavi.Demand.ForecastDemand.ForecastPublication.ACL

open System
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
let toInitiateCycleCmd (now: Timestamp) (req: InitiateForecastCycleReq) : Validation<InitiateForecastCycleCmd, DomainError> =

    let validateHorizon =
        if req.HorizonEnd > req.HorizonStart then
            Timestamp.create req.HorizonStart
            |> Result.bind(fun hstart -> Timestamp.create req.HorizonEnd |> Result.map(fun hend -> hstart, hend))
            |> Result.mapError(fun e -> DomainError.validation $"{e}")
            |> fromResult
        else
            Invalid [ DomainError.validation "HorizonEnd must be strictly after HorizonStart" ]

    let buildPubId (scope: PlanningScopeId) (hStart: Timestamp) =
        let startKey =
            (Timestamp.value hStart)
                .ToUniversalTime()
                .ToString("yyyyMMddTHHmmssZ", System.Globalization.CultureInfo.InvariantCulture)

        let nowKey =
            (Timestamp.value now)
                .ToUniversalTime()
                .ToString("yyyyMMddTHHmmssfffZ", System.Globalization.CultureInfo.InvariantCulture)

        ForecastPublicationId.create(sprintf "PUB-%s-%s-%s" (PlanningScopeId.value scope) startKey nowKey)
        |> fromResult

    let create scope (hStart, hEnd) reason pubId =
        {
            PublicationId = pubId
            PlanningScope = scope
            HorizonStart = hStart
            HorizonEnd = hEnd
            InitiationReason = reason
            InitiationTime = now
        }

    let scopeV = validatePlanningScopeId req.PlanningScopeId
    let horizonV = validateHorizon

    let pubIdV =
        match scopeV, horizonV with
        | Valid scope, Valid(hStart, _) -> buildPubId scope hStart
        | Invalid e1, Invalid e2 -> Invalid(e1 @ e2)
        | Invalid e, Valid _ -> Invalid e
        | Valid _, Invalid e -> Invalid e

    create <!> scopeV <*> horizonV <*> required "InitiationReason" req.InitiationReason <*> pubIdV

let private groupHistoricalObservations
    (observations: HistoricalObservationFact list)
    : Map<string, HistoricalDemandDataPoint list> =
    observations
    |> List.groupBy(fun obs -> sprintf "%s-%s" (ItemId.value obs.Item) (LocationId.value obs.Location))
    |> List.map(fun (key, obsList) ->
        let points =
            obsList
            |> List.sortBy(fun o -> o.BusinessTime)
            |> List.map(fun o ->
                {
                    Item = o.Item
                    Location = o.Location
                    Quantity = o.Quantity
                    BusinessTime = o.BusinessTime
                })

        (key, points))
    |> Map.ofList

/// Translates SelectChampionModelReq into SelectChampionModelCmd with optional holdout history.
let toSelectChampionCmd
    (ports: DemandPorts)
    (_demandQueries: DemandManagement.DemandQueries)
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

        let! (observations: HistoricalObservationFact list) =
            match req.WapeImprovementPercentage, req.EvaluationPeriodsCount with
            | Some _, Some _ -> TaskResult.ofTaskValue(Task.FromResult [])
            | _ -> ports.GetHistoricalObservations pub.PlanningScope (TimeSpan.FromDays 730.0) pub.HorizonStart

        let series =
            groupHistoricalObservations observations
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

/// Translates ProduceForecastProjectionReq into ProduceForecastProjectionCmd with historical observation & intervention fetching.
let toProduceProjectionCmd
    (ports: DemandPorts)
    (_demandQueries: DemandManagement.DemandQueries)
    (pub: ForecastPublication)
    (_req: ProduceForecastProjectionReq)
    : Task<Result<ProduceForecastProjectionCmd, ApplicationError>> =
    taskResult {
        let! (observations: HistoricalObservationFact list) =
            ports.GetHistoricalObservations pub.PlanningScope (TimeSpan.FromDays 730.0) pub.HorizonStart

        let groupedData = groupHistoricalObservations observations
        let buckets = generateBuckets pub.HorizonStart pub.HorizonEnd
        let! activeVersion =
            match pub.Versions with
            | [] ->
                Error(
                    ApplicationError.Domain(
                        DomainError.conflict(
                            $"ForecastPublication '{ForecastPublicationId.value pub.PublicationId}' has no active version.",
                            ArsIdentifiers.Capabilities.forecastDemand.Id
                        )
                    )
                )
            | v :: _ -> Ok v

        let itemLocations =
            groupedData
            |> Map.toList
            |> List.choose(fun (_, pts) -> pts |> List.tryHead |> Option.map(fun p -> (p.Item, p.Location)))
            |> List.distinct

        // Single batched repository pass eliminates O(N*M) ivRepo.GetAll() storm across item-locations.
        let! publishedInterventions =
            ports.GetPublishedInterventionsBatch itemLocations pub.HorizonStart pub.HorizonEnd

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
let toApplyOverrideCmd (now: Timestamp) (req: ApplyPlannerOverrideReq) : Validation<ApplyPlannerOverrideCmd, DomainError> =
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
            OverrideTime = now
        }

    create <!> validateForecastPublicationId req.PublicationId
    <*> validateItemId req.ItemId
    <*> validateLocationId req.LocationId
    <*> validateQty req.NewValue
    <*> required "Justification" req.Justification
    <*> required "PlannerId" req.PlannerId
    <*> validateTimestamp req.BucketStart

/// Translates PublishForecastPublicationReq into PublishForecastPublicationCmd.
let toPublishCmd (now: Timestamp) (req: PublishForecastPublicationReq) : Validation<PublishForecastPublicationCmd, DomainError> =
    let create pubId =
        {
            PublicationId = pubId
            PublicationTime = now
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
