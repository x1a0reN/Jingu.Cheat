using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// 反射缓存层的强类型读 / 写 / Invoke / Enum / 类型转换 API。
    /// 详见 design.md §6.2 GameBridge。
    /// </summary>
    /// <remarks>
    /// 设计要点：
    /// <list type="bullet">
    /// <item><description><b>读 API 同步线程安全</b>：<see cref="ReadField{T}"/> / <see cref="ReadStaticField{T}"/>
    ///     可在任意线程同步调用 —— SaveData 多数字段是 PoD，反射读不会触发 Unity 主线程依赖。</description></item>
    /// <item><description><b>异步写 API 全部走主线程</b>：<see cref="WriteField"/> / <see cref="WriteStaticField"/>
    ///     / <see cref="Invoke"/> / <see cref="InvokeStatic"/> 内部封装
    ///     <c>scheduler</c> + try / catch + <see cref="ConvertIfNeeded"/>，调用方按 fire-and-forget 处理。</description></item>
    /// <item><description><b>同步写 API 仅供主线程栈使用</b>：<see cref="WriteFieldSync"/> / <see cref="InvokeSync{T}"/>
    ///     适合 Cheat_Manager.Tick 这种已知主线程上下文，避免一帧内堆积大量 Schedule。</description></item>
    /// <item><description><b>EnumValue 命中后零开销</b>：(typeFullName, memberName) 元组缓存装箱 enum 值，
    ///     对于 <c>EventManager.Send(EventEnum, ...)</c> 这类高频路径每次都不再走 <see cref="Enum.Parse(Type, string, bool)"/>。</description></item>
    /// </list>
    /// </remarks>
    public sealed partial class GameBridge
    {
        // ============================================================
        // 队列长度保护（任务 2.5 / R24.8）
        // ============================================================

        /// <summary>
        /// "修改器繁忙"判定阈值：当主线程派发队列待执行任务数 &gt; <see cref="BusyThreshold"/> 时，
        /// 异步写 / Invoke 入口直接 return 并通过 <c>busyToastSink</c> 推送 toast，避免一次操作
        /// 雪崩 200+ 个反射调用把游戏帧率拖死。设计阈值见 design.md §6 与 R24.8。
        /// </summary>
        /// <remarks>
        /// 字段为 <c>public static</c> 而非 <c>const</c>：单元测试需要在用例里临时改成更小的值
        /// （比如 1 / 5）来覆盖"刚好到阈值"边界，避免测试构造 200+ 任务的开销。
        /// 切片改值是临时的，测试用 <c>try / finally</c> 还原即可。
        /// </remarks>
        public static int BusyThreshold = 200;

        /// <summary>"忙碌"反馈本地化文案。集中维护方便后续 i18n 替换。</summary>
        private const string BusyToastText = "修改器繁忙，请稍后再试";

        /// <summary>
        /// 检查"主线程派发队列是否已超过阈值"，超过则推送一次 toast 并返回 true，调用方应早返。
        /// </summary>
        /// <remarks>
        /// 设计要点：
        /// <list type="bullet">
        /// <item><description><b>strict greater-than</b>：<c>count &gt; BusyThreshold</c>，
        ///     <c>== BusyThreshold</c> 仍允许通行 —— "200 个任务"是"刚到阈值还能扛"的语义；</description></item>
        /// <item><description><b>计数失败回退到允许</b>：<c>_pendingCounter</c> 抛异常时返回 false，
        ///     避免读 PendingCount 本身的瞬时故障把整个写入路径锁死；</description></item>
        /// <item><description><b>sink 为 null 时静默拒绝</b>：早期装配阶段（CheatEventStream 还没接好）
        ///     依旧拒绝写入，但不抛 NRE。</description></item>
        /// </list>
        /// </remarks>
        private bool IsBusy()
        {
            int pending;
            try { pending = _pendingCounter != null ? _pendingCounter() : 0; }
            catch { return false; }

            if (pending <= BusyThreshold) return false;

            var sink = _busyToastSink;
            if (sink != null)
            {
                try { sink(BusyToastText); }
                catch (Exception ex) { _log?.Exception("BusyToastSink threw", ex); }
            }
            return true;
        }

        // ---- 主线程探测：用 GetSingleton<T>() 与 IsSingletonReady<T>() 委托 MonoSingletonProbe -----

        /// <summary>获取类型 <typeparamref name="T"/> 的单例实例，未就绪时返回 null。</summary>
        public T GetSingleton<T>() where T : class => _singletons.GetInstance<T>();

        /// <summary>类型 <typeparamref name="T"/> 的单例是否已经存在。</summary>
        public bool IsSingletonReady<T>() where T : class => _singletons.IsReady<T>();

        // ============================================================
        // 读 API（任意线程同步）
        // ============================================================

        /// <summary>
        /// 读实例字段。<paramref name="instance"/> 为 null 或字段不存在时返回 <c>default(T)</c>。
        /// 反射 / 类型转换抛出的异常一律降级为 <c>default(T)</c>，避免高频读路径污染日志。
        /// </summary>
        public T ReadField<T>(object instance, string fieldName)
        {
            if (instance == null) return default(T);
            var fi = _cache.ResolveField(instance.GetType(), fieldName);
            if (fi == null) return default(T);
            try
            {
                var raw = fi.GetValue(instance);
                return CastOrDefault<T>(raw);
            }
            catch (Exception ex)
            {
                _log?.Exception("ReadField " + SafeName(fi), ex);
                return default(T);
            }
        }

        /// <summary>
        /// 读静态字段。<paramref name="typeFullName"/> 不存在或字段缺失时返回 <c>default(T)</c>。
        /// </summary>
        public T ReadStaticField<T>(string typeFullName, string fieldName)
        {
            var t = _cache.ResolveType(typeFullName);
            if (t == null) return default(T);
            var fi = _cache.ResolveField(t, fieldName);
            if (fi == null) return default(T);
            try
            {
                var raw = fi.GetValue(null);
                return CastOrDefault<T>(raw);
            }
            catch (Exception ex)
            {
                _log?.Exception("ReadStaticField " + typeFullName + "." + fieldName, ex);
                return default(T);
            }
        }

        // ============================================================
        // 异步写 API（封装 scheduler + try/catch + ConvertIfNeeded）
        // ============================================================

        /// <summary>
        /// 异步写实例字段：把 <c>SetValue</c> 派发到主线程。
        /// <paramref name="instance"/> 为 null / 字段缺失时静默跳过。
        /// </summary>
        public void WriteField(object instance, string fieldName, object value)
        {
            if (instance == null) return;
            if (IsBusy()) return;
            var fi = _cache.ResolveField(instance.GetType(), fieldName);
            if (fi == null) return;
            _scheduler(() =>
            {
                try { fi.SetValue(instance, ConvertIfNeeded(value, fi.FieldType)); }
                catch (Exception ex) { _log?.Exception("WriteField " + SafeName(fi), ex); }
            });
        }

        /// <summary>
        /// 异步写静态字段。类型 / 字段缺失时静默跳过。
        /// </summary>
        public void WriteStaticField(string typeFullName, string fieldName, object value)
        {
            if (IsBusy()) return;
            var t = _cache.ResolveType(typeFullName);
            if (t == null) return;
            var fi = _cache.ResolveField(t, fieldName);
            if (fi == null) return;
            _scheduler(() =>
            {
                try { fi.SetValue(null, ConvertIfNeeded(value, fi.FieldType)); }
                catch (Exception ex) { _log?.Exception("WriteStaticField " + typeFullName + "." + fieldName, ex); }
            });
        }

        /// <summary>
        /// 异步调用实例方法。先按 <paramref name="args"/> 的运行时类型匹配重载；
        /// 失败回退到按方法名 + arity 解析。<paramref name="instance"/> / 方法不存在时静默跳过。
        /// </summary>
        public void Invoke(object instance, string methodName, params object[] args)
        {
            if (instance == null) return;
            if (IsBusy()) return;
            var mi = ResolveMethodForInvoke(instance.GetType(), methodName, args);
            if (mi == null) return;
            _scheduler(() =>
            {
                try { mi.Invoke(instance, ConvertArgs(args, mi.GetParameters())); }
                catch (Exception ex) { _log?.Exception("Invoke " + SafeName(mi), ex); }
            });
        }

        /// <summary>异步调用静态方法。</summary>
        public void InvokeStatic(string typeFullName, string methodName, params object[] args)
        {
            if (IsBusy()) return;
            var t = _cache.ResolveType(typeFullName);
            if (t == null) return;
            var mi = ResolveMethodForInvoke(t, methodName, args);
            if (mi == null) return;
            _scheduler(() =>
            {
                try { mi.Invoke(null, ConvertArgs(args, mi.GetParameters())); }
                catch (Exception ex) { _log?.Exception("InvokeStatic " + typeFullName + "." + methodName, ex); }
            });
        }

        // ============================================================
        // 同步写 API（已知主线程栈）
        // ============================================================

        /// <summary>
        /// 同步写实例字段，仅供已知运行在 Unity 主线程的调用栈使用（例如 Cheat_Manager.Tick）。
        /// 失败 / 缺失静默跳过，记录日志。
        /// </summary>
        public void WriteFieldSync(object instance, string fieldName, object value)
        {
            if (instance == null) return;
            var fi = _cache.ResolveField(instance.GetType(), fieldName);
            if (fi == null) return;
            try { fi.SetValue(instance, ConvertIfNeeded(value, fi.FieldType)); }
            catch (Exception ex) { _log?.Exception("WriteFieldSync " + SafeName(fi), ex); }
        }

        /// <summary>
        /// 同步调用实例方法并返回结果。失败 / 缺失返回 <c>default(T)</c>。
        /// </summary>
        public T InvokeSync<T>(object instance, string methodName, params object[] args)
        {
            if (instance == null) return default(T);
            var mi = ResolveMethodForInvoke(instance.GetType(), methodName, args);
            if (mi == null) return default(T);
            try
            {
                var raw = mi.Invoke(instance, ConvertArgs(args, mi.GetParameters()));
                return CastOrDefault<T>(raw);
            }
            catch (Exception ex)
            {
                _log?.Exception("InvokeSync " + SafeName(mi), ex);
                return default(T);
            }
        }

        // ============================================================
        // 类型转换：跨类型赋值（int↔float↔double / string→enum / long→各整宽 / 装箱 enum）
        // ============================================================

        /// <summary>
        /// 把 <paramref name="value"/> 转换为 <paramref name="targetType"/> 兼容的形式：
        /// <list type="bullet">
        /// <item><description>null：值类型回退到 default，引用类型保持 null；</description></item>
        /// <item><description>类型已兼容：原样返回（含派生类型）；</description></item>
        /// <item><description>目标为 enum：源是 string 走 <c>Enum.Parse(ignoreCase: true)</c>，
        ///     源是数值走 <c>Enum.ToObject</c>；</description></item>
        /// <item><description>目标为数值 / bool / char / DateTime 等 <see cref="IConvertible"/>：
        ///     <c>Convert.ChangeType(value, target, InvariantCulture)</c>；</description></item>
        /// <item><description>其他：原样返回（由调用方的 SetValue / Invoke 自行抛 InvalidCastException 由日志层捕获）。</description></item>
        /// </list>
        /// </summary>
        public static object ConvertIfNeeded(object value, Type targetType)
        {
            if (targetType == null) return value;

            if (value == null)
            {
                // 值类型字段写入 null 会抛 ArgumentException —— 用 default(T) 兜底
                return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;
            }

            var srcType = value.GetType();
            if (targetType.IsAssignableFrom(srcType)) return value;

            // —— enum ----------------------------------------------------
            if (targetType.IsEnum)
            {
                if (srcType == typeof(string))
                {
                    try { return Enum.Parse(targetType, (string)value, ignoreCase: true); }
                    catch { return Activator.CreateInstance(targetType); }
                }
                // 数值（含已经装箱的 enum）→ enum：先转 enum 的底层整型，再 ToObject
                try
                {
                    var underlying = Enum.GetUnderlyingType(targetType);
                    var asUnderlying = Convert.ChangeType(value, underlying, CultureInfo.InvariantCulture);
                    return Enum.ToObject(targetType, asUnderlying);
                }
                catch { return Activator.CreateInstance(targetType); }
            }

            // —— IConvertible（int / float / double / long / bool / char / string ...）-------
            if (value is IConvertible)
            {
                try { return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture); }
                catch { /* 无法转换：落到下面"原样返回" */ }
            }

            return value;
        }

        // ============================================================
        // EnumValue：缓存命中后零开销
        // ============================================================

        // (typeFullName, memberName) → 装箱 enum 值；命中失败的元组写入 _enumMissing 短路
        private readonly Dictionary<EnumKey, object> _enumCache = new Dictionary<EnumKey, object>();
        private readonly HashSet<EnumKey> _enumMissing = new HashSet<EnumKey>();
        private readonly object _enumSync = new object();

        /// <summary>
        /// 解析装箱后的枚举值。命中缓存后直接返回，未命中走
        /// <see cref="ReflectionCache.ResolveType"/> + <see cref="Enum.Parse(Type, string, bool)"/>。
        /// 类型不存在 / 不是 enum / 成员名无效时返回 null（并写入失败短路集）。
        /// </summary>
        public object EnumValue(string typeFullName, string memberName)
        {
            if (string.IsNullOrEmpty(typeFullName) || string.IsNullOrEmpty(memberName)) return null;
            var key = new EnumKey(typeFullName, memberName);

            lock (_enumSync)
            {
                if (_enumMissing.Contains(key)) return null;
                if (_enumCache.TryGetValue(key, out var cached)) return cached;
            }

            object resolved = null;
            var t = _cache.ResolveType(typeFullName);
            if (t != null && t.IsEnum)
            {
                try { resolved = Enum.Parse(t, memberName, ignoreCase: true); }
                catch { resolved = null; }
            }

            lock (_enumSync)
            {
                if (resolved == null) _enumMissing.Add(key);
                else _enumCache[key] = resolved;
            }
            return resolved;
        }

        // ============================================================
        // 私有辅助
        // ============================================================

        /// <summary>
        /// 为 <see cref="Invoke"/> / <see cref="InvokeStatic"/> 选择合适的 MethodInfo：
        /// <list type="number">
        /// <item><description>把 <paramref name="args"/> 转成参数类型数组（null → object）；</description></item>
        /// <item><description>先按精确签名解析；</description></item>
        /// <item><description>失败则按"名 + arity"再试一次（让 Convert 时机延后到调用前，处理 null / int→float 这类）。</description></item>
        /// </list>
        /// </summary>
        private MethodInfo ResolveMethodForInvoke(Type owner, string methodName, object[] args)
        {
            int n = args?.Length ?? 0;
            if (n == 0) return _cache.ResolveMethod(owner, methodName);

            var paramTypes = new Type[n];
            bool hasNull = false;
            for (int i = 0; i < n; i++)
            {
                if (args[i] == null) { paramTypes[i] = typeof(object); hasNull = true; }
                else paramTypes[i] = args[i].GetType();
            }

            // 含 null 时精确签名几乎必失败，直接回退到按 arity 匹配
            if (!hasNull)
            {
                var exact = _cache.ResolveMethod(owner, methodName, paramTypes);
                if (exact != null) return exact;
            }

            return _cache.ResolveMethod(owner, methodName);
        }

        /// <summary>把传入参数按目标方法的形参类型批量 ConvertIfNeeded。</summary>
        private static object[] ConvertArgs(object[] args, ParameterInfo[] parameters)
        {
            if (args == null || args.Length == 0) return Array.Empty<object>();
            int n = Math.Min(args.Length, parameters.Length);
            var converted = new object[args.Length];
            for (int i = 0; i < n; i++)
                converted[i] = ConvertIfNeeded(args[i], parameters[i].ParameterType);
            // 多余实参原样保留（一般不会发生，CLR 调用前会校验）
            for (int i = n; i < args.Length; i++) converted[i] = args[i];
            return converted;
        }

        /// <summary>对反射读出的原始值做泛型还原，用 ConvertIfNeeded 处理跨类型情况。</summary>
        private static T CastOrDefault<T>(object raw)
        {
            if (raw == null) return default(T);
            if (raw is T tv) return tv;
            try
            {
                var converted = ConvertIfNeeded(raw, typeof(T));
                return converted is T c ? c : default(T);
            }
            catch
            {
                return default(T);
            }
        }

        private static string SafeName(FieldInfo fi)
            => fi == null ? "<null>" : (fi.DeclaringType?.FullName ?? "<unknown>") + "." + fi.Name;

        private static string SafeName(MethodInfo mi)
            => mi == null ? "<null>" : (mi.DeclaringType?.FullName ?? "<unknown>") + "." + mi.Name;

        private readonly struct EnumKey : IEquatable<EnumKey>
        {
            public readonly string Type;
            public readonly string Member;

            public EnumKey(string type, string member) { Type = type; Member = member; }

            public bool Equals(EnumKey other)
                => string.Equals(Type, other.Type, StringComparison.Ordinal)
                && string.Equals(Member, other.Member, StringComparison.OrdinalIgnoreCase);

            public override bool Equals(object obj) => obj is EnumKey k && Equals(k);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Type != null ? StringComparer.Ordinal.GetHashCode(Type) : 0;
                    return (h * 397) ^ (Member != null ? StringComparer.OrdinalIgnoreCase.GetHashCode(Member) : 0);
                }
            }
        }
    }
}
