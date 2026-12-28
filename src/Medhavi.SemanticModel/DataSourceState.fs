namespace Medhavi.SemanticModel

/// Lifecycle state for a CA-M-004 DataSourceRegistration shared across MasterData, Demand, Promise, and Supply.
type DataSourceState =
    | Active
    | Inactive
    | Retired

module DataSourceState =
    /// Strict case-insensitive parser accepting only 'Active', 'Inactive', or 'Retired'.
    let fromString (raw: string) : Result<DataSourceState, string> =
        match (if isNull raw then "" else raw.Trim().ToLowerInvariant()) with
        | "active" -> Ok Active
        | "inactive" -> Ok Inactive
        | "retired" -> Ok Retired
        | other -> Error $"Invalid DataSourceState '{other}' (expected 'Active', 'Inactive', or 'Retired')."

    /// Canonical wire string representation.
    let toString =
        function
        | Active -> "Active"
        | Inactive -> "Inactive"
        | Retired -> "Retired"
