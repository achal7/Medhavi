module Medhavi.Demand.UnderstandDemand.DemandObservation.ACL

open Medhavi.Common.Validation
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Validations
open Medhavi.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Medhavi.Demand.Helpers
open Model

let private invalid (message: string) : Validation<'T, DomainError> = Invalid [ DomainError.validation message ]

/// Translates ReceiveObservationReq into domain command using Applicative validation.
let toReceiveCmd (req: ReceiveObservationReq) : Validation<ReceiveObservationCmd, DomainError> =
    let validateObsId = DemandObservationId.create req.ObservationId |> fromResult

    let validateQty =
        UnitOfMeasureId.create req.UnitOfMeasure
        |> Result.bind(fun uom -> Quantity.createWithUoM req.Quantity uom)
        |> Result.mapError(fun e -> DomainError.validation $"Invalid Quantity: {e}")
        |> fromResult

    let create obsId item loc qty obsType bizTime obsTime source =
        { ObservationId = obsId
          Item = item
          Location = loc
          Quantity = qty
          ObservationType = obsType
          BusinessTime = bizTime
          ObservationTime = obsTime
          SourceSystemProvenance = source }

    create <!> validateObsId
    <*> validateItemId req.Item
    <*> validateLocationId req.Location
    <*> validateQty
    <*> validateVocabularyEntryId req.ObservationType
    <*> validateTimestamp req.BusinessTime
    <*> validateTimestamp req.ObservationTime
    <*> (Valid req.SourceSystemProvenance)

/// Translates EvaluateObservationReq into domain command.
let toEvaluateCmd (req: EvaluateObservationReq) : Validation<EvaluateObservationCmd, DomainError> =
    let validateObsId = DemandObservationId.create req.ObservationId |> fromResult

    let create obsId evalTime =
        { ObservationId = obsId
          EvaluationTime = evalTime }

    create <!> validateObsId <*> validateTimestamp req.EvaluationTime

let toAcceptCmd (req: AcceptObservationReq) : Validation<AcceptObservationCmd, DomainError> =
    let validateObsId = DemandObservationId.create req.ObservationId |> fromResult

    let create obsId =
        { ObservationId = obsId
          Reason = req.Reason } : AcceptObservationCmd

    create <!> validateObsId

let toRejectCmd (req: RejectObservationReq) : Validation<RejectObservationCmd, DomainError> =
    let validateObsId = DemandObservationId.create req.ObservationId |> fromResult

    let create obsId reason =
        { ObservationId = obsId
          Reason = reason }

    create <!> validateObsId <*> required "Rejection reason" req.Reason

/// Outbound ACL: maps domain observation events to canonical ARS Enterprise Events (EV-D-001, EV-D-002).
let toArsEventId = function
    | ObservationReceived _ -> ArsIdentifiers.EnterpriseEvents.demandObservationReceived.Id
    | ObservationAccepted _
    | ObservationQuarantined _
    | ObservationRejected _ -> ArsIdentifiers.EnterpriseEvents.demandObservationEvaluated.Id
