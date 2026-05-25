using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

// 注意：本文件刻意不 `using JinguCheat.Overlay.Bootstrap`。
// `Cheat` 命名空间下另存在一个尚未实现的 TaggedLogger 占位（任务 6.7），
// 一旦 `using` 进来会撞上同名类型；改用全限定 `Bootstrap.TaggedLogger`，
// 这样 6.7 落地后本文件不会被牵连出歧义错误。

namespace JinguCheat.Overlay.Cheat.Ipc
{
    // -------------------------------------------------------------------------
    // CheatEventStream.cs
    //
    // 单生产者事件推送器：把业务侧产生的 toast / banner / batch-progress /
    // live-watch / combat-tick / combat-log / time-tick / session-changed 等
    // 事件序列化成 UTF-8 JSON、按 §9.3 的 CheatFrameHeader（kind = 2）打包，
    // 通过 RingBufferWriter 写入共享段的事件 ring。
    //
    // 关键不变量：
    //   1) 单生产者：本类不假设跨线程并发推送；如有多个写源，需要外部串行化或用 lock。
    //      本类内部对 _lastSent 做了 lock 保护，用以防御调用方"无意中"在 BatchOp 与 Tick
    //      之间偶发并发，但帧写入仍依赖 RingBufferWriter 自身的单生产者契约。
    //   2) 节流按 topic 维度：design.md §9.4 给出每类事件的频率上限，
    //      DefaultThrottleTable 把那张表静态化。Push 的 minIntervalMs <= 0 时
    //      回退到表里的默认值；> 0 时以调用方指定为准（覆盖默认）。
    //   3) ring 满 / 帧过大不抛异常：仅返回 false 并写 Warning 日志；
    //      事件流是"软丢失"语义，UI 端不应依赖事件保证完备性。
    //   4) correlationId 固定为 0：事件帧没有请求方，design.md §9.3 明确规定。
    // -------------------------------------------------------------------------

    /// <summary>
    /// 事件流推送器。详见 design.md §9.3 / §9.4，及 tasks.md 4.4。
    /// </summary>
    public sealed partial class CheatEventStream
    {
        // ---- 标准 topic 常量（暴露给模块复用，避免拼写错误） -----------------

        /// <summary>会话状态切换：<c>{ from: "Field", to: "Combat" }</c>。</summary>
        public const string TopicSessionChanged = "session-changed";

        /// <summary>批量操作进度：<c>{ id, percent, current, total }</c>。每帧最多一次。</summary>
        public const string TopicBatchProgress = "batch-progress";

        /// <summary>反射控制台 Live Watch：<c>{ paths: [...] }</c>。每 200ms 推送一次。</summary>
        public const string TopicLiveWatch = "live-watch";

        /// <summary>战斗实时数据帧：<c>{ roles: [...] }</c>。每 200ms 推送一次。</summary>
        public const string TopicCombatTick = "combat-tick";

        /// <summary>战斗日志增量。事件驱动，每 50ms 合批一次。</summary>
        public const string TopicCombatLog = "combat-log";

        /// <summary>时间面板时钟：1Hz 推送。</summary>
        public const string TopicTimeTick = "time-tick";

        /// <summary>模块健康状态变化（用于 R24.5 健康面板）。</summary>
        public const string TopicHealthChanged = "health-changed";

        /// <summary>Toast 提示：<c>{ level, text }</c>。事件驱动。</summary>
        public const string TopicToast = "toast";

        /// <summary>Banner 横幅：<c>{ level, text }</c>。事件驱动。</summary>
        public const string TopicBanner = "banner";

        /// <summary>profile 切换通知（R23.6）。</summary>
        public const string TopicProfileChanged = "profile-changed";

        /// <summary>热键冲突（R22.2 录制流程）。</summary>
        public const string TopicHotkeyConflict = "hotkey-conflict";

        /// <summary>QuickBar 编辑请求（R22.6 长按 1 秒）。</summary>
        public const string TopicQuickbarEdit = "quickbar-edit";

        /// <summary>当前激活的小游戏窗口（R18 模块）。</summary>
        public const string TopicActiveMinigame = "active-minigame";

