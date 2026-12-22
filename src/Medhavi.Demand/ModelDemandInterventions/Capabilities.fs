/// CA-D-011 Model Demand Interventions — Capability Parent API
/// Traces to: CA-D-011, CR-D-018, CR-D-019, FS-D-018, FS-D-019
module Medhavi.Demand.ModelDemandInterventions.Capabilities

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact

let create (aggregateApi: Capabilities.AggregateApi) : DemandInterventionApi =

    let assessImpact (req: AssessInterventionImpactReq) : Task<Result<DemandInterventionImpactDto, ApiError>> =
        aggregateApi.AssessImpact req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    let publishImpact (req: PublishInterventionImpactReq) : Task<Result<DemandInterventionImpactDto, ApiError>> =
        aggregateApi.PublishImpact req
        |> TaskResult.map Projections.mapToDto
        |> TaskResult.mapError mapAppErrorToApiError

    { AssessImpact = assessImpact
      PublishImpact = publishImpact }
