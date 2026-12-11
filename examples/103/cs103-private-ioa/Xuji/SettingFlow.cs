//------------------------------------------------------------------------------
//  版权（除特别声明外）归 LFDCC 所有
//  源代码使用协议遵循本仓库的开源协议（MIT License）
//------------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using IEC60870.CS103;

namespace cs103_private_ioa.Xuji;

/// <summary>
/// 许继 103 定值读写（TI=61）的主站侧流程。
/// </summary>
/// <remarks>
/// <para>《许继103通信规约》3.3.18~3.3.19：</para>
/// <list type="number">
///   <item><b>读</b>：INF=100（定值序号=0 表示整区）→ 装置按表28 分帧回送，末帧 COT=10；
///         无定值时按表27 回 COT=21 否定。</item>
///   <item><b>写</b>：预发 INF=101 → 返校 102 → 执行 103 → 确认 104。可用 105 撤销。</item>
/// </list>
/// <para>
/// 取数方式随承载自动选择：标准 FT1.2 是非平衡链路，需召唤 1/2 级队列；
/// 自定义承载（如许继网口）装置收到即回送，靠 <c>AsduReceived</c> 事件接收。
/// </para>
/// </remarks>
public sealed class SettingClient : IAsyncDisposable
{
    /// <summary>单帧最多携带的定值个数（报文上限 253 字节，3 字节/项留余量）。</summary>
    public const int MaxValuesPerFrame = 64;

    private readonly Iec103Client _client;
    private readonly int _ca;
    private readonly byte _fun;

    /// <summary>true = 装置主动推送（自定义承载）；false = 召唤拉取（标准 FT1.2）。</summary>
    private readonly bool _pushMode;

    /// <summary>
    /// 推送模式下装置上送的 TI=61 应答，<b>按 INF 分流</b>。
    /// </summary>
    /// <remarks>
    /// 读（INF=100）与写（预发 101→返校 102→执行 103→确认 104）是两条独立的应答流，
    /// 并发调用时共用一条队列会互相取走对方的帧：读循环等 100、写循环等 102/104，
    /// 谁先到的帧就被另一方当作「不匹配」丢弃，两边一起超时。按 INF 分开后互不干扰。
    /// </remarks>
    private readonly ConcurrentDictionary<byte, Channel<Asdu>> _inboxes = new();

    /// <summary>召唤模式下，一批召唤结果中尚未消费的 ASDU。</summary>
    /// <remarks>
    /// 读写并发时两个调用会同时进出本队列；裸 Queue 会被并发破坏结构，
    /// 故所有访问都在 <see cref="_gate"/> 内。
    /// </remarks>
    private readonly Queue<Asdu> _polled = new();

    /// <summary>保护 <see cref="_polled"/>（召唤模式的本地缓存）。</summary>
    private readonly object _gate = new();

    /// <summary>
    /// 召唤模式下串行化整次读/写操作。
    /// </summary>
    /// <remarks>
    /// FT1.2 是「召唤拉取」：一次读要连续召唤 1 级队列直到结束帧，期间收到的任何
    /// TI=61 帧都只能靠 INF 猜测归属。两个操作并发时会互相把对方的帧取出来再退回，
    /// 空转且可能把「谁先拿到结束帧」搞错。推送模式不需要它——每条 INF 有自己的收件箱，
    /// 可以真正并发。
    /// </remarks>
    private readonly SemaphoreSlim _operationLock = new(1, 1);

    /// <summary>构造定值客户端。</summary>
    /// <param name="client">已连接的主站。</param>
    /// <param name="ca">公共地址。</param>
    /// <param name="fun">功能类型（由装置信息表定义）。</param>
    public SettingClient(Iec103Client client, int ca, byte fun)
    {
        _client = client;
        _ca = ca;
        _fun = fun;
        _pushMode = client.UsesCustomFraming;

        if (_pushMode)
        {
            _client.AsduReceived += OnAsduReceived;
        }
    }

    /// <summary>把收到的本装置（CA 匹配）的 TI=61 应答按 INF 转入对应队列；其余报文不处理。</summary>
    private void OnAsduReceived(in Iec103AsduView asdu)
    {
        if (asdu.TypeId != XujiTypeIds.SettingCommand)
        {
            return;
        }

        // 一台从站可下挂多台装置；只收本实例 CA 的应答，否则会串到别的装置。
        if (asdu.Ca != _ca)
        {
            return;
        }

        Inbox(asdu.Inf).Writer.TryWrite(Asdu.Materialize(in asdu));
    }

    /// <summary>取某个 INF 的收件箱（不存在则创建）。</summary>
    private Channel<Asdu> Inbox(byte inf)
        => _inboxes.GetOrAdd(inf, static _ => Channel.CreateUnbounded<Asdu>());

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _client.AsduReceived -= OnAsduReceived;

