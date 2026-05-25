using System;
using System.Collections;
using System.Reflection;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// SaveManager / SaveData / GlobalData 强类型代理。详见 design.md §7 SaveManagerWrapper。
    /// </summary>
    /// <remarks>
    /// 设计要点：
    /// <list type="bullet">
    /// <item><description><b>类型按名延迟解析</b>：构造期不强依赖 <c>SaveManager</c> 类型存在，
    ///     首次访问时通过 <see cref="ReflectionCache.ResolveType"/> 解析；解析失败的结果会被缓存，
    ///     永久短路返回 null，避免 Boot 阶段的高频反射开销。</description></item>
    /// <item><description><b>读路径同步、写路径分级</b>：getter 走 <see cref="GameBridge.ReadField{T}"/>
    ///     可在任意线程调用；setter 默认走 <see cref="GameBridge.WriteFieldSync"/>
    ///     —— 设计上 SaveManagerWrapper 的高频写入都在 <c>Cheat_Module.Tick</c> 主线程栈，
    ///     同步写比 Schedule 多绕一跳省下不少派发开销。需要从 IPC 回调线程写入的模块可直接调
    ///     <c>bridge.WriteField</c>。</description></item>
    /// <item><description><b>方法走异步派发</b>：<see cref="ChangeItem"/> 等业务方法包装
    ///     <see cref="GameBridge.Invoke"/>，把 SetValue + 反射调用都切到主线程，且自动走
    ///     "队列长度保护" 通道（R24.8）。</description></item>
    /// <item><description><b>Enum 字符串接收</b>：<see cref="RecoverPercent"/> /
    ///     <see cref="AddEffectValue"/> 等接受 <c>"Hp"</c> / <c>"Crt"</c> 字符串，
    ///     由本类内部经 <see cref="GameBridge.EnumValue"/> 装箱为对应游戏 enum，
    ///     缓存命中后零开销，避免每个调用方都自己写 Enum.Parse。</description></item>
    /// <item><description><b>SaveData == null 全静默</b>：所有 getter 返回 <c>default(T)</c>、
    ///     setter / 方法直接 return，符合 R2.9 / R3.8 等 "存档不可用时不抛异常" 约束。</description></item>
    /// </list>
    /// 测试友好性：单元测试通过 internal 构造重载注入 fake 类型名（<c>FakeSaveManager</c> 等），
    /// 无需游戏 <c>Assembly-CSharp.dll</c> 即可在 xUnit 进程内验证读/写/Invoke 全链路。
    /// </remarks>
    public sealed partial class SaveManagerWrapper
    {
        // ---- 默认游戏 / 类型名（可在 internal 构造里覆盖供测试） -------------

        /// <summary><c>SaveManager</c> 单例类型全名。</summary>
        public const string DefaultSaveManagerTypeName = "SaveManager";
        /// <summary><c>RecoverPercent(RecoverType, int)</c> 的第一个 enum 形参类型。</summary>
        public const string DefaultRecoverTypeTypeName = "RecoverType";
        /// <summary><c>AddEffectValue(EffectId, float, bool)</c> 的第一个 enum 形参类型。游戏内位于 <c>DBLoad</c> 命名空间。</summary>
        public const string DefaultEffectIdTypeName = "DBLoad.EffectId";
        /// <summary><c>SaveManager.GetSaves(SaveEnum)</c> 的 enum 形参类型。</summary>
        public const string DefaultSaveEnumTypeName = "SaveEnum";

        // ---- 依赖 -----------------------------------------------------------
        private readonly GameBridge _b;
        private readonly Bootstrap.TaggedLogger _log;

        // 类型名（运行期解析的目标）
        private readonly string _saveManagerTypeName;
        private readonly string _recoverTypeName;
        private readonly string _effectIdTypeName;
        private readonly string _saveEnumTypeName;

        // 解析后的 SaveManager 类型缓存：null + resolved=true 表示"已确认缺失"
        private Type _saveManagerType;
        private bool _saveManagerTypeResolved;
        private readonly object _typeSync = new object();

        // ---- 构造 -----------------------------------------------------------

        /// <summary>
        /// 生产构造：使用游戏内默认类型名（<c>SaveManager</c> / <c>RecoverType</c> / <c>DBLoad.EffectId</c> / <c>SaveEnum</c>）。
        /// </summary>
        public SaveManagerWrapper(GameBridge bridge, Bootstrap.TaggedLogger log = null)
            : this(bridge,
                  DefaultSaveManagerTypeName,
                  DefaultRecoverTypeTypeName,
                  DefaultEffectIdTypeName,
                  DefaultSaveEnumTypeName,
                  log)
        {
        }

        /// <summary>
        /// 测试 / 主控装配用构造：注入自定义类型名。允许在没有 <c>Assembly-CSharp.dll</c>
        /// 的 xUnit 环境中把 fake 单例类型挂进来跑通整套读 / 写 / Invoke 链路。
        /// </summary>
        internal SaveManagerWrapper(
            GameBridge bridge,
            string saveManagerTypeName,
            string recoverTypeName,
            string effectIdTypeName,
            string saveEnumTypeName,
            Bootstrap.TaggedLogger log = null)
        {
            _b = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _saveManagerTypeName = string.IsNullOrEmpty(saveManagerTypeName) ? DefaultSaveManagerTypeName : saveManagerTypeName;
            _recoverTypeName = string.IsNullOrEmpty(recoverTypeName) ? DefaultRecoverTypeTypeName : recoverTypeName;
            _effectIdTypeName = string.IsNullOrEmpty(effectIdTypeName) ? DefaultEffectIdTypeName : effectIdTypeName;
            _saveEnumTypeName = string.IsNullOrEmpty(saveEnumTypeName) ? DefaultSaveEnumTypeName : saveEnumTypeName;
            _log = log;
        }

        // ============================================================
        // 单例与顶层对象（全部容忍 null）
        // ============================================================

        /// <summary>SaveManager 单例对象，未就绪时返回 null。</summary>
        public object SaveManagerObj
        {
            get
            {
                var t = ResolveSaveManagerType();
                return t == null ? null : _b.Singletons.GetInstance(t);
            }
        }

        /// <summary>SaveManager.m_saveData 引用，未就绪时返回 null。</summary>
        public object SaveDataObj
        {
            get
            {
                var sm = SaveManagerObj;
                return sm == null ? null : _b.ReadField<object>(sm, "m_saveData");
            }
        }

        /// <summary>SaveManager.m_globalData 引用，未就绪时返回 null。</summary>
        public object GlobalDataObj
        {
            get
            {
                var sm = SaveManagerObj;
                return sm == null ? null : _b.ReadField<object>(sm, "m_globalData");
            }
        }

        /// <summary>
        /// 单例 + SaveData 都已就绪。Cheat_Module 在 Tick 早期判定，未就绪时直接 return 跳过本次。
        /// </summary>
        public bool IsReady
        {
            get
            {
                var sm = SaveManagerObj;
                if (sm == null) return false;
                return _b.ReadField<object>(sm, "m_saveData") != null;
            }
        }

        // ============================================================
        // 高频值类型属性
        // —— getter 同步走 ReadField；setter 默认 WriteFieldSync（主线程栈）
        // ============================================================

        /// <summary>玩家 HP，对应 <c>SaveData.m_hp</c>。</summary>
        public float Hp { get => Read<float>("m_hp"); set => Write("m_hp", value); }

        /// <summary>玩家 MP，对应 <c>SaveData.m_mp</c>。</summary>
        public float Mp { get => Read<float>("m_mp"); set => Write("m_mp", value); }

        /// <summary>玩家精力，对应 <c>SaveData.m_jingLi</c>。</summary>
        public float JingLi { get => Read<float>("m_jingLi"); set => Write("m_jingLi", value); }

        /// <summary>玩家体力，对应 <c>SaveData.m_tiLi</c>。</summary>
        public int TiLi { get => Read<int>("m_tiLi"); set => Write("m_tiLi", value); }

        /// <summary>当前回合数，对应 <c>SaveData.m_turn</c>。</summary>
        public int Turn { get => Read<int>("m_turn"); set => Write("m_turn", value); }

        /// <summary>游戏内时间（小时），对应 <c>SaveData.m_gameTime</c>。</summary>
        public int GameTime { get => Read<int>("m_gameTime"); set => Write("m_gameTime", value); }

        /// <summary>真实游玩时间（秒），对应 <c>SaveData.m_realTime</c>。</summary>
        public int RealTime { get => Read<int>("m_realTime"); set => Write("m_realTime", value); }

        /// <summary>
        /// 队长 NPC ID。游戏内 <c>SaveData.LeaderId</c> 为只读属性（背后可能为 <c>m_leaderId</c> 字段或属性派生），
        /// 这里同时尝试 <c>m_leaderId</c> 字段与 <c>LeaderId</c> 属性两种形式，按设计仅暴露 getter。
        /// </summary>
        public int LeaderId => ReadFieldOrProperty<int>("m_leaderId", "LeaderId");

        // ============================================================
        // 高频集合直访（IDictionary / ICollection 非泛型，避免 MakeGenericType 开销）
        // ============================================================

        /// <summary>玩家背包：<c>Dictionary&lt;int, int&gt;</c>，key=ItemId，value=数量。</summary>
        public IDictionary ItemDic => Read<IDictionary>("m_itemDic");

        /// <summary>NPC 状态字典：key=NpcId，value=NpcInfo。</summary>
        public IDictionary NpcDic => Read<IDictionary>("m_npcDic");

        /// <summary>队员状态字典：key=CharacterId，value=CharacterInfo。</summary>
        public IDictionary CharacterDic => Read<IDictionary>("m_characterDic");

        /// <summary>武学经验字典：key=WuXueId，value=已积累经验。</summary>
        public IDictionary WuXueExpDic => Read<IDictionary>("m_wuXueExpDic");

        /// <summary>
        /// 已加入阵营集合，实际类型为 <c>HashSet&lt;NpcCamp&gt;</c>。
        /// </summary>
        /// <remarks>
        /// 设计文档原文写 <c>ICollection</c>，但 <see cref="HashSet{T}"/> 仅实现
        /// <see cref="ICollection{T}"/> 与 <see cref="IEnumerable"/>，并不实现非泛型
        /// <see cref="System.Collections.ICollection"/>。这里按事实暴露 <see cref="IEnumerable"/>
        /// —— 调用方需要 <c>Count</c>/<c>Contains</c> 时可强转回 <c>HashSet&lt;NpcCamp&gt;</c>，
        /// 或通过 <see cref="GameBridge.Invoke"/> 调用其方法。
        /// </remarks>
        public IEnumerable CampHash => Read<IEnumerable>("m_campHash");

        // ============================================================
        // 高频方法（异步派发到主线程）
        // ============================================================

        /// <summary>增减背包物品数量，<paramref name="show"/> 控制是否弹"获得 X"飘字。</summary>
        public void ChangeItem(int id, int delta, bool show = true)
            => InvokeOnSaveData("ChangeItem", id, delta, show);

        /// <summary>按百分比恢复 HP / MP / 精力，<paramref name="recoverType"/> 接收 <c>"Hp"</c> / <c>"Mp"</c> / <c>"JingLi"</c> 字符串。</summary>
        public void RecoverPercent(string recoverType, int percent)
        {
            object boxed = _b.EnumValue(_recoverTypeName, recoverType);
            if (boxed == null) return; // enum 缺失：静默跳过，由 health-check 暴露
            InvokeOnSaveData("RecoverPercent", boxed, percent);
        }

        /// <summary>修改面板属性，<paramref name="effectId"/> 接收 <c>"Atk"</c> 等字符串；<paramref name="relative"/>=true 时 <paramref name="delta"/> 是增量。</summary>
        public void AddEffectValue(string effectId, float delta, bool relative)
        {
            object boxed = _b.EnumValue(_effectIdTypeName, effectId);
            if (boxed == null) return;
            InvokeOnSaveData("AddEffectValue", boxed, delta, relative);
        }

        /// <summary>装备物品。</summary>
        public void Equip(int id) => InvokeOnSaveData("Equip", id);

        /// <summary>卸下装备。</summary>
        public void Unload(int id) => InvokeOnSaveData("Unload", id);

        /// <summary>接受任务。</summary>
        public void ReceiveTask(int id, bool show = true) => InvokeOnSaveData("ReceiveTask", id, show);

        /// <summary>完成任务。</summary>
        public void CompleteTask(int id, bool show = true) => InvokeOnSaveData("CompleteTask", id, show);

        /// <summary>使任务失败。</summary>
        public void FailTask(int id, bool show = true) => InvokeOnSaveData("FailTask", id, show);

        /// <summary>开启宝箱。</summary>
        public void OpenTreasure(int id) => InvokeOnSaveData("OpenTreasure", id);

        /// <summary>推进游戏内时间 N 小时。</summary>
        public void AddHour(int hours) => InvokeOnSaveData("AddHour", hours);

        /// <summary>推进回合 N 次。</summary>
        public void RefreshTurn(int delta) => InvokeOnSaveData("RefreshTurn", delta);

        /// <summary>设置队员当前 HP / MP 百分比（用于"全队恢复"等批量操作）。</summary>
        public void SetCharacterInfo(int id, float hpPer, float mpPer)
            => InvokeOnSaveData("SetCharacterInfo", id, hpPer, mpPer);

        /// <summary>设置 NPC 好感度等级。</summary>
        public void SetFriendLv(int npcId, int lv) => InvokeOnSaveData("SetFriendLv", npcId, lv);

        // ============================================================
        // SaveManager 自身方法
        // ============================================================

        /// <summary>快速存档。</summary>
        public void QuickSave()
        {
            var sm = SaveManagerObj;
            if (sm == null) return;
            _b.Invoke(sm, "QuickSave");
        }

        /// <summary>
        /// 固定槽位存档。
        /// </summary>
        /// <remarks>
        /// 游戏内方法名为 <c>FiexedSave</c>（拼写错误），新版本若修正为 <c>FixedSave</c>，
        /// 这里按"先 typo、后正名"顺序探测一次后定型，避免重复解析。
        /// </remarks>
        public void FixedSave(string name, int slot)
        {
            var sm = SaveManagerObj;
            if (sm == null) return;
            string method = ResolveFixedSaveMethodName(sm.GetType());
            if (method == null) return;
            _b.Invoke(sm, method, name, slot);
        }

        /// <summary>
        /// 列举指定槽位类型的全部存档。同步执行，<paramref name="saveEnumName"/> 接受
        /// <c>"Slot1"</c> / <c>"AutoSave"</c> 等 SaveEnum 字面量。
        /// </summary>
        public IList GetSaves(string saveEnumName)
        {
            var sm = SaveManagerObj;
            if (sm == null) return null;
            object boxed = _b.EnumValue(_saveEnumTypeName, saveEnumName);
            if (boxed == null) return null;
            return _b.InvokeSync<IList>(sm, "GetSaves", boxed);
        }

        // ============================================================
        // 私有辅助
        // ============================================================

        private Type ResolveSaveManagerType()
        {
            if (_saveManagerTypeResolved) return _saveManagerType;
            lock (_typeSync)
            {
                if (_saveManagerTypeResolved) return _saveManagerType;
                _saveManagerType = _b.Cache.ResolveType(_saveManagerTypeName);
                _saveManagerTypeResolved = true;
            }
            return _saveManagerType;
        }

        /// <summary>读 SaveData 上的字段；SaveData 不可用或字段缺失返回 default。</summary>
        private T Read<T>(string field)
        {
            var sd = SaveDataObj;
            return sd == null ? default(T) : _b.ReadField<T>(sd, field);
        }

        /// <summary>同步写 SaveData 上的字段；SaveData 不可用静默跳过。</summary>
        private void Write(string field, object value)
        {
            var sd = SaveDataObj;
            if (sd == null) return;
            _b.WriteFieldSync(sd, field, value);
        }

        /// <summary>异步派发 SaveData 上的方法调用；SaveData 不可用静默跳过。</summary>
        private void InvokeOnSaveData(string method, params object[] args)
        {
            var sd = SaveDataObj;
            if (sd == null) return;
            _b.Invoke(sd, method, args);
        }

        /// <summary>
        /// 兼容字段 / 属性两种暴露形式的只读取值。
        /// 用于 <see cref="LeaderId"/> 这类游戏内可能从字段重构为属性的成员。
        /// </summary>
        private T ReadFieldOrProperty<T>(string fieldName, string propertyName)
        {
            var sd = SaveDataObj;
            if (sd == null) return default(T);

            // 1) 字段路径：复用 ReflectionCache，命中后零开销
            var asField = _b.ReadField<T>(sd, fieldName);
            // 区分"字段不存在"与"字段值恰好等于 default(T)"：
            // 用 Cache.ResolveField 探一次实际是否解析到字段，再决定是否走 property 兜底。
            var fi = _b.Cache.ResolveField(sd.GetType(), fieldName);
            if (fi != null) return asField;

            // 2) 属性路径：本类自己反射读取（GameBridge 不暴露 ReadProperty）
            try
            {
                const BindingFlags flags =
                    BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.Instance | BindingFlags.FlattenHierarchy;
                var pi = sd.GetType().GetProperty(propertyName, flags);
                if (pi != null && pi.CanRead)
                {
                    var raw = pi.GetValue(sd, null);
                    return CastOrDefault<T>(raw);
                }
            }
            catch (Exception ex)
            {
                _log?.Exception("ReadFieldOrProperty " + propertyName, ex);
            }
            return default(T);
        }

        private string ResolveFixedSaveMethodName(Type smType)
        {
            // 先按游戏当前 typo 名字 FiexedSave 探测；不存在再退到正名 FixedSave。
            var typoSig = _b.Cache.ResolveMethod(smType, "FiexedSave", typeof(string), typeof(int));
            if (typoSig != null) return "FiexedSave";
            var fixedSig = _b.Cache.ResolveMethod(smType, "FixedSave", typeof(string), typeof(int));
            if (fixedSig != null) return "FixedSave";
            return null;
        }

        private static T CastOrDefault<T>(object raw)
        {
            if (raw == null) return default(T);
            if (raw is T tv) return tv;
            try { return (T)System.Convert.ChangeType(raw, typeof(T), System.Globalization.CultureInfo.InvariantCulture); }
            catch { return default(T); }
        }
    }
}
