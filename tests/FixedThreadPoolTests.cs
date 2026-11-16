using SearchServer.Concurrency;

namespace SearchServer.Tests;

public class FixedThreadPoolTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(16)]
    public void ExecutesEveryTaskExactlyOnce(int threads)
    {
        const int tasks = 10_000;
        var executions = new int[tasks];
        using var pool = new FixedThreadPool(threads, queueCapacity: 64);

        for (var i = 0; i < tasks; i++)
        {
            var id = i;
            pool.Submit(() => Interlocked.Increment(ref executions[id]));
        }

        pool.WaitAll();
        Assert.All(executions, count => Assert.Equal(1, count));
    }

    [Fact]
    public void RunsTasksOnSeveralThreadsConcurrently()
    {
        const int threads = 4;
        using var pool = new FixedThreadPool(threads);
        using var allStarted = new CountdownEvent(threads);
        using var release = new ManualResetEventSlim();

        for (var i = 0; i < threads; i++)
        {
            pool.Submit(() =>
            {
                allStarted.Signal();
                release.Wait();
            });
        }

        // All four tasks must be running at the same time, otherwise this times out.
        Assert.True(allStarted.Wait(TimeSpan.FromSeconds(5)));
        release.Set();
        pool.WaitAll();
    }

    [Fact]
    public void WaitAllRethrowsTaskException()
    {
        using var pool = new FixedThreadPool(2);
        pool.Submit(() => throw new InvalidOperationException("boom"));
        pool.Submit(() => { });

        var error = Assert.Throws<AggregateException>(pool.WaitAll);
        Assert.IsType<InvalidOperationException>(error.InnerException);

        // The pool stays usable after a failed task.
        var ran = false;
        pool.Submit(() => ran = true);
        pool.WaitAll();
        Assert.True(ran);
    }

    [Fact]
    public void SubmitAfterShutdownThrows()
    {
        var pool = new FixedThreadPool(2);
        pool.Shutdown();
        pool.Shutdown(); // idempotent
        Assert.Throws<InvalidOperationException>(() => pool.Submit(() => { }));
    }

    [Fact]
    public void ShutdownDrainsAcceptedTasks()
    {
        var counter = 0;
        var pool = new FixedThreadPool(2, queueCapacity: 1000);
        for (var i = 0; i < 500; i++)
        {
            pool.Submit(() =>
            {
                Thread.SpinWait(100);
                Interlocked.Increment(ref counter);
            });
        }

        pool.Shutdown();
        Assert.Equal(500, counter);
    }

    [Fact]
    public async Task SubmitBlocksWhenQueueIsFull()
    {
        using var pool = new FixedThreadPool(1, queueCapacity: 1);
        using var release = new ManualResetEventSlim();
        pool.Submit(release.Wait);          // occupies the only worker
        Thread.Sleep(50);
        pool.Submit(() => { });            // fills the queue

        var producer = Task.Run(() => pool.Submit(() => { }));
        await Task.Delay(200);
        Assert.False(producer.IsCompleted); // blocked by back-pressure

        release.Set();
        await producer.WaitAsync(TimeSpan.FromSeconds(5));
        pool.WaitAll();
    }

    [Fact]
    public void RepeatedCreateAndDisposeDoesNotLeakOrHang()
    {
        for (var i = 0; i < 100; i++)
        {
            using var pool = new FixedThreadPool(4);
            pool.Submit(() => { });
            pool.WaitAll();
        }
    }

    [Fact]
    public void RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedThreadPool(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedThreadPool(1, queueCapacity: 0));
    }
}
