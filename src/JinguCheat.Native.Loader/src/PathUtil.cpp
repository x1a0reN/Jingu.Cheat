#include "PathUtil.h"

#include <Windows.h>
#include <vector>

namespace JinguLoader::PathUtil
{
    std::wstring GetExecutablePath()
    {
        std::vector<wchar_t> buf(MAX_PATH);
        for (;;)
        {
            DWORD n = GetModuleFileNameW(nullptr, buf.data(), (DWORD)buf.size());
            if (n == 0) return L"";
            if (n < buf.size()) { buf.resize(n); return std::wstring(buf.data(), n); }
            buf.resize(buf.size() * 2);
        }
    }

    std::wstring GetExecutableDirectory()
    {
        auto p = GetExecutablePath();
        auto pos = p.find_last_of(L"\\/");
        return pos == std::wstring::npos ? L"" : p.substr(0, pos + 1);
    }

    bool FileExists(const std::wstring& path)
    {
        DWORD attrs = GetFileAttributesW(path.c_str());
        return attrs != INVALID_FILE_ATTRIBUTES && !(attrs & FILE_ATTRIBUTE_DIRECTORY);
    }

    std::wstring Join(const std::wstring& a, const std::wstring& b)
    {
        if (a.empty()) return b;
        if (a.back() == L'\\' || a.back() == L'/') return a + b;
        return a + L"\\" + b;
    }

    static void FindRecursive(const std::wstring& dir, const std::wstring& target, std::wstring& result)
    {
        if (!result.empty()) return;

        WIN32_FIND_DATAW fd{};
        HANDLE h = FindFirstFileW(Join(dir, L"*").c_str(), &fd);
        if (h == INVALID_HANDLE_VALUE) return;

        do
        {
            if (fd.cFileName[0] == L'.' && (fd.cFileName[1] == 0 ||
                (fd.cFileName[1] == L'.' && fd.cFileName[2] == 0))) continue;

            std::wstring full = Join(dir, fd.cFileName);
            if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)
            {
                FindRecursive(full, target, result);
            }
            else if (_wcsicmp(fd.cFileName, target.c_str()) == 0)
            {
                result = full;
                break;
            }
        } while (!result.empty() ? false : FindNextFileW(h, &fd) != 0);

        FindClose(h);
    }

    std::wstring FindFile(const std::wstring& root, const std::wstring& dllName)
    {
        std::wstring result;
        FindRecursive(root, dllName, result);
        return result;
    }
}
