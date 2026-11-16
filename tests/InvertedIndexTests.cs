using SearchServer.Indexing;

namespace SearchServer.Tests;

public class InvertedIndexTests
{
    [Theory]
    [InlineData(1, 8)]
    [InlineData(64, 8)]
    [InlineData(1024, 16)]
    public void ConcurrentInsertsMatchSequentialReference(int segments, int writers)
    {
        // Every document contains term "common", a term unique to the document
        // and a term shared by documents with the same id modulo 7.
        const int documents = 4000;
        var index = new ConcurrentInvertedIndex(segments);

        var threads = Enumerable.Range(0, writers).Select(w => new Thread(() =>
        {
            for (var doc = w; doc < documents; doc += writers)
            {
                index.AddDocument(doc, new Dictionary<string, int>
                {
                    ["common"] = 1,
                    [$"unique{doc}"] = 2,
                    [$"mod{doc % 7}"] = 3,
                });
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        index.Freeze();

        Assert.Equal(documents + 7 + 1, index.TermCount);
        Assert.Equal(documents * 3, index.PostingCount);

        var common = index.GetPostings("common")!;
        Assert.Equal(Enumerable.Range(0, documents), common.DocIds.ToArray());

        for (var doc = 0; doc < documents; doc++)
        {
            var unique = index.GetPostings($"unique{doc}")!;
            Assert.Equal([doc], unique.DocIds.ToArray());
            Assert.Equal([2], unique.Frequencies.ToArray());
        }

        for (var m = 0; m < 7; m++)
        {
            var expected = Enumerable.Range(0, documents).Where(d => d % 7 == m).ToArray();
            Assert.Equal(expected, index.GetPostings($"mod{m}")!.DocIds.ToArray());
        }
    }

    [Fact]
    public void UnknownTermReturnsNull()
    {
        var index = new ConcurrentInvertedIndex(4);
        index.AddDocument(0, new Dictionary<string, int> { ["alpha"] = 1 });
        index.Freeze();
        Assert.Null(index.GetPostings("beta"));
    }

    [Fact]
    public void AddAfterFreezeThrows()
    {
        var index = new ConcurrentInvertedIndex(4);
        index.Freeze();
        Assert.Throws<InvalidOperationException>(() =>
            index.AddDocument(0, new Dictionary<string, int> { ["x"] = 1 }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(100)]
    public void SegmentCountMustBePowerOfTwo(int segments)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrentInvertedIndex(segments));
    }

    [Fact]
    public void ManyTermsTriggerResizeWithoutLosingEntries()
    {
        var index = new ConcurrentInvertedIndex(1);
        var terms = Enumerable.Range(0, 50_000).ToDictionary(i => $"term{i}", i => 1);
        index.AddDocument(0, terms);
        index.Freeze();

        Assert.Equal(50_000, index.TermCount);
        Assert.All(terms.Keys, t => Assert.NotNull(index.GetPostings(t)));
    }
}
