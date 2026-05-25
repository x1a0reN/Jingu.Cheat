using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat.GameBridge;

namespace JinguCheat.Overlay.Tests
{
    // ============================================================
    // 反射目标 fixture：三层嵌套 (A → B → C)，全部放在测试程序集顶层，
    // 让 FullName 形如 "JinguCheat.Overlay.Tests.PrLevelA"，方便由
    // PathResolver 走 ReflectionCache.ResolveType 顺利识别。
    //
    // 字段命名约定：
    //   m_int  / m_str  → 叶子值类型字段（路径终点候选）
    //   m_b1   / m_b2   → A → B 跳转字段
    //   m_c1            → B → C 跳转字段
    // 所有引用字段在 ctor 中默认初始化为非 null 实例，以便逐段解析时
    // GetValue 返回有效 owner 而不会在中段断链；这样我们能稳定生成
    // "全合法"路径用于 Property 12.A。
    // ============================================================

    /// <summary>顶层 fake 类型：A 层。</summary>
    public sealed class PrLevelA
    {
        public int m_int = 1;
        public string m_str = "A";
        public PrLevelB m_b1 = new PrLevelB();
        public PrLevelB m_b2 = new PrLevelB();
    }

    /// <summary>第二层 fake 类型：B 层。</summary>
    public sealed class PrLevelB
    {
        public int m_int = 2;
        public string m_str = "B";
        public PrLevelC m_c1 = new PrLevelC();
    }

    /// <summary>第三层 fake 类型:C 层（叶子）。</summary>
    public sealed class PrLevelC
    {
        public int m_int = 3;
        public string m_str = "C";
    }

    /// <summary>
    /// PathResolver 路径解析属性测试。对应 tasks.md 9.5 / Property 12 / design.md §M20.
    ///
    /// 设计契约（requirements R20.2 / R20.3）：
    /// 反射控制台支持的"<c>命名空间.类名.字段路径</c>"语法在
    /// <see cref="PathResolver.TryResolve"/> 中实现。本测试覆盖三条性质：
    /// <list type="bullet">
    /// <item><description><b>12.A 合法路径</b>：基于 PrLevelA/B/C 的字段图随机生成
    /// "顶层类型 + 1..3 段字段路径"，<see cref="PathResolver.TryResolve"/> 必返回 true、
    /// <c>FinalMember.Name</c> 等于路径末段、<c>ValueType</c> 等于该字段的反射 FieldType。</description></item>
    /// <item><description><b>12.B 非法路径</b>：在合法 Type 前缀后追加保证不存在的随机段名
    /// （<c>__bogus_xxx</c>），<see cref="PathResolver.TryResolve"/> 必返回 false，
    /// 且 error 信息不为空（人类可读，方便上层 IPC 包装错误码）。</description></item>
    /// <item><description><b>12.C 稳定性</b>：同一合法路径在新建 resolver 上重复解析多次，
    /// <c>IsStatic / ValueType / FinalMember.Name</c> 三项必须每次完全一致。
    /// （reference equality 不强求，因为 PathResolution 是 readonly struct，每次都是新实例。）</description></item>
    /// </list>
    /// </summary>
    public class PathResolverPropertyTests
    {
        // ---- 合法字段图（路径生成器用）-----------------------------------
        // 每层登记: (字段名, 字段反射类型, 该字段是否可继续向下走 / 走哪一层)
        // depth: A=0, B=1, C=2

        private sealed class FieldSpec
        {
            public string Name { get; set; }
            public Type FieldType { get; set; }
            // 若该字段是引用层级跳转字段, NextDepth 标识跳转后所在层 (-1 = 叶子)
            public int NextDepth { get; set; }
        }

