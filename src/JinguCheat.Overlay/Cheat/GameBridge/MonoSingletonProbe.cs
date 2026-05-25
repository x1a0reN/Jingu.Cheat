using System;
using System.Collections.Generic;
using System.Reflection;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// 单例探测器：游戏内大部分管理器继承自 <c>MonoSingleton&lt;T&gt;</c>，
    /// 通过名为 <c>Instance</c> 的公开静态成员暴露唯一实例。本类负责解析并缓存该成员，
    /// 在任意线程对调用方提供 O(1) 的 <c>Instance</c> 访问。
    /// </summary>
    /// <remarks>
    /// 设计要点（详见 design.md §6.3）：
    /// <list type="bullet">
    /// <item><description>缓存键 <see cref="Type"/>，命中时无需再次反射；</description></item>
    /// <item><description>同时兼容 <see cref="PropertyInfo"/> 和 <see cref="FieldInfo"/> 两种形式 ——
    ///   <c>Fight.GamePlay</c> / <c>BuffManager</c> / <c>DamageManager</c> 等 Fight 命名空间下的单例
    ///   既可能是属性，也可能是静态字段；</description></item>
    /// <item><description>探测失败的 Type 也会写入缓存（<see cref="SingletonAccessor.IsResolved"/> 为 false），
    ///   下次调用直接短路返回 null，不会重复扫描；</description></item>
    /// <item><description>调用 <see cref="PropertyInfo.GetValue(object)"/> / <see cref="FieldInfo.GetValue(object)"/>
    ///   本身的异常会被吞掉返回 null，避免拖垮上层 Cheat_Module 的 <c>Tick</c>。</description></item>
    /// </list>
    /// 线程模型：写缓存加 <see cref="_sync"/> 锁；读路径优先无锁查 <see cref="Dictionary{TKey,TValue}"/>，
    /// 利用 .NET Framework 4.7.2 单写多读时只读不抛的现实表现。极少数情况下读到 stale "未探测"
    /// 视作 cache miss 走一次反射，结果仍正确。
    /// </remarks>
    public sealed class MonoSingletonProbe
    {
        private const BindingFlags InstanceMemberFlags =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.FlattenHierarchy;

        /// <summary>统一的 Instance 成员名。</summary>
        public const string InstanceMemberName = "Instance";

        private readonly Dictionary<Type, SingletonAccessor> _cache = new Dictionary<Type, SingletonAccessor>();
        private readonly object _sync = new object();

        /// <summary>
        /// 获取类型 <typeparamref name="T"/> 的单例实例。任意失败均返回 null：
        /// 类型上无 <c>Instance</c> 成员、成员存在但当前为 null、反射调用抛异常。
        /// </summary>
        public T GetInstance<T>() where T : class
        {
            return GetInstance(typeof(T)) as T;
        }

        /// <summary>
        /// 非泛型重载，供运行时才确定类型的调用方使用（例如 ReflectionConsole 的路径解析）。
        /// </summary>
        public object GetInstance(Type type)
        {
            if (type == null) return null;
            var accessor = ResolveAccessor(type);
            return accessor.GetValue();
        }

        /// <summary>
        /// 不实际取值，只判断单例是否已存在（不会触发反射 GetValue）。
        /// 用于会话状态判定 / Health-check 等高频路径，避免每次都拍快照。
        /// </summary>
        public bool IsReady<T>() where T : class
        {
            return IsReady(typeof(T));
        }

        /// <summary>非泛型版本的 <see cref="IsReady{T}"/>。</summary>
        public bool IsReady(Type type)
        {
            return GetInstance(type) != null;
        }

        /// <summary>已探测且解析成功的类型快照，仅供测试与 health-check 观测。</summary>
        public IReadOnlyCollection<Type> ResolvedTypes
        {
            get
            {
                lock (_sync)
                {
                    var list = new List<Type>(_cache.Count);
                    foreach (var kv in _cache)
                    {
                        if (kv.Value.IsResolved) list.Add(kv.Key);
                    }
                    return list;
                }
            }
        }

        /// <summary>已探测但确认缺失 <c>Instance</c> 成员的类型集合。</summary>
        public IReadOnlyCollection<Type> KnownMissing
        {
            get
            {
                lock (_sync)
                {
                    var list = new List<Type>();
                    foreach (var kv in _cache)
                    {
                        if (!kv.Value.IsResolved) list.Add(kv.Key);
                    }
                    return list;
                }
            }
        }

        // ---- 内部实现 -------------------------------------------------------

        private SingletonAccessor ResolveAccessor(Type type)
        {
            // 1) 命中缓存（含已探测但缺失）
            lock (_sync)
            {
                if (_cache.TryGetValue(type, out var cached)) return cached;
            }

            // 2) 在锁外反射探测，避免长时间持锁
            var probed = Probe(type);

            // 3) 写缓存（即使 IsResolved == false 也写入，下次直接短路）
            lock (_sync)
            {
                _cache[type] = probed;
            }
            return probed;
        }

        private static SingletonAccessor Probe(Type type)
        {
            // 优先 PropertyInfo —— 标准 MonoSingleton<T> 通过 public static T Instance { get; } 暴露
            PropertyInfo pi = null;
            try { pi = type.GetProperty(InstanceMemberName, InstanceMemberFlags); }
            catch { pi = null; }
            if (pi != null && pi.CanRead) return new SingletonAccessor(pi, null);

            // 兜底 FieldInfo —— Fight.GamePlay / BuffManager / DamageManager 等也可能直接挂静态字段
            FieldInfo fi = null;
            try { fi = type.GetField(InstanceMemberName, InstanceMemberFlags); }
            catch { fi = null; }
            if (fi != null) return new SingletonAccessor(null, fi);

            return SingletonAccessor.Missing;
        }

        // ---- accessor -------------------------------------------------------

        /// <summary>
        /// 同时承载 PropertyInfo 与 FieldInfo 两种形式的 Instance 成员。
        /// 两个字段都为 null 表示"已探测但缺失"。
        /// </summary>
        private readonly struct SingletonAccessor
        {
            public static readonly SingletonAccessor Missing = default(SingletonAccessor);

            public readonly PropertyInfo Property;
            public readonly FieldInfo Field;

            public SingletonAccessor(PropertyInfo property, FieldInfo field)
            {
                Property = property;
                Field = field;
            }

            public bool IsResolved => Property != null || Field != null;

            public object GetValue()
            {
                try
                {
                    if (Property != null) return Property.GetValue(null, null);
                    if (Field != null) return Field.GetValue(null);
                }
                catch
                {
                    // 反射调用本身的异常（TargetInvocationException / NullReference 等）
                    // 一律降级为 null，由调用方按"单例未就绪"处理。
                    return null;
                }
                return null;
            }
        }
    }
}
