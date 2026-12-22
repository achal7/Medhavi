// =============================================================================
// Traceability: SE-C-005 Resource Group read-side contract
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

type ResourceGroup =
    { Id: string
      Name: string
      ResourceGroupTypeId: string
      CalendarId: string
      State: string }
