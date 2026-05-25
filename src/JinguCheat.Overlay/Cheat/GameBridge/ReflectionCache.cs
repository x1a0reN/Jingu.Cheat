using System;
using System.Collections.Generic;
using System.Reflection;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// 三层 lazy resolve 反射缓存：Type / FieldInfo / MethodInfo。
    /// 详见 design.md §6.1 ReflectionCache。
    /// </summary>
    /// <remarks>
    /// 关键约束：
    /// <list type="bullet">
    /// <item><description>命中 <see cref="_types"/> / <see cref="_fields"/> / <see cref="_methods"/> 时 O(1) 返回；</description></item>
    /// <item><description>未命中走 <c>Type.GetType</c> + <c>AppDomain</c> 全程序集扫描，命中后写缓存；</description></item>
    /// <item><description>解析失败把 <c>symbolPath</c> 写入 <see cref="_knownMissing"/>，后续直接短路返回 null（满足 R24.2）；</description></item>
    /// <item><description>嵌套类型 fullName 支持把最后一个 <c>.</c> 替换为 <c>+</c>（CLR 嵌套分隔符）重试；</description></item>
    /// <item><description><see cref="ResolveMethod"/> 缓存键采用 <c>(Type, name, paramCount)</c>，同名同参数个数的不同重载共用一格（last-write-wins）。</description></item>
    /// </list>
    /// 线程模型：写入加 <see cref="_sync"/> 锁；读路径优先无锁读 <see cref="Dictionary{TKey,TValue}"/>，
    /// 利用 .NET Framework 4.7.2 上 <c>Dictionary</c> 单写多读时只读不抛的现实表现，配合
    /// <see cref="_sync"/> 写屏障保证最终一致。极少数情况下读到 stale 缺失会再走一次解析，无副作用。
    /// </remarks>
    public sealed class ReflectionCache
    {
        // ---- 缓存 -----------------------------------------------------------
        private readonly Dictionary<string, Type> _types = new Dictionary<string, Type>(StringComparer.Ordinal);
        private readonly Dictionary<TypeMember, FieldInfo> _fields = new Dictionary<TypeMember, FieldInfo>();
        private readonly Dictionary<TypeMethod, MethodInfo> _methods = new Dictionary<TypeMethod, MethodInfo>();
        private readonly HashSet<string> _knownMissing = new HashSet<string>(StringComparer.Ordinal);

        // ---- 程序集来源 -----------------------------------------------------
        /// <summary>预探测的目标程序集名（游戏主程序集）。</summary>
        public const string PrimaryAssemblyName = "Assembly-CSharp";

        private readonly Func<Assembly[]> _assembliesProvider;
        private readonly object _sync = new object();

        private const BindingFlags MemberFlags =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.FlattenHierarchy;

        // ---- 构造 -----------------------------------------------------------

        /// <summary>
        /// 默认构造：通过 <see cref="AppDomain.CurrentDomain"/> 取已加载程序集。运行时使用此重载。
        /// </summary>
        public ReflectionCache()
            : this(null)
        {
        }

        /// <summary>
        /// 测试友好构造：注入自定义程序集列表。当 <paramref name="assemblies"/> 为 null 时回退到
        /// <see cref="AppDomain.CurrentDomain"/>。
        /// </summary>
        public ReflectionCache(IReadOnlyList<Assembly> assemblies)
        {
            if (assemblies == null)
            {
                _assembliesProvider = () => AppDomain.CurrentDomain.GetAssemblies();
            }
            else
            {
                // 拷贝一份避免外部修改影响缓存
                var snapshot = new Assembly[assemblies.Count];
                for (int i = 0; i < assemblies.Count; i++) snapshot[i] = assemblies[i];
                _assembliesProvider = () => snapshot;
            }
        }

        // ---- 对外 API -------------------------------------------------------

        /// <summary>已确认不存在的符号集合，仅供 health-check / 单元测试观测。</summary>
        public IReadOnlyCollection<string> KnownMissing
        {
            get
            {
                lock (_sync) return new List<string>(_knownMissing);
            }
        }

        /// <summary>
        /// 解析全限定类型名。命中缓存或已知缺失时短路返回；未命中时按
        /// <c>Type.GetType</c> → <c>Assembly-CSharp.GetType</c> → 全部已加载程序集 <c>GetType</c> 的顺序查找；
        /// 仍未命中则把最后一个 <c>.</c> 替换为 <c>+</c> 再重试一次（嵌套类型）。
        /// 失败将 <paramref name="fullName"/> 写入 <see cref="_knownMissing"/>。
        /// </summary>
        public Type ResolveType(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;

            // 1) 已知缺失：直接短路
            lock (_sync)
            {
                if (_knownMissing.Contains(fullName)) return null;
                if (_types.TryGetValue(fullName, out var cached)) return cached;
            }

            // 2) 实际查找（在锁外，避免反射扫描期间阻塞读路径）
            var resolved = LookupType(fullName) ?? LookupNestedFallback(fullName);

            // 3) 写缓存 / 写缺失
            lock (_sync)
            {
                _types[fullName] = resolved;   // 即使是 null 也缓存，避免下次重复扫描
                if (resolved == null) _knownMissing.Add(fullName);
            }
            return resolved;
        }

        /// <summary>
        /// 解析字段。<paramref name="owner"/> 为 null 时返回 null。
        /// 失败把 <c>"{owner.FullName}.{name}"</c> 写入 <see cref="_knownMissing"/>。
        /// </summary>
        public FieldInfo ResolveField(Type owner, string name)
        {
            if (owner == null || string.IsNullOrEmpty(name)) return null;
            var key = new TypeMember(owner, name);
            string symbol = SymbolOf(owner, name);

            lock (_sync)
            {
                if (_knownMissing.Contains(symbol)) return null;
                if (_fields.TryGetValue(key, out var cached)) return cached;
            }

            FieldInfo fi;
            try { fi = owner.GetField(name, MemberFlags); }
            catch { fi = null; }

            lock (_sync)
            {
                _fields[key] = fi;
                if (fi == null) _knownMissing.Add(symbol);
            }
            return fi;
        }

        /// <summary>
        /// 解析方法。<paramref name="paramTypes"/> 为 null 或空时按"名+0 参"匹配；
        /// 否则按精确签名 <c>(name, paramTypes)</c> 解析。
        /// 缓存键 <c>(owner, name, paramCount)</c>：同 arity 不同重载共用一格，last-write-wins。
        /// </summary>
        public MethodInfo ResolveMethod(Type owner, string name, params Type[] paramTypes)
        {
            if (owner == null || string.IsNullOrEmpty(name)) return null;
            int arity = paramTypes?.Length ?? 0;
            var key = new TypeMethod(owner, name, arity);
            string symbol = SymbolOf(owner, name) + "(" + arity + ")";

            lock (_sync)
            {
                if (_knownMissing.Contains(symbol)) return null;
                if (_methods.TryGetValue(key, out var cached)) return cached;
            }

            MethodInfo mi = null;
            try
            {
                if (paramTypes == null || paramTypes.Length == 0)
                {
                    // 优先找无参重载；多个同名重载时回退到 GetMethod(name, flags)（可能抛 AmbiguousMatch，吞掉返回 null）
                    var emptyArgs = Type.EmptyTypes;
                    mi = owner.GetMethod(name, MemberFlags, null, emptyArgs, null);
                    if (mi == null)
                    {
                        try { mi = owner.GetMethod(name, MemberFlags); }
                        catch (AmbiguousMatchException) { mi = null; }
                    }
                }
                else
                {
                    mi = owner.GetMethod(name, MemberFlags, null, paramTypes, null);
                }
            }
            catch
            {
                mi = null;
            }

            lock (_sync)
            {
                _methods[key] = mi;
                if (mi == null) _knownMissing.Add(symbol);
            }
            return mi;
        }

        /// <summary>
        /// 查询符号是否可用。已知缺失返回 false；已成功解析过返回 true；从未触碰过返回 true（不强行预解析）。
        /// 设计上仅供 health-check 与"先看是否之前失败过"的快速路径使用。
        /// </summary>
        public bool IsAvailable(string symbolPath)
        {
            if (string.IsNullOrEmpty(symbolPath)) return false;
            lock (_sync) return !_knownMissing.Contains(symbolPath);
        }

        /// <summary>
        /// 主动标记符号不可用。常用于上层在解析失败但缓存键不便构造的场景。
        /// </summary>
        public void MarkUnavailable(string symbolPath)
        {
            if (string.IsNullOrEmpty(symbolPath)) return;
            lock (_sync) _knownMissing.Add(symbolPath);
        }

        // ---- Probe* —— 只读探查 API，不写 _knownMissing -----------------
        // CheckSymbols 等"健康检查"路径需要"探查是否可用"而不污染缓存：
        // 它会自己拆分 / 多级回退去试不同的 Type / Field / Method 组合，
        // 中间步骤的失败不应当作为永久标记写入 _knownMissing —— 否则会把后续步骤里
        // 文本相同但语义不同的 key（例如 ResolveType("X.Hp") 与 ResolveField(X, "Hp")）
        // 错误短路。Probe* 与 Resolve* 共享读路径与成功写路径，但不写失败标记。

        /// <summary>
        /// 尝试解析类型，仅供 health-check 探查路径使用。
        /// 命中已有缓存或 <see cref="_knownMissing"/> 时与 <see cref="ResolveType"/> 同语义；
        /// 解析失败时 <b>不</b> 把 <paramref name="fullName"/> 写入 <see cref="_knownMissing"/>，
        /// 也不写 <see cref="_types"/>，避免污染下次同字符串的不同语义查找。
        /// 解析成功时仍写 <see cref="_types"/> 提速后续命中。
        /// </summary>
        internal Type ProbeType(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            lock (_sync)
            {
                if (_knownMissing.Contains(fullName)) return null;
                if (_types.TryGetValue(fullName, out var cached)) return cached;
            }
            var resolved = LookupType(fullName) ?? LookupNestedFallback(fullName);
            if (resolved != null)
            {
                lock (_sync) _types[fullName] = resolved;
            }
            return resolved;
        }

        /// <summary>
        /// 尝试解析字段，仅供 health-check 探查路径使用。语义类比 <see cref="ProbeType"/>：
        /// 失败不写 <see cref="_knownMissing"/>，成功写 <see cref="_fields"/>。
        /// </summary>
        internal FieldInfo ProbeField(Type owner, string name)
        {
            if (owner == null || string.IsNullOrEmpty(name)) return null;
            var key = new TypeMember(owner, name);
            string symbol = SymbolOf(owner, name);
            lock (_sync)
            {
                if (_knownMissing.Contains(symbol)) return null;
                if (_fields.TryGetValue(key, out var cached)) return cached;
            }
            FieldInfo fi;
            try { fi = owner.GetField(name, MemberFlags); }
            catch { fi = null; }
            if (fi != null)
            {
                lock (_sync) _fields[key] = fi;
            }
            return fi;
        }

        /// <summary>
        /// 尝试解析方法（精确签名），仅供 health-check 探查路径使用。语义类比 <see cref="ProbeType"/>。
        /// </summary>
        internal MethodInfo ProbeMethod(Type owner, string name, Type[] paramTypes)
        {
            if (owner == null || string.IsNullOrEmpty(name)) return null;
            int arity = paramTypes?.Length ?? 0;
            var key = new TypeMethod(owner, name, arity);
            string symbol = SymbolOf(owner, name) + "(" + arity + ")";
            lock (_sync)
            {
                if (_knownMissing.Contains(symbol)) return null;
                if (_methods.TryGetValue(key, out var cached)) return cached;
            }
            MethodInfo mi = null;
            try
            {
                if (paramTypes == null || paramTypes.Length == 0)
                {
                    mi = owner.GetMethod(name, MemberFlags, null, Type.EmptyTypes, null);
                    if (mi == null)
                    {
                        try { mi = owner.GetMethod(name, MemberFlags); }
                        catch (AmbiguousMatchException) { mi = null; }
                    }
                }
                else
                {
                    mi = owner.GetMethod(name, MemberFlags, null, paramTypes, null);
                }
            }
            catch { mi = null; }
            if (mi != null)
            {
                lock (_sync) _methods[key] = mi;
            }
            return mi;
        }

        /// <summary>
        /// 探查"任意 arity 等于 <paramref name="arity"/> 的同名方法是否存在"。
        /// 不写任何缓存，单纯扫一遍 <see cref="Type.GetMethods(BindingFlags)"/>。
        /// </summary>
        internal bool ProbeMethodByArity(Type owner, string name, int arity)
        {
            if (owner == null || string.IsNullOrEmpty(name) || arity < 0) return false;
            MethodInfo[] methods;
            try { methods = owner.GetMethods(MemberFlags); }
            catch { return false; }
            for (int i = 0; i < methods.Length; i++)
            {
                var mi = methods[i];
                if (mi == null) continue;
                if (!string.Equals(mi.Name, name, StringComparison.Ordinal)) continue;
                if (mi.GetParameters().Length == arity) return true;
            }
            return false;
        }

        // ---- 内部实现 -------------------------------------------------------

        private Type LookupType(string fullName)
        {
            // 1) 标准 Type.GetType（仅当类型在执行程序集或 mscorlib）
            try
            {
                var t = Type.GetType(fullName, throwOnError: false);
                if (t != null) return t;
            }
            catch { /* 忽略畸形名引发的解析异常 */ }

            // 2) Assembly-CSharp 优先 + 其余程序集兜底
            var assemblies = SafeGetAssemblies();
            // 先扫游戏主程序集
            for (int i = 0; i < assemblies.Length; i++)
            {
                var asm = assemblies[i];
                if (asm == null) continue;
                if (!IsPrimaryAssembly(asm)) continue;
                var t = SafeGetType(asm, fullName);
                if (t != null) return t;
            }
            // 再扫其余
            for (int i = 0; i < assemblies.Length; i++)
            {
                var asm = assemblies[i];
                if (asm == null) continue;
                if (IsPrimaryAssembly(asm)) continue;
                var t = SafeGetType(asm, fullName);
                if (t != null) return t;
            }
            return null;
        }

        private Type LookupNestedFallback(string fullName)
        {
            int idx = fullName.LastIndexOf('.');
            if (idx <= 0 || idx >= fullName.Length - 1) return null;
            string nested = fullName.Substring(0, idx) + "+" + fullName.Substring(idx + 1);
            return LookupType(nested);
        }

        private static bool IsPrimaryAssembly(Assembly asm)
        {
            // Assembly.GetName().Name 在某些动态程序集上可能抛异常，套一层 try
            try
            {
                return string.Equals(asm.GetName().Name, PrimaryAssemblyName, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        private static Type SafeGetType(Assembly asm, string fullName)
        {
            try { return asm.GetType(fullName, throwOnError: false); }
            catch { return null; }
        }

        private Assembly[] SafeGetAssemblies()
        {
            try { return _assembliesProvider() ?? Array.Empty<Assembly>(); }
            catch { return Array.Empty<Assembly>(); }
        }

        private static string SymbolOf(Type owner, string member)
        {
            // owner.FullName 在泛型 / 匿名类型场景下可能为 null，此时退回 Name
            string typeName = owner.FullName ?? owner.Name;
            return typeName + "." + member;
        }

        // ---- key 结构 -------------------------------------------------------

        private readonly struct TypeMember : IEquatable<TypeMember>
        {
            public readonly Type Owner;
            public readonly string Name;

            public TypeMember(Type owner, string name) { Owner = owner; Name = name; }

            public bool Equals(TypeMember other) => Owner == other.Owner && string.Equals(Name, other.Name, StringComparison.Ordinal);
            public override bool Equals(object obj) => obj is TypeMember tm && Equals(tm);
            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Owner != null ? Owner.GetHashCode() : 0;
                    return (h * 397) ^ (Name != null ? StringComparer.Ordinal.GetHashCode(Name) : 0);
                }
            }
        }

        private readonly struct TypeMethod : IEquatable<TypeMethod>
        {
            public readonly Type Owner;
            public readonly string Name;
            public readonly int Arity;

            public TypeMethod(Type owner, string name, int arity) { Owner = owner; Name = name; Arity = arity; }

            public bool Equals(TypeMethod other) => Owner == other.Owner && Arity == other.Arity && string.Equals(Name, other.Name, StringComparison.Ordinal);
            public override bool Equals(object obj) => obj is TypeMethod tm && Equals(tm);
            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Owner != null ? Owner.GetHashCode() : 0;
                    h = (h * 397) ^ (Name != null ? StringComparer.Ordinal.GetHashCode(Name) : 0);
                    return (h * 397) ^ Arity;
                }
            }
        }
    }
}
