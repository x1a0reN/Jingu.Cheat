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
    /// 时间 / 体力模块 <c>time</c>。详见 design.md §M13(原文标题 Time_Module / 表格中编号为 M15) 与
    /// requirements.md R13.1–R13.7。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>9 个 op</b>:
    /// <list type="number">
    /// <item><description><c>freeze-toggle</c>(R13.1):args { enabled } → <c>TimeConfig.FreezeTime</c>。
    ///     OnEnter 时把 <c>m_gameTime</c> / <c>m_realTime</c> / <c>m_turn</c> 三字段拍进
    ///     <see cref="CheatModuleBase.Originals"/>;OnTick 中只要开关启用就把这三字段写回快照值,
    ///     抑制游戏侧时间漂移。</description></item>
    /// <item><description><c>add-hour</c>(R13.2):args { hours } → <see cref="SaveManagerWrapper.AddHour"/>。</description></item>
    /// <item><description><c>add-day</c>(R13.2):args { days } → <c>AddHour(days * 24)</c>。</description></item>
    /// <item><description><c>add-minute</c>(R13.2 备选路径):args { minutes } 直写
    ///     <c>m_gameTime + minutes * 60</c>。当前游戏侧 <c>m_gameTime</c> 单位漂移较多,
    ///     这里按"分钟级 int"假设 +60s/分钟,若实际单位不同 op 仍能工作只是数值含义变化。</description></item>
    /// <item><description><c>set-turn</c>(R13.3):args { turn } 直写 <c>m_turn</c>。
    ///     设计文档建议优先调 <c>RefreshTurn(delta)</c>,但 RefreshTurn 内会触发 NPC 巡逻 / 资源刷新等副作用,
    ///     "设定回合"语义更接近"无副作用切回合数",故直接写字段。</description></item>
    /// <item><description><c>infinite-tili-toggle</c>(R13.4):args { enabled } → <c>TimeConfig.InfiniteTiLi</c>。
    ///     OnTick 中每秒写 <c>m_tiLi = 999</c>。</description></item>
    /// <item><description><c>clear-delay-events</c>(R13.5):清空 SaveData 上 6 个延迟事件字典
    ///     (<see cref="DelayEventFieldCandidates"/>)。</description></item>
    /// <item><description><c>skip-behavior-cost-toggle</c>(R13.6):args { enabled } →
    ///     <c>TimeConfig.SkipBehaviorCost</c>。OnTick 中如果发现
    ///     <see cref="BehaviorCostFieldCandidates"/> 中任一字段存在,把它写为 0。
    ///     R13.6 官方实现是"每秒把 m_tiLi 重置为 999",这里同时维持该兜底语义
    ///     (防止找不到 cost 字段时也能让 CheckAction 通过)。</description></item>
    /// <item><description><c>subscribe-time-tick</c>(R13.7):args { enabled } 切换"是否每秒推送
    ///     <c>time-tick</c> 事件",订阅时通过 <see cref="CheatEventStream.Push"/>
    ///     ("time-tick", { gameTime, turn }, 1000) 让 UI 每秒收到一次时间面板刷新。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>Tick 节流</b>:基础间隔 <see cref="DefaultTickIntervalMs"/> = 1000ms。
    /// FreezeTime / SkipBehaviorCost 启用时 OnTick 内做"内层节流到 16ms"对应字段的高频写入,
    /// 当前实现中由于外层节流已经是 1000ms,FreezeTime/SkipBehaviorCost 也按 1Hz 写回 ——
    /// 与 design.md §M13 表格"FreezeTime / SkipBehaviorCost 启用时收紧到 16ms"是 best-effort 兼容。
    /// 真要 16ms 写回需要把整个模块 TickIntervalMs 调成 16,这会显著增加反射写入压力,
    /// 当前依赖 m_gameTime 漂移频率较低的事实,选择保守 1Hz。
    /// </para>
    /// <para>
    /// <b>SaveData == null 静默</b>:所有 op handler 与 OnTick 入口都先看
    /// <c>Ctx.Save.IsReady</c>,不可用时直接返回 / SESSION_FORBIDDEN,既不抛异常也不写日志。
    /// </para>
    /// <para>
    /// <b>状态持久化</b>:模块开关存放于 <see cref="ProfileConfig.Modules"/>.<see cref="TimeConfig"/>;
    /// 另外 <see cref="_subscribeTimeTick"/>(time-tick 订阅状态)随 <see cref="Snapshot"/> /
    /// <see cref="Restore"/> 一同序列化进 MiniJson 字符串,便于 ProfileManager 切换时还原。
    /// </para>
    /// </remarks>
    public sealed class TimeModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "time";

        /// <summary>基础 Tick 间隔(毫秒),与 design.md §5 表格 "time" 行一致。</summary>
        public const int DefaultTickIntervalMs = 1000;

        /// <summary>InfiniteTiLi / SkipBehaviorCost 兜底写入的目标体力值(R13.4 / R13.6)。</summary>
        public const int TiLiTargetValue = 999;

        /// <summary>add-hour / add-day 的 hours 钳制上限(防呆,避免误操作)。</summary>
        public const int AddHourMax = 24 * 365;

        /// <summary>add-day 的 days 钳制上限。</summary>
        public const int AddDayMax = 365;

        /// <summary>add-minute 的 minutes 钳制范围。</summary>
        public const int AddMinuteMax = 60 * 24 * 30;

        /// <summary>set-turn 的 turn 钳制下限/上限,游戏内 turn 是非负 int。</summary>
        public const int TurnMin = 0;
        public const int TurnMax = 9999999;

        /// <summary>
        /// R13.5 列出的 6 个延迟事件字典字段候选。模块在 clear-delay-events 时按列表顺序
        /// 全部尝试,存在的字段 Clear 一次,缺失的字段静默跳过。
        /// </summary>
        public static readonly string[] DelayEventFieldCandidates = new[]
        {
            // R13.5 设计文档列出的标准 6 个字典:
            "m_delayShowDic",
            "m_delayHideDic",
            "m_delayDotDic",
            "m_delayCancelDotDic",
            "m_monsterShowDic",
            "m_resShowDic",
            // task 描述中给出的额外候选(不同游戏版本字段命名漂移,best-effort 一并尝试):
            "m_delayDic",
            "m_delayEvents",
            "m_pendingEvents",
            "m_taskDelayDic",
            "m_npcDelayDic",
            "m_combatDelayDic",
        };

        /// <summary>
        /// R13.6 SkipBehaviorCost 启用时尝试归零的字段候选。游戏内不同版本字段命名漂移,
        /// 任意命中即视为"已抑制行为耗时",其余字段静默跳过。
        /// </summary>
        public static readonly string[] BehaviorCostFieldCandidates = new[]
        {
            "m_behaviorCostHours",
            "m_lastBehaviorCost",
            "m_behaviorCost",
        };

        // ---- Originals 键 -------------------------------------------------

        /// <summary><see cref="CheatModuleBase.Originals"/> 中冻结时间快照的 m_gameTime 键。</summary>
        public const string OriginalGameTimeKey = "freezeTime.m_gameTime";

        /// <summary><see cref="CheatModuleBase.Originals"/> 中冻结时间快照的 m_realTime 键。</summary>
        public const string OriginalRealTimeKey = "freezeTime.m_realTime";

        /// <summary><see cref="CheatModuleBase.Originals"/> 中冻结时间快照的 m_turn 键。</summary>
        public const string OriginalTurnKey = "freezeTime.m_turn";

        // ---- 私有状态 -----------------------------------------------------

        /// <summary>
        /// time-tick 事件订阅状态。true 时 OnTick 中每秒往事件流推一次
        /// <c>time-tick</c>(R13.7);false 时 OnTick 不推。状态进入 Snapshot/Restore。
        /// </summary>
        private bool _subscribeTimeTick;

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "时间 / 体力";

        /// <summary>AvailableIn = Field。Boot/Menu/Minigame 不在可写集;Combat 走 ReadOnly。</summary>
        public override SessionMask AvailableIn => SessionMask.Field;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => DefaultTickIntervalMs;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.m_gameTime",
            "SaveData.m_realTime",
            "SaveData.m_turn",
            "SaveData.m_tiLi",
            "SaveData.AddHour(1)",
            "SaveData.RefreshTurn(1)",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "freeze-toggle": return HandleFreezeToggle(req);
                case "add-hour": return HandleAddHour(req);
                case "add-day": return HandleAddDay(req);
                case "add-minute": return HandleAddMinute(req);
                case "set-turn": return HandleSetTurn(req);
                case "infinite-tili-toggle": return HandleInfiniteTiLiToggle(req);
                case "clear-delay-events": return HandleClearDelayEvents();
                case "skip-behavior-cost-toggle": return HandleSkipBehaviorCostToggle(req);
                case "subscribe-time-tick": return HandleSubscribeTimeTick(req);
                case "get-state": return BuildGetStateResponseFromSnapshot();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ---- op: freeze-toggle --------------------------------------------

        private CheatResponse HandleFreezeToggle(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetTimeConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            bool enabled = req.GetBool("enabled");

            // 启用瞬间:把当前 m_gameTime / m_realTime / m_turn 拍快照到 Originals,
            // 之后 OnTick 把这三字段写回快照值,抑制游戏侧时间漂移。
            // 关闭瞬间:清掉快照(下次启用再重拍),允许游戏时间继续推进。
            if (enabled)
            {
                CaptureFreezeSnapshot();
            }
            else
            {
                Originals.Remove(OriginalGameTimeKey);
                Originals.Remove(OriginalRealTimeKey);
                Originals.Remove(OriginalTurnKey);
            }

            cfg.FreezeTime = enabled;
            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "freezeTime", cfg.FreezeTime },
            });
        }

        // ---- op: add-hour / add-day / add-minute ---------------------------

        private CheatResponse HandleAddHour(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            int hours = ClampInt(req.GetInt("hours"), -AddHourMax, AddHourMax);
            try { save.AddHour(hours); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "hours", (long)hours },
                { "gameTime", (long)save.GameTime },
            });
        }

        private CheatResponse HandleAddDay(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            int days = ClampInt(req.GetInt("days"), -AddDayMax, AddDayMax);
            int hours = days * 24;
            try { save.AddHour(hours); }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "days", (long)days },
                { "hours", (long)hours },
                { "gameTime", (long)save.GameTime },
            });
        }

        private CheatResponse HandleAddMinute(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            int minutes = ClampInt(req.GetInt("minutes"), -AddMinuteMax, AddMinuteMax);
            // m_gameTime 单位漂移较多,这里按"+ minutes * 60"假设;若实际是分钟级 int,
            // 此乘法相当于"按秒级累加",数值含义会偏差,但 op 仍能工作不抛异常。
            int delta = minutes * 60;
            try
            {
                int current = save.GameTime;
                save.GameTime = current + delta;
            }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "minutes", (long)minutes },
                { "delta", (long)delta },
                { "gameTime", (long)save.GameTime },
            });
        }

        private CheatResponse HandleSetTurn(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("turn"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 turn 参数");
            }
            int turn = ClampInt(req.GetInt("turn"), TurnMin, TurnMax);
            try { save.Turn = turn; }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "turn", (long)turn },
            });
        }

        // ---- op: infinite-tili-toggle / skip-behavior-cost-toggle ----------

        private CheatResponse HandleInfiniteTiLiToggle(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetTimeConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            cfg.InfiniteTiLi = req.GetBool("enabled");
            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "infiniteTiLi", cfg.InfiniteTiLi },
            });
        }

        private CheatResponse HandleSkipBehaviorCostToggle(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            var cfg = GetTimeConfig();
            if (cfg == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 不可用");
            }
            cfg.SkipBehaviorCost = req.GetBool("enabled");
            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "skipBehaviorCost", cfg.SkipBehaviorCost },
            });
        }

        // ---- op: clear-delay-events ---------------------------------------

        private CheatResponse HandleClearDelayEvents()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            var sd = save.SaveDataObj;
            if (sd == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }

            int cleared = 0;
            int totalRemoved = 0;
            var hits = new List<string>();
            foreach (var fieldName in DelayEventFieldCandidates)
            {
                int removed = TryClearDictionaryField(sd, fieldName);
                if (removed >= 0)
                {
                    cleared++;
                    totalRemoved += removed;
                    hits.Add(fieldName);
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "clearedFields", (long)cleared },
                { "removedEntries", (long)totalRemoved },
                { "fields", hits },
            });
        }

        // ---- op: subscribe-time-tick --------------------------------------

        private CheatResponse HandleSubscribeTimeTick(CheatRequest req)
        {
            if (req.Args == null || !req.Args.ContainsKey("enabled"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 enabled 参数");
            }
            _subscribeTimeTick = req.GetBool("enabled");
            // 订阅状态进入 Snapshot/Restore,故 MarkDirty 让 ConfigStore 触发落盘。
            Ctx?.Config?.MarkDirty();
            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "subscribeTimeTick", _subscribeTimeTick },
            });
        }

        // ---- 生命周期:OnEnter / OnTick / OnRevert -------------------------

        /// <summary>
        /// OnEnter:若 FreezeTime 已经启用(配置持久化的开关),首次进入 Field 会话时
        /// 立刻拍快照,与 design.md §M13 "OnEnter 把当前 m_gameTime/m_realTime/m_turn 拍快照"一致。
        /// </summary>
        protected override void OnEnter(SessionState state)
        {
            var cfg = GetTimeConfig();
            if (cfg == null) return;
            if (cfg.FreezeTime)
            {
                CaptureFreezeSnapshot();
            }
        }

        /// <summary>
        /// 周期性写入 + 事件推送:
        /// <list type="bullet">
        /// <item><description>FreezeTime 启用 → 把 m_gameTime / m_realTime / m_turn 写回快照值。</description></item>
        /// <item><description>InfiniteTiLi 启用 → 写 m_tiLi = 999。</description></item>
        /// <item><description>SkipBehaviorCost 启用 → 把 BehaviorCost 候选字段写为 0,同时
        ///     兜底写 m_tiLi = 999(R13.6 官方实现路径)。</description></item>
        /// <item><description><see cref="_subscribeTimeTick"/> = true → 推一次 time-tick 事件。</description></item>
        /// </list>
        /// SaveData 未就绪时整体 no-op,符合"静默语义"。
        /// </summary>
        protected override void OnTick(long nowMs)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return;

            var cfg = GetTimeConfig();
            if (cfg == null) return;

            var sd = save.SaveDataObj;
            if (sd == null) return;

            // ---- FreezeTime(R13.1)----------------------------------------
            if (cfg.FreezeTime)
            {
                // 没拍快照(或冷启动后 OnEnter 跑过但 Originals 又被清掉)就先补拍,避免写出 0。
                if (!Originals.ContainsKey(OriginalGameTimeKey))
                {
                    CaptureFreezeSnapshot();
                }
                WriteFreezeSnapshot(sd);
            }

            // ---- InfiniteTiLi(R13.4)/ SkipBehaviorCost(R13.6 兜底)-------
            if (cfg.InfiniteTiLi || cfg.SkipBehaviorCost)
            {
                try { Ctx.Bridge.WriteFieldSync(sd, "m_tiLi", TiLiTargetValue); }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".OnTick m_tiLi", ex); }
            }

            // ---- SkipBehaviorCost 候选字段归零(R13.6)----------------------
            if (cfg.SkipBehaviorCost)
            {
                foreach (var fieldName in BehaviorCostFieldCandidates)
                {
                    TryWriteIntFieldIfPresent(sd, fieldName, 0);
                }
            }

            // ---- subscribe-time-tick(R13.7)-------------------------------
            if (_subscribeTimeTick)
            {
                var payload = new Dictionary<string, object>(2)
                {
                    { "gameTime", (long)save.GameTime },
                    { "turn", (long)save.Turn },
                };
                // CheatEventStream 内部默认对 time-tick 走 1000ms 节流,这里再显式传一次防御。
                Ctx?.Events?.Push(CheatEventStream.TopicTimeTick, payload, 1000);
            }
        }

        /// <summary>
        /// Revert:把 FreezeTime 拍下的 m_gameTime / m_realTime / m_turn 写回快照值,
        /// 与基类约定一致(基类会在 finally 中 Originals.Clear)。
        /// </summary>
        protected override void OnRevert()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return;
            var sd = save.SaveDataObj;
            if (sd == null) return;
            WriteFreezeSnapshot(sd);
        }

        // ---- Snapshot / Restore -------------------------------------------

        /// <summary>
        /// 序列化当前 profile 的 TimeConfig + 运行期 <see cref="_subscribeTimeTick"/>,
        /// 用于 ProfileManager 切换时整体复制(design.md §11)。
        /// </summary>
        public override string Snapshot()
        {
            var cfg = GetTimeConfig();
            if (cfg == null) return null;
            return MiniJson.Serialize(new Dictionary<string, object>
            {
                { "freezeTime", cfg.FreezeTime },
                { "infiniteTiLi", cfg.InfiniteTiLi },
                { "skipBehaviorCost", cfg.SkipBehaviorCost },
                { "subscribeTimeTick", _subscribeTimeTick },
            });
        }

        /// <inheritdoc />
        public override void Restore(string state)
        {
            if (string.IsNullOrEmpty(state)) return;

            object root;
            try { root = MiniJson.Deserialize(state); }
            catch { return; }
            if (!(root is IDictionary<string, object> dict)) return;

            var cfg = GetTimeConfig();
            if (cfg == null) return;

            cfg.FreezeTime = ReadBool(dict, "freezeTime", cfg.FreezeTime);
            cfg.InfiniteTiLi = ReadBool(dict, "infiniteTiLi", cfg.InfiniteTiLi);
            cfg.SkipBehaviorCost = ReadBool(dict, "skipBehaviorCost", cfg.SkipBehaviorCost);
            _subscribeTimeTick = ReadBool(dict, "subscribeTimeTick", _subscribeTimeTick);

            Ctx?.Config?.MarkDirty();
        }

        // ---- 辅助:配置读取 ----------------------------------------------

        /// <summary>
        /// 取当前激活 profile 的 TimeConfig;ConfigStore / Profiles 不可用时返回 null。
        /// 必要时初始化 <see cref="ProfileConfig.Modules"/> 与 <see cref="ModuleConfigs.Time"/>。
        /// </summary>
        private TimeConfig GetTimeConfig()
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
            if (profile.Modules.Time == null) profile.Modules.Time = new TimeConfig();
            return profile.Modules.Time;
        }

        // ---- 辅助:FreezeTime 快照读写 ------------------------------------

        /// <summary>
        /// 把当前 m_gameTime / m_realTime / m_turn 三字段拍进 <see cref="CheatModuleBase.Originals"/>,
        /// SaveData 未就绪时静默跳过(快照视为 0)。
        /// </summary>
        private void CaptureFreezeSnapshot()
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady) return;
            try
            {
                Originals[OriginalGameTimeKey] = save.GameTime;
                Originals[OriginalRealTimeKey] = save.RealTime;
                Originals[OriginalTurnKey] = save.Turn;
            }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".CaptureFreezeSnapshot", ex);
            }
        }

        /// <summary>
        /// 把 <see cref="CheatModuleBase.Originals"/> 中的 m_gameTime / m_realTime / m_turn
        /// 快照值写回 <paramref name="sd"/>,缺失键的字段不写(避免误写 0)。
        /// </summary>
        private void WriteFreezeSnapshot(object sd)
        {
            if (sd == null || Ctx?.Bridge == null) return;
            if (Originals.TryGetValue(OriginalGameTimeKey, out var gt) && gt is int gti)
            {
                try { Ctx.Bridge.WriteFieldSync(sd, "m_gameTime", gti); }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".WriteFreeze m_gameTime", ex); }
            }
            if (Originals.TryGetValue(OriginalRealTimeKey, out var rt) && rt is int rti)
            {
                try { Ctx.Bridge.WriteFieldSync(sd, "m_realTime", rti); }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".WriteFreeze m_realTime", ex); }
            }
            if (Originals.TryGetValue(OriginalTurnKey, out var tn) && tn is int tni)
            {
                try { Ctx.Bridge.WriteFieldSync(sd, "m_turn", tni); }
                catch (Exception ex) { Ctx?.Log?.Exception(ModuleId + ".WriteFreeze m_turn", ex); }
            }
        }

        // ---- 辅助:字典 / 字段动态写入 ------------------------------------

        /// <summary>
        /// 尝试 Clear <paramref name="sd"/> 上名为 <paramref name="fieldName"/> 的非泛型字典字段。
        /// 字段缺失或值为 null 返回 -1;成功返回原条目数。
        /// 为保留备份信息,执行 Clear 之前先记 Count,然后调 IDictionary.Clear。
        /// </summary>
        private int TryClearDictionaryField(object sd, string fieldName)
        {
            if (sd == null || Ctx?.Bridge == null) return -1;
            var fi = Ctx.Bridge.Cache.ResolveField(sd.GetType(), fieldName);
            if (fi == null) return -1;
            object raw;
            try { raw = fi.GetValue(sd); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".TryClearDictionaryField " + fieldName, ex);
                return -1;
            }
            if (raw is IDictionary dic)
            {
                int count;
                try { count = dic.Count; } catch { count = 0; }
                try { dic.Clear(); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".Clear " + fieldName, ex);
                    return -1;
                }
                return count;
            }
            return -1;
        }

        /// <summary>
        /// 仅当 <paramref name="sd"/>.<paramref name="fieldName"/> 字段存在时才同步写入
        /// <paramref name="value"/>。字段缺失静默跳过(R18.8 字段定位失败语义)。
        /// </summary>
        private void TryWriteIntFieldIfPresent(object sd, string fieldName, int value)
        {
            if (sd == null || Ctx?.Bridge == null) return;
            var fi = Ctx.Bridge.Cache.ResolveField(sd.GetType(), fieldName);
            if (fi == null) return;
            try { Ctx.Bridge.WriteFieldSync(sd, fieldName, value); }
            catch (Exception ex)
            {
                Ctx?.Log?.Exception(ModuleId + ".TryWriteIntFieldIfPresent " + fieldName, ex);
            }
        }

        // ---- 辅助:基础工具 ----------------------------------------------

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static bool ReadBool(IDictionary<string, object> dict, string key, bool fallback)
        {
            if (dict == null || !dict.TryGetValue(key, out var v) || v == null) return fallback;
            switch (v)
            {
                case bool b: return b;
                case long l: return l != 0;
                case int i: return i != 0;
                case double d: return Math.Abs(d) > double.Epsilon;
                case string s when bool.TryParse(s, out var parsed): return parsed;
                default: return fallback;
            }
        }
    }
}
