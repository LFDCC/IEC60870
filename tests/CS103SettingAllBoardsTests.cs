/*
 *  CS103SettingAllBoardsTests.cs
 *
 *  「一次读多块 CPU 板」的实现约束回归。
 *
 *  背景：CPU 板号在信息体首字节的高半字节，是**帧级**字段（整帧只有一处），
 *  每项定值只带「值 2B + 属性 1B」，没有自己的 CPU 字段。所以一帧装不下
 *  两块板的定值 —— 「全部板」只能用多条请求表达，不能用 CPU=15 一次要完。
 *
 *  覆盖：
 *  1. 多板读：每块板各发一条请求，结果按板号分开、互不混淆；
 *  2. 缺板跳过：装置没有的板（回 COT=21 否定）不出现在结果里，其余板照常；
 *  3. 单板请求帧的高半字节确实是该板号（证明没有退化成 CPU=15）。
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using cs103_private_ioa.Xuji;
using IEC60870.CS103;
using NUnit.Framework;

namespace IEC60870.Tests
{
    /// <summary>许继 103 定值「多块 CPU 板」读取。</summary>
    [TestFixture]
    public class CS103SettingAllBoardsTests
    {
        private const byte Fun = 178;

        private static readonly int Ca = new XujiCa(sector: 1, device: 1).ToCommonAddress();

        private static int AllocatePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static Iec103Client NewClient(int port)
            => new Iec103Client("127.0.0.1", port, new Iec103Options().UseLinkParameters(l =>
            {
                l.FramingCodecFactory = () => new XujiApduCodec();
                l.MessageTimeoutMs = 2000;
            }));

        /// <summary>起一套从站，按 (CPU 板 → 定值数组) 配表。</summary>
        private static async Task<(int Port, Iec103Server Server, SettingDevice Device)> StartAsync(
            params (byte Cpu, XujiSettingValue[] Values)[] boards)
        {
            var port = AllocatePort();

            var server = new Iec103Server(new Iec103Options().UseLinkParameters(l =>
                l.FramingCodecFactory = () => new XujiApduCodec()));

            var device = new SettingDevice(server, Fun);
            foreach (var (cpu, values) in boards)
            {
                device.SetTable(Ca, cpu, 0, values);
            }

            device.Attach();

            await server.StartAsync(port);
            return (port, server, device);
        }

        /// <summary>每块板的定值用板号做区分，便于断言没有串板。</summary>
        private static XujiSettingValue[] BoardValues(byte cpu, int count = 10)
            => Enumerable.Range(0, count)
                .Select(i => XujiSettingValue.Create(cpu * 1000 + i))
                .ToArray();

        // ── 多板读 ─────────────────────────────────────────────────────

        /// <summary>四块板都有定值：结果按板号分开，各自的项数与值都对得上。</summary>
        [Test]
        public async Task 多板读_按板号分开不串台()
        {
            var (port, server, _) = await StartAsync(
                (1, BoardValues(1)),
                (2, BoardValues(2)),
                (3, BoardValues(3)),
                (4, BoardValues(4)));
            await using var _s = server;

            await using var client = NewClient(port);
            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            var all = await settings.ReadAllBoardsAsync(new byte[] { 1, 2, 3, 4 }, zone: 0,
                timeoutMs: 8000);

            Assert.That(all.Keys, Is.EquivalentTo(new byte[] { 1, 2, 3, 4 }));

            for (byte cpu = 1; cpu <= 4; cpu++)
            {
                var expected = BoardValues(cpu);
                Assert.That(all[cpu], Is.EqualTo(expected),
                    $"CPU{cpu} 的定值应与本板数据逐项一致（串板会露出别板的板号前缀）");
            }
        }

        /// <summary>只读指定的两块板，不碰别的板。</summary>
        [Test]
        public async Task 多板读_只读请求的板()
        {
            var (port, server, _) = await StartAsync(
                (1, BoardValues(1)),
                (2, BoardValues(2)),
                (3, BoardValues(3)));
            await using var _s = server;

            await using var client = NewClient(port);
            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            var all = await settings.ReadAllBoardsAsync(new byte[] { 1, 3 }, zone: 0, timeoutMs: 8000);

            Assert.That(all.Keys, Is.EquivalentTo(new byte[] { 1, 3 }));
            Assert.That(all[1], Is.EqualTo(BoardValues(1)));
            Assert.That(all[3], Is.EqualTo(BoardValues(3)));
        }

        /// <summary>装置没有的板（回 COT=21）跳过，其余板照常返回。</summary>
        [Test]
        public async Task 多板读_缺板跳过其余照常()
        {
            // 装置只配了 CPU1
            var (port, server, _) = await StartAsync((1, BoardValues(1)));
            await using var _s = server;

            await using var client = NewClient(port);
            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            var all = await settings.ReadAllBoardsAsync(new byte[] { 1, 2, 3, 4 }, zone: 0,
                timeoutMs: 8000);

            Assert.That(all.Keys, Is.EquivalentTo(new byte[] { 1 }),
                "只有 CPU1 存在，其余板的否定应答应被跳过而不是抛异常");
            Assert.That(all[1], Is.EqualTo(BoardValues(1)));
        }

        /// <summary>一块板都没有时返回空表，不抛异常。</summary>
        [Test]
        public async Task 多板读_全都不存在返回空表()
        {
            var (port, server, _) = await StartAsync((1, BoardValues(1)));
            await using var _s = server;

            await using var client = NewClient(port);
            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            var all = await settings.ReadAllBoardsAsync(new byte[] { 2, 3 }, zone: 0, timeoutMs: 8000);

            Assert.That(all, Is.Empty);
        }

        /// <summary>空列表是调用方错误，直接拒绝而不是静默返回空表。</summary>
        [Test]
        public async Task 多板读_空板列表被拒绝()
        {
            var (port, server, _) = await StartAsync((1, BoardValues(1)));
            await using var _s = server;

            await using var client = NewClient(port);
            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            Assert.ThrowsAsync<ArgumentException>(
                async () => await settings.ReadAllBoardsAsync(Array.Empty<byte>(), zone: 0));
        }

        // ── 帧级证据：确实按板号发，没有退化成 CPU=15 ─────────────────

        /// <summary>
        /// 每条请求帧的信息体首字节高半字节必须是目标板号。
        /// 这一项直接固化「一条报文只能装一块板」的结构前提。
        /// </summary>
        [Test]
        public async Task 多板读_每帧高半字节是对应板号()
        {
            var (port, server, _) = await StartAsync(
                (1, BoardValues(1)),
                (2, BoardValues(2)),
                (3, BoardValues(3)),
                (4, BoardValues(4)));
            await using var _s = server;

            var packedFirstBytes = new List<byte>();
            server.AsduReceived += (IIec103Session session, in Iec103AsduView view) =>
            {
                if (view.TypeId == XujiTypeIds.SettingCommand && view.Inf == XujiSettingInf.Read)
                {
                    // 信息体首字节 = CPU板(高半字节) | 定值区(低半字节)
                    var data = view.Data;
                    if (data.Length > 0)
                    {
                        lock (packedFirstBytes)
                        {
                            packedFirstBytes.Add(data[0]);
                        }
                    }
                }
            };

            await using var client = NewClient(port);
            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            await settings.ReadAllBoardsAsync(new byte[] { 1, 2, 3, 4 }, zone: 0, timeoutMs: 8000);

            Assert.That(packedFirstBytes, Has.Count.EqualTo(4),
                "四块板应发出四条独立的读请求（一帧装不下两块板的定值）");

            var cpus = packedFirstBytes.Select(b => (byte)(b >> 4)).ToArray();
            Assert.That(cpus, Is.EquivalentTo(new byte[] { 1, 2, 3, 4 }),
                "高半字节应是各板板号，不能是 15（CPU=15 的『全部』语义无规约依据）");

            var zones = packedFirstBytes.Select(b => (byte)(b & 0x0F)).Distinct().ToArray();
            Assert.That(zones, Is.EqualTo(new byte[] { 0 }),
                "低半字节应是请求的定值区号，四条请求一致");
        }

        // ── 与单板读等价 ───────────────────────────────────────────────

        /// <summary>多板读里某一板的结果，必须与单独调 ReadAsync 完全一致。</summary>
        [Test]
        public async Task 多板读_单板结果与ReadAsync一致()
        {
            var (port, server, _) = await StartAsync(
                (1, BoardValues(1)),
                (2, BoardValues(2)));
            await using var _s = server;

            await using var client = NewClient(port);
            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            var single = await settings.ReadAsync(2, zone: 0, timeoutMs: 8000);
            var all = await settings.ReadAllBoardsAsync(new byte[] { 1, 2 }, zone: 0, timeoutMs: 8000);

            Assert.That(all[2], Is.EqualTo(single));
        }
    }
}
