module Medhavi.MasterData.QueryPorts

open Medhavi.Common
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel

type IsItemExists = ItemId -> TaskResult<bool, ApplicationError>
type GetItemById = ItemId -> TaskResult<Item option, ApplicationError>
type IsLocationExists = LocationId -> TaskResult<bool, ApplicationError>
type CustomerExists = CustomerId -> TaskResult<bool, ApplicationError>
type SupplierExists = SupplierId -> TaskResult<bool, ApplicationError>
type IsPlanningScopeExists = PlanningScopeId -> TaskResult<bool, ApplicationError>
