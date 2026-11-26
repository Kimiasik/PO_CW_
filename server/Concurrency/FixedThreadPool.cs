namespace SearchServer.Concurrency;

// Fixed-size thread pool with a bounded queue
public sealed class FixedThreadPool : IDisposable
{
    private readonly object _lock = new();
    private readonly Queue<Action> _queue = new();
    private readonly Thread[] _workers;
    private readonly int _capacity;

    private int _pending;          // unfinished tasks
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

    // Enqueues a task; blocks while the queue is full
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

    // Waits for all tasks; rethrows the first error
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

    // Drains the queue and stops workers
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
                    return; // shut down, queue empty
                }

                task = _queue.Dequeue();
                Monitor.PulseAll(_lock); // wake producers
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
