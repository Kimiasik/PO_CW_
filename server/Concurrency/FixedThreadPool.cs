namespace SearchServer.Concurrency;

/// <summary>
/// Self-implemented fixed-size thread pool.
///
/// Workers are dedicated OS threads that take tasks from a bounded FIFO queue.
/// All shared state (queue, counters, flags) is guarded by a single monitor
/// (<see cref="_lock"/>); waiting is done with Monitor.Wait/PulseAll, so there is
/// no busy waiting. When the queue is full, <see cref="Submit"/> blocks the
/// producer (back-pressure) instead of letting memory grow without bound.
/// </summary>
public sealed class FixedThreadPool : IDisposable
{
    private readonly object _lock = new();
    private readonly Queue<Action> _queue = new();
    private readonly Thread[] _workers;
    private readonly int _capacity;

    private int _pending;          // submitted but not yet finished tasks
    private bool _shutdown;
    private Exception? _firstError;

    public FixedThreadPool(int threadCount, int queueCapacity = 1024, string name = "pool")
    {
        if (threadCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(threadCount), "threadCount must be >= 1");
        }

        if (queueCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(queueCapacity), "queueCapacity must be >= 1");
        }

        _capacity = queueCapacity;
        _workers = new Thread[threadCount];
        for (var i = 0; i < threadCount; i++)
        {
            _workers[i] = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = $"{name}-worker-{i}",
            };
            _workers[i].Start();
        }
    }

    public int ThreadCount => _workers.Length;

    /// <summary>Adds a task to the queue; blocks while the queue is full.</summary>
    /// <exception cref="InvalidOperationException">The pool has been shut down.</exception>
    public void Submit(Action task)
    {
        ArgumentNullException.ThrowIfNull(task);
        lock (_lock)
        {
            while (_queue.Count >= _capacity && !_shutdown)
            {
                Monitor.Wait(_lock);
            }

            if (_shutdown)
            {
                throw new InvalidOperationException("Thread pool has been shut down");
            }

            _queue.Enqueue(task);
            _pending++;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>
    /// Blocks until every submitted task has finished. Rethrows the first
    /// exception raised by a task (wrapped in <see cref="AggregateException"/>).
    /// </summary>
    public void WaitAll()
    {
        lock (_lock)
        {
            while (_pending > 0)
            {
                Monitor.Wait(_lock);
            }

            if (_firstError is not null)
            {
                var error = _firstError;
                _firstError = null;
                throw new AggregateException("A pool task failed", error);
            }
        }
    }

    /// <summary>
    /// Stops accepting tasks, lets workers drain the queue and joins them.
    /// Safe to call more than once.
    /// </summary>
    public void Shutdown()
    {
        lock (_lock)
        {
            if (_shutdown)
            {
                return;
            }

            _shutdown = true;
            Monitor.PulseAll(_lock);
        }

        foreach (var worker in _workers)
        {
            if (worker != Thread.CurrentThread)
            {
                worker.Join();
            }
        }
    }

    public void Dispose() => Shutdown();

    private void WorkerLoop()
    {
        while (true)
        {
            Action task;
            lock (_lock)
            {
                while (_queue.Count == 0 && !_shutdown)
                {
                    Monitor.Wait(_lock);
                }

                if (_queue.Count == 0)
                {
                    return; // shutdown requested and nothing left to do
                }

                task = _queue.Dequeue();
                Monitor.PulseAll(_lock); // wake producers blocked on a full queue
            }

            try
            {
                task();
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    _firstError ??= ex;
                }
            }
            finally
            {
                lock (_lock)
                {
                    _pending--;
                    if (_pending == 0)
                    {
                        Monitor.PulseAll(_lock);
                    }
                }
            }
        }
    }
}
