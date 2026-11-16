namespace SearchServer.Indexing;

public enum IndexState
{
    Empty,
    Building,
    Ready,
    Rebuilding,
}

/// <summary>
/// Owns the active <see cref="IndexSnapshot"/> and serializes index builds.
///
/// Readers call <see cref="Current"/> and work with the returned immutable
/// snapshot. A new index is built off to the side and published with a single
/// volatile write, so searches never see a half-built index, and searches that
/// already hold the old snapshot finish on it. Only one build may run at a time
/// (guarded by an Interlocked flag); a second request gets
/// <see cref="BuildInProgressException"/>.
/// </summary>
public sealed class IndexManager
{
    private readonly ILogger<IndexManager> _logger;
    private volatile IndexSnapshot? _current;
    private int _building; // 0 = idle, 1 = build running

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

    /// <summary>
    /// Builds a new index on a dedicated thread (so ASP.NET request threads are
    /// not blocked) and atomically publishes it.
    /// </summary>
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
            _current = snapshot; // volatile write publishes the fully built index

            // The old index (hundreds of MB) is unreachable now; reclaim it eagerly
            // so that repeated benchmark builds do not double the memory footprint.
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
