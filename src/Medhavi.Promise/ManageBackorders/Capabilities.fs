namespace Medhavi.Promise.ManageBackorders

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Promise
open Medhavi.Promise.AclHelpers

/// CA-P-008 Manage Backorders — Parent Capabilities
type Capabilities =
    { Backorders: BackorderApi }

module Capabilities =
    let create
        (backorderAggApi: BackorderRecord.Capabilities)
        : Capabilities =

        let enqueue (req: EnqueueBackorderReq) : Task<Result<BackorderRecordDto, ApiError>> =
            backorderAggApi.Enqueue req
            |> TaskResult.map BackorderRecord.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let resolve (req: ResolveBackorderReq) : Task<Result<BackorderRecordDto, ApiError>> =
            backorderAggApi.Resolve req
            |> TaskResult.map BackorderRecord.Projection.mapToDto
            |> TaskResult.mapError mapAppErrorToApiError

        let backorderApi: BackorderApi =
            { Enqueue = enqueue
              Resolve = resolve }

        { Backorders = backorderApi }

