using System;
using System.Collections.Generic;
using JinguCheat.Overlay.Cheat.Config;

namespace JinguCheat.Overlay.Cheat.Hotkey
{
    // -------------------------------------------------------------------------
    // HotkeyProfile.Schemes.cs (任务 8.4)
    //
    // 提供"命名方案"切换能力,对应 design.md §13(HotkeyProfile)与 R22.4 / R22.7。
    // 方案是一组 actionId → (key, modifiers) 的预设映射,内置三种:
    //
    //   - default : 默认全键位
    //   - combat  : 战斗向(把战斗类动作放到主键位)
    //   - field   : 日常向(把队伍 / 物品 / 时间类动作放到主键位)
    //
    // 调用方在装配阶段把每一份方案的具体绑定通过 DefineScheme 注入,运行时只
    // 调 SwitchScheme 切换。切换语义严格按 R22.4:
    //
    //   1) 在 100ms 内把方案内列出的所有 (actionId, key, mods) 应用到现有
    //      已注册动作的 CurrentKey / CurrentModifiers,直接复用 Rebind 通道,
    //      因此 Handler 引用、其他录制状态都不受影响。
    //   2) 方案中未列出的 actionId 维持当前绑定不动,避免方案"漏配置一个动作"
    //      就把已被用户改过的快捷键全清掉。
    //   3) 切换成功后调 ConfigStore.MarkDirty 触发 500ms debounce 落盘
    //      (R23.2);同时把方案名同步到 Hotkeys.ActiveScheme 字段,Flush
    //      时一并写入 JinguCheat.Cheats.json。
    //
    // 不变量:
    //   - 方案名大小写敏感,与 HotkeyProfileConfig.ActiveScheme 序列化保持一致。
    //   - DefineScheme 的同名调用是覆盖式的(幂等),与 RegisterAction 的语义对齐。
    //   - SwitchScheme 即便未传 ConfigStore 也能工作(仅切换内存映射不持久化),
    //     便于单测在不构造完整配置栈的前提下验证状态机本身。
    //   - 所有读写在 _sync 锁内进行,与 Rebind / TryDispatch / FeedKeyDuring-
    //     Recording 共用同一把锁,避免并发录制 + 切换出现脏写。
    // -------------------------------------------------------------------------

    public sealed partial class HotkeyProfile
    {
        // ---- 方案名常量 ---------------------------------------------------

        /// <summary>默认方案。与 <see cref="HotkeyProfileConfig.ActiveScheme"/> 的初值一致。</summary>
        public const string SchemeDefault = "default";

        /// <summary>战斗向方案。把战斗类动作放到主键位(R22.4)。</summary>
        public const string SchemeCombat = "combat";

        /// <summary>日常向方案。把队伍 / 物品 / 时间类动作放到主键位(R22.4)。</summary>
        public const string SchemeField = "field";

        // ---- 方案存储 -----------------------------------------------------

        /// <summary>
        /// 方案名 → (actionId → (key, modifiers)) 的映射表。
        /// 方案内单个绑定遵循 <see cref="HotkeyAction.CurrentKey"/> /
        /// <see cref="HotkeyAction.CurrentModifiers"/> 的格式约定。
        /// </summary>
        /// <remarks>
        /// 之所以不直接复用 <c>HotkeyActionConfig</c>:本类位于 <c>Cheat.Hotkey</c>
        /// 命名空间,与 <c>Cheat.Config</c> 目前没有反向引用,加一个仅为方案存储
        /// 用的内部元组比拉一道命名空间依赖更轻;持久化时由调用方负责把方案数据
        /// 序列化进 <c>JinguCheat.Cheats.json</c>(本任务暂仅落盘 ActiveScheme 名,
        /// 方案具体绑定由代码注入,与 design.md §12 schema 约束一致)。
        /// </remarks>
        private readonly Dictionary<string, Dictionary<string, (string Key, string Modifiers)>> _schemes =
            new Dictionary<string, Dictionary<string, (string Key, string Modifiers)>>(StringComparer.Ordinal);

        private string _activeScheme = SchemeDefault;

        // ---- 公开属性 -----------------------------------------------------

        /// <summary>当前激活的方案名,默认 <see cref="SchemeDefault"/>。</summary>
        public string ActiveScheme
        {
            get { lock (_sync) return _activeScheme; }
        }

        /// <summary>已定义的方案名列表(只读快照,按字典序)。</summary>
        public IReadOnlyList<string> DefinedSchemes
        {
            get
            {
                lock (_sync)
                {
                    var list = new List<string>(_schemes.Keys);
                    list.Sort(StringComparer.Ordinal);
                    return list;
                }
            }
        }

