namespace Medhavi.Demand.UnderstandDemand

open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers

type UnderstandDemandApis =
    {
        Observations: DemandObservationApi
        Understanding: DemandUnderstandingApi
    }

/// CA-D-001 Understand Demand — Capability Parent API
/// Traces to: CR-D-001, CR-D-002, CR-D-003, CR-D-004, FS-D-001, FS-D-002, FS-D-003, FS-D-004
type Capabilities =
    {
        Observations: DemandObservation.Capabilities
        Understanding: DemandUnderstanding.Capabilities
    }

module Capabilities =
    let create
        (observationAggApi: DemandObservation.Capabilities)
        (understandingAggApi: DemandUnderstanding.Capabilities)
        : Capabilities =
        {
            Observations = observationAggApi
            Understanding = understandingAggApi
        }

    let toPublicApi (internalApis: Capabilities) : UnderstandDemandApis =
        {
            Observations =
                {
                    Receive = internalApis.Observations.Receive >> TaskResult.mapError mapAppErrorToApiError
                    Evaluate = internalApis.Observations.Evaluate >> TaskResult.mapError mapAppErrorToApiError
                    Accept = internalApis.Observations.Accept >> TaskResult.mapError mapAppErrorToApiError
                    Reject = internalApis.Observations.Reject >> TaskResult.mapError mapAppErrorToApiError
                }
            Understanding =
                {
                    Revise = internalApis.Understanding.Revise >> TaskResult.mapError mapAppErrorToApiError
                    Publish = internalApis.Understanding.Publish >> TaskResult.mapError mapAppErrorToApiError
                }
        }
