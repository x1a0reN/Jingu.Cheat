using System;
using System.Reflection;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// 反射控制台 (<c>reflection-console</c>) 的"点分路径"解析器。
    /// 详见 design.md §M20 路径解析器 与 requirements.md R20.2 / R20.3。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 用例：用户在 UI 输入 <c>SaveManager.Instance.m_saveData.m_hp</c> 这种点分路径,
    /// 解析器需要把它拆解成"哪个 Type、哪个对象实例、最终成员是谁"三件事,
    /// 让上层 <see cref="Modules.ReflectionConsoleModule"/> 接着做 read / write / dump。
    /// </para>
    /// <para>
    /// 算法分两阶段:
    /// <list type="number">
    /// <item><description>
    /// <b>贪心匹配最长 Type 前缀</b>:把 <c>T1.T2.f1.f2</c> 的所有前缀按从长到短试 <see cref="ReflectionCache.ResolveType"/>,
    /// 直到首次命中。这样既能正确解析顶层类型 <c>SaveManager</c>,也能识别带命名空间的嵌套类型
    /// <c>Fight.GamePlay</c> —— 后者需要把整个 <c>Fight.GamePlay</c> 当成 Type 名,而不是先把
    /// <c>Fight</c> 当 Type 再去找子字段 <c>GamePlay</c>。
    /// </description></item>
    /// <item><description>
    /// <b>逐段解析 field / property</b>:剩余段（<c>Instance / m_saveData / m_hp</c> 等）每一段
    /// 都先尝试 <see cref="Type.GetField"/>,失败再尝试 <see cref="Type.GetProperty"/>。
    /// 命中后用 <see cref="FieldInfo.GetValue"/> / <see cref="PropertyInfo.GetValue(object)"/>
    /// 拿到当前段的运行时值,作为下一段的 owner。
    /// </description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>静态 / 实例自动判定</b>:
    /// <list type="bullet">
    /// <item><description>路径首段被识别为 Type 后,后续第一段成员的 owner 为 null,即"按静态访问"
    /// 调用 <c>FieldInfo/GetValue(null)</c>。读到的值若非 null 则继续作为后续段的 owner。</description></item>
    /// <item><description>路径首段是 Type 且第一段成员名等于 <see cref="MonoSingletonProbe.InstanceMemberName"/>
    /// (<c>Instance</c>) 时,自动调 <see cref="MonoSingletonProbe.GetInstance(Type)"/> 取单例,
    /// 这样 <c>SaveManager.Instance.m_saveData.m_hp</c> 能直接读到当前游戏状态,
    /// 不必依赖游戏方在 <c>Instance</c> 属性 getter 内做的额外懒加载逻辑。
    /// </description></item>
    /// <item><description>解析过程中只要某段在 GetValue 后返回 null,且仍有剩余段未处理,
    /// 则视为<b>路径在中途断链</b>,返回 false 并报错;但若 null 段恰好是<b>最终段</b>,
    /// <see cref="PathResolution.FinalInstance"/> 仍按"静态语义"返回 null —— 调用方
    /// (read / write op) 自行判定该值是否合法。
    /// </description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>错误码</b>:解析失败时通过 out 参数返回人类可读的中文错误信息,由模块层包装成
    /// <c>REFLECTION_MISSING</c>/<c>BAD_REQUEST</c> 之一返回给 UI。本类只关心"能不能解析",
    /// 不直接处理 IPC 错误码。
    /// </para>
    /// </remarks>
    public sealed class PathResolver
    {
        /// <summary>支持的 Field/Property 反射访问范围:public + non-public + instance + static。</summary>
        private const BindingFlags MemberFlags =
            BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.FlattenHierarchy;

        private readonly ReflectionCache _cache;
        private readonly MonoSingletonProbe _singletons;

        /// <summary>
        /// 构造解析器。
        /// </summary>
        /// <param name="cache">用于 <see cref="ReflectionCache.ResolveType"/> 贪心匹配 Type 前缀。</param>
        /// <param name="singletons">用于路径中段名为 <c>Instance</c> 时自动取单例。</param>
        /// <exception cref="ArgumentNullException">任一依赖为 null。</exception>
        public PathResolver(ReflectionCache cache, MonoSingletonProbe singletons)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _singletons = singletons ?? throw new ArgumentNullException(nameof(singletons));
        }

        /// <summary>
        /// 尝试解析点分路径。
        /// </summary>
        /// <param name="path">形如 <c>T1.T2.f1.f2</c> 的点分路径,允许中间或末尾出现属性名。</param>
        /// <param name="resolution">解析成功后填充;失败时为空结构 (default)。</param>
        /// <param name="error">失败时填充人类可读中文描述;成功时为 null。</param>
        /// <returns>true 表示成功,resolution 字段全部就绪;false 表示失败,见 <paramref name="error"/>。</returns>
        public bool TryResolve(string path, out PathResolution resolution, out string error)
        {
            resolution = default;
            error = null;

            if (string.IsNullOrEmpty(path))
            {
                error = "path 不能为空";
                return false;
            }

            var segments = path.Split('.');
            // 1) 贪心匹配最长 Type 前缀
            Type type = null;
            int typeEnd = 0;
            for (int i = segments.Length; i > 0; i--)
            {
                string candidate = string.Join(".", segments, 0, i);
                var t = _cache.ResolveType(candidate);
                if (t != null)
                {
                    type = t;
                    typeEnd = i;
                    break;
                }
            }
            if (type == null)
            {
                error = "无法解析 Type 前缀: " + path;
                return false;
            }

            // 2) 整个 path 全部是 Type 名 —— 不构成 read/write 目标,但仍可作为"类型探针"返回
            //    这种情况理论上应由调用方在 dump 之外的 op 上拒绝。
            if (typeEnd == segments.Length)
            {
                error = "路径只到 Type,缺少成员名: " + path;
                return false;
            }

            // 3) 逐段解析 field / property
            object current = null;     // null 表示静态访问语义
            Type currentType = type;
            for (int i = typeEnd; i < segments.Length; i++)
            {
                string name = segments[i];
                bool isLast = (i == segments.Length - 1);

                // 先尝试 Field
                FieldInfo fi = null;
                try { fi = currentType.GetField(name, MemberFlags); }
                catch { fi = null; }

                if (fi != null)
                {
                    if (isLast)
                    {
                        resolution = new PathResolution(
                            finalMember: fi,
                            finalInstance: current,
                            valueType: fi.FieldType,
                            isStatic: fi.IsStatic,
                            ownerType: currentType,
                            path: path);
                        return true;
                    }

                    object next;
                    try { next = fi.GetValue(fi.IsStatic ? null : current); }
                    catch (Exception ex)
                    {
                        error = "读取字段 " + currentType.FullName + "." + name + " 失败: " + ex.Message;
                        return false;
                    }
                    if (next == null)
                    {
                        error = "字段 " + currentType.FullName + "." + name + " 当前为 null,无法继续向下解析";
                        return false;
                    }
                    current = next;
                    currentType = next.GetType();
                    continue;
                }

                // Field 未命中 → 尝试 Property
                PropertyInfo pi = null;
                try { pi = currentType.GetProperty(name, MemberFlags); }
                catch { pi = null; }

                if (pi != null)
                {
                    bool isStatic = IsStaticProperty(pi);
                    if (isLast)
                    {
                        resolution = new PathResolution(
                            finalMember: pi,
                            finalInstance: current,
                            valueType: pi.PropertyType,
                            isStatic: isStatic,
                            ownerType: currentType,
                            path: path);
                        return true;
                    }

                    object next;
                    try { next = pi.GetValue(isStatic ? null : current, null); }
                    catch (Exception ex)
                    {
                        error = "读取属性 " + currentType.FullName + "." + name + " 失败: " + ex.Message;
                        return false;
                    }
                    if (next == null)
                    {
                        error = "属性 " + currentType.FullName + "." + name + " 当前为 null,无法继续向下解析";
                        return false;
                    }
                    current = next;
                    currentType = next.GetType();
                    continue;
                }

                // 段名为 Instance 但 Type 上无对应 Field/Property —— 用 MonoSingletonProbe 兜底。
                // 这一路径主要兜住 Instance 通过 base class（MonoSingleton<T>）暴露而 GetField/GetProperty
                // 在 FlattenHierarchy 下仍可能因为命名漂移而漏掉的少数情况。
                if (string.Equals(name, MonoSingletonProbe.InstanceMemberName, StringComparison.Ordinal))
                {
                    object inst = _singletons.GetInstance(currentType);
                    if (inst != null)
                    {
                        if (isLast)
                        {
                            // 路径恰好以 Instance 结尾,把 Instance 当成"无成员的最终值"返回:
                            // 调用方拿不到 FinalMember 也能从 FinalInstance / ValueType 拿到值。
                            resolution = new PathResolution(
                                finalMember: null,
                                finalInstance: inst,
                                valueType: currentType,
                                isStatic: true,
                                ownerType: currentType,
                                path: path);
                            return true;
                        }
                        current = inst;
                        currentType = inst.GetType();
                        continue;
                    }
                }

                error = "在类型 " + currentType.FullName + " 上找不到字段 / 属性: " + name;
                return false;
            }

            // 不应到达此处:循环内任何分支要么 return,要么 continue
            error = "路径解析未到终段: " + path;
            return false;
        }

        private static bool IsStaticProperty(PropertyInfo pi)
        {
            // .NET Framework 4.7.2 的 PropertyInfo 没有直接的 IsStatic; 通过 GetMethod 判断。
            var getter = pi.GetGetMethod(true);
            if (getter != null) return getter.IsStatic;
            var setter = pi.GetSetMethod(true);
            return setter != null && setter.IsStatic;
        }
    }

    /// <summary>
    /// <see cref="PathResolver.TryResolve"/> 的成功结果。
    /// </summary>
    public readonly struct PathResolution
    {
        /// <summary>原始输入路径,便于错误日志回溯。</summary>
        public string Path { get; }

        /// <summary>
        /// 最终段对应的 <see cref="MemberInfo"/>:可能是 <see cref="FieldInfo"/> 或 <see cref="PropertyInfo"/>。
        /// 若路径恰好以 <c>Instance</c> 结尾且通过 <see cref="MonoSingletonProbe"/> 直接取到单例,则为 null。
        /// </summary>
        public MemberInfo FinalMember { get; }

        /// <summary>
        /// 最终段所在的实例。静态字段 / 静态属性时为 null。
        /// 当路径以 <c>Instance</c> 结尾时,<see cref="FinalInstance"/> 直接是单例对象,<see cref="FinalMember"/> 为 null。
        /// </summary>
        public object FinalInstance { get; }

        /// <summary>
        /// 最终段的值类型:
        /// <list type="bullet">
        /// <item>FieldInfo → <see cref="FieldInfo.FieldType"/></item>
        /// <item>PropertyInfo → <see cref="PropertyInfo.PropertyType"/></item>
        /// <item>路径以 Instance 结尾 → 单例实例的运行时类型</item>
        /// </list>
        /// </summary>
        public Type ValueType { get; }

        /// <summary>是否为静态成员(用于 read 响应中的 <c>isStatic</c> 字段)。</summary>
        public bool IsStatic { get; }

        /// <summary>最终段的声明类型(若 FinalMember 为 null 则为 ValueType)。便于 dump 时反射枚举字段。</summary>
        public Type OwnerType { get; }

        /// <summary>构造完整解析结果。</summary>
        public PathResolution(
            MemberInfo finalMember,
            object finalInstance,
            Type valueType,
            bool isStatic,
            Type ownerType,
            string path)
        {
            FinalMember = finalMember;
            FinalInstance = finalInstance;
            ValueType = valueType;
            IsStatic = isStatic;
            OwnerType = ownerType;
            Path = path;
        }

        /// <summary>读取最终段的值;静态成员忽略 owner。</summary>
        /// <returns>反射读到的值;失败返回 null。</returns>
        public object ReadValue()
        {
            if (FinalMember == null)
            {
                // 路径以 Instance 结尾的情况,值就是 FinalInstance
                return FinalInstance;
            }
            try
            {
                if (FinalMember is FieldInfo fi)
                {
                    return fi.GetValue(fi.IsStatic ? null : FinalInstance);
                }
                if (FinalMember is PropertyInfo pi)
                {
                    var getter = pi.GetGetMethod(true);
                    object owner = (getter != null && getter.IsStatic) ? null : FinalInstance;
                    return pi.GetValue(owner, null);
                }
            }
            catch
            {
                return null;
            }
            return null;
        }
    }
}
