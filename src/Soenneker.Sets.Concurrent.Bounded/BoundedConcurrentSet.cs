using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Soenneker.Atomics.Longs;
using Soenneker.Atomics.ValueInts;
using Soenneker.Sets.Concurrent.Bounded.Abstract;

namespace Soenneker.Sets.Concurrent.Bounded;

/// <inheritdoc cref="IBoundedConcurrentSet{T}"/>
public sealed class BoundedConcurrentSet<T> : IBoundedConcurrentSet<T> where T : notnull
{
    private volatile ConcurrentDictionary<T, long>? _index;
    private ConcurrentQueue<Node> _fifo = null!; // Published together with the index.

    private readonly int _trimBatchSize;
    private readonly int _trimStartThreshold;
    private readonly int _maxTrimWorkPerCall;
    private readonly int _resyncAfterNoProgress;

    private readonly int _queueOverageTrimThreshold; // soft threshold to opportunistically prune stale nodes

    private ValueAtomicInt _approxCount;
    private AtomicLong _nextGen;
    private ValueAtomicInt _approxQueued; // approximate queue depth (enq - deq)

    // Not atomic: losing increments is fine; it's a heuristic trigger.
    private int _noProgressTrimStreak;

    public int ApproxCount => _approxCount.Read();

    public int MaxSize { get; }

    public IEnumerable<T> Values
    {
        get
        {
            ConcurrentDictionary<T, long>? index = _index;
            if (index is null)
                yield break;

            foreach (var entry in index)
                yield return entry.Key;
        }
    }

    public BoundedConcurrentSet(int maxSize, int capacityHint = 0, int trimBatchSize = 64, int trimStartOveragePercent = 5, int maxTrimWorkPerCall = 4096,
        int resyncAfterNoProgress = 8, int queueOverageFactor = 4, IEqualityComparer<T>? comparer = null)
    {
        if (maxSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxSize));

        if (trimBatchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(trimBatchSize));

        if (trimStartOveragePercent < 0)
            throw new ArgumentOutOfRangeException(nameof(trimStartOveragePercent));

