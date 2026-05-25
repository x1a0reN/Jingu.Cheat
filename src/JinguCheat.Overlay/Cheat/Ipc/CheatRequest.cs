using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace JinguCheat.Overlay.Cheat.Ipc
{
    /// <summary>
    /// IPC 请求帧（kind = 0）。详见 design.md §9.3 帧格式。
    /// </summary>
    /// <remarks>
    /// 帧布局（小端）：
    /// <code>
    /// [ 0..3 ] uint32 length         // 包含 header + body 的总字节数
    /// [ 4..7 ] uint32 kind           // 0 = Request
    /// [ 8..11] uint32 correlationId  // 请求 / 响应配对
    /// [12..15] uint32 reserved
    /// [16..N ] UTF-8 JSON body       // { "module": "...", "op": "...", "args": {...} }
    /// </code>
    /// 之所以让 <see cref="Args"/> 用 <see cref="IDictionary{TKey,TValue}"/>（key=string, value=object）
    /// 而不是 <c>JObject</c>：本项目运行在 Unity Mono 精简版上，引入 Newtonsoft.Json 会触发
    /// <c>System.Drawing.Common</c> / <c>System.ModuleHandle</c> 等被 strip 的类型加载失败。
    /// 模块通过本类提供的 <see cref="GetString"/> 等便捷方法读取参数。
    /// </remarks>
    public sealed class CheatRequest
    {
        /// <summary>统一帧头长度（4 × uint32 = 16 字节）。</summary>
        public const int HeaderSize = 16;

        /// <summary>kind 字段值：请求帧。</summary>
        public const uint KindRequest = 0;

        /// <summary>kind 字段值：响应帧。</summary>
        public const uint KindResponse = 1;

        /// <summary>kind 字段值：事件帧。</summary>
        public const uint KindEvent = 2;

        // ---- 字段 ---------------------------------------------------------

        /// <summary>目标模块 Id（与 <see cref="ICheatModule.Id"/> 一致）。</summary>
        public string Module { get; }

        /// <summary>操作名（模块内部约定，例如 "search" / "applyAll" / "snapshot"）。</summary>
        public string Op { get; }

        /// <summary>参数字典，可能为空但永远不为 null；value 由 <see cref="MiniJson"/> 解析出的运行时类型。</summary>
        public IDictionary<string, object> Args { get; }

        /// <summary>请求 / 响应配对 Id，模块在生成 <see cref="CheatResponse"/> 时需要回写。</summary>
        public uint CorrelationId { get; }

        // ---- 构造 ---------------------------------------------------------

        /// <summary>
        /// 直接构造（仅供测试或事件流回放使用，正常路径走 <see cref="Parse"/>）。
        /// </summary>
        public CheatRequest(string module, string op, IDictionary<string, object> args, uint correlationId)
        {
            Module = module ?? string.Empty;
            Op = op ?? string.Empty;
            Args = args ?? new Dictionary<string, object>();
            CorrelationId = correlationId;
        }

        // ---- 解析 ---------------------------------------------------------

        /// <summary>
        /// 从带统一头的字节数组解析请求帧。
        /// </summary>
        /// <param name="frame">完整帧（header + body）。</param>
        /// <returns>解析后的请求对象。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="frame"/> 为 null。</exception>
        /// <exception cref="ArgumentException">长度不足 16 字节、声明长度与实际不符、kind 非 0、JSON 缺字段等。</exception>
        public static CheatRequest Parse(byte[] frame)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            if (frame.Length < HeaderSize)
            {
                throw new ArgumentException(
                    "CheatRequest.Parse: 帧长度 " + frame.Length + " < HeaderSize " + HeaderSize,
                    nameof(frame));
            }

            // 注意：BitConverter 在 x64 / x86 上都是小端，与 C++ 端一致。
            uint length = BitConverter.ToUInt32(frame, 0);
            uint kind = BitConverter.ToUInt32(frame, 4);
            uint correlationId = BitConverter.ToUInt32(frame, 8);
            // reserved at offset 12 ignored

            if (length < HeaderSize || length > frame.Length)
            {
                throw new ArgumentException(
                    "CheatRequest.Parse: header.length=" + length +
                    " 不在 [" + HeaderSize + ", " + frame.Length + "] 区间", nameof(frame));
            }
            if (kind != KindRequest)
            {
                throw new ArgumentException(
                    "CheatRequest.Parse: 期望 kind=Request(0)，实际 " + kind, nameof(frame));
            }

            int bodyLen = (int)(length - HeaderSize);
            string json = bodyLen == 0
                ? "{}"
                : Encoding.UTF8.GetString(frame, HeaderSize, bodyLen);

            return ParseJson(json, correlationId);
        }

        /// <summary>
        /// 从 JSON 文本和已知 correlationId 解析请求体（不含统一头）。
        /// 单元测试与 in-memory loopback 场景使用。
        /// </summary>
        public static CheatRequest ParseJson(string json, uint correlationId)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));

            object root;
            try
            {
                root = MiniJson.Deserialize(json);
            }
            catch (FormatException ex)
            {
                throw new ArgumentException("CheatRequest.Parse: JSON 解析失败 " + ex.Message, nameof(json), ex);
            }

            if (!(root is IDictionary<string, object> dict))
            {
                throw new ArgumentException("CheatRequest.Parse: 帧体根节点必须是 JSON 对象", nameof(json));
            }

            string module = ReadStringField(dict, "module") ?? string.Empty;
            string op = ReadStringField(dict, "op") ?? string.Empty;

            if (string.IsNullOrEmpty(module))
            {
                throw new ArgumentException("CheatRequest.Parse: 缺少 module 字段", nameof(json));
            }
            if (string.IsNullOrEmpty(op))
            {
                throw new ArgumentException("CheatRequest.Parse: 缺少 op 字段", nameof(json));
            }

            IDictionary<string, object> args;
            if (dict.TryGetValue("args", out var argsObj) && argsObj is IDictionary<string, object> argsDict)
            {
                args = argsDict;
            }
            else
            {
                args = new Dictionary<string, object>();
            }

            return new CheatRequest(module, op, args, correlationId);
        }

        // ---- args 便捷访问 ------------------------------------------------

        /// <summary>读取 string 参数；缺失或类型不符返回 <paramref name="defaultValue"/>。</summary>
        public string GetString(string key, string defaultValue = null)
        {
            if (Args == null || !Args.TryGetValue(key, out var v) || v == null) return defaultValue;
            return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        /// <summary>读取整数参数（兼容 long / double）；缺失或类型不符返回 <paramref name="defaultValue"/>。</summary>
        public int GetInt(string key, int defaultValue = 0)
        {
            if (Args == null || !Args.TryGetValue(key, out var v) || v == null) return defaultValue;
            switch (v)
            {
                case long l: return l > int.MaxValue ? int.MaxValue : (l < int.MinValue ? int.MinValue : (int)l);
                case int i: return i;
                case double d: return (int)d;
                case bool b: return b ? 1 : 0;
                case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x): return x;
                default: return defaultValue;
            }
        }

        /// <summary>读取 long 参数；缺失或类型不符返回 <paramref name="defaultValue"/>。</summary>
        public long GetLong(string key, long defaultValue = 0)
        {
            if (Args == null || !Args.TryGetValue(key, out var v) || v == null) return defaultValue;
            switch (v)
            {
                case long l: return l;
                case int i: return i;
                case double d: return (long)d;
                case bool b: return b ? 1 : 0;
                case string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x): return x;
                default: return defaultValue;
            }
        }

        /// <summary>读取双精度参数；缺失或类型不符返回 <paramref name="defaultValue"/>。</summary>
        public double GetDouble(string key, double defaultValue = 0d)
        {
            if (Args == null || !Args.TryGetValue(key, out var v) || v == null) return defaultValue;
            switch (v)
            {
                case double d: return d;
                case long l: return l;
                case int i: return i;
                case bool b: return b ? 1 : 0;
                case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var x): return x;
                default: return defaultValue;
            }
        }

        /// <summary>读取 bool 参数；缺失或类型不符返回 <paramref name="defaultValue"/>。</summary>
        public bool GetBool(string key, bool defaultValue = false)
        {
            if (Args == null || !Args.TryGetValue(key, out var v) || v == null) return defaultValue;
            switch (v)
            {
                case bool b: return b;
                case long l: return l != 0;
                case int i: return i != 0;
                case double d: return Math.Abs(d) > double.Epsilon;
                case string s when bool.TryParse(s, out var x): return x;
                default: return defaultValue;
            }
        }

        /// <summary>读取嵌套对象参数；缺失或类型不符返回空字典（永不返回 null，便于链式调用）。</summary>
        public IDictionary<string, object> GetArgs(string key)
        {
            if (Args != null && Args.TryGetValue(key, out var v) && v is IDictionary<string, object> dict)
            {
                return dict;
            }
            return new Dictionary<string, object>();
        }

        /// <summary>读取数组参数；缺失或类型不符返回空数组。</summary>
        public IList<object> GetList(string key)
        {
            if (Args != null && Args.TryGetValue(key, out var v) && v is IList<object> list)
            {
                return list;
            }
            return new List<object>();
        }

        // ---- helpers ------------------------------------------------------

        private static string ReadStringField(IDictionary<string, object> dict, string key)
        {
            if (!dict.TryGetValue(key, out var v) || v == null) return null;
            return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
        }
    }
}