        foreach (var inbox in _inboxes.Values)
        {
            inbox.Writer.TryComplete();
        }

        return default;
    }

    /// <summary>读一个定值区的全部定值。</summary>
    /// <param name="cpu">CPU 板地址（信息体首字节的高半字节）。</param>
    /// <param name="zone">定值区号（0-15，15 表示当前运行区）。</param>
    /// <param name="timeoutMs">整体超时。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="TimeoutException">超时未收到结束帧。</exception>
    /// <exception cref="InvalidOperationException">装置否定应答（无此定值）。</exception>
    public Task<XujiSettingValue[]> ReadAsync(byte cpu, byte zone, int timeoutMs = 5000, CancellationToken ct = default)
        => SerializedAsync(() => ReadCoreAsync(cpu, zone, timeoutMs, ct), ct);

    /// <summary>
    /// 依次读多块 CPU 板的同一个定值区，每块板发一条独立的读请求。
    /// </summary>
    /// <param name="cpus">CPU 板地址列表，按给定顺序逐条发送。</param>
    /// <param name="zone">定值区号（15 = 当前运行区）。</param>
    /// <param name="timeoutMs"><b>每块板</b>的超时。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>板号 → 该项定值。装置没有的板（回 COT=21）不出现在结果里。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么是一条一条发，而不是一次要全部</b>：CPU 板号在信息体首字节的高半字节
    /// （见 <see cref="XujiSettingCommand"/>），是<b>帧级</b>字段，每项定值只带「值 2B + 属性 1B」。
    /// 一帧装不下两块板的定值 —— 收下来也无从归属。所以「全部板」只能用多条请求表达。
    /// </para>
    /// <para>
    /// <b>为什么不用 CPU=15</b>：规约里低半字节的 15 明确是「当前运行区」（表26 注），
    /// 但高半字节的 15 是否表示「全部 CPU」<b>没有原文依据</b>，也从未在实测中出现过。
    /// 这里只用「显式列板号」这一条确定可用的路径。
    /// </para>
    /// <para>
    /// <b>整批独占</b>：103 无 IOA、无序号，同一 INF 的并发请求无法区分应答归属
    /// （A 的应答会被 B 取走）。所以整个循环在一次 <see cref="SerializedAsync{T}"/> 内完成，
    /// 中途不会插入别的定值操作。
    /// </para>
    /// <para>
    /// 某块板否定应答（装置没这块板）只跳过该板、不影响其余板；
    /// 其余异常（超时、链路断开）照常抛出。
    /// </para>
    /// </remarks>
    public Task<Dictionary<byte, XujiSettingValue[]>> ReadAllBoardsAsync(
        IEnumerable<byte> cpus, byte zone, int timeoutMs = 5000, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cpus);

        // 物化一次：调用方传的可能是一次性序列，循环里要重复枚举
        var boards = cpus.Distinct().ToArray();
        if (boards.Length == 0)
        {
            throw new ArgumentException("至少要指定一块 CPU 板", nameof(cpus));
        }

        return SerializedAsync(async () =>
        {
            var result = new Dictionary<byte, XujiSettingValue[]>(boards.Length);

            foreach (var cpu in boards)
            {
                try
                {
                    // 走 Core 版本：SerializedAsync 的锁已经在手，再调 ReadAsync 会重复获取
                    // 不可重入的 SemaphoreSlim 而死锁。
                    result[cpu] = await ReadCoreAsync(cpu, zone, timeoutMs, ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // 装置没有这块板：回 COT=21 否定。跳过，其余板照常读。
                }
            }

            return result;
        }, ct);
    }

    private async Task<XujiSettingValue[]> ReadCoreAsync(byte cpu, byte zone, int timeoutMs, CancellationToken ct)
    {
        // INF=100 调定值，定值序号=0 表示整区
        await SendAsync(XujiSettingInf.Read, new XujiSettingCommand(cpu, zone, 0, Array.Empty<XujiSettingValue>()), ct);

        var values = new List<XujiSettingValue>();

        while (true)
        {
            var asdu = await ReadNextAsync(XujiSettingInf.Read, timeoutMs, ct).ConfigureAwait(false);

            if (asdu.Negative || asdu.Cot == XujiCot.Negative)
            {
                throw new InvalidOperationException($"装置否定应答：TI=61 INF={asdu.Inf} COT={asdu.Cot}");
            }

            // 结束帧：COT=10，定值序号=0，不带定值
            if (asdu.Cot == XujiCot.EndOfData)
            {
                return values.ToArray();
            }

            values.AddRange(Decode(asdu).Values);
        }
    }

    /// <summary>
    /// 写一个定值区的全部定值：预发 → 返校校验 → 执行 → 执行确认。
    /// </summary>
    /// <param name="cpu">CPU 板地址。</param>
    /// <param name="zone">定值区号。</param>
    /// <param name="values">定值数组（2 字节/项）。</param>
    /// <param name="timeoutMs">每一步的超时。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="InvalidOperationException">返校值与预发值不一致，或装置否定确认。</exception>
    public Task WriteAsync(byte cpu, byte zone, XujiSettingValue[] values, int timeoutMs = 5000, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        return SerializedAsync(() => WriteCoreAsync(cpu, zone, values, timeoutMs, ct), ct);
    }

    private async Task WriteCoreAsync(byte cpu, byte zone, XujiSettingValue[] values, int timeoutMs, CancellationToken ct)
    {
        if (values.Length == 0)
        {
            throw new ArgumentException("批量定值下发至少要有一项", nameof(values));
        }

        // ── 1. 预发（INF=101）：按报文上限分帧，定值序号 = 本帧首项在区内的 0 基位置 ──
        // 整区超过 MaxValuesPerFrame 项时不能塞进一帧（APDU 长度域只有 1 字节）；
        // 装置按「序号 + 本帧项数」拼回整区，所以每帧序号必须递增而不能都填 0。
        for (var offset = 0; offset < values.Length; offset += MaxValuesPerFrame)
        {
            var count = Math.Min(MaxValuesPerFrame, values.Length - offset);
            var chunk = new XujiSettingValue[count];
            Array.Copy(values, offset, chunk, 0, count);

            await SendAsync(XujiSettingInf.PreSet,
                new XujiSettingCommand(cpu, zone, (byte)offset, chunk), ct);
        }

        // ── 2. 收返校（INF=102），逐项比对 ──
        var echoed = await CollectAsync(XujiSettingInf.Verify, timeoutMs, ct);
        if (!echoed.SequenceEqual(values))
        {
            // 返校不符：撤销，避免装置停在「已预发」状态
            await TryCancelAsync(ct);
            throw new InvalidOperationException(
                $"返校值与预发值不一致（预发 {values.Length} 项，返校 {echoed.Length} 项）");
        }

        // ── 3. 执行（INF=103）──
        await SendAsync(XujiSettingInf.Execute, new XujiSettingCommand(cpu, zone, 0, Array.Empty<XujiSettingValue>()), ct);

        // ── 4. 收执行确认（INF=104）──
        await WaitAckAsync(XujiSettingInf.ExecuteAck, timeoutMs, ct);
    }

    /// <summary>撤销一次已预发但未执行的定值修改（INF=105 → 106）。</summary>
    /// <param name="timeoutMs">超时。</param>
    /// <param name="ct">取消令牌。</param>
    public Task CancelAsync(int timeoutMs = 5000, CancellationToken ct = default)
        => SerializedAsync(() => CancelCoreAsync(timeoutMs, ct), ct);

    private async Task CancelCoreAsync(int timeoutMs, CancellationToken ct)
    {
        await SendAsync(XujiSettingInf.Cancel, new XujiSettingCommand(0, 0, 0, Array.Empty<XujiSettingValue>()), ct);
        await WaitAckAsync(XujiSettingInf.CancelAck, timeoutMs, ct);
    }

    /// <summary>
    /// 修改单项定值：预发 → 返校校验 → 执行 → 执行确认（表29/30）。
    /// </summary>
    /// <param name="cpu">CPU 板地址。</param>
    /// <param name="zone">定值区号。</param>
    /// <param name="index">定值在区内的 1 基序号。</param>
    /// <param name="value">新定值。</param>
    /// <param name="timeoutMs">每一步的超时。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="InvalidOperationException">返校值不一致或装置否定确认。</exception>
    public Task WriteSingleAsync(
        byte cpu, byte zone, byte index, XujiSettingValue value,
        int timeoutMs = 5000, CancellationToken ct = default)
        => SerializedAsync(() => WriteSingleCoreAsync(cpu, zone, index, value, timeoutMs, ct), ct);

    private async Task WriteSingleCoreAsync(
        byte cpu, byte zone, byte index, XujiSettingValue value,
        int timeoutMs, CancellationToken ct)
    {
        var values = new[] { value };

        // ── 1. 预发（INF=107）──
        await SendAsync(XujiSettingInf.SinglePreSet, new XujiSettingCommand(cpu, zone, index, values), ct);

        var echoed = await CollectAsync(XujiSettingInf.SingleVerify, timeoutMs, ct);
        if (!echoed.SequenceEqual(values))
        {
            await TryCancelAsync(ct);
            throw new InvalidOperationException($"返校值与预发不一致（序号 {index}）");
        }

        // ── 2. 执行（INF=109）──
        await SendAsync(XujiSettingInf.SingleExecute, new XujiSettingCommand(cpu, zone, index, Array.Empty<XujiSettingValue>()), ct);

        // ── 3. 收执行确认（INF=110）──
        await WaitAckAsync(XujiSettingInf.SingleExecuteAck, timeoutMs, ct);
    }

    /// <summary>撤销单项定值修改（INF=111 → 112）。</summary>
    public Task CancelSingleAsync(int timeoutMs = 5000, CancellationToken ct = default)
        => SerializedAsync(() => CancelSingleCoreAsync(timeoutMs, ct), ct);

    private async Task CancelSingleCoreAsync(int timeoutMs, CancellationToken ct)
    {
        await SendAsync(XujiSettingInf.SingleCancel, new XujiSettingCommand(0, 0, 0, Array.Empty<XujiSettingValue>()), ct);
        await WaitAckAsync(XujiSettingInf.SingleCancelAck, timeoutMs, ct);
    }

    /// <summary>
    /// 召唤模式下串行化一次完整操作；推送模式下直接执行（各 INF 有独立收件箱，可并发）。
    /// </summary>
    private async Task<T> SerializedAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        if (_pushMode)
        {
            return await action().ConfigureAwait(false);
        }

        await _operationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>无返回值的 <see cref="SerializedAsync{T}"/>。</summary>
    private async Task SerializedAsync(Func<Task> action, CancellationToken ct)
    {
        if (_pushMode)
        {
            await action().ConfigureAwait(false);
            return;
        }

        await _operationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    // ── 内部 ───────────────────────────────────────────────────────

    /// <summary>发送一条 TI=61 定值命令。</summary>
    /// <remarks>
    /// VSQ 按规约分两种：表26（命令/无值，如调定值、执行）为 <c>81H</c>（SQ=1、N=1）；
    /// 表28（带定值项，如预发）为 SQ=0、N=1+项数，单项时即 <c>02H</c>。
    /// 不走 <c>SendPrivateAsync</c>：它固定按 SQ=1、N=1 组帧，带值时会错。
    /// </remarks>
    private async Task SendAsync(byte inf, XujiSettingCommand command, CancellationToken ct)
    {
        var payload = XujiPrivateTypes.CreateHandler(XujiTypeIds.SettingCommand).Encode(command);
        var hasValues = command.Values.Length > 0;
        var asdu = new Asdu(
            XujiTypeIds.SettingCommand,
            Sq: !hasValues,
            Count: hasValues ? 1 + command.Values.Length : 1,
            Cot: XujiCot.Positive,
            Negative: false,
            Ca: _ca,
            Fun: _fun,
            Inf: inf,
            Data: payload);
        await _client.SendAsduAsync(asdu, ct).ConfigureAwait(false);
    }

    /// <summary>收集某个子命令（INF）回送的定值，直到 COT=10 结束帧。</summary>
    private async Task<XujiSettingValue[]> CollectAsync(byte expectInf, int timeoutMs, CancellationToken ct)
    {
        var values = new List<XujiSettingValue>();

        while (true)
        {
            var asdu = await ReadNextAsync(expectInf, timeoutMs, ct).ConfigureAwait(false);

            if (asdu.Negative || asdu.Cot == XujiCot.Negative)
            {
                throw new InvalidOperationException($"装置对 INF={expectInf} 否定应答（COT={asdu.Cot}）");
            }

            if (asdu.Cot == XujiCot.EndOfData)
            {
                return values.ToArray();
            }

            values.AddRange(Decode(asdu).Values);
        }
    }

    /// <summary>等待一个只带确认语义的应答帧（INF=104 / 106）。</summary>
    private async Task WaitAckAsync(byte expectInf, int timeoutMs, CancellationToken ct)
    {
        var asdu = await ReadNextAsync(expectInf, timeoutMs, ct).ConfigureAwait(false);

        if (asdu.Negative || asdu.Cot == XujiCot.Negative)
        {
            throw new InvalidOperationException($"装置对 INF={expectInf} 否定应答");
        }
    }

    /// <summary>取下一条 INF 匹配的 TI=61 应答。</summary>
    /// <remarks>
    /// 推送模式：只读该 INF 自己的收件箱，不存在「取到别的子命令的帧再丢弃」的场景。
    /// 召唤模式：本地缓存与新召唤的批次同样按 INF 过滤。
    /// </remarks>
    private async ValueTask<Asdu> ReadNextAsync(byte expectInf, int timeoutMs, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);

        while (true)
        {
            Asdu? asdu;
            try
            {
                asdu = _pushMode
                    ? await Inbox(expectInf).Reader.ReadAsync(timeout.Token).ConfigureAwait(false)
                    : await PollClass1Async(expectInf, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"{timeoutMs}ms 内未收到 INF={expectInf} 的应答");
            }

            if (asdu is not null && asdu.Inf == expectInf)
            {
                return asdu;
            }
        }
    }

    /// <summary>
    /// 标准 FT1.2：从本地缓存或新一次召唤中取一条 TI=61 应答。
    /// </summary>
    /// <remarks>
    /// 一次召唤可能同时带回数据帧与结束帧，整批先入本地队列再逐条消费，
    /// 只取第一条会丢掉后面的。
    /// </remarks>
    private async Task<Asdu?> PollClass1Async(byte expectInf, CancellationToken ct)
    {
        var pending = TakePolled(expectInf);
        if (pending is not null)
        {
            return pending;
        }

        var batch = await _client.RequestClass1Async(_ca, ct: ct).ConfigureAwait(false);

        lock (_gate)
        {
            foreach (var asdu in batch)
            {
                if (asdu.TypeId == XujiTypeIds.SettingCommand)
                {
                    _polled.Enqueue(asdu);
                }
            }
        }

        // 取出本 INF 的帧；取不到返回 null 让上层重新召唤（其它子命令的应答留在队列）。
        return TakePolled(expectInf);
    }

    /// <summary>
    /// 从本地缓存取一条指定 INF 的应答；不匹配的帧原样留在队列里。
    /// </summary>
    /// <remarks>
    /// 按入队前的长度扫描一轮：命中的取走，其余退回队尾。
    /// 读写并发时另一条子命令的应答（如写线程的 102/104）不能被读线程丢掉。
    /// </remarks>
    private Asdu? TakePolled(byte expectInf)
    {
        lock (_gate)
        {
            var scan = _polled.Count;
            while (scan-- > 0)
            {
                var candidate = _polled.Dequeue();
                if (candidate.Inf == expectInf)
                {
                    return candidate;
                }

                _polled.Enqueue(candidate);
            }
        }

        return null;
    }

    /// <summary>撤销一次已预发但未执行的修改。</summary>
    /// <remarks>
    /// 只在 Write/WriteSingle 的失败分支调用，此时外层已持有操作锁。
    /// 必须走 <c>Core</c> 版本：调 <see cref="CancelAsync"/> 会再取一次
    /// <see cref="_operationLock"/>，而 SemaphoreSlim 不可重入 → 死锁。
    /// </remarks>
    private async Task TryCancelAsync(CancellationToken ct)
    {
        try
        {
            await CancelCoreAsync(timeoutMs: 2000, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 撤销失败不掩盖原始错误
        }
    }

    /// <summary>把已物化的 ASDU 交给许继解码器解析成定值命令。</summary>
    /// <remarks>必须带上该 ASDU 自己的头部布局，否则 FUN/INF 偏移会错 2 字节。</remarks>
    private static XujiSettingCommand Decode(Asdu asdu)
        => (XujiSettingCommand)XujiSettingHandler.Parse(
            new Iec103AsduView(asdu.Encode(), asdu.EffectiveLayout));
}


