namespace Medhavi.Demand.LearnFromDemand

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Failure
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.LearnFromDemand.DemandLearning

/// CA-D-010 Learn From Demand — Capability Parent API
/// Traces to: CA-D-010, CR-D-017, FS-D-017
type Capabilities =
    {
        DeriveLearnings: DeriveDemandLearningsReq -> Task<Result<DemandLearningDto list, ApplicationError>>
        RecordLearning: RecordDemandLearningReq -> Task<Result<DemandLearningDto, ApplicationError>>
    }

module Capabilities =
    let create (aggregateApi: DemandLearning.Capabilities) : Capabilities =
        {
            DeriveLearnings =
                fun req -> aggregateApi.DeriveAndEstablishAll req |> TaskResult.map(List.map Projection.mapToDto)
            RecordLearning = fun req -> aggregateApi.Establish req |> TaskResult.map Projection.mapToDto
        }

    let toPublicApi (internalApi: Capabilities) : DemandLearningApi =
        {
            DeriveLearnings = internalApi.DeriveLearnings >> TaskResult.mapError mapAppErrorToApiError
            RecordLearning = internalApi.RecordLearning >> TaskResult.mapError mapAppErrorToApiError
        }
