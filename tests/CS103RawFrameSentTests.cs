/*
 *  CS103RawFrameSentTests.cs
 *
 *  RawFrameSent 必须上报「实际写到线上的完整帧」，而不是裸 ASDU。
 *
 *  修复前：两处都上报 `payload`（裸 ASDU，TI 起头、不含帧壳）。
 *    - 自定义承载（许继 APDU）：ASDU 无 68 头，长度域也没有
 *    - 标准 FT1.2：完整帧在引擎内部构造后丢弃，事件只能拿到 ASDU
 *  修复后：上报编解码器产出 / 引擎构造的真实帧，与 RawFrameReceived 粒度一致。
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using cs103_private_ioa.Xuji;
using IEC60870.CS103;
using NUnit.Framework;

namespace IEC60870.Tests
{
    /// <summary>RawFrameSent 应给完整帧。</summary>
    [TestFixture]
    public class CS103RawFrameSentTests
    {
        private const byte Ca = 1;
        private const byte Fun = 160;

        private static Iec103Options Ft12Options() => new Iec103Options()
            .UseLinkParameters(l =>
            {
                l.MessageTimeoutMs = 2000;
                l.CharacterTimeoutMs = 200;
                l.MaxRepeat = 2;
                l.LocalLinkAddress = Ca;
            });

        /// <summary>
        /// 标准 FT1.2：上报的应是 68 L L 68 C A [ASDU] CS 16 的完整变长帧。
        /// </summary>
        [Test]
        public async Task FT12_发送事件上报完整帧()
        {
            using var pipes = new PipePair103();

            await using var server = new Iec103Server(Ft12Options());
            await server.StartAsync(pipes.Slave);

            await using var client = new Iec103Client(pipes.Master, Ft12Options());

            var sent = new List<byte[]>();
            client.RawFrameSent += f => { lock (sent) { sent.Add(f); } };

            await client.ConnectAsync();
            await client.ResetLinkAsync(Ca);

            sent.Clear();
            var asdu = Asdu.Measurement(Ca, Fun, 1, 999);
            await client.SendAsduAsync(asdu);

            byte[]? frame;
            lock (sent) { frame = sent.FirstOrDefault(); }

            Assert.That(frame, Is.Not.Null, "应触发 RawFrameSent");

            // 若仍是裸 ASDU，首字节会是 TI(9)，而不是 0x68
            Assert.That(frame![0], Is.EqualTo(0x68),
                $"上报的应是完整 FT1.2 帧（以 0x68 开头），实际首字节 0x{frame[0]:X2}"
                + $"（若为 0x{asdu.TypeId:X2} 说明还是裸 ASDU）");

            Assert.That(frame[3], Is.EqualTo(0x68), "FT1.2 变长帧第二个起始字节在 [3]");
            Assert.That(frame[^1], Is.EqualTo(0x16), "FT1.2 帧以 0x16 结束");
            Assert.That(frame.Length, Is.EqualTo(4 + frame[1] + 2),
                "FT1.2 长度公式：总长 = 4 + L + 2");

            // 帧内 ASDU 必须与发送的一致
            var inner = frame.Skip(6).Take(frame.Length - 8).ToArray();
            Assert.That(inner[0], Is.EqualTo(asdu.TypeId), "帧内 TI 应与发送的一致");
            Assert.That(inner[5], Is.EqualTo(asdu.Inf), "帧内 INF 应与发送的一致");

            await client.DisconnectAsync();
        }

        /// <summary>
        /// 自定义承载（许继 APDU）：上报的应是 68 L 控制域4 [ASDU] 的完整承载帧。
        /// </summary>
        [Test]
        public async Task 自定义承载_发送事件上报完整承载帧()
        {
            var port = AllocatePort();

            await using var server = new Iec103Server(new Iec103Options().UseLinkParameters(l =>
                l.FramingCodecFactory = () => new XujiApduCodec()));
            await server.StartAsync(port);

            await using var client = new Iec103Client("127.0.0.1", port, new Iec103Options()
                .UseLinkParameters(l =>
                {
                    l.FramingCodecFactory = () => new XujiApduCodec();
                    l.MessageTimeoutMs = 2000;
                }));

            var sent = new List<byte[]>();
            client.RawFrameSent += f => { lock (sent) { sent.Add(f); } };

            await client.ConnectAsync();
            sent.Clear();

            var ca = new XujiCa(sector: 1, device: 1).ToCommonAddress();
            await client.SendAsduAsync(XujiPrivateTypes.CreateAsdu(
                XujiTypeIds.SettingCommand, ca, 178, XujiSettingInf.Read,
                new XujiSettingCommand(1, 0, 0, Array.Empty<XujiSettingValue>()),
                XujiCot.Positive));

            byte[]? frame;
            lock (sent) { frame = sent.FirstOrDefault(); }

            Assert.That(frame, Is.Not.Null, "应触发 RawFrameSent");

            // 若仍是裸 ASDU，首字节是 TI=61(0x3D)，不是 0x68
            Assert.That(frame![0], Is.EqualTo(0x68),
                $"上报的应是完整 APDU 承载帧（以 0x68 开头），实际首字节 0x{frame[0]:X2}"
                + "（若为 0x3D 说明还是裸 ASDU）");

            Assert.That(frame.Length, Is.EqualTo(2 + frame[1]),
                "APDU 长度公式：总长 = 2 + L");
        }

        /// <summary>
        /// 发送与接收两个事件的粒度应一致：都给完整帧。
        /// </summary>
        /// <remarks>
        /// 注意 1/2 级召唤走**固定帧**，不经过 ASDU 发送路径，因此不会触发
        /// <c>RawFrameSent</c>（那是既有行为，不是本次修复范围）。这里用发送一条
        /// 用户数据来触发发送事件，再对照接收到的数据帧。
        /// </remarks>
        [Test]
        public async Task 收发事件粒度一致()
        {
            using var pipes = new PipePair103();

            await using var server = new Iec103Server(Ft12Options());
            await server.StartAsync(pipes.Slave);

            await using var client = new Iec103Client(pipes.Master, Ft12Options());

            var sentFrames = new List<byte[]>();
            var receivedFrames = new List<byte[]>();
            client.RawFrameSent += f => { lock (sentFrames) { sentFrames.Add(f); } };
            client.RawFrameReceived += f => { lock (receivedFrames) { receivedFrames.Add(f); } };

            await client.ConnectAsync();
            await client.ResetLinkAsync(Ca);

            // 先放一条 2 级数据，随后召唤取回（产生接收帧）
            await server.SendMeasurementAsync(Ca, Fun, 1, 555);

            lock (sentFrames) { sentFrames.Clear(); }
            lock (receivedFrames) { receivedFrames.Clear(); }

            // 发一条用户数据触发 RawFrameSent（固定帧召唤不会）
            await client.SendAsduAsync(Asdu.Measurement(Ca, Fun, 2, 777));
            await client.RequestClass2Async(Ca);

            byte[]? sent, received;
            lock (sentFrames) { sent = sentFrames.FirstOrDefault(f => f[0] == 0x68); }
            lock (receivedFrames) { received = receivedFrames.FirstOrDefault(f => f[0] == 0x68); }

            Assert.That(sent, Is.Not.Null.And.Not.Empty, "应有变长发送帧");
            Assert.That(received, Is.Not.Null.And.Not.Empty, "应有变长接收帧");

            // 两边都以 0x68 开头、都以 0x16 结束 —— 粒度一致
            Assert.That(sent![0], Is.EqualTo(0x68), "发送帧应以 0x68 开头");
            Assert.That(received![0], Is.EqualTo(0x68), "接收帧应以 0x68 开头");
            Assert.That(sent[^1], Is.EqualTo(0x16), "发送帧应以 0x16 结束");
            Assert.That(received[^1], Is.EqualTo(0x16), "接收帧应以 0x16 结束");
        }

        private static int AllocatePort()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}