/// <summary>
/// 许继 103 定值读写的从站（装置）侧模拟，支持一台从站下挂多个装置/扇区。
/// </summary>
/// <remarks>
/// <para>
/// 按 CA（= 装置地址 &lt;&lt; 8 | 扇区）区分装置实例：每个 CA 各自维护
/// (CPU 板, 定值区) → 定值数组、当前运行区、预发暂存。应答一律回显请求的 CA。
/// </para>
/// <para>
/// 真实装置把 <see cref="SetTable"/> 那张表换成自己的参数区即可。
/// </para>
/// </remarks>
public sealed class SettingDevice
{
    private readonly Iec103Server _server;
    private readonly byte _fun;

    /// <summary>CA → 该装置的状态（表、当前运行区、预发暂存）。</summary>
    /// <remarks>
    /// 每个主站连接有独立的读循环，都会回调 <c>AsduReceived</c>，故并发访问本字典；
    /// 保护范围是所有读写 <see cref="_devices"/> 及其内层表的位置。
    /// </remarks>
    private readonly Dictionary<int, DeviceState> _devices = new();

    /// <summary>保护 <see cref="_devices"/> 与各装置内层状态。</summary>
    private readonly object _deviceGate = new();

    /// <summary>定值区号 15 = 查询当前运行区（表26 注）。</summary>
    public const byte SettingZoneCurrent = 15;

