using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.GameBridge;
using JinguCheat.Overlay.Cheat.Ipc;

namespace JinguCheat.Overlay.Cheat.Modules
{
    /// <summary>
    /// 经济模块 <c>economy</c>。详见 design.md §M12 与 requirements.md R12.3 / R12.4 / R12.5 / R12.7。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>op 清单</b>(任务 10.12):
    /// <list type="bullet">
    /// <item><description><c>set-currency</c>(R12.3 / R12.4):args { currencyItemId, amount }
    ///     直接写 <c>SaveData.m_itemDic[currencyItemId] = amount</c>。<c>currencyItemId</c> 必须在
    ///     ConfigStore 当前 profile 的 <see cref="ProfileConfig.CurrencyIds"/> 白名单中(最多 5 个),
    ///     白名单外的 id 返回 BAD_REQUEST。<c>amount</c> 钳制到 [0, 9999999]。</description></item>
    /// <item><description><c>add-npc-money</c>(R12.5):args { delta } 给 m_npcDic 中所有 NPC 的
    ///     <c>NpcInfo.m_money</c> 加 <c>delta</c>(可正可负),最终值钳制到 [0, 9999999]。</description></item>
    /// <item><description><c>claim-all-post</c>(R12.7):把 SaveData 上邮件列表
    ///     (候选字段 <see cref="PostBoxFieldCandidates"/> = <c>m_postBoxList</c> / <c>m_mailList</c>)
    ///     的每个邮件项 <c>m_received</c> bool 置 true,标记为"已领"。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>SaveData 未就绪</b>:写入 op 在 <see cref="SaveManagerWrapper.IsReady"/> 不通过时
    /// 返回 SESSION_FORBIDDEN。
    /// </para>
    /// <para>
    /// <b>战斗中只读</b>:<see cref="ReadOnlyIn"/> 包含 Combat,UI 把按钮置灰;
    /// 写入 op 由 IPC / UI 层根据 SessionState 拒绝。
    /// </para>
    /// <para>
    /// <b>字段缺失按 R18.8 处理</b>:claim-all-post 在两个候选字段全部缺失时 toast 警告
    /// "该游戏版本不支持邮件领取",并返回 REFLECTION_MISSING。
    /// </para>
    /// <para>
    /// <b>Snapshot/Restore</b>:模块没有自己的 schema(CurrencyIds 在 ProfileConfig 顶层),
    /// 走基类默认实现(返回 null / no-op)。
    /// </para>
    /// </remarks>
    public sealed class EconomyModule : CheatModuleBase
    {
        // ---- 常量 ---------------------------------------------------------

        /// <summary>稳定 Id,用于 IPC <c>req.module</c> 字段与配置 key。</summary>
        public const string ModuleId = "economy";

        /// <summary>set-currency 的 amount 钳制下限(R12.3)。</summary>
        public const int CurrencyMin = 0;

        /// <summary>set-currency 的 amount 钳制上限(与 NpcModule.MoneyMax 一致 = 9999999)。</summary>
        public const int CurrencyMax = 9999999;

        /// <summary>add-npc-money / NpcInfo.m_money 钳制下限。</summary>
        public const int MoneyMin = 0;

        /// <summary>add-npc-money / NpcInfo.m_money 钳制上限(R12.5)。</summary>
        public const int MoneyMax = 9999999;

        /// <summary>SaveData 上邮件列表字段候选(R12.7)。</summary>
        public static readonly string[] PostBoxFieldCandidates = new[]
        {
            "m_postBoxList",
            "m_mailList",
        };

        /// <summary>邮件项上"已领取"bool 字段候选。</summary>
        public static readonly string[] PostReceivedFieldCandidates = new[]
        {
            "m_received",
            "m_isReceived",
            "m_claimed",
        };

        // ---- ICheatModule 元数据 -------------------------------------------

        /// <inheritdoc />
        public override string Id => ModuleId;

        /// <inheritdoc />
        public override string DisplayName => "经济";

        /// <summary>
        /// AvailableIn = Field。Boot/Menu/Combat/Minigame 不在可写集。
        /// 与 design.md §5 22-module 表 economy 行一致。
        /// </summary>
        public override SessionMask AvailableIn => SessionMask.Field;

        /// <inheritdoc />
        public override SessionMask ReadOnlyIn => SessionMask.Combat;

        /// <inheritdoc />
        public override int TickIntervalMs => 0;

        /// <inheritdoc />
        public override IReadOnlyList<string> RequiredSymbols { get; } = new[]
        {
            "SaveData.m_itemDic",
            "SaveData.m_npcDic",
            "NpcInfo.m_money",
        };

        // ---- IPC 入口 -----------------------------------------------------

        /// <inheritdoc />
        public override CheatResponse Handle(CheatRequest req)
        {
            if (req == null) return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "req == null");

