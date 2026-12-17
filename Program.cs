using Raven.Client.Documents;
using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Linq;
using Raven.Client.Documents.Operations.Indexes;
using Raven.Client.ServerWide;
using Raven.Client.ServerWide.Operations;
using Raven.Embedded;

const int documentCount = 250_000;
const int pageSize = 25;
const int sampleCount = 5;

(string? Term, int Hits)[] scenarios =
[
    (null, documentCount),
    ("matchtiny", 250),
    ("matchsmall", 2_500),
    ("matchmedium", 25_000),
    ("matchlarge", 50_000),
    ("matchbroad", 100_000),
    ("matchall", documentCount),
    ("matchvaried", documentCount)
];

var sorts = Enum.GetValues<Sort>();
var generatedQueries = new List<string>();
var dataDirectory = Directory.CreateTempSubdirectory("ravendb-corax-score-");

try
{
    using var server = EmbeddedServer.Instance;
    server.StartServer(new ServerOptions
    {
        DataDirectory = dataDirectory.FullName,
        FrameworkVersion = "10.0.x",
        ServerUrl = "http://127.0.0.1:0",
        CommandLineArgs = { "--RunInMemory=true", "--ServerUrl.Tcp=tcp://127.0.0.1:0" }
    });

    var store = await server.GetDocumentStoreAsync(
        new DatabaseOptions(new DatabaseRecord("CoraxScoreRepro")
        {
            Settings = { ["RunInMemory"] = "true" }
        }));

    var version = await store.Maintenance.Server.SendAsync(new GetBuildNumberOperation());

    Console.WriteLine($"RavenDB {version.FullVersion} (build {version.BuildVersion})");
    Console.WriteLine($"{documentCount:N0} documents | page size {pageSize} | {sampleCount} samples");
    Console.WriteLine("All durations are server medians in milliseconds.");
    Console.WriteLine("Creating documents...");

    await using(var bulk = store.BulkInsert())
    {
        for(var i = 0; i < documentCount; i++)
        {
            // Unique names, deliberately shuffled relative to insertion order.
            long position = i * 104729L % documentCount;
            await bulk.StoreAsync(new SortItem
            {
                Id = $"sortitems/{i:D6}",
                Name = $"Item{position:D6}",
                Category = $"Category{position % 20:D2}",
                // Eleven tokens per document with controlled selectivity and term frequency.
                SearchText = string.Join(" ",
                    i < 250 ? "matchtiny" : "misstiny",
                    i < 2_500 ? "matchsmall" : "misssmall",
                    i < 25_000 ? "matchmedium" : "missmedium",
                    i < 50_000 ? "matchlarge" : "misslarge",
                    i < 100_000 ? "matchbroad" : "missbroad",
                    "matchall",
                    string.Join(" ", Enumerable.Range(0, 5)
                        .Select(n => n <= i % 5 ? "matchvaried" : "filler")))
            });
        }
    }

    foreach(var engine in new[] { SearchEngineType.Corax, SearchEngineType.Lucene })
    {
        var indexName = $"SortItems/ByName/{engine}";
        await store.Maintenance.SendAsync(new PutIndexesOperation(new IndexDefinition
        {
            Name = indexName,
            Configuration = { ["Indexing.Static.SearchEngineType"] = engine.ToString() },
            Maps = { "from item in docs.SortItems select new { item.Name, item.Category, item.SearchText }" },
            Fields =
            {
                [nameof(SortItem.SearchText)] = new IndexFieldOptions { Indexing = FieldIndexing.Search }
            }
        }));

        await QueryAsync(indexName, null, documentCount, Sort.Name, waitForIndex: true);

        var actualEngine = (await store.Maintenance.SendAsync(
            new GetIndexStatisticsOperation(indexName))).SearchEngineType;

        if(actualEngine != engine)
            throw new InvalidOperationException($"Expected {engine}, got {actualEngine}.");

        Console.WriteLine($"\n{actualEngine}");
        Console.WriteLine($"{"Search",-14} {"Hits",8} {"Name",8} {"Score",8} {"Score+Name",12} {"Category+Name",14} {"Same page",10}");

        foreach(var (term, hits) in scenarios)
        {
            var samples = sorts.ToDictionary(sort => sort, _ => new List<long>());

            // Warm up each query before collecting measurements.
            var captureRql = term is null || term == "matchall";
            foreach(var sort in sorts)
                await QueryAsync(indexName, term, hits, sort, captureRql: captureRql);

            var samePage = true;
            for(var sample = 0; sample < sampleCount; sample++)
            {
                // Alternate sort order to reduce execution-order bias.
                var order = sample % 2 == 0 ? sorts.AsEnumerable() : sorts.Reverse();
                var pages = new Dictionary<Sort, string[]>();

                foreach(var sort in order)
                {
                    var result = await QueryAsync(indexName, term, hits, sort);
                    samples[sort].Add(result.Milliseconds);
                    pages[sort] = result.Ids;
                }

                samePage &= pages[Sort.Name].SequenceEqual(pages[Sort.ScoreThenName]);
            }

            long Median(Sort sort) => samples[sort].Order().ElementAt(sampleCount / 2);
            Console.WriteLine($"{term ?? "(none)",-14} {hits,8} {Median(Sort.Name),8} {Median(Sort.Score),8} " +
                              $"{Median(Sort.ScoreThenName),12} {Median(Sort.CategoryThenName),14} {samePage,10}");
        }
    }

    Console.WriteLine("\nGenerated RQL without search and with matchall:");
    foreach(var rql in generatedQueries.Distinct())
        Console.WriteLine(rql);

    async Task<(long Milliseconds, string[] Ids)> QueryAsync(
        string indexName, string? term, int expectedHits, Sort sort,
        bool waitForIndex = false, bool captureRql = false)
    {
        using var session = store.OpenAsyncSession();
        var query = session.Query<SortItem>(indexName)
            .Statistics(out var stats)
            .Customize(options =>
            {
                options.NoCaching();
                if(waitForIndex)
                    options.WaitForNonStaleResults(TimeSpan.FromMinutes(2));
                if(captureRql)
                    options.BeforeQueryExecuted(q => generatedQueries.Add(q.Query));
            });

        if(term is not null)
            query = query.Search(x => x.SearchText, term);

        IQueryable<SortItem> sorted = sort switch
        {
            Sort.Name => query.OrderBy(x => x.Name),
            Sort.Score => query.OrderByScore(),
            Sort.ScoreThenName => query.OrderByScore().ThenBy(x => x.Name),
            Sort.CategoryThenName => query.OrderBy(x => x.Category).ThenBy(x => x.Name),
            _ => throw new ArgumentOutOfRangeException(nameof(sort))
        };

        // Let unexpected server errors fail the repro with the query context.
        List<SortItem> items;
        try
        {
            items = await sorted.Skip(0).Take(pageSize).ToListAsync();
        } catch(Exception ex)
        {
            throw new InvalidOperationException(
                $"Query failed: {indexName}, term={term ?? "(none)"}, sort={sort}", ex);
        }

        if(stats.IsStale || stats.IndexName != indexName ||
            stats.TotalResults != expectedHits || items.Count != Math.Min(pageSize, expectedHits))
            throw new InvalidOperationException(
                $"Unexpected result: index={stats.IndexName}, term={term}, sort={sort}, " +
                $"stale={stats.IsStale}, hits={stats.TotalResults}/{expectedHits}, page={items.Count}.");

        return (stats.DurationInMs, items.Select(x => x.Id).ToArray());
    }
} finally
{
    dataDirectory.Delete(recursive: true);
}

internal sealed class SortItem
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string Category { get; set; } = null!;
    public string SearchText { get; set; } = null!;
}

internal enum Sort { Name, Score, ScoreThenName, CategoryThenName }