    /// <summary>单个装置（一个 CA）的定值状态。</summary>
    private sealed class DeviceState
    {
        public Dictionary<(byte Cpu, byte Zone), XujiSettingValue[]> Table { get; } = new();

        /// <summary>当前运行区号；应答区号 15 的召唤时用它代替。</summary>
        public byte CurrentZone { get; set; }

        /// <summary>
        /// 批量预发（INF=101）的暂存：键是区内 0 基序号。
        /// </summary>
        /// <remarks>
        /// 整区下发会按报文上限分帧，同一区因此会来多次预发帧；每帧带着
        /// 「本帧首项在区内的位置」，按序号合并才能拼回整区，不能后帧覆盖前帧。
        /// </remarks>
        public (byte Cpu, byte Zone, Dictionary<int, XujiSettingValue> Values)? PendingBatch { get; set; }

        /// <summary>单项预发（INF=107）：执行时只改写这一项。</summary>
        public (byte Cpu, byte Zone, byte Index, XujiSettingValue[] Values)? PendingSingle { get; set; }
    }

    /// <summary>构造装置侧模拟。</summary>
    /// <param name="server">已启动的 103 从站。</param>
    /// <param name="fun">功能类型（须与主站一致）。</param>
    public SettingDevice(Iec103Server server, byte fun)
    {
        _server = server;
        _fun = fun;
    }

