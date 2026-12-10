/*
 *  CS103XujiPushInterferenceTests.cs
 *
 *  许继 103 over 104 是**推送模式**：装置收到请求即回送，并周期上送遥信遥测。
 *  这与标准 FT1.2 （从站不主动发、靠主站召唤）完全不同。
 *
 *  本测试验证：写定值/控制命令期间，周期上送是否受阻、能否区分开。
 *
 *  关键点：
 *  · 库层 _codecWriteGate 串行化写入，保证帧不交错
 *  · 但「不会交错」≠「不会互相拖慢」—— 本测试量化拖慢程度
 *  · SettingClient 按 INF 分流收件箱，所以定值应答与周期上送天然分开
 */

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using cs103_private_ioa.Xuji;
using IEC60870.CS103;
using NUnit.Framework;

namespace IEC60870.Tests
{
    /// <summary>许继推送模式：写操作与周期上送的相互影响。</summary>
    [TestFixture]
    public class CS103XujiPushInterferenceTests
    {
        private static readonly int Ca = new XujiCa(sector: 1, device: 1).ToCommonAddress();
        private const byte Fun = 178;

        private static int AllocatePort()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        /// <summary>
        /// 写定值期间，周期上送的遥信遥测不应被阻塞。
        /// </summary>
        /// <remarks>
        /// 许继是推送模式，装置不等召唤就发。所以这里能直接量「写操作期间
        /// 周期帧还收不收得到、速率掉多少」——标准 FT1.2 做不到（数据堆在从站队列）。
        /// </remarks>
        [Test]
        public async Task 写定值期间_周期上送不被阻塞()
        {
            var port = AllocatePort();

            await using var server = new Iec103Server(new Iec103Options().UseLinkParameters(l =>
                l.FramingCodecFactory = () => new XujiApduCodec()));

            var device = new SettingDevice(server, Fun);
            var values = Enumerable.Range(0, 27).Select(i => XujiSettingValue.Create(i * 10)).ToArray();
            device.SetTable(Ca, 1, 0, values);
            device.Attach();

            await server.StartAsync(port);

            await using var client = new Iec103Client("127.0.0.1", port, new Iec103Options()
                .UseLinkParameters(l =>
                {
                    l.FramingCodecFactory = () => new XujiApduCodec();
                    l.MessageTimeoutMs = 3000;
                }));

            // 统计周期帧（TI=1 带时标监视 / TI=9 测量值）
            var periodicCount = 0;
            client.AsduReceived += (in Iec103AsduView v) =>
            {
                if (v.TypeId == TypeIds.TimeTaggedMessage || v.TypeId == TypeIds.Measurand)
                {
                    Interlocked.Increment(ref periodicCount);
                }
            };

            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            // 许继承载下服务端的 LinkEstablished 由收到首帧置位；
            // 不先发一帧，BroadcastAsync 会跳过该会话，周期上送全部丢失。
            await client.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, Ca, Fun, XujiSettingInf.Read,
                new XujiSettingCommand(1, 0, 0, Array.Empty<XujiSettingValue>()),
                XujiCot.Positive));
            await Task.Delay(200);

