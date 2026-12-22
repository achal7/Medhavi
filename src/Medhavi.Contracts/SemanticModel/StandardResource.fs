// =============================================================================
// Traceability: SE-C-006 Standard Resource read-side contract
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

type StandardResource =
    { Id: string
      Name: string
      CapabilityDescription: string
      ResourceTypeId: string
      ReferenceCapacity: Capacity
      CalendarId: string
      State: string }
