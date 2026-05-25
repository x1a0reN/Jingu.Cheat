#pragma once
#ifndef JINGU_OVERLAY_SHARED_BLOCK_H
#define JINGU_OVERLAY_SHARED_BLOCK_H

#include <cstdint>

/// @file SharedBlock.h
/// @brief 共享内存数据结构与枚举定义
///
/// 定义 C# 插件与 Native DLL 之间通过进程内共享内存通信的数据布局。
/// 内存布局：头部 64 字节 + 控制区 64 字节 + 双缓冲帧数据区。
/// 双缓冲帧数据从 offset 128 开始。

/// @brief Overlay 控制命令枚举
/// 由 C# 端写入，Native 端读取并执行对应操作。
enum OverlayCommand : uint32_t {
    Command_None     = 0,  ///< 无操作
    Command_Show     = 1,  ///< 显示 Overlay
    Command_Hide     = 2,  ///< 隐藏 Overlay
    Command_Shutdown = 3   ///< 关闭 Overlay 系统
};

/// @brief 渲染状态枚举
/// 由 Native 端写入，C# 端读取以获知当前渲染管线状态。
enum RenderState : uint32_t {
    State_Uninitialized  = 0,  ///< 未初始化
    State_HookInstalling = 1,  ///< Hook 正在安装
    State_Ready          = 2,  ///< Hook 就绪，可接受渲染指令
    State_Rendering      = 3,  ///< 正在渲染
    State_Error          = 4,  ///< 发生错误
    State_UnsupportedApi = 5,  ///< 不支持的渲染 API
    State_Disabled       = 6   ///< 已禁用（异常恢复后）
};

/// @brief 共享内存魔数 "JGUI" (0x4A475549)
constexpr uint32_t OVERLAY_SHARED_MAGIC = 0x4A475549;

/// @brief 协议版本号
constexpr uint32_t OVERLAY_SHARED_VERSION = 1;

/// @brief 单个缓冲区大小 (1920 * 1080 * 4 = 8,294,400 bytes)
constexpr uint32_t OVERLAY_SINGLE_BUFFER_SIZE = 1920 * 1080 * 4;

/// @brief 共享内存总大小 (128 + 8,294,400 * 2 = 16,588,928 bytes, ~15.8 MB)
constexpr uint32_t OVERLAY_TOTAL_SIZE = 128 + OVERLAY_SINGLE_BUFFER_SIZE * 2;

/// @brief 帧数据区起始偏移量
constexpr uint32_t OVERLAY_DATA_OFFSET = 128;

#pragma pack(push, 1)

/// @brief 共享内存头部区域 (64 bytes)
/// 包含魔数、版本号和缓冲区尺寸信息。
struct OverlaySharedHeader {
    uint32_t magic;              ///< 魔数 0x4A475549 ("JGUI")，用于验证内存块有效性
    uint32_t version;            ///< 协议版本号 = 1
    uint32_t totalSize;          ///< 共享内存总大小（字节）
    uint32_t singleBufferSize;   ///< 单个缓冲区大小（字节）
    uint8_t  _padding[48];       ///< 保留填充，使头部对齐到 64 字节
};

/// @brief 共享内存控制区域 (64 bytes)
/// 包含双缓冲索引、命令、状态和帧元信息。
struct OverlaySharedControl {
    volatile uint32_t writeIndex;     ///< 写入端当前使用的缓冲区索引 (0 或 1)
    volatile uint32_t readIndex;      ///< 读取端当前使用的缓冲区索引 (0 或 1)
    volatile uint32_t command;        ///< OverlayCommand 枚举值
    volatile uint32_t renderState;    ///< RenderState 枚举值
    uint32_t frameWidth;              ///< 当前帧宽度（像素）
    uint32_t frameHeight;             ///< 当前帧高度（像素）
    uint32_t frameStride;             ///< 每行字节数 (width * 4)
    uint32_t frameSequence;           ///< 帧序列号（递增，用于检测新帧）
    volatile uint32_t visible;        ///< Overlay 是否可见 (0 = 隐藏, 1 = 可见)
    uint32_t reserved[7];             ///< 保留字段，对齐到 64 字节
};

/// @brief 共享内存完整布局
/// 头部 (64B) + 控制区 (64B) = 128B，之后紧跟双缓冲帧数据。
///
/// 内存布局:
///   [0,   64)   - OverlaySharedHeader (头部)
///   [64,  128)  - OverlaySharedControl (控制区)
///   [128, 128 + singleBufferSize)                    - Buffer[0] 帧数据
///   [128 + singleBufferSize, 128 + singleBufferSize * 2) - Buffer[1] 帧数据
struct OverlaySharedBlock {
    OverlaySharedHeader  header;   ///< 头部区域 (64 bytes)
    OverlaySharedControl control;  ///< 控制区域 (64 bytes)
    // 帧数据紧随其后，通过指针偏移访问
    // Buffer[0]: (uint8_t*)this + OVERLAY_DATA_OFFSET
    // Buffer[1]: (uint8_t*)this + OVERLAY_DATA_OFFSET + singleBufferSize
};

#pragma pack(pop)

// 编译期验证结构体大小
static_assert(sizeof(OverlaySharedHeader) == 64, "OverlaySharedHeader must be 64 bytes");
static_assert(sizeof(OverlaySharedControl) == 64, "OverlaySharedControl must be 64 bytes");
static_assert(sizeof(OverlaySharedBlock) == 128, "OverlaySharedBlock must be 128 bytes");

#endif // JINGU_OVERLAY_SHARED_BLOCK_H
