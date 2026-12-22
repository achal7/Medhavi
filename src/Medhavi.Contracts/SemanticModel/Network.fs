// =============================================================================
// Traceability: SE-C-009 Network read-side contract
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

type Network =
    { Id: string
      Name: string
      ParticipatingLocationIds: string list
      TransportationLaneIds: string list
      State: string }
