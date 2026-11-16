using SearchServer.Concurrency;

namespace SearchServer.Indexing;

/// <summary>
/// Self-implemented thread-safe inverted index: term -> <see cref="PostingList"/>.
///
/// The term table is a hash table with separate chaining, split into
/// <c>segments</c> independent parts (lock striping). The segment of a term is
/// chosen by the high bits of its FNV-1a hash and every segment has its own
/// lock, its own bucket array and its own resize. Threads that insert terms of
/// different segments therefore never block each other. With segments = 1 the
/// structure degrades to a hash table behind one global lock, which is used as
/// the baseline in the scalability experiments.
///
/// Lifecycle: many writers call <see cref="AddDocument"/> concurrently, then a
/// single <see cref="Freeze"/> call seals the index. After that the index is
/// immutable and readers use it without locks (the snapshot reference is
/// published with a memory barrier by IndexManager).
/// </summary>
public sealed class ConcurrentInvertedIndex
{
    private const int InitialBucketsPerSegment = 1024;
    private const double MaxLoadFactor = 0.75;

    private readonly Segment[] _segments;
    private readonly int _segmentShift;
    private volatile bool _frozen;
    private long _postingCount;

    public ConcurrentInvertedIndex(int segments = 64)
    {
        if (segments < 1 || (segments & (segments - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segments), "segments must be a power of two");
        }

        _segments = new Segment[segments];
        for (var i = 0; i < segments; i++)
        {
            _segments[i] = new Segment(InitialBucketsPerSegment);
        }

        _segmentShift = 32 - Log2(segments);
    }

    public int SegmentCount => _segments.Length;

    public bool IsFrozen => _frozen;

    public long PostingCount => Interlocked.Read(ref _postingCount);

    public int TermCount
    {
        get
        {
            var total = 0;
            foreach (var segment in _segments)
            {
                lock (segment)
                {
                    total += segment.Count;
                }
            }

            return total;
        }
    }

    /// <summary>
    /// Adds all postings of one document. Terms are grouped by segment first, so
    /// every touched segment is locked exactly once per document.
    /// Thread-safe; must not be called after <see cref="Freeze"/>.
    /// </summary>
    public void AddDocument(int docId, IReadOnlyCollection<KeyValuePair<string, int>> termFrequencies)
    {
        if (_frozen)
        {
            throw new InvalidOperationException("Index is frozen");
        }

        var n = termFrequencies.Count;
        if (n == 0)
        {
            return;
        }

        var segmentOf = new int[n];
        var hashes = new uint[n];
        var items = new KeyValuePair<string, int>[n];
        var k = 0;
        foreach (var pair in termFrequencies)
        {
            var hash = Hash(pair.Key);
            hashes[k] = hash;
            segmentOf[k] = _segments.Length == 1 ? 0 : (int)(hash >> _segmentShift);
            items[k] = pair;
            k++;
        }

        // Sort an index permutation by segment number (counting sort).
        var order = SortBySegment(segmentOf, _segments.Length);

        var start = 0;
        while (start < n)
        {
            var segIndex = segmentOf[order[start]];
            var end = start;
            while (end < n && segmentOf[order[end]] == segIndex)
            {
                end++;
            }

            var segment = _segments[segIndex];
            lock (segment)
            {
                for (var j = start; j < end; j++)
                {
                    var idx = order[j];
                    segment.GetOrAdd(items[idx].Key, hashes[idx]).Add(docId, items[idx].Value);
                }
            }

            start = end;
        }

        Interlocked.Add(ref _postingCount, n);
    }

    /// <summary>
    /// Seals every posting list (sort by doc id, trim capacity) and makes the
    /// index read-only. Segments are independent, so when a pool is given they
    /// are sealed in parallel, one task per segment.
    /// </summary>
    public void Freeze(FixedThreadPool? pool = null)
    {
        foreach (var segment in _segments)
        {
            if (pool is null)
            {
                SealSegment(segment);
            }
            else
            {
                pool.Submit(() => SealSegment(segment));
            }
        }

        pool?.WaitAll();
        _frozen = true;

        static void SealSegment(Segment segment)
        {
            lock (segment)
            {
                segment.SealAll();
            }
        }
    }

