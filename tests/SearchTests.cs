using SearchServer.Indexing;
using SearchServer.Llm;
using SearchServer.Search;

namespace SearchServer.Tests;

public class SearchTests : IDisposable
{
    private readonly TestCorpus _corpus = new();
    private readonly IndexSnapshot _snapshot;
    private readonly SearchService _search = new();

    public SearchTests()
    {
        _snapshot = IndexBuilder.Build(_corpus.Root, 4, 16);
    }

    public void Dispose() => _corpus.Dispose();

    [Fact]
    public void TokenizerLowercasesAndDropsStopWords()
    {
        var terms = Tokenizer.DistinctTerms("The Thread-Pool and THE mutex<br />don't x 42");
        Assert.Equal(["thread", "pool", "mutex", "dont", "42"], terms);
    }

    [Fact]
    public void FindsDocumentWithRareTermFirst()
    {
        var outcome = _search.Search(_snapshot, [new WeightedTerm("mutex", 1)], 10);
        var hit = Assert.Single(outcome.Results);
        Assert.Equal("known/mutex.txt", hit.DocId);
        Assert.Contains("mutex", hit.Snippet, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OrSemanticsReturnsUnionRankedByScore()
    {
        var outcome = _search.Search(_snapshot, [new WeightedTerm("parallel", 1), new WeightedTerm("mutex", 1)], 10);
        Assert.Equal(["known/mutex.txt", "known/parallel.txt"], outcome.Results.Select(r => r.DocId).OrderBy(x => x, StringComparer.Ordinal));
        Assert.True(outcome.Results[0].Score >= outcome.Results[1].Score);
    }

    [Fact]
    public void ResultsAreSortedAndLimitedByTopK()
    {
        var outcome = _search.Search(_snapshot, [new WeightedTerm("zombie", 1), new WeightedTerm("ghost", 1)], 5);
        Assert.Equal(5, outcome.Results.Count);
        for (var i = 1; i < outcome.Results.Count; i++)
        {
            Assert.True(outcome.Results[i - 1].Score >= outcome.Results[i].Score);
        }
    }

    [Fact]
    public void UnknownTermGivesNoResults()
    {
        Assert.Empty(_search.Search(_snapshot, [new WeightedTerm("nonexistentterm", 1)], 10).Results);
    }

    [Fact]
    public void ParallelSearchesReturnSameResultsAsSequential()
    {
        var queries = new[] { "space", "zombie", "ghost", "robot", "king" };
        var expected = queries.ToDictionary(q => q, q => Ids(q));

        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i =>
        {
            var q = queries[i % queries.Length];
            Assert.Equal(expected[q], Ids(q));
        });

        string[] Ids(string q) => _search.Search(_snapshot, [new WeightedTerm(q, 1)], 10).Results.Select(r => r.DocId).ToArray();
    }

    [Fact]
    public void ParseTermsExtractsDistinctNewTerms()
    {
        const string answer = """{"keywords": ["Alien", "spaceship", "space"], "synonyms": ["extraterrestrial", "outer space", "the"]}""";
        var terms = QueryExpansionService.ParseTerms(answer, ["space", "alien"]);
        Assert.Equal(["spaceship", "extraterrestrial", "outer"], terms);
    }

    [Fact]
    public void ParseTermsLimitsCount()
    {
        var words = string.Join(",", Enumerable.Range(0, 30).Select(i => $"\"word{i}\""));
        var terms = QueryExpansionService.ParseTerms($$"""{"keywords": [{{words}}]}""", []);
        Assert.Equal(QueryExpansionService.MaxExpandedTerms, terms.Count);
    }
}