        /// <summary>
        /// 默认节流表（design.md §9.4）。
        /// <list type="bullet">
        /// <item><description><see cref="TopicLiveWatch"/> = 200ms（R20.5）。</description></item>
        /// <item><description><see cref="TopicCombatTick"/> = 200ms（R17.7）。</description></item>
        /// <item><description><see cref="TopicCombatLog"/> = 50ms 合批。</description></item>
        /// <item><description><see cref="TopicTimeTick"/> = 1000ms（R13.7）。</description></item>
        /// <item><description><see cref="TopicBatchProgress"/> = 16ms（每帧最多一次，≈60Hz）。</description></item>
        /// </list>
        /// 未列出的 topic 视为"事件驱动、不节流"。
        /// </summary>
        internal static readonly Dictionary<string, int> DefaultThrottleTable =
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                { TopicLiveWatch, 200 },
                { TopicCombatTick, 200 },
                { TopicCombatLog, 50 },
                { TopicTimeTick, 1000 },
                { TopicBatchProgress, 16 },
            };

        // ---- 实例字段 -----------------------------------------------------

        private readonly RingBufferWriter _writer;
        private readonly CheatSharedSegment _segment;
        private readonly Bootstrap.TaggedLogger _log;
        private readonly Func<long> _nowProvider;

        /// <summary>
        /// 每个 topic 最近一次成功推送的逻辑时间（毫秒）。
        /// 之所以加锁：单生产者契约不保证一定单线程，BatchOperationRunner 在主线程之外
        /// 调用 PushToast/Push 的失败路径也可能并发。开销很小（短 lock + 字典 lookup）。
        /// </summary>
        private readonly Dictionary<string, long> _lastSent =
            new Dictionary<string, long>(StringComparer.Ordinal);

        private readonly object _sync = new object();

        /// <summary>
        /// 默认 monotonic 时钟。<see cref="Stopwatch"/> 单调、不受系统时间调整影响，
        /// 也不像 <c>Environment.TickCount</c> 那样受 32 位回卷困扰，是节流计算的首选。
        /// </summary>
        private static readonly Stopwatch DefaultClock = Stopwatch.StartNew();

        // ---- 构造 ---------------------------------------------------------

        /// <summary>
        /// 构造事件流。
        /// </summary>
        /// <param name="writer">事件 ring 的写端（来自 <see cref="CheatSharedSegment"/>）。</param>
        /// <param name="log">可选日志器；为 null 时所有 Warning / Exception 日志被丢弃，便于单元测试。</param>
        /// <param name="nowProvider">
        /// 可选时钟注入。为 null 时使用进程级 <see cref="Stopwatch"/>。
        /// 单元测试可注入虚拟时钟以避免真实 sleep。
        /// </param>
        /// <param name="segment">
        /// 可选共享段引用。仅 <see cref="SetEmergencyFlag(bool)"/> 用到——它需要把
        /// 紧急关闭标志直接写到 <see cref="CheatSharedSegment.EmergencyFlag"/>。为 null 时
        /// <see cref="SetEmergencyFlag(bool)"/> 退化为 no-op，便于在不需要共享段的纯事件测试
        /// 中独立构造本类。
        /// </param>
        /// <exception cref="ArgumentNullException"><paramref name="writer"/> 为 null。</exception>
        public CheatEventStream(
            RingBufferWriter writer,
            Bootstrap.TaggedLogger log = null,
            Func<long> nowProvider = null,
            CheatSharedSegment segment = null)
        {
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _log = log;
            _nowProvider = nowProvider ?? (() => DefaultClock.ElapsedMilliseconds);
            _segment = segment;
        }

        // ---- 通用推送 -----------------------------------------------------

