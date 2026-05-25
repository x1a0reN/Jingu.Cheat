using System;
using System.Collections.Generic;

namespace JinguCheat.Overlay.Cheat.BatchOp
{
    /// <summary>
    /// 批量操作描述符。详见 design.md §10、tasks.md 7.1、requirements.md R5.3 / R6.7 / R9.3 / R24.6 / R24.8。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 设计契约:
    /// </para>
    /// <list type="bullet">
    /// <item><description><see cref="Id"/> 是批次唯一 ID,用于 <c>batch-progress</c> 事件流去重以及 UI 端的进度跟踪。
    /// 业务建议使用 <c>"&lt;op&gt;-" + Guid.NewGuid().ToString("N")</c> 这种"语义前缀 + GUID"形式,
    /// 既便于人类排查日志,又保证全局唯一。</description></item>
    /// <item><description><see cref="Steps"/> 是协程式分帧迭代器:每次 <c>MoveNext</c> 推进一个 item,
    /// <c>Current</c> 的语义由业务自定(典型场景下回写"已处理项 id"以方便 trace)。
    /// <see cref="BatchOperationRunner"/> 不读 <c>Current</c>,仅依赖 <c>MoveNext</c> 返回值判断是否还有下一项。</description></item>
    /// <item><description><see cref="Total"/> 用于计算进度百分比,业务在构造时填入 <c>ids.Count</c> 之类的总量;
    /// 对未知总量的批次允许传 0,届时进度条显示"运行中"语义而非数值百分比。</description></item>
    /// <item><description><see cref="Cancellable"/> 缺省 true。
    /// 极少数批次(如"自动备份完整性补齐")不允许中断,业务可显式传 false 以阻断 <see cref="BatchOperationRunner.Cancel"/>。</description></item>
    /// </list>
    /// <para>
    /// 不变量:Id / Steps 一旦构造完成不可变;Steps 的迭代由 runner 串行驱动,业务不应在外部并发使用同一迭代器实例。
    /// </para>
    /// </remarks>
    public sealed class BatchOperation
    {
        /// <summary>批次唯一 ID。详见类型注释中的命名建议。</summary>
        public string Id { get; }

        /// <summary>面向 UI 的人类可读名称,默认空串。</summary>
        public string DisplayName { get; }

        /// <summary>分帧迭代器:每次 <c>MoveNext</c> 推进一个 item。</summary>
        public IEnumerator<int> Steps { get; }

        /// <summary>批次预期总量。用于计算 percent;允许 0(未知总量)。</summary>
        public int Total { get; }

        /// <summary>是否允许被 <see cref="BatchOperationRunner.Cancel"/> 中断。</summary>
        public bool Cancellable { get; }

        /// <summary>
        /// 构造批量操作描述符。
        /// </summary>
        /// <param name="id">批次唯一 ID,不能为空。</param>
        /// <param name="displayName">人类可读名称;允许 null,内部归一化为空串。</param>
        /// <param name="steps">分帧迭代器,不能为 null。</param>
        /// <param name="total">预期总量,负数将归一化为 0。</param>
        /// <param name="cancellable">是否允许中断,默认允许。</param>
        /// <exception cref="ArgumentNullException"><paramref name="id"/> 或 <paramref name="steps"/> 为 null。</exception>
        /// <exception cref="ArgumentException"><paramref name="id"/> 为空字符串。</exception>
        public BatchOperation(string id, string displayName, IEnumerator<int> steps, int total, bool cancellable = true)
        {
            if (id == null) throw new ArgumentNullException(nameof(id));
            if (id.Length == 0) throw new ArgumentException("BatchOperation.Id 不能为空。", nameof(id));
            Id = id;
            DisplayName = displayName ?? string.Empty;
            Steps = steps ?? throw new ArgumentNullException(nameof(steps));
            Total = total < 0 ? 0 : total;
            Cancellable = cancellable;
        }
    }
}
