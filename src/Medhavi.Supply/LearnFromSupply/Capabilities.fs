namespace Medhavi.Supply.LearnFromSupply

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Supply
open Medhavi.Supply.LearnFromSupply.SupplyLearning

// Traceability: CA-S-013 Public Capability API
type Capabilities =
    { DeriveLearnings: DeriveSupplyLearningsReq -> Task<Result<CandidateSupplyLearningDto list, ApplicationError>>
      RecordLearning: RecordSupplyLearningReq -> Task<Result<SupplyLearningDto, ApplicationError>>
      RecordOutcome: RecordLearningOutcomeReq -> Task<Result<SupplyLearningDto, ApplicationError>>
      GetById: string -> Task<Result<SupplyLearningDto option, ApplicationError>> }

module Capabilities =
    let create (aggregateApi: SupplyLearning.AggregateApi) : Capabilities =

        let deriveLearnings (req: DeriveSupplyLearningsReq) : Task<Result<CandidateSupplyLearningDto list, ApplicationError>> =
            aggregateApi.DeriveAndRecordAll req
            |> TaskResult.map(
                List.map(fun l ->
                    {
                        PatternReference = l.PatternDescription
                        SubjectType = l.SubjectType
                        SubjectId = l.SubjectId
                        LearningType = l.LearningType.AsString
                        LearningScope = l.Scope.AsString
                        TimeHorizonStart =
                            (l.TimeHorizon.Earliest |> Option.defaultValue l.TimeHorizon.Latest |> Timestamp.value)
                        TimeHorizonEnd = Timestamp.value l.TimeHorizon.Latest
                        LearningStatement = l.LearningStatement
                        PatternConfidence = l.PatternConfidence.AsString
                        PatternConfidenceScore = l.PatternConfidenceScore
                        RecurrenceCount = l.RecurrenceCount
                        RecurrenceFrequency = l.RecurrenceFrequency
                        StatisticalSignificance = l.StatisticalSignificance
                        SupportingEvidence = l.SupportingEvidence |> List.map Projection.mapEvidenceRefToDto
                        ImprovementOpportunities =
                            l.ImprovementOpportunities |> List.map Projection.mapOpportunityToDto
                        DerivedTimestamp = Timestamp.value l.GenerationTimestamp
                    })
            )

        let recordLearning (req: RecordSupplyLearningReq) : Task<Result<SupplyLearningDto, ApplicationError>> =
            aggregateApi.RecordLearning req |> TaskResult.map Projection.mapToDto

        let recordOutcome (req: RecordLearningOutcomeReq) : Task<Result<SupplyLearningDto, ApplicationError>> =
            aggregateApi.RecordOutcome req |> TaskResult.map Projection.mapToDto

        let getById (idStr: string) : Task<Result<SupplyLearningDto option, ApplicationError>> =
            task {
                match SupplyLearningId.create idStr with
                | Ok learningId ->
                    return! aggregateApi.GetById learningId |> TaskResult.map(Option.map Projection.mapToDto)
                | Error domainErr ->
                    return Error(ApplicationError.Validation [ ("SupplyLearningId", $"{domainErr}") ])
            }

        {
            DeriveLearnings = deriveLearnings
            RecordLearning = recordLearning
            RecordOutcome = recordOutcome
            GetById = getById
        }

    let toPublicApi (internalApi: Capabilities) : SupplyLearningApi =
        {
            DeriveLearnings = internalApi.DeriveLearnings >> TaskResult.mapError AclHelpers.mapAppErrorToApiError
            RecordLearning = internalApi.RecordLearning >> TaskResult.mapError AclHelpers.mapAppErrorToApiError
            RecordOutcome = internalApi.RecordOutcome >> TaskResult.mapError AclHelpers.mapAppErrorToApiError
            GetById = internalApi.GetById >> TaskResult.mapError AclHelpers.mapAppErrorToApiError
        }
