#pragma once
#ifndef JINGU_SHARED_MEMORY_READER_H
#define JINGU_SHARED_MEMORY_READER_H

#include <cstdint>

/// @file SharedMemoryReader.h
/// @brief 共享内存读取端接口声明
/// 负责从 C# 写入的双缓冲共享内存中读取帧数据和控制指令

class SharedMemoryReader
{
public:
    SharedMemoryReader() = default;
    ~SharedMemoryReader() = default;

    /// @brief 初始化读取端，绑定共享内存指针
    /// @param sharedMemPtr 共享内存块起始地址
    /// @param sharedMemSize 共享内存块总大小
    /// @return true 表示初始化成功
    bool Initialize(void* sharedMemPtr, uint32_t sharedMemSize);

    /// @brief 读取当前可用帧数据
    /// @param[out] outData 帧像素数据指针（指向共享内存内部，无需释放）
    /// @param[out] outWidth 帧宽度
    /// @param[out] outHeight 帧高度
    /// @param[out] outStride 帧步幅（每行字节数）
    /// @return true 表示有新帧可用，false 表示无更新
    bool ReadFrame(const uint8_t** outData, uint32_t* outWidth, uint32_t* outHeight, uint32_t* outStride);

    /// @brief 获取当前命令
    /// @return OverlayCommand 枚举值
    uint32_t GetCommand() const;

    /// @brief 设置渲染状态
    /// @param state RenderState 枚举值
    void SetState(uint32_t state);

    /// @brief 读取 Overlay 可见性标志
    /// @return true 表示 Overlay 应当可见
    bool IsVisible() const;

private:
    void*    m_sharedMem = nullptr;
    uint32_t m_sharedMemSize = 0;
    uint32_t m_lastFrameSequence = 0;
};

#endif // JINGU_SHARED_MEMORY_READER_H
