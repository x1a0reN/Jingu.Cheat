#pragma once
#include <string>

namespace JinguLoader
{
    /// 进程相关的路径工具。所有返回均为以 \ 结尾的目录或绝对文件路径。
    namespace PathUtil
    {
        std::wstring GetExecutableDirectory();
        std::wstring GetExecutablePath();

        // 在 GameRoot 下递归搜索匹配 dllName 的第一个文件，未找到返回空串。
        std::wstring FindFile(const std::wstring& root, const std::wstring& dllName);

        // 拼接路径
        std::wstring Join(const std::wstring& a, const std::wstring& b);

        bool FileExists(const std::wstring& path);
    }
}
