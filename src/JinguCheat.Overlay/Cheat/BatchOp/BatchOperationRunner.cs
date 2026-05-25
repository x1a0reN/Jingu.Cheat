using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Bootstrap;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.BatchOp
{
    /// <summary>
    /// 批量操作分帧执行器。详见 design.md §10、tasks.md 7.1、requirements.md R5.3 / R6.7 / R9.3 / R24.6 / R24.8。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 职责:
    /// </para>
    /// <list type="number">
    /// <item><description><see cref="Submit(BatchOperation)"/> 入队一个 <see cref="BatchOperation"/> 并立即返回 batchId;
    /// 如果 <see cref="MainThreadDispatcher"/> 的队列长度已超阈值(R24.8),返回 <c>Error("BUSY")</c> 让上游退避。</description></item>
    /// <item><description><see cref="Cancel(string)"/> 标记某个批次为待取消;runner 会在下一次 <see cref="Tick"/> 感知并清场。</description></item>
    /// <item><description><see cref="Tick()"/> 由 <c>CheatManager.Tick</c> 每帧驱动,
    /// 每次最多推进 <see cref="StepsPerTick"/> 个 step(默认 50,可配置),
    /// 并通过 <see cref="CheatEventStream.PushBatchProgress"/> 上报进度;
    /// 完成 / 取消 / 进度三种语义统一走同一条 <c>batch-progress</c> 事件流。</description></item>
    /// </list>
    /// <para>
    /// 关键约束:
    /// </para>
    /// <list type="bullet">
    /// <item><description><b>FIFO</b>:批次按 Submit 顺序串行执行,同一帧内只推进队首批次。
    /// 单帧最多 <see cref="StepsPerTick"/> 个 step,目的是避免 IPC 帧过多堆积引发 UI 卡顿。</description></item>
    /// <item><description><b>软失败</b>:Steps.MoveNext 抛异常视为业务错误,本次批次直接终止 + Warning 日志,
    /// 不会向上抛到 CheatManager.Tick;事件流正常推送一次"取消"语义的进度帧。</description></item>
    /// <item><description><b>共享段联动</b>:Submit 时把 <see cref="CheatSharedSegment.BatchInProgress"/> 写为 true,
    /// Tick 推进时写 <see cref="CheatSharedSegment.BatchPercent"/>,完成 / 取消时清零并把 BatchInProgress 写回 false。
    /// UI 端的 <c>BatchCancelRequested</c> 由 <see cref="Tick"/> 一并扫描,实现"UI 写、runner 读"的反向取消通道。</description></item>
    /// <item><description><b>取消语义</b>:对 <see cref="BatchOperation.Cancellable"/> = false 的批次,Cancel 直接返回 false,
    /// 避免由用户误触导致重要的不可逆操作半途而废。</description></item>
    /// </list>
    /// </remarks>
    public sealed partial class BatchOperationRunner
    {
        /// <summary>默认每帧推进 step 数,详见 design.md §10。</summary>
        public const int DefaultStepsPerTick = 50;

        /// <summary>队列长度上限,超过则 Submit 返回 BUSY。详见 R24.8 与 design.md §10。</summary>
        public const int DefaultBusyThreshold = 200;

        // ---- 配置项(可注入,便于测试) -----------------------------------

        /// <summary>每帧最多推进的 step 数。范围 [1, int.MaxValue],初始值 <see cref="DefaultStepsPerTick"/>。</summary>
        public int StepsPerTick
        {
            get => _stepsPerTick;
            set => _stepsPerTick = value < 1 ? 1 : value;
        }

        /// <summary>队列长度上限阈值,初始值 <see cref="DefaultBusyThreshold"/>。</summary>
        public int BusyThreshold
        {
            get => _busyThreshold;
            set => _busyThreshold = value < 0 ? 0 : value;
        }

        /// <summary>当前队列长度(待执行 + 当前活跃批次)。</summary>
        public int PendingCount
        {
            get
            {
                lock (_sync) return _queue.Count + (_current != null ? 1 : 0);
            }
        }

        /// <summary>当前活跃批次的 Id,无活跃批次时为 null。仅供测试 / 诊断。</summary>
        public string CurrentBatchId
        {
            get { lock (_sync) return _current?.Op?.Id; }
        }

        // ---- 内部状态 ------------------------------------------------------

        private readonly Queue<BatchState> _queue = new Queue<BatchState>();
        private readonly object _sync = new object();
        private BatchState _current;

        private int _stepsPerTick = DefaultStepsPerTick;
        private int _busyThreshold = DefaultBusyThreshold;

        private CheatEventStream _events;
        private CheatSharedSegment _segment;
        private TaggedLogger _log;
        private Func<int> _pendingCounter;

        // ---- 构造 ----------------------------------------------------------

        /// <summary>默认构造。<see cref="Configure"/> 之前调用 <see cref="Submit"/> / <see cref="Tick"/> 是合法的(降级为 no-op + 仅事件流缺失)。</summary>
        public BatchOperationRunner()
        {
        }

        /// <summary>
        /// 完成依赖装配。由 <c>CheatManager.Initialize</c> 在构造好事件流和共享段后回调一次。
        /// </summary>
        /// <param name="events">事件流,用于推送 <c>batch-progress</c>。允许 null(测试场景)。</param>
        /// <param name="segment">共享段,用于联动 BatchInProgress / BatchPercent / BatchCancelRequested。允许 null。</param>
        /// <param name="log">日志器。允许 null。</param>
        /// <param name="pendingCounter">
        /// 自定义的"主线程派发队列长度"读取器,默认走 <see cref="MainThreadDispatcher.PendingCount"/>。
        /// 单元测试可注入 stub 以避免依赖 Unity 主线程派发器。
        /// </param>
        public void Configure(
            CheatEventStream events,
            CheatSharedSegment segment = null,
            TaggedLogger log = null,
            Func<int> pendingCounter = null)
        {
            _events = events;
            _segment = segment;
            _log = log;
            _pendingCounter = pendingCounter;
        }

        // ---- Submit / Cancel -----------------------------------------------

        /// <summary>
        /// 提交一个批次。立即入队并返回 <c>{ "batchId": op.Id }</c>。
        /// </summary>
        /// <param name="op">待执行的 <see cref="BatchOperation"/>。</param>
        /// <returns>
        /// 成功时 <c>CheatResponse.Ok({ batchId })</c>;
        /// 队列长度超出 <see cref="BusyThreshold"/> 时 <c>CheatResponse.Error("BUSY", ...)</c>。
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="op"/> 为 null。</exception>
        public CheatResponse Submit(BatchOperation op)
        {
            if (op == null) throw new ArgumentNullException(nameof(op));

            // R24.8: 主线程派发队列长度超阈值时直接退避,避免业务把"满字典批量遍历"再叠加到本就拥塞的主线程上。
            int pending = ReadDispatcherPendingCount();
            if (pending > _busyThreshold)
            {
                _log?.Warning(
                    "BatchOperationRunner.Submit 拒绝 batch=" + op.Id +
                    " (MainThreadDispatcher pending=" + pending +
                    " > threshold=" + _busyThreshold + ")");
                return CheatResponse.Error("BUSY", "修改器繁忙,请稍后再试");
            }

            // 入队 + 锁内更新共享段 BatchInProgress(=true)。
            BatchState state;
            lock (_sync)
            {
                state = new BatchState(op);
                _queue.Enqueue(state);
                if (_segment != null)
                {
                    try { _segment.BatchInProgress = true; }
                    catch (Exception ex) { _log?.Exception("BatchOperationRunner.Submit segment.BatchInProgress=true", ex); }
                }
            }

            // 起跑发一次 0% 进度,UI 立即出现进度条;事件流软失败不影响 Submit 主路径。
            try { _events?.PushBatchProgress(op.Id, percent: 0, current: 0, total: op.Total); }
            catch (Exception ex) { _log?.Exception("BatchOperationRunner.Submit PushBatchProgress(initial)", ex); }

            var data = new Dictionary<string, object>(1) { { "batchId", op.Id } };
            return CheatResponse.Ok(data);
        }

        /// <summary>
        /// 标记某个批次为待取消。下一次 <see cref="Tick"/> 会感知并清场。
        /// </summary>
        /// <param name="batchId">批次 Id。允许 null / 空 / 不存在,直接返回 false。</param>
        /// <returns>命中并标记成功 true;批次不存在或不允许取消 false。</returns>
        public bool Cancel(string batchId)
        {
            if (string.IsNullOrEmpty(batchId)) return false;

            lock (_sync)
            {
                if (_current != null && string.Equals(_current.Op.Id, batchId, StringComparison.Ordinal))
                {
                    if (!_current.Op.Cancellable) return false;
                    _current.CancelRequested = true;
                    return true;
                }
                foreach (var state in _queue)
                {
                    if (string.Equals(state.Op.Id, batchId, StringComparison.Ordinal))
                    {
                        if (!state.Op.Cancellable) return false;
                        state.CancelRequested = true;
                        return true;
                    }
                }
            }

            return false;
        }

        // ---- Tick -----------------------------------------------------------

        /// <summary>
        /// 每帧推进当前活跃批次,最多 <see cref="StepsPerTick"/> 个 step。
        /// 完成 / 取消 / 进度三种语义统一通过事件流上报。
        /// </summary>
        public void Tick()
        {
            BatchState state;
            int stepsBudget;

            lock (_sync)
            {
                // UI 端写入的"用户取消"信号:把当前活跃批次标记为取消,然后清掉共享段标志。
                // 该信号优先于队首批次推进。
                if (_segment != null)
                {
                    bool ack = false;
                    try { ack = _segment.BatchCancelRequested; }
                    catch (Exception ex) { _log?.Exception("BatchOperationRunner.Tick segment.BatchCancelRequested(read)", ex); }
                    if (ack)
                    {
                        if (_current != null && _current.Op.Cancellable)
                        {
                            _current.CancelRequested = true;
                        }
                        try { _segment.BatchCancelRequested = false; }
                        catch (Exception ex) { _log?.Exception("BatchOperationRunner.Tick segment.BatchCancelRequested(reset)", ex); }
                    }
                }

                // 选取活跃批次:优先继续上一帧未完成的,否则从队首取一个。
                if (_current == null)
                {
                    while (_queue.Count > 0)
                    {
                        var head = _queue.Dequeue();
                        if (head.CancelRequested)
                        {
                            // 排队期间被取消的批次:发一帧"取消"进度后丢弃。
                            EmitCancelLocked(head);
                            continue;
                        }
                        _current = head;
                        break;
                    }
                }

                if (_current == null)
                {
                    // 没有活跃批次也没有排队中的批次:把共享段 BatchInProgress 写回 false。
                    SyncSegmentIdleLocked();
                    return;
                }

                state = _current;
                stepsBudget = _stepsPerTick;
            }

            // —— 锁外推进 step,避免 MoveNext 阻塞其他线程的 Submit / Cancel(MoveNext 是业务代码,可能调主线程派发) ——
            int processed = 0;
            bool finished = false;
            bool cancelled = state.CancelRequested;
            Exception failure = null;

            while (!cancelled && processed < stepsBudget)
            {
                bool moved;
                try
                {
                    moved = state.Op.Steps.MoveNext();
                }
                catch (Exception ex)
                {
                    failure = ex;
                    break;
                }
                if (!moved)
                {
                    finished = true;
                    break;
                }
                processed++;
                state.CurrentCount++;

                // 业务侧也可能在 MoveNext 中通过其他路径标记取消(例如 Cancel(self.Id)),实时检测。
                if (state.CancelRequested)
                {
                    cancelled = true;
                    break;
                }
            }

            // —— 推送进度 + 清场决策 ——
            int total = state.Op.Total;
            int current = state.CurrentCount;
            int percent = ComputePercent(current, total, finished);

            if (failure != null)
            {
                _log?.Exception("BatchOperationRunner.Tick batch=" + state.Op.Id + " 步骤异常,标记取消", failure);
                cancelled = true;
            }

            try
            {
                _events?.PushBatchProgress(state.Op.Id, percent, current, total);
            }
            catch (Exception ex)
            {
                _log?.Exception("BatchOperationRunner.Tick PushBatchProgress " + state.Op.Id, ex);
            }

            if (finished || cancelled)
            {
                lock (_sync)
                {
                    if (_current == state) _current = null;
                    UpdateSegmentPercentLocked(percent);
                    SyncSegmentIdleLocked();
                }
            }
            else
            {
                lock (_sync)
                {
                    UpdateSegmentPercentLocked(percent);
                }
            }
        }

        // ---- 内部辅助 ------------------------------------------------------

        /// <summary>读取 <see cref="MainThreadDispatcher.PendingCount"/>(或测试注入的 stub)。</summary>
        private int ReadDispatcherPendingCount()
        {
            try
            {
                if (_pendingCounter != null) return _pendingCounter();
                return MainThreadDispatcher.PendingCount;
            }
            catch (Exception ex)
            {
                // PendingCount 内部用 lock,正常不应抛;真出异常时按 0 处理(不阻塞 Submit)。
                _log?.Exception("BatchOperationRunner.ReadDispatcherPendingCount", ex);
                return 0;
            }
        }

        /// <summary>
        /// 把当前批次的进度百分比同步到共享段。<paramref name="percent"/> 已经过钳制。
        /// </summary>
        private void UpdateSegmentPercentLocked(int percent)
        {
            if (_segment == null) return;
            try { _segment.BatchPercent = percent; }
            catch (Exception ex) { _log?.Exception("BatchOperationRunner segment.BatchPercent=", ex); }
        }

        /// <summary>
        /// 当队列与活跃批次都空时,把共享段 BatchInProgress 写回 false 并清零 percent。
        /// </summary>
        private void SyncSegmentIdleLocked()
        {
            if (_segment == null) return;
            if (_current != null || _queue.Count > 0) return;

            try
            {
                _segment.BatchInProgress = false;
                _segment.BatchPercent = 0;
            }
            catch (Exception ex)
            {
                _log?.Exception("BatchOperationRunner.SyncSegmentIdle", ex);
            }
        }

        /// <summary>对队列中已被取消的批次发一帧"取消"语义的进度后丢弃。</summary>
        private void EmitCancelLocked(BatchState state)
        {
            int percent = ComputePercent(state.CurrentCount, state.Op.Total, finished: false);
            try
            {
                _events?.PushBatchProgress(state.Op.Id, percent, state.CurrentCount, state.Op.Total);
            }
            catch (Exception ex)
            {
                _log?.Exception("BatchOperationRunner.EmitCancel " + state.Op.Id, ex);
            }
        }

        /// <summary>
        /// 计算进度百分比 [0,100]。完成态强制为 100;Total 为 0 / 负 / 与 current 等价时按业务语义返回。
        /// </summary>
        private static int ComputePercent(int current, int total, bool finished)
        {
            if (finished) return 100;
            if (total <= 0)
            {
                // 未知总量:仅在完成时给 100,运行中保持 0,避免百分比飘忽。
                return 0;
            }
            long p = (long)current * 100L / (long)total;
            if (p < 0) return 0;
            if (p > 100) return 100;
            return (int)p;
        }

        // ---- 内部状态结构 -------------------------------------------------

        /// <summary>包装一个批次的运行时状态(已处理项数 / 取消标志)。</summary>
        private sealed class BatchState
        {
            public BatchOperation Op { get; }
            public int CurrentCount;
            public bool CancelRequested;
            public BatchState(BatchOperation op) { Op = op; }
        }
    }
}