    /// <summary>取某 CA 的装置状态，不存在则创建。调用方须持有 <see cref="_deviceGate"/>。</summary>
    private DeviceState StateOf(int ca)
    {
        if (!_devices.TryGetValue(ca, out var state))
        {
            state = new DeviceState();
            _devices[ca] = state;
        }

        return state;
    }

    /// <summary>登记某个装置某个定值区的当前值（模拟装置参数区）。</summary>
    /// <param name="ca">公共地址（装置地址 &lt;&lt; 8 | 扇区）。</param>
    /// <param name="cpu">CPU 板地址。</param>
    /// <param name="zone">定值区号。</param>
    /// <param name="values">该区全部定值项。</param>
    public void SetTable(int ca, byte cpu, byte zone, XujiSettingValue[] values)
    {
        lock (_deviceGate)
        {
            StateOf(ca).Table[(cpu, zone)] = values;
        }
    }

    /// <summary>设置某装置当前运行区号（切换定值区命令生效后调用）。</summary>
    public void SetCurrentZone(int ca, byte zone)
    {
        lock (_deviceGate)
        {
            StateOf(ca).CurrentZone = zone;
        }
    }

    /// <summary>挂接到从站的 ASDU 回调上。</summary>
    public void Attach()
        => _server.AsduReceived += OnAsdu;

