using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using FsCheck;
using FsCheck.Xunit;
using JinguCheat.Overlay.Cheat.Config;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// schemaVersion 单调迁移属性测试。对应任务 5.6 / Property 7。
    ///
    /// 设计契约（design.md §12.4 + §Property 7 + Requirements 23.7）：
    /// 对任意配置文件 raw 与版本号序列 v0 &lt; v1 &lt; ... &lt; currentVersion，
    /// <see cref="ConfigMigrator.Migrate"/> 调用每个 <c>MigrateVnToVn1</c> 恰好一次且按
    /// 版本号递增顺序，迁移后 <c>raw["schemaVersion"] == currentVersion</c>。
    ///
    /// 由于当前 <see cref="CheatConfig.CurrentSchemaVersion"/> = 1，迁移路径退化为
    /// 至多一步 (v0 → v1)。本测试已经把"调用顺序观察"基础设施写好，未来引入
    /// v2/v3 时只需补充终末断言即可，无需改动框架。
    ///
    /// 三条子性质：
    /// <list type="bullet">
    /// <item>7.A 覆盖范围内（startVersion ∈ [0, current]）：终态等于 current、
    /// 返回同一引用、非 null、含 schemaVersion 键。</item>
    /// <item>7.B 前向不兼容（startVersion &gt; current）：抛
    /// <see cref="InvalidOperationException"/>。</item>
    /// <item>7.C 单调性：迁移过程中对 <c>schemaVersion</c> 字段的写入序列严格非降，
    /// 终值等于 current；写入次数不超过 (current - startVersion + 1)。</item>
    /// </list>
    /// </summary>
    public class ConfigMigratorPropertyTests
    {
        // ----------------------------------------------------------------
        // **Validates: Requirements 23.7**
        // Property 7.A — 覆盖范围内的输入必然被迁移到 currentVersion
        // ----------------------------------------------------------------
        [Property(MaxTest = 50, Arbitrary = new[] { typeof(InRangeVersionArbitrary) })]
        public Property Migrate_FromAnyInRangeVersion_ReachesCurrent(int startVersion)
        {
            return new Func<bool>(() =>
            {
                if (startVersion < 0 || startVersion > CheatConfig.CurrentSchemaVersion)
                {
                    return false; // 生成器契约自检
                }

                var raw = new RecordingDict();
                raw["schemaVersion"] = (long)startVersion;
                raw["activeProfile"] = "default";
                raw["profiles"] = new Dictionary<string, object>
                {
                    { "default", new Dictionary<string, object>() }
                };
                // 清空"种子写入"留下的历史，仅观察 Migrate 内部行为
                raw.SchemaWrites.Clear();

                IDictionary<string, object> result = ConfigMigrator.Migrate(raw);

                // 7.A.1 返回非 null 且为同一引用（设计约定：原地修改）
                if (result == null) return false;
                if (!ReferenceEquals(result, raw)) return false;

                // 7.A.2 终态包含 schemaVersion 键且等于 currentVersion
                if (!raw.ContainsKey("schemaVersion")) return false;
                long final = ToLong(raw["schemaVersion"]);
                return final == CheatConfig.CurrentSchemaVersion;
            }).Invoke()
              .Label("Feature: cheat-features, Property 7.A: 覆盖范围内的 schemaVersion 必然被迁移到 currentVersion");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 23.7**
        // Property 7.B — 来源版本高于 current 时抛 InvalidOperationException
        // ----------------------------------------------------------------
        [Property(MaxTest = 50, Arbitrary = new[] { typeof(FutureVersionArbitrary) })]
        public Property Migrate_FromFutureVersion_Throws(int futureVersion)
        {
            return new Func<bool>(() =>
            {
                if (futureVersion <= CheatConfig.CurrentSchemaVersion)
                {
                    return false; // 生成器契约自检
                }

                var raw = new Dictionary<string, object>
                {
                    { "schemaVersion", (long)futureVersion },
                    { "activeProfile", "default" }
                };

                try
                {
                    ConfigMigrator.Migrate(raw);
                    return false; // 必须抛异常
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
                catch
                {
                    return false; // 其他异常类型不符合契约
                }
            }).Invoke()
              .Label("Feature: cheat-features, Property 7.B: schemaVersion > current 抛 InvalidOperationException");
        }

        // ----------------------------------------------------------------
        // **Validates: Requirements 23.7**
        // Property 7.C — 迁移过程中 schemaVersion 写入严格非降，终值等于 current
        //
        // 由 RecordingDict 拦截所有 IDictionary 索引器写入，按出现顺序记录每次
        // schemaVersion 的赋值。设计约定 MigrateVnToVn1 把版本号写为 (n+1)，
        // Migrate 末尾再强制写入一次目标版本，因此写入序列必须：
        //   - 严格非降
        //   - 长度 ≤ (current - startVersion + 1)（每步至多写一次 + 终态强制写一次）
        //   - 末元素等于 currentVersion
        // ----------------------------------------------------------------
        [Property(MaxTest = 50, Arbitrary = new[] { typeof(InRangeVersionArbitrary) })]
        public Property Migrate_RecordsMonotonicSchemaVersionWrites(int startVersion)
        {
            return new Func<bool>(() =>
            {
                if (startVersion < 0 || startVersion > CheatConfig.CurrentSchemaVersion)
                {
                    return false; // 生成器契约自检
                }

                var raw = new RecordingDict();
                raw["schemaVersion"] = (long)startVersion;
                raw["activeProfile"] = "default";
                raw["profiles"] = new Dictionary<string, object>
                {
                    { "default", new Dictionary<string, object>() }
                };
                // 清掉 seed 写入历史，仅观察 Migrate 内部对 schemaVersion 的写入
                raw.SchemaWrites.Clear();

                ConfigMigrator.Migrate(raw);

                var writes = raw.SchemaWrites;

                // 7.C.1 单调性：严格非降
                for (int i = 1; i < writes.Count; i++)
                {
                    if (writes[i] < writes[i - 1]) return false;
                }

                // 7.C.2 步数上限：每个 v→v+1 至多写一次 + 终态强制写一次
                int expectedSteps = CheatConfig.CurrentSchemaVersion - startVersion;
                int maxWrites = expectedSteps + 1;
                if (writes.Count > maxWrites) return false;

                // 7.C.3 startVersion < current 时至少有一次写入（迁移真正发生过）
                if (startVersion < CheatConfig.CurrentSchemaVersion && writes.Count == 0) return false;

                // 7.C.4 startVersion == current 时仅有终态强制写一次
                if (startVersion == CheatConfig.CurrentSchemaVersion && writes.Count != 1) return false;

                // 7.C.5 写入序列每个值必须在 (startVersion, current] 区间，
                //       即每次写入都把版本号往前推进；末值等于 current
                if (writes.Count > 0)
                {
                    foreach (var v in writes)
                    {
                        if (v <= startVersion && startVersion < CheatConfig.CurrentSchemaVersion) return false;
                        if (v > CheatConfig.CurrentSchemaVersion) return false;
                    }
                    if (writes[writes.Count - 1] != CheatConfig.CurrentSchemaVersion) return false;
                }

                return true;
            }).Invoke()
              .Label("Feature: cheat-features, Property 7.C: schemaVersion 写入序列单调非降且终态等于 currentVersion");
        }

        // ----------------------------------------------------------------
        // 单元 anchor：与 Property 7.A/7.C 互为最小覆盖断言，方便回归时定位失败点。
        // ----------------------------------------------------------------
        [Fact]
        public void Migrate_FromZero_RecordsMonotonicWrites()
        {
            var raw = new RecordingDict();
            raw["schemaVersion"] = 0L;
            raw["activeProfile"] = "default";
            raw.SchemaWrites.Clear();

            ConfigMigrator.Migrate(raw);

            // v0 → v1：MigrateV0ToV1 写一次 1，终态再强制写一次 1
            Assert.NotEmpty(raw.SchemaWrites);
            Assert.Equal(CheatConfig.CurrentSchemaVersion, (int)raw.SchemaWrites[raw.SchemaWrites.Count - 1]);
            // 严格非降
            for (int i = 1; i < raw.SchemaWrites.Count; i++)
            {
                Assert.True(raw.SchemaWrites[i] >= raw.SchemaWrites[i - 1]);
            }
        }

        // ---- helpers --------------------------------------------------------

        private static long ToLong(object value)
        {
            switch (value)
            {
                case long l: return l;
                case int i: return i;
                case double d: return (long)d;
                case float f: return (long)f;
                case string s: return long.Parse(s, CultureInfo.InvariantCulture);
                default: return Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }
        }
    }

    #region 写入观察包装

    /// <summary>
    /// <see cref="IDictionary{TKey,TValue}"/> 的只读包装实现，行为与
    /// <see cref="Dictionary{TKey,TValue}"/> 等价，但拦截索引器写入以记录每次对
    /// <c>schemaVersion</c> 字段的赋值历史。
    ///
    /// 选择"完整接口实现"而非"继承 Dictionary 后 new indexer"是因为：
    /// <see cref="Dictionary{TKey,TValue}"/> 的索引器并非 virtual，调用方通过
    /// <see cref="IDictionary{TKey,TValue}"/> 接口写入时不会经过 <c>new</c> 重写的成员，
    /// 而 <see cref="ConfigMigrator.Migrate"/> 的形参恰好是 <see cref="IDictionary{TKey,TValue}"/>。
    /// </summary>
    internal sealed class RecordingDict : IDictionary<string, object>
    {
        private readonly Dictionary<string, object> _inner = new Dictionary<string, object>();

        /// <summary>对 <c>schemaVersion</c> 键的所有写入按顺序追加。</summary>
        public List<long> SchemaWrites { get; } = new List<long>();

        public object this[string key]
        {
            get => _inner[key];
            set
            {
                if (string.Equals(key, "schemaVersion", StringComparison.Ordinal) && value != null)
                {
                    SchemaWrites.Add(ConvertToLong(value));
                }
                _inner[key] = value;
            }
        }

        public ICollection<string> Keys => _inner.Keys;
        public ICollection<object> Values => _inner.Values;
        public int Count => _inner.Count;
        public bool IsReadOnly => false;

        public void Add(string key, object value)
        {
            if (string.Equals(key, "schemaVersion", StringComparison.Ordinal) && value != null)
            {
                SchemaWrites.Add(ConvertToLong(value));
            }
            _inner.Add(key, value);
        }

        public void Add(KeyValuePair<string, object> item) => Add(item.Key, item.Value);

        public void Clear()
        {
            _inner.Clear();
            SchemaWrites.Clear();
        }

        public bool Contains(KeyValuePair<string, object> item)
            => ((ICollection<KeyValuePair<string, object>>)_inner).Contains(item);

        public bool ContainsKey(string key) => _inner.ContainsKey(key);

        public void CopyTo(KeyValuePair<string, object>[] array, int arrayIndex)
            => ((ICollection<KeyValuePair<string, object>>)_inner).CopyTo(array, arrayIndex);

        public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _inner.GetEnumerator();

        public bool Remove(string key) => _inner.Remove(key);

        public bool Remove(KeyValuePair<string, object> item)
            => ((ICollection<KeyValuePair<string, object>>)_inner).Remove(item);

        public bool TryGetValue(string key, out object value) => _inner.TryGetValue(key, out value);

        IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable)_inner).GetEnumerator();

        private static long ConvertToLong(object v)
        {
            switch (v)
            {
                case long l: return l;
                case int i: return i;
                case double d: return (long)d;
                case float f: return (long)f;
                case string s: return long.Parse(s, CultureInfo.InvariantCulture);
                default: return Convert.ToInt64(v, CultureInfo.InvariantCulture);
            }
        }
    }

    #endregion

    #region FsCheck Arbitrary

    /// <summary>
    /// 生成 <c>[0, CheatConfig.CurrentSchemaVersion]</c> 区间内的整数，
    /// 用于 Property 7.A / 7.C 的覆盖范围。
    /// </summary>
    public static class InRangeVersionArbitrary
    {
        public static Arbitrary<int> Versions()
        {
            return Arb.From(Gen.Choose(0, CheatConfig.CurrentSchemaVersion));
        }
    }

    /// <summary>
    /// 生成 <c>(CheatConfig.CurrentSchemaVersion, +∞)</c> 区间内的整数，
    /// 用于 Property 7.B：来源版本高于当前版本时必须抛异常。
    /// </summary>
    public static class FutureVersionArbitrary
    {
        public static Arbitrary<int> Versions()
        {
            return Arb.From(Gen.Choose(CheatConfig.CurrentSchemaVersion + 1, int.MaxValue));
        }
    }

    #endregion
}
