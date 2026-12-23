/// CA-P-010 Measure Promise Performance & Service Quality — Parent Capabilities
module Medhavi.Promise.MeasurePerformance.Capabilities

open Medhavi.Common
open Medhavi.Contracts.Promise
open Medhavi.Promise.AclHelpers
open Medhavi.Promise.MeasurePerformance.PromiseQualityAssessment

let createApi (aggregateApi: PromiseQualityAssessment.Capabilities) : PromiseQualityApi =
    { AuditQuality = fun req ->
        taskResult {
            let! assessment =
                aggregateApi.AuditQuality req
                |> TaskResult.mapError mapAppErrorToApiError
            return ACL.toDto assessment
        }
      RecordDispute = fun req ->
        taskResult {
            let! assessment =
                aggregateApi.RecordDispute req
                |> TaskResult.mapError mapAppErrorToApiError
            return ACL.toDto assessment
        } }

