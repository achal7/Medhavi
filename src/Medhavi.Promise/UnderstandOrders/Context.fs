namespace Medhavi.Promise.UnderstandOrders

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.Promise
open Medhavi.Promise
open Medhavi.Promise.UnderstandOrders.OrderBookSnapshot
open Medhavi.Promise.UnderstandOrders.OrderBookSnapshot.Model
open Medhavi.Promise.UnderstandOrders.CustomerPromiseProfile.Model
open Medhavi.Promise.UnderstandOrders.CustomerPromiseProfile.Policies
open Medhavi.Promise.UnderstandOrders.Workflows

/// CA-P-001 Ingest and Understand Orders Composition Root
/// Public context exposing commands, queries, and lifecycle management for Understand Orders
type Context =
    { Commands: UnderstandOrders.Capabilities
      OrderBookQueries: QueryService<OrderBookSnapshotDto, OrderBookSnapshotId>
      CustomerProfileQueries: QueryService<CustomerPromiseProfileDto, CustomerId>
      Dispose: unit -> unit }

module Context =
    /// Creates the complete Understand Orders context with all child aggregates, projections, and workflows wired
    let create
        (orderBookRepo: Repository<OrderBookSnapshot, OrderBookSnapshotId, OrderBookEvent>)
        (orderBookDeps: EnvelopeStoreDependencies<OrderBookEvent>)
        (orderBookQueryService: CreateQueryService<OrderBookEvent, OrderBookSnapshotDto, OrderBookSnapshotId>)
        (orderValidationPolicy: Policies.OrderValidationPolicy)
        (orderLifecyclePolicy: Policies.OrderLifecyclePolicy)
        (customerProfileRepo: Repository<CustomerPromiseProfile, CustomerId, CustomerProfileEvent>)
        (customerProfileDeps: EnvelopeStoreDependencies<CustomerProfileEvent>)
        (customerProfileQueryService: CreateQueryService<CustomerProfileEvent, CustomerPromiseProfileDto, CustomerId>)
        (customerProfilePolicy: CustomerProfilePolicy)
        (publishKnowledge: KnowledgeRepresentation)
        (ports: PromisePorts)
        (defaultScopeId: string)
        : TaskResult<Context, ApplicationError> =
        taskResult {

            // 1. Initialize OrderBookSnapshot projection
            let! orderBookAggregates: OrderBookSnapshot list =
                orderBookRepo.GetAll ()
                |> TaskResult.ofTask
                |> TaskResult.mapError (fun repoErr -> Infrastructure(Database $"%A{repoErr}"))

            let orderBookInitialState = Projection.seedFromAggregates orderBookAggregates

            let orderBookValidEvents =
                [ ArsIdentifiers.EnterpriseEvents.orderBookIngested.Id
                  ArsIdentifiers.EnterpriseEvents.orderValidationPassed.Id
                  ArsIdentifiers.EnterpriseEvents.orderValidationFailed.Id
                  ArsIdentifiers.EnterpriseEvents.orderLineCancelled.Id ]
                |> EnvelopeFilter.EventTypes

            let! orderBookQueryCtx: ProjectionContext<OrderBookSnapshotDto, OrderBookSnapshotId> =
                orderBookQueryService Projection.apply orderBookValidEvents orderBookInitialState "OrderBookSnapshot"

            // 2. Initialize CustomerPromiseProfile projection
            let! profileAggregates: CustomerPromiseProfile list =
                customerProfileRepo.GetAll ()
                |> TaskResult.ofTask
                |> TaskResult.mapError (fun repoErr -> Infrastructure(Database $"%A{repoErr}"))

            let profileInitialState = CustomerPromiseProfile.Projection.seedFromAggregates profileAggregates

            let profileValidEvents =
                [ ArsIdentifiers.EnterpriseEvents.customerPromiseProfileConfigured.Id
                  ArsIdentifiers.EnterpriseEvents.customerServiceTermsUpdated.Id ]
                |> EnvelopeFilter.EventTypes

            let! profileQueryCtx: ProjectionContext<CustomerPromiseProfileDto, CustomerId> =
                customerProfileQueryService CustomerPromiseProfile.Projection.apply profileValidEvents profileInitialState "CustomerPromiseProfile"

            // 3. Instantiate Child Aggregate APIs
            let orderBookAggApi =
                Capabilities.create
                    orderBookRepo
                    publishKnowledge
                    orderValidationPolicy
                    orderLifecyclePolicy
                    orderBookDeps
                    ports

            let profileAggApi =
                CustomerPromiseProfile.Capabilities.create
                    customerProfileRepo
                    publishKnowledge
                    customerProfilePolicy
                    customerProfileDeps
                    ports

            // 4. Instantiate Parent Capability API
            let apis = UnderstandOrders.Capabilities.create orderBookAggApi profileAggApi

            // 5. Wire workflow dependencies
            let workflowDeps: UnderstandOrdersWorkflowDependencies =
                { SnapshotCodec = Medhavi.Foundation.Codec.json
                  ProfileCodec = Medhavi.Foundation.Codec.json
                  Subscribe = orderBookDeps.Subscribe
                  DispatchEnvelope = orderBookDeps.DispatchEnvelope
                  Apis = apis
                  DefaultScopeId = defaultScopeId }

            let! orderValSub: IDisposable =
                createOrderValidationWorkflow workflowDeps CancellationToken.None

            // 6. Combine lifecycle disposables
            let dispose () =
                orderBookQueryCtx.Dispose ()
                profileQueryCtx.Dispose ()
                orderValSub.Dispose ()

            return
                { Commands = apis
                  OrderBookQueries = orderBookQueryCtx.QueryService
                  CustomerProfileQueries = profileQueryCtx.QueryService
                  Dispose = dispose }
        }
