namespace SearchServer.Indexing;

/// <summary>
/// Growable array-based list of postings (document id + term frequency) for one term.
/// Not thread-safe by itself: writes are serialized by the segment lock of
/// <see cref="ConcurrentInvertedIndex"/>; after the index is frozen it is read-only.
/// </summary>
public sealed class PostingList
{
    private int[] _docIds;
    private int[] _frequencies;
    private int _count;

    public PostingList(int initialCapacity = 4)
    {
        _docIds = new int[initialCapacity];
        _frequencies = new int[initialCapacity];
    }

    public int Count => _count;

    public ReadOnlySpan<int> DocIds => _docIds.AsSpan(0, _count);

    public ReadOnlySpan<int> Frequencies => _frequencies.AsSpan(0, _count);

    public void Add(int docId, int frequency)
    {
        if (_count == _docIds.Length)
        {
            var newCapacity = _docIds.Length * 2;
            Array.Resize(ref _docIds, newCapacity);
            Array.Resize(ref _frequencies, newCapacity);
        }

        _docIds[_count] = docId;
        _frequencies[_count] = frequency;
        _count++;
    }

    /// <summary>Sorts postings by document id and releases unused capacity.</summary>
    public void Seal()
    {
        if (_count != _docIds.Length)
        {
            Array.Resize(ref _docIds, _count);
            Array.Resize(ref _frequencies, _count);
        }

        Array.Sort(_docIds, _frequencies);
    }
}
