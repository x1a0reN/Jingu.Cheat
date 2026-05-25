#include <dxgi.h>
#include <d3d12.h>
#include "kiero.hpp"
#include "kiero_d3d12.hpp"
#include "kiero_intern.hpp"

using CreateDXGIFactory_t = HRESULT(WINAPI*)(REFIID riid, void** ppFactory);
using D3D12CreateDevice_t = HRESULT(WINAPI*)(IUnknown*, D3D_FEATURE_LEVEL, REFIID, void**);

template <>
kiero::Error kiero::locate<kiero::Implementation_D3D12>(void* in, void* out)
{
  KIERO_UNUSED(in);

  auto dxgi_dll = GetModuleHandleA("dxgi.dll");
  if (!dxgi_dll) {
    return Error_ModuleNotFound;
  }
  auto d3d12_dll = GetModuleHandleA("d3d12.dll");
  if (!d3d12_dll) {
    return Error_ModuleNotFound;
  }

  auto CreateDXGIFactory = reinterpret_cast<CreateDXGIFactory_t>(GetProcAddress(dxgi_dll, "CreateDXGIFactory"));
  auto D3D12CreateDevice = reinterpret_cast<D3D12CreateDevice_t>(GetProcAddress(d3d12_dll, "D3D12CreateDevice"));
  if (!CreateDXGIFactory || !D3D12CreateDevice) {
    return Error_MethodNotFound;
  }

  IDXGIFactory* factory = nullptr;
  HRESULT hr = CreateDXGIFactory(__uuidof(IDXGIFactory), reinterpret_cast<void**>(&factory));
  if (hr != S_OK) {
    return Error_D3D12_CreateDXGIFactoryFailed;
  }
  KIERO_DEFER([&]() { factory->Release(); });

  IDXGIAdapter* adapter = nullptr;
  hr = factory->EnumAdapters(0, &adapter);
  if (hr != S_OK) {
    return Error_D3D12_EnumAdaptersFailed;
  }
  KIERO_DEFER([&]() { adapter->Release(); });

  ID3D12Device* device = nullptr;
  hr = D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_11_0, __uuidof(ID3D12Device), reinterpret_cast<void**>(&device));
  if (hr != S_OK) {
    return Error_D3D12_CreateDeviceFailed;
  }
  KIERO_DEFER([&]() { device->Release(); });

  D3D12_COMMAND_QUEUE_DESC queueDesc = {};
  queueDesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
  ID3D12CommandQueue* commandQueue = nullptr;
  hr = device->CreateCommandQueue(&queueDesc, __uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&commandQueue));
  if (hr != S_OK) {
    return Error_D3D12_CreateCommandQueueFailed;
  }
  KIERO_DEFER([&]() { commandQueue->Release(); });

  ID3D12CommandAllocator* commandAllocator = nullptr;
  hr = device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, __uuidof(ID3D12CommandAllocator), reinterpret_cast<void**>(&commandAllocator));
  if (hr != S_OK) {
    return Error_D3D12_CreateCommandAllocatorFailed;
  }
  KIERO_DEFER([&]() { commandAllocator->Release(); });

  ID3D12GraphicsCommandList* commandList = nullptr;
  hr = device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, commandAllocator, nullptr, __uuidof(ID3D12GraphicsCommandList), reinterpret_cast<void**>(&commandList));
  if (hr != S_OK) {
    return Error_D3D12_CreateCommandListFailed;
  }
  KIERO_DEFER([&]() { commandList->Release(); });

  kiero::_::DummyWin32Window window;
  kiero::_::create_dummy_win32_window(&window);
  KIERO_DEFER([&]() { kiero::_::destroy_dummy_win32_window(&window); });

  DXGI_SWAP_CHAIN_DESC swapDesc = {};
  swapDesc.BufferDesc.Width = 100;
  swapDesc.BufferDesc.Height = 100;
  swapDesc.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
  swapDesc.BufferDesc.RefreshRate.Numerator = 60;
  swapDesc.BufferDesc.RefreshRate.Denominator = 1;
  swapDesc.SampleDesc.Count = 1;
  swapDesc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
  swapDesc.BufferCount = 2;
  swapDesc.OutputWindow = window.hwnd;
  swapDesc.Windowed = TRUE;
  swapDesc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
  swapDesc.Flags = DXGI_SWAP_CHAIN_FLAG_ALLOW_MODE_SWITCH;

  IDXGISwapChain* swapChain = nullptr;
  hr = factory->CreateSwapChain(commandQueue, &swapDesc, &swapChain);
  if (hr != S_OK) {
    return Error_D3D12_CreateSwapChainFailed;
  }
  KIERO_DEFER([&]() { swapChain->Release(); });

  auto* output = static_cast<D3D12Output*>(out);
  for (auto vtable = *reinterpret_cast<void***>(device); output->device_methods.size() < 45 && *vtable; ++vtable) {
    output->device_methods.push_back(*vtable);
  }
  for (auto vtable = *reinterpret_cast<void***>(commandQueue); output->command_queue_methods.size() < 19 && *vtable; ++vtable) {
    output->command_queue_methods.push_back(*vtable);
  }
  for (auto vtable = *reinterpret_cast<void***>(commandAllocator); output->command_allocator_methods.size() < 10 && *vtable; ++vtable) {
    output->command_allocator_methods.push_back(*vtable);
  }
  for (auto vtable = *reinterpret_cast<void***>(commandList); output->command_list_methods.size() < 80 && *vtable; ++vtable) {
    output->command_list_methods.push_back(*vtable);
  }
  for (auto vtable = *reinterpret_cast<void***>(swapChain); output->swapchain_methods.size() < 18 && *vtable; ++vtable) {
    output->swapchain_methods.push_back(*vtable);
  }
  return Error_Nil;
}
