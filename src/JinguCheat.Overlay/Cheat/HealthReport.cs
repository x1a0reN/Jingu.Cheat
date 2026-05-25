using System;
using System.Collections.Generic;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// Cheat_Module 的反射符号可用率报告。
    /// 由 <see cref="GameBridge.GameBridge.CheckSymbols"/> 在每次 OnSessionEnter 前生成，
    /// Cheat_Manager 据此决定模块是否启用、UI 在模块顶部展示"X / Y 可用"。
    /// </summary>
    /// <remarks>
    /// 详见 design.md §6.4 与 requirements.md R24.2 / R24.3。
    /// 当 <see cref="Rate"/> 低于 0.8 时，Cheat_Manager 自动禁用该模块。
    /// </remarks>
    public sealed class HealthReport
    {
        /// <summary>对应模块的稳定 Id（与 <see cref="ICheatModule.Id"/> 一致）。</summary>
        public string ModuleId { get; }

        /// <summary>该模块在 <see cref="ICheatModule.RequiredSymbols"/> 中声明的依赖符号总数。</summary>
        public int Total { get; }

        /// <summary>实际可成功定位的符号数（Type / Field / Method 解析非 null）。</summary>
        public int Available { get; }

        /// <summary>定位失败、已加入 ReflectionCache._knownMissing 的符号清单。</summary>
        public IReadOnlyList<string> Missing { get; }

        /// <summary>
        /// 可用率 = <see cref="Available"/> / <see cref="Total"/>。
        /// 当 <see cref="Total"/> 为 0 时返回 1.0（视为"无依赖即满分"）。
        /// </summary>
        public double Rate => Total == 0 ? 1.0 : (double)Available / Total;

        public HealthReport(string moduleId, int total, int available, IReadOnlyList<string> missing)
        {
            ModuleId = moduleId ?? throw new ArgumentNullException(nameof(moduleId));
            if (total < 0) throw new ArgumentOutOfRangeException(nameof(total));
            if (available < 0 || available > total) throw new ArgumentOutOfRangeException(nameof(available));
            Total = total;
            Available = available;
            Missing = missing ?? Array.Empty<string>();
        }
    }
}
