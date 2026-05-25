using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Text;
using JinguCheat.Overlay.Cheat;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// QuickBar 任务 8.3 单元测试。覆盖 design.md §13.3 与 R22.5 / R22.6:
    /// <list type="bullet">
    /// <item><description>RegisterDefaultActions 把 12 个 quickbar.slotN 注册到 HotkeyProfile,默认键位为 Alpha1..Alpha9 / Alpha0 / Minus / Equals。</description></item>
    /// <item><description>BindSlot + 短按 KeyDown / KeyUp → 调用绑定动作的 Handler 一次。</description></item>
    /// <item><description>按住 ≥ 1 秒 → Tick 推送 quickbar-edit 事件,并抑制随后的 KeyUp 短按。</description></item>
    /// <item><description>QuickBar 仅在 SessionState.Combat 下激活;Field / Menu / Boot / Minigame 一律静默。</description></item>
    /// <item><description>切出 Combat 时 Tick 自动清空所有按住状态,避免悬空 _isPressed。</description></item>
    /// <item><description>静态键名映射:1..9 → Alpha1..Alpha9;10 → Alpha0;11 → Minus;12 → Equals。</description></item>
    /// </list>
    /// </summary>
    public sealed class QuickBarTests : IDisposable
    {
        // ---- 事件流装配:与 HotkeyRecordingTests 同款"匿名 MMF + mini ring" -------

        private const long RingOffset = 0;
        private const uint Capacity = 4096;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;
        private readonly RingBufferReader _reader;
        private readonly RingBufferWriter _writer;
        private readonly CheatEventStream _events;

        private SessionState _state = SessionState.Combat;

        public QuickBarTests()
        {
            _mmf = MemoryMappedFile.CreateNew(null, TotalSize);
            _acc = _mmf.CreateViewAccessor(0, TotalSize, MemoryMappedFileAccess.ReadWrite);
            RingBufferLayout.WriteHeader(_acc, RingOffset, Capacity);

            _reader = new RingBufferReader(_acc, RingOffset, Capacity);
            _writer = new RingBufferWriter(_acc, RingOffset, Capacity);
            _events = new CheatEventStream(_writer);
        }

        public void Dispose()
        {
            try { _acc?.Dispose(); } catch { /* ignore */ }
            try { _mmf?.Dispose(); } catch { /* ignore */ }
        }

        // ---- helpers ------------------------------------------------------

        private QuickBar NewQuickBar(HotkeyProfile profile = null)
        {
            profile = profile ?? new HotkeyProfile(() => true);
            return new QuickBar(profile, _events, () => _state);
        }

        private string DequeueEventJson()
        {
            Assert.True(_reader.TryDequeue(out var frame), "期望事件 ring 中有一帧");
            uint length = BitConverter.ToUInt32(frame, 0);
            int bodyLen = (int)(length - CheatControlConstants.FrameHeaderSize);
            return Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
        }

        // ---- 静态键名映射 -------------------------------------------------

        [Theory]
        [InlineData(1, "Alpha1")]
        [InlineData(2, "Alpha2")]
        [InlineData(9, "Alpha9")]
        [InlineData(10, "Alpha0")]
        [InlineData(11, "Minus")]
        [InlineData(12, "Equals")]
        public void GetKeyNameForSlot_MapsAllTwelveSlotsCorrectly(int slot, string expected)
        {
            Assert.Equal(expected, QuickBar.GetKeyNameForSlot(slot));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(13)]
        [InlineData(100)]
        public void GetKeyNameForSlot_OutOfRange_ReturnsNull(int slot)
        {
            Assert.Null(QuickBar.GetKeyNameForSlot(slot));
        }

        [Theory]
        [InlineData("Alpha1", 1)]
        [InlineData("alpha9", 9)]   // 大小写不敏感
        [InlineData("ALPHA0", 10)]
        [InlineData("Minus", 11)]
        [InlineData("equals", 12)]
        public void GetSlotForKeyName_IsCaseInsensitive(string keyName, int expected)
        {
            Assert.Equal(expected, QuickBar.GetSlotForKeyName(keyName));
        }

        [Theory]
        [InlineData("F1")]
        [InlineData("Home")]
        [InlineData("")]
        [InlineData(null)]
        public void GetSlotForKeyName_NonQuickbarKey_ReturnsZero(string keyName)
        {
            Assert.Equal(0, QuickBar.GetSlotForKeyName(keyName));
        }

        // ---- 构造校验 -----------------------------------------------------

        [Fact]
        public void Constructor_NullArguments_Throws()
        {
            var profile = new HotkeyProfile(() => true);
            Assert.Throws<ArgumentNullException>(() => new QuickBar(null, _events, () => SessionState.Combat));
            Assert.Throws<ArgumentNullException>(() => new QuickBar(profile, null, () => SessionState.Combat));
            Assert.Throws<ArgumentNullException>(() => new QuickBar(profile, _events, null));
        }

        // ---- RegisterDefaultActions ---------------------------------------

        [Fact]
        public void RegisterDefaultActions_RegistersAllTwelveVirtualActions()
        {
            var profile = new HotkeyProfile(() => true);
            var qb = NewQuickBar(profile);

            qb.RegisterDefaultActions();

            for (int slot = QuickBar.MinSlot; slot <= QuickBar.MaxSlot; slot++)
            {
                var act = profile.GetAction(QuickBar.VirtualActionId(slot));
                Assert.NotNull(act);
                Assert.Equal(QuickBar.GetKeyNameForSlot(slot), act.DefaultKey);
                Assert.Equal("None", act.Modifiers);
            }
        }

        [Fact]
        public void RegisterDefaultActions_IsIdempotent_AndPreservesUserRebindings()
        {
            var profile = new HotkeyProfile(() => true);
            var qb = NewQuickBar(profile);

            qb.RegisterDefaultActions();
            // 模拟用户把 slot1 的物理键改成 F12
            profile.Rebind(QuickBar.VirtualActionId(1), "F12", "None");

            // 再次调用不应覆盖用户重绑
            qb.RegisterDefaultActions();

            Assert.Equal("F12", profile.GetAction(QuickBar.VirtualActionId(1)).CurrentKey);
        }

        // ---- BindSlot -----------------------------------------------------

        [Fact]
        public void BindSlot_StoresAndRetrievesBinding()
        {
            var qb = NewQuickBar();
            Assert.True(qb.BindSlot(3, "player.toggleLockHp"));
            Assert.Equal("player.toggleLockHp", qb.GetBinding(3));
        }

        [Fact]
        public void BindSlot_NullOrEmpty_ClearsBinding()
        {
            var qb = NewQuickBar();
            qb.BindSlot(3, "foo");
            Assert.True(qb.BindSlot(3, null));
            Assert.Null(qb.GetBinding(3));

            qb.BindSlot(3, "foo");
            Assert.True(qb.BindSlot(3, ""));
            Assert.Null(qb.GetBinding(3));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(13)]
        [InlineData(-1)]
        public void BindSlot_OutOfRange_ReturnsFalse(int slot)
        {
            var qb = NewQuickBar();
            Assert.False(qb.BindSlot(slot, "x"));
            Assert.Null(qb.GetBinding(slot));
        }

        // ---- 短按派发 -----------------------------------------------------

        [Fact]
        public void OnKeyDown_ThenOnKeyUp_InvokesBoundActionHandler()
        {
            var profile = new HotkeyProfile(() => true);
            int hits = 0;
            profile.Register(new HotkeyAction("player.toggleLockHp", "", "F1", "None", () => hits++));
            var qb = NewQuickBar(profile);
            qb.BindSlot(1, "player.toggleLockHp");

            Assert.True(qb.OnKeyDown(1, 0));
            Assert.True(qb.IsSlotPressed(1));

            Assert.True(qb.OnKeyUp(1, 100));   // 100ms 远小于 1 秒长按阈值
            Assert.False(qb.IsSlotPressed(1));
            Assert.Equal(1, hits);
            // 短按不应推 quickbar-edit
            Assert.False(_reader.TryDequeue(out _));
        }

        [Fact]
        public void OnKeyUp_UnboundSlot_ReturnsFalse_NoCrash()
        {
            var qb = NewQuickBar();
            Assert.True(qb.OnKeyDown(2, 0));
            Assert.False(qb.OnKeyUp(2, 100));
            Assert.False(qb.IsSlotPressed(2));
        }

        [Fact]
        public void OnKeyUp_WithoutKeyDown_ReturnsFalse()
        {
            var profile = new HotkeyProfile(() => true);
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));
            var qb = NewQuickBar(profile);
            qb.BindSlot(1, "a");

            Assert.False(qb.OnKeyUp(1, 100));
            Assert.Equal(0, hits);
        }

        [Fact]
        public void OnKeyDown_RepeatedWhileHeld_IsIdempotent()
        {
            var qb = NewQuickBar();
            Assert.True(qb.OnKeyDown(1, 0));
            // 再次 KeyDown 不应重置按下时间(防御 InputSystem 可能的重复事件)
            Assert.True(qb.OnKeyDown(1, 500));
            Assert.True(qb.IsSlotPressed(1));

            // 经过 600ms,从首次 KeyDown 起还差 400ms 到长按阈值
            qb.Tick(600);
            Assert.False(qb.HasLongPressFired(1));

            // 经过 1000ms 后长按应已触发
            qb.Tick(1000);
            Assert.True(qb.HasLongPressFired(1));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(13)]
        [InlineData(-5)]
        public void OnKeyDown_OutOfRangeSlot_ReturnsFalse(int slot)
        {
            var qb = NewQuickBar();
            Assert.False(qb.OnKeyDown(slot, 0));
            Assert.False(qb.OnKeyUp(slot, 100));
        }

        // ---- 长按 ---------------------------------------------------------

        [Fact]
        public void Tick_LongPressBeyondThreshold_PushesQuickbarEditEvent()
        {
            var qb = NewQuickBar();
            qb.BindSlot(5, "any.action");

            qb.OnKeyDown(5, 0);
            // 999ms 还没到阈值
            qb.Tick(999);
            Assert.False(qb.HasLongPressFired(5));
            Assert.False(_reader.TryDequeue(out _));

            // 1000ms 触发长按
            qb.Tick(1000);
            Assert.True(qb.HasLongPressFired(5));

            string json = DequeueEventJson();
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicQuickbarEdit + "\"", json);
            Assert.Contains("\"slot\":5", json);
        }

        [Fact]
        public void Tick_LongPressFiresOnlyOncePerHold()
        {
            var qb = NewQuickBar();
            qb.OnKeyDown(1, 0);

            qb.Tick(1000);
            Assert.True(qb.HasLongPressFired(1));
            Assert.True(_reader.TryDequeue(out _));   // 第一次推送

            // 后续 Tick 不应重复推送
            qb.Tick(1500);
            qb.Tick(2000);
            Assert.False(_reader.TryDequeue(out _));
        }

        [Fact]
        public void OnKeyUp_AfterLongPress_DoesNotInvokeBoundAction()
        {
            var profile = new HotkeyProfile(() => true);
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));
            var qb = NewQuickBar(profile);
            qb.BindSlot(1, "a");

            qb.OnKeyDown(1, 0);
            qb.Tick(1000);   // 触发长按
            Assert.True(qb.HasLongPressFired(1));

            // KeyUp 应被长按抑制,不再调短按 Handler
            Assert.False(qb.OnKeyUp(1, 1500));
            Assert.Equal(0, hits);
            Assert.False(qb.IsSlotPressed(1));
        }

        [Fact]
        public void Tick_MultipleSlotsHeldSimultaneously_PushesAllAtThreshold()
        {
            var qb = NewQuickBar();
            qb.OnKeyDown(1, 0);
            qb.OnKeyDown(7, 100);
            qb.OnKeyDown(12, 200);

            // t = 1100:slot1 已超阈值(差 100ms),slot7 还差 0ms 才到,slot12 还有 100ms
            qb.Tick(1100);

            // slot1 与 slot7 同时触发(7 起始 100,1100-100 = 1000)
            string j1 = DequeueEventJson();
            string j2 = DequeueEventJson();
            Assert.False(_reader.TryDequeue(out _));   // slot12 还没到

            var combined = j1 + "|" + j2;
            Assert.Contains("\"slot\":1", combined);
            Assert.Contains("\"slot\":7", combined);

            // 再过到 1200ms,slot12 也到阈值
            qb.Tick(1200);
            string j3 = DequeueEventJson();
            Assert.Contains("\"slot\":12", j3);
        }

        // ---- Combat 状态闸门 ---------------------------------------------

        [Theory]
        [InlineData(SessionState.Boot)]
        [InlineData(SessionState.Menu)]
        [InlineData(SessionState.Field)]
        [InlineData(SessionState.Minigame)]
        public void OnKeyDown_OutsideCombat_IsRejected(SessionState state)
        {
            _state = state;
            var profile = new HotkeyProfile(() => true);
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));
            var qb = NewQuickBar(profile);
            qb.BindSlot(1, "a");

            Assert.False(qb.OnKeyDown(1, 0));
            Assert.False(qb.IsSlotPressed(1));
            Assert.False(qb.OnKeyUp(1, 100));
            Assert.Equal(0, hits);
        }

        [Fact]
        public void Tick_TransitionOutOfCombat_ResetsAllPressedSlots()
        {
            var qb = NewQuickBar();
            qb.OnKeyDown(1, 0);
            qb.OnKeyDown(7, 100);
            Assert.True(qb.IsAnyPressed);

            // 切出战斗,Tick 应清空所有状态
            _state = SessionState.Field;
            qb.Tick(500);

            Assert.False(qb.IsAnyPressed);
            Assert.False(qb.IsSlotPressed(1));
            Assert.False(qb.IsSlotPressed(7));
        }

        [Fact]
        public void Tick_OutsideCombat_DoesNotPushLongPressEvent()
        {
            var qb = NewQuickBar();
            qb.OnKeyDown(1, 0);

            // 切到 Field;即便时间已过阈值也不应推送
            _state = SessionState.Field;
            qb.Tick(2000);

            Assert.False(_reader.TryDequeue(out _));
            Assert.False(qb.HasLongPressFired(1));
        }

        [Fact]
        public void StateProviderThrows_TreatedAsNonCombat()
        {
            var profile = new HotkeyProfile(() => true);
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));
            var qb = new QuickBar(profile, _events,
                () => throw new InvalidOperationException("provider broken"));
            qb.BindSlot(1, "a");

            // 探针抛异常应被吞掉,QuickBar 表现为"非战斗"
            Assert.False(qb.OnKeyDown(1, 0));
            Assert.False(qb.IsSlotPressed(1));
            Assert.Equal(0, hits);
        }

        // ---- ResetAll -----------------------------------------------------

        [Fact]
        public void ResetAll_ClearsAllState()
        {
            var qb = NewQuickBar();
            qb.OnKeyDown(1, 0);
            qb.OnKeyDown(12, 0);
            Assert.True(qb.IsAnyPressed);

            qb.ResetAll();

            Assert.False(qb.IsAnyPressed);
            for (int slot = QuickBar.MinSlot; slot <= QuickBar.MaxSlot; slot++)
            {
                Assert.False(qb.IsSlotPressed(slot));
                Assert.False(qb.HasLongPressFired(slot));
            }
        }

        // ---- Handler 异常隔离 --------------------------------------------

        [Fact]
        public void OnKeyUp_HandlerThrows_StillReturnsTrue_DoesNotPropagate()
        {
            var profile = new HotkeyProfile(() => true);
            profile.Register(new HotkeyAction("a", "", "F1", "None",
                () => throw new InvalidOperationException("boom")));
            var qb = NewQuickBar(profile);
            qb.BindSlot(1, "a");

            qb.OnKeyDown(1, 0);
            var ex = Record.Exception(() => Assert.True(qb.OnKeyUp(1, 100)));
            Assert.Null(ex);
        }
    }
}
