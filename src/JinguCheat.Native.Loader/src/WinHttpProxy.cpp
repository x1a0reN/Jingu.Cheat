// 把 winhttp 的所有公开导出转发到 winhttp_orig.dll。
// 用 `#pragma comment(linker, "/EXPORT:Foo=winhttp_orig.Foo")` 而不是 .def，
// 因为 MSVC link 对 .def 中的 `name=otherdll.othername` 行处理不一致，
// 此种 pragma 形式是 PE forwarder 的官方推荐写法。
//
// 列表覆盖 Windows 10/11 系统 winhttp.dll 公开导出。少数次要导出可能不存在
// （取决于 Windows 版本），转发不会触发链接错误，调用时由 PE loader 处理。

#if defined(_MSC_VER)

#pragma comment(linker, "/EXPORT:WinHttpAddRequestHeaders=winhttp_orig.WinHttpAddRequestHeaders")
#pragma comment(linker, "/EXPORT:WinHttpCheckPlatform=winhttp_orig.WinHttpCheckPlatform")
#pragma comment(linker, "/EXPORT:WinHttpCloseHandle=winhttp_orig.WinHttpCloseHandle")
#pragma comment(linker, "/EXPORT:WinHttpConnect=winhttp_orig.WinHttpConnect")
#pragma comment(linker, "/EXPORT:WinHttpCrackUrl=winhttp_orig.WinHttpCrackUrl")
#pragma comment(linker, "/EXPORT:WinHttpCreateUrl=winhttp_orig.WinHttpCreateUrl")
#pragma comment(linker, "/EXPORT:WinHttpDetectAutoProxyConfigUrl=winhttp_orig.WinHttpDetectAutoProxyConfigUrl")
#pragma comment(linker, "/EXPORT:WinHttpGetDefaultProxyConfiguration=winhttp_orig.WinHttpGetDefaultProxyConfiguration")
#pragma comment(linker, "/EXPORT:WinHttpGetIEProxyConfigForCurrentUser=winhttp_orig.WinHttpGetIEProxyConfigForCurrentUser")
#pragma comment(linker, "/EXPORT:WinHttpGetProxyForUrl=winhttp_orig.WinHttpGetProxyForUrl")
#pragma comment(linker, "/EXPORT:WinHttpOpen=winhttp_orig.WinHttpOpen")
#pragma comment(linker, "/EXPORT:WinHttpOpenRequest=winhttp_orig.WinHttpOpenRequest")
#pragma comment(linker, "/EXPORT:WinHttpQueryAuthSchemes=winhttp_orig.WinHttpQueryAuthSchemes")
#pragma comment(linker, "/EXPORT:WinHttpQueryDataAvailable=winhttp_orig.WinHttpQueryDataAvailable")
#pragma comment(linker, "/EXPORT:WinHttpQueryHeaders=winhttp_orig.WinHttpQueryHeaders")
#pragma comment(linker, "/EXPORT:WinHttpQueryOption=winhttp_orig.WinHttpQueryOption")
#pragma comment(linker, "/EXPORT:WinHttpReadData=winhttp_orig.WinHttpReadData")
#pragma comment(linker, "/EXPORT:WinHttpReceiveResponse=winhttp_orig.WinHttpReceiveResponse")
#pragma comment(linker, "/EXPORT:WinHttpSendRequest=winhttp_orig.WinHttpSendRequest")
#pragma comment(linker, "/EXPORT:WinHttpSetCredentials=winhttp_orig.WinHttpSetCredentials")
#pragma comment(linker, "/EXPORT:WinHttpSetDefaultProxyConfiguration=winhttp_orig.WinHttpSetDefaultProxyConfiguration")
#pragma comment(linker, "/EXPORT:WinHttpSetOption=winhttp_orig.WinHttpSetOption")
#pragma comment(linker, "/EXPORT:WinHttpSetStatusCallback=winhttp_orig.WinHttpSetStatusCallback")
#pragma comment(linker, "/EXPORT:WinHttpSetTimeouts=winhttp_orig.WinHttpSetTimeouts")
#pragma comment(linker, "/EXPORT:WinHttpTimeFromSystemTime=winhttp_orig.WinHttpTimeFromSystemTime")
#pragma comment(linker, "/EXPORT:WinHttpTimeToSystemTime=winhttp_orig.WinHttpTimeToSystemTime")
#pragma comment(linker, "/EXPORT:WinHttpWriteData=winhttp_orig.WinHttpWriteData")
#pragma comment(linker, "/EXPORT:WinHttpReadDataEx=winhttp_orig.WinHttpReadDataEx")
#pragma comment(linker, "/EXPORT:WinHttpResetAutoProxy=winhttp_orig.WinHttpResetAutoProxy")
#pragma comment(linker, "/EXPORT:WinHttpCreateProxyResolver=winhttp_orig.WinHttpCreateProxyResolver")
#pragma comment(linker, "/EXPORT:WinHttpFreeProxyResult=winhttp_orig.WinHttpFreeProxyResult")
#pragma comment(linker, "/EXPORT:WinHttpGetProxyForUrlEx=winhttp_orig.WinHttpGetProxyForUrlEx")
#pragma comment(linker, "/EXPORT:WinHttpGetProxyResult=winhttp_orig.WinHttpGetProxyResult")
#pragma comment(linker, "/EXPORT:WinHttpWebSocketClose=winhttp_orig.WinHttpWebSocketClose")
#pragma comment(linker, "/EXPORT:WinHttpWebSocketCompleteUpgrade=winhttp_orig.WinHttpWebSocketCompleteUpgrade")
#pragma comment(linker, "/EXPORT:WinHttpWebSocketQueryCloseStatus=winhttp_orig.WinHttpWebSocketQueryCloseStatus")
#pragma comment(linker, "/EXPORT:WinHttpWebSocketReceive=winhttp_orig.WinHttpWebSocketReceive")
#pragma comment(linker, "/EXPORT:WinHttpWebSocketSend=winhttp_orig.WinHttpWebSocketSend")
#pragma comment(linker, "/EXPORT:WinHttpWebSocketShutdown=winhttp_orig.WinHttpWebSocketShutdown")

#endif // _MSC_VER
