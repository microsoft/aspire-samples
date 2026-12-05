using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AspireShop.CatalogService;

/// <summary>
/// Domain metrics for the catalog. ServiceDefaults registers the "AspireShop.*" meters with OpenTelemetry.
/// Tags are limited to the filter, page direction, and lookup outcome so metric cardinality stays bounded.
/// </summary>
public sealed class CatalogTelemetry
{
    public const string Name = "AspireShop.Catalog";

    private readonly Counter<long> _pagesServed;
    private readonly Histogram<int> _pageItems;
    private readonly Counter<long> _itemLookups;
    private readonly UpDownCounter<long> _activeQueries;

    public CatalogTelemetry(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(Name);

        _pagesServed = meter.CreateCounter<long>(
            "aspireshop.catalog.pages.served",
            unit: "{page}",
            description: "Catalog pages served, by filter and page direction.");

        _pageItems = meter.CreateHistogram(
            "aspireshop.catalog.page.items",
            unit: "{item}",
            description: "Number of items returned per catalog page.",
            advice: new InstrumentAdvice<int> { HistogramBucketBoundaries = [0, 1, 2, 4, 8, 16, 32, 50] });

        _itemLookups = meter.CreateCounter<long>(
            "aspireshop.catalog.item.lookups",
            unit: "{lookup}",
            description: "Single catalog item lookups, by whether the item was found.");

        _activeQueries = meter.CreateUpDownCounter<long>(
            "aspireshop.catalog.queries.active",
            unit: "{query}",
            description: "Catalog database queries in flight, by query kind.");
    }

    /// <summary>
    /// Counts a catalog query as in flight until the returned scope is disposed.
    /// </summary>
    public ActiveQuery TrackQuery(string kind)
    {
        var tag = new KeyValuePair<string, object?>("aspireshop.catalog.query.kind", kind);
        _activeQueries.Add(1, tag);
        return new ActiveQuery(_activeQueries, tag);
    }

    public void PageServed(string filter, string direction, int itemCount)
    {
        var tags = new TagList
        {
            { "aspireshop.catalog.filter", filter },
            { "aspireshop.catalog.page.direction", direction }
        };

        _pagesServed.Add(1, tags);
        _pageItems.Record(itemCount, tags);
    }

    public void ItemLookedUp(bool found) =>
        _itemLookups.Add(1, new KeyValuePair<string, object?>("aspireshop.catalog.item.found", found));

    public readonly struct ActiveQuery(UpDownCounter<long> counter, KeyValuePair<string, object?> tag) : IDisposable
    {
        public void Dispose() => counter.Add(-1, tag);
    }
}
