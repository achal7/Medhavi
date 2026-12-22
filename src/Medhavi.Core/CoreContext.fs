namespace Medhavi.Core

open Medhavi.Common
open Medhavi.Foundation
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Core
open Medhavi.Core.EnterprisePictureManagement
open Medhavi.Core.EnterprisePictureManagement.Model
open Medhavi.Core.EnterprisePictureManagement.Context
open Medhavi.Core.ExceptionManagement.Context
open Medhavi.Core.ExceptionManagement.Model
open Medhavi.Core.ItemTransitionManagement.Context
open Medhavi.Core.ItemTransitionManagement.Model
open Medhavi.Core.ItemTransitionManagement.Policies

type CoreContext =
    {
        ExceptionManagement: ExceptionManagementContext
        EnterprisePictureManagement: EnterprisePictureContext
        ItemTransitionManagement: ItemTransitionManagementContext
        Dispose: unit -> unit
   }
