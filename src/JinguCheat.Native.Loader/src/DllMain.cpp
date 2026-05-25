#include "Logger.h"
#include "PathUtil.h"
#include "MonoLoader.h"

#include <Windows.h>
#include <string>

using namespace JinguLoader;

// 记录主模块以便后续 GetModuleHandle 时使用
static HMODULE g_self = nullptr;

// 构建注入计划：
//   <GameDir>\JinguCheat\JinguCheat.Overlay.dll
// 这是 Deploy 脚本约定的部署位置。
static MonoLoader::Config BuildLoaderConfig(const std::wstring& gameDir)
{
    MonoLoader::Config cfg;
    cfg.gameDir = gameDir;

    std::wstring pluginDir = PathUtil::Join(gameDir, L"JinguCheat");
    cfg.managedDllPath = PathUtil::Join(pluginDir, L"JinguCheat.Overlay.dll");

    cfg.entryNamespace = "JinguCheat.Overlay.Bootstrap";
    cfg.entryClass = "EntryPoint";
    cfg.entryMethod = "Init";
    return cfg;
}

static void OnAttach(HMODULE self)
{
    g_self = self;
    DisableThreadLibraryCalls(self); // 性能：DLL_THREAD_ATTACH 没必要回调

    auto gameDir = PathUtil::GetExecutableDirectory();
    auto logPath = PathUtil::Join(gameDir, L"JinguCheat.loader.log");
    Logger::Initialize(logPath);
    Logger::InfoW(L"winhttp.dll proxy attached. GameDir=" + gameDir);

    // winhttp 转发依赖 winhttp_orig.dll：要求部署期就放好。
    // 这里仅做存在性检查 + 日志，方便排错。Loader 部分继续执行。
    auto orig = PathUtil::Join(gameDir, L"winhttp_orig.dll");
    if (!PathUtil::FileExists(orig))
    {
        Logger::WarnW(L"winhttp_orig.dll missing at: " + orig +
                      L". Forwarder exports will fail; deploy script must copy system winhttp.dll there.");
    }

    // 校验托管 DLL 是否存在
    auto cfg = BuildLoaderConfig(gameDir);
    if (!PathUtil::FileExists(cfg.managedDllPath))
    {
        Logger::ErrorW(L"Managed plugin not found: " + cfg.managedDllPath);
        return;
    }

    // 启动后台线程（轮询 mono、加载 .NET 程序集、调用 EntryPoint::Init）
    MonoLoader::StartAsync(cfg);
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID)
{
    switch (reason)
    {
    case DLL_PROCESS_ATTACH:
        OnAttach(hModule);
        break;
    case DLL_PROCESS_DETACH:
        // 不显式 Shutdown 托管插件：进程退出时 CLR 自身会销毁，
        // 主动卸载反而容易触发线程死锁（参见 Mono shutdown bugs）。
        break;
    default:
        break;
    }
    return TRUE;
}
