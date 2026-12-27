namespace Medhavi.SemanticModel

open System

type CustomerId = private CustomerId of string

module CustomerId =
    let create (id: string) = Invariants.createStringId CustomerId "CustomerId" id
    let value (CustomerId id) = id

type CustomerClass =
    | ClassA
    | ClassB
    | ClassC
    | ClassD

module CustomerClass =
    let fromString (raw: string) : Result<CustomerClass, SemanticValidationError> =
        Invariants.parseEnum
            "CustomerClass"
            [
                "ClassA", ClassA
                "ClassB", ClassB
                "ClassC", ClassC
                "ClassD", ClassD
            ]
            raw

/// SE-C-003 Customer
type Customer =
    {
        Id: CustomerId
        Name: string
        CustomerClass: CustomerClass
        State: ReferenceLifecycleState
    }

module Customer =
    let validate (customer: Customer) : Result<unit, SemanticValidationError> =
        Invariants.firstError
            [
                Invariants.nonEmptyIdentifier "CustomerId" (CustomerId.value customer.Id)
                Invariants.nonEmptyField "Customer" "CustomerName" customer.Name
            ]