    /// <summary>
    /// Returns the postings of <paramref name="term"/> or null. Lock-free after
    /// <see cref="Freeze"/>; before that it takes the segment lock.
    /// </summary>
    public PostingList? GetPostings(string term)
    {
        var hash = Hash(term);
        var segment = _segments[_segments.Length == 1 ? 0 : (int)(hash >> _segmentShift)];
        if (_frozen)
        {
            return segment.Find(term, hash);
        }

        lock (segment)
        {
            return segment.Find(term, hash);
        }
    }

    /// <summary>32-bit FNV-1a hash of the UTF-16 code units of the term.</summary>
    public static uint Hash(string term)
    {
        var hash = 2166136261u;
        foreach (var c in term)
        {
            hash ^= c;
            hash *= 16777619u;
        }

        // Final avalanche so that the high bits (segment) depend on all characters.
        hash ^= hash >> 15;
        hash *= 0x2c1b3c6du;
        hash ^= hash >> 12;
        return hash;
    }

    private static int[] SortBySegment(int[] segmentOf, int segmentCount)
    {
        var counts = new int[segmentCount + 1];
        foreach (var s in segmentOf)
        {
            counts[s + 1]++;
        }

        for (var i = 1; i < counts.Length; i++)
        {
            counts[i] += counts[i - 1];
        }

        var order = new int[segmentOf.Length];
        for (var i = 0; i < segmentOf.Length; i++)
        {
            order[counts[segmentOf[i]]++] = i;
        }

        return order;
    }

    private static int Log2(int value)
    {
        var log = 0;
        while ((1 << log) < value)
        {
            log++;
        }

        return log;
    }

    /// <summary>One stripe of the term table: chained hash table guarded by its own monitor.</summary>
    private sealed class Segment
    {
        private Entry?[] _buckets;

        public Segment(int capacity)
        {
            _buckets = new Entry?[capacity];
        }

        public int Count { get; private set; }

        public PostingList? Find(string term, uint hash)
        {
            for (var e = _buckets[hash & (uint)(_buckets.Length - 1)]; e is not null; e = e.Next)
            {
                if (e.Hash == hash && string.Equals(e.Term, term, StringComparison.Ordinal))
                {
                    return e.Postings;
                }
            }

            return null;
        }

        public PostingList GetOrAdd(string term, uint hash)
        {
            var bucket = hash & (uint)(_buckets.Length - 1);
            for (var e = _buckets[bucket]; e is not null; e = e.Next)
            {
                if (e.Hash == hash && string.Equals(e.Term, term, StringComparison.Ordinal))
                {
                    return e.Postings;
                }
            }

            if (Count + 1 > _buckets.Length * MaxLoadFactor)
            {
                Resize();
                bucket = hash & (uint)(_buckets.Length - 1);
            }

            var entry = new Entry(term, hash, new PostingList(), _buckets[bucket]);
            _buckets[bucket] = entry;
            Count++;
            return entry.Postings;
        }

        public void SealAll()
        {
            foreach (var head in _buckets)
            {
                for (var e = head; e is not null; e = e.Next)
                {
                    e.Postings.Seal();
                }
            }
        }

        private void Resize()
        {
            var newBuckets = new Entry?[_buckets.Length * 2];
            var mask = (uint)(newBuckets.Length - 1);
            foreach (var head in _buckets)
            {
                var e = head;
                while (e is not null)
                {
                    var next = e.Next;
                    var b = e.Hash & mask;
                    e.Next = newBuckets[b];
                    newBuckets[b] = e;
                    e = next;
                }
            }

            _buckets = newBuckets;
        }
    }

    private sealed class Entry(string term, uint hash, PostingList postings, Entry? next)
    {
        public string Term { get; } = term;

        public uint Hash { get; } = hash;

        public PostingList Postings { get; } = postings;

        public Entry? Next { get; set; } = next;
    }
}
