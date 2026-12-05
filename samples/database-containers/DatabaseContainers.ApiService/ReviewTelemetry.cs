using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace DatabaseContainers.ApiService;

/// <summary>
/// Domain traces and metrics for product reviews. ServiceDefaults registers the "ContosoOutfitters.*" meters and
/// activity sources with OpenTelemetry. Product and review IDs only appear on spans and logs, never as metric tags.
/// </summary>
public sealed class ReviewTelemetry
{
    public const string Name = "ContosoOutfitters.Reviews";

    public static readonly ActivitySource ActivitySource = new(Name);

    private readonly Counter<long> _submitted;

    public ReviewTelemetry(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(Name);

        _submitted = meter.CreateCounter<long>(
            "outfitters.reviews.submitted",
            unit: "{review}",
            description: "Product reviews submitted, by star rating.");
    }

    public void ReviewSubmitted(int rating) =>
        _submitted.Add(1, new KeyValuePair<string, object?>("outfitters.review.rating", rating));
}
