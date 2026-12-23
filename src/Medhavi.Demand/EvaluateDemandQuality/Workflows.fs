/// CA-D-007 — Evaluate Demand Quality Workflows
/// Traces to: FS-D-014 (Assess Forecast Quality Workflow)
module Medhavi.Demand.EvaluateDemandQuality.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Demand
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.EvaluateDemandQuality.ForecastQualityAssessment
open Medhavi.Demand.EvaluateDemandQuality.ForecastQualityAssessment.Model

/// Dependencies for FS-D-014 Assess Forecast Quality workflow & Notification Node
type ForecastQualityWorkflowDependencies =
    {
        ForecastPublishedCodec: Codec<ForecastPublishedNotification>
        QualityEventCodec: Codec<ForecastQualityEvent>
        DemandQueries: DemandManagement.DemandQueries
        Subscribe:
            EnvelopeFilter
                -> (Envelope -> TaskResult<unit, ApplicationError>)
                -> CancellationToken
                -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        Ports: DemandPorts
        TryGetForecastPublication: ForecastPublicationId -> Task<ForecastPublicationDto option>
        QualityApi: EvaluateDemandQuality.Capabilities
    }

/// FS-D-014: Automated Assess Forecast Quality Workflow
/// Triggered when a Forecast Publication is published (BN-D-011)
let createForecastQualityWorkflow
    (deps: ForecastQualityWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.ForecastPublishedCodec.Decode envelope.DataJson with
            | Ok notif ->
                match ForecastPublicationId.create notif.PublicationId with
                | Ok pubId ->
                    let! pubOpt = deps.TryGetForecastPublication pubId

                    match pubOpt with
                    | Some pub when not pub.Lines.IsEmpty ->
                        let horizonSpan = (Timestamp.value notif.HorizonEnd) - (Timestamp.value notif.HorizonStart)

                        let lookback =
                            if horizonSpan > TimeSpan.FromDays 90.0 then
                                horizonSpan
                            else
                                TimeSpan.FromDays 90.0

                        let! resHistory =
                            deps.Ports.GetHistoricalObservations notif.PlanningScopeId lookback notif.HorizonEnd

                        match resHistory with
                        | Error err -> return Error err
                        | Ok history ->
                            let actualByKey =
                                history
                                |> List.groupBy(fun obs ->
                                    (ItemId.value obs.Item,
                                     LocationId.value obs.Location,
                                     (Timestamp.value obs.BusinessTime).Date))
                                |> List.map(fun (k, obsList) -> k, obsList |> List.sumBy(fun o -> Quantity.value o.Quantity))
                                |> Map.ofList

                            let matchedPairs: ObservationPairDto list =
                                pub.Lines
                                |> List.choose(fun line ->
                                    Map.tryFind (line.ItemId, line.LocationId, line.BucketStart.Date) actualByKey
                                    |> Option.map(fun actualQty ->
                                        {
                                            ItemId = line.ItemId
                                            LocationId = line.LocationId
                                            Period = line.BucketStart
                                            SystemForecast = line.OriginalMean |> Option.defaultValue line.Mean
                                            FinalForecast = line.Mean
                                            ActualDemand = actualQty
                                        }))

                            if matchedPairs.IsEmpty then
                                eprintfn
                                    $"[CA-D-007 FS-D-014] No overlapping actuals found for published forecast '{notif.PublicationId}'; quality evaluation deferred."

                                return Ok()
                            else
                                let completenessPct = (decimal matchedPairs.Length / decimal pub.Lines.Length) * 100.0m

                                let req: EvaluateForecastQualityReq =
                                    {
                                        ScopeId = PlanningScopeId.value notif.PlanningScopeId
                                        EvaluationPeriodStart = Timestamp.value notif.HorizonStart
                                        EvaluationPeriodEnd = Timestamp.value notif.HorizonEnd
                                        ForecastPublicationId = Some notif.PublicationId
                                        Observations = matchedPairs
                                        CompletenessScore = completenessPct
                                    }

                                match! deps.QualityApi.EvaluateQuality req with
                                | Ok dto ->
                                    let latestVerNum =
                                        dto.Versions
                                        |> List.map(fun v -> v.VersionNumber)
                                        |> function
                                            | [] -> 1
                                            | vs -> List.max vs

                                    let pubReq: PublishForecastQualityAssessmentReq =
                                        {
                                            ScopeId = dto.ScopeId
                                            EvaluationPeriodStart = dto.EvaluationPeriodStart
                                            EvaluationPeriodEnd = dto.EvaluationPeriodEnd
                                            VersionNumber = latestVerNum
                                        }

                                    match! deps.QualityApi.PublishAssessment pubReq with
                                    | Ok _ -> return Ok()
                                    | Error err -> return Error err
                                | Error err -> return Error err
                    | Some _ ->
                        return
                            Error(
                                ApplicationError.Validation
                                    [
                                        ("ForecastPublication.Lines",
                                         $"ForecastPublication '{notif.PublicationId}' has no lines.")
                                    ]
                            )
                    | None ->
                        return
                            Error(
                                ApplicationError.Domain(
                                    DomainError.notFound("ForecastPublication", notif.PublicationId)
                                )
                            )
                | Error err ->
                    return
                        Error(
                            ApplicationError.Validation
                                [ ("PublicationId", $"Invalid PublicationId '{notif.PublicationId}': {err}") ]
                        )
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-007.BN-D-011:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.BusinessNotifications.forecastPublished.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// BW-D-014 Governed Notification Node: Dispatches BN-D-021 strictly after EV-D-021 (Published) exists.
let createForecastQualityNotificationNodeWorkflow
    (deps: ForecastQualityWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        task {
            match deps.QualityEventCodec.Decode envelope.DataJson with
            | Ok(ForecastQualityAssessmentPublished(domainAss, publishedVersion)) ->
                let isAlertable =
                    (match publishedVersion.OverallQualityState with
                     | Poor
                     | Critical -> true
                     | _ -> false)
                    || publishedVersion.Metrics.IsOutOfControl

                if isAlertable then
                    let dto = Projection.mapToDto domainAss

                    let notif: ForecastQualityAlertNotification =
                        {
                            AssessmentId = dto.AssessmentId
                            Scope = domainAss.Scope
                            EvaluationPeriodStart = domainAss.EvaluationPeriodStart
                            EvaluationPeriodEnd = domainAss.EvaluationPeriodEnd
                            VersionNumber = publishedVersion.VersionNumber
                            QualityState = publishedVersion.OverallQualityState.AsString
                            Wape = publishedVersion.Metrics.Wape
                            ForecastBias = publishedVersion.Metrics.ForecastBias
                            TrackingSignal = publishedVersion.Metrics.TrackingSignal
                            IsOutOfControl = publishedVersion.Metrics.IsOutOfControl
                            AlertRationale = publishedVersion.Rationale
                            Timestamp = domainAss.LastUpdated
                        }

                    return!
                        dispatchNotification
                            deps.DispatchEnvelope
                            ArsIdentifiers.BusinessNotifications.forecastQualityAssessmentPublished.Id
                            ArsIdentifiers.Capabilities.evaluateDemandQuality.Id
                            ArsIdentifiers.SemanticObjects.forecastQualityAssessment.Id
                            dto.AssessmentId
                            notif
                else
                    return Ok()
            | Ok(ForecastQualityEvaluated _) -> return Ok()
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Serialization $"CA-D-007.EV-D-021:{envelope.EventId}: {err}"
                        )
                    )
        }

    let filter = [ ArsIdentifiers.EnterpriseEvents.forecastQualityAssessmentPublished.Id ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
