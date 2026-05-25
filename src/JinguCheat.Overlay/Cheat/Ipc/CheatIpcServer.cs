using System;
using System.Collections.Generic;

// 注意：本文件刻意不 `using JinguCheat.Overlay.Bootstrap`，
// 因为 Cheat 命名空间下另存在一个尚未实现的 TaggedLogger 占位类（任务 6.7）。
// 使用全限定名 Bootstrap.TaggedLogger 以避免在 6.7 实现后仍然能编译，
// 也明确表达"router 当前依赖的是 Bootstrap 提供的稳定日志器"。

namespace JinguCheat.Overlay.Cheat.Ipc
{
    /// <summary>
    /// CheatControlBlock 请求 / 响应 router。详见 design.md §9.5。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 由 Cheat_Manager.Tick 每帧调用 <see cref="Pump"/>，从请求 ring 取帧、按 <see cref="CheatRequest.Module"/>
    /// 路由到 <see cref="ICheatModule.Handle"/>、并把响应写回响应 ring。
    /// </para>
    /// <para>
    /// 设计取舍：
    /// <list type="number">
    /// <item><description>
    /// <b>单帧处理上限</b>：<see cref="MaxFramesPerPump"/> 防止 ring 在异常压力下让 Cheat_Manager.Tick 一帧
    /// 永远卡住。剩余帧留到下一帧再处理，对 60Hz tick + Web_UI 的请求频率是足够的余量。
    /// </description></item>
    /// <item><description>
    /// <b>解析失败丢帧不回包</b>：损坏的请求帧通常 correlationId 也已不可信，强行写一个错误响应反而
    /// 可能错配到其他在途请求。这里只记录日志、丢弃，由 Web_UI 的请求超时机制兜底。
    /// </description></item>
    /// <item><description>
    /// <b>模块异常统一封装</b>：任何 <see cref="ICheatModule.Handle"/> 抛出都被捕获并通过
    /// <see cref="CheatResponse.FromException"/> 包成 <c>INTERNAL</c> 响应；同时按
    /// <c>module + op</c> 记日志，方便事后定位。
    /// </description></item>
    /// <item><description>
    /// <b>响应 ring 满</b>：保守丢弃响应而不阻塞主线程；UI 端会因请求超时而重试，比"等到 ring 排空"
    /// 更可控。后续可结合 §9.4 的速率上限把"丢响应"事件透出到 toast。
    /// </description></item>
    /// </list>
    /// </para>
    /// </remarks>
    public sealed class CheatIpcServer
    {
        // ---- 通用错误码常量（暴露给模块复用，避免拼写错误） ------------------

        /// <summary>请求 module 字段未注册到本 router。</summary>
        public const string ErrorModuleNotFound = "MODULE_NOT_FOUND";

        /// <summary>module 已注册但不识别该 op，或模块返回 null 表示无对应处理器。</summary>
        public const string ErrorOpNotFound = "OP_NOT_FOUND";

        /// <summary>请求参数校验失败（缺字段、类型不符、越界等）。</summary>
        public const string ErrorBadRequest = "BAD_REQUEST";

        /// <summary>反射符号缺失，<see cref="GameBridge.GameBridge"/> 无法解析对应 Type / Field / Method。</summary>
        public const string ErrorReflectionMissing = "REFLECTION_MISSING";

        /// <summary>目标字段类型不在 <c>ConvertIfNeeded</c> 支持范围内。</summary>
        public const string ErrorUnsupportedType = "UNSUPPORTED_TYPE";

        /// <summary>系统繁忙（主线程派发队列积压超过 <c>BusyThreshold</c>）。</summary>
        public const string ErrorBusy = "BUSY";

        /// <summary>当前会话状态禁止该操作（模块的 <c>AvailableIn</c> 不包含当前 <see cref="SessionState"/>）。</summary>
        public const string ErrorSessionForbidden = "SESSION_FORBIDDEN";

        /// <summary>紧急关闭已激活，所有写入 API 暂时停摆。</summary>
        public const string ErrorEmergencyDisabled = "EMERGENCY_DISABLED";

        /// <summary>UI 引用的子窗口 / 面板未找到（如剧情触发器面板已关闭）。</summary>
        public const string ErrorWindowNotFound = "WINDOW_NOT_FOUND";

        /// <summary>战斗专用模块在非战斗状态下被调用。</summary>
        public const string ErrorCombatForbidden = "COMBAT_FORBIDDEN";

        // ---- 调度参数 -----------------------------------------------------

        /// <summary>
        /// 单次 <see cref="Pump"/> 最多处理的请求帧数。Web_UI 在正常负载下每帧 1~3 个请求，
        /// 64 帧上限既能吸收突发，又能保证最坏情况下 Pump 单次 ≪ 1ms。
        /// </summary>
        public const int MaxFramesPerPump = 64;

        // ---- 实例字段 -----------------------------------------------------

