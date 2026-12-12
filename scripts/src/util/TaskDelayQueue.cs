using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Serilog;

namespace DiscordBot.scripts.src.util;

public class TaskDelayQueue : ISingleton
{
    public const float MinDelaySeconds = 0.5f;
    public const float MaxDelaySeconds = 3f;
    public const float DelayStepSeconds = 0.5f;
    private readonly MemoryCacheEntryOptions _options = new MemoryCacheEntryOptions().SetAbsoluteExpiration(TimeSpan.FromHours(1));

    private string GetKey(string partyId) => $"{partyId}_DelayQueue";
    private static readonly SemaphoreSlim _lock = new(1, 1);


    public async Task<bool> EnqueueAndWaitAsync(string partyId, Func<PartyQueueState, Task>? waitingAction = null)
    {
        var key = GetKey(partyId);

        PartyQueueState? state;
        TaskCompletionSource<bool> tcs = new();

        try
        {
            await _lock.WaitAsync();
            if (!CacheManager.Cache.TryGetValue(key, out state))
            {
                var partyQueueState = new PartyQueueState();
                CacheManager.Cache.Set(key, partyQueueState, _options);
                state = partyQueueState;
            }
            state!.Enqueue(tcs);

            waitingAction?.Invoke(state);
        }
        finally
        {
            _lock.Release();
        }

        return await tcs.Task;
    }

    public PartyQueueState? GetQueueState(string partyId)
    {
        if (CacheManager.Cache.TryGetValue(GetKey(partyId), out PartyQueueState? state))
        {
            return state;
        }
        return null;
    }

    public class PartyQueueState
    {
        // 큐/러너 상태는 전부 이 잠금 아래에서만 바꾼다.
        // 러너 종료 판정(큐 비었음 → _isRun=false)과 Enqueue의 러너 시작이
        // 같은 잠금으로 직렬화되므로, 종료 직전에 들어온 요청이 러너 없이 남지 않는다.
        private readonly object _gate = new();
        private readonly Queue<TcsData> _queue = new();
        private TcsData? _lastBatch;
        private bool _isRun;
        private float _delaySeconds = MinDelaySeconds;
        private int _delayCount = 1;

        public int WaitingCount
        {
            get
            {
                lock (_gate)
                {
                    var result = 0;
                    foreach (var data in _queue)
                        result += data.Count;
                    return result;
                }
            }
        }

        public void Enqueue(TaskCompletionSource<bool> tcs)
        {
            lock (_gate)
            {
                // 마지막 배치가 가득 찼으면 새 배치를 만든다. 배치 크기는 1,2,3…으로 증가한다.
                if (_queue.Count == 0 || _lastBatch == null || _lastBatch.Count >= _lastBatch.MaxDelayCount)
                {
                    _lastBatch = new TcsData { MaxDelayCount = _delayCount++ };
                    _queue.Enqueue(_lastBatch);
                }

                var last = _lastBatch;
                // 도착 순서를 그대로 보존한다. 배치의 마지막 도착자가 IsLast를 받는다.
                last.Items.Add(tcs);
                Log.Information($"{last.Count}/{last.MaxDelayCount} 진행 중");

                if (!_isRun)
                {
                    _isRun = true;
                    _ = Task.Run(RunAsync);
                }
            }
        }

        private async Task RunAsync()
        {
            while (true)
            {
                float delaySeconds;
                lock (_gate)
                {
                    if (_queue.Count == 0)
                    {
                        // 종료 판정과 _isRun 해제를 원자적으로 한다.
                        // 이 잠금 이후에 들어오는 Enqueue는 _isRun=false를 보고 새 러너를 띄운다.
                        _lastBatch = null;
                        _delayCount = 1;
                        _delaySeconds = MinDelaySeconds;
                        _isRun = false;
                        return;
                    }

                    delaySeconds = _delaySeconds;
                    _delaySeconds = Math.Min(_delaySeconds + DelayStepSeconds, MaxDelaySeconds);
                }

                await Task.Delay(TimeSpan.FromSeconds(delaySeconds));

                TcsData? data;
                lock (_gate)
                {
                    data = _queue.Count > 0 ? _queue.Dequeue() : null;
                }

                if (data == null || data.Items.Count == 0)
                    continue;

                // 도착 순서대로 풀고, 실제 마지막 도착자에게만 IsLast=true를 준다.
                for (var i = 0; i < data.Items.Count; i++)
                {
                    data.Items[i].TrySetResult(i == data.Items.Count - 1);
                }
            }
        }
    }

    public class TcsData
    {
        public List<TaskCompletionSource<bool>> Items { get; } = new();
        public required int MaxDelayCount { get; init; }
        public int Count => Items.Count;
    }
}

