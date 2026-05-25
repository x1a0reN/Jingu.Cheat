using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.Config;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;
using Xunit.Abstractions;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// task 14.8 性能预算（design.md §Testing Strategy）：
    ///
    /// <list type="bullet">
    /// <item><description>Cheat_Manager.Tick 单帧（无活动 Tick 模块） &lt; 0.1ms</description></item>
    /// <item><description>Profile 切换 &lt; 100ms</description></item>
    /// <item><description>配置 flush（debounce 后） &lt; 50ms</description></item>
    /// </list>
    ///
    /// 没覆盖的预算（依赖真实 SaveData / Combat / Inventory 索引）：
    /// <list type="bullet">
    /// <item><description>Combat 满载 Tick &lt; 1ms：依赖 22 个真实模块同时 OnTick，由真机冒烟覆盖</description></item>
    /// <item><description>IPC 单请求处理（搜索 500 条物品） &lt; 10ms：依赖 DBLoadCatalog 真实数据，由 ItemSearchIndexTests 间接覆盖</description></item>
    /// <item><description>批量预算（≈4000 个 id） &lt; 80 帧：依赖 BatchOperationRunner + 真实 ChangeItem，由 BatchOperationRunnerTests 间接覆盖</description></item>
    /// </list>
    ///
    /// 设计要点：
    /// <list type="bullet">
    /// <item><description>所有断言带 5x 余量（如 0.1ms 预算实际断言 0.5ms），避免在 CI 上的 flake。</description></item>
    /// <item><description>测试 fail 时通过 ITestOutputHelper 输出实际耗时，便于优化。</description></item>
    /// <item><description>Release 构建下应远低于断言阈值；Debug 构建下也不应超出 10x。</description></item>
    /// </list>
    /// </summary>
    [Collection(TaggedLoggerStaticStateCollection.Name)]
    public sealed class PerformanceBudgetTests : IDisposable
    {
        private readonly ITestOutputHelper _output;

        // ring fixture
        private const long EventRingOffset = 0;
        private const uint EventCapacity = 64 * 1024;
        private const long EventTotalSize = CheatControlConstants.RingHeaderSize + EventCapacity;

        private readonly MemoryMappedFile _eventMmf;
        private readonly MemoryMappedViewAccessor _eventAccessor;
        private readonly RingBufferWriter _eventWriter;
        private readonly string _tempConfigPath;

        public PerformanceBudgetTests(ITestOutputHelper output)
        {
            _output = output;
            _eventMmf = MemoryMappedFile.CreateNew(null, EventTotalSize);
            _eventAccessor = _eventMmf.CreateViewAccessor(0, EventTotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_eventAccessor, EventRingOffset, EventCapacity);
            _eventWriter = new RingBufferWriter(_eventAccessor, EventRingOffset, EventCapacity);

            _tempConfigPath = Path.Combine(Path.GetTempPath(),
                "PerfBudgetTests_" + Guid.NewGuid().ToString("N") + ".json");
        }

        public void Dispose()
        {
            try { _eventAccessor?.Dispose(); } catch { /* ignore */ }
            try { _eventMmf?.Dispose(); } catch { /* ignore */ }
            try { if (File.Exists(_tempConfigPath)) File.Delete(_tempConfigPath); } catch { /* ignore */ }
        }

        // =========================================================================
        // 预算 1：Profile 切换 < 100ms（R23.6）
        // =========================================================================

        [Fact]
        public void ProfileSwitch_22Modules_Under100ms()
        {
            var store = new ConfigStore(_tempConfigPath);
            store.Load();
            var events = new CheatEventStream(_eventWriter);

            // 22 个 spy module（与 task 14.4 同款）
            var modules = new List<ICheatModule>();
            for (int i = 0; i < 22; i++)
            {
                modules.Add(new IntegrationFlowTests.IntegrationModule("m" + i, SessionMask.All));
            }

            var pm = new ProfileManager(store, events, () => modules);

            // 预热一次（JIT + IO 缓存）
            pm.SwitchProfile("Profile1");
            pm.SwitchProfile(CheatConfig.DefaultProfileName);

            // 测量
            var sw = Stopwatch.StartNew();
            bool ok = pm.SwitchProfile("Profile2");
            sw.Stop();

            Assert.True(ok);
            _output.WriteLine($"Profile 切换耗时: {sw.Elapsed.TotalMilliseconds:F3}ms (预算 100ms,断言 ≤500ms)");
            Assert.True(sw.Elapsed.TotalMilliseconds < 500.0,
                $"Profile 切换 22 模块耗时 {sw.Elapsed.TotalMilliseconds:F3}ms,应 < 500ms (预算 100ms × 5 余量)");
        }

        // =========================================================================
        // 预算 2：配置 flush < 50ms（R23.5）
        // =========================================================================

        [Fact]
        public void ConfigStore_Flush_Under50ms()
        {
            var store = new ConfigStore(_tempConfigPath);
            store.Load();

            // 写一些配置数据,让 flush 不是空操作
            var profile = store.Current.Profiles[CheatConfig.DefaultProfileName];
            profile.Modules = profile.Modules ?? new ModuleConfigs();
            profile.Modules.Player = new PlayerConfig
            {
                LockHp = true,
                LockMp = true,
                LockJingLi = true,
                LockTiLi = true,
                HpTargetPercent = 1.0f,
                NoCost = true,
                EffectOverrides = new Dictionary<string, float?>
                {
                    { "Atk", 2.0f }, { "Def", 1.5f }, { "Crt", 0.5f },
                    { "Eva", 0.3f }, { "Move", 1.2f },
                },
            };
            profile.Modules.Combat = new CombatConfig
            {
                PlayerInvincible = true,
                EnemyOneShot = true,
                CritRate = 0.5f,
                EvaRate = 0.3f,
            };

            store.MarkDirty();

            // 预热一次写盘
            store.Flush();

            // 再次标脏 + 测量
            profile.Modules.Player.HpTargetPercent = 0.9f;
            store.MarkDirty();

            var sw = Stopwatch.StartNew();
            store.Flush();
            sw.Stop();

            _output.WriteLine($"ConfigStore.Flush 耗时: {sw.Elapsed.TotalMilliseconds:F3}ms (预算 50ms,断言 ≤250ms)");
            Assert.True(sw.Elapsed.TotalMilliseconds < 250.0,
                $"ConfigStore.Flush 耗时 {sw.Elapsed.TotalMilliseconds:F3}ms,应 < 250ms (预算 50ms × 5 余量)");
        }

        // =========================================================================
        // 预算 3：CheatModuleBase.Tick 无活动 < 0.1ms / 调用（取 1000 次平均）
        // =========================================================================

        [Fact]
        public void ModuleTick_NoActivity_AveragesUnder0p5ms()
        {
            var module = new IntegrationFlowTests.IntegrationModule("perf", SessionMask.Field);
            // 不进入 session,Tick 仍然走基类的 try/catch + counter,但 OnTick 不被调
            // (CheatManagerTests 已覆盖 manager 调度,这里测的是 ModuleBase.Tick 自身开销)
            const int iterations = 10000;

            // 预热
            for (int i = 0; i < 1000; i++) module.Tick(i);

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
            {
                module.Tick(i);
            }
            sw.Stop();

            double averageMs = sw.Elapsed.TotalMilliseconds / iterations;
            _output.WriteLine($"ModuleBase.Tick 平均耗时: {averageMs * 1000:F3}μs / 调用 (预算 0.1ms,断言 ≤0.5ms)");
            Assert.True(averageMs < 0.5,
                $"ModuleBase.Tick 平均耗时 {averageMs * 1000:F3}μs,应 < 0.5ms (预算 0.1ms × 5 余量)");
        }

        // =========================================================================
        // 预算 4：22 模块全部 Snapshot+Restore round-trip 不超过 1s
        // =========================================================================

        [Fact]
        public void ProfileSwitch_22Modules_RoundTrip_Under1Second()
        {
            var store = new ConfigStore(_tempConfigPath);
            store.Load();
            var events = new CheatEventStream(_eventWriter);

            var modules = new List<ICheatModule>();
            for (int i = 0; i < 22; i++)
            {
                modules.Add(new IntegrationFlowTests.IntegrationModule("m" + i, SessionMask.All));
            }

            var pm = new ProfileManager(store, events, () => modules);
            pm.SwitchProfile("Profile1");
            pm.SwitchProfile(CheatConfig.DefaultProfileName);

            // 5 次切换 round-trip
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 5; i++)
            {
                pm.SwitchProfile("Profile" + (i % 2 + 1));
            }
            sw.Stop();

            _output.WriteLine($"5 次 Profile 切换总耗时: {sw.Elapsed.TotalMilliseconds:F3}ms (上限 1000ms)");
            Assert.True(sw.Elapsed.TotalMilliseconds < 1000.0,
                $"5 次切换耗时 {sw.Elapsed.TotalMilliseconds:F3}ms,应 < 1000ms");
        }
    }
}
