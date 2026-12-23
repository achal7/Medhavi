namespace Medhavi.Promise

/// Promise Intelligence Bounded Context Root Composition
/// Architectural Lineage: ARS §3, §4, §5, §14, §16, §17, §18; Table A.1
type PromiseContext =
    { UnderstandOrders: UnderstandOrders.Context
      AllocateSupply: AllocateSupply.Context
      ReserveInventory: ReserveInventory.Context
      EvaluateATP: EvaluateATP.Context
      EvaluateCTP: EvaluateCTP.Context
      EstablishCommitments: EstablishCommitments.Context
      AssessPromiseRisk: AssessPromiseRisk.Context
      ManageBackorders: ManageBackorders.Context
      ResolveExceptions: ResolveExceptions.Context
      MeasurePerformance: MeasurePerformance.Context
      LearnFromPromises: LearnFromPromises.Context
      Dispose: unit -> unit }

