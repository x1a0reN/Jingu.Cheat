#include "Logger.h"

#include <Windows.h>
#include <cstdio>
#include <cstdarg>
#include <ctime>
#include <mutex>

namespace JinguLoader
{
    static std::wstring g_logPath;
    static std::mutex g_logMutex;
    static bool g_initialized = false;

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

    static void WriteLine(const char* level, const std::string& msg)
    {
        std::lock_guard<std::mutex> lock(g_logMutex);
        if (!g_initialized) return;

        FILE* fp = nullptr;
        if (_wfopen_s(&fp, g_logPath.c_str(), L"ab") != 0 || !fp) return;

        SYSTEMTIME st{};
        GetLocalTime(&st);
        fprintf(fp, "[%02u:%02u:%02u.%03u] [%-5s] %s\r\n",
                st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
                level, msg.c_str());
        fclose(fp);
    }

    void Logger::Initialize(const std::wstring& logPath)
    {
        std::lock_guard<std::mutex> lock(g_logMutex);
        g_logPath = logPath;
        g_initialized = true;

        FILE* fp = nullptr;
        if (_wfopen_s(&fp, g_logPath.c_str(), L"wb") == 0 && fp)
        {
            SYSTEMTIME st{};
            GetLocalTime(&st);
            fprintf(fp, "[%04u-%02u-%02u %02u:%02u:%02u] JinguCheat loader log\r\n",
                    st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
            fclose(fp);
        }
    }

    void Logger::Info(const std::string& m) { WriteLine("INFO", m); }
    void Logger::Warn(const std::string& m) { WriteLine("WARN", m); }
    void Logger::Error(const std::string& m){ WriteLine("ERROR", m); }
    void Logger::InfoW(const std::wstring& m){ WriteLine("INFO", Utf8FromWide(m)); }
    void Logger::WarnW(const std::wstring& m){ WriteLine("WARN", Utf8FromWide(m)); }
    void Logger::ErrorW(const std::wstring& m){ WriteLine("ERROR", Utf8FromWide(m)); }
}
