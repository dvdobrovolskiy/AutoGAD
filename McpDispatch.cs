// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
using System.Threading;
using System.Threading.Tasks;

#if REVITGAD
namespace RevitGAD
#else
namespace AutoGAD
#endif
{
    // A queued call can expire BEFORE it starts, but an executing write must retain
    // ownership until it finishes. Never report cancellation and run it later.
    internal sealed class McpDispatch
    {
        private readonly Func<Task<string>> _work;
        private readonly TaskCompletionSource<string> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _state; // 0 queued, 1 executing, 2 cancelled, 3 completed
        public McpDispatch(Func<Task<string>> work) { _work = work; }
        public Task<string> Completion => _done.Task;
        public bool Pending => Volatile.Read(ref _state) == 0;
        public async void TryStart()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return;
            try { _done.TrySetResult(await _work()); }
            catch (Exception ex) { _done.TrySetException(ex); }
            finally { Volatile.Write(ref _state, 3); }
        }
        public bool CancelBeforeStart(string reason)
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) != 0) return false;
            _done.TrySetException(new TimeoutException(reason));
            return true;
        }
    }
}
