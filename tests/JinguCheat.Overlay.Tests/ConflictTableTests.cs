using System;
using System.Collections.Generic;
using System.Linq;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.Config;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// <see cref="ConflictTable"/> 单元测试。覆盖 tasks.md 7.3 与 R24.9 的全部契约：
    /// <list type="bullet">
    /// <item><description><see cref="ConflictTable.Pairs"/> 内容固定 3 对，与 design.md §冲突功能提示一致。</description></item>
    /// <item><description><see cref="ConflictTable.IsEnabled"/> 在每个键上正确反映 ProfileConfig。</description></item>
    /// <item><description><see cref="ConflictTable.EvaluateConflicts"/> 仅当两个键都启用时才命中。</description></item>
    /// <item><description><see cref="ConflictTable.ConflictPair.FormatToastText"/> 与 R24.9 文案一致。</description></item>
    /// <item><description><see cref="ConflictTable.ConflictPair.Equals"/> 仅以 (KeyA, KeyB) 判定相等。</description></item>
    /// </list>
    /// </summary>
    public sealed class ConflictTableTests
    {
        // ---- 静态 schema ---------------------------------------------------

        [Fact]
        public void Pairs_ContainsExactlyThreeConflicts_FromDesignDoc()
        {
            // design.md §冲突功能提示固化了 3 对：
            //   (player.lockHp, combat.playerInvincible)
            //   (player.lockMp, combat.infiniteMp)
            //   (time.skipBehaviorCost, time.infiniteTiLi)
            Assert.Equal(3, ConflictTable.Pairs.Count);

            var keys = ConflictTable.Pairs.Select(p => Tuple.Create(p.KeyA, p.KeyB)).ToArray();
            Assert.Contains(Tuple.Create("player.lockHp", "combat.playerInvincible"), keys);
            Assert.Contains(Tuple.Create("player.lockMp", "combat.infiniteMp"), keys);
            Assert.Contains(Tuple.Create("time.skipBehaviorCost", "time.infiniteTiLi"), keys);
        }

        [Fact]
        public void Pairs_DisplayNames_AreChineseAndNonEmpty()
        {
            // 显示名是 toast 文案的一部分，不能是空串。
            foreach (var pair in ConflictTable.Pairs)
            {
                Assert.False(string.IsNullOrWhiteSpace(pair.DisplayA), "DisplayA 不能为空: " + pair);
                Assert.False(string.IsNullOrWhiteSpace(pair.DisplayB), "DisplayB 不能为空: " + pair);
            }
        }

        [Fact]
        public void FormatToastText_MatchesR24_9Wording()
        {
            // R24.9 规定 "功能 A 与 功能 B 重复，建议关闭其中一个"
            var pair = ConflictTable.Pairs.First(p => p.KeyA == "player.lockHp");
            Assert.Equal("功能 锁血 与 玩家无敌 重复，建议关闭其中一个", pair.FormatToastText());
        }

        [Fact]
        public void ConflictPair_EqualityIgnoresDisplayNames()
        {
            // 相等性以稳定键身份为准，文案漂移不应破坏 HashSet 的差集语义。
            var a = new ConflictTable.ConflictPair("a", "b", "x", "y");
            var b = new ConflictTable.ConflictPair("a", "b", "different-x", "different-y");
            Assert.Equal(a, b);
            Assert.Equal(a.GetHashCode(), b.GetHashCode());

            var c = new ConflictTable.ConflictPair("a", "c", "x", "y");
            Assert.NotEqual(a, c);
        }

        [Fact]
        public void ConflictPair_Constructor_RejectsNullOrEmpty()
        {
            Assert.Throws<ArgumentNullException>(() => new ConflictTable.ConflictPair("", "b", "x", "y"));
            Assert.Throws<ArgumentNullException>(() => new ConflictTable.ConflictPair("a", null, "x", "y"));
            Assert.Throws<ArgumentNullException>(() => new ConflictTable.ConflictPair("a", "b", "", "y"));
            Assert.Throws<ArgumentNullException>(() => new ConflictTable.ConflictPair("a", "b", "x", null));
        }

        // ---- IsEnabled -----------------------------------------------------

        [Fact]
        public void IsEnabled_NullProfile_ReturnsFalse()
        {
            Assert.False(ConflictTable.IsEnabled(null, "player.lockHp"));
        }

        [Fact]
        public void IsEnabled_EmptyKey_ReturnsFalse()
        {
            Assert.False(ConflictTable.IsEnabled(new ProfileConfig(), null));
            Assert.False(ConflictTable.IsEnabled(new ProfileConfig(), ""));
        }

        [Fact]
        public void IsEnabled_UnknownKey_ReturnsFalse()
        {
            // 未识别的键不抛异常，让 schema 漂移退化为软失败。
            Assert.False(ConflictTable.IsEnabled(new ProfileConfig(), "totally.unknown"));
        }

        [Theory]
        [InlineData("player.lockHp")]
        [InlineData("player.lockMp")]
        [InlineData("combat.playerInvincible")]
        [InlineData("combat.infiniteMp")]
        [InlineData("time.skipBehaviorCost")]
        [InlineData("time.infiniteTiLi")]
        public void IsEnabled_DefaultProfile_AllKeysFalse(string key)
        {
            // 全部默认配置都是 false，避免新装用户被误弹冲突 toast。
            Assert.False(ConflictTable.IsEnabled(new ProfileConfig(), key));
        }

        [Fact]
        public void IsEnabled_PlayerLockHp_ReadsLockHpField()
        {
            var profile = new ProfileConfig();
            profile.Modules.Player.LockHp = true;
            Assert.True(ConflictTable.IsEnabled(profile, "player.lockHp"));
            Assert.False(ConflictTable.IsEnabled(profile, "player.lockMp"));
        }

        [Fact]
        public void IsEnabled_CombatPlayerInvincible_ReadsCombatField()
        {
            var profile = new ProfileConfig();
            profile.Modules.Combat.PlayerInvincible = true;
            Assert.True(ConflictTable.IsEnabled(profile, "combat.playerInvincible"));
            Assert.False(ConflictTable.IsEnabled(profile, "combat.infiniteMp"));
        }

        [Fact]
        public void IsEnabled_TimeSkipBehaviorCost_ReadsTimeField()
        {
            var profile = new ProfileConfig();
            profile.Modules.Time.SkipBehaviorCost = true;
            Assert.True(ConflictTable.IsEnabled(profile, "time.skipBehaviorCost"));
            Assert.False(ConflictTable.IsEnabled(profile, "time.infiniteTiLi"));
        }

        [Fact]
        public void IsEnabled_NullModulesNode_ReturnsFalse()
        {
            // 边角：Modules 整体为 null（理论上不该发生，但 IsEnabled 必须软失败）。
            var profile = new ProfileConfig { Modules = null };
            Assert.False(ConflictTable.IsEnabled(profile, "player.lockHp"));
        }

        // ---- EvaluateConflicts ---------------------------------------------

        [Fact]
        public void EvaluateConflicts_NullProfile_ReturnsEmpty()
        {
            var hits = ConflictTable.EvaluateConflicts(null);
            Assert.NotNull(hits);
            Assert.Empty(hits);
        }

        [Fact]
        public void EvaluateConflicts_DefaultProfile_NoHits()
        {
            var hits = ConflictTable.EvaluateConflicts(new ProfileConfig());
            Assert.Empty(hits);
        }

        [Fact]
        public void EvaluateConflicts_OnlyOneSideEnabled_NoHits()
        {
            // 锁血开但无敌没开 → 不算冲突。
            var profile = new ProfileConfig();
            profile.Modules.Player.LockHp = true;
            Assert.Empty(ConflictTable.EvaluateConflicts(profile));

            // 反过来：无敌开但锁血没开 → 也不算冲突。
            var profile2 = new ProfileConfig();
            profile2.Modules.Combat.PlayerInvincible = true;
            Assert.Empty(ConflictTable.EvaluateConflicts(profile2));
        }

        [Fact]
        public void EvaluateConflicts_BothSidesEnabled_HitsThePair()
        {
            var profile = new ProfileConfig();
            profile.Modules.Player.LockHp = true;
            profile.Modules.Combat.PlayerInvincible = true;

            var hits = ConflictTable.EvaluateConflicts(profile);
            Assert.Single(hits);
            Assert.Equal("player.lockHp", hits[0].KeyA);
            Assert.Equal("combat.playerInvincible", hits[0].KeyB);
        }

        [Fact]
        public void EvaluateConflicts_AllThreePairsEnabled_ReturnsAllInDeclaredOrder()
        {
            var profile = new ProfileConfig();
            profile.Modules.Player.LockHp = true;
            profile.Modules.Player.LockMp = true;
            profile.Modules.Combat.PlayerInvincible = true;
            profile.Modules.Combat.InfiniteMp = true;
            profile.Modules.Time.SkipBehaviorCost = true;
            profile.Modules.Time.InfiniteTiLi = true;

            var hits = ConflictTable.EvaluateConflicts(profile);
            Assert.Equal(3, hits.Count);
            // 顺序与 Pairs 一致 —— 调用方可以依赖此顺序做边沿差集。
            Assert.Equal(ConflictTable.Pairs.Select(p => p.KeyA).ToArray(),
                         hits.Select(h => h.KeyA).ToArray());
        }

        [Fact]
        public void EvaluateConflicts_ResultIsReadOnlyAndStable()
        {
            // 多次评估同一份 profile 应得到逐对相等的结果（但不要求引用相同）。
            var profile = new ProfileConfig();
            profile.Modules.Time.SkipBehaviorCost = true;
            profile.Modules.Time.InfiniteTiLi = true;

            var first = ConflictTable.EvaluateConflicts(profile);
            var second = ConflictTable.EvaluateConflicts(profile);

            Assert.Equal(first.Count, second.Count);
            for (int i = 0; i < first.Count; i++)
            {
                Assert.Equal(first[i], second[i]);
            }

            // IReadOnlyList<ConflictPair> 在运行期被强转回 List 可能存在风险，
            // 这里仅验证：把结果塞回 HashSet 不抛、不丢条目。
            var set = new HashSet<ConflictTable.ConflictPair>(first);
            Assert.Equal(first.Count, set.Count);
        }
    }
}
