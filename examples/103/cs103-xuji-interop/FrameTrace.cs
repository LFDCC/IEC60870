//------------------------------------------------------------------------------
//  版权（除特别声明外）归 LFDCC 所有
//  源代码使用协议遵循本仓库的开源协议（MIT License）
//------------------------------------------------------------------------------
using IEC60870.CS103;


namespace cs103_xuji_interop;

/// <summary>
/// 103 收发帧抓包：记录全部帧，并能按「一次操作」取差量。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要它</b>：<c>RawFrameSent</c> / <c>RawFrameReceived</c> 是异步回调，
/// 不会同步返回。但 103 的命令方法内部本身就是「发请求 → 等应答 → 返回」，
/// 所以 <c>await</c> 返回时本次应答已经收完了 —— 用「操作前后记录列表长度、取差量」
/// 就能同步拿到这次的报文。
/// </para>
/// <para>用法（订阅/退订由 scope 自动管理）：</para>
/// <code>
/// var trace = new FrameTrace(verbose: false);
///
/// using (var scope = trace.Begin(client))   // 内部订阅 RawFrameSent/Received
/// {
///     await client.SendAsduAsync(...);
///     Console.WriteLine(scope.Tx.Count + " 发出 / " + scope.Rx.Count + " 收到");
/// }                                          // Dispose 时自动退订
/// </code>
/// <para>
/// <b>不需要额外加锁来做关联</b>：内部锁只防列表被并发写坏；
/// 「哪帧属于哪次操作」靠区间（scope）+ 内容过滤（<see cref="Scope.RxOfType"/>），
/// 加锁对关联没有帮助。
/// </para>
/// <para>
/// <b>注意粒度</b>：一个 scope 覆盖它里面所有 await 的往返。多轮操作
/// （如定值写的预发→返校→执行→确认）会全部落在同一个 scope 里；
/// 若期间装置在周期上送，用 <see cref="Scope.RxOfType"/> 按 TI 过滤。
/// </para>
/// </remarks>
public sealed class FrameTrace
{
    private readonly List<byte[]> _tx = new();
    private readonly List<byte[]> _rx = new();
    private readonly object _gate = new();
    private readonly bool _verbose;

    /// <summary>构造抓包器。</summary>
    /// <param name="verbose">为 true 时每帧实时打印。</param>
    public FrameTrace(bool verbose = false) => _verbose = verbose;

    /// <summary>记录一帧下行报文（由 <see cref="Scope"/> 订阅的 <c>RawFrameSent</c> 调用）。</summary>
    public void OnSent(byte[] frame)
    {
        lock (_gate) { _tx.Add(frame); }
        if (_verbose) Console.WriteLine($"  TX {Convert.ToHexString(frame)}");
    }

    /// <summary>记录一帧上行报文（由 <see cref="Scope"/> 订阅的 <c>RawFrameReceived</c> 调用）。</summary>
    public void OnReceived(byte[] frame)
    {
        lock (_gate) { _rx.Add(frame); }
        if (_verbose) Console.WriteLine($"  RX {Convert.ToHexString(frame)}");
    }

    /// <summary>已记录的全部发送/接收帧数。</summary>
    public (int Tx, int Rx) Counts { get { lock (_gate) { return (_tx.Count, _rx.Count); } } }