    /// <summary>
    /// 处理一条 TI=61 命令。
    /// </summary>
    /// <remarks>
    /// 整个处理在 <see cref="_deviceGate"/> 内：多主站连接各有独立读循环，
    /// 并发到达时会同时读写同一装置的 Table/Pending。
    /// 「预发 → 执行」两阶段也依赖这个串行化——插进来的另一台主站的写不能
    /// 覆盖掉 Pending。
    /// </remarks>
    private void OnAsdu(IIec103Session session, in Iec103AsduView asdu)
    {
        if (asdu.TypeId != XujiTypeIds.SettingCommand)
        {
            return;
        }

        if (XujiSettingHandler.Parse(in asdu) is not XujiSettingCommand cmd)
        {
            return;
        }

        // 应答必须回显请求里的 CA（装置地址<<8|单元地址）：
        // 一个从站可能服务多台装置/多个单元，用固定 _ca 会把应答发给错的地址。
        var ca = asdu.Ca;

        lock (_deviceGate)
        {
            Handle(ca, session, asdu.Inf, cmd);
        }
    }

    /// <summary>按 INF 分派（须在 <see cref="_deviceGate"/> 内调用）。</summary>
    private void Handle(int ca, IIec103Session session, byte inf, XujiSettingCommand cmd)
    {
        var device = StateOf(ca);

        switch (inf)
        {
            case XujiSettingInf.Read:
                RespondRead(session, ca, device, cmd);
                break;

            case XujiSettingInf.PreSet:
                StageBatch(device, cmd);
                // 整区下发会分多帧预发，末帧 COT=10 只表示「整批结束」；
                // 装置按区大小判断凑齐没有，凑齐才回结束帧，避免主站在第一片后提前收尾。
                RespondValues(session, ca, XujiSettingInf.Verify, cmd,
                    sendEnd: ZoneFullyStaged(device, cmd.CpuBoard, ResolveZone(device, cmd.Zone)));
                break;

            case XujiSettingInf.Execute:
                RespondExecute(session, ca, device, cmd);
                break;

            case XujiSettingInf.Cancel:
                device.PendingBatch = null;
                session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                    XujiTypeIds.SettingCommand, ca, _fun, XujiSettingInf.CancelAck,
                    new XujiSettingCommand(cmd.CpuBoard, cmd.Zone, 0, Array.Empty<XujiSettingValue>()),
                    XujiCot.Positive));
                break;