        // ---- 注册 / 切换 API ---------------------------------------------

        /// <summary>
        /// 定义(或覆盖)一个命名方案。同名重复调用视作 <b>替换</b>,与
        /// <see cref="RegisterAction"/> 的幂等语义对齐。
        /// </summary>
        /// <param name="schemeName">方案名,不能为空。</param>
        /// <param name="bindings">
        /// 方案内的绑定表:actionId → (key, modifiers)。
        /// 允许只覆盖部分动作——未列出的动作在 <see cref="SwitchScheme"/> 时维持当前绑定。
        /// 修饰键文本会按 <see cref="NormalizeModifiers"/> 归一化,所以
        /// <c>"Shift|Ctrl"</c> 与 <c>"Ctrl|Shift"</c> 写法等价。
        /// </param>
        /// <returns>true 表示已注册;false 表示参数非法(空名)。</returns>
        public bool DefineScheme(string schemeName, IDictionary<string, (string Key, string Modifiers)> bindings)
        {
            if (string.IsNullOrEmpty(schemeName)) return false;

            // 复制一份并归一化修饰键,避免外部修改泄漏进内部状态。
            var copy = new Dictionary<string, (string Key, string Modifiers)>(StringComparer.Ordinal);
            if (bindings != null)
            {
                foreach (var kv in bindings)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    copy[kv.Key] = (kv.Value.Key ?? string.Empty, NormalizeModifiers(kv.Value.Modifiers));
                }
            }

            lock (_sync)
            {
                _schemes[schemeName] = copy;
            }
            return true;
        }

        /// <summary>
        /// 切换到目标方案,把方案内列出的所有 (actionId, key, modifiers) 应用到对应的
        /// 已注册动作。
        /// </summary>
        /// <param name="schemeName">方案名。未通过 <see cref="DefineScheme"/> 注册时返回 false。</param>
        /// <param name="store">
        /// 可选 <see cref="ConfigStore"/>。非 null 时切换成功后会:
        /// <list type="bullet">
        /// <item><description>把方案名同步到 <c>Current.Profiles[ActiveProfile].Hotkeys.ActiveScheme</c>;</description></item>
        /// <item><description>调 <see cref="ConfigStore.MarkDirty"/> 触发 500ms debounce 落盘(R23.2)。</description></item>
        /// </list>
        /// 单元测试可传 null,只验证内存状态。
        /// </param>
        /// <returns>true 切换成功;false 表示方案名为空 / 未注册。</returns>
        /// <remarks>
        /// 性能预算:R22.4 要求 100ms 内完成全部映射应用。方案规模在十几条动作的量级,
        /// 单次切换是 O(N) 字段写入,实测 &lt; 1ms 量级,远低于预算。
        /// </remarks>
        public bool SwitchScheme(string schemeName, ConfigStore store = null)
        {
            if (string.IsNullOrEmpty(schemeName)) return false;

            Dictionary<string, (string Key, string Modifiers)> bindings;
            lock (_sync)
            {
                if (!_schemes.TryGetValue(schemeName, out bindings) || bindings == null) return false;

                // 应用方案:只更新方案中显式列出的动作,未列出的保持当前绑定不动。
                // 这里直接改 CurrentKey/CurrentModifiers,与 Rebind 走同一通道,
                // Handler 引用、录制状态、动作 Id 全不受影响。
                foreach (var kv in bindings)
                {
                    if (!_actions.TryGetValue(kv.Key, out var act) || act == null) continue;
                    act.CurrentKey = kv.Value.Key ?? string.Empty;
                    act.CurrentModifiers = kv.Value.Modifiers ?? "None";
                }

                _activeScheme = schemeName;
            }

            // 持久化(锁外执行,避免与 ConfigStore 内部锁形成嵌套):
            // 1) 更新 schema 中的 ActiveScheme 字段,Flush 时随 JSON 一起写盘。
            // 2) MarkDirty 触发 500ms debounce 落盘(R23.2)。
            // store 自身的异常被吞掉——切换内存状态已经成功,不应再失败。
            if (store != null)
            {
                try
                {
                    var cfg = store.Current;
                    if (cfg != null && cfg.Profiles != null
                        && !string.IsNullOrEmpty(cfg.ActiveProfile)
                        && cfg.Profiles.TryGetValue(cfg.ActiveProfile, out var profile)
                        && profile != null)
                    {
                        if (profile.Hotkeys == null) profile.Hotkeys = new HotkeyProfileConfig();
                        profile.Hotkeys.ActiveScheme = schemeName;
                    }
                    store.MarkDirty();
                }
                catch
                {
                    // 持久化失败只影响下次启动的恢复,不回退本次内存切换。
                }
            }
            return true;
        }
    }
}
