using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using JinguCheat.WebHost.Ipc;

namespace JinguCheat.WebHost
{
    /// <summary>
    /// CefSharp 暴露给 Web UI 的 native 对象。注册名为 <c>cheatBridge</c>，
    /// JS 通过 <c>CefSharp.BindObjectAsync('cheatBridge')</c> 后可访问以下方法（CefSharp 自动 PascalCase → camelCase）：
    /// <list type="bullet">
    /// <item><c>cheatBridge.sendRequest(module, op, argsJson, correlationId)</c> → 写一帧 Request 到 req ring</item>
    /// <item><c>cheatBridge.pollResponse()</c> → 读响应 ring 一帧 JSON 体（无则空串）</item>
    /// <item><c>cheatBridge.pollEvent()</c> → 读事件 ring 一帧 JSON 体</item>
    /// <item><c>cheatBridge.getSharedFlags()</c> → 读 emergency / batch 标志位 JSON</item>
    /// <item><c>cheatBridge.requestBatchCancel()</c> → 把共享段 batchCancelRequested 置 1</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// 设计要点：
    /// <list type="number">
    /// <item>所有方法对 JS 同步返回字符串，避免 CefSharp 默认的 Promise 包装在每帧轮询里增加额外开销。</item>
    /// <item>持有的 <see cref="CheatIpcClient"/> 生命周期与 WebHost 进程一致，不会每次调用重建。</item>
    /// <item>MMF 不可用时不抛异常，所有方法返回错误描述（<c>"no-mmf"</c> / <c>"ring-full"</c>），让 JS 端通过返回值降级显示，而不是 throw 进 V8 异常队列。</item>
    /// </list>
    /// </remarks>
    public sealed class CheatBridge
    {
        // 单生产者单消费者的简化模型：JS 的 Promise 串行化决定了同一时刻只会有一个调用，
        // 但 CefSharp 在某些版本上会把不同 native 方法分发到不同线程；用一个轻量 monitor 防御。
        private readonly object _sync = new object();
        private readonly CheatIpcClient _client;

        /// <summary>
        /// 构造 bridge。<paramref name="client"/> 由 <see cref="Program"/> 持有所有权。
        /// </summary>
        public CheatBridge(CheatIpcClient client)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
        }

        /// <summary>
        /// 把请求帧推入 req ring。
        /// </summary>
        /// <param name="moduleName">目标模块 Id（与 <c>ICheatModule.Id</c> 一致）。</param>
        /// <param name="op">操作名（模块内部约定）。</param>
        /// <param name="argsJson">参数 JSON 文本，必须是合法对象 <c>{...}</c>；空串视为 <c>{}</c>。</param>
        /// <param name="correlationId">请求 / 响应配对 Id。CefSharp 把 JS 的 <c>Number</c> 拆成 long，因此用 <see cref="long"/> 容纳；超出 uint 范围的高位会被丢弃。</param>
        /// <returns>成功返回 <c>"OK"</c>；失败返回错误描述字符串（<c>"no-mmf"</c> / <c>"ring-full"</c> / <c>"bad-args"</c> / <c>"bad-json"</c> 等）。</returns>
        public string SendRequest(string moduleName, string op, string argsJson, long correlationId)
        {
            if (string.IsNullOrEmpty(moduleName)) return "bad-args:module";
            if (string.IsNullOrEmpty(op)) return "bad-args:op";

            // 接收的 argsJson 字符串先做轻量校验：必须是 JSON 对象。
            // 如果上层 JS 已经 JSON.stringify 过参数对象，这里就是再走一遍 MiniJson 解析。
            // 之所以不直接拼字符串：argsJson 用户可控，原样塞进帧体可能含恶意 JSON 注入 module/op；
            // 解析后再用 MiniJson.Serialize 重新生成保证结构干净。
            string argsCanonical;
            try
            {
                if (string.IsNullOrEmpty(argsJson) || argsJson.Trim().Length == 0)
                {
                    argsCanonical = "{}";
                }
                else
                {
                    var parsed = MiniJson.Deserialize(argsJson);
                    if (!(parsed is IDictionary<string, object>))
                    {
                        return "bad-json:args-must-be-object";
                    }
                    argsCanonical = MiniJson.Serialize(parsed);
                }
            }
            catch (Exception ex)
            {
                return "bad-json:" + ex.Message;
            }

            // 装配帧体。直接拼接字符串是因为 module / op 已通过我们这层校验，
            // 且要走 MiniJson.WriteString 转义保证特殊字符正确。
            var bodyDict = new Dictionary<string, object>(4)
            {
                ["module"] = moduleName,
                ["op"] = op,
                ["correlationId"] = correlationId,
            };
            // args 已经是合法 JSON 对象文本，反序列化后塞回 dict，再统一序列化。
            try
            {
                bodyDict["args"] = MiniJson.Deserialize(argsCanonical);
            }
            catch
            {
                bodyDict["args"] = new Dictionary<string, object>();
            }

            string bodyJson = MiniJson.Serialize(bodyDict);
            byte[] body = Encoding.UTF8.GetBytes(bodyJson);

            int frameLen = CheatControlConstants.FrameHeaderSize + body.Length;
            if ((uint)frameLen > CheatControlConstants.ReqRingSize)
            {
                return "frame-too-large:" + frameLen;
            }

            byte[] frame = new byte[frameLen];
            // CheatFrameHeader 布局：length(4) + kind(4) + correlationId(4) + reserved(4)
            Buffer.BlockCopy(BitConverter.GetBytes((uint)frameLen), 0, frame, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(CheatControlConstants.KindRequest), 0, frame, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes((uint)correlationId), 0, frame, 8, 4);
            // reserved 已默认 0
            Buffer.BlockCopy(body, 0, frame, CheatControlConstants.FrameHeaderSize, body.Length);

            lock (_sync)
            {
                if (!_client.IsAvailable)
                {
                    // 触发一次延迟打开尝试（IsAvailable 不会主动重试，但 TrySendRequest 会）。
                    if (!_client.TrySendRequest(frame))
                    {
                        return _client.IsAvailable ? "ring-full" : ("no-mmf:" + _client.LastError);
                    }
                    return "OK";
                }
                if (!_client.TrySendRequest(frame))
                {
                    return _client.IsAvailable ? "ring-full" : ("no-mmf:" + _client.LastError);
                }
                return "OK";
            }
        }