        // 索引 = depth；列表 = 该层全部字段
        private static readonly FieldSpec[][] FieldGraph =
        {
            // depth 0: PrLevelA
            new[]
            {
                new FieldSpec { Name = "m_int", FieldType = typeof(int),     NextDepth = -1 },
                new FieldSpec { Name = "m_str", FieldType = typeof(string),  NextDepth = -1 },
                new FieldSpec { Name = "m_b1",  FieldType = typeof(PrLevelB), NextDepth = 1 },
                new FieldSpec { Name = "m_b2",  FieldType = typeof(PrLevelB), NextDepth = 1 },
            },
            // depth 1: PrLevelB
            new[]
            {
                new FieldSpec { Name = "m_int", FieldType = typeof(int),     NextDepth = -1 },
                new FieldSpec { Name = "m_str", FieldType = typeof(string),  NextDepth = -1 },
                new FieldSpec { Name = "m_c1",  FieldType = typeof(PrLevelC), NextDepth = 2 },
            },
            // depth 2: PrLevelC
            new[]
            {
                new FieldSpec { Name = "m_int", FieldType = typeof(int),     NextDepth = -1 },
                new FieldSpec { Name = "m_str", FieldType = typeof(string),  NextDepth = -1 },
            }
        };

        /// <summary>
        /// 路径解析的"标准答案"——根据所选字段索引序列，沿 FieldGraph 走一遍，
        /// 同步算出最终 FieldSpec、完整路径字符串。返回的 path 形如
        /// "JinguCheat.Overlay.Tests.PrLevelA.m_b1.m_c1.m_int"。
        /// </summary>
        private static (string path, FieldSpec finalField) BuildLegalPath(int[] indexes)
        {
            // 起点：A 类型（但其本身不是字段，类型名作为路径头，先解析为静态访问语义；
            // 因 PrLevelA 的字段都是 instance，这里若用静态 owner=null 读 GetValue 会抛。
            // PathResolver 的处理：第一段字段的 owner 为 null（静态访问），但因这些字段
            // 是 instance 字段，反射 fi.GetValue(null) 会抛 TargetException。这并非我们的目标场景。
            //
            // 因此 BuildLegalPath 的"路径头"实际改为
            //   "JinguCheat.Overlay.Tests.PrLevelStaticHost.RootA.<...>"
            // 其中 RootA 是一个 static FieldInfo，指向已构造好的 PrLevelA 实例，
            // 这样首段字段是 static field，后续字段沿运行时实例下钻，与
            // PathResolverTests.FakeStaticHost.Inst 路径一致。
            //
            // 但这里我们采用另一种更简洁的写法：路径头直接用
            //   "JinguCheat.Overlay.Tests.PathResolverPropertyTests+StaticHost.A_<index>.<field...>"
            // 见 StaticHost / PathPrefix 定义。

            var pathParts = new List<string> { PathPrefix };

            // depth=0 的"入口字段"：StaticHost 提供四个入口（与 A.m_int 等保持一致），
            // 通过 indexes[0] 选出哪一个入口字段作为静态首段。
            int firstIdx = ((indexes[0] % FieldGraph[0].Length) + FieldGraph[0].Length) % FieldGraph[0].Length;
            var first = StaticEntries[firstIdx];

            pathParts.Add(first.HostFieldName);
            FieldSpec finalSpec = first.MirrorOfA;

            // 入口字段类型决定后续可继续向下的层级
            int currentDepth = first.MirrorOfA.NextDepth;

            // 后续段：indexes[1..] 沿当前层选字段
            for (int i = 1; i < indexes.Length; i++)
            {
                if (currentDepth < 0) break; // 上一段已是叶子，不可再向下
                var layer = FieldGraph[currentDepth];
                int idx = ((indexes[i] % layer.Length) + layer.Length) % layer.Length;
                var pick = layer[idx];
                pathParts.Add(pick.Name);
                finalSpec = pick;
                currentDepth = pick.NextDepth;
            }

            return (string.Join(".", pathParts), finalSpec);
        }

        // ---- 测试用 StaticHost：把 PrLevelA 的字段镜像为静态字段 -----------
        // 这样路径首段直接是 static field 而非 instance field，
        // PathResolver 的"静态语义"分支可以正确读出值并继续下钻。
        public static class StaticHost
        {
            public static int      A_int = 1;
            public static string   A_str = "A";
            public static PrLevelB A_b1  = new PrLevelB();
            public static PrLevelB A_b2  = new PrLevelB();
        }

