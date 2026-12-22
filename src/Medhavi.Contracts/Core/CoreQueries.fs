namespace Medhavi.Contracts.Core

open System.Threading.Tasks
open Medhavi.Contracts
open Medhavi.Contracts.SemanticModel

type CoreQueries =
    {
        GetPublishedDemands: string -> Task<int * DemandDto list>
        GetHistoricalDemands: string -> int -> Task<DemandDto list>
    }
