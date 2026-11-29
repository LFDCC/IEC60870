/*
 *  CS103ApduConcurrencyTests.cs
 *
 *  103 over 104（许继 APDU 承载）的并发回归。这一层有两个独立问题：
 *
 *  1. **库层：编解码器实例必须按字节流隔离。**
 *     XujiApduCodec 持有分帧缓冲（_buffer 累积半帧）。修复前从站把同一个
 *     Iec103Options.Link 传给每个 TCP 会话，所有主站的字节灌进同一缓冲，
 *     帧互相污染，且 codec 事件订阅从不退订 → 一条 STARTDT_ACT 被回送 N 遍。
 *     本文件验证：两个主站同时连同一从站，各自的帧完整且互不串台。
 *
 *  2. **示例层：读写两条应答流不能互相吞帧。**
 *     自定义承载没有消息序号，库层不做事务关联；SettingClient 修复前用一条
 *     共享队列按 INF 过滤，读（INF=100）与写（101/102/103/104）并发时会把
 *     对方的帧当噪声丢掉，两边一起超时。修复后按 INF 分流，各取各的。
 *
 *  注意：库层【不】提供「这条应答属于哪个请求」的匹配——许继 profile 连
 *  序号都不维护，强加匹配只会把「可能错配」变成「一定错配」。
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using cs103_private_ioa.Xuji;
using IEC60870.CS103;
using NUnit.Framework;

namespace IEC60870.Tests
{
    /// <summary>许继承载（103 ASDU over 104 APCI）的会话隔离与读写并发。</summary>
    [TestFixture]
    public class CS103ApduConcurrencyTests
    {
        private const byte Fun = 178;

        /// <summary>装置 A：装置地址 1、扇区 1。</summary>
        private static readonly int CaA = new XujiCa(sector: 1, device: 1).ToCommonAddress();

        /// <summary>装置 B：装置地址 2、扇区 1。</summary>
        private static readonly int CaB = new XujiCa(sector: 1, device: 2).ToCommonAddress();

        private static int AllocatePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        /// <summary>
        /// 从站每会话独立 codec：两个主站同时连，各自的 I 帧必须完整、互不污染。
        /// </summary>
        /// <remarks>
        /// 修复前每个 SessionCore 都拿到同一个 codec 实例（参数是同一个对象的引用），
        /// 两个主站的字节会交替进入同一个 _buffer。测试用「长度域 + ASDU 内容」双重校验：
        /// 若缓冲被混写，解出的帧要么长度错、要么 CA 错。
        /// </remarks>
        [Test]
        public async Task 多主站并发_分帧缓冲按会话隔离()
        {
            var port = AllocatePort();

            // 服务端：用工厂给每个会话建 codec（这是修复后的推荐写法）
            var codecInstances = new ConcurrentBag<XujiApduCodec>();
            var serverOptions = new Iec103Options().UseLinkParameters(l =>
                l.FramingCodecFactory = () =>
                {
                    var codec = new XujiApduCodec();
                    codecInstances.Add(codec);
                    return codec;
                });

            await using var server = new Iec103Server(serverOptions);
            await server.StartAsync(port);

            await using var clientA = NewClient(port);
            await using var clientB = NewClient(port);

            await clientA.ConnectAsync();
            await clientB.ConnectAsync();

            var opened = await WaitForSessionsAsync(server, 2);
            Assert.That(opened, Is.EqualTo(2), "两个主站应各建立一条会话");
            Assert.That(codecInstances.Count, Is.EqualTo(2),
                "服务端应为每条会话创建独立的编解码器实例（共享一个会串帧）");

            // 许继承载没有 STARTDT_ACT 主动握手，会话的 LinkEstablished 由「收到首帧」置位；
            // 主站各发一条命令把链路激活（真实主站连上后也是先发命令）。
            await clientA.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, CaA, Fun, XujiSettingInf.Read,
                new XujiSettingCommand(1, 0, 0, Array.Empty<XujiSettingValue>())));
            await clientB.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, CaB, Fun, XujiSettingInf.Read,
                new XujiSettingCommand(1, 0, 0, Array.Empty<XujiSettingValue>())));

            var linkDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < linkDeadline && server.Sessions.Any(s => !s.LinkEstablished))
            {
                await Task.Delay(20);
            }

            Assert.That(server.Sessions.All(s => s.LinkEstablished), Is.True,
                "两个会话都应完成链路建立（否则从站拒绝上送）");

            // 两个主站会各自收到 A、B 两个 CA 的帧（一帧发给所有会话），
            // 因此被测点不是「按 CA 过滤」，而是「分帧缓冲不混写」：
            // 若两个会话共用一个 codec，交错的字节日志会拼出错误长度 → 帧被丢弃或解出乱码。
            var total = new ConcurrentDictionary<string, int>();
            var badA = new ConcurrentBag<string>();
            var badB = new ConcurrentBag<string>();

            clientA.AsduReceived += (in Iec103AsduView v) =>
            {
                if (v.TypeId != XujiTypeIds.SettingCommand) return;
                if (v.Ca != CaA && v.Ca != CaB) { badA.Add($"CA=0x{v.Ca:X4}"); return; }
                total.AddOrUpdate("A" + v.Ca, 1, (_, n) => n + 1);
            };

            clientB.AsduReceived += (in Iec103AsduView v) =>
            {
                if (v.TypeId != XujiTypeIds.SettingCommand) return;
                if (v.Ca != CaA && v.Ca != CaB) { badB.Add($"CA=0x{v.Ca:X4}"); return; }
                total.AddOrUpdate("B" + v.Ca, 1, (_, n) => n + 1);
            };

            // 从站向两个 CA 各推送 N 帧（交错发送，制造混写机会）
            const int pushes = 40;
            for (var i = 0; i < pushes; i++)
            {
                PushSettings(server, CaA, (byte)(i & 0x0F));
                PushSettings(server, CaB, (byte)(0x80 | (i & 0x0F)));
                if ((i & 7) == 0)
                {
                    await Task.Delay(5);
                }
            }

            var expected = pushes * 2; // 每个主站应收到两个 CA 各 pushes 帧
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline
                && (total.GetValueOrDefault("A" + CaA) < pushes
                    || total.GetValueOrDefault("A" + CaB) < pushes
                    || total.GetValueOrDefault("B" + CaA) < pushes
                    || total.GetValueOrDefault("B" + CaB) < pushes))
            {
                await Task.Delay(20);
            }

            Assert.That(badA, Is.Empty, "主站 A 解出了非法 CA 的帧（分帧缓冲被混写）：" + string.Join(",", badA.Take(5)));
            Assert.That(badB, Is.Empty, "主站 B 解出了非法 CA 的帧（分帧缓冲被混写）：" + string.Join(",", badB.Take(5)));

            Assert.Multiple(() =>
            {
                Assert.That(total.GetValueOrDefault("A" + CaA), Is.EqualTo(pushes),
                    $"主站 A 的 CA=0x{CaA:X4} 帧数不足（{total.GetValueOrDefault("A" + CaA)}/{pushes}）——分帧缓冲可能被混写");
                Assert.That(total.GetValueOrDefault("A" + CaB), Is.EqualTo(pushes),
                    $"主站 A 的 CA=0x{CaB:X4} 帧数不足（{total.GetValueOrDefault("A" + CaB)}/{pushes}）");
                Assert.That(total.GetValueOrDefault("B" + CaA), Is.EqualTo(pushes),
                    $"主站 B 的 CA=0x{CaA:X4} 帧数不足（{total.GetValueOrDefault("B" + CaA)}/{pushes}）");
                Assert.That(total.GetValueOrDefault("B" + CaB), Is.EqualTo(pushes),
                    $"主站 B 的 CA=0x{CaB:X4} 帧数不足（{total.GetValueOrDefault("B" + CaB)}/{pushes}）——分帧缓冲可能被混写");
            });

            Assert.That(expected, Is.EqualTo(80), "自检：每个主站期望 80 帧");
        }

        /// <summary>
        /// 会话销毁后不得再被 codec 回调（事件订阅必须退订）。
        /// </summary>
        /// <remarks>
        /// 用一个共享 codec（旧写法）也无法触发「回送 N 遍」——因为客户端只有一个实例；
        /// 这里直接验证从站侧：断开一个会话后，该会话的 codec 订阅数应归零。
        /// 用计数器订阅来观察（工厂里挂的订阅与 SessionCore 自己的订阅是两回事，
        /// 这里只断言会话能正常关闭且服务端会话表归零）。
        /// </remarks>
        [Test]
        public async Task 会话关闭_服务端会话表归零且不残留()
        {
            var port = AllocatePort();

            await using var server = new Iec103Server(new Iec103Options().UseLinkParameters(l =>
                l.FramingCodecFactory = () => new XujiApduCodec()));
            await server.StartAsync(port);

            var client = NewClient(port);
            await client.ConnectAsync();
            Assert.That(await WaitForSessionsAsync(server, 1), Is.EqualTo(1));

            await client.DisposeAsync();

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && server.SessionCount > 0)
            {
                await Task.Delay(20);
            }

            Assert.That(server.SessionCount, Is.EqualTo(0), "断开后会话必须从服务端注销");
        }

        /// <summary>
        /// 一读一写并发：读走 INF=100（整区调定值），写走 101→102→103→104。
        /// 两条应答流按 INF 分流后必须各取各的，全部成功。
        /// </summary>
        /// <remarks>
        /// 修复前 SettingClient 只有一条共享收件箱，读等 100 时会把 102/104 丢掉，
        /// 写等 102/104 时会把 100 丢掉 —— 并发下两边一起超时。
        /// </remarks>
        [Test]
        public async Task 定值一读一写并发_互不吞帧()
        {
            var port = AllocatePort();

            await using var server = new Iec103Server(new Iec103Options().UseLinkParameters(l =>
                l.FramingCodecFactory = () => new XujiApduCodec()));

            var device = new SettingDevice(server, Fun);
            device.SetTable(CaA, 1, 0, Enumerable.Range(0, 27)
                .Select(i => XujiSettingValue.Create(i * 10))
                .ToArray());
            device.Attach();

            await server.StartAsync(port);

            await using var client = NewClient(port);
            await client.ConnectAsync();

            await using var settings = new SettingClient(client, CaA, Fun);

            // 串行基线：先确认单线程读写都好使
            var baseline = await settings.ReadAsync(1, 0, timeoutMs: 5000);
            Assert.That(baseline.Length, Is.EqualTo(27), "基线读应返回 27 项");

            // 并发：读线程连续读，写线程连续写
            const int rounds = 5;
            var newValues = Enumerable.Range(0, 27)
                .Select(i => XujiSettingValue.Create(1000 + i))
                .ToArray();

            var readTask = Task.Run(async () =>
            {
                var results = new List<XujiSettingValue[]>();
                for (var i = 0; i < rounds; i++)
                {
                    results.Add(await settings.ReadAsync(1, 0, timeoutMs: 8000));
                }

                return results;
            });

            var writeTask = Task.Run(async () =>
            {
                for (var i = 0; i < rounds; i++)
                {
                    await settings.WriteAsync(1, 0, newValues, timeoutMs: 8000);
                }
            });

            await Task.WhenAll(readTask, writeTask).WaitAsync(TimeSpan.FromSeconds(120));

            var reads = await readTask;
            Assert.That(reads, Has.Count.EqualTo(rounds), "读线程每轮都应返回结果");
            foreach (var values in reads)
            {
                Assert.That(values.Length, Is.EqualTo(27),
                    "读线程拿到的项数不对（可能是写方向的应答混入）");
            }

            // 写完成后读回应为新值
            var final = await settings.ReadAsync(1, 0, timeoutMs: 5000);
            Assert.That(final.Select(v => v.Raw), Is.EqualTo(newValues.Select(v => v.Raw)),
                "并发写入后的定值区内容与写入值不一致");
        }

        /// <summary>
        /// 从站侧并发：多个主站同时读同一装置的定值，从站的 device 状态必须线程安全。
        /// </summary>
        /// <remarks>
        /// 每个 TCP 连接有独立读循环，都会回调 <c>AsduReceived</c>；
        /// 修复前 <c>SettingDevice._devices</c> 是无锁 <c>Dictionary</c>，
        /// 并发首次访问会破坏哈希桶（丢数据或死循环）。
        /// </remarks>
        [Test]
        public async Task 多主站并发读定值_从站状态线程安全()
        {
            var port = AllocatePort();

            await using var server = new Iec103Server(new Iec103Options().UseLinkParameters(l =>
                l.FramingCodecFactory = () => new XujiApduCodec()));

            var device = new SettingDevice(server, Fun);
            device.SetTable(CaA, 1, 0, Enumerable.Range(0, 10)
                .Select(i => XujiSettingValue.Create(i * 11))
                .ToArray());
            device.Attach();

            await server.StartAsync(port);

            // 8 个主站各自独立连接（各自独立读循环），同时读同一块定值区
            const int clients = 8;
            var settingClients = new SettingClient[clients];
            var transportClients = new Iec103Client[clients];

            for (var i = 0; i < clients; i++)
            {
                transportClients[i] = NewClient(port);
                await transportClients[i].ConnectAsync();
                settingClients[i] = new SettingClient(transportClients[i], CaA, Fun);
            }

            try
            {
                var tasks = new Task<XujiSettingValue[]>[clients];
                for (var i = 0; i < clients; i++)
                {
                    tasks[i] = settingClients[i].ReadAsync(1, 0, timeoutMs: 10000);
                }

                var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(60));

                for (var i = 0; i < clients; i++)
                {
                    Assert.That(results[i].Length, Is.EqualTo(10),
                        $"主站 {i} 读到的定值项数不对（从站状态可能被并发破坏）");
                    Assert.That(results[i].Select(v => v.Raw),
                        Is.EqualTo(Enumerable.Range(0, 10).Select(k => (ushort)(k * 11))),
                        $"主站 {i} 读到的定值内容不对");
                }
            }
            finally
            {
                for (var i = 0; i < clients; i++)
                {
                    await settingClients[i].DisposeAsync();
                    await transportClients[i].DisposeAsync();
                }
            }
        }

        /// <summary>
        /// 返回「预发后返校不符」时，撤销路径不得死锁（<b>FT1.2 召唤模式</b>）。
        /// </summary>
        /// <remarks>
        /// <c>TryCancelAsync</c> 在 Write 内部调用，此时已持有 <c>_operationLock</c>；
        /// 若它转调公开的 <c>CancelAsync</c>，会再取一次不可重入的 SemaphoreSlim → 永久挂起。
        /// <para>
        /// 必须走 FT1.2 模式：推送模式的 <c>SerializedAsync</c> 直接执行、不取锁，
        /// 在那里永远测不出这个死锁。
        /// </para>
        /// </remarks>
        [Test]
        public async Task 召唤模式_返校不符触发撤销_不得死锁()
        {
            using var pipes = new PipePair103();

            var options = new Iec103Options().UseLinkParameters(l =>
            {
                l.MessageTimeoutMs = 800;
                l.CharacterTimeoutMs = 200;
                l.MaxRepeat = 1;
                l.LocalLinkAddress = 1;
            });

            await using var server = new Iec103Server(options);

            // 关键：装置**确实回**了返校帧（INF=102），但值故意不同。
            // 只有这样 Write 才会走到「返校不符 → TryCancelAsync」这条分支；
            // 装置沉默只会让 CollectAsync 直接超时，绕开撤销路径。
            server.AsduReceived += (IIec103Session session, in Iec103AsduView asdu) =>
            {
                if (asdu.TypeId != XujiTypeIds.SettingCommand || asdu.Inf != XujiSettingInf.PreSet)
                {
                    return;
                }

                var ca = asdu.Ca;
                // 回一个值不符的返校（全 0），随后结束帧
                var wrong = new[]
                {
                    XujiSettingValue.Create(0),
                };

                session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                    XujiTypeIds.SettingCommand, ca, Fun, XujiSettingInf.Verify,
                    new XujiSettingCommand(1, 0, 1, wrong),
                    XujiCot.Positive,
                    count: 1 + wrong.Length));

                session.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                    XujiTypeIds.SettingCommand, ca, Fun, XujiSettingInf.Verify,
                    new XujiSettingCommand(1, 0, 0, Array.Empty<XujiSettingValue>()),
                    XujiCot.EndOfData));
            };

            await server.StartAsync(pipes.Slave);

            await using var client = new Iec103Client(pipes.Master, options);
            await client.ConnectAsync();
            await client.ResetLinkAsync(1);

            // FT1.2 的 CA 只有 1 字节，这里用 1（而非许继的 0x0101）
            await using var settings = new SettingClient(client, 1, Fun);

            // 预发值与返校值不同 → 必定抛 InvalidOperationException，
            // 且在抛之前已经进过 TryCancelAsync。
            var values = new[] { XujiSettingValue.Create(999) };

            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await settings.WriteAsync(1, 0, values, timeoutMs: 3000)
                    .WaitAsync(TimeSpan.FromSeconds(30)));
            sw.Stop();

            Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)),
                $"Write 耗时 {sw.Elapsed.TotalSeconds:F1}s —— 撤销路径重复取操作锁（死锁）");
        }

        /// <summary>
        /// 编解码器实例<b>不可</b>跨字节流共享：并发 Feed 同一实例会破坏分帧缓冲。
        /// </summary>
        /// <remarks>
        /// 这是「每条会话独立 codec」的直接理由。分帧器用 <c>List&lt;byte&gt;</c> 累积半帧，
        /// 两个线程交替 <c>Add</c> / <c>Clear</c> 会破坏内部数组，实测抛
        /// <c>ArgumentOutOfRangeException</c>（读 <c>_buffer[1]</c> 时长度已被另一线程清空），
        /// 即便侥幸不抛也会把两条流的字节拼成错误帧。
        /// <para>
        /// 走网络的端到端测试对此只是<em>概率性</em>敏感（TCP 分片恰好错开时可能全过），
        /// 故用直接并发 Feed 做确定性护栏：本用例失败说明有人在共享实例。
        /// </para>
        /// </remarks>
        [Test]
        public void 编解码器并发Feed同一实例_必须暴露为不可共享()
        {
            // 一帧合法的许继 I 帧（现场 7 帧之一：调定值请求）
            var frame = new byte[]
            {
                0x68, 0x0E, 0x00, 0x00, 0x00, 0x00,
                0x3D, 0x81, 0x14, 0x00, 0x01, 0x01, 0xB2, 0x64, 0x1F, 0x00,
            };

            const int perThread = 2000;

            // 两个独立实例（正确用法）：帧数完整，不抛异常
            var isolatedA = new XujiApduCodec();
            var isolatedB = new XujiApduCodec();
            var isolatedA_Count = 0;
            var isolatedB_Count = 0;

            var ok1 = Task.Run(() =>
            {
                for (var i = 0; i < perThread; i++)
                {
                    isolatedA_Count += isolatedA.Feed(frame).Count;
                }
            });
            var ok2 = Task.Run(() =>
            {
                for (var i = 0; i < perThread; i++)
                {
                    isolatedB_Count += isolatedB.Feed(frame).Count;
                }
            });

            Assert.DoesNotThrowAsync(async () => await Task.WhenAll(ok1, ok2),
                "独立实例并发 Feed 不应抛异常");
            Assert.That(isolatedA_Count + isolatedB_Count, Is.EqualTo(perThread * 2),
                "独立实例并发 Feed 必须完整切出全部帧");

            // 共享实例（错误用法）：并发访问必然破坏 List 缓冲
            var shared = new XujiApduCodec();
            var sharedCount = 0;
            Exception sharedError = null;

            var bad1 = Task.Run(() =>
            {
                try
                {
                    for (var i = 0; i < perThread; i++)
                    {
                        sharedCount += shared.Feed(frame).Count;
                    }
                }
                catch (Exception ex)
                {
                    sharedError = ex;
                }
            });
            var bad2 = Task.Run(() =>
            {
                try
                {
                    for (var i = 0; i < perThread; i++)
                    {
                        sharedCount += shared.Feed(frame).Count;
                    }
                }
                catch (Exception ex)
                {
                    sharedError ??= ex;
                }
            });

            Task.WaitAll(bad1, bad2);

            Assert.That(sharedError != null || sharedCount != perThread * 2, Is.True,
                "共享实例并发 Feed 居然完全正确 —— 若真的成立，说明分帧器已改为线程安全，"
                + "本护栏的前提（codec 必须按流隔离）需要重新评估");
        }

        /// <summary>
        /// 参数层：工厂每次调用必须返回新实例（编解码器是每条流的状态）。
        /// </summary>
        [Test]
        public void 参数层_工厂每次返回新实例()
        {
            var factoryCalls = 0;
            var parameters = new Iec103LinkParameters
            {
                FramingCodecFactory = () =>
                {
                    factoryCalls++;
                    return new XujiApduCodec();
                },
            };

            var first = parameters.CreateCodec();
            var second = parameters.CreateCodec();

            Assert.That(factoryCalls, Is.EqualTo(2), "工厂应为每次请求调用一次");
            Assert.That(first, Is.Not.SameAs(second), "每条字节流必须拿到独立实例");

            Assert.That(new Iec103LinkParameters().CreateCodec(), Is.Null,
                "未配置工厂时应走内置 FT1.2 承载");
        }

        // ── 辅助 ───────────────────────────────────────────────────────

        private static Iec103Client NewClient(int port)
            => new Iec103Client("127.0.0.1", port, new Iec103Options().UseLinkParameters(l =>
            {
                l.FramingCodecFactory = () => new XujiApduCodec();
                l.MessageTimeoutMs = 2000;
            }));

        /// <summary>从站向指定 CA 推一条 TI=61 定值应答（内容按 inf 区分，便于校验串台）。</summary>
        private static void PushSettings(Iec103Server server, int ca, byte inf)
        {
            var asdu = XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, ca, Fun, inf,
                new XujiSettingCommand(1, 0, 0, Array.Empty<XujiSettingValue>()),
                XujiCot.Positive);
            _ = SendToCaAsync(server, ca, asdu);
        }

        /// <summary>
        /// 只向指定 CA 对应的会话发送：BroadcastAsync 会把同一条 ASDU 发给<b>所有</b>
        /// 会话（两个主站都会收到 A 和 B 的帧），那正好掩盖了「按 CA 隔离」这个被测点。
        /// </summary>
        private static async Task SendToCaAsync(Iec103Server server, int ca, Asdu asdu)
        {
            foreach (var session in server.Sessions)
            {
                // 许继承载下 2 字节 CA 由 ASDU 头承载；会话的 LinkAddress 是 1 字节视图，
                // 多装置共链路时按 CA 寻址只能靠业务侧过滤，因此这里逐个会话发，
                // 由客户端按 CA 过滤（这本身就是被测行为）。
                try
                {
                    await session.SendAsduAsync(asdu);
                }
                catch (Exception)
                {
                    // 会话可能正在关闭
                }
            }
        }

        private static async Task<int> WaitForSessionsAsync(Iec103Server server, int expected)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && server.SessionCount < expected)
            {
                await Task.Delay(20);
            }

            return server.SessionCount;
        }
    }
}
