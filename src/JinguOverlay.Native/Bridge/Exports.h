#pragma once
#ifndef JINGU_OVERLAY_EXPORTS_H
#define JINGU_OVERLAY_EXPORTS_H

#include <cstdint>

#ifdef JINGU_OVERLAY_EXPORTS
#define JINGU_API __declspec(dllexport)
#else
#define JINGU_API __declspec(dllimport)
#endif

/// @file Exports.h
/// @brief JinguOverlay.Native DLL 的 C ABI 导出函数声明
///
/// 这些函数由 C# BepInEx 插件通过 P/Invoke 调用。
/// 调用约定: __cdecl
/// 通信方式: 进程内共享内存指针传递

extern "C" {

/// @brief 初始化 Overlay 渲染系统
/// @param sharedMemPtr 共享内存块指针（由 C# 端分配）
/// @param sharedMemSize 共享内存块总大小（字节）
/// @return 0 表示成功，非 0 表示错误码
JINGU_API int __cdecl JinguOverlay_Init(void* sharedMemPtr, uint32_t sharedMemSize);

/// @brief 关闭 Overlay 渲染系统，释放所有资源
/// 按逆序释放 D3D11 资源、移除 Hook、清理 MinHook
JINGU_API void __cdecl JinguOverlay_Shutdown();

/// @brief 获取当前渲染状态
/// @return RenderState 枚举值（参见 SharedBlock.h）
JINGU_API uint32_t __cdecl JinguOverlay_GetState();

} // extern "C"

#endif // JINGU_OVERLAY_EXPORTS_H
