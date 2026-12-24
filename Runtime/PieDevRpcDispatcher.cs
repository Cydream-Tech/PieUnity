#if PIE_UNITY_SPLIT_SOURCES
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Pie
{
    public static class PieDevRpcDispatcher
    {
        public const int MaxQueueDepth = 64;
        public const int MaxItemsPerTick = 8;
        public const double MaxTickBudgetMs = 8.0;

        private sealed class WorkItem
        {
            public Func<string> action;
            public TaskCompletionSource<bool> done;
            public string result;
            public Exception error;
            public int state;
        }

        private static readonly ConcurrentQueue<WorkItem> Queue = new ConcurrentQueue<WorkItem>();
        private static int _mainThreadId = -1;
        private static int _pendingCount;
        private static long _lastTickTimestampUtcMs;
        private static Action _onTick;

        public static int MainThreadId => _mainThreadId;
        public static int CurrentThreadId => Thread.CurrentThread.ManagedThreadId;
        public static int PendingCount => Volatile.Read(ref _pendingCount);
        public static long LastTickTimestampUtcMs => Volatile.Read(ref _lastTickTimestampUtcMs);

        public static void RegisterTickHook(Action hook)
        {
            Volatile.Write(ref _onTick, hook);
        }

        public static void InitializeMainThread()
        {
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            Volatile.Write(ref _lastTickTimestampUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        public static string InvokeSync(Func<string> action, int timeoutMs = 5000)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));

            if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
                return action();

            if (Interlocked.Increment(ref _pendingCount) > MaxQueueDepth)
            {
                Interlocked.Decrement(ref _pendingCount);
                throw new InvalidOperationException("RPC_QUEUE_FULL: Unity main-thread RPC queue capacity exceeded.");
            }

            var item = new WorkItem
            {
                action = action,
                done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
            };

            Queue.Enqueue(item);
            if (!item.done.Task.Wait(timeoutMs))
            {
                Interlocked.CompareExchange(ref item.state, 2, 0);
                throw new TimeoutException("Timed out waiting for Unity main thread.");
            }

            if (item.error != null)
                throw item.error;

            return item.result;
        }

        public static void Tick()
        {
            Volatile.Write(ref _lastTickTimestampUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Volatile.Read(ref _onTick)?.Invoke();

            var executed = 0;
            var stopwatch = Stopwatch.StartNew();
            while (executed < MaxItemsPerTick && stopwatch.Elapsed.TotalMilliseconds < MaxTickBudgetMs && Queue.TryDequeue(out var item))
            {
                Interlocked.Decrement(ref _pendingCount);
                if (Interlocked.CompareExchange(ref item.state, 1, 0) != 0)
                {
                    item.done.TrySetResult(true);
                    continue;
                }
                executed++;
                try
                {
                    item.result = item.action();
                }
                catch (Exception ex)
                {
                    item.error = ex;
                }
                finally
                {
                    item.done.TrySetResult(true);
                }
            }
        }
    }
}

#endif