            // ── 单项定值修改（表29/30）：预发→返校→执行→确认 ──
            case XujiSettingInf.SinglePreSet:
                device.PendingSingle = (cmd.CpuBoard, ResolveZone(device, cmd.Zone), cmd.Index, cmd.Values);
                RespondValues(session, ca, XujiSettingInf.SingleVerify, cmd);
                break;

            case XujiSettingInf.SingleExecute:
                RespondSingleExecute(session, ca, device, cmd);
                break;

            case XujiSettingInf.SingleCancel:
                device.PendingSingle = null;
                session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                    XujiTypeIds.SettingCommand, ca, _fun, XujiSettingInf.SingleCancelAck,
                    new XujiSettingCommand(cmd.CpuBoard, cmd.Zone, 0, Array.Empty<XujiSettingValue>()),
                    XujiCot.Positive));
                break;
        }
    }

    /// <summary>
    /// 批量预发（INF=101）：把本帧的值按「区内 0 基序号」合并进暂存。
    /// </summary>
    /// <remarks>
    /// 定值序号是本帧首项在区内的位置（表28），分帧下发时同一区会有多个预发帧；
    /// 换装置或换区则开新的暂存，避免上一轮的残值混进来。
    /// </remarks>
    private static void StageBatch(DeviceState device, XujiSettingCommand cmd)
    {
        var zone = ResolveZone(device, cmd.Zone);
        var buffer = device.PendingBatch is { } existing
            && existing.Cpu == cmd.CpuBoard
            && existing.Zone == zone
            ? existing.Values
            : new Dictionary<int, XujiSettingValue>();

        for (var i = 0; i < cmd.Values.Length; i++)
        {
            buffer[cmd.Index + i] = cmd.Values[i];
        }

        device.PendingBatch = (cmd.CpuBoard, zone, buffer);
    }


    /// <summary>把区号 15（当前运行区）换成该装置的实际区号；其余原样返回。</summary>
    private static byte ResolveZone(DeviceState device, byte zone)
        => zone == SettingZoneCurrent ? device.CurrentZone : zone;

    /// <summary>INF=109 单项执行：按序号改写一项，回执行确认 INF=110。</summary>
    private void RespondSingleExecute(
        IIec103Session session, int ca, DeviceState device, XujiSettingCommand cmd)
    {
        if (device.PendingSingle is not { } pending || pending.Values.Length == 0)
        {
            session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, ca, _fun, XujiSettingInf.SingleExecuteAck,
                new XujiSettingCommand(cmd.CpuBoard, cmd.Zone, 0, Array.Empty<XujiSettingValue>()),
                XujiCot.Negative));
            return;
        }

        var key = (pending.Cpu, pending.Zone);
        // 定值序号与整区读应答同一套 0 基偏移：0 = 区内第 1 项
        var applied = device.Table.TryGetValue(key, out var table) && cmd.Index < table.Length;
        if (!applied)
        {
            // 区不存在或序号越界：回否定，绝不假装写成功
            device.PendingSingle = null;
            session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, ca, _fun, XujiSettingInf.SingleExecuteAck,
                new XujiSettingCommand(cmd.CpuBoard, cmd.Zone, cmd.Index, Array.Empty<XujiSettingValue>()),
                XujiCot.Negative));
            return;
        }

        table![cmd.Index] = pending.Values[0];
        device.PendingSingle = null;

        session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
            XujiTypeIds.SettingCommand, ca, _fun, XujiSettingInf.SingleExecuteAck,
            new XujiSettingCommand(cmd.CpuBoard, cmd.Zone, cmd.Index, Array.Empty<XujiSettingValue>()),
            XujiCot.Positive));
    }

    /// <summary>INF=100：有定值按表28 分帧上送 + 结束帧；无定值回表27 否定。</summary>
    private void RespondRead(
        IIec103Session session, int ca, DeviceState device, XujiSettingCommand request)
    {
        // 定值区号 15 = 当前运行区（表26 注），查表时换成实际区号
        var zone = ResolveZone(device, request.Zone);

        if (!device.Table.TryGetValue((request.CpuBoard, zone), out var values))
        {
            // 表27：无定值时回答，定值序号=0，COT=21
            session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, ca, _fun, XujiSettingInf.Read,
                new XujiSettingCommand(request.CpuBoard, request.Zone, 0, Array.Empty<XujiSettingValue>()),
                XujiCot.Negative));
            return;
        }

        // 表28：按每帧 MaxValuesPerFrame 项分片
        for (var offset = 0; offset < values.Length; offset += SettingClient.MaxValuesPerFrame)
        {
            var count = Math.Min(SettingClient.MaxValuesPerFrame, values.Length - offset);
            var chunk = new XujiSettingValue[count];
            Array.Copy(values, offset, chunk, 0, count);

            session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, ca, _fun, XujiSettingInf.Read,
                new XujiSettingCommand(request.CpuBoard, request.Zone, (byte)(request.Index + offset), chunk),
                XujiCot.Positive,
                count: 1 + count));
        }

        SendEndFrame(session, ca, new XujiSettingCommand(request.CpuBoard, request.Zone, 0, Array.Empty<XujiSettingValue>()),
            XujiSettingInf.Read);
    }

    /// <summary>
    /// 整区是否已被预发帧完整覆盖（用于决定返校要不要收尾）。
    /// </summary>
    /// <remarks>
    /// 区不存在时返回 true：让主站正常收到结束帧、按返校比对失败收场，
    /// 而不是干等到超时。
    /// </remarks>
    private static bool ZoneFullyStaged(DeviceState device, byte cpu, byte zone)
    {
        if (device.PendingBatch is not { } pending)
        {
            return false;
        }

        if (!device.Table.TryGetValue((cpu, zone), out var table))
        {
            return true;
        }

        return pending.Values.Count >= table.Length
            && Enumerable.Range(0, table.Length).All(pending.Values.ContainsKey);
    }

    /// <summary>回送一组定值（返校用）。</summary>
    /// <param name="sendEnd">是否追加 COT=10 结束帧；整区分帧预发时只有凑齐的那一帧才发。</param>
    private void RespondValues(
        IIec103Session session, int ca, byte inf, XujiSettingCommand cmd, bool sendEnd = true)
    {
        var values = cmd.Values;
        for (var offset = 0; offset < values.Length; offset += SettingClient.MaxValuesPerFrame)
        {
            var count = Math.Min(SettingClient.MaxValuesPerFrame, values.Length - offset);
            var chunk = new XujiSettingValue[count];
            Array.Copy(values, offset, chunk, 0, count);

            session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, ca, _fun, inf,
                new XujiSettingCommand(cmd.CpuBoard, cmd.Zone, (byte)(cmd.Index + offset), chunk),
                XujiCot.Positive,
                count: 1 + count));
        }

        if (sendEnd)
        {
            SendEndFrame(session, ca, cmd, inf);
        }
    }

    /// <summary>
    /// INF=103 批量执行：把预发暂存整体落盘并回 104 确认；没有预发内容或序号越界回否定。
    /// </summary>
    private void RespondExecute(
        IIec103Session session, int ca, DeviceState device, XujiSettingCommand cmd)
    {
        if (device.PendingBatch is not { } pending || pending.Values.Count == 0)
        {
            device.PendingBatch = null;
            session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, ca, _fun, XujiSettingInf.ExecuteAck,
                new XujiSettingCommand(cmd.CpuBoard, cmd.Zone, 0, Array.Empty<XujiSettingValue>()),
                XujiCot.Negative));
            return;
        }

        // 区不存在、或任一项序号越界：整体否定，绝不部分落盘
        if (!device.Table.TryGetValue((pending.Cpu, pending.Zone), out var table)
            || pending.Values.Keys.Any(index => index < 0 || index >= table.Length))
        {
            device.PendingBatch = null;
            session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, ca, _fun, XujiSettingInf.ExecuteAck,
                new XujiSettingCommand(cmd.CpuBoard, cmd.Zone, 0, Array.Empty<XujiSettingValue>()),
                XujiCot.Negative));
            return;
        }

        foreach (var pair in pending.Values)
        {
            table[pair.Key] = pair.Value;
        }

        device.PendingBatch = null;

        // 表27：执行确认，定值序号=0，COT=20
        session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
            XujiTypeIds.SettingCommand, ca, _fun, XujiSettingInf.ExecuteAck,
            new XujiSettingCommand(pending.Cpu, pending.Zone, 0, Array.Empty<XujiSettingValue>()),
            XujiCot.Positive));
    }

    private void SendEndFrame(IIec103Session session, int ca, XujiSettingCommand cmd, byte inf)
    {
        // 表28 末帧：COT=10，定值序号=0，不带定值
        session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
            XujiTypeIds.SettingCommand, ca, _fun, inf,
            new XujiSettingCommand(cmd.CpuBoard, cmd.Zone, 0, Array.Empty<XujiSettingValue>()),
            XujiCot.EndOfData));
    }
}
