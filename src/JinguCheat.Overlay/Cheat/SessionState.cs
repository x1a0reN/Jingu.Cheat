using System;

namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// 修改器会话状态，用于 Cheat_Manager 在每帧根据游戏当前阶段裁剪 Cheat_Module 的可用性。
    /// 优先级：Combat &gt; Minigame &gt; Field &gt; Menu &gt; Boot。
    /// </summary>
    /// <remarks>
    /// 详见 design.md 第 1 节：SessionState（会话状态机）。
    /// 枚举顺序与 <see cref="SessionMask"/> 的位序保持一致（Boot=0, Menu=1, ..., Minigame=4），
    /// 以便 <see cref="SessionMaskExtensions.ToMask"/> 直接通过位移转换。
    /// </remarks>
    public enum SessionState
    {
        /// <summary>SaveManager.Instance 为 null，所有写操作禁止。</summary>
        Boot = 0,

        /// <summary>主菜单，仅存档管理 / 配置 / 反射控制台 / GM 可用。</summary>
        Menu = 1,

        /// <summary>已进入存档（地图、养成场景非小游戏窗口）。</summary>
        Field = 2,

        /// <summary>战斗中：Fight.GamePlay.Instance != null &amp;&amp; m_actionRole != null。</summary>
        Combat = 3,

        /// <summary>养成小游戏窗口打开（LianDanWindow / DaZaoWindow / EatWindow / ...）。</summary>
        Minigame = 4
    }

    /// <summary>
    /// 会话状态的位掩码，用于 Cheat_Module 声明自身可用 / 只读的状态集合。
    /// </summary>
    [Flags]
    public enum SessionMask
    {
        /// <summary>空集合，模块永远不可用（用于占位）。</summary>
        None = 0,

        /// <summary>Boot 阶段（不写、不读，仅极少数诊断模块需要）。</summary>
        Boot = 1 << 0,

        /// <summary>主菜单阶段。</summary>
        Menu = 1 << 1,

        /// <summary>地图 / 养成场景。</summary>
        Field = 1 << 2,

        /// <summary>战斗中。</summary>
        Combat = 1 << 3,

        /// <summary>小游戏窗口打开。</summary>
        Minigame = 1 << 4,

        /// <summary>除 Boot 外的全部状态：Menu | Field | Combat | Minigame。</summary>
        All = Menu | Field | Combat | Minigame,

        /// <summary><see cref="All"/> 的别名，强调"非 Boot"语义。</summary>
        NotBoot = All
    }

    /// <summary>
    /// <see cref="SessionMask"/> 与 <see cref="SessionState"/> 之间的便捷扩展方法。
    /// </summary>
    public static class SessionMaskExtensions
    {
        /// <summary>
        /// 将单个 <see cref="SessionState"/> 转为对应的 <see cref="SessionMask"/> 单 bit。
        /// </summary>
        public static SessionMask ToMask(this SessionState state)
        {
            // 枚举值与位序一一对应，无需 switch
            return (SessionMask)(1 << (int)state);
        }

        /// <summary>
        /// 判断当前掩码是否包含指定的会话状态。
        /// </summary>
        /// <param name="mask">声明的可用 / 只读状态集合。</param>
        /// <param name="state">需要判定的当前会话状态。</param>
        /// <returns>包含返回 true，否则 false。</returns>
        public static bool Contains(this SessionMask mask, SessionState state)
        {
            var bit = state.ToMask();
            return (mask & bit) == bit;
        }
    }
}
