/*
 *  CS104ConcurrentCorrelationTests.cs
 *
 *  并发控制/写入时，每条结果携带的「请求 ASDU + 响应 APDU」是否严格对应本次操作。
 *
 *  已有的 CS104RawFrameInResultTests 只校验 IOA 一致，不够 —— 真正要证明的是：
 *    · 请求 A 的响应，其报文里回显的是 A 的内容（不是 B 的）
 *    · 请求本身（RequestAsdu）也确实是 A 的，不是被别的命令覆盖
 *    · 预发/执行两阶段（Select=1/0）不会互相串台
 *    · 同一 IOA 上并发多次命令，每次都能拿到属于自己的那条确认
 *
 *  为了能识别「串台」，让从站**回显请求里的每一个可区分字段**（IOA + 命令值 +
 *  Select 位 + QU），任何一项对不上都说明配错了。
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    /// <summary>并发控制命令的请求/响应严格对应性。</summary>
    [TestFixture]
    public class CS104ConcurrentCorrelationTests
    {
        private const int Ca = 1;

        /// <summary>从站收到的命令（用于交叉核对客户端拿到的请求 ASDU）。</summary>
        private readonly ConcurrentBag<int> _serverSawIoas = new();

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
            _serverSawIoas.Clear();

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
        /// 从站把请求里的全部可区分字段原样回显到 ACT-CON，
        /// 这样客户端就能用报文自证「这条确认属于哪次命令」。
        /// </summary>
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

            _serverSawIoas.Add(ioa);

            // 回显全部字段（IOA + 值 + Select + QU）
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

        /// <summary>从一条结果里解出响应 APDU 携带的 SingleCommand。</summary>
        private SingleCommand DecodeResponse(ControlConfirmation con)
        {
            var asdu = con.ResponseApdu.Skip(6).ToArray();
            var view = new AsduView(asdu, _client.Parameters);
            return view.GetElement(0) as SingleCommand;
        }

        /// <summary>从一条结果里的 RequestAsdu 解出请求携带的 SingleCommand。</summary>
        private SingleCommand DecodeRequest(ControlConfirmation con)
        {
            var view = new AsduView(con.RequestAsdu.ToArray(), _client.Parameters);
            return view.GetElement(0) as SingleCommand;
        }

        /// <summary>
        /// 每个字段都要对得上：响应回显的 IOA/值/Select 必须等于本次请求的。
        /// </summary>
        /// <remarks>
        /// 这是最强的「不串台」证明 —— 如果 A 的确认被投递给了 B，
        /// 回显的 IOA 或命令值必然与 B 的请求不同。
        /// </remarks>
        [Test]
        public async Task 并发命令_响应回显字段全部对应本次请求()
        {
            const int count = 100;

            var requests = new SingleCommand[count];
            var tasks = new Task<ControlConfirmation>[count];

            for (var i = 0; i < count; i++)
            {
                // IOA、命令值、QU 三项都随 i 变化，任何一项串台都能被检出
                var ioa = 8000 + i;
                var state = (i & 1) == 0;
                var qu = i % 32;

                requests[i] = new SingleCommand(ioa, state, selectCommand: false, qu);
                tasks[i] = _client.SendControlCommandAndWaitAsync(
                    CauseOfTransmission.ACTIVATION, Ca, requests[i]);
            }

            var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(180));

            var failures = new List<string>();

            for (var i = 0; i < count; i++)
            {
                var expected = requests[i];
                var request = DecodeRequest(results[i]);
                var response = DecodeResponse(results[i]);

                if (request is null || response is null)
                {
                    failures.Add($"#{i} 报文解不出 SingleCommand");
                    continue;
                }

                // ① 结果对象上的请求 ASDU 必须就是本次发的那条
                if (request.ObjectAddress != expected.ObjectAddress)
                {
                    failures.Add($"#{i} RequestAsdu.IOA={request.ObjectAddress} ≠ {expected.ObjectAddress}");
                }

                if (request.State != expected.State)
                {
                    failures.Add($"#{i} RequestAsdu.State={request.State} ≠ {expected.State}");
                }

                // ② 响应回显的字段必须等于请求的（这才是「不串台」的核心）
                if (response.ObjectAddress != expected.ObjectAddress)
                {
                    failures.Add($"#{i} 响应.IOA={response.ObjectAddress} ≠ 请求 {expected.ObjectAddress}");
                }

                if (response.State != expected.State)
                {
                    failures.Add($"#{i} 响应.State={response.State} ≠ 请求 {expected.State}");
                }

                if (response.QU != expected.QU)
                {
                    failures.Add($"#{i} 响应.QU={response.QU} ≠ 请求 {expected.QU}");
                }

                // ③ 结果对象上的标量字段也应与报文一致
                if (results[i].Ioa != expected.ObjectAddress)
                {
                    failures.Add($"#{i} Confirmation.Ioa={results[i].Ioa} ≠ {expected.ObjectAddress}");
                }
            }

            Assert.That(failures, Is.Empty,
                "发现串台：\n" + string.Join("\n", failures.Take(10)));
        }

        /// <summary>
        /// 预发（Select=1）与执行（Select=0）并发时，两类确认不能互换。
        /// </summary>
        /// <remarks>
        /// 预发和执行共用同一个 IOA，只靠 Select 位区分关联键。若关联键算错，
        /// 预发的确认会被投递给执行的等待者，从外部看就是「预发返回了执行结果」。
        /// </remarks>
        [Test]
        public async Task 预发与执行并发_两类确认不互换()
        {
            const int pairs = 40;

            var selectTasks = new Task<ControlConfirmation>[pairs];
            var executeTasks = new Task<ControlConfirmation>[pairs];

            for (var i = 0; i < pairs; i++)
            {
                var ioa = 9000 + i;

                // 同一 IOA：一次预发 + 一次执行，交替发起
                selectTasks[i] = _client.SendControlCommandAndWaitAsync(
                    CauseOfTransmission.ACTIVATION, Ca,
                    new SingleCommand(ioa, command: true, selectCommand: true, qu: 0));

                executeTasks[i] = _client.SendControlCommandAndWaitAsync(
                    CauseOfTransmission.ACTIVATION, Ca,
                    new SingleCommand(ioa, command: true, selectCommand: false, qu: 0));
            }

            var all = selectTasks.Cast<Task>()
                .Concat(executeTasks.Cast<Task>())
                .ToArray();
            await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(180));

            var failures = new List<string>();

            for (var i = 0; i < pairs; i++)
            {
                var expectedIoa = 9000 + i;

                var sel = selectTasks[i].Result;
                var exe = executeTasks[i].Result;

                // 预发确认必须是 IsSelect=true，执行确认必须是 false
                if (!sel.IsSelect)
                {
                    failures.Add($"#{i} 预发拿到了执行确认（IsSelect=false, IOA={sel.Ioa}）");
                }

                if (exe.IsSelect)
                {
                    failures.Add($"#{i} 执行拿到了预发确认（IsSelect=true, IOA={exe.Ioa}）");
                }

                if (sel.Ioa != expectedIoa || exe.Ioa != expectedIoa)
                {
                    failures.Add($"#{i} IOA 串台：预发={sel.Ioa} 执行={exe.Ioa} 期望={expectedIoa}");
                }

                // 报文层面再验一次
                var selResponse = DecodeResponse(sel);
                var exeResponse = DecodeResponse(exe);

                if (selResponse is null || !selResponse.Select)
                {
                    failures.Add($"#{i} 预发响应报文 Select 位不对");
                }

                if (exeResponse is null || exeResponse.Select)
                {
                    failures.Add($"#{i} 执行响应报文 Select 位不对");
                }
            }

            Assert.That(failures, Is.Empty,
                "预发/执行串台：\n" + string.Join("\n", failures.Take(10)));
        }

        /// <summary>
        /// 同一 IOA 上并发多次命令时，每次都能拿到一条属于自己的确认（数量不缺不多）。
        /// </summary>
        /// <remarks>
        /// 同一 IOA + 同样的命令内容，确认在协议上无法区分归属，只能一一对应。
        /// 这里验证的是「不会丢」也「不会重复交付」—— 累计确认数必须等于发送数。
        /// </remarks>
        [Test]
        public async Task 同IOA并发_N条命令拿到N条确认()
        {
            const int count = 50;
            const int ioa = 9500;

            var tasks = new Task<ControlConfirmation>[count];
            for (var i = 0; i < count; i++)
            {
                tasks[i] = _client.SendControlCommandAndWaitAsync(
                    CauseOfTransmission.ACTIVATION, Ca,
                    new SingleCommand(ioa, command: true, selectCommand: false, qu: 0));
            }

            var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(180));

            Assert.That(results, Has.Length.EqualTo(count), "应拿到与发送数相同的确认");
            Assert.That(results.All(r => r.Ioa == ioa), Is.True, "确认的 IOA 应全部一致");
            Assert.That(results.All(r => r.ResponseApdu is { Length: > 0 }), Is.True,
                "每条确认都应带响应报文");
        }

        /// <summary>
        /// 请求 ASDU 不能被后续命令覆盖：并发 N 条，每条 result.RequestAsdu 都要对应自己。
        /// </summary>
        /// <remarks>
        /// 若实现里把「当前请求」放在共享字段上，后发的命令会覆盖先发的，
        /// 导致前面的结果拿到别人的请求报文 —— 这条专门钉这个缺陷。
        /// </remarks>
        [Test]
        public async Task 并发命令_请求ASDU不被后续覆盖()
        {
            const int count = 80;

            var tasks = new Task<ControlConfirmation>[count];
            for (var i = 0; i < count; i++)
            {
                var ioa = 10000 + i;
                tasks[i] = _client.SendControlCommandAndWaitAsync(
                    CauseOfTransmission.ACTIVATION, Ca,
                    new SingleCommand(ioa, command: (i & 1) == 0, selectCommand: false, qu: 0));
            }

            var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(180));

            var failures = new List<string>();
            for (var i = 0; i < count; i++)
            {
                var expectedIoa = 10000 + i;
                var request = DecodeRequest(results[i]);

                if (request is null)
                {
                    failures.Add($"#{i} 请求报文解不出");
                }
                else if (request.ObjectAddress != expectedIoa)
                {
                    failures.Add($"#{i} 请求报文 IOA={request.ObjectAddress}，期望 {expectedIoa}"
                        + "（被其他命令覆盖）");
                }

                // 顺带确认服务端确实收到了这条命令
                if (!_serverSawIoas.Contains(expectedIoa))
                {
                    failures.Add($"#{i} 服务端没收到 IOA={expectedIoa}");
                }
            }

            Assert.That(failures, Is.Empty,
                "请求报文被覆盖：\n" + string.Join("\n", failures.Take(10)));
        }
    }
}