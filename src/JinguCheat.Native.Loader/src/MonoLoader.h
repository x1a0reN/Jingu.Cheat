#pragma once
#include <Windows.h>
#include <string>

namespace JinguLoader
{
    /// 通过 Mono Embedding API 把托管 DLL 加载进游戏进程。
    /// 工作流：
    ///   1. 等待游戏自己的 mono-2.0-bdwgc.dll 被加载；
    ///   2. 导入 mono_get_root_domain 等关键导出；
    ///   3. 轮询直到 root domain 就绪；
    ///   4. mono_thread_attach -> mono_domain_assembly_open ->
    ///      mono_class_from_name -> mono_runtime_invoke。
    class MonoLoader
    {
    public:
        struct Config
        {
            std::wstring gameDir;          ///< 游戏根目录，例如 D:/Games/JinGu/
            std::wstring managedDllPath;   ///< 待加载的托管程序集绝对路径
            std::string  entryNamespace;   ///< 例如 "JinguCheat.Overlay.Bootstrap"
            std::string  entryClass;       ///< 例如 "EntryPoint"
            std::string  entryMethod;      ///< 例如 "Init"
        };

        /// 启动后台线程，按 Config 异步加载托管程序集。
        /// 返回 true 表示线程已成功创建（不代表加载成功）。
        static bool StartAsync(const Config& cfg);
    };
}
