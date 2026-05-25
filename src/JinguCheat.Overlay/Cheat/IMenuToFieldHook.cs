namespace JinguCheat.Overlay.Cheat
{
    /// <summary>
    /// 在 <see cref="CheatManager.TransitionTo"/> 把会话状态从 <see cref="SessionState.Menu"/>
    /// 切换到 <see cref="SessionState.Field"/> 时被调用一次的钩子。详见 R1.6 与 design.md §M21。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 引入这一专用钩子的理由：<see cref="CheatModuleBase.OnSessionEnter"/> 仅在"旧状态不可用、
    /// 新状态可用"的差集上触发，而 <see cref="JinguCheat.Overlay.Cheat.Modules.SaveManagerWrapperModule"/>
    /// 的 <see cref="ICheatModule.AvailableIn"/> 同时包含 Menu 与 Field（All ∪ Menu），
    /// Menu→Field 切换里两侧都属于"可用集合"，没有任何 Enter/Exit 钩子被触发，自然无法挂上"读档完成
    /// 自动备份"这一动作（R1.6）。
    /// </para>
    /// <para>
    /// 因此把"Menu→Field 边沿"独立成一个内部协议，<see cref="CheatManager"/> 在
    /// <see cref="CheatManager.TransitionTo"/> 末尾扫描所有实现本接口的模块并调用
    /// <see cref="OnMenuToField"/>。每个调用独立 try/catch，单模块异常不影响其他实现。
    /// </para>
    /// <para>
    /// 之所以声明为 <c>internal</c>：本钩子是 <see cref="CheatManager"/> 与 SaveManager 模块之间
    /// 的内部协议，不希望被外部插件随意实现并改变状态机行为；UI 端的需求通过 <c>session-changed</c>
    /// 事件流满足。
    /// </para>
    /// </remarks>
    internal interface IMenuToFieldHook
    {
        /// <summary>
        /// Menu→Field 切换时由 <see cref="CheatManager.TransitionTo"/> 调用一次。
        /// 调用时机位于"先 Exit 旧状态、后 Enter 新状态、再推送 session-changed"之间，
        /// 此时 <see cref="CheatManager.CurrentState"/> 已经是 <see cref="SessionState.Field"/>，
        /// 且 <see cref="GameBridge.SaveManagerWrapper.SaveDataObj"/> 通常已就绪。
        /// </summary>
        void OnMenuToField();
    }
}
