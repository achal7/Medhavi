// =============================================================================
// Traceability: SE-C-008 Transportation Lane read-side contract
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

type TransportationLane =
    { Id: string
      Name: string option
      OriginLocationId: string
      DestinationLocationId: string
      State: string }
