// =============================================================================
// Traceability: SE-C-031 Time Zone read-side contract
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

/// Flat representation of an enterprise reference time zone (SE-C-031).
type TimeZone =
    {
        Id: string
        DisplayName: string
        UtcOffset: string
    }
