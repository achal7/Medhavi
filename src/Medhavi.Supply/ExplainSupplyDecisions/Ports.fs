// =============================================================================
// ExplainSupplyDecisions — Ports (Decoupled Cross-Capability Queries)
// =============================================================================
namespace Medhavi.Supply.ExplainSupplyDecisions

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Supply.ExplainSupplyDecisions.SupplyExplanation.Model

type GetDecisionTracesPort = string -> string -> TaskResult<DecisionTrace list, ApplicationError>
type GetSourceArtifactRefsPort = string -> string -> TaskResult<ExplanationSourceArtifactRef list, ApplicationError>
type GetCausalChainPort = string list -> TaskResult<DecisionTrace list, ApplicationError>

type ExplainSupplyPorts =
    { GetDecisionTraces: GetDecisionTracesPort
      GetSourceArtifactRefs: GetSourceArtifactRefsPort
      GetCausalChain: GetCausalChainPort }