            // 后台持续推送周期数据（模拟装置自发上送）
            using var pushCts = new CancellationTokenSource();
            var pushTask = Task.Run(async () =>
            {
                while (!pushCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        await server.SendTimeTaggedAsync(1, 160, 1,
                            DpiQuality.FromDpi(2), DateTime.Now, CotCodes.Spontaneous);
                        await server.SendMeasurementAsync(1, 160, 1, (short)Random.Shared.Next(1000));
                    }
                    catch { break; }

                    try { await Task.Delay(10, pushCts.Token); } catch { break; }
                }
            });

            // ── 基线：只推数据 ──
            await Task.Delay(500);   // 等推送稳定
            Interlocked.Exchange(ref periodicCount, 0);
            var sw = Stopwatch.StartNew();
            await Task.Delay(1000);
            sw.Stop();
            var baselinePerSec = Volatile.Read(ref periodicCount) / sw.Elapsed.TotalSeconds;

            // ── 命令期：边推边反复写定值 ──
            Interlocked.Exchange(ref periodicCount, 0);
            var writes = 0;
            sw.Restart();
            var deadline = TimeSpan.FromSeconds(2);
            var errors = 0;

            while (sw.Elapsed < deadline)
            {
                try
                {
                    // 每次写单项，触发预发→返校→执行→确认 四轮往返
                    await settings.WriteSingleAsync(1, 0, 2, XujiSettingValue.Create(4321 + writes), timeoutMs: 5000);
                    writes++;
                }
                catch (Exception)
                {
                    errors++;
                }
            }

            sw.Stop();
            var duringPerSec = Volatile.Read(ref periodicCount) / sw.Elapsed.TotalSeconds;

            pushCts.Cancel();
            try { await pushTask; } catch { }

            Console.WriteLine($"[统计] 基线周期上送 {baselinePerSec:F1} 帧/s");
            Console.WriteLine($"[统计] 写定值期间 {duringPerSec:F1} 帧/s，完成 {writes} 次写入，错误 {errors}");

            Assert.That(writes, Is.GreaterThan(0), "写定值应成功执行");
            Assert.That(errors, Is.Zero, "写定值不应出错（INF 分流应把两类应答分开）");
            Assert.That(duringPerSec, Is.GreaterThan(baselinePerSec * 0.5),
                $"写定值期间周期上送从 {baselinePerSec:F1} 掉到 {duringPerSec:F1} 帧/s —— 被阻塞了");
            Assert.That(duringPerSec, Is.GreaterThan(10),
                "推送模式下周期数据应持续到达，而不是写期间完全停止");
        }

        /// <summary>
        /// 验证「推送模式」这个前提：装置不等召唤就发，主站不召唤也能收到。
        /// </summary>
        /// <remarks>
        /// 这条用来固化认知：许继 103 与标准 FT1.2 的上送模型不同。
        /// 标准 FT1.2 下主站不召唤就什么都收不到。
        /// </remarks>
        [Test]
        public async Task 推送模式_主站不召唤也能收到数据()
        {
            var port = AllocatePort();

            await using var server = new Iec103Server(new Iec103Options().UseLinkParameters(l =>
                l.FramingCodecFactory = () => new XujiApduCodec()));
            await server.StartAsync(port);

            await using var client = new Iec103Client("127.0.0.1", port, new Iec103Options()
                .UseLinkParameters(l =>
                {
                    l.FramingCodecFactory = () => new XujiApduCodec();
                    l.MessageTimeoutMs = 3000;
                }));

            var received = 0;
            client.AsduReceived += (in Iec103AsduView v) =>
            {
                if (v.TypeId == TypeIds.Measurand) Interlocked.Increment(ref received);
            };

            await client.ConnectAsync();

            // 许继承载下服务端的 LinkEstablished 由「收到首帧」置位（无 STARTDT 主动握手），
            // BroadcastAsync 会跳过未建立的会话。先发一帧把链路激活。
            await client.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, Ca, Fun, XujiSettingInf.Read,
                new XujiSettingCommand(1, 0, 0, Array.Empty<XujiSettingValue>()),
                XujiCot.Positive));
            await Task.Delay(200);

            // 只让装置推，主站**不**发起任何召唤
            for (short i = 0; i < 5; i++)
            {
                await server.SendMeasurementAsync(1, 160, (byte)(i + 1), (short)(100 + i));
                await Task.Delay(20);
            }

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && Volatile.Read(ref received) < 5)
            {
                await Task.Delay(20);
            }

            Assert.That(Volatile.Read(ref received), Is.EqualTo(5),
                "推送模式下主站不召唤也应收到全部数据（标准 FT1.2 做不到）");
        }
    }
}