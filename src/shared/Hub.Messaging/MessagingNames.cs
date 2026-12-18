namespace Hub.Messaging;

/// <summary>Service Bus entities (PLAN.md section 12). Created by infra/aks/main.bicep.</summary>
public static class Topics
{
    public const string Orders = "orders-topic";
    public const string Customers = "customers-topic";

    /// <summary>Failure notifications and escalations; read by the Logic Apps (subscriptions filter on the event type).</summary>
    public const string IntegrationFailures = "integration-failures";
}

public static class Queues
{
    public const string Integration = "integration-queue";
    public const string Retry = "retry-queue";
}

public static class EventTypes
{
    public const string OrderCreated = "OrderCreated";
    public const string OrderUpdated = "OrderUpdated";
    public const string OrderCompleted = "OrderCompleted";
    public const string OrderFailed = "OrderFailed";
    public const string CustomerCreated = "CustomerCreated";
    public const string CustomerUpdated = "CustomerUpdated";
    public const string IntegrationFailed = "IntegrationFailed";
    public const string IntegrationEscalated = "IntegrationEscalated";
}

/// <summary>Application property names carried on every message.</summary>
public static class MessageProperties
{
    public const string CorrelationId = "correlationId";
    public const string EventType = "eventType";
}
