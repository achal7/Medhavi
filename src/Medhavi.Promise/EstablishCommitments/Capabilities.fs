namespace Medhavi.Promise.EstablishCommitments

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Promise
open Medhavi.Promise.AclHelpers

/// CA-P-006 Establish Commitments Parent Capabilities
type Capabilities =
    { Commitment: CommitmentApi
      Explanation: PromiseExplanationApi }

module Capabilities =
    let create
        (commitmentAggApi: OrderCommitment.Capabilities)
        (explanationAggApi: PromiseExplanation.Capabilities)
        : Capabilities =

        let establish (req: EstablishCommitmentReq) : Task<Result<OrderCommitmentDto, ApiError>> =
            commitmentAggApi.Establish req
            |> TaskResult.map OrderCommitment.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let revise (req: ReviseCommitmentReq) : Task<Result<OrderCommitmentDto, ApiError>> =
            commitmentAggApi.Revise req
            |> TaskResult.map OrderCommitment.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let confirmFulfillment (req: ConfirmFulfillmentReq) : Task<Result<OrderCommitmentDto, ApiError>> =
            commitmentAggApi.ConfirmFulfillment req
            |> TaskResult.map OrderCommitment.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let cancel (req: CancelCommitmentReq) : Task<Result<OrderCommitmentDto, ApiError>> =
            commitmentAggApi.Cancel req
            |> TaskResult.map OrderCommitment.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let commitmentApi: CommitmentApi =
            { Establish = establish
              Revise = revise
              ConfirmFulfillment = confirmFulfillment
              Cancel = cancel }

        let generateExplanation (req: GeneratePromiseExplanationReq) : Task<Result<PromiseExplanationDto, ApiError>> =
            explanationAggApi.Generate req
            |> TaskResult.map PromiseExplanation.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let explanationApi: PromiseExplanationApi =
            { GenerateExplanation = generateExplanation }

        { Commitment = commitmentApi
          Explanation = explanationApi }

