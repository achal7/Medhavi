namespace Medhavi.Supply.CollaborateWithSuppliers

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.Supply.AclHelpers

type CollaborateWithSuppliersApisDependencies =
    {
        CommitmentAggregate: SupplierCommitment.Capabilities
        AssessmentAggregate: SupplierCommitmentAssessment.Capabilities
        HealthAggregate: SupplierCollaborationHealth.Capabilities
    }

type InternalCommitmentApi =
    { RecordEnterpriseRequest: RecordEnterpriseRequestReq -> Task<Result<SupplierCommitmentDto, ApplicationError>>
      RecordSupplierResponse: RecordSupplierResponseReq -> Task<Result<SupplierCommitmentDto, ApplicationError>> }

type InternalAssessmentApi =
    { Update: UpdateSupplierCommitmentAssessmentReq -> Task<Result<SupplierCommitmentAssessmentDto, ApplicationError>> }

type InternalHealthApi =
    { Publish: PublishSupplierCollaborationHealthAssessmentReq -> Task<Result<SupplierCollaborationHealthAssessmentDto, ApplicationError>> }

/// High-level Capability Composition and Notification Dispatch for Collaborate with Suppliers
/// Traces to: Supply Intelligence Specification §4.3.2 (CA-S-005, BW-S-050, BW-S-051, BN-S-040, BN-S-041, BN-S-042)
type Capabilities =
    { Commitment: InternalCommitmentApi
      Assessment: InternalAssessmentApi
      Health: InternalHealthApi }

module Capabilities =
    let create (deps: CollaborateWithSuppliersApisDependencies) : Capabilities =
        { Commitment =
            { RecordEnterpriseRequest =
                fun req ->
                    deps.CommitmentAggregate.RecordRequest req
                    |> TaskResult.map SupplierCommitment.Projection.mapCommitmentToDto
              RecordSupplierResponse =
                fun req ->
                    deps.CommitmentAggregate.RecordResponse req
                    |> TaskResult.map SupplierCommitment.Projection.mapCommitmentToDto }
          Assessment =
            { Update =
                fun req ->
                    deps.AssessmentAggregate.Update req
                    |> TaskResult.map SupplierCommitmentAssessment.Projection.mapAssessmentToDto }
          Health =
            { Publish =
                fun req ->
                    deps.HealthAggregate.Publish req
                    |> TaskResult.map (fun health ->
                        match health.Versions |> List.sortByDescending (fun v -> v.VersionNumber) |> List.tryHead with
                        | Some latestVersion ->
                            SupplierCollaborationHealth.Projections.mapVersionToDto latestVersion
                        | None ->
                            { AssessmentScopeId = req.AssessmentScopeId
                              EvaluationPeriod = req.EvaluationPeriod
                              VersionNumber = 1
                              AssessmentVersionId = $"{req.AssessmentScopeId}#{req.EvaluationPeriod}#v1"
                              LifecycleState = "Draft"
                              PublicationTimestamp = req.PublicationTimestamp
                              OverallPublicationOutcome = "Published"
                              SupplierClassifications = []
                              ResponsivenessTrends = []
                              CommitmentAccuracyTrends = []
                              RecommendationSignals = [] }) } }

    let toPublicApi (internalApis: Capabilities) : CollaborateWithSuppliersApis =
        { Commitment =
            { RecordEnterpriseRequest = internalApis.Commitment.RecordEnterpriseRequest >> TaskResult.mapError mapAppErrorToApiError
              RecordSupplierResponse = internalApis.Commitment.RecordSupplierResponse >> TaskResult.mapError mapAppErrorToApiError }
          Assessment =
            { Update = internalApis.Assessment.Update >> TaskResult.mapError mapAppErrorToApiError }
          Health =
            { Publish = internalApis.Health.Publish >> TaskResult.mapError mapAppErrorToApiError } }