        if (maxTrimWorkPerCall <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxTrimWorkPerCall));

        if (resyncAfterNoProgress < 0)
            throw new ArgumentOutOfRangeException(nameof(resyncAfterNoProgress));

        if (queueOverageFactor < 1)
            throw new ArgumentOutOfRangeException(nameof(queueOverageFactor));

        MaxSize = maxSize;
        _trimBatchSize = trimBatchSize;
        _maxTrimWorkPerCall = maxTrimWorkPerCall;
        _resyncAfterNoProgress = resyncAfterNoProgress;

        long threshold = maxSize + (long)Math.Ceiling(maxSize * (trimStartOveragePercent / 100.0));
        _trimStartThreshold = threshold > int.MaxValue ? int.MaxValue : (int)threshold;

        long qThresh = (long)maxSize * queueOverageFactor;
        _queueOverageTrimThreshold = qThresh > int.MaxValue ? int.MaxValue : (int)qThresh;

        // Honor explicit preallocation and comparer choices at construction.
        if (capacityHint > 0 || comparer is not null)
            CreateStorage(capacityHint, comparer);
    }

    private ConcurrentDictionary<T, long> CreateStorage(int capacityHint, IEqualityComparer<T>? comparer)
    {
        int concurrencyLevel = Math.Clamp(Environment.ProcessorCount, 2, Math.Max(2, MaxSize));
        var index = new ConcurrentDictionary<T, long>(concurrencyLevel, capacityHint > 0 ? capacityHint : Math.Min(MaxSize, 31), comparer);
        _fifo = new ConcurrentQueue<Node>();
        _index = index;
        return index;
    }

    private ConcurrentDictionary<T, long> InitializeStorage()
    {
        // Reserve generation one for the first writer. No generation is issued
        // to a queue node until the index and queue have both been published.
        var spin = new SpinWait();
        while (!_nextGen.TryCompareExchange(1, 0))
        {
            if (_index is { } existing)
                return existing;

            spin.SpinOnce();
        }

        try
        {
            return _index ?? CreateStorage(0, null);
        }
        catch
        {
            _nextGen.Write(0);
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAdd(T value)
    {
        ConcurrentDictionary<T, long> index = _index ?? InitializeStorage();

        // Repeated values need neither a new generation nor a dictionary write lock.
        if (index.ContainsKey(value))
        {
            MaintainBounds();
            return false;
        }

        return AddCandidate(index, value);
    }

    private bool AddCandidate(ConcurrentDictionary<T, long> index, T value)
    {
        // Per-key generation prevents old queue nodes from matching a newer re-add.
        long gen = _nextGen.Increment();

        bool added = index.TryAdd(value, gen);
        if (added)
        {
            _approxCount.Increment();
            _fifo.Enqueue(new Node(value, gen));
            _approxQueued.Increment();
        }

        MaintainBounds();
        return added;
    }

    private void MaintainBounds()
    {
        if (_approxCount.Read() > _trimStartThreshold)
            TrimBestEffort();

        if (_approxQueued.Read() > _queueOverageTrimThreshold)
            PruneQueueBestEffort();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(T value)
    {
        ConcurrentDictionary<T, long>? index = _index;
        if (index is not null)
            return index.ContainsKey(value);

        ArgumentNullException.ThrowIfNull(value, "key");
        return false;
    }

    public bool TryRemove(T value)
    {
        ConcurrentDictionary<T, long>? index = _index;
        if (index is null)
        {
            ArgumentNullException.ThrowIfNull(value, "key");
            return false;
        }

        if (index.TryRemove(value, out _))
        {
            _approxCount.Decrement();
            return true;
        }

        return false;
    }

    public T[] ToArray() => _index?.Keys.ToArray() ?? Array.Empty<T>();

    /// <summary>
    /// Evicts older candidates (best-effort) until under MaxSize or we exhaust the work budget.
    /// Uses generation tokens to preserve entries added again after removal.
    /// </summary>
    private void TrimBestEffort()
    {
        int count = _approxCount.Read();
        if (count <= MaxSize)
            return;

        int over = count - MaxSize;

        int budget = Math.Max(over, _trimBatchSize);
        if (budget > _maxTrimWorkPerCall)
            budget = _maxTrimWorkPerCall;

        var removed = 0;

        while (budget-- > 0)
        {
            // Keep the loop bounded, but don't hammer atomics every iteration if we're already likely under.
            // Quick local check every time we actually remove something.
            if (_approxCount.Read() <= MaxSize)
                break;

            if (!_fifo.TryDequeue(out Node node))
                break;

            _approxQueued.Decrement();

            // Compare the queued generation atomically with removal so a re-add survives.
            if (_index!.TryRemove(new KeyValuePair<T, long>(node.Value, node.Gen)))
            {
                _approxCount.Decrement();
                removed++;
            }
        }

        if (removed == 0)
        {
            int streak = ++_noProgressTrimStreak;

            if (_resyncAfterNoProgress != 0 && streak >= _resyncAfterNoProgress)
            {
                ResyncApproxCount();
                _noProgressTrimStreak = 0;
            }
        }
        else
        {
            _noProgressTrimStreak = 0;
        }
    }

    /// <summary>
    /// Opportunistically prunes stale queue nodes when the queue depth balloons (bounded work).
    /// Does NOT try to reduce set size; it just reduces future stale scanning overhead.
    /// </summary>
    private void PruneQueueBestEffort()
    {
        // Budget is intentionally smaller than TrimBestEffort; this is a hygiene pass.
        int budget = Math.Min(_trimBatchSize, 256);

        while (budget-- > 0)
        {
            if (_approxQueued.Read() <= _queueOverageTrimThreshold)
                break;

            if (!_fifo.TryDequeue(out Node node))
                break;

            // Requeuing a live candidate leaves the queue depth unchanged.
            if (_index!.TryGetValue(node.Value, out long generation) && generation == node.Gen)
                _fifo.Enqueue(node);
            else
                _approxQueued.Decrement();
        }
    }

    /// <summary>
    /// Low-frequency correction path: sync approx count with dictionary count.
    /// This is intentionally rare because ConcurrentDictionary.Count is not free.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ResyncApproxCount()
    {
        int exact = _index!.Count;
        _approxCount.Exchange(exact);
    }

    private readonly record struct Node(T Value, long Gen);
}
