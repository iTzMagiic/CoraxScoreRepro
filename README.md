# RavenDB Corax: slow score sorting with a secondary field

## Description

I first noticed this performance issue on my RavenDB server while browsing and searching approximately 150,000 product records. Queries without a search term were especially slow when using:

```csharp
query.OrderByScore().ThenBy(x => x.Name)
```

The reproduction shows that the slowdown also occurs with full-text search and becomes more pronounced as the number of matching documents increases. Sorting by score alone or by ordinary fields is considerably faster.

## Reproduction

Requires the .NET 10 SDK. The project uses RavenDB Embedded and the client version 7.2.11; no separate server is required.

```sh
dotnet run -c Release
```

Two static indexes use the same definition and documents, differing only in their search engine (Corax or Lucene). Queries are warmed up and executed five times with client caching disabled. The test verifies the actual search engine, index name, non-stale results, total hits and page size.

I reproduced the issue with `RunInMemory` enabled and disabled, testing both Corax-first and Lucene-first execution orders.

## Results

RavenDB 7.2.11 (build 72074), 250,000 documents, page size 25. Representative median server durations in milliseconds:

| Search term | Hits | Corax: Score + Name | Lucene: Score + Name |
| --- | ---: | ---: | ---: |
| None | 250,000 | 735 | 10 |
| matchtiny | 250 | 0 | 0 |
| matchsmall | 2,500 | 3 | 0 |
| matchmedium | 25,000 | 50 | 1 |
| matchlarge | 50,000 | 104 | 1 |
| matchbroad | 100,000 | 236 | 3 |
| matchall | 250,000 | 705 | 8 |
| matchvaried | 250,000 | 682 | 6 |

### Sorting without a search term

| Sort order | Corax (ms) | Lucene (ms) |
| --- | ---: | ---: |
| Name | 2 | 4 |
| Score | 2 | 4 |
| Score + Name | 735 | 10 |
| Category + Name | 15 | 7 |

The `matchvaried` scenario varies term frequency and returns a different first page when sorted by score and name rather than name alone, for both engines. The slowdown persists. A reported 0 ms is below the timer's millisecond resolution.

The generated RQL for both engines is printed by the reproduction. For example:

```sql
from index 'SortItems/ByName/Corax'
order by score(), Name
limit 0, 25
```

## Expected behavior

Adding a secondary field sort after score ordering should not cause such a large performance penalty for broad queries. Is this a known limitation of Corax's multi-field sorting, or could it be optimized?
