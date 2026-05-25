using System;
using System.Runtime.InteropServices;
using Xunit;
using JinguCheat.Overlay.Bridge;
using JinguCheat.Overlay.Core;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// 共享内存读写端到端集成测试。
    /// 验证 C# 端 SharedMemoryBridge 写入帧数据后，通过共享内存指针能正确读取。
    /// 覆盖命令传递和状态回读。
    /// **Validates: Requirements 5.2, 5.3, 5.4, 5.5**
    /// </summary>
    public class SharedMemoryIntegrationTests : IDisposable
    {
        private readonly SharedMemoryBridge _bridge;
        private const int TestWidth = 800;
        private const int TestHeight = 600;
        private const int TestStride = TestWidth * 4;

        public SharedMemoryIntegrationTests()
        {
            _bridge = new SharedMemoryBridge();
            Assert.True(_bridge.Initialize(TestWidth, TestHeight));
        }

        public void Dispose()
        {
            _bridge.Dispose();
        }

        #region 1. SharedMemoryBridge 写入与回读测试

        /// <summary>
        /// 验证初始化后共享内存头部包含正确的魔数、版本号和缓冲区大小。
        /// **Validates: Requirements 5.2**
        /// </summary>
        [Fact]
        public void Initialize_WritesCorrectHeader()
        {
            IntPtr ptr = _bridge.GetPointer();
            Assert.NotEqual(IntPtr.Zero, ptr);

            unsafe
            {
                OverlaySharedHeader* header = (OverlaySharedHeader*)ptr.ToPointer();

                Assert.Equal(OverlaySharedConstants.Magic, header->Magic);
                Assert.Equal(OverlaySharedConstants.Version, header->Version);
                Assert.Equal((uint)(TestWidth * TestHeight * 4 * 2) + OverlaySharedConstants.DataOffset, header->TotalSize);
                Assert.Equal((uint)(TestWidth * TestHeight * 4), header->SingleBufferSize);
            }
        }

        /// <summary>
        /// 验证写入一帧已知像素数据后，从共享内存指针能正确读回帧元信息。
        /// **Validates: Requirements 5.3**
        /// </summary>
        [Fact]
        public void WriteFrame_UpdatesFrameMetadata()
        {
            int frameSize = TestHeight * TestStride;
            IntPtr frameData = Marshal.AllocHGlobal(frameSize);
            try
            {
                // 填充测试数据
                unsafe
                {
                    byte* p = (byte*)frameData.ToPointer();
                    for (int i = 0; i < frameSize; i++)
                        p[i] = 0xAB;
                }

                _bridge.WriteFrame(frameData, TestWidth, TestHeight, TestStride);

                // 从共享内存读回控制区验证帧元信息
                unsafe
                {
                    byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                    OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);

                    Assert.Equal((uint)TestWidth, control->FrameWidth);
                    Assert.Equal((uint)TestHeight, control->FrameHeight);
                    Assert.Equal((uint)TestStride, control->FrameStride);
                    Assert.Equal(1u, control->FrameSequence);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(frameData);
            }
        }

        #endregion

        #region 2. 双缓冲切换测试

        /// <summary>
        /// 验证连续写入多帧后，writeIndex 和 readIndex 正确交替切换。
        /// **Validates: Requirements 5.3**
        /// </summary>
        [Fact]
        public void WriteFrame_DoubleBufferSwitchesCorrectly()
        {
            int frameSize = TestHeight * TestStride;
            IntPtr frameData = Marshal.AllocHGlobal(frameSize);
            try
            {
                unsafe
                {
                    byte* p = (byte*)frameData.ToPointer();
                    for (int i = 0; i < frameSize; i++)
                        p[i] = 0x01;
                }

                // 第一帧写入：初始 writeIndex=0，写入后 readIndex=0, writeIndex=1
                _bridge.WriteFrame(frameData, TestWidth, TestHeight, TestStride);

                unsafe
                {
                    byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                    OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);

                    Assert.Equal(1u, control->WriteIndex);  // 切换到缓冲区1
                    Assert.Equal(0u, control->ReadIndex);   // 读取端读缓冲区0
                    Assert.Equal(1u, control->FrameSequence);
                }

                // 第二帧写入：writeIndex=1，写入后 readIndex=1, writeIndex=0
                _bridge.WriteFrame(frameData, TestWidth, TestHeight, TestStride);

                unsafe
                {
                    byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                    OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);

                    Assert.Equal(0u, control->WriteIndex);  // 切换回缓冲区0
                    Assert.Equal(1u, control->ReadIndex);   // 读取端读缓冲区1
                    Assert.Equal(2u, control->FrameSequence);
                }

                // 第三帧写入：验证继续交替
                _bridge.WriteFrame(frameData, TestWidth, TestHeight, TestStride);

                unsafe
                {
                    byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                    OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);

                    Assert.Equal(1u, control->WriteIndex);
                    Assert.Equal(0u, control->ReadIndex);
                    Assert.Equal(3u, control->FrameSequence);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(frameData);
            }
        }

        /// <summary>
        /// 验证帧序列号在每次写入后递增。
        /// **Validates: Requirements 5.3**
        /// </summary>
        [Fact]
        public void WriteFrame_SequenceNumberIncrements()
        {
            int frameSize = TestHeight * TestStride;
            IntPtr frameData = Marshal.AllocHGlobal(frameSize);
            try
            {
                unsafe
                {
                    byte* p = (byte*)frameData.ToPointer();
                    for (int i = 0; i < frameSize; i++)
                        p[i] = 0xFF;
                }

                for (int frame = 1; frame <= 10; frame++)
                {
                    _bridge.WriteFrame(frameData, TestWidth, TestHeight, TestStride);

                    unsafe
                    {
                        byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                        OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);
                        Assert.Equal((uint)frame, control->FrameSequence);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(frameData);
            }
        }

        #endregion

        #region 3. 命令与状态测试

        /// <summary>
        /// 验证 SetCommand(Show) 写入共享内存后可正确读回。
        /// **Validates: Requirements 5.4**
        /// </summary>
        [Fact]
        public void SetCommand_Show_WritesToSharedMemory()
        {
            _bridge.SetCommand(Core.OverlayCommand.Show);

            unsafe
            {
                byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);

                Assert.Equal((uint)Core.OverlayCommand.Show, control->Command);
                Assert.Equal(1u, control->Visible);
            }
        }

        /// <summary>
        /// 验证 SetCommand(Hide) 写入共享内存后可正确读回。
        /// **Validates: Requirements 5.4**
        /// </summary>
        [Fact]
        public void SetCommand_Hide_WritesToSharedMemory()
        {
            _bridge.SetCommand(Core.OverlayCommand.Hide);

            unsafe
            {
                byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);

                Assert.Equal((uint)Core.OverlayCommand.Hide, control->Command);
                Assert.Equal(0u, control->Visible);
            }
        }

        /// <summary>
        /// 验证 SetCommand(Shutdown) 写入共享内存后可正确读回。
        /// **Validates: Requirements 5.4**
        /// </summary>
        [Fact]
        public void SetCommand_Shutdown_WritesToSharedMemory()
        {
            _bridge.SetCommand(Core.OverlayCommand.Shutdown);

            unsafe
            {
                byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);

                Assert.Equal((uint)Core.OverlayCommand.Shutdown, control->Command);
            }
        }

        /// <summary>
        /// 验证 ReadState 能正确读取 Native 端写入的渲染状态。
        /// 模拟 Native 端直接写入共享内存的 RenderState 字段。
        /// **Validates: Requirements 5.5**
        /// </summary>
        [Fact]
        public void ReadState_ReadsNativeWrittenState()
        {
            // 模拟 Native 端写入 RenderState.Ready
            unsafe
            {
                byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);
                control->RenderStateValue = (uint)Core.RenderState.Ready;
            }

            Core.RenderState state = _bridge.ReadState();
            Assert.Equal(Core.RenderState.Ready, state);
        }

        /// <summary>
        /// 验证 ReadState 能读取所有有效的渲染状态枚举值。
        /// **Validates: Requirements 5.5**
        /// </summary>
        [Theory]
        [InlineData(Core.RenderState.Uninitialized)]
        [InlineData(Core.RenderState.HookInstalling)]
        [InlineData(Core.RenderState.Ready)]
        [InlineData(Core.RenderState.Rendering)]
        [InlineData(Core.RenderState.Error)]
        [InlineData(Core.RenderState.UnsupportedApi)]
        [InlineData(Core.RenderState.Disabled)]
        public void ReadState_AllStatesReadCorrectly(Core.RenderState expectedState)
        {
            unsafe
            {
                byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);
                control->RenderStateValue = (uint)expectedState;
            }

            Assert.Equal(expectedState, _bridge.ReadState());
        }

        /// <summary>
        /// 验证命令序列：Show -> Hide -> Show 的状态转换。
        /// **Validates: Requirements 5.4**
        /// </summary>
        [Fact]
        public void SetCommand_SequentialCommands_CorrectState()
        {
            _bridge.SetCommand(Core.OverlayCommand.Show);
            unsafe
            {
                byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);
                Assert.Equal(1u, control->Visible);
            }

            _bridge.SetCommand(Core.OverlayCommand.Hide);
            unsafe
            {
                byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);
                Assert.Equal(0u, control->Visible);
            }

            _bridge.SetCommand(Core.OverlayCommand.Show);
            unsafe
            {
                byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);
                Assert.Equal(1u, control->Visible);
                Assert.Equal((uint)Core.OverlayCommand.Show, control->Command);
            }
        }

        #endregion

        #region 4. 帧数据完整性测试

        /// <summary>
        /// 验证写入已知 BGRA 模式的帧数据后，从缓冲区读回的所有像素完全匹配。
        /// **Validates: Requirements 5.3**
        /// </summary>
        [Fact]
        public void WriteFrame_DataIntegrity_AllPixelsMatch()
        {
            // 使用较小尺寸以加快测试速度
            int width = 64;
            int height = 64;
            int stride = width * 4;
            int frameSize = height * stride;

            // 已知 BGRA 模式：B=0x12, G=0x34, R=0x56, A=0x78
            byte patternB = 0x12, patternG = 0x34, patternR = 0x56, patternA = 0x78;

            IntPtr frameData = Marshal.AllocHGlobal(frameSize);
            try
            {
                unsafe
                {
                    byte* p = (byte*)frameData.ToPointer();
                    for (int i = 0; i < frameSize; i += 4)
                    {
                        p[i + 0] = patternB;
                        p[i + 1] = patternG;
                        p[i + 2] = patternR;
                        p[i + 3] = patternA;
                    }
                }

                _bridge.WriteFrame(frameData, width, height, stride);

                // 从共享内存读回缓冲区数据验证
                unsafe
                {
                    byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                    OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);

                    // 第一帧写入 Buffer[0]，readIndex=0
                    uint readIndex = control->ReadIndex;
                    uint singleBufferSize = ((OverlaySharedHeader*)basePtr)->SingleBufferSize;
                    uint bufferOffset = OverlaySharedConstants.DataOffset + readIndex * singleBufferSize;

                    byte* bufferPtr = basePtr + bufferOffset;

                    for (int i = 0; i < frameSize; i += 4)
                    {
                        Assert.Equal(patternB, bufferPtr[i + 0]);
                        Assert.Equal(patternG, bufferPtr[i + 1]);
                        Assert.Equal(patternR, bufferPtr[i + 2]);
                        Assert.Equal(patternA, bufferPtr[i + 3]);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(frameData);
            }
        }

        /// <summary>
        /// 验证连续写入两帧不同数据后，两个缓冲区各自保持正确的帧数据。
        /// **Validates: Requirements 5.3**
        /// </summary>
        [Fact]
        public void WriteFrame_TwoFrames_BothBuffersCorrect()
        {
            int width = 32;
            int height = 32;
            int stride = width * 4;
            int frameSize = height * stride;

            IntPtr frame1 = Marshal.AllocHGlobal(frameSize);
            IntPtr frame2 = Marshal.AllocHGlobal(frameSize);
            try
            {
                // 帧1：全部填充 0xAA
                unsafe
                {
                    byte* p = (byte*)frame1.ToPointer();
                    for (int i = 0; i < frameSize; i++)
                        p[i] = 0xAA;
                }

                // 帧2：全部填充 0xBB
                unsafe
                {
                    byte* p = (byte*)frame2.ToPointer();
                    for (int i = 0; i < frameSize; i++)
                        p[i] = 0xBB;
                }

                // 写入帧1到 Buffer[0]
                _bridge.WriteFrame(frame1, width, height, stride);
                // 写入帧2到 Buffer[1]
                _bridge.WriteFrame(frame2, width, height, stride);

                unsafe
                {
                    byte* basePtr = (byte*)_bridge.GetPointer().ToPointer();
                    uint singleBufferSize = ((OverlaySharedHeader*)basePtr)->SingleBufferSize;

                    // Buffer[0] 应包含帧1数据 (0xAA)
                    byte* buffer0 = basePtr + OverlaySharedConstants.DataOffset;
                    for (int i = 0; i < frameSize; i++)
                    {
                        Assert.Equal(0xAA, buffer0[i]);
                    }

                    // Buffer[1] 应包含帧2数据 (0xBB)
                    byte* buffer1 = basePtr + OverlaySharedConstants.DataOffset + singleBufferSize;
                    for (int i = 0; i < frameSize; i++)
                    {
                        Assert.Equal(0xBB, buffer1[i]);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(frame1);
                Marshal.FreeHGlobal(frame2);
            }
        }

        #endregion
    }
}
