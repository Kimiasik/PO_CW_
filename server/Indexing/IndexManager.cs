namespace SearchServer.Indexing;

public enum IndexState
{
    Empty,
    Building,
    Ready,
    Rebuilding,
}

// Holds the current snapshot; one build at a time
public sealed class IndexManager
{
    private readonly ILogger<IndexManager> _logger;
    private volatile IndexSnapshot? _current;
    private int _building; // 1 = build running

    public IndexManager(ILogger<IndexManager> logger)
    {
        _logger = logger;
    }

    public IndexSnapshot? Current => _current;

    public IndexState State
    {
        get
        {
            var building = Volatile.Read(ref _building) == 1;
            return (_current, building) switch
            {
                (null, false) => IndexState.Empty,
                (null, true) => IndexState.Building,
                (_, true) => IndexState.Rebuilding,
                _ => IndexState.Ready,
            };
        }
    }

    // Builds a new index and publishes it atomically
    public async Task<IndexSnapshot> BuildAsync(string dataDirectory, int threads, int segments, CancellationToken token = default)
    {
        if (Interlocked.CompareExchange(ref _building, 1, 0) != 0)
        {
            throw new BuildInProgressException();
        }

        try
        {
            _logger.LogInformation("Index build started: dir={Dir} threads={Threads} segments={Segments}", dataDirectory, threads, segments);
            var snapshot = await Task.Factory.StartNew(
                () => IndexBuilder.Build(dataDirectory, threads, segments, token),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            var hadPrevious = _current is not null;
            _current = snapshot; // volatile publish

            // Free the old index right away
            if (hadPrevious)
            {
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }

            _logger.LogInformation(
                "Index build finished: docs={Docs} terms={Terms} postings={Postings} time={Time}ms (list={List}ms, index={Index}ms, freeze={Freeze}ms)",
                snapshot.DocumentCount, snapshot.Stats.Terms, snapshot.Stats.Postings, snapshot.Stats.TimeMs,
                snapshot.Stats.ListFilesMs, snapshot.Stats.IndexingMs, snapshot.Stats.FreezeMs);
            return snapshot;
        }
        finally
        {
            Volatile.Write(ref _building, 0);
        }
    }
}

public sealed class BuildInProgressException() : Exception("Index build is already in progress");
