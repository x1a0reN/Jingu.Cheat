#pragma once
#ifndef KIERO_D3D12_HPP
#define KIERO_D3D12_HPP

#include <vector>

namespace kiero {

enum {
  Implementation_D3D12 = 2,
};

enum {
  Error_D3D12_CreateDXGIFactoryFailed = Error_BaseIndex,
  Error_D3D12_EnumAdaptersFailed,
  Error_D3D12_CreateDeviceFailed,
  Error_D3D12_CreateCommandQueueFailed,
  Error_D3D12_CreateCommandAllocatorFailed,
  Error_D3D12_CreateCommandListFailed,
  Error_D3D12_CreateSwapChainFailed,
};

struct D3D12Output {
  std::vector<void*> device_methods;
  std::vector<void*> command_queue_methods;
  std::vector<void*> command_allocator_methods;
  std::vector<void*> command_list_methods;
  std::vector<void*> swapchain_methods;
};

} // namespace kiero

#undef KIERO_IMPL_CURR_SLOT
#define KIERO_IMPL_CURR_SLOT kiero::Implementation_D3D12

#endif // KIERO_D3D12_HPP
