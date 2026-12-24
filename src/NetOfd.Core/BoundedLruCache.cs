using System;
using System.Collections.Generic;

namespace NetOfd.Core;

/// <summary>
/// 线程安全的 LRU 缓存（P1-PERF1/2）：按权重计数/字节预算淘汰最久未用项。
/// <para>
/// 淘汰时仅从字典移除、<b>不 Dispose 值</b>——SKPath/SKBitmap/SKTypeface 可能仍在并发绘制中
/// 被引用，立即 Dispose 会造成 native UAF。交给 SkiaSharp 对象的终结器回收。
/// </para>
/// </summary>
public class BoundedLruCache<TKey, TValue> where TKey : notnull
{
    private readonly object _sync = new();
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _map;
    private readonly LinkedList<Entry> _lru = new();
    private long _maxWeight;
    private readonly Func<TValue, long> _weigh;
    private long _weight;

    private sealed record Entry(TKey Key, TValue Value, long Weight);

    /// <param name="maxWeight">权重预算（≤0 不限）。</param>
    /// <param name="weigh">计算单值权重（条目数可为常量 1，字节数用实际大小）。</param>
    /// <param name="capacity">字典初始容量（仅性能提示，非上限）。</param>
    public BoundedLruCache(long maxWeight, Func<TValue, long> weigh, int capacity = 64)
    {
        _maxWeight = maxWeight;
        _weigh = weigh;
        _map = new Dictionary<TKey, LinkedListNode<Entry>>(capacity);
    }

    public int Count { get { lock (_sync) return _map.Count; } }
    public long Weight { get { lock (_sync) return _weight; } }
    /// <summary>当前权重预算（诊断/测试用）。</summary>
    public long MaxWeight { get { lock (_sync) return _maxWeight; } }

    /// <summary>
    /// P1-F：原地更新预算并立即淘汰超额条目。缓存实例引用保持不变，
    /// 因此全局策略切换时不会出现"新条目写进被丢弃的旧缓存"的竞态；
    /// 淘汰仍只摘链不 Dispose，避免并发渲染 UAF。
    /// </summary>
    public void Reconfigure(long maxWeight)
    {
        lock (_sync)
        {
            _maxWeight = maxWeight;
            Evict();
        }
    }

    /// <summary>尝试取值；命中时刷新 LRU 顺序。用于"先查再算"模式，避免重复昂贵计算。</summary>
    public bool TryGetValue(TKey key, out TValue value)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddLast(node);
                value = node.Value.Value;
                return true;
            }
        }
        value = default!;
        return false;
    }

    /// <summary>命中返回已有值并刷新 LRU；未命中调用 factory 后插入（可能触发淘汰）。</summary>
    public TValue GetOrAdd(TKey key, Func<TKey, TValue> factory)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddLast(node);
                return node.Value.Value;
            }
            var value = factory(key);
            long w = Math.Max(0, _weigh(value));
            var entry = new Entry(key, value, w);
            var newNode = _lru.AddLast(entry);
            _map[key] = newNode;
            _weight += w;
            Evict();
            return value;
        }
    }

    /// <summary>带外部状态的 GetOrAdd，避免闭包分配与重复计算。</summary>
    public TValue GetOrAdd<TState>(TKey key, Func<TKey, TState, TValue> factory, TState state)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddLast(node);
                return node.Value.Value;
            }
            var value = factory(key, state);
            long w = Math.Max(0, _weigh(value));
            var entry = new Entry(key, value, w);
            var newNode = _lru.AddLast(entry);
            _map[key] = newNode;
            _weight += w;
            Evict();
            return value;
        }
    }

    private void Evict()
    {
        if (_maxWeight <= 0) return;
        while (_weight > _maxWeight && _lru.Count > 1) // 至少保留当前项
        {
            var first = _lru.First!;
            _lru.RemoveFirst();
            _map.Remove(first.Value.Key);
            _weight -= first.Value.Weight;
        }
    }

    /// <summary>清空缓存（切换策略时用）。不 Dispose 值，理由见类注释。</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _map.Clear();
            _lru.Clear();
            _weight = 0;
        }
    }
}
