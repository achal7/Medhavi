// =============================================================================
// ExplainDemand — Ports
// =============================================================================
module Medhavi.Demand.ExplainDemand.DemandExplanation.Ports

open Medhavi.Common
open Medhavi.Demand.ExplainDemand.DemandExplanation.Model
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure

type GetDecisionTracesPort = string -> string -> TaskResult<DecisionTrace list, ApplicationError>
type GetSourceArtifactRefsPort = string -> string -> TaskResult<ExplanationSourceArtifactRef list, ApplicationError>
type GetCausalChainPort = string list -> TaskResult<DecisionTrace list, ApplicationError>

type ExplainDemandPorts =
    {
        GetDecisionTraces: GetDecisionTracesPort
        GetSourceArtifactRefs: GetSourceArtifactRefsPort
        GetCausalChain: GetCausalChainPort
    }