        /// <summary>
        /// 把一个事件推到事件 ring。详见 design.md §9.3 / §9.4。
        /// </summary>
        /// <param name="topic">事件 topic（标准 topic 在本类中以 <c>Topic*</c> 常量提供）。</param>
        /// <param name="payload">
        /// 事件载荷，将作为 JSON 的 <c>payload</c> 字段。允许 null（序列化为 <c>null</c>）。
        /// 支持的运行时类型由 <see cref="MiniJson"/> 决定（<see cref="IDictionary{TKey,TValue}"/> /
        /// <see cref="IList{T}"/> / 字符串 / 整数 / 浮点 / 布尔）。
        /// </param>
        /// <param name="minIntervalMs">
        /// 显式节流阈值（毫秒）。
        /// <list type="bullet">
        /// <item><description><c>== 0</c>（默认）：使用 <see cref="DefaultThrottleTable"/> 中的 topic 默认值；表中无该 topic 时不节流。</description></item>
        /// <item><description><c>&gt; 0</c>：以调用方指定为准，覆盖默认表。</description></item>
        /// <item><description><c>&lt; 0</c>：强制不节流（即使 topic 在默认表中）。</description></item>
        /// </list>
        /// </param>
        /// <returns>成功 true；topic 非法 / 节流命中 / ring 已满 / 帧过大 时返回 false。</returns>
        public bool Push(string topic, object payload, int minIntervalMs = 0)
        {
            if (string.IsNullOrEmpty(topic)) return false;

            // 1) 解析有效节流：调用方未指定 → 查默认表；显式负数 → 强制不节流。
            int effectiveMs;
            if (minIntervalMs > 0)
            {
                effectiveMs = minIntervalMs;
            }
            else if (minIntervalMs < 0)
            {
                effectiveMs = 0;
            }
            else
            {
                DefaultThrottleTable.TryGetValue(topic, out effectiveMs);
            }

            // 2) 节流闸门：在 lock 内读写 _lastSent，避免并发 Push 同 topic 时
            //    两个调用都看到 last < threshold 而都通过。
            if (effectiveMs > 0)
            {
                long now = _nowProvider();
                lock (_sync)
                {
                    if (_lastSent.TryGetValue(topic, out var last) && now - last < effectiveMs)
                    {
                        return false;
                    }
                    _lastSent[topic] = now;
                }
            }

            // 3) 序列化为统一帧。出错走 Warning 日志而非抛异常——事件流的丢失语义优于"轰炸主线程"。
            byte[] frame;
            try
            {
                frame = BuildEventFrame(topic, payload);
            }
            catch (Exception ex)
            {
                _log?.Exception("CheatEventStream.BuildEventFrame topic=" + topic, ex);
                return false;
            }

            // 4) 写入 ring。
            //    RingBufferWriter.Enqueue 会在 frame 长度超过 capacity 时抛 ArgumentException，
            //    这种"单帧太大"是协议错误——不该 silently 丢失，所以用 try/catch 转 Warning。
            try
            {
                if (!_writer.Enqueue(frame))
                {
                    _log?.Warning("事件 ring 已满，丢弃事件 topic=" + topic);
                    return false;
                }
            }
            catch (ArgumentException ex)
            {
                // 帧体超过 ring 容量。此时通常是某个模块往 payload 里塞了过大的对象树。
                _log?.Exception("CheatEventStream.Enqueue topic=" + topic + " size=" + frame.Length, ex);
                return false;
            }

            return true;
        }

        // ---- 便捷封装 -----------------------------------------------------

        /// <summary>
        /// 推送 toast 提示。等价于 <c>Push(TopicToast, { level, text })</c>。
        /// </summary>
        /// <param name="text">提示文本。null 视为空串。</param>
        /// <param name="level">提示级别。</param>
        public bool PushToast(string text, ToastLevel level)
        {
            var payload = new Dictionary<string, object>(2)
            {
                { "level", LevelText(level) },
                { "text", text ?? string.Empty },
            };
            return Push(TopicToast, payload);
        }

        /// <summary>
        /// 推送顶部 banner。等价于 <c>Push(TopicBanner, { level, text })</c>。
        /// </summary>
        public bool PushBanner(string text, BannerLevel level)
        {
            var payload = new Dictionary<string, object>(2)
            {
                { "level", LevelText(level) },
                { "text", text ?? string.Empty },
            };
            return Push(TopicBanner, payload);
        }

        /// <summary>
        /// 推送会话切换事件。等价于 <c>Push(TopicSessionChanged, { from, to })</c>。
        /// </summary>
        /// <remarks>
        /// from / to 序列化为字符串（<see cref="Enum.ToString()"/>），与 design.md §9.3 示例
        /// <c>{ "from": "Field", "to": "Combat" }</c> 保持一致。
        /// </remarks>
        public bool PushSessionChanged(SessionState from, SessionState to)
        {
            var payload = new Dictionary<string, object>(2)
            {
                { "from", from.ToString() },
                { "to", to.ToString() },
            };
            return Push(TopicSessionChanged, payload);
        }

