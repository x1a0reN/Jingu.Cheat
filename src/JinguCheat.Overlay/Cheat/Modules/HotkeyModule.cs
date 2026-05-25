using System;
using System.Collections.Generic;
using System.Diagnostics;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 热键模块 <c>hotkey</c>。把 <see cref="HotkeyProfile"/> 暴露给 Web_UI,
    /// 实现 design.md §13(HotkeyProfile)与 R22.x(录制 / 冲突 / 方案切换 / 恢复默认)所述
    /// 全部交互。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单(7 个)</b>:
    /// <list type="bullet">
    /// <item><description><c>list</c>:返回当前所有 <see cref="HotkeyAction"/> 的 id/displayName/
    ///     当前键 / 修饰键 / 是否处于默认值。供 UI 渲染热键表。</description></item>
    /// <item><description><c>start-recording</c>{ id, key, modifiers }:
    ///     调 <see cref="HotkeyProfile.BeginRecording"/> 后立刻 <see cref="HotkeyProfile.FeedKeyDuringRecording"/>。
    ///     无冲突 → 立即 Rebind,返回 <c>{ status: "bound" }</c>;
    ///     有冲突 → 后端推 <c>hotkey-conflict</c> 事件,本调用返回
    ///     <c>{ status: "conflict", existing, key, modifiers }</c> 让 UI 知道仍要等用户确认。
    ///     args.key 为空时退化为"仅开启 5 秒录制窗口",由前端自己捕获按键再回调一次。</description></item>
    /// <item><description><c>confirm-rebind</c>{ id, key, modifiers }:
    ///     用户在冲突弹窗点"替换",调 <see cref="HotkeyProfile.ConfirmRebind"/> 写入新映射。
    ///     额外接 args.replace=true 校验作为防误调防线。</description></item>
    /// <item><description><c>cancel-rebind</c>{ id }:
    ///     用户取消替换,调 <see cref="HotkeyProfile.CancelRecording"/> 清录制态。</description></item>
    /// <item><description><c>reset</c>{ id }:把指定动作的 CurrentKey/CurrentModifiers 恢复为
    ///     <see cref="HotkeyAction.DefaultKey"/> / <see cref="HotkeyAction.Modifiers"/>。</description></item>
    /// <item><description><c>list-schemes</c>:返回 <see cref="HotkeyProfile.DefinedSchemes"/> +
    ///     <see cref="HotkeyProfile.ActiveScheme"/>,供 UI 渲染方案下拉框。</description></item>
    /// <item><description><c>switch-scheme</c>{ name }:调 <see cref="HotkeyProfile.SwitchScheme"/>,
    ///     成功后会把方案名同步进 ConfigStore 触发 debounce 落盘(R23.2)。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>AvailableIn = All ∪ Menu ∪ Boot</b>:热键设置面板必须在任何会话状态下都可访问,
    /// 否则用户无法在主菜单里改键。<see cref="ReadOnlyIn"/> = None,因为本模块不写
    /// SaveData,只改 HotkeyProfile 这种过程内状态,与战斗存档完全解耦。
    /// </para>
    /// <para>
    /// <b>持久化</b>:本模块自身不实现 Snapshot/Restore —— 热键映射的落盘走
    /// <see cref="ConfigStoreModule"/> + <see cref="HotkeyProfileConfig"/> 通道,与 design.md §12
    /// schema 一致。本模块只负责"暴露写入入口",由 ConfigStore 的 500ms debounce 自动同步。
    /// </para>
    /// </remarks>
    public sealed class HotkeyModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段。</summary>
        public const string ModuleId = "hotkey";

        // op 名常量,集中维护避免拼写错误。
        public const string OpList            = "list";
        public const string OpStartRecording  = "start-recording";
        public const string OpConfirmRebind   = "confirm-rebind";
        public const string OpCancelRebind    = "cancel-rebind";
        public const string OpReset           = "reset";
        public const string OpListSchemes     = "list-schemes";
        public const string OpSwitchScheme    = "switch-scheme";

        /// <summary>录制超时窗口(ms),与 R22.2 一致。</summary>
        public const int RecordingTimeoutMs = 5000;

        // ---- ICheatModule 元数据 ------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "热键";

        /// <summary>
        /// AvailableIn = <see cref="SessionMask.All"/> ∪ <see cref="SessionMask.Menu"/> ∪ <see cref="SessionMask.Boot"/>。
        /// 热键面板必须在主菜单(Menu)与启动(Boot)阶段也能用。
        /// </summary>
        public override SessionMask AvailableIn =>
            SessionMask.All | SessionMask.Menu | SessionMask.Boot;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.None;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        // ---- 内部时钟(测试可注入) -----------------------------------------

        /// <summary>录制 / 超时所用单调毫秒时钟。默认走进程级 <see cref="Stopwatch"/>。</summary>
        internal Func<long> Clock { get; set; } = () => DefaultClock.ElapsedMilliseconds;

        private static readonly Stopwatch DefaultClock = Stopwatch.StartNew();

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");
            }

            var hotkeys = Ctx?.Hotkeys;
            if (hotkeys == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorReflectionMissing, "HotkeyProfile 未注入");
            }

            switch (req.Op)
            {
                case OpList:           return HandleList(hotkeys);
                case OpStartRecording: return HandleStartRecording(hotkeys, req);
                case OpConfirmRebind:  return HandleConfirmRebind(hotkeys, req);
                case OpCancelRebind:   return HandleCancelRebind(hotkeys, req);
                case OpReset:          return HandleReset(hotkeys, req);
                case OpListSchemes:    return HandleListSchemes(hotkeys);
                case OpSwitchScheme:   return HandleSwitchScheme(hotkeys, req);
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ---- op: list -----------------------------------------------------

        private static CheatResponse HandleList(HotkeyProfile hotkeys)
        {
            var actions = new List<object>();
            // HotkeyProfile.Actions 返回字典快照(已在内部加锁),这里直接遍历即可。
            foreach (var kv in hotkeys.Actions)
            {
                var a = kv.Value;
                if (a == null) continue;
                bool isDefault =
                    string.Equals(a.CurrentKey ?? string.Empty, a.DefaultKey ?? string.Empty,
                        StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.CurrentModifiers ?? "None", a.Modifiers ?? "None",
                        StringComparison.Ordinal);

                actions.Add(new Dictionary<string, object>(5)
                {
                    { "id",          a.Id },
                    { "displayName", a.DisplayName ?? string.Empty },
                    { "key",         a.CurrentKey ?? string.Empty },
                    { "modifiers",   a.CurrentModifiers ?? "None" },
                    { "isDefault",   isDefault },
                });
            }
            return CheatResponse.Ok(new Dictionary<string, object>(1)
            {
                { "actions", actions },
            });
        }

        // ---- op: start-recording ------------------------------------------

        /// <summary>
        /// 录制语义:前端在 JS 里捕获组合按键后整体回传(args.key + args.modifiers)。
        /// 后端 BeginRecording 后立刻 FeedKeyDuringRecording,无冲突即就地 Rebind,
        /// 有冲突由 <see cref="HotkeyProfile"/> 自身推 <c>hotkey-conflict</c> 事件,
        /// 本响应仅返回当前状态码让 UI 知道是否还要等弹窗。
        /// args.key 为空 / 缺失时退化为"仅 BeginRecording 5 秒",由前端继续抓键再回调。
        /// </summary>
        private CheatResponse HandleStartRecording(HotkeyProfile hotkeys, CheatRequest req)
        {
            string id = GetString(req.Args, "id");
            if (string.IsNullOrEmpty(id))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 args.id");
            }
            if (hotkeys.GetAction(id) == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "未注册的动作 id=" + id);
            }

            long nowMs = Clock();
            if (!hotkeys.BeginRecording(id, nowMs, RecordingTimeoutMs))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "BeginRecording 失败 id=" + id);
            }

            string key = GetString(req.Args, "key");
            string mods = GetString(req.Args, "modifiers");

            // 仅开启录制窗口,无后续按键 → 让前端 5 秒内自己再调一次。
            if (string.IsNullOrEmpty(key))
            {
                return CheatResponse.Ok(new Dictionary<string, object>(2)
                {
                    { "status", "recording" },
                    { "timeoutMs", RecordingTimeoutMs },
                });
            }

            // 直接喂入按键,FeedKeyDuringRecording 自己处理冲突 / 超时 / 绑定。
            var feed = hotkeys.FeedKeyDuringRecording(key, mods, nowMs);
            switch (feed)
            {
                case HotkeyRecordingFeedResult.Bound:
                    return CheatResponse.Ok(new Dictionary<string, object>(3)
                    {
                        { "status", "bound" },
                        { "key", key },
                        { "modifiers", mods ?? "None" },
                    });

                case HotkeyRecordingFeedResult.ConflictPending:
                    // 后端已推 hotkey-conflict 事件,前端会弹原生 confirm 由用户决定。
                    return CheatResponse.Ok(new Dictionary<string, object>(3)
                    {
                        { "status", "conflict" },
                        { "key", key },
                        { "modifiers", mods ?? "None" },
                    });

                case HotkeyRecordingFeedResult.TimedOut:
                    return CheatResponse.Ok(new Dictionary<string, object>(1)
                    {
                        { "status", "timeout" },
                    });

                case HotkeyRecordingFeedResult.Ignored:
                default:
                    return CheatResponse.Ok(new Dictionary<string, object>(1)
                    {
                        { "status", "ignored" },
                    });
            }
        }

        // ---- op: confirm-rebind -------------------------------------------

        private CheatResponse HandleConfirmRebind(HotkeyProfile hotkeys, CheatRequest req)
        {
            string id = GetString(req.Args, "id");
            if (string.IsNullOrEmpty(id))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 args.id");
            }

            string key = GetString(req.Args, "key");
            string mods = GetString(req.Args, "modifiers");
            if (string.IsNullOrEmpty(key))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "缺少 args.key (从 hotkey-conflict 事件回传)");
            }

            // R22.2 防呆:replace 字段要求显式 true,避免 UI 误调把绑定改了。
            // 兼容性:前端旧版本可能不传,放宽为"未传 = 视为 true"。
            object replaceObj = req.Args != null && req.Args.TryGetValue("replace", out var v) ? v : null;
            if (replaceObj is bool replaceFlag && !replaceFlag)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "replace=false,改用 cancel-rebind");
            }

            if (!hotkeys.ConfirmRebind(id, key, mods))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "动作 id=" + id + " 不存在");
            }

            // 改了热键后立即 MarkDirty,让 ConfigStore 在 500ms debounce 内落盘(R23.2)。
            // ConfigStore 自身在 Module Snapshot 路径上读取 HotkeyProfile.Actions,
            // 这里只需触发一次脏标记。
            try { Ctx?.Config?.MarkDirty(); } catch (Exception ex) { Ctx?.Log?.Exception("hotkey.MarkDirty", ex); }

            return CheatResponse.Ok(new Dictionary<string, object>(3)
            {
                { "id", id },
                { "key", key },
                { "modifiers", mods ?? "None" },
            });
        }

        // ---- op: cancel-rebind --------------------------------------------

        private CheatResponse HandleCancelRebind(HotkeyProfile hotkeys, CheatRequest req)
        {
            // id 仅作日志参考,CancelRecording 不区分 actionId(只取消"当前会话")。
            hotkeys.CancelRecording();
            return CheatResponse.Ok(new Dictionary<string, object>(1)
            {
                { "status", "cancelled" },
            });
        }

        // ---- op: reset ----------------------------------------------------

        private CheatResponse HandleReset(HotkeyProfile hotkeys, CheatRequest req)
        {
            string id = GetString(req.Args, "id");
            if (string.IsNullOrEmpty(id))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 args.id");
            }
            var act = hotkeys.GetAction(id);
            if (act == null)
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "动作 id=" + id + " 不存在");
            }

            // Rebind 把 Current* 写回 Default*,与 HotkeyAction 构造时的初值一致。
            // 命中冲突的判断由 Rebind 不参与;同 default 键之间的冲突属于历史遗留,
            // 由用户自行调整(常见做法是先把对方改掉再重置自己)。
            if (!hotkeys.Rebind(id, act.DefaultKey, act.Modifiers))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "Rebind 失败 id=" + id);
            }

            try { Ctx?.Config?.MarkDirty(); } catch (Exception ex) { Ctx?.Log?.Exception("hotkey.MarkDirty", ex); }

            return CheatResponse.Ok(new Dictionary<string, object>(3)
            {
                { "id", id },
                { "key", act.DefaultKey ?? string.Empty },
                { "modifiers", act.Modifiers ?? "None" },
            });
        }

        // ---- op: list-schemes ---------------------------------------------

        private static CheatResponse HandleListSchemes(HotkeyProfile hotkeys)
        {
            var schemes = new List<object>(hotkeys.DefinedSchemes);
            return CheatResponse.Ok(new Dictionary<string, object>(2)
            {
                { "schemes", schemes },
                { "active",  hotkeys.ActiveScheme ?? HotkeyProfile.SchemeDefault },
            });
        }

        // ---- op: switch-scheme --------------------------------------------

        private CheatResponse HandleSwitchScheme(HotkeyProfile hotkeys, CheatRequest req)
        {
            string name = GetString(req.Args, "name");
            if (string.IsNullOrEmpty(name))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 args.name");
            }
            // SwitchScheme 内部已经做了 MarkDirty 与 ActiveScheme 写回,这里不再重复。
            if (!hotkeys.SwitchScheme(name, Ctx?.Config))
            {
                return CheatResponse.Error(
                    CheatIpcServer.ErrorBadRequest, "未注册的方案 name=" + name);
            }
            return CheatResponse.Ok(new Dictionary<string, object>(1)
            {
                { "active", hotkeys.ActiveScheme ?? HotkeyProfile.SchemeDefault },
            });
        }

        // ---- helpers ------------------------------------------------------

        /// <summary>从 args 中读 string,缺失或类型不符返回空串。</summary>
        private static string GetString(IDictionary<string, object> args, string key)
        {
            if (args == null) return string.Empty;
            if (!args.TryGetValue(key, out var v) || v == null) return string.Empty;
            return v as string ?? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }
}
