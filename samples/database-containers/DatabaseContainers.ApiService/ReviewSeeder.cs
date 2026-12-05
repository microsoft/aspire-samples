using System.Text.Json;
using Microsoft.Azure.Cosmos;

namespace DatabaseContainers.ApiService;

/// <summary>
/// Seeds the sample reviews from <c>data/cosmos/reviews.json</c> when the API starts, unless the container already holds them.
/// Cosmos DB has no init scripts, so Aspire creates the database and container, and the API seeds its own data.
/// </summary>
public sealed class ReviewSeeder(Container reviews, IHostEnvironment environment, ILogger<ReviewSeeder> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var activity = ReviewTelemetry.ActivitySource.StartActivity("seed reviews");

        await using var file = File.OpenRead(Path.Combine(environment.ContentRootPath, "data", "cosmos", "reviews.json"));
        var seed = await JsonSerializer.DeserializeAsync<List<Review>>(file, JsonSerializerOptions.Web, cancellationToken) ?? [];

        var seeded = await reviews.SeedReviewsAsync(seed, cancellationToken);
        activity?.SetTag("outfitters.reviews.seeded", seeded);

        if (seeded > 0)
        {
            logger.ReviewsSeeded(seeded, reviews.Id);
        }
        else
        {
            logger.ReviewsAlreadySeeded(reviews.Id);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
