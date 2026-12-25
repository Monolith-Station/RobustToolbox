// Mono Start
using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared.CPUJob.JobQueues;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared;

internal sealed class JobTest : OurRobustUnitTest
{
    private sealed class Clock : IStopwatch
    {
        public TimeSpan Elapsed { get; set; }
        public void Start() => Restart();
        public void Restart() => Elapsed = TimeSpan.Zero;
    }

    private sealed class Probe(Clock clock, CancellationToken token = default) : Job<int>(0.001, clock, token)
    {
        public Func<Probe, Task<int>> Work = _ => Task.FromResult(42);
        public int Starts;
        public JobStatus InitialStatus;
        public Task Pause() => SuspendNow();
        public ValueTask CheckTime() => SuspendIfOutOfTime();
        public Task Wait(Task task) => WaitAsyncTask(task);
        public Task<int> WaitValue(Task<int> task) => WaitAsyncTask(task);

        protected override Task<int> Process()
        {
            Starts++;
            InitialStatus = Status;
            return Work(this);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Immediate(bool subscribe)
    {
        var job = new Probe(new Clock());
        var task = subscribe ? job.AsTask : null;
        JobStatus? notified = null;
        _ = task?.ContinueWith(_ => notified = job.Status, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        job.Run();
        job.Run();
        Assert.That(job.InitialStatus, Is.EqualTo(JobStatus.Running));
        Assert.That(job.Starts, Is.EqualTo(1));
        Assert.That(job.Status, Is.EqualTo(JobStatus.Finished));
        Assert.That(job.Result, Is.EqualTo(42));
        Assert.That(job.AsTask.IsCompletedSuccessfully);
        Assert.That(await job.AsTask, Is.EqualTo(42));
        Assert.That(job.AsTask, Is.SameAs(task ?? job.AsTask));
        if (subscribe)
            Assert.That(notified, Is.EqualTo(JobStatus.Running));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Cancellation(bool beforeStart)
    {
        using var cts = new CancellationTokenSource();
        var job = new Probe(new Clock(), cts.Token) { Work = async p => { await p.Pause(); return 1; } };
        if (!beforeStart)
        {
            job.Run();
            Assert.That(job.Status, Is.EqualTo(JobStatus.Paused));
        }
        cts.Cancel();
        job.Run();
        Assert.That(job.Starts, Is.EqualTo(beforeStart ? 0 : 1));
        Assert.That(job.Status, Is.EqualTo(JobStatus.Finished));
        Assert.That(job.AsTask.IsCanceled);
        Assert.That(job.Exception, Is.Null);
    }

    [Test]
    public void ThrowBeforeFirstAwait()
    {
        var error = new InvalidOperationException();
        var job = new Probe(new Clock()) { Work = _ => throw error };
        job.Run();
        Assert.That(job.Status, Is.EqualTo(JobStatus.Finished));
        Assert.That(job.Exception, Is.SameAs(error));
        Assert.That(job.AsTask.Exception!.InnerException, Is.SameAs(error));
    }

    [Test]
    public async Task OneSlicePerRun()
    {
        var clock = new Clock();
        var step = 0;
        var job = new Probe(clock)
        {
            Work = async p =>
            {
                clock.Elapsed = TimeSpan.FromMilliseconds(2);
                step++;
                await p.CheckTime();
                clock.Elapsed = TimeSpan.FromMilliseconds(3);
                step++;
                await p.Pause();
                clock.Elapsed = TimeSpan.FromMilliseconds(1);
                return ++step;
            }
        };
        for (var i = 1; i <= 3; i++)
        {
            job.Run();
            Assert.That(step, Is.EqualTo(i));
            Assert.That(job.Status, Is.EqualTo(i < 3 ? JobStatus.Paused : JobStatus.Finished));
        }
        Assert.That(job.DebugTime, Is.EqualTo(0.006).Within(1e-9));
        Assert.That(await job.AsTask, Is.EqualTo(3));
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public void ExternalWait(bool inline, bool generic)
    {
        var source = new TaskCompletionSource<int>();
        var job = new Probe(new Clock())
        {
            Work = async p =>
            {
                if (generic)
                    return await p.WaitValue(source.Task);
                await p.Wait(source.Task);
                return 42;
            }
        };
        if (inline)
            source.SetResult(42);
        job.Run();
        if (!inline)
        {
            Assert.That(job.Status, Is.EqualTo(JobStatus.Waiting));
            source.SetResult(42);
        }
        Assert.That(job.Status, Is.EqualTo(JobStatus.Paused));
        Assert.That(job.AsTask.IsCompleted, Is.False);
        job.Run();
        Assert.That(job.Status, Is.EqualTo(JobStatus.Finished));
        Assert.That(job.Result, Is.EqualTo(42));
    }

    [Test]
    public async Task ConcurrentTaskObservers()
    {
        for (var i = 0; i < 100; i++)
        {
            var job = new Probe(new Clock());
            var tasks = new Task<int>[8];
            var readers = Task.Run(() => Parallel.For(0, tasks.Length, j => tasks[j] = job.AsTask));
            job.Run();
            readers.GetAwaiter().GetResult();
            Assert.That(tasks, Is.All.SameAs(job.AsTask));
            Assert.That(job.AsTask.IsCompletedSuccessfully);
            Assert.That(await job.AsTask, Is.EqualTo(42));
        }
    }
}
// Mono End
