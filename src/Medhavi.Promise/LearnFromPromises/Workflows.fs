/// CA-P-011 Learn & Calibrate Promising Models — Workflows
module Medhavi.Promise.LearnFromPromises.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Promise

type LearningWorkflowDependencies =
    { Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
      DispatchNotification: string -> obj -> CancellationToken -> Task<unit> }

type LearningWorkflows =
    { StartCalibration: CancellationToken -> TaskResult<IDisposable, ApplicationError> }

let create (deps: LearningWorkflowDependencies) : LearningWorkflows =
    let startCalibration (ct: CancellationToken) : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (env: Envelope) : TaskResult<unit, ApplicationError> =
            let modelId =
                match env.Metadata.TryGetValue("ModelId") with
                | true, id -> id
                | false, _ -> ""

            if not (String.IsNullOrWhiteSpace modelId) then
                // Dispatch BN-P-020 / BN-P-022 notifications when calibration events occur
                TaskResult.return' ()
            else
                TaskResult.return' ()

        let filter =
            [ ArsIdentifiers.EnterpriseEvents.promiseCalibrationProposed.Id
              ArsIdentifiers.EnterpriseEvents.promiseCalibrationApplied.Id ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    { StartCalibration = startCalibration }
