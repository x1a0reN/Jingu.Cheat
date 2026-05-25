using System;
using System.Runtime.InteropServices;
using FsCheck;
using FsCheck.Xunit;
using Xunit;
using JinguCheat.Overlay.Bridge;

namespace JinguCheat.Overlay.Tests
{
    /// <summary>
    /// SharedMemoryBridge 属性测试。
    /// 使用 FsCheck 验证双缓冲共享内存的正确性属性。
    /// </summary>
    public class SharedMemoryBridgePropertyTests
    {
        private const int MaxWidth = 1920;
        private const int MaxHeight = 1080;

        /// <summary>
        /// **Validates: Requirements 5.3**
        /// Property 2: 双缓冲无竞争
        /// 验证任意写入操作序列完成后，writeIndex != readIndex，
        /// 确保写入端永远不会覆盖读取端正在读取的缓冲区。
        /// </summary>
        [Property(MaxTest = 100, Arbitrary = new[] { typeof(WriteOperationArbitrary) })]
        public Property DoubleBufferNoContention(WriteOperation[] operations)
        {
            return new Func<bool>(() =>
            {
                if (operations == null || operations.Length == 0)
                    return true;

                using (var bridge = new SharedMemoryBridge())
                {
                    if (!bridge.Initialize(MaxWidth, MaxHeight))
                        return false;

                    foreach (var op in operations)
                    {
                        int width = op.Width;
                        int height = op.Height;
                        int stride = width * 4;
                        int frameSize = height * stride;

                        // 分配模拟帧数据
                        IntPtr frameData = Marshal.AllocHGlobal(frameSize);
                        try
                        {
                            // 填充随机数据（不需要真实像素，只需有效内存）
                            unsafe
                            {
                                byte* ptr = (byte*)frameData.ToPointer();
                                for (int i = 0; i < Math.Min(frameSize, 64); i++)
                                {
                                    ptr[i] = (byte)(op.FillByte + i);
                                }
                            }

                            // 执行写入
                            bridge.WriteFrame(frameData, width, height, stride);

                            // 验证属性：WriteFrame 完成后，writeIndex != readIndex
                            // 读取共享内存控制区中的 writeIndex 和 readIndex
                            unsafe
                            {
                                byte* basePtr = (byte*)bridge.GetPointer().ToPointer();
                                OverlaySharedControl* control = (OverlaySharedControl*)(basePtr + 64);

                                uint writeIndex = control->WriteIndex;
                                uint readIndex = control->ReadIndex;

                                // 核心属性：写入完成后，下一次写入的目标缓冲区（writeIndex）
                                // 不等于读取端正在读取的缓冲区（readIndex）
                                if (writeIndex == readIndex)
                                    return false;
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(frameData);
                        }
                    }

                    return true;
                }
            }).Invoke()
            .Label("Feature: jingu-cheat-overlay, Property 2: 双缓冲无竞争");
        }
    }

    /// <summary>
    /// 表示一次写入操作的参数。
    /// </summary>
    public class WriteOperation
    {
        /// <summary>帧宽度（像素）</summary>
        public int Width { get; set; }

        /// <summary>帧高度（像素）</summary>
        public int Height { get; set; }

        /// <summary>用于填充帧数据的字节值</summary>
        public byte FillByte { get; set; }

        public override string ToString() => $"WriteOp(Width={Width}, Height={Height}, Fill={FillByte})";
    }

    /// <summary>
    /// WriteOperation 的 FsCheck Arbitrary 生成器。
    /// 生成有效范围内的随机写入操作序列。
    /// </summary>
    public class WriteOperationArbitrary
    {
        /// <summary>
        /// 生成有效的 WriteOperation 数组（1-20 次写入操作）。
        /// 宽度范围 [1, 1920]，高度范围 [1, 1080]。
        /// </summary>
        public static Arbitrary<WriteOperation[]> WriteOperations()
        {
            var genOp = from width in Gen.Choose(1, 1920)
                        from height in Gen.Choose(1, 1080)
                        from fillByte in Arb.Generate<byte>()
                        select new WriteOperation
                        {
                            Width = width,
                            Height = height,
                            FillByte = fillByte
                        };

            var genOps = from count in Gen.Choose(1, 20)
                         from ops in Gen.ArrayOf(count, genOp)
                         select ops;

            return Arb.From(genOps);
        }
    }
}
