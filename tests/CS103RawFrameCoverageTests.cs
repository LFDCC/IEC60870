/*
 *  CS103RawFrameCoverageTests.cs
 *
 *  RawFrameSent / RawFrameReceived 到底覆盖了哪些帧？这是使用前的关键前提。
 *
 *  结论（本测试固化）：
 *  · RawFrameReceived —— 覆盖**所有**入站帧（变长帧 + 固定帧 ACK）。
 *  · RawFrameSent     —— 只覆盖**用户数据**（SEND/CONFIRM 变长帧）。
 *                        固定帧服务（RESET / 1-2 级召唤的 REQUEST）**不触发**，
 *                        因为那些帧由 LinkLayerEngine 内部发送，未经客户端的 ASDU 路径。
 *
 *  想看固定帧的发送方向，用 TraceFrame（十六进制文本）或 FrameTraced（结构化对象）。
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IEC60870.CS103;
using NUnit.Framework;

namespace IEC60870.Tests
{
    /// <summary>RawFrameSent / RawFrameReceived 的覆盖范围。</summary>
    [TestFixture]
    public class CS103RawFrameCoverageTests
    {
        private const byte Ca = 1;
        private const byte Fun = 160;

        private static Iec103Options Options() => new Iec103Options()
            .UseLinkParameters(l =>
            {
                l.MessageTimeoutMs = 2000;
                l.CharacterTimeoutMs = 200;
                l.MaxRepeat = 2;
                l.LocalLinkAddress = Ca;
            });

        /// <summary>
        /// 接收方向：变长帧与固定帧 ACK 都会上报。
        /// </summary>
        [Test]
        public async Task RawFrameReceived_覆盖固定帧与变长帧()
        {
            using var pipes = new PipePair103();

            await using var server = new Iec103Server(Options());
            await server.StartAsync(pipes.Slave);

            await using var client = new Iec103Client(pipes.Master, Options());

            var received = new List<byte[]>();
            client.RawFrameReceived += f => { lock (received) { received.Add(f); } };

            await client.ConnectAsync();
            await client.ResetLinkAsync(Ca);      // 应答是固定帧 ACK
            await server.SendMeasurementAsync(Ca, Fun, 1, 111);
            await client.RequestClass2Async(Ca);   // 应答是变长帧

            byte[][] frames;
            lock (received) { frames = received.ToArray(); }

            var fixedFrames = frames.Where(f => f.Length > 0 && f[0] == 0x10).ToArray();
            var variableFrames = frames.Where(f => f.Length > 0 && f[0] == 0x68).ToArray();

            Assert.That(fixedFrames, Is.Not.Empty,
                "接收方向应上报固定帧（RESET/召唤的 ACK，10 C A CS 16）");
            Assert.That(variableFrames, Is.Not.Empty,
                "接收方向应上报变长帧");

            // 固定帧结构校验：10 C A CS 16
            foreach (var f in fixedFrames)
            {
                Assert.That(f.Length, Is.EqualTo(5), "固定帧总长 5");
                Assert.That(f[^1], Is.EqualTo(0x16), "固定帧以 0x16 结束");
            }
        }

        /// <summary>
        /// 发送方向：用户数据（SEND/CONFIRM）会触发，给完整变长帧。
        /// </summary>
        [Test]
        public async Task RawFrameSent_覆盖用户数据变长帧()
        {
            using var pipes = new PipePair103();

            await using var server = new Iec103Server(Options());
            await server.StartAsync(pipes.Slave);

            await using var client = new Iec103Client(pipes.Master, Options());

            var sent = new List<byte[]>();
            client.RawFrameSent += f => { lock (sent) { sent.Add(f); } };

            await client.ConnectAsync();
            await client.ResetLinkAsync(Ca);

            lock (sent) { sent.Clear(); }
            await client.SendAsduAsync(Asdu.Measurement(Ca, Fun, 1, 999));

            byte[][] frames;
            lock (sent) { frames = sent.ToArray(); }

            Assert.That(frames, Is.Not.Empty, "发送用户数据应触发 RawFrameSent");
            Assert.That(frames.All(f => f[0] == 0x68), Is.True,
                "上报的都应是变长帧（用户数据）");
            Assert.That(frames.All(f => f[^1] == 0x16), Is.True, "变长帧以 0x16 结束");
            Assert.That(frames.All(f => f.Length == 4 + f[1] + 2), Is.True,
                "FT1.2 长度公式：总长 = 4 + L + 2");
        }

        /// <summary>
        /// 发送方向的已知边界：固定帧服务（RESET / 1-2 级召唤）**不触发** RawFrameSent。
        /// </summary>
        /// <remarks>
        /// 这些帧由 LinkLayerEngine 内部发送，不经过客户端的 ASDU 发送路径。
        /// 需要看它们时用 TraceFrame（文本）或 FrameTraced（结构化）。
        /// 本用例把这个边界固化下来，避免有人误以为事件是全量的。
        /// </remarks>
        [Test]
        public async Task RawFrameSent_不覆盖固定帧服务()
        {
            using var pipes = new PipePair103();

            await using var server = new Iec103Server(Options());
            await server.StartAsync(pipes.Slave);

            await using var client = new Iec103Client(pipes.Master, Options());

            var sent = new List<byte[]>();
            var traced = new List<string>();
            client.RawFrameSent += f => { lock (sent) { sent.Add(f); } };
            client.TraceFrame += text => { lock (traced) { traced.Add(text); } };

            await client.ConnectAsync();

            lock (sent) { sent.Clear(); }
            lock (traced) { traced.Clear(); }

            // 复位 + 召唤：两者发送的都是固定帧
            await client.ResetLinkAsync(Ca);
            await client.RequestClass2Async(Ca);

            byte[][] rawSent;
            string[] traceText;
            lock (sent) { rawSent = sent.ToArray(); }
            lock (traced) { traceText = traced.ToArray(); }

            Assert.That(rawSent, Is.Empty,
                "固定帧服务（RESET/召唤）不应触发 RawFrameSent —— 这是既有边界，用 TraceFrame 观测");

            // TraceFrame 能看到它们
            Assert.That(traceText.Any(t => t.Contains("[TX]")), Is.True,
                "TraceFrame 应能看到固定帧的发送（十六进制文本）");
        }

        /// <summary>
        /// 双向完整帧都能拿到：发送与接收的粒度一致。
        /// </summary>
        [Test]
        public async Task 变长帧双向都能拿到完整帧()
        {
            using var pipes = new PipePair103();

            await using var server = new Iec103Server(Options());
            await server.StartAsync(pipes.Slave);

            await using var client = new Iec103Client(pipes.Master, Options());

            var sent = new List<byte[]>();
            var received = new List<byte[]>();
            client.RawFrameSent += f => { lock (sent) { sent.Add(f); } };
            client.RawFrameReceived += f => { lock (received) { received.Add(f); } };

            await client.ConnectAsync();
            await client.ResetLinkAsync(Ca);
            await server.SendMeasurementAsync(Ca, Fun, 1, 555);

            lock (sent) { sent.Clear(); }
            lock (received) { received.Clear(); }

            await client.SendAsduAsync(Asdu.Measurement(Ca, Fun, 2, 777));
            await client.RequestClass2Async(Ca);

            var tx = sent.FirstOrDefault(f => f[0] == 0x68);
            var rx = received.FirstOrDefault(f => f[0] == 0x68);

            Assert.That(tx, Is.Not.Null, "应拿到发送的变长帧");
            Assert.That(rx, Is.Not.Null, "应拿到接收的变长帧");

            Assert.Multiple(() =>
            {
                Assert.That(tx![0], Is.EqualTo(0x68));
                Assert.That(tx[^1], Is.EqualTo(0x16));
                Assert.That(tx.Length, Is.EqualTo(4 + tx[1] + 2));
                Assert.That(rx![0], Is.EqualTo(0x68));
                Assert.That(rx[^1], Is.EqualTo(0x16));
                Assert.That(rx.Length, Is.EqualTo(4 + rx[1] + 2));
            });
        }
    }
}