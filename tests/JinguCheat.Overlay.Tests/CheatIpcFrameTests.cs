using System;
using System.Collections.Generic;
using System.Text;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// IPC 帧基本类型（CheatRequest / CheatResponse / MiniJson）单元测试。
    /// 详见 design.md §9.3 帧格式。
    /// </summary>
    public class CheatIpcFrameTests
    {
        // ---- MiniJson ------------------------------------------------------

        [Fact]
        public void MiniJson_RoundTrip_PreservesPrimitives()
        {
            var src = new Dictionary<string, object>
            {
                ["s"] = "hello \"world\"\n",
                ["i"] = 42L,
                ["d"] = 3.5,
                ["b"] = true,
                ["n"] = null,
                ["arr"] = new List<object> { 1L, 2L, "three" },
                ["sub"] = new Dictionary<string, object> { ["k"] = "v" },
            };

            string json = MiniJson.Serialize(src);
            var back = (IDictionary<string, object>)MiniJson.Deserialize(json);

            Assert.Equal("hello \"world\"\n", back["s"]);
            Assert.Equal(42L, back["i"]);
            Assert.Equal(3.5, (double)back["d"], 9);
            Assert.Equal(true, back["b"]);
            Assert.Null(back["n"]);
            var arr = (IList<object>)back["arr"];
            Assert.Equal(3, arr.Count);
            Assert.Equal("three", arr[2]);
            var sub = (IDictionary<string, object>)back["sub"];
            Assert.Equal("v", sub["k"]);
        }

        [Fact]
        public void MiniJson_Deserialize_RejectsTrailingGarbage()
        {
            Assert.Throws<FormatException>(() => MiniJson.Deserialize("{}xxx"));
        }

        // ---- CheatRequest --------------------------------------------------

        [Fact]
        public void CheatRequest_Parse_ReadsHeaderAndBody()
        {
            string body = "{\"module\":\"inventory\",\"op\":\"search\",\"args\":{\"keyword\":\"丹\",\"max\":200}}";
            byte[] frame = BuildFrame(CheatRequest.KindRequest, correlationId: 17, body);

            var req = CheatRequest.Parse(frame);

            Assert.Equal("inventory", req.Module);
            Assert.Equal("search", req.Op);
            Assert.Equal(17u, req.CorrelationId);
            Assert.Equal("丹", req.GetString("keyword"));
            Assert.Equal(200, req.GetInt("max"));
        }

        [Fact]
        public void CheatRequest_Parse_AllowsMissingArgs()
        {
            string body = "{\"module\":\"player\",\"op\":\"snapshot\"}";
            byte[] frame = BuildFrame(CheatRequest.KindRequest, 0, body);

            var req = CheatRequest.Parse(frame);

            Assert.Equal("player", req.Module);
            Assert.Equal("snapshot", req.Op);
            Assert.NotNull(req.Args);
            Assert.Empty(req.Args);
        }

        [Fact]
        public void CheatRequest_Parse_RejectsWrongKind()
        {
            byte[] frame = BuildFrame(CheatRequest.KindResponse, 1, "{\"module\":\"x\",\"op\":\"y\"}");
            Assert.Throws<ArgumentException>(() => CheatRequest.Parse(frame));
        }

        [Fact]
        public void CheatRequest_Parse_RejectsTooShortFrame()
        {
            Assert.Throws<ArgumentException>(() => CheatRequest.Parse(new byte[8]));
        }

        [Fact]
        public void CheatRequest_Parse_RejectsMissingModule()
        {
            byte[] frame = BuildFrame(CheatRequest.KindRequest, 0, "{\"op\":\"x\"}");
            Assert.Throws<ArgumentException>(() => CheatRequest.Parse(frame));
        }

        [Fact]
        public void CheatRequest_GetBool_AcceptsNumericFallback()
        {
            var req = new CheatRequest("m", "o", new Dictionary<string, object>
            {
                ["flag1"] = 1L,
                ["flag0"] = 0L,
                ["flagTrue"] = true,
            }, 0);

            Assert.True(req.GetBool("flag1"));
            Assert.False(req.GetBool("flag0"));
            Assert.True(req.GetBool("flagTrue"));
            Assert.False(req.GetBool("missing"));
        }

        // ---- CheatResponse -------------------------------------------------

        [Fact]
        public void CheatResponse_Ok_HasOkTrueAndData()
        {
            var resp = CheatResponse.Ok(new Dictionary<string, object> { ["x"] = 1L });
            string json = resp.ToJson();
            var dict = (IDictionary<string, object>)MiniJson.Deserialize(json);

            Assert.True((bool)dict["ok"]);
            var data = (IDictionary<string, object>)dict["data"];
            Assert.Equal(1L, data["x"]);
            Assert.False(dict.ContainsKey("error"));
        }

        [Fact]
        public void CheatResponse_Error_HasErrorBlock()
        {
            var resp = CheatResponse.Error("MODULE_NOT_FOUND", "x");
            string json = resp.ToJson();
            var dict = (IDictionary<string, object>)MiniJson.Deserialize(json);

            Assert.False((bool)dict["ok"]);
            var err = (IDictionary<string, object>)dict["error"];
            Assert.Equal("MODULE_NOT_FOUND", err["code"]);
            Assert.Equal("x", err["message"]);
            Assert.False(dict.ContainsKey("data"));
        }

        [Fact]
        public void CheatResponse_FromException_UsesInternalCode()
        {
            var resp = CheatResponse.FromException(new InvalidOperationException("boom"));
            var dict = (IDictionary<string, object>)MiniJson.Deserialize(resp.ToJson());
            var err = (IDictionary<string, object>)dict["error"];

            Assert.Equal("INTERNAL", err["code"]);
            Assert.Contains("InvalidOperationException", (string)err["message"]);
            Assert.Contains("boom", (string)err["message"]);
        }

        [Fact]
        public void CheatResponse_ToFrame_RoundTripsThroughHeader()
        {
            var resp = CheatResponse.Ok(new Dictionary<string, object> { ["k"] = "v" });
            byte[] frame = resp.ToFrame(correlationId: 42);

            uint length = BitConverter.ToUInt32(frame, 0);
            uint kind = BitConverter.ToUInt32(frame, 4);
            uint corr = BitConverter.ToUInt32(frame, 8);

            Assert.Equal((uint)frame.Length, length);
            Assert.Equal(CheatRequest.KindResponse, kind);
            Assert.Equal(42u, corr);

            string body = Encoding.UTF8.GetString(frame, CheatRequest.HeaderSize, frame.Length - CheatRequest.HeaderSize);
            var dict = (IDictionary<string, object>)MiniJson.Deserialize(body);
            Assert.True((bool)dict["ok"]);
        }

        // ---- helpers -------------------------------------------------------

        private static byte[] BuildFrame(uint kind, uint correlationId, string body)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body);
            uint length = (uint)(CheatRequest.HeaderSize + payload.Length);
            var frame = new byte[length];
            Buffer.BlockCopy(BitConverter.GetBytes(length), 0, frame, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(kind), 0, frame, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(correlationId), 0, frame, 8, 4);
            Buffer.BlockCopy(payload, 0, frame, CheatRequest.HeaderSize, payload.Length);
            return frame;
        }
    }
}
