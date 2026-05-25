cmake_minimum_required(VERSION 3.24)

project(JinguOverlayNative LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")
set(CMAKE_LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")
set(CMAKE_ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/lib")

# MSVC UTF-8 编码
add_compile_options("$<$<COMPILE_LANG_AND_ID:C,MSVC>:/utf-8>")
add_compile_options("$<$<COMPILE_LANG_AND_ID:CXX,MSVC>:/utf-8>")

if(NOT WIN32)
  message(FATAL_ERROR "JinguOverlay.Native 仅支持 Windows 平台")
endif()

# ─────────────────────────────────────────────
# 第三方依赖: MinHook (静态库)
# ─────────────────────────────────────────────
add_library(minhook STATIC
  ThirdParty/MinHook/src/buffer.c
  ThirdParty/MinHook/src/hook.c
  ThirdParty/MinHook/src/trampoline.c
  ThirdParty/MinHook/src/hde/hde64.c
)
target_include_directories(minhook PUBLIC
  ThirdParty/MinHook/include
  ThirdParty/MinHook/src
  ThirdParty/MinHook/src/hde
)
target_compile_definitions(minhook PRIVATE WIN32_LEAN_AND_MEAN NOMINMAX)

# ─────────────────────────────────────────────
# 第三方依赖: kiero2 (源文件直接编译)
# ─────────────────────────────────────────────
# kiero2 源文件将在主 DLL target 中一起编译

# ─────────────────────────────────────────────
# 主目标: JinguOverlay.Native.dll
# ─────────────────────────────────────────────
add_library(JinguOverlay.Native SHARED
  # 导出接口
  Bridge/Exports.cpp

  # Hook 引擎
  Hook/HookEngine.cpp

  # 渲染器
  Renderer/OverlayRenderer.cpp

  # 共享内存读取
  Bridge/SharedMemoryReader.cpp

  # kiero2 DX11 实现
  ThirdParty/Kiero2/kiero_d3d11.cpp
  ThirdParty/Kiero2/KieroWin32Dummy.cpp
)

target_include_directories(JinguOverlay.Native PRIVATE
  ${CMAKE_CURRENT_SOURCE_DIR}
  ThirdParty/Kiero2
  ThirdParty/MinHook/include
)

target_compile_definitions(JinguOverlay.Native PRIVATE
  WIN32_LEAN_AND_MEAN
  NOMINMAX
  JINGU_OVERLAY_EXPORTS
)

target_link_libraries(JinguOverlay.Native PRIVATE
  minhook
  d3d11
  dxgi
  d3dcompiler
)

# 输出文件名确保为 JinguOverlay.Native.dll
set_target_properties(JinguOverlay.Native PROPERTIES
  OUTPUT_NAME "JinguOverlay.Native"
)
