namespace Medhavi.Demand.ModelDemandInterventions

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Failure
open Medhavi.Demand.BoundaryHelpers
open Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact

/// CA-D-011 Model Demand Interventions — Capability Parent API
/// Traces to: CA-D-011, CR-D-018, CR-D-019, FS-D-018, FS-D-019
type Capabilities =
    {
        AssessImpact: AssessInterventionImpactReq -> Task<Result<DemandInterventionImpactDto, ApplicationError>>
        PublishImpact: PublishInterventionImpactReq -> Task<Result<DemandInterventionImpactDto, ApplicationError>>
    }

module Capabilities =
    let create (aggregateApi: DemandInterventionImpact.Capabilities) : Capabilities =
        {
            AssessImpact = fun req -> aggregateApi.AssessImpact req |> TaskResult.map Projection.mapToDto
            PublishImpact = fun req -> aggregateApi.PublishImpact req |> TaskResult.map Projection.mapToDto
        }

    let toPublicApi (internalApi: Capabilities) : DemandInterventionApi =
        {
            AssessImpact = internalApi.AssessImpact >> TaskResult.mapError mapAppErrorToApiError
            PublishImpact = internalApi.PublishImpact >> TaskResult.mapError mapAppErrorToApiError
        }
