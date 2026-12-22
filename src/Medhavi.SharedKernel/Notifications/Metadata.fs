namespace Medhavi.SharedKernel.BusinessNotifications

/// ARS §14 mandatory delivery guarantee taxonomy (pure ADT, zero infrastructure dependencies).
type DeliveryGuarantee =
    | AtLeastOnce
    | AtMostOnce
    | ExactlyOnce

/// ARS §14 mandatory ordering guarantee taxonomy.
type OrderingGuarantee =
    | PerAggregate
    | PerEntity
    | PerScope
    | PerType
    | Unordered

/// ARS §14 mandatory timeliness expectation taxonomy.
type TimelinessExpectation =
    | RealTime
    | NearRealTime
    | Batch

/// Pure ARS §14 contract metadata attached to every Business Notification type.
type NotificationContract =
    { NotificationId: string
      ReferencedEventIds: string list
      OwnerCapabilityId: string
      SchemaVersion: int
      Delivery: DeliveryGuarantee
      Ordering: OrderingGuarantee
      Timeliness: TimelinessExpectation }
