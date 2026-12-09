//------------------------------------------------------------------------------
//  版权（除特别声明外）归 LFDCC 所有
//  源代码使用协议遵循本仓库的开源协议（MIT License）
//------------------------------------------------------------------------------

namespace IEC60870.CS104;

/// <summary>
/// 控制命令确认匹配器：登记「发送并等待确认」的挂起槽位，并按
/// (TypeID, CA, IOA, Select) 关联键唤醒等待者。
/// 仅拦截 ACTIVATION_CON，直接从 <see cref="AsduView"/> 原始字节读字段（零分配）。
/// </summary>
/// <remarks>
/// <para>
/// <b>每个关联键是 FIFO 队列，不是单槽位</b>。同一 (TypeID, CA, IOA, Select) 上并发
/// 发起多次命令时，装置会回多条内容完全相同的确认，协议层面无法区分归属，只能按
/// 到达顺序逐个交付。
/// </para>
/// <para>
/// 早期实现用 <c>Dictionary&lt;long, TCS&gt;</c> 单槽位，后登记者直接覆盖先登记者 ——
/// 前面的命令永远等不到确认、只能超时，而它的确认被错投给了后一条。这不是理论问题：
/// 预发/执行同一 IOA、或上位机短时间内连点两次同一个开关都会命中。
/// </para>
/// </remarks>
internal sealed class ControlConfirmationTracker
{
    private readonly object _gate = new object();

    // 每个关联键一个 FIFO 等待队列。控制命令是低频操作，队列长度通常为 1。
    private readonly Dictionary<long, List<TaskCompletionSource<ControlConfirmation>>> _pending
        = new Dictionary<long, List<TaskCompletionSource<ControlConfirmation>>>();

    /// <summary>登记一个等待槽位（追加到该关联键的队尾）。</summary>
    public void Register(long key, TaskCompletionSource<ControlConfirmation> tcs)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(key, out var queue))
            {
                queue = new List<TaskCompletionSource<ControlConfirmation>>(1);
                _pending.Add(key, queue);
            }

            queue.Add(tcs);
        }
    }

    /// <summary>移除一个等待槽位（超时/取消/完成后调用，避免悬挂）。</summary>
    public void Unregister(long key, TaskCompletionSource<ControlConfirmation> tcs)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(key, out var queue) && queue.Remove(tcs) && queue.Count == 0)
            {
                _pending.Remove(key);
            }
        }
    }

    /// <summary>
    /// 是否有挂起中的等待者。
    /// </summary>
    /// <remarks>
    /// 接收侧据此决定要不要重建完整 APDU 附到结果上：无人等待时零分配，
    /// 开销只与「有没有人在等确认」成正比，而不是与帧率成正比。
    /// </remarks>
    public bool HasPending
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count > 0;
            }
        }
    }

    /// <summary>
    /// 尝试唤醒匹配 <paramref name="view"/> 的等待者。返回 true 表示该 ASDU 已被消费。
    /// </summary>
    /// <remarks>
    /// 同一关联键有多个等待者时取队首（先进先出），与装置回应的顺序一致。
    /// </remarks>
    public bool TryComplete(in AsduView view, ApplicationLayerParameters al, byte[] responseApdu = null)
    {
        if (view.Cot != CauseOfTransmission.ACTIVATION_CON)
        {
            return false;
        }

        var ioa = ControlConfirmMatcher.ReadIoa(view, al);
        var selectBit = ControlConfirmMatcher.ReadSelectBit(view, al);
        var key = ControlConfirmMatcher.MakeKey(view.TypeId, view.Ca, ioa, selectBit);

        TaskCompletionSource<ControlConfirmation> tcs;
        lock (_gate)
        {
            if (!_pending.TryGetValue(key, out var queue) || queue.Count == 0)
            {
                return false;
            }

            tcs = queue[0];
            queue.RemoveAt(0);
            if (queue.Count == 0)
            {
                _pending.Remove(key);
            }
        }

        tcs.TrySetResult(new ControlConfirmation(
            view.TypeId, view.Ca, ioa,
            selectBit, view.IsNegative, view.IsTest,
            requestAsdu: null, responseApdu));
        return true;
    }

    /// <summary>
    /// 连接终止时唤醒所有挂起等待者（抛 TaskCanceledException），避免其悬挂至确认超时。
    /// </summary>
    public void CompleteAllCanceled()
    {
        var pending = new List<TaskCompletionSource<ControlConfirmation>>();
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                return;
            }

            foreach (var queue in _pending.Values)
            {
                pending.AddRange(queue);
            }

            _pending.Clear();
        }

        foreach (var tcs in pending)
        {
            tcs.TrySetCanceled();
        }
    }
}