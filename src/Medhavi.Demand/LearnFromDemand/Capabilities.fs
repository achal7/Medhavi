/// CA-D-010 Learn From Demand — Capability Parent API
/// Traces to: CA-D-010, CR-D-017, FS-D-017
module Medhavi.Demand.LearnFromDemand.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.LearnFromDemand.DemandLearning

let create (aggregateApi: Capabilities.AggregateApi) : DemandLearningApi =

    let recordLearning (req: RecordDemandLearningReq) : Task<Result<DemandLearningDto, ApiError>> =
        aggregateApi.Establish req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let deriveLearnings (req: DeriveDemandLearningsReq) : Task<Result<DemandLearningDto list, ApiError>> =
        aggregateApi.DeriveAndEstablishAll req
        |> TaskResult.map (List.map Projections.mapToDto)
        |> TaskResult.mapError mapAppErrorToApiError

    { DeriveLearnings = deriveLearnings
      RecordLearning = recordLearning }
