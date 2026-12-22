/// Sense Demand Anti-Corruption Layer (ACL)
/// Applicative Validation for incoming Requests to Domain Commands
module Medhavi.Demand.SenseDemand.DemandBehaviorAssessment.ACL

open Medhavi.Common.Validation
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Validations
open Medhavi.Contracts.Demand
open Medhavi.SemanticModel
open Medhavi.Demand
open Medhavi.Demand.Helpers
open Model

let private validateBaselineInputs
    (itemStr: string)
    (locStr: string)
    (mean: decimal)
    (stdDev: decimal)
    (buildCmd: DemandBehaviorAssessmentId -> ItemId -> LocationId -> decimal -> decimal -> 'Cmd)
    : Validation<'Cmd, DomainError> =
    let create item loc validatedMean validatedStdDev =
        let assessmentId = DemandBehaviorAssessmentId.ofItemAndLocation item loc
        buildCmd assessmentId item loc validatedMean validatedStdDev

    create <!> validateItemId itemStr
    <*> validateLocationId locStr
    <*> nonNegative "BaselineMean" mean
    <*> positive "BaselineStdDev" stdDev

let private validateOptional (validator: 'T -> Validation<'U, DomainError>) (opt: 'T option) : Validation<'U option, DomainError> =
    match opt with
    | None -> Valid None
    | Some value -> Some <!> validator value

/// Translates InitializeBaselineReq into InitializeBaselineCmd using Applicative validation.
let toInitializeBaselineCmd (req: InitializeBaselineReq) : Validation<InitializeBaselineCmd, DomainError> =
    validateBaselineInputs
        req.Item
        req.Location
        req.BaselineMean
        req.BaselineStdDev
        (fun assessmentId item loc mean stdDev ->
            { AssessmentId = assessmentId
              Item = item
              Location = loc
              BaselineMean = mean
              BaselineStdDev = stdDev })

/// Translates RefreshBaselineReq into RefreshBaselineCmd using Applicative validation.
let toRefreshBaselineCmd (req: RefreshBaselineReq) : Validation<RefreshBaselineCmd, DomainError> =
    validateBaselineInputs
        req.Item
        req.Location
        req.BaselineMean
        req.BaselineStdDev
        (fun assessmentId item loc mean stdDev ->
            { AssessmentId = assessmentId
              Item = item
              Location = loc
              BaselineMean = mean
              BaselineStdDev = stdDev })

/// Translates EvaluateDemandSignalReq into EvaluateSignalCmd using Applicative validation.
let toEvaluateSignalCmd (req: EvaluateDemandSignalReq) : Validation<EvaluateSignalCmd, DomainError> =
    let create item loc qty ts =
        let assessmentId = DemandBehaviorAssessmentId.ofItemAndLocation item loc

        { AssessmentId = assessmentId
          Item = item
          Location = loc
          Quantity = qty
          SignalTimestamp = ts
          CorroboratingSources = req.CorroboratingSources
          IsHighPriority = req.IsHighPriority }

    create <!> validateItemId req.Item
    <*> validateLocationId req.Location
    <*> validateQty req.Quantity
    <*> validateTimestamp req.SignalTimestamp

/// Translates EvaluateForecastRefreshReq into EvaluateForecastRefreshCmd using Applicative validation.
let toEvaluateForecastRefreshCmd
    (req: EvaluateForecastRefreshReq)
    : Validation<EvaluateForecastRefreshCmd, DomainError> =

    let create item loc ageOpt wapeOpt =
        let assessmentId = DemandBehaviorAssessmentId.ofItemAndLocation item loc

        { AssessmentId = assessmentId
          Item = item
          Location = loc
          ForecastAgeHours = ageOpt
          ExpectedAccuracyImprovementWape = wapeOpt
          IsCriticalItem = false }

    create <!> validateItemId req.Item
    <*> validateLocationId req.Location
    <*> validateOptional (nonNegative "ForecastAgeHours") req.ForecastAgeHours
    <*> validateOptional (nonNegative "ExpectedAccuracyImprovementWape") req.ExpectedAccuracyImprovementWape

/// Outbound ACL: maps domain events to canonical ARS Enterprise Event identifiers.
let toArsEventId = function
    | BaselineInitialized _ -> ArsIdentifiers.EnterpriseEvents.demandBehaviorChanged.Id
    | BaselineRefreshed _ -> ArsIdentifiers.EnterpriseEvents.demandBehaviorChanged.Id
    | DemandBehaviorStateChanged _ -> ArsIdentifiers.EnterpriseEvents.demandBehaviorChanged.Id
    | CriticalDemandBehaviorDetected _ -> ArsIdentifiers.EnterpriseEvents.criticalDemandBehaviorDetected.Id
