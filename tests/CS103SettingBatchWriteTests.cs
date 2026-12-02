/*
 *  CS103SettingBatchWriteTests.cs
 *
 *  许继 103 定值「批量下发」（表26/27/28，INF=101→102→103→104）回归。
 *
 *  与「单项修改」（表29/30，INF=107→108→109→110）是两条独立通道，判别字段是 INF：
 *  只改 1 项但走 INF=101 仍然是整区语义，两者不能混为一谈。
 *
 *  覆盖：
 *  1. 整区下发后回读一致；
 *  2. 整区超过单帧上限时自动分帧（定值序号按本帧首项位置递增）；
 *  3. 序号越界时装置整体否定，不做部分落盘。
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
    /// <summary>许继 103 批量定值下发。</summary>
    [TestFixture]
    public class CS103SettingBatchWriteTests
    {
        private const byte Fun = 178;

        /// <summary>装置 A：装置地址 1、扇区 1。</summary>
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

        /// <summary>起一套「从站 + 装置模拟」，返回端口。</summary>
        private static async Task<(int Port, Iec103Server Server, SettingDevice Device)> StartAsync(
            XujiSettingValue[] zone0)
        {
            var port = AllocatePort();

            var server = new Iec103Server(new Iec103Options().UseLinkParameters(l =>
                l.FramingCodecFactory = () => new XujiApduCodec()));

            var device = new SettingDevice(server, Fun);
            device.SetTable(Ca, 1, 0, zone0);
            device.Attach();

            await server.StartAsync(port);
            return (port, server, device);
        }

        /// <summary>整区下发后回读必须与写入值逐项一致。</summary>
        [Test]
        public async Task 批量下发_整区回读一致()
        {
            var initial = Enumerable.Range(0, 27)
                .Select(i => XujiSettingValue.Create(i * 10))
                .ToArray();

            var (port, server, _) = await StartAsync(initial);
            await using var _s = server;

            await using var client = NewClient(port);
            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            var target = initial
                .Select(v => new XujiSettingValue((ushort)(v.Raw + 1), v.ScaleCode, v.IsData))
                .ToArray();

            await settings.WriteAsync(1, 0, target, timeoutMs: 8000);

            var after = await settings.ReadAsync(1, 0, timeoutMs: 5000);
            Assert.That(after.Select(v => v.Raw), Is.EqualTo(target.Select(v => v.Raw)),
                "批量下发后回读与写入值不一致");
        }

        /// <summary>
        /// 整区超过单帧上限（<see cref="SettingClient.MaxValuesPerFrame"/>）时必须自动分帧。
        /// </summary>
        /// <remarks>
        /// 一帧最多带 64 项（再多 APDU 长度域就放不下）。分帧后每帧的定值序号必须是
        /// 「本帧首项在区内的 0 基位置」（0 / 64 / 128 …），都填 0 或被写成 1 会让
        /// 装置把整区整体错位。
        /// </remarks>
        [Test]
        public async Task 批量下发_超过单帧上限_自动分帧且不串位()
        {
            const int count = 140; // 64 + 64 + 12 → 三帧

            var initial = Enumerable.Range(0, count)
                .Select(i => XujiSettingValue.Create(i))
                .ToArray();

            var (port, server, _) = await StartAsync(initial);
            await using var _s = server;

            await using var client = NewClient(port);
            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            var target = initial
                .Select(v => new XujiSettingValue((ushort)(v.Raw + 500), v.ScaleCode, v.IsData))
                .ToArray();

            await settings.WriteAsync(1, 0, target, timeoutMs: 15000);

            var after = await settings.ReadAsync(1, 0, timeoutMs: 8000);

            Assert.That(after.Length, Is.EqualTo(count), "分帧下发后项数不对");
            Assert.That(after.Select(v => v.Raw), Is.EqualTo(target.Select(v => v.Raw)),
                "分帧下发出现错位（每帧的定值序号不对）");
        }

        /// <summary>
        /// 序号越界（写的项数超过区的实际项数）时装置必须整体否定，不能部分落盘。
        /// </summary>
        [Test]
        public async Task 批量下发_序号越界_整体否定不留半截()
        {
            const int actual = 10;
            var initial = Enumerable.Range(0, actual)
                .Select(i => XujiSettingValue.Create(i))
                .ToArray();

            var (port, server, _) = await StartAsync(initial);
            await using var _s = server;

            await using var client = NewClient(port);
            await client.ConnectAsync();
            await using var settings = new SettingClient(client, Ca, Fun);

            // 区内只有 10 项，却下发 20 项
            var tooMany = Enumerable.Range(0, 20)
                .Select(i => XujiSettingValue.Create(9000 + i))
                .ToArray();

            Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await settings.WriteAsync(1, 0, tooMany, timeoutMs: 8000),
                "越界下发应收到装置否定确认");

            var after = await settings.ReadAsync(1, 0, timeoutMs: 5000);
            Assert.That(after.Select(v => v.Raw), Is.EqualTo(initial.Select(v => v.Raw)),
                "越界下发必须整体拒绝，原有定值不能被部分改写");
        }

        /// <summary>
        /// 批量走 INF=101、单项走 INF=107——这是两条通道，不能互相替代。
        /// </summary>
        [Test]
        public async Task 批量与单项走不同INF()
        {
            var initial = Enumerable.Range(0, 10)
                .Select(i => XujiSettingValue.Create(i))
                .ToArray();

            var (port, server, _) = await StartAsync(initial);
            await using var _s = server;

            await using var client = NewClient(port);

            var sentInfs = new List<byte>();
            client.RawFrameReceived += _ => { };

            await client.ConnectAsync();

            var requests = new List<byte>();
            server.AsduReceived += (IIec103Session session, in Iec103AsduView view) =>
            {
                if (view.TypeId == XujiTypeIds.SettingCommand)
                {
                    lock (requests)
                    {
                        requests.Add(view.Inf);
                    }
                }
            };

            await using var settings = new SettingClient(client, Ca, Fun);

            await settings.WriteSingleAsync(1, 0, index: 3, value: XujiSettingValue.Create(777));

            await settings.WriteAsync(1, 0, initial, timeoutMs: 8000);

            Assert.That(requests, Does.Contain(XujiSettingInf.SinglePreSet),
                "单项修改应走 INF=107（表29/30）");
            Assert.That(requests, Does.Contain(XujiSettingInf.PreSet),
                "整区下发应走 INF=101（表26/27/28）");
        }
    }
}
