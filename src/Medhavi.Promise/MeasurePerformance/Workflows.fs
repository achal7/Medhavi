/// CA-P-010 Measure Promise Performance & Service Quality — Workflows
module Medhavi.Promise.MeasurePerformance.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Promise

type QualityWorkflowDependencies =
    {
        Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
        DispatchNotification: string -> obj -> CancellationToken -> Task<unit>
    }

type QualityWorkflows =
    {
        StartAuditing: CancellationToken -> TaskResult<IDisposable, ApplicationError>
    }

let create (deps: QualityWorkflowDependencies) : QualityWorkflows =
    let startAuditing (ct: CancellationToken) : TaskResult<IDisposable, ApplicationError> =
        let processEnvelope (env: Envelope) : TaskResult<unit, ApplicationError> =
            let assessmentId =
                match env.Metadata.TryGetValue("AssessmentId") with
                | true, id -> id
                | false, _ -> ""

            if not(String.IsNullOrWhiteSpace assessmentId) then
                // Dispatch BN-P-018 notification when SLA penalty exists
                TaskResult.return' ()
            else
                TaskResult.return' ()

        let filter =
            [
                ArsIdentifiers.EnterpriseEvents.commitmentQualityAudited.Id
                ArsIdentifiers.EnterpriseEvents.commitmentDisputeRecorded.Id
            ]
            |> EnvelopeFilter.EventTypes

        deps.Subscribe filter processEnvelope ct

    { StartAuditing = startAuditing }
