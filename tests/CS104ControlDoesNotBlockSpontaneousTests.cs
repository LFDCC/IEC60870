/*
 *  CS104ControlDoesNotBlockSpontaneousTests.cs
 *
 *  验证：执行控制命令时，从站周期上送的遥信遥测是否会受阻。
 *
 *  这是现场最关心的问题之一——如果控制命令会卡住数据上送，那监控画面在遥控
 *  期间就会「冻住」。本测试持续推周期数据，同时连续发控制命令，统计上送
 *  吞吐有没有掉下来。
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using IEC60870.Core;
using IEC60870.CS104;
using NUnit.Framework;

namespace IEC60870.Tests
{
    /// <summary>控制命令与周期上送的并发行为。</summary>
    [TestFixture]
    public class CS104ControlDoesNotBlockSpontaneousTests
    {
        private const int Ca = 1;

        private Iec104Server _server;
        private Iec104Client _client;
        private int _periodicReceived;
        private int _commandConfirmed;

        private static int AllocatePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        [SetUp]
        public async Task SetUp()
        {
            _periodicReceived = 0;
            _commandConfirmed = 0;

            var port = AllocatePort();

            _server = new Iec104Server();
            _server.AsduReceived += OnServerAsdu;
            await _server.StartAsync(port);

            _client = new Iec104Client("127.0.0.1", port)
            {
                CommandConfirmationTimeout = TimeSpan.FromSeconds(10)
            };

            // 统计客户端收到的周期帧
            _client.AsduReceived += (in AsduView v) =>
            {
                if (v.Cot == CauseOfTransmission.PERIODIC)
                {
                    Interlocked.Increment(ref _periodicReceived);
                }
            };

            await _client.ConnectAsync();
        }

        [TearDown]
        public async Task TearDown()
        {
            try
            {
                await _client.DisconnectAsync();
            }
            catch { /* ignore */ }

            try
            {
                _server.Dispose();
            }
            catch { /* ignore */ }
        }

        private void OnServerAsdu(Iec104Session session, in AsduView a)
        {
            if (a.Cot != CauseOfTransmission.ACTIVATION || a.TypeId != TypeID.C_SC_NA_1)
            {
                return;
            }

            SingleCommand command;
            try
            {
                command = a.GetElement(0) as SingleCommand;
            }
            catch (Exception)
            {
                return;
            }

            if (command is null)
            {
                return;
            }

            var ca = a.Ca;
            var ioa = command.ObjectAddress;
            var select = command.Select;
            var state = command.State;
            var qu = command.QU;

            _ = Task.Run(async () =>
            {
                var con = new ASDU(_server.Parameters, CauseOfTransmission.ACTIVATION_CON,
                    isTest: false, isNegative: false, oa: 0, ca: ca, isSequence: false);
                con.AddInformationObject(new SingleCommand(ioa, state, select, qu));
                try
                {
                    await session.SendAsync(con);
                }
                catch { /* ignore */ }
            });
        }

        /// <summary>按固定间隔推周期量测，返回后台任务。</summary>
        private async Task PumpPeriodicAsync(CancellationToken ct, int intervalMs)
        {
            var ioa = 100;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var asdu = new ASDU(_server.Parameters, CauseOfTransmission.PERIODIC,
                        isTest: false, isNegative: false, oa: 0, ca: Ca, isSequence: false);
                    asdu.AddInformationObject(
                        new MeasuredValueShort(ioa++, 1.0f, QualityDescriptor.VALID()));
                    await _server.BroadcastAsync(asdu);
                }
                catch
                {
                    break;
                }

                try
                {
                    await Task.Delay(intervalMs, ct);
                }
                catch
                {
                    break;
                }
            }
        }

        /// <summary>
        /// 连续发控制命令期间，周期上送的吞吐不应显著下降。
        /// </summary>
        /// <remarks>
        /// 基线阶段只推数据；命令阶段边推数据边连续发遥控。两段的周期上送
        /// 到达速率应当接近 —— 差距大说明控制路径把接收/上送卡住了。
        /// </remarks>
        [Test]
        public async Task 控制命令不应阻塞周期上送()
        {
            const int intervalMs = 10;
            const int warmupMs = 400;
            const int baselineMs = 1500;
            const int commandMs = 1500;

            using var cts = new CancellationTokenSource();
            var pump = PumpPeriodicAsync(cts.Token, intervalMs);

            // 预热：等链路、定时器稳定
            await Task.Delay(warmupMs);

            // ── 基线：只推数据 ──
            var baselineStart = Interlocked.Exchange(ref _periodicReceived, 0);
            var sw = Stopwatch.StartNew();
            await Task.Delay(baselineMs);
            sw.Stop();
            var baseline = Volatile.Read(ref _periodicReceived);
            var baselinePerSec = baseline / sw.Elapsed.TotalSeconds;

            // ── 命令阶段：边推数据边连续发遥控 ──
            Interlocked.Exchange(ref _periodicReceived, 0);
            var commands = 0;
            sw.Restart();
            var deadline = TimeSpan.FromMilliseconds(commandMs);

            while (sw.Elapsed < deadline)
            {
                var ioa = 2000 + (commands % 500);
                await _client.SendControlCommandAndWaitAsync(
                    CauseOfTransmission.ACTIVATION, Ca,
                    new SingleCommand(ioa, command: (commands & 1) == 0, selectCommand: false, qu: 0));
                commands++;
            }

            sw.Stop();
            var during = Volatile.Read(ref _periodicReceived);
            var duringPerSec = during / sw.Elapsed.TotalSeconds;

            cts.Cancel();
            try
            {
                await pump;
            }
            catch { /* ignore */ }

            Console.WriteLine($"[统计] 基线 {baselinePerSec:F1} 帧/s（{baseline} 帧 / {baselineMs}ms）");
            Console.WriteLine($"[统计] 命令期 {duringPerSec:F1} 帧/s（{during} 帧 / {sw.Elapsed.TotalMilliseconds:F0}ms）"
                + $"，期间完成 {commands} 条遥控");

            Assert.That(commands, Is.GreaterThan(10), "前置条件：命令阶段应完成足够多的遥控");

            // 允许 30% 波动（测试机负载噪声）；掉一半以上就说明被阻塞了
            var ratio = duringPerSec / baselinePerSec;
            Assert.That(ratio, Is.GreaterThan(0.7),
                $"控制命令期间周期上送从 {baselinePerSec:F1} 掉到 {duringPerSec:F1} 帧/s"
                + $"（保留 {ratio:P0}）—— 控制路径阻塞了数据上送");
        }

        /// <summary>
        /// 控制命令本身的往返耗时不应因周期上送而显著恶化。
        /// </summary>
        /// <remarks>
        /// 反向验证：数据流量大时，控制命令的 RTT 仍应保持毫秒级。
        /// 若因为等不到发送窗口而排队，RTT 会明显拉长。
        /// </remarks>
        [Test]
        public async Task 周期上送繁忙时控制命令RTT仍为毫秒级()
        {
            using var cts = new CancellationTokenSource();
            var pump = PumpPeriodicAsync(cts.Token, 5); // 更密

            await Task.Delay(400);

            var samples = new List<double>();
            for (var i = 0; i < 50; i++)
            {
                var sw = Stopwatch.StartNew();
                await _client.SendControlCommandAndWaitAsync(
                    CauseOfTransmission.ACTIVATION, Ca,
                    new SingleCommand(3000 + i, command: (i & 1) == 0, selectCommand: false, qu: 0));
                sw.Stop();
                samples.Add(sw.Elapsed.TotalMilliseconds);
            }

            cts.Cancel();
            try
            {
                await pump;
            }
            catch { /* ignore */ }

            samples.Sort();
            var median = samples[samples.Count / 2];
            var p95 = samples[(int)(samples.Count * 0.95)];

            Console.WriteLine($"[统计] 周期上送 5ms/帧 下的控制命令 RTT：中位 {median:F2}ms，P95 {p95:F2}ms");

            Assert.That(p95, Is.LessThan(200),
                $"控制命令 P95 RTT = {p95:F1}ms，在周期上送繁忙时明显变慢（是否互相阻塞？）");
        }
    }
}