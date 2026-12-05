#pragma warning disable CS8625,CA1852,CA1001
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Common.Utilities
{
    public static class TaskConflator
    {
        private static readonly ConcurrentDictionary<string, SerialExecutor> _executors = new();

        /// <summary>
        /// [同步版] 添加或更新任务。
        /// </summary>
        public static void RunOrUpdate(string key, Action action, int throttleDelayMs = 0)
        {
            // 将 Action 包装成返回 Task 的 Func，以便统一处理
            RunOrUpdate(key, () => { action(); return Task.CompletedTask; }, throttleDelayMs);
        }

        /// <summary>
        /// [异步版 - 推荐] 添加或更新异步任务。
        /// 这里的 func 应该返回一个 Task，Conflator 会等待这个 Task 完成后才开始下一次循环。
        /// </summary>
        public static void RunOrUpdate(string key, Func<Task> func, int throttleDelayMs = 0)
        {
            while (true)
            {
                var executor = _executors.GetOrAdd(key, static value => new SerialExecutor(value));
                if (executor.TryRun(func, throttleDelayMs)) return;
            }
        }

        /// <summary>
        /// 清理资源
        /// </summary>
        public static void DisposeAll()
        {
            foreach (var executor in _executors.Values)
            {
                executor.Cancel();
            }
        }

        // 内部类：负责单个 Key 的串行合并逻辑
        private sealed class SerialExecutor(string key)
        {
            private readonly object _lock = new();
            private readonly CancellationTokenSource _cts = new();
            private bool _isRunning;
            private bool _retired;
            private Func<Task>? _pendingFunc;

            public bool TryRun(Func<Task> func, int throttleDelayMs)
            {
                CancellationToken token;
                lock (_lock)
                {
                    // A submitter may have obtained the executor just before it became idle.
                    if (_retired) return false;
                    if (_isRunning)
                    {
                        _pendingFunc = func;
                        return true;
                    }
                    _isRunning = true;
                    token = _cts.Token;
                }

                _ = Task.Run(() => ProcessLoopAsync(func, throttleDelayMs, token));
                return true;
            }

            public void Cancel()
            {
                lock (_lock)
                {
                    if (_retired) return;
                    RetireNoLock();
                    _cts.Cancel();
                    if (!_isRunning) _cts.Dispose();
                }
            }

            private async Task ProcessLoopAsync(Func<Task> firstFunc, int delayMs, CancellationToken token)
            {
                var currentFunc = firstFunc;
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            if (currentFunc != null) await currentFunc.Invoke();
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"TaskConflator Error: {ex}");
                        }

                        if (delayMs > 0) await Task.Delay(delayMs, token);

                        lock (_lock)
                        {
                            if (_pendingFunc == null)
                            {
                                RetireNoLock();
                                return;
                            }
                            currentFunc = _pendingFunc;
                            _pendingFunc = null;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                finally
                {
                    lock (_lock)
                    {
                        RetireNoLock();
                        _isRunning = false;
                        _cts.Dispose();
                    }
                }
            }

            private void RetireNoLock()
            {
                if (_retired) return;
                _retired = true;
                _pendingFunc = null;
                _executors.TryRemove(new KeyValuePair<string, SerialExecutor>(key, this));
            }
        }
    }
}