        /// <summary>
        /// 推送批量操作进度。等价于
        /// <c>Push(TopicBatchProgress, { id, percent, current, total })</c>。
        /// 受默认节流表 16ms 约束。
        /// </summary>
        /// <param name="batchId">批次 Id（与 BatchOperationRunner 返回值一致）。</param>
        /// <param name="percent">完成百分比 [0, 100]。</param>
        /// <param name="current">当前已完成项数。</param>
        /// <param name="total">总项数。</param>
        public bool PushBatchProgress(string batchId, int percent, int current, int total)
        {
            var payload = new Dictionary<string, object>(4)
            {
                { "id", batchId ?? string.Empty },
                { "percent", percent },
                { "current", current },
                { "total", total },
            };
            return Push(TopicBatchProgress, payload);
        }

        // ---- 紧急关闭（R24.7） --------------------------------------------

        /// <summary>
        /// 同步设置共享段的 <c>emergencyDisable</c> 头部字段。
        /// 由 <c>EmergencyDisable.Trigger()</c>（任务 7.2）在对所有模块调用 <c>Revert</c> 之后
        /// 调一次 <c>SetEmergencyFlag(true)</c>，UI 据此把所有功能开关 UI 置零；
        /// 后续如需恢复，再调 <c>SetEmergencyFlag(false)</c>。
        /// </summary>
        /// <remarks>
        /// 设计注记：
        /// <list type="bullet">
        /// <item><description>本方法刻意 <b>不</b> 推送 banner / toast。横幅文案与紧急关闭流程的其他副作用
        /// 由 <c>EmergencyDisable</c> 自身按 R24.7 统一编排，避免双方各推一次造成 UI 重复闪烁。</description></item>
        /// <item><description>当构造 <see cref="CheatEventStream"/> 时未注入共享段（典型场景：单元测试只关心事件帧），
        /// 本方法降级为 no-op 而不抛异常——这与 <see cref="Push(string,object,int)"/> 在 ring 满时
        /// 返回 false 而不抛异常的"软失败"一致。</description></item>
        /// </list>
        /// </remarks>
        /// <param name="flag">true 表示触发紧急关闭；false 表示解除。</param>
        public void SetEmergencyFlag(bool flag)
        {
            if (_segment == null) return;
            _segment.EmergencyFlag = flag;
        }

        // ---- helpers ------------------------------------------------------

        /// <summary>
        /// 构造一帧统一头 + UTF-8 JSON 体的事件帧（kind = 2，correlationId = 0）。
        /// </summary>
        private static byte[] BuildEventFrame(string topic, object payload)
        {
            // payload 直接作为 JSON 节点；null 会被 MiniJson 序列化为字面量 null。
            var root = new Dictionary<string, object>(2)
            {
                { "topic", topic },
                { "payload", payload },
            };
            string json = MiniJson.Serialize(root);
            byte[] body = Encoding.UTF8.GetBytes(json);
            uint length = (uint)(CheatControlConstants.FrameHeaderSize + body.Length);

            var frame = new byte[length];
            Buffer.BlockCopy(BitConverter.GetBytes(length), 0, frame, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(CheatRequest.KindEvent), 0, frame, 4, 4);
            // correlationId at offset 8 / reserved at 12 默认全 0，符合 §9.3 事件帧约定。
            Buffer.BlockCopy(body, 0, frame, CheatControlConstants.FrameHeaderSize, body.Length);
            return frame;
        }

        /// <summary>把 <see cref="ToastLevel"/> 映射为小写英文（与 design.md §9.3 示例一致）。</summary>
        private static string LevelText(ToastLevel level)
        {
            switch (level)
            {
                case ToastLevel.Info: return "info";
                case ToastLevel.Warning: return "warning";
                case ToastLevel.Error: return "error";
                default: return "info";
            }
        }

        /// <summary>把 <see cref="BannerLevel"/> 映射为小写英文。</summary>
        private static string LevelText(BannerLevel level)
        {
            switch (level)
            {
                case BannerLevel.Info: return "info";
                case BannerLevel.Warning: return "warning";
                case BannerLevel.Error: return "error";
                default: return "info";
            }
        }
    }
}
