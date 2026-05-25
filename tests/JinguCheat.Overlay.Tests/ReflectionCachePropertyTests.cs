using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat.GameBridge;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// ReflectionCache 命中确定性属性测试。对应任务 2.6 / Property 4。
    ///
    /// 设计契约（design.md §Property 4 / requirements 24.2）：
    /// 对任意符号路径 P 与缓存状态 C：
    /// <list type="number">
    /// <item><description>P 有效 → <c>Cache.ResolveType(P)</c> 返回非 null，且与首次解析结果引用相等；</description></item>
    /// <item><description>P 无效 → 返回 null，<c>P ∈ KnownMissing</c>，且后续调用立即短路（不重新反射、不再走全程序集扫描）。</description></item>
    /// </list>
    ///
    /// 关于"二次调用 &lt; 100ns"：在 Windows 上 <see cref="Stopwatch"/> 分辨率约 100ns/tick，
    /// 单帧 dict 短路本身耗时约 1-2 ticks，但单点测量极易被 GC / JIT / 调度抖动抬到 µs 级。
    /// 因此本测试取多次测量的 <b>最小值</b>（min-of-N）逼近真实硬件下界，
    /// 并采用 <see cref="ShortCircuitUpperBoundNs"/> = 50µs 的宽松上界 + 与首次调用的比例对比作为短路证据。
    /// 这套断言相对一次性硬阈值更稳健且仍能捕获"短路失效"回归。
    /// </summary>
    public class ReflectionCachePropertyTests
    {
        // 短路调用允许的纳秒上界。50µs 既远小于一次跨程序集扫描的常见耗时（~1ms），
        // 又对 CI 机器的 GC/JIT 抖动留有安全裕度。
        private const long ShortCircuitUpperBoundNs = 50_000L;

        // 短路调用 vs 首次解析的最小加速比下界。
        // 命中 _knownMissing 的代价是一次 HashSet 查询；首次解析至少要遍历 AppDomain 全部程序集。
        // 把比值阈值放宽到 5x 以避免在极快的硬件 + 极快的"首次扫描"上误报，
        // 但仍足以表明"二次调用走了短路路径而不是再次扫描"。
        private const double MinSpeedupRatio = 5.0;

        // ----------------------------------------------------------------
        // 已知有效类型池（每项都能保证解析成功）。前 3 项命中 Type.GetType 直走 mscorlib；
        // 第 4 项需要扫描测试程序集；第 5 项触发"最后一个 . → +"的嵌套类回退路径。
        // ----------------------------------------------------------------
        internal static readonly string[] ValidTypeNames = new[]
        {
            typeof(string).FullName,                                  // System.String
            typeof(int).FullName,                                     // System.Int32
            typeof(System.Collections.Hashtable).FullName,            // mscorlib 中的非泛型集合
            typeof(ReflectionCacheOuter).FullName,                    // 测试程序集顶级类型
            typeof(ReflectionCacheOuter).FullName + ".Inner",         // 嵌套类型 → 触发 + 回退
        };

        // ----------------------------------------------------------------
        // **Validates: Requirements 24.2**
        // Property 4.A — 有效路径首次返回非 null，后续调用引用相等
        //
        // 对一组有效类型名按任意次序重复调用 ResolveType，每个 name 的所有返回值
        // 必须互为 ReferenceEquals 的同一 Type 实例。
        //
        // 注：CLR 本身保证 Type 单例性（Type.GetType("System.String") 始终返回同一实例），
        // 因此本属性同时校验了 (a) 缓存读路径不串号，(b) 多 name 交错调用不互相干扰。
        // ----------------------------------------------------------------
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(ReflectionCacheValidArbitrary) })]
        public Property ResolveType_ValidName_SubsequentCallsAreReferenceEqual(ValidNameSequence input)
        {
            return new Func<bool>(() =>
            {
                if (input == null || input.Indexes == null || input.Indexes.Length == 0) return true;

                var cache = new ReflectionCache();
                var firstSeen = new Dictionary<string, Type>(StringComparer.Ordinal);

                foreach (var idx in input.Indexes)
                {
                    var name = ValidTypeNames[idx];
                    var resolved = cache.ResolveType(name);
                    if (resolved == null) return false; // 有效池里的名字必须能解析到

                    if (firstSeen.TryGetValue(name, out var prev))
                    {
                        if (!ReferenceEquals(prev, resolved)) return false;
                    }
                    else
                    {
                        firstSeen[name] = resolved;
                    }
                }

                // 再追加一轮"全部重查"，校验交错执行后引用仍稳定
                foreach (var kv in firstSeen)
                {
                    var again = cache.ResolveType(kv.Key);
                    if (!ReferenceEquals(kv.Value, again)) return false;
                }

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 4.A: ReflectionCache 有效路径引用相等");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 24.2**
        // Property 4.B — 无效路径首次返回 null，后续调用 O(1) 短路
        //
        // 对一个明确不存在的符号：
        //   1) 首次返回 null；
        //   2) 已写入 KnownMissing；
        //   3) 后续若干次调用全部 null；
        //   4) 后续调用的最小耗时显著低于首次（短路）且在 50µs 上界内。
        //
        // 若 FsCheck 偶发生成了一个真的能解析到的字符串（理论极小概率），
        // 本测试退化为 "vacuous true"——直接返回 true 跳过该次迭代。
        // ----------------------------------------------------------------
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(ReflectionCacheInvalidArbitrary) })]
        public Property ResolveType_InvalidName_NullAndShortCircuits(string invalidName)
        {
            return new Func<bool>(() =>
            {
                if (string.IsNullOrEmpty(invalidName)) return true;

                var cache = new ReflectionCache();

                // 首次解析（包含跨程序集扫描），同时计时
                long t0 = Stopwatch.GetTimestamp();
                var first = cache.ResolveType(invalidName);
                long t1 = Stopwatch.GetTimestamp();
                long firstNs = TicksToNanoseconds(t1 - t0);

                if (first != null) return true; // 极小概率撞到真实类型，跳过此次

                // 1) 已写入 KnownMissing
                if (cache.IsAvailable(invalidName)) return false;

                // 2) 重复调用全部返回 null
                for (int i = 0; i < 5; i++)
                {
                    if (cache.ResolveType(invalidName) != null) return false;
                }

                // 3) min-of-N 短路耗时测量。重复 16 次取最小值，过滤掉 GC/JIT 抖动。
                long minSecondNs = long.MaxValue;
                const int iterations = 16;
                for (int i = 0; i < iterations; i++)
                {
                    long s0 = Stopwatch.GetTimestamp();
                    var r = cache.ResolveType(invalidName);
                    long s1 = Stopwatch.GetTimestamp();
                    if (r != null) return false;
                    long ns = TicksToNanoseconds(s1 - s0);
                    if (ns < minSecondNs) minSecondNs = ns;
                }

                // 短路上界（绝对值）
                if (minSecondNs > ShortCircuitUpperBoundNs) return false;

                // 短路相对加速（首次必须显著慢于 min-of-N 短路）。
                // 当首次本就极快（例如 Type.GetType 直接判负）时 firstNs 可能小到不显著，
                // 此时只要绝对上界达标即认为短路成立，跳过比例校验。
                if (firstNs >= ShortCircuitUpperBoundNs)
                {
                    if (minSecondNs > 0 && (double)firstNs / minSecondNs < MinSpeedupRatio)
                        return false;
                }

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 4.B: ReflectionCache 无效路径短路");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 24.2**
        // Property 4.C — 混合序列下的稳定映射
        //
        // 用任意顺序混合执行有效 + 无效符号查询：每个唯一符号在整段序列中
        // 必须始终映射到同一结果（同一 Type 引用 或 始终 null）。
        // 这条性质排除了"某次写入污染了其他符号的缓存项"的回归。
        // ----------------------------------------------------------------
        [Property(MaxTest = 200, Arbitrary = new[] { typeof(ReflectionCacheMixedArbitrary) })]
        public Property ResolveType_MixedSequence_StableMapping(MixedNameSequence input)
        {
            return new Func<bool>(() =>
            {
                if (input == null || input.Names == null || input.Names.Length == 0) return true;

                var cache = new ReflectionCache();
                var observed = new Dictionary<string, Type>(StringComparer.Ordinal);
                var seenNull = new HashSet<string>(StringComparer.Ordinal);

                foreach (var name in input.Names)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    var t = cache.ResolveType(name);

                    if (t == null)
                    {
                        // 该 name 一旦为 null，后续必须保持 null
                        if (observed.ContainsKey(name)) return false;
                        seenNull.Add(name);
                    }
                    else
                    {
                        // 该 name 一旦解析成功，后续必须始终是同一 Type 引用，且不能再为 null
                        if (seenNull.Contains(name)) return false;
                        if (observed.TryGetValue(name, out var prev))
                        {
                            if (!ReferenceEquals(prev, t)) return false;
                        }
                        else
                        {
                            observed[name] = t;
                        }
                    }
                }

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 4.C: ReflectionCache 混合序列稳定映射");
        }

        // ----------------------------------------------------------------
        // 辅助：Stopwatch 高分辨率时刻差转纳秒。
        // ----------------------------------------------------------------
        private static long TicksToNanoseconds(long ticks)
        {
            // 在常见 Windows 平台 Stopwatch.Frequency = 10_000_000 (100ns/tick)。
            // 用 long 算术防溢出：1e9 / Frequency 通常等于 100，但保留通用计算。
            return ticks * 1_000_000_000L / Stopwatch.Frequency;
        }
    }

    #region 数据模型

    /// <summary>有效名索引序列：从 <see cref="ReflectionCachePropertyTests.ValidTypeNames"/> 中按下标抽取。</summary>
    public class ValidNameSequence
    {
        public int[] Indexes { get; set; }
        public override string ToString() => $"Valid[{string.Join(",", Indexes ?? Array.Empty<int>())}]";
    }

    /// <summary>混合（有效 + 无效）名序列。</summary>
    public class MixedNameSequence
    {
        public string[] Names { get; set; }
        public override string ToString() => $"Mixed[len={Names?.Length ?? 0}]";
    }

    #endregion

    #region FsCheck Arbitrary

    /// <summary>
    /// 有效名序列生成器：长度 1..12 的下标数组（每个下标指向一个保证可解析的类型）。
    /// </summary>
    public class ReflectionCacheValidArbitrary
    {
        public static Arbitrary<ValidNameSequence> Sequences()
        {
            var maxIdx = ReflectionCachePropertyTests.ValidTypeNames.Length - 1;
            var gen = from len in Gen.Choose(1, 12)
                      from idxs in Gen.ArrayOf(len, Gen.Choose(0, maxIdx))
                      select new ValidNameSequence { Indexes = idxs };
            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 无效名生成器：构造形如 <c>__JinguGhost_NS_xxx.YYY</c> 的字符串。
    /// 双下划线 + Ghost 前缀几乎可以保证不与任何已加载程序集中的类型同名。
    /// </summary>
    public class ReflectionCacheInvalidArbitrary
    {
        private static readonly char[] Letters =
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789".ToCharArray();

        public static Arbitrary<string> InvalidNames()
        {
            var seg = from n in Gen.Choose(3, 10)
                      from cs in Gen.ArrayOf(n, Gen.Elements(Letters))
                      select new string(cs);

            var gen = from a in seg
                      from b in seg
                      select "__JinguGhost_NS_" + a + "." + b;

            return Arb.From(gen);
        }
    }

    /// <summary>
    /// 混合名序列生成器：从一个固定池里抽取（含已知有效类型与永远无效的 Ghost 名）。
    /// 长度 2..30，足以让 pigeonhole 让大部分名字至少出现 2 次以验证稳定映射。
    /// </summary>
    public class ReflectionCacheMixedArbitrary
    {
        private static readonly string[] Pool;

        static ReflectionCacheMixedArbitrary()
        {
            Pool = ReflectionCachePropertyTests.ValidTypeNames
                .Concat(new[]
                {
                    "__JinguGhost_Mix_NotARealType_A",
                    "__JinguGhost_Mix_NotARealType_B",
                    "__JinguGhost_Mix_NotARealType_C.Nested",
                    "__JinguGhost_Mix_NoSuch.SubType",
                })
                .ToArray();
        }

        public static Arbitrary<MixedNameSequence> Sequences()
        {
            int maxIdx = Pool.Length - 1;
            var gen = from len in Gen.Choose(2, 30)
                      from idxs in Gen.ArrayOf(len, Gen.Choose(0, maxIdx))
                      select new MixedNameSequence { Names = idxs.Select(i => Pool[i]).ToArray() };
            return Arb.From(gen);
        }
    }

    #endregion
}
