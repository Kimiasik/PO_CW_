namespace SearchServer.Indexing;

// Immutable built index
public sealed class IndexSnapshot
{
    public IndexSnapshot(
        ConcurrentInvertedIndex index,
        string dataDirectory,
        string[] documentPaths,
        int[] documentLengths,
        long totalBytes,
        IndexBuildStats stats)
    {
        Index = index;
        DataDirectory = dataDirectory;
        DocumentPaths = documentPaths;
        DocumentLengths = documentLengths;
        TotalBytes = totalBytes;
        Stats = stats;

        long totalTerms = 0;
        foreach (var length in documentLengths)
        {
            totalTerms += length;
        }

        AverageDocumentLength = documentLengths.Length == 0 ? 0 : (double)totalTerms / documentLengths.Length;
    }

    public ConcurrentInvertedIndex Index { get; }

    public string DataDirectory { get; }

    // Doc id -> relative path
    public string[] DocumentPaths { get; }

    // Doc id -> term count
    public int[] DocumentLengths { get; }

    public long TotalBytes { get; }

    public double AverageDocumentLength { get; }

    public int DocumentCount => DocumentPaths.Length;

    public IndexBuildStats Stats { get; }
}

public sealed record IndexBuildStats(
    int Threads,
    int Segments,
    long TimeMs,
    long ListFilesMs,
    long IndexingMs,
    long FreezeMs,
    int Terms,
    long Postings);