        /// <summary>
        /// 取一条响应帧并返回其 JSON body 文本，并把 16 字节 CheatFrameHeader 中的
        /// <c>correlationId</c> 注入响应 JSON 顶层，便于 JS 端做请求/响应配对。
        /// </summary>
        /// <remarks>
        /// CheatResponse.ToJson() 不包含 correlationId（它写在 frame header 里）。
        /// JS 端只能读到 PollResponse 返回的字符串，因此必须在这一层把 header 中的
        /// correlationId 解析出来注入到 body JSON：
        /// <code>{ "correlationId": 42, "ok": true, "data": ... }</code>
        /// 帧体本身已经是合法 JSON 对象，做一次 MiniJson 解析 + 注入字段 + 重新序列化，
        /// 频率为 UI 调用频率（远低于 100Hz 轮询），开销可忽略。
        /// </remarks>
        /// <returns>响应 JSON；无可读帧或 MMF 不可用时返回空串。</returns>
        public string PollResponse()
        {
            lock (_sync)
            {
                byte[] frame = _client.PollResponse();
                if (frame == null) return string.Empty;
                if (frame.Length < CheatControlConstants.FrameHeaderSize) return string.Empty;

                uint correlationId = BitConverter.ToUInt32(frame, 8);
                string body = ExtractBody(frame);
                if (string.IsNullOrEmpty(body)) return string.Empty;

                // 解析 body JSON，把 correlationId 注入顶层。失败时 fallback 用字符串拼接。
                try
                {
                    var parsed = MiniJson.Deserialize(body) as IDictionary<string, object>;
                    if (parsed != null)
                    {
                        parsed["correlationId"] = (long)correlationId;
                        return MiniJson.Serialize(parsed);
                    }
                }
                catch
                {
                    // 解析失败极少见（只可能是模块发送了非对象 JSON），fallthrough 到拼接。
                }

                // 兜底：原 body 不是对象时，外层包一层。
                return "{\"correlationId\":" + correlationId + ",\"ok\":false," +
                       "\"error\":{\"code\":\"BAD_RESPONSE\",\"message\":\"non-object body\"}}";
            }
        }

        /// <summary>取一条事件帧并返回其 JSON body 文本。事件帧 correlationId 固定为 0，无需注入。</summary>
        public string PollEvent()
        {
            lock (_sync)
            {
                byte[] frame = _client.PollEvent();
                return ExtractBody(frame);
            }
        }

        /// <summary>
        /// 读共享段头部标志位。返回结构：
        /// <code>{ "available": bool, "emergency": bool, "batchInProgress": bool, "batchPercent": int, "lastError": string }</code>
        /// JS 可每秒轮询一次。
        /// </summary>
        public string GetSharedFlags()
        {
            // 主动驱动一次延迟 OpenExisting 重试。GetSharedFlags 是 JS 端 1Hz 轮询,
            // 让"WebHost 早于 CheatManager 起来 / 共享段后建好"这种正常时序能透明恢复。
            // 内部带 1s 节流,真正打开成功后此调用变成 O(1) 早返回。
            _client.TryEnsureOpen();

            // 不上锁也安全（只读 4 字节字段在 x64 上原子），但与 _client 内部的 _sync 嵌套统一一下。
            var dict = new Dictionary<string, object>(5)
            {
                ["available"] = _client.IsAvailable,
                ["emergency"] = _client.EmergencyFlag,
                ["batchInProgress"] = _client.BatchInProgress,
                ["batchPercent"] = _client.BatchPercent,
                ["lastError"] = _client.LastError,
            };
            return MiniJson.Serialize(dict);
        }

        /// <summary>
        /// 把共享段的 <c>batchCancelRequested</c> 置 1。
        /// </summary>
        /// <returns><c>"OK"</c> 表示写入成功；MMF 不可用时返回 <c>"no-mmf"</c>。</returns>
        public string RequestBatchCancel()
        {
            return _client.RequestBatchCancel() ? "OK" : "no-mmf";
        }

        // ---- helpers ------------------------------------------------------

        /// <summary>
        /// 从带 16 字节 CheatFrameHeader 的完整帧中切出 JSON body 文本。
        /// 帧为 null 或长度不足时返回空串。
        /// </summary>
        private static string ExtractBody(byte[] frame)
        {
            if (frame == null) return string.Empty;
            if (frame.Length < CheatControlConstants.FrameHeaderSize) return string.Empty;
            int bodyLen = frame.Length - CheatControlConstants.FrameHeaderSize;
            if (bodyLen <= 0) return string.Empty;
            return Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
        }
    }
}
