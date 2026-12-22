/// CA-D-001 Understand Demand — Capability Parent API
/// Traces to: CR-D-001, CR-D-002, CR-D-003, CR-D-004, FS-D-001, FS-D-002, FS-D-003, FS-D-004
module Medhavi.Demand.UnderstandDemand.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers

type UnderstandDemandApis =
    { Observations: DemandObservationApi
      Understanding: DemandUnderstandingApi }

let create
    (observationAggApi: DemandObservation.Capabilities.DemandObservationAggregateApi)
    (understandingAggApi: DemandUnderstanding.Capabilities.DemandUnderstandingAggregateApi)
    : UnderstandDemandApis =

    let receiveObservation (req: ReceiveObservationReq) : Task<Result<DemandObservationDto, ApiError>> =
        observationAggApi.Receive req
        |> TaskResult.map DemandObservation.Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let evaluateObservation (req: EvaluateObservationReq) : Task<Result<DemandObservationDto, ApiError>> =
        observationAggApi.Evaluate req
        |> TaskResult.map DemandObservation.Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let acceptObservation (req: AcceptObservationReq) : Task<Result<DemandObservationDto, ApiError>> =
        observationAggApi.Accept req
        |> TaskResult.map DemandObservation.Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let rejectObservation (req: RejectObservationReq) : Task<Result<DemandObservationDto, ApiError>> =
        observationAggApi.Reject req
        |> TaskResult.map DemandObservation.Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let observationApi: DemandObservationApi =
        { Receive = receiveObservation
          Evaluate = evaluateObservation
          Accept = acceptObservation
          Reject = rejectObservation }

    let reviseUnderstanding (req: ReviseDemandUnderstandingReq) : Task<Result<DemandUnderstandingDto, ApiError>> =
        understandingAggApi.Revise req
        |> TaskResult.map DemandUnderstanding.Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let publishUnderstanding (req: PublishDemandUnderstandingReq) : Task<Result<DemandUnderstandingDto, ApiError>> =
        understandingAggApi.Publish req
        |> TaskResult.map DemandUnderstanding.Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let understandingApi: DemandUnderstandingApi =
        { Revise = reviseUnderstanding
          Publish = publishUnderstanding }

    { Observations = observationApi
      Understanding = understandingApi }
