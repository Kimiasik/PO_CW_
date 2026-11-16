using SearchServer.Indexing;

namespace SearchServer.Tests;

public class IndexBuilderTests : IClassFixture<IndexBuilderTests.CorpusFixture>
{
    private readonly CorpusFixture _fixture;

    public IndexBuilderTests(CorpusFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>
    /// The parallel build must produce exactly the same index as a simple
    /// sequential reference implementation, for any thread and segment count.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 64)]
    [InlineData(4, 1)]
    [InlineData(8, 64)]
    [InlineData(16, 256)]
    public void ParallelBuildMatchesSequentialReference(int threads, int segments)
    {
        var snapshot = IndexBuilder.Build(_fixture.Corpus.Root, threads, segments);

        Assert.Equal(_fixture.ReferencePaths, snapshot.DocumentPaths);
        Assert.Equal(_fixture.ReferenceLengths, snapshot.DocumentLengths);
        Assert.Equal(_fixture.Reference.Count, snapshot.Stats.Terms);

        foreach (var (term, postings) in _fixture.Reference)
        {
            var actual = snapshot.Index.GetPostings(term);
            Assert.NotNull(actual);
            Assert.Equal(postings.Select(p => p.Doc), actual!.DocIds.ToArray());
            Assert.Equal(postings.Select(p => p.Tf), actual.Frequencies.ToArray());
        }
    }

    [Fact]
    public void MissingDirectoryThrows()
    {
        Assert.Throws<DirectoryNotFoundException>(() => IndexBuilder.Build("/definitely/missing/dir", 2, 4));
    }

    [Fact]
    public void ListDocumentsIsSortedAndRelative()
    {
        var paths = IndexBuilder.ListDocuments(_fixture.Corpus.Root);
        Assert.Equal(paths.OrderBy(p => p, StringComparer.Ordinal), paths);
        Assert.All(paths, p => Assert.False(Path.IsPathRooted(p)));
        Assert.Contains("known/parallel.txt", paths);
    }

    public sealed class CorpusFixture : IDisposable
    {
        public CorpusFixture()
        {
            Corpus = new TestCorpus();
            ReferencePaths = Directory.GetFiles(Corpus.Root, "*.txt", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(Corpus.Root, p).Replace('\\', '/'))
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();

            // Sequential reference: plain dictionaries, one document after another.
            Reference = new Dictionary<string, List<(int Doc, int Tf)>>();
            ReferenceLengths = new int[ReferencePaths.Length];
            for (var doc = 0; doc < ReferencePaths.Length; doc++)
            {
                var counts = new Dictionary<string, int>();
                var length = 0;
                Tokenizer.Tokenize(File.ReadAllText(Path.Combine(Corpus.Root, ReferencePaths[doc])), t =>
                {
                    length++;
                    var s = t.ToString();
                    counts[s] = counts.GetValueOrDefault(s) + 1;
                });
                ReferenceLengths[doc] = length;
                foreach (var (term, tf) in counts)
                {
                    if (!Reference.TryGetValue(term, out var list))
                    {
                        Reference[term] = list = new List<(int, int)>();
                    }

                    list.Add((doc, tf));
                }
            }
        }

        public TestCorpus Corpus { get; }

        public string[] ReferencePaths { get; }

        public int[] ReferenceLengths { get; }

        public Dictionary<string, List<(int Doc, int Tf)>> Reference { get; }

        public void Dispose() => Corpus.Dispose();
    }
}