    /// <summary>
    /// 写出交错排列的收发记录（<c>TX ...</c> / <c>RX ...</c>），返回写入的文件路径。
    /// </summary>
    /// <param name="directory">输出目录。</param>
    /// <param name="peer">对端描述（写进文件头）。</param>
    public string WriteLog(string directory, string peer)
    {
        List<byte[]> tx, rx;
        lock (_gate)
        {
            tx = new List<byte[]>(_tx);
            rx = new List<byte[]>(_rx);
        }

        var file = Path.Combine(directory, $"client-trace-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        var lines = new List<string>
        {
            "# 客户端收发记录（TX = 主站发出，RX = 主站收到）",
            $"# 对端 {peer}",
        };

        var max = Math.Max(tx.Count, rx.Count);
        for (var i = 0; i < max; i++)
        {
            if (i < tx.Count) lines.Add($"TX {Convert.ToHexString(tx[i])}");
            if (i < rx.Count) lines.Add($"RX {Convert.ToHexString(rx[i])}");
        }

        File.WriteAllLines(file, lines);
        return file;
    }

    /// <summary>
    /// 开启一段采集：<b>订阅客户端的收发事件</b>，<c>using</c> 块结束时自动退订。
    /// </summary>
    /// <param name="client">要观测的 103 主站。</param>
    /// <remarks>
    /// <para>
    /// 订阅/退订由本方法与 <see cref="Scope.Dispose"/> 负责，调用方无需再手动
    /// <c>+=</c> / <c>-=</c>。块外不订阅，所以平时零开销、也不会无限堆帧。
    /// </para>
    /// <para>
    /// <b>⚠ 不要与手动订阅混用</b>：C# 事件无法查询现有订阅者，本类无从得知外部
    /// 是否已 <c>+=</c> 过。若同一实例既手动订阅又 <c>Begin</c>，同一帧会被记两次、
    /// 区间数据翻倍。需要「全程记录 + 单次采集」时，用<b>两个独立实例</b>。
    /// </para>
    /// <para>
    /// <b>为什么不持锁到 Dispose</b>：<see cref="Monitor"/> 线程绑定，块内 <c>await</c>
    /// 后释放会抛 <c>SynchronizationLockException</c>；更要紧的是锁会把<b>接收回调</b>
    /// 挡在外面，<see cref="Scope.Rx"/> 反而拿不到数据（实测只剩 1 帧）。
    /// 所以只在回调内部取短锁。
    /// </para>
    /// <para><b>不支持嵌套</b>：同一实例重复 <c>Begin</c> 会重复订阅，数据翻倍。</para>
    /// </remarks>
    public Scope Begin(Iec103Client client)
    {
        ArgumentNullException.ThrowIfNull(client);

        client.RawFrameSent += OnSent;
        client.RawFrameReceived += OnReceived;

        lock (_gate) { return new Scope(this, client, _tx.Count, _rx.Count); }
    }

    /// <summary>
    /// 某次操作的收发帧快照。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>数据在 <c>Dispose</c> 时才冻结</b>：<c>using</c> 块结束前，<see cref="Rx"/>/<see cref="Tx"/>
    /// 返回空（区间还没封口）。块结束后持有的是一份<b>独立副本</b>，
    /// 读取不再取锁、不再扫描原列表。
    /// </para>
    /// <para>
    /// 为什么不在每次访问时扫描：原实现 <c>lock(_gate)</c> 遍历整个区间，
    /// 区间长时会把收发回调堵在锁外（实测 3355 万帧时单次扫描 180ms，
    /// 期间读循环停摆）。改为一次性快照后，锁只在 <c>Dispose</c> 里短暂持有。
    /// </para>
    /// <para><b>因此必须在 <c>using</c> 块结束之后读</b>，块内读不到数据。</para>
    /// </remarks>
    public struct Scope : IDisposable
    {
        private readonly FrameTrace _owner;
        private readonly Iec103Client _client;
        private readonly int _txMark;
        private readonly int _rxMark;

        private List<byte[]> _tx;
        private List<byte[]> _rx;
        private bool _frozen;

        internal Scope(FrameTrace owner, Iec103Client client, int txMark, int rxMark)
        {
            _owner = owner;
            _client = client;
            _txMark = txMark;
            _rxMark = rxMark;
            _tx = null;
            _rx = null;
            _frozen = false;
        }

        /// <summary>本段收到的全部帧（<c>Dispose</c> 之后有值）。</summary>
        public IReadOnlyList<byte[]> Rx => _rx ?? (IReadOnlyList<byte[]>)Array.Empty<byte[]>();

        /// <summary>本段发出的全部帧（<c>Dispose</c> 之后有值）。</summary>
        public IReadOnlyList<byte[]> Tx => _tx ?? (IReadOnlyList<byte[]>)Array.Empty<byte[]>();

        /// <summary>
        /// 本段收到的指定 ASDU 类型帧（<c>Dispose</c> 之后有值）。
        /// </summary>
        /// <param name="typeId">期望的 TI。</param>
        /// <remarks>
        /// 103 无 IOA、无序号，只能按内容甄别。两种承载的变长帧 ASDU 都从 <c>[6]</c> 开始，
        /// TI 在 <c>[6]</c>：许继 APDU 为 <c>68 L 控制域4 ASDU</c>，
        /// 标准 FT1.2 为 <c>68 L L 68 C A ASDU</c>。固定帧（<c>10..</c>）没有 ASDU，跳过。
        /// </remarks>
        public IReadOnlyList<byte[]> RxOfType(byte typeId)
        {
            if (_rx is null)
            {
                return Array.Empty<byte[]>();
            }

            var result = new List<byte[]>();
            foreach (var f in _rx)
            {
                if (f.Length > 6 && f[0] == 0x68 && f[6] == typeId)
                {
                    result.Add(f);
                }
            }

            return result;
        }

        /// <summary>冻结区间并退订收发事件。</summary>
        /// <remarks>
        /// <para>
        /// 顺序很重要：<b>先退订、再冻结</b>。先退订保证冻结期间不会有新帧写进列表，
        /// 快照才是准确的操作边界。
        /// </para>
        /// <para>
        /// 方法组转换出的委托每次是不同实例，但 <c>-=</c> 按 <c>Delegate.Equals</c>
        /// （目标对象 + 方法）匹配，因此能正确退订同实例上的同一个方法。
        /// </para>
        /// </remarks>
        public void Dispose()
        {
            if (_frozen || _client is null)
            {
                return;
            }

            _frozen = true;

            // ① 先退订：之后不会再有帧写入，快照边界才准
            _client.RawFrameSent -= _owner.OnSent;
            _client.RawFrameReceived -= _owner.OnReceived;

            // ② 再取快照：一次性拷贝，之后读取不再取锁
            _owner.Snapshot(_txMark, _rxMark, out _tx, out _rx);
        }
    }

    /// <summary>一次性取出 [mark, end) 区间副本（只在 <see cref="Scope.Dispose"/> 调用）。</summary>
    private void Snapshot(int txMark, int rxMark, out List<byte[]> tx, out List<byte[]> rx)
    {
        lock (_gate)
        {
            tx = _tx.GetRange(txMark, _tx.Count - txMark);
            rx = _rx.GetRange(rxMark, _rx.Count - rxMark);
        }
    }
}
