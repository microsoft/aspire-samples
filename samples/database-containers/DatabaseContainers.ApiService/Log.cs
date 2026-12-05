namespace DatabaseContainers.ApiService;

internal static partial class Log
{
    [LoggerMessage(EventId = 1001, Level = LogLevel.Information,
        Message = "Placed order {OrderId} for {LoyaltyTier} customer {CustomerId}: {ItemCount} item(s), {OrderTotal} USD")]
    public static partial void OrderPlaced(this ILogger logger, int orderId, LoyaltyTier loyaltyTier, int customerId, int itemCount, decimal orderTotal);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Warning,
        Message = "Rejected order for customer {CustomerId}: {RejectionReason} ({RejectionDetail})")]
    public static partial void OrderRejected(this ILogger logger, int customerId, string rejectionReason, string rejectionDetail);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Information,
        Message = "{EntityType} {EntityId} was not found in the {DatabaseName} database")]
    public static partial void EntityNotFound(this ILogger logger, string entityType, int entityId, string databaseName);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Information,
        Message = "Simulated {OrderCount} orders: {PlacedCount} placed, {RejectedCount} rejected, {Revenue} USD revenue")]
    public static partial void OrdersSimulated(this ILogger logger, int orderCount, int placedCount, int rejectedCount, decimal revenue);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Warning,
        Message = "Reset the orders database by re-running its init script ({BatchCount} batches); {OrderCount} seeded orders remain")]
    public static partial void OrdersReset(this ILogger logger, int batchCount, int orderCount);

    [LoggerMessage(EventId = 1006, Level = LogLevel.Information,
        Message = "Saved review {ReviewId} for product {ProductId}: {Rating} star(s)")]
    public static partial void ReviewSubmitted(this ILogger logger, string reviewId, int productId, int rating);

    [LoggerMessage(EventId = 1007, Level = LogLevel.Warning,
        Message = "Rejected review for product {ProductId}: {RejectionReason} ({RejectionDetail})")]
    public static partial void ReviewRejected(this ILogger logger, int productId, string rejectionReason, string rejectionDetail);

    [LoggerMessage(EventId = 1008, Level = LogLevel.Information,
        Message = "Seeded {ReviewCount} sample reviews into the {ContainerName} Cosmos DB container")]
    public static partial void ReviewsSeeded(this ILogger logger, int reviewCount, string containerName);

    [LoggerMessage(EventId = 1009, Level = LogLevel.Information,
        Message = "The {ContainerName} Cosmos DB container already holds the sample reviews, so seeding was skipped")]
    public static partial void ReviewsAlreadySeeded(this ILogger logger, string containerName);
}
