// =============================================================================
// Traceability: SE-C-007 Physical Resource read-side contract
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

type PhysicalResource =
    { Id: string
      Name: string
      LocationId: string
      ResourceGroupId: string option
      StandardResourceId: string option
      CalendarId: string
      AssignedCapacity: Capacity
      State: string }
