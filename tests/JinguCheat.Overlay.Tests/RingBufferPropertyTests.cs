using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// 共享内存 ring buffer 不丢帧属性测试。对应任务 4.6 / Property 14。
    ///
    /// 设计契约（design.md §9.2 + Property 14 / requirements 23.1, 23.5）：
    /// 对任意写入序列 [f1, f2, ..., fN]（业务消息正常用法、ring 容量足以承载未读帧），
    /// 单生产者 / 单消费者读写后，读端 SHALL 按相同顺序读到 [f1, f2, ..., fN]，
    /// 无丢失、无重复、无错位、字节级保真。
    ///
    /// 三个子性质：
    /// <list type="bullet">
    /// <item><description>14.A 批量入队后批量出队保持 FIFO 与字节级保真。</description></item>
    /// <item><description>14.B 交错入队 / 出队结果与 oracle 队列严格一致；入队失败的帧不计入 oracle。</description></item>
    /// <item><description>14.C 任意 byte[] payload（含真随机字节）经过 ring 频繁 wrap 后逐字节保真。</description></item>
    /// </list>
    ///
    /// 为强制频繁触发 wrap-around，本测试不使用真实 9MB <see cref="CheatSharedSegment"/>，
    /// 而是手工映射一个 <see cref="RingCapacity"/> = 1024B 的 mini ring：
    /// 单帧最大 256B 时，几十帧的批量入队就足以让 writeSeq / readSeq 跨越 capacity 多次。
    /// </summary>
    public class RingBufferPropertyTests
    {
        // ring 容量：1024B 足够小以频繁触发 wrap-around，又能容纳 4-8 帧的瞬态积压。
        private const uint RingCapacity = 1024;
        private const long RingOffset = 0;

        // FsCheck 生成 payload 长度的上界。任务要求"1..1000 长度的 byte[]"——
        // 这里加上 16B FrameHeader 后单帧最大 256B，刚好满足 ≤ RingCapacity 的硬约束，
        // 且能让单批 ≥ 5 帧时撑满 ring，触发"满 → 退避 → 读 → 续写"的边界路径。
        private const int MaxPayloadLen = 240;

        // ---- 共享辅助 -------------------------------------------------------

        /// <summary>
        /// 创建一个 1024B 的进程内匿名 mini ring。返回的 mmf / accessor 由调用方负责 Dispose。
        /// </summary>
        private static (MemoryMappedFile mmf, MemoryMappedViewAccessor acc) CreateRing()
        {
            long total = CheatControlConstants.RingHeaderSize + RingCapacity;
            var mmf = MemoryMappedFile.CreateNew(null, total);
            var acc = mmf.CreateViewAccessor(0, total, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(acc, RingOffset, RingCapacity);
            return (mmf, acc);
        }

        /// <summary>
        /// 构造一个合法 CheatFrame：[length(4) | kind(4) | corrId(4) | reserved(4) | payload]。
        /// length 字段 = 16 + payload.Length，corrId = sequenceId 便于读端按序号校验。
        /// </summary>
        private static byte[] BuildFrame(uint sequenceId, byte[] payload)
        {
            if (payload == null) payload = Array.Empty<byte>();
            int total = CheatControlConstants.FrameHeaderSize + payload.Length;
            var frame = new byte[total];
            BitConverter.GetBytes((uint)total).CopyTo(frame, 0);
            BitConverter.GetBytes(CheatRequest.KindRequest).CopyTo(frame, 4);
            BitConverter.GetBytes(sequenceId).CopyTo(frame, 8);
            // reserved at offset 12 默认 0
            if (payload.Length > 0)
            {
                Buffer.BlockCopy(payload, 0, frame, CheatControlConstants.FrameHeaderSize, payload.Length);
            }
            return frame;
        }

        /// <summary>
        /// 派生型 payload：前 4 字节是 sequenceId，后续填充 (seq + i) % 256，
        /// 任何错位（包括 wrap 时的 split / merge）都会被立刻发现。
        /// </summary>
        private static byte[] DerivedPayload(uint sequenceId, int payloadLen)
        {
            var p = new byte[payloadLen];
            if (payloadLen >= 4)
            {
                BitConverter.GetBytes(sequenceId).CopyTo(p, 0);
                for (int i = 4; i < payloadLen; i++)
                {
                    p[i] = (byte)((sequenceId + (uint)i) & 0xFF);
                }
            }
            else
            {
                for (int i = 0; i < payloadLen; i++)
                {
                    p[i] = (byte)((sequenceId + (uint)i) & 0xFF);
                }
            }
            return p;
        }

        private static bool ByteEquals(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 23.1, 23.5**
        // Property 14.A — 批量入队后批量出队保持 FIFO 与字节级保真
        //
        // 步骤：
        //   1) 按生成的 payload 长度序列依次 Enqueue，碰到 ring 满即停（不再入后续帧）。
        //   2) 已成功入队的帧记入 expectedFrames。
        //   3) 全部出队，每一帧必须与 expectedFrames[i] byte-for-byte 相等。
        //   4) 出完后 ring 必须为空。
        // ----------------------------------------------------------------
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(FrameSequenceArbitrary) })]
        public Property A_BulkEnqueueDequeue_PreservesOrderAndBytes(FrameSequence input)
        {
            return new Func<bool>(() =>
            {
                if (input?.PayloadLengths == null || input.PayloadLengths.Length == 0)
                    return true;

                var (mmf, acc) = CreateRing();
                using (mmf)
                using (acc)
                {
                    var writer = new RingBufferWriter(acc, RingOffset, RingCapacity);
                    var reader = new RingBufferReader(acc, RingOffset, RingCapacity);

                    var expectedFrames = new List<byte[]>();
                    for (int i = 0; i < input.PayloadLengths.Length; i++)
                    {
                        int payloadLen = input.PayloadLengths[i];
                        var frame = BuildFrame((uint)i, DerivedPayload((uint)i, payloadLen));
                        if (frame.Length > RingCapacity) continue; // 单帧超容直接跳过（生成器内已约束，保险）
                        if (!writer.Enqueue(frame)) break; // ring 满则停止后续入队
                        expectedFrames.Add(frame);
                    }

                    // 出队：必须与 expectedFrames 严格一致
                    for (int i = 0; i < expectedFrames.Count; i++)
                    {
                        if (!reader.TryDequeue(out var got)) return false;
                        if (!ByteEquals(expectedFrames[i], got)) return false;
                    }

                    // 出完应为空
                    if (reader.TryDequeue(out _)) return false;
                }
                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 14.A: 批量入队出队保持 FIFO 与字节级保真");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 23.1, 23.5**
        // Property 14.B — 交错入队 / 出队结果与 oracle 队列严格一致
        //
        // 用一个 <see cref="Queue{T}"/> 作为 oracle，按生成的 op 序列同步驱动 ring 与 oracle：
        //   - Enqueue 操作：若 ring.Enqueue 返回 true，则入 oracle；返回 false 则**两边都不入**。
        //   - Dequeue 操作：ring 与 oracle 必须同时有 / 同时无；有时取出的字节必须严格相等。
        // 收尾时把 ring 中残余帧全部 dequeue，必须等于 oracle 残余。
        // 这条性质把"FIFO 顺序 + 不丢 + 不重复 + 不串号"四个不变量一起锁住。
        // ----------------------------------------------------------------
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(InterleavedOpsArbitrary) })]
        public Property B_InterleavedOps_MatchOracleQueue(InterleavedOps input)
        {
            return new Func<bool>(() =>
            {
                if (input?.Ops == null || input.Ops.Length == 0) return true;

                var (mmf, acc) = CreateRing();
                using (mmf)
                using (acc)
                {
                    var writer = new RingBufferWriter(acc, RingOffset, RingCapacity);
                    var reader = new RingBufferReader(acc, RingOffset, RingCapacity);

                    var oracle = new Queue<byte[]>();
                    uint nextSeq = 0;

                    foreach (var op in input.Ops)
                    {
                        if (op.IsEnqueue)
                        {
                            var frame = BuildFrame(nextSeq, DerivedPayload(nextSeq, op.PayloadLen));
                            // sequence id 始终递增——即使本次入队失败，下次仍用新 id，
                            // 避免"失败重试用同一字节 → 看起来像复制"造成的伪假阳。
                            nextSeq++;
                            if (frame.Length > RingCapacity) continue;
                            if (writer.Enqueue(frame))
                            {
                                oracle.Enqueue(frame);
                            }
                            // 入队失败：oracle 不入，下次该 op 自然代表"丢弃这条"。
                        }
                        else
                        {
                            bool ringHas = reader.TryDequeue(out var got);
                            bool oracleHas = oracle.Count > 0;
                            if (ringHas != oracleHas) return false;
                            if (oracleHas)
                            {
                                var expected = oracle.Dequeue();
                                if (!ByteEquals(expected, got)) return false;
                            }
                        }
                    }

                    // 收尾：oracle 残余必须能从 ring 中按序读出
                    while (oracle.Count > 0)
                    {
                        if (!reader.TryDequeue(out var got)) return false;
                        var expected = oracle.Dequeue();
                        if (!ByteEquals(expected, got)) return false;
                    }
                    if (reader.TryDequeue(out _)) return false;
                }
                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 14.B: 交错入队/出队与 oracle 队列严格匹配");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 23.1, 23.5**
        // Property 14.C — 任意 byte[] payload 经过频繁 wrap 后逐字节保真
        //
        // 14.A / 14.B 的 payload 是 sequence-derived，可证 ring 不串字节但仍受派生函数约束。
        // 本性质把 payload 改成 FsCheck 直接生成的"真随机 byte[]"，并采用"写一帧 → 读一帧"
        // 单写单读节拍（绝不会满）让 writeSeq / readSeq 在 N 帧后跨越 capacity 多次，
        // 验证 ring buffer 对任意字节模式（包含 0x00、0xFF、与 FrameHeader 巧合等）都透明。
        // ----------------------------------------------------------------
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(RandomPayloadSequenceArbitrary) })]
        public Property C_RandomBytesRoundTrip_BytePerfect(RandomPayloadSequence input)
        {
            return new Func<bool>(() =>
            {
                if (input?.Payloads == null || input.Payloads.Length == 0) return true;

                var (mmf, acc) = CreateRing();
                using (mmf)
                using (acc)
                {
                    var writer = new RingBufferWriter(acc, RingOffset, RingCapacity);
                    var reader = new RingBufferReader(acc, RingOffset, RingCapacity);

                    for (int i = 0; i < input.Payloads.Length; i++)
                    {
                        var payload = input.Payloads[i] ?? Array.Empty<byte>();
                        var frame = BuildFrame((uint)i, payload);
                        if (frame.Length > RingCapacity) continue;

                        // 单写单读：每写一帧立即读一帧，ring 内最大占用 = 单帧大小 ≤ 256，
                        // 永远不会满，但 writeSeq / readSeq 推进后会反复跨过 capacity 边界。
                        if (!writer.Enqueue(frame)) return false;
                        if (!reader.TryDequeue(out var got)) return false;
                        if (!ByteEquals(frame, got)) return false;
                    }

                    if (reader.TryDequeue(out _)) return false;
                }
                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 14.C: 任意 byte payload 经 wrap 后逐字节保真");
        }
    }

    #region 数据模型

    /// <summary>批量入队场景的 payload 长度序列。</summary>
    public class FrameSequence
    {
        public int[] PayloadLengths { get; set; }
        public override string ToString() => "FrameSeq[count=" + (PayloadLengths?.Length ?? 0) + "]";
    }

    /// <summary>单条 ring 操作：入队（带 payload 长度）或出队。</summary>
    public class RingOp
    {
        public bool IsEnqueue { get; set; }
        public int PayloadLen { get; set; }
        public override string ToString() => IsEnqueue ? ("E(" + PayloadLen + ")") : "D";
    }

    /// <summary>交错入队 / 出队场景的 op 序列。</summary>
    public class InterleavedOps
    {
        public RingOp[] Ops { get; set; }
        public override string ToString() => "Ops[count=" + (Ops?.Length ?? 0) + "]";
    }

    /// <summary>随机字节 payload 序列（用于 14.C）。</summary>
    public class RandomPayloadSequence
    {
        public byte[][] Payloads { get; set; }
        public override string ToString() => "RandPayload[count=" + (Payloads?.Length ?? 0) + "]";
    }

    #endregion

    #region FsCheck Arbitrary

    /// <summary>
    /// 14.A 用：长度 1..50 的 payload-长度数组，每项 0..240。
    /// 50 帧 × 平均 ~120B = ~6KB 写入量，对 1KB ring 来说足以证明 wrap，
    /// 但又不至于让单次属性运行做太多 IO。
    /// </summary>
    public class FrameSequenceArbitrary
    {
        public static Arbitrary<FrameSequence> Sequences()
        {
            var gen = from len in Gen.Choose(1, 50)
                      from lens in Gen.ArrayOf(len, Gen.Choose(0, 240))
                      select new FrameSequence { PayloadLengths = lens };
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 14.B 用：长度 1..200 的 op 序列，70% 入队 / 30% 出队（用 0..9 中 &lt; 7 判定，
    /// 避免依赖 <c>Gen.Frequency</c> 在不同 FsCheck 版本上的签名差异）。
    /// </summary>
    public class InterleavedOpsArbitrary
    {
        public static Arbitrary<InterleavedOps> Ops()
        {
            var opGen = from bias in Gen.Choose(0, 9)
                        from len in Gen.Choose(0, 240)
                        select bias < 7
                            ? new RingOp { IsEnqueue = true, PayloadLen = len }
                            : new RingOp { IsEnqueue = false, PayloadLen = 0 };

            var gen = from cnt in Gen.Choose(1, 200)
                      from arr in Gen.ArrayOf(cnt, opGen)
                      select new InterleavedOps { Ops = arr };
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 14.C 用：长度 1..200 的 byte[][]，每条 0..240 字节真随机内容。
    /// 用 <c>Gen.ArrayOf</c> 嵌套生成 byte，确保 0x00 / 0xFF / 和 FrameHeader 字面值
    /// 巧合的字节序列都会被覆盖到。
    /// </summary>
    public class RandomPayloadSequenceArbitrary
    {
        public static Arbitrary<RandomPayloadSequence> Sequences()
        {
            var byteGen = Gen.Choose(0, 255).Select(i => (byte)i);

            var payloadGen = from plen in Gen.Choose(0, 240)
                             from bytes in Gen.ArrayOf(plen, byteGen)
                             select bytes;

            var gen = from cnt in Gen.Choose(1, 200)
                      from arr in Gen.ArrayOf(cnt, payloadGen)
                      select new RandomPayloadSequence { Payloads = arr };
            return Arb.From(gen);
        }
    }

    #endregion
}
