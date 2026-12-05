using System.Diagnostics;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Azure.Cosmos;
using Npgsql;

namespace DatabaseContainers.ApiService;

/// <summary>
/// Reads and submits product reviews. The reviews are JSON documents in Azure Cosmos DB, partitioned by product ID,
/// and each review's product is checked against the PostgreSQL catalog first.
/// </summary>
public sealed class ReviewService(
    NpgsqlConnection catalogDb,
    Container reviews,
    ReviewTelemetry telemetry,
    ILogger<ReviewService> logger)
{
    public const int MaxAuthorLength = 50;
    public const int MaxTitleLength = 100;
    public const int MaxCommentLength = 1000;

    public async Task<Results<Ok<List<Review>>, ProblemHttpResult>> GetReviewsAsync(int productId, CancellationToken cancellationToken)
    {
        Activity.Current?.SetTag("outfitters.product.id", productId);

        if (await catalogDb.FindProductAsync(productId, cancellationToken) is null)
        {
            logger.EntityNotFound("Product", productId, "catalog");
            return ProductNotFound(productId);
        }

        return TypedResults.Ok(await reviews.GetReviewsAsync(productId, cancellationToken));
    }

    public async Task<Results<Created<Review>, ValidationProblem, ProblemHttpResult>> SubmitReviewAsync(
        int productId, SubmitReviewRequest request, CancellationToken cancellationToken)
    {
        using var activity = ReviewTelemetry.ActivitySource.StartActivity("submit review");
        activity?.SetTag("outfitters.product.id", productId);
        activity?.SetTag("outfitters.review.rating", request.Rating);

        if (Validate(request) is { } errors)
        {
            RecordRejection(activity, productId, "invalid_request", errors.First().Value[0]);
            return TypedResults.ValidationProblem(errors, title: "Invalid review");
        }

        if (await catalogDb.FindProductAsync(productId, cancellationToken) is null)
        {
            RecordRejection(activity, productId, "product_not_found", $"No product exists with ID {productId}.");
            return ProductNotFound(productId);
        }

        var review = await reviews.AddReviewAsync(new Review(
            Guid.NewGuid().ToString(),
            productId,
            request.Author.Trim(),
            request.Rating,
            request.Title.Trim(),
            request.Comment.Trim(),
            DateTimeOffset.UtcNow), cancellationToken);

        activity?.SetTag("outfitters.review.id", review.Id);
        activity?.SetTag("outfitters.review.outcome", "saved");

        telemetry.ReviewSubmitted(review.Rating);
        logger.ReviewSubmitted(review.Id, review.ProductId, review.Rating);

        return TypedResults.Created($"/products/{productId}/reviews", review);
    }

    private static Dictionary<string, string[]>? Validate(SubmitReviewRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        // JSON deserialization doesn't enforce non-nullable properties, so missing text arrives as null
        AddTextError(errors, "author", request.Author, MaxAuthorLength);
        AddTextError(errors, "title", request.Title, MaxTitleLength);
        AddTextError(errors, "comment", request.Comment, MaxCommentLength);

        if (request.Rating is < 1 or > 5)
        {
            errors["rating"] = ["The rating must be between 1 and 5."];
        }

        return errors.Count > 0 ? errors : null;
    }

    private static void AddTextError(Dictionary<string, string[]> errors, string name, string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors[name] = [$"The {name} is required."];
        }
        else if (value.Trim().Length > maxLength)
        {
            errors[name] = [$"The {name} can be at most {maxLength} characters."];
        }
    }

    private void RecordRejection(Activity? activity, int productId, string reason, string detail)
    {
        activity?.SetTag("outfitters.review.outcome", "rejected");
        activity?.SetTag("outfitters.review.rejection_reason", reason);
        activity?.AddEvent(new("review.rejected"));

        logger.ReviewRejected(productId, reason, detail);
    }

    private static ProblemHttpResult ProductNotFound(int productId) =>
        TypedResults.Problem(title: "Product not found", detail: $"No product exists with ID {productId}.", statusCode: StatusCodes.Status404NotFound);
}
