/*
 *  CS104RawFrameInResultTests.cs
 *
 *  「操作结果自带原始报文」回归：ControlConfirmation / ReadResponse 上新增
 *  RequestAsdu 与 ResponseApdu 两个字段。
 *
 *  为什么不用事件 + 过滤器：RawFrameSent / RawFrameReceived 是全量的，
 *  要从中挑出「这次操作的报文」就得按时间窗 + 类型猜，而装置周期上送的
 *  遥信遥测就落在窗口里，猜不准。由响应匹配器在认领帧时顺带附上，
 *  归属天然正确，不需要任何过滤。
 */

using System;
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
    /// <summary>104 结果对象携带原始报文。</summary>
    [TestFixture]
    public class CS104RawFrameInResultTests
    {
        private const int Ca = 1;

        private Iec104Server _server;
        private Iec104Client _client;

        /// <summary>让从站持续周期上送，制造「窗口期内有无关帧」的环境。</summary>
        private CancellationTokenSource _spamCts;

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
            var port = AllocatePort();

            _server = new Iec104Server();
            _server.AsduReceived += OnServerAsdu;
            await _server.StartAsync(port);

            _client = new Iec104Client("127.0.0.1", port)
            {
                CommandConfirmationTimeout = TimeSpan.FromSeconds(10)
            };
            await _client.ConnectAsync();

            // 每 20ms 推一帧周期量测：确保操作窗口期内一定有无关帧
            _spamCts = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                var ioa = 9001;
                while (!_spamCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        var spam = new ASDU(_server.Parameters, CauseOfTransmission.PERIODIC,
                            isTest: false, isNegative: false, oa: 0, ca: Ca, isSequence: false);
                        spam.AddInformationObject(
                            new MeasuredValueShort(ioa++, 1.25f, QualityDescriptor.VALID()));
                        await _server.BroadcastAsync(spam);
                    }
                    catch
                    {
                        break;
                    }

                    try
                    {
                        await Task.Delay(20, _spamCts.Token);
                    }
                    catch
                    {
                        break;
                    }
                }
            });
        }

        [TearDown]
        public async Task TearDown()
        {
            _spamCts?.Cancel();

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
            if (a.TypeId == TypeID.C_RD_NA_1)
            {
                ReadCommand request;
                try
                {
                    request = a.GetElement(0) as ReadCommand;
                }
                catch (Exception)
                {
                    return;
                }

                if (request is null)
                {
                    return;
                }

                var ca = a.Ca;
                var ioa = request.ObjectAddress;

                _ = Task.Run(async () =>
                {
                    var response = new ASDU(_server.Parameters, CauseOfTransmission.REQUEST,
                        isTest: false, isNegative: false, oa: 0, ca: ca, isSequence: false);
                    response.AddInformationObject(
                        new MeasuredValueShort(ioa, ioa + 0.5f, QualityDescriptor.VALID()));
                    try
                    {
                        await session.SendAsync(response);
                    }
                    catch { /* ignore */ }
                });

                return;
            }

            if (a.Cot == CauseOfTransmission.ACTIVATION && a.TypeId == TypeID.C_SC_NA_1)
            {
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
        }

        /// <summary>
        /// 控制命令的确认必须自带请求 ASDU 与完整响应 APDU。
        /// </summary>
        /// <remarks>
        /// 从站在持续周期上送，全量事件流里混满无关帧；结果对象上的报文仍然
        /// 精确对应本次命令，这就是「不用过滤器也能拿到正确报文」的证据。
        /// </remarks>
        [Test]
        public async Task 控制命令_结果自带请求与响应报文()
        {
            var con = await _client.SendControlCommandAndWaitAsync(
                CauseOfTransmission.ACTIVATION, Ca,
                new SingleCommand(5001, command: true, selectCommand: false, qu: 0));

            Assert.That(con.RequestAsdu, Is.Not.Null, "应带回请求 ASDU");
            Assert.That(con.ResponseApdu, Is.Not.Null, "应带回完整响应 APDU");

            // 请求：ASDU 本体（不含 APCI），首字节是 TypeID = C_SC_NA_1(45)
            Assert.That(con.RequestAsdu[0], Is.EqualTo((byte)TypeID.C_SC_NA_1),
                "请求 ASDU 首字节应为 TypeID");

            // 响应：完整 APDU，以 0x68 开头，长度域与实际长度自洽
            Assert.That(con.ResponseApdu[0], Is.EqualTo(0x68), "响应 APDU 应以 0x68 开头");
            Assert.That(con.ResponseApdu[1] + 2, Is.EqualTo(con.ResponseApdu.Length),
                "长度域应等于总长减 2");

            // 响应 APDU 去掉 6 字节 APCI 后，就是一个合法 ASDU，且是 ACT-CON
            var responseAsdu = con.ResponseApdu.Skip(6).ToArray();
            Assert.That(responseAsdu[0], Is.EqualTo((byte)TypeID.C_SC_NA_1),
                "响应 ASDU 的 TypeID 应与请求同类型");
        }

        /// <summary>读命令的应答同样自带请求 ASDU 与完整响应 APDU。</summary>
        [Test]
        public async Task 读命令_结果自带请求与响应报文()
        {
            var response = await _client.SendReadCommandAndWaitAsync(Ca, 42);

            Assert.That(response.RequestAsdu, Is.Not.Null, "应带回请求 ASDU");
            Assert.That(response.ResponseApdu, Is.Not.Null, "应带回完整响应 APDU");

            // 请求是 C_RD_NA_1(102)
            Assert.That(response.RequestAsdu[0], Is.EqualTo((byte)TypeID.C_RD_NA_1));

            // 响应是完整 APDU
            Assert.That(response.ResponseApdu[0], Is.EqualTo(0x68));
            Assert.That(response.ResponseApdu[1] + 2, Is.EqualTo(response.ResponseApdu.Length));

            // 响应 ASDU 是量测，且值正确（证明这帧确实是本次读的答案，不是周期帧）
            var asdu = response.ResponseApdu.Skip(6).ToArray();
            Assert.That(asdu[0], Is.EqualTo((byte)TypeID.M_ME_NC_1), "应是被读点的数据类型");
            Assert.That(((MeasuredValueShort)response.Value).Value, Is.EqualTo(42.5f));
        }

        /// <summary>
        /// 并发多条命令时，每条结果携带的报文必须各自正确，不能串台。
        /// </summary>
        [Test]
        public async Task 并发命令_报文不串台()
        {
            const int count = 40;

            var tasks = new Task<ControlConfirmation>[count];
            for (var i = 0; i < count; i++)
            {
                var ioa = 7000 + i;
                tasks[i] = _client.SendControlCommandAndWaitAsync(
                    CauseOfTransmission.ACTIVATION, Ca,
                    new SingleCommand(ioa, command: (i & 1) == 0, selectCommand: false, qu: 0));
            }

            var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(120));

            for (var i = 0; i < count; i++)
            {
                var expectedIoa = 7000 + i;

                Assert.That(results[i].Ioa, Is.EqualTo(expectedIoa), $"第 {i} 条 IOA 串台");
                Assert.That(results[i].RequestAsdu, Is.Not.Null, $"第 {i} 条缺请求报文");
                Assert.That(results[i].ResponseApdu, Is.Not.Null, $"第 {i} 条缺响应报文");

                // 用报文自己解出 IOA，与结果对象上的 IOA 对得上，才说明报文确实属于这条命令
                var asdu = results[i].ResponseApdu.Skip(6).ToArray();
                var view = new AsduView(asdu, _client.Parameters);
                var echoed = view.GetElement(0) as SingleCommand;

                Assert.That(echoed, Is.Not.Null, $"第 {i} 条响应报文解不出 SingleCommand");
                Assert.That(echoed.ObjectAddress, Is.EqualTo(expectedIoa),
                    $"第 {i} 条响应报文属于别的命令（IOA={echoed.ObjectAddress}）");
            }
        }
    }
}