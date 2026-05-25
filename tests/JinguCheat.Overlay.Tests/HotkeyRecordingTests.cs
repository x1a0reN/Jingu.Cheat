using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Text;
using JinguCheat.Overlay.Cheat.Hotkey;
using JinguCheat.Overlay.Cheat.Ipc;
using Xunit;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// HotkeyProfile 任务 8.2 录制状态机单元测试。覆盖 R22.2:
    /// <list type="bullet">
    /// <item><description>BeginRecording → 5 秒内的下一次非 ToggleKey 按键 → Rebind。</description></item>
    /// <item><description>命中 ToggleKey(默认 Home)被忽略,录制继续。</description></item>
    /// <item><description>冲突时推 <c>hotkey-conflict</c> 事件,进入 pending,等待 ConfirmRebind / CancelRecording。</description></item>
    /// <item><description>用户确认 → 调 ConfirmRebind 完成替换。</description></item>
    /// <item><description>5 秒超时 → 自动清状态、不 Rebind、TimedOut。</description></item>
    /// <item><description>Events == null 时仍可正常工作(不推事件、状态机不破)。</description></item>
    /// <item><description>录制相同 actionId 已绑的按键 → 视为 Bound,不算冲突。</description></item>
    /// <item><description>BeginRecording 未注册的 actionId → false。</description></item>
    /// </list>
    /// </summary>
    public sealed class HotkeyRecordingTests : IDisposable
    {
        // ---- 事件流装配:与 CheatEventStreamTests 同款"匿名 MMF + mini ring" -------

        private const long RingOffset = 0;
        private const uint Capacity = 4096;
        private const long TotalSize = CheatControlConstants.RingHeaderSize + Capacity;

        private readonly MemoryMappedFile _mmf;
        private readonly MemoryMappedViewAccessor _acc;
        private readonly RingBufferReader _reader;
        private readonly RingBufferWriter _writer;
        private readonly CheatEventStream _events;

        public HotkeyRecordingTests()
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

        private static HotkeyProfile NewForeground(CheatEventStream events = null) =>
            new HotkeyProfile(() => true) { Events = events };

        private string DequeueEventJson()
        {
            Assert.True(_reader.TryDequeue(out var frame), "期望事件 ring 中有一帧");
            uint length = BitConverter.ToUInt32(frame, 0);
            int bodyLen = (int)(length - CheatControlConstants.FrameHeaderSize);
            return Encoding.UTF8.GetString(frame, CheatControlConstants.FrameHeaderSize, bodyLen);
        }

        // ---- BeginRecording -----------------------------------------------

        [Fact]
        public void BeginRecording_UnknownAction_ReturnsFalse()
        {
            var profile = NewForeground();
            Assert.False(profile.BeginRecording("nope", nowMs: 0));
            Assert.False(profile.IsRecording);
        }

        [Fact]
        public void BeginRecording_NullOrEmptyActionId_ReturnsFalse()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            Assert.False(profile.BeginRecording(null, nowMs: 0));
            Assert.False(profile.BeginRecording("", nowMs: 0));
            Assert.False(profile.IsRecording);
        }

        [Fact]
        public void BeginRecording_RegisteredAction_EntersRecordingState()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));

            Assert.True(profile.BeginRecording("a", nowMs: 0, timeoutMs: 5000));
            Assert.True(profile.IsRecording);
            Assert.Equal("a", profile.RecordingActionId);
            Assert.False(profile.HasPendingConflict);
        }

        [Fact]
        public void BeginRecording_ZeroOrNegativeTimeout_FallsBackToFiveSeconds()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0, timeoutMs: 0));

            // 4999ms 时仍未超时
            Assert.Equal(HotkeyRecordingFeedResult.Bound,
                profile.FeedKeyDuringRecording("F2", "None", 4999));
        }

        // ---- 正常路径:无冲突 ---------------------------------------------

        [Fact]
        public void Feed_NoConflict_BindsImmediately_AndClearsRecording()
        {
            var profile = NewForeground(_events);
            int hits = 0;
            profile.Register(new HotkeyAction("a", "", "F1", "None", () => hits++));
            Assert.True(profile.BeginRecording("a", nowMs: 0));

            var result = profile.FeedKeyDuringRecording("F2", "Ctrl", 100);

            Assert.Equal(HotkeyRecordingFeedResult.Bound, result);
            Assert.False(profile.IsRecording);
            Assert.Equal("F2", profile.GetAction("a").CurrentKey);
            Assert.Equal("Ctrl", profile.GetAction("a").CurrentModifiers);

            // 旧 F1 不再命中,新 F2+Ctrl 命中
            Assert.False(profile.TryDispatch("F1", "None"));
            Assert.True(profile.TryDispatch("F2", "Ctrl"));
            Assert.Equal(1, hits);

            // 无冲突路径不应推 hotkey-conflict 事件
            Assert.False(_reader.TryDequeue(out _));
        }

        [Fact]
        public void Feed_RebindsToSameKeyAlreadyOwned_TreatedAsBoundNotConflict()
        {
            // 自己已绑 F1+None,再录到 F1+None 应当是 no-op + Bound,而不是冲突。
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0));

            var result = profile.FeedKeyDuringRecording("F1", "None", 100);

            Assert.Equal(HotkeyRecordingFeedResult.Bound, result);
            Assert.False(profile.IsRecording);
            Assert.False(_reader.TryDequeue(out _));
        }

        // ---- ToggleKey 过滤 ----------------------------------------------

        [Fact]
        public void Feed_ToggleKey_Ignored_RecordingContinues()
        {
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0));

            // Home 默认是 ToggleKey,大小写不敏感
            Assert.Equal(HotkeyRecordingFeedResult.Ignored,
                profile.FeedKeyDuringRecording("Home", "None", 100));
            Assert.Equal(HotkeyRecordingFeedResult.Ignored,
                profile.FeedKeyDuringRecording("home", "None", 200));
            Assert.True(profile.IsRecording);
            Assert.Equal("F1", profile.GetAction("a").CurrentKey);

            // 之后随便按个非 Toggle 键应当 Bound
            Assert.Equal(HotkeyRecordingFeedResult.Bound,
                profile.FeedKeyDuringRecording("F5", "None", 300));
            Assert.Equal("F5", profile.GetAction("a").CurrentKey);
        }

        [Fact]
        public void Feed_CustomToggleKey_Honored()
        {
            // 上层若把 ToggleKey 改成 Insert,则录到 Home 不再被忽略。
            var profile = NewForeground(_events);
            profile.ToggleKey = "Insert";
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0));

            Assert.Equal(HotkeyRecordingFeedResult.Ignored,
                profile.FeedKeyDuringRecording("Insert", "None", 100));
            Assert.Equal(HotkeyRecordingFeedResult.Bound,
                profile.FeedKeyDuringRecording("Home", "None", 200));
            Assert.Equal("Home", profile.GetAction("a").CurrentKey);
        }

        // ---- 空 key / 未录制 ----------------------------------------------

        [Fact]
        public void Feed_NotRecording_AlwaysIgnored()
        {
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));

            Assert.Equal(HotkeyRecordingFeedResult.Ignored,
                profile.FeedKeyDuringRecording("F2", "None", 0));
            // 未录制状态下 Feed 不应改 binding
            Assert.Equal("F1", profile.GetAction("a").CurrentKey);
        }

        [Fact]
        public void Feed_NullKey_Ignored()
        {
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0));

            Assert.Equal(HotkeyRecordingFeedResult.Ignored,
                profile.FeedKeyDuringRecording(null, "None", 100));
            Assert.Equal(HotkeyRecordingFeedResult.Ignored,
                profile.FeedKeyDuringRecording("", "None", 200));
            Assert.True(profile.IsRecording);
        }

        // ---- 超时 ---------------------------------------------------------

        [Fact]
        public void Feed_AfterTimeout_ReturnsTimedOutAndClearsRecording()
        {
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0, timeoutMs: 5000));

            // 5000ms 之后 Feed 应直接报超时,不 Rebind
            var result = profile.FeedKeyDuringRecording("F2", "None", 5000);

            Assert.Equal(HotkeyRecordingFeedResult.TimedOut, result);
            Assert.False(profile.IsRecording);
            Assert.Equal("F1", profile.GetAction("a").CurrentKey);
            Assert.False(_reader.TryDequeue(out _));
        }

        [Fact]
        public void TickRecording_AfterTimeout_ClearsState()
        {
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0, timeoutMs: 5000));

            Assert.False(profile.TickRecording(4999));
            Assert.True(profile.IsRecording);

            Assert.True(profile.TickRecording(5000));
            Assert.False(profile.IsRecording);
        }

        [Fact]
        public void TickRecording_WhenNotRecording_ReturnsFalse()
        {
            var profile = NewForeground();
            Assert.False(profile.TickRecording(0));
        }

        // ---- 冲突 + Confirm/Cancel ---------------------------------------

        [Fact]
        public void Feed_Conflict_PushesEvent_EntersPending()
        {
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            profile.Register(new HotkeyAction("b", "", "F2", "Ctrl", null));

            Assert.True(profile.BeginRecording("a", nowMs: 0));
            // a 想绑到 F2+Ctrl,与 b 冲突
            var result = profile.FeedKeyDuringRecording("F2", "Ctrl", 100);

            Assert.Equal(HotkeyRecordingFeedResult.ConflictPending, result);
            Assert.True(profile.IsRecording);
            Assert.True(profile.HasPendingConflict);
            // 此时 a 还没被改
            Assert.Equal("F1", profile.GetAction("a").CurrentKey);

            // hotkey-conflict 事件应已被推送
            string json = DequeueEventJson();
            Assert.Contains("\"topic\":\"" + CheatEventStream.TopicHotkeyConflict + "\"", json);
            Assert.Contains("\"existing\":\"b\"", json);
            Assert.Contains("\"requested\":\"a\"", json);
            Assert.Contains("\"key\":\"F2\"", json);
            Assert.Contains("\"modifiers\":\"Ctrl\"", json);
        }

        [Fact]
        public void ConfirmRebind_AfterConflict_AppliesNewBinding_AndClearsRecording()
        {
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            profile.Register(new HotkeyAction("b", "", "F2", "Ctrl", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0));
            Assert.Equal(HotkeyRecordingFeedResult.ConflictPending,
                profile.FeedKeyDuringRecording("F2", "Ctrl", 100));

            Assert.True(profile.ConfirmRebind("a", "F2", "Ctrl"));

            Assert.False(profile.IsRecording);
            Assert.False(profile.HasPendingConflict);
            Assert.Equal("F2", profile.GetAction("a").CurrentKey);
            Assert.Equal("Ctrl", profile.GetAction("a").CurrentModifiers);

            // 注:R22.2 要求"是否替换"由 UI 端决策,本层只负责按用户选择执行;
            // b 的旧绑定保留,但由于 a 抢占了 (F2,Ctrl),b 仍持有同样的绑定(等价于
            // 双绑场景),由 TryDispatch 的 first-match 行为兜底。
        }

        [Fact]
        public void CancelRecording_DropsPendingState_NoRebind()
        {
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            profile.Register(new HotkeyAction("b", "", "F2", "Ctrl", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0));
            Assert.Equal(HotkeyRecordingFeedResult.ConflictPending,
                profile.FeedKeyDuringRecording("F2", "Ctrl", 100));

            profile.CancelRecording();

            Assert.False(profile.IsRecording);
            Assert.False(profile.HasPendingConflict);
            // a 的绑定保持原样
            Assert.Equal("F1", profile.GetAction("a").CurrentKey);
        }

        [Fact]
        public void ConfirmRebind_UnknownAction_ReturnsFalse()
        {
            var profile = NewForeground(_events);
            Assert.False(profile.ConfirmRebind("nope", "F1", "None"));
            Assert.False(profile.ConfirmRebind(null, "F1", "None"));
            Assert.False(profile.ConfirmRebind("", "F1", "None"));
        }

        [Fact]
        public void ConfirmRebind_DoesNotClearRecording_IfActionDiffers()
        {
            // UI 错乱时 ConfirmRebind 的 actionId 与正在录制的 actionId 不一致,
            // 我们仅写新绑定,不越权清除录制状态。
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            profile.Register(new HotkeyAction("c", "", "F3", "None", null));

            Assert.True(profile.BeginRecording("a", nowMs: 0));
            Assert.True(profile.ConfirmRebind("c", "F4", "Alt"));

            Assert.True(profile.IsRecording);                                 // a 的录制仍在
            Assert.Equal("a", profile.RecordingActionId);
            Assert.Equal("F4", profile.GetAction("c").CurrentKey);            // c 已被改
            Assert.Equal("Alt", profile.GetAction("c").CurrentModifiers);
            Assert.Equal("F1", profile.GetAction("a").CurrentKey);            // a 未改
        }

        // ---- 事件流可注入性 -----------------------------------------------

        [Fact]
        public void Feed_Conflict_NoEventsInjected_StillEntersPending()
        {
            // 单元测试常用姿势:不接 CheatEventStream,验证状态机本身不依赖事件流。
            var profile = NewForeground();
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            profile.Register(new HotkeyAction("b", "", "F2", "Ctrl", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0));

            var result = profile.FeedKeyDuringRecording("F2", "Ctrl", 100);

            Assert.Equal(HotkeyRecordingFeedResult.ConflictPending, result);
            Assert.True(profile.HasPendingConflict);
        }

        // ---- BeginRecording 覆盖旧会话 -----------------------------------

        [Fact]
        public void BeginRecording_OverwritesPreviousSession()
        {
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            profile.Register(new HotkeyAction("b", "", "F2", "None", null));

            Assert.True(profile.BeginRecording("a", nowMs: 0));
            Assert.True(profile.BeginRecording("b", nowMs: 1000));    // 覆盖

            Assert.Equal("b", profile.RecordingActionId);
            // 此时录制目标是 b;给 b 喂个非 Toggle 键就行
            Assert.Equal(HotkeyRecordingFeedResult.Bound,
                profile.FeedKeyDuringRecording("F9", "None", 1500));
            Assert.Equal("F9", profile.GetAction("b").CurrentKey);
            Assert.Equal("F1", profile.GetAction("a").CurrentKey);    // a 保持原值
        }

        // ---- 修饰键归一化 -------------------------------------------------

        [Fact]
        public void Feed_NormalizesModifiersOrderBeforeWriting()
        {
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0));

            Assert.Equal(HotkeyRecordingFeedResult.Bound,
                profile.FeedKeyDuringRecording("F2", "Alt|Shift|Ctrl", 100));
            Assert.Equal("Ctrl|Shift|Alt", profile.GetAction("a").CurrentModifiers);
        }

        [Fact]
        public void Feed_NullModifiers_TreatedAsNone()
        {
            var profile = NewForeground(_events);
            profile.Register(new HotkeyAction("a", "", "F1", "None", null));
            Assert.True(profile.BeginRecording("a", nowMs: 0));

            Assert.Equal(HotkeyRecordingFeedResult.Bound,
                profile.FeedKeyDuringRecording("F2", null, 100));
            Assert.Equal("None", profile.GetAction("a").CurrentModifiers);
        }
    }
}
