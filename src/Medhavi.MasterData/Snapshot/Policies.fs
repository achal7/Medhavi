/// Governed MasterData Policies (PO-M-001, PO-M-002). Pure — NO Medhavi.Contracts references.
module Medhavi.MasterData.Snapshot.Policies

/// PO-M-001: Catalog Validation Strictness Policy.
type CatalogValidationPolicy =
    {
        FailFastOnStartup: bool
        /// When true, Active referrers (and Draft/Active BOMs) referencing Retired/Closed targets fail validation.
        /// Historical Inactive/Retired/Superseded/Archived records referencing Retired/Closed targets are preserved.
        RejectRetiredReferencesFromActive: bool
        /// When true, Active referrers referencing Deprecated/Superseded targets emit non-fatal warnings.
        WarnOnDeprecatedReferences: bool
    }

module CatalogValidationPolicy =
    let defaultPolicy: CatalogValidationPolicy =
        {
            FailFastOnStartup = true
            RejectRetiredReferencesFromActive = true
            WarnOnDeprecatedReferences = true
        }

/// PO-M-002: Catalog Publication Policy.
type CatalogPublicationPolicy =
    {
        /// Skip publishing duplicate BN-M-001 snapshots when ContentFingerprint equals the last published snapshot (DE-M-003).
        PublishOnMaterialFingerprintChange: bool
        RetainSupersededSnapshots: bool
    }

module CatalogPublicationPolicy =
    let defaultPolicy: CatalogPublicationPolicy =
        {
            PublishOnMaterialFingerprintChange = true
            RetainSupersededSnapshots = true
        }
