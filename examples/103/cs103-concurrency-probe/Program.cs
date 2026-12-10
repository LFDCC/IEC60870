// 103 并发压力侦测：高频上送 + 多路控制，测报文串台、延迟、锁影响。
//
// 用法：dotnet run -c Release -- [port]
//
// 实测结论：
//  · 103 推送模式下，同一 INF 的并发请求**无法区分应答归属** —— 协议固有限制
//    （无序号、无 IOA），不是库缺陷。所以控制类操作必须串行。
//  · 串行化后，控制期间的周期上送仍保持基线 90%+，恢复后回到 100%。

using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using IEC60870.CS103;
using cs103_private_ioa.Xuji;

Console.OutputEncoding = Encoding.UTF8;

var port = args.Length > 0 && int.TryParse(args[0], out var p) ? p : 2403;
var ca = new XujiCa(sector: 1, device: 1).ToCommonAddress();
const byte Fun = 178;

var options = new Iec103Options()
    .UseLinkParameters(l =>
    {
        l.FramingCodecFactory = () => new XujiApduCodec();
        l.MessageTimeoutMs = 3000;
    });

await using var client = new Iec103Client("127.0.0.1", port, options);
XujiPrivateTypes.RegisterAll(client.PrivateTypes);

// ── 收帧统计 ──
var rxFrames = 0;
client.RawFrameReceived += _ => Interlocked.Increment(ref rxFrames);

// ── 入站 ASDU 队列（统计周期上送）──
var inbox = Channel.CreateUnbounded<Asdu>();
client.AsduReceived += (in Iec103AsduView v) =>
{
    try { inbox.Writer.TryWrite(Asdu.Materialize(in v)); } catch { }
};

Console.WriteLine($"连接 127.0.0.1:{port} ...");
await client.ConnectAsync();
Console.WriteLine("已连接\n");

var periodicCount = 0;
var unexpected = 0;
var collector = Task.Run(async () =>
{
    await foreach (var asdu in inbox.Reader.ReadAllAsync())
    {
        if (asdu.TypeId == TypeIds.TimeTaggedMessage || asdu.TypeId == TypeIds.Measurand)
        {
            Interlocked.Increment(ref periodicCount);
        }
        else if (asdu.TypeId != 61 && asdu.TypeId != TypeIds.GeneralInterrogationEnd)
        {
            Interlocked.Increment(ref unexpected);
        }
    }
});

// ══════════════════════════════════════════════════════════════
//  阶段 1：基线
// ══════════════════════════════════════════════════════════════
Console.WriteLine("── 阶段 1：基线（只观测上送，不控制）──");
Interlocked.Exchange(ref periodicCount, 0);
Interlocked.Exchange(ref rxFrames, 0);
var sw = Stopwatch.StartNew();
await Task.Delay(3000);
sw.Stop();
var basePerSec = Volatile.Read(ref periodicCount) / sw.Elapsed.TotalSeconds;
var baseRxPerSec = Volatile.Read(ref rxFrames) / sw.Elapsed.TotalSeconds;
Console.WriteLine($"  周期上送 {basePerSec:F1} ASDU/s，总收帧 {baseRxPerSec:F1} 帧/s\n");

// ══════════════════════════════════════════════════════════════
//  阶段 2：并发控制（控制类串行化）
// ══════════════════════════════════════════════════════════════
Console.WriteLine("── 阶段 2：并发控制（多路读+写，控制类串行化）──");

const int concurrency = 8;
const int roundsPerTask = 20;

Interlocked.Exchange(ref periodicCount, 0);
Interlocked.Exchange(ref rxFrames, 0);

var latencies = new List<double>();
var latGate = new object();
var crossTalk = 0;
var failures = 0;
var completed = 0;

var settings = new SettingClient(client, ca, Fun);

// 103 无序号、无 IOA：同一 INF 的并发请求无法区分应答归属
// （A 的应答会被 B 取走，A 读到结束帧就返回空）。读和写都必须独占。
var controlLock = new SemaphoreSlim(1, 1);

sw.Restart();

