#include "MonoLoader.h"
#include "Logger.h"
#include "PathUtil.h"

#include <Windows.h>
#include <thread>
#include <chrono>
#include <vector>
#include <string>

namespace JinguLoader
{
    // ---- Mono Embedding API 类型最小子集（不需要 mono headers）----
    using MonoDomain = void;
    using MonoAssembly = void;
    using MonoImage = void;
    using MonoClass = void;
    using MonoMethod = void;
    using MonoObject = void;

    using fn_mono_get_root_domain        = MonoDomain*  (__cdecl*)();
    using fn_mono_thread_attach          = MonoDomain*  (__cdecl*)(MonoDomain*);
    using fn_mono_domain_assembly_open   = MonoAssembly*(__cdecl*)(MonoDomain*, const char*);
    using fn_mono_assembly_get_image     = MonoImage*   (__cdecl*)(MonoAssembly*);
    using fn_mono_class_from_name        = MonoClass*   (__cdecl*)(MonoImage*, const char*, const char*);
    using fn_mono_class_get_method_from_name = MonoMethod*(__cdecl*)(MonoClass*, const char*, int);
    using fn_mono_runtime_invoke         = MonoObject*  (__cdecl*)(MonoMethod*, void*, void**, MonoObject**);

    struct MonoApi
    {
        HMODULE module = nullptr;
        fn_mono_get_root_domain          get_root_domain = nullptr;
        fn_mono_thread_attach            thread_attach = nullptr;
        fn_mono_domain_assembly_open     domain_assembly_open = nullptr;
        fn_mono_assembly_get_image       assembly_get_image = nullptr;
        fn_mono_class_from_name          class_from_name = nullptr;
        fn_mono_class_get_method_from_name class_get_method = nullptr;
        fn_mono_runtime_invoke           runtime_invoke = nullptr;

        bool Resolve()
        {
            if (!module) return false;
            get_root_domain        = (fn_mono_get_root_domain)        GetProcAddress(module, "mono_get_root_domain");
            thread_attach          = (fn_mono_thread_attach)          GetProcAddress(module, "mono_thread_attach");
            domain_assembly_open   = (fn_mono_domain_assembly_open)   GetProcAddress(module, "mono_domain_assembly_open");
            assembly_get_image     = (fn_mono_assembly_get_image)     GetProcAddress(module, "mono_assembly_get_image");
            class_from_name        = (fn_mono_class_from_name)        GetProcAddress(module, "mono_class_from_name");
            class_get_method       = (fn_mono_class_get_method_from_name) GetProcAddress(module, "mono_class_get_method_from_name");
            runtime_invoke         = (fn_mono_runtime_invoke)         GetProcAddress(module, "mono_runtime_invoke");

            return get_root_domain && thread_attach && domain_assembly_open
                && assembly_get_image && class_from_name && class_get_method
                && runtime_invoke;
        }
    };

    // ---- 工具：等待并获取 Mono 模块 ----
    static HMODULE WaitForMonoModule(int timeoutMs)
    {
        // Unity 2021 嵌入的 Mono 名称：mono-2.0-bdwgc.dll（也叫 MonoBleedingEdge）
        // 个别版本会加载为 mono-2.0-boehm.dll，做一份兜底
        static const wchar_t* candidates[] = {
            L"mono-2.0-bdwgc.dll",
            L"mono-2.0-boehm.dll",
            L"mono.dll"
        };

        const int sleepMs = 100;
        int elapsed = 0;
        while (elapsed < timeoutMs)
        {
            for (auto name : candidates)
            {
                HMODULE m = GetModuleHandleW(name);
                if (m) return m;
            }
            Sleep(sleepMs);
            elapsed += sleepMs;
        }
        return nullptr;
    }

    static std::string Utf8FromWide(const std::wstring& w)
    {
        if (w.empty()) return {};
        int needed = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(),
                                         nullptr, 0, nullptr, nullptr);
        std::string out(needed, 0);
        WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(),
                            out.data(), needed, nullptr, nullptr);
        return out;
    }

    static MonoLoader::Config g_cfg;

    static DWORD WINAPI LoaderThread(LPVOID)
    {
        Logger::Info("Loader thread started.");

        // 1. 等待游戏 Mono 模块加载完成
        HMODULE mono = WaitForMonoModule(60000); // 60 秒上限够用了
        if (!mono)
        {
            Logger::Error("Timed out waiting for mono-2.0-*.dll to be loaded by the game.");
            return 1;
        }
        Logger::Info("Mono module detected.");

        // 2. 解析导出
        MonoApi api;
        api.module = mono;
        if (!api.Resolve())
        {
            Logger::Error("Failed to resolve required mono_* exports.");
            return 2;
        }
        Logger::Info("Mono exports resolved.");

        // 3. 等 root domain 创建完成（Unity 启动后才会 jit_init）
        MonoDomain* domain = nullptr;
        for (int i = 0; i < 600 /* 60s */; ++i)
        {
            domain = api.get_root_domain();
            if (domain) break;
            Sleep(100);
        }
        if (!domain)
        {
            Logger::Error("mono_get_root_domain timed out.");
            return 3;
        }
        Logger::Info("Mono root domain ready.");

        // 4. 当前线程不是 Unity 主线程，但调用 mono_runtime_invoke 必须先 attach
        api.thread_attach(domain);

        // 5. 加载托管程序集
        std::string asmPathUtf8 = Utf8FromWide(g_cfg.managedDllPath);
        MonoAssembly* asmObj = api.domain_assembly_open(domain, asmPathUtf8.c_str());
        if (!asmObj)
        {
            Logger::Error("mono_domain_assembly_open failed for: " + asmPathUtf8);
            return 4;
        }
        Logger::Info("Managed assembly loaded: " + asmPathUtf8);

        // 6. 找入口类与方法
        MonoImage* image = api.assembly_get_image(asmObj);
        if (!image) { Logger::Error("mono_assembly_get_image returned null."); return 5; }

        MonoClass* klass = api.class_from_name(image, g_cfg.entryNamespace.c_str(), g_cfg.entryClass.c_str());
        if (!klass)
        {
            Logger::Error("Class not found: " + g_cfg.entryNamespace + "." + g_cfg.entryClass);
            return 6;
        }

        MonoMethod* method = api.class_get_method(klass, g_cfg.entryMethod.c_str(), 0);
        if (!method)
        {
            Logger::Error("Method not found: " + g_cfg.entryMethod + "()");
            return 7;
        }

        // 7. 调用 EntryPoint::Init()
        MonoObject* exc = nullptr;
        api.runtime_invoke(method, nullptr, nullptr, &exc);
        if (exc)
            Logger::Warn("Managed entry threw an exception (see plugin log for details).");
        else
            Logger::Info("Managed entry invoked successfully.");

        return 0;
    }

    bool MonoLoader::StartAsync(const Config& cfg)
    {
        g_cfg = cfg;

        Logger::InfoW(L"Loader plan: gameDir=" + cfg.gameDir);
        Logger::InfoW(L"Loader plan: managedDll=" + cfg.managedDllPath);

        HANDLE h = CreateThread(nullptr, 0, LoaderThread, nullptr, 0, nullptr);
        if (!h)
        {
            Logger::Error("CreateThread failed for MonoLoader.");
            return false;
        }
        CloseHandle(h);
        return true;
    }
}
