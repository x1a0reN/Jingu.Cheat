#include "SharedMemoryReader.h"
#include "SharedBlock.h"

#include <Windows.h>
#include <intrin.h>

// ─────────────────────────────────────────────
// SharedMemoryReader 实现
// 负责从 C# 写入的双缓冲共享内存中读取帧数据和控制指令
// ─────────────────────────────────────────────

bool SharedMemoryReader::Initialize(void* sharedMemPtr, uint32_t sharedMemSize)
{
    if (sharedMemPtr == nullptr || sharedMemSize < OVERLAY_TOTAL_SIZE)
        return false;

    auto* block = static_cast<OverlaySharedBlock*>(sharedMemPtr);

    // 验证 magic 和 version
    if (block->header.magic != OVERLAY_SHARED_MAGIC)
        return false;
    if (block->header.version != OVERLAY_SHARED_VERSION)
        return false;

    m_sharedMem = sharedMemPtr;
    m_sharedMemSize = sharedMemSize;
    m_lastFrameSequence = 0;

    return true;
}

bool SharedMemoryReader::ReadFrame(const uint8_t** outData, uint32_t* outWidth, uint32_t* outHeight, uint32_t* outStride)
{
    if (m_sharedMem == nullptr)
        return false;

    if (outData == nullptr || outWidth == nullptr || outHeight == nullptr || outStride == nullptr)
        return false;

    auto* block = static_cast<OverlaySharedBlock*>(m_sharedMem);

    // 使用 volatile 读取 readIndex（由 C# 写入端原子更新）
    uint32_t currentReadIndex = block->control.readIndex;

    // 内存屏障：确保在读取 readIndex 之后，后续读取的帧元信息和数据是最新的
    MemoryBarrier();

    // 比较 frameSequence 与上次读取值，相同则跳过（无新帧）
    uint32_t currentSequence = block->control.frameSequence;
    if (currentSequence == m_lastFrameSequence)
        return false;

    // 读取帧元信息
    uint32_t width = block->control.frameWidth;
    uint32_t height = block->control.frameHeight;
    uint32_t stride = block->control.frameStride;

    // 基本有效性检查
    if (width == 0 || height == 0 || stride == 0)
        return false;

    // 确保 readIndex 合法 (0 或 1)
    if (currentReadIndex > 1)
        return false;

    // 计算缓冲区数据指针
    // Buffer[n] 起始地址 = 共享内存基址 + OVERLAY_DATA_OFFSET + n * singleBufferSize
    uint32_t singleBufferSize = block->header.singleBufferSize;
    uint32_t bufferOffset = OVERLAY_DATA_OFFSET + currentReadIndex * singleBufferSize;

    // 边界检查：确保数据不会越界
    uint32_t requiredSize = stride * height;
    if (requiredSize > singleBufferSize)
        return false;
    if (bufferOffset + requiredSize > m_sharedMemSize)
        return false;

    // 输出帧数据指针（指向共享内存内部，调用者无需释放）
    *outData = static_cast<const uint8_t*>(m_sharedMem) + bufferOffset;
    *outWidth = width;
    *outHeight = height;
    *outStride = stride;

    // 更新上次读取的帧序列号
    m_lastFrameSequence = currentSequence;

    return true;
}

uint32_t SharedMemoryReader::GetCommand() const
{
    if (m_sharedMem == nullptr)
        return Command_None;

    auto* block = static_cast<OverlaySharedBlock*>(m_sharedMem);

    // 原子交换：读取当前 command 并清零为 Command_None
    // 使用 InterlockedExchange 确保线程安全的读取-清除操作
    uint32_t command = InterlockedExchange(
        reinterpret_cast<volatile LONG*>(&block->control.command),
        static_cast<LONG>(Command_None));

    return command;
}

void SharedMemoryReader::SetState(uint32_t state)
{
    if (m_sharedMem == nullptr)
        return;

    auto* block = static_cast<OverlaySharedBlock*>(m_sharedMem);

    // 写入渲染状态，使用 volatile 写入确保对 C# 端可见
    block->control.renderState = state;

    // 内存屏障：确保状态写入对其他线程立即可见
    MemoryBarrier();
}

bool SharedMemoryReader::IsVisible() const
{
    if (m_sharedMem == nullptr)
        return false;

    auto* block = static_cast<const OverlaySharedBlock*>(m_sharedMem);
    return block->control.visible != 0;
}
