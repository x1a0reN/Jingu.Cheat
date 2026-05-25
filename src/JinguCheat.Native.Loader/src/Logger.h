#pragma once
#include <string>

namespace JinguLoader
{
    /// 极简文件日志器：把信息写到游戏目录下 JinguCheat.loader.log。
    /// 仅在内部使用 fopen + fputs，不依赖任何 CRT 高级特性。
    class Logger
    {
    public:
        static void Initialize(const std::wstring& logPath);
        static void Info(const std::string& msg);
        static void Warn(const std::string& msg);
        static void Error(const std::string& msg);

        // wide 版本（用于 Windows 路径等）
        static void InfoW(const std::wstring& msg);
        static void WarnW(const std::wstring& msg);
        static void ErrorW(const std::wstring& msg);
    };
}