        private sealed class StaticEntry
        {
            public string HostFieldName { get; set; }
            // 与 FieldGraph[0] 中等价的 FieldSpec（name 用 HostFieldName 替换，
            // FieldType / NextDepth 保留 A 层语义，便于后续生成路径）
            public FieldSpec MirrorOfA { get; set; }
        }

        private static readonly StaticEntry[] StaticEntries =
        {
            new StaticEntry { HostFieldName = "A_int", MirrorOfA = new FieldSpec { Name = "A_int", FieldType = typeof(int),      NextDepth = -1 } },
            new StaticEntry { HostFieldName = "A_str", MirrorOfA = new FieldSpec { Name = "A_str", FieldType = typeof(string),   NextDepth = -1 } },
            new StaticEntry { HostFieldName = "A_b1",  MirrorOfA = new FieldSpec { Name = "A_b1",  FieldType = typeof(PrLevelB), NextDepth = 1  } },
            new StaticEntry { HostFieldName = "A_b2",  MirrorOfA = new FieldSpec { Name = "A_b2",  FieldType = typeof(PrLevelB), NextDepth = 1  } },
        };

        // 测试程序集中 StaticHost 的"用户书写形式"：嵌套类型用 . 而不是 +
        private static readonly string PathPrefix =
            typeof(StaticHost).FullName.Replace('+', '.');

