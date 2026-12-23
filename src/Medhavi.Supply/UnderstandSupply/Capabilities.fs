namespace Medhavi.Supply.UnderstandSupply

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers

type UnderstandSupplyApis =
    {
        Records: SupplyDataRecordApi
        Understanding: SupplyUnderstandingApi
    }

type InternalRecordsApi =
    {
        Receive: ReceiveSupplyDataReq -> Task<Result<SupplyDataRecordDto, ApplicationError>>
        Evaluate: EvaluateSupplyDataReq -> Task<Result<SupplyDataRecordDto, ApplicationError>>
    }

type InternalUnderstandingApi =
    {
        Revise: ReviseSupplyUnderstandingReq -> Task<Result<SupplyUnderstandingDto, ApplicationError>>
        Publish: PublishSupplyUnderstandingReq -> Task<Result<SupplyUnderstandingDto, ApplicationError>>
    }

/// CA-S-001 Understand Supply — Capability Parent API
/// Traces to: CR-S-001, CR-S-002, CR-S-003, CR-S-004, FS-S-001, FS-S-002, FS-S-003, FS-S-004
type Capabilities =
    {
        Records: InternalRecordsApi
        Understanding: InternalUnderstandingApi
    }

module Capabilities =
    let create
        (recordAggApi: SupplyDataRecord.Capabilities)
        (understandingAggApi: SupplyUnderstanding.Capabilities)
        : Capabilities =
        {
            Records =
                {
                    Receive = fun req -> recordAggApi.Receive req |> TaskResult.map SupplyDataRecord.Projection.mapToDto
                    Evaluate = fun req -> recordAggApi.Evaluate req |> TaskResult.map SupplyDataRecord.Projection.mapToDto
                }
            Understanding =
                {
                    Revise =
                        fun req -> understandingAggApi.Revise req |> TaskResult.map SupplyUnderstanding.Projection.mapToDto
                    Publish =
                        fun req ->
                            understandingAggApi.Publish req |> TaskResult.map SupplyUnderstanding.Projection.mapToDto
                }
        }

    let toPublicApi (internalApis: Capabilities) : UnderstandSupplyApis =
        {
            Records =
                {
                    Receive = internalApis.Records.Receive >> TaskResult.mapError mapAppErrorToApiError
                    Evaluate = internalApis.Records.Evaluate >> TaskResult.mapError mapAppErrorToApiError
                }
            Understanding =
                {
                    Revise = internalApis.Understanding.Revise >> TaskResult.mapError mapAppErrorToApiError
                    Publish = internalApis.Understanding.Publish >> TaskResult.mapError mapAppErrorToApiError
                }
        }
