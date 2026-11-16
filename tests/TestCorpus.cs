namespace SearchServer.Tests;

/// <summary>Creates a small deterministic corpus of text files in a temporary directory.</summary>
public sealed class TestCorpus : IDisposable
{
    private static readonly string[] Vocabulary =
    [
        "space", "alien", "invasion", "ship", "planet", "zombie", "comedy", "horror", "house", "ghost",
        "romance", "wedding", "detective", "murder", "mystery", "cowboy", "desert", "robot", "future",
        "music", "dance", "war", "soldier", "ocean", "shark", "school", "teacher", "dragon", "castle", "king",
    ];

    public TestCorpus(int documents = 300, int seed = 7)
    {
        Root = Path.Combine(Path.GetTempPath(), "search-tests-" + Guid.NewGuid().ToString("N"));
        var rng = new Random(seed);
        for (var i = 0; i < documents; i++)
        {
            var dir = Path.Combine(Root, $"part{i % 4}");
            Directory.CreateDirectory(dir);
            var words = Enumerable.Range(0, rng.Next(20, 200)).Select(_ => Vocabulary[rng.Next(Vocabulary.Length)]);
            File.WriteAllText(Path.Combine(dir, $"doc{i:D4}.txt"), "The " + string.Join(' ', words) + ".");
        }

        // Hand-written documents with known content for ranking tests.
        Directory.CreateDirectory(Path.Combine(Root, "known"));
        File.WriteAllText(Path.Combine(Root, "known", "parallel.txt"), "A thread pool makes parallel computing fast. Parallel parallel!");
        File.WriteAllText(Path.Combine(Root, "known", "mutex.txt"), "The mutex protects shared state from a race condition.");
    }

    public string Root { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // best effort cleanup of the temp directory
        }
    }
}