        private static PathResolver MakeResolver()
        {
            var cache = new ReflectionCache();
            var probe = new MonoSingletonProbe();
            return new PathResolver(cache, probe);
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 20.2, 20.3**
        // Property 12.A — 合法路径必返回 true 且 FinalMember.Name == fN
        // ----------------------------------------------------------------
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(LegalPathArbitrary) })]
        public Property TryResolve_LegalPath_ReturnsTrue_AndFinalMemberMatches(LegalPathSpec spec)
        {
            return new Func<bool>(() =>
            {
                if (spec == null || spec.Indexes == null || spec.Indexes.Length == 0) return true;

                var (path, finalSpec) = BuildLegalPath(spec.Indexes);
                var resolver = MakeResolver();

                if (!resolver.TryResolve(path, out var resolution, out var err)) return false;
                if (err != null) return false;

                // FinalMember 必须是 FieldInfo 且名字等于路径末段
                if (!(resolution.FinalMember is FieldInfo fi)) return false;
                string lastSeg = path.Substring(path.LastIndexOf('.') + 1);
                if (!string.Equals(fi.Name, lastSeg, StringComparison.Ordinal)) return false;
                if (!string.Equals(fi.Name, finalSpec.Name, StringComparison.Ordinal)) return false;

                // ValueType 必须等于 FieldType
                if (resolution.ValueType != finalSpec.FieldType) return false;

                // OwnerType 必须可读到该字段（消极合理性检查，防止 PathResolver
                // 把 owner 与 final field 错配）
                if (resolution.OwnerType == null) return false;
                var lookup = resolution.OwnerType.GetField(fi.Name,
                    BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.Instance | BindingFlags.Static |
                    BindingFlags.FlattenHierarchy);
                if (lookup == null) return false;

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 12.A: PathResolver 合法路径解析正确");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 20.2, 20.3**
        // Property 12.B — 非法路径必返回 false 且 error 非空
        //
        // 构造方式：取一个合法 Type 前缀（PathPrefix），再追加随机的
        // "__bogus_<random ascii>" 段名。前缀 __bogus_ 在 fixture 字段集合中不存在，
        // 因此最终段绝对不可能匹配到任何字段或属性。
        // ----------------------------------------------------------------
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(IllegalSegmentArbitrary) })]
        public Property TryResolve_IllegalLastSegment_ReturnsFalse_WithError(string bogusSegment)
        {
            return new Func<bool>(() =>
            {
                if (string.IsNullOrEmpty(bogusSegment)) return true;

                // 路径形如:JinguCheat.Overlay.Tests.PathResolverPropertyTests.StaticHost.__bogus_xxx
                string path = PathPrefix + "." + bogusSegment;
                var resolver = MakeResolver();

                bool ok = resolver.TryResolve(path, out var res, out var err);
                if (ok) return false;
                if (string.IsNullOrEmpty(err)) return false;

                // FailingExample 时便于调试:确保返回值是清空的 default 结构
                if (res.FinalMember != null) return false;

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 12.B: PathResolver 非法路径返回 false 且 error 非空");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 20.2, 20.3**
        // Property 12.C — 同一路径多次解析结果一致
        //
        // PathResolution 为 readonly struct,每次解析都是新实例,reference equality 不要求;
        // 但 IsStatic / ValueType / FinalMember.Name 三项必须每次完全一致 ——
        // 这反过来证明 ReflectionCache 的写入与多次读取不会产生抖动。
        // ----------------------------------------------------------------
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(LegalPathArbitrary) })]
        public Property TryResolve_SameLegalPath_StableAcrossRepeats(LegalPathSpec spec)
        {
            return new Func<bool>(() =>
            {
                if (spec == null || spec.Indexes == null || spec.Indexes.Length == 0) return true;

                var (path, _) = BuildLegalPath(spec.Indexes);
                var resolver = MakeResolver();

                // 重复 5 次,每次单独 TryResolve
                bool? isStatic = null;
                Type valueType = null;
                string memberName = null;

                for (int i = 0; i < 5; i++)
                {
                    if (!resolver.TryResolve(path, out var r, out var err)) return false;
                    if (err != null) return false;

                    string thisName = r.FinalMember?.Name;
                    if (thisName == null) return false;

                    if (isStatic == null)
                    {
                        isStatic = r.IsStatic;
                        valueType = r.ValueType;
                        memberName = thisName;
                    }
                    else
                    {
                        if (r.IsStatic != isStatic.Value) return false;
                        if (r.ValueType != valueType) return false;
                        if (!string.Equals(thisName, memberName, StringComparison.Ordinal)) return false;
                    }
                }
                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 12.C: PathResolver 同路径多次解析稳定");
        }
    }

    #region 数据模型

    /// <summary>
    /// 合法路径规格:Indexes 表示沿 FieldGraph 选字段的"指数序列",
    /// BuildLegalPath 会把它解释为具体路径字符串。
    /// 长度 1..4(段数,含静态首段;若中途已到叶子则自动停止)。
    /// </summary>
    public class LegalPathSpec
    {
        public int[] Indexes { get; set; }

        public override string ToString()
            => "Legal[" + string.Join(",", Indexes ?? Array.Empty<int>()) + "]";
    }

    #endregion

    #region FsCheck Arbitrary

    /// <summary>
    /// 合法路径生成器:Indexes 长度 1..4,每元素任意 int(BuildLegalPath 内部按 mod 取模)。
    /// 用 NormalizeChoice 模式而不是 Gen.Choose(0,k) 以增加 FsCheck 收敛多样性。
    /// </summary>
    public class LegalPathArbitrary
    {
        public static Arbitrary<LegalPathSpec> Specs()
        {
            var gen = from len in Gen.Choose(1, 4)
                      from idxs in Gen.ArrayOf(len, Arb.Generate<int>())
                      select new LegalPathSpec { Indexes = idxs };
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 非法段名生成器:形如 "__bogus_<3..12 个 ascii 字符>".
    /// "__bogus_" 前缀保证不会与 PrLevelA/B/C 或 StaticHost 上的任何字段重名。
    /// </summary>
    public class IllegalSegmentArbitrary
    {
        private static readonly char[] Letters =
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789".ToCharArray();

        public static Arbitrary<string> Names()
        {
            var seg = from n in Gen.Choose(3, 12)
                      from cs in Gen.ArrayOf(n, Gen.Elements(Letters))
                      select new string(cs);
            var gen = from s in seg select "__bogus_" + s;
            return Arb.From(gen);
        }
    }

    #endregion
}
