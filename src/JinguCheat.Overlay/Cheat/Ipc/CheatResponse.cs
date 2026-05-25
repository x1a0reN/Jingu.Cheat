using System;
using System.Collections.Generic;
using System.Text;

namespace JinguCheat.Overlay.Cheat.Ipc
{
    /// <summary>
    /// IPC 响应帧（kind = 1）。详见 design.md §9.3 帧格式。
    /// </summary>
    /// <remarks>
    /// JSON 体格式：
    /// <code>
    /// 成功：{ "ok": true, "data": ... [, "meta": { ... }] }
    /// 失败：{ "ok": false, "error": { "code": "...", "message": "..." } }
    /// </code>
    /// 帧头由 <see cref="CheatIpcServer"/> 通过 <c>RingBufferWriter</c> 写入（任务 4.2），
    /// 本类只关心帧体的 JSON 序列化，并提供 <see cref="ToFrame"/> 便捷方法把 header + body
    /// 一次性打包给 in-memory 测试 / 单进程 loopback 使用。
    /// </remarks>
    public sealed class CheatResponse
    {
        // ---- 字段 ---------------------------------------------------------

        /// <summary>是否成功。</summary>
        public bool IsOk { get; }

        /// <summary>成功时的载荷，可以是任意 <see cref="MiniJson"/> 支持的对象树；失败时为 null。</summary>
        public object Data { get; }

        /// <summary>失败错误码（仅 <see cref="IsOk"/> = false 时有效）。</summary>
        public string ErrorCode { get; }

        /// <summary>失败错误描述。</summary>
        public string ErrorMessage { get; }

        /// <summary>可选 meta 字段（如 <c>elapsedMs</c>），允许为空。</summary>
        public IDictionary<string, object> Meta { get; }

        // ---- 构造 ---------------------------------------------------------

        private CheatResponse(bool isOk, object data, string code, string message, IDictionary<string, object> meta)
        {
            IsOk = isOk;
            Data = data;
            ErrorCode = code;
            ErrorMessage = message;
            Meta = meta;
        }

        // ---- 静态工厂 -----------------------------------------------------

        /// <summary>构造成功响应。<paramref name="data"/> 允许为 null，表示无业务载荷。</summary>
        public static CheatResponse Ok(object data = null, IDictionary<string, object> meta = null)
        {
            return new CheatResponse(true, data, null, null, meta);
        }

        /// <summary>
        /// 构造失败响应。
        /// </summary>
        /// <param name="code">短错误码（大写蛇形，例如 <c>MODULE_NOT_FOUND</c> / <c>REFLECTION_MISSING</c>）。</param>
        /// <param name="message">人类可读描述，将原样推送到 Web_UI。</param>
        public static CheatResponse Error(string code, string message)
        {
            return new CheatResponse(
                false, null,
                string.IsNullOrEmpty(code) ? "UNKNOWN" : code,
                message ?? string.Empty,
                null);
        }

        /// <summary>
        /// 把任意未捕获异常映射为统一错误响应。错误码为 <c>INTERNAL</c>，
        /// 错误信息携带异常类型名以便定位。
        /// </summary>
        public static CheatResponse FromException(Exception ex)
        {
            if (ex == null) return Error("INTERNAL", "null exception");

            string typeName = ex.GetType().Name;
            string message = string.IsNullOrEmpty(ex.Message)
                ? typeName
                : typeName + ": " + ex.Message;
            return new CheatResponse(false, null, "INTERNAL", message, null);
        }

        // ---- 序列化 -------------------------------------------------------

        /// <summary>
        /// 把响应序列化为 UTF-16 JSON 字符串（不含统一头）。
        /// </summary>
        public string ToJson()
        {
            var root = new Dictionary<string, object>(3);
            root["ok"] = IsOk;
            if (IsOk)
            {
                if (Data != null) root["data"] = Data;
                if (Meta != null && Meta.Count > 0) root["meta"] = Meta;
            }
            else
            {
                var err = new Dictionary<string, object>(2)
                {
                    ["code"] = ErrorCode ?? "UNKNOWN",
                    ["message"] = ErrorMessage ?? string.Empty,
                };
                root["error"] = err;
            }
            return MiniJson.Serialize(root);
        }

        /// <summary>
        /// 序列化为带统一头的完整字节帧。便于测试在不依赖 RingBuffer 的情况下走完整链路。
        /// </summary>
        /// <param name="correlationId">回写请求的 <see cref="CheatRequest.CorrelationId"/>。</param>
        public byte[] ToFrame(uint correlationId)
        {
            byte[] body = Encoding.UTF8.GetBytes(ToJson());
            uint length = (uint)(CheatRequest.HeaderSize + body.Length);
            var frame = new byte[length];

            Buffer.BlockCopy(BitConverter.GetBytes(length), 0, frame, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(CheatRequest.KindResponse), 0, frame, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(correlationId), 0, frame, 8, 4);
            // reserved at offset 12 已默认为 0
            Buffer.BlockCopy(body, 0, frame, CheatRequest.HeaderSize, body.Length);

            return frame;
        }
    }
}
