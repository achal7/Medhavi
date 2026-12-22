namespace Medhavi.Core

open Medhavi.Common
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel

type GetPublishedDemands = PlanningScopeId -> TaskResult<int * DemandId list, ApplicationError>
type GetHistoricalDemands = PlanningScopeId -> int -> TaskResult<DemandId list, ApplicationError>
type GetPublishedSupplies = PlanningScopeId -> TaskResult<int * SupplyId list * InventoryId list, ApplicationError>
type GetItemById = ItemId -> TaskResult<Item option, ApplicationError>
type GetAnalogItem = ItemId -> TaskResult<ItemId option, ApplicationError>
