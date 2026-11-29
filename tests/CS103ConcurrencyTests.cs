/*
 *  CS103ConcurrencyTests.cs
 *
 *  CS103 的「一读一写」并发回归（标准 FT1.2 承载）。
 *
 *  103 非平衡链路上主站一次只能有一个在途链路服务，所有 API 都经同一把
 *  _transactionLock 串行化。并发调用（一个线程读、一个线程写）必须：
 *  1. 不串答：读召唤的结果里不能混入写命令的应答，反之亦然；
 *  2. 不死锁：两侧都能在超时内完成；
 *  3. 不破坏队列：并发读写后从站队列仍可正常排空。
 *
 *  这里用内存 PipeStream 跑完整 FT1.2 链路，不依赖硬件。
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
    /// <summary>标准 FT1.2 承载下，主站读（召唤 1/2 级）与写（SEND/CONFIRM）并发。</summary>
    [TestFixture]
    public class CS103ReadWriteConcurrencyTests
    {
        private const byte Ca = 1;
        private const byte Fun = 160;

        private static Iec103Options Options() => new Iec103Options()
            .UseLinkParameters(l =>
            {
                // 并发用例给足超时：103 是串行链路，读写争用会拉长单次往返，
                // 超时过短会触发重发，而重发产生的重复 ACK 作为迟到帧被下一事务
                // 拒绝（设计上正确），测试就会随机超时。这里测「不串台」而非吞吐。
                l.MessageTimeoutMs = 4000;
                l.CharacterTimeoutMs = 200;
                l.MaxRepeat = 2;
                l.LocalLinkAddress = Ca;
            });

        /// <summary>
        /// 一个线程反复召唤 2 级数据，另一个线程反复发用户数据（写），
        /// 两侧都必须全部成功，且召唤结果只能是测量值（不混入写入的 ASDU）。
        /// </summary>
        [Test]
        public async Task 一读一写并发_召唤结果不混入写入帧()
        {
            using var pipes = new PipePair103();

            await using var server = new Iec103Server(Options());
            await server.StartAsync(pipes.Slave);

            await using var client = new Iec103Client(pipes.Master, Options());
            await client.ConnectAsync();
            await client.ResetLinkAsync(Ca);

            // 从站预置 2 级队列：这些是读线程应取到的数据
            for (short i = 0; i < 10; i++)
            {
                await server.SendMeasurementAsync(Ca, Fun, 1, (short)(1000 + i));
            }

            const int readRounds = 10;
            const int writeRounds = 10;

            var readTask = Task.Run(async () =>
            {
                var all = new List<Asdu>();
                for (var i = 0; i < readRounds; i++)
                {
                    var batch = await client.RequestClass2Async(Ca);
                    all.AddRange(batch);

                    // 让出链路给写线程：103 是串行链路，无间隔抢占只会把双方都推入重发。
                    await Task.Delay(10);
                }

                return all;
            });

            var writeTask = Task.Run(async () =>
            {
                // 写入方向用 TI=1（带时标监视信息），与读方向的 TI=9 区分得开
                for (var i = 0; i < writeRounds; i++)
                {
                    await client.SendAsduAsync(Asdu.TimeTaggedMessage(
                        Ca, Fun, 1, DpiQuality.FromDpi(2), Cp56Time2a.FromDateTime(DateTime.Now),
                        CotCodes.Spontaneous));

                    await Task.Delay(10);
                }
            });

            await Task.WhenAll(readTask, writeTask).WaitAsync(TimeSpan.FromSeconds(60));

            var read = await readTask;

            // 读线程只能拿到 TI=9 测量值，不能拿到自己/对方写出去的 TI=1
            Assert.That(read, Is.Not.Empty, "读线程应至少取到预置的测量值");
            Assert.That(read.All(a => a.Ca == Ca), Is.True, "召唤结果混入了别的地址：" + Describe(read));
            Assert.That(read.Any(a => a.TypeId == TypeIds.TimeTaggedMessage), Is.False,
                "读召唤结果里混入了写入方向的 TI=1 帧（读被写污染）：" + Describe(read));

            // 写线程全部成功后，从站队列应已排空（没有残留把后续召唤堵住）
            var drained = await client.RequestClass2Async(Ca);
            Assert.That(drained.Where(a => a.TypeId == TypeIds.Measurand), Is.Empty,
                "从站 2 级队列未排空：" + Describe(drained));
        }

        /// <summary>
        /// 读写并发多轮混跑：验证事务锁不残留、连接仍可用。
        /// </summary>
        [Test]
        public async Task 一读一写并发_多轮混跑连接仍可用()
        {
            using var pipes = new PipePair103();

            await using var server = new Iec103Server(Options());
            await server.StartAsync(pipes.Slave);

            await using var client = new Iec103Client(pipes.Master, Options());
            await client.ConnectAsync();
            await client.ResetLinkAsync(Ca);

            const int rounds = 20;

            for (var round = 0; round < rounds; round++)
            {
                var value = (short)(round * 3);

                // 每轮：从站先放一条 2 级数据，然后并发「读」与「写」
                await server.SendMeasurementAsync(Ca, Fun, 1, value);

                var readTask = client.RequestClass2Async(Ca);
                var writeTask = client.SendAsduAsync(Asdu.Measurement(Ca, Fun, 1, (short)(round + 500)));

                await Task.WhenAll(readTask, writeTask).WaitAsync(TimeSpan.FromSeconds(60));

                var measurements = readTask.Result.Where(a => a.TypeId == TypeIds.Measurand).ToList();
                Assert.That(measurements, Is.Not.Empty, $"第 {round} 轮没取到预置测量值");
                Assert.That(measurements.Select(Asdu.DecodeMeasurement), Does.Contain(value),
                    $"第 {round} 轮读值错乱：" + Describe(readTask.Result));
            }

            Assert.That(client.IsConnected, Is.True, "混跑后连接应仍然可用");
        }

        /// <summary>把一批 ASDU 描述成可读文本（断言失败时定位用）。</summary>
        private static string Describe(IEnumerable<Asdu> items)
            => string.Join("; ", items.Select(a => $"TI={a.TypeId} CA={a.Ca} FUN={a.Fun} INF={a.Inf}"));
    }
}
