cmake_minimum_required(VERSION 3.20)
project(JinguCheatLoader LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")
set(CMAKE_LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")
set(CMAKE_ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/lib")

if(NOT WIN32)
  message(FATAL_ERROR "JinguCheat.Native.Loader 仅支持 Windows")
endif()

# UTF-8 源码以避免中文注释乱码
add_compile_options("$<$<COMPILE_LANG_AND_ID:CXX,MSVC>:/utf-8>")

add_library(winhttp SHARED
    src/DllMain.cpp
    src/WinHttpProxy.cpp
    src/MonoLoader.cpp
    src/Logger.cpp
    src/PathUtil.cpp
)

target_include_directories(winhttp PRIVATE src)

target_compile_definitions(winhttp PRIVATE
    WIN32_LEAN_AND_MEAN
    NOMINMAX
    _CRT_SECURE_NO_WARNINGS
    UNICODE _UNICODE
)

# 关闭体积、便于分发
set_target_properties(winhttp PROPERTIES
    OUTPUT_NAME "winhttp"
    PREFIX ""
    SUFFIX ".dll"
)

# 不要链接默认 winhttp.lib，避免循环
target_link_libraries(winhttp PRIVATE)