            switch (req.Op)
            {
                case "set-currency":   return HandleSetCurrency(req);
                case "add-npc-money":  return HandleAddNpcMoney(req);
                case "claim-all-post": return HandleClaimAllPost();
                default:
                    return CheatResponse.Error(
                        CheatIpcServer.ErrorOpNotFound,
                        "module=" + ModuleId + " op=" + req.Op);
            }
        }

        // ============================================================
        // op: set-currency (R12.3 / R12.4)
        // ============================================================

        private CheatResponse HandleSetCurrency(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("currencyItemId"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 currencyItemId");
            }
            if (!req.Args.ContainsKey("amount"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 amount");
            }
            int currencyItemId = req.GetInt("currencyItemId");
            int amount = ClampCurrency(req.GetInt("amount"));

            // 白名单校验:R12.4 规定货币 id 必须在 ConfigStore 当前 profile 的 CurrencyIds 中,
            // 最多 5 个。白名单外的 id 返回 BAD_REQUEST。
            var currencyIds = GetCurrencyIds();
            if (currencyIds == null || currencyIds.Count == 0)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "ConfigStore 中未配置 CurrencyIds 白名单");
            }
            if (!currencyIds.Contains(currencyItemId))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest,
                    "currencyItemId=" + currencyItemId + " 不在白名单中");
            }

            var itemDic = save.ItemDic;
            if (itemDic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_itemDic 不可用");
            }

            // 直写字典:value 类型大概率是 int,按字典 value 类型适配回写。
            object boxed = AdaptValueForDic(itemDic, currencyItemId, amount);
            try { itemDic[currencyItemId] = boxed; }
            catch (Exception ex) { return CheatResponse.FromException(ex); }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "currencyItemId", (long)currencyItemId },
                { "amount",         (long)amount },
            });
        }

        // ============================================================
        // op: add-npc-money (R12.5)
        // ============================================================

        private CheatResponse HandleAddNpcMoney(CheatRequest req)
        {
            var save = Ctx?.Save;
            if (save == null || !save.IsReady)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorSessionForbidden, "SaveData 未就绪");
            }
            if (req.Args == null || !req.Args.ContainsKey("delta"))
            {
                return CheatResponse.Error(CheatIpcServer.ErrorBadRequest, "缺少 delta");
            }
            int delta = req.GetInt("delta");

            var dic = save.NpcDic;
            if (dic == null)
            {
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing, "m_npcDic 不可用");
            }

            // 物化 (id, npcInfo) 元组,避免遍历期间字典被改动。
            var entries = new List<KeyValuePair<int, object>>(dic.Count);
            foreach (DictionaryEntry e in dic)
            {
                if (e.Key is int id && e.Value != null)
                {
                    entries.Add(new KeyValuePair<int, object>(id, e.Value));
                }
            }

            int updated = 0;
            int failed = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                int id = entries[i].Key;
                object npcInfo = entries[i].Value;
                int cur;
                try { cur = Ctx.Bridge.ReadField<int>(npcInfo, "m_money"); }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".add-npc-money read id=" + id, ex);
                    continue;
                }

                // 用 long 中间值防止 int 溢出(delta 可能是 int.MinValue / int.MaxValue),
                // 再钳到 [0, 9999999] 写回。
                long target = (long)cur + delta;
                if (target < MoneyMin) target = MoneyMin;
                else if (target > MoneyMax) target = MoneyMax;

                try
                {
                    Ctx.Bridge.WriteFieldSync(npcInfo, "m_money", (int)target);
                    updated++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".add-npc-money write id=" + id, ex);
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "delta",   (long)delta },
                { "updated", (long)updated },
                { "failed",  (long)failed },
            });
        }

        // ============================================================
        // op: claim-all-post (R12.7)
        // ============================================================

        private CheatResponse HandleClaimAllPost()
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

            // 解析候选邮件列表字段 → 取第一个非 null 的。
            string fieldName = null;
            IEnumerable list = null;
            for (int i = 0; i < PostBoxFieldCandidates.Length; i++)
            {
                string name = PostBoxFieldCandidates[i];
                IEnumerable raw;
                try { raw = Ctx.Bridge.ReadField<IEnumerable>(sd, name); }
                catch (Exception ex)
                {
                    Ctx?.Log?.Exception(ModuleId + ".claim-all-post read " + name, ex);
                    continue;
                }
                if (raw != null)
                {
                    fieldName = name;
                    list = raw;
                    break;
                }
            }
            if (list == null)
            {
                Ctx?.Events?.PushToast(
                    "该游戏版本不支持邮件领取",
                    ToastLevel.Warning);
                Ctx?.Log?.Warning(ModuleId + ".claim-all-post: " +
                    string.Join("/", PostBoxFieldCandidates) + " 字段全部缺失");
                return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                    "SaveData 上未找到邮件列表字段");
            }

            // 物化邮件实例引用,避免遍历期间集合被改动。邮件项类型未知,
            // 元素不为 null 才入列。
            var items = new List<object>();
            foreach (var item in list)
            {
                if (item != null) items.Add(item);
            }

            int claimed = 0;
            int alreadyReceived = 0;
            int failed = 0;
            FieldInfo receivedField = null;
            for (int i = 0; i < items.Count; i++)
            {
                object mail = items[i];
                // 邮件项的 received 字段名可能因版本漂移;全列表共享同一类型,
                // 第一项命中后缓存 FieldInfo 复用。
                if (receivedField == null)
                {
                    receivedField = ResolveReceivedField(mail);
                    if (receivedField == null)
                    {
                        Ctx?.Events?.PushToast(
                            "该游戏版本不支持邮件领取",
                            ToastLevel.Warning);
                        return CheatResponse.Error(CheatIpcServer.ErrorReflectionMissing,
                            "邮件项上未找到 m_received / m_isReceived 字段");
                    }
                }
                bool wasReceived;
                try
                {
                    object cur = receivedField.GetValue(mail);
                    wasReceived = cur is bool b && b;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".claim-all-post read m_received #" + i, ex);
                    continue;
                }
                if (wasReceived)
                {
                    alreadyReceived++;
                    continue;
                }
                try
                {
                    receivedField.SetValue(mail, true);
                    claimed++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Ctx?.Log?.Exception(ModuleId + ".claim-all-post write m_received #" + i, ex);
                }
            }

            return CheatResponse.Ok(new Dictionary<string, object>
            {
                { "field",           fieldName },
                { "claimed",         (long)claimed },
                { "alreadyReceived", (long)alreadyReceived },
                { "failed",          (long)failed },
                { "total",           (long)items.Count },
            });
        }

        // ============================================================
        // 私有辅助
        // ============================================================

        /// <summary>取当前激活 profile 的 CurrencyIds 白名单(R12.4)。最多 5 个,空集合视为未配置。</summary>
        private List<int> GetCurrencyIds()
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
            return profile.CurrencyIds ?? new List<int>();
        }

        /// <summary>钳制 amount 到 [0, 9999999](R12.3)。</summary>
        private static int ClampCurrency(int value)
        {
            if (value < CurrencyMin) return CurrencyMin;
            if (value > CurrencyMax) return CurrencyMax;
            return value;
        }

        /// <summary>
        /// 在邮件项上按候选名解析第一个 bool 类型的字段。
        /// 全部缺失返回 null。
        /// </summary>
        private static FieldInfo ResolveReceivedField(object mail)
        {
            if (mail == null) return null;
            const BindingFlags flags =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            var t = mail.GetType();
            for (int i = 0; i < PostReceivedFieldCandidates.Length; i++)
            {
                string name = PostReceivedFieldCandidates[i];
                FieldInfo fi;
                try { fi = t.GetField(name, flags); }
                catch { continue; }
                if (fi != null && fi.FieldType == typeof(bool)) return fi;
            }
            return null;
        }

        /// <summary>
        /// 把 int 值适配回 m_itemDic 当前字典 value 的元素类型,优先沿用现有 entry 的类型;
        /// 字典为空时按 int 装箱,游戏侧通常会接受 int / long 同语义。
        /// </summary>
        private static object AdaptValueForDic(IDictionary dic, int key, int value)
        {
            if (dic == null) return value;
            try
            {
                if (dic.Contains(key))
                {
                    var existing = dic[key];
                    if (existing != null)
                    {
                        return ConvertToOriginalType(existing.GetType(), value) ?? value;
                    }
                }
                // 字典空 / 无该 key,扫第一项推断 value 类型。
                foreach (DictionaryEntry e in dic)
                {
                    if (e.Value != null)
                    {
                        return ConvertToOriginalType(e.Value.GetType(), value) ?? value;
                    }
                }
            }
            catch
            {
                // 任意反射 / 枚举失败都退回 int 装箱,让游戏侧字典报错时由调用方 catch。
            }
            return value;
        }

        /// <summary>把 int 适配回字典 value 的原类型。</summary>
        private static object ConvertToOriginalType(Type targetType, int rawValue)
        {
            if (targetType == null) return null;
            if (targetType == typeof(int)) return rawValue;
            if (targetType == typeof(long)) return (long)rawValue;
            if (targetType == typeof(short)) return (short)rawValue;
            if (targetType == typeof(byte)) return (byte)rawValue;
            if (targetType == typeof(uint)) return (uint)rawValue;
            if (targetType == typeof(ulong)) return (ulong)rawValue;
            if (targetType == typeof(ushort)) return (ushort)rawValue;
            if (targetType == typeof(sbyte)) return (sbyte)rawValue;
            if (targetType == typeof(float)) return (float)rawValue;
            if (targetType == typeof(double)) return (double)rawValue;
            try { return Convert.ChangeType(rawValue, targetType); }
            catch { return null; }
        }
    }
}
