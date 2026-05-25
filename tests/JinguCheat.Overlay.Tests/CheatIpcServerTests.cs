using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Text;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// CheatIpcServer router 单元测试。详见 design.md §9.5、tasks.md 4.3。
    /// </summary>
    /// <remarks>
    /// 设计了一对 256B / 256B 的 mini ring（请求 + 响应），完全在进程内通过
    /// <see cref="MemoryMappedFile.CreateNew(string,long)"/> 申请，避免命名段污染其他用例。
    /// 每个测试都自己塞请求帧、调用 <see cref="CheatIpcServer.Pump"/>、再把响应帧从响应 ring 里读出来解析。
    /// </remarks>
    public sealed class CheatIpcServerTests : IDisposable
    {
        private const long ReqRingOffset = 0;
        private const long RespRingOffset = CheatControlConstants.RingHeaderSize + Capacity;
        private const uint Capacity = 1024;
        private const long TotalSize =
            CheatControlConstants.RingHeaderSize + Capacity +
            CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;
        private readonly RingBufferReader _reqReader;
        private readonly RingBufferWriter _reqWriter;
        private readonly RingBufferReader _respReader;
        private readonly RingBufferWriter _respWriter;

        public CheatIpcServerTests()
        {
            _mmf = MemoryMappedFile.CreateNew(null, TotalSize);
            _acc = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);

            RingBufferLayout.WriteHeader(_acc, ReqRingOffset, Capacity);
            RingBufferLayout.WriteHeader(_acc, RespRingOffset, Capacity);

            _reqReader = new RingBufferReader(_acc, ReqRingOffset, Capacity);
            _reqWriter = new RingBufferWriter(_acc, ReqRingOffset, Capacity);
            _respReader = new RingBufferReader(_acc, RespRingOffset, Capacity);
            _respWriter = new RingBufferWriter(_acc, RespRingOffset, Capacity);
        }

        public void Dispose()
        {
            try { _acc?.Dispose(); } catch { /* ignore */ }
            try { _mmf?.Dispose(); } catch { /* ignore */ }
        }

        // ---- helpers --------------------------------------------------------

        /// <summary>
        /// 构造一帧合法请求：CheatFrameHeader + UTF-8 JSON 体。
        /// </summary>
        private static byte[] BuildRequestFrame(string module, string op, uint correlationId, string argsJson = null)
        {
            string json = argsJson == null
                ? "{\"module\":\"" + module + "\",\"op\":\"" + op + "\"}"
                : "{\"module\":\"" + module + "\",\"op\":\"" + op + "\",\"args\":" + argsJson + "}";
            byte[] body = Encoding.UTF8.GetBytes(json);
            uint length = (uint)(CheatControlConstants.FrameHeaderSize + body.Length);
            var frame = new byte[length];
            Buffer.BlockCopy(BitConverter.GetBytes(length), 0, frame, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(CheatRequest.KindRequest), 0, frame, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(correlationId), 0, frame, 8, 4);
            Buffer.BlockCopy(body, 0, frame, CheatControlConstants.FrameHeaderSize, body.Length);
            return frame;
        }

        /// <summary>构造一帧故意损坏的请求（length 字段对得上但 JSON 缺 module 字段）。</summary>
        private static byte[] BuildMalformedFrame(uint correlationId)
        {
            byte[] body = Encoding.UTF8.GetBytes("{\"not_a_module\":1}");
            uint length = (uint)(CheatControlConstants.FrameHeaderSize + body.Length);
            var frame = new byte[length];
            Buffer.BlockCopy(BitConverter.GetBytes(length), 0, frame, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(CheatRequest.KindRequest), 0, frame, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(correlationId), 0, frame, 8, 4);
            Buffer.BlockCopy(body, 0, frame, CheatControlConstants.FrameHeaderSize, body.Length);
            return frame;
        }

        /// <summary>
        /// 把响应 ring 上的下一帧解析成 (correlationId, jsonBody)，便于断言。
        /// </summary>
        private (uint corrId, string json) DequeueRespJson()
        {
            Assert.True(_respReader.TryDequeue(out var frame), "期望响应 ring 中有一帧");
            uint length = BitConverter.ToUInt32(frame, 0);
            uint kind = BitConverter.ToUInt32(frame, 4);
            uint corrId = BitConverter.ToUInt32(frame, 8);
            Assert.Equal(CheatRequest.KindResponse, kind);
            int bodyLen = (int)(length - CheatControlConstants.FrameHeaderSize);
            string json = Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
            return (corrId, json);
        }

        // ---- 测试用桩模块 ---------------------------------------------------

        /// <summary>记录所有 Handle 调用并返回预设响应的桩模块。</summary>
        private sealed class FakeModule : ICheatModule
        {
            private readonly Func<CheatRequest, CheatResponse> _handler;

            public FakeModule(string id, Func<CheatRequest, CheatResponse> handler)
            {
                Id = id;
                _handler = handler;
            }

            public string Id { get; }
            public string DisplayName => Id;
            public SessionMask AvailableIn => SessionMask.All;
            public SessionMask ReadOnlyIn => 0;
            public int TickIntervalMs => 0;
            public IReadOnlyList<string> RequiredSymbols => Array.Empty<string>();

            public List<CheatRequest> Calls { get; } = new List<CheatRequest>();

            public void OnRegister(CheatContext ctx) { }
            public void OnSessionEnter(SessionState state) { }
            public void OnSessionExit(SessionState state) { }
            public void Tick(long nowMs) { }
            public void Revert() { }
            public HealthReport GetHealth() => new HealthReport(Id, 0, 0, Array.Empty<string>());

            public CheatResponse Handle(CheatRequest req)
            {
                Calls.Add(req);
                return _handler(req);
            }

            public string Snapshot() => null;
            public void Restore(string state) { }
        }

        // ---- tests ----------------------------------------------------------

        [Fact]
        public void Pump_OnEmptyReqRing_IsNoop()
        {
            var server = new CheatIpcServer(_reqReader, _respWriter);
            server.Pump(0);

            Assert.False(_respReader.TryDequeue(out _));
        }

        [Fact]
        public void RegisterModule_NullModule_Throws()
        {
            var server = new CheatIpcServer(_reqReader, _respWriter);
            Assert.Throws<ArgumentNullException>(() => server.RegisterModule(null));
        }

        [Fact]
        public void Pump_RoutesRequestToModule_AndWritesResponse()
        {
            // 桩模块返回 ok + data:42
            var captured = (CheatRequest)null;
            var module = new FakeModule("player", req =>
            {
                captured = req;
                return CheatResponse.Ok(new Dictionary<string, object> { ["echo"] = req.Op });
            });

            var server = new CheatIpcServer(_reqReader, _respWriter);
            server.RegisterModule(module);

            byte[] frame = BuildRequestFrame("player", "snapshot", correlationId: 7);
            Assert.True(_reqWriter.Enqueue(frame));

            server.Pump(0);

            Assert.Single(module.Calls);
            Assert.Equal("player", captured.Module);
            Assert.Equal("snapshot", captured.Op);
            Assert.Equal(7u, captured.CorrelationId);

            var (corrId, json) = DequeueRespJson();
            Assert.Equal(7u, corrId);
            Assert.Contains("\"ok\":true", json);
            Assert.Contains("\"echo\":\"snapshot\"", json);

            Assert.False(_respReader.TryDequeue(out _));
        }

        [Fact]
        public void Pump_UnknownModule_RepliesModuleNotFound()
        {
            var server = new CheatIpcServer(_reqReader, _respWriter);
            byte[] frame = BuildRequestFrame("ghost", "ping", correlationId: 11);
            Assert.True(_reqWriter.Enqueue(frame));

            server.Pump(0);

            var (corrId, json) = DequeueRespJson();
            Assert.Equal(11u, corrId);
            Assert.Contains("\"ok\":false", json);
            Assert.Contains("\"code\":\"" + CheatIpcServer.ErrorModuleNotFound + "\"", json);
            Assert.Contains("module=ghost", json);
        }

        [Fact]
        public void Pump_ModuleReturnsNull_RepliesOpNotFound()
        {
            var module = new FakeModule("inv", _ => null);
            var server = new CheatIpcServer(_reqReader, _respWriter);
            server.RegisterModule(module);

            byte[] frame = BuildRequestFrame("inv", "weirdOp", correlationId: 21);
            Assert.True(_reqWriter.Enqueue(frame));

            server.Pump(0);

            var (corrId, json) = DequeueRespJson();
            Assert.Equal(21u, corrId);
            Assert.Contains("\"code\":\"" + CheatIpcServer.ErrorOpNotFound + "\"", json);
            Assert.Contains("op=weirdOp", json);
        }

        [Fact]
        public void Pump_ModuleThrows_RepliesInternalViaFromException()
        {
            var module = new FakeModule("crash", _ => throw new InvalidOperationException("boom"));
            var server = new CheatIpcServer(_reqReader, _respWriter);
            server.RegisterModule(module);

            byte[] frame = BuildRequestFrame("crash", "go", correlationId: 33);
            Assert.True(_reqWriter.Enqueue(frame));

            server.Pump(0);

            var (corrId, json) = DequeueRespJson();
            Assert.Equal(33u, corrId);
            Assert.Contains("\"ok\":false", json);
            Assert.Contains("\"code\":\"INTERNAL\"", json);
            // FromException 把异常类型名拼到 message 里
            Assert.Contains("InvalidOperationException", json);
            Assert.Contains("boom", json);
        }

        [Fact]
        public void Pump_MalformedJsonFrame_IsDroppedWithNoResponse()
        {
            var server = new CheatIpcServer(_reqReader, _respWriter);

            byte[] frame = BuildMalformedFrame(correlationId: 99);
            Assert.True(_reqWriter.Enqueue(frame));

            server.Pump(0);

            // 解析失败的请求不应回任何响应
            Assert.False(_respReader.TryDequeue(out _));
        }

        [Fact]
        public void Pump_RoutesByModuleField_ToCorrectRegisteredModule()
        {
            var modA = new FakeModule("a", req => CheatResponse.Ok("A:" + req.Op));
            var modB = new FakeModule("b", req => CheatResponse.Ok("B:" + req.Op));
            var server = new CheatIpcServer(_reqReader, _respWriter);
            server.RegisterModule(modA);
            server.RegisterModule(modB);

            Assert.True(_reqWriter.Enqueue(BuildRequestFrame("a", "x", 1)));
            Assert.True(_reqWriter.Enqueue(BuildRequestFrame("b", "y", 2)));
            Assert.True(_reqWriter.Enqueue(BuildRequestFrame("a", "z", 3)));

            server.Pump(0);

            Assert.Equal(2, modA.Calls.Count);
            Assert.Single(modB.Calls);

            // 响应顺序应与请求一致
            var r1 = DequeueRespJson();
            var r2 = DequeueRespJson();
            var r3 = DequeueRespJson();
            Assert.Equal(1u, r1.corrId);
            Assert.Contains("A:x", r1.json);
            Assert.Equal(2u, r2.corrId);
            Assert.Contains("B:y", r2.json);
            Assert.Equal(3u, r3.corrId);
            Assert.Contains("A:z", r3.json);
        }

        [Fact]
        public void RegisterModule_SameId_OverwritesPrevious()
        {
            var v1 = new FakeModule("dup", _ => CheatResponse.Ok("first"));
            var v2 = new FakeModule("dup", _ => CheatResponse.Ok("second"));
            var server = new CheatIpcServer(_reqReader, _respWriter);
            server.RegisterModule(v1);
            server.RegisterModule(v2);

            Assert.Equal(1, server.ModuleCount);
            Assert.Same(v2, server.GetModule("dup"));
        }
    }
}