        private readonly Dictionary<string, ICheatModule> _byId =
            new Dictionary<string, ICheatModule>(StringComparer.Ordinal);

        private readonly RingBufferReader _reqReader;
        private readonly RingBufferWriter _respWriter;
        private readonly Bootstrap.TaggedLogger _log;

        // ---- 构造 ---------------------------------------------------------

        /// <summary>
        /// 构造 router。
        /// </summary>
        /// <param name="reqReader">请求 ring 的读端（来自 <see cref="CheatSharedSegment"/>）。</param>
        /// <param name="respWriter">响应 ring 的写端。</param>
        /// <param name="log">可选日志器；为 null 时所有日志被丢弃（便于单元测试）。</param>
        /// <exception cref="ArgumentNullException"><paramref name="reqReader"/> 或 <paramref name="respWriter"/> 为 null。</exception>
        public CheatIpcServer(RingBufferReader reqReader, RingBufferWriter respWriter, Bootstrap.TaggedLogger log = null)
        {
            _reqReader = reqReader ?? throw new ArgumentNullException(nameof(reqReader));
            _respWriter = respWriter ?? throw new ArgumentNullException(nameof(respWriter));
            _log = log;
        }

        // ---- 模块注册 -----------------------------------------------------

        /// <summary>已注册模块数量，用于诊断与测试。</summary>
        public int ModuleCount => _byId.Count;

        /// <summary>
        /// 注册一个模块。重复注册同 Id 时后写覆盖前写（便于热更场景）。
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="module"/> 为 null。</exception>
        /// <exception cref="ArgumentException">模块 Id 为空字符串。</exception>
        public void RegisterModule(ICheatModule module)
        {
            if (module == null) throw new ArgumentNullException(nameof(module));
            if (string.IsNullOrEmpty(module.Id))
            {
                throw new ArgumentException("CheatIpcServer.RegisterModule: module.Id 不能为空。", nameof(module));
            }

            _byId[module.Id] = module;
        }

        /// <summary>
        /// 获取已注册模块；不存在返回 null。
        /// </summary>
        public ICheatModule GetModule(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            return _byId.TryGetValue(id, out var m) ? m : null;
        }

        // ---- 主泵 ---------------------------------------------------------

        /// <summary>
        /// 由 Cheat_Manager.Tick 每帧调用一次。详见 design.md §9.5。
        /// </summary>
        /// <param name="nowMs">当前帧时间戳（毫秒）。当前实现暂未使用，保留以便后续接 BUSY / 节流统计。</param>
        public void Pump(long nowMs)
        {
            int processed = 0;
            while (processed < MaxFramesPerPump && _reqReader.TryDequeue(out var frameBytes))
            {
                processed++;

                // ---- 1) 解析帧体 -----------------------------------------
                // 解析失败时 correlationId 已不可信，无法回包，仅记录日志丢弃。
                CheatRequest req;
                try
                {
                    req = CheatRequest.Parse(frameBytes);
                }
                catch (Exception ex)
                {
                    _log?.Exception("CheatIpcServer.Parse", ex);
                    continue;
                }

                // ---- 2) 路由到模块 ---------------------------------------
                CheatResponse resp;
                try
                {
                    if (!_byId.TryGetValue(req.Module, out var module))
                    {
                        // module 字段未注册 → MODULE_NOT_FOUND
                        resp = CheatResponse.Error(
                            ErrorModuleNotFound,
                            "module=" + req.Module);
                    }
                    else
                    {
                        // 模块返回 null 视为不识别该 op
                        resp = module.Handle(req)
                            ?? CheatResponse.Error(
                                ErrorOpNotFound,
                                "module=" + req.Module + " op=" + req.Op);
                    }
                }
                catch (Exception ex)
                {
                    // 模块抛出未捕获异常：包成 INTERNAL 错误，并记录详细堆栈
                    _log?.Exception(
                        "CheatIpcServer.Handle " + req.Module + "." + req.Op,
                        ex);
                    resp = CheatResponse.FromException(ex);
                }

                // ---- 3) 写回响应 -----------------------------------------
                byte[] respFrame;
                try
                {
                    respFrame = resp.ToFrame(req.CorrelationId);
                }
                catch (Exception ex)
                {
                    // 响应序列化失败：通常意味着模块返回了无法 JSON 化的对象。
                    // 退化为最小错误响应再试一次；若仍失败则丢弃。
                    _log?.Exception(
                        "CheatIpcServer.ToFrame " + req.Module + "." + req.Op,
                        ex);
                    try
                    {
                        respFrame = CheatResponse
                            .Error(ErrorBadRequest, "response not serializable")
                            .ToFrame(req.CorrelationId);
                    }
                    catch
                    {
                        continue;
                    }
                }

                if (!_respWriter.Enqueue(respFrame))
                {
                    _log?.Warning(
                        "响应 ring 已满，丢弃响应 module=" + req.Module +
                        " op=" + req.Op + " corrId=" + req.CorrelationId);
                }
            }
        }
    }
}
