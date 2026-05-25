using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 养成场景小游戏模块 <c>minigame</c>。详见 design.md §M17 与 requirements.md R18。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单(全部 toggle 风格,args { enabled:bool })</b>:
    /// <list type="bullet">
    /// <item><description><c>toggle-liandan-best-quality</c>(R18.1):炼丹小游戏写"最高品质"。</description></item>
    /// <item><description><c>toggle-dazao-best-quality</c>(R18.2):锻造小游戏写"最高品质"。</description></item>
    /// <item><description><c>toggle-eat-no-cost</c>(R18.3):吃东西不消耗物品(订阅 EatWindow 物品消耗事件失败时回退每帧 diff <c>m_itemDic</c>)。</description></item>
    /// <item><description><c>toggle-xiulian-finish</c>(R18.4):修炼小游戏直接完成。</description></item>
    /// <item><description><c>toggle-chess-auto-win</c>(R18.5):棋类游戏自动胜利。</description></item>
    /// <item><description><c>toggle-fish-hunt-max-reward</c>(R18.6):钓鱼/打猎窗口结算最大奖励。</description></item>
    /// </list>
    /// 每个 toggle op 写 <see cref="MinigameConfig"/> 对应字段 + <see cref="ConfigStore.MarkDirty"/> +
    /// 返回 <c>{ &lt;switchName&gt;: enabled }</c>,真正的副作用由 <see cref="OnTick"/> 在 100ms 节奏中按位驱动。
    /// </para>
    ///
    /// <para>
    /// <b>OnTick 实现策略</b>(design.md §M17、R18.8):
    /// <list type="number">
    /// <item><description>每 100ms 扫描 <see cref="UIManagerProxy.MinigameWindowNames"/> 7 个候选窗口,
    ///     找出第一个 <c>Opened == true</c> 的作为"当前活动小游戏",通过
    ///     <see cref="CheatEventStream.TopicActiveMinigame"/> 事件推送给 UI(本地 200ms 节流闸门)。
    ///     未打开任何小游戏窗口时也推 <c>{ window: null }</c> 让 UI 显示"无活动小游戏"(R18.7)。</description></item>
    /// <item><description>当对应开关启用 + 当前窗口匹配 + 字段未确认缺失时,通过 <see cref="UIManagerProxy.GetWindow"/>
    ///     拿窗口实例,扫候选字段表写入"最高"常量。每个开关首次解析后缓存 <see cref="FieldInfo"/>
    ///     与"已确认缺失"标志,避免每帧反射。</description></item>
    /// <item><description>所有候选字段都缺失时,按 <b>R18.8</b> 处理:
    ///     <list type="bullet">
    ///     <item><description>写日志:<c>字段定位失败:&lt;窗口名&gt;.&lt;候选&gt; 自动禁用对应开关</c></description></item>
    ///     <item><description>把 <see cref="MinigameConfig"/> 对应开关自动置回 false</description></item>
    ///     <item><description><c>PushToast(Warning)</c> 给 UI:"该游戏版本不支持 &lt;中文 label&gt;"</description></item>
    ///     <item><description>缓存"已确认缺失"标志,后续 tick 永久 skip 该开关,不影响游戏</description></item>
    ///     </list>
    ///     </description></item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// <b>EatNoCost 实现</b>(R18.3):优先尝试订阅 <c>EatWindow</c> 的物品消耗事件 ——
    /// 但订阅需要逐帧反射定位 <c>Action&lt;...&gt;</c> 字段并 <see cref="Delegate.Combine"/>,
    /// 复杂度高;当前实现保守地直接走 <c>m_itemDic</c> diff(<see cref="_eatItemSnapshot"/>):
    /// EatWindow 打开时每 tick 拍 <c>SaveData.m_itemDic</c> 快照,发现 count 减少则
    /// <c>save.ChangeItem(id, delta, false)</c> 把消耗回填,套路与
    /// <see cref="InventoryModule"/> 的 InfiniteUse 完全一致。EatWindow 关闭时清快照,
    /// 避免下次开启时拿旧快照对比新存档导致大量"复活"。
    /// </para>
    ///
    /// <para>
    /// <b>FishHuntMaxReward 候选值</b>(R18.6):候选字段 <c>m_score</c> / <c>m_reward</c> / <c>m_progress</c>,
    /// 候选写入值 <c>[3, 2, 1, 0]</c> —— 对应"最高奖励档位"语义,游戏内不同小游戏的最大档位编号不同,
    /// 这里保守按枚举范围 [0, 3] 取最大值优先;实际写入时按候选顺序逐个尝试,
    /// 第一个 <see cref="FieldInfo.SetValue"/> 不抛异常的视为生效。
    /// </para>
    ///
    /// <para>
    /// <b>Snapshot/Restore</b>:仅持久化 <see cref="MinigameConfig"/> 6 个开关字段(走 ConfigStore 的
    /// profile schema),不需要在模块自己的 Snapshot 字符串里再保存运行期状态 ——
    /// 字段缓存 / 快照在模块再启用时由 OnTick 自然解析。
    /// 这里 Snapshot / Restore 走基类默认实现(返回 null / no-op)。
    /// </para>
    /// </remarks>
    public sealed class MinigameModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "minigame";

        /// <summary>每 100ms 驱动一次 OnTick(design.md §M17)。</summary>
        public const int MinigameTickIntervalMs = 100;

        /// <summary><see cref="CheatEventStream.TopicActiveMinigame"/> 事件本地节流间隔(ms)。</summary>
        public const int ActiveMinigamePushIntervalMs = 200;

        // ---- 候选字段表 ---------------------------------------------------

        /// <summary>炼丹品质字段名候选(R18.1)。</summary>
        public static readonly string[] LianDanQualityFieldCandidates = new[]
        {
            "m_quality",
            "m_curQuality",
            "m_result",
        };

        /// <summary>锻造品质字段名候选(R18.2)。</summary>
        public static readonly string[] DaZaoQualityFieldCandidates = new[]
        {
            "m_quality",
            "m_curQuality",
            "m_result",
        };

        /// <summary>修炼进度字段名候选(R18.4)。</summary>
        public static readonly string[] XiuLianProgressFieldCandidates = new[]
        {
            "m_progress",
            "m_curProgress",
        };

        /// <summary>修炼进度上限字段名候选(R18.4 写入"100 或 m_maxProgress")。</summary>
        public static readonly string[] XiuLianMaxProgressFieldCandidates = new[]
        {
            "m_maxProgress",
            "m_targetProgress",
            "m_total",
        };

        /// <summary>棋类胜利标志字段名候选(R18.5)。</summary>
        public static readonly string[] ChessResultFieldCandidates = new[]
        {
            "m_result",
            "m_winner",
        };

        /// <summary>钓鱼/打猎结算字段名候选(R18.6)。</summary>
        public static readonly string[] FishHuntRewardFieldCandidates = new[]
        {
            "m_score",
            "m_reward",
            "m_progress",
        };

        /// <summary>"最高品质"写入值(R18.1 / R18.2)。</summary>
        public const int BestQualityValue = 999;

        /// <summary>"修炼直接完成"进度写入值(R18.4)。<see cref="XiuLianProgressFieldCandidates"/> 缺失上限时使用。</summary>
        public const int XiuLianFinishProgressValue = 100;

        /// <summary>"棋类自动获胜"写入值(R18.5,1 = Player)。</summary>
        public const int ChessAutoWinValue = 1;

        /// <summary>"钓鱼/打猎最大奖励"写入候选值(R18.6,从最高档位向下尝试)。</summary>
        public static readonly int[] FishHuntRewardValueCandidates = new[] { 3, 2, 1, 0 };

        // ---- 私有运行期状态 ----------------------------------------------

        /// <summary>OnRegisterCore 阶段构造的 UIManager 反射代理。</summary>
        private UIManagerProxy _ui;

        /// <summary>各开关的字段解析缓存 + 缺失标志。key = 开关名(用 <see cref="SwitchKey"/> 系列常量)。</summary>
        private readonly Dictionary<string, FieldInfo> _resolvedFields =
            new Dictionary<string, FieldInfo>(StringComparer.Ordinal);

        /// <summary>已确认所有候选字段都缺失的开关名集合 —— 永久跳过,不影响游戏(R18.8)。</summary>
        private readonly HashSet<string> _unsupportedSwitches =
            new HashSet<string>(StringComparer.Ordinal);

        /// <summary>已记过"字段缺失"日志的开关名,防止每帧风暴。</summary>
        private readonly HashSet<string> _fieldMissingLogged =
            new HashSet<string>(StringComparer.Ordinal);

        /// <summary>active-minigame 上次推送的逻辑时间(ms),初始化 long.MinValue 让首帧立即推。</summary>
        private long _lastActiveMinigamePushMs = long.MinValue;

        /// <summary>active-minigame 上次推送的窗口名(string.Empty 表示"无");用于状态变化时立即推,不被节流卡住。</summary>
        private string _lastActiveMinigameWindow = "<unset>";

        /// <summary>EatNoCost 上一帧 <c>SaveData.m_itemDic</c> 快照,key=ItemId,value=数量。</summary>
        private readonly Dictionary<int, int> _eatItemSnapshot = new Dictionary<int, int>();

        // ---- 开关 cache key ------------------------------------------------

        private const string SwitchLianDanQuality = "liandan-quality";
        private const string SwitchDaZaoQuality = "dazao-quality";
        private const string SwitchXiuLianProgress = "xiulian-progress";
        private const string SwitchXiuLianMaxProgress = "xiulian-max-progress";
        private const string SwitchChessResult = "chess-result";
        private const string SwitchFishHuntReward = "fish-hunt-reward";

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "养成场景小游戏";

        /// <summary>
        /// AvailableIn = Minigame。其它会话状态下 IPC 层会返回 SESSION_FORBIDDEN。
        /// 与 design.md §5 22-module 表 minigame 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Minigame;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.None;

        /// <inheritdoc />
        public override int TickIntervalMs => MinigameTickIntervalMs;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "UIManager",
            "WindowType",
            "LianDanWindow",
            "DaZaoWindow",
            "EatWindow",
            "XiuLianWindow",
            "ChessWindow",
            "FishWindow",
            "HuntWindow",
        };

        // ---- 生命周期 -----------------------------------------------------

        /// <summary>注入依赖之后建立 <see cref="UIManagerProxy"/>。Bridge 缺失静默跳过。</summary>
        protected override void OnRegisterCore()
        {
            if (Ctx?.Bridge != null)
            {
                _ui = new UIManagerProxy(Ctx.Bridge, log: null);
            }
        }

        /// <summary>
        /// 离开 Minigame 状态时清掉 EatNoCost 快照,避免下次进入小游戏时拿旧快照对比新存档。
        /// active-minigame 事件状态也复位,让首帧重新推送。
        /// </summary>
        protected override void OnExit(SessionState state)
        {
            _eatItemSnapshot.Clear();
            _lastActiveMinigameWindow = "<unset>";
            _lastActiveMinigamePushMs = long.MinValue;
        }

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "toggle-liandan-best-quality":
                    return HandleToggle(req, "lianDanBestQuality",
                        (cfg, v) => cfg.LianDanBestQuality = v,
                        clearSwitch: SwitchLianDanQuality);
                case "toggle-dazao-best-quality":
                    return HandleToggle(req, "daZaoBestQuality",
                        (cfg, v) => cfg.DaZaoBestQuality = v,
                        clearSwitch: SwitchDaZaoQuality);
                case "toggle-eat-no-cost":
                    return HandleToggle(req, "eatNoCost",
                        (cfg, v) =>
                        {
                            cfg.EatNoCost = v;
                            // 关闭时立刻清快照,与 InventoryModule.InfiniteUse 同款语义。
                            if (!v) _eatItemSnapshot.Clear();
                        },
                        clearSwitch: null);
                case "toggle-xiulian-finish":
                    return HandleToggle(req, "xiuLianFinish",
                        (cfg, v) => cfg.XiuLianFinish = v,
                        clearSwitch: SwitchXiuLianProgress);
                case "toggle-chess-auto-win":
                    return HandleToggle(req, "chessAutoWin",
                        (cfg, v) => cfg.ChessAutoWin = v,
                        clearSwitch: SwitchChessResult);
                case "toggle-fish-hunt-max-reward":
                    return HandleToggle(req, "fishHuntMaxReward",
                        (cfg, v) => cfg.FishHuntMaxReward = v,
                        clearSwitch: SwitchFishHuntReward);
                case "get-state":
                    return BuildGetStateResponseFromSnapshot();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        /// <summary>
        /// 通用 toggle 路由:写入指定 <see cref="MinigameConfig"/> 字段并 <see cref="ConfigStore.MarkDirty"/>。
        /// 关闭时清掉对应开关的 <c>unsupported</c> 标志 —— 用户可能通过下一版本游戏再次启用。
        /// </summary>
        private CheatResponse HandleToggle(
            CheatRequest req,
            string responseKey,
            Action<MinigameConfig, bool> setter,
            string clearSwitch)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetMinigameConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            bool enabled = req.GetBool("enabled");
            setter(cfg, enabled);
            Ctx?.Config?.MarkDirty();

            // 切回 false 时清掉"已确认缺失"标志(R18.8):重启游戏或重新解析后允许再次尝试。
            if (!enabled && !string.IsNullOrEmpty(clearSwitch))
            {
                _unsupportedSwitches.Remove(clearSwitch);
                _resolvedFields.Remove(clearSwitch);
                _fieldMissingLogged.Remove(clearSwitch);
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { responseKey, enabled },
            });
        }

        // ============================================================
        // OnTick:扫窗口 + active-minigame 事件 + 6 路开关副作用
        // ============================================================

        /// <inheritdoc />
        protected override void OnTick(long nowMs)
        {
            // 1) 扫 7 个候选小游戏窗口,确定当前活动窗口
            string activeWindow = ResolveActiveMinigameWindow();

            // 2) 推 active-minigame 事件(节流 200ms,但状态切换立即推送)
            MaybePushActiveMinigame(nowMs, activeWindow);

            var cfg = GetMinigameConfig();
            if (cfg == null) return;

            // 3) 各开关副作用 —— 仅在窗口与开关匹配 + 字段未确认缺失时执行
            //    每个分支独立 try/catch:单开关失败不波及其他开关
            try
            {
                if (cfg.LianDanBestQuality && activeWindow == UIManagerProxy.MinigameWindowNames[0]
                    && !_unsupportedSwitches.Contains(SwitchLianDanQuality))
                {
                    ApplyBestQuality(
                        cfg,
                        windowName: UIManagerProxy.MinigameWindowNames[0],
                        candidates: LianDanQualityFieldCandidates,
                        switchKey: SwitchLianDanQuality,
                        rawValue: BestQualityValue,
                        label: "炼丹最高品质",
                        disable: () => cfg.LianDanBestQuality = false);
                }
            }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".LianDanBestQuality", ex); }

            try
            {
                if (cfg.DaZaoBestQuality && activeWindow == UIManagerProxy.MinigameWindowNames[1]
                    && !_unsupportedSwitches.Contains(SwitchDaZaoQuality))
                {
                    ApplyBestQuality(
                        cfg,
                        windowName: UIManagerProxy.MinigameWindowNames[1],
                        candidates: DaZaoQualityFieldCandidates,
                        switchKey: SwitchDaZaoQuality,
                        rawValue: BestQualityValue,
                        label: "锻造最高品质",
                        disable: () => cfg.DaZaoBestQuality = false);
                }
            }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".DaZaoBestQuality", ex); }

            try
            {
                if (cfg.EatNoCost && activeWindow == UIManagerProxy.MinigameWindowNames[2])
                {
                    ApplyEatNoCost();
                }
                else if (!cfg.EatNoCost || activeWindow != UIManagerProxy.MinigameWindowNames[2])
                {
                    // EatWindow 关闭或开关关闭:清快照避免污染下次进入
                    if (_eatItemSnapshot.Count > 0) _eatItemSnapshot.Clear();
                }
            }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".EatNoCost", ex); }

            try
            {
                if (cfg.XiuLianFinish && activeWindow == UIManagerProxy.MinigameWindowNames[3]
                    && !_unsupportedSwitches.Contains(SwitchXiuLianProgress))
                {
                    ApplyXiuLianFinish(cfg);
                }
            }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".XiuLianFinish", ex); }

            try
            {
                if (cfg.ChessAutoWin && activeWindow == UIManagerProxy.MinigameWindowNames[4]
                    && !_unsupportedSwitches.Contains(SwitchChessResult))
                {
                    ApplyBestQuality(
                        cfg,
                        windowName: UIManagerProxy.MinigameWindowNames[4],
                        candidates: ChessResultFieldCandidates,
                        switchKey: SwitchChessResult,
                        rawValue: ChessAutoWinValue,
                        label: "棋类自动获胜",
                        disable: () => cfg.ChessAutoWin = false);
                }
            }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".ChessAutoWin", ex); }

            try
            {
                bool fishWindowOpen = activeWindow == UIManagerProxy.MinigameWindowNames[5];
                bool huntWindowOpen = activeWindow == UIManagerProxy.MinigameWindowNames[6];
                if (cfg.FishHuntMaxReward && (fishWindowOpen || huntWindowOpen)
                    && !_unsupportedSwitches.Contains(SwitchFishHuntReward))
                {
                    ApplyFishHuntMaxReward(cfg, fishWindowOpen
                        ? UIManagerProxy.MinigameWindowNames[5]
                        : UIManagerProxy.MinigameWindowNames[6]);
                }
            }
            catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".FishHuntMaxReward", ex); }
        }

        // ============================================================
        // active-minigame 推送
        // ============================================================

        /// <summary>
        /// 扫 7 个候选小游戏窗口,返回第一个 <c>Opened == true</c> 的窗口名;全部未打开返回 null。
        /// </summary>
        private string ResolveActiveMinigameWindow()
        {
            if (_ui == null) return null;
            var names = UIManagerProxy.MinigameWindowNames;
            for (int i = 0; i < names.Length; i++)
            {
                try
                {
                    if (_ui.Opened(names[i])) return names[i];
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".Opened " + names[i], ex);
                }
            }
            return null;
        }

        /// <summary>
        /// 推送 <c>active-minigame</c> 事件:状态变化(打开/关闭/切换窗口)立即推;
        /// 状态未变时遵守 200ms 节流闸门避免事件流刷屏。
        /// </summary>
        private void MaybePushActiveMinigame(long nowMs, string activeWindow)
        {
            if (Ctx?.Events == null) return;
            string normalized = activeWindow ?? string.Empty;

            // 状态变化 → 立即推,无视节流;状态相同 → 走 200ms 闸门。
            bool stateChanged = !string.Equals(_lastActiveMinigameWindow, normalized, StringComparison.Ordinal);
            if (!stateChanged)
            {
                if (_lastActiveMinigamePushMs != long.MinValue
                    && nowMs - _lastActiveMinigamePushMs < ActiveMinigamePushIntervalMs)
                {
                    return;
                }
            }

            // payload: window 字段为窗口名字符串或 null(无活动小游戏,见 R18.7)
            var payload = new Dictionary<string, object>
            {
                { "window", string.IsNullOrEmpty(activeWindow) ? null : (object)activeWindow },
            };
            // 显式传 -1 关闭 CheatEventStream 内部的默认节流(active-minigame 不在默认表里,实际上等价于 0,
            // 但保留显式语义,本地节流由本类自己控制)。
            Ctx.Events.Push(CheatEventStream.TopicActiveMinigame, payload, minIntervalMs: -1);
            _lastActiveMinigameWindow = normalized;
            _lastActiveMinigamePushMs = nowMs;
        }

        // ============================================================
        // ApplyBestQuality:通用"扫候选字段写最高常量"
        // ============================================================

        /// <summary>
        /// 在指定窗口实例上扫候选字段,写入 <paramref name="rawValue"/>。命中失败按 R18.8 处理:
        /// 写日志、置回开关、推 toast、缓存 unsupported。
        /// </summary>
        private void ApplyBestQuality(
            MinigameConfig cfg,
            string windowName,
            string[] candidates,
            string switchKey,
            int rawValue,
            string label,
            Action disable)
        {
            if (_ui == null) return;
            object window;
            try { window = _ui.GetWindow(windowName); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".OnTick GetWindow " + windowName, ex);
                return;
            }
            if (window == null) return; // 窗口刚关闭 —— 等下个 tick

            var fi = ResolveFieldOnce(window.GetType(), candidates, switchKey);
            if (fi == null)
            {
                MarkSwitchUnsupported(cfg, windowName, candidates, switchKey, label, disable);
                return;
            }

            object value = ConvertSuccessValue(fi.FieldType, rawValue);
            if (value == null) return;
            try
            {
                Ctx?.Bridge?.WriteFieldSync(window, fi.Name, value);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".WriteFieldSync " + windowName + "." + fi.Name, ex);
            }
        }

        // ============================================================
        // ApplyXiuLianFinish:写进度 = m_maxProgress(若可读) 否则 100
        // ============================================================

        private void ApplyXiuLianFinish(MinigameConfig cfg)
        {
            if (_ui == null) return;
            object window;
            try { window = _ui.GetWindow(UIManagerProxy.MinigameWindowNames[3]); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".OnTick GetWindow XiuLianWindow", ex);
                return;
            }
            if (window == null) return;

            var progressField = ResolveFieldOnce(window.GetType(), XiuLianProgressFieldCandidates, SwitchXiuLianProgress);
            if (progressField == null)
            {
                MarkSwitchUnsupported(cfg,
                    UIManagerProxy.MinigameWindowNames[3],
                    XiuLianProgressFieldCandidates,
                    SwitchXiuLianProgress,
                    "修炼直接完成",
                    () => cfg.XiuLianFinish = false);
                return;
            }

            // 优先用 m_maxProgress 的实际值(类型同进度字段);缺失则回退到 100。
            int target = XiuLianFinishProgressValue;
            var maxField = ResolveFieldOnce(window.GetType(), XiuLianMaxProgressFieldCandidates, SwitchXiuLianMaxProgress);
            if (maxField != null)
            {
                try
                {
                    object raw = maxField.GetValue(window);
                    if (raw != null)
                    {
                        target = ConvertToInt32(raw, XiuLianFinishProgressValue);
                    }
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".ReadMaxProgress", ex);
                }
            }

            object value = ConvertSuccessValue(progressField.FieldType, target);
            if (value == null) return;
            try
            {
                Ctx?.Bridge?.WriteFieldSync(window, progressField.Name, value);
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".WriteFieldSync XiuLianWindow." + progressField.Name, ex);
            }
        }

        // ============================================================
        // ApplyFishHuntMaxReward:候选字段 + 候选值多重尝试
        // ============================================================

        private void ApplyFishHuntMaxReward(MinigameConfig cfg, string windowName)
        {
            if (_ui == null) return;
            object window;
            try { window = _ui.GetWindow(windowName); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".OnTick GetWindow " + windowName, ex);
                return;
            }
            if (window == null) return;

            var fi = ResolveFieldOnce(window.GetType(), FishHuntRewardFieldCandidates, SwitchFishHuntReward);
            if (fi == null)
            {
                MarkSwitchUnsupported(cfg,
                    windowName,
                    FishHuntRewardFieldCandidates,
                    SwitchFishHuntReward,
                    "钓鱼/打猎最大奖励",
                    () => cfg.FishHuntMaxReward = false);
                return;
            }

            // 候选值 [3, 2, 1, 0]:从最高档位向下尝试,第一个 SetValue 成功的视为生效。
            for (int i = 0; i < FishHuntRewardValueCandidates.Length; i++)
            {
                int raw = FishHuntRewardValueCandidates[i];
                object value = ConvertSuccessValue(fi.FieldType, raw);
                if (value == null) continue;
                try
                {
                    Ctx?.Bridge?.WriteFieldSync(window, fi.Name, value);
                    return;
                }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".WriteFieldSync " + windowName + "." + fi.Name +
                                       " value=" + raw, ex);
                }
            }
        }

        // ============================================================
        // ApplyEatNoCost:m_itemDic diff 回填
        // ============================================================

        /// <summary>
        /// 在 EatWindow 打开期间,每帧 diff <see cref="SaveManagerWrapper.ItemDic"/>:
        /// 上一帧 vs 这一帧 count 减少的物品视为"消耗",立刻 <c>save.ChangeItem(id, delta, false)</c> 回填。
        /// 与 <see cref="InventoryModule"/> 的 InfiniteUse 套路一致。
        /// </summary>
        private void ApplyEatNoCost()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return;
            var dic = save.ItemDic;
            if (dic == null) return;

            // 1) 收集 (id, delta) 退还列表 —— 物化后再写,避免在迭代中改 dic。
            var refunds = new List<KeyValuePair<int, int>>();
            foreach (DictionaryEntry e in dic)
            {
                if (!(e.Key is int id)) continue;
                int cur = ReadItemCount(e.Value);
                if (_eatItemSnapshot.TryGetValue(id, out int last) && cur < last)
                {
                    refunds.Add(new KeyValuePair<int, int>(id, last - cur));
                }
            }

            for (int i = 0; i < refunds.Count; i++)
            {
                var kv = refunds[i];
                try { save.ChangeItem(kv.Key, kv.Value, false); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".eat-no-cost refund id=" + kv.Key, ex);
                }
            }

            // 2) 整体替换快照为当前帧的实际值(ChangeItem 已经把 dic 改回去,此时拍的快照是退还后的状态)
            _eatItemSnapshot.Clear();
            foreach (DictionaryEntry e in dic)
            {
                if (!(e.Key is int id)) continue;
                _eatItemSnapshot[id] = ReadItemCount(e.Value);
            }
        }

        private static int ReadItemCount(object raw)
        {
            if (raw is int c) return c;
            if (raw == null) return 0;
            try { return Convert.ToInt32(raw, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        // ============================================================
        // 候选字段名探测 / 缓存
        // ============================================================

        /// <summary>
        /// 在 <paramref name="ownerType"/> 上按 <paramref name="candidates"/> 顺序探测可用字段名,
        /// 命中后缓存 <see cref="FieldInfo"/>。<paramref name="switchKey"/> 用于跨 tick 共享缓存。
        /// 全部缺失返回 null,由调用方决定是否走 R18.8 处理。
        /// </summary>
        private FieldInfo ResolveFieldOnce(Type ownerType, string[] candidates, string switchKey)
        {
            if (ownerType == null || candidates == null) return null;
            if (_resolvedFields.TryGetValue(switchKey, out var cached))
            {
                return cached; // null 也是一种已知结果(代表全部候选缺失)
            }

            var cache = Ctx?.Bridge?.Cache;
            if (cache == null) return null;

            for (int i = 0; i < candidates.Length; i++)
            {
                var fi = cache.ResolveField(ownerType, candidates[i]);
                if (fi != null)
                {
                    _resolvedFields[switchKey] = fi;
                    return fi;
                }
            }

            // 缓存"已确认缺失",由调用方负责 MarkSwitchUnsupported。
            _resolvedFields[switchKey] = null;
            return null;
        }

        /// <summary>R18.8 处理:写日志 + 置回开关 + 推 toast + 缓存 unsupported。</summary>
        private void MarkSwitchUnsupported(
            MinigameConfig cfg,
            string windowName,
            string[] candidates,
            string switchKey,
            string label,
            Action disable)
        {
            if (_fieldMissingLogged.Add(switchKey))
            {
                Ctx?.Log?.Warning(ModuleId + " 字段定位失败:" + windowName + "." +
                                  string.Join("/", candidates) + " 全部缺失,自动禁用对应开关");
            }
            disable?.Invoke();
            Ctx?.Config?.MarkDirty();
            Ctx?.Events?.PushToast("该游戏版本不支持" + label, ToastLevel.Warning);
            _unsupportedSwitches.Add(switchKey);
        }

        // ============================================================
        // 类型适配 / 配置访问
        // ============================================================

        /// <summary>
        /// 把整数语义的"成功"常量按字段类型适配:int / long / short / byte / float / double 直接装箱;
        /// bool → 非零;enum → underlying。不支持的类型返回 null,由调用方跳过本次写入。
        /// </summary>
        private static object ConvertSuccessValue(Type fieldType, int rawValue)
        {
            if (fieldType == null) return null;
            if (fieldType == typeof(int)) return rawValue;
            if (fieldType == typeof(long)) return (long)rawValue;
            if (fieldType == typeof(short)) return (short)rawValue;
            if (fieldType == typeof(byte)) return (byte)Math.Max(0, Math.Min(255, rawValue));
            if (fieldType == typeof(uint)) return (uint)Math.Max(0, rawValue);
            if (fieldType == typeof(float)) return (float)rawValue;
            if (fieldType == typeof(double)) return (double)rawValue;
            if (fieldType == typeof(bool)) return rawValue != 0;
            if (fieldType.IsEnum)
            {
                try { return Enum.ToObject(fieldType, rawValue); }
                catch { return null; }
            }
            return null;
        }

        private static int ConvertToInt32(object raw, int fallback)
        {
            if (raw == null) return fallback;
            switch (raw)
            {
                case int i: return i;
                case long l: return (int)l;
                case short s: return s;
                case byte b: return b;
                case float f: return (int)f;
                case double d: return (int)d;
                case bool bo: return bo ? 1 : 0;
                default:
                    try { return Convert.ToInt32(raw, CultureInfo.InvariantCulture); }
                    catch { return fallback; }
            }
        }

        /// <summary>取当前激活 profile 的 MinigameConfig;ConfigStore / Profiles 不可用时返回 null。</summary>
        private MinigameConfig GetMinigameConfig()
        {
            var current = Ctx?.Config?.Current;
            if (current == null) return null;
            if (current.Profiles == null) return null;

            string activeName = string.IsNullOrEmpty(current.ActiveProfile)
                ? CheatConfig.DefaultProfileName
                : current.ActiveProfile;
            if (!current.Profiles.TryGetValue(activeName, out var profile) || profile == null)
            {
                return null;
            }
            if (profile.Modules == null) profile.Modules = new ModuleConfigs();
            if (profile.Modules.Minigame == null) profile.Modules.Minigame = new MinigameConfig();
            return profile.Modules.Minigame;
        }

        /// <summary>序列化 MinigameConfig 为 MiniJson 字符串。</summary>
        public override string Snapshot()
        {
            var cfg = GetMinigameConfig();
            if (cfg == null) return null;
            return MiniJson.Serialize(new Dictionary<string, object>
            {
                { "lianDanBestQuality", cfg.LianDanBestQuality },
                { "daZaoBestQuality", cfg.DaZaoBestQuality },
                { "eatNoCost", cfg.EatNoCost },
                { "xiuLianFinish", cfg.XiuLianFinish },
                { "chessAutoWin", cfg.ChessAutoWin },
                { "fishHuntMaxReward", cfg.FishHuntMaxReward },
            });
        }

        /// <summary>反序列化 Snapshot 字符串到 MinigameConfig。</summary>
        public override void Restore(string state)
        {
            if (string.IsNullOrEmpty(state)) return;
            object root;
            try { root = MiniJson.Deserialize(state); }
            catch { return; }
            if (!(root is IDictionary<string, object> dict)) return;
            var cfg = GetMinigameConfig();
            if (cfg == null) return;
            if (dict.TryGetValue("lianDanBestQuality", out var v1) && v1 is bool b1) cfg.LianDanBestQuality = b1;
            if (dict.TryGetValue("daZaoBestQuality", out var v2) && v2 is bool b2) cfg.DaZaoBestQuality = b2;
            if (dict.TryGetValue("eatNoCost", out var v3) && v3 is bool b3) cfg.EatNoCost = b3;
            if (dict.TryGetValue("xiuLianFinish", out var v4) && v4 is bool b4) cfg.XiuLianFinish = b4;
            if (dict.TryGetValue("chessAutoWin", out var v5) && v5 is bool b5) cfg.ChessAutoWin = b5;
            if (dict.TryGetValue("fishHuntMaxReward", out var v6) && v6 is bool b6) cfg.FishHuntMaxReward = b6;
            Ctx?.Config?.MarkDirty();
        }
    }
}
