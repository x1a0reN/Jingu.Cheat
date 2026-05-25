using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace JinguCheat.WebHost.Ipc
{
    /// <summary>
    /// CheatControlBlock 的 WebHost 端客户端：
    /// <list type="bullet">
    /// <item>消费者身份：调用 <see cref="MemoryMappedFile.OpenExisting(string)"/> 附着到游戏侧已经创建的命名段，绝不抢先 CreateOrOpen。</item>
    /// <item>生产者身份：通过 req ring 把请求帧推给游戏的 <c>CheatIpcServer</c>。</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// 启动顺序问题：WebHost 子进程一般早于 CheatManager 完成共享段初始化，<see cref="MemoryMappedFile.OpenExisting(string)"/>
    /// 此时会抛 <see cref="FileNotFoundException"/>。本类用"延迟打开 + 1s 重试"策略：
    /// <list type="number">
    /// <item>构造函数仅记录段名，<b>不</b>立刻打开 MMF。</item>
    /// <item>每次 IPC 调用前调用 <see cref="EnsureOpen"/>：未打开且距上次失败 ≥ 1s 时尝试 OpenExisting。</item>
    /// <item>OpenExisting 成功后校验 magic / version，匹配才设置 <see cref="IsAvailable"/>=true。</item>
    /// <item>失败保持 IsAvailable=false，所有 Try 系列方法返回 false / null，让上层向 JS 回报 "no-mmf"。</item>
    /// </list>
    /// 这样 UI 启动早期所有调用都软失败，cheat manager 起来后下一次重试就能透明恢复。
    ///
    /// 类本身设为 public 是为了能作为 <see cref="CheatBridge"/>（CefSharp 反射要求 public 类）
    /// 的构造参数；具体方法保持 internal，外部消费者无须直接访问。
    /// </remarks>
    public sealed class CheatIpcClient : IDisposable
    {
        private const int RetryIntervalMs = 1000;

        private readonly string _segmentName;
        private readonly object _sync = new object();

        private MemoryMappedFile _mmf;
        private MemoryMappedViewAccessor _accessor;
        private RingBufferWriter _reqWriter;
        private RingBufferReader _respReader;
        private RingBufferReader _eventReader;

        private long _lastAttemptTicks;     // Environment.TickCount 取过的时间戳（防短时间内重复 OpenExisting）
        private string _lastError;
        private bool _disposed;

        /// <summary>
        /// 构造客户端，使用默认段名 <see cref="CheatControlConstants.SegmentName"/>。
        /// 不会立刻打开 MMF；首次 IPC 调用时再做延迟打开。
        /// </summary>
        public CheatIpcClient()
            : this(CheatControlConstants.SegmentName)
        {
        }

        /// <summary>
        /// 构造客户端，使用指定段名。仅供测试 / 诊断时使用唯一名避免相互干扰。
        /// </summary>
        public CheatIpcClient(string segmentName)
        {
            if (string.IsNullOrEmpty(segmentName)) throw new ArgumentNullException(nameof(segmentName));
            _segmentName = segmentName;
            // 让首次调用立即触发一次尝试。
            _lastAttemptTicks = Environment.TickCount - RetryIntervalMs - 1;
        }

        /// <summary>当前是否已经成功打开 MMF。</summary>
        public bool IsAvailable
        {
            get
            {
                lock (_sync) return _accessor != null;
            }
        }

        /// <summary>
        /// 尝试打开共享段（带 1s 节流的延迟重试）。返回值与 <see cref="IsAvailable"/> 同义,
        /// 但本方法会主动驱动重试 —— GetSharedFlags 等只读路径需要它,否则
        /// 段开好之前永远停在 IsAvailable=false。
        /// </summary>
        public bool TryEnsureOpen()
        {
            lock (_sync) return EnsureOpenLocked();
        }

        /// <summary>最近一次 OpenExisting / 校验失败的原因（供 JS 端诊断显示）。</summary>
        public string LastError
        {
            get { lock (_sync) return _lastError ?? string.Empty; }
        }

        // ---- 共享段头部标志位（只读） -------------------------------------

        /// <summary>EmergencyDisable 标志（true 时 UI 应把所有功能开关归零，详见 R24.7）。</summary>
        public bool EmergencyFlag
        {
            get
            {
                lock (_sync)
                {
                    if (_accessor == null) return false;
                    return _accessor.ReadUInt32(CheatControlConstants.Offset_EmergencyDisable) != 0u;
                }
            }
        }

        /// <summary>批量操作进度（0..100）。</summary>
        public int BatchPercent
        {
            get
            {
                lock (_sync)
                {
                    if (_accessor == null) return 0;
                    return (int)_accessor.ReadUInt32(CheatControlConstants.Offset_BatchPercent);
                }
            }
        }

        /// <summary>批量操作是否进行中。</summary>
        public bool BatchInProgress
        {
            get
            {
                lock (_sync)
                {
                    if (_accessor == null) return false;
                    return _accessor.ReadUInt32(CheatControlConstants.Offset_BatchInProgress) != 0u;
                }
            }
        }

        /// <summary>
        /// UI 写：请求取消当前批量操作。返回 false 表示 MMF 不可用。
        /// </summary>
        public bool RequestBatchCancel()
        {
            lock (_sync)
            {
                if (!EnsureOpenLocked()) return false;
                Thread.MemoryBarrier();
                _accessor.Write(CheatControlConstants.Offset_BatchCancelRequested, 1u);
                return true;
            }
        }

        // ---- 帧 IO --------------------------------------------------------

        /// <summary>
        /// 把整帧（含 16 字节 CheatFrameHeader + JSON body）写入请求 ring。
        /// </summary>
        /// <returns>true 写入成功；false 表示 MMF 不可用 / ring 满 / 帧长越界等。</returns>
        public bool TrySendRequest(byte[] frame)
        {
            if (frame == null) return false;

            lock (_sync)
            {
                if (!EnsureOpenLocked()) return false;
                try
                {
                    return _reqWriter.Enqueue(frame);
                }
                catch (Exception ex)
                {
                    SetLastErrorLocked("send-failed: " + ex.Message);
                    InvalidateLocked();
                    return false;
                }
            }
        }

        /// <summary>从响应 ring 取一帧；若无可读帧返回 null。</summary>
        public byte[] PollResponse()
        {
            lock (_sync)
            {
                if (!EnsureOpenLocked()) return null;
                try
                {
                    return _respReader.TryDequeue(out var frame) ? frame : null;
                }
                catch (Exception ex)
                {
                    SetLastErrorLocked("poll-resp-failed: " + ex.Message);
                    InvalidateLocked();
                    return null;
                }
            }
        }

        /// <summary>从事件 ring 取一帧；若无可读帧返回 null。</summary>
        public byte[] PollEvent()
        {
            lock (_sync)
            {
                if (!EnsureOpenLocked()) return null;
                try
                {
                    return _eventReader.TryDequeue(out var frame) ? frame : null;
                }
                catch (Exception ex)
                {
                    SetLastErrorLocked("poll-event-failed: " + ex.Message);
                    InvalidateLocked();
                    return null;
                }
            }
        }

        // ---- 延迟打开 + 重试 ---------------------------------------------

        /// <summary>
        /// 确保 MMF 已打开。已打开直接返回 true；未打开则按 1s 节流尝试 OpenExisting。
        /// 调用前必须已持有 <see cref="_sync"/>。
        /// </summary>
        private bool EnsureOpenLocked()
        {
            if (_disposed) return false;
            if (_accessor != null) return true;

            int now = Environment.TickCount;
            // 处理 TickCount 32 位回卷：用差值，无符号截断后比较。
            if (unchecked((uint)(now - _lastAttemptTicks)) < RetryIntervalMs)
            {
                return false;
            }
            _lastAttemptTicks = now;

            try
            {
                var mmf = MemoryMappedFile.OpenExisting(_segmentName, MemoryMappedFileRights.ReadWrite);
                MemoryMappedViewAccessor accessor = null;
                try
                {
                    accessor = mmf.CreateViewAccessor(0, CheatControlConstants.TotalSize, MemoryMappedFileAccess.ReadWrite);

                    // 校验 magic / version。游戏侧首启者会先写其他字段最后才写 magic，
                    // 因此 magic 等于期望值意味着布局已就绪。
                    uint magic = accessor.ReadUInt32(CheatControlConstants.Offset_Magic);
                    if (magic == 0)
                    {
                        // 游戏侧映射了段但还没写完头部。下次重试。
                        SetLastErrorLocked("segment-not-initialized");
                        accessor.Dispose();
                        mmf.Dispose();
                        return false;
                    }
                    if (magic != CheatControlConstants.Magic)
                    {
                        SetLastErrorLocked(
                            "magic-mismatch: expected 0x" + CheatControlConstants.Magic.ToString("X8") +
                            " got 0x" + magic.ToString("X8"));
                        accessor.Dispose();
                        mmf.Dispose();
                        return false;
                    }
                    uint version = accessor.ReadUInt32(CheatControlConstants.Offset_Version);
                    if (version != CheatControlConstants.Version)
                    {
                        SetLastErrorLocked(
                            "version-mismatch: expected " + CheatControlConstants.Version + " got " + version);
                        accessor.Dispose();
                        mmf.Dispose();
                        return false;
                    }

                    _mmf = mmf;
                    _accessor = accessor;
                    _reqWriter = new RingBufferWriter(
                        accessor, CheatControlConstants.ReqRingOffset, CheatControlConstants.ReqRingSize);
                    _respReader = new RingBufferReader(
                        accessor, CheatControlConstants.RespRingOffset, CheatControlConstants.RespRingSize);
                    _eventReader = new RingBufferReader(
                        accessor, CheatControlConstants.EventRingOffset, CheatControlConstants.EventRingSize);

                    _lastError = null;
                    return true;
                }
                catch
                {
                    accessor?.Dispose();
                    mmf.Dispose();
                    throw;
                }
            }
            catch (FileNotFoundException)
            {
                SetLastErrorLocked("no-mmf");
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                SetLastErrorLocked("access-denied: " + ex.Message);
                return false;
            }
            catch (IOException ex)
            {
                SetLastErrorLocked("io-error: " + ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                SetLastErrorLocked("open-failed: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private void InvalidateLocked()
        {
            try { _accessor?.Dispose(); } catch { /* swallow */ }
            try { _mmf?.Dispose(); } catch { /* swallow */ }
            _accessor = null;
            _mmf = null;
            _reqWriter = null;
            _respReader = null;
            _eventReader = null;
        }

        private void SetLastErrorLocked(string message)
        {
            _lastError = message;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                InvalidateLocked();
            }
        }
    }
}
