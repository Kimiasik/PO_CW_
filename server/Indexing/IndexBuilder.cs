using System.Diagnostics;
using SearchServer.Concurrency;

namespace SearchServer.Indexing;

/// <summary>
/// Builds an <see cref="IndexSnapshot"/> from all *.txt files of a directory
/// using a <see cref="FixedThreadPool"/> with the requested number of threads.
///
/// Work decomposition: the sorted file list is cut into batches of
/// <see cref="BatchSize"/> documents, one pool task per batch. A task reads a
/// file, counts term frequencies in a thread-local dictionary and inserts the
/// whole document into the shared <see cref="ConcurrentInvertedIndex"/>.
/// Document ids are positions in the sorted file list, so they do not depend on
/// the thread count or the scheduling order, and every task writes only its own
/// cells of the documentLengths array (no sharing, no lock needed).
/// </summary>
public static class IndexBuilder
{
    public const int BatchSize = 128;

    public static IndexSnapshot Build(string dataDirectory, int threads, int segments, CancellationToken token = default)
    {
        if (!Directory.Exists(dataDirectory))
        {
            throw new DirectoryNotFoundException($"Dataset directory '{dataDirectory}' does not exist");
        }

        var total = Stopwatch.StartNew();
        using var pool = new FixedThreadPool(threads, queueCapacity: threads * 4, name: "indexer");

        // Phase 1: list documents (directories are scanned in parallel).
        var paths = ListDocuments(dataDirectory, pool);
        var listFilesMs = total.ElapsedMilliseconds;

        // Phase 2: tokenize documents and insert them into the shared index.
        var index = new ConcurrentInvertedIndex(segments);
        var lengths = new int[paths.Length];
        long totalBytes = 0;

        var indexing = Stopwatch.StartNew();
        for (var start = 0; start < paths.Length; start += BatchSize)
        {
            token.ThrowIfCancellationRequested();
            var from = start;
            var to = Math.Min(start + BatchSize, paths.Length);
            pool.Submit(() =>
            {
                var bytes = IndexBatch(dataDirectory, paths, from, to, index, lengths, token);
                Interlocked.Add(ref totalBytes, bytes);
            });
        }

        pool.WaitAll();
        var indexingMs = indexing.ElapsedMilliseconds;

        // Phase 3: seal posting lists (segments are sealed in parallel).
        var freeze = Stopwatch.StartNew();
        index.Freeze(pool);
        var freezeMs = freeze.ElapsedMilliseconds;

        total.Stop();
        var stats = new IndexBuildStats(
            threads, segments, total.ElapsedMilliseconds, listFilesMs, indexingMs, freezeMs,
            index.TermCount, index.PostingCount);

        return new IndexSnapshot(index, dataDirectory, paths, lengths, totalBytes, stats);
    }

    /// <summary>
    /// Returns relative paths of all *.txt files, sorted ordinally (deterministic
    /// doc ids). The directory tree is walked sequentially (it has only a few
    /// hundred directories), the file lists of the directories are read in
    /// parallel, one pool task per directory, each writing its own result slot.
    /// </summary>
    public static string[] ListDocuments(string dataDirectory, FixedThreadPool? pool = null)
    {
        var dirOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        var fileOptions = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };

        var directories = new List<string> { dataDirectory };
        directories.AddRange(Directory.GetDirectories(dataDirectory, "*", dirOptions));

        var perDirectory = new string[directories.Count][];
        for (var i = 0; i < directories.Count; i++)
        {
            var slot = i;
            void List() => perDirectory[slot] = Directory.GetFiles(directories[slot], "*.txt", fileOptions);
            if (pool is null)
            {
                List();
            }
            else
            {
                pool.Submit(List);
            }
        }

        pool?.WaitAll();

        var files = new List<string>();
        foreach (var list in perDirectory)
        {
            foreach (var file in list)
            {
                files.Add(Path.GetRelativePath(dataDirectory, file).Replace('\\', '/'));
            }
        }

        var result = files.ToArray();
        Array.Sort(result, StringComparer.Ordinal);
        return result;
    }

    private static long IndexBatch(
        string dataDirectory,
        string[] paths,
        int from,
        int to,
        ConcurrentInvertedIndex index,
        int[] lengths,
        CancellationToken token)
    {
        var frequencies = new Dictionary<string, int>(1024, StringComparer.Ordinal);
        var lookup = frequencies.GetAlternateLookup<ReadOnlySpan<char>>();
        long bytes = 0;

        for (var docId = from; docId < to; docId++)
        {
            token.ThrowIfCancellationRequested();
            string text;
            try
            {
                text = File.ReadAllText(Path.Combine(dataDirectory, paths[docId]));
            }
            catch (IOException)
            {
                continue; // unreadable document is skipped, it simply has no postings
            }

            bytes += text.Length;
            frequencies.Clear();
            var length = 0;
            Tokenizer.Tokenize(text, term =>
            {
                length++;
                lookup[term] = lookup.TryGetValue(term, out var count) ? count + 1 : 1;
            });

            lengths[docId] = length;
            index.AddDocument(docId, frequencies);
        }

        return bytes;
    }
}
