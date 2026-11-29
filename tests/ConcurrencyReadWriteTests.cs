/*
 *  ConcurrencyReadWriteTests.cs
 *
 *  三个库的「一读一写」并发回归：两个线程，一个读、一个写，同一连接。
 *
 *  分层：
 *  1. CS104：读走 C_RD_NA_1 等待表，写走控制命令 ACTIVATION 等待表，
 *     二者共用发送串行锁但等待表独立，必须互不串台。
 *  2. CS103 FT1.2：读写都经同一把 _transactionLock 串行化，
 *     并发调用必须两侧都成功、结果各自正确（不串答、不死锁）。
 *  3. 103 over 104（许继 APDU 承载）：库层不做事务关联，靠业务按 INF 分流；
 *     这里验证「分帧缓冲按会话隔离」+「读写两条应答流互不吞帧」。
 *
 *  端口全部动态分配，避免与 examples 或其它 fixture 冲突。
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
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
    /// <summary>CS104 主站：读、写两个线程并发，互不串台。</summary>
    [TestFixture]
    public class CS104ReadWriteConcurrencyTests
    {
        private const int Ca = 1;

        /// <summary>读应答值由 IOA 唯一决定，便于判定串台。</summary>
        private static float ReadValue(int ioa) => ioa + 0.5f;

        /// <summary>IOA → 该点收到的控制命令值（验证写没有落到错误的点上）。</summary>
        private readonly ConcurrentDictionary<int, int> _lastCommand = new();

        private Iec104Server _server;
        private Iec104Client _client;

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
            _lastCommand.Clear();

            var port = AllocatePort();
            _server = new Iec104Server();
            _server.AsduReceived += OnServerAsdu;
            await _server.StartAsync(port);

            _client = new Iec104Client("127.0.0.1", port)
            {
                CommandConfirmationTimeout = TimeSpan.FromSeconds(20)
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

        /// <summary>
        /// 模拟装置：读请求回该 IOA 的值，控制命令回 ACTIVATION_CON 并记录命令值。
        /// </summary>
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
                        new MeasuredValueShort(ioa, ReadValue(ioa), QualityDescriptor.VALID()));
                    await SendSafeAsync(session, response);
                });

                return;
            }

            // 控制命令：记录值并回 ACTIVATION_CON（回显同一 TypeID/IOA）
            if (a.Cot == CauseOfTransmission.ACTIVATION
                && a.TypeId == TypeID.C_SC_NA_1)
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

                _lastCommand[command.ObjectAddress] = command.State ? 1 : 0;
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
                    await SendSafeAsync(session, con);
                });
            }
        }

        private static async Task SendSafeAsync(Iec104Session session, ASDU asdu)
        {
            try
            {
                await session.SendAsync(asdu);
            }
            catch (Exception)
            {
                // 连接关闭后 Task.Run 可能晚于断连，忽略
            }
        }

        /// <summary>
        /// 一个线程连续读（多个 IOA），另一个线程连续写（控制命令），
        /// 双方都必须全部成功且结果不串台。
        /// </summary>
        [Test]
        public async Task 读写并发_读不串台_写不丢失()
        {
            const int rounds = 120;

            // 读线程：IOA 分部在 1000..1199，值由 IOA 唯一决定
            var readTask = Task.Run(async () =>
            {
                var results = new List<ReadResponse>(rounds);
                for (var i = 0; i < rounds; i++)
                {
                    var ioa = 1000 + i;
                    var r = await _client.SendReadCommandAndWaitAsync(Ca, ioa);
                    results.Add(r);
                }

                return results;
            });

            // 写线程：IOA 分部在 2000..2199，命令值按轮次交替
            var writeTask = Task.Run(async () =>
            {
                var confirmations = new List<ControlConfirmation>(rounds);
                for (var i = 0; i < rounds; i++)
                {
                    var ioa = 2000 + i;
                    var value = (i & 1) == 0;
                    var cmd = new SingleCommand(ioa, value, false, 0);
                    var c = await _client.SendControlCommandAndWaitAsync(
                        CauseOfTransmission.ACTIVATION, Ca, cmd);
                    confirmations.Add(c);
                }

                return confirmations;
            });

            await Task.WhenAll(readTask, writeTask).WaitAsync(TimeSpan.FromSeconds(180));

            var reads = await readTask;
            var writes = await writeTask;

            // 读侧：每个应答的 IOA 与值必须与请求一致
            for (var i = 0; i < rounds; i++)
            {
                var expectedIoa = 1000 + i;
                Assert.AreEqual(expectedIoa, reads[i].Ioa, $"第 {i} 个读应答 IOA 串台");
                Assert.IsFalse(reads[i].IsNegative);
                var actual = ((MeasuredValueShort)reads[i].Value).Value;
                Assert.AreEqual(ReadValue(expectedIoa), actual,
                    $"IOA={expectedIoa} 读到别的点的值 {actual}（读被写干扰）");
            }

            // 写侧：每个确认都必须是肯定的，且对应自己的 IOA
            for (var i = 0; i < rounds; i++)
            {
                var expectedIoa = 2000 + i;
                Assert.AreEqual(expectedIoa, writes[i].Ioa, $"第 {i} 个控制确认 IOA 串台");
                Assert.IsFalse(writes[i].IsNegative, $"第 {i} 个控制命令被否定确认");
            }

            // 服务端侧：每个写目标点收到的命令值必须与发送的一致（没有被覆盖/错位）
            for (var i = 0; i < rounds; i++)
            {
                var ioa = 2000 + i;
                var expected = (i & 1) == 0 ? 1 : 0;
                Assert.IsTrue(_lastCommand.TryGetValue(ioa, out var actual),
                    $"IOA={ioa} 的控制命令没有到达服务端");
                Assert.AreEqual(expected, actual, $"IOA={ioa} 的命令值被改写（写入错位）");
            }
        }

        /// <summary>
        /// 读线程<b>内部</b>也并发（多个 IOA 同时挂起），同时另一线程在写。
        /// 这才能检验读应答的关联键：若键退化成常量，多个挂起的读会彼此串值。
        /// </summary>
        [Test]
        public async Task 读写并发_读侧多IOA同时挂起_不串值()
        {
            const int readCount = 60;
            const int writeCount = 60;

            // 读：60 个不同 IOA 同时挂起（不逐个 await）
            var readTasks = new Task<ReadResponse>[readCount];
            for (var i = 0; i < readCount; i++)
            {
                var ioa = 5000 + i;
                readTasks[i] = _client.SendReadCommandAndWaitAsync(Ca, ioa);
            }

            // 写：并行穿插控制命令，与读争用发送锁
            var writeTasks = new Task<ControlConfirmation>[writeCount];
            for (var i = 0; i < writeCount; i++)
            {
                var ioa = 6000 + i;
                var value = (i & 1) == 0;
                writeTasks[i] = _client.SendControlCommandAndWaitAsync(
                    CauseOfTransmission.ACTIVATION, Ca, new SingleCommand(ioa, value, false, 0));
            }

            var all = readTasks.Cast<Task>()
                .Concat(writeTasks.Cast<Task>())
                .ToArray();
            await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(180));

            var reads = await Task.WhenAll(readTasks);
            var writes = await Task.WhenAll(writeTasks);

            for (var i = 0; i < readCount; i++)
            {
                var expectedIoa = 5000 + i;
                Assert.AreEqual(expectedIoa, reads[i].Ioa,
                    $"第 {i} 个读应答 IOA 串台（关联键失配）");
                var actual = ((MeasuredValueShort)reads[i].Value).Value;
                Assert.AreEqual(ReadValue(expectedIoa), actual,
                    $"IOA={expectedIoa} 读到了别的点的值 {actual}（多个挂起读之间串值）");
            }

            for (var i = 0; i < writeCount; i++)
            {
                Assert.AreEqual(6000 + i, writes[i].Ioa, $"第 {i} 个控制确认 IOA 串台");
                Assert.IsFalse(writes[i].IsNegative, $"第 {i} 个控制命令被否定");
            }
        }

        /// <summary>
        /// 同一批「读 + 写」混跑多轮：验证长跑下等待表不残留、不泄漏槽位。
        /// </summary>
        [Test]
        public async Task 读写并发_多轮混跑无残留()
        {
            const int rounds = 30;

            for (var round = 0; round < rounds; round++)
            {
                var readIoa = 3000 + round;
                var writeIoa = 4000 + round;

                var read = _client.SendReadCommandAndWaitAsync(Ca, readIoa);
                var write = _client.SendControlCommandAndWaitAsync(
                    CauseOfTransmission.ACTIVATION, Ca,
                    new SingleCommand(writeIoa, round % 2 == 0, false, 0));

                await Task.WhenAll(read, write).WaitAsync(TimeSpan.FromSeconds(60));

                Assert.AreEqual(readIoa, read.Result.Ioa, $"第 {round} 轮读 IOA 串台");
                Assert.AreEqual(writeIoa, write.Result.Ioa, $"第 {round} 轮写 IOA 串台");
                Assert.IsFalse(write.Result.IsNegative, $"第 {round} 轮写被否定");
            }

            // 全部完成后连接仍然可用（等待表无残留、无失效）
            Assert.IsTrue(_client.IsActivated, "混跑后连接应仍处于激活状态");
        }
    }
}
