using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 快捷条模块 <c>quickbar</c>。把 12 槽快捷条的"槽 ↔ actionId"绑定关系暴露给 Web_UI。
    /// 详见 design.md §13.3 / R22.5 / R22.6。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单(3 个)</b>:
    /// <list type="bullet">
    /// <item><description><c>list</c>:返回 12 个槽位 <c>{ slot, keyName, actionId, displayName }</c>。
    ///     <c>actionId</c> 来自当前 ActiveProfile 的 <see cref="HotkeyProfileConfig.QuickBar"/>;
    ///     <c>displayName</c> 通过 <see cref="HotkeyProfile.GetAction"/> 反查得到,未绑定 / 未注册时为空串。</description></item>
    /// <item><description><c>bind</c>{ slot, actionId }:绑定 / 替换槽位。
    ///     <c>slot</c> ∈ [<see cref="QuickBar.MinSlot"/>, <see cref="QuickBar.MaxSlot"/>],
    ///     <c>actionId</c> 必须已通过 <see cref="HotkeyProfile.Register"/> 注册,
    ///     否则返回 BAD_REQUEST。</description></item>
    /// <item><description><c>clear</c>{ slot }:清除指定槽位绑定。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>持久化</b>:本模块直接读写
    /// <c>ConfigStore.Current.Profiles[ActiveProfile].Hotkeys.QuickBar</c> 列表,
    /// 改动后调 <see cref="ConfigStore.MarkDirty"/> 触发 500ms debounce 落盘(R23.2)。
    /// 与 <see cref="QuickBar"/> 运行时实例解耦:运行时按键派发由 task 8.5 InputRouter 串联,
    /// 本模块只负责"UI 编辑槽位"的 IPC 入口。
    /// </para>
    /// <para>
    /// <b>AvailableIn = Combat</b>:与 <see cref="QuickBar"/> 类的"仅战斗激活"语义一致;
    /// 但本模块的 <c>list</c> 在所有状态下都安全(只读配置),实际限制由 IPC 层根据
    /// SessionState + AvailableIn 兜底。<see cref="ReadOnlyIn"/> = None,因为快捷条编辑
    /// 不依赖 SaveData,与战斗存档完全解耦。
    /// </para>
    /// </remarks>
    public sealed class QuickBarModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段。</summary>
        public const string ModuleId = "quickbar";

        public const string OpList  = "list";
        public const string OpBind  = "bind";
        public const string OpClear = "clear";

        // ---- ICheatModule 元数据 ------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "快捷条";

        /// <summary>
        /// AvailableIn = <see cref="SessionMask.Combat"/>。与 <see cref="QuickBar"/> 类
        /// "仅战斗激活"的运行时语义一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Combat;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.None;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");
            }

            switch (req.Op)
            {
                case OpList:  return HandleList();
                case OpBind:  return HandleBind(req);
                case OpClear: return HandleClear(req);
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ---- op: list -----------------------------------------------------

        private CheatResponse HandleList()
        {
            var profile = GetActiveProfile();
            var bindings = profile?.Hotkeys?.QuickBar;
            var hotkeys = Ctx?.Hotkeys;

            // slot → actionId 映射(O(1) 查找)。
            var lookup = new Dictionary<int, string>(QuickBar.SlotCount);
            if (bindings != null)
            {
                foreach (var b in bindings)
                {
                    if (b == null) continue;
                    if (b.Slot < QuickBar.MinSlot || b.Slot > QuickBar.MaxSlot) continue;
                    lookup[b.Slot] = b.ActionId ?? string.Empty;
                }
            }

            var slots = new List<object>(QuickBar.SlotCount);
            for (int slot = QuickBar.MinSlot; slot <= QuickBar.MaxSlot; slot++)
            {
                lookup.TryGetValue(slot, out var actionId);
                actionId = actionId ?? string.Empty;

                string displayName = string.Empty;
                if (hotkeys != null && !string.IsNullOrEmpty(actionId))
                {
                    var act = hotkeys.GetAction(actionId);
                    if (act != null) displayName = act.DisplayName ?? string.Empty;
                }

                slots.Add(new Dictionary<string, object>(4)
                {
                    { "slot",        slot },
                    { "keyName",     QuickBar.GetKeyNameForSlot(slot) ?? string.Empty },
                    { "actionId",    actionId },
                    { "displayName", displayName },
                });
            }

            return CheatResponse.Ok(new Dictionary<string, object>(1)
            {
                { "slots", slots },
            });
        }

        // ---- op: bind -----------------------------------------------------

        private CheatResponse HandleBind(CheatRequest req)
        {
            int slot = GetInt(req.Args, "slot", -1);
            if (slot < QuickBar.MinSlot || slot > QuickBar.MaxSlot)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "slot=" + slot + " 越界,应 ∈ [" + QuickBar.MinSlot + "," + QuickBar.MaxSlot + "]");
            }

            string actionId = GetString(req.Args, "actionId");
            if (string.IsNullOrEmpty(actionId))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "缺少 args.actionId(清除请用 clear op)");
            }

            // 校验 actionId 已注册。仅在 HotkeyProfile 已注入时校验,避免单测场景下卡住。
            var hotkeys = Ctx?.Hotkeys;
            if (hotkeys != null && hotkeys.GetAction(actionId) == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "未注册的动作 actionId=" + actionId);
            }

            var profile = EnsureActiveProfile(out var errResp);
            if (profile == null) return errResp;

            UpsertBinding(profile.Hotkeys, slot, actionId);
            try { Ctx?.Config?.MarkDirty(); }
            catch (Exception ex) { Ctx?.Log?.Exception("quickbar.MarkDirty", ex); }

            return CheatResponse.Ok(new Dictionary<string, object>(2)
            {
                { "slot",     slot },
                { "actionId", actionId },
            });
        }

        // ---- op: clear ----------------------------------------------------

        private CheatResponse HandleClear(CheatRequest req)
        {
            int slot = GetInt(req.Args, "slot", -1);
            if (slot < QuickBar.MinSlot || slot > QuickBar.MaxSlot)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "slot=" + slot + " 越界,应 ∈ [" + QuickBar.MinSlot + "," + QuickBar.MaxSlot + "]");
            }

            var profile = EnsureActiveProfile(out var errResp);
            if (profile == null) return errResp;

            RemoveBinding(profile.Hotkeys, slot);
            try { Ctx?.Config?.MarkDirty(); }
            catch (Exception ex) { Ctx?.Log?.Exception("quickbar.MarkDirty", ex); }

            return CheatResponse.Ok(new Dictionary<string, object>(1)
            {
                { "slot", slot },
            });
        }

        // ---- helpers ------------------------------------------------------

        /// <summary>取当前激活 profile,不存在返回 null。</summary>
        private ProfileConfig GetActiveProfile()
        {
            var cfg = Ctx?.Config?.Current;
            if (cfg == null || cfg.Profiles == null) return null;
            string activeName = cfg.ActiveProfile;
            if (string.IsNullOrEmpty(activeName)) return null;
            cfg.Profiles.TryGetValue(activeName, out var p);
            return p;
        }

        /// <summary>取当前激活 profile,确保 Hotkeys 子节点已就位。失败时通过 out 参数返回错误响应。</summary>
        private ProfileConfig EnsureActiveProfile(out CheatResponse err)
        {
            err = null;
            var cfg = Ctx?.Config?.Current;
            if (cfg == null)
            {
                err = CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "ConfigStore 未注入");
                return null;
            }
            if (cfg.Profiles == null || string.IsNullOrEmpty(cfg.ActiveProfile)
                || !cfg.Profiles.TryGetValue(cfg.ActiveProfile, out var profile)
                || profile == null)
            {
                err = CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest,
                    "未找到激活 profile=" + (cfg.ActiveProfile ?? "<null>"));
                return null;
            }
            if (profile.Hotkeys == null)
            {
                profile.Hotkeys = new HotkeyProfileConfig();
            }
            return profile;
        }

        /// <summary>把 (slot, actionId) 写入(替换)<see cref="HotkeyProfileConfig.QuickBar"/> 列表。</summary>
        private static void UpsertBinding(HotkeyProfileConfig hotkeys, int slot, string actionId)
        {
            if (hotkeys.QuickBar == null) hotkeys.QuickBar = new List<QuickBarSlotConfig>();
            for (int i = 0; i < hotkeys.QuickBar.Count; i++)
            {
                var s = hotkeys.QuickBar[i];
                if (s != null && s.Slot == slot)
                {
                    s.ActionId = actionId;
                    return;
                }
            }
            hotkeys.QuickBar.Add(new QuickBarSlotConfig { Slot = slot, ActionId = actionId });
        }

        /// <summary>从 <see cref="HotkeyProfileConfig.QuickBar"/> 中移除指定槽位。</summary>
        private static void RemoveBinding(HotkeyProfileConfig hotkeys, int slot)
        {
            if (hotkeys.QuickBar == null) return;
            for (int i = hotkeys.QuickBar.Count - 1; i >= 0; i--)
            {
                var s = hotkeys.QuickBar[i];
                if (s != null && s.Slot == slot)
                {
                    hotkeys.QuickBar.RemoveAt(i);
                }
            }
        }

        // ---- 参数读取 -----------------------------------------------------

        private static string GetString(IDictionary<string, object> args, string key)
        {
            if (args == null) return string.Empty;
            if (!args.TryGetValue(key, out var v) || v == null) return string.Empty;
            return v as string ?? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }

        private static int GetInt(IDictionary<string, object> args, string key, int defaultValue)
        {
            if (args == null) return defaultValue;
            if (!args.TryGetValue(key, out var v) || v == null) return defaultValue;
            try
            {
                if (v is int i) return i;
                if (v is long l) return checked((int)l);
                if (v is double d) return checked((int)d);
                return Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                return defaultValue;
            }
        }
    }
}
