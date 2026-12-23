namespace Medhavi.Supply.ExplainSupplyDecisions

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Supply
open Medhavi.Supply

type ExplainSupplyDecisionsApis = { Explanation: SupplyExplanationApi }

type InternalExplanationApi =
    { RecordExplanation: RecordSupplyExplanationReq -> Task<Result<SupplyExplanationDto, ApplicationError>> }

/// CA-S-012 Explain Supply Decisions Public Capability API
type Capabilities = { Explanation: InternalExplanationApi }

module Capabilities =
    let create
        (aggregateApi: SupplyExplanation.Capabilities)
        (ports: ExplainSupplyPorts)
        : Capabilities =

        let recordExplanation (req: RecordSupplyExplanationReq) : Task<Result<SupplyExplanationDto, ApplicationError>> =
            taskResult {
                // Retrieve historical decision traces via decoupled port
                let! traces =
                    ports.GetDecisionTraces req.ExplainedArtifactType req.ExplainedArtifactId

                let! exp = aggregateApi.Record traces req
                return SupplyExplanation.Projection.toDto exp
            }

        { Explanation = { RecordExplanation = recordExplanation } }

    let toPublicApi (internalApis: Capabilities) : ExplainSupplyDecisionsApis =
        { Explanation =
            { RecordExplanation = internalApis.Explanation.RecordExplanation >> TaskResult.mapError AclHelpers.mapAppErrorToApiError } }