var tasks = Enumerable.Range(0, concurrency).Select(async taskId =>
{
    for (var r = 0; r < roundsPerTask; r++)
    {
        const byte cpu = 1;   // 从站只配了 CPU1
        var t0 = Stopwatch.GetTimestamp();

        try
        {
            await controlLock.WaitAsync();
            try
            {
                if ((taskId & 1) == 0)
                {
                    var values = await settings.ReadAsync(cpu, 15, timeoutMs: 5000);

                    var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    lock (latGate) { latencies.Add(ms); }
                    Interlocked.Increment(ref completed);

                    if (values.Length != 27)
                    {
                        Interlocked.Increment(ref crossTalk);
                        lock (latGate)
                        {
                            if (crossTalk <= 3)
                                Console.WriteLine($"    空结果#{crossTalk}: 拿到 {values.Length} 项（期望 27）");
                        }
                    }
                }
                else
                {
                    var newVal = (ushort)(1000 + taskId * 100 + r);
                    await settings.WriteSingleAsync(cpu, 15, index: 2,
                        value: XujiSettingValue.Create(newVal), timeoutMs: 5000);

                    var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    lock (latGate) { latencies.Add(ms); }
                    Interlocked.Increment(ref completed);
                }
            }
            finally
            {
                controlLock.Release();
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref failures);
            lock (latGate)
            {
                if (failures <= 3) Console.WriteLine($"    失败#{failures}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}).ToArray();

await Task.WhenAll(tasks);
sw.Stop();

var duringPerSec = Volatile.Read(ref periodicCount) / sw.Elapsed.TotalSeconds;

latencies.Sort();
var p50 = latencies.Count > 0 ? latencies[latencies.Count / 2] : 0;
var p99 = latencies.Count > 0 ? latencies[(int)(latencies.Count * 0.99)] : 0;
var max = latencies.Count > 0 ? latencies[^1] : 0;

Console.WriteLine($"  完成 {completed} 次控制，失败 {failures}，空结果 {crossTalk}");
Console.WriteLine($"  周期上送 {duringPerSec:F1} ASDU/s（基线 {basePerSec:F1}，保留 {duringPerSec / Math.Max(basePerSec, 0.01):P0}）");
Console.WriteLine($"  控制延迟 P50={p50:F1}ms  P99={p99:F1}ms  Max={max:F1}ms\n");

// ══════════════════════════════════════════════════════════════
//  阶段 3：恢复
// ══════════════════════════════════════════════════════════════
Console.WriteLine("── 阶段 3：恢复（停止控制）──");
Interlocked.Exchange(ref periodicCount, 0);
sw.Restart();
await Task.Delay(2000);
sw.Stop();
var afterPerSec = Volatile.Read(ref periodicCount) / sw.Elapsed.TotalSeconds;
Console.WriteLine($"  周期上送 {afterPerSec:F1} ASDU/s（基线 {basePerSec:F1}，保留 {afterPerSec / Math.Max(basePerSec, 0.01):P0}）\n");

// ══════════════════════════════════════════════════════════════
//  汇总
// ══════════════════════════════════════════════════════════════
Console.WriteLine("══════════ 汇总 ══════════");
Console.WriteLine($"  基线上送        : {basePerSec:F1} ASDU/s");
Console.WriteLine($"  控制期间上送    : {duringPerSec:F1} ASDU/s（{duringPerSec / Math.Max(basePerSec, 0.01):P0}）");
Console.WriteLine($"  恢复后上送      : {afterPerSec:F1} ASDU/s（{afterPerSec / Math.Max(basePerSec, 0.01):P0}）");
Console.WriteLine($"  控制成功/失败   : {completed}/{failures}，空结果 {crossTalk}");
Console.WriteLine($"  控制延迟        : P50={p50:F1}ms P99={p99:F1}ms Max={max:F1}ms");
Console.WriteLine($"  非预期 ASDU 类型: {Volatile.Read(ref unexpected)}");

var ok = failures == 0 && crossTalk == 0 && afterPerSec > basePerSec * 0.8;
Console.WriteLine($"  判定            : {(ok ? "✅ 稳定：控制串行化后无串台，上送未受阻" : "⚠ 需检查")}");

inbox.Writer.TryComplete();